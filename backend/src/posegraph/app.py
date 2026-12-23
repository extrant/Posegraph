"""本地识别服务（FastAPI），供 Posegraph 插件界面调用。

运行：python -m posegraph.app

接口：
  GET  /health                         服务、模型、显存状态
  POST /model/load | /model/unload     预加载 / 释放模型
  POST /model/config                   设备（auto/cuda/cpu）、释放策略（识别后空闲多少秒释放，0 立即、-1 常驻）、MHR 是否放 CPU
  POST /sessions?name=xx               请求体为图片原始字节（jpg/png/webp/bmp/gif 首帧/tiff/avif），识别一次并缓存
                                       boxes=x1,y1,x2,y2;… 只识别这些人物框（合并模式），不给时整张图当一个人
  POST /detect?kind=auto               找出图里的人（真人 photo / 插画 anime / 自动），不跑姿势模型
  GET  /sessions/{id}/image            预览图（PNG，长边不超过 1280）
  DELETE /sessions/{id}                删除图片及预识别缓存
  POST /sessions/{id}/retarget         按参数重定向（只算重定向，几十毫秒），返回 Brio 姿势、叠加层、火柴人、合理性提示
  POST /sessions/{id}/camera           按照片镜头设置 GPose 相机（经 Posegraph HTTP 闭环求解）
  POST /sessions/{id}/views            挂上辅助视角（别的会话里识别好的同一姿势），重定向默认用融合结果（multiview.py）
  POST /videos?name=xx                 请求体为视频文件，返回时长、帧率、尺寸；后台粗查切镜（GET /videos/{id} 里的 cuts）
  GET  /videos/{id}/frame?t=秒         预览帧（JPEG，长边不超过 max_side）
  POST /videos/{id}/detect?t=秒        找出那一帧里的人
  POST /videos/{id}/jobs               逐帧识别任务（后台）：起止、帧率、选人那一帧、每个人的框 / 种族 / 游戏姿势
  GET  /jobs/{id} | POST /jobs/{id}/cancel | GET /jobs/{id}/result   进度、取消、片段结果（见 video.py）
  POST /expression/images              表情窗口：请求体为图片，找出里面的脸（不跑 SAM），返回 imageId
  POST /expression/images/{id}/detect?region=x1,y1,x2,y2   只在框里找脸
  POST /expression/images/{id}/solve   把某张脸的表情换成角色的脸部骨骼（只含 j_f_ 骨骼的 Brio 姿势）
  GET  /presets                        参数预设
  GET  /races                          支持的种族骨架（retarget/races.py）
  POST /shutdown                       退出服务

会话里的 humans 是多人：person 为人物序号（合并模式按 boxes 的顺序；不给 boxes 时整图按一个人识别）。
"""

from __future__ import annotations

import io
import re
import sys
import threading
import time
import uuid
from pathlib import Path

import numpy as np
from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse, Response
from starlette.concurrency import run_in_threadpool
from pydantic import BaseModel, Field

from . import depth, detect, hands, masks, session_archive, tuning
from .config import SERVICE_ROOT, settings
from .estimators import create_estimator
from . import RUNTIME_REQUIRED, __version__
from .gpu import query_gpu_nowait
from .i18n import set_language, tr
from .retarget import races
from .retarget.brio_pose import BrioPose
from .retarget.ffxiv import load_mhr_rest, to_brio_pose_json
from .session_cache import Session, SessionCache
from .i18n import _lang
from .parallel_batch import ParallelBatch
from .shared_inference import ModelLifecycle

app = FastAPI(title="posegraph", version=__version__)


@app.exception_handler(Exception)
async def _unhandled(request: Request, ex: Exception) -> JSONResponse:
    """没接住的异常：把类型和信息带回插件（默认只回「Internal Server Error」，用户看不出原因）；完整堆栈照旧打在后端日志里。"""
    import traceback

    traceback.print_exception(ex)
    return JSONResponse({"detail": f"{type(ex).__name__}: {ex}"}, status_code=500)

_estimator = create_estimator()
# 串行识别：加载、推理、释放互斥（释放不能打断正在进行的识别）
_model_lock = threading.RLock()
# 并行批量与串行共用：卸载、改配置时等正在进行的识别结束
_model_lifecycle = ModelLifecycle()
_model_state = {"loading": False, "error": None}
_release_after = settings.release_after
_use_depth = settings.use_depth
_last_used = time.monotonic()
# 插件批量识别（主图 + 辅助视角、拆分模式全部应用、批量队列）时请求带 hold：这张识别完先不释放，
# 整批结束插件再调 /model/unload。插件中途退出没调时，按 HOLD_TIMEOUT 秒空闲兜底释放
_held = False
HOLD_TIMEOUT = 60


def _shared_config() -> dict:
    return {key: getattr(_estimator, key) for key in
            ("device", "precision", "share_mhr", "mhr_on_cpu", "min_free_vram_mb")
            if hasattr(_estimator, key)}


# 批量识别的共享模型并行（实验）：只处理标了 parallel 的请求，出问题交回串行，见 parallel_batch.py
_parallel = ParallelBatch(settings.recognition_parallelism, _shared_config(),
                          disabled="POSEGRAPH_DISABLE_PARALLEL=1" if settings.disable_parallel else None)

PREVIEW_MAX_SIDE = 1280
MAX_SESSIONS = 8
OUTPUTS = SERVICE_ROOT / "outputs" / "ui"


# 大批图片只保留最近使用的 8 份在内存，其余暂存磁盘；选择时直接恢复，不再推理。
_sessions = SessionCache(MAX_SESSIONS)


@app.middleware("http")
async def _language(request: Request, call_next):
    """插件在 Accept-Language 里带界面语言，返回的提示 / 错误按它翻译（i18n.py）。"""
    set_language(request.headers.get("accept-language"))
    return await call_next(request)


@app.middleware("http")
async def _no_web_pages(request: Request, call_next):
    """浏览器里打开的网页也能往本机端口发请求。插件和脚本不带这两个头，网页一律带：拒绝。直接在地址栏打开（none）照常。"""
    if "origin" in request.headers or request.headers.get("sec-fetch-site") in ("cross-site", "same-site"):
        return JSONResponse({"detail": "requests from web pages are not accepted"}, status_code=403)
    return await call_next(request)


def _load_model() -> None:
    global _last_used
    with _model_lock:
        if _estimator.loaded:
            return
        _model_state.update(loading=True, error=None)
        try:
            _estimator.load()
            _last_used = time.monotonic()   # 空闲从加载完算起：加载本身要十几秒，不然可能刚加载好就被释放
        except Exception as ex:  # 显存不足、权重缺失等都要让界面看到
            _model_state["error"] = f"{type(ex).__name__}: {ex}"
            raise
        finally:
            _model_state["loading"] = False


def _unload_model() -> None:
    global _held
    with _model_lifecycle.exclusive(), _model_lock:
        _parallel.close_if_idle()
        _estimator.unload()
        detect.unload()
        _held = False


def _release_loop() -> None:
    """按策略释放模型：识别后空闲超过 release_after 秒就卸载（0 在识别结束时立即卸载，见 _estimate）。"""
    while True:
        time.sleep(2)
        try:
            _release_idle_models()
        except Exception as error:
            _model_state["error"] = f"{type(error).__name__}: {error}"


def _release_idle_models() -> None:
    global _held
    limit = lambda: HOLD_TIMEOUT if _release_after == 0 and _held else _release_after
    idle = lambda: (limit() > 0 and (_estimator.loaded or _parallel.loaded) and not _model_state["loading"]
                    and not _parallel.active and time.monotonic() - _last_used > limit())
    if idle():
        with _model_lifecycle.exclusive(), _model_lock:   # 拿到锁时可能刚识别完，再判断一次
            if idle():
                _parallel.close_if_idle()
                _estimator.unload()
                detect.unload()
                _held = False


def _model_info() -> dict:
    parallel = _parallel.info()
    info = {"loaded": _estimator.loaded or parallel["loaded"], "loading": _model_state["loading"], "error": _model_state["error"],
            "device": getattr(_estimator, "active_device", None), "precision": getattr(_estimator, "active_precision", None),
            "deviceReason": _reason(getattr(_estimator, "device_reason", ("",))),
            # 显存不够放下整个模型时：常驻显卡的骨干块数（共 32，其余分块搬）；null = 整个都在
            "residentBlocks": getattr(_estimator, "resident_blocks", None), "depthOnGpu": getattr(_estimator, "depth_on_gpu", True),
            "config": {"device": getattr(_estimator, "device", None), "releaseAfter": _release_after,
                       "mhrOnCpu": getattr(_estimator, "mhr_on_cpu", None), "fast": getattr(_estimator, "fast", None),
                       "backboneScale": getattr(_estimator, "backbone_scale", None),
                       "minFreeVramMb": getattr(_estimator, "min_free_vram_mb", None),
                       "recognitionParallelism": parallel["requested"], "useDepth": _use_depth},
            "depthAvailable": depth.available(),
            "parallel": parallel}
    shared = next((w for w in parallel["workers"] if w["loaded"]), None)
    if shared and not _estimator.loaded:   # 批量并行时显示共享模型的设备
        info.update(device=shared["device"], precision=shared["precision"], deviceReason=_reason(shared["device_reason"]))
    info["parallel"]["workers"] = [{**w, "device_reason": _reason(w["device_reason"])} for w in parallel["workers"]]
    return info


def _reason(r) -> str:
    """估计器的设备选择原因：(中文模板, 参数) → 当前语言的文字。"""
    if isinstance(r, str):
        return r
    return tr(r[0], **(r[1] if len(r) > 1 else {})) if r[0] else ""


@app.get("/health")
def health() -> dict:
    # 显卡信息走 nvidia-smi：模型不在 GPU 上时不能为了查询去初始化 CUDA（会常驻几百 MB 显存）；
    # 用缓存、后台刷新，nvidia-smi 慢（笔记本）时 /health 也能马上回
    return {"status": "ok", "version": app.version, "runtime": RUNTIME_REQUIRED, "estimator": _estimator.name, "model": _model_info(),
            "gpu": query_gpu_nowait(), "sessions": len(_sessions),
            "detectors": detect.available()}


@app.post("/model/load")
def model_load() -> dict:
    if not _estimator.loaded and not _model_state["loading"]:
        threading.Thread(target=lambda: _safe(_load_model), daemon=True).start()
    return {"model": _model_info()}


def _safe(fn) -> None:
    try:
        fn()
    except Exception:
        pass


@app.post("/model/unload")
def model_unload() -> dict:
    _unload_model()
    return {"model": _model_info()}


class ModelConfig(BaseModel):
    device: str | None = None          # auto / cuda / cpu
    release_after: float | None = None  # 秒；0 立即释放，-1 常驻
    mhr_on_cpu: bool | None = None
    min_free_vram_mb: int | None = None
    recognition_parallelism: int | None = Field(default=None, ge=1, le=8, strict=True)
    use_depth: bool | None = None
    fast: bool | None = None
    backbone_scale: float | None = Field(default=None, ge=0.5, le=1.0)


