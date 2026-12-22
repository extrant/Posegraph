using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Posegraph.Lighting;

namespace Posegraph.Shots;

/// <summary>构图问题：切在关节上、头顶留白太多 / 太挤、脸朝画外、离脸太近（透视变形）、画面微微歪（像没端平）。</summary>
public enum ShotIssueKind
{
    JointCut,
    HeadroomLarge,
    HeadroomTight,
    FacingOut,
    FaceTooClose,
    SlightTilt,
}

/// <summary>
/// 一条构图问题。Joint：JointCut 时是 "wrist" / "elbow" / "knee" / "ankle" / "neck"，其余为空串。
/// Value：HeadroomLarge / HeadroomTight = 头顶留白占画框高度的比例（头顶出框为负）；FaceTooClose = 距离（米）；
/// SlightTilt = 歪的角度（度，带符号，和 ShotRequest.Dutch 同号）；其余 0。
/// Screen：问题所在的画面位置，画框内归一化坐标（x、y ∈ [0,1]，左上为原点）；没有具体位置的给 (0.5, 0.5)。
/// </summary>
public readonly record struct ShotIssue(ShotIssueKind Kind, string Joint, float Value, Vector2 Screen);

/// <summary>
/// 构图体检：给定角色骨骼、当前镜头和构图框，找出常见的构图毛病，供界面提示。纯计算，不动镜头。
/// 自动镜头（ShotPlanner）也用这里的切关节规则，摆出来的机位不会自己踩到这一条。
/// </summary>
public static class ShotCheck
{
    // 惯例：画框边落在关节上（腕、肘、膝、踝、颈）像被截肢，切线应放在两个关节中间。离边不到短边的 3.5% 算「落在关节上」（经验值）。
    public const float CutBand = 0.035f;
    // 惯例：头顶留白一般在画框高度的 2%~22% 之间；再多显得人往下掉，再少显得顶着边。
    public const float HeadroomMax = 0.22f;
    public const float HeadroomMin = 0.02f;
    // 头顶出框不到画框高度 8% 像是不小心切掉一点头皮；出得更多是有意的紧凑构图，不报。
    public const float HeadOutMax = 0.08f;
    // 人在画面里不到画框高度 45% 时算远景，头顶留白规则不适用：人小的时候上面空多少是环境的事（经验值；
    // 仰拍的远景人约占 40%，按更小的界线会把远景也当成留白太多）。
    public const float DistantSpan = 0.45f;
    // 头（头顶到下巴）比画框短边的 1.1 倍还大就是大特写：头顶本来就该出框，离脸也本来就近。
    public const float ExtremeCloseSpan = 1.1f;
    // 惯例（视线前留空）：脸转过去够多（水平分量 > 0.35，约 20°）且人已经偏向它看的那一边（偏离中心超过半宽的 30%）时，视线顶着画框边。
    public const float FacingLook = 0.35f;
    public const float FacingOffset = 0.3f;    // 3/4 侧时脸本来就比身体靠前一点（居中的人脸会偏 0.15 左右），偏到这么多才算「人放在了朝向那一侧」
    // 背对镜头（脸朝向和镜头视线同向超过 60°）时看不到脸，不谈视线方向。
    public const float BackFacing = 0.5f;
    // 研究：自拍距离的面部研究（JAMA Facial Plastic Surgery 2018）里 30 cm 时鼻子显大约 30%，1.5 m 时基本看不出；
    // 脸占画框高度 15% 以上（脸是主体）又离得不到 0.9 m（按体型）时，透视变形看得出来。
    public const float FaceSizeMin = 0.15f;
    public const float FaceTooCloseDistance = 0.9f;
    // 惯例：歪 1°~4° 像没端平；更小看不出，更大像有意的荷兰角。
    public const float TiltMin = 1f;
    public const float TiltMax = 4f;

    private const float HeadTop = 0.13f, Chin = 0.15f;   // 相对脸（双眼中点）的距离，体型 1 时（米），和 ShotPlanner 一致
    private const float NearDepth = 0.05f;   // 离镜头不到这么远（或在镜头后面）的点不参与

