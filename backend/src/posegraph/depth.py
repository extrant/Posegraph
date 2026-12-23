"""
照片的深度（MoGe-2，合并模式识别前先跑一次）。深度不直接改姿势，只帮 SAM 3D Body 识别：
- 镜头：MoGe 估的焦距交给 SAM（cam_int）。手机广角照片 SAM 自己按图片尺寸假设的视场角会差很多
- 修遮罩：几个人的网格叠在同一像素时，这个像素归「网格深度和照片深度最接近」的那个人（交叉处谁在前由深度决定）
- 远近：每个人看得见的那面身体，深度中位数对上照片深度；整个人以镜头为中心等比缩放（照片上的投影不变）
- 地面：不是人的像素里找最大的「朝上」平面（够大、人没沉到下面才算），给合并场景的重力方向和「都在地上」
所有深度都换算到 SAM 网格的尺度上（MoGe 的米和 SAM 按体型推出的米差一个整体比例，按看得见的顶点取中位比）。
"""

from __future__ import annotations

import sys
import threading
from dataclasses import dataclass

import numpy as np

from .config import settings

FLOOR_MAX_TORSO_DEG = 45.0  # 按这块面当地面时，人的躯干（髋 → 肩）离「上」不能超过这么多度（实测站着 2~4°、深蹲约 20°；
                            # 误认的面 43~85°）。弯腰、趴下的人会找不到地面：不扶正总比扶错好
FLOOR_WORSE_DEG = (30.0, 15.0)   # 按这块面扶正后躯干斜过 30°、而且比不扶正还歪 15° 以上，多半是把远处的墙、人连成了一片「地面」
FLOOR_BODY_HEIGHT = 0.8     # 人要「立」在面上：身体最高处离这块面至少这么高（米；深蹲约 0.9m、坐地上也有 0.9m 左右，
                            # 背景布、墙、飞扑时脚边的树丛只有 0.2~0.7m）
FLOOR_MIN_SHARE = 0.015     # 地面至少占这么多像素（低分辨率深度图里地面会缩小；有身体高度、躯干检查兜着，可以放宽）
# 脚不在画面里时没法用脚确认，条件严得多：大片的面、按它扶正后每个人都基本是直的、头离地够高、猜出来的脚也离它不远。
# 游戏里 15 张知道镜头角度的半身截图全部找对（地面差 0~3°），47 张照片和插画没有一张误认
BLIND_MIN_SHARE = 0.15
BLIND_MAX_TORSO_DEG = 12.0
BLIND_BODY = (1.0, 0.75)    # 身体最高处至少高出这么多；最低处最多陷下去这么多（米）
ON_FLOOR = 0.15             # 每个人身体最低处离地面不到这么多（米）算「在地上」
# MoGe 的分辨率（ViT 块数，模型默认最高 3600）。2026-10-29 用 30 张单人照对比 3600 / 1500 / 1200：
# 1200 块时找到的地面和 3600 完全一样，视场角差中位 1.5°、人离镜头的距离差中位 2.7%、关节角度差中位 0.7°；
# 4070 上 0.10 → 0.04 秒，额外显存约 1030 → 350MB
NUM_TOKENS = 1200
MASK_RERUN = 0.05           # 深度修遮罩后，有人的遮罩变了这么多（占他原遮罩的比例）才重跑一遍 SAM

_lock = threading.Lock()
_model = None
_model_device = None


@dataclass
class PhotoDepth:
    focal: float               # 像素焦距（主点取画面中心）
    depth: np.ndarray          # (高, 宽) 米，MoGe 尺度；无效处为 nan
    points: np.ndarray         # (高, 宽, 3) 相机系（x 右、y 下、z 前）
    valid: np.ndarray          # (高, 宽) bool


def available() -> bool:
    try:
        import moge  # noqa: F401
    except ImportError:
        return False
    return settings.moge_model.is_file()


def model_class():
    """MoGe 的模型类。Windows 上的 ROCm 版 PyTorch 没编分布式训练（torch.distributed 里没有 GradBucket），
    moge.model.utils 定义训练用的钩子时在类型标注里用到它，导入就报错；推理用不到，补一个占位。"""
    import torch.distributed

    if not hasattr(torch.distributed, "GradBucket"):
        torch.distributed.GradBucket = type("GradBucket", (), {})
    from moge.model.v2 import MoGeModel

    return MoGeModel


