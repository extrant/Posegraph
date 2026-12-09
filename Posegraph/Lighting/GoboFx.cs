using System.Numerics;

namespace Posegraph.Lighting;

/// <summary>
/// 叠加图（上层）和主图（下层）怎么混，同 Photoshop 的图层混合模式（公式按 Photoshop / W3C Compositing 规范；颜色按 0～1 算）。
/// 存档里按数字存：前 8 个是原来就有的，新的只能往后加。界面按 Photoshop 菜单的顺序、分组列（见 GoboWindow.Blends）。
/// </summary>
public enum GoboBlend
{
    Multiply,       // 正片叠底
    Screen,         // 滤色
    Overlay,        // 叠加
    Add,            // 线性减淡（添加）
    Subtract,       // 减去
    Difference,     // 差值
    Lighten,        // 变亮
    Darken,         // 变暗
    Normal,         // 正常：上层盖住下层（按不透明度）
    Dissolve,       // 溶解：按不透明度随机取上层的点
    ColorBurn,      // 颜色加深
    LinearBurn,     // 线性加深
    DarkerColor,    // 深色：整个颜色比，取暗的那个
    ColorDodge,     // 颜色减淡
    LighterColor,   // 浅色
    SoftLight,      // 柔光
    HardLight,      // 强光
    VividLight,     // 亮光
    LinearLight,    // 线性光
    PinLight,       // 点光
    HardMix,        // 实色混合
    Exclusion,      // 排除
    Divide,         // 划分
    Hue,            // 色相
    Saturation,     // 饱和度
    Color,          // 颜色
    Luminosity,     // 明度
}

