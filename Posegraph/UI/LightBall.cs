using System.Numerics;
using Dalamud.Bindings.ImGui;
using Posegraph.Lighting;

namespace Posegraph.UI;

/// <summary>
/// 灯照在一个球上的样子（从镜头看过去）：方案卡片上的小图、选中灯的方向球都用它。
/// 方向按镜头算：x 向画面右、y 向上、z 朝镜头；方位 0 = 镜头这边，正值往画面右（主光一侧当成右边）。
/// 只是示意（漫反射 + 一点高光，不算阴影、衰减），一套方案算一次缓存起来。
/// </summary>
public static class LightBall
{
    // 极坐标网格：中心一个点，外面 Rings 圈、每圈 Segments 个点；按顶点算颜色，三角形之间平滑过渡、没有接缝。
    // （以前用一格格小方块拼，方块有重叠，游戏里窗口半透明时重叠处就是一道道网格线。）
    private const int RigRings = 12, RigSegments = 40;
    private const int BallRings = 18, BallSegments = 56;
    private static readonly Dictionary<string, uint[]> Cache = [];

    /// <summary>方位 / 仰角（度，side 为主光一侧 ±1）→ 镜头坐标系里指向灯的方向。</summary>
    public static Vector3 Direction(float azimuth, float elevation, float side = 1f)
    {
        var az = azimuth * side * MathF.PI / 180f;
        var el = elevation * MathF.PI / 180f;
        return new Vector3(MathF.Sin(az) * MathF.Cos(el), MathF.Sin(el), MathF.Cos(az) * MathF.Cos(el));
    }

    /// <summary>一盏灯在球上的颜色（线性，含亮度）。</summary>
    public static Vector3 ColorOf(LightSpec l)
        => (l.Rgb is { Length: 3 } c ? new Vector3(c[0], c[1], c[2]) : LightRigs.KelvinToRgb(l.Kelvin)) * l.Power;

    /// <summary>画一套方案的小图（按方案内容缓存）。</summary>
    public static void DrawRig(ImDrawListPtr dl, Vector2 center, float radius, LightRig rig)
    {
        var key = KeyOf(rig);
        if (!Cache.TryGetValue(key, out var colors))
        {
            if (Cache.Count > 300) Cache.Clear();
            colors = Shade(rig.Lights.Select(l => (Direction(l.Azimuth, l.Elevation), ColorOf(l))).ToList(), RigRings, RigSegments);
            Cache[key] = colors;
        }
        Draw(dl, center, radius, colors, RigRings, RigSegments);
    }

    /// <summary>画任意几盏灯照着的球（不缓存，方向球每帧画一盏灯用）。</summary>
    public static void DrawLights(ImDrawListPtr dl, Vector2 center, float radius, IReadOnlyList<(Vector3 Dir, Vector3 Color)> lights)
        => Draw(dl, center, radius, Shade(lights, BallRings, BallSegments), BallRings, BallSegments);

    private static string KeyOf(LightRig rig)
        => rig.Id + "|" + string.Join(";", rig.Lights.Select(l =>
               $"{l.Azimuth:0.#},{l.Elevation:0.#},{l.Power:0.##},{l.Kelvin:0},{(l.Rgb is { Length: 3 } c ? $"{c[0]:0.##}/{c[1]:0.##}/{c[2]:0.##}" : "")}"));

    /// <summary>第 ring 圈（0 = 中心）、第 seg 个点在单位圆上的位置。</summary>
    private static Vector2 Point(int ring, int seg, int rings, int segments)
    {
        if (ring == 0) return Vector2.Zero;
        var r = (float)ring / rings;
        var a = seg * MathF.Tau / segments;
        return new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
    }

    private static uint[] Shade(IReadOnlyList<(Vector3 Dir, Vector3 Color)> lights, int rings, int segments)
    {
        var colors = new uint[1 + rings * segments];
        var view = Vector3.UnitZ;
        for (var k = 0; k < colors.Length; k++)
        {
            var p = k == 0 ? Vector2.Zero : Point((k - 1) / segments + 1, (k - 1) % segments, rings, segments);
            var nx = p.X;
            var ny = -p.Y;   // 屏幕 y 向下
            var n = new Vector3(nx, ny, MathF.Sqrt(MathF.Max(0, 1 - nx * nx - ny * ny)));
            var c = new Vector3(0.02f);
            foreach (var (dir, color) in lights)
            {
                var d = Vector3.Normalize(dir);
                var diffuse = MathF.Max(Vector3.Dot(n, d), 0);
                var h = Vector3.Normalize(d + view);
                var spec = MathF.Pow(MathF.Max(Vector3.Dot(n, h), 0), 24) * 0.25f * (diffuse > 0 ? 1 : 0);
                c += color * (diffuse * 0.9f + spec);
            }
            // 柔和的色调映射 + gamma；自己拼不透明的颜色（不乘界面的整体透明度）
            static uint Channel(float v) => (uint)Math.Clamp(MathF.Pow(1 - MathF.Exp(-v * 1.3f), 1 / 2.2f) * 255f + 0.5f, 0, 255);
            colors[k] = 0xFF000000u | (Channel(c.Z) << 16) | (Channel(c.Y) << 8) | Channel(c.X);
        }
        return colors;
    }

    private static void Draw(ImDrawListPtr dl, Vector2 center, float radius, uint[] colors, int rings, int segments)
    {
        var uv = ImGui.GetFontTexUvWhitePixel();
        var triangles = segments + (rings - 1) * segments * 2;
        dl.PrimReserve(triangles * 3, triangles * 3);
        Vector2 Pos(int ring, int seg) => center + Point(ring, seg % segments, rings, segments) * radius;
        uint Col(int ring, int seg) => ring == 0 ? colors[0] : colors[1 + (ring - 1) * segments + seg % segments];
        void Vtx(int ring, int seg) => dl.PrimVtx(Pos(ring, seg), uv, Col(ring, seg));
        for (var s = 0; s < segments; s++)
        {
            Vtx(0, 0); Vtx(1, s); Vtx(1, s + 1);
            for (var r = 1; r < rings; r++)
            {
                Vtx(r, s); Vtx(r + 1, s); Vtx(r + 1, s + 1);
                Vtx(r, s); Vtx(r + 1, s + 1); Vtx(r, s + 1);
            }
        }
        dl.AddCircle(center, radius, ImGui.GetColorU32(ImGuiCol.Border), segments, 1f);
    }
}