@app.post("/model/config")
def model_config(cfg: ModelConfig) -> dict:
    """运行时修改设备与释放策略。设备相关的改动在下次加载时生效（已加载的模型会先卸载）。
    recognition_parallelism 只影响之后标了 parallel 的批量请求。"""
    global _release_after, _held, _use_depth
    if cfg.device is not None and cfg.device not in ("auto", "cuda", "cpu"):
        raise HTTPException(400, tr("device 只能是 auto / cuda / cpu"))
    with _model_lifecycle.exclusive(), _model_lock:
        changes = {key: getattr(cfg, key) for key in ("device", "mhr_on_cpu", "min_free_vram_mb", "fast", "backbone_scale")
                   if getattr(cfg, key) is not None and getattr(_estimator, key) != getattr(cfg, key)}
        if changes:
            _estimator.unload()
            _held = False
        for key, value in changes.items():
            setattr(_estimator, key, value)
        requested = cfg.recognition_parallelism or _parallel.requested
        if changes or requested != _parallel.requested:
            _parallel.configure(requested, _shared_config())
        if cfg.release_after is not None:
            _release_after = cfg.release_after
        if cfg.use_depth is not None:
            _use_depth = cfg.use_depth
            if not _use_depth:
                depth.unload()   # 关掉后立刻还显存 / 内存
    return {"model": _model_info()}


def _decode(data: bytes) -> np.ndarray:
    """任意常见格式 → RGB。按 EXIF 方向摆正（手机照片），GIF/动图取首帧，透明背景垫白。"""
    from PIL import Image, ImageOps

    try:
        img = Image.open(io.BytesIO(data))
        img.seek(0)
        img = ImageOps.exif_transpose(img)
    except Exception as ex:
        raise HTTPException(400, tr("无法解码图片：{error}", error=ex))
    if img.mode in ("RGBA", "LA", "P"):
        img = img.convert("RGBA")
        bg = Image.new("RGBA", img.size, (255, 255, 255, 255))
        img = Image.alpha_composite(bg, img)
    return np.asarray(img.convert("RGB"))


def _preview_png(rgb: np.ndarray) -> bytes:
    from PIL import Image

    img = Image.fromarray(rgb)
    img.thumbnail((PREVIEW_MAX_SIDE, PREVIEW_MAX_SIDE))
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


def _session(sid: str) -> Session:
    try:
        return _sessions[sid]
    except KeyError:
        raise HTTPException(404, tr("会话不存在（后端重启过？请重新识别）"))


@app.post("/sessions")
async def create_session(request: Request, name: str = "image", hold: bool = False, parallel: bool = False,
                         boxes: str | None = None, mask_width: int | None = None, mask_height: int | None = None,
                         focal_mm: float | None = None) -> dict:
    """hold：后面还有同一批的图要识别，这张识别完先不按「立即释放」卸载模型。
    parallel：插件批量队列的请求，可以共享一份模型并行识别（实验，见 parallel_batch.py）。
    boxes：合并模式里选中的人物框「x1,y1,x2,y2;…」（原图像素，通常来自 /detect）；会话里的人物按这个顺序。
    不给时整张图当一个人。
    请求体是图片；带人物遮罩时改用 multipart：image（图片）+ masks（标签图，见 masks.py，mask_width × mask_height），
    标签 k + 1 为第 k 个框的人。
    focal_mm：用户指定的照片等效焦距（全画幅长边 36mm）；不给时用照片 EXIF 里的，再没有就让深度模型估。"""
    if focal_mm is not None and not FOCAL_MM_RANGE[0] <= focal_mm <= FOCAL_MM_RANGE[1]:
        raise HTTPException(400, tr("焦距要在 {low:.0f}～{high:.0f}mm 之间", low=FOCAL_MM_RANGE[0], high=FOCAL_MM_RANGE[1]))
    labels = None
    if request.headers.get("content-type", "").startswith("multipart/form-data"):
        form = await request.form()
        image, packed = form.get("image"), form.get("masks")
        data = await image.read() if image is not None and hasattr(image, "read") else b""
        if packed is not None and hasattr(packed, "read"):
            if boxes is None or not mask_width or not mask_height:
                raise HTTPException(400, tr("人物遮罩要和人物框、遮罩尺寸一起给"))
            try:
                labels = masks.decode(await packed.read(), mask_width, mask_height, boxes.count(";") + 1)
            except ValueError as ex:
                raise HTTPException(400, tr("人物遮罩不对：{error}", error=ex))
    else:
        data = await request.body()
    if not data:
        raise HTTPException(400, tr("请求体为空"))
    # 识别约几秒，放到线程池里跑，期间 /health 仍能响应
    rgb, result, focal_source = await run_in_threadpool(_estimate, data, hold, parallel, boxes, labels, focal_mm)
    humans = []
    for h in result.humans:
        humans.append({"joint_global_rots": h.joint_global_rots, "joint_coords": h.joint_coords,
                       "rest_joint_coords": h.rest_joint_coords, "rest_joint_rots": h.rest_joint_rots,
                       "keypoints_2d": h.keypoints_2d, "focal_length": h.focal_length, "cam_t": h.cam_t,
                       "bbox": h.bbox, "image_size": np.array(result.image_size),
                       "vertices": h.extra["vertices"], "rest_vertices": h.extra["rest_vertices"],
                       "focal_source": focal_source, "made_by": __version__,
                       **{k: h.extra[k] for k in ("floor", "limbs") if k in h.extra}})
    humans = await run_in_threadpool(_refine_hands, rgb, humans)
    session = await run_in_threadpool(_add_session, name, result.image_size, _preview_png(rgb), humans, result.timings_ms["inference"])

    if settings.save_sessions:   # 存一份 npz，命令行脚本（push_pose / preview_overlay / Blender 对比）可直接复用
        OUTPUTS.mkdir(parents=True, exist_ok=True)
        np.savez(OUTPUTS / f"{time.strftime('%Y%m%d-%H%M%S')}_{name}.npz", **humans[0],
                 faces=result.humans[0].extra["faces"])
    return _session_info(session, result.device)


DEPTH_WORK_SIDE = 1024   # 深度、遮罩、网格投影在这么大的图上算（原图大时缩小，省时间）


def _log(text: str) -> None:
    """写一行日志。插件重载后后端还在、但接日志的管道已经关了：写不出去就算了，不能让这次识别失败。"""
    try:
        print(text, file=sys.stderr, flush=True)
    except (OSError, ValueError):
        pass


def _estimate_with_depth(rgb: np.ndarray, bboxes: np.ndarray, person_masks: np.ndarray | None, known_focal: float | None = None):
    """深度帮识别（见 depth.py）。镜头用深度模型的焦距（known_focal 给了就用它，深度模型也按它定视角）；给了遮罩时按深度修遮罩，变化够大再识别一次；
    每个人整体缩放到照片深度对应的远近；找地面，结果记在每个人的 "floor"（法线 xyz、d、是否都在地上，相机系、SAM 尺度）。"""
    import cv2

    from . import depth

    H, W = rgb.shape[:2]
    sc = min(1.0, DEPTH_WORK_SIDE / max(W, H))
    size = (max(1, round(W * sc)), max(1, round(H * sc)))
    small = cv2.resize(rgb, size, interpolation=cv2.INTER_AREA) if sc < 1 else rgb
    try:
        # 显存紧张时深度模型放 CPU（每张多约 1 秒），显存留给骨干
        device = (_estimator.active_device or "cpu") if getattr(_estimator, "depth_on_gpu", True) else "cpu"
        photo = depth.estimate(small, device, None if known_focal is None else known_focal * sc)
    except Exception as ex:   # noqa: BLE001 —— 深度只是辅助：深度模型出问题时照常识别，不让整张图失败
        _log(tr("深度图出错，这次不用深度：{error}", error=f"{type(ex).__name__}: {ex}"))
        return _estimator.estimate(rgb, bboxes, person_masks, focal=known_focal)
    focal = photo.focal / sc if known_focal is None else known_focal
    faces = _estimator.faces()
    shrink = lambda m: np.stack([cv2.resize(x.astype(np.uint8), size, interpolation=cv2.INTER_NEAREST) for x in m]).astype(bool)
    meshes = lambda r: [(np.asarray(h.extra["vertices"]) + np.asarray(h.cam_t).reshape(1, 3)) * sc for h in r.humans]

    result = _estimator.estimate(rgb, bboxes, person_masks, focal=focal)
    if person_masks is not None:
        work = shrink(person_masks)
        scale = depth.depth_scale(meshes(result), work, photo, faces, size)
        refined = depth.refine_masks(meshes(result), work, photo, scale, faces, size)
        if depth.masks_changed(work, refined):
            full = np.stack([cv2.resize(m.astype(np.uint8), (W, H), interpolation=cv2.INTER_NEAREST) for m in refined])
            result = _estimator.estimate(rgb, bboxes, full, focal=focal)
        work = refined   # 没重跑也用修过的遮罩算远近、找地面（就是按这次的网格分的像素）
    else:   # 没遮罩时用网格自己的投影当「看得见的部分」
        humans = [{"vertices": h.extra["vertices"], "cam_t": h.cam_t, "focal_length": h.focal_length} for h in result.humans]
        work = shrink(masks.per_person(masks.render_labels(humans, (W, H), faces), (W, H), len(humans)))
        scale = depth.depth_scale(meshes(result), work, photo, faces, size)
    ratios = depth.distance_ratios(meshes(result), work, photo, scale, faces, size)
    for h, r in zip(result.humans, ratios):   # 以镜头为中心整体缩放：照片上不变，远近对上深度
        h.joint_coords, h.cam_t, h.keypoints_3d = h.joint_coords * r, h.cam_t * r, h.keypoints_3d * r
        h.rest_joint_coords = h.rest_joint_coords * r
        h.extra["vertices"] = h.extra["vertices"] * r
        h.extra["rest_vertices"] = h.extra["rest_vertices"] * r
    feet = []   # 看得见的脚（踝、脚跟、脚尖）在深度图上的像素，用来认出脚踩着的那个平面
    for h in result.humans:
        for i in (13, 14, 15, 17, 18, 20):
            x, y = (float(v) * sc for v in np.asarray(h.keypoints_2d)[i][:2])
            if 0 <= x < size[0] and 0 <= y < size[1]:
                feet.append((int(x), int(y)))
    torsos = [(k[5] + k[6]) / 2 - (k[9] + k[10]) / 2 for k in (np.asarray(h.keypoints_3d)[:, :3] for h in result.humans)]
    # 上面的网格跟着图一起缩小了（× sc），scale 也带着这个比例；下面按 SAM 的米算：深度 × metric = 米。
    # 不除掉的话，长边超过 DEPTH_WORK_SIDE 的图会把人当成矮了几倍，认不出脚下的地面
    metric = scale / sc
    # 网格换到深度图的尺度，检查人是不是「立」在找到的面上
    bodies = [(np.asarray(h.extra["vertices"]) + np.asarray(h.cam_t).reshape(1, 3)) / metric for h in result.humans]
    plane = depth.find_floor(photo, work, feet, torsos, bodies, metric)
    if plane is not None:
        n, d = plane[0], plane[1] * metric
        lows = [float(((np.asarray(h.extra["vertices"]) + np.asarray(h.cam_t).reshape(1, 3)) @ n).min() + d) for h in result.humans]
        on_floor = len(feet) >= 2 and max(lows) < depth.ON_FLOOR   # 脚不在画面里：地面只用来扶正，脚的高低是猜的，不拿来对齐
        floor = np.r_[n, d, float(on_floor)].astype(np.float32)
        for h in result.humans:
            h.extra["floor"] = floor
    try:   # 哪条胳膊 / 腿看不见，只给提示用：出错不影响识别
        names, V = load_mhr_rest()[0], lambda x, h: np.asarray(x) + np.asarray(h.cam_t).reshape(1, 3)   # 米
        limbs = depth.unseen_limbs([V(h.extra["vertices"], h) for h in result.humans], [V(h.joint_coords, h) for h in result.humans],
                                   [np.asarray(h.extra["rest_vertices"]) for h in result.humans],
                                   [np.asarray(h.rest_joint_coords) for h in result.humans], names, photo, metric, faces, size)
        for h, state in zip(result.humans, limbs):
            h.extra["limbs"] = state
    except Exception as ex:   # noqa: BLE001
        _log(f"unseen_limbs: {type(ex).__name__}: {ex}")
    return result


