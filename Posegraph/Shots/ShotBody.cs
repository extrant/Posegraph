using System;
using System.Collections.Generic;
using System.Numerics;
using Posegraph.Lighting;

namespace Posegraph.Shots;

/// <summary>
/// 摆镜头用的体型。灯光那边按「眼睛离脚底多高」估体型，站着没问题；坐下、蹲下、躺着时眼睛低，人会被当成小个子，头和身体的大小都算错。
/// 这里改按骨骼的长度量，和姿势无关；头单独按两眼的间距量。
/// </summary>
public static class ShotBody
{
    // 脊柱（腰到头）加一条腿的长度 × 这个比例 = 站直时的眼高。5 个实采角色（含拉拉菲尔）都在 1.17~1.18
    private const float EyePerChain = 1.178f;
    private const float EyeHeight = 1.58f;     // 体型 1（人族中原）的眼高（米）
    private const float EyeSpacing = 0.055f;   // 两眼间距（米）：各种族在 0.051~0.060

    private static readonly string[] Spine = ["j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao"];

    /// <summary>把体型换成按骨骼量的；骨骼不全时那一项保持原样。</summary>
    public static PersonShape Measure(PersonShape shape)
    {
        var bones = shape.Bones;
        var subject = shape.Subject;
        if (Chain(bones, Spine) is { } spine && Leg(bones) is { } leg)
            subject = subject with { Scale = Math.Clamp((spine + leg) * EyePerChain / EyeHeight, 0.35f, 1.6f) };
        if (bones.TryGetValue("j_f_eye_l", out var l) && bones.TryGetValue("j_f_eye_r", out var r))
            subject = subject with { Head = Math.Clamp(Vector3.Distance(l, r) / EyeSpacing, 0.8f, 1.3f) };
        return shape with { Subject = subject };
    }

    private static float? Leg(IReadOnlyDictionary<string, Vector3> bones)
    {
        var l = Chain(bones, ["j_asi_a_l", "j_asi_c_l", "j_asi_d_l"]);
        var r = Chain(bones, ["j_asi_a_r", "j_asi_c_r", "j_asi_d_r"]);
        return l is { } a && r is { } b ? (a + b) / 2 : l ?? r;
    }

    private static float? Chain(IReadOnlyDictionary<string, Vector3> bones, string[] names)
    {
        var sum = 0f;
        for (var i = 1; i < names.Length; i++)
        {
            if (!bones.TryGetValue(names[i - 1], out var a) || !bones.TryGetValue(names[i], out var b)) return null;
            sum += Vector3.Distance(a, b);
        }
        return sum;
    }
}
