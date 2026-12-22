"""肩辅助骨 n_hkata：线性规则 + 按上臂转动查表的修正（retarget/data/shoulder_helper.json）。"""
import re
import sys
import unittest
from pathlib import Path

import numpy as np
from scipy.spatial.transform import Rotation as R

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from posegraph.retarget import ffxiv

SOURCE = Path(__file__).resolve().parents[2] / "Posegraph" / "Editor" / "ShoulderHelper.cs"


class ShoulderHelperTests(unittest.TestCase):
    def test_right_side_mirrors_left(self):
        for v in np.random.default_rng(1).normal(size=(20, 3)):
            left = ffxiv._shoulder_extra(R.from_rotvec(v), "l")
            self.assertAlmostEqual(ffxiv._shoulder_extra(R.from_rotvec(v * [-1, -1, 1]), "r"), -left, places=9)

    def test_smooth(self):
        """转动差一点点，修正也只差一点点；四元数正负号不影响。"""
        for v in np.random.default_rng(2).normal(size=(50, 3)):
            a = ffxiv._shoulder_extra(R.from_rotvec(v), "l")
            b = ffxiv._shoulder_extra(R.from_rotvec(v) * R.from_rotvec([0.01, 0, 0]), "l")
            self.assertLess(abs(a - b), 0.06)
            self.assertAlmostEqual(ffxiv._shoulder_extra(R.from_quat(-R.from_rotvec(v).as_quat()), "l"), a, places=9)

    def test_plugin_uses_the_same_table(self):
        if not SOURCE.is_file():
            self.skipTest("一键包里没有插件源码")
        text = SOURCE.read_text(encoding="utf-8")
        rows = [[float(x) for x in m.replace("f", "").split(",")] for m in re.findall(r"^\s+\(([-0-9.ef, ]+)\),", text, re.M)]
        centers, weights, width = ffxiv._shoulder_table()
        np.testing.assert_allclose(np.array(rows), np.c_[centers, weights])
        self.assertIn(f"Width = {width:g}f", text)


if __name__ == "__main__":
    unittest.main()