def _add_session(name: str, image_size, preview_png: bytes, humans: list[dict], inference_ms: float) -> Session:
    sid = uuid.uuid4().hex[:12]
    session = Session(sid, name, tuple(image_size), preview_png, humans, inference_ms)
    _sessions[sid] = session
    return session


def _session_info(s: Session, device: str | None) -> dict:
    first = s.humans[0] if s.humans else {}
    focal = float(np.ravel(first["focal_length"])[0]) if "focal_length" in first else None
    return {"sessionId": s.id, "name": s.name, "imageSize": list(s.image_size),
            "inferenceMs": round(s.inference_ms), "device": device,
            "humans": [{"bbox": [round(float(v), 1) for v in h["bbox"]]} for h in s.humans],
            # 照片的等效焦距（全画幅，长边 36mm）和来源：manual 手动指定、exif 照片自带、auto 深度模型估 / 默认
            "focalMm": None if focal is None else round(equivalent_mm(focal, s.image_size), 1),
            "focalSource": str(first.get("focal_source", "auto"))}


FULL_FRAME_LONG_MM = 36.0       # 等效焦距按全画幅长边 36mm 换算（和构图窗口的「等效焦距」一致）
FULL_FRAME_DIAGONAL_MM = 43.27  # EXIF 的「35mm 等效焦距」按对角线换算
FOCAL_MM_RANGE = (8.0, 800.0)


def equivalent_mm(focal_px: float, size) -> float:
    return FULL_FRAME_LONG_MM * focal_px / max(size)


def _exif_focal_px(data: bytes, size) -> float | None:
    """照片自带的焦距（EXIF 的 35mm 等效焦距，按对角线换成像素）；没有或读不了时 None。网上转存的图通常没有。"""
    from PIL import Image

    try:
        mm = Image.open(io.BytesIO(data)).getexif().get_ifd(0x8769).get(41989)   # FocalLengthIn35mmFilm
        mm = float(mm) if mm else 0.0
    except Exception:  # noqa: BLE001
        return None
    if not FOCAL_MM_RANGE[0] <= mm <= FOCAL_MM_RANGE[1]:
        return None
    return mm * float(np.hypot(*size)) / FULL_FRAME_DIAGONAL_MM


@app.get("/sessions/{sid}/archive")
def session_archive_get(sid: str) -> Response:
    """会话存档（npz），插件存进图库的识别缓存。"""
    s = _session(sid)
    return Response(session_archive.pack(s.name, s.image_size, s.preview_png, s.humans, s.inference_ms),
                    media_type="application/octet-stream")


@app.post("/sessions/archive")
async def session_archive_restore(request: Request, name: str | None = None) -> dict:
    """从识别缓存恢复会话，不加载模型。"""
    try:
        a = session_archive.unpack(await request.body())
    except ValueError as ex:
        raise HTTPException(400, tr("识别缓存无法读取：{error}", error=ex))
    if not a["humans"]:
        raise HTTPException(400, tr("识别缓存无法读取：{error}", error="humans"))
    session = await run_in_threadpool(_add_session, name or a["name"], a["image_size"], a["preview_png"], a["humans"], a["inference_ms"])
    first = a["humans"][0]   # 0.10.0 起手腕、肩部、俯拍扶正都改过；那一版的缓存没写版本，认「limbs」（开了深度辅助时才有）
    outdated = "made_by" not in first and "limbs" not in first and _use_depth and depth.available()
    return {**_session_info(session, None), "outdated": outdated}


@app.delete("/sessions/{sid}")
def session_delete(sid: str) -> dict:
    _sessions.discard(sid)
    return {"ok": True}


def _parse_boxes(text: str, width: int, height: int) -> np.ndarray:
    try:
        boxes = np.array([[float(v) for v in part.split(",")] for part in text.split(";") if part.strip()], dtype=np.float32)
    except ValueError:
        boxes = np.zeros((0, 3))
    if boxes.ndim != 2 or boxes.shape[1] != 4 or len(boxes) == 0:
        raise HTTPException(400, tr("人物框格式不对，应为 x1,y1,x2,y2;…"))
    boxes = np.clip(boxes, 0, [width, height, width, height])
    if np.any(boxes[:, 2] - boxes[:, 0] < detect.MIN_SIDE) or np.any(boxes[:, 3] - boxes[:, 1] < detect.MIN_SIDE):
        raise HTTPException(400, tr("人物框太小或超出图片范围"))
    return boxes


def _estimate(data: bytes, hold: bool = False, parallel: bool = False, boxes: str | None = None,
              labels: np.ndarray | None = None, focal_mm: float | None = None):
    """返回 (rgb, 识别结果, 焦距来源 manual / exif / auto)。"""
    global _last_used, _held
    rgb = _decode(data)
    size = (rgb.shape[1], rgb.shape[0])
    if focal_mm is not None:
        known_focal, focal_source = focal_mm / FULL_FRAME_LONG_MM * max(size), "manual"
    else:
        known_focal = _exif_focal_px(data, size)
        focal_source = "auto" if known_focal is None else "exif"
    bboxes = None if boxes is None else _parse_boxes(boxes, rgb.shape[1], rgb.shape[0])
    person_masks = None if labels is None else masks.per_person(labels, (rgb.shape[1], rgb.shape[0]), len(bboxes))
    with _model_lifecycle.inference():
        result = None
        with _model_lock:
            # 批量并行正在跑时，夹在中间的单张也交给共享模型，内存里不同时放两份模型；
            # 指定了人物框（合并模式）的请求只走串行（共享模型不接收框）。
            # 用照片深度、快速识别时也只走串行：共享模型两样都不带，结果会和单张不同（识别缓存不分是哪种算的），
            # 而且逐张更快（RTX 4070、游戏开着，8 张图：逐张 6.0 秒，2 路 9.7 秒）
            same = not (_use_depth and depth.available()) and not getattr(_estimator, "fast", False)
            wanted = _parallel.wanted(parallel and same)
            # 共享模型不能分块搬：显存不够整个放时它只能用 CPU，不如逐张用显卡。已经在并行了就不再看（显存是它自己占的）
            if wanted and not _parallel.started and getattr(_estimator, "will_stream", lambda: False)():
                wanted = False
            shared = bboxes is None and known_focal is None and (wanted or not _parallel.close_if_idle())
            if shared:
                _estimator.unload()
                _held = _held or hold
        if shared:
            try:
                result = _parallel.estimate(rgb, _lang.get())   # None：共享模型不可用或这张出错，交回串行重试
            finally:
                with _model_lock:
                    _last_used = time.monotonic()
                    if _release_after == 0 and not _held and not _parallel.active:
                        _parallel.close_if_idle()
        if result is None:
            with _model_lock:
                _parallel.close_if_idle()
                try:
                    _load_model()
                except Exception as ex:
                    raise HTTPException(503, tr("模型加载失败：{error}", error=ex))
                try:
                    if _use_depth and depth.available():
                        result = _estimate_with_depth(rgb, bboxes, person_masks, known_focal)
                    else:
                        result = _estimator.estimate(rgb, bboxes, person_masks, focal=known_focal)
                finally:
                    _last_used = time.monotonic()
                    _held = hold
                    if _release_after == 0 and not hold:
                        _estimator.unload()
    if not result.humans:
        raise HTTPException(422, tr("未检测到人物"))
    return rgb, result, focal_source


@app.post("/detect")
async def detect_people(request: Request, kind: str = "auto") -> dict:
    """合并模式：找出图里的人（不跑姿势模型，几十到一两百毫秒）。kind：auto / photo（真人）/ anime（插画）。
    返回的人物从左到右编号；插件让用户增删、调整、勾选后，把要识别的框传给 POST /sessions?boxes=…"""
    if kind not in detect.KINDS:
        raise HTTPException(400, tr("kind 只能是 auto / photo / anime"))
    data = await request.body()
    if not data:
        raise HTTPException(400, tr("请求体为空"))
    rgb = await run_in_threadpool(_decode, data)
    try:
        found = await run_in_threadpool(detect.detect, rgb, kind)
    except FileNotFoundError as ex:
        raise HTTPException(503, str(ex))
    return {"imageSize": [rgb.shape[1], rgb.shape[0]], **found}


@app.get("/sessions/{sid}/masks")
def session_masks(sid: str, render: bool = True) -> dict:
    """合并模式的人物遮罩（见 masks.py）：把会话里每个人的识别网格投影到照片上，近的挡住远的。
    返回标签图与同尺寸的照片像素（插件的魔棒按它取色），都是按行展开、zlib 压缩、base64。
    render=false 时不投影，标签全是 0（插件从空白开始涂人，只要照片）。"""
    import base64

    from PIL import Image

    s = _session(sid)
    if render:
        faces = _estimator.faces()
        if faces is None:   # 还没加载过模型（权重目录里也没存三角形）：加载一次
            with _model_lock:
                try:
                    _load_model()
                except Exception as ex:
                    raise HTTPException(503, tr("模型加载失败：{error}", error=ex))
                faces = _estimator.faces()
        labels = masks.render_labels(s.humans, s.image_size, faces)
    else:
        w, h = masks.label_size(s.image_size)
        labels = np.zeros((h, w), dtype=np.uint8)
    h, w = labels.shape
    photo = Image.open(io.BytesIO(s.preview_png)).convert("RGB")
    if photo.size != (w, h):
        photo = photo.resize((w, h), Image.BILINEAR)
    return {"width": w, "height": h, "count": len(s.humans),
            "labels": base64.b64encode(masks.encode(labels)).decode("ascii"),
            "image": base64.b64encode(masks.encode(np.asarray(photo))).decode("ascii")}


@app.get("/sessions/{sid}/image")
def session_image(sid: str) -> Response:
    return Response(_session(sid).preview_png, media_type="image/png")


class OnionPerson(BaseModel):
    person: int
    params: tuning.RetargetParams = tuning.RetargetParams()


class RetargetRequest(BaseModel):
    person: int = 0
    params: tuning.RetargetParams = tuning.RetargetParams()
    reference: str | None = None    # 游戏内角色当前姿势（Brio pose JSON），提供时骨长/缩放按游戏实际值
    overlay: bool = True
    stick: bool = True
    race: str | None = None         # 骨架编号 cXXXX（插件按角色外貌数据识别）；缺省时按 reference 的骨长推断
    trust_reference: bool = False   # 插件已清除过 Brio 姿势栈：骨长不符也按游戏实际值（Customize+、改体型 MOD）
    use_aux: bool = True            # 挂了辅助视角时用融合结果
    onion: list[OnionPerson] = []   # 合并模式 3D 页的洋葱皮：这些人的骨架也算出来，按站位摆到这个人的模型系里


def _ivcs(ref: BrioPose | None, race: dict) -> bool | None:
    """游戏角色是否加载了 IVCS 骨骼（Brio 读回的姿势含骨架里的全部骨骼，有 iv_ 骨骼就是装了）。
    没有游戏姿势时为 None（按装了计算）；没装时把提示加到 race["warnings"]。"""
    if ref is None:
        return None
    if any(name.startswith("iv_") for name in ref.bone_names):
        return True
    race["warnings"].append(tr("未检测到 IVCS 骨骼：手指第三节的弯曲已合并到第二节"))
    return False


