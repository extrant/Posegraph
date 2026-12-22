using System.Numerics;
using Dalamud.Bindings.ImGui;
using HarmonyLib;
using Posegraph;
using Posegraph.Lighting;
using Posegraph.Shots;

namespace UiPreview;

/// <summary>
/// 构图页「在 GPose 里」的离线模拟（composition 场景的 COMPOSITION_CHECK）：假的 GPose 镜头（Harmony 换掉 GposeCamera.Pose / Projection）、
/// 假的站立角色（ReadShape 直接给骨骼），让自动镜头、等效焦距、构图体检都走真实代码。
/// clean：按 ShotPlanner 摆一个七分身镜头（体检应没有问题）；issues：在半身镜头上找一个上下转、推拉、歪 2.5° 的机位，正好三个问题（优先含切关节）。
/// </summary>
public static class CompositionCheck
{
    /// <summary>假的 GPose 镜头；null 时不替换（其他场景照旧）。</summary>
    public static CameraPose? Camera { get; set; }

    /// <summary>合成的站立骨架（模型空间，面朝 +Z，左手在 +X）：真人比例，眼高 1.58 m，手自然下垂。</summary>
    private static Dictionary<string, Vector3> Bones()
    {
        var bones = new Dictionary<string, Vector3>
        {
            ["n_root"] = new(0, 0, 0),
            ["j_kosi"] = new(0, 1.04f, -0.02f),
            ["j_sebo_a"] = new(0, 1.04f, -0.02f),
            ["j_sebo_b"] = new(0, 1.19f, -0.03f),
            ["j_sebo_c"] = new(0, 1.33f, -0.03f),
            ["j_kubi"] = new(0, 1.46f, 0.01f),
            ["j_kao"] = new(0, 1.54f, 0.01f),
            ["j_f_uhana"] = new(0, 1.55f, 0.115f),
        };
        void Pair(string name, float x, float y, float z)
        {
            bones[name + "_l"] = new Vector3(x, y, z);
            bones[name + "_r"] = new Vector3(-x, y, z);
        }
        Pair("j_f_eye", 0.032f, 1.58f, 0.085f);
        Pair("j_sako", 0.04f, 1.37f, -0.02f);
        Pair("j_ude_a", 0.18f, 1.39f, -0.03f);
        Pair("j_ude_b", 0.21f, 1.11f, -0.05f);
        Pair("j_te", 0.23f, 0.87f, 0.0f);
        Pair("j_asi_a", 0.09f, 0.93f, 0.0f);
        Pair("j_asi_c", 0.10f, 0.50f, 0.02f);
        Pair("j_asi_d", 0.10f, 0.09f, -0.02f);
        Pair("j_asi_e", 0.11f, 0.02f, 0.10f);
        return bones;
    }

    private static readonly (string A, string B)[] Sticks =
    [
        ("j_kosi", "j_sebo_b"), ("j_sebo_b", "j_sebo_c"), ("j_sebo_c", "j_kubi"), ("j_kubi", "j_kao"),
        ("j_sebo_c", "j_ude_a_l"), ("j_ude_a_l", "j_ude_b_l"), ("j_ude_b_l", "j_te_l"),
        ("j_sebo_c", "j_ude_a_r"), ("j_ude_a_r", "j_ude_b_r"), ("j_ude_b_r", "j_te_r"),
        ("j_kosi", "j_asi_a_l"), ("j_asi_a_l", "j_asi_c_l"), ("j_asi_c_l", "j_asi_d_l"), ("j_asi_d_l", "j_asi_e_l"),
        ("j_kosi", "j_asi_a_r"), ("j_asi_a_r", "j_asi_c_r"), ("j_asi_c_r", "j_asi_d_r"), ("j_asi_d_r", "j_asi_e_r"),
    ];