def estimate(rgb: np.ndarray, device: str, focal: float | None = None) -> PhotoDepth:
    """跑 MoGe-2。模型第一次用时加载，换设备时重载；和 SAM 3D Body 一起在 Estimator.unload 时释放（unload）。
    focal：已知的像素焦距（这张图的尺寸下；用户指定或 EXIF）：按它定视角，不让 MoGe 自己猜，深度和点云跟着这个焦距算。"""
    import torch

    if device == "cuda" and sys.platform == "win32" and getattr(torch.version, "hip", None) and hasattr(torch, "backends"):
        torch.backends.cudnn.enabled = False

    global _model, _model_device
    with _lock:
        if _model is None or _model_device != device:
            _model = model_class().from_pretrained(str(settings.moge_model)).to(device).eval()
            _model_device = device
        H, W = rgb.shape[:2]
        fov_x = None if focal is None else float(np.degrees(2 * np.arctan(W / 2 / focal)))
        with torch.no_grad():
            # 半精度只在显卡上快；CPU 上开着会慢几十倍
            out = _model.infer(torch.tensor(rgb / 255.0, dtype=torch.float32, device=device).permute(2, 0, 1),
                               num_tokens=NUM_TOKENS, use_fp16=device != "cpu", fov_x=fov_x)
        K = out["intrinsics"].float().cpu().numpy()
        depth = out["depth"].float().cpu().numpy()
        valid = out["mask"].cpu().numpy().astype(bool) & np.isfinite(depth)
        return PhotoDepth(float(K[1, 1] * H), depth, out["points"].float().cpu().numpy(), valid)


def unload() -> None:
    global _model, _model_device
    with _lock:
        _model = _model_device = None


def camera_intrinsics(focal: float, size: tuple[int, int]):
    """SAM 3D Body 的 cam_int：(1, 3, 3)，fx = fy = 焦距，主点在画面中心（和后端其他地方一致）。"""
    import torch

    w, h = size
    return torch.tensor([[[focal, 0, w / 2], [0, focal, h / 2], [0, 0, 1]]], dtype=torch.float32)


# ---------------------------------------------------------------- 网格投影

def _project(v: np.ndarray, focal: float, size) -> np.ndarray:
    w, h = size
    return np.stack([focal * v[:, 0] / v[:, 2] + w / 2, focal * v[:, 1] / v[:, 2] + h / 2], 1)


def mesh_depth(vertices_cam: np.ndarray, faces: np.ndarray, focal: float, size) -> np.ndarray:
    """网格（相机系，已加 cam_t）光栅化成深度图（远处 / 没覆盖为 inf）。三角形按深度从远到近画。"""
    import cv2

    w, h = size
    uv = _project(vertices_cam, focal, size)
    tz = vertices_cam[faces, 2].mean(1)
    d = np.full((h, w), np.inf, np.float32)
    pts = np.round(uv[faces] * 4).astype(np.int32)
    for t in np.argsort(-tz):
        cv2.fillConvexPoly(d, pts[t], float(tz[t]), lineType=cv2.LINE_8, shift=2)
    return d


def _visible(vertices_cam: np.ndarray, own_depth: np.ndarray, own_mask: np.ndarray, photo: PhotoDepth, size):
    """看得见（不被自己挡住）、落在自己遮罩里、照片深度有效的顶点：(顶点序号, 像素 x, 像素 y)。"""
    w, h = size
    uv = _project(vertices_cam, photo.focal, size)
    ix, iy = uv[:, 0].astype(int), uv[:, 1].astype(int)
    inside = (ix >= 0) & (ix < w) & (iy >= 0) & (iy < h) & (vertices_cam[:, 2] > 0)
    ix, iy = np.clip(ix, 0, w - 1), np.clip(iy, 0, h - 1)
    ok = inside & (vertices_cam[:, 2] <= own_depth[iy, ix] + 0.02) & own_mask[iy, ix] & photo.valid[iy, ix]
    idx = np.nonzero(ok)[0]
    return idx, ix[idx], iy[idx]