def _reference_lengths(ref: BrioPose | None, race: dict, trust: bool) -> tuple[bool, bool]:
    """返回 (骨长是否取游戏值, 游戏骨长是否像残留的旧姿势)，并把提示加到 race["warnings"]。
    换种族后 Brio 会把按旧骨架算的位置增量继续叠加在新骨架上，读回的骨长是错的，而且重新应用也恢复不了
    （读回的是上次自己写进去的错误骨长）。"""
    if ref is None:
        return True, False
    dev = races.length_deviation(ref, race["code"])
    if dev is None or dev <= races.STALE_DEVIATION:
        return True, False
    if trust:
        race["warnings"].append(tr("游戏骨长与{name}相差 {pct}%（Customize+ 或改体型 MOD？），按游戏实际骨长计算",
                                   name=race["name"], pct=round(dev * 100)))
        return True, True
    race["warnings"].append(tr("游戏骨长与{name}相差 {pct}%，多半是换种族前残留的 Brio 姿势，已改用{name}的标准骨长",
                               name=race["name"], pct=round(dev * 100)))
    return False, True


def _resolve_race(requested: str | None, ref: BrioPose | None) -> dict:
    """确定使用的骨架。返回 races.describe 的内容，另加 source（plugin/guess/default）与 warnings。"""
    guessed = races.guess_race(ref) if ref is not None else None
    warnings = []
    if requested in races.RACES:
        code, source = requested, "plugin"
        # 骨长与识别出的种族明显不符：换种族/改体型 MOD、Customize+ 等
        if guessed and guessed[1] < 0.03 and races.RACES[guessed[0]].group != races.RACES[code].group:
            warnings.append(tr("游戏角色的骨长更像{group}，与所选{name}不符（刚换过种族？改体型 MOD？），身体比例会不对",
                               group=tr(races.RACES[guessed[0]].group), name=tr(races.RACES[code].name)))
    elif guessed and guessed[1] < 0.05:
        code, source = guessed[0], "guess"
        if requested:
            warnings.append(tr("没有 {code} 的骨架数据，按骨长推断为{group}", code=requested, group=tr(races.RACES[code].group)))
    else:
        code, source = races.DEFAULT_RACE, "default"
        warnings.append(tr("无法确定种族，按人族中原男计算") + (tr("（没有 {code} 的骨架数据）", code=requested) if requested else ""))
    info = races.describe(code)
    info.update(name=tr(info["name"]), group=tr(info["group"]))
    return {**info, "source": source, "warnings": warnings}


def _scene(s: Session):
    """多人会话的共同重力校正与是否都在地上（floor.py）；单人会话的 upright 为 None（按单人站姿估算）。"""
    from . import floor

    if s.scene is None:
        s.scene = floor.scene(s.humans)
    return s.scene


def _human(s: Session, person: int, use_aux: bool = True) -> dict:
    if not 0 <= person < len(s.humans):
        raise HTTPException(400, tr("人物序号超出范围（共 {count} 人）", count=len(s.humans)))
    if use_aux and person == 0 and s.fused is not None:
        return s.fused
    return s.humans[person]


class ViewsRequest(BaseModel):
    aux: list[str] = []    # 辅助图的会话（各取第 0 人）；空列表为去掉辅助视角


@app.post("/sessions/{sid}/views")
def session_views(sid: str, req: ViewsRequest) -> dict:
    """融合在这里算一次存进会话（几十毫秒），之后的重定向直接用；辅助图的会话用完插件可以删掉。"""
    from . import multiview

    s = _session(sid)
    aux = [_session(a).humans[0] for a in req.aux]
    if not aux:
        fused, views = None, None
    else:
        views = multiview.describe(s.humans[0], aux)
        fused = multiview.fuse(s.humans[0], aux)
    try:
        _sessions.set_views(sid, fused, views)
    except KeyError:
        raise HTTPException(404, tr("会话不存在（后端重启过？请重新识别）"))
    return {"views": views or []}


@app.post("/sessions/{sid}/retarget")
def session_retarget(sid: str, req: RetargetRequest) -> dict:
    s = _session(sid)
    human, head_diff = _head_from_face(s, req.person, _human(s, req.person, req.use_aux), req.params)
    t0 = time.perf_counter()
    ref = BrioPose.loads(req.reference) if req.reference else None
    race = _resolve_race(req.race, ref)
    use_lengths, stale = _reference_lengths(ref, race, req.trust_reference)
    ivcs = _ivcs(ref, race)
    rt = tuning.run(human, s.image_size, req.params, ref, race["code"], reference_lengths=use_lengths,
                    ivcs=ivcs is not False, upright_override=_scene(s).upright)
    warnings, severity = tuning.check(rt, race["code"])
    fused = req.use_aux and req.person == 0 and s.fused is not None   # 辅助图可能拍到了主图里看不见的肢体，不提示
    warnings = tuning.hints(human, rt, req.params, limbs=not fused) + warnings
    face_bones, face_info = _face_pose(s, req.person, rt, ref, race["code"], req.params) if req.params.face else ({}, None)
    face_bones = {**face_bones, **_gaze_bones(rt, ref, req.params)}
    out = {"pose": to_brio_pose_json(rt, face_bones), "warnings": warnings, "severity": severity,
           "compensation": rt.hand_compensation, "race": race, "referenceStale": stale, "ivcs": ivcs, "face": face_info,
           "headFromFaceDeg": None if head_diff is None else round(head_diff, 1)}
    if req.overlay:
        out["overlay"] = tuning.overlay(human, s.image_size, rt, race["code"])
    if req.stick:
        out["stick"] = tuning.stick_figure(human, rt, race["code"])
    if req.onion and len(s.humans) > 1:
        out["onion"] = _onion(s, human, rt, req)
    out["elapsedMs"] = round((time.perf_counter() - t0) * 1000, 1)
    return out


def _face_result(s: Session, person: int):
    """第 person 个人的面捕结果（face.FaceResult），第一次问到时算（CPU 几十毫秒），之后用会话里的缓存；面捕没装时为 None。"""
    from . import face

    if not face.available():
        return None
    if s.faces is None:
        s.faces = {}
    if person not in s.faces:
        from PIL import Image

        rgb = np.asarray(Image.open(io.BytesIO(s.preview_png)).convert("RGB"))
        s.faces[person] = face.analyze(rgb, s.humans[person]["keypoints_2d"], s.image_size)
    return s.faces[person]


@app.get("/sessions/{sid}/face")
def session_face(sid: str, person: int = 0) -> dict:
    """第 person 个人的面部表情（见 face.py）：52 个表情系数、头部朝向和置信度；置信度过低时 used 为 false，不要用。
    在会话的预览图上找。"""
    s = _session(sid)
    _human(s, person, use_aux=False)
    result = _face_result(s, person)
    if result is None:
        return {"available": False, "found": False, "confidence": 0.0, "used": False,
                "reason": tr("面捕组件没装（mediapipe 或 face_landmarker 模型）"), "blendshapes": {}}
    out = result.to_json()
    out["reason"] = tr(out["reason"]) if out["reason"] else ""
    return {"available": True, **out}


# ---------------------------------------------------------------- 表情窗口（expression.py）：另一张图只取表情，不跑 SAM

class ExpressionSolveRequest(BaseModel):
    face: int = 0                    # 第几张脸（detect 返回的顺序）
    reference: str                   # 角色现在的姿势（Brio pose JSON）：认面部骨架、取头部、保留不换的部分
    race: str | None = None
    strength: float = 1.0
    gains: dict[str, float] = Field(default_factory=dict)   # 分组权重（face_rig.FACE_GROUPS）
    keep: list[str] = []             # 不换的分组（保留角色现在的样子）
    mirror: bool = False             # 左右翻转
    symmetry: bool = True            # 侧脸时按看得见的半张脸补全另一半


def _expression_image(iid: str):
    from . import expression

    image = expression.get_image(iid)
    if image is None:
        raise HTTPException(404, tr("图片不在了（后端重启过？请重新载入）"))
    return image


def _expression_faces(iid: str, image, region: list[float] | None) -> dict:
    """找脸并记进图片缓存。region（工作图像素）：只在用户框出的范围里找，找到的脸排第一个，原来和它重叠的去掉。"""
    from . import expression, face

    out = {"imageId": iid, "imageSize": list(image.size), "available": face.available(), "reason": "", "faces": []}
    if not out["available"]:
        out["reason"] = tr("面捕组件没装（mediapipe 或 face_landmarker 模型）")
        return out
    found = expression.find(image, region)
    if region is None:
        image.faces = found
    elif found:
        new = found[0]
        nose = new.landmarks[face.NOSE_TIP, :2]
        image.faces = [new] + [f for f in image.faces
                               if np.linalg.norm(f.landmarks[face.NOSE_TIP, :2] - nose) > expression.SAME_FACE * max(f.width, new.width)]
    else:
        out["reason"] = tr("框里没找到脸：框大一点（包住整个头），或者这张图的画风认不出来，可以改用 GPose 自带的表情")
    if region is None and not found:
        out["reason"] = tr("没找到脸：在图上框出脸再试一次")
    out["faces"] = [dict(f.to_json(image.scale), reason=tr(f.reason) if f.reason else "") for f in image.faces]
    out["found"] = len(found)
    return out


@app.post("/expression/images")
async def expression_image(request: Request) -> dict:
    """请求体是图片：缓存起来（最近 8 张）并找出里面所有的脸。返回 imageId、各张脸的框（原图像素）、置信度、朝向。"""
    from . import expression

    data = await request.body()
    if not data:
        raise HTTPException(400, tr("请求体为空"))
    rgb = await run_in_threadpool(_decode, data)
    iid, image = expression.add_image(rgb)
    return await run_in_threadpool(_expression_faces, iid, image, None)


@app.post("/expression/images/{iid}/detect")
def expression_detect(iid: str, region: str) -> dict:
    """只在 region（x1,y1,x2,y2，原图像素）里找脸：自动找不到、插画或要换一张脸时用。"""
    image = _expression_image(iid)
    try:
        box = [float(v) * image.scale for v in region.split(",")]
    except ValueError:
        box = []
    if len(box) != 4 or box[2] - box[0] < 4 or box[3] - box[1] < 4:
        raise HTTPException(400, tr("框不对：要 x1,y1,x2,y2"))
    return _expression_faces(iid, image, box)


@app.post("/expression/images/{iid}/solve")
def expression_solve(iid: str, req: ExpressionSolveRequest) -> dict:
    """把第 face 张脸的表情换成角色的脸部骨骼：返回只含脸部骨骼的 Brio 姿势（身体、头、头发都不在里面）。"""
    from . import expression, face_rig

    image = _expression_image(iid)
    if not 0 <= req.face < len(image.faces):
        raise HTTPException(400, tr("没有这张脸（共 {count} 张）", count=len(image.faces)))
    try:
        ref = BrioPose.loads(req.reference)
    except Exception:
        raise HTTPException(400, tr("角色姿势读不了"))
    race = _resolve_race(req.race, ref)
    keep = {g for g in req.keep if g in face_rig.FACE_GROUPS}
    f = image.faces[req.face]
    bones, info = expression.solve(f, race["code"], ref, req.strength, req.gains, keep, req.mirror, req.symmetry)
    from .retarget.ffxiv import bones_to_brio_pose_json

    # applied：换算成功（骨骼可以为空：分项全选「不换」、或和原样没差别时，插件据此把套过的骨骼放回原样）
    ok = not info.get("reason")
    return {"applied": ok, "pose": bones_to_brio_pose_json(bones) if ok else None, "bones": sorted(bones),
            "skeleton": info.get("skeleton"), "channels": {tr(k): v for k, v in info.get("channels", {}).items()},
            "filled": info.get("filled"), "needsDump": bool(info.get("needsDump")),
            "reason": tr(info["reason"]) if info.get("reason") else "",
            "warning": tr(f.reason) if not f.used and f.reason else "", "race": race}