/// <summary>
/// 遮罩片 = 放在光路中间的一块片子（同摄影里的 cucoloris、RenderMan 的 cookie 灯光滤镜）：和灯本身分开，调它不改灯的大小、角度、朝向。
/// Position：片子在灯和人之间哪里（0 = 灯口，1 = 人那里；按灯轴方向的距离算）。
/// Size：片子长边多少米；0 = 自动——刚好罩住光锥在那里的截面（等于原图铺满光锥）。
/// Stretch：横向拉伸（片子宽高比 = 图片宽高比 × Stretch；1 = 原比例，>1 拉宽，<1 拉高），长边仍是 Size。
/// OffsetX / OffsetY：片子往灯的右 / 上挪多少米；Roll：片子绕光轴转多少度（只转片子，灯不转）。
/// TiltX / TiltY：片子翻多少度（0 = 和光线垂直）——都绕片子自己的中线（轴心）翻：TiltX 绕片子的横中线，正值片子上边往人那边倒；
/// TiltY 绕片子（上下翻过之后）的竖中线，正值右边往人那边倒。转了 Roll 以后两条中线跟着片子转。翻了以后投出去的图案按透视拉成梯形，同真的片子。
/// Invert：片子上的图反色；Tile：片子无限重复；BlockOutside：片子外面也挡光（不勾时片子外面照常有光）。
/// Blur：灯面多大（米），模拟大光源的半影——片子离灯越近影子越虚、离人越近越清楚；0 = 清晰投影。
/// Floor：片子本身透一点光（黑的地方也不全黑）。
/// 叠加图印在同一块片子上：OverlayScale / OverlayX / OverlayY 以片子长边为单位，OverlayRoll 相对片子转。
/// 全是默认值时等于没加工（存成 null，游戏直接按路径用原图）。
/// </summary>
public sealed record GoboFx(
    float Position = 0.5f, float Size = 0f, float Stretch = 1f, float OffsetX = 0f, float OffsetY = 0f, float Roll = 0f, float TiltX = 0f, float TiltY = 0f,
    bool Invert = false, bool Tile = false, bool BlockOutside = false, float Blur = 0f, float Floor = 0f,
    string? Overlay = null, GoboBlend Blend = GoboBlend.Multiply, float OverlayAmount = 1f,
    float OverlayScale = 1f, float OverlayX = 0f, float OverlayY = 0f, float OverlayRoll = 0f, bool OverlayInvert = false, bool OverlayTile = true)
{
    public static readonly GoboFx Default = new();

    public const float MinPosition = 0.02f;
    public const float MaxPosition = 0.98f;
    public const float MaxTilt = 85f;

    public bool IsDefault => this == Default;

    /// <summary>默认值当成没加工（null）。</summary>
    public static GoboFx? Normalize(GoboFx? fx) => fx is null || fx.IsDefault ? null : fx;

    public float ClampedPosition => Math.Clamp(Position, MinPosition, MaxPosition);

    /// <summary>做出来的图跟光锥有多宽有关（片子按米算、或要虚化）：没有这些时光锥多宽都一样，不用按它重做。</summary>
    public bool NeedsBeam => Size > 0 || Stretch != 1 || OffsetX != 0 || OffsetY != 0 || Blur > 0 || Tilted;

    /// <summary>片子翻过（不和光线垂直）：做图还要知道光锥开多大（透视），见 GoboRef.Tan。</summary>
    public bool Tilted => TiltX != 0 || TiltY != 0;

    /// <summary>
    /// 片子自己的右（U）、上（V）、法线（N），在灯的坐标里（x 右、y 上、z 沿光线往前）。
    /// 矩阵 = Rz(Roll)·Rx(TiltX)·Ry(TiltY)：按片子自己的轴依次 转 Roll → 绕横中线翻 TiltX → 绕竖中线翻 TiltY（轴心翻转）。
    /// </summary>
    public (Vector3 U, Vector3 V, Vector3 N) Axes()
    {
        var (sr, cr) = MathF.SinCos(Roll * MathF.PI / 180f);
        var (sa, ca) = MathF.SinCos(Math.Clamp(TiltX, -MaxTilt, MaxTilt) * MathF.PI / 180f);
        var (sb, cb) = MathF.SinCos(Math.Clamp(TiltY, -MaxTilt, MaxTilt) * MathF.PI / 180f);
        Vector3 Turn(Vector3 v)
        {
            v = new Vector3(v.X * cb - v.Z * sb, v.Y, v.X * sb + v.Z * cb);   // 绕 y：右 (1,0,0) → (cb,0,sb)，右边往前倒
            v = new Vector3(v.X, v.Y * ca - v.Z * sa, v.Y * sa + v.Z * ca);   // 绕 x：上 (0,1,0) → (0,ca,sa)，上边往前倒
            return new Vector3(v.X * cr - v.Y * sr, v.X * sr + v.Y * cr, v.Z); // 绕 z：Roll
        }
        return (Turn(Vector3.UnitX), Turn(Vector3.UnitY), Turn(Vector3.UnitZ));
    }

    /// <summary>自动大小：片子长边刚好罩住光锥在片子那里的截面。beam = 光锥在人那里的半宽（米）。</summary>
    public float AutoSize(float beam) => 2 * ClampedPosition * beam;

    /// <summary>片子长边（米）：设了用设的，没设按自动。</summary>
    public float SizeAt(float beam) => Size > 0 ? Size : AutoSize(beam);

    public const float MinStretch = 0.1f;
    public const float MaxStretch = 10f;

    /// <summary>片子的宽高比（宽 / 高）：图片自己的宽高比 × Stretch。</summary>
    public float SlideAspect(float imageAspect) => imageAspect * Math.Clamp(Stretch, MinStretch, MaxStretch);

    /// <summary>片子的宽、高（米）。</summary>
    public (float Width, float Height) SlideSize(float beam, float imageAspect)
    {
        var size = SizeAt(beam);
        var aspect = SlideAspect(imageAspect);
        return aspect >= 1 ? (size, size / aspect) : (size * aspect, size);
    }

    /// <summary>按宽、高（米）设片子：长边进 Size，宽高比进 Stretch。</summary>
    public GoboFx WithSlideSize(float width, float height, float imageAspect)
        => this with { Size = MathF.Max(width, height), Stretch = Math.Clamp(width / height / imageAspect, MinStretch, MaxStretch) };
}

