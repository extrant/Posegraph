"""人物检测（合并模式：一张图里有几个人）。

两个 ONNX 模型，用 onnxruntime 在 CPU 上跑（几十到一两百毫秒，不占显存）：
- photo：Ultralytics YOLO11m（COCO 第 0 类 person）。真人照片准，插画常漏检
- anime：deepghs/anime_person_detection v1.3_s（单类 person）。插画准，但会把照片里的狗、器材当成人
kind=auto 先用 photo，人太少再看 anime；指定 anime 时，它找到的不到两个人、photo 有把握找到更多就用 photo 的。两个模型输出格式相同：(1, 4 + 类别数, 8400)，前 4 行是框的中心与宽高。
"""

from __future__ import annotations

import os
import threading
import time
from dataclasses import dataclass

import numpy as np

from .config import settings
from .i18n import tr

SIZE = 640          # 模型输入边长（等比缩放后四周补灰）
NMS_IOU = 0.5       # 重叠超过这个比例的框只留分高的
MIN_SIDE = 16       # 太小的框（原图像素）不算人


@dataclass(frozen=True)
class _Spec:
    file: str
    threshold: float
    person_class: int = 0


DETECTORS = {
    "photo": _Spec("yolo11m.onnx", 0.25),
    "anime": _Spec("anime_person_v1.3_s.onnx", 0.324),   # 阈值取模型自带 threshold.json（F1 最优）
}
KINDS = ("auto", *DETECTORS)

_sessions: dict = {}
_lock = threading.Lock()


def _runtime() -> bool:
    import importlib.util

    return importlib.util.find_spec("onnxruntime") is not None


def available() -> dict[str, bool]:
    """各检测模型能不能用：模型文件在、onnxruntime 装了（旧一键包没有）。"""
    runtime = _runtime()
    return {kind: runtime and (settings.detector_dir / spec.file).is_file() for kind, spec in DETECTORS.items()}


