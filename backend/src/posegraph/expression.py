"""表情窗口：另一张图只取表情，替换角色现在的表情，身体和头都不动。

和整套识别里的面捕（face.py）不同，这里不跑 SAM：
- 找脸：MediaPipe 先在整张图上找；找不到（全身照里脸只有几十像素，它内部的检测器按 128 像素看整张图）再分块放大重找；
  用户也可以框出脸的范围，只在框里找。
- 每张找到的脸再按脸的大小裁一次、放大到 MediaPipe 合适的尺寸重新识别，同时识别一次水平翻转的图，
  左右对调回来后两次取平均（MediaPipe 对同一张脸的表情系数会抖，单张图平均一次能稳一些）。
- 换算：face_rig.replace，表情挂到角色现在的头上，只输出脸部骨骼。

坐标：关键点、框都是工作图（长边不超过 WORK_MAX_SIDE）的像素；对外的框换回原图像素。
"""

from __future__ import annotations

import threading
import uuid
from collections import OrderedDict
from dataclasses import dataclass, field

import numpy as np
from scipy.spatial.transform import Rotation as R

from . import face, face_geom, face_rig

WORK_MAX_SIDE = 1280
TILE_GRIDS = (2, 3, 4)          # 整张图找不到时依次试 2×2、3×3、4×4 的重叠分块
TILE_OVERLAP = 1.5              # 每块边长 = 图长边 / n × 这个数
TILE_SIDE_PX = 512              # 每块放大到这么大再找
REFINE_TRIES = ((1.4, 384), (1.8, 384), (2.5, 384), (2.5, 256))   # 精修依次试：按脸的外框放大几倍裁剪、放大到多少像素
ASPECT_RANGE = (0.7, 2.5)       # 关键点外框的高 / 宽：超出就是认坏了（压扁成一条），换一种裁法再找
REGION_GROWS = (1.8, 1.2, 3.0)  # 用户框的范围依次放大这么多倍再找（MediaPipe 对难认的脸很挑裁剪大小：要留些边，又不能太小）
SAME_FACE = 0.35                # 两张脸鼻尖距离小于脸宽 × 这个数时算同一张（分块重叠处会重复找到）
FILL_YAW_DEG = 30.0             # 侧过这么多度以上时补全远侧那半张脸
MAX_FACES = 8
MAX_IMAGES = 8


@dataclass
class Face:
    box: list[float]                     # 工作图像素 x1,y1,x2,y2（关键点的外框）
    landmarks: np.ndarray                # 478×3，工作图像素（z 同尺度）
    blendshapes: dict[str, float]
    rotation: np.ndarray | None          # 3×3，标准脸 → 相机（OpenGL），裁剪图视角
    confidence: float
    used: bool
    reason: str
    yaw_deg: float
    pitch_deg: float
    averaged: bool = False               # 原图和翻转图两次都找到、取了平均

    @property
    def width(self) -> float:
        return float(np.ptp(self.landmarks[:468, 0]))

    def to_json(self, scale: float) -> dict:
        return {"box": [round(v / scale, 1) for v in self.box], "confidence": round(self.confidence, 3), "used": self.used,
                "reason": self.reason, "yawDeg": round(self.yaw_deg, 1), "pitchDeg": round(self.pitch_deg, 1),
                "averaged": self.averaged}


@dataclass
class Image:
    work: np.ndarray                      # 工作图 RGB
    scale: float                          # 工作图 / 原图
    size: tuple[int, int]                 # 原图（宽, 高）
    faces: list[Face] = field(default_factory=list)


_images: OrderedDict[str, Image] = OrderedDict()
_images_lock = threading.Lock()


def add_image(rgb: np.ndarray) -> tuple[str, Image]:
    h, w = rgb.shape[:2]
    scale = min(1.0, WORK_MAX_SIDE / max(h, w))
    work = rgb
    if scale < 1:
        import cv2

        work = cv2.resize(rgb, (max(1, round(w * scale)), max(1, round(h * scale))), interpolation=cv2.INTER_AREA)
    image = Image(np.ascontiguousarray(work), scale, (w, h))
    iid = uuid.uuid4().hex[:12]
    with _images_lock:
        _images[iid] = image
        while len(_images) > MAX_IMAGES:
            _images.popitem(last=False)
    return iid, image


def get_image(iid: str) -> Image | None:
    with _images_lock:
        image = _images.get(iid)
        if image is not None:
            _images.move_to_end(iid)
        return image


# ---------------------------------------------------------------- 左右镜像