    /// <summary>
    /// 体检。camera：当前镜头（Position / Forward / Up 含滚转；FovY、Aspect 不用）；
    /// frameTanV / frameTanH：构图框上下、左右半边的视角正切（和 ShotPlanner.Plan 的 tanV / tanH 同一含义，构图框居中）。
    /// 脸在镜头后面（或参数不合理）时返回空列表。
    /// </summary>
    public static List<ShotIssue> Inspect(Subject subject, IReadOnlyDictionary<string, Vector3> bones, CameraPose camera, float frameTanV, float frameTanH)
    {
        var issues = new List<ShotIssue>();
        if (View.Create(camera.Position, camera.Forward, camera.Up, frameTanV, frameTanH) is not { } view) return issues;
        if (!(subject.Scale > 0) || !view.Project(subject.Face, out var face)) return issues;
        var s = subject.HeadScale;
        var up = subject.Up.LengthSquared() > 1e-8f ? Vector3.Normalize(subject.Up) : Vector3.UnitY;

        // 切在关节上：同一种关节左右都中只报离边更近的那个
        foreach (var group in FindCuts(bones, view).GroupBy(c => c.Joint))
        {
            var cut = group.MinBy(c => MathF.Abs(c.Edge));
            issues.Add(new ShotIssue(ShotIssueKind.JointCut, cut.Joint, 0, cut.Screen));
        }

        // 大特写（头比画框还大，按短边量——竖画框的大特写是左右先撑满的）：头顶出框、离脸近都是这个景别本来的样子
        var extremeClose = view.Project(subject.Face + up * HeadTop * s, out var headTop) && view.Project(subject.Face - up * Chin * s, out var headBottom)
                           && Vector2.Distance(headTop, headBottom) / view.Short >= ExtremeCloseSpan;

        // 头顶留白：只在眼睛在框内、人不太小时看。留白太多从「人的最高点」量（举过头顶的手也算人，手上面空着不算多），
        // 太挤只看头顶（手出框是另一回事，切关节那条会管）
        var topPoint = subject.Face + up * HeadTop * s;
        if (view.Inside(face) && view.Project(topPoint, out var top))
        {
            float low = float.MaxValue, high = float.MinValue;
            var highest = top;
            foreach (var p in BodyPoints(bones).Append(topPoint))
                if (view.Project(p, out var t))
                {
                    if (t.Y > highest.Y) highest = t;
                    var y = Math.Clamp(t.Y, -view.TanV, view.TanV);
                    (low, high) = (MathF.Min(low, y), MathF.Max(high, y));
                }
            var span = high > low ? (high - low) / (2 * view.TanV) : 0;
            if (span >= DistantSpan)
            {
                var headroom = (view.TanV - top.Y) / (2 * view.TanV);
                var clearance = (view.TanV - highest.Y) / (2 * view.TanV);
                if (top.Y <= view.TanV)
                {
                    if (clearance > HeadroomMax) issues.Add(new ShotIssue(ShotIssueKind.HeadroomLarge, "", clearance, view.Screen(highest)));
                    else if (headroom < HeadroomMin) issues.Add(new ShotIssue(ShotIssueKind.HeadroomTight, "", headroom, view.Screen(top)));
                }
                else if (!extremeClose && headroom >= -HeadOutMax)
                    issues.Add(new ShotIssue(ShotIssueKind.HeadroomTight, "", headroom, view.Screen(top)));
            }
        }

        // 脸朝画外：脸转向一侧、人又偏在那一侧，视线前面没有空间
        var flatRight = Vector3.Cross(view.Forward, Vector3.UnitY);
        if (flatRight.LengthSquared() > 1e-6f && Vector3.Dot(subject.Forward, view.Forward) <= BackFacing)
        {
            var look = Vector3.Dot(subject.Forward, Vector3.Normalize(flatRight));
            var offset = face.X / view.TanH;
            if (MathF.Abs(look) > FacingLook && MathF.Abs(offset) > FacingOffset && MathF.Sign(offset) == MathF.Sign(look))
                issues.Add(new ShotIssue(ShotIssueKind.FacingOut, "", 0, view.Screen(face)));
        }

        // 离脸太近：脸在画面里够大、镜头又离得近（大特写除外）
        if (view.Project(subject.Face + up * HeadTop * s, out var crown) && view.Project(subject.Face - up * Chin * s, out var chin))
        {
            var faceSize = Vector2.Distance(crown, chin) / (2 * view.TanV);
            var distance = Vector3.Distance(view.Position, subject.Face);
            if (!extremeClose && faceSize >= FaceSizeMin && distance < FaceTooCloseDistance * s)
                issues.Add(new ShotIssue(ShotIssueKind.FaceTooClose, "", distance, view.Screen(face)));
        }

        // 微微歪：像没端平
        if (Roll(view.Forward, view.Up) is { } roll && MathF.Abs(roll) >= TiltMin && MathF.Abs(roll) <= TiltMax)
            issues.Add(new ShotIssue(ShotIssueKind.SlightTilt, "", roll, new Vector2(0.5f, 0.5f)));
        return issues;
    }