    /// <summary>
    /// 接上假角色和假镜头，返回画背景（假骨架，当游戏画面的参照）的动作。frameSize：构图框在画面里的大小（和窗口一致）。
    /// </summary>
    public static Action Setup(App app, string mode)
    {
        var bones = Bones();
        var eyeL = bones["j_f_eye_l"];
        var eyeR = bones["j_f_eye_r"];
        var face = (eyeL + eyeR) / 2;
        var up = Vector3.Normalize(bones["j_kao"] - bones["j_kubi"]);
        var fwd = Vector3.Normalize(Vector3.Cross(up, eyeR - eyeL));
        if (Vector3.Dot(fwd, bones["j_f_uhana"] - face) < 0) fwd = -fwd;
        var subject = new Subject(face, fwd, up, 1f) { Pelvis = bones["j_kosi"], Feet = bones["j_asi_e_l"] with { X = 0 } };
        var shape = new PersonShape(subject, Quaternion.Identity, bones);
        app.Composition.ReadShape = _ => Task.FromResult<PersonShape?>(shape);
        app.Composition.Actor = () => 0;

        var vp = Host.Current.DisplaySize;
        var aspect = app.Composition.Aspect();
        var frame = aspect < vp.X / vp.Y ? new Vector2(vp.Y * aspect, vp.Y) : new Vector2(vp.X, vp.X / aspect);
        var region = app.Config.FrameShow ? frame : vp;
        var longRatio = MathF.Max(frame.X, frame.Y) / vp.Y;
        var fovY = 2 * MathF.Atan(18f / (50f * longRatio));
        var tan = MathF.Tan(fovY / 2);
        var (tanV, tanH) = (tan * region.Y / vp.Y, tan * region.X / vp.Y);

        CameraPose pose;
        if (mode == "auto")
        {
            // 真的挑一遍，用第一个；窗口显示「摆好了」的状态
            (float, float) Lens(float f)
            {
                var t = 18f / (f * longRatio);
                return (t * region.Y / vp.Y, t * region.X / vp.Y);
            }
            var picks = AutoShot.RankAsync(ShotBody.Measure(shape), 18f / (MathF.Tan(GposeCamera.MinFov / 2) * longRatio), Lens, 8).Result;
            var best = picks[0];
            fovY = 2 * MathF.Atan(18f / (best.Focal * longRatio));
            (tanV, tanH) = Lens(best.Focal);
            pose = new CameraPose(best.Plan.Position, best.Plan.Forward, best.Plan.Up, fovY, vp.X / vp.Y);
            App.Set(app.Composition, "_autoPicks", picks);
            App.Set(app.Composition, "_autoIndex", 0);
        }
        else if (mode == "clean")
        {
            var plan = ShotPlanner.Plan(subject, Quaternion.Identity, bones,
                                        new ShotRequest(ShotSize.Cowboy, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, true), tanV, tanH)
                       ?? throw new InvalidOperationException("算不出机位");
            pose = new CameraPose(plan.Position, plan.Forward, plan.Up, fovY, vp.X / vp.Y);
        }
        else
        {
            // 半身微侧的机位上上下转、推拉，再歪 2.5°，找一个正好三个问题（含歪）的
            var plan = ShotPlanner.Plan(subject, Quaternion.Identity, bones,
                                        new ShotRequest(ShotSize.Medium, ShotAngle.Slight, 1, ShotHeight.Eye, 0, false), tanV, tanH)
                       ?? throw new InvalidOperationException("算不出机位");
            // 先找含「切在关节上」的（界面上能看到关节名），找不到再放宽
            CameraPose? found = null;
            foreach (var needCut in new[] { true, false })
            {
                for (var pitch = -20f; pitch <= 20f && found is null; pitch += 0.5f)
                    for (var push = -0.3f; push <= 0.6f && found is null; push += 0.05f)
                    {
                        var right = Vector3.Normalize(Vector3.Cross(plan.Forward, Vector3.UnitY));
                        var down = Quaternion.CreateFromAxisAngle(right, -pitch * MathF.PI / 180);
                        var f = Vector3.Normalize(Vector3.Transform(plan.Forward, down));
                        var u0 = Vector3.Normalize(Vector3.Cross(right, f));
                        var u = Vector3.Normalize(Vector3.Transform(u0, Quaternion.CreateFromAxisAngle(f, 2.5f * MathF.PI / 180)));
                        var p = plan.Position + plan.Forward * plan.Distance * push;
                        var candidate = new CameraPose(p, f, u, fovY, vp.X / vp.Y);
                        var issues = ShotCheck.Inspect(subject, bones, candidate, tanV, tanH);
                        if (issues.Count == 3 && issues.Select(i => i.Kind).Distinct().Count() == 3
                            && (!needCut || issues.Any(i => i.Kind == ShotIssueKind.JointCut)))
                            found = candidate;
                    }
            }
            pose = found ?? throw new InvalidOperationException("找不到正好三个问题的机位");
        }
        Camera = pose;
        foreach (var issue in ShotCheck.Inspect(subject, bones, pose, tanV, tanH))
            Console.Error.WriteLine($"[check] {issue.Kind} {issue.Joint} {issue.Value:0.00} ({issue.Screen.X:0.00}, {issue.Screen.Y:0.00})");

        // 行向量约定（同游戏）：世界 × 视图 × 投影
        var view = Matrix4x4.CreateLookAt(pose.Position, pose.Position + pose.Forward, pose.Up)
                   * Matrix4x4.CreatePerspectiveFieldOfView(fovY, vp.X / vp.Y, 0.05f, 100f);
        Vector2? Screen(Vector3 world)
        {
            var q = Vector4.Transform(new Vector4(world, 1), view);
            return q.W < 1e-6f ? null : new Vector2((q.X / q.W + 1) * vp.X / 2, (1 - q.Y / q.W) * vp.Y / 2);
        }
        return () =>
        {
            var bg = ImGui.GetBackgroundDrawList();
            bg.AddRectFilled(Vector2.Zero, vp, ImGui.GetColorU32(new Vector4(0.30f, 0.36f, 0.44f, 1)));
            var color = ImGui.GetColorU32(new Vector4(0.85f, 0.87f, 0.9f, 0.9f));
            foreach (var (a, b) in Sticks)
                if (Screen(bones[a]) is { } sa && Screen(bones[b]) is { } sb) bg.AddLine(sa, sb, color, 6f);
            if (Screen(face) is { } fc && Screen(face + up * 0.13f) is { } top) bg.AddCircle(fc, Vector2.Distance(fc, top), color, 48, 4f);
        };
    }
}

[HarmonyPatch(typeof(GposeCamera), nameof(GposeCamera.Pose))]
internal static class FakeGposePose
{
    private static bool Prefix(ref CameraPose? __result)
    {
        if (CompositionCheck.Camera is not { } camera) return true;
        __result = camera;
        return false;
    }
}

[HarmonyPatch(typeof(GposeCamera), nameof(GposeCamera.Projection))]
internal static class FakeGposeProjection
{
    private static bool Prefix(ref (float FovY, float Aspect, float Zoom)? __result)
    {
        if (CompositionCheck.Camera is not { } camera) return true;
        __result = (camera.FovY, camera.Aspect, 0f);
        return false;
    }
}
