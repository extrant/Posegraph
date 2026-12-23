using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Posegraph.Lighting;

namespace Posegraph.UI;

/// <summary>
/// 遮罩片：灯光窗口里的弹出层（不单独开窗口；见 DrawPopup），看着图挑遮罩片、调它。
/// 继承 Window 只是为了离线预览（tools/UiPreview）能把内容当窗口画；游戏里不注册到窗口系统。
/// 上面：套到哪盏灯（下拉选；默认灯光窗口里选中的那盏，没选就是第一盏聚光 / 面光）、它现在挂的。
/// 下面两页。「挑图案」：缩略图（见最后一段）。
/// 「调片子」（灯挂了遮罩片时）：遮罩片是光路中间的一块片子（见 GoboFx），调它不改灯本身。
/// 左边预览——3D（人、灯、光锥、光路里的片子、投到人那里的样子）或平面（灯照出去的整个光斑和片子的框），
/// 右边两页：「片子」——片子的位置（灯和人之间）、宽高（米，可锁比例）、挪动、旋转、翻转、虚化、透光、平铺、片子外面挡不挡光；
/// 「图层」——同 Photoshop 的图层面板：叠加图在上、主图在下，混合模式（Photoshop 那一整套，下拉里指着就预览）和不透明度，选中哪层就调哪层。
/// 「挑图案」分页列缩略图：窗户、彩绘玻璃、光斑（挑好起了名的）、更多游戏贴图（扫出来的其余的）、自定义图片（文档\Posegraph\Gobos）。
/// 点一下换选中的那一层（主图或叠加图），右键菜单直接选换哪层；悬停看大图。点光、灯管投不出图案，挑了自动换成聚光。
/// </summary>
public sealed class GoboWindow : Window
{
    private static readonly Vector4 Grey = PosegraphTheme.Grey;
    private static readonly Vector4 Yellow = PosegraphTheme.Yellow;
    private static readonly Vector4 Green = PosegraphTheme.Green;
    private static readonly Vector4 OverlayColor = PosegraphTheme.Blue;
    private static readonly Vector4 BodyColor = new(0.75f, 0.78f, 0.82f, 0.85f);

    // 游戏把贴图铺到光锥上的方向：图片的上边 = 灯自己的 +Y，右边 = 灯自己的 -X（右手坐标里顺着光看过去的右边，同投影仪：
    // 站在灯后面看，投出来的图是正的）。做图、平面预览都用「x = 图片右边」的灯坐标，只有换到世界坐标（3D 预览、立起来）时乘这个。
    private const float GameU = -1f;

    private readonly LightingService _service;
    private readonly ITextureProvider _textures;
    private readonly Scene3D _view = new(0.9f, 0.35f, 3f);
    private float _thumb = 64f;
    private string _status = "";
    private Vector4 _statusColor = Grey;
    private string? _jumpTab;
    private bool _pickOverlay;     // 点缩略图：false 换主图，true 设成叠加图
    private bool _flatPreview;     // 预览：false 3D，true 平面
    private int? _framedLight;     // 3D 视图上次按哪盏灯框的
    private bool _dragging;        // 这一帧有滑条 / 预览正被拖着（拖着时灯上先挂小图，见 LightingService.GoboDragging）
    private long _wheelUntil;      // 滚轮缩放后这一小会儿也算拖着（滚完再做正式图）

    // 加工后的图的预览纹理（只留最新的一张）
    private GoboImage? _previewImage;
    private Task<IDalamudTextureWrap>? _previewTask;
    private IDalamudTextureWrap? _previewWrap;

    private sealed record Item(string Id, string Name, string Tip, Func<IDalamudTextureWrap?> Wrap);

    private readonly Configuration? _config;
    private readonly Action? _save;
    private readonly Func<(Vector2 Pos, Vector2 Size)>? _anchor;
    private readonly Func<bool> _lightingOpen;