def _session(kind: str):
    with _lock:
        if kind not in _sessions:
            if not _runtime():
                raise FileNotFoundError(tr("后端缺少人物检测组件（onnxruntime），请更新一键包"))
            import onnxruntime as ort

            path = settings.detector_dir / DETECTORS[kind].file
            if not path.is_file():
                raise FileNotFoundError(tr("找不到人物检测模型：{path}", path=path))
            options = ort.SessionOptions()
            options.intra_op_num_threads = max(1, (os.cpu_count() or 4) // 2)   # 别把 CPU 占满，游戏还在跑
            # 路径可能含中文：读成字节再交给 onnxruntime
            _sessions[kind] = ort.InferenceSession(path.read_bytes(), options, providers=["CPUExecutionProvider"])
        return _sessions[kind]


ANIME_SURE = 0.5   # 照片模型已经找到人时，插画模型的框要过这个分数才算数
PHOTO_SURE = 0.5   # 反过来：指定了插画模型、它找到的不到两个人时，照片模型的框要过这个分数才算数

# 只找到一个人时再细看一遍：两个人紧贴着（拥抱、接吻、一前一后），第二个人的框和第一个重叠多、分数低，平时会被去掉，
# 然后整张图当一个人识别，肢体混成一个。放宽重叠，剩下的弱框里大小和第一个差不多的就算第二个人
# （47 张测试图：漏掉第二个人的 3 张都补上了，31 张单人图没有一张多出人）
CLOSE_IOU = 0.65
CLOSE_SCORE = (0.25, 0.5)   # 弱框的分数：重叠不到 NMS_IOU 的过前者就行，重叠更多的要过后者（多半是同一个人框了两次）
CLOSE_AREA = (0.2, 1.5)     # 弱框面积 / 第一个框面积
# 同一个人被框了两次：小框（脸和肩）几乎整个在大框里、头顶齐、左右也居中，只留大的
TWICE_INSIDE, TWICE_TOP, TWICE_SIDE = 0.95, 0.03, 0.15


def unload() -> None:
    """释放检测模型（与姿势模型一起按释放策略卸载）。"""
    with _lock:
        _sessions.clear()


def _letterbox(rgb: np.ndarray) -> tuple[np.ndarray, float, int, int]:
    import cv2

    h, w = rgb.shape[:2]
    r = SIZE / max(h, w)
    nw, nh = max(1, round(w * r)), max(1, round(h * r))
    canvas = np.full((SIZE, SIZE, 3), 114, np.uint8)
    left, top = (SIZE - nw) // 2, (SIZE - nh) // 2
    canvas[top:top + nh, left:left + nw] = cv2.resize(rgb, (nw, nh), interpolation=cv2.INTER_LINEAR)
    return canvas.transpose(2, 0, 1)[None].astype(np.float32) / 255, r, left, top


def _nms(boxes: np.ndarray, scores: np.ndarray, iou: float) -> list[int]:
    order = scores.argsort()[::-1]
    area = (boxes[:, 2] - boxes[:, 0]) * (boxes[:, 3] - boxes[:, 1])
    keep = []
    while order.size:
        i = order[0]
        keep.append(int(i))
        x1 = np.maximum(boxes[i, 0], boxes[order[1:], 0])
        y1 = np.maximum(boxes[i, 1], boxes[order[1:], 1])
        x2 = np.minimum(boxes[i, 2], boxes[order[1:], 2])
        y2 = np.minimum(boxes[i, 3], boxes[order[1:], 3])
        inter = np.clip(x2 - x1, 0, None) * np.clip(y2 - y1, 0, None)
        order = order[1:][inter / (area[i] + area[order[1:]] - inter + 1e-9) <= iou]
    return keep


def _overlap(a, b) -> tuple[float, float]:
    """(交集 / 并集, 交集 / 小框面积)。"""
    inter = max(0.0, min(a[2], b[2]) - max(a[0], b[0])) * max(0.0, min(a[3], b[3]) - max(a[1], b[1]))
    sa, sb = ((x[2] - x[0]) * (x[3] - x[1]) for x in (a, b))
    return inter / (sa + sb - inter + 1e-9), inter / (min(sa, sb) + 1e-9)


def _drop_twice(people: list[dict]) -> list[dict]:
    """去掉同一个人的第二个框（只框了脸和肩的小框）。"""
    def inside(small, big) -> bool:
        a, b = small["bbox"], big["bbox"]
        w, h = b[2] - b[0], b[3] - b[1]
        return ((a[2] - a[0]) * (a[3] - a[1]) < w * h and _overlap(a, b)[1] >= TWICE_INSIDE and abs(a[1] - b[1]) <= TWICE_TOP * h
                and abs(a[0] + a[2] - b[0] - b[2]) / 2 <= TWICE_SIDE * w)

    return [p for p in people if not any(q is not p and inside(p, q) for q in people)]


def _second_person(rgb: np.ndarray, first: dict, kinds) -> dict | None:
    """只找到一个人时，找紧贴着的第二个人（见 CLOSE_*）；先看插画模型，它对贴在一起的人分得开。"""
    x1, y1, x2, y2 = first["bbox"]
    size = (x2 - x1) * (y2 - y1)
    for kind in kinds:
        near = []
        for p in _detect(rgb, kind, CLOSE_IOU, CLOSE_SCORE[0]):
            b = p["bbox"]
            area = (b[2] - b[0]) * (b[3] - b[1]) / size
            iou = _overlap(b, first["bbox"])[0]
            if CLOSE_AREA[0] <= area <= CLOSE_AREA[1] and (iou <= NMS_IOU or iou <= CLOSE_IOU and p["score"] >= CLOSE_SCORE[1]):
                near.append(p)
        if near:
            return max(near, key=lambda p: p["score"])
    return None


def _detect(rgb: np.ndarray, kind: str, iou: float = NMS_IOU, threshold: float | None = None) -> list[dict]:
    spec = DETECTORS[kind]
    session = _session(kind)
    x, r, left, top = _letterbox(rgb)
    out = session.run(None, {session.get_inputs()[0].name: x})[0][0]   # (4 + 类别数, 候选数)
    scores = out[4 + spec.person_class]
    keep = scores >= (spec.threshold if threshold is None else threshold)
    cx, cy, bw, bh = out[:4, keep]
    h, w = rgb.shape[:2]
    boxes = np.stack([(cx - bw / 2 - left) / r, (cy - bh / 2 - top) / r,
                      (cx + bw / 2 - left) / r, (cy + bh / 2 - top) / r], axis=1)
    boxes = np.clip(boxes, 0, [w, h, w, h])
    scores = scores[keep]
    people = []
    for i in _nms(boxes, scores, iou):
        b = boxes[i]
        if min(b[2] - b[0], b[3] - b[1]) >= MIN_SIDE:
            people.append({"bbox": [round(float(v), 1) for v in b], "score": round(float(scores[i]), 3), "source": kind})
    return people


def detect(rgb: np.ndarray, kind: str = "auto") -> dict:
    """返回 {"people": [...], "kind": 实际用的模型, "elapsedMs": ...}。人物按框的中心从左到右编号。"""
    if kind not in KINDS:
        raise ValueError(kind)
    t0 = time.perf_counter()
    used = "photo" if kind == "auto" else kind
    people = _detect(rgb, used)
    first = None   # 只找到这一个人，再细看有没有紧贴着的第二个
    if kind == "auto" and len(people) < 2 and available()["anime"]:
        # 照片模型在插画里常漏人：贴在一起的两个人只框出一个。插画模型很有把握地找到更多人时用它的
        # （47 张测试图：两人插画 1 → 2；真人单人照里它多框的都不到 0.5 分）
        drawn = _detect(rgb, "anime")
        sure = [p for p in drawn if p["score"] >= ANIME_SURE]
        if not people:
            used, people = "anime", drawn
        elif len(sure) > len(people):
            used, people = "anime", sure
    elif kind == "anime" and len(people) < 2 and available()["photo"]:
        # 选了插画又拿来认真人照：插画模型对真人双人照常只找到一个
        real = _drop_twice([p for p in _detect(rgb, "photo") if p["score"] >= PHOTO_SURE])
        if len(real) > len(people):
            used, people = "photo", real
        elif len(real) == 1:   # 都只找到一个：下面从照片模型的框起找第二个人（那套条件是按它的框定的，用插画模型的框会把一个人认成两个）
            first = real[0]
    people = _drop_twice(people)
    if kind == "auto" and len(people) == 1:
        first = people[0]
    if first is not None and (other := _second_person(rgb, first, [k for k in ("anime", "photo") if available()[k]])):
        people = [first, other]
    people.sort(key=lambda p: (p["bbox"][0] + p["bbox"][2]) / 2)
    return {"people": people, "kind": used, "elapsedMs": round((time.perf_counter() - t0) * 1000, 1)}
