"""照片提示：哪条肢体在照片里看不见（depth.unseen_limbs）、可能没扶正（tuning.hints）。用合成的身体和深度，不需要模型。"""
import sys
import unittest
from pathlib import Path

import numpy as np
from scipy.spatial.transform import Rotation as R

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from posegraph import depth, tuning
from posegraph.retarget.ffxiv import load_mhr_rest

NAMES, REST, _ = load_mhr_rest()
SIZE, FOCAL = (300, 400), 400.0


def tube(p, q, r=0.045, n=10, rings=12):
    """两点之间的封闭圆柱（法线朝外）。"""
    d = (q - p) / np.linalg.norm(q - p)
    a = np.cross(d, [0.3, 0.5, 0.8]); a /= np.linalg.norm(a)
    b = np.cross(d, a)
    ang = np.linspace(0, 2 * np.pi, n, endpoint=False)
    circle = r * (np.cos(ang)[:, None] * a + np.sin(ang)[:, None] * b)
    v = np.concatenate([p + (q - p) * t + circle for t in np.linspace(0, 1, rings)] + [[p], [q]])
    f = [t for k in range(rings - 1) for i in range(n) for j in [(i + 1) % n]
         for t in ((k * n + i, k * n + j, (k + 1) * n + i), (k * n + j, (k + 1) * n + j, (k + 1) * n + i))]
    top = (rings - 1) * n
    f += [t for i in range(n) for j in [(i + 1) % n] for t in ((len(v) - 2, j, i), (len(v) - 1, top + i, top + j))]
    return v, np.array(f)


def body():
    """静止姿势的管子人：模型系（y 上）的顶点、三角形。"""
    vs, fs, k = [], [], 0
    for name, a, b in depth._SEGMENTS:
        v, f = tube(REST[NAMES.index(a)], REST[NAMES.index(b)], 0.1 if name == "" and "arm" not in a and "leg" not in a else 0.045)
        vs.append(v); fs.append(f + k); k += len(v)
    return np.concatenate(vs), np.concatenate(fs)


V, F = body()
TO_CAM = lambda p, shift=(0, 0): np.asarray(p) * [1, -1, -1] - np.r_[REST[NAMES.index("root")] * [1, -1, -1]] + [shift[0], shift[1], 3.2]


def states(edit=None, shift=(0, 0)):
    """按这个人自己画照片深度（背景 6m），edit 改照片深度，再判断四条肢体。"""
    mesh = TO_CAM(V, shift)
    z = depth.mesh_depth(mesh, F, FOCAL, SIZE)
    z = np.where(np.isfinite(z), z, 6.0)
    if edit:
        edit(z, mesh)
    photo = depth.PhotoDepth(FOCAL, z / 1.7, None, np.ones_like(z, bool))   # 照片深度的尺度和网格不一样
    out = depth.unseen_limbs([mesh], [TO_CAM(REST, shift)], [V], [REST], NAMES, photo, 1.7, F, SIZE)
    return dict(zip(depth.LIMBS, out[0]))


def pixels(mesh, joints, pad):
    uv = depth._project(TO_CAM(REST[[NAMES.index(j) for j in joints]]), FOCAL, SIZE)
    (x0, y0), (x1, y1) = uv.min(0) - pad, uv.max(0) + pad
    return slice(max(0, int(y0)), int(y1)), slice(max(0, int(x0)), int(x1))


class UnseenLimbTests(unittest.TestCase):
    def test_fully_visible_person_has_no_hint(self):
        self.assertEqual(set(states().values()), {depth.SEEN})

    def test_leg_behind_something_is_hidden(self):
        def box(z, mesh):   # 一个箱子挡住右小腿和右脚
            z[pixels(mesh, ("r_lowleg", "r_foot", "r_ball"), 25)] = 2.0
        got = states(box)
        self.assertEqual(got["r_leg"], depth.HIDDEN)
        self.assertEqual({got["l_arm"], got["r_arm"]}, {depth.SEEN})

    def test_visible_leg_at_a_wrong_distance_is_not_hidden(self):
        # 俯拍时识别的腿常比照片远十几厘米：轮廓外面深度突然变远，说明腿就在那里
        def nearer(z, mesh):
            y, x = pixels(mesh, ("r_lowleg", "r_foot", "r_ball"), 12)
            part = z[y, x]
            part[part < 5] -= 0.35
        self.assertEqual(states(nearer)["r_leg"], depth.SEEN)

    def test_legs_outside_the_picture(self):
        got = states(shift=(0, 1.3))
        self.assertEqual({got["l_leg"], got["r_leg"]}, {depth.OUT_OF_FRAME})
        self.assertEqual({got["l_arm"], got["r_arm"]}, {depth.SEEN})