def _background(s: Session, size) -> np.ndarray:
    """照片里不是人的像素（size = 宽、高）：有网格三角形时按所有人的网格投影再外扩一圈，否则按人物框。"""
    import cv2

    w, h = size
    faces = _estimator.faces()
    if faces is not None:
        labels = masks.render_labels(s.humans, s.image_size, faces)
        person = cv2.resize((labels > 0).astype(np.uint8), (w, h), interpolation=cv2.INTER_NEAREST)
        grow = max(3, round(max(w, h) * 0.015))
        person = cv2.dilate(person, np.ones((2 * grow + 1, 2 * grow + 1), np.uint8))
    else:
        person = np.zeros((h, w), np.uint8)
        k = w / float(s.image_size[0])
        for hu in s.humans:
            x1, y1, x2, y2 = (int(round(float(v) * k)) for v in hu["bbox"][:4])
            person[max(0, y1):y2, max(0, x1):x2] = 1
    return person == 0


@app.get("/sessions/{sid}/lighting")
def session_lighting(sid: str, person: int = 0) -> dict:
    """照片同款灯光（见 lighting.py）：从第 person 个人的脸估主光的方位、仰角、软硬、冷暖和光比，插件据此生成灯光方案；
    脸用不了（背对、没拍到头、脸太小）时改用身体上露出的皮肤。在会话的预览图上估（图库恢复的会话也能用）；结果记在会话里。"""
    from PIL import Image

    from . import lighting

    s = _session(sid)
    human = _human(s, person, use_aux=False)
    if s.lighting is not None and person in s.lighting:
        out = s.lighting[person]
        return {**out, "reason": _tr_reason(out["reason"])} if out["reason"] else out
    rgb = np.asarray(Image.open(io.BytesIO(s.preview_png)).convert("RGB"))
    floor = human.get("floor")
    up = np.asarray(floor[:3], dtype=float) if floor is not None and len(floor) >= 3 else None
    focal = float(np.ravel(human["focal_length"])[0])
    scale = rgb.shape[1] / float(s.image_size[0])
    background = _background(s, rgb.shape[1::-1])
    result = _face_result(s, person)
    out = {"found": False, "reason": "面捕组件没装（mediapipe 或 face_landmarker 模型）"}
    if result is not None and result.found and result.landmarks:
        # 面捕的脸朝向是 OpenGL 约定（y 上、z 朝镜头外），换到相机系（y 下、z 朝前）
        forward = np.asarray(result.rotation, dtype=float)[:, 2] * [1, -1, -1] if result.rotation else None
        out = lighting.estimate(rgb, result.landmarks, focal, scale, up, forward, background)
    elif result is not None:
        out = {"found": False, "reason": result.reason or "没找到脸（插画、遮挡或背对）"}
    faces = _estimator.faces()
    if not out["found"] and faces is not None:   # 脸用不了：改看身体（露出的皮肤，不够时按衣服的受光强制估）
        cam_t = np.asarray(human["cam_t"], dtype=float).reshape(1, 3)
        body = lighting.estimate_body(rgb, np.asarray(human["vertices"], dtype=float) + cam_t, faces, focal, scale,
                                      human["keypoints_2d"], np.asarray(human["joint_coords"], dtype=float) + cam_t, up, background)
        out = body if body["found"] else {"found": False, "reason": f"{out['reason']}；{body['reason']}"}
    if s.lighting is None:
        s.lighting = {}
    s.lighting[person] = out   # 记中文原文，每次返回时按当次的界面语言翻译
    return {**out, "reason": _tr_reason(out["reason"])} if out["reason"] else out


def _tr_reason(reason: str) -> str:
    """估不出光的原因（可能是「脸的原因；身体的原因」两句拼起来的）按界面语言翻译。"""
    return tr("；").join(tr(part) for part in reason.split("；"))


class BrioEditsRequest(RetargetRequest):
    edited: str                     # 用户在 Brio 里改过之后读回的姿势（Brio pose JSON）


BRIO_EDIT_MIN_DEG = 0.5   # 比这个小的差别当读回的舍入误差


@app.post("/sessions/{sid}/brio-edits")
def session_brio_edits(sid: str, req: BrioEditsRequest) -> dict:
    """把用户在 Brio 里对姿势的改动换成调整页的关节偏移（offsets），这样能随「保存修正」存进图库、下次打开自动套上，
    改调整值重新应用时也不会被冲掉。按骨架从根到末端逐根比：这根和 Brio 里的朝向差多少，就在它的偏移上再转多少
    （偏移带着整棵子树转，所以先定上一级再看下一级）。只换朝向；辅助骨跟着主骨自动联动，脸、头发、裙摆这些不在重定向里的骨骼不收。
    返回 {offsets：完整的新偏移, changed：改了哪些骨骼, residualDeg：收完后还差的最大角度}。"""
    from scipy.spatial.transform import Rotation as R

    from .retarget.ffxiv import helper_rules, load_ffxiv_skeleton

    s = _session(sid)
    human, _ = _head_from_face(s, req.person, _human(s, req.person, req.use_aux), req.params)
    ref = BrioPose.loads(req.reference) if req.reference else None
    edited = BrioPose.loads(req.edited)
    race = _resolve_race(req.race, ref)
    use_lengths, _ = _reference_lengths(ref, race, req.trust_reference)
    options = dict(reference=ref, race=race["code"], reference_lengths=use_lengths, ivcs=_ivcs(ref, race) is not False,
                   upright_override=_scene(s).upright)
    params = req.params.model_copy(deep=True)
    params.face = False
    offsets = {k: list(v) for k, v in params.offsets.items()}
    sk = load_ffxiv_skeleton(race["code"])
    helpers = {r.helper for r in helper_rules(race["code"])}
    rt = tuning.run(human, s.image_size, params, **options)
    order = sorted((n for n in rt.bones if n not in helpers and n != "n_root" and edited.get(n) is not None), key=sk.index)
    angle = lambda name: float(np.degrees((R.from_quat(edited.get(name).rotation) * R.from_quat(rt.bones[name][1]).inv()).magnitude()))
    changed = []
    for name in order:
        if angle(name) < BRIO_EDIT_MIN_DEG:
            continue
        delta = R.from_quat(edited.get(name).rotation) * R.from_quat(rt.bones[name][1]).inv()
        old = R.from_euler("xyz", offsets.get(name, [0.0, 0.0, 0.0]), degrees=True)
        offsets[name] = [round(float(v), 2) for v in (delta * old).as_euler("xyz", degrees=True)]
        params.offsets = offsets
        rt = tuning.run(human, s.image_size, params, **options)
        changed.append(name)
    residual = max((angle(n) for n in order), default=0.0)
    # 整个人挪了位置（姿势编辑器拖骨盆）：差多少加到整体位移上。朝向都收完之后再比（弯腿后贴地会自己降一点）
    root_offset = [float(v) for v in params.root_offset]
    hips, edited_hips = rt.bones.get("n_hara"), edited.get("n_hara")
    if hips is not None and edited_hips is not None:
        delta = edited_hips.position - np.asarray(hips[0])
        if np.linalg.norm(delta) > 0.005:
            root_offset = [round(a + float(b), 4) for a, b in zip(root_offset, delta)]
    return {"offsets": offsets, "changed": changed, "residualDeg": round(residual, 2), "rootOffset": root_offset}


def _head_from_face(s: Session, person: int, human: dict, params) -> tuple[dict, float | None]:
    """按面捕的脸部朝向修正头部（face.head_from_face）。返回 (human, 和 SAM 原来的头差多少度)；没用上时差值为 None
    （面捕没装、没找到脸、权重为 0），差太多不信时 human 原样、差值照给。"""
    if params.face_head <= 0:
        return human, None
    from PIL import Image

    from . import face

    result = _face_result(s, person)
    if result is None:
        return human, None
    preview_scale = Image.open(io.BytesIO(s.preview_png)).size[0] / float(s.image_size[0])
    return face.head_from_face(human, result, s.image_size, preview_scale, params.face_head)


def _gaze_bones(rt, ref: BrioPose | None, params) -> dict:
    """姿势编辑器里拖的视线（params.gaze：眼球相对头部的旋转）换成要写进姿势的眼球骨骼。
    眼球的位置取游戏角色眼球相对头部的位置（脸部骨骼不在重定向里），跟着重定向后的头走。"""
    if not params.gaze or ref is None:
        return {}
    from scipy.spatial.transform import Rotation as R

    head, ref_head = rt.bones.get("j_kao"), ref.get("j_kao")
    if head is None or ref_head is None:
        return {}
    head_p, head_q, _ = head
    head_r, ref_head_r = R.from_quat(head_q), R.from_quat(ref_head.rotation)
    out = {}
    for name, q in params.gaze.items():
        eye = ref.get(name)
        if eye is None or len(q) != 4:
            continue
        local = ref_head_r.inv().apply(eye.position - ref_head.position)
        out[name] = (np.asarray(head_p) + head_r.apply(local), (head_r * R.from_quat(q)).as_quat(), eye.scale)
    return out


def _face_pose(s: Session, person: int, rt, ref: BrioPose | None, race: str, params) -> tuple[dict, dict]:
    """把照片表情换算成脸部骨骼（face_rig.py）。返回 (要写进姿势的骨骼, 给插件看的说明)；用不了时骨骼为空、说明里写原因。"""
    from . import face_rig

    result = _face_result(s, person)
    if result is None:
        return {}, {"applied": False, "needsDump": False, "reason": tr("面捕组件没装（mediapipe 或 face_landmarker 模型）")}
    if not result.used:
        return {}, {"applied": False, "needsDump": False, "reason": tr(result.reason) if result.reason else tr("没找到脸（插画、遮挡或背对）")}
    if not face_rig.available(race):
        return {}, {"applied": False, "needsDump": True, "reason": tr("还没有游戏表情数据：在游戏里输入 /posegraph facedump 导出一次")}
    head = rt.bones.get("j_kao")
    if head is None:
        return {}, {"applied": False, "needsDump": False, "reason": tr("姿势里没有头部骨骼")}
    bones, skeleton, controls = face_rig.face_bones(race, ref, head, result.landmarks or None, params.face_strength, result.blendshapes,
                                                    result.rotation or None, params.face_gains)
    shown = {tr(k): v for k, v in controls.items()}
    return bones, {"applied": bool(bones), "needsDump": False, "skeleton": skeleton, "channels": shown, "reason": ""}


