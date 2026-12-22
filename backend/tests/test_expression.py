"""表情窗口（expression.py + face_rig.replace）：另一张图只取表情，只写脸部骨骼，身体和头不动。
面部骨架用 test_face_rig 里合成的小骨架；需要 MediaPipe 标准脸的测试在没有 face_landmarker.task 时跳过。"""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np
from scipy.spatial.transform import Rotation as R

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from posegraph import expression, face_geom, face_rig  # noqa: E402
from posegraph.config import settings  # noqa: E402
from posegraph.retarget.brio_pose import BrioPose  # noqa: E402
from test_face_rig import BONES, neutral_measures, pose_from, write_dump  # noqa: E402

HAS_CANONICAL = settings.face_model.is_file()


def model_of(pose: BrioPose, bone: str):
    t = pose.get(bone)
    return t.position, t.rotation


class ReplaceTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        write_dump(Path(self.dir.name), "c0101_f0002", 1.0)
        self.saved = settings.face_dump_dir
        object.__setattr__(settings, "face_dump_dir", Path(self.dir.name))
        face_rig._load.cache_clear()
        self.ref = pose_from(1.0)
        self.sk = face_rig.match("c0101", self.ref)

    def tearDown(self):
        object.__setattr__(settings, "face_dump_dir", self.saved)
        face_rig._load.cache_clear()
        self.dir.cleanup()

    def test_current_locals_round_trip(self):
        t, q = face_rig.current_locals(self.sk, self.ref)
        head = self.ref.get("j_kao")
        model = face_rig.to_model(self.sk, t, q, self.sk.ref_s, (head.position, head.rotation, head.scale))
        for b, (p, rot, _) in model.items():
            want_p, want_q = model_of(self.ref, b)
            np.testing.assert_allclose(p, want_p, atol=1e-9)
            self.assertLess((R.from_quat(rot) * R.from_quat(want_q).inv()).magnitude(), 1e-9)

    def test_keeping_every_group_writes_nothing(self):
        out = face_rig.replace(self.sk, neutral_measures(eye_open_l=0.0, eye_open_r=0.0, jaw_open=1.0), self.ref,
                               keep=set(face_rig.FACE_GROUPS))
        self.assertEqual(out, {})

    def test_only_face_bones_and_only_replaced_groups(self):
        closed = neutral_measures(eye_open_l=0.0, eye_open_r=0.0, jaw_open=1.0)
        out = face_rig.replace(self.sk, closed, self.ref, keep={"brows", "mouth", "jaw", "gaze"})
        self.assertTrue(out)
        self.assertNotIn("j_kao", out)
        self.assertTrue(all(b.startswith("j_f_") for b in out))
        self.assertEqual({face_rig.bone_group(b) for b in out}, {"eyes"})
        # 换掉的眼睑闭上了（绕局部 z 负转），缩放沿用角色现在的值
        lid = out["j_f_mabup_01_l"]
        np.testing.assert_allclose(lid[2], self.ref.get("j_f_mabup_01_l").scale)
        self.assertGreater((R.from_quat(lid[1]) * R.from_quat(model_of(self.ref, "j_f_mabup_01_l")[1]).inv()).magnitude(), np.radians(5))

    def test_kept_child_follows_replaced_parent(self):
        # 只换下巴、保留嘴：挂在下巴下的下唇跟着下巴走（相对下巴不变），照样要写
        out = face_rig.replace(self.sk, neutral_measures(jaw_open=1.0), self.ref, keep={"eyes", "brows", "mouth", "gaze"})
        self.assertIn("j_f_ago", out)
        self.assertIn("j_f_dlip_01_l", out)
        rel = lambda jaw, lip: R.from_quat(jaw[1]).inv().apply(np.asarray(lip[0]) - jaw[0])
        np.testing.assert_allclose(rel(out["j_f_ago"], out["j_f_dlip_01_l"]),
                                   rel(model_of(self.ref, "j_f_ago"), model_of(self.ref, "j_f_dlip_01_l")), atol=1e-9)

    def test_bone_groups(self):
        self.assertEqual(face_rig.bone_group("j_f_eye_l"), "gaze")
        self.assertEqual(face_rig.bone_group("j_f_eyeprm_01_l"), "eyes")
        self.assertEqual(face_rig.bone_group("j_f_mabup_02out_r"), "eyes")
        self.assertEqual(face_rig.bone_group("j_f_mmayu_l"), "brows")
        self.assertEqual(face_rig.bone_group("j_f_dmiken_r"), "brows")
        self.assertEqual(face_rig.bone_group("j_f_dago"), "jaw")
        self.assertEqual(face_rig.bone_group("j_f_bero_02"), "jaw")
        self.assertEqual(face_rig.bone_group("j_f_dlip_01_l"), "mouth")
        self.assertEqual(face_rig.bone_group("j_f_dmemoto_l"), "mouth")
        self.assertIsNone(face_rig.bone_group("j_f_face"))
        self.assertIsNone(face_rig.bone_group("j_f_noanim_eyesize_l"))
        self.assertIsNone(face_rig.bone_group("j_kao"))


class ShapesTest(unittest.TestCase):
    def test_mirror_shapes_swaps_left_and_right(self):
        self.assertEqual(expression.mirror_shapes({"eyeBlinkLeft": 0.9, "eyeBlinkRight": 0.1, "jawOpen": 0.4}),
                         {"eyeBlinkRight": 0.9, "eyeBlinkLeft": 0.1, "jawOpen": 0.4})

    def test_fill_shapes_copies_visible_side_but_not_gaze(self):
        out = expression.fill_shapes({"eyeBlinkLeft": 0.9, "eyeBlinkRight": 0.1, "eyeLookInLeft": 0.5, "eyeLookInRight": 0.0}, "r")
        self.assertEqual(out["eyeBlinkRight"], 0.9)
        self.assertEqual(out["eyeLookInRight"], 0.0)


