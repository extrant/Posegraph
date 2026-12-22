// 自动构图（AutoShot）、体型（ShotBody）、转视线（ViewSteer）的离线检查：dotnet ShotPlanner.Checks.dll --auto [姿势文件.jsonl ...]
// 每个姿势文件隔一段取一帧（舞蹈动作：站、蹲、下腰、踢腿都有），再加几个改出来的坐姿、躺姿。
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Posegraph;
using Posegraph.Lighting;
using Posegraph.Shots;

internal static class AutoChecks
{
    private static int _total, _fails;

    private static void Check(bool ok, string what)
    {
        _total++;
        if (ok) return;
        _fails++;
        Console.WriteLine("失败  " + what);
    }

    public static void All(IEnumerable<string> files, Dictionary<string, Vector3> standing)
    {
        // 不给文件：转视线 + 改出来的几个姿势；给了文件：只查文件里的（分几个进程同时跑）
        var list = files.ToList();
        if (list.Count == 0) Steering();
        var worst = 0.0;
        var firstSizes = new SortedDictionary<string, int>();
        void One(string name, Dictionary<string, Vector3> bones, float maxOff)
        {
            foreach (var portrait in new[] { true, false }) worst = Math.Max(worst, Rank(name, bones, portrait, maxOff, firstSizes));
        }
        if (list.Count == 0) One("站", standing, 45);
        if (list.Count == 0) One("仰躺", Turned(standing, Vector3.UnitX, -90, 0.12f), 60);
        if (list.Count == 0) One("侧躺", Turned(standing, Vector3.UnitZ, 90, 0.2f), 60);
        if (list.Count == 0) One("坐地", Sitting(standing), 45);
        foreach (var file in list)
        {
            var lines = File.ReadLines(file).ToList();
            float? scale = null;
            for (var i = 0; i < lines.Count; i += 40)
            {
                var bones = Parse(lines[i]);
                // 体型按骨骼长度量，蹲下、下腰都不变
                var measured = Shape(bones, Vector3.Zero, 0).Subject.Scale;
                scale ??= measured;
                Check(MathF.Abs(measured - scale.Value) < 0.03f * scale.Value, $"{Path.GetFileName(file)}#{i} 体型不随姿势变（{measured:0.000} / {scale:0.000}）");
                One($"{Path.GetFileName(file)}#{i}", bones, 90);
            }
        }
        Console.WriteLine($"第一个机位的景别：{string.Join("，", firstSizes.Select(k => $"{k.Key} {k.Value}"))}；最慢 {worst:0} ms");
        Console.WriteLine(_fails == 0 ? $"全部通过（{_total} 项）" : $"{_fails} / {_total} 项失败");
    }

