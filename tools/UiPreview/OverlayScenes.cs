using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using Posegraph.Lighting;
using Posegraph.UI;

namespace UiPreview;

/// <summary>
/// 在游戏画面里摆灯（LightingOverlay）的离线检查：假的人和镜头，套一套灯，把叠加层画在整个画面上（背景画出假的骨架当参照）。
/// 环境变量：LIGHTING_RIG 套哪一套（同 lighting 场景）；LIGHTING_LIGHT 选中第几盏；
/// OVERLAY_CAM="x,y,z" 镜头位置；OVERLAY_ORBIT=1 给第一盏灯加「环绕」动态效果（看拖动时按动画位置反算）；
/// OVERLAY_AIM=1（和 OVERLAY_DRAG 一起）先拖对准点再撤销；OVERLAY_DRAG=1 模拟在第一盏灯上按下、往右拖 120 像素、松手，再在灯上滚三下滚轮（应不改灯、放开鼠标给游戏），然后撤销，把每一步的方位 / 仰角 / 距离打到 stderr。
/// 输出 &lt;名字&gt;.png（静止），OVERLAY_DRAG 时另出 -drag.png（拖到一半）。
/// </summary>
public static class OverlayScenes
{
    public static void Register(Dictionary<string, Action<App, string>> scenes)
    {
        scenes["lighting-overlay"] = (app, path) =>
        {
            // 不进 GPose：Refresh 只算分组、不去读游戏镜头（叠加层自己的「在 GPose 里」另给 true）
            app.Gposing = false;
            var rigId = Environment.GetEnvironmentVariable("LIGHTING_RIG");
            var rig = LightRigs.Builtin.FirstOrDefault(r => r.Id == rigId) ?? LightRigs.Builtin[0];
            var lights = rig.Lights.ToList();
            if (Environment.GetEnvironmentVariable("OVERLAY_ORBIT") == "1")
                lights[0] = lights[0] with { Effect = LightEffect.Orbit, EffectAmount = 0.5f };
            var svc = typeof(LightingService);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            svc.GetProperty("Active")!.SetValue(app.Lighting, rig);
            svc.GetProperty("Lights")!.SetValue(app.Lighting, lights);
            var face = new Vector3(0, 1.55f, 0);
            svc.GetField("_people", flags)!.SetValue(app.Lighting, new List<Subject> { new(face, Vector3.UnitZ, Vector3.UnitY, 1f) });
            // OVERLAY_CAM="x,y,z"：镜头位置（默认在前方偏右、退远一点，主光也在画面里）
            var cam = Environment.GetEnvironmentVariable("OVERLAY_CAM") is { Length: > 0 } c
                ? c.Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray() is var xyz ? new Vector3(xyz[0], xyz[1], xyz[2]) : default
                : new Vector3(1.2f, 1.8f, 5f);
            var size = Host.Current.DisplaySize;
            const float fov = 0.8f;
            var pose = new Posegraph.CameraPose(cam, Vector3.Normalize(face - cam), Vector3.UnitY, fov, size.X / size.Y);
            svc.GetProperty("CameraPose")!.SetValue(app.Lighting, (Posegraph.CameraPose?)pose);
            app.Lighting.SelectedLight = int.TryParse(Environment.GetEnvironmentVariable("LIGHTING_LIGHT"), out var open) ? open : 0;
            app.Lighting.Refresh();   // 算出分组（Subject）

            // 行向量约定（同游戏）：世界 × 视图 × 投影
            var viewProjection = Matrix4x4.CreateLookAt(cam, face, Vector3.UnitY)
                                 * Matrix4x4.CreatePerspectiveFieldOfView(fov, size.X / size.Y, 0.1f, 100f);
            var overlay = new LightingOverlay(app.Lighting, app.Config, Stub.Create<IGameGui>(), () => true, () => true, () => false, () => false)
            {
                CameraSource = () => (viewProjection, pose),
            };
            Vector2? Screen(Vector3 world)
            {
                var p = Vector4.Transform(new Vector4(world, 1), viewProjection);
                return p.W < 1e-6f ? null : new Vector2((p.X / p.W + 1) * size.X / 2, (1 - p.Y / p.W) * size.Y / 2);
            }
            void Draw()
            {
                // 背景：假的骨架和地面十字，当游戏画面的参照
                var bg = ImGui.GetBackgroundDrawList();
                foreach (var (a, b) in app.Lighting.Body.Count > 0 ? app.Lighting.Body : FakeBody())
                    if (Screen(a) is { } sa && Screen(b) is { } sb) bg.AddLine(sa, sb, ImGui.GetColorU32(new Vector4(0.8f, 0.82f, 0.86f, 0.9f)), 3f);
                if (Screen(face) is { } f) bg.AddCircle(f, 26, ImGui.GetColorU32(new Vector4(0.8f, 0.82f, 0.86f, 0.9f)), 32, 2f);
                for (var k = -4; k <= 4; k++)
                {
                    if (Screen(new Vector3(k * 0.5f, 0, -2)) is { } a1 && Screen(new Vector3(k * 0.5f, 0, 2)) is { } b1)
                        bg.AddLine(a1, b1, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.08f)), 1f);
                    if (Screen(new Vector3(-2, 0, k * 0.5f)) is { } a2 && Screen(new Vector3(2, 0, k * 0.5f)) is { } b2)
                        bg.AddLine(a2, b2, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.08f)), 1f);
                }
                overlay.Draw();
            }
            var host = Host.Current;
            for (var k = 0; k < 3; k++) host.Frame(Draw);
            if (Environment.GetEnvironmentVariable("OVERLAY_DRAG") != "1")
            {
                // 鼠标停在选中的灯上：看悬停提示
                var selected = app.Lighting.SelectedLight ?? 0;
                if (app.Lighting.StateOf(selected) is { } s && Screen(s.Position) is { } at) host.MousePos = at + new Vector2(2, 1);
                for (var k = 0; k < 3; k++) host.Frame(Draw);
                app.Shot(path, Draw, [], frames: 2);
                return;
            }

            string Spec(int i)
            {
                var l = app.Lighting.Lights[i];
                return $"az={l.Azimuth:0.0} el={l.Elevation:0.0} dist={l.Distance:0.000} yaw={l.AimYaw:0.0} pitch={l.AimPitch:0.0} canUndo={app.Lighting.CanUndo}";
            }
            Console.Error.WriteLine($"[overlay] 开始      {Spec(0)}");
            // OVERLAY_AIM=1：先拖选中那盏的对准点（菱形）往右下 60 像素
            if (Environment.GetEnvironmentVariable("OVERLAY_AIM") == "1" && app.Lighting.StateOf(0) is { } st && app.Lighting.Subject is { } subject
                && Screen(st.Position + Vector3.Transform(Vector3.UnitZ, st.Rotation) * Vector3.Distance(st.Position, subject.Center)) is { } aim)
            {
                host.MousePos = aim;
                host.Frame(Draw);
                host.MouseDown[0] = true;
                host.Frame(Draw);
                for (var k = 1; k <= 6; k++)
                {
                    host.MousePos = aim + new Vector2(k * 10, k * 5);
                    host.Frame(Draw);
                }
                host.MouseDown[0] = false;
                host.Frame(Draw);
                Console.Error.WriteLine($"[overlay] 拖对准点  {Spec(0)}");
                app.Shot(path.Replace(".png", "-aim.png"), Draw, [], frames: 1);
                app.Lighting.Undo();
                Console.Error.WriteLine($"[overlay] 撤销对准  {Spec(0)}");
            }
            if (app.Lighting.StateOf(0) is not { } start || Screen(start.Position) is not { } from)
            {
                Console.Error.WriteLine("[overlay] 第一盏灯不在镜头前面，没法拖");
                return;
            }
            Console.Error.WriteLine($"[overlay] 灯在屏幕 {from}");
            host.MousePos = from;
            host.Frame(Draw);
            host.MouseDown[0] = true;
            host.Frame(Draw);
            for (var k = 1; k <= 12; k++)
            {
                host.MousePos = from + new Vector2(k * 10, 0);
                host.Frame(Draw);
                if (k == 6) app.Shot(path.Replace(".png", "-drag.png"), Draw, [], frames: 1);
            }
            host.MouseDown[0] = false;
            host.Frame(Draw);
            var after = app.Lighting.StateOf(0) is { } s2 ? Screen(s2.Position) : null;
            Console.Error.WriteLine($"[overlay] 拖完      {Spec(0)}  灯在屏幕 {after}（光标 {host.MousePos}）");
            if (after is { } now) host.MousePos = now;
            for (var k = 0; k < 3; k++)
            {
                host.MouseWheel = 1;
                host.Frame(Draw);
            }
            host.MouseWheel = 0;
            host.Frame(Draw);
            var passes = ImGui.GetIO().WantCaptureMouse;
            Console.Error.WriteLine($"[overlay] 滚三下    {Spec(0)}（距离应不变；之后鼠标归游戏：WantCaptureMouse={passes}）");
            app.Lighting.Undo();
            Console.Error.WriteLine($"[overlay] 撤销      {Spec(0)}（方位应回到开始）");
            host.MousePos = new Vector2(-1000, -1000);
            app.Shot(path, Draw, [], frames: 2);
        };
    }

    internal static List<(Vector3, Vector3)> FakeBody() =>
    [
        (new(0, 0.95f, 0), new(0, 1.25f, 0)), (new(0, 1.25f, 0), new(0, 1.45f, 0)), (new(0, 1.45f, 0), new(0, 1.6f, 0)),
        (new(0, 1.4f, 0), new(0.2f, 1.38f, 0)), (new(0.2f, 1.38f, 0), new(0.25f, 1.1f, 0.05f)), (new(0.25f, 1.1f, 0.05f), new(0.2f, 0.9f, 0.2f)),
        (new(0, 1.4f, 0), new(-0.2f, 1.38f, 0)), (new(-0.2f, 1.38f, 0), new(-0.25f, 1.1f, 0)), (new(-0.25f, 1.1f, 0), new(-0.27f, 0.85f, 0.02f)),
        (new(0, 0.95f, 0), new(0.1f, 0.9f, 0)), (new(0.1f, 0.9f, 0), new(0.12f, 0.48f, 0.02f)), (new(0.12f, 0.48f, 0.02f), new(0.12f, 0.05f, 0)),
        (new(0, 0.95f, 0), new(-0.1f, 0.9f, 0)), (new(-0.1f, 0.9f, 0), new(-0.12f, 0.48f, 0.02f)), (new(-0.12f, 0.48f, 0.02f), new(-0.12f, 0.05f, 0)),
    ];
}