/// <summary>
/// 灯上挂的遮罩片：贴图（游戏路径或 custom:文件名）+ 加工 + 光锥在人那里的半宽（米，见 LightState.GoboBeam；
/// 片子按米摆在光路里，同样的片子光锥宽窄不同做出来的图不同）。
/// Draft：拖滑条的时候先做小图（GoboBaker.DraftSide），跟手；松开后换成正式的。
/// Tan：tan(光斑半角)，片子翻过时要（透视），没翻记 0。
/// 用 Of 建：没加工、或加工跟光锥宽窄无关时 Beam 记 0；Beam、Tan 按 1% 取整，人稍微动一下不用重做。
/// </summary>
public sealed record GoboRef(string Gobo, GoboFx? Fx, bool Draft = false, float Beam = 0f, float Tan = 0f)
{
    public static GoboRef Of(string gobo, GoboFx? fx, float beam = 0f, float spotAngle = 45f, bool draft = false)
    {
        fx = GoboFx.Normalize(fx);
        return new GoboRef(gobo, fx, fx is not null && draft, fx is { NeedsBeam: true } ? Quantize(beam, 1f) : 0f,
                           fx is { Tilted: true } ? Quantize(TanOf(spotAngle), DefaultTan) : 0f);
    }

    /// <summary>tan(光斑半角)；角度太大时封顶（170°）。</summary>
    public static float TanOf(float spotAngle) => MathF.Tan(Math.Clamp(spotAngle, 1f, 170f) / 2 * MathF.PI / 180f);

    private static readonly float DefaultTan = TanOf(45f);

    /// <summary>按 1% 一档取整（对数），算不出（≤0）时用 fallback。</summary>
    public static float Quantize(float value, float fallback)
        => value > 1e-3f && float.IsFinite(value) ? MathF.Exp(MathF.Round(MathF.Log(value) / 0.01f) * 0.01f) : fallback;

    /// <summary>
    /// 要自己做贴图（自定义图片、加工过的、不在 bg / bgcommon 下的游戏贴图如 common/ 里的焦散）——不能直接让游戏按路径加载
    /// （游戏加载场景灯贴图时按 bg 路径分类，别的目录的不认）。
    /// </summary>
    public bool Baked => Fx is not null || CustomGobos.IsCustom(Gobo) || !Gobo.StartsWith("bg", StringComparison.OrdinalIgnoreCase);

    /// <summary>用到了自定义图片（文件夹里的图换了要重挂）。</summary>
    public bool UsesCustom => CustomGobos.IsCustom(Gobo) || CustomGobos.IsCustom(Fx?.Overlay);

    /// <summary>草稿只对加工过的有意义（没加工直接用原图）。</summary>
    public GoboRef WithDraft(bool draft) => Fx is null || Draft == draft ? this : this with { Draft = draft };
}

/// <summary>一张 BGRA 图（每行紧挨着、不透明）。</summary>
public sealed record GoboImage(int Width, int Height, byte[] Bgra);

/// <summary>
/// 按 GoboFx 做要挂到灯上的贴图（纯计算，后台线程跑，按行分给几个线程并行；token 取消时尽快停）。
/// 游戏把整张贴图铺满光锥：贴图上每个点对应从灯出发的一个方向（贴图边 = 光锥边，EdgeTan）。
/// 对每个方向，看它在片子平面（中心离灯 Position × 灯到人的距离，没翻时垂直于灯轴，翻了按 GoboFx.Axes 斜着）上打到哪里：
/// 打在片子上就取片子那里的透光（主图 → 反色 → 叠加图 → 片子透光），打在外面就照常透光（或 BlockOutside 时挡光）。
/// 再按灯面大小模拟半影（三次方框模糊 ≈ 高斯）：半影宽 = 灯面 ×（人到片子）/（灯到片子），离灯越近越虚。
/// 都按光锥在人那里的半宽 beam 换算：片子平面上的光锥半宽 = Position × beam。
/// 输出正方形：正式的至少 MinSide，片子只占光锥一小块时加大（细节不糊），最大 MaxSide；草稿 DraftSide。
/// </summary>
public static class GoboBaker
{
    public const int MinSide = 512;
    public const int MaxSide = 1024;
    public const int DraftSide = 256;

    /// <summary>贴图边对应的方向：tan(偏离灯轴的角) = EdgeTan × tan(光锥半角)。游戏是不是这样铺的要用「校准网格」在游戏里对。</summary>
    public const float EdgeTan = 1f;

    /// <summary>并行的线程数：留一半核给游戏。</summary>
    private static readonly int Workers = Math.Max(1, Environment.ProcessorCount / 2);

