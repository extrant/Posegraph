using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Posegraph.Lighting;

namespace Posegraph.UI;

/// <summary>
/// 在游戏画面里摆灯：GPose 里、灯光窗口开着时，直接在游戏画面上画出每盏 Posegraph 灯的手柄，拖它们改灯。
/// 灯点（灯的颜色）+ 一条连到脸的虚线；聚光、面光画出光斑轮廓（落在过脸、垂直光轴的平面上）；灯管画一根线；
/// 选中的灯另画对准点（菱形），拖它改灯头偏离脸的角度；灯在画面外或镜头后面时在画面边上画箭头指过去。
/// 拖灯：沿以脸为中心的球面走（绕脸转，距离不变）；按住 Shift 拖只改远近；按住 Alt（或 3D 布光里开了「自由移动」）自由移动；
/// 按住 Ctrl 慢一点；单击选中（灯光窗口下面的参数跟着切）；拖的时候右键取消。
/// 全屏透明叠加层：只在手柄附近、按着手柄、拖动中才接管鼠标，别处的点击照样给游戏；鼠标在别的窗口上时让开（同姿势编辑器）。
/// 滚轮不管（留给游戏拉近拉远）：停在手柄上滚了一下就先放开鼠标一会儿，接着滚的几下照样给游戏。
/// 截图隐藏界面时不画；姿势编辑器开着时不画、不接鼠标（两个全屏层同一时间只留一个）。
/// 有动态效果（比如环绕）的灯按这一刻动画里的位置画、按它反算：灯停在光标下面，松手后接着动。
/// </summary>
public sealed class LightingOverlay(LightingService service, Configuration config, IGameGui gameGui,
                                    Func<bool> windowOpen, Func<bool> gposing, Func<bool> poseEditorActive, Func<bool> hideUi)
{
    private const long WheelPassMs = 400;   // 滚了滚轮后多久不接管鼠标（滚轮留给游戏拉镜头）
    private long _wheelPassUntil;

    private const float PickRadius = 14f;      // 像素：鼠标离灯点这么近算点中
    private const float DragThreshold = 4f;    // 按下后挪这么多像素才算拖动（否则只是选中）
    private const float EdgeMargin = 34f;      // 画面外的灯：箭头离画面边缘多远

    private static readonly Vector4 White = new(1, 1, 1, 0.9f);
    private static readonly Vector4 Faint = new(1, 1, 1, 0.35f);
    private static readonly Vector4 Highlight = new(0.3f, 0.95f, 1f, 1f);
    private static readonly Vector4 Shadow = new(0, 0, 0, 0.6f);

    private enum Handle { Light, Aim, Arrow, Other }

    private readonly record struct Hit(Handle Kind, int Index, int Group = 0);

    /// <summary>一次拖动。Cursor 是虚拟光标：手柄跟着它走（按住 Ctrl 时只走鼠标位移的 1/10），按在手柄边上也不会跳。</summary>
    private sealed class Drag(Handle kind, int light, Vector2 cursor)
    {
        public Handle Kind { get; } = kind;
        public int Light { get; } = light;
        public Vector2 Cursor { get; set; } = cursor;
    }

    private Matrix4x4? _viewProjection;   // 这一帧镜头的视图 × 投影（Draw 开头取一次）
    private CameraPose? _camera;
    private Vector2 _origin, _size;       // 游戏画面在屏幕上的位置和大小
    private bool _blocked;                // 上一帧鼠标在别的窗口上（手柄被窗口挡住时不接管鼠标）
    private (Hit Hit, Vector2 Mouse)? _press;
    private Drag? _drag;

    /// <summary>离线预览（tools/UiPreview）用：给一个假的镜头（视图 × 投影、镜头位置朝向），不读游戏。游戏里为 null。</summary>
    public Func<(Matrix4x4 ViewProjection, CameraPose Pose)?>? CameraSource { get; set; }

    /// <summary>每帧（UiBuilder.Draw）：画手柄，处理鼠标。</summary>
    public void Draw()
    {
        if (!config.LightInGameHandles || !windowOpen() || !gposing() || hideUi())
        {
            Reset();
            return;
        }
        if (poseEditorActive())
        {
            Reset();
            DrawEditorNotice();
            return;
        }
        if (service.Subject is not { } subject || service.Lights.Count == 0)
        {
            Reset();
            return;
        }
        var vp = ImGui.GetMainViewport();
        _origin = vp.Pos;
        if (CameraSource is { } source)
        {
            (_viewProjection, _camera) = source() is { } fake ? (fake.ViewProjection, fake.Pose) : ((Matrix4x4?)null, (CameraPose?)null);
            _size = vp.Size;
        }
        else
        {
            _viewProjection = GposeCamera.ViewProjection();
            _camera = GposeCamera.Pose();
            _size = ScreenSize(vp.Size);
        }
        if (_camera is null)
        {
            Reset();
            return;
        }

        var states = LightRigs.Solve(service.Lights, subject, service.Camera, service.Tweaks, service.Time);
        if (_drag is { } stale && stale.Light >= states.Count) _drag = null;
        if (_press is { } p && p.Hit.Index >= states.Count && p.Hit.Kind != Handle.Other) _press = null;
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        var others = OtherGroupLights();
        var nearest = _drag is null ? HitTest(states, others, subject, mouse) : null;

        // 全屏透明叠加层：在手柄上、按着手柄、拖动中时接管鼠标（游戏不会跟着转镜头），否则点击穿透给游戏。
        // 这里的开关决定的是下一帧 ImGui 把鼠标算给谁；「被别的窗口挡住」用上一帧在窗口里量到的结果（同姿势编辑器）
        // 只是停在手柄上时滚了滚轮：放开鼠标一小会儿，让游戏接着拉近拉远（第一下已经被这一层接走了，后面的给游戏）
        if (_drag is null && _press is null && io.MouseWheel != 0) _wheelPassUntil = Environment.TickCount64 + WheelPassMs;
        var wheelPass = Environment.TickCount64 < _wheelPassUntil;
        var capture = _drag is not null || _press is not null || (nearest is not null && !_blocked && !wheelPass);
        ImGui.SetNextWindowPos(vp.Pos);
        ImGui.SetNextWindowSize(vp.Size);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize
                    | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoFocusOnAppearing
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoDocking;
        if (!capture) flags |= ImGuiWindowFlags.NoInputs;
        ImGui.Begin("##posegraphLightOverlay", flags);
        var otherWindow = ImGui.IsAnyItemActive() || (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsWindowHovered());
        _blocked = _drag is null && _press is null && otherWindow;
        var hovered = _drag is null && !otherWindow ? nearest : null;

        HandleInput(subject, states, hovered, mouse, io);
        HandleShortcuts(io);

        var dl = ImGui.GetWindowDrawList();
        DrawOthers(dl, others, hovered);
        DrawFace(dl, subject);
        for (var i = 0; i < states.Count; i++)
            if (service.SelectedLight != i) DrawLight(dl, i, states[i], subject, hovered);
        if (service.SelectedLight is { } sel && sel < states.Count) DrawLight(dl, sel, states[sel], subject, hovered);   // 选中的画在最上面
        DrawTooltip(hovered, states);
        ImGui.End();
    }

    private void Reset()
    {
        _press = null;
        _drag = null;
        _blocked = false;
    }

    // ------------------------------------------------------------------ 交互

    private void HandleInput(Subject subject, List<LightState> states, Hit? hovered, Vector2 mouse, ImGuiIOPtr io)
    {
        var delta = io.MouseDelta * (io.KeyCtrl ? 0.1f : 1f);
        if (_drag is null && _press is null && hovered is { } h && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (h.Kind == Handle.Other)
            {
                // 别的那套的灯：点一下就切过去单独调那一套（灯光窗口「调哪一套」同步）
                service.SelectGroup(h.Group);
                service.SelectedLight = null;
                service.Refresh();
            }
            else
            {
                service.SelectedLight = h.Index;
                _press = (h, mouse);
            }
        }
        if (_press is { } press)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) _press = null;
            else if (Vector2.Distance(mouse, press.Mouse) > DragThreshold && press.Hit.Kind is Handle.Light or Handle.Aim
                     && Grip(press.Hit, states, subject) is { } grip)
            {
                // 虚拟光标从手柄本身的位置开始，按下那一刻光标和手柄差多少就一直差多少
                _press = null;
                // （这一帧的位移下面拖动时还会加一次，先扣掉）
                _drag = new Drag(press.Hit.Kind, press.Hit.Index, grip + (mouse - press.Mouse) - delta);
                service.Checkpoint();
            }
        }
        if (_drag is { } drag)
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                // 拖的时候右键：取消，回到拖之前
                _drag = null;
                service.Undo();
                return;
            }
            if (drag.Kind == Handle.Light) DragLight(drag, subject, states[drag.Light], delta, io);
            else if (delta != Vector2.Zero)
            {
                drag.Cursor += delta;
                DragAim(drag, subject, states[drag.Light]);
            }
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) _drag = null;
            return;
        }
    }

    /// <summary>叠加层有焦点（刚在画面上拖过灯）时 Ctrl+Z 撤销、Ctrl+Y / Ctrl+Shift+Z 重做，和灯光窗口一样。</summary>
    private void HandleShortcuts(ImGuiIOPtr io)
    {
        if (!io.KeyCtrl || io.WantTextInput || _drag is not null || !ImGui.IsWindowFocused()) return;
        if (ImGui.IsKeyPressed(ImGuiKey.Z, false))
        {
            if (io.KeyShift) service.Redo();
            else service.Undo();
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Y, false)) service.Redo();
    }

    /// <summary>拖动开始时手柄在屏幕上的位置（灯点或对准点）。</summary>
    private Vector2? Grip(Hit hit, List<LightState> states, Subject subject)
    {
        if (hit.Index >= states.Count) return null;
        var s = states[hit.Index];
        var point = hit.Kind == Handle.Aim ? AimPoint(s, subject) : s.Position;
        return point is { } p && Project(p, out var screen) ? screen : null;
    }

    private void DragLight(Drag drag, Subject subject, LightState state, Vector2 delta, ImGuiIOPtr io)
    {
        var i = drag.Light;
        var light = service.Lights[i];
        if (io.KeyShift)
        {
            // 只改远近：上下拖（往下拖变远）。虚拟光标跟着灯走，松开 Shift 接着拖不会跳
            if (delta.Y != 0)
            {
                service.Lights[i] = light with { Distance = Math.Clamp(light.Distance * (1 + delta.Y * 0.01f), 0.2f, 8f) };
                service.Refresh();
            }
            if (Project(state.Position, out var at)) drag.Cursor = at;
            return;
        }
        drag.Cursor += delta;
        // 有动态效果（环绕这类）的灯一直在动：光标不动也要每帧反算，让灯停在光标下面
        var (anim, _) = LightRigs.Animate(light, service.Time, i);
        var animated = anim.Azimuth != light.Azimuth || anim.Elevation != light.Elevation || anim.Distance != light.Distance;
        if (delta == Vector2.Zero && !animated) return;
        if (Ray(drag.Cursor) is not { } ray) return;
        var (origin, dir) = ray;
        var free = io.KeyAlt || config.LightFreeMove;
        Vector3 target;
        if (free)
        {
            // 自由移动：在过灯、正对镜头的平面上走
            var forward = _camera!.Value.Forward;
            var t = Vector3.Dot(state.Position - origin, forward) / MathF.Max(Vector3.Dot(dir, forward), 1e-4f);
            target = origin + dir * t;
        }
        else if (SphereHit(origin, dir, subject.Center, Vector3.Distance(state.Position, subject.Center), state.Position) is { } hit)
            target = hit;
        else return;
        var (az, el, dist) = LightRigs.Place(target, subject, service.Camera, service.Tweaks);
        // 扣掉动画这一刻的偏移，存回去的是灯本来的摆法
        az = Wrap(az - (anim.Azimuth - light.Azimuth));
        el -= anim.Elevation - light.Elevation;
        dist -= anim.Distance - light.Distance;
        if (config.LightSnap)
        {
            az = MathF.Round(az / 15f) * 15f;
            el = MathF.Round(el / 15f) * 15f;
        }
        service.Lights[i] = light with
        {
            Azimuth = az, Elevation = Math.Clamp(el, -85f, 85f),
            Distance = free ? Math.Clamp(dist, 0.2f, 8f) : light.Distance,
        };
        service.Refresh();
    }

    /// <summary>
    /// 视线和以 center 为心、半径 radius 的球的交点：两个交点取离灯现在的位置近的那个（灯在人背后时拖的是背面）；
    /// 视线没碰到球就取视线上离球心最近的点再推到球面（灯走到球的轮廓上）。
    /// </summary>
    private static Vector3? SphereHit(Vector3 origin, Vector3 dir, Vector3 center, float radius, Vector3 current)
    {
        if (radius < 1e-3f) return null;
        var oc = origin - center;
        var b = Vector3.Dot(oc, dir);
        var disc = b * b - (oc.LengthSquared() - radius * radius);
        Vector3 hit;
        if (disc >= 0)
        {
            var root = MathF.Sqrt(disc);
            var near = origin + dir * MathF.Max(-b - root, 0f);
            var far = origin + dir * MathF.Max(-b + root, 0f);
            hit = Vector3.DistanceSquared(near, current) <= Vector3.DistanceSquared(far, current) ? near : far;
        }
        else hit = origin + dir * MathF.Max(-b, 0f);
        var offset = hit - center;
        return offset.LengthSquared() < 1e-8f ? null : center + Vector3.Normalize(offset) * radius;
    }

    private void DragAim(Drag drag, Subject subject, LightState state)
    {
        // 对准点在过脸、垂直于「灯 → 脸」的平面上移动
        var toFace = subject.Center - state.Position;
        if (toFace.LengthSquared() < 1e-6f || Ray(drag.Cursor) is not { } ray) return;
        var (origin, dir) = ray;
        var n = Vector3.Normalize(toFace);
        var denom = Vector3.Dot(dir, n);
        if (MathF.Abs(denom) < 1e-4f) return;
        var t = Vector3.Dot(subject.Center - origin, n) / denom;
        if (t <= 0) return;
        var (yaw, pitch) = LightRigs.AimOf(toFace, origin + dir * t - state.Position);
        if (config.LightSnap)
        {
            yaw = MathF.Round(yaw / 5f) * 5f;
            pitch = MathF.Round(pitch / 5f) * 5f;
        }
        service.Lights[drag.Light] = service.Lights[drag.Light] with { AimYaw = Math.Clamp(yaw, -90f, 90f), AimPitch = Math.Clamp(pitch, -90f, 90f) };
        service.Refresh();
    }

    private static float Wrap(float degrees) => ((degrees + 180f) % 360f + 360f) % 360f - 180f;

    // ------------------------------------------------------------------ 点中了什么

    /// <summary>鼠标下的手柄：选中灯的对准点优先，其次最近的灯点 / 画面边上的箭头，再其次别的那套的灯。</summary>
    private Hit? HitTest(List<LightState> states, List<(int Group, Vector3 Position)> others, Subject subject, Vector2 mouse)
    {
        if (service.SelectedLight is { } sel && sel < states.Count && AimPoint(states[sel], subject) is { } aim
            && Project(aim, out var ap) && OnScreen(ap) && Vector2.Distance(ap, mouse) < PickRadius - 2)
            return new Hit(Handle.Aim, sel);
        Hit? best = null;
        var bestD = float.MaxValue;
        for (var i = 0; i < states.Count; i++)
        {
            var (at, inside) = ScreenSpot(states[i].Position);
            var d = Vector2.Distance(at, mouse);
            if (d < (inside ? PickRadius : PickRadius + 4) && d < bestD) (best, bestD) = (new Hit(inside ? Handle.Light : Handle.Arrow, i), d);
        }
        if (best is not null) return best;
        foreach (var (g, position) in others)
            if (Project(position, out var p) && OnScreen(p) && Vector2.Distance(p, mouse) < PickRadius - 2)
                return new Hit(Handle.Other, 0, g);
        return null;
    }

    /// <summary>对准点：灯轴上离灯「灯到脸的距离」那一点。点光没有。</summary>
    private static Vector3? AimPoint(LightState s, Subject subject)
        => LightKinds.Aimed(s.Kind) ? s.Position + Vector3.Transform(Vector3.UnitZ, s.Rotation) * Vector3.Distance(s.Position, subject.Center) : null;

    /// <summary>别的那几套（多人分组时）亮着的灯：画成灰点，点一下切过去。</summary>
    private List<(int Group, Vector3 Position)> OtherGroupLights()
    {
        if (service.Groups.Count < 2) return [];
        var editing = service.SelectedGroup ?? 0;
        return [.. service.WorldLights.Where(w => w.Group != editing).Select(w => (w.Group, w.State.Position))];
    }

    // ------------------------------------------------------------------ 画

    private void DrawFace(ImDrawListPtr dl, Subject subject)
    {
        if (!Project(subject.Center, out var c) || !OnScreen(c)) return;
        dl.AddCircle(c, 5f, ImGui.GetColorU32(Faint), 16, 1.5f);
        dl.AddCircleFilled(c, 1.8f, ImGui.GetColorU32(Faint));
    }

    private void DrawOthers(ImDrawListPtr dl, List<(int Group, Vector3 Position)> others, Hit? hovered)
    {
        foreach (var (g, position) in others)
        {
            if (!Project(position, out var p) || !OnScreen(p)) continue;
            var hot = hovered is { Kind: Handle.Other } h && h.Group == g;
            dl.AddCircleFilled(p, hot ? 6f : 4.5f, ImGui.GetColorU32(new Vector4(0.6f, 0.6f, 0.6f, hot ? 0.9f : 0.55f)));
            dl.AddCircle(p, hot ? 8.5f : 6.5f, ImGui.GetColorU32(Shadow), 16, 1f);
        }
    }

    private void DrawLight(ImDrawListPtr dl, int i, LightState s, Subject subject, Hit? hovered)
    {
        var spec = service.Lights[i];
        var lit = service.IsLit(i);
        var selected = service.SelectedLight == i;
        var hot = hovered is { } h && h.Index == i && h.Kind is Handle.Light or Handle.Arrow;
        var color = lit ? DisplayColor(s.Color) : new Vector4(0.5f, 0.5f, 0.5f, 1f);
        // 灯比脸离镜头远（在人背后）：画淡、画小一点，免得以为它在人前面
        var behind = Vector3.Distance(_camera!.Value.Position, s.Position) > Vector3.Distance(_camera.Value.Position, subject.Center) + 0.05f;
        var alpha = (selected ? 0.95f : 0.6f) * (behind ? 0.6f : 1f);
        var line = color with { W = alpha };

        var (at, inside) = ScreenSpot(s.Position);
        if (!inside)
        {
            DrawArrow(dl, at, s.Position, color, selected || hot, LightRigs.DisplayName(spec.Name));
            if (selected) Info(dl, at - OffscreenDirection(s.Position) * 22f + new Vector2(-60, 10), spec);
            return;
        }

        if (s.Kind == LightKind.Line)
        {
            var axis = Vector3.Transform(Vector3.UnitX, s.Rotation) * (s.Length / 2);
            Segment(dl, s.Position - axis, s.Position + axis, color with { W = 1 }, selected ? 4.5f : 3f);
        }
        if (s.Kind is LightKind.Spot or LightKind.Flat && (selected || config.LightShowCones)) DrawBeam(dl, s, subject, line, selected);
        Dashed(dl, s.Position, subject.Center, line with { W = alpha * 0.6f });

        var r = (selected ? 8f : 6.5f) * (behind ? 0.8f : 1f) * (hot ? 1.15f : 1f);
        dl.AddCircleFilled(at, r + 2.5f, ImGui.GetColorU32(Shadow));
        dl.AddCircleFilled(at, r, ImGui.GetColorU32(color with { W = behind ? 0.7f : 1f }));
        dl.AddCircle(at, r + 3.5f, ImGui.GetColorU32(selected ? Highlight : hot ? White : Faint), 24, selected ? 2f : 1f);
        var name = LightRigs.DisplayName(spec.Name);
        Label(dl, at + new Vector2(r + 6, -8), name, lit ? White : Faint);
        if (!selected) return;
        // 选中的灯：写出方位、仰角、距离，再画对准点
        Info(dl, at + new Vector2(r + 6, 8), spec);
        if (AimPoint(s, subject) is { } aim && Project(aim, out var ap) && OnScreen(ap))
        {
            Dashed(dl, s.Position, aim, Highlight with { W = 0.5f });
            var d = hovered is { Kind: Handle.Aim } || _drag is { Kind: Handle.Aim } ? 8f : 6.5f;
            dl.AddQuadFilled(ap + new Vector2(0, -d - 2), ap + new Vector2(d + 2, 0), ap + new Vector2(0, d + 2), ap + new Vector2(-d - 2, 0),
                             ImGui.GetColorU32(Shadow));
            dl.AddQuadFilled(ap + new Vector2(0, -d), ap + new Vector2(d, 0), ap + new Vector2(0, d), ap + new Vector2(-d, 0), ImGui.GetColorU32(Highlight));
        }
    }

    /// <summary>
    /// 光斑轮廓：光锥落在过脸、垂直于光轴的平面上的那一圈（聚光是圆，面光按灯面的两根轴画成方框；面光斜切不算）。
    /// 再从灯画四根线到轮廓上，看得出光从哪来。
    /// </summary>
    private void DrawBeam(ImDrawListPtr dl, LightState s, Subject subject, Vector4 color, bool selected)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, s.Rotation);
        var depth = Vector3.Dot(subject.Center - s.Position, forward);
        if (depth < 0.05f) return;
        var center = s.Position + forward * depth;
        var half = MathF.Min(s.SpotAngle / 2, 80f) * MathF.PI / 180f;
        var radius = depth * MathF.Tan(half);
        var u = Vector3.Transform(Vector3.UnitX, s.Rotation);
        var v = Vector3.Transform(Vector3.UnitY, s.Rotation);
        var thickness = selected ? 1.8f : 1.2f;
        if (s.Kind == LightKind.Spot)
        {
            Ring(dl, center, u, v, radius, color, thickness);
            if (selected && config.LightShowSoftEdge && s.Softness > 0)
            {
                var soft = MathF.Min(s.SpotAngle / 2 + s.Softness, 85f) * MathF.PI / 180f;
                Ring(dl, center, u, v, depth * MathF.Tan(soft), color with { W = color.W * 0.4f }, 1f);
            }
            for (var k = 0; k < 4; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.PI / 2);
                Segment(dl, s.Position, center + (u * cos + v * sin) * radius, color with { W = color.W * 0.35f }, 1f);
            }
        }
        else
        {
            Vector3[] q = [center + (u + v) * radius, center + (u - v) * radius, center + (-u - v) * radius, center + (-u + v) * radius];
            for (var k = 0; k < 4; k++)
            {
                Segment(dl, q[k], q[(k + 1) % 4], color, thickness);
                Segment(dl, s.Position, q[k], color with { W = color.W * 0.35f }, 1f);
            }
        }
    }

    /// <summary>画面外 / 镜头后面的灯：画面边上一个指过去的箭头。</summary>
    private void DrawArrow(ImDrawListPtr dl, Vector2 at, Vector3 world, Vector4 color, bool strong, string name)
    {
        var dir = OffscreenDirection(world);
        var side = new Vector2(-dir.Y, dir.X);
        var tip = at + dir * 11f;
        var a = at - dir * 7f + side * 9f;
        var b = at - dir * 7f - side * 9f;
        dl.AddTriangleFilled(tip + dir * 2f, a - dir * 1.5f + side * 1.5f, b - dir * 1.5f - side * 1.5f, ImGui.GetColorU32(Shadow));
        dl.AddTriangleFilled(tip, a, b, ImGui.GetColorU32(color with { W = strong ? 1f : 0.75f }));
        if (strong) dl.AddTriangle(tip, a, b, ImGui.GetColorU32(Highlight), 1.5f);
        var size = ImGui.CalcTextSize(name);
        // 名字写在箭头朝画面里那一侧
        Label(dl, at - dir * 22f - size / 2, name, strong ? White : Faint);
    }

    private void DrawTooltip(Hit? hovered, List<LightState> states)
    {
        if (_drag is not null || _press is not null || hovered is not { } h) return;
        var name = h.Kind == Handle.Other || h.Index >= states.Count ? "" : LightRigs.DisplayName(service.Lights[h.Index].Name);
        ImGui.SetTooltip(h.Kind switch
        {
            Handle.Aim => Loc.T("对准点：拖动改灯头朝哪（偏离脸的左右 / 上下）\n按住 Ctrl：慢一点"),
            Handle.Arrow => Loc.F("{0} 在画面外\n点一下：选中，在灯光窗口里调方向和远近", name),
            Handle.Other => Loc.F("点击单独调第 {0} 套", h.Group + 1),
            _ => Loc.F("{0}\n拖动：绕脸转\n按住 Shift 拖：只改远近\n按住 Alt 拖：自由移动\n按住 Ctrl：慢一点\n拖的时候右键：取消", name),
        });
    }

    /// <summary>姿势编辑器开着时：手柄收起来，画面上方写一行字说明为什么看不到。</summary>
    private void DrawEditorNotice()
    {
        var vp = ImGui.GetMainViewport();
        var text = Loc.T("姿势编辑器开着时，画面里的灯手柄先收起来；关掉编辑器就回来");
        var size = ImGui.CalcTextSize(text);
        var at = vp.Pos + new Vector2((vp.Size.X - size.X) / 2, 40 * ImGuiHelpers.GlobalScale);
        var dl = ImGui.GetBackgroundDrawList(vp);
        dl.AddRectFilled(at - new Vector2(8, 4), at + size + new Vector2(8, 4), ImGui.GetColorU32(Shadow), 4f);
        dl.AddText(at, ImGui.GetColorU32(Faint with { W = 0.85f }), text);
    }

    /// <summary>选中的灯写出方位、仰角、距离（同灯光窗口里的数值）。</summary>
    private static void Info(ImDrawListPtr dl, Vector2 at, LightSpec spec)
        => Label(dl, at, Loc.F("方位 {0:0}° · 仰角 {1:0}° · {2:0.00} m", spec.Azimuth, spec.Elevation, spec.Distance), Highlight with { W = 0.9f });

    private static void Label(ImDrawListPtr dl, Vector2 at, string text, Vector4 color)
    {
        dl.AddText(at + Vector2.One, ImGui.GetColorU32(Shadow), text);
        dl.AddText(at, ImGui.GetColorU32(color), text);
    }

    private void Segment(ImDrawListPtr dl, Vector3 a, Vector3 b, Vector4 color, float thickness)
    {
        if (Project(a, out var sa) && Project(b, out var sb)) dl.AddLine(sa, sb, ImGui.GetColorU32(color), thickness);
    }

    /// <summary>世界里的一圈（圆心 center，在 u、v 张成的平面上），投到画面上画成折线；有一段跑到镜头后面就跳过那段。</summary>
    private void Ring(ImDrawListPtr dl, Vector3 center, Vector3 u, Vector3 v, float radius, Vector4 color, float thickness, int segments = 48)
    {
        var c = ImGui.GetColorU32(color);
        Vector2? prev = null;
        for (var k = 0; k <= segments; k++)
        {
            var (sin, cos) = MathF.SinCos(k * MathF.Tau / segments);
            Vector2? p = Project(center + (u * cos + v * sin) * radius, out var s) ? s : null;
            if (p is { } now && prev is { } before) dl.AddLine(before, now, c, thickness);
            prev = p;
        }
    }

    /// <summary>虚线（画面上按像素分段）。两头都在镜头前面才画。</summary>
    private void Dashed(ImDrawListPtr dl, Vector3 a, Vector3 b, Vector4 color, float thickness = 1.2f, float dash = 7f)
    {
        if (!Project(a, out var sa) || !Project(b, out var sb)) return;
        var length = Vector2.Distance(sa, sb);
        if (length < 1f) return;
        var dir = (sb - sa) / length;
        var c = ImGui.GetColorU32(color);
        for (var t = 0f; t < length; t += dash * 2)
            dl.AddLine(sa + dir * t, sa + dir * MathF.Min(t + dash, length), c, thickness);
    }

    /// <summary>界面上显示的灯色：只看色相（亮度另算），太暗的提到能看清（同 3D 布光）。</summary>
    private static Vector4 DisplayColor(Vector3 color)
    {
        var max = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        var c = max > 1e-4f ? color / max : Vector3.One;
        return new Vector4(Gamma(c.X), Gamma(c.Y), Gamma(c.Z), 1);
    }

    private static float Gamma(float linear) => MathF.Pow(Math.Clamp(linear, 0, 1), 1 / 2.2f);

    // ------------------------------------------------------------------ 镜头：投影、射线

    /// <summary>游戏画面的像素大小：和投影用的一样取渲染设备的宽高（同姿势编辑器），取不到时用 ImGui 视口。</summary>
    private static unsafe Vector2 ScreenSize(Vector2 fallback)
    {
        var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        return device == null || device->Width == 0 || device->Height == 0 ? fallback : new Vector2(device->Width, device->Height);
    }

    /// <summary>世界 → 屏幕：用镜头自己的矩阵（不带抗锯齿抖动，点不会晃）；取不到时退回 Dalamud 的。在镜头后面返回 false。</summary>
    private bool Project(Vector3 world, out Vector2 screen)
    {
        if (_viewProjection is not { } m) return gameGui.WorldToScreen(world, out screen);
        var p = Vector4.Transform(new Vector4(world, 1f), m);
        if (p.W < 1e-6f)
        {
            screen = default;
            return false;
        }
        screen = new Vector2(_origin.X + (p.X / p.W + 1f) * _size.X * 0.5f, _origin.Y + (1f - p.Y / p.W) * _size.Y * 0.5f);
        return true;
    }

    private bool OnScreen(Vector2 p) => p.X >= _origin.X && p.Y >= _origin.Y && p.X <= _origin.X + _size.X && p.Y <= _origin.Y + _size.Y;

    /// <summary>灯点画在哪：在画面里就是投影的位置（inside），在画面外 / 镜头后面就是画面边上箭头的位置。</summary>
    private (Vector2 At, bool Inside) ScreenSpot(Vector3 world)
    {
        if (Project(world, out var p) && OnScreen(p)) return (p, true);
        var center = _origin + _size / 2;
        var dir = OffscreenDirection(world);
        var half = _size / 2 - new Vector2(EdgeMargin * ImGuiHelpers.GlobalScale);
        var t = MathF.Min(MathF.Abs(dir.X) > 1e-4f ? half.X / MathF.Abs(dir.X) : float.MaxValue,
                          MathF.Abs(dir.Y) > 1e-4f ? half.Y / MathF.Abs(dir.Y) : float.MaxValue);
        return (center + dir * t, false);
    }

    /// <summary>从画面中心指向灯的方向（单位向量）：按镜头的右、上两个方向分解，灯在镜头后面也指得对。</summary>
    private Vector2 OffscreenDirection(Vector3 world)
    {
        var cam = _camera!.Value;
        var right = Vector3.Normalize(Vector3.Cross(cam.Forward, cam.Up));
        var up = Vector3.Normalize(cam.Up);
        var d = world - cam.Position;
        var dir = new Vector2(Vector3.Dot(d, right), -Vector3.Dot(d, up));
        // 在镜头前面、只是出了画框：按投影的位置指（宽画面上更准）
        if (Vector3.Dot(d, cam.Forward) > 0 && Project(world, out var p)) dir = p - (_origin + _size / 2);
        return dir.LengthSquared() < 1e-6f ? new Vector2(0, 1) : Vector2.Normalize(dir);
    }

    /// <summary>光标处的射线（世界）：从镜头位置出发，穿过光标（逆矩阵反投影，同姿势编辑器的拾取）。</summary>
    private (Vector3 Origin, Vector3 Direction)? Ray(Vector2 screen)
    {
        if (_viewProjection is not { } m || !Matrix4x4.Invert(m, out var inverse) || _camera is not { } cam) return null;
        var x = (screen.X - _origin.X) / _size.X * 2f - 1f;
        var y = 1f - (screen.Y - _origin.Y) / _size.Y * 2f;
        Vector3 Unproject(float z)
        {
            var p = Vector4.Transform(new Vector4(x, y, z, 1f), inverse);
            return new Vector3(p.X, p.Y, p.Z) / p.W;
        }
        var direction = Unproject(0.9f) - Unproject(0.1f);
        if (direction.LengthSquared() < 1e-12f) return null;
        direction = Vector3.Normalize(direction);
        if (Vector3.Dot(direction, Unproject(0.5f) - cam.Position) < 0) direction = -direction;
        return (cam.Position, direction);
    }
}
