"""让 SAM 3D Body 在配置低的电脑上也跑得动，结果不变（2026-12-23 实测，见各处说明）：
- 加载（build_backbone_on_meta / assign_backbone / load_mhr）：骨干先建成不占内存的空壳，再直接用权重文件的内存映射；
  快速模式用不到的 MHR 修正形变权重（634MB）只在第一次剥掉，之后读剥好的约 31MB。加载 5.8 → 3.4 秒，内存峰值 6.0 → 2.9GB
- 显存不够放下整个骨干时（plan_vram / StreamedBlocks）：骨干的 32 块留在内存，算到哪块搬哪块，显存里只有两个轮换的槽。
  显存约 2.0 → 0.8GB；4070（PCIe 4.0 x16）上单人只慢约 0.2 秒，结果和整个放进去一样
- CPU（cpu_precision / speed_up_cpu）：有 AVX512_BF16 指令的（Zen 4 起、第四代至强起）直接用半精度，单人骨干 5.3 → 1.8 秒；
  其余的用 fp32 算，但权重仍按半精度存、用到时才展开（省约 1.2GB 内存），矩阵乘法改走 oneDNN：
  PyTorch 默认用 MKL，在 AMD 的 CPU 上用不上 AVX-512，oneDNN 快约 1.6 倍；只有 AVX2 的 CPU 差不多快。
"""

from __future__ import annotations

import io
import os
import types
from contextlib import contextmanager
from pathlib import Path

# ---------------------------------------------------------------- 显存安排

STREAM_FREE_MB = 1700     # 可用显存到这么多就能用显卡（骨干全部分块搬、深度放 CPU）：实测单人约占 1.1GB，一批 4 人最多约 1.5GB（含 CUDA 上下文）
DEPTH_MB = 600            # 深度模型（MoGe）放显卡约多占 500MB。它在 CPU 上每张多花约 1 秒，比多留几块骨干划算，先满足它
BLOCK_MB = 38             # 骨干一块（bf16 / fp16）