    private static double Rank(string name, Dictionary<string, Vector3> bones, bool portrait, float maxOff, SortedDictionary<string, int> sizes)
    {
        var tag = $"{name} {(portrait ? "3:4 竖" : "3:2 横")}";
        var k = portrait ? 4f / 3 : 1.5f;
        (float, float) Lens(float f) => portrait ? (18f / f, 18f / f / k) : (18f / f / k, 18f / f);
        var max = 18f / (MathF.Tan(GposeCamera.MinFov / 2) * (portrait ? 1 : k));
        var shape = Shape(bones, Vector3.Zero, 0);
        var clock = Stopwatch.StartNew();
        var picks = AutoShot.RankAsync(shape, max, Lens, 8).Result;
        var ms = clock.Elapsed.TotalMilliseconds;
        Check(picks.Count >= 3, $"{tag} 至少有 3 个机位可换（{picks.Count}）");
        if (picks.Count == 0) return ms;
        sizes[picks[0].Size.ToString()] = sizes.GetValueOrDefault(picks[0].Size.ToString()) + 1;

        var s = shape.Subject;
        for (var i = 0; i < picks.Count; i++)
        {
            var p = picks[i];
            var toCamera = Vector3.Normalize(p.Plan.Position - s.Face);
            var off = Degrees(toCamera, s.Forward);
            if (i == 0) Check(off <= maxOff, $"{tag} 第一个机位看得见脸（偏 {off:0}°）");
            var (tanV, tanH) = Lens(p.Focal);
            var v = s.Face - p.Plan.Position;
            var z = Vector3.Dot(v, p.Plan.Forward);
            var x = Vector3.Dot(v, Vector3.Cross(p.Plan.Forward, p.Plan.Up)) / (z * tanH);
            var y = Vector3.Dot(v, p.Plan.Up) / (z * tanV);
            Check(z > 0 && MathF.Abs(x) < 0.96f && MathF.Abs(y) < 0.96f, $"{tag} #{i} 脸在画框里（{x:0.00}, {y:0.00}）");
            Check(p.Focal <= max + 0.01f && p.Plan.Distance is > 0.3f and < 30, $"{tag} #{i} 焦距、距离合理（{p.Focal:0} mm，{p.Plan.Distance:0.00} m）");
            Check(MathF.Asin(-p.Plan.Forward.Y) * 57.2958f < 88, $"{tag} #{i} 不越过正下方");
            for (var j = 0; j < i; j++)
                Check(p.Size != picks[j].Size || Degrees(p.Direction, picks[j].Direction) >= 19.9f, $"{tag} #{i} 和 #{j} 不雷同");
        }

        // 角色换位置、转身，第一个机位跟着走
        var moved = AutoShot.RankAsync(Shape(bones, new Vector3(120, -7, 45), 75), max, Lens, 1).Result;
        // 两个机位几乎同分时，浮点误差可能让它们换先后（一样好），所以比分数，不要求是同一个
        Check(moved.Count == 1 && MathF.Abs(moved[0].Score - picks[0].Score) < 0.01f,
              $"{tag} 换位置、转身后一样好（{picks[0].Size} {picks[0].Score:0.000} / {(moved.Count > 0 ? $"{moved[0].Size} {moved[0].Score:0.000}" : "无")}）");

        // 一面墙挡住半边：给的机位都在没挡的那边；全挡住时一个不给
        var wall = picks[0].Direction with { Y = 0 };
        Task<float[]> Half(IReadOnlyList<Vector3> at) => Task.FromResult(at.Select(c => Vector3.Dot(c - s.Face, wall) < 0.2f ? 1 : 0.1f).ToArray());
        Check(AutoShot.RankAsync(shape, max, Lens, 8, Half).Result.All(p => Vector3.Dot(p.Plan.Position - s.Face, wall) < 0.2f), $"{tag} 避开挡住的位置");
        Check(AutoShot.RankAsync(shape, max, Lens, 8, at => Task.FromResult(new float[at.Count])).Result.Count == 0, $"{tag} 全挡住时不给机位");
        // 四面墙的小房间：给的机位都在房间里，脸还在框里
        const float room = 1.6f;
        Task<float[]> Room(IReadOnlyList<Vector3> at) => Task.FromResult(at.Select(c =>
        {
            var d = c - s.Face;
            return MathF.Min(1, room / MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Z)));
        }).ToArray());
        var inside = AutoShot.RankAsync(shape, max, Lens, 8, Room).Result;
        Check(inside.Count >= 1 && inside.All(p => MathF.Max(MathF.Abs(p.Plan.Position.X - s.Face.X), MathF.Abs(p.Plan.Position.Z - s.Face.Z)) <= room + 0.001f),
              $"{tag} 小房间里也有机位且不出墙（{inside.Count}）");
        return ms;
    }

    // ---------- 转视线 ----------

    /// <summary>
    /// 模拟 GPose 相机。两种说法都试：Pan.x 绕世界竖直轴转（后端校准的结论）、绕随俯仰倾斜的轴转（插件里的实测注释）。
    /// Pan.y 上下不对称；参数晚 delay 帧才显示出来。
    /// </summary>
    private sealed class FakeCamera(bool tilted, float yaw, float pitch, int delay)
    {
        public Vector2 Pan;
        public float Roll;
        private readonly Queue<(Vector2, float)> _pending = new();
        private (Vector2 Pan, float Roll) _shown;

        public void Frame()
        {
            _pending.Enqueue((Pan, Roll));
            if (_pending.Count >= delay) _shown = _pending.Dequeue();
        }

        public (Vector3 Forward, Vector3 Up) View()
        {
            var (pan, roll) = _shown;
            var tilt = pan.Y * (pan.Y > 0 ? 1f : 0.93f);
            Quaternion Y(float a) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, a);
            Quaternion X(float a) => Quaternion.CreateFromAxisAngle(Vector3.UnitX, a);
            var q = tilted ? Y(yaw) * X(pitch) * Y(-pan.X) * X(tilt) : Y(yaw - pan.X) * X(pitch + tilt);
            q *= Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -roll);
            return (Vector3.Transform(-Vector3.UnitZ, q), Vector3.Transform(Vector3.UnitY, q));
        }
    }

    private static void Steering()
    {
        var random = new Random(5);
        float R(float a, float b) => a + (b - a) * random.NextSingle();
        var worst = 0;
        var oldFails = new int[2, 2];
        var count = new int[2];
        for (var n = 0; n < 1200; n++)
        {
            var tilted = n % 2 == 0;
            var steep = n % 4 >= 2;
            var pitch = steep ? R(-80, -58) : R(-45, 30);
            // 相机放好以后基准视线大致对着人；目标再差一点（人不在画面正中），也可能歪一个荷兰角
            var (basePitch, baseYaw) = (pitch + R(-8, 8), R(-180, 180));
            var goal = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (baseYaw + R(-25, 25)) / 57.2958f)
                       * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch / 57.2958f)
                       * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, R(-15, 15) / 57.2958f);
            var (gf, gu) = (Vector3.Transform(-Vector3.UnitZ, goal), Vector3.Transform(Vector3.UnitY, goal));
            var start = new Vector2(R(-0.5f, 0.5f), R(-0.4f, 0.4f));   // 用户原来的 Pan
            FakeCamera Camera()
            {
                var c = new FakeCamera(tilted, baseYaw / 57.2958f, basePitch / 57.2958f, 1 + n / 4 % 2) { Pan = start, Roll = 0.1f };
                c.Frame();
                c.Frame();
                return c;
            }

            var cam = Camera();
            var steer = new ViewSteer();
            var frames = 0;
            for (; frames < 60; frames++)
            {
                var (f, u) = cam.View();
                (cam.Pan, cam.Roll, var error) = steer.Step(f, u, gf, gu, cam.Pan, cam.Roll);
                if (error < 0.3f) break;
                cam.Frame();
            }
            worst = Math.Max(worst, frames);
            Check(frames < 40, $"转视线收敛 {(tilted ? "倾斜轴" : "竖直轴")} 俯仰 {pitch:0}°（{frames} 帧）");

            // 旧算法（SteerView 的公式）做对照，只统计
            var old = Camera();
            var done = false;
            for (var i = 0; i < 60 && !done; i++)
            {
                var (f, u) = old.View();
                done = Degrees(f, gf) < 0.3f && Degrees(u, gu) < 0.5f;
                var (y0, p0, r0) = GposeCamera.ViewAngles(f, u);
                var (y1, p1, r1) = GposeCamera.ViewAngles(gf, gu);
                old.Pan = new Vector2(Wrap(old.Pan.X + Wrap(y0 - y1)), Math.Clamp(old.Pan.Y + (p1 - p0) / 0.9f, -1.5f, 1.5f));
                old.Roll = Wrap(old.Roll + Wrap(r0 - r1));
                old.Frame();
            }
            count[steep ? 1 : 0]++;
            if (!done) oldFails[steep ? 1 : 0, tilted ? 1 : 0]++;
        }
        Console.WriteLine($"转视线：新算法最慢 {worst} 帧；旧算法 60 帧内转不到位：平缓 {oldFails[0, 0]}（竖直轴）/ {oldFails[0, 1]}（倾斜轴），"
                          + $"大俯角 {oldFails[1, 0]} / {oldFails[1, 1]}（每格 {count[0] / 2} 次）");
    }

    private static float Wrap(float a) => a - MathF.Tau * MathF.Floor((a + MathF.PI) / MathF.Tau);

    // ---------- 姿势 ----------

    private static float Degrees(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f)) * 57.2958f;

    private static Dictionary<string, Vector3> Turned(Dictionary<string, Vector3> m, Vector3 axis, float degrees, float lift)
        => m.ToDictionary(k => k.Key, k => Vector3.Transform(k.Value, Quaternion.CreateFromAxisAngle(axis, degrees / 57.2958f)) + Vector3.UnitY * lift);

    /// <summary>坐在地上、上身直、两腿往前伸。</summary>
    private static Dictionary<string, Vector3> Sitting(Dictionary<string, Vector3> m)
    {
        var hip = m["j_asi_a_l"].Y;
        return m.ToDictionary(k => k.Key, k =>
        {
            var p = k.Value;
            if (k.Key.StartsWith("j_asi") && !k.Key.StartsWith("j_asi_a")) p = new Vector3(p.X, hip, p.Z + hip - p.Y);
            return p - Vector3.UnitY * (hip - 0.1f);
        });
    }

    private static Dictionary<string, Vector3> Parse(string line)
        => JsonDocument.Parse(line).RootElement.EnumerateObject()
            .Where(b => b.Value.ValueKind == JsonValueKind.Object && b.Value.TryGetProperty("Position", out _))
            .ToDictionary(b => b.Name, b =>
            {
                var v = b.Value.GetProperty("Position").GetString()!.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                return new Vector3(v[0], v[1], v[2]);
            });

    private static PersonShape Shape(Dictionary<string, Vector3> model, Vector3 position, float yaw)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw / 57.2958f);
        var w = model.ToDictionary(k => k.Key, k => position + Vector3.Transform(k.Value, rotation));
        var (l, r) = (w["j_f_eye_l"], w["j_f_eye_r"]);
        var face = (l + r) / 2;
        var up = Vector3.Normalize(w["j_kao"] - w["j_kubi"]);
        var forward = Vector3.Normalize(Vector3.Cross(up, r - l));
        if (w.TryGetValue("j_f_uhana", out var nose) && Vector3.Dot(forward, nose - face) < 0) forward = -forward;
        var feet = new[] { "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r" }.Select(b => w[b]).MinBy(p => p.Y);
        // 体型故意给灯光那边的估法（坐、躺时偏小），由 ShotBody 改正
        var guess = Math.Clamp((face.Y - position.Y) / 1.58f, 0.4f, 1.5f);
        return ShotBody.Measure(new PersonShape(new Subject(face, forward, up, guess) { Pelvis = w["j_kosi"], Feet = feet }, rotation, w));
    }
}