def depth_scale(meshes: list[np.ndarray], masks: np.ndarray, photo: PhotoDepth, faces: np.ndarray, size) -> float:
    """照片深度 → SAM 网格尺度的整体比例（看得见的顶点上 网格深度 / 照片深度 的中位数）。"""
    ratios = []
    for v, m in zip(meshes, masks):
        own = mesh_depth(v, faces, photo.focal, size)
        idx, ix, iy = _visible(v[::2], own, m, photo, size)
        ratios.append(v[::2][idx, 2] / photo.depth[iy, ix])
    r = np.concatenate(ratios) if ratios else np.zeros(0)
    return float(np.median(r)) if len(r) else 1.0


def refine_masks(meshes: list[np.ndarray], masks: np.ndarray, photo: PhotoDepth, scale: float, faces: np.ndarray, size) -> np.ndarray:
    """几个人的网格叠在同一像素时，这个像素归网格深度离照片深度最近的人；只动原遮罩并集里的像素。"""
    Z = np.stack([mesh_depth(v, faces, photo.focal, size) for v in meshes])
    covered = np.isfinite(Z)
    err = np.where(covered, np.abs(Z - scale * np.nan_to_num(photo.depth)[None]), np.inf)
    best = err.argmin(0)
    change = masks.any(0) & (covered.sum(0) >= 2) & photo.valid
    out = masks.copy()
    for k in range(len(meshes)):
        out[k][change] = best[change] == k
    return out


def masks_changed(before: np.ndarray, after: np.ndarray, share: float = MASK_RERUN) -> bool:
    """修过的遮罩值不值得重跑 SAM：有一个人变了的像素超过他原遮罩的 share 就算。边缘抖几个像素不重跑。"""
    return any((b ^ a).sum() > share * max(int(b.sum()), 1) for b, a in zip(before, after))


def distance_ratios(meshes: list[np.ndarray], masks: np.ndarray, photo: PhotoDepth, scale: float, faces: np.ndarray, size) -> list[float]:
    """每个人该整体缩放多少，看得见那面身体的深度中位数才对上照片深度（1 = 不动）。"""
    out = []
    for v, m in zip(meshes, masks):
        own = mesh_depth(v, faces, photo.focal, size)
        idx, ix, iy = _visible(v[::2], own, m, photo, size)
        out.append(float(np.median(scale * photo.depth[iy, ix]) / np.median(v[::2][idx, 2])) if len(idx) >= 50 else 1.0)
    return out


# ---------------------------------------------------------------- 地面

# ---------------------------------------------------------------- 哪条胳膊 / 腿在照片里看不见（识别只能靠猜）

LIMBS = ("l_arm", "r_arm", "l_leg", "r_leg")
SEEN, HIDDEN, OUT_OF_FRAME = 0.0, 1.0, 2.0
HANDS = ("l_hand", "r_hand")   # 跟在四条肢体后面：胳膊看得见、手看不见（叉腰藏在背后、伸出画面），手的位置是猜的
HIDDEN_SHARE = 0.7          # 小臂和手（小腿和脚）各有这么多面积看不见，才算这条肢体是猜的：手脚看得见时，中间挡住一截也估得准
HIDDEN_IN_FRONT = (0.15, 0.06)   # 照片在这里比识别的网格近这么多（米；或距离的这个比例，取大的）：前面有别的东西，或者网格
                                 # 埋进了地面 / 别人身体里。照片深度的尺度有百分之几的误差，人越远差得越多
HIDDEN_SIDE = 512           # 在这么大的图上判断
STEEP_VIEW_DEG = 30.0       # 躯干朝镜头方向斜这么多（俯拍 / 仰拍）时，腿的远近误差很大，不拿「前面有东西」当看不见

# 身体分段：（名称, 起点关节, 终点关节）。网格顶点归静止姿势里最近的那一段
_TRUNK = [("", "root", "c_neck"), ("", "c_neck", "c_head"), ("", "l_clavicle", "l_uparm"), ("", "r_clavicle", "r_uparm"),
          ("", "root", "l_upleg"), ("", "root", "r_upleg")]
_LIMB = [("", "uparm", "lowarm"), ("arm", "lowarm", "wrist"), ("hand", "wrist", "middle1"), ("hand", "middle1", "middle3"),
         ("hand", "index1", "index3"), ("hand", "pinky1", "pinky3"), ("hand", "wrist", "thumb2"),
         ("", "upleg", "lowleg"), ("leg", "lowleg", "foot"), ("foot", "foot", "ball")]