def _swap_name(name: str) -> str:
    if name.endswith("Left"):
        return name[:-4] + "Right"
    if name.endswith("Right"):
        return name[:-5] + "Left"
    return name


def mirror_shapes(shapes: dict[str, float]) -> dict[str, float]:
    """表情系数左右对调（MediaPipe 的 Left = 被拍者自己的左）。"""
    return {_swap_name(k): v for k, v in shapes.items()}


def mirror_landmarks(pts: np.ndarray, width: float) -> np.ndarray:
    """水平翻转图里的关键点 → 原图：x 翻回来，编号按左右对称表对调（翻转图里被拍者的左脸是原图的右脸）。"""
    out = np.asarray(pts, dtype=np.float64).copy()
    out[:, 0] = width - out[:, 0]
    return out[face_geom.mirror_index()[:len(out)]]


_FLIP = np.diag([-1.0, 1.0, 1.0])


def mirror_rotation(rot) -> np.ndarray | None:
    return None if rot is None else _FLIP @ np.asarray(rot, dtype=np.float64) @ _FLIP


# ---------------------------------------------------------------- 找脸

def _zoomed(rgb: np.ndarray, box, side_px: float) -> tuple[np.ndarray, float, int, int]:
    """裁出 box（会被图像边缘截断），放大 / 缩小到长边 side_px。返回 (裁剪图, 缩放, 左, 上)。"""
    import cv2

    h, w = rgb.shape[:2]
    x1, y1 = max(0, int(np.floor(box[0]))), max(0, int(np.floor(box[1])))
    x2, y2 = min(w, int(np.ceil(box[2]))), min(h, int(np.ceil(box[3])))
    crop = rgb[y1:y2, x1:x2]
    if crop.size == 0:
        return crop, 1.0, x1, y1
    zoom = side_px / max(crop.shape[:2])
    crop = cv2.resize(crop, (max(1, round(crop.shape[1] * zoom)), max(1, round(crop.shape[0] * zoom))),
                      interpolation=cv2.INTER_CUBIC if zoom > 1 else cv2.INTER_AREA)
    return np.ascontiguousarray(crop), zoom, x1, y1


Hit = tuple  # (关键点 工作图像素 478×3, 朝向 3×3 或 None, 表情系数)


def _hits(found, zoom: float = 1.0, x0: float = 0.0, y0: float = 0.0) -> list:
    """face._detect 的结果 → [(关键点 工作图像素, 朝向, 表情系数)]。"""
    if found is None:
        return []
    pts, matrices, shapes = found
    out = []
    for i, p in enumerate(pts):
        rot = None
        if matrices:
            m = np.asarray(matrices[i], dtype=np.float64)[:3, :3]
            rot = m / np.linalg.norm(m[:, 0])
        out.append((p / zoom + [x0, y0, 0], rot, shapes[i]))
    return out


def _sane(pts: np.ndarray) -> bool:
    b = _box_of(pts)
    w, h = b[2] - b[0], b[3] - b[1]
    return w > 4 and ASPECT_RANGE[0] <= h / w <= ASPECT_RANGE[1]


def _rough(work: np.ndarray) -> list:
    """粗找：整张图 → 分块。返回各张脸的 (关键点, 朝向, 表情系数)（工作图像素），已去重。"""
    found = [h for h in _hits(face._detect(work, 0.0)) if _sane(h[0])]
    if found:
        return _dedupe(found)
    h, w = work.shape[:2]
    for n in TILE_GRIDS:
        side = max(h, w) / n * TILE_OVERLAP
        step = side / TILE_OVERLAP
        faces = []
        for y in np.arange(0, max(1.0, h - side / 3), step):
            for x in np.arange(0, max(1.0, w - side / 3), step):
                crop, zoom, x0, y0 = _zoomed(work, (x, y, x + side, y + side), TILE_SIDE_PX)
                if min(crop.shape[:2]) < 32:
                    continue
                faces += [h for h in _hits(face._detect(crop, 0.0), zoom, x0, y0) if _sane(h[0])]
        if faces:
            return _dedupe(faces)
    return []


def _dedupe(faces: list) -> list:
    """同一张脸只留最大的一份（按鼻尖距离判断）。"""
    out: list = []
    for f in sorted(faces, key=lambda h: -np.ptp(h[0][:468, 0])):
        p = f[0]
        width = np.ptp(p[:468, 0])
        if all(np.linalg.norm(p[face.NOSE_TIP, :2] - g[0][face.NOSE_TIP, :2]) > SAME_FACE * max(width, np.ptp(g[0][:468, 0])) for g in out):
            out.append(f)
    return out[:MAX_FACES]


