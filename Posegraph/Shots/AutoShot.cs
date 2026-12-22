using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Posegraph.Lighting;

namespace Posegraph.Shots;

/// <summary>自动构图挑出来的一个机位：景别、从人指向镜头的方向、机位、焦距，水平角（离脸正面多少度，0~180）、仰角（度）和总分。</summary>
public sealed record AutoPick(ShotSize Size, Vector3 Direction, ShotPlan Plan, float Focal, float Azimuth, float Elevation, float Score);

/// <summary>
/// 自动构图：只看角色现在的姿势和构图框，自己决定拍多大、从哪个方向拍、用多长的焦距。
/// 做法：绕着人取一圈方向，先按姿势打分（脸看得见吗、手有没有挡脸、手脚有没有和身体叠在一起、有没有肢体直冲镜头），
/// 每个景别留下最好的几个方向，再用 ShotPlanner 算出完整机位，加上「撑不撑得满画框」和构图体检的扣分排序。
/// 排在后面的刻意和前面的不一样（换景别或换方向），「换一个」才有得挑。
/// </summary>
public static class AutoShot
{
    private const int AzimuthStep = 15;
    private static readonly float[] Elevations = [-20, -10, 0, 8, 18, 30, 45, 60, 75];
    private const int DirectionsPerSize = 9;    // 每个景别算这么多个方向的完整机位
    private const float MinSeparation = 20f;    // 同一个景别入围的方向至少隔这么多度
    private static readonly ShotSize[] Sizes = [ShotSize.Close, ShotSize.MediumClose, ShotSize.Medium, ShotSize.Cowboy, ShotSize.Full];

    /// <summary>
    /// 排好序的候选机位（最多 count 个，第一个最好）。lens：焦距 → 构图框上下、左右半边的视角正切；maxFocal：能用的最长焦距。
    /// reach：从人往镜头走，最远能到多远（占镜头距离的比例，1 = 没有墙挡着），给一批位置返回一批结果；null 不检查。
    /// 被墙挡住的好机位改用广一点的镜头、站近一点拍同样的画面（扣一点分）；怎么都放不下时返回空列表。
    /// </summary>
    public static async Task<List<AutoPick>> RankAsync(PersonShape shape, float maxFocal, Func<float, (float TanV, float TanH)> lens, int count,
                                                       Func<IReadOnlyList<Vector3>, Task<float[]>>? reach = null)
    {
        var all = Candidates(shape, maxFocal, lens);
        if (reach is null || all.Count == 0) return Diverse(all, count);
        var free = await reach(all.Select(p => p.Plan.Position).ToList());
        var usable = all.Where((_, i) => free[i] >= 1).ToList();
        var pose = new Pose(shape);
        var front = Front(shape);
        var closer = new List<AutoPick>();
        foreach (var (pick, far) in all.Zip(free).Where(p => p.Second < 1).Take(MaxCloser))
        {
            var focal = pick.Focal * far * 0.95f;
            if (focal < WidestFocal) continue;
            var (tanV, tanH) = lens(focal);
            var request = new ShotRequest(pick.Size, ShotAngle.Front, 1, ShotHeight.Eye, 0, true) { Toward = pick.Direction };
            if (ShotPlanner.Plan(shape.Subject, shape.Rotation, shape.Bones, request, tanV, tanH) is not { } plan) continue;
            var near = Rate(pose, front, pick.Size, pick.Direction, plan, focal, lens);
            closer.Add(near with { Score = near.Score - 0.05f });
        }
        if (closer.Count > 0)
        {
            free = await reach(closer.Select(p => p.Plan.Position).ToList());
            usable.AddRange(closer.Where((_, i) => free[i] >= 1));
        }
        return Diverse(usable.OrderByDescending(p => p.Score).ToList(), count);
    }

    private const int MaxCloser = 14;           // 被墙挡住的机位最多拿这么多个去试「站近、镜头广一点」
    private const float WidestFocal = 22f;      // 再广人就变形了

    private static Vector3 Front(PersonShape shape)
        => ShotPlanner.Direction(shape.Subject, shape.Rotation, new ShotRequest(ShotSize.Full, ShotAngle.Front, 1, ShotHeight.Eye, 0, true));