_SEGMENTS = _TRUNK + [(f"{s}_{n}" if n else "", f"{s}_{a}", f"{s}_{b}") for s in "lr" for n, a, b in _LIMB]
_EDGE = {"arm": 0.12, "leg": 0.12, "hand": 0.08, "foot": 0.05}   # 边缘外侧比肢体远这么多（米）算有断层


def _vertex_segments(rest_vertices: np.ndarray, rest_joints: np.ndarray, names: list[str]) -> np.ndarray:
    """每个网格顶点属于 _SEGMENTS 的第几段。"""
    dist = []
    for _, a, b in _SEGMENTS:
        p, q = rest_joints[names.index(a)], rest_joints[names.index(b)]
        d = q - p
        t = np.clip((rest_vertices - p) @ d / max(float(d @ d), 1e-9), 0, 1)
        dist.append(np.linalg.norm(rest_vertices - p - t[:, None] * d, axis=1))
    return np.argmin(dist, 0)


def _front_faces(v: np.ndarray, faces: np.ndarray) -> np.ndarray:
    """朝镜头的三角形。网格是封闭的，背面的一定被正面盖住，不用画，省一半时间。"""
    a, b, c = v[faces[:, 0]], v[faces[:, 1]], v[faces[:, 2]]
    return np.einsum("ij,ij->i", np.cross(b - a, c - a), a) < 0


def _unseen(part: np.ndarray, body: np.ndarray, photo_z: np.ndarray, in_frame: np.ndarray, edge: float, steep_leg: bool):
    """一段肢体（part：只画这一段的深度图）里 (出画的比例, 看不见的比例，含出画)。
    前面有东西时再看边缘：往外一点照片深度突然变远，说明照片里真有这么一条肢体，只是识别的远近差了，不算挡住。"""
    import cv2
    from scipy.spatial import cKDTree

    m = np.isfinite(part)
    n = int(m.sum())
    if n == 0:
        return 1.0, 1.0   # 整段都在画布外
    out = m & ~in_frame
    by_self = m & in_frame & (body < part - 0.03)
    front = m & in_frame & ~by_self & (photo_z - part < -np.maximum(HIDDEN_IN_FRONT[0], HIDDEN_IN_FRONT[1] * part))
    hidden = float((out | by_self).sum()) / n
    if front.any() and not steep_leg:
        w = max(3, round(max(in_frame.any(0).sum(), 1) * 0.012))
        grow = lambda r: cv2.dilate(m.astype(np.uint8), np.ones((2 * r + 1, 2 * r + 1), np.uint8)) > 0
        ring = grow(w) & ~grow(w - 1) & in_frame & ~np.isfinite(body)
        fy, fx = np.nonzero(front)
        ry, rx = np.nonzero(ring)
        jump = 0.0
        if len(ry):
            d, j = cKDTree(np.c_[fy, fx]).query(np.c_[ry, rx])
            near = d < 2.5 * w
            if near.sum() > 15:
                jump = float((photo_z[ry[near], rx[near]] - photo_z[fy[j[near]], fx[j[near]]] > edge).mean())
        if jump < 0.5:
            hidden += float(front.sum()) / n
    return float(out.sum()) / n, hidden