@unittest.skipUnless(HAS_CANONICAL, "没有 face_landmarker.task")
class SymmetryTest(unittest.TestCase):
    def setUp(self):
        rng = np.random.default_rng(3)
        self.aligned = face_geom.neutral() + rng.normal(0, 0.15, (468, 3))

    def test_mirror_index_is_an_involution_and_pairs_left_with_right(self):
        m = face_geom.mirror_index()
        np.testing.assert_array_equal(m[m], np.arange(len(m)))
        self.assertEqual(m[face_geom.EYE["l"]["outer"]], face_geom.EYE["r"]["outer"])
        self.assertEqual(m[face_geom.CORNER["l"]], face_geom.CORNER["r"])
        self.assertEqual(m[468], 473)

    def test_mirror_expression_swaps_every_measure(self):
        a = face_geom.measure(self.aligned)
        b = face_geom.measure(face_geom.mirror_expression(self.aligned))
        for k, v in a.items():
            if k.endswith(("_l", "_r")):
                other = k[:-1] + ("r" if k.endswith("_l") else "l")
                # 睁眼是比例（除以中性脸的眼高）：中性脸左右眼高差一点点，其余都是位移，严格相等
                self.assertAlmostEqual(v, b[other], delta=5e-3 if k.startswith("eye_open") else 1e-6, msg=k)
            elif k in ("mouth_side", "jaw_side"):
                self.assertAlmostEqual(v, -b[k], places=6, msg=k)

    def test_fill_half_makes_the_hidden_side_match_the_visible_one(self):
        m = face_geom.measure(face_geom.fill_half(self.aligned, "l"))
        orig = face_geom.measure(self.aligned)
        for key in ("brow_inner", "corner_up", "corner_out", "lower_lid"):
            self.assertAlmostEqual(m[f"{key}_l"], orig[f"{key}_r"], places=6, msg=key)
            self.assertAlmostEqual(m[f"{key}_r"], orig[f"{key}_r"], places=6, msg=key)


@unittest.skipUnless(HAS_CANONICAL, "没有 face_landmarker.task")
class ApiTest(unittest.TestCase):
    """接口接线：找脸用假的（不跑 MediaPipe），换算走真的。"""

    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        write_dump(Path(self.dir.name), "c0101_f0002", 1.0)
        self.saved = settings.face_dump_dir
        object.__setattr__(settings, "face_dump_dir", Path(self.dir.name))
        face_rig._load.cache_clear()

    def tearDown(self):
        object.__setattr__(settings, "face_dump_dir", self.saved)
        face_rig._load.cache_clear()
        self.dir.cleanup()

    @staticmethod
    def fake_face() -> expression.Face:
        n = face_geom.neutral()
        pts = np.c_[n[:, 0] * 10 + 300, -n[:, 1] * 10 + 300, -n[:, 2] * 10]
        pts = np.r_[pts, np.tile(pts[1], (10, 1))]
        return expression.Face(expression._box_of(pts), pts, {"eyeBlinkLeft": 0.95, "eyeBlinkRight": 0.95}, np.eye(3),
                               1.0, True, "", 0.0, 0.0)

    def test_detect_then_solve_returns_only_face_bones(self):
        from fastapi.testclient import TestClient

        from posegraph import app as service

        image = np.zeros((600, 800, 3), np.uint8)
        with patch.object(service, "_decode", return_value=image), patch("posegraph.face.available", return_value=True), \
                patch.object(expression, "find", return_value=[self.fake_face()]), TestClient(service.app) as client:
            found = client.post("/expression/images", content=b"x").json()
            self.assertEqual(found["imageSize"], [800, 600])
            self.assertEqual(len(found["faces"]), 1)
            ref = pose_from(1.0).dumps()
            body = client.post(f"/expression/images/{found['imageId']}/solve",
                               json={"face": 0, "reference": ref, "race": "c0101", "keep": ["gaze"]}).json()
            self.assertTrue(body["applied"], body)
            pose = json.loads(body["pose"])
            self.assertTrue(pose["Bones"])
            self.assertTrue(all(b.startswith("j_f_") for b in pose["Bones"]))
            self.assertNotIn("j_f_eye_l", pose["Bones"])    # 视线保留：眼球没写
            self.assertEqual(sorted(pose["Bones"]), body["bones"])
            # 分项全选「不换」：照样算成功，骨骼为空（插件据此把套过的骨骼放回原样）
            none = client.post(f"/expression/images/{found['imageId']}/solve",
                               json={"face": 0, "reference": ref, "race": "c0101",
                                     "keep": ["eyes", "brows", "mouth", "jaw", "gaze"]}).json()
            self.assertTrue(none["applied"], none)
            self.assertEqual(none["bones"], [])
            self.assertEqual(json.loads(none["pose"])["Bones"], {})
            missing = client.post(f"/expression/images/{found['imageId']}/solve", json={"face": 3, "reference": ref})
            self.assertEqual(missing.status_code, 400)
            self.assertEqual(client.post("/expression/images/nope/solve", json={"face": 0, "reference": ref}).status_code, 404)
            self.assertEqual(client.post(f"/expression/images/{found['imageId']}/detect?region=1,2").status_code, 400)


if __name__ == "__main__":
    unittest.main()