    /// <summary>
    /// 镜头的滚转角（度，带符号）：上方向相对不歪时（视线不变、上方向在竖直面里）的偏角，和 ShotRequest.Dutch 同号。
    /// 几乎垂直往上 / 往下看时没有「不歪」可言，返回 null。
    /// </summary>
    public static float? Roll(Vector3 forward, Vector3 up)
    {
        if (forward.LengthSquared() < 1e-8f) return null;
        var f = Vector3.Normalize(forward);
        var flatRight = Vector3.Cross(f, Vector3.UnitY);
        if (flatRight.LengthSquared() < 1e-6f) return null;
        flatRight = Vector3.Normalize(flatRight);
        var flatUp = Vector3.Cross(flatRight, f);
        return MathF.Atan2(-Vector3.Dot(up, flatRight), Vector3.Dot(up, flatUp)) * 180f / MathF.PI;
    }

    /// <summary>一处切在关节上：关节种类、骨骼名、离那条边的距离（短边的比例，框内为正）、画面位置，以及要不切它得补拍进去的点。</summary>
    internal readonly record struct Cut(string Joint, string Bone, float Edge, Vector2 Screen, Vector3[] Fix);

    /// <summary>ShotPlanner 用：按同一规则找切在关节上的地方（镜头视线、上方向含滚转，构图框居中）。</summary>
    internal static List<Cut> FindCuts(IReadOnlyDictionary<string, Vector3> bones, Vector3 position, Vector3 forward, Vector3 up, float tanV, float tanH)
        => View.Create(position, forward, up, tanV, tanH) is { } view ? FindCuts(bones, view) : [];

    /// <summary>
    /// 关节离画框某条边不到短边的 CutBand，并且这截肢体确实穿过这条边：关节在框内贴边而远端（子骨骼）在这条边外，
    /// 或关节在框外贴边而近端（父骨骼）在框内。只是贴边但整截肢体都在框内（或都在框外）不算切。
    /// </summary>
    private static List<Cut> FindCuts(IReadOnlyDictionary<string, Vector3> bones, View view)
    {
        var cuts = new List<Cut>();
        Vector3? Bone(string name) => bones.TryGetValue(name, out var p) ? p : null;
        foreach (var (joint, name, parentName, childName) in Joints)
        {
            if (Bone(name) is not { } j) continue;
            var parent = parentName is null ? null : Bone(parentName);
            // 手腕没有子骨骼：用 腕 + (腕 − 肘)·0.5 当手尖
            var child = childName is not null ? Bone(childName) : parent is { } elbow ? j + (j - elbow) * 0.5f : null;
            if (!view.Project(j, out var pj)) continue;
            var inside = view.Inside(pj);
            Vector2? pc = child is { } c && view.Project(c, out var tc) ? tc : null;
            Vector2? pp = parent is { } q && view.Project(q, out var tp) ? tp : null;
            var parentInside = pp is { } ppv && view.Inside(ppv);
            var best = float.NaN;
            for (var edge = 0; edge < 4; edge++)
            {
                var d = view.EdgeDistance(pj, edge);
                if (MathF.Abs(d) >= CutBand || !view.AlongEdge(pj, edge)) continue;
                var crosses = inside ? pc is { } cv && view.EdgeDistance(cv, edge) < 0 : d < 0 && parentInside;
                if (crosses && (float.IsNaN(best) || MathF.Abs(d) < MathF.Abs(best))) best = d;
            }
            if (float.IsNaN(best)) continue;
            // 补的点：肘、膝补到下一截的中段（切在前臂 / 小腿中间可以接受），腕补到手尖，踝补到脚尖，颈补到头
            var reach = child is not { } ch ? j : joint is "elbow" or "knee" ? Vector3.Lerp(j, ch, 0.5f) : ch;
            cuts.Add(new Cut(joint, name, best, view.Screen(pj), [j, reach]));
        }
        return cuts;
    }