def unseen_limbs(meshes: list[np.ndarray], joints: list[np.ndarray], rest_meshes: list[np.ndarray], rest_joints: list[np.ndarray],
                 names: list[str], photo: PhotoDepth, scale: float, faces: np.ndarray, size) -> list[np.ndarray]:
    """
    每个人四条肢体（LIMBS 的顺序）、两只手（HANDS）在照片里看不看得见：SEEN / HIDDEN（被自己、别人或东西挡住）/ OUT_OF_FRAME。
    整条胳膊已经算看不见时，手不再单独算。
    看不见的肢体识别模型只会按常见姿势猜，给用户提示用，不改姿势。
    meshes / joints：相机系（已加 cam_t）；size：photo 的 (宽, 高)；scale：照片深度 → 网格尺度。
    2026-12-22 用 47 张测试图（63 个人）核对：标出 21 条，1 条明显标错（倒立、两腿交叠）。
    2026-12-23 加上手：另外标出 14 只，抽查 7 张图没有标错；手插在裤腰里、识别放到了身体前面的认不出来（盲评 184 题）。
    """
    import cv2

    k = min(1.0, HIDDEN_SIDE / max(size))
    w, h = max(1, round(size[0] * k)), max(1, round(size[1] * k))
    pad = w // 2   # 画布四周加边，出画的部分也算得出来
    canvas = (w + 2 * pad, h + 2 * pad)
    focal = photo.focal * k
    z = cv2.resize(np.where(photo.valid, photo.depth, np.nan).astype(np.float32), (w, h), interpolation=cv2.INTER_NEAREST) * scale
    in_frame = np.pad(np.ones((h, w), bool), pad)
    z = np.pad(z, pad, constant_values=np.nan)
    front = [_front_faces(v, faces) for v in meshes]
    bodies = [mesh_depth(v, faces[f], focal, canvas) for v, f in zip(meshes, front)]
    nearest = np.min(bodies, 0)
    out = []
    for v, j, rv, rj, body, facing in zip(meshes, joints, rest_meshes, rest_joints, bodies, front):
        own = np.isfinite(body) & (body <= nearest) & np.isfinite(z)
        fit = float(np.median(body[own] / z[own])) if own.sum() >= 50 else 1.0   # 每个人再单独对一次尺度
        photo_z = np.where(np.isfinite(z), z * fit, np.where(in_frame, 99.0, np.nan))   # 深度无效的多半是纯色背景、天空：当成很远
        seg = _vertex_segments(rv, rj, names)[faces]
        trunk, middle = j[names.index("c_neck")] - j[names.index("root")], (j[names.index("c_neck")] + j[names.index("root")]) / 2
        steep = abs(trunk @ middle) / (np.linalg.norm(trunk) * np.linalg.norm(middle) + 1e-9) > np.sin(np.radians(STEEP_VIEW_DEG))
        state, hands = [], []
        for limb in LIMBS:
            side, kind = limb.split("_")
            parts = []
            for part in (kind, "hand" if kind == "arm" else "foot"):
                ids = [i for i, s in enumerate(_SEGMENTS) if s[0] == f"{side}_{part}"]
                mine = np.isin(seg, ids).all(1) & facing
                parts.append(_unseen(mesh_depth(v, faces[mine], focal, canvas), body, photo_z, in_frame, _EDGE[part], bool(steep and kind == "leg")))
            state.append(OUT_OF_FRAME if all(p[0] >= 0.5 for p in parts) else
                         HIDDEN if all(p[1] >= HIDDEN_SHARE for p in parts) else SEEN)
            if kind == "arm":
                out_share, unseen = parts[1]
                hands.append(SEEN if state[-1] != SEEN else OUT_OF_FRAME if out_share >= 0.5 else HIDDEN if unseen >= HIDDEN_SHARE else SEEN)
        out.append(np.array(state + hands, np.float32))
    return out


def _planes(sample: np.ndarray, up: np.ndarray, count: int, iters: int, tol: float, rng):
    """依次找最大的几个平面（每找到一个就把它的点去掉），法线都朝镜头这边的「上」。返回 [(法线, d, 内点数)]。"""
    near = lambda q, n, d: np.abs(q @ n + d) < tol * np.maximum(1, q[:, 2] / 3)
    out, rest = [], sample
    for _ in range(count):
        if len(rest) < 300:
            break
        best, plane = 0, None
        for _ in range(iters):
            a, b, c = rest[rng.choice(len(rest), 3, replace=False)]
            n = np.cross(b - a, c - a)
            if np.linalg.norm(n) < 1e-9:
                continue
            n = n / np.linalg.norm(n)
            n = n if n @ up > 0 else -n
            k = int(near(rest, n, -n @ a).sum())
            if k > best:
                best, plane = k, (n, -n @ a)
        if plane is None:
            break
        q = rest[near(rest, *plane)]
        c = q.mean(0)
        n = np.linalg.svd(q - c, full_matrices=False)[2][-1]   # 只要法线：别算 N×N 的 U（内点多时会爆内存）
        n = n if n @ up > 0 else -n
        d = float(-n @ c)
        if d > 0.1:   # 镜头在它上面（法线朝上那一侧）才可能是地面；照片里看得到的墙、背景按「朝上」定向后镜头往往在背面
            out.append((n, d, len(q)))
        rest = rest[~near(rest, n, d)]
    return out


