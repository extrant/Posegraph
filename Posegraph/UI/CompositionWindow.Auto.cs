using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Posegraph.Lighting;
using Posegraph.Shots;

namespace Posegraph.UI;

/// <summary>
/// 构图页的「自动构图」：一个按钮，按角色现在的姿势自己决定景别、角度、高低和焦距并摆好镜头（挑选规则见 AutoShot）；
/// 不喜欢就「换一个」。不用先选任何东西，画幅按现在的构图框。
/// </summary>
public sealed partial class CompositionWindow
{
    private const int AutoCount = 8;       // 「换一个」轮流的机位数
    private const float WallGap = 0.2f;    // 镜头离墙至少这么远（米）

    private List<AutoPick> _autoPicks = [];
    private volatile int _autoIndex = -1;  // 现在是第几个；-1 = 镜头不是自动构图摆的（还没用、手动摆过、还原过）
    private PersonShape? _autoShape;       // 挑的时候角色的样子：姿势变了「换一个」就重新挑
    private (int? Actor, Vector2 Region) _autoFor;
    private bool _manualOpen;              // 「手动选机位」展开着（每次开游戏默认收起）

    private void DrawAutoCompose()
    {
        var gposing = _clientState.IsGPosing;
        if (Rotation != 0)
        {
            ImGui.TextColored(Yellow, Loc.T("镜头顺旋 / 逆旋时用不了自动构图：先在下面「改回普通」"));
            return;
        }
        var scale = ImGuiHelpers.GlobalScale;
        // 按钮高一点：加大内边距，字还在正中
        var padding = ImGui.GetStyle().FramePadding;
        using var tall = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding with { Y = padding.Y + 4 * scale });
        using (ImRaii.Disabled(!gposing || _shotRunning))
        {
            using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.75f }))
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Magic, Loc.T("自动构图") + "##autoCompose", size: new Vector2(150, 0)))   // 这里的尺寸 Dalamud 会再乘界面缩放
                    Compose(next: false);
            Tip(gposing ? Loc.T("看角色现在的姿势，自动决定拍多大、从哪个角度拍、用多长的焦距，并避开墙。只动镜头，不动人")
                        : Loc.T("进入 GPose 后才能用"));
            ImGui.SameLine();
            using (ImRaii.Disabled(_autoIndex < 0))
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Random, Loc.T("换一个")))
                    Compose(next: true);
            Tip(Loc.T("换一个不一样的拍法（景别或角度不同），转一圈后回到第一个"));
        }
        UiText.SameLineIfFits(UiText.IconButtonWidth(Loc.T("还原镜头")));
        using (ImRaii.Disabled(!gposing || _shotUndo is null || _shotRunning))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Undo, Loc.T("还原镜头")))
                RestoreShot();
        Tip(Loc.T("放回第一次自动摆镜头之前的镜头"));

        tall.Pop();
        // 一直占一行，摆好前后下面的内容不跳
        var picks = _autoPicks;
        var index = _autoIndex;
        ImGui.TextDisabled(!gposing ? Loc.T("进入 GPose 后可用")
                           : _shotRunning ? Loc.T("正在摆镜头…")
                           : index >= 0 && index < picks.Count ? $"{Name(picks[index])} · {index + 1}/{picks.Count}"
                           : Loc.T("按现在的姿势和构图框自动选机位"));
    }

    private static string Name(AutoPick pick)
    {
        var size = pick.Size switch
        {
            ShotSize.Close => "特写", ShotSize.MediumClose => "近景", ShotSize.Medium => "半身", ShotSize.Cowboy => "七分身", _ => "全身",
        };
        var angle = pick.Azimuth switch { < 10 => "正面", < 28 => "微侧", < 68 => "3/4 侧", < 125 => "侧面", _ => "背影" };
        var height = pick.Elevation switch { >= 40 => "顶拍", >= 22 => "俯拍", >= 6 => "略俯", > -6 => "平视", > -15 => "略仰", _ => "仰拍" };
        return $"{Loc.T(size)} · {Loc.T(angle)} · {Loc.T(height)} · {pick.Focal:0}mm";
    }

    /// <summary>next = false：重新挑，用最好的；true：换下一个（角色动过、换了人或画幅就重新挑）。</summary>
    private void Compose(bool next)
    {
        if (ReadShape is not { } read || !_clientState.IsGPosing || GposeCamera.Projection() is null) return;
        var lens = CurrentLens();
        var actor = Actor?.Invoke();
        var version = Interlocked.Increment(ref _shotVersion);
        _shotRunning = true;
        SetStatus("", Grey);
        Task.Run(async () =>
        {
            try
            {
                if (await ReadBody(read, actor) is not { } shape)
                {
                    SetStatus(Loc.T("读不到角色的骨骼：确认在 GPose 里、Brio 正常，主窗口选了角色"), Yellow);
                    return;
                }
                var picks = _autoPicks;
                var index = _autoIndex + 1;
                if (!next || picks.Count == 0 || _autoFor != (actor, lens.Region) || _autoShape is not { } before || Moved(before, shape))
                {
                    index = 0;
                    picks = await AutoShot.RankAsync(shape, lens.MaxFocal, lens.Tan, AutoCount, at => Reach(shape, at));
                    if (version != _shotVersion) return;
                    if (picks.Count == 0)
                    {
                        SetStatus(Loc.T("四周太挤，放不下镜头：把角色挪到空一点的地方再试"), Yellow);
                        return;
                    }
                    (_autoPicks, _autoShape, _autoFor) = (picks, shape, (actor, lens.Region));
                }
                index %= picks.Count;
                if (!await MoveCamera(picks[index].Plan, lens.Fov(picks[index].Focal), version)) return;
                _autoIndex = index;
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

    /// <summary>角色挪了位置或换了姿势：任何一根主要骨骼动了 5 厘米以上（呼吸的起伏不算）。</summary>
    private static bool Moved(PersonShape a, PersonShape b)
        => new[] { "j_kao", "j_kosi", "j_te_l", "j_te_r", "j_asi_d_l", "j_asi_d_r" }
            .Any(n => a.Bones.TryGetValue(n, out var p) && b.Bones.TryGetValue(n, out var q) && Vector3.Distance(p, q) > 0.05f);

    /// <summary>从脸和胸口往每个镜头位置看，场景在多远的地方挡住（占距离的比例，1 = 没挡）。射线要在游戏主线程打。</summary>
    private Task<float[]> Reach(PersonShape shape, IReadOnlyList<Vector3> cameras) => _framework.RunOnTick(() =>
    {
        var face = shape.Subject.Face;
        var chest = shape.Bones.TryGetValue("j_sebo_c", out var c) ? c : face;
        return cameras.Select(camera => MathF.Min(One(face, camera), One(chest, camera))).ToArray();

        static float One(Vector3 from, Vector3 camera)
        {
            var distance = Vector3.Distance(from, camera);
            if (distance < 0.05f) return 1;
            var beyond = camera + (camera - from) / distance * WallGap;
            return GposeCamera.Obstacle(from, beyond) is { } hit ? Math.Clamp((hit - WallGap) / distance, 0f, 1f) : 1;
        }
    });

    // ---------- 自动构图和手动选机位共用 ----------

    /// <summary>
    /// 焦距和取景范围的换算。焦距按构图框长边算（和「等效焦距」一致）；拍进去的范围按构图框（不显示构图框时按整个画面）。
    /// </summary>
    private readonly record struct ShotLens(Vector2 Viewport, Vector2 Region, float LongRatio)
    {
        public float MaxFocal => 18f / (MathF.Tan(GposeCamera.MinFov / 2) * LongRatio);

        public float Fov(float focal) => MathF.Max(2 * MathF.Atan(18f / (focal * LongRatio)), GposeCamera.MinFov);

        public (float TanV, float TanH) TanOf(float fovY)
        {
            var tan = MathF.Tan(fovY / 2);
            return (tan * Region.Y / Viewport.Y, tan * Region.X / Viewport.Y);
        }

        public (float TanV, float TanH) Tan(float focal) => TanOf(Fov(focal));
    }

    private ShotLens CurrentLens()
    {
        var vp = ImGui.GetMainViewport().Size;
        var frame = FrameRect(vp);
        return new ShotLens(vp, _config.FrameShow ? frame.Size : vp, Math.Max(frame.Size.X, frame.Size.Y) / vp.Y);
    }

    /// <summary>读角色，体型换成按骨骼长度量的（坐着、躺着也对）。</summary>
    private static async Task<PersonShape?> ReadBody(Func<int?, Task<PersonShape?>> read, int? actor)
        => await read(actor) is { } shape ? ShotBody.Measure(shape) : null;

    /// <summary>把镜头摆到 plan。返回 false：中途被新的操作取代，或没摆到位（已提示）。</summary>
    private async Task<bool> MoveCamera(ShotPlan plan, float fovY, int version)
    {
        _shotUndo ??= await _framework.RunOnTick(() => new CameraSnapshot(GposeCamera.ReadDistance(), GposeCamera.ReadAngle(),
                                                                           GposeCamera.ReadPan(), GposeCamera.ReadRoll(), GposeCamera.ReadZoom(),
                                                                           GposeCamera.ReadLimits()));
        // 先放位置和视角（两帧，等画面跟上），再闭环转视线，几帧到十几帧到位
        var steer = new ViewSteer();
        var error = 180f;
        for (var i = 0; i < 90; i++)
        {
            if (version != _shotVersion) return false;
            var turn = i >= 2;
            error = await _framework.RunOnTick(() =>
            {
                if (version != _shotVersion || !_clientState.IsGPosing) return 180f;   // 等这一帧时退出了 GPose：别去动平时的镜头
                var e = turn ? GposeCamera.Steer(steer, plan.Forward, plan.Up, true) : 180f;
                GposeCamera.PlacePosition(plan.Position, fovY);
                return e;
            }, delayTicks: 1);
            if (error < 0.3f) break;
        }
        if (version != _shotVersion) return false;
        var off = await _framework.RunOnTick(() => GposeCamera.Pose() is { } now ? Vector3.Distance(now.Position, plan.Position) : 0f, delayTicks: 1);
        if (error < 1f && off < 0.1f) return true;
        SetStatus(Loc.F("镜头没完全到位（差 {0:0.0}°、{1:0.00} 米），再点一次试试", error, off), Yellow);
        return false;
    }
}
