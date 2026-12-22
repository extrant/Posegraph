using System.Numerics;
using Posegraph.Faces;

namespace Posegraph;

/// <summary>
/// 判断「用户在 Brio 里改了骨骼」用的比较。不能拿读回的姿势直接和推送的比：Brio 的调整是叠在动画上的增量，
/// 游戏自己还会转头和脖子（套完后读回常差 1° 左右），那不是用户改的。所以套好后先读一份基准，之后都和基准比，
/// 收进修正时也把基准和推送之间本来就有的差扣掉。
/// </summary>
public static class PoseDiff
{
    public const float MinDeg = 1f;

    /// <summary>参与比较的骨骼：脸部 j_f_ 归表情页管，不算。</summary>
    public static bool Counts(string bone) => !bone.StartsWith("j_f_", StringComparison.Ordinal);

    /// <summary>bones 里朝向差 MinDeg 以上的骨骼数。</summary>
    public static int CountEdits(string before, string after, IReadOnlySet<string> bones)
    {
        var a = FacePose.Parse(before);
        var b = FacePose.Parse(after);
        var cos = MathF.Cos(MinDeg * MathF.PI / 360f);
        return bones.Count(n => a.TryGetValue(n, out var p) && b.TryGetValue(n, out var q)
                                && MathF.Abs(Quaternion.Dot(Quaternion.Normalize(p.Rotation), Quaternion.Normalize(q.Rotation))) < cos);
    }

    /// <summary>
    /// 把读回的 edited 换算成「从推送的 pushed 改起」：每根骨骼 edited·baseline⁻¹ 是用户转的量（模型空间），乘到 pushed 上。
    /// 没改过的骨骼正好等于 pushed。只换朝向，位置照读回的。
    /// </summary>
    public static string Rebase(string edited, string baseline, string pushed)
    {
        var e = FacePose.Parse(edited);
        var b = FacePose.Parse(baseline);
        var p = FacePose.Parse(pushed);
        var fixedBones = new Dictionary<string, BoneXf>();
        foreach (var (name, now) in e)
            if (Counts(name) && b.TryGetValue(name, out var was) && p.TryGetValue(name, out var want))
                fixedBones[name] = now with { Rotation = Quaternion.Normalize(now.Rotation * Quaternion.Inverse(was.Rotation) * want.Rotation) };
        return FacePose.Replace(edited, fixedBones);
    }
}