def _onion(s: Session, human: dict, rt, req: RetargetRequest) -> list[dict]:
    """洋葱皮：其他人的 FF14 骨架（默认骨架，不按游戏角色的骨长），按复刻站位的相对位置放进正在编辑的人的模型系。"""
    from . import placement

    names = load_mhr_rest()[0]
    scene = _scene(s)
    others = [o for o in req.onion if o.person != req.person and 0 <= o.person < len(s.humans)]
    humans = [_human(s, o.person, use_aux=False) for o in others]
    people = [placement.Person(human, rt, placement.ModelTransform.of(None))]
    people += [placement.Person(h, tuning.run(h, s.image_size, o.params, upright_override=scene.upright), placement.ModelTransform.of(None))
               for h, o in zip(humans, others)]
    placed = placement.place(people, 0, names)
    if scene.on_floor:
        placement.ground(people, placed, 0)
    out = []
    for o, p, m in zip(others, people[1:], placed[1:]):
        stick = tuning.stick_figure(p.human, p.rt)
        for j in stick["joints"]:
            j["pos"] = [round(float(x), 4) for x in m.position + m.rotation.apply(m.scale * np.asarray(j["pos"]))]
        out.append({"person": o.person, "joints": stick["joints"]})
    return out


class PlacementPerson(BaseModel):
    person: int
    params: tuning.RetargetParams = tuning.RetargetParams()
    reference: str | None = None    # 这个人对应角色的游戏姿势（与应用时相同；含 ModelAbsoluteValues）
    race: str | None = None
    trust_reference: bool = False
    # 角色现在的模型变换（插件用 Brio GetModelTransform 读，和移动用的 SetModelTransform 一致）：
    # {"position": [x,y,z], "rotation": [x,y,z,w], "scale": [x,y,z]}；不给时用 reference 里的 ModelAbsoluteValues
    model: dict | None = None
    nudge: list[float] | None = None   # 手动微调：[右, 上, 前（朝镜头）米, 转向 度]，沿场景方向；基准人物忽略


class PlacementRequest(BaseModel):
    base: int = 0                   # people 里基准人物的下标：它的角色不动
    people: list[PlacementPerson]


@app.post("/sessions/{sid}/placement")
def session_placement(sid: str, req: PlacementRequest) -> dict:
    """合并模式复刻站位（placement.py）：每个人的角色应有的模型变换（世界坐标，旋转 xyzw），基准角色的不变。
    relative 为相对基准角色的位置（基准角色模型系：x 右 / y 上 / z 前，米）与朝向差；
    framingErrorPct 为摆好后用基准人物复刻镜头时，这个人与照片的构图偏差。"""
    from . import placement

    s = _session(sid)
    if not req.people or not 0 <= req.base < len(req.people):
        raise HTTPException(400, tr("人物序号超出范围（共 {count} 人）", count=len(s.humans)))
    names = load_mhr_rest()[0]
    people, settings_of = [], []
    for p in req.people:
        human, _ = _head_from_face(s, p.person, _human(s, p.person, use_aux=False), p.params)
        ref = BrioPose.loads(p.reference) if p.reference else None
        race = _resolve_race(p.race, ref)
        use_lengths, _ = _reference_lengths(ref, race, p.trust_reference)
        options = dict(reference=ref, race=race["code"], reference_lengths=use_lengths, ivcs=_ivcs(ref, race) is not False,
                       upright_override=_scene(s).upright)
        rt = tuning.run(human, s.image_size, p.params, **options)
        model = placement.ModelTransform.from_dict(p.model) if p.model else placement.ModelTransform.of(ref)
        people.append(placement.Person(human, rt, model))
        settings_of.append(options)
    placed = placement.place(people, req.base, names)
    if _scene(s).on_floor:   # 深度找到了地面、大家都在地上：最低点都放到同一地面高度
        placement.ground(people, placed, req.base)
    placement.nudge(people, placed, req.base, [p.nudge for p in req.people])
    errors = placement.framing_errors(people, placed, req.base, s.image_size, names)
    base = placed[req.base]
    out = []
    for p, m, error in zip(req.people, placed, errors):
        rel = base.rotation.inv().apply(m.position - base.position)
        facing = (base.rotation.inv() * m.rotation).apply([0.0, 0.0, 1.0])
        out.append({"person": p.person, "position": m.position.tolist(), "rotation": m.rotation.as_quat().tolist(),
                    "scale": m.scale.tolist(),
                    "relative": {"x": round(float(rel[0]), 3), "y": round(float(rel[1]), 3), "z": round(float(rel[2]), 3),
                                 "yawDeg": round(float(np.degrees(np.arctan2(facing[0], facing[2]))), 1)},
                    "framingErrorPct": None if np.isnan(error) else round(error * 100, 1)})
    return {"people": out}


class CameraRequest(BaseModel):
    person: int = 0
    params: tuning.RetargetParams = tuning.RetargetParams()
    actor: int | None = None
    race: str | None = None
    use_aux: bool = True
    rotate: int = 0   # 顺旋 / 逆旋：1 照片的上方朝画面左边、-1 朝右边、0 不转（见 camera.rotate_target）


@app.post("/sessions/{sid}/camera")
def session_camera(sid: str, req: CameraRequest) -> dict:
    """需要 Posegraph 的 HTTP 服务在运行（插件会调用本接口，本接口再回调插件读写相机）。"""
    from .bridge import BridgeClient
    from .camera import framing_error, model_transform, photo_camera_in_world, rotate_target, solve_gpose_camera

    s = _session(sid)
    human, _ = _head_from_face(s, req.person, _human(s, req.person, req.use_aux), req.params)
    client = BridgeClient()
    pose_json = client.get_pose(req.actor)
    ref = BrioPose.loads(pose_json)
    race = _resolve_race(req.race, ref)
    rt = tuning.run(human, s.image_size, req.params, ref, race["code"],
                    reference_lengths=_reference_lengths(ref, race, False)[0], ivcs=_ivcs(ref, race) is not False,
                    upright_override=_scene(s).upright)
    target = photo_camera_in_world(human, rt, *model_transform(ref),
                                   load_mhr_rest()[0], root_rotation_deg=req.params.root_rotation)
    rotate = int(np.sign(req.rotate))
    target = rotate_target(target, rotate)
    log: list[str] = []
    result = solve_gpose_camera(client, target, log=log.append)
    framing = framing_error(client, human, BrioPose.loads(client.get_pose(req.actor)), load_mhr_rest()[0], rotate=rotate)
    return {"positionErrorCm": round(result["position_error_cm"], 1),
            "forwardErrorDeg": round(result["forward_error_deg"], 2),
            "fovDeg": round(result["fov_deg"], 1), "targetFovDeg": round(result["target_fov_deg"], 1),
            "framingErrorPct": round(framing * 100, 1), "log": log}


# ---------------------------------------------------------------- 视频（video.py）

VIDEO_DIR = SERVICE_ROOT / "outputs" / "videos"
MAX_VIDEOS = 4
_videos: dict[str, dict] = {}     # id → {"info": VideoInfo, "name", "cuts": None | [秒]}
_jobs: dict[str, "video.Job"] = {}
_jobs_lock = threading.Lock()


def _video(vid: str) -> dict:
    v = _videos.get(vid)
    if v is None:
        raise HTTPException(404, tr("视频不存在（后端重启过？请重新载入）"))
    return v


def _sweep_videos() -> None:
    """清掉以前几次运行留下的上传副本：后端关掉后就没人记得它们了，会一直占硬盘。
    只删这里自己起名的文件（12 位编号）、超过一天、这次没在用的。"""
    for path in VIDEO_DIR.iterdir():
        try:
            if (re.fullmatch(r"[0-9a-f]{12}", path.stem) and path.stem not in _videos and path.is_file()
                    and time.time() - path.stat().st_mtime > 86400):
                path.unlink()
        except OSError:
            pass   # 被占用：下次再清


def _forget_video(vid: str) -> None:
    v = _videos.pop(vid, None)
    if v is not None:
        v["stop"].set()
        try:
            v["info"].path.unlink(missing_ok=True)
        except OSError:
            pass


_renders: dict[str, object] = {}   # 录制中：id → video.FrameWriter
_renders_lock = threading.Lock()
RENDER_IDLE_SECONDS = 300


class RenderRequest(BaseModel):
    path: str            # 输出的 mp4 完整路径（插件定，一般在 文档\Posegraph\Videos）
    width: int
    height: int
    fps: float = 30
    music: str | None = None   # 配音乐：原视频（或音频）文件的完整路径；没有音轨时找同名的音频文件
    music_start: float = 0.0   # 从原视频的第几秒起（片段的起点）


@app.post("/renders")
def render_start(req: RenderRequest) -> dict:
    """开始把逐帧画面编码成 mp4：之后 POST /renders/{id}/frames 一帧一帧送，最后 /finish。"""
    from . import video

    if req.width < 16 or req.height < 16 or not 1 <= req.fps <= 120:
        raise HTTPException(400, tr("录制参数不对"))
    path = Path(req.path)
    if path.suffix.lower() != ".mp4" or not path.is_absolute():
        raise HTTPException(400, tr("录制参数不对"))
    try:
        writer = video.FrameWriter(path, req.width, req.height, req.fps)
    except (ValueError, OSError) as ex:
        raise HTTPException(500, tr("没有可用的视频编码器：{error}", error=str(ex)))
    music, music_note = None, ""
    if req.music:
        from . import audio

        if not audio.available():
            music_note = tr("没装音频组件（PyAV），录出来是无声视频")
        elif (source := audio.find_source(Path(req.music))) is None:
            music_note = tr("没找到音乐：{name} 里没有声音，同一文件夹里也没有同名的音频文件", name=Path(req.music).name)
        else:
            music = source
            writer.music = (source, max(0.0, req.music_start))
    rid = uuid.uuid4().hex[:12]
    with _renders_lock:
        # 5 分钟没送帧的（游戏中途崩了、插件重载）当作放弃：关掉、删掉没录完的文件
        for old in [k for k, w in _renders.items() if time.monotonic() - w.touched > RENDER_IDLE_SECONDS]:
            _renders.pop(old).discard()
        _renders[rid] = writer
    return {"renderId": rid, "width": writer.size[0], "height": writer.size[1], "codec": writer.codec,
            "music": music.name if music is not None else None, "warning": music_note}


def _render(rid: str):
    with _renders_lock:
        writer = _renders.get(rid)
    if writer is None:
        raise HTTPException(404, tr("录制不存在或已结束"))
    return writer


@app.post("/renders/{rid}/frames")
async def render_frame(rid: str, request: Request, width: int, height: int, order: str = "bgra") -> dict:
    """一帧原始像素（请求体，每像素 4 字节）。"""
    writer = _render(rid)
    data = await request.body()
    try:
        await run_in_threadpool(writer.write, data, width, height, "rgba" if order == "rgba" else "bgra")
    except ValueError as ex:
        raise HTTPException(400, str(ex))
    return {"frames": writer.frames}


@app.post("/renders/{rid}/finish")
def render_finish(rid: str) -> dict:
    """写完：配上音乐（开始录制时给了的话），搬到最终路径。"""
    writer = _render(rid)
    with _renders_lock:
        _renders.pop(rid, None)
    writer.close()
    warning = tr("配音乐失败，保留了无声视频：{error}", error=writer.music_error) if writer.music_error else ""
    return {"path": str(writer.path), "frames": writer.frames, "codec": writer.codec,
            "musicSeconds": round(writer.music_seconds, 2), "warning": warning}


@app.delete("/renders/{rid}")
def render_cancel(rid: str) -> dict:
    """取消录制：关掉并删掉没录完的文件。"""
    with _renders_lock:
        writer = _renders.pop(rid, None)
    if writer is not None:
        writer.discard()
    return {"ok": True}


class AudioRequest(BaseModel):
    path: str            # 原视频或音频文件的完整路径（没有音轨时找同名的音频文件）
    start: float = 0.0   # 从第几秒起（原视频时间）
    end: float = 0.0     # 到第几秒
    speed: float = 1.0
    volume: float = 1.0


