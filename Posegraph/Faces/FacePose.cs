using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Posegraph.Faces;

/// <summary>一根骨骼在 Brio 姿势里的值（模型空间）。</summary>
public readonly record struct BoneXf(Vector3 Position, Quaternion Rotation, Vector3 Scale);

/// <summary>
/// Brio 姿势 JSON 里的骨骼读写（向量、四元数写成 "x, y, z" 字符串，模型空间，见后端 retarget/brio_pose.py），
/// 以及脸部骨骼「相对头」的换算：头 j_kao 被身体姿势带着走，脸部骨骼按相对头记，换了身体姿势也能放回原处。
/// </summary>
public static class FacePose
{
    public const string Head = "j_kao";

    /// <summary>表情窗口会写的骨骼：脸部骨骼（j_f_），不含捏脸用的 j_f_noanim_*（游戏动画从不动它）。</summary>
    public static bool IsFaceBone(string name)
        => name.StartsWith("j_f_", StringComparison.Ordinal) && !name.StartsWith("j_f_noanim", StringComparison.Ordinal);

    public static Dictionary<string, BoneXf> Parse(string json)
    {
        var out_ = new Dictionary<string, BoneXf>();
        if (JsonNode.Parse(json.TrimStart('\uFEFF'))?["Bones"] is not JsonObject bones) return out_;
        foreach (var (name, node) in bones)
            if (node is JsonObject b && Vec3(b["Position"]) is { } p && Quat(b["Rotation"]) is { } q)
                out_[name] = new BoneXf(p, q, Vec3(b["Scale"]) ?? Vector3.One);
        return out_;
    }

    /// <summary>只含这些骨骼的 Brio 姿势（格式同后端 bones_to_brio_pose_json）。</summary>
    public static string Build(IEnumerable<KeyValuePair<string, BoneXf>> bones)
    {
        var obj = new JsonObject();
        foreach (var (name, b) in bones)
            obj[name] = new JsonObject { ["Position"] = Fmt(b.Position), ["Rotation"] = Fmt(b.Rotation), ["Scale"] = Fmt(b.Scale) };
        var doc = new JsonObject
        {
            ["FileExtension"] = ".pose",
            ["TypeName"] = "Brio Pose",
            ["FileVersion"] = 3,
            ["ModelDifference"] = new JsonObject { ["Position"] = "0, 0, 0", ["Rotation"] = "0, 0, 0, 1", ["Scale"] = "0, 0, 0" },
            ["ModelAbsoluteValues"] = new JsonObject { ["Position"] = "0, 0, 0", ["Rotation"] = "0, 0, 0, 1", ["Scale"] = "1, 1, 1" },
            ["Bones"] = obj,
            ["MainHand"] = new JsonObject(), ["OffHand"] = new JsonObject(), ["Prop"] = new JsonObject(), ["Ornament"] = new JsonObject(),
            ["Position"] = "0, 0, 0", ["Rotation"] = "0, 0, 0, 1", ["Scale"] = "1, 1, 1",
        };
        return doc.ToJsonString();
    }

    /// <summary>pose（完整的 Brio 姿势 JSON）里把 bones 这些骨骼换成给定的值，其余原样。</summary>
    public static string Replace(string pose, IReadOnlyDictionary<string, BoneXf> bones)
    {
        var root = JsonNode.Parse(pose.TrimStart('\uFEFF')) as JsonObject ?? throw new JsonException("pose is not an object");
        if (root["Bones"] is not JsonObject obj) root["Bones"] = obj = new JsonObject();
        foreach (var (name, b) in bones)
            obj[name] = new JsonObject { ["Position"] = Fmt(b.Position), ["Rotation"] = Fmt(b.Rotation), ["Scale"] = Fmt(b.Scale) };
        return root.ToJsonString();
    }

    /// <summary>模型空间 → 相对头（位置按头的缩放归一）。</summary>
    public static BoneXf ToHead(BoneXf head, BoneXf bone)
    {
        var inv = Quaternion.Conjugate(head.Rotation);
        var s = head.Scale.X is > 1e-6f or < -1e-6f ? head.Scale.X : 1f;
        return bone with { Position = Vector3.Transform(bone.Position - head.Position, inv) / s, Rotation = Quaternion.Normalize(inv * bone.Rotation) };
    }

    /// <summary>相对头 → 模型空间（ToHead 的逆）。</summary>
    public static BoneXf FromHead(BoneXf head, BoneXf rel)
    {
        var s = head.Scale.X is > 1e-6f or < -1e-6f ? head.Scale.X : 1f;
        return rel with { Position = head.Position + Vector3.Transform(rel.Position * s, head.Rotation), Rotation = Quaternion.Normalize(head.Rotation * rel.Rotation) };
    }

    // ---- 写入校准（ExpressionWriter）：Brio 写脸部骨骼时整张脸多出的刚体变换「实际 = R·写入 + C」

    public static BoneXf Unfix((Quaternion R, Vector3 C) fix, BoneXf bone)
    {
        var inv = Quaternion.Conjugate(fix.R);
        return bone with { Position = Vector3.Transform(bone.Position - fix.C, inv), Rotation = Quaternion.Normalize(inv * bone.Rotation) };
    }

    /// <summary>拟合刚体变换「写入 → 实际」：旋转取各骨骼 实际·写入⁻¹ 的平均（同半球相加再归一），平移取平均差。</summary>
    public static (Quaternion R, Vector3 C) Fit(IEnumerable<(BoneXf Written, BoneXf Actual)> pairs)
    {
        var list = pairs.ToList();
        var sum = Vector4.Zero;
        Quaternion? first = null;
        foreach (var (w, a) in list)
        {
            var d = Quaternion.Normalize(a.Rotation * Quaternion.Conjugate(w.Rotation));
            first ??= d;
            if (Quaternion.Dot(d, first.Value) < 0) d = -d;
            sum += new Vector4(d.X, d.Y, d.Z, d.W);
        }
        var r = Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W));
        var c = list.Aggregate(Vector3.Zero, (acc, p) => acc + p.Actual.Position - Vector3.Transform(p.Written.Position, r)) / list.Count;
        return (r, c);
    }

    public static (float Position, float Angle) Residual(IEnumerable<(BoneXf Want, BoneXf Actual)> pairs)
    {
        float dp = 0, da = 0;
        foreach (var (w, a) in pairs)
        {
            dp = MathF.Max(dp, Vector3.Distance(w.Position, a.Position));
            da = MathF.Max(da, Angle(Quaternion.Normalize(a.Rotation * Quaternion.Conjugate(w.Rotation))));
        }
        return (dp, da);
    }

    public static float Angle(Quaternion q) => 2 * MathF.Acos(Math.Clamp(MathF.Abs(q.W), 0f, 1f));

    private static Vector3? Vec3(JsonNode? node)
    {
        var v = Floats(node);
        return v is { Length: 3 } ? new Vector3(v[0], v[1], v[2]) : null;
    }

    private static Quaternion? Quat(JsonNode? node)
    {
        var v = Floats(node);
        return v is { Length: 4 } ? new Quaternion(v[0], v[1], v[2], v[3]) : null;
    }

    private static float[]? Floats(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;
        var parts = text.Split(',');
        var out_ = new float[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out out_[i])) return null;
        return out_;
    }

    private static string Fmt(Vector3 v) => string.Join(", ", new[] { v.X, v.Y, v.Z }.Select(F));

    private static string Fmt(Quaternion q) => string.Join(", ", new[] { q.X, q.Y, q.Z, q.W }.Select(F));

    private static string F(float x) => x.ToString("G9", CultureInfo.InvariantCulture);
}