    private static AutoPick Rate(Pose pose, Vector3 front, ShotSize size, Vector3 dir, ShotPlan plan, float focal, Func<float, (float TanV, float TanH)> lens)
    {
        var (tanV, tanH) = lens(focal);
        // 按镜头真正的位置重新看脸和肢体（近处透视和远处不一样）
        var score = pose.Direction(Vector3.Normalize(plan.Position - pose.Center(size))) * 0.6f
                    + pose.Size(size) * 0.25f
                    + pose.Frame(size, plan, tanV, tanH) * 0.15f
                    - pose.Faults(size, plan, tanV, tanH);
        var flat = Vector3.Normalize(dir with { Y = 0 } + front * 1e-5f);
        return new AutoPick(size, dir, plan, focal, Degrees(flat, front), MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)) * 180f / MathF.PI, MathF.Round(score, 3));
    }

    /// <summary>所有入围机位（没排除雷同的）。</summary>
    public static List<AutoPick> Candidates(PersonShape shape, float maxFocal, Func<float, (float TanV, float TanH)> lens)
    {
        var pose = new Pose(shape);
        var directions = new List<(Vector3 Dir, float Turn, float Score)>();
        var front = Front(shape);
        foreach (var elevation in Elevations)
            for (var azimuth = 0; azimuth < 360; azimuth += AzimuthStep)
            {
                var dir = Spherical(front, azimuth, elevation);
                directions.Add((dir, azimuth, pose.Direction(dir)));
            }
        // 左右对称的姿势两边同分：分数取整再比，同分按相对角色的角度排，角色换个朝向结果也不变
        directions = directions.OrderByDescending(d => MathF.Round(d.Score, 3)).ThenBy(d => d.Turn).ToList();

        var jobs = new List<(ShotSize Size, Vector3 Dir, float Turn)>();
        foreach (var size in Sizes)
        {
            var taken = new List<Vector3>();
            foreach (var (dir, turn, _) in directions)
            {
                if (taken.Count >= DirectionsPerSize) break;
                if (taken.Any(t => Degrees(t, dir) < MinSeparation)) continue;
                taken.Add(dir);
                jobs.Add((size, dir, turn));
            }
        }

        var picks = new ConcurrentBag<(AutoPick Pick, float Turn)>();
        // 留一半核心给游戏
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, job =>
        {
            var request = new ShotRequest(job.Size, ShotAngle.Front, 1, ShotHeight.Eye, 0, true) { Toward = job.Dir };
            if (ShotPlanner.PlanWithFocal(shape.Subject, shape.Rotation, shape.Bones, request, ShotPlanner.DefaultFocal(job.Size), maxFocal, lens)
                is not { } planned) return;
            picks.Add((Rate(pose, front, job.Size, job.Dir, planned.Plan, planned.Focal, lens), job.Turn));
        });
        // 并行的完成顺序不固定：同分时按景别、方向排，结果每次一样
        return picks.OrderByDescending(p => p.Pick.Score).ThenBy(p => p.Pick.Size).ThenBy(p => p.Pick.Elevation).ThenBy(p => p.Turn).Select(p => p.Pick).ToList();
    }

    /// <summary>依次取：分数减去和已选机位的雷同程度，最高的先取。</summary>
    public static List<AutoPick> Diverse(List<AutoPick> all, int count)
    {
        var rest = new List<AutoPick>(all);
        var result = new List<AutoPick>();
        while (result.Count < count && rest.Count > 0)
        {
            var best = rest.MaxBy(p => p.Score - result.Select(r => Similar(p, r)).DefaultIfEmpty(0).Max())!;
            rest.Remove(best);
            // 比最好的差太多的不给，宁可少几个
            if (result.Count > 0 && best.Score < result[0].Score - 0.3f) continue;
            result.Add(best);
        }
        return result;
    }

    private static float Similar(AutoPick a, AutoPick b)
    {
        var angle = MathF.Max(0, 1 - Degrees(a.Direction, b.Direction) / 45f);
        var size = MathF.Max(0, 1 - MathF.Abs((int)a.Size - (int)b.Size) / 2f);
        // 换景别最能看出不一样，左右镜像其次
        return 0.3f * angle * size + 0.16f * size + 0.06f * angle;
    }

    private static Vector3 Spherical(Vector3 front, float azimuth, float elevation)
    {
        var (a, e) = (azimuth * MathF.PI / 180f, elevation * MathF.PI / 180f);
        var flat = Vector3.Transform(front, Quaternion.CreateFromAxisAngle(Vector3.UnitY, a));
        return Vector3.Normalize(flat * MathF.Cos(e) + Vector3.UnitY * MathF.Sin(e));
    }

    private static float Degrees(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f)) * 180f / MathF.PI;

    /// <summary>折线插值：points 按 x 递增。</summary>
    private static float Curve(float x, params (float X, float Y)[] points)
    {
        if (x <= points[0].X) return points[0].Y;
        for (var i = 1; i < points.Length; i++)
            if (x <= points[i].X)
                return points[i - 1].Y + (points[i].Y - points[i - 1].Y) * (x - points[i - 1].X) / (points[i].X - points[i - 1].X);
        return points[^1].Y;
    }

    /// <summary>角色现在的姿势，和按它打分的规则（各项 0~1，1 最好）。</summary>
    private sealed class Pose
    {
        private readonly PersonShape _shape;
        private readonly Subject _s;
        private readonly Vector3 _face, _pelvis, _chest;
        private readonly Vector3? _handL, _handR;
        private readonly List<(Vector3 A, Vector3 B, float Weight)> _limbs = [];
        private readonly float _upright;   // 躯干竖着的程度：站、坐 1，躺 0
        private readonly float _arms, _legs;   // 手臂 / 腿的动作有多大：垂手站立约 0

        public Pose(PersonShape shape)
        {
            _shape = shape;
            _s = shape.Subject;
            _face = _s.Face;
            _pelvis = Bone("j_kosi") ?? _s.Pelvis ?? _face - Vector3.UnitY * 0.6f * _s.Scale;
            _chest = Bone("j_sebo_c") ?? Vector3.Lerp(_pelvis, _face, 0.7f);
            var spine = _chest - _pelvis;
            _upright = spine.LengthSquared() < 1e-6f ? 1 : MathF.Abs(Vector3.Normalize(spine).Y);
            foreach (var side in new[] { "l", "r" })
            {
                Vector3? shoulder = Bone("j_ude_a_" + side), elbow = Bone("j_ude_b_" + side), wrist = Bone("j_te_" + side);
                Vector3? hip = Bone("j_asi_a_" + side), knee = Bone("j_asi_c_" + side), ankle = Bone("j_asi_d_" + side);
                if (shoulder is { } a && elbow is { } b) _limbs.Add((a, b, 1));
                if (elbow is { } c && wrist is { } d)
                {
                    var tip = d + (d - c) * 0.5f;
                    if (side == "l") _handL = tip;
                    else _handR = tip;
                    _limbs.Add((c, d, 1));
                }
                if (hip is { } e && knee is { } f) _limbs.Add((e, f, 0.7f));
                if (knee is { } g && ankle is { } h) _limbs.Add((g, h, 0.7f));
                // 手臂：手离开「垂在身边」的位置多远（按臂长）
                if (shoulder is { } s && wrist is { } w)
                {
                    var length = MathF.Max(0.1f, Vector3.Distance(s, elbow ?? w) + Vector3.Distance(elbow ?? w, w));
                    var rest = s - Vector3.UnitY * length * 0.95f;
                    _arms = MathF.Max(_arms, Curve(Vector3.Distance(w, rest) / length, (0.25f, 0), (1.1f, 1)));
                }
                // 腿：大腿、小腿离竖直多远
                foreach (var (from, to) in new[] { (hip, knee), (knee, ankle) })
                    if (from is { } p && to is { } q && Vector3.Distance(p, q) > 1e-3f)
                        _legs = MathF.Max(_legs, Curve(Degrees(Vector3.Normalize(q - p), -Vector3.UnitY), (12, 0), (60, 1)));
            }
        }

        private Vector3? Bone(string name) => _shape.Bones.TryGetValue(name, out var p) ? p : null;

        /// <summary>这个景别以哪儿为中心看方向：拍脸的看脸，带身体的看躯干。</summary>
        public Vector3 Center(ShotSize size) => size is ShotSize.Close or ShotSize.MediumClose or ShotSize.Medium ? _face : Vector3.Lerp(_face, _pelvis, 0.6f);

        /// <summary>从 dir（人 → 镜头）看过去这个姿势好不好看。</summary>
        public float Direction(Vector3 dir)
        {
            // 脸：略侧最好，正脸稍次，侧脸还行，看不到脸就很低
            var off = Degrees(dir, _s.Forward);
            var face = Curve(off, (0, 0.86f), (12, 0.97f), (25, 1), (42, 0.97f), (60, 0.72f), (80, 0.42f), (95, 0.25f), (115, 0.04f), (180, 0));
            // 高低：站着接近平视最自然；躯干放平（躺、趴）时从上面看才看得清姿势
            var elevation = MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)) * 180f / MathF.PI;
            // 仰躺时接近正上方，侧躺（脸朝旁边）时斜上方就够，太高反而看不到脸
            var best = 4f + (22f + 24f * MathF.Max(0, _s.Forward.Y)) * (1 - Curve(_upright, (0.25f, 0), (0.75f, 1)));
            var height = Curve(MathF.Abs(elevation - best), (8, 1), (18, 0.85f), (30, 0.5f), (50, 0.15f), (70, 0));

            // 肢体直冲镜头：缩成一团看不出动作，手脚还会被透视放大
            float shorten = 0, weight = 0;
            foreach (var (a, b, w) in _limbs)
            {
                var d = b - a;
                if (d.LengthSquared() < 1e-6f) continue;
                shorten += w * Curve(MathF.Abs(Vector3.Dot(Vector3.Normalize(d), dir)), (0.55f, 0), (0.95f, 1));
                weight += w;
            }
            var limbs = weight > 0 ? 1 - MathF.Min(1, 2.2f * shorten / weight) : 1;

            // 手和躯干叠不叠：手离开躯干轮廓，动作才读得出来
            float clear = 0;
            var hands = 0;
            foreach (var hand in new[] { _handL, _handR })
                if (hand is { } h)
                {
                    clear += Curve(Flat(h, _pelvis, _chest, dir) / _s.Scale, (0.08f, 0), (0.22f, 1));
                    hands++;
                }
            var silhouette = hands > 0 ? clear / hands : 0.6f;

            // 手、前臂、膝盖挡在脸前面
            var cover = 0f;
            foreach (var (a, b, _) in _limbs)
                for (var i = 0; i <= 4; i++) cover = MathF.Max(cover, Covers(Vector3.Lerp(a, b, i / 4f), dir));
            foreach (var hand in new[] { _handL, _handR })
                if (hand is { } h) cover = MathF.Max(cover, Covers(h, dir));

            return 0.46f * face + 0.2f * height + 0.16f * limbs + 0.18f * silhouette - 0.45f * cover;
        }

        /// <summary>p 从 dir 看过去挡住脸多少（0~1）。</summary>
        private float Covers(Vector3 p, Vector3 dir)
        {
            var v = p - _face;
            var ahead = Vector3.Dot(v, dir);
            if (ahead < 0.03f * _s.HeadScale) return 0;
            return Curve((v - dir * ahead).Length() / _s.HeadScale, (0.07f, 1), (0.14f, 0));
        }

        /// <summary>沿 dir 看过去，p 离线段 ab 多远（米）。</summary>
        private static float Flat(Vector3 p, Vector3 a, Vector3 b, Vector3 dir)
        {
            Vector3 Drop(Vector3 v) => v - dir * Vector3.Dot(v, dir);
            var (ap, ab) = (Drop(p - a), Drop(b - a));
            var t = ab.LengthSquared() < 1e-8f ? 0 : Math.Clamp(Vector3.Dot(ap, ab) / ab.LengthSquared(), 0f, 1f);
            return (ap - ab * t).Length();
        }

        /// <summary>这个姿势适合拍多大：腿上有动作就拍全，只有手上有动作拍到腰或大腿，静静站着拍近一点。</summary>
        public float Size(ShotSize size) => Math.Clamp(size switch
        {
            ShotSize.Close => 0.62f - 0.25f * _arms - 0.35f * _legs,
            ShotSize.MediumClose => 0.9f - 0.3f * _arms - 0.45f * _legs,
            ShotSize.Medium => 0.88f + 0.12f * _arms - 0.45f * _legs,
            ShotSize.Cowboy => 0.84f + 0.12f * _arms - 0.2f * _legs,
            _ => 0.55f + 0.1f * _arms + 0.4f * _legs,
        }, 0f, 1f);

        /// <summary>人在画框里撑得满不满（按身体的外框占画框的面积；只算框内）。横画框拍站着的全身两边会空一大片，分就低。</summary>
        public float Frame(ShotSize size, ShotPlan plan, float tanV, float tanH)
        {
            float x0 = 1, x1 = -1, y0 = 1, y1 = -1;
            foreach (var p in _shape.Bones.Where(b => Body.Contains(b.Key)).Select(b => b.Value).Append(_face + _s.Up * 0.13f * _s.HeadScale))
                if (Project(plan, p, tanV, tanH) is { } q)
                {
                    q = Vector2.Clamp(q, -Vector2.One, Vector2.One);
                    (x0, x1, y0, y1) = (MathF.Min(x0, q.X), MathF.Max(x1, q.X), MathF.Min(y0, q.Y), MathF.Max(y1, q.Y));
                }
            if (x1 <= x0 || y1 <= y0) return 0;
            return Curve((x1 - x0) * (y1 - y0) / 4, (0.08f, 0), (0.42f, 1));
        }

        /// <summary>构图毛病的扣分。</summary>
        public float Faults(ShotSize size, ShotPlan plan, float tanV, float tanH)
        {
            var camera = new CameraPose(plan.Position, plan.Forward, plan.Up, 2 * MathF.Atan(tanV), tanH / tanV);
            var sum = 0f;
            foreach (var issue in ShotCheck.Inspect(_s, _shape.Bones, camera, tanV, tanH))
                sum += issue.Kind switch
                {
                    ShotIssueKind.JointCut => 0.12f,
                    ShotIssueKind.FacingOut => 0.1f,
                    ShotIssueKind.HeadroomTight => 0.1f,
                    ShotIssueKind.FaceTooClose => 0.08f,
                    ShotIssueKind.HeadroomLarge => 0.05f,
                    _ => 0f,
                };
            // 脸出框、头在画面里倒着：不能用
            if (Project(plan, _face, tanV, tanH) is not { } face || MathF.Abs(face.X) > 0.95f || MathF.Abs(face.Y) > 0.95f) sum += 0.6f;
            var tilt = Vector3.Dot(_s.Up, plan.Up);
            sum += Curve(tilt, (-0.5f, 0.35f), (0.1f, 0.08f), (0.4f, 0));
            // 手上有动作、景别又带手臂时，手被切在框外可惜
            if (size is ShotSize.Medium or ShotSize.Cowboy)
                foreach (var hand in new[] { _handL, _handR })
                    if (hand is { } h && (Project(plan, h, tanV, tanH) is not { } q || MathF.Abs(q.X) > 1 || MathF.Abs(q.Y) > 1)) sum += 0.07f * _arms;
            return sum;
        }

        private static Vector2? Project(ShotPlan plan, Vector3 p, float tanV, float tanH)
        {
            var v = p - plan.Position;
            var z = Vector3.Dot(v, plan.Forward);
            if (z <= 0.05f) return null;
            return new Vector2(Vector3.Dot(v, Vector3.Cross(plan.Forward, plan.Up)) / (z * tanH), Vector3.Dot(v, plan.Up) / (z * tanV));
        }

        private static readonly HashSet<string> Body =
        [
            "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ude_a_l", "j_ude_a_r", "j_ude_b_l", "j_ude_b_r", "j_te_l", "j_te_r",
            "j_asi_a_l", "j_asi_a_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r",
        ];
    }
}