    /// <param name="anchor">灯光窗口的位置和大小：打开时贴着它摆。</param>
    /// <param name="lightingOpen">灯光窗口开着没有：关着时这个窗口也不显示。</param>
    public GoboWindow(LightingService service, ITextureProvider textures, Configuration? config = null, Action? save = null,
                      Func<(Vector2 Pos, Vector2 Size)>? anchor = null, Func<bool>? lightingOpen = null)
        : base(Loc.Title("Posegraph 遮罩片", "PosegraphGobos"))
    {
        _service = service;
        _textures = textures;
        _config = config;
        _save = save;
        _anchor = anchor;
        _lightingOpen = lightingOpen ?? (() => true);
        Size = new Vector2(560, 540);   // 比原来小：缩略图、预览都缩了
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(400, 320), MaximumSize = new Vector2(4000, 4000) };
    }

    public override void PostDraw() => PosegraphTheme.Pop();

    /// <summary>
    /// 套到哪盏灯：灯光窗口里选中的那盏；没选时第一盏聚光 / 面光（都是点光就第一盏）。没灯为 null。
    /// </summary>
    private int? Target()
    {
        var lights = _service.Lights;
        if (lights.Count == 0) return null;
        if (_service.SelectedLight is { } s && s < lights.Count) return s;
        for (var i = 0; i < lights.Count; i++)
            if (LightKinds.HasGobo(lights[i].Kind)) return i;
        return 0;
    }

    // ---------------- 窗口：灯光窗口「图案」那行的两个按钮打开（挑图案 / 调片子），再点一次关上
    // 打开时贴在灯光窗口外侧（离画面中间远的那边，免得挡住角色）；用户拖过一次以后就一直留在用户放的地方（ImGui 记着位置）

    private bool _requestClose;    // 双击了缩略图：挑完就关
    private bool _adjust;          // 现在是哪一页：false「挑图案」，true「调片子」
    private bool? _jumpTop;        // 下一帧切到哪一页
    private bool _place;           // 这次打开要自动摆位置
    private Vector2? _placedAt;    // 自动摆到的位置：之后窗口不在这里了，就是用户拖过了
    private Vector2? _size;        // 上一帧窗口的大小（摆位置用）

    /// <summary>现在在不在「调片子」页；设它会在下一帧切过去（离线预览也用它）。</summary>
    public bool AdjustPage
    {
        get => _adjust;
        set => _jumpTop = _adjust = value;
    }

    /// <summary>窗口开着、调的是 light 这盏灯（灯光窗口里对应的按钮亮着）。</summary>
    public bool ShowsLight(int light) => IsOpen && _service.SelectedLight == light;

    /// <summary>点「挑图案」/「调片子」按钮：打开到那一页；已经开在那一页就关上。灯上没挂图案时只有「挑图案」。</summary>
    public void Toggle(int light, bool adjust)
    {
        var page = adjust && _service.Lights[light].Gobo is not null;
        if (ShowsLight(light) && _adjust == page)
        {
            IsOpen = false;
            return;
        }
        _service.SelectedLight = light;
        AdjustPage = page;
        if (!IsOpen)
        {
            IsOpen = true;
            _place = _config?.GoboWindowMoved != true;
        }
        BringToFront();
    }

    /// <summary>灯光窗口关掉时一起关。</summary>
    public void Close() => IsOpen = false;

    public override bool DrawConditions() => _lightingOpen();

    public override void PreDraw()
    {
        PosegraphTheme.Push();
        if (!_place || _anchor is null) return;
        _place = false;
        var viewport = ImGui.GetMainViewport();
        var size = Vector2.Min(_size ?? Size!.Value * ImGuiHelpers.GlobalScale, viewport.WorkSize);
        var (pos, lightingSize) = _anchor();
        _placedAt = PlaceBeside(pos, lightingSize, size, viewport.WorkPos, viewport.WorkSize, 6 * ImGuiHelpers.GlobalScale,
                                ImGui.GetMousePos().Y);   // 刚点按钮：鼠标就在按钮上
        ImGui.SetNextWindowPos(_placedAt.Value, ImGuiCond.Always);
    }

    /// <summary>
    /// 窗口摆哪（角色一般在画面中间）：
    /// 1. 灯光窗口外侧（离画面中间远的那边）放得下就放外侧；
    /// 2. 否则放内侧，只要不伸进画面中间那一块（宽度的 36%）；
    /// 3. 都不行就盖在灯光窗口上，避开刚点的按钮（avoidY：按钮在灯光窗口下半截就盖上半截，反之盖下半截）。
    /// </summary>
    public static Vector2 PlaceBeside(Vector2 at, Vector2 lighting, Vector2 size, Vector2 workPos, Vector2 workSize, float gap, float avoidY)
    {
        var max = workPos + workSize;
        var center = workPos.X + workSize.X / 2;
        var band = workSize.X * 0.18f;   // 画面中间这一块留给角色
        var onRight = at.X + lighting.X / 2 > center;
        float ClampX(float x) => Math.Clamp(x, workPos.X, MathF.Max(workPos.X, max.X - size.X));
        float ClampY(float y) => Math.Clamp(y, workPos.Y, MathF.Max(workPos.Y, max.Y - size.Y));
        var y = ClampY(at.Y);
        var outside = onRight ? at.X + lighting.X + gap : at.X - size.X - gap;
        if (outside >= workPos.X && outside + size.X <= max.X) return new Vector2(outside, y);
        var inside = onRight ? at.X - size.X - gap : at.X + lighting.X + gap;
        if (onRight ? inside >= center + band : inside + size.X <= center - band) return new Vector2(inside, y);
        var x = ClampX(onRight ? at.X + lighting.X - size.X : at.X);
        return avoidY > at.Y + lighting.Y / 2
            ? new Vector2(x, ClampY(at.Y))                          // 按钮在下半截：盖上半截
            : new Vector2(x, ClampY(at.Y + lighting.Y - size.Y));   // 按钮在上半截：盖下半截
    }

    public override void Draw()
    {
        _size = ImGui.GetWindowSize();
        // 用户把窗口拖离了自动摆的位置：以后就留在用户放的地方
        if (_placedAt is { } placed && Vector2.Distance(ImGui.GetWindowPos(), placed) > 2 && _config is { GoboWindowMoved: false } config)
        {
            config.GoboWindowMoved = true;
            _save?.Invoke();
            _placedAt = null;
        }
        var target = Target();
        DrawTarget(target);
        _dragging = Environment.TickCount64 < _wheelUntil;
        var hasGobo = target is { } t0 && _service.Lights[t0].Gobo is not null;
        if (!hasGobo) _adjust = false;
        var jumpTop = _jumpTop;
        _jumpTop = null;
        using (var top = ImRaii.TabBar("##goboTop"))
            if (top)
            {
                if (ImGui.BeginTabItem(Loc.T("挑图案") + "###pick", jumpTop == false ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
                {
                    _adjust = false;
                    DrawPicker(target);
                    ImGui.EndTabItem();
                }
                using (ImRaii.Disabled(!hasGobo))
                    if (ImGui.BeginTabItem(Loc.T("调片子") + "###adjust", jumpTop == true && hasGobo ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
                    {
                        _adjust = true;
                        if (target is { } t && _service.Lights[t] is { Gobo: not null } light) DrawAdjust(t, light);
                        ImGui.EndTabItem();
                    }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(hasGobo ? Loc.T("片子在光路里的位置、大小、旋转，叠一张图、选混合模式") : Loc.T("先在「挑图案」页挂一张"));
            }
        _service.GoboDragging = _dragging;   // 松手的那一帧变回 false：换成正式的图
        if (!_requestClose) return;
        _requestClose = false;
        IsOpen = false;
    }

    private void DrawPicker(int? target)
    {
        DrawPickMode(target);
        var jump = _jumpTab;
        _jumpTab = null;
        using (var bar = ImRaii.TabBar("##goboTabs"))
        {
            if (!bar) return;
            foreach (var group in Gobos.Groups)
                if (BeginTab(group, jump))
                {
                    DrawGame(target, Gobos.All.Where(g => g.Group == group)
                                            .Select(g => new Item(g.Path, Loc.T(g.Name), g.Path, () => GameWrap(g.Path))));
                    ImGui.EndTabItem();
                }
            if (BeginTab(MoreTab, jump))
            {
                DrawGame(target, Gobos.More.Select(m => new Item(m.Path, Path.GetFileNameWithoutExtension(m.Path),
                                                                 Loc.F("来源：{0}", m.Source) + "\n" + m.Path, () => GameWrap(m.Path))));
                ImGui.EndTabItem();
            }
            if (BeginTab(CustomTab, jump))
            {
                DrawCustom(target);
                ImGui.EndTabItem();
            }
        }
    }

    private const string MoreTab = "更多游戏贴图";
    private const string CustomTab = "自定义图片";

    private static bool BeginTab(string name, string? jump)
        => ImGui.BeginTabItem(Loc.T(name) + "###" + name, jump == name ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);

    /// <summary>打开窗口时跳到要套的那盏灯现在挂的那张所在的页。</summary>
    public override void OnOpen()
    {
        var gobo = Target() is { } t ? _service.Lights[t].Gobo : null;
        _jumpTab = gobo is null ? null
            : CustomGobos.IsCustom(gobo) ? CustomTab
            : Gobos.Find(gobo)?.Group ?? (Gobos.More.Any(m => m.Path == gobo) ? MoreTab : null);
        _framedLight = null;
    }

    public override void OnClose()
    {
        _service.GoboDragging = false;
        ReleasePreview();
    }

    /// <summary>放掉预览贴图，包括还在做的那张（关窗口、卸载插件时）。</summary>
    public void ReleasePreview()
    {
        _previewTask?.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        _previewTask = null;
        _previewWrap?.Dispose();
        _previewWrap = null;
        _previewImage = null;
    }

    // ---------------- 上面：套到哪盏灯

    private void DrawTarget(int? target)
    {
        ImGui.AlignTextToFramePadding();
        if (target is not { } i)
        {
            ImGui.TextColored(Yellow, Loc.T("先在灯光窗口里打光"));
        }
        else
        {
            ImGui.TextUnformatted(Loc.T("套到"));
            ImGui.SameLine();
            ImGui.SetNextItemWidth(180 * ImGuiHelpers.GlobalScale);
            using (var combo = ImRaii.Combo("##goboLight", LightName(i)))
                if (combo)
                    for (var k = 0; k < _service.Lights.Count; k++)
                        if (ImGui.Selectable(LightName(k) + "##light" + k, k == i))
                        {
                            _service.SelectedLight = k;
                            _framedLight = null;
                        }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("挑图、调整都套到这盏灯（和灯光窗口「逐盏调整」里选中的是同一盏）"));
            var light = _service.Lights[i];
            ImGui.SameLine();
            ImGui.TextDisabled(light.Gobo is { } g ? Loc.F("现在：{0}", Gobos.DisplayName(g)) : Loc.T("现在没有遮罩片"));
            if (light.Gobo is not null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(Loc.T("去掉")))
                {
                    _service.Checkpoint();
                    _service.SetGobo(i, null);
                    SetStatus(Loc.T("已去掉遮罩片"), Grey);
                }
            }
            if (!LightKinds.HasGobo(light.Kind))   // 另起一行：第一行右上角放「完成」
                ImGui.TextColored(Yellow, Loc.T("点光、灯管投不出图案，挑了会换成聚光"));
        }
        if (_status.Length > 0) ImGui.TextColored(_statusColor, _status);
    }

    /// <summary>灯的名字；重名的（两盏补光）后面加序号。点光标出来。</summary>
    private string LightName(int i)
    {
        var lights = _service.Lights;
        var name = LightRigs.DisplayName(lights[i].Name);
        if (lights.Where((l, k) => k != i && LightRigs.DisplayName(l.Name) == name).Any()) name += $" #{i + 1}";
        return lights[i].Kind switch
        {
            LightKind.Point => name + Loc.T("（点光）"),
            LightKind.Line => name + Loc.T("（灯管）"),
            _ => name,
        };
    }

    // ---------------- 中间：预览 + 调整

    private void DrawAdjust(int i, LightSpec light)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var side = MathF.Min(210 * scale, ImGui.GetContentRegionAvail().X * 0.42f);
        using var table = ImRaii.Table("##goboAdjust", 2, ImGuiTableFlags.None);
        if (!table) return;
        ImGui.TableSetupColumn("##preview", ImGuiTableColumnFlags.WidthFixed, side);
        ImGui.TableSetupColumn("##controls", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        DrawPreviewPane(i, light, side);
        ImGui.TableNextColumn();
        DrawControls(i, light);
    }

    private void DrawPreviewPane(int i, LightSpec light, float side)
    {
        if (ImGui.RadioButton(Loc.T("3D"), !_flatPreview)) _flatPreview = false;
        ImGui.SameLine();
        if (ImGui.RadioButton(Loc.T("平面"), _flatPreview)) _flatPreview = true;
        var gobo = _service.GoboRefOf(i) ?? GoboRef.Of(light.Gobo!, light.GoboFx, draft: _service.GoboDragging);
        if (_hoverBlend is { } hover && gobo.Fx is { Overlay: not null } hoverFx && hover != hoverFx.Blend)
        {
            // 混合模式下拉里正指着别的：预览先按它做一张小图（灯不变）
            gobo = gobo with { Fx = hoverFx with { Blend = hover }, Draft = true };
            ImGui.SameLine();
            ImGui.TextColored(OverlayColor, Loc.F("预览：{0}", Loc.T(Blends.First(b => b.Mode == hover).Name)));
        }
        else if (!_service.GoboDragging && gobo.Baked && _service.Custom?.Pending(gobo) == true)
        {
            ImGui.SameLine();
            ImGui.TextColored(Grey, Loc.T("处理中…"));
        }
        var wrap = PreviewWrap(gobo);
        var size = new Vector2(side, side);
        var state = _service.StateOf(i);
        if (_flatPreview || state is null) DrawFlat(i, wrap, light, size);
        else Draw3D(i, light, state, wrap, size);
        UiText.Wrapped(_flatPreview || state is null
                           ? OverlaySelected(light) ? Loc.T("看的是灯照出去的整个光斑；蓝框是叠加图。拖动挪叠加图，滚轮改大小，右键回中")
                                                    : Loc.T("看的是灯照出去的整个光斑；框是片子。拖动挪片子，滚轮改大小，右键回中")
                           : Loc.T("拖动转视角，滚轮缩放，双击复位"), Grey, side);
    }

    /// <summary>这盏灯的遮罩片（加工后）的预览纹理；还在加工时给上一张，读不到给 null。</summary>
    private IDalamudTextureWrap? PreviewWrap(GoboRef gobo)
    {
        if (!gobo.Baked) return GameWrap(gobo.Gobo);
        if (gobo.Fx is null && _service.Custom is { } c) return FileWrap(c.PathOf(gobo.Gobo));
        // 还没做好时先用同一张图最近做好的那份（拖动时跟手）
        if ((_service.Custom?.Image(gobo, out _) ?? _service.Custom?.Latest(gobo)) is { } image
            && !ReferenceEquals(image, _previewImage) && _previewTask is null)
        {
            _previewImage = image;
            _previewTask = _textures.CreateFromRawAsync(RawImageSpecification.Bgra32(image.Width, image.Height), image.Bgra,
                                                        "Posegraph gobo preview");
        }
        if (_previewTask is { IsCompleted: true } task)
        {
            _previewTask = null;
            if (task.IsCompletedSuccessfully)
            {
                _previewWrap?.Dispose();
                _previewWrap = task.Result;
            }
        }
        return _previewWrap;
    }

    /// <summary>片子上的原图（没加工的）：3D 里画片子用。</summary>
    private IDalamudTextureWrap? SourceWrap(string gobo)
        => CustomGobos.IsCustom(gobo) ? _service.Custom is { } c ? FileWrap(c.PathOf(gobo)) : null : GameWrap(gobo);

    /// <summary>片子图的长宽比（宽 / 高）；还没读到当 1。</summary>
    private float AspectOf(string gobo) => SourceWrap(gobo) is { Width: > 0, Height: > 0 } w ? (float)w.Width / w.Height : 1f;

    /// <summary>
    /// 「立起来」要的翻转角（上下翻、左右翻）：片子法线 = 灯的照射方向去掉上下分量（水平），片子竖直立着、正面朝灯。
    /// 片子自己的旋转不动（灯不带滚转时，旋转 0 就是图片正着立）。灯差不多竖直照（水平分量太小）时为 null。
    /// </summary>
    private (float X, float Y)? UprightTilt(int i, float roll)
    {
        if (_service.StateOf(i) is not { } s) return null;
        var forward = Vector3.Transform(Vector3.UnitZ, s.Rotation);
        var level = new Vector3(forward.X, 0, forward.Z);
        if (level.Length() < MathF.Sin(5f * MathF.PI / 180f)) return null;
        var n = Vector3.Transform(Vector3.Normalize(level), Quaternion.Inverse(s.Rotation));   // 灯的坐标
        n.X *= GameU;
        var (sr, cr) = MathF.SinCos(-roll * MathF.PI / 180f);   // 先把 Roll 转回去
        n = new Vector3(n.X * cr - n.Y * sr, n.X * sr + n.Y * cr, n.Z);
        // GoboFx.Axes：N = Rz(r)·Rx(a)·Ry(b)·z，去掉 Rz 后 = (-sin b, -cos b·sin a, cos b·cos a)
        var b = MathF.Asin(Math.Clamp(-n.X, -1f, 1f)) * 180f / MathF.PI;
        var a = MathF.Atan2(-n.Y, n.Z) * 180f / MathF.PI;
        if (MathF.Abs(a) > GoboFx.MaxTilt || MathF.Abs(b) > GoboFx.MaxTilt) return null;
        static float Whole(float degrees) => MathF.Round(degrees) is var r && r == 0 ? 0f : r;   // 不出现「-0°」
        return (Whole(a), Whole(b));
    }

    /// <summary>这盏灯 tan(光斑半角)（算透视用）。</summary>
    private float TanOf(int i) => GoboRef.TanOf(_service.StateOf(i)?.SpotAngle ?? _service.Lights[i].SpotAngle);

    /// <summary>光锥在人那里的半宽（米）；算不出当 1。</summary>
    private float BeamOf(int i) => _service.StateOf(i)?.GoboBeam is float b and > 1e-3f ? b : 1f;

    /// <summary>片子的半宽、半高（米，片子自己的右、上）。</summary>
    private Vector2 SlideHalf(GoboFx fx, float beam, string gobo)
    {
        var (width, height) = fx.SlideSize(beam, AspectOf(gobo));
        return new Vector2(width, height) / 2;
    }

    /// <summary>
    /// 平面预览：灯照出去的整个光斑（加工后的贴图，游戏把它铺满光锥）、光锥的圆、片子的框（跟着旋转，上边有标记）。
    /// 在上面拖动挪片子（按灯的右、上），滚轮改片子大小，右键回中。
    /// </summary>
    private void DrawFlat(int i, IDalamudTextureWrap? wrap, LightSpec light, Vector2 size)
    {
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(new Vector4(0, 0, 0, 1)), 4);
        var center = pos + size / 2;
        if (wrap is not null)
            draw.AddImage(wrap.Handle, pos, pos + size, Vector2.Zero, Vector2.One, ImGui.GetColorU32(Tint(light)));
        if (light.Kind == LightKind.Spot)
            draw.AddCircle(center, size.X / 2, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.5f)), 64, 1.5f);
        // 片子的框：片子平面上光锥半宽 cross 米 = 预览半边
        var fx = light.GoboFx ?? GoboFx.Default;
        var beam = BeamOf(i);
        var cross = fx.ClampedPosition * beam * GoboBaker.EdgeTan;
        var k = size.X / 2 / cross;
        // 片子四个角（灯的坐标，米）按透视投到贴图上：翻过的片子是梯形
        var near = fx.ClampedPosition * beam / TanOf(i);
        var half = SlideHalf(fx, beam, light.Gobo!);
        var (axisU, axisV, _) = fx.Axes();
        var c3 = new Vector3(fx.OffsetX, fx.OffsetY, near);
        Vector2? Project(Vector3 p) => p.Z > near * 0.02f ? center + new Vector2(p.X, -p.Y) * (near / p.Z) * k : null;
        Vector3[] corners = [c3 - axisU * half.X + axisV * half.Y, c3 + axisU * half.X + axisV * half.Y,
                             c3 + axisU * half.X - axisV * half.Y, c3 - axisU * half.X - axisV * half.Y];
        draw.PushClipRect(pos, pos + size, true);
        var accent = ImGui.GetColorU32(PosegraphTheme.Accent);
        for (var e = 0; e < 4; e++)
            if (Project(corners[e]) is { } a && Project(corners[(e + 1) % 4]) is { } b)
                draw.AddLine(a, b, accent, 1.5f);
        // 片子上方的标记
        if (Project(c3 + axisV * half.Y) is { } top && Project(c3 + axisV * half.Y * 1.3f + axisV * 0.01f) is { } above && above != top)
        {
            var dir = Vector2.Normalize(above - top);
            var across = new Vector2(dir.Y, -dir.X);
            var tip = top + dir * 13;
            draw.AddTriangleFilled(tip - dir * 9 + across * 6, tip - dir * 9 - across * 6, tip, accent);
        }
        if (TiltAxis(fx) is { } axis)
        {
            var reach = (_tiltHint == 1 ? half.X : half.Y) * 1.35f;
            if (Project(c3 - axis * reach) is { } a && Project(c3 + axis * reach) is { } b)
                draw.AddLine(a, b, ImGui.GetColorU32(Yellow), 1.5f);
        }
        // 叠加图的框（蓝）：在片子上的位置、大小、旋转（片子上的坐标以长边为 1，见 GoboBaker）
        if (fx.Overlay is { } overlay)
        {
            var aspect = AspectOf(overlay);
            var (hx, hy) = aspect >= 1 ? (0.5f, 0.5f / aspect) : (0.5f * aspect, 0.5f);
            var scale = Math.Clamp(fx.OverlayScale, 0.02f, 50f);
            var (sin, cos) = MathF.SinCos(-fx.OverlayRoll * MathF.PI / 180f);
            var slide = fx.SizeAt(beam);
            Vector3 On(float rx, float ry)
            {
                var sx = scale * (rx * cos + ry * sin) + fx.OverlayX;
                var sy = scale * (-rx * sin + ry * cos) - fx.OverlayY;
                return c3 + axisU * sx * slide - axisV * sy * slide;
            }
            Vector3[] box = [On(-hx, -hy), On(hx, -hy), On(hx, hy), On(-hx, hy)];
            var blue = ImGui.GetColorU32(OverlayColor);
            var thick = OverlaySelected(light) ? 2f : 1f;
            for (var e = 0; e < 4; e++)
                if (Project(box[e]) is { } a && Project(box[(e + 1) % 4]) is { } b)
                    draw.AddLine(a, b, blue, thick);
        }
        draw.PopClipRect();
        ImGui.InvisibleButton("##flatDrag", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        DragFlat(i, light, size.X / 2 / cross);
    }

    /// <summary>预览上拖动 / 滚轮 / 右键。pixelsPerMeter：片子平面上 1 米在预览里多少像素。</summary>
    private void DragFlat(int i, LightSpec light, float pixelsPerMeter)
    {
        if (OverlaySelected(light))
        {
            DragOverlay(i, light, pixelsPerMeter);
            return;
        }
        var io = ImGui.GetIO();
        var beam = BeamOf(i);
        var fx = Frozen(light.GoboFx ?? GoboFx.Default, beam);
        var hovered = ImGui.IsItemHovered();
        if (ImGui.IsItemActivated() && ImGui.IsMouseDown(ImGuiMouseButton.Left)) _service.Checkpoint("gobofx");
        if (ImGui.IsItemActive() && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _dragging = true;
            if (io.MouseDelta != Vector2.Zero)
            {
                var range = OffsetRange(fx, beam);
                var x = Math.Clamp(fx.OffsetX + io.MouseDelta.X / pixelsPerMeter, -range, range);
                var y = Math.Clamp(fx.OffsetY - io.MouseDelta.Y / pixelsPerMeter, -range, range);
                _service.GoboDragging = true;   // 这一下就挂草稿
                _service.SetGoboFx(i, fx with { OffsetX = x, OffsetY = y });
            }
        }
        if (hovered && io.MouseWheel != 0)
        {
            _service.Checkpoint("gobofx-wheel");
            _service.GoboDragging = true;
            _service.SetGoboFx(i, fx with { Size = Math.Clamp(fx.Size * MathF.Pow(1.1f, io.MouseWheel), MinSize, MaxSize) });
            _wheelUntil = Environment.TickCount64 + 400;
            _dragging = true;
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && (fx.OffsetX != 0 || fx.OffsetY != 0))
        {
            _service.Checkpoint();
            _service.SetGoboFx(i, fx with { OffsetX = 0, OffsetY = 0 });
        }
        if (hovered && !ImGui.IsItemActive()) ImGui.SetTooltip(Loc.T("拖动挪片子，滚轮改片子大小，右键回中"));
    }

    /// <summary>图层面板里选中的是叠加图（且有叠加图）：平面预览里拖的是它。</summary>
    private bool OverlaySelected(LightSpec light) => _pickOverlay && light.GoboFx?.Overlay is not null;

    /// <summary>平面预览上拖叠加图：按片子的轴换成片子上的坐标（长边为 1）；滚轮改大小，右键回中。</summary>
    private void DragOverlay(int i, LightSpec light, float pixelsPerMeter)
    {
        var io = ImGui.GetIO();
        var fx = light.GoboFx!;
        var slide = MathF.Max(fx.SizeAt(BeamOf(i)), 1e-3f);
        var hovered = ImGui.IsItemHovered();
        if (ImGui.IsItemActivated() && ImGui.IsMouseDown(ImGuiMouseButton.Left)) _service.Checkpoint("gobofx");
        if (ImGui.IsItemActive() && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _dragging = true;
            if (io.MouseDelta != Vector2.Zero)
            {
                var (axisU, axisV, _) = fx.Axes();
                var d = new Vector2(io.MouseDelta.X, -io.MouseDelta.Y) / pixelsPerMeter;
                var du = Vector2.Dot(d, new Vector2(axisU.X, axisU.Y)) / slide;
                var dv = Vector2.Dot(d, new Vector2(axisV.X, axisV.Y)) / slide;
                _service.GoboDragging = true;
                _service.SetGoboFx(i, fx with { OverlayX = Math.Clamp(fx.OverlayX + du, -1f, 1f), OverlayY = Math.Clamp(fx.OverlayY + dv, -1f, 1f) });
            }
        }
        if (hovered && io.MouseWheel != 0)
        {
            _service.Checkpoint("gobofx-wheel");
            _service.GoboDragging = true;
            _service.SetGoboFx(i, fx with { OverlayScale = Math.Clamp(fx.OverlayScale * MathF.Pow(1.1f, io.MouseWheel), MinOverlayScale, MaxOverlayScale) });
            _wheelUntil = Environment.TickCount64 + 400;
            _dragging = true;
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && (fx.OverlayX != 0 || fx.OverlayY != 0))
        {
            _service.Checkpoint();
            _service.SetGoboFx(i, fx with { OverlayX = 0, OverlayY = 0 });
        }
        if (hovered && !ImGui.IsItemActive()) ImGui.SetTooltip(Loc.T("拖动挪叠加图，滚轮改叠加图大小，右键回中"));
    }

    private const float MinSize = 0.02f;   // 片子长边（米）
    private const float MaxSize = 10f;

    /// <summary>自动大小的片子一改就定成现在的米数：之后挪位置、光斑开大，片子在场景里的大小都不变（同真的片子）。</summary>
    private static GoboFx Frozen(GoboFx fx, float beam) => fx.Size > 0 ? fx : fx with { Size = Math.Clamp(fx.AutoSize(beam), MinSize, MaxSize) };

    /// <summary>片子最多挪多远（米）：整块挪出光锥为止（平铺时多给一块的量）。</summary>
    private static float OffsetRange(GoboFx fx, float beam)
    {
        var cross = fx.ClampedPosition * beam * GoboBaker.EdgeTan;
        var range = cross + fx.SizeAt(beam) * (fx.Tile ? 1f : 0.5f);
        return MathF.Max(0.1f, MathF.Ceiling(range * 20) / 20);
    }

    /// <summary>
    /// 3D 预览：人（骨架、头）、灯、光锥，光路中间的片子（原图，按位置 / 大小 / 旋转摆着），以及投到人那里的样子（光锥截面上的加工后的图）。
    /// </summary>
    private void Draw3D(int i, LightSpec light, LightState s, IDalamudTextureWrap? wrap, Vector2 size)
    {
        var subject = _service.Subject!.Value;
        var forward = Vector3.Transform(Vector3.UnitZ, s.Rotation);
        var right = Vector3.Transform(Vector3.UnitX, s.Rotation) * GameU;
        var up = Vector3.Transform(Vector3.UnitY, s.Rotation);
        var depth = MathF.Max(Vector3.Dot(subject.Center - s.Position, forward), 0.2f);
        var beam = s.GoboBeam > 1e-3f ? s.GoboBeam : depth * MathF.Tan(MathF.Min(s.SpotAngle, 170f) / 2 * MathF.PI / 180f);
        var spot = s.Kind == LightKind.Spot;
        var target = s.Position + forward * depth;
        var half = beam * GoboBaker.EdgeTan;
        if (_framedLight != i)
        {
            _framedLight = i;
            _view.Target = (subject.Center + s.Position) / 2;
            _view.LookFrom(Vector3.Cross(forward, Vector3.UnitY) is var side && side.LengthSquared() > 1e-4f
                               ? Vector3.Normalize(side) * 0.8f + Vector3.UnitY * 0.35f - forward * 0.3f
                               : Vector3.UnitX);
            var extent = Vector3.Distance(subject.Center, s.Position) / 2 + half;
            _view.Distance = Math.Clamp(extent * 1.25f / MathF.Tan(_view.FovY / 2), 1f, 30f);
        }
        _view.Begin("##goboScene", size);
        var feet = _service.Body.Count > 0 ? _service.Body.Min(b => MathF.Min(b.A.Y, b.B.Y)) : subject.Face.Y - 1.58f * subject.Scale;
        _view.Grid(new Vector3(subject.Face.X, feet, subject.Face.Z), 3f, 0.5f, new Vector4(1, 1, 1, 0.08f));
        foreach (var (a, b) in _service.Body) _view.Line(a, b, BodyColor, 2f);
        _view.Circle(subject.Face - subject.Forward * 0.04f * subject.Scale, _view.Forward, 0.11f * subject.Scale, BodyColor, 2f);
        var tint = Tint(light);
        var line = tint with { W = 0.7f };

        // 投到人那里的样子（淡一些）和光锥
        if (wrap is not null) ImageQuad(wrap, target, right * half, up * half, tint with { W = 0.55f });
        Outline(target, forward, right, up, half, spot, line, 1.5f);
        for (var k = 0; k < 4; k++)
        {
            var (sn, cs) = MathF.SinCos(k * MathF.PI / 2 + MathF.PI / 4);
            var edge = spot ? (right * cs + up * sn) * half : (right * MathF.Sign(cs) + up * MathF.Sign(sn)) * half;
            _view.Line(s.Position, target + edge, line with { W = 0.35f }, 1f);
        }

        // 光路中间的片子
        var fx = light.GoboFx ?? GoboFx.Default;
        var t = fx.ClampedPosition;
        var plane = s.Position + forward * depth * t;
        Outline(plane, forward, right, up, half * t, spot, line with { W = 0.35f }, 1f);
        var slideHalf = SlideHalf(fx, beam, light.Gobo!);
        var (axisU, axisV, _) = fx.Axes();   // 灯的坐标 → 世界
        var ru = right * axisU.X + up * axisU.Y + forward * axisU.Z;
        var rv = right * axisV.X + up * axisV.Y + forward * axisV.Z;
        var center = plane + right * fx.OffsetX + up * fx.OffsetY;
        if (SourceWrap(light.Gobo!) is { Width: > 0 } source)
            ImageQuad(source, center, ru * slideHalf.X, rv * slideHalf.Y, new Vector4(1, 1, 1, 0.9f));
        Vector3[] q = [center + ru * slideHalf.X + rv * slideHalf.Y, center + ru * slideHalf.X - rv * slideHalf.Y,
                       center - ru * slideHalf.X - rv * slideHalf.Y, center - ru * slideHalf.X + rv * slideHalf.Y];
        for (var k = 0; k < 4; k++) _view.Line(q[k], q[(k + 1) % 4], PosegraphTheme.Accent, 2f);
        _view.Line(center + rv * slideHalf.Y, center + rv * slideHalf.Y * 1.25f, PosegraphTheme.Accent, 2.5f);   // 片子上方
        if (TiltAxis(fx) is { } axis)
        {
            var world = right * axis.X + up * axis.Y + forward * axis.Z;
            var reach = (_tiltHint == 1 ? slideHalf.X : slideHalf.Y) * 1.35f;
            _view.Line(center - world * reach, center + world * reach, Yellow, 2f);
        }
        _view.Text(center - rv * slideHalf.Y, Loc.T("片子"), PosegraphTheme.Accent, new Vector2(6, 2));

        _view.Dot(s.Position, 0.05f, tint with { W = 1 });
        _view.Text(s.Position, LightName(i), new Vector4(1, 1, 1, 0.8f), new Vector2(8, -8));
        _view.End();
    }

    /// <summary>光锥截面的轮廓：聚光画圆，面光画方。</summary>
    private void Outline(Vector3 center, Vector3 forward, Vector3 right, Vector3 up, float half, bool round, Vector4 color, float width)
    {
        if (round)
        {
            _view.Circle(center, forward, half, color, width, 48);
            return;
        }
        Vector3[] q = [center + (right + up) * half, center + (right - up) * half, center + (-right - up) * half, center + (-right + up) * half];
        for (var k = 0; k < 4; k++) _view.Line(q[k], q[(k + 1) % 4], color, width);
    }

    /// <summary>把图贴到 3D 里的一块方板上（分成小格画，透视不至于太歪）。axisU、axisV：板的半宽、半高向量（图片的右、上）。</summary>
    private void ImageQuad(IDalamudTextureWrap wrap, Vector3 center, Vector3 axisU, Vector3 axisV, Vector4 color)
    {
        const int n = 8;
        var col = ImGui.GetColorU32(color);
        Vector3 At(int x, int y) => center + axisU * (2f * x / n - 1) + axisV * (1 - 2f * y / n);
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                if (_view.Project(At(x, y)) is not { } p1 || _view.Project(At(x + 1, y)) is not { } p2
                    || _view.Project(At(x + 1, y + 1)) is not { } p3 || _view.Project(At(x, y + 1)) is not { } p4)
                    continue;
                var u0 = (float)x / n;
                var v0 = (float)y / n;
                var u1 = (float)(x + 1) / n;
                var v1 = (float)(y + 1) / n;
                _view.DrawList.AddImageQuad(wrap.Handle, p1, p2, p3, p4,
                                            new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1), new Vector2(u0, v1), col);
            }
    }

    /// <summary>预览里图的颜色：乘上灯的颜色（只看色相）。</summary>
    private static Vector4 Tint(LightSpec light)
    {
        var c = light.Rgb is { Length: 3 } rgb ? new Vector3(rgb[0], rgb[1], rgb[2]) : LightRigs.KelvinToRgb(light.Kelvin);
        var max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        c = max > 1e-4f ? c / max : Vector3.One;
        return new Vector4(MathF.Pow(c.X, 1 / 2.2f), MathF.Pow(c.Y, 1 / 2.2f), MathF.Pow(c.Z, 1 / 2.2f), 1);
    }

    /// <summary>右边两页：「片子」（光路里那块片子：位置、大小、挪动、旋转、翻转、虚化…）和「图层」（同 Photoshop 的图层面板：主图、叠加图、混合模式）。</summary>
    private enum Page
    {
        Slide,
        Layers,
    }

    private Page? _jumpPage;          // 下一帧切到这一页（刚设了叠加图时跳到「图层」）
    private int _tiltHint;            // 正指着 / 拖着哪个翻转滑条（1 上下翻、2 左右翻）：预览里画出绕的那根轴

    /// <summary>正指着的翻转滑条绕的轴（灯坐标）：上下翻绕片子转过 Roll 的横中线，左右翻绕片子现在的竖中线（见 GoboFx.Axes）。</summary>
    private Vector3? TiltAxis(GoboFx fx)
    {
        if (_tiltHint == 0) return null;
        var (sr, cr) = MathF.SinCos(fx.Roll * MathF.PI / 180f);
        return _tiltHint == 1 ? new Vector3(cr, sr, 0) : fx.Axes().V;
    }
    private bool _lockRatio = true;   // 宽、高锁定比例（同 Photoshop 变换的链条）
    private GoboBlend? _hoverBlend;   // 混合模式下拉里正指着的：预览先换成它看看（灯不变）

    private void DrawControls(int i, LightSpec light)
    {
        _hoverBlend = null;
        _tiltHint = 0;
        var beam = BeamOf(i);
        var original = light.GoboFx ?? GoboFx.Default;
        var fx = Frozen(original, beam);   // 改了才存（自动大小这时定成米数）
        var changed = false;
        var jump = _jumpPage;
        _jumpPage = null;
        using (var bar = ImRaii.TabBar("##goboPages"))
            if (bar)
            {
                if (PageTab(Loc.T("片子") + "###slide", Page.Slide, jump))
                {
                    changed |= DrawSlide(i, light, original, ref fx, beam);
                    ImGui.EndTabItem();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("片子在光路里放哪、多大、怎么转、虚不虚"));
                if (PageTab((fx.Overlay is null ? Loc.T("图层") : Loc.T("图层（2）")) + "###layers", Page.Layers, jump))
                {
                    changed |= DrawLayers(i, light, ref fx);
                    ImGui.EndTabItem();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("同 Photoshop 的图层：主图在下、叠加图在上，选混合模式和不透明度"));
            }
        ImGui.Spacing();
        using (ImRaii.Disabled(light.GoboFx is null))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Undo, Loc.T("全部重置")))
            {
                _service.Checkpoint();
                fx = GoboFx.Default;
                changed = true;
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(Loc.T("片子和叠加图的调整全部回到默认（叠加图也去掉）；能撤销"));
        if (_service.GoboError(light.Gobo!, light.GoboFx) is { } error) UiText.Wrapped(error, Yellow, ImGui.GetContentRegionAvail().X);
        if (changed)
        {
            if (_dragging) _service.GoboDragging = true;   // 拖动的第一帧就挂草稿，不先排一份正式图
            _service.SetGoboFx(i, fx);
        }
    }

    private static bool PageTab(string label, Page page, Page? jump)
        => ImGui.BeginTabItem(label, jump == page ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);

    // ---------------- 「片子」页

    private bool DrawSlide(int i, LightSpec light, GoboFx original, ref GoboFx fx, float beam)
    {
        var changed = false;
        ImGui.TextDisabled(Loc.T("片子放在灯和人之间，调它不改灯本身"));
        var position = fx.ClampedPosition * 100f;
        var size = fx.Size;
        var stretch = fx.Stretch;
        var x = fx.OffsetX;
        var y = fx.OffsetY;
        var roll = fx.Roll;
        var tiltX = fx.TiltX;
        var tiltY = fx.TiltY;
        var blur = fx.Blur;
        var tile = fx.Tile;
        var block = fx.BlockOutside;
        var floor = fx.Floor;
        var range = OffsetRange(fx, beam);
        var style = ImGui.GetStyle();
        changed |= Slider(Loc.T("位置"), ref position, GoboFx.MinPosition * 100, GoboFx.MaxPosition * 100, Loc.T("离灯 %.0f%%"), 50f,
                          Loc.T("片子放在灯和人之间哪里：0% 贴着灯，100% 贴着人。\n片子大小不变时，离灯越近投出的图案越大；开了「虚化」时离灯越近越虚、离人越近越清楚"));

        // 宽、高（米）：锁着比例（链条）时一起缩放，解开时单独拉宽 / 拉高；右键回到自动大小
        var imageAspect = AspectOf(light.Gobo!);
        var (width, height) = fx.SlideSize(beam, imageAspect);
        var (autoWidth, autoHeight) = (fx with { Size = 0 }).SlideSize(beam, imageAspect);
        var format = original.Size <= 0 ? Loc.T("%.2f m（自动）") : "%.2f m";
        var ratioLabel = Loc.T("原比例");
        var sideWidth = MathF.Max(ImGui.CalcTextSize(ratioLabel).X + style.FramePadding.X * 2, ImGui.GetFrameHeight());
        var rowWidth = SliderWidth() - sideWidth - style.ItemSpacing.X;
        var newWidth = width;
        var newHeight = height;
        var top = ImGui.GetCursorPosY();
        var widthChanged = Slider(Loc.T("宽"), ref newWidth, MinSize, MaxSize, format, autoWidth,
                                  Loc.T("片子横向多少米。锁着比例时高跟着变，解开链条只拉宽 / 压窄。右键回到自动大小"), true, rowWidth);
        var next = ImGui.GetCursorPosY();
        ImGui.SetCursorPos(new Vector2(ImGui.GetContentRegionMax().X - sideWidth, top));
        using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Blue, _lockRatio))
            if (ImGuiComponents.IconButton("##lockRatio", _lockRatio ? FontAwesomeIcon.Link : FontAwesomeIcon.Unlink, new Vector2(sideWidth / ImGuiHelpers.GlobalScale, 0)))   // 这里的尺寸 Dalamud 会再乘界面缩放
                _lockRatio = !_lockRatio;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(_lockRatio ? Loc.T("宽高锁定比例（点一下解开，单独拉宽或拉高）") : Loc.T("宽高单独调（点一下锁定比例）"));
        ImGui.SetCursorPosY(next);
        top = next;
        var heightChanged = Slider(Loc.T("高"), ref newHeight, MinSize, MaxSize, format, autoHeight,
                                   Loc.T("片子竖向多少米。锁着比例时宽跟着变，解开链条只拉高 / 压矮。右键回到自动大小"), true, rowWidth);
        next = ImGui.GetCursorPosY();
        ImGui.SetCursorPos(new Vector2(ImGui.GetContentRegionMax().X - sideWidth, top));
        using (ImRaii.Disabled(MathF.Abs(stretch - 1) < 1e-3f))
            if (ImGui.Button(ratioLabel + "##ratio", new Vector2(sideWidth, 0)))
            {
                _service.Checkpoint();
                stretch = 1;
                changed = true;
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(Loc.T("宽高比回到图片原来的样子（长边不变）"));
        ImGui.SetCursorPosY(next);
        if (widthChanged || heightChanged)
        {
            changed = true;
            if (widthChanged ? newWidth == autoWidth : newHeight == autoHeight)
                size = 0;   // 右键：回到自动大小（比例不变）
            else if (_lockRatio)
            {
                var factor = widthChanged ? newWidth / MathF.Max(width, 1e-4f) : newHeight / MathF.Max(height, 1e-4f);
                size = Math.Clamp(fx.SizeAt(beam) * factor, MinSize, MaxSize);
            }
            else
            {
                var sized = fx.WithSlideSize(Math.Clamp(newWidth, MinSize, MaxSize), Math.Clamp(newHeight, MinSize, MaxSize), imageAspect);
                size = Math.Clamp(sized.Size, MinSize, MaxSize);
                stretch = sized.Stretch;
            }
        }

        changed |= SliderPair(Loc.T("挪动"), ref x, ref y, -range, range, Loc.T("左右 %.2f m"), Loc.T("上下 %.2f m"),
                              Loc.T("片子往灯的右边（正）/ 左边（负）挪多少米"), Loc.T("片子往灯的上边（正）/ 下边（负）挪多少米"));
        changed |= Slider(Loc.T("旋转"), ref roll, -180f, 180f, "%.0f°", 0f, Loc.T("片子绕光轴转（只转片子，灯和光斑不转）"));
        // 翻转：滑条右边两个一键按钮——「立起来」（和地面垂直、正面朝灯）、「对着光」（和光线垂直，两个翻转归零）
        var stand = Loc.T("立起来");
        var face = Loc.T("对着光");
        var buttonWidth = MathF.Max(ImGui.CalcTextSize(stand).X, ImGui.CalcTextSize(face).X) + style.FramePadding.X * 2;
        var tiltWidth = SliderWidth() - buttonWidth - style.ItemSpacing.X;
        var upright = UprightTilt(i, roll);
        var hint = 0;
        top = ImGui.GetCursorPosY();
        changed |= Slider(Loc.T("上下翻"), ref tiltX, -GoboFx.MaxTilt, GoboFx.MaxTilt, "%.0f°", 0f,
                          Loc.T("片子绕自己的横中线（黄线）翻：正值上边往人那边倒、负值往灯那边倒；0 = 和光线垂直。翻了以后投出的图案按透视拉成梯形"), width: tiltWidth);
        if (ImGui.IsItemHovered() || ImGui.IsItemActive()) hint = 1;
        next = ImGui.GetCursorPosY();
        ImGui.SetCursorPos(new Vector2(ImGui.GetContentRegionMax().X - buttonWidth, top));
        var isUpright = upright is { } u && MathF.Abs(tiltX - u.X) < 0.5f && MathF.Abs(tiltY - u.Y) < 0.5f;
        using (ImRaii.Disabled(upright is null || isUpright))
            if (ImGui.Button(stand + "##stand", new Vector2(buttonWidth, 0)) && upright is { } target)
            {
                _service.Checkpoint();
                (tiltX, tiltY) = target;
                changed = true;
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(upright is null ? Loc.T("灯差不多是竖直往下（或往上）照，立着的片子会和光线平行，挡不住光")
                                             : Loc.T("片子竖直立着（和地面垂直），正面朝着灯照过来的方向，像窗户、屏风。\n按的是灯现在的位置；灯挪了要再按一下"));
        ImGui.SetCursorPosY(next);
        top = next;
        changed |= Slider(Loc.T("左右翻"), ref tiltY, -GoboFx.MaxTilt, GoboFx.MaxTilt, "%.0f°", 0f,
                          Loc.T("片子绕自己的竖中线（黄线）翻：正值右边往人那边倒、负值往灯那边倒；0 = 和光线垂直"), width: tiltWidth);
        if (ImGui.IsItemHovered() || ImGui.IsItemActive()) hint = 2;
        _tiltHint = hint;
        next = ImGui.GetCursorPosY();
        ImGui.SetCursorPos(new Vector2(ImGui.GetContentRegionMax().X - buttonWidth, top));
        using (ImRaii.Disabled(tiltX == 0 && tiltY == 0))
            if (ImGui.Button(face + "##face", new Vector2(buttonWidth, 0)))
            {
                _service.Checkpoint();
                tiltX = tiltY = 0;
                changed = true;
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(Loc.T("片子正对着光（和光线垂直）：两个翻转都归零"));
        ImGui.SetCursorPosY(next);
        changed |= Slider(Loc.T("虚化"), ref blur, 0f, 0.5f, Loc.T("灯面 %.2f m"), 0f,
                          Loc.T("模拟灯面有多大：0 是清晰的投影；越大影子边越虚，片子离灯越近越虚、离人越近越清楚"));
        changed |= Slider(Loc.T("片子透光"), ref floor, 0f, 1f, "%.2f", 0f, Loc.T("片子本身透一点光：黑的地方也不全黑"));
        changed |= Check(Loc.T("平铺"), ref tile, Loc.T("片子往四周无限重复（一大张片子）"));
        ImGui.SameLine();
        changed |= Check(Loc.T("片子外面挡光"), ref block, Loc.T("不勾：片子外面照常有光（同真的片子）；勾上：只有片子透光的地方有光，像只开了一个窗口"));
        fx = fx with
        {
            Position = position / 100f, Size = size, Stretch = stretch, OffsetX = x, OffsetY = y, Roll = roll, TiltX = tiltX, TiltY = tiltY,
            Blur = blur, Tile = tile, BlockOutside = block, Floor = floor,
        };
        return changed;
    }

    // ---------------- 「图层」页（同 Photoshop 的图层面板）

    // 混合模式：按 Photoshop 菜单的顺序和分组（组之间画分隔线）；说明按「白透光、黑挡光」讲
    private static readonly (GoboBlend Mode, string Name, string Tip)[][] BlendGroups =
    [
        [
            (GoboBlend.Normal, "正常", "叠加图盖在主图上（不透明度调盖住多少）"),
            (GoboBlend.Dissolve, "溶解", "按不透明度随机取叠加图的点，像撒了一层颗粒"),
        ],
        [
            (GoboBlend.Darken, "变暗", "每个点取暗的那张：哪张挡光都挡"),
            (GoboBlend.Multiply, "正片叠底", "两张都透光的地方才亮：窗格叠树影"),
            (GoboBlend.ColorBurn, "颜色加深", "叠加图暗的地方把主图压得更暗、对比更强"),
            (GoboBlend.LinearBurn, "线性加深", "两张的亮度相加再减一，比正片叠底更暗"),
            (GoboBlend.DarkerColor, "深色", "每个点整个颜色比，取暗的那张（不混色）"),
        ],
        [
            (GoboBlend.Lighten, "变亮", "每个点取亮的那张：哪张透光都透"),
            (GoboBlend.Screen, "滤色", "哪张透光都亮，比变亮柔和"),
            (GoboBlend.ColorDodge, "颜色减淡", "叠加图亮的地方把主图提得更亮"),
            (GoboBlend.Add, "线性减淡（添加）", "两张的光加在一起"),
            (GoboBlend.LighterColor, "浅色", "每个点整个颜色比，取亮的那张（不混色）"),
        ],
        [
            (GoboBlend.Overlay, "叠加", "按主图：亮的更亮、暗的更暗，叠加图的纹理印在主图上"),
            (GoboBlend.SoftLight, "柔光", "叠加图轻轻提亮或压暗主图"),
            (GoboBlend.HardLight, "强光", "按叠加图：亮的地方滤色、暗的地方正片叠底"),
            (GoboBlend.VividLight, "亮光", "按叠加图加深或减淡，对比很强"),
            (GoboBlend.LinearLight, "线性光", "按叠加图线性提亮或压暗"),
            (GoboBlend.PinLight, "点光", "按叠加图换掉主图的亮部或暗部"),
            (GoboBlend.HardMix, "实色混合", "只剩全亮和全黑，像剪影"),
        ],
        [
            (GoboBlend.Difference, "差值", "两张不一样的地方亮"),
            (GoboBlend.Exclusion, "排除", "像差值，对比低一些"),
            (GoboBlend.Subtract, "减去", "主图减掉叠加图透光的地方"),
            (GoboBlend.Divide, "划分", "主图除以叠加图：叠加图暗的地方主图变亮"),
        ],
        [
            (GoboBlend.Hue, "色相", "用叠加图的色相，主图的明暗和饱和度"),
            (GoboBlend.Saturation, "饱和度", "用叠加图的饱和度，主图的明暗和色相"),
            (GoboBlend.Color, "颜色", "用叠加图的颜色（色相 + 饱和度）、主图的明暗：给图案上色"),
            (GoboBlend.Luminosity, "明度", "用叠加图的明暗、主图的颜色"),
        ],
    ];

    private static readonly (GoboBlend Mode, string Name, string Tip)[] Blends = [.. BlendGroups.SelectMany(g => g)];

    private bool DrawLayers(int i, LightSpec light, ref GoboFx fx)
    {
        var changed = false;
        var overlay = fx.Overlay;
        var style = ImGui.GetStyle();

        // 混合模式 + 不透明度（作用在叠加图上，同 Photoshop 图层面板顶上那一行）
        using (ImRaii.Disabled(overlay is null))
        {
            var mode = fx.Blend;
            var current = Array.FindIndex(Blends, b => b.Mode == mode);
            var avail = ImGui.GetContentRegionAvail().X;
            ImGui.SetNextItemWidth(avail * 0.5f);
            using (var combo = ImRaii.Combo("##blend", Loc.T(Blends[Math.Max(current, 0)].Name), ImGuiComboFlags.HeightLargest))
            {
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(overlay is null ? Loc.T("先加一张叠加图") : Loc.T("混合模式（同 Photoshop）：下拉里指着哪个，预览先换成哪个看看"));
                if (combo)
                    for (var g = 0; g < BlendGroups.Length; g++)
                    {
                        if (g > 0) ImGui.Separator();
                        foreach (var b in BlendGroups[g])
                        {
                            if (ImGui.Selectable(Loc.T(b.Name), b.Mode == fx.Blend) && b.Mode != fx.Blend)
                            {
                                _service.Checkpoint();
                                fx = fx with { Blend = b.Mode };
                                changed = true;
                            }
                            if (ImGui.IsItemHovered())
                            {
                                _hoverBlend = b.Mode;
                                ImGui.SetTooltip(Loc.T(b.Tip));
                            }
                        }
                    }
            }
            ImGui.SameLine();
            var amount = fx.OverlayAmount * 100f;
            if (Slider("##amount", ref amount, 0f, 100f, Loc.T("不透明度 %.0f%%"), 100f, Loc.T("叠加图混进去多少（同 Photoshop 图层的不透明度）"),
                       width: ImGui.GetContentRegionAvail().X))
            {
                fx = fx with { OverlayAmount = amount / 100f };
                changed = true;
            }
        }

        // 两层：叠加图在上、主图在下；点一行选中它——下面的缩略图换的、平面预览里拖的、下面调的都是它
        var icon = new Vector2(ImGui.GetFrameHeight() * 1.2f, ImGui.GetFrameHeight());
        var iconArg = icon / ImGuiHelpers.GlobalScale;   // 传给 IconButton 的尺寸 Dalamud 会再乘界面缩放
        var reserve = (icon.X + style.ItemSpacing.X) * 2;
        if (LayerRow("overlay", Loc.T("叠加图"), overlay, _pickOverlay, OverlayColor, reserve)) _pickOverlay = true;
        ImGui.SameLine();
        using (ImRaii.Disabled(overlay is null))
        {
            if (ImGuiComponents.IconButton("##swap", FontAwesomeIcon.ExchangeAlt, iconArg) && overlay is not null)
            {
                _service.Checkpoint();
                _service.SetGobo(i, overlay);
                fx = fx with { Overlay = light.Gobo, Invert = fx.OverlayInvert, OverlayInvert = fx.Invert };
                changed = true;
                SetStatus(Loc.T("主图和叠加图换了过来"), Green);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(Loc.T("主图和叠加图互换"));
            ImGui.SameLine();
            if (ImGuiComponents.IconButton("##removeOverlay", FontAwesomeIcon.Trash, iconArg))
            {
                _service.Checkpoint();
                fx = fx with { Overlay = null };
                overlay = null;
                _pickOverlay = false;
                changed = true;
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(Loc.T("去掉叠加图"));
        }
        if (LayerRow("main", Loc.T("主图"), light.Gobo, !_pickOverlay, PosegraphTheme.Accent, 0)) _pickOverlay = false;

        ImGui.Spacing();
        if (_pickOverlay && overlay is not null)
        {
            var oScale = fx.OverlayScale;
            var ox = fx.OverlayX;
            var oy = fx.OverlayY;
            var oRoll = fx.OverlayRoll;
            var oInvert = fx.OverlayInvert;
            var oTile = fx.OverlayTile;
            changed |= Slider(Loc.T("大小") + "##o", ref oScale, 0.1f, 8f, "×%.2f", 1f, Loc.T("叠加图印在同一块片子上，1 = 和片子一样大"), true);
            changed |= SliderPair(Loc.T("挪动") + "##o", ref ox, ref oy, -1f, 1f, Loc.T("左右 %.2f"), Loc.T("上下 %.2f"),
                                  Loc.T("在片子上往右（正）/ 左（负）挪，1 = 片子长边"), Loc.T("在片子上往上（正）/ 下（负）挪，1 = 片子长边"));
            changed |= Slider(Loc.T("旋转") + "##o", ref oRoll, -180f, 180f, "%.0f°", 0f, Loc.T("只转叠加图"));
            changed |= Check(Loc.T("反色") + "##o", ref oInvert, Loc.T("叠加图白变黑、黑变白"));
            ImGui.SameLine();
            changed |= Check(Loc.T("平铺") + "##o", ref oTile, Loc.T("叠加图在片子上重复铺满；不勾时叠加图外面不影响主图（同 Photoshop 图层外面是透明的）"));
            fx = fx with { OverlayScale = oScale, OverlayX = ox, OverlayY = oy, OverlayRoll = oRoll, OverlayInvert = oInvert, OverlayTile = oTile };
            UiText.Wrapped(Loc.T("平面预览里拖动挪叠加图（蓝框），滚轮改大小，右键回中"), Grey, ImGui.GetContentRegionAvail().X);
        }
        else if (_pickOverlay)
        {
            UiText.Wrapped(Loc.T("叠加图印在同一块片子上，和主图按混合模式混"), OverlayColor, ImGui.GetContentRegionAvail().X);
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Images, Loc.T("挑一张叠加图"))) AdjustPage = false;   // 到「挑图案」页，点缩略图就设成叠加图
        }
        else
        {
            var invert = fx.Invert;
            changed |= Check(Loc.T("反色"), ref invert, Loc.T("主图白变黑、黑变白：透光的地方挡光，挡光的地方透光"));
            fx = fx with { Invert = invert };
            UiText.Wrapped(Loc.T("主图的大小、位置在「片子」页调；换主图到「挑图案」页"), Grey, ImGui.GetContentRegionAvail().X);
        }
        return changed;
    }

    /// <summary>图层面板的一行：缩略图 + 名字，选中的高亮。返回这一帧有没有点它。</summary>
    private bool LayerRow(string id, string title, string? gobo, bool selected, Vector4 color, float reserve)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var height = 40 * scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X - reserve;
        var clicked = ImGui.Selectable("##layer" + id, selected, ImGuiSelectableFlags.AllowItemOverlap, new Vector2(width, height));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Loc.T("点一下选中这一层：「挑图案」页点缩略图换的、平面预览里拖的都是它"));
        var draw = ImGui.GetWindowDrawList();
        var thumb = height - 6 * scale;
        var at = pos + new Vector2(3 * scale);
        draw.AddRectFilled(at, at + new Vector2(thumb), ImGui.GetColorU32(new Vector4(0, 0, 0, 1)), 3 * scale);
        if (gobo is not null && SourceWrap(gobo) is { Width: > 0, Height: > 0 } wrap)
        {
            var fit = MathF.Min(thumb / wrap.Width, thumb / wrap.Height);
            var size = new Vector2(wrap.Width, wrap.Height) * fit;
            var corner = at + (new Vector2(thumb) - size) / 2;
            draw.AddImage(wrap.Handle, corner, corner + size);
        }
        draw.AddRect(at, at + new Vector2(thumb), ImGui.GetColorU32(selected ? color : new Vector4(1, 1, 1, 0.25f)), 3 * scale, ImDrawFlags.None,
                     selected ? 2 * scale : 1);
        var text = at + new Vector2(thumb + 8 * scale, 0);
        var line = ImGui.GetTextLineHeight();
        draw.AddText(text, ImGui.GetColorU32(color), title);
        var name = gobo is null ? Loc.T("（空：选中后到「挑图案」页挑一张）") : Gobos.DisplayName(gobo);
        draw.AddText(text + new Vector2(0, line + 2 * scale), ImGui.GetColorU32(gobo is null ? Grey : new Vector4(1, 1, 1, 0.9f)),
                     UiText.Ellipsize(name, width - thumb - 14 * scale));
        return clicked;
    }

    private const float MinOverlayScale = 0.1f;
    private const float MaxOverlayScale = 8f;

    private static float SliderWidth() => MathF.Max(120 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 70 * ImGuiHelpers.GlobalScale);

    /// <summary>滑条：拖动前记一步撤销（连续拖算一步），右键回到 reset。</summary>
    private bool Slider(string label, ref float value, float min, float max, string format, float reset, string? tip = null, bool log = false,
                        float? width = null)
    {
        ImGui.SetNextItemWidth(width ?? SliderWidth());
        var changed = ImGui.SliderFloat(label, ref value, min, max, format, log ? ImGuiSliderFlags.Logarithmic : ImGuiSliderFlags.None);
        if (ImGui.IsItemActivated()) _service.Checkpoint("gobofx");
        if (ImGui.IsItemActive()) _dragging = true;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && value != reset)
        {
            _service.Checkpoint();
            value = reset;
            changed = true;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tip is null ? Loc.T("右键归位，Ctrl+点击直接输入数字") : tip + "\n" + Loc.T("右键归位，Ctrl+点击直接输入数字"));
        return changed;
    }

    /// <summary>一行两个滑条（左右、上下），右边是名字（label 里 ## 后面的只当 ID）。</summary>
    private bool SliderPair(string label, ref float a, ref float b, float min, float max, string formatA, string formatB, string tipA, string tipB)
    {
        var style = ImGui.GetStyle();
        var half = (SliderWidth() - style.ItemInnerSpacing.X) / 2;
        var changed = Slider("##a" + label, ref a, min, max, formatA, 0f, tipA, width: half);
        ImGui.SameLine(0, style.ItemInnerSpacing.X);
        changed |= Slider("##b" + label, ref b, min, max, formatB, 0f, tipB, width: half);
        ImGui.SameLine(0, style.ItemInnerSpacing.X);
        var hash = label.IndexOf("##", StringComparison.Ordinal);
        ImGui.TextUnformatted(hash >= 0 ? label[..hash] : label);
        return changed;
    }

    private bool Check(string label, ref bool value, string? tip = null)
    {
        var changed = ImGui.Checkbox(label, ref value);
        if (changed) _service.Checkpoint();   // 灯还没改，记的是改之前的
        if (tip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
        return changed;
    }

    // ---------------- 下面：缩略图

    private void DrawPickMode(int? target)
    {
        var hasGobo = target is { } t && _service.Lights[t].Gobo is not null;
        if (!hasGobo) _pickOverlay = false;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("点缩略图换："));
        ImGui.SameLine();
        if (ImGui.RadioButton(Loc.T("主图"), !_pickOverlay)) _pickOverlay = false;
        ImGui.SameLine();
        using (ImRaii.Disabled(!hasGobo))
            if (ImGui.RadioButton(Loc.T("叠加图"), _pickOverlay)) _pickOverlay = true;
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(hasGobo ? Loc.T("和「图层」页里选中的那一层是同一个；在缩略图上点右键也能直接选换哪一层") : Loc.T("先挂一张主图"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120 * ImGuiHelpers.GlobalScale);
        ImGui.SliderFloat(Loc.T("缩略图大小"), ref _thumb, 56f, 200f, "%.0f");
    }

    private IDalamudTextureWrap? GameWrap(string path)
    {
        try { return _textures.GetFromGame(path).GetWrapOrEmpty(); }
        catch (Exception) { return null; }
    }

    private IDalamudTextureWrap? FileWrap(string path)
    {
        try { return _textures.GetFromFile(path).GetWrapOrEmpty(); }
        catch (Exception) { return null; }
    }

    private void DrawGame(int? target, IEnumerable<Item> items)
    {
        if (!_service.GoboAvailable)
        {
            ImGui.TextColored(Yellow, Loc.T("这里用不了遮罩片"));
            using (ImRaii.Disabled()) DrawGrid(null, items);
            return;
        }
        DrawGrid(target, items);
    }

    private void DrawCustom(int? target)
    {
        if (_service.Custom is not { } custom)
        {
            ImGui.TextDisabled(Loc.T("这里用不了自定义图片"));
            return;
        }
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.FolderOpen, Loc.T("打开文件夹")))
        {
            Directory.CreateDirectory(custom.Folder);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{custom.Folder}\"");
        }
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.SyncAlt, Loc.T("刷新")))
        {
            _service.ReloadCustom();
            _previewImage = null;
            SetStatus(Loc.T("已重新读取文件夹里的图片"), Green);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("改了文件夹里的图片后点一下：灯上的图案按新图重新挂"));
        UiText.Wrapped(Loc.T("把图片放进这个文件夹：白色透光、黑色挡光、透明的地方也挡光，彩色就投出彩色的光。\n"
                             + "PNG、JPG、BMP、WEBP、TIFF 都行，长边超过 1024 会缩小；没调整时游戏把图拉伸铺满光斑，调过任何一项后按片子的宽、高印在片子上。"),
                       Grey, ImGui.GetContentRegionAvail().X);
        ImGui.TextDisabled(custom.Folder);
        var files = custom.List();
        if (files.Count == 0)
        {
            ImGui.TextColored(Yellow, Loc.T("文件夹里还没有图片"));
            return;
        }
        DrawGrid(target, files.Select(f =>
        {
            var full = Path.Combine(custom.Folder, f);
            return new Item(CustomGobos.IdOf(f), Path.GetFileNameWithoutExtension(f), f, () => FileWrap(full));
        }));
    }

    /// <summary>
    /// 缩略图网格：主图描主题色边、叠加图描蓝边；点一下换主图或设成叠加图；悬停看大图。target 为 null 时只能看不能点。
    /// </summary>
    private void DrawGrid(int? target, IEnumerable<Item> items)
    {
        using var child = ImRaii.Child("##goboGrid", Vector2.Zero);
        if (!child) return;
        var scale = ImGuiHelpers.GlobalScale;
        var cell = _thumb * scale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (cell + spacing)));
        var current = target is { } t ? _service.Lights[t] : null;
        var column = 0;
        foreach (var item in items)
        {
            if (column > 0) ImGui.SameLine();
            using (ImRaii.PushId(item.Id))
            using (ImRaii.Group())
            {
                var pos = ImGui.GetCursorScreenPos();
                var draw = ImGui.GetWindowDrawList();
                draw.AddRectFilled(pos, pos + new Vector2(cell), ImGui.GetColorU32(new Vector4(0, 0, 0, 1)), 4 * scale);
                if (item.Wrap() is { } wrap && wrap.Width > 0)
                {
                    // 等比放进格子里（游戏的贴图有 1:2、2:1 的）
                    var fit = MathF.Min(cell / wrap.Width, cell / wrap.Height);
                    var size = new Vector2(wrap.Width, wrap.Height) * fit;
                    ImGui.SetCursorScreenPos(pos + (new Vector2(cell) - size) / 2);
                    ImGui.Image(wrap.Handle, size);
                }
                ImGui.SetCursorScreenPos(pos);
                if (ImGui.InvisibleButton("##pick", new Vector2(cell)) && target is { } light)
                    Pick(light, item, _pickOverlay);
                var hovered = ImGui.IsItemHovered();
                if (hovered && target is not null && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) _requestClose = true;   // 双击：挑完就关
                if (target is { } menuLight && ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("##pickMenu");
                using (var menu = ImRaii.Popup("##pickMenu"))
                    if (menu.Success && target is not null)
                    {
                        var t2 = target.Value;
                        ImGui.TextDisabled(item.Name);
                        if (ImGui.Selectable(Loc.T("换成主图"))) Pick(t2, item, false);
                        using (ImRaii.Disabled(current?.Gobo is null))
                            if (ImGui.Selectable(Loc.T("设为叠加图"))) Pick(t2, item, true);
                    }
                var main = current?.Gobo == item.Id;
                var over = current?.GoboFx?.Overlay == item.Id;
                if (main || over || hovered)
                    draw.AddRect(pos, pos + new Vector2(cell),
                                 ImGui.GetColorU32(main ? PosegraphTheme.Accent : over ? OverlayColor : new Vector4(1, 1, 1, 0.6f)),
                                 4 * scale, ImDrawFlags.None, main || over ? 3 * scale : 1.5f * scale);
                if (hovered && !ImGui.IsPopupOpen("##pickMenu")) DrawPreview(item, target is null);
                ImGui.TextUnformatted(UiText.Ellipsize(item.Name, cell));
            }
            column = (column + 1) % columns;
        }
    }

    private void DrawPreview(Item item, bool readOnly)
    {
        using var tip = ImRaii.Tooltip();
        if (item.Wrap() is { } wrap && wrap.Width > 0)
        {
            var side = 256 * ImGuiHelpers.GlobalScale;
            var fit = MathF.Min(side / wrap.Width, side / wrap.Height);
            ImGui.Image(wrap.Handle, new Vector2(wrap.Width, wrap.Height) * fit);
        }
        ImGui.TextUnformatted(item.Name);
        ImGui.TextDisabled(item.Tip);
        if (_service.GoboError(item.Id) is { } error) ImGui.TextColored(Yellow, error);
        if (readOnly) ImGui.TextColored(Yellow, Loc.T("先在灯光窗口里打光"));
        else ImGui.TextColored(Grey, _pickOverlay ? Loc.T("左键：设为叠加图；双击：设好并关上；右键：选换哪一层")
                                                  : Loc.T("左键：换成主图；双击：换好并关上；右键：选换哪一层"));
    }

    private void Pick(int light, Item item, bool overlay)
    {
        _service.Checkpoint();
        _service.SelectedLight = light;
        var name = LightName(light);
        var spec = _service.Lights[light];
        if (overlay && spec.Gobo is not null)
        {
            _service.SetGoboFx(light, (spec.GoboFx ?? GoboFx.Default) with { Overlay = item.Id });
            _pickOverlay = true;
            _jumpPage = Page.Layers;   // 跳到「调片子」的「图层」页调混合模式
            AdjustPage = true;
            SetStatus(Loc.F("「{0}」叠加了「{1}」", name, item.Name), Green);
            return;
        }
        var toSpot = _service.SetGobo(light, item.Id);
        SetStatus(toSpot ? Loc.F("「{0}」换成了聚光并挂上「{1}」", name, item.Name) : Loc.F("「{0}」挂上了「{1}」", name, item.Name), Green);
    }

    private void SetStatus(string text, Vector4 color)
    {
        _status = text;
        _statusColor = color;
    }
}
