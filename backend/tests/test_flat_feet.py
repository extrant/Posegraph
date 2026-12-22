"""踩地的脚放平（retarget/ffxiv.py 的 _flatten_planted_feet）：只放平脚底朝地的脚。"""

import sys
import unittest
from pathlib import Path

import numpy as np
from scipy.spatial.transform import Rotation as R

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from posegraph.retarget import ffxiv


class FlatFeetTests(unittest.TestCase):
    def setUp(self):
        self.sk = ffxiv.load_ffxiv_skeleton("c0101")
        self.G, self.P = ffxiv.forward_kinematics(self.sk)
        self.d, e = self.sk.index("j_asi_d_l"), self.sk.index("j_asi_e_l")
        self.axis = self.P[e] - self.P[self.d]
        self.axis /= np.linalg.norm(self.axis)

    def _turned(self, rotation: R) -> float:
        """左脚按 rotation 转过之后再放平：脚又被转了多少度。"""
        rot = list(self.G)
        for i in ffxiv._subtree(self.sk, self.d):
            rot[i] = rotation * self.G[i]
        G, P = ffxiv.forward_kinematics(self.sk, rot)
        out = ffxiv._flatten_planted_feet(self.sk, G, P, list(rot))
        return float(np.degrees((G[self.d].inv() * out[self.d]).magnitude()))

    def test_tilted_planted_foot_is_flattened(self):
        self.assertAlmostEqual(self._turned(R.from_rotvec(self.axis * np.radians(20))), 20, delta=1)

    def test_flattening_fades_instead_of_switching(self):
        """脚底朝向慢慢变化时，放平的量也慢慢变：视频里不会一帧平一帧不平。"""
        left = [d - self._turned(R.from_rotvec(self.axis * np.radians(d))) for d in range(30, 70)]
        self.assertLess(np.abs(np.diff(left)).max(), 12)

    def test_instep_on_the_ground_is_left_alone(self):
        """跪坐、俯卧：脚背贴地、脚底朝上，脚也在最低处，不能拧转半圈。"""
        for degrees in (180, 120, 80):
            self.assertLess(self._turned(R.from_rotvec(self.axis * np.radians(degrees))), 0.01, degrees)


if __name__ == "__main__":
    unittest.main()