def find_floor(photo: PhotoDepth, people: np.ndarray, feet: list[tuple[int, int]] | None = None,
               torsos: list[np.ndarray] | None = None, bodies: list[np.ndarray] | None = None, scale: float = 1.0,
               iters: int = 400, tol: float = 0.03, samples: int = 60000):
    """
    地面。返回 (法线, d)（相机系、MoGe 尺度，n·p + d = 0，法线朝上）；没有为 None。
    只在看得见脚时找：在不是人的像素里找最大的几个平面，取脚踩着的那个（脚上的点离它最近、而且不到 15cm）——
    俯拍时地面的法线会朝镜头倒过来很多，墙反而更像「朝上」，只看朝向会把墙当成地面。
    再要求人是「立」在这块面上的：按它当地面时躯干离「上」不超过 FLOOR_MAX_TORSO_DEG，身体最高处离它至少
    FLOOR_BODY_HEIGHT（影棚的背景布弯到地上、人贴墙站时，脚边也有一块离脚很近的面，但人是靠在它前面、不是站在它上面）。
    看不见脚（半身照、特写）时很容易把背景墙、衣服、船舷当成地面，把人扳歪 17~68°（2026-10-29 用 30 张单人照对比），
    所以只认 BLIND_* 那几条都满足的面，而且要给 torsos 和 bodies。
    feet：脚（踝 / 脚跟 / 脚尖）在深度图上的像素；torsos：每个人躯干（髋 → 肩）的方向（相机系）；
    bodies：每个人的网格顶点（相机系，和深度图同一尺度），给了才检查身体高度；scale：深度图 → 识别模型的米（depth_scale），
    身体高度按识别模型的尺度量（人的大小它估得准，深度图的绝对尺度每张图偏差不同）。
    """
    P = photo.points
    foot = np.array([P[y, x] for x, y in (feet or []) if photo.valid[y, x] and np.isfinite(P[y, x]).all()])
    blind = len(foot) < 2
    if blind and not (torsos and bodies):
        return None
    valid = photo.valid & ~people.any(0) & np.isfinite(P).all(-1)
    pts = P[valid]
    if len(pts) < 500:
        return None
    rng = np.random.default_rng(0)
    sample = pts[rng.choice(len(pts), min(len(pts), samples), replace=False)]
    up = np.array([0.0, -1.0, 0.0])
    total = P.shape[0] * P.shape[1]
    best = None
    for n, d, k in _planes(sample, up, 4, iters, tol, rng):
        share = k / len(sample) * len(pts) / total
        if blind:
            heights = [(b @ n + d) * scale for b in bodies]
            lean = max(float(np.degrees(np.arccos(np.clip(t @ n / (np.linalg.norm(t) + 1e-9), -1, 1)))) for t in torsos)
            if share >= BLIND_MIN_SHARE and lean <= BLIND_MAX_TORSO_DEG \
                    and min(float(np.percentile(h, 99)) for h in heights) >= BLIND_BODY[0] \
                    and min(float(h.min()) for h in heights) >= -BLIND_BODY[1] and (best is None or share > best[0]):
                best = (share, n, d)
            continue
        dist = float(np.min(np.abs(foot @ n + d)))   # 离得最近的脚点（通常是脚尖）；踝、脚跟的点常落在裤腿上，离地二三十厘米
        tilt = float(np.mean([np.degrees(np.arccos(np.clip(t @ n / (np.linalg.norm(t) + 1e-9), -1, 1))) for t in torsos])) if torsos else 0.0
        level = float(np.mean([np.degrees(np.arccos(np.clip(t @ up / (np.linalg.norm(t) + 1e-9), -1, 1))) for t in torsos])) if torsos else 0.0
        if tilt > FLOOR_WORSE_DEG[0] and tilt > level + FLOOR_WORSE_DEG[1]:
            continue
        tall = max(float(np.percentile(b @ n + d, 99)) for b in bodies) * scale if bodies else FLOOR_BODY_HEIGHT   # 多人时有一个人立在上面就行
        # 脚踩得到、人立得住的平面里取最大的（脚边常有小块台阶、地毯边之类的小平面）
        if share >= FLOOR_MIN_SHARE and dist < 0.15 and tilt < FLOOR_MAX_TORSO_DEG and tall >= FLOOR_BODY_HEIGHT \
                and (best is None or share > best[0]):
            best = (share, n, d)
    return None if best is None else (best[1], best[2])