@app.post("/audio/wav")
def audio_wav(req: AudioRequest) -> Response:
    """播放片段时放的音乐：原视频 start~end 秒按速度、音量切成 WAV（插件按片段时间同步放；第一次要解码整首，之后有缓存）。"""
    from . import audio

    if not audio.available():
        raise HTTPException(503, tr("没装音频组件（PyAV），放不了音乐"))
    source = audio.find_source(Path(req.path))
    if source is None:
        raise HTTPException(404, tr("没找到音乐：{name} 里没有声音，同一文件夹里也没有同名的音频文件", name=Path(req.path).name))
    if not 0.1 <= req.speed <= 4 or req.end < req.start:
        raise HTTPException(400, tr("录制参数不对"))
    data = audio.wav(source, req.start, req.end, req.speed, req.volume)
    return Response(data, media_type="audio/wav", headers={"X-Music-Source": source.name.encode("utf-8").hex()})


@app.post("/audio/ogg")
def audio_ogg(req: AudioRequest) -> Response:
    """舞蹈模组的音乐：原视频 start~end 秒按音量编码成 Ogg Vorbis（start 可以是负数：前面补静音）。"""
    from . import audio

    if not audio.available():
        raise HTTPException(503, tr("没装音频组件（PyAV），放不了音乐"))
    source = audio.find_source(Path(req.path))
    if source is None:
        raise HTTPException(404, tr("没找到音乐：{name} 里没有声音，同一文件夹里也没有同名的音频文件", name=Path(req.path).name))
    if req.end <= req.start:
        raise HTTPException(400, tr("录制参数不对"))
    data = audio.ogg(source, req.start, req.end, req.volume)
    return Response(data, media_type="audio/ogg", headers={"X-Music-Source": source.name.encode("utf-8").hex()})


@app.post("/videos")
async def video_upload(request: Request, name: str = "video") -> dict:
    """视频先写到 outputs/videos，只留最近 MAX_VIDEOS 个；切镜在后台查（几秒到几十秒）。"""
    from . import video

    VIDEO_DIR.mkdir(parents=True, exist_ok=True)
    _sweep_videos()
    vid = uuid.uuid4().hex[:12]
    path = VIDEO_DIR / f"{vid}{Path(name).suffix or '.mp4'}"
    size = 0
    with open(path, "wb") as f:
        async for chunk in request.stream():
            f.write(chunk)
            size += len(chunk)
    if size == 0:
        path.unlink(missing_ok=True)
        raise HTTPException(400, tr("请求体为空"))
    try:
        info = await run_in_threadpool(video.open_video, path)
    except ValueError:
        path.unlink(missing_ok=True)
        raise HTTPException(400, tr("无法读取视频（格式不支持或文件损坏）"))
    while len(_videos) >= MAX_VIDEOS:
        _forget_video(next(iter(_videos)))
    entry = {"info": info, "name": name, "cuts": None, "stop": threading.Event()}
    _videos[vid] = entry

    def find_cuts():
        try:
            entry["cuts"] = video.detect_cuts(info, entry["stop"].is_set)
        except Exception:
            entry["cuts"] = []
    threading.Thread(target=find_cuts, daemon=True).start()
    return {"videoId": vid, "name": name, **info.describe()}


@app.get("/videos/{vid}")
def video_get(vid: str) -> dict:
    v = _video(vid)
    return {"videoId": vid, "name": v["name"], **v["info"].describe(), "cuts": v["cuts"]}


@app.delete("/videos/{vid}")
def video_delete(vid: str) -> dict:
    _forget_video(vid)
    return {"ok": True}


@app.get("/videos/{vid}/frame")
def video_frame(vid: str, t: float = 0, max_side: int = 960) -> Response:
    import cv2

    from . import video

    try:
        rgb = video.read_frame(_video(vid)["info"], t)
    except ValueError:
        raise HTTPException(400, tr("读不到这一帧"))
    h, w = rgb.shape[:2]
    scale = min(1.0, max_side / max(w, h))
    if scale < 1:
        rgb = cv2.resize(rgb, (round(w * scale), round(h * scale)), interpolation=cv2.INTER_AREA)
    ok, jpg = cv2.imencode(".jpg", cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR), [cv2.IMWRITE_JPEG_QUALITY, 88])
    return Response(jpg.tobytes(), media_type="image/jpeg")


@app.post("/videos/{vid}/detect")
async def video_detect(vid: str, t: float = 0, kind: str = "auto") -> dict:
    """那一帧里的人（框是原视频像素）。"""
    from . import video

    if kind not in detect.KINDS:
        raise HTTPException(400, tr("kind 只能是 auto / photo / anime"))
    info = _video(vid)["info"]
    try:
        rgb = await run_in_threadpool(video.read_frame, info, t)
        found = await run_in_threadpool(detect.detect, rgb, kind)
    except ValueError:
        raise HTTPException(400, tr("读不到这一帧"))
    except FileNotFoundError as ex:
        raise HTTPException(503, str(ex))
    return {"imageSize": [info.width, info.height], **found}


class VideoPerson(BaseModel):
    box: list[float]                # 选人那一帧里的框（原视频像素 x1,y1,x2,y2）
    race: str | None = None
    reference: str | None = None    # 游戏角色当前姿势（Brio pose JSON），骨长 / 缩放按它
    trust_reference: bool = False
    params: tuning.RetargetParams = tuning.RetargetParams()


class VideoJobRequest(BaseModel):
    start: float = 0
    end: float | None = None        # 缺省到视频结尾
    fps: float = 10
    seed_time: float | None = None  # 选人的那一帧（秒），缺省为 start
    smooth: float = 0.5             # 0 不平滑 ~ 1 很平滑
    detector: str = "auto"
    people: list[VideoPerson]


def _video_estimate(rgb: np.ndarray, boxes: np.ndarray):
    """视频逐帧识别：和照片识别共用模型和锁（中间插进来的照片识别排队），不走深度、不走共享模型。"""
    global _last_used
    with _model_lifecycle.inference(), _model_lock:
        _parallel.close_if_idle()
        _load_model()
        try:
            return _estimator.estimate(rgb, boxes)
        finally:
            _last_used = time.monotonic()


def _video_upright(human: dict, image_size) -> list[float] | None:
    from .retarget.ffxiv import _feet_in_frame, _upright_rotation

    names = load_mhr_rest()[0]
    flip = np.array([1.0, -1.0, -1.0])
    if not _feet_in_frame(names, human["joint_coords"], float(human["focal_length"]), human["cam_t"], image_size):
        return None
    rot = _upright_rotation(names, human["joint_coords"] * flip, human["vertices"] * flip)
    return None if rot is None else rot.as_quat().tolist()


def _video_hands(rgb: np.ndarray, human: dict) -> dict:
    """手指精修的逐帧检测；出错当这一帧没认出（不影响整段识别）。"""
    try:
        return hands.detect(rgb, human)
    except Exception:
        return {}


def _refine_hands(rgb: np.ndarray, humans: list[dict]) -> list[dict]:
    """照片：认得出的手按 MediaPipe 重算手指（hands.py）；没装模型、关了或出错时原样返回。"""
    if not settings.hand_refine or not hands.available():
        return humans
    out = []
    for h in humans:
        try:
            out.append(hands.refine(rgb, h)[0])
        except Exception:
            out.append(h)
    return out


def _video_geometry(human: dict, rt):
    from . import motion

    return motion.geometry(human, rt, load_mhr_rest()[0])


def _video_camera(human: dict, rt) -> dict:
    """主角的镜头，算在角色模型系里（模型变换取单位：插件播放时再乘角色的世界变换）。"""
    from .camera import photo_camera_in_world

    target = photo_camera_in_world(human, rt, np.zeros(3), np.array([0.0, 0.0, 0.0, 1.0]), np.ones(3), load_mhr_rest()[0])
    return {"position": np.asarray(target.position).tolist(), "forward": np.asarray(target.forward).tolist(),
            "up": np.asarray(target.up).tolist(), "fovY": float(target.fov_y_deg)}


VIDEO_FACE_STRENGTH = 0.7   # 视频表情在用户强度上再打的折扣：逐帧识别有抖动，宁可淡一点（同照片表情一样夹在游戏实测范围里）


def _video_face(people: list, warnings: list[str], analyze_frames: bool = True):
    """视频表情（video.FaceHooks）；没人开表情、面捕没装或缺游戏表情数据时 None（缺的写进 warnings）。
    analyze_frames=False：重算片段时只用存下来的面捕结果，不需要面捕组件。"""
    from . import face, face_rig, video

    wanted = [i for i, p in enumerate(people) if p.params is not None and p.params.face]
    if not wanted:
        return None
    if analyze_frames and not face.available():
        warnings.append(tr("面捕组件没装（mediapipe 或 face_landmarker 模型）"))
        return None
    skeletons = {i: face_rig.match(people[i].race, people[i].reference) for i in wanted}
    if not any(skeletons.values()):
        warnings.append(tr("还没有游戏表情数据：在游戏里输入 /posegraph facedump 导出一次"))
        return None

    def analyze(rgb, human, image_size):
        result = face.analyze(rgb, human["keypoints_2d"], image_size, face.VIDEO_SIZES)
        if not result.used or not result.landmarks:
            return None
        return video.FaceObs(np.asarray(result.landmarks, dtype=np.float32),
                             np.asarray(result.rotation, dtype=np.float32) if result.rotation else None, dict(result.blendshapes))

    def solve(person, obs):
        sk = skeletons.get(person)
        if sk is None:
            return None
        params = people[person].params
        m = face_rig.measure(obs.landmarks, obs.rotation)
        width = float(np.ptp(np.asarray(obs.landmarks)[:, 0]))
        strength = params.face_strength * VIDEO_FACE_STRENGTH * face.small_face_factor(width)
        return face_rig.solve(sk, m, strength, obs.blendshapes, params.face_gains)

    def attach(person, t, q, s, head):
        return face_rig.to_model(skeletons[person], t, q, s, head)

    return video.FaceHooks(analyze, solve, attach)


@app.post("/videos/{vid}/jobs")
def video_job(vid: str, req: VideoJobRequest) -> dict:
    import contextvars

    from . import video

    entry = _video(vid)
    info = entry["info"]
    if not req.people:
        raise HTTPException(400, tr("至少选一个人"))
    if req.detector not in detect.KINDS:
        raise HTTPException(400, tr("kind 只能是 auto / photo / anime"))
    end = info.duration if req.end is None else min(req.end, info.duration)
    start = max(0.0, req.start)
    fps = float(np.clip(req.fps, 1, 60))
    if end - start < 1 / fps:
        raise HTTPException(400, tr("截取的时间段太短"))
    if (end - start) * fps > 3000:
        raise HTTPException(400, tr("帧数太多（{count} 帧）：缩短时间段或降低帧率", count=round((end - start) * fps)))
    people, warnings = [], []
    for p in req.people:
        if len(p.box) != 4:
            raise HTTPException(400, tr("人物框格式不对，应为 x1,y1,x2,y2;…"))
        people.append(_video_person(p, p.box, warnings))
    face_hooks = _video_face(people, warnings)
    spec = video.JobSpec(start, end, fps, start if req.seed_time is None else req.seed_time, people, req.smooth, req.detector)
    job = video.new_job(vid, spec)
    with _jobs_lock:
        for old in [j for j in _jobs.values() if j.state in ("done", "error", "cancelled")][:-4]:
            _jobs.pop(old.id, None)
        _jobs[job.id] = job

    def detect_people(rgb):
        return [d["bbox"] for d in detect.detect(rgb, req.detector)["people"]]

    def work():
        try:
            video.run_job(job, info, _video_estimate, detect_people, _video_retarget, _video_camera, _video_upright, face_hooks,
                          _video_geometry, _video_hands if settings.hand_refine and hands.available() else None)
            if job.unread_from is not None:
                warnings.append(tr("视频从第 {t} 秒起读不出画面（文件可能不完整），后面沿用最后识别到的姿势", t=round(job.unread_from, 1)))
            if job.result is not None:
                _clip_warnings(job.result, face_hooks, warnings)
            job.state = "done"
        except video.Cancelled:
            job.state = "cancelled"
        except Exception as ex:
            job.state, job.error = "error", f"{type(ex).__name__}: {ex}"
        finally:
            job.finished = time.monotonic()
            with _model_lock:
                if _release_after == 0 and not _held:
                    _estimator.unload()

    ctx = contextvars.copy_context()   # 带上这个请求的界面语言
    threading.Thread(target=lambda: ctx.run(work), daemon=True).start()
    return job.describe()