def plan_vram(free_mb: int | None, full_mb: int, blocks: int = 32) -> tuple[int, bool]:
    """按加载前的可用显存决定 (常驻显卡的骨干块数, 深度模型能不能也放显卡)。full_mb：整个放进去所需的可用显存。"""
    if free_mb is None or free_mb >= full_mb:
        return blocks, True
    depth = free_mb >= STREAM_FREE_MB + DEPTH_MB
    spare = free_mb - STREAM_FREE_MB - (DEPTH_MB if depth else 0)
    return max(0, min(blocks, spare // BLOCK_MB)), depth


# ---------------------------------------------------------------- 加载

@contextmanager
def build_backbone_on_meta():
    """建模型期间，骨干只建空壳（meta 设备，不分配内存、不做随机初始化），之后由 assign_backbone 填上权重。"""
    import torch
    from torch.overrides import TorchFunctionMode
    from sam_3d_body.models.meta_arch import sam3d_body as meta

    class CpuLinspace(TorchFunctionMode):   # ViT 构造时用 linspace(...).item() 算 drop path 的比例，空壳取不出数
        def __torch_function__(self, func, types_, args=(), kwargs=None):
            kwargs = dict(kwargs or {})
            if func is torch.linspace:
                kwargs["device"] = "cpu"
            return func(*args, **kwargs)

    original = meta.create_backbone

    def create(name, *args, **kwargs):
        with torch.device("meta"), CpuLinspace():
            return original(name, *args, **kwargs)

    meta.create_backbone = create
    try:
        yield
    finally:
        meta.create_backbone = original


def assign_backbone(model, state: dict) -> dict:
    """骨干直接用权重文件里的张量（内存映射，不复制），返回剩下的权重。文件里缺了骨干的权重就报错（文件不完整）。"""
    prefix = "backbone."
    own = {k[len(prefix):]: v for k, v in state.items() if k.startswith(prefix)}
    dtypes = {k: v.dtype for k, v in model.backbone.state_dict().items()}
    own = {k: v.to(dtypes[k]) for k, v in own.items() if k in dtypes}
    missing = [k for k in dtypes if k not in own]
    if missing:
        raise RuntimeError(f"checkpoint has no backbone weight {missing[0]} (+{len(missing) - 1})")
    model.backbone.load_state_dict(own, strict=True, assign=True)
    left = [n for n, t in [*model.backbone.named_parameters(), *model.backbone.named_buffers()] if t.is_meta]
    if left:
        raise RuntimeError(f"backbone tensor not initialized: {left[0]}")
    for p in model.backbone.parameters():
        p.requires_grad_(False)
    return {k: v for k, v in state.items() if not k.startswith(prefix)}


def load_mhr(path: Path):
    """剥掉修正形变的 MHR。第一次从原文件剥好存在旁边（文件名带原文件大小，换了原文件会重做），之后直接读小的。
    存不下（只读目录等）、读坏了都不影响：退回原文件。"""
    import torch
    from .sam3d_fast import strip_correctives

    lean = path.with_name(f"{path.stem}.lean-{path.stat().st_size}.pt")
    if lean.is_file():
        try:
            return torch.jit.load(io.BytesIO(lean.read_bytes()), map_location="cpu")
        except (RuntimeError, OSError):
            pass
    mhr = torch.jit.load(io.BytesIO(path.read_bytes()), map_location="cpu")
    strip_correctives(mhr)
    part = lean.with_name(f"{lean.name}.{os.getpid()}.part")
    try:
        out = io.BytesIO()
        torch.jit.save(mhr, out)
        part.write_bytes(out.getvalue())
        os.replace(part, lean)
    except (RuntimeError, OSError):
        part.unlink(missing_ok=True)
    return mhr


# ---------------------------------------------------------------- 骨干分块上显卡

def stream_backbone(model, resident: int):
    """model 还在 CPU 上时调用：前 resident 块留给 model.to("cuda")，其余换成 StreamedBlocks。返回的函数在搬完后调用。"""
    import torch

    blocks = list(model.backbone.blocks)
    model.backbone.blocks = torch.nn.ModuleList(blocks[:resident])

    def finish():
        model.backbone.blocks = _streamed_blocks(model.backbone.blocks, blocks[resident:])
    return finish


def _streamed_blocks(resident, waiting: list):
    import copy
    import torch

    class StreamedBlocks(torch.nn.Module):
        """代替 backbone.blocks：遍历时先给常驻的块，再把其余的块轮流搬进两个槽里给出（算这块的同时搬下一块）。
        一次只能有一处在遍历（串行识别有锁；批量并行不分块）。"""

        def __init__(self):
            super().__init__()
            self.resident = resident
            self.slots = torch.nn.ModuleList(copy.deepcopy(waiting[0]).to("cuda").eval() for _ in range(min(2, len(waiting))))
            # 不注册为子模块：model.to("cuda") 时不会被搬进显存
            object.__setattr__(self, "sources", [[t.data for t in (*b.parameters(), *b.buffers())] for b in waiting])
            object.__setattr__(self, "copies", torch.cuda.Stream())
            object.__setattr__(self, "used", [None] * len(self.slots))   # 每个槽上次算完的时刻：没算完不能盖掉（跨两次识别也一样）

        def __len__(self):
            return len(self.resident) + len(self.sources)

        def _fetch(self, i: int):
            slot = i % len(self.slots)
            with torch.no_grad(), torch.cuda.stream(self.copies):
                if self.used[slot] is not None:
                    self.copies.wait_event(self.used[slot])
                module = self.slots[slot]
                for target, source in zip((*module.parameters(), *module.buffers()), self.sources[i]):
                    target.data.copy_(source, non_blocking=True)
                return self.copies.record_event()

        def __iter__(self):
            yield from self.resident
            compute = torch.cuda.current_stream()
            ready = self._fetch(0)
            for i in range(len(self.sources)):
                slot = i % len(self.slots)
                following = self._fetch(i + 1) if len(self.slots) > 1 and i + 1 < len(self.sources) else None
                compute.wait_event(ready)
                yield self.slots[slot]
                self.used[slot] = compute.record_event()
                if i + 1 < len(self.sources):
                    ready = following or self._fetch(i + 1)

    return StreamedBlocks()


# ---------------------------------------------------------------- CPU

def cpu_precision() -> str:
    """CPU 上最快的精度：有硬件 bf16 指令用 bf16；没有的话 bf16 是模拟的，慢几十倍，用 fp32。"""
    import torch

    try:
        caps = torch.cpu.get_capabilities()
        return "bf16" if caps.get("avx512_bf16") or caps.get("amx_bf16") else "fp32"
    except (AttributeError, RuntimeError):
        return "fp32"


def speed_up_cpu(model) -> None:
    """fp32 骨干：权重留在 bf16（文件里本来就是），线性层算的时候才展开成 fp32，用 oneDNN 乘；注意力用 PyTorch 自带的实现。
    和整个转成 fp32 的数值差约 1e-5。"""
    import torch
    from sam_3d_body.models.backbones import vit
    from .sam3d_fast import _sdpa_attention

    heavy = {id(m) for block in model.backbone.blocks for m in block.modules() if type(m) is torch.nn.Linear}
    for m in model.backbone.modules():
        if type(m) is vit.Attention:
            m.forward = types.MethodType(_sdpa_attention, m)
        if id(m) in heavy:
            m.forward = types.MethodType(_expanding_linear, m)
        else:   # 其余（归一化、切块卷积、位置编码）很小，直接转
            for p in m.parameters(recurse=False):
                p.data = p.data.float()


def _expanding_linear(self, x):
    import torch

    weight, bias = self.weight.float(), None if self.bias is None else self.bias.float()
    try:
        return torch.ops.mkldnn._linear_pointwise(x, weight, bias, "none", [], "")
    except (AttributeError, NotImplementedError):   # 这个 PyTorch 没带 oneDNN
        return torch.nn.functional.linear(x, weight, bias)
