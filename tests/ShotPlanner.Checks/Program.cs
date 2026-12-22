// 自动镜头（Posegraph/Shots/ShotPlanner.cs）和构图体检（Posegraph/Shots/ShotCheck.cs）的离线检查。
// 先编译插件：dotnet build Posegraph/Posegraph.csproj -c Release；再 dotnet run --project tests/ShotPlanner.Checks [姿势文件.jsonl]
// 不给参数只跑内置的合成站立骨架；给了姿势文件（可以给多个；第一行：骨骼名 → {Position:"x, y, z"} 的模型空间姿势）再逐个跑一遍。
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Posegraph;
using Posegraph.Lighting;
using Posegraph.Shots;

// 插件引用了 Dalamud 的程序集：运行时从 XIVLauncherCN 的 dev 目录找（只用到纯计算部分，不会真的调 Dalamud）
var hooks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"XIVLauncherCN\addon\Hooks\dev");
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(hooks, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
Console.OutputEncoding = System.Text.Encoding.UTF8;
Checks.All(args);

internal static class Checks
{
    private static int _total, _fails, _shifted, _notes, _reduced;
    private static readonly Dictionary<string, Vector3> _synthetic = Synthetic();

    private static void Check(bool ok, string what)
    {
        _total++;
        if (ok) return;
        _fails++;
        Console.WriteLine("失败  " + what);
    }

    public static void All(string[] args)
    {
        // --auto：只查自动构图（AutoChecks.cs）
        if (args.Contains("--auto"))
        {
            AutoChecks.All(args.Where(a => !a.StartsWith("--")), _synthetic);
            return;
        }
        // --landscape / --portrait：只跑横 / 竖画框（和 --no-synthetic 一起把检查拆到更多进程里）
        if (args.Contains("--landscape")) _run = [Frames[0]];
        else if (args.Contains("--portrait")) _run = [Frames[1]];
        // --no-synthetic：只跑给的姿势文件（几个姿势分几个进程同时跑时用，合成骨架单独跑一次）
        if (!args.Contains("--no-synthetic")) Run("合成骨架", _synthetic);
        foreach (var path in args.Where(a => !a.StartsWith("--"))) Run(Path.GetFileName(path), Load(path));
        Console.WriteLine(_fails == 0 ? $"全部通过（{_total} 项）" : $"{_fails} / {_total} 项失败");
    }

    // ---------- 姿势 ----------

    /// <summary>合成的站立骨架（模型空间，面朝 +Z，左手在 +X）：真人比例，眼高 1.58 m，手自然下垂。</summary>
    private static Dictionary<string, Vector3> Synthetic()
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

    private static Dictionary<string, Vector3> Load(string path)
    {
        var line = File.ReadLines(path).First();
        return JsonDocument.Parse(line).RootElement.EnumerateObject()
            .Where(b => b.Value.ValueKind == JsonValueKind.Object && b.Value.TryGetProperty("Position", out _))
            .ToDictionary(b => b.Name, b =>
            {
                var v = b.Value.GetProperty("Position").GetString()!.Split(',')
                    .Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                return new Vector3(v[0], v[1], v[2]);
            });
    }

    /// <summary>把模型空间的姿势放到世界里（平移 + 绕竖直轴转），按插件的办法推出脸、朝向、体型、脚。</summary>
    private static (Subject S, Quaternion R, Dictionary<string, Vector3> W) Make(Dictionary<string, Vector3> model, Vector3 pos, float yawDeg)
    {
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawDeg * MathF.PI / 180);
        Vector3 World(Vector3 p) => pos + Vector3.Transform(p, rot);
        var w = model.ToDictionary(kv => kv.Key, kv => World(kv.Value));
        var eyeL = model["j_f_eye_l"];
        var eyeR = model["j_f_eye_r"];
        var faceM = (eyeL + eyeR) / 2;
        var face = World(faceM);
        var up = Vector3.Normalize(World(model["j_kao"]) - World(model["j_kubi"]));
        var fwd = Vector3.Normalize(Vector3.Cross(up, World(eyeR) - World(eyeL)));
        if (model.TryGetValue("j_f_uhana", out var nose) && Vector3.Dot(fwd, World(nose) - face) < 0) fwd = -fwd;
        var feet = new[] { "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r" }.Where(w.ContainsKey).Select(b => w[b]).OrderBy(p => p.Y).First();
        var s = new Subject(face, fwd, up, Math.Clamp(faceM.Y / 1.58f, 0.4f, 1.5f)) { Pelvis = w["j_kosi"], Feet = feet };
        return (s, rot, w);
    }

    // ---------- 规格（和 ShotPlanner 的表一致） ----------

    private static (float Top, float Bottom) Margins(ShotSize size) => size switch
    {
        ShotSize.ExtremeClose => (0.04f, 0.04f),
        ShotSize.Close => (0.07f, 0.03f),
        ShotSize.MediumClose => (0.08f, 0.02f),
        ShotSize.Medium => (0.09f, 0.02f),
        ShotSize.Cowboy => (0.09f, 0.02f),
        _ => (0.08f, 0.06f),
    };

    private const float SideLimit = 0.9f;   // 左右留白每边 0.05

    private static float Azimuth(ShotAngle angle) => angle switch
    {
        ShotAngle.Front => 0, ShotAngle.Slight => 18, ShotAngle.ThreeQuarter => 40, ShotAngle.Side => 90, _ => 180,
    };

    /// <summary>顶拍跟着脸抬多高变：平视 50°，夹在 40~75。</summary>
    private static float Elevation(ShotHeight height, Subject s) => height switch
    {
        ShotHeight.Top => Math.Clamp(50 + MathF.Asin(Math.Clamp(s.Forward.Y, -1f, 1f)) * 180 / MathF.PI, 40, 75), ShotHeight.High => 30, ShotHeight.SlightHigh => 12, ShotHeight.SlightLow => -10, ShotHeight.Low => -25, _ => 0,
    };

    private static readonly (string Name, float TanV, float TanH, bool Landscape)[] Frames =
    [
        ("3:2 横 85mm", 18f / 85f / 1.5f, 18f / 85f, true),
        ("2:3 竖 50mm", 18f / 50f, 18f / 50f / 1.5f, false),
    ];

    private static (string Name, float TanV, float TanH, bool Landscape)[] _run = Frames;   // 这一次逐个跑的画框

    // ---------- 投影 ----------

    private readonly record struct Cam(Vector3 P, Vector3 F, Vector3 U, Vector3 R, float TanV, float TanH)
    {
        public static Cam Of(Vector3 position, Vector3 forward, Vector3 up, float tanV, float tanH)
        {
            var f = Vector3.Normalize(forward);
            var u = Vector3.Normalize(up);
            return new Cam(position, f, u, Vector3.Normalize(Vector3.Cross(f, u)), tanV, tanH);
        }

        /// <summary>归一化画面坐标（框内 -1..1，右、上为正）和深度。</summary>
        public (float X, float Y, float Z) Proj(Vector3 q)
        {
            var v = q - P;
            var z = Vector3.Dot(v, F);
            return (Vector3.Dot(v, R) / z / TanH, Vector3.Dot(v, U) / z / TanV, z);
        }

        public CameraPose Pose => new(P, F, U, 2 * MathF.Atan(TanV), TanH / TanV);
    }

    private static Vector3 HeadTop(Subject s) => s.Face + Vector3.Normalize(s.Up) * 0.13f * s.Scale;

    private static Vector3 HorizontalFront(Subject s) => Vector3.Normalize(s.Forward with { Y = 0 });

    private static float Deg(float rad) => rad * 180 / MathF.PI;

    // ---------- 检查 ----------

    private static void Run(string name, Dictionary<string, Vector3> model)
    {
        var before = (_total, _fails);
        (_shifted, _notes, _reduced) = (0, 0, 0);
        var (s0, r0, w0) = Make(model, Vector3.Zero, 0);
        var feetY = s0.Feet!.Value.Y;
        Console.WriteLine($"== {name}：脸 {s0.Face}  朝向 {s0.Forward}  体型 {s0.Scale:0.00}  脚 {s0.Feet}");
        var placements = new[] { (new Vector3(12.5f, 3.2f, -40f), 70f), (new Vector3(-5f, 0f, 8f), -135f) };
        var others = placements.Select(pl => Make(model, pl.Item1, pl.Item2)).ToArray();

        // 1~3：所有组合。留空先关后开：开时的距离要和关时比
        var offDistance = new Dictionary<(string, ShotSize, ShotAngle, ShotHeight, float, int), (float Distance, int Points)>();
        foreach (var (fname, tanV, tanH, landscape) in _run)
        foreach (var size in Enum.GetValues<ShotSize>())
        foreach (var angle in Enum.GetValues<ShotAngle>())
        foreach (var height in Enum.GetValues<ShotHeight>())
        foreach (var lead in new[] { false, true })
        foreach (var dutch in new[] { 0f, 15f })
        foreach (var side in new[] { 1, -1 })
        {
            var req = new ShotRequest(size, angle, side, height, dutch, lead);
            var key = (fname, size, angle, height, dutch, side);
            var tag = $"{name} {fname} {size} {angle} {height} 留空={lead} 荷兰={dutch} 边={side}";
            var framed = ShotPlanner.Frame(s0, r0, w0, req, tanV, tanH);
            Check(framed is not null, tag + " 算出机位");
            if (framed is not { } fr) continue;
            var (p, pts, pivot) = (fr.Plan, fr.Points, fr.Pivot);
            var cam = Cam.Of(p.Position, p.Forward, p.Up, tanV, tanH);
            Check(MathF.Abs(Vector3.Dot(Vector3.Normalize(p.Forward), Vector3.Normalize(p.Up))) < 1e-3f, tag + " 视线和上方向垂直");
            var (top, bottom) = Margins(size == ShotSize.Wide ? ShotSize.Full : size);
            var (topLim, bottomLim) = (1 - 2 * top, 1 - 2 * bottom);
            var proj = pts.Select(cam.Proj).ToList();
            Check(proj.All(q => q.Z > 0.05f && MathF.Abs(q.X) <= SideLimit + 1e-3f && q.Y <= topLim + 1e-3f && q.Y >= -bottomLim - 1e-3f),
                  tag + " 要拍的点都在留白限内");
            var fill = proj.Max(q => MathF.Max(MathF.Abs(q.X) / SideLimit, MathF.Max(q.Y / topLim, -q.Y / bottomLim)));
            var nearest = Vector3.Distance(p.Position, pivot) < 0.3005f;   // 已经贴到最近距离 0.3 m，不是退远了
            if (size != ShotSize.Wide && !nearest) Check(fill >= 0.97f, tag + $" 不会退太远（最紧的约束到 {fill:0.000}）");
            var aim = cam.Proj(pivot);
            // 留空不让镜头退远太多：开时的距离不超过关时的 1.09 倍（规则：手臂拍不拍全按不留空定，留空最多再远 8%）。
            // 开和关为了不切在关节上补的点不一样多时另算：补点本身最多让距离远 1.3 倍；
            // 半身为了躲关节还会换前臂上切的位置（点数不变），也按这个算。
            // 实采姿势再放宽一成：8% 是和「居中、还没为躲关节左右挪」时的距离比的，关掉留空的那次挪了以后可能更近一点
            if (!lead) offDistance[key] = (p.Distance, pts.Count);
            var (off, offPoints) = offDistance.GetValueOrDefault(key, (float.NaN, 0));
            if (lead) Check(p.Distance <= off * (pts.Count != offPoints || size == ShotSize.Medium ? 1.09f * 1.3f : model == _synthetic ? 1.09f : 1.09f * 1.1f), tag + $" 留空不退远（开 {p.Distance:0.000} / 关 {off:0.000}，点数 {pts.Count} / {offPoints}）");

            Check(p.Position.Y >= feetY + 0.149f, tag + " 镜头不在地下");
            var floorClamped = p.Position.Y <= feetY + 0.1501f;
            var toCam = p.Position - pivot;
            var az = Deg(MathF.Acos(Math.Clamp(Vector3.Dot(HorizontalFront(s0), Vector3.Normalize(toCam with { Y = 0 })), -1, 1)));
            Check(MathF.Abs(az - Azimuth(angle)) < 0.5f, tag + $" 水平角 {az:0.0}°");
            if (angle is not (ShotAngle.Front or ShotAngle.Back))
                Check(ShotPlanner.SideOf(s0 with { Face = pivot }, r0, p.Position) == side, tag + " 在要的那一边");
            if (!floorClamped)
            {
                var el = Deg(MathF.Asin(toCam.Y / toCam.Length()));
                Check(MathF.Abs(el - Elevation(height, s0)) < 0.5f, tag + $" 仰角 {el:0.0}°");
            }
            var roll = ShotCheck.Roll(p.Forward, p.Up) ?? float.NaN;
            Check(MathF.Abs(roll - dutch) < 0.2f, tag + $" 荷兰角 {roll:0.0}°");

            // 2：竖直规则
            if (size is ShotSize.Close or ShotSize.MediumClose or ShotSize.Medium)
                Check((1 + aim.Y) / 2 >= 0.62f - 0.005f, tag + $" 眼睛高度 {(1 + aim.Y) / 2:0.000}");
            if (size is ShotSize.MediumClose or ShotSize.Medium or ShotSize.Cowboy or ShotSize.Full)
            {
                var headroom = (1 - cam.Proj(HeadTop(s0)).Y) / 2;
                var strict = landscape && height == ShotHeight.Eye && dutch == 0;
                // 合成站姿卡得紧；实采姿势为了不切在关节上会把画框往下挪一点（头顶最多多留 0.1）
                var slack = name == "合成骨架" ? 0.03f : 0.11f;
                Check(strict ? headroom >= top - 0.01f && headroom <= top + slack : headroom >= top - 0.01f, tag + $" 头顶留白 {headroom:0.000}");
            }

            // 3：水平规则：要拍的点在画面里的左右中点 = −look/3（留空开）或 0（关）；look 按参考点到镜头的水平方向算右方向，和 ShotPlanner 一致。
            // 例外：留空要的偏移放不下（会比不留空远出 8%）或挪了会切在关节上时，少偏一点或不偏——方向对、不超过 |look|/3；
            // 这样放会让脸挤到它朝的那一边（体检的 FacingOut）时往回挪——这时脸正好停在界线的 0.9 倍处；
            // 左右边压在关节上时左右挪一点躲开——这时体检没有切关节。远景按全身的位置放，只要求脸不朝画外
            var look = Vector3.Dot(s0.Forward, Vector3.Normalize(Vector3.Cross(pivot - p.Position, Vector3.UnitY)));
            var wantX = lead ? -Math.Clamp(look, -1, 1) / 3 : 0;
            var centerX = (proj.Min(q => q.X) + proj.Max(q => q.X)) / 2;
            if (MathF.Abs(centerX - wantX) < 0.01f)
            {
                if (lead && angle == ShotAngle.Front) Check(MathF.Abs(centerX) < 0.03f, tag + $" 正面居中 {centerX:0.000}");
                // 侧面到三分线：只在脸大致平视时成立（低头 / 仰头时脸朝向的水平分量小于 1，偏得相应少一些，上面那条已经核对过）
                if (lead && angle == ShotAngle.Side && MathF.Abs(s0.Forward.Y) < 0.2f)
                    Check(MathF.Abs(MathF.Abs(centerX) - 1f / 3) < 0.03f, tag + $" 侧面到三分线 {centerX:0.000}");
            }
            else
            {
                _shifted++;
                var camLook = Vector3.Dot(s0.Forward, Vector3.Normalize(Vector3.Cross(cam.F, Vector3.UnitY)));
                var faceOut = cam.Proj(s0.Face).X * MathF.Sign(camLook);
                var guarded = lead && MathF.Abs(faceOut - ShotCheck.FacingOffset * 0.9f) < 0.01f;
                // 躲体检问题挪的：结果里没有切关节（要留空时也没有脸朝画外），挪的量不超过保护加左右挪的上限
                var slid = MathF.Abs(centerX - wantX) <= 0.35f
                           && !ShotCheck.Inspect(s0, w0, cam.Pose, tanV, tanH).Any(i => i.Kind == ShotIssueKind.JointCut || lead && i.Kind == ShotIssueKind.FacingOut);
                var wide = size == ShotSize.Wide && faceOut <= ShotCheck.FacingOffset;
                var capped = lead && centerX * wantX >= -1e-3f && MathF.Abs(centerX) <= MathF.Abs(wantX) + 0.01f;
                if (capped) _reduced++;
                Check(guarded || slid || wide || capped, tag + $" 左右位置 {centerX:0.000}（要 {wantX:0.000}；挪了，但不是因为脸朝画外 / 躲关节，脸 {faceOut:0.000}）");
            }

            // 平移 / 转身后距离与竖直位置稳定
            foreach (var (s2, r2, w2) in others)
            {
                var f2 = ShotPlanner.Frame(s2, r2, w2, req, tanV, tanH);
                var ok = false;
                var info = "算不出";
                if (f2 is { } g)
                {
                    var c2 = Cam.Of(g.Plan.Position, g.Plan.Forward, g.Plan.Up, tanV, tanH);
                    var aim2 = c2.Proj(g.Pivot);
                    ok = MathF.Abs(g.Plan.Distance - p.Distance) < 0.01f && MathF.Abs(aim2.Y - aim.Y) < 0.01f;
                    info = $"{p.Distance:0.0000} / {g.Plan.Distance:0.0000}，aimY {aim.Y:0.0000} / {aim2.Y:0.0000}";
                }
                Check(ok, tag + $" 平移 / 转身后稳定（{info}）");
            }
        }

        Console.WriteLine($"{name}：人没有放在留空要的位置的组合 {_shifted} 个（其中留空放不下、少偏或不偏的 {_reduced} 个）");

        // 4：景别由近到远（留空开 / 关都要成立）。合成骨架要严格递增；实采姿势里相邻景别要拍的内容可能差不多
        // （手垂到大腿、手臂往镜头伸），参考点高度不同（半身对着眼睛、七分身起对着身体中间）带来的透视差会让它们小幅倒挂，
        // 允许后一个不小于前一个的 85%，倒挂的打印出来
        var strictOrder = model == _synthetic;
        foreach (var (fname, tanV, tanH, _) in _run)
        foreach (var angle in Enum.GetValues<ShotAngle>())
        foreach (var lead in new[] { true, false })
        {
            var ds = Enum.GetValues<ShotSize>()
                .Select(sz => ShotPlanner.Plan(s0, r0, w0, new ShotRequest(sz, angle, 1, ShotHeight.Eye, 0, lead), tanV, tanH)?.Distance ?? float.NaN)
                .ToArray();
            var text = $"{name} {fname} {angle} 留空={lead} 景别由近到远：{string.Join(" / ", ds.Select(d => d.ToString("0.00")))}";
            var pairs = ds.Zip(ds.Skip(1)).ToArray();
            Check(pairs.All(x => strictOrder ? x.First < x.Second : x.Second >= x.First * 0.85f), text);
            if (!strictOrder && pairs.Any(x => x.Second <= x.First)) Console.WriteLine("  注：相邻景别小幅倒挂  " + text);
        }

        // 验收例子：2:3 竖 50mm、Medium、3/4、平视，留空开 / 关的距离和腰线位置（j_sebo_a 的归一化 y）
        {
            var (_, tanV, tanH, _) = Frames[1];
            var parts = new List<string>();
            foreach (var lead in new[] { true, false })
                if (ShotPlanner.Plan(s0, r0, w0, new ShotRequest(ShotSize.Medium, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, lead), tanV, tanH) is { } p)
                {
                    var cam = Cam.Of(p.Position, p.Forward, p.Up, tanV, tanH);
                    parts.Add($"留空={lead} {p.Distance:0.00} m 腰线 y={(w0.TryGetValue("j_sebo_a", out var waist) ? cam.Proj(waist).Y : float.NaN):0.00}");
                }
            Console.WriteLine($"{name}  2:3 竖 50mm Medium 3/4 平视：{string.Join("；", parts)}");
        }

        // 各景别在 3:2 横 85mm、平视、3/4 下的距离、眼睛高度、头顶留白
        {
            var (_, tanV, tanH, _) = Frames[0];
            Console.WriteLine($"{name}  3:2 横 85mm  平视  3/4（景别 / 距离 m / 眼睛高度 / 头顶留白）");
            foreach (var size in Enum.GetValues<ShotSize>())
                if (ShotPlanner.Plan(s0, r0, w0, new ShotRequest(size, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, true), tanV, tanH) is { } p)
                {
                    var cam = Cam.Of(p.Position, p.Forward, p.Up, tanV, tanH);
                    Console.WriteLine($"  {size,-13} {p.Distance,6:0.00}  {(1 + cam.Proj(s0.Face).Y) / 2:0.000}  {(1 - cam.Proj(HeadTop(s0)).Y) / 2:0.000}");
                }
        }

        // 5：微调
        foreach (var (fname, tanV, tanH, _) in _run)
        foreach (var size in new[] { ShotSize.Close, ShotSize.MediumClose, ShotSize.Medium, ShotSize.Cowboy, ShotSize.Full })
        {
            var tag = $"{name} {fname} {size}";
            var basic = new ShotRequest(size, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, true);
            foreach (var (orbit, lift) in new[] { (15f, 0f), (-30f, 0f), (0f, 10f), (0f, -20f), (25f, 15f) })
            {
                if (ShotPlanner.Frame(s0, r0, w0, basic with { Orbit = orbit, Lift = lift }, tanV, tanH) is not { } f)
                {
                    Check(false, tag + $" Orbit={orbit} Lift={lift} 算出机位");
                    continue;
                }
                var toCam = f.Plan.Position - f.Pivot;
                var az = Deg(MathF.Acos(Math.Clamp(Vector3.Dot(HorizontalFront(s0), Vector3.Normalize(toCam with { Y = 0 })), -1, 1)));
                var el = Deg(MathF.Asin(toCam.Y / toCam.Length()));
                var clamped = f.Plan.Position.Y <= feetY + 0.1501f;
                Check(MathF.Abs(az - MathF.Abs(40 + orbit)) < 0.5f, tag + $" Orbit={orbit} 水平角 {az:0.0}°");
                if (!clamped) Check(MathF.Abs(el - lift) < 0.5f, tag + $" Lift={lift} 仰角 {el:0.0}°");
            }
            // 预设 + Lift 超出范围时夹在 78°（低着头的姿势顶拍只有 40°，加 30° 还不到上限）
            if (ShotPlanner.Frame(s0, r0, w0, basic with { Height = ShotHeight.Top, Lift = 30 }, tanV, tanH) is { } top)
            {
                var toCam = top.Plan.Position - top.Pivot;
                var el = Deg(MathF.Asin(toCam.Y / toCam.Length()));
                var want = MathF.Min(78, Elevation(ShotHeight.Top, s0) + 30);
                Check(MathF.Abs(el - want) < 0.5f, tag + $" 顶拍加 Lift 后仰角 {want:0.0}°（{el:0.0}°）");
            }
            var d1 = ShotPlanner.Plan(s0, r0, w0, basic, tanV, tanH)?.Distance ?? float.NaN;
            var d13 = ShotPlanner.Plan(s0, r0, w0, basic with { DistanceScale = 1.3f }, tanV, tanH)?.Distance ?? float.NaN;
            Check(MathF.Abs(d13 / d1 - 1.3f) < 0.013f, tag + $" DistanceScale 1.3（{d1:0.000} → {d13:0.000}）");
        }

        // 6：缺骨骼（只有脸）
        var faceOnly = new Dictionary<string, Vector3>();
        foreach (var size in Enum.GetValues<ShotSize>())
            Check(ShotPlanner.Plan(s0 with { Pelvis = null, Feet = null }, r0, faceOnly, new ShotRequest(size, ShotAngle.Front, 1, ShotHeight.Eye, 0, true), 0.2f, 0.3f) is not null,
                  $"{name} {size} 骨骼缺了也能算（按体型推）");

        // 7：构图体检
        InspectChecks(name, s0, r0, w0);

        var (t, f0) = (_total - before._total, _fails - before._fails);
        Console.WriteLine(f0 == 0 ? $"{name}：全部通过（{t} 项）" : $"{name}：{f0} / {t} 项失败");
    }

    private static string Describe(List<ShotIssue> issues)
        => issues.Count == 0 ? "无" : string.Join("，", issues.Select(i => $"{i.Kind}{(i.Joint.Length > 0 ? "(" + i.Joint + ")" : "")} {i.Value:0.000} @({i.Screen.X:0.00},{i.Screen.Y:0.00})"));

    private static void InspectChecks(string name, Subject s0, Quaternion r0, Dictionary<string, Vector3> w0)
    {
        // 标准机位：各景别、各角度、各高低档、默认焦距，横竖两种画框，体检应为空。离脸近是焦距的事（界面上焦距「自动」时
        // 用 PlanWithFocal 换长焦），所以允许 FaceTooClose；大特写体检本来就不报它。顶视（70°）不查：几乎从头顶往下看，
        // 人在画面里的上下是从头到脚的透视缩短，「头顶留白」「切在关节上」这些按站姿立的规矩不适用。
        // 合成骨架在平视、略俯、略仰下不为空算失败；俯拍 / 仰拍（30° / 25°）透视大，偶尔躲不开（比如特写俯拍时下沿压到肘），
        // 和实采姿势一样只打印「注：」并计数
        var synthetic = name == "合成骨架";
        var notes = new Dictionary<string, int>();
        foreach (var landscape in new[] { true, false })
        foreach (var size in Enum.GetValues<ShotSize>())
        foreach (var angle in Enum.GetValues<ShotAngle>())
        foreach (var height in Enum.GetValues<ShotHeight>())
        foreach (var side in new[] { 1, -1 })
        {
            if (height == ShotHeight.Top) continue;
            var longTan = 18f / ShotPlanner.DefaultFocal(size);
            var (tanV, tanH) = landscape ? (longTan / 1.5f, longTan) : (longTan, longTan / 1.5f);
            var tag = $"{name} 体检 {(landscape ? "3:2 横" : "2:3 竖")} {ShotPlanner.DefaultFocal(size)}mm {size} {angle} {height} 边={side}";
            if (ShotPlanner.Plan(s0, r0, w0, new ShotRequest(size, angle, side, height, 0, true), tanV, tanH) is not { } p)
            {
                Check(false, tag + " 算出机位");
                continue;
            }
            var issues = ShotCheck.Inspect(s0, w0, Cam.Of(p.Position, p.Forward, p.Up, tanV, tanH).Pose, tanV, tanH);
            var unexpected = issues.Where(i => i.Kind != ShotIssueKind.FaceTooClose).ToList();
            var text = tag + $" 标准机位体检为空（{Describe(issues)}，距离 {p.Distance:0.00}）";
            if (synthetic && height is ShotHeight.Eye or ShotHeight.SlightHigh or ShotHeight.SlightLow) Check(unexpected.Count == 0, text);
            else if (unexpected.Count > 0)
            {
                Console.WriteLine("  注：" + text);
                foreach (var i in unexpected)
                {
                    var k = i.Kind + (i.Joint.Length > 0 ? "(" + i.Joint + ")" : "");
                    notes[k] = notes.GetValueOrDefault(k) + 1;
                }
                _notes++;
            }
        }
        if (notes.Count > 0) Console.WriteLine($"{name}：标准机位体检不为空的组合 {_notes} 个（{string.Join("，", notes.Select(kv => kv.Key + " " + kv.Value))}）");
        // 下面是人为造问题、看每种提示报不报得出来：造法按站姿来（下沿压在膝上、0.5 米贴脸……），只用合成骨架跑
        if (!synthetic) return;

        // PlanWithFocal：离脸不够远就换长焦重算
        {
            (float, float) Portrait(float focal) => (18f / focal, 18f / focal / 1.5f);
            var req = new ShotRequest(ShotSize.Medium, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, true);
            var need = ShotPlanner.MinFaceDistance * s0.Scale;
            var plain = ShotPlanner.Plan(s0, r0, w0, req, 18f / 50f, 18f / 75f);
            var r = ShotPlanner.PlanWithFocal(s0, r0, w0, req, 50, 200, Portrait);
            var tag = $"{name} PlanWithFocal 2:3 竖 Medium 50mm 起步（原离脸 {plain?.FaceDistance:0.00}）";
            if (plain is { } pl && pl.FaceDistance < need * 0.98f)
                Check(r is { } a && a.Focal > 50 && a.Plan.FaceDistance >= need * 0.97f, tag + $" → {r?.Focal:0.0}mm 离脸 {r?.Plan.FaceDistance:0.00}");
            else Check(r is { } a && a.Focal == 50, tag + $" 本来就够远，焦距不变（{r?.Focal:0.0}mm）");
            // 最长焦距卡住：返回最长焦距，不死循环
            var close = new ShotRequest(ShotSize.Close, ShotAngle.Front, 1, ShotHeight.Eye, 0, true);
            var stuck = ShotPlanner.PlanWithFocal(s0, r0, w0, close, 24, 30, Portrait);
            Check(stuck is { } b && MathF.Abs(b.Focal - 30) < 1e-3f, $"{name} PlanWithFocal 特写 24mm 起步、最长 30mm：卡在 30mm（{stuck?.Focal:0.0}mm 离脸 {stuck?.Plan.FaceDistance:0.00}）");
            // 本来就够远（全身 35mm）：焦距不变、机位和 Plan 一样
            var full = new ShotRequest(ShotSize.Full, ShotAngle.ThreeQuarter, 1, ShotHeight.Eye, 0, true);
            var fr = ShotPlanner.PlanWithFocal(s0, r0, w0, full, 35, 200, Portrait);
            var fp = ShotPlanner.Plan(s0, r0, w0, full, 18f / 35f, 18f / 35f / 1.5f);
            Check(fr is { } c && c.Focal == 35 && fp is { } d && Vector3.Distance(c.Plan.Position, d.Position) < 1e-4f,
                  $"{name} PlanWithFocal 全身 35mm 本来就够远：焦距不变（{fr?.Focal:0.0}mm）");
        }

        bool Has(List<ShotIssue> issues, ShotIssueKind kind, string joint = "") => issues.Any(i => i.Kind == kind && (joint.Length == 0 || i.Joint == joint));
        var (tanV50, tanH50) = (18f / 50f / 1.5f, 18f / 50f);   // 3:2 横 50mm
        var front = HorizontalFront(s0);

        // 正面平视看着某个关节，让它落在画框下沿往上 1.5% 处
        List<ShotIssue> EdgeOn(Vector3 joint, float distance)
        {
            var camera = new Vector3(joint.X, s0.Face.Y - 0.3f, joint.Z) + front * distance;
            var (f, u, _) = ShotPlanner.Orient(camera, joint, new Vector2(0, -0.97f * tanV50), 0);
            return ShotCheck.Inspect(s0, w0, Cam.Of(camera, f, u, tanV50, tanH50).Pose, tanV50, tanH50);
        }
        // 膝：下沿压在膝上（小腿出框）
        var knee = new[] { "j_asi_c_l", "j_asi_c_r" }.Select(n => w0[n]).MaxBy(k => k.Y);
        var kneeIssues = EdgeOn(knee, 2.5f);
        Check(Has(kneeIssues, ShotIssueKind.JointCut, "knee"), $"{name} 下沿压在膝上报 JointCut(knee)（{Describe(kneeIssues)}）");
        // 腕：选手尖朝下的那只手，下沿压在腕上（手出框）
        var wristName = new[] { "l", "r" }.MinBy(sd => (w0["j_te_" + sd] - w0["j_ude_b_" + sd]).Y);
        var wristIssues = EdgeOn(w0["j_te_" + wristName], 2.0f);
        Check(Has(wristIssues, ShotIssueKind.JointCut, "wrist"), $"{name} 下沿压在腕上报 JointCut(wrist)（{Describe(wristIssues)}）");

        // 半身标准机位，人往下挪 / 往上挪：头顶留白太多 / 太挤
        var medium = ShotPlanner.Plan(s0, r0, w0, new ShotRequest(ShotSize.Medium, ShotAngle.Front, 1, ShotHeight.Eye, 0, true), tanV50, tanH50)!.Value;
        var mediumCam = Cam.Of(medium.Position, medium.Forward, medium.Up, tanV50, tanH50);
        var mediumAim = mediumCam.Proj(s0.Face);
        List<ShotIssue> Shifted(float dy, float dutchDeg = 0)
        {
            var (f, u, _) = ShotPlanner.Orient(medium.Position, s0.Face, new Vector2(mediumAim.X * tanH50, (mediumAim.Y + dy) * tanV50), dutchDeg * MathF.PI / 180);
            return ShotCheck.Inspect(s0, w0, Cam.Of(medium.Position, f, u, tanV50, tanH50).Pose, tanV50, tanH50);
        }
        var baseIssues = Shifted(0);
        Check(baseIssues.Count == 0, $"{name} 半身标准机位体检为空（{Describe(baseIssues)}）");
        var low = Shifted(-0.42f);
        Check(Has(low, ShotIssueKind.HeadroomLarge) && low.First(i => i.Kind == ShotIssueKind.HeadroomLarge).Value > 0.22f,
              $"{name} 镜头抬高后头顶留白 > 0.22 报 HeadroomLarge（{Describe(low)}）");
        var high = Shifted(0.26f);
        Check(Has(high, ShotIssueKind.HeadroomTight) && high.First(i => i.Kind == ShotIssueKind.HeadroomTight).Value < 0,
              $"{name} 头顶出框一点报 HeadroomTight（{Describe(high)}）");
        var higher = Shifted(0.6f);
        Check(!Has(higher, ShotIssueKind.HeadroomTight), $"{name} 头顶出框很多（有意切头）不报 HeadroomTight（{Describe(higher)}）");

        // 滚转：2° 报、-2° 报且带符号、0° / 15° 不报
        var tilt = Shifted(0, 2);
        Check(tilt.Any(i => i.Kind == ShotIssueKind.SlightTilt && MathF.Abs(i.Value - 2) < 0.1f), $"{name} 滚转 2° 报 SlightTilt（{Describe(tilt)}）");
        var tiltN = Shifted(0, -2);
        Check(tiltN.Any(i => i.Kind == ShotIssueKind.SlightTilt && MathF.Abs(i.Value + 2) < 0.1f), $"{name} 滚转 -2° 报 SlightTilt（{Describe(tiltN)}）");
        Check(!Has(Shifted(0, 0), ShotIssueKind.SlightTilt) && !Has(Shifted(0, 15), ShotIssueKind.SlightTilt), $"{name} 滚转 0° / 15° 不报 SlightTilt");

        // 脸朝画外：3/4 侧的近景，把脸放到它朝的那一侧（偏离中心 0.4 个半宽）
        foreach (var side in new[] { 1, -1 })
        {
            var mcu = ShotPlanner.Plan(s0, r0, w0, new ShotRequest(ShotSize.MediumClose, ShotAngle.ThreeQuarter, side, ShotHeight.Eye, 0, true), tanV50, tanH50)!.Value;
            var cam = Cam.Of(mcu.Position, mcu.Forward, mcu.Up, tanV50, tanH50);
            var aim = cam.Proj(s0.Face);
            var good = ShotCheck.Inspect(s0, w0, cam.Pose, tanV50, tanH50);
            Check(!Has(good, ShotIssueKind.FacingOut), $"{name} 边={side} 视线前留空时不报 FacingOut（{Describe(good)}）");
            var camLook = Vector3.Dot(s0.Forward, Vector3.Normalize(Vector3.Cross(cam.F, Vector3.UnitY)));
            var (f, u, _) = ShotPlanner.Orient(mcu.Position, s0.Face, new Vector2(0.4f * MathF.Sign(camLook) * tanH50, aim.Y * tanV50), 0);
            var bad = ShotCheck.Inspect(s0, w0, Cam.Of(mcu.Position, f, u, tanV50, tanH50).Pose, tanV50, tanH50);
            Check(Has(bad, ShotIssueKind.FacingOut), $"{name} 边={side} 人放到朝向同侧报 FacingOut（{Describe(bad)}）");
        }
        // 背影不报 FacingOut
        {
            var back = ShotPlanner.Plan(s0, r0, w0, new ShotRequest(ShotSize.Medium, ShotAngle.Back, 1, ShotHeight.Eye, 0, false) { Orbit = -30 }, tanV50, tanH50)!.Value;
            var cam = Cam.Of(back.Position, back.Forward, back.Up, tanV50, tanH50);
            var aim = cam.Proj(s0.Face);
            var (f, u, _) = ShotPlanner.Orient(back.Position, s0.Face, new Vector2(0.5f * tanH50, aim.Y * tanV50), 0);
            var issues = ShotCheck.Inspect(s0, w0, Cam.Of(back.Position, f, u, tanV50, tanH50).Pose, tanV50, tanH50);
            Check(!Has(issues, ShotIssueKind.FacingOut), $"{name} 背影不报 FacingOut（{Describe(issues)}）");
        }

        // 0.5 米 24mm 广角贴脸
        {
            var (tanV, tanH) = (18f / 24f / 1.5f, 18f / 24f);
            var camera = s0.Face + front * 0.5f;
            var (f, u, _) = ShotPlanner.Orient(camera, s0.Face, Vector2.Zero, 0);
            var issues = ShotCheck.Inspect(s0, w0, Cam.Of(camera, f, u, tanV, tanH).Pose, tanV, tanH);
            Check(issues.Any(i => i.Kind == ShotIssueKind.FaceTooClose && MathF.Abs(i.Value - 0.5f) < 0.01f), $"{name} 0.5 米广角贴脸报 FaceTooClose（{Describe(issues)}）");
            // 同样的脸大小，换 135mm 退到 2.8 米：不报
            var (tv, th) = (18f / 135f / 1.5f, 18f / 135f);
            var far = s0.Face + front * 2.8f;
            (f, u, _) = ShotPlanner.Orient(far, s0.Face, Vector2.Zero, 0);
            var farIssues = ShotCheck.Inspect(s0, w0, Cam.Of(far, f, u, tv, th).Pose, tv, th);
            Check(!Has(farIssues, ShotIssueKind.FaceTooClose), $"{name} 135mm 2.8 米不报 FaceTooClose（{Describe(farIssues)}）");
            // 脸在镜头后面：返回空
            var behind = ShotCheck.Inspect(s0, w0, Cam.Of(camera, -f, u, tanV, tanH).Pose, tanV, tanH);
            Check(behind.Count == 0, $"{name} 脸在镜头后面时返回空（{Describe(behind)}）");
        }
    }
}