    /// <param name="beam">光锥在人那里的半宽（米）。</param>
    /// <param name="tan">tan(光斑半角)：片子翻过时算透视用（灯到人的距离 = beam / tan）。</param>
    /// <param name="cap">贴图边长最大多少（动态遮罩片一套几十帧，压到 AnimationSide 省内存和显存）。</param>
    public static GoboImage Bake(GoboImage image, GoboImage? overlay, GoboFx fx, float beam, float tan = 0f, bool draft = false,
                                 CancellationToken token = default, int cap = MaxSide)
    {
        beam = beam > 1e-3f ? beam : 1f;
        tan = tan > 1e-3f ? tan : GoboRef.TanOf(45f);
        var t = fx.ClampedPosition;
        var cross = t * beam * EdgeTan;               // 片子中心那么远、垂直光轴的平面上，贴图半边对应多少米
        var depth = beam / tan;                       // 灯到人（沿光轴，米）
        var near = t * depth;                         // 灯到片子中心
        var (axisU, axisV, normal) = fx.Axes();
        var slideCenter = new Vector3(fx.OffsetX, fx.OffsetY, near);
        var reach = Vector3.Dot(normal, slideCenter);
        var size = MathF.Max(fx.SizeAt(beam), 1e-3f); // 片子长边（米）
        var longSide = Math.Max(image.Width, image.Height);
        // 片子在贴图上占多大（长边占贴图边长的比例）：小了就把贴图做大点，免得片子上的细节糊掉
        var share = size / (2 * cross);
        var wanted = fx.Tile || share >= 1 ? longSide : (int)(longSide / MathF.Max(share, 0.05f));
        var side = draft ? DraftSide : Math.Clamp(wanted, Math.Min(MinSide, cap), Math.Min(MaxSide, cap));

        var pixels = new float[side * side * 3];
        var aspect = fx.SlideAspect((float)image.Width / image.Height);
        var overlayScale = Math.Clamp(fx.OverlayScale, 0.02f, 50f);
        var overlayAspect = overlay is null ? 1f : (float)overlay.Width / overlay.Height;
        var (sin, cos) = MathF.SinCos(-fx.OverlayRoll * MathF.PI / 180f);
        var amount = Math.Clamp(fx.OverlayAmount, 0f, 1f);
        var floor = Math.Clamp(fx.Floor, 0f, 1f);
        var outside = fx.BlockOutside ? 0f : 1f;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = token };

        Parallel.For(0, side, options, y =>
        {
            Span<float> a = stackalloc float[3];
            Span<float> b = stackalloc float[3];
            var row = y * side * 3;
            // 这个像素对应的光线：从灯出发，打到片子中心那么远时在 (px, py, near)（米，x 右、y 上）
            var py = (0.5f - (y + 0.5f) / side) * 2 * cross;
            for (var x = 0; x < side; x++)
            {
                var px = ((x + 0.5f) / side - 0.5f) * 2 * cross;
                var ray = new Vector3(px, py, near);
                // 和片子平面的交点：ray × k，k = (N·C) / (N·ray)。打不到（平行、在灯后面、在人后面）就当没打在片子上
                var facing = Vector3.Dot(normal, ray);
                var k = MathF.Abs(facing) > 1e-6f ? reach / facing : -1f;
                var i = row + x * 3;
                var hit = ray * k - slideCenter;
                var sx = Vector3.Dot(hit, axisU) / size;
                var sy = -Vector3.Dot(hit, axisV) / size;   // 图片的 v 向下
                var (u, v) = FitUv(sx, sy, aspect);
                if (k <= 0 || ray.Z * k >= depth || (!fx.Tile && (u < 0 || u > 1 || v < 0 || v > 1)))
                {
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = outside;
                    continue;
                }
                Sample(image, u, v, fx.Tile, a);
                if (fx.Invert) Invert(a);
                if (overlay is not null)
                {
                    var ox = sx - fx.OverlayX;
                    var oy = sy + fx.OverlayY;
                    var rx = (ox * cos - oy * sin) / overlayScale;
                    var ry = (ox * sin + oy * cos) / overlayScale;
                    var (ou, ov) = FitUv(rx, ry, overlayAspect);
                    // 不平铺时叠加图外面是透明的（同 Photoshop 图层外面）：不改主图
                    if (fx.OverlayTile || (ou >= 0 && ou <= 1 && ov >= 0 && ov <= 1))
                    {
                        Sample(overlay, ou, ov, fx.OverlayTile, b);
                        if (fx.OverlayInvert) Invert(b);
                        Mix(fx.Blend, a, b, amount, x, y);
                    }
                }
                for (var c = 0; c < 3; c++) pixels[i + c] = floor + (1 - floor) * Math.Clamp(a[c], 0f, 1f);
            }
        });

