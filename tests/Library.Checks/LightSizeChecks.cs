using System.Numerics;
using System.Text.Json;
using Posegraph.Lighting;

/// <summary>灯距和亮度跟体型走（LightRig.Sizing）：坐下不变、小个子脸上一样亮，旧存档照旧。</summary>
internal static class LightSizeChecks
{
    // 人族中原男的骨长（米）：髋到头的五段、腿的三段（后端的骨架数据）
    private static readonly float[] Spine = [0.0000f, 0.1650f, 0.1700f, 0.1650f, 0.0900f];
    private static readonly float[] Leg = [0.3700f, 0.1000f, 0.3500f];

    /// <summary>一副骨架：size 倍大小；sitting 时大腿朝前、小腿垂下。</summary>
    private static Dictionary<string, Vector3> Bones(float size, bool sitting)
    {
        var w = new Dictionary<string, Vector3>();
        var p = new Vector3(0, sitting ? 0.45f * size : 0.85f * size, 0);
        w["j_kosi"] = p;
        string[] spine = ["j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao"];
        for (var i = 0; i < 5; i++) w[spine[i]] = p += Vector3.UnitY * Spine[i] * size;
        foreach (var side in new[] { "_l", "_r" })
        {
            var q = w["j_asi_a" + side] = w["j_kosi"] + new Vector3(side == "_l" ? 0.1f : -0.1f, 0, 0) * size;
            string[] leg = ["j_asi_b", "j_asi_c", "j_asi_d"];
            for (var i = 0; i < 3; i++) w[leg[i] + side] = q += (sitting && i < 2 ? Vector3.UnitZ : -Vector3.UnitY) * Leg[i] * size;
        }
        return w;
    }

    private static Subject Person(float size, bool sitting)
    {
        var w = Bones(size, sitting);
        var face = w["j_kao"] + new Vector3(0, 0.05f, 0.08f) * size;
        return new Subject(face, Vector3.UnitZ, Vector3.UnitY, Math.Clamp(face.Y / 1.58f, 0.4f, 1.5f)) { Body = Subject.BodySize(w) };
    }

    /// <summary>灯照到脸上的亮度：颜色 ÷ 距离的平方（线性、立方衰减按各自的次方）。</summary>
    private static float OnFace(LightState s, Subject subject)
        => s.Color.Length() / MathF.Pow(Vector3.Distance(s.Position, subject.Center), LightKinds.Power(s.Decay));

    private static List<LightState> Solve(LightRig rig, Subject subject)
        => LightRigs.Solve([.. rig.Lights], LightRigs.Group([subject.Sized(rig.Sizing)], LightFraming.Face), new Vector3(0, 1.4f, 3), RigTweaks.Default, 0);

    public static void Run(Action<bool, string> check)
    {
        Subject standing = Person(1, false), sitting = Person(1, true), small = Person(0.478f, false), smallSitting = Person(0.478f, true);
        check(MathF.Abs(standing.Body - sitting.Body) < 1e-3f && sitting.Scale < 0.75f * standing.Scale, $"体型：坐下不变（{standing.Body:0.000}），眼高比例会变小（{standing.Scale:0.00} → {sitting.Scale:0.00}）");
        check(MathF.Abs(small.Body / standing.Body - 0.478f) < 5e-3f, $"体型：拉拉菲尔是人族的 {small.Body / standing.Body:0.000}");
        check(Subject.BodySize(new Dictionary<string, Vector3>()) == 0 && (standing with { Body = 0 }).Sized(1).Scale == standing.Scale, "骨头不全：退回眼高比例");

        float worst = 0, before = 0;
        foreach (var rig in LightRigs.Builtin)
        {
            var reference = Solve(rig, standing);
            foreach (var who in new[] { sitting, small, smallSitting })
            {
                var (now, old) = (Solve(rig, who), Solve(rig with { Sizing = 0 }, who));
                for (var i = 0; i < reference.Count; i++)
                {
                    var want = OnFace(reference[i], standing with { Center = standing.Face });
                    if (want < 1e-6f) continue;
                    worst = MathF.Max(worst, MathF.Abs(OnFace(now[i], who) / want - 1));
                    before = MathF.Max(before, OnFace(old[i], who) / want);
                }
            }
        }
        check(worst < 0.02f, $"内置方案：坐着、拉拉菲尔脸上和人族站着一样亮（最多差 {worst * 100:0.0}%，以前最多亮到 {before:0.0} 倍）");
        check(LightRigs.Builtin.All(r => r.Sizing == 1), "内置方案都用新算法");
        var a = Solve(LightRigs.Builtin[0], standing)[0];
        var b = Solve(LightRigs.Builtin[0] with { Sizing = 0 }, standing)[0];
        check(Vector3.Distance(a.Position, b.Position) < 0.12f, $"人族站着：灯的位置和以前差不多（差 {Vector3.Distance(a.Position, b.Position) * 100:0} 厘米）");

        // 旧存档：没有 Sizing 这一项
        var json = JsonSerializer.Serialize(LightRigs.Builtin[0]);
        check(json.Contains("\"Sizing\":1") && JsonSerializer.Deserialize<LightRig>(json)!.Sizing == 1, "新存的方案记着新算法");
        var legacy = JsonSerializer.Deserialize<LightRig>(json.Replace(",\"Sizing\":1", ""))!;
        check(legacy.Sizing == 0, "以前存的方案读出来是旧算法");
        var l = Solve(legacy, sitting)[0];
        var expected = legacy.Lights[0].Distance * sitting.Scale;
        check(MathF.Abs(Vector3.Distance(l.Position, sitting.Face) - expected) < 1e-3f, "以前存的方案：灯距照旧按眼高算，存的时候什么样还是什么样");

        // 拖灯反算回来的距离和正算一致
        var subject = LightRigs.Group([small.Sized(1)], LightFraming.Face);
        var placed = LightRigs.Place(Solve(LightRigs.Builtin[0], small)[0].Position, subject, new Vector3(0, 1.4f, 3), RigTweaks.Default);
        check(MathF.Abs(placed.Distance - LightRigs.Builtin[0].Lights[0].Distance) < 1e-2f, "拖灯反算的距离和方案里的一致");
    }
}