def _box_of(pts: np.ndarray) -> list[float]:
    p = np.asarray(pts)[:468, :2]
    return [float(p[:, 0].min()), float(p[:, 1].min()), float(p[:, 0].max()), float(p[:, 1].max())]


def _square(box, grow: float) -> list[float]:
    cx, cy = (box[0] + box[2]) / 2, (box[1] + box[3]) / 2
    side = max(box[2] - box[0], box[3] - box[1]) * grow
    return [cx - side / 2, cy - side / 2, cx + side / 2, cy + side / 2]


def _roll_of(pts: np.ndarray) -> float:
    """两眼外眼角连线的倾斜（度）：歪头时先摆正再找（同 face.analyze）。"""
    r, l = pts[face_geom.EYE["r"]["outer"], :2], pts[face_geom.EYE["l"]["outer"], :2]
    d = l - r
    return float(np.degrees(np.arctan2(d[1], d[0])))


def _detect_at(work: np.ndarray, box, angle: float, flip: bool, near, side_px: int) -> tuple[np.ndarray, np.ndarray | None, dict] | None:
    """在 box 里找脸（放大到 side_px，摆正 angle 度；flip 时找水平翻转的图），返回离 near（工作图像素，None 时取最大）最近、
    形状正常的那张：(关键点 工作图像素, 朝向, 表情系数)，都已换回原图（未翻转）的样子。"""
    crop, zoom, x0, y0 = _zoomed(work, box, side_px)
    if min(crop.shape[:2]) < 16:
        return None
    if flip:
        crop = np.ascontiguousarray(crop[:, ::-1])
    found = face._detect(crop, -angle if flip else angle)
    if found is None:
        return None
    pts, matrices, shapes = found
    if flip:
        pts = [mirror_landmarks(p, crop.shape[1]) for p in pts]
        shapes = [mirror_shapes(s) for s in shapes]
    pts = [p / zoom + [x0, y0, 0] for p in pts]
    ok = [i for i, p in enumerate(pts) if _sane(p)]
    if not ok:
        return None
    pts = [pts[i] for i in ok]
    shapes = [shapes[i] for i in ok]
    matrices = [matrices[i] for i in ok] if matrices else matrices
    if near is None:
        i = int(np.argmax([np.ptp(p[:468, 0]) for p in pts]))
    else:
        i = int(np.argmin([np.linalg.norm(p[face.NOSE_TIP, :2] - near) for p in pts]))
    rot = None
    if matrices:
        m = np.asarray(matrices[i], dtype=np.float64)[:3, :3]
        m = m / np.linalg.norm(m[:, 0])
        a = np.radians(-angle if not flip else angle)
        roll = np.array([[np.cos(a), -np.sin(a), 0], [np.sin(a), np.cos(a), 0], [0, 0, 1]])
        rot = roll @ m
        if flip:
            rot = mirror_rotation(rot)
    return pts[i], rot, shapes[i]


def _refine(work: np.ndarray, box, near, roll: float, fallback=None) -> Face | None:
    """按脸的外框 box 精修一张脸：按 REFINE_TRIES 依次换裁法（歪头时先摆正再不摆正）找，取第一个形状正常的；
    再找一次翻转图，对得上就平均。都找不到时用 fallback（粗找的结果）。"""
    angles = [roll, 0.0] if abs(roll) > face.ROLL_RETRY_DEG else [0.0]
    first, how = None, None
    for margin, side_px in REFINE_TRIES:
        for angle in angles:
            first = _detect_at(work, _square(box, margin), angle, False, near, side_px)
            if first is not None:
                how = (_square(box, margin), angle, side_px)
                break
        if first is not None:
            break
    if first is None:
        if fallback is None:
            return None
        first = fallback
    pts, rot, shapes = first
    nose = pts[face.NOSE_TIP, :2]
    width = float(np.ptp(pts[:468, 0]))
    averaged = False
    second = _detect_at(work, how[0], how[1], True, nose, how[2]) if how is not None else None
    if second is not None and np.linalg.norm(second[0][face.NOSE_TIP, :2] - nose) < SAME_FACE * width:
        pts = (pts + second[0]) / 2
        shapes = {k: (v + second[2].get(k, v)) / 2 for k, v in shapes.items()}
        if rot is not None and second[1] is not None:
            rot = R.from_matrix([rot, second[1]]).mean().as_matrix()
        averaged = True
    yaw, pitch = 0.0, 0.0
    if rot is not None:
        yaw, pitch = face._angles(rot)
    conf, reason = face.score(0.0, 1.0, float(np.ptp(pts[:468, 0])), yaw)
    used = conf >= face.MIN_CONFIDENCE
    return Face(_box_of(pts), pts, shapes, rot, conf, used, "" if used else (reason or "置信度太低"), yaw, pitch, averaged)


