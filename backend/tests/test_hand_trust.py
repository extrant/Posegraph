"""手部模型结果的可信程度：渐变，不在门槛上来回跳。"""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
try:
    import torch
    from posegraph.estimators import sam3d_fast
except ImportError:
    torch = None


@unittest.skipIf(torch is None, "没有 torch")
class HandTrustTests(unittest.TestCase):
    def test_ends_and_middle(self):
        for full, none in (sam3d_fast.WRIST_ANGLE, sam3d_fast.FINGER_ANGLE, sam3d_fast.HAND_SIZE[::-1],
                           sam3d_fast.HAND_INSIDE, sam3d_fast.WRIST_SHIFT):
            beyond = none + (none - full)
            got = sam3d_fast._trust(torch.tensor([2 * full - none, full, (full + none) / 2, none, beyond]), full, none)
            for a, b in zip(got.tolist(), (1, 1, 0.5, 0, 0)):
                self.assertAlmostEqual(a, b, places=4)

    def test_no_jump(self):
        angle = torch.arange(0, 180, 1.0)
        for limits in (sam3d_fast.WRIST_ANGLE, sam3d_fast.FINGER_ANGLE):
            self.assertLess(float(sam3d_fast._trust(angle, *limits).diff().abs().max()), 0.05)


if __name__ == "__main__":
    unittest.main()