class UnseenHandTests(unittest.TestCase):
    def hands(self, edit=None, shift=(0, 0)):
        mesh = TO_CAM(V, shift)
        z = depth.mesh_depth(mesh, F, FOCAL, SIZE)
        z = np.where(np.isfinite(z), z, 6.0)
        if edit:
            edit(z, mesh)
        photo = depth.PhotoDepth(FOCAL, z / 1.7, None, np.ones_like(z, bool))
        out = depth.unseen_limbs([mesh], [TO_CAM(REST, shift)], [V], [REST], NAMES, photo, 1.7, F, SIZE)[0]
        self.assertEqual(len(out), len(depth.LIMBS) + len(depth.HANDS))
        return out

    def test_hand_behind_something_while_the_arm_is_seen(self):
        self.assertEqual(self.hands()[4:].tolist(), [depth.SEEN, depth.SEEN])
        def box(z, mesh):   # 只挡住右手
            z[pixels(mesh, ("r_middle1", "r_middle3", "r_index3", "r_pinky3"), 12)] = 2.0
        out = self.hands(box)
        self.assertEqual(out[:4].tolist(), [depth.SEEN] * 4)
        self.assertEqual(out[4:].tolist(), [depth.SEEN, depth.HIDDEN])

    def test_hint_text_and_old_caches(self):
        human = {"joint_coords": REST * [1, -1, -1], "cam_t": np.array([0, 0, 3.0]), "focal_length": 2000.0}
        def kinds(limbs):
            return [(h["kind"], h["message"]) for h in tuning.hints({**human, "limbs": np.array(limbs)}, Pose(0), tuning.RetargetParams())
                    if h["kind"] != "tilt"]
        self.assertEqual(kinds([0, 0, 0, 0]), [])            # 0.10.0 的缓存：没有手
        self.assertEqual(kinds([0, 0, 0, 0, 0, 0]), [])
        (kind, text), = kinds([0, 0, 0, 0, 0, 1])
        self.assertEqual(kind, "hand")
        self.assertIn("右手", text)
        (_, text), = kinds([0, 0, 0, 0, 2, 1])
        self.assertIn("两只手", text)


class Pose:   # tuning.hints 只用到这几个字段
    def __init__(self, lean, upright=None):
        up = R.from_euler("x", lean, degrees=True).apply([0, 0.5, 0])
        self.all_positions = {"j_kubi": np.array([0, 1.0, 0]) + up, "j_asi_a_l": np.array([0.1, 1, 0]), "j_asi_a_r": np.array([-0.1, 1, 0])}
        self.upright_rotation = None if upright is None else R.from_euler("x", upright, degrees=True).as_quat()


class HintTests(unittest.TestCase):
    def kinds(self, human, pose, **params):
        return [(h["kind"], h["bone"]) for h in tuning.hints(human, pose, tuning.RetargetParams(**params))]

    def test_limb_hints(self):
        human = {**self.person(3.0), "limbs": np.array([0, 1, 2, 2], np.float32)}
        self.assertEqual(self.kinds(human, Pose(0)), [("hidden", "j_ude_b_r"), ("out", "j_asi_c_l")])
        self.assertEqual(self.kinds({}, Pose(0)), [])   # 以前的识别缓存没有这个字段
        self.assertEqual(tuning.hints(human, Pose(0), tuning.RetargetParams(), limbs=False), [])

    @staticmethod
    def person(distance):
        return {"joint_coords": TO_CAM(REST) - [0, 0, 3.2], "cam_t": np.array([0, 0, distance]), "focal_length": 1000.0}

    def test_small_hands_hint(self):
        seen = {"limbs": np.zeros(4, np.float32)}
        self.assertEqual(self.kinds({**self.person(3.0), **seen}, Pose(0)), [])
        self.assertEqual(self.kinds({**self.person(9.0), **seen}, Pose(0)), [("small", "j_te_l")])
        hidden = {"limbs": np.array([1, 1, 0, 0], np.float32)}                # 手本来就看不见：只说被挡住
        self.assertEqual([k for k, _ in self.kinds({**self.person(9.0), **hidden}, Pose(0))], ["hidden", "hidden"])

    def test_tilt_hint_and_its_fix(self):
        for lean in (42, -42):
            hint, = tuning.hints({}, Pose(lean), tuning.RetargetParams())
            self.assertEqual((hint["kind"], hint["pitch"]), ("tilt", -lean))

    def test_no_tilt_hint(self):
        floor = {"floor": np.array([0, -1, 0, 1, 1], np.float32)}
        self.assertEqual(self.kinds(floor, Pose(42)), [])                          # 找到了地面，扶正过
        self.assertEqual(self.kinds({}, Pose(42, upright=20)), [])                 # 站姿校正过
        self.assertEqual(self.kinds({}, Pose(42), root_rotation=[-10, 0, 0]), [])  # 用户自己转过
        self.assertEqual(self.kinds({}, Pose(42), upright=False), [])
        self.assertEqual(self.kinds({}, Pose(10)) + self.kinds({}, Pose(85)), [])  # 差不多直着 / 真的躺着


if __name__ == "__main__":
    unittest.main()