def find(image: Image, region: list[float] | None = None) -> list[Face]:
    """找脸。region：用户框出的范围（工作图像素），只在里面找、取最大的一张；不给时找整张图里所有的脸（按脸宽从大到小）。"""
    work = image.work
    if region is not None:
        # 框里的图放大后同样先整块、再分块粗找（框得偏大、偏小、偏位都行），取最大的一张精修；粗找不到再把框当作脸的外框直接精修
        hits = []
        for grow in REGION_GROWS:
            crop, zoom, x0, y0 = _zoomed(work, _square(region, grow), TILE_SIDE_PX)
            hits = [(p / zoom + [x0, y0, 0], rot, shapes) for p, rot, shapes in _rough(crop)] if min(crop.shape[:2]) >= 32 else []
            if hits:
                break
        if hits:
            pts = hits[0][0]
            got = _refine(work, _box_of(pts), pts[face.NOSE_TIP, :2], _roll_of(pts), hits[0])
        else:
            got = _refine(work, _square(region, REGION_GROWS[0] / REFINE_TRIES[0][0]), None, 0.0)
            if got is not None:
                got = _refine(work, got.box, got.landmarks[face.NOSE_TIP, :2], _roll_of(got.landmarks)) or got
        return [got] if got is not None else []
    out = []
    for hit in _rough(work):
        pts = hit[0]
        got = _refine(work, _box_of(pts), pts[face.NOSE_TIP, :2], _roll_of(pts), hit)
        if got is not None:
            out.append(got)
    return sorted(out, key=lambda f: -f.width)


# ---------------------------------------------------------------- 换算

def hidden_side(f: Face) -> str | None:
    """侧过去 FILL_YAW_DEG 以上时远侧那半张脸（'l' / 'r'，被拍者自己的左 / 右）。"""
    if f.rotation is None or abs(f.yaw_deg) < FILL_YAW_DEG:
        return None
    vis = face_rig._eye_visibility(f.rotation)
    return "l" if vis["l"] < vis["r"] else "r"


def fill_shapes(shapes: dict[str, float], side: str) -> dict[str, float]:
    """看不清的那半边的表情系数照看得见的那半边（视线系数除外：两眼看同一个方向时左右眼的 In / Out 是反的，视线另按可见程度加权）。"""
    hidden, visible = ("Left", "Right") if side == "l" else ("Right", "Left")
    out = dict(shapes)
    for k, v in shapes.items():
        if k.endswith(visible) and not k.startswith("eyeLook"):
            out[k[:-len(visible)] + hidden] = v
    return out


def solve(f: Face, race: str, reference, strength: float = 1.0, gains: dict | None = None,
          keep: set[str] | frozenset = frozenset(), mirror: bool = False, symmetry: bool = True) -> tuple[dict, dict]:
    """f 的表情换成角色 reference（Brio 姿势）的脸部骨骼。返回 (骨骼, 说明)；用不了时骨骼为空、说明里有 reason / needsDump。
    mirror：左右翻转（自拍、镜像照片）；symmetry：侧脸时按看得见的半张脸补全另一半。"""
    if reference is None or reference.get("j_kao") is None:
        return {}, {"reason": "读不到角色现在的头部姿势（Brio 姿势里没有 j_kao）"}
    if not face_rig.available(race):
        return {}, {"needsDump": True, "reason": "还没有游戏表情数据：在游戏里输入 /posegraph facedump 导出一次"}
    sk = face_rig.match(race, reference)
    if sk is None:
        return {}, {"needsDump": True, "reason": "还没有游戏表情数据：在游戏里输入 /posegraph facedump 导出一次"}
    shapes = dict(f.blendshapes)
    fill = hidden_side(f) if symmetry else None
    if fill is not None:
        shapes = fill_shapes(shapes, fill)
    if mirror:
        shapes = mirror_shapes(shapes)
    m = face_rig.measure(f.landmarks, f.rotation, fill, mirror)
    bones = face_rig.replace(sk, m, reference, strength, shapes, gains, set(keep))
    return bones, {"skeleton": sk.name, "channels": face_rig.summary(m, shapes) if m else {}, "filled": fill}
