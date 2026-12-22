using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Posegraph.Lighting;
using Posegraph.Shots;

namespace Posegraph.UI;

/// <summary>
/// 构图页的「自动镜头」：选景别、角度、高低、焦距，镜头自动对准主窗口当前的角色（只动镜头，不动人）。
/// 点任一选项就重新摆；机位按构图框的比例和等效焦距算（见 ShotPlanner），摆的时候和视频跟拍一样逐帧闭环修正视线。
/// 摆好后可以用「微调」再推远拉近、左右绕、上下抬一点（这一次机位的临时量，不存配置）。
/// 第一次摆之前记下原来的镜头，「还原镜头」放回去。
/// 下面的「构图体检」实时检查当前镜头（手动摆的也算）的常见构图毛病，列在界面上，并在游戏画面上标出位置（见 ShotCheck）。
/// </summary>
public sealed partial class CompositionWindow
{
    private static readonly (string Key, string Label, string Tip)[] ShotSizes =
    [
        ("ecu", "大特写", "眼睛到嘴，只拍脸的一部分，看眼神"),
        ("close", "特写", "头部，带一点脖子"),
        ("mcu", "近景", "胸口以上"),
        ("medium", "半身", "腰以上；举过腰的手也拍进去"),
        ("cowboy", "七分身", "大腿中间以上，站姿和手上的动作都拍得到"),
        ("full", "全身", "从头到脚"),
        ("wide", "远景", "全身，人在画面里小一些，带上周围的场景"),
    ];

    private static readonly (string Key, string Label, string Tip)[] ShotAngles =
    [
        ("front", "正面", "正对着脸"),
        ("slight", "微侧", "略侧一点（约 18°），比正脸更耐看"),
        ("threequarter", "3/4 侧", "从脸的斜前方拍（约 40°），最常用的人像角度"),
        ("side", "侧面", "从侧面拍，拍出侧脸轮廓"),
        ("back", "背影", "从背后拍"),
    ];

    private static readonly (string Key, string Label, string Tip)[] ShotHeights =
    [
        ("top", "顶拍", "从高处往下拍，脸仍然看得见（站着约 50°，抬头或躺着时更高）"),
        ("high", "俯拍", "从上往下拍（约 30°），显得小巧、可爱"),
        ("slighthigh", "略俯", "稍微从上往下拍（约 12°），显脸小"),
        ("eye", "平视", "镜头和眼睛一样高（全身时和身体中间一样高）"),
        ("slightlow", "略仰", "稍微从下往上拍（约 10°），显腿长"),
        ("low", "仰拍", "从下往上拍（约 25°），显得高大、有气势"),
    ];

    private static readonly (string Key, string Label, string Tip)[] ShotFocals =
    [
        ("0", "自动", "按景别选（大特写 105、特写 / 近景 85、半身 / 七分身 50、全身 35、远景 28），离脸太近时自动换更长的焦距、站远一点，脸不变形"),
        ("24", "24", "广角：透视强，近大远小明显"),
        ("35", "35", "人文：带环境"),
        ("50", "50", "标准：接近人眼"),
        ("85", "85", "人像：脸不变形"),
        ("135", "135", "长焦：背景压缩、虚化感强"),
        ("-1", "不变", "保持现在的焦距，只改位置和角度"),
    ];

    /// <summary>体检里切到的关节（ShotIssue.Joint）→ 界面上的叫法。</summary>
    private static readonly Dictionary<string, string> JointNames = new()
    {
        ["wrist"] = "手腕", ["elbow"] = "手肘", ["knee"] = "膝盖", ["ankle"] = "脚踝", ["neck"] = "脖子",
    };

    /// <summary>读角色的脸和骨骼（由 Plugin 接上灯光服务的 ReadShapeAsync）。</summary>
    public Func<int?, Task<PersonShape?>>? ReadShape { get; set; }

    /// <summary>主窗口当前的角色。</summary>
    public Func<int?>? Actor { get; set; }

    private sealed record CameraSnapshot(float Distance, Vector2 Angle, Vector2 Pan, float Roll, float Zoom, (float Min, float Max) Limits);

