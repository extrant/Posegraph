"""低配优化（estimators/lean.py）：显存怎么安排、什么时候用显卡、剥好的 MHR 缓存、CPU 精度。不加载真模型。"""

import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from posegraph.estimators import lean  # noqa: E402
from posegraph.estimators.sam3d_body import Sam3dBodyEstimator  # noqa: E402
from posegraph.estimators.shared_sam3d import SharedSam3dBodyEstimator  # noqa: E402

try:
    import torch
except ImportError:
    torch = None


class PlanVramTests(unittest.TestCase):
    def test_enough_or_unknown_vram_keeps_everything_on_gpu(self):
        for free in (None, 3000, 12000):
            self.assertEqual(lean.plan_vram(free, 3000), (32, True))

    def test_never_plans_more_than_is_free(self):
        for free in range(lean.STREAM_FREE_MB, 3000, 50):
            resident, depth = lean.plan_vram(free, 3000)
            used = lean.STREAM_FREE_MB + resident * lean.BLOCK_MB + (lean.DEPTH_MB if depth else 0)
            self.assertLessEqual(used, free)
            self.assertTrue(0 <= resident <= 32)

    def test_depth_goes_first_then_blocks(self):
        self.assertEqual(lean.plan_vram(1700, 3000), (0, False))
        self.assertEqual(lean.plan_vram(2300, 3000), (0, True))
        self.assertGreater(lean.plan_vram(2250, 3000)[0], 10)

    def test_forced_gpu_with_very_little_vram_uses_the_minimum(self):
        self.assertEqual(lean.plan_vram(300, 3000), (0, False))


class DeviceTests(unittest.TestCase):
    def pick(self, free, vendor="nvidia", cls=Sam3dBodyEstimator, device="auto"):
        amd = vendor == "amd"
        fake = SimpleNamespace(version=SimpleNamespace(cuda=None if amd else "12.8", hip="7.2" if amd else None),
                               cuda=SimpleNamespace(is_available=MagicMock(return_value=True)))
        gpu = {"name": "x", "totalMB": 4096, "usedMB": 4096 - free, "freeMB": free}
        est = cls(Path("."), Path("."), device=device)
        with patch.dict(sys.modules, {"torch": fake}), patch("posegraph.gpu.query_gpu_vendor", return_value=(gpu, vendor)), \
                patch("posegraph.gpu.query_gpu", return_value=gpu):
            picked = est._pick_device()
            return picked, est._plan_vram(picked), est.device_reason[0]

    def test_nvidia_streams_between_the_two_limits(self):
        self.assertEqual(self.pick(1600)[0], "cpu")
        picked, (resident, depth), reason = self.pick(1800)
        self.assertEqual((picked, resident, depth), ("cuda", 2, False))
        self.assertIn("分块", reason)
        self.assertEqual(self.pick(3200)[:2], ("cuda", (None, True)))

    def test_amd_and_shared_model_still_need_the_whole_model(self):
        self.assertEqual(self.pick(2000, "amd")[0], "cpu")
        self.assertEqual(self.pick(2000, cls=SharedSam3dBodyEstimator)[0], "cpu")
        self.assertEqual(self.pick(4000, "amd")[:2], ("cuda", (None, True)))

    def test_will_stream(self):
        gpu = lambda free: {"name": "x", "totalMB": 4096, "usedMB": 0, "freeMB": free}
        fake = SimpleNamespace(version=SimpleNamespace(cuda="12.8", hip=None), cuda=SimpleNamespace(is_available=lambda: True))
        for free, want in ((1000, False), (2000, True), (4000, False)):   # 太少用 CPU、紧张时分块、够就整个放
            with patch.dict(sys.modules, {"torch": fake}), patch("posegraph.gpu.query_gpu_vendor", return_value=(gpu(free), "nvidia")), \
                    patch("posegraph.gpu.query_gpu", return_value=gpu(free)):
                self.assertEqual(Sam3dBodyEstimator(Path("."), Path("."), device="auto").will_stream(), want)

    def test_manual_gpu_is_fitted_to_free_vram(self):
        self.assertEqual(self.pick(1000, device="cuda")[:2], ("cuda", (0, False)))


@unittest.skipIf(torch is None, "需要 PyTorch")
class LoadTests(unittest.TestCase):
    def test_cpu_precision_needs_hardware_bf16(self):
        for caps, want in (({"avx512_bf16": True}, "bf16"), ({"avx512_f": True}, "fp32"), ({}, "fp32")):
            with patch.object(torch.cpu, "get_capabilities", return_value=caps, create=True):
                self.assertEqual(lean.cpu_precision(), want)
        with patch.object(torch.cpu, "get_capabilities", side_effect=AttributeError, create=True):
            self.assertEqual(lean.cpu_precision(), "fp32")

    def test_stripped_mhr_is_cached_and_a_broken_cache_is_rebuilt(self):
        with tempfile.TemporaryDirectory(prefix="低配") as tmp:   # 路径带中文也要能读写
            path = Path(tmp) / "mhr_model.pt"
            import io
            data = io.BytesIO()
            torch.jit.save(torch.jit.script(torch.nn.Linear(4, 4)), data)
            path.write_bytes(data.getvalue())
            with patch("posegraph.estimators.sam3d_fast.strip_correctives") as strip:
                lean.load_mhr(path)
                lean.load_mhr(path)
                self.assertEqual(strip.call_count, 1)
                cached = [p for p in Path(tmp).iterdir() if ".lean-" in p.name]
                self.assertEqual(len(cached), 1)
                cached[0].write_bytes(b"broken")
                lean.load_mhr(path)
                self.assertEqual(strip.call_count, 2)
                lean.load_mhr(path)
                self.assertEqual(strip.call_count, 2)
            self.assertFalse([p for p in Path(tmp).iterdir() if p.name.endswith(".part")])

    def test_expanding_linear_matches_plain_linear(self):
        import types
        layer = torch.nn.Linear(64, 32).to(torch.bfloat16)
        x = torch.randn(2, 5, 64)
        want = torch.nn.functional.linear(x, layer.weight.float(), layer.bias.float())
        layer.forward = types.MethodType(lean._expanding_linear, layer)
        with torch.no_grad():
            self.assertLess((layer(x) - want).abs().max().item(), 1e-4)

    def test_missing_backbone_weight_is_reported(self):
        model = SimpleNamespace(backbone=torch.nn.Linear(2, 2, device="meta"))
        with self.assertRaises(RuntimeError):
            lean.assign_backbone(model, {"backbone.weight": torch.zeros(2, 2)})
        rest = lean.assign_backbone(model, {"backbone.weight": torch.ones(2, 2), "backbone.bias": torch.ones(2), "head.x": torch.ones(1)})
        self.assertEqual(list(rest), ["head.x"])
        self.assertEqual(model.backbone.weight.sum().item(), 4)


if __name__ == "__main__":
    unittest.main()
