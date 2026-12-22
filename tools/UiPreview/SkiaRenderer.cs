using Dalamud.Bindings.ImGui;
using SkiaSharp;

namespace UiPreview;

/// <summary>
/// 把 ImGui 的绘制数据软件光栅化到 SkiaSharp 画布（不需要显卡窗口）。
/// 纯色三角形（三个 UV 相同，采样字体图集的白点）Skia 求不出纹理映射会整个跳过，所以单独按顶点颜色画。
/// </summary>
public sealed class SkiaRenderer
{
    private readonly Dictionary<ulong, SKImage> _textures = new();
    private ulong _next = 1;

    // 纹理在后台线程创建 / 释放（与 Dalamud 一样异步），注册表要加锁
    public ulong Register(SKImage image)
    {
        lock (_textures)
        {
            var id = _next++;
            _textures[id] = image;
            return id;
        }
    }

    public void Unregister(ulong id)
    {
        SKImage? image;
        lock (_textures)
            if (!_textures.Remove(id, out image)) return;
        image.Dispose();
    }

    public SKImage? Get(ulong id)
    {
        lock (_textures) return _textures.GetValueOrDefault(id);
    }

    /// <summary>这一帧的绘制命令里引用了已释放纹理的次数（真机上是显卡驱动访问已释放资源）。</summary>
    public unsafe int CountReleasedTextures(ImDrawDataPtr data)
    {
        var missing = 0;
        var lists = data.Handle->CmdLists;
        for (var l = 0; l < data.CmdListsCount; l++)
        {
            var cmds = lists[l]->CmdBuffer;
            for (var c = 0; c < cmds.Size; c++)
                if (cmds.Data[c].ElemCount > 0 && Get(cmds.Data[c].TextureId.Handle) is null) missing++;
        }
        return missing;
    }

    /// <summary>不画悬停提示（录动画时提示会挡住界面、被裁掉一半）。</summary>
    public bool HideTooltips { get; set; }

    public unsafe void Render(ImDrawDataPtr data, SKCanvas canvas)
    {
        var lists = data.Handle->CmdLists;
        var origin = data.DisplayPos;
        var tooltips = new HashSet<nint>();
        for (var i = 0; HideTooltips && i < 6; i++)
            if (ImGuiP.FindWindowByName($"##Tooltip_{i:00}") is { IsNull: false } tip) tooltips.Add((nint)tip.DrawList.Handle);
        for (var l = 0; l < data.CmdListsCount; l++)
        {
            var list = lists[l];
            if (tooltips.Contains((nint)list)) continue;
            var vtx = list->VtxBuffer;
            var idx = list->IdxBuffer;
            var cmds = list->CmdBuffer;
            for (var c = 0; c < cmds.Size; c++)
            {
                var cmd = cmds.Data[c];
                if (cmd.ElemCount == 0 || Get(cmd.TextureId.Handle) is not { } tex) continue;
                var solidPos = new List<SKPoint>();
                var solidCol = new List<SKColor>();
                var texPos = new List<SKPoint>();
                var texUv = new List<SKPoint>();
                var texCol = new List<SKColor>();
                var tri = new ImDrawVert[3];
                for (var k = 0; k < cmd.ElemCount; k += 3)
                {
                    for (var j = 0; j < 3; j++) tri[j] = vtx.Data[idx.Data[cmd.IdxOffset + k + j] + cmd.VtxOffset];
                    // 纹理坐标共线（面积为 0）时 Skia 求不出映射会跳过：纯色（三点相同）和整数粗细的抗锯齿线
                    // （纹理坐标在图集的同一行上）都按顶点颜色画
                    var a = tri[1].Uv - tri[0].Uv;
                    var b = tri[2].Uv - tri[0].Uv;
                    var solid = MathF.Abs(a.X * b.Y - a.Y * b.X) < 1e-9f;
                    foreach (var v in tri)
                    {
                        var p = new SKPoint(v.Pos.X - origin.X, v.Pos.Y - origin.Y);
                        var color = new SKColor((byte)v.Col, (byte)(v.Col >> 8), (byte)(v.Col >> 16), (byte)(v.Col >> 24));   // ABGR
                        if (solid)
                        {
                            solidPos.Add(p);
                            solidCol.Add(color);
                        }
                        else
                        {
                            texPos.Add(p);
                            texUv.Add(new SKPoint(v.Uv.X * tex.Width, v.Uv.Y * tex.Height));
                            texCol.Add(color);
                        }
                    }
                }
                canvas.Save();
                canvas.ClipRect(new SKRect(cmd.ClipRect.X - origin.X, cmd.ClipRect.Y - origin.Y, cmd.ClipRect.Z - origin.X, cmd.ClipRect.W - origin.Y));
                if (solidPos.Count > 0)
                {
                    using var paint = new SKPaint();
                    using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, solidPos.ToArray(), null, solidCol.ToArray());
                    canvas.DrawVertices(verts, SKBlendMode.Dst, paint);
                }
                if (texPos.Count > 0)
                {
                    using var shader = tex.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear));
                    using var paint = new SKPaint { Shader = shader };
                    using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, texPos.ToArray(), texUv.ToArray(), texCol.ToArray());
                    canvas.DrawVertices(verts, SKBlendMode.Modulate, paint);
                }
                canvas.Restore();
            }
        }
    }
}