        // 半影：人那里的宽度 = 灯面 ×（1 - t）/ t；贴图边长对应人那里 2 × beam × EdgeTan。三次方框模糊总宽约 6r
        var penumbra = Math.Clamp(fx.Blur, 0f, 2f) * (1 - t) / t;
        var radius = (int)MathF.Round(Math.Min(penumbra / (2 * beam * EdgeTan) * side / 6f, side / 8f));
        if (radius > 0)
            for (var pass = 0; pass < 3; pass++)
            {
                BoxBlur(pixels, side, side, radius, true, options);
                BoxBlur(pixels, side, side, radius, false, options);
            }
        FadeEdges(pixels, side);

        var bgra = GC.AllocateUninitializedArray<byte>(side * side * 4, pinned: true);   // 固定地址：要交给游戏建贴图
        Parallel.For(0, side, options, y =>
        {
            for (var p = y * side; p < (y + 1) * side; p++)
            {
                for (var c = 0; c < 3; c++) bgra[p * 4 + c] = (byte)(Math.Clamp(pixels[p * 3 + c], 0f, 1f) * 255f + 0.5f);
                bgra[p * 4 + 3] = 255;
            }
        });
        return new GoboImage(side, side, bgra);
    }

    /// <summary>以长边归一、中心为 0 的坐标 → 图片的 uv（长边铺满 0～1）。</summary>
    private static (float U, float V) FitUv(float x, float y, float aspect)
        => aspect >= 1 ? (x + 0.5f, y * aspect + 0.5f) : (x / aspect + 0.5f, y + 0.5f);

    private static void Invert(Span<float> c)
    {
        for (var i = 0; i < 3; i++) c[i] = 1 - c[i];
    }

    /// <summary>
    /// 主图 a（下层）和叠加图 b（上层）按 mode 混，再按不透明度 amount 和 a 插值，结果写回 a。
    /// 溶解不插值：按 amount 的比例随机取上层的点（按像素位置取伪随机数，同一张图每次一样）。
    /// </summary>
    public static void Mix(GoboBlend mode, Span<float> a, ReadOnlySpan<float> b, float amount, int x = 0, int y = 0)
    {
        Span<float> r = stackalloc float[3];
        Span<float> t = stackalloc float[3];
        switch (mode)
        {
            case GoboBlend.Dissolve:
                if (Noise(x, y) < amount) b.CopyTo(a);
                return;
            case GoboBlend.DarkerColor:
                if (Sum(b) < Sum(a)) b.CopyTo(r);
                else a.CopyTo(r);
                break;
            case GoboBlend.LighterColor:
                if (Sum(b) > Sum(a)) b.CopyTo(r);
                else a.CopyTo(r);
                break;
            case GoboBlend.Hue:
                SetSat(b, Sat(a), t);
                SetLum(t, Lum(a), r);
                break;
            case GoboBlend.Saturation:
                SetSat(a, Sat(b), t);
                SetLum(t, Lum(a), r);
                break;
            case GoboBlend.Color:
                SetLum(b, Lum(a), r);
                break;
            case GoboBlend.Luminosity:
                SetLum(a, Lum(b), r);
                break;
            default:
                for (var c = 0; c < 3; c++) r[c] = Blend(mode, a[c], b[c]);
                break;
        }
        for (var c = 0; c < 3; c++) a[c] += (Math.Clamp(r[c], 0f, 1f) - a[c]) * amount;
    }

    /// <summary>逐通道的混合（a 下层、b 上层）。</summary>
    public static float Blend(GoboBlend mode, float a, float b) => mode switch
    {
        GoboBlend.Normal => b,
        GoboBlend.Multiply => a * b,
        GoboBlend.Screen => 1 - (1 - a) * (1 - b),
        GoboBlend.Overlay => HardLight(b, a),
        GoboBlend.Add => MathF.Min(1, a + b),
        GoboBlend.Subtract => MathF.Max(0, a - b),
        GoboBlend.Difference => MathF.Abs(a - b),
        GoboBlend.Lighten => MathF.Max(a, b),
        GoboBlend.Darken => MathF.Min(a, b),
        GoboBlend.ColorBurn => ColorBurn(a, b),
        GoboBlend.LinearBurn => MathF.Max(0, a + b - 1),
        GoboBlend.ColorDodge => ColorDodge(a, b),
        GoboBlend.SoftLight => SoftLight(a, b),
        GoboBlend.HardLight => HardLight(a, b),
        GoboBlend.VividLight => b < 0.5f ? ColorBurn(a, 2 * b) : ColorDodge(a, 2 * b - 1),
        GoboBlend.LinearLight => Math.Clamp(a + 2 * b - 1, 0f, 1f),
        GoboBlend.PinLight => b < 0.5f ? MathF.Min(a, 2 * b) : MathF.Max(a, 2 * b - 1),
        GoboBlend.HardMix => a + b >= 1 ? 1 : 0,
        GoboBlend.Exclusion => a + b - 2 * a * b,
        GoboBlend.Divide => b <= 1e-6f ? (a > 0 ? 1 : 0) : MathF.Min(1, a / b),
        _ => a * b,
    };

    private static float ColorBurn(float a, float b) => a >= 1 ? 1 : b <= 0 ? 0 : 1 - MathF.Min(1, (1 - a) / b);

    private static float ColorDodge(float a, float b) => a <= 0 ? 0 : b >= 1 ? 1 : MathF.Min(1, a / (1 - b));

    private static float HardLight(float a, float b) => b <= 0.5f ? 2 * a * b : 1 - 2 * (1 - a) * (1 - b);

    private static float SoftLight(float a, float b)
    {
        if (b <= 0.5f) return a - (1 - 2 * b) * a * (1 - a);
        var d = a <= 0.25f ? ((16 * a - 12) * a + 4) * a : MathF.Sqrt(a);
        return a + (2 * b - 1) * (d - a);
    }

    private static float Sum(ReadOnlySpan<float> c) => c[0] + c[1] + c[2];

    private static float Lum(ReadOnlySpan<float> c) => 0.3f * c[0] + 0.59f * c[1] + 0.11f * c[2];

    private static float Sat(ReadOnlySpan<float> c) => MathF.Max(c[0], MathF.Max(c[1], c[2])) - MathF.Min(c[0], MathF.Min(c[1], c[2]));

    /// <summary>W3C SetLum + ClipColor：换成 lum 的明度，保持色相、饱和度。</summary>
    private static void SetLum(ReadOnlySpan<float> c, float lum, Span<float> result)
    {
        var d = lum - Lum(c);
        for (var i = 0; i < 3; i++) result[i] = c[i] + d;
        var l = Lum(result);
        var n = MathF.Min(result[0], MathF.Min(result[1], result[2]));
        var x = MathF.Max(result[0], MathF.Max(result[1], result[2]));
        for (var i = 0; i < 3; i++)
        {
            if (n < 0) result[i] = l + (result[i] - l) * l / MathF.Max(l - n, 1e-6f);
            if (x > 1) result[i] = l + (result[i] - l) * (1 - l) / MathF.Max(x - l, 1e-6f);
        }
    }

    /// <summary>W3C SetSat：保持色相，饱和度换成 sat。</summary>
    private static void SetSat(ReadOnlySpan<float> c, float sat, Span<float> result)
    {
        result.Clear();
        int max = 0, min = 0;
        for (var i = 1; i < 3; i++)
        {
            if (c[i] > c[max]) max = i;
            if (c[i] < c[min]) min = i;
        }
        if (max == min) return;   // 灰色：没有色相，结果是黑（再由 SetLum 定明度）
        var mid = 3 - max - min;
        var range = c[max] - c[min];
        result[mid] = (c[mid] - c[min]) * sat / range;
        result[max] = sat;
    }

    /// <summary>溶解用的伪随机数（0～1），只看像素位置。</summary>
    private static float Noise(int x, int y)
    {
        var h = (uint)x * 0x8DA6B343u ^ (uint)y * 0xD8163841u;
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }

    /// <summary>双线性取色（0～1）。不平铺时图外面是黑的（叠加图外面挡光；主图外面在调用前就判掉了）。</summary>
    private static void Sample(GoboImage image, float u, float v, bool tile, Span<float> result)
    {
        if (tile)
        {
            u -= MathF.Floor(u);
            v -= MathF.Floor(v);
        }
        else if (u < 0 || u > 1 || v < 0 || v > 1)
        {
            result.Clear();
            return;
        }
        int w = image.Width, h = image.Height;
        var fx = u * w - 0.5f;
        var fy = v * h - 0.5f;
        var x0 = (int)MathF.Floor(fx);
        var y0 = (int)MathF.Floor(fy);
        var tx = fx - x0;
        var ty = fy - y0;
        int x1 = x0 + 1, y1 = y0 + 1;
        if (tile)
        {
            x0 = Wrap(x0, w); x1 = Wrap(x1, w);
            y0 = Wrap(y0, h); y1 = Wrap(y1, h);
        }
        else
        {
            x0 = Math.Clamp(x0, 0, w - 1); x1 = Math.Clamp(x1, 0, w - 1);
            y0 = Math.Clamp(y0, 0, h - 1); y1 = Math.Clamp(y1, 0, h - 1);
        }
        int i00 = (y0 * w + x0) * 4, i10 = (y0 * w + x1) * 4, i01 = (y1 * w + x0) * 4, i11 = (y1 * w + x1) * 4;
        var d = image.Bgra;
        for (var c = 0; c < 3; c++)
        {
            var top = d[i00 + c] + (d[i10 + c] - d[i00 + c]) * tx;
            var bottom = d[i01 + c] + (d[i11 + c] - d[i01 + c]) * tx;
            result[c] = (top + (bottom - top) * ty) * (1f / 255f);
        }
    }

    private static int Wrap(int i, int n)
    {
        i %= n;
        return i < 0 ? i + n : i;
    }

    /// <summary>
    /// 贴图四边渐变到边上一圈的平均色。游戏照到贴图外面时按最边上那排像素往外延伸（游戏里实测：平铺时光斑外圈拉出一条条长纹），
    /// 边上一样了，外面就是一片匀的光。边上本来就一样（不平铺时片子外面照常透光 / 挡光）时不变。
    /// </summary>
    private static void FadeEdges(float[] pixels, int side)
    {
        var width = Math.Max(2, side / 32);
        Span<double> sum = stackalloc double[3];
        var count = 0;
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                if (Math.Min(Math.Min(x, y), Math.Min(side - 1 - x, side - 1 - y)) >= width)
                {
                    x = side - 1 - width;   // 跳过中间
                    continue;
                }
                var i = (y * side + x) * 3;
                for (var c = 0; c < 3; c++) sum[c] += pixels[i + c];
                count++;
            }
        Span<float> mean = stackalloc float[3];
        for (var c = 0; c < 3; c++) mean[c] = (float)(sum[c] / count);
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                var d = Math.Min(Math.Min(x, y), Math.Min(side - 1 - x, side - 1 - y));
                if (d >= width)
                {
                    x = side - 1 - width;
                    continue;
                }
                var keep = (float)d / width;
                var i = (y * side + x) * 3;
                for (var c = 0; c < 3; c++) pixels[i + c] = mean[c] + (pixels[i + c] - mean[c]) * keep;
            }
    }

    /// <summary>一个方向的方框模糊（边缘按最近的像素延伸），各行（列）并行。</summary>
    private static void BoxBlur(float[] pixels, int width, int height, int radius, bool horizontal, ParallelOptions options)
    {
        var lines = horizontal ? height : width;
        var length = horizontal ? width : height;
        var stride = horizontal ? 3 : width * 3;   // 沿线走一步跨多少
        var window = 1f / (2 * radius + 1);
        Parallel.For(0, lines, options, () => new float[length * 3], (l, _, line) =>
        {
            var start = horizontal ? l * width * 3 : l * 3;
            for (var k = 0; k < length; k++)
            {
                var src = start + k * stride;
                line[k * 3] = pixels[src];
                line[k * 3 + 1] = pixels[src + 1];
                line[k * 3 + 2] = pixels[src + 2];
            }
            for (var c = 0; c < 3; c++)
            {
                var sum = 0f;
                for (var k = -radius; k <= radius; k++) sum += line[Math.Clamp(k, 0, length - 1) * 3 + c];
                for (var k = 0; k < length; k++)
                {
                    pixels[start + k * stride + c] = sum * window;
                    sum += line[Math.Min(k + radius + 1, length - 1) * 3 + c] - line[Math.Max(k - radius, 0) * 3 + c];
                }
            }
            return line;
        }, _ => { });
    }
}