    /// <summary>自动镜头这一段的排版：标签列宽、按钮区宽（各行都铺满到同一个右边）、选项按钮之间的间距。</summary>
    private readonly record struct ShotLayout(float LabelW, float Area, float Gap);

    // 标签列 + 按钮区至少这么宽（未缩放的像素）；焦距那行更宽时按焦距那行。景别一行七个按钮中文放得下，英文分成两行
    private const float ShotRowWidth = 460f;

    private int _shotVersion;
    private volatile bool _shotRunning;
    private CameraSnapshot? _shotUndo;   // 第一次自动摆镜头之前的镜头（离开 GPose 后作废）
    private bool _sliderEditing;          // 正在拖荷兰角 / 微调滑条（松手才重新摆）

    // 微调：这一次机位的临时量，不存配置；换景别、角度、高低、换一边时归零
    private float _fineDistance = 100f;   // 远近（%），小于 100 更近
    private float _fineOrbit;             // 左右绕（度）
    private float _fineLift;              // 上下（度）

    private bool FineIsZero => _fineDistance == 100f && _fineOrbit == 0 && _fineLift == 0;

    private void ResetFine() => (_fineDistance, _fineOrbit, _fineLift) = (100f, 0f, 0f);

    private static ShotLayout Layout()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var gap = 4 * scale;
        var labelW = new[] { "景别", "角度", "高低", "焦距", "荷兰角", "微调" }.Max(l => ImGui.CalcTextSize(Loc.T(l)).X) + 10 * scale;
        var focal = ButtonWidths(ShotFocals, 38 * scale).Sum() + gap * (ShotFocals.Length - 1);
        return new ShotLayout(labelW, MathF.Max(focal, ShotRowWidth * scale - labelW), gap);
    }

    private void DrawManualShot()
    {
        var gposing = _clientState.IsGPosing;
        if (Rotation != 0) return;
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var layout = Layout();
        var left = layout.LabelW + style.WindowPadding.X;
        var changed = false;

        if (ShotRow(Loc.T("景别"), "size", ShotSizes, _config.AutoShotSize, 44 * scale, layout) is { } size)
        {
            _config.AutoShotSize = size;
            ResetFine();
            changed = true;
        }
        // 角度一行的最后是「换一边」按钮：按钮区让出它的位置
        var flipW = ImGui.GetFrameHeight() + 6 * scale;
        if (ShotRow(Loc.T("角度"), "angle", ShotAngles, _config.AutoShotAngle, 44 * scale, layout, flipW + layout.Gap) is { } angle)
        {
            _config.AutoShotAngle = angle;
            ResetFine();
            changed = true;
        }
        ImGui.SameLine(0, layout.Gap);
        using (ImRaii.Disabled(_config.AutoShotAngle is "front" or "back" && _config.AutoShotSide == 0 || !gposing))
            if (ImGuiComponents.IconButton("##shotFlip", FontAwesomeIcon.ExchangeAlt, new Vector2(flipW, ImGui.GetFrameHeight()) / scale))   // 这里的尺寸 Dalamud 会再乘界面缩放
            {
                _config.AutoShotSide = -(_config.AutoShotSide != 0 ? _config.AutoShotSide : _lastSide);
                ResetFine();
                changed = true;
            }
        Tip(Loc.T("换到角色的另一边拍"));
        if (ShotRow(Loc.T("高低"), "height", ShotHeights, _config.AutoShotHeight, 44 * scale, layout) is { } height)
        {
            _config.AutoShotHeight = height;
            ResetFine();
            changed = true;
        }
        var focal = _config.AutoShotFocal.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        if (ShotRow(Loc.T("焦距"), "focal", ShotFocals, focal, 38 * scale, layout) is { } picked)
        {
            _config.AutoShotFocal = float.Parse(picked, System.Globalization.CultureInfo.InvariantCulture);
            changed = true;
        }

        // 荷兰角 + 视线留空：滑条铺到勾选框前面
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("荷兰角"));
        ImGui.SameLine(left);
        var leadText = Loc.T("视线留空");
        var checkW = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize(leadText).X;
        var dutch = _config.AutoShotDutch;
        if (ReleaseSlider("##shotDutch", ref dutch, -30f, 30f, "%.0f°", 0f, layout.Area - checkW - style.ItemSpacing.X,
                          Loc.T("画面歪一个角度，显得不安、有动感；0 为不歪。松手后重新摆，右键归零")))
            changed = true;
        _config.AutoShotDutch = dutch;
        ImGui.SameLine();
        var lead = _config.AutoShotThirds;
        if (ImGui.Checkbox(leadText, ref lead))
        {
            _config.AutoShotThirds = lead;
            changed = true;
        }
        Tip(Loc.T("侧着拍时把人放在一边，视线前面留出空间；越侧偏得越多。不勾就放在正中"));

        // 微调：三个滑条 + 归零
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("微调"));
        Tip(Loc.T("摆好之后小改，不用回去拖 GPose 镜头。换景别、角度、高低或换一边时自动归零"));
        ImGui.SameLine(left);
        var resetText = Loc.T("归零");
        var resetW = ImGui.CalcTextSize(resetText).X + style.FramePadding.X * 2;
        var sliderW = (layout.Area - resetW - layout.Gap * 3) / 3;
        changed |= ReleaseSlider("##shotDistance", ref _fineDistance, 50f, 200f, Loc.T("远近 %.0f%%"), 100f, sliderW,
                                 Loc.T("镜头离人远一点 / 近一点：小于 100% 更近。松手后重新摆，右键归零"), ImGuiSliderFlags.Logarithmic);
        ImGui.SameLine(0, layout.Gap);
        changed |= ReleaseSlider("##shotOrbit", ref _fineOrbit, -45f, 45f, Loc.T("左右绕 %.0f°"), 0f, sliderW,
                                 Loc.T("镜头绕着人往左 / 右多转一点。松手后重新摆，右键归零"));
        ImGui.SameLine(0, layout.Gap);
        changed |= ReleaseSlider("##shotLift", ref _fineLift, -30f, 30f, Loc.T("上下 %.0f°"), 0f, sliderW,
                                 Loc.T("镜头绕着人往上抬 / 往下压一点。松手后重新摆，右键归零"));
        ImGui.SameLine(0, layout.Gap);
        using (ImRaii.Disabled(FineIsZero))
            if (ImGui.Button(resetText + "##shotFineReset", new Vector2(resetW, 0)))
            {
                ResetFine();
                changed = true;
            }
        Tip(Loc.T("三个微调都归零，重新摆"));

        using (ImRaii.Disabled(!gposing || _shotRunning))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Video, Loc.T("摆镜头")))
                PlaceShot();
        Tip(gposing ? Loc.T("按上面的选项摆镜头，对准主窗口当前的角色（只动镜头，不动人）。角色换了位置或姿势后再点一次")
                    : Loc.T("进入 GPose 后才能用"));
        if (!changed) return;
        _pi.SavePluginConfig(_config);
        // 上一次还在摆也照样重摆：PlaceShot 里按版本号作废旧的那次，不然连点两个选项后一个会被丢掉、镜头和选项对不上
        if (gposing) PlaceShot();
    }

    /// <summary>松手才算改了的滑条（拖动中不重新摆，和荷兰角一样）；右键归到 reset。返回这一帧要不要重新摆。</summary>
    private bool ReleaseSlider(string id, ref float value, float min, float max, string format, float reset, float width, string tip,
                               ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        ImGui.SetNextItemWidth(width);
        var v = value;
        if (ImGui.SliderFloat(id, ref v, min, max, format, flags))
        {
            value = MathF.Round(v) + 0f;   // + 0f：把 -0 变成 0，免得显示「-0°」
            _sliderEditing = true;
        }
        var changed = false;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && value != reset)
        {
            value = reset;
            changed = true;
        }
        if (ImGui.IsItemDeactivatedAfterEdit() && _sliderEditing)
        {
            _sliderEditing = false;
            changed = true;
        }
        Tip(tip);
        return changed;
    }

    /// <summary>选项按钮按文字的宽度（至少 minW）。</summary>
    private static float[] ButtonWidths((string Key, string Label, string Tip)[] items, float minW)
    {
        var pad = ImGui.GetStyle().FramePadding.X * 2 + 4 * ImGuiHelpers.GlobalScale;
        return items.Select(item => MathF.Max(minW, ImGui.CalcTextSize(Loc.T(item.Label)).X + pad)).ToArray();
    }

    /// <summary>按钮放不下一行时分成几行：行数尽量少，每行个数尽量平均（前面的行多一个）。返回每行的个数。</summary>
    private static int[] Lines(float[] widths, float area, float gap)
    {
        var n = widths.Length;
        for (var rows = 1; rows < n; rows++)
        {
            var counts = Enumerable.Range(0, rows).Select(r => n / rows + (r < n % rows ? 1 : 0)).ToArray();
            var start = 0;
            var fits = true;
            foreach (var count in counts)
            {
                if (widths.Skip(start).Take(count).Sum() + gap * (count - 1) > area + 0.5f) fits = false;
                start += count;
            }
            if (fits) return counts;
        }
        return Enumerable.Repeat(1, n).ToArray();
    }

    /// <summary>
    /// 一行单选按钮（左边标签），返回这一帧点中的那一项（没点为 null）。按钮按文字宽、放不下就分几行，
    /// 每行再把多出的宽度平分给按钮，铺满到按钮区的右边（trailing：行尾留给别的控件的宽度）。
    /// </summary>
    private static string? ShotRow(string label, string id, (string Key, string Label, string Tip)[] items, string current, float minW,
                                   ShotLayout layout, float trailing = 0)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        var left = layout.LabelW + ImGui.GetStyle().WindowPadding.X;
        ImGui.SameLine(left);
        var widths = ButtonWidths(items, minW);
        var area = layout.Area - trailing;
        string? picked = null;
        var start = 0;
        foreach (var count in Lines(widths, area, layout.Gap))
        {
            if (start > 0) ImGui.SetCursorPosX(left);
            var natural = widths.Skip(start).Take(count).Sum() + layout.Gap * (count - 1);
            var extra = MathF.Max(0, (area - natural) / count);
            for (var i = start; i < start + count; i++)
            {
                var (key, text, tip) = items[i];
                if (i > start) ImGui.SameLine(0, layout.Gap);
                using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.55f }, current == key))
                    if (ImGui.Button(Loc.T(text) + "##shot" + id + key, new Vector2(widths[i] + extra, 0)) && current != key)
                        picked = key;
                Tip(Loc.T(tip));
            }
            start += count;
        }
        return picked;
    }

    private int _lastSide = 1;   // 上一次摆镜头时镜头在哪一边（「换一边」在自动模式下从这边换过去）

    /// <summary>按现在的选项摆镜头。视角和构图框在这一帧读好（ImGui 视口），读骨骼、算机位、逐帧摆在后台。</summary>
    private void PlaceShot()
    {
        if (ReadShape is not { } read || !_clientState.IsGPosing || GposeCamera.Projection() is not { } proj) return;
        var size = _config.AutoShotSize switch
        {
            "ecu" => ShotSize.ExtremeClose,
            "close" => ShotSize.Close,
            "medium" => ShotSize.Medium,
            "cowboy" => ShotSize.Cowboy,
            "full" => ShotSize.Full,
            "wide" => ShotSize.Wide,
            _ => ShotSize.MediumClose,
        };
        var angle = _config.AutoShotAngle switch
        {
            "front" => ShotAngle.Front,
            "slight" => ShotAngle.Slight,
            "side" => ShotAngle.Side,
            "back" => ShotAngle.Back,
            _ => ShotAngle.ThreeQuarter,
        };
        var height = _config.AutoShotHeight switch
        {
            "top" => ShotHeight.Top,
            "high" => ShotHeight.High,
            "slighthigh" => ShotHeight.SlightHigh,
            "slightlow" => ShotHeight.SlightLow,
            "low" => ShotHeight.Low,
            _ => ShotHeight.Eye,
        };
        var lens = CurrentLens();
        // 自动：按景别的焦距起步，离脸太近时由 ShotPlanner 换更长的焦距（最长到 GPose 视角下限对应的焦距）
        var autoFocal = _config.AutoShotFocal == 0 ? ShotPlanner.DefaultFocal(size) : (float?)null;
        var fixedFov = _config.AutoShotFocal > 0 ? lens.Fov(_config.AutoShotFocal) : proj.FovY;
        var actor = Actor?.Invoke();
        var sideSetting = _config.AutoShotSide;
        var dutch = _config.AutoShotDutch;
        var lead = _config.AutoShotThirds;
        var (distance, orbit, lift) = (_fineDistance / 100f, _fineOrbit, _fineLift);
        var label = Loc.T(Array.Find(ShotSizes, s => s.Key == _config.AutoShotSize).Label ?? "");

        var version = Interlocked.Increment(ref _shotVersion);
        _autoIndex = -1;
        _shotRunning = true;
        SetStatus(Loc.T("正在摆镜头…"), Grey);
        Task.Run(async () =>
        {
            try
            {
                if (await ReadBody(read, actor) is not { } shape)
                {
                    SetStatus(Loc.T("读不到角色的骨骼：确认在 GPose 里、Brio 正常，主窗口选了角色"), Yellow);
                    return;
                }
                var now = await _framework.RunOnTick(() => GposeCamera.Pose());
                if (now is not { } pose)
                {
                    SetStatus(Loc.T("读不到 GPose 镜头"), Yellow);
                    return;
                }
                var side = sideSetting != 0 ? sideSetting : ShotPlanner.SideOf(shape.Subject, shape.Rotation, pose.Position);
                _lastSide = side;
                var request = new ShotRequest(size, angle, side, height, dutch, lead) { DistanceScale = distance, Orbit = orbit, Lift = lift };
                ShotPlan plan;
                float fovY;
                float? longer = null;   // 焦距被自动加长时的焦距（mm）
                if (autoFocal is { } start)
                {
                    if (ShotPlanner.PlanWithFocal(shape.Subject, shape.Rotation, shape.Bones, request, start, lens.MaxFocal, lens.Tan) is not { } result)
                    {
                        SetStatus(Loc.T("角色的骨骼不全，算不出机位"), Yellow);
                        return;
                    }
                    (plan, fovY) = (result.Plan, lens.Fov(result.Focal));
                    if (result.Focal > start + 0.5f) longer = result.Focal;
                }
                else
                {
                    var (tanV, tanH) = lens.TanOf(fixedFov);
                    if (ShotPlanner.Plan(shape.Subject, shape.Rotation, shape.Bones, request, tanV, tanH) is not { } fixedPlan)
                    {
                        SetStatus(Loc.T("角色的骨骼不全，算不出机位"), Yellow);
                        return;
                    }
                    (plan, fovY) = (fixedPlan, fixedFov);
                }
                if (!await MoveCamera(plan, fovY, version)) return;
                if (longer is { } mm)
                    SetStatus(Loc.F("已摆好{0}镜头，离角色 {1:0.0} 米，焦距自动加长到 {2:0}mm（离得太近脸会变形）", label, plan.Distance, mm), Green);
                else
                    SetStatus(Loc.F("已摆好{0}镜头，离角色 {1:0.0} 米（镜头穿墙时换个角度或往空旷处挪人）", label, plan.Distance), Green);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, Yellow);
            }
            finally
            {
                if (version == _shotVersion) _shotRunning = false;
            }
        });
    }

    /// <summary>退出了 GPose（由 Plugin 调用）：正在摆的停下，「还原镜头」「换一个」作废——下次进来是新的镜头。</summary>
    public void LeaveGpose()
    {
        Interlocked.Increment(ref _shotVersion);
        _shotRunning = false;
        (_shotUndo, _autoIndex) = (null, -1);
    }

    private void RestoreShot()
    {
        if (_shotUndo is not { } saved) return;
        Interlocked.Increment(ref _shotVersion);
        _shotUndo = null;
        _autoIndex = -1;
        _framework.RunOnTick(() =>
        {
            GposeCamera.WriteLimits(saved.Limits);
            GposeCamera.Write(new CameraRequest
            {
                Distance = saved.Distance, Angle = [saved.Angle.X, saved.Angle.Y], Pan = [saved.Pan.X, saved.Pan.Y],
                Roll = saved.Roll, Zoom = saved.Zoom, Snap = true,
            });
        });
        _shotRunning = false;
        SetStatus(Loc.T("镜头已还原"), Green);
    }

    // ---------- 构图体检 ----------

    private const long CheckInterval = 700;   // 读骨骼的间隔（毫秒）：经 Brio IPC 取姿势不算便宜；镜头每帧现读

    private PersonShape? _checkShape;          // 最近一次读到的骨骼
    private volatile bool _checkLoaded;        // 这次进 GPose 以来读回来过（读到或没读到）
    private volatile bool _checkReading;       // 上一次读还没回来就不发下一次
    private int _checkEpoch;                   // 离开 GPose / 关掉体检时加一，之前发出的读取作废
    private long _checkAt;                     // 上一次发出读取的时间
    private List<ShotIssue> _checkIssues = []; // 这一帧的问题（游戏画面上的标记用）
    private long _checkShown;                  // 上一次画体检的时间：页面没显示时画面上也不标

    /// <summary>构图体检：开关 + 问题列表。列表至少三行高，问题多少变化时下面的内容不上下跳。</summary>
    private void DrawShotCheck()
    {
        var layout = Layout();
        var show = _config.ShotCheckShow;
        if (ImGui.Checkbox(Loc.T("实时提示") + "##shotCheck", ref show))
        {
            _config.ShotCheckShow = show;
            _pi.SavePluginConfig(_config);
        }
        Tip(Loc.T("一边摆镜头一边检查常见的构图毛病：画框切在关节上、头顶留白、视线朝向、离脸太近、画面微歪；有问题的地方在游戏画面上用黄圈标出"));
        if (!show)
        {
            ForgetCheck();
            _checkIssues = [];
            return;
        }

        var issues = new List<ShotIssue>();
        string? note = null;
        if (!_clientState.IsGPosing)
        {
            ForgetCheck();
            note = Loc.T("进入 GPose 后可用");
        }
        else if (Rotation != 0)
            note = Loc.T("镜头顺旋 / 逆旋时不做体检");
        else if (ReadShape is not { } read)
            note = Loc.T("读不到角色（主窗口选了角色吗？）");
        else
        {
            PollShape(read);
            if (!_checkLoaded) note = Loc.T("正在读角色…");
            else if (_checkShape is not { } shape) note = Loc.T("读不到角色（主窗口选了角色吗？）");
            else if (GposeCamera.Pose() is not { } pose) note = Loc.T("读不到 GPose 镜头");
            else
            {
                // 和 PlaceShot 一样按构图框（不显示构图框时按整个画面），视角用镜头现在的
                var vp = ImGui.GetMainViewport().Size;
                var region = _config.FrameShow ? FrameRect(vp).Size : vp;
                var tan = MathF.Tan(pose.FovY / 2);
                issues = ShotCheck.Inspect(shape.Subject, shape.Bones, pose, tan * region.Y / vp.Y, tan * region.X / vp.Y);
                if (issues.Count == 0) note = Loc.T("没发现问题");
            }
        }
        _checkIssues = issues;
        _checkShown = Environment.TickCount64;

        var scale = ImGuiHelpers.GlobalScale;
        var x0 = ImGui.GetCursorPosX();
        var y0 = ImGui.GetCursorPosY();
        var lineH = ImGui.GetTextLineHeight();
        var dot = ImGui.GetColorU32(Yellow);
        // 折行位置：至少到选项行的右边；窗口被别的内容撑得更宽时用满（只用已有的宽度，不会把窗口撑宽）
        ImGui.PushTextWrapPos(x0 + MathF.Max(layout.LabelW + layout.Area, ImGui.GetContentRegionAvail().X));
        if (note is not null) ImGui.TextDisabled(note);
        foreach (var issue in issues)
        {
            var p = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddCircleFilled(p + new Vector2(5 * scale, lineH / 2), 3.5f * scale, dot);
            ImGui.SetCursorPosX(x0 + 15 * scale);
            ImGui.TextUnformatted(Describe(issue));
        }
        ImGui.PopTextWrapPos();
        var used = ImGui.GetCursorPosY() - y0;
        var min = 3 * ImGui.GetTextLineHeightWithSpacing();
        if (used < min - 0.5f) ImGui.Dummy(new Vector2(1, MathF.Max(0, min - used - ImGui.GetStyle().ItemSpacing.Y)));
    }

    /// <summary>隔一会儿在后台读一次角色骨骼（上一次没回来就不发）。</summary>
    private void PollShape(Func<int?, Task<PersonShape?>> read)
    {
        var now = Environment.TickCount64;
        if (_checkReading || now - _checkAt < CheckInterval) return;
        _checkReading = true;
        _checkAt = now;
        var actor = Actor?.Invoke();
        var epoch = _checkEpoch;
        Task.Run(async () =>
        {
            PersonShape? shape = null;
            try
            {
                shape = await ReadBody(read, actor);
            }
            catch (Exception)
            {
                // 读失败（Brio 没装、角色没了）当成读不到角色，界面上会提示
            }
            finally
            {
                if (epoch == _checkEpoch)
                {
                    _checkShape = shape;
                    _checkLoaded = true;
                }
                _checkReading = false;
            }
        });
    }

    /// <summary>体检没显示（「手动选机位」收着）：不读骨骼，画面上也不标。</summary>
    private void StopShotCheck()
    {
        ForgetCheck();
        _checkIssues = [];
    }

    /// <summary>丢掉读到的骨骼（离开 GPose、关掉体检时），下次一开始就重新读。</summary>
    private void ForgetCheck()
    {
        if (!_checkLoaded && _checkShape is null && _checkAt == 0) return;
        Interlocked.Increment(ref _checkEpoch);
        _checkShape = null;
        _checkLoaded = false;
        _checkAt = 0;
    }

    private static string Describe(ShotIssue issue) => issue.Kind switch
    {
        // 英文表里关节名首字母大写（别处当标题用），放进句子里改成小写；中文不受影响
        ShotIssueKind.JointCut => Loc.F("画框切在{0}上：挪一点，让它切在两个关节之间",
                                        Loc.T(JointNames.GetValueOrDefault(issue.Joint, "关节")).ToLowerInvariant()),
        ShotIssueKind.HeadroomLarge => Loc.F("头顶上面空得多（占画面 {0}%）：镜头压低一点或拉近", (int)MathF.Round(issue.Value * 100)),
        ShotIssueKind.HeadroomTight => issue.Value >= 0 ? Loc.T("头顶太贴边：留一点空") : Loc.T("头顶被切掉一点：要么留出头顶，要么干脆切到额头"),
        ShotIssueKind.FacingOut => Loc.T("人正朝着画框边：把人往另一侧放，视线前面留出空间"),
        ShotIssueKind.FaceTooClose => Loc.F("镜头离脸只有 {0:0.0} 米，脸会变形：站远一点，换长一点的焦距", issue.Value),
        ShotIssueKind.SlightTilt => Loc.F("画面歪了 {0:0.0}°，像没端平：摆正，或者歪得明显一点", MathF.Abs(issue.Value)),
        _ => "",
    };

    /// <summary>游戏画面上标出体检问题的位置：黄色圆环（画面微歪没有具体位置，不标）。区域同体检：显示构图框时按框，否则整个画面。</summary>
    private void DrawCheckMarks()
    {
        if (!_config.ShotCheckShow || Rotation != 0 || _checkIssues.Count == 0 || Environment.TickCount64 - _checkShown > 1000) return;
        var vp = ImGui.GetMainViewport();
        var (min, size) = _config.FrameShow ? FrameRect(vp.Size) : (Vector2.Zero, vp.Size);
        min += vp.Pos;
        var dl = ImGui.GetBackgroundDrawList(vp);
        var scale = ImGuiHelpers.GlobalScale;
        var ring = ImGui.GetColorU32(Yellow with { W = 0.95f });
        var shadow = ImGui.GetColorU32(new Vector4(0, 0, 0, 0.45f));
        var r = 16 * scale;
        var width = MathF.Round(3 * scale);
        foreach (var issue in _checkIssues)
        {
            if (issue.Kind == ShotIssueKind.SlightTilt) continue;
            var c = min + issue.Screen * size;
            dl.AddCircle(c, r, shadow, 40, width + 3);   // 深色底边：亮背景上也看得清
            dl.AddCircle(c, r, ring, 40, width);
        }
    }
}