    private static readonly (string Joint, string Bone, string? Parent, string? Child)[] Joints =
    [
        ("neck", "j_kubi", "j_sebo_c", "j_kao"),
        ("elbow", "j_ude_b_l", "j_ude_a_l", "j_te_l"), ("elbow", "j_ude_b_r", "j_ude_a_r", "j_te_r"),
        ("wrist", "j_te_l", "j_ude_b_l", null), ("wrist", "j_te_r", "j_ude_b_r", null),
        ("knee", "j_asi_c_l", "j_asi_a_l", "j_asi_d_l"), ("knee", "j_asi_c_r", "j_asi_a_r", "j_asi_d_r"),
        ("ankle", "j_asi_d_l", "j_asi_c_l", "j_asi_e_l"), ("ankle", "j_asi_d_r", "j_asi_c_r", "j_asi_e_r"),
    ];

    /// <summary>算人在画面里高度用的身体骨骼。</summary>
    /// <summary>身体的点：Body 里有的骨骼，加上两只手尖（腕 + (腕 − 肘)·0.5，和切关节、ShotPlanner 的手一致）。</summary>
    private static IEnumerable<Vector3> BodyPoints(IReadOnlyDictionary<string, Vector3> bones)
    {
        foreach (var name in Body)
            if (bones.TryGetValue(name, out var p)) yield return p;
        foreach (var side in new[] { "l", "r" })
            if (bones.TryGetValue("j_te_" + side, out var wrist) && bones.TryGetValue("j_ude_b_" + side, out var elbow))
                yield return wrist + (wrist - elbow) * 0.5f;
    }

    private static readonly string[] Body =
    [
        "j_kao", "j_kubi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kosi", "j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r", "j_ude_b_l", "j_ude_b_r",
        "j_te_l", "j_te_r", "j_asi_a_l", "j_asi_a_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r",
    ];

    /// <summary>镜头加构图框：投影到视角正切坐标（右、上为正；框是 |x| ≤ TanH、|y| ≤ TanV）。</summary>
    private readonly record struct View(Vector3 Position, Vector3 Forward, Vector3 Up, Vector3 Right, float TanV, float TanH)
    {
        public static View? Create(Vector3 position, Vector3 forward, Vector3 up, float tanV, float tanH)
        {
            if (!(tanV > 1e-4f) || !(tanH > 1e-4f) || !float.IsFinite(tanV) || !float.IsFinite(tanH)) return null;
            if (forward.LengthSquared() < 1e-8f) return null;
            var f = Vector3.Normalize(forward);
            var r = Vector3.Cross(f, up);
            if (r.LengthSquared() < 1e-8f) return null;
            r = Vector3.Normalize(r);
            return new View(position, f, Vector3.Cross(r, f), r, tanV, tanH);
        }

        public float Short => MathF.Min(TanV, TanH) * 2;

        public bool Project(Vector3 p, out Vector2 t)
        {
            var v = p - Position;
            var z = Vector3.Dot(v, Forward);
            t = z > NearDepth ? new Vector2(Vector3.Dot(v, Right) / z, Vector3.Dot(v, Up) / z) : default;
            return z > NearDepth;
        }

        public bool Inside(Vector2 t) => MathF.Abs(t.X) <= TanH && MathF.Abs(t.Y) <= TanV;

        /// <summary>到第 edge 条边（0 上、1 下、2 左、3 右）的距离，按短边的比例，框内为正。</summary>
        public float EdgeDistance(Vector2 t, int edge) => edge switch
        {
            0 => TanV - t.Y,
            1 => t.Y + TanV,
            2 => t.X + TanH,
            _ => TanH - t.X,
        } / Short;

        /// <summary>点在这条边的范围里（沿边的方向没超出框，留 CutBand 的余量）：离角很远的框外点不算贴着这条边。</summary>
        public bool AlongEdge(Vector2 t, int edge)
        {
            var band = CutBand * Short;
            return edge < 2 ? MathF.Abs(t.X) <= TanH + band : MathF.Abs(t.Y) <= TanV + band;
        }

        /// <summary>画框内归一化坐标（左上为原点，夹到 [0,1]）。</summary>
        public Vector2 Screen(Vector2 t)
            => new(Math.Clamp((t.X / TanH + 1) / 2, 0f, 1f), Math.Clamp((1 - t.Y / TanV) / 2, 0f, 1f));
    }
}