def _video_person(p, box: list[float], warnings: list[str]):
    """请求里的一个人 → video.PersonSpec：种族、骨长（按游戏姿势）、IVCS，提示追加到 warnings。"""
    from . import video

    ref = BrioPose.loads(p.reference) if p.reference else None
    race = _resolve_race(p.race, ref)
    use_lengths, _ = _reference_lengths(ref, race, p.trust_reference)
    ivcs = _ivcs(ref, race)
    warnings += race["warnings"]
    return video.PersonSpec(box, race["code"], ref, use_lengths, ivcs is not False, p.params)


def _video_retarget(human, image_size, person, upright, edits=None):
    return tuning.run(human, image_size, person.params, person.reference, person.race,
                      reference_lengths=person.reference_lengths, ivcs=person.ivcs, upright_override=upright, edits=edits)


def _clip_warnings(result: dict, face_hooks, warnings: list[str]) -> None:
    if face_hooks is not None and any(p.get("face", {}).get("enabled") and not p["face"]["frames"] for p in result["people"]):
        warnings.append(tr("视频里没找到能用的脸（太小、侧脸或被挡住），表情没套"))
    result["warnings"] = list(dict.fromkeys(warnings))


def _job(jid: str):
    job = _jobs.get(jid)
    if job is None:
        raise HTTPException(404, tr("任务不存在（后端重启过？）"))
    return job


@app.get("/jobs/{jid}")
def job_get(jid: str) -> dict:
    return _job(jid).describe()


@app.post("/jobs/{jid}/cancel")
def job_cancel(jid: str) -> dict:
    job = _job(jid)
    job.cancel.set()
    return job.describe()


@app.get("/jobs/{jid}/result")
def job_result(jid: str) -> dict:
    job = _job(jid)
    if job.state != "done" or job.result is None:
        raise HTTPException(409, tr("任务还没完成"))
    return job.result


@app.get("/jobs/{jid}/raw")
def job_raw(jid: str) -> Response:
    """识别的原始结果（npz，和种族无关）：插件存在片段旁边，换种族 / 调表情权重时传回来重算（POST /raws）。"""
    from . import video

    job = _job(jid)
    if job.state != "done" or job.raw is None:
        raise HTTPException(409, tr("任务还没完成"))
    return Response(video.raw_to_bytes(job.raw), media_type="application/octet-stream")


_raws: dict[str, object] = {}   # 上传的原始结果：id → video.Raw（只留最近几份）
MAX_RAWS = 4


@app.post("/raws")
async def raw_upload(request: Request) -> dict:
    from . import video

    data = await request.body()
    try:
        raw = await run_in_threadpool(video.raw_from_bytes, data)
    except Exception:
        raise HTTPException(400, tr("识别原始数据读不了（文件损坏或版本不对）"))
    while len(_raws) >= MAX_RAWS:
        _raws.pop(next(iter(_raws)))
    rid = uuid.uuid4().hex[:12]
    _raws[rid] = raw
    return {"rawId": rid, "frames": len(raw.times), "people": len(raw.humans),
            "faces": [sum(f is not None for f in faces) for faces in raw.faces]}


class ClipPerson(BaseModel):
    race: str | None = None
    reference: str | None = None    # 游戏角色当前姿势（Brio pose JSON），骨长 / 缩放按它
    trust_reference: bool = False
    params: tuning.RetargetParams = tuning.RetargetParams()
    edits: list[dict] = []          # 时间轴修正的关键帧（edits.Key.to_json 的格式）


class ClipRequest(BaseModel):
    people: list[ClipPerson]
    smooth: float = 0.5
    frames: list[int] | None = None  # [a, b]：只重算这几帧的骨骼（改了时间轴修正后），见 video.build_clip 的 frame_range


def _clip_people(raw, req: ClipRequest, warnings: list[str]) -> list:
    """请求里的人 → video.PersonSpec（带时间轴修正）；人数不对、修正格式不对时 400。"""
    from . import edits

    if len(req.people) != len(raw.humans):
        raise HTTPException(400, tr("人数和识别时不一样"))
    people = [_video_person(p, [], warnings) for p in req.people]
    for spec, p in zip(people, req.people):
        try:
            spec.edits = [edits.Key.from_json(k) for k in p.edits]
        except (KeyError, TypeError, ValueError) as ex:
            raise HTTPException(400, tr("时间轴修正的格式不对：{error}", error=ex))
    return people


@app.post("/raws/{rid}/clip")
def raw_clip(rid: str, req: ClipRequest) -> dict:
    """按新的种族 / 骨长 / 表情权重重算片段（重定向、镜头、表情，不重新识别；一百帧几秒）。格式同 /jobs/{id}/result。"""
    from . import video

    raw = _raw(rid)
    warnings: list[str] = []
    people = _clip_people(raw, req, warnings)
    face_hooks = _video_face(people, warnings, analyze_frames=False)
    frames = None
    if req.frames is not None:
        if len(req.frames) != 2 or req.frames[0] > req.frames[1]:
            raise HTTPException(400, tr("frames 应为 [起始帧, 结束帧]"))
        frames = (int(req.frames[0]), int(req.frames[1]))
    result = video.build_clip(raw, people, req.smooth, _video_retarget, _video_camera, face_hooks, geometry_of=_video_geometry,
                              frame_range=frames)
    if frames is None:
        _clip_warnings(result, face_hooks, warnings)
    return result


def _raw(rid: str):
    raw = _raws.get(rid)
    if raw is None:
        raise HTTPException(404, tr("识别原始数据不在了（后端重启过？），请重新上传"))
    return raw


class EditFrameRequest(ClipRequest):
    person: int = 0
    frame: int = 0
    pose: str | None = None    # capture：Brio 读回的姿势（用户改过）
    shown: str | None = None   # capture：播放器在这一帧写给角色的姿势
    group: str | None = None   # pose：复制哪组骨骼（edits.GROUPS），缺省全身


def _edit_frame(raw, req: EditFrameRequest, with_edits: bool):
    """某人某帧的重定向结果（with_edits：带上时间轴修正），以及骨架的骨骼名 / 父骨骼、能修正的骨骼。"""
    from scipy.spatial.transform import Rotation as R

    from . import edits
    from .retarget.ffxiv import helper_rules, helper_scale_rules, load_ffxiv_skeleton

    people = _clip_people(raw, req, [])
    if not 0 <= req.person < len(people) or not 0 <= req.frame < len(raw.times):
        raise HTTPException(400, tr("人或帧超出范围"))
    human = raw.human(req.person, req.frame)
    if human is None:
        raise HTTPException(409, tr("这一帧没识别到这个人"))
    spec = people[req.person]
    upright = R.from_quat(raw.upright[req.frame])
    frame_edits = edits.at(spec.edits, req.frame / raw.fps) if with_edits and spec.edits else None
    rt = _video_retarget(human, raw.image_size, spec, upright, frame_edits)
    sk = load_ffxiv_skeleton(spec.race)
    driven = {r.helper for r in helper_rules(spec.race)} | {r.helper for r in helper_scale_rules(spec.race)}
    allowed = {n for n in rt.bones if not n.startswith("j_f_") and n not in driven}
    return rt, sk.names, [int(p) for p in sk.parents], allowed


def _pose_rotations(text: str) -> dict[str, np.ndarray]:
    try:
        pose = BrioPose.loads(text)
    except Exception:
        raise HTTPException(400, tr("姿势 JSON 解析失败"))
    return {n: t.rotation for n in pose.bone_names if (t := pose.get(n)) is not None}


@app.post("/raws/{rid}/edits/capture")
def raw_edit_capture(rid: str, req: EditFrameRequest) -> dict:
    """时间轴修正：用户暂停在第 frame 帧、在 Brio 里改了骨骼 → 这一帧的关键帧（delta，相对不含修正的原动作）。
    返回 {bones：骨骼名 → 四元数, changed：改了哪些骨骼}；没改时 bones 为空。"""
    from . import edits

    if not req.pose or not req.shown:
        raise HTTPException(400, tr("要给 Brio 读回的姿势和播放器写的姿势"))
    raw = _raw(rid)
    rt, names, parents, allowed = _edit_frame(raw, req, with_edits=False)
    bones = edits.capture(names, parents, allowed, rt.all_rotations, _pose_rotations(req.shown), _pose_rotations(req.pose))
    return {"bones": {k: np.round(v, 7).tolist() for k, v in bones.items()}, "changed": sorted(bones)}


@app.post("/raws/{rid}/edits/pose")
def raw_edit_pose(rid: str, req: EditFrameRequest) -> dict:
    """复制骨骼姿势：第 frame 帧（带上已有的修正）这组骨骼相对父骨骼的朝向，粘贴成 pose 关键帧用。"""
    from . import edits

    group = edits.GROUPS.get(req.group or "body")
    if group is None:
        raise HTTPException(400, tr("没有这个骨骼组：{group}", group=req.group))
    raw = _raw(rid)
    rt, names, parents, allowed = _edit_frame(raw, req, with_edits=True)
    bones = edits.locals_of(names, parents, rt.all_rotations, sorted(n for n in allowed if group(n)))
    return {"bones": {k: np.round(v, 7).tolist() for k, v in bones.items()}}


@app.get("/races")
def race_list() -> dict:
    """插件的种族下拉框用。"""
    return {"default": races.DEFAULT_RACE,
            "races": [{**d, "name": tr(d["name"]), "group": tr(d["group"])} for d in map(races.describe, races.RACES)]}


@app.post("/shutdown")
def shutdown() -> dict:
    """插件"停止后端"用（后端可能不是插件启动的，拿不到进程句柄）。"""
    import os

    def stop():
        try:
            _unload_model()  # 等正在进行的识别结束再释放
            _sessions.close()
        finally:
            os._exit(0)
    threading.Timer(0.3, stop).start()
    return {"ok": True}


@app.get("/presets")
def presets() -> dict:
    return {"presets": {k: v.model_dump() for k, v in tuning.PRESETS.items()},
            "amplitudeGroups": {k: list(v) for k, v in tuning.AMPLITUDE_GROUPS.items()}}


def main() -> None:
    import uvicorn

    threading.Thread(target=_release_loop, daemon=True).start()
    if settings.preload and settings.release_after != 0:
        threading.Thread(target=lambda: _safe(_load_model), daemon=True).start()
    uvicorn.run(app, host=settings.host, port=settings.port)


if __name__ == "__main__":
    main()
