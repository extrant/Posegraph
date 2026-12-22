using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Posegraph.Lighting;

namespace Posegraph.Shots;

/// <summary>景别：大特写（眼睛到嘴）、特写（头）、近景（胸以上）、半身（腰以上）、七分身（大腿中段以上）、全身、远景（全身，人占画面小一些）。</summary>
public enum ShotSize
{
    ExtremeClose,
    Close,
    MediumClose,
    Medium,
    Cowboy,
    Full,
    Wide,
}

/// <summary>水平角度（相对脸的朝向）：正面 0°、微侧 18°、3/4 侧 40°、侧面 90°、背影 180°。</summary>
public enum ShotAngle
{
    Front,
    Slight,
    ThreeQuarter,
    Side,
    Back,
}

/// <summary>机位高低（镜头相对参考点的仰角）：顶拍 50° 左右（跟着脸抬多高变，见 TopElevation）、俯拍 30°、微俯 12°、平视 0°、微仰 -10°、仰拍 -25°。</summary>
public enum ShotHeight
{
    Top,
    High,
    SlightHigh,
    Eye,
    SlightLow,
    Low,
}

/// <summary>
/// 一次摆镜头的要求。Side：镜头在角色的哪一边（1 / -1，见 ShotPlanner.SideOf）；Dutch：荷兰角（度，画面歪的角度）；
/// LeadRoom：视线前面留空（只管水平：人越侧着越往背对视线的那边放，正侧面到三分线）。竖直方向始终按头顶留白摆。
/// </summary>
public sealed record ShotRequest(ShotSize Size, ShotAngle Angle, int Side, ShotHeight Height, float Dutch, bool LeadRoom)
{
    /// <summary>微调：在预设水平角上再绕（度，正 = 往 Side 那边继续转）。</summary>
    public float Orbit { get; init; }

    /// <summary>微调：在预设仰角上再抬（度）。</summary>
    public float Lift { get; init; }

    /// <summary>微调：算出的距离再乘（夹在 0.5~2）。</summary>
    public float DistanceScale { get; init; } = 1f;

    /// <summary>直接指定从人指向镜头的方向（自动构图用），给了就不看 Angle / Side / Height 和上面两个角度微调。</summary>
    public Vector3? Toward { get; init; }
}

/// <summary>算出的机位：镜头位置、视线、上方向（含荷兰角），镜头离参考点的距离、离脸的距离（米）。</summary>
public readonly record struct ShotPlan(Vector3 Position, Vector3 Forward, Vector3 Up, float Distance, float FaceDistance);

/// <summary>机位加上最终拍进去的点和参考点（见 ShotPlanner.Frame、ShotPlanner.Pivot）。</summary>
public sealed record ShotFrame(ShotPlan Plan, List<Vector3> Points, Vector3 Pivot);

/// <summary>
/// 预设机位：按角色的骨骼算镜头放哪、朝哪，让要拍进去的部位刚好落在构图框里。
/// 做法：方向由角度和高低定（从脸朝向转过去）；水平按脸转过去多少把人往一边放，给视线前面留空；
/// 竖直位置不钉死，而是在允许范围里找「最近、画面最满」的那个——上下留白不对称（头顶留得多、切线那边留得少），
/// 所以结果是头顶留白刚好、下面切在两个关节中间。特写到半身竖直以脸为参考，七分身起以身体的中点为参考。
/// 最后按构图体检（ShotCheck）的规则躲开切关节、脸朝画外：先在不怎么变远的范围里挪画框，挪不开再把那截肢体拍进去。
/// </summary>
public static class ShotPlanner
{
    /// <summary>景别的默认等效焦距（焦距选「自动」时用）。拍脸用长焦免得透视把鼻子放大，带身体的景别逐渐变广。</summary>
    public static float DefaultFocal(ShotSize size) => size switch
    {
        ShotSize.ExtremeClose => 105f,
        ShotSize.Close => 85f,
        ShotSize.MediumClose => 85f,
        ShotSize.Medium => 50f,
        ShotSize.Cowboy => 50f,
        ShotSize.Full => 35f,
        _ => 28f,
    };

    /// <summary>体型 1 时拍脸的建议最近距离（米）：再近透视就会让鼻子显大、脸显宽（界面提示用）。</summary>
    public const float MinFaceDistance = 1.2f;

    /// <summary>是不是以脸为主的景别（大特写、特写、近景）：这些景别离脸近，界面要留意距离。</summary>
    public static bool FaceShot(ShotSize size) => size is ShotSize.ExtremeClose or ShotSize.Close or ShotSize.MediumClose;

    private const float MinDistance = 0.3f, MaxDistance = 80f;
    private const float WideFactor = 2.2f;      // 远景：在全身的距离上再退这么多，人约占画面高度的 40%（体检按「不到 45% 是远景」不谈头顶留白）
    private const float FloorClearance = 0.15f; // 仰拍时镜头至少比脚底高这么多，不钻到地下
    private const float MinElevation = -60f, MaxElevation = 78f;   // 总仰角范围：再陡就几乎垂直，水平朝向没意义了
    private const float SideMargin = 0.05f;     // 左右留白（画面宽度的比例）
    // 眼睛高度下限：自底向上 0.62（归一化 y = 0.24）。肖像统计里眼线高度多落在画面的 0.62~0.67。
    private const float EyeAimMin = 0.24f;
    private const float PreferredAim = 0.30f;   // 大特写左右撑满、上下有富余时眼睛放这里（自底向上约 0.65）
    private const float AimStep = 0.02f;
    private const float TieTolerance = 1e-4f;   // 上下要的距离不超过左右要的这么多（比例）就算上下有富余
    private const float FacingGuard = 0.9f;     // 脸朝画外保护：脸偏到体检界线的这么多以内（留一点余量，免得刚好压线）
    private const float MaxAimX = 0.85f;        // 参考点水平位置的范围（归一化 x），修正人在画面里的左右中点时用
    private const float SlideStep = 0.01f, MaxSlide = 0.2f;   // 躲关节时画框最多往上挪多少（归一化 y；头顶留白最多多 0.1）
    private const float MaxCenter = 0.24f;      // 全身上下有富余时最多往中间放这么多（归一化 y）
    private const float MaxSideSlide = 0.15f;   // 躲关节时人最多左右挪多少（归一化 x）
    private const float SlideMargin = 0.004f;   // 躲开后再多挪的余量（归一化）
    private const float LeadCost = 0.08f;       // 留空（含脸朝画外保护、躲关节的左右挪）最多让距离比居中时远这么多（比例）
    private const float SlideCost = 0.03f;      // 躲问题时竖直位置可以挪到距离比最近的远出这么多（比例）
    private const int MaxCutFixes = 4;          // 为了不切在关节上最多补几轮点
    private static readonly float[] ForearmCuts = [0.35f, 0.65f, 0.2f];   // 半身下沿在前臂上的备选位置（肘 → 腕的比例；默认 0.5）
    private const float MaxForearmGrowth = 1.1f;   // 换了切的位置最多比默认的远这么多
    private const float MaxLimbGrowth = 1.3f;   // 半身、七分身：把手臂拍全让距离变远超过这么多就不强求（宁可手臂出框，也不把半身拉成全身）
    private const float MaxCutGrowth = 1.3f;    // 补点让距离变远超过这么多就不补了（宁可让体检提示，也不把特写拉成半身）

    /// <summary>
    /// 每个景别的上下留白（画面高度的比例）和参考点在画面里竖直位置的允许范围（归一化 y，-1..1，上为正）。
    /// 头顶留白随景别变大（人越完整越需要头顶的空间）；下面切在身体上，留一点点就够，不留就像贴着边。
    /// </summary>
    private readonly record struct Rule(float Top, float Bottom, float AimMin, float AimMax);

    private static Rule RuleOf(ShotSize size) => size switch
    {
        ShotSize.ExtremeClose => new Rule(0.04f, 0.04f, -0.9f, 0.9f),
        ShotSize.Close => new Rule(0.07f, 0.03f, EyeAimMin, 0.85f),
        ShotSize.MediumClose => new Rule(0.08f, 0.02f, EyeAimMin, 0.85f),
        ShotSize.Medium => new Rule(0.09f, 0.02f, EyeAimMin, 0.85f),
        ShotSize.Cowboy => new Rule(0.09f, 0.02f, -0.9f, 0.9f),
        _ => new Rule(0.08f, 0.06f, -0.9f, 0.9f),
    };

    /// <summary>镜头在角色的哪一边：1 在脸朝向的左手边转过去的那侧（见 Turn），-1 另一侧；正对 / 正背时给 1。</summary>
    public static int SideOf(Subject subject, Quaternion body, Vector3 camera)
    {
        var front = HorizontalFront(subject, body);
        var side = Turn(front, MathF.PI / 2);
        return Vector3.Dot(camera - subject.Face, side) < 0 ? -1 : 1;
    }

    /// <summary>
    /// 算机位。bones：角色骨骼的世界坐标（Brio 骨骼名）；tanV / tanH：构图框上下、左右半边对应的视角正切（含焦距）。
    /// 返回 null：参数不合理（视角、体型不对）。
    /// </summary>
    public static ShotPlan? Plan(Subject subject, Quaternion body, IReadOnlyDictionary<string, Vector3> bones, ShotRequest request,
                                 float tanV, float tanH)
        => Frame(subject, body, bones, request, tanV, tanH)?.Plan;

    /// <summary>
    /// 焦距由程序定（界面上选「自动」）时用：先按 focal 算；镜头离脸不到 MinFaceDistance（乘体型）就换更长的焦距重算——
    /// 取景不变，站远一点、焦距长一点，脸的透视更自然（近距离拍的脸评价更低：Bryan 等 2012；脸一样大时 50mm 不如 85 / 105mm：Třebický 等 2016）。
    /// lens：焦距 → 构图框上下、左右半边的视角正切；maxFocal：能用的最长焦距（GPose 的视角有下限）。返回机位和最后用的焦距。
    /// </summary>
    public static (ShotPlan Plan, float Focal)? PlanWithFocal(Subject subject, Quaternion body, IReadOnlyDictionary<string, Vector3> bones,
                                                              ShotRequest request, float focal, float maxFocal,
                                                              Func<float, (float TanV, float TanH)> lens)
    {
        (ShotPlan Plan, float Focal)? best = null;
        var need = MinFaceDistance * subject.HeadScale;
        for (var round = 0; round < 3; round++)
        {
            var (tanV, tanH) = lens(focal);
            if (Plan(subject, body, bones, request, tanV, tanH) is not { } plan) return best;
            best = (plan, focal);
            if (plan.FaceDistance >= need * 0.98f || focal >= maxFocal - 0.5f) break;
            // 取景不变时距离和焦距近似成正比；多给 2% 免得差一点点再来一轮
            focal = MathF.Min(maxFocal, focal * need / MathF.Max(plan.FaceDistance, 0.05f) * 1.02f);
        }
        return best;
    }

    /// <summary>
    /// 同 Plan，另外给出最终拍进去的点（含为了不切在关节上补进去的点）和参考点：检查程序用它核对留白和位置，界面不需要。
    /// </summary>
    public static ShotFrame? Frame(Subject subject, Quaternion body, IReadOnlyDictionary<string, Vector3> bones, ShotRequest request,
                                   float tanV, float tanH)
    {
        if (!(tanV > 1e-4f) || !(tanH > 1e-4f) || !float.IsFinite(tanV) || !float.IsFinite(tanH)) return null;
        if (!(subject.Scale > 0) || !float.IsFinite(subject.Face.X + subject.Face.Y + subject.Face.Z)) return null;
        var size = request.Size == ShotSize.Wide ? ShotSize.Full : request.Size;
        var direction = Direction(subject, body, request);
        float? floor = subject.Feet is { } feet ? feet.Y : bones.Count > 0 ? bones.Values.Min(p => p.Y) : null;
        var dutch = request.Dutch * MathF.PI / 180f;
        // 视线前面留空：脸朝画面右边（look > 0）就把人往左放，偏的量随转角渐变——正对居中、正侧面到三分线、背影回到居中
        var aimX = request.LeadRoom ? -Math.Clamp(Look(subject, direction), -1f, 1f) / 3f : 0f;
        var rule = RuleOf(size);

        Shot? Run(List<Vector3> at, float x, bool lead) => Solve(subject, bones, size, at, direction, floor, dutch, x, lead, rule, tanV, tanH);

        // 定下拍哪些点、站多远、人放哪儿（从一批起始的点出发）
        (List<Vector3> Points, Shot Shot, bool Patched)? Build(List<Vector3> points)
        {
            // 先按居中（不留空）看手臂要不要拍全：这件事决定景别（远近），不能因为开不开留空而变。
            if (Run(points, 0, false) is not { } shot) return null;

            // 手臂伸得很开（张开双臂、往一侧指）时，半身、七分身硬要把手拍全，镜头得退到全身那么远、景别就不对了：
            // 拍全手臂比不拍要多退 MaxLimbGrowth 倍以上时不强求，让手臂出框（切在哪儿由下面躲关节的办法管）
            if (size is ShotSize.Medium or ShotSize.Cowboy)
            {
                var core = Points(subject, bones, size, false);
                if (core.Count < points.Count && Run(core, 0, false) is { } tight && shot.Distance > tight.Distance * MaxLimbGrowth)
                    (points, shot) = (core, tight);
            }

            // 留空：同一批点，把人往视线的反方向放（Solve 里卡着不比居中时远出 LeadCost，偏移放不下会自己缩小）
            if (request.LeadRoom && aimX != 0 && Run(points, aimX, true) is { } led) shot = led;

            // 不切在关节上：画框边贴着腕、肘、膝、踝（按体检的同一规则）、在富余里挪也躲不开时，把那一截肢体补进要拍的点重算，
            // 切线就挪到两个关节中间。一般姿势用不上（切线点本来就放在关节中间），抬手、弯腿这类姿势才会碰到。
            // 只补和这个景别相称的肢体：半身补到膝盖就成全身了，那种情况宁可留给体检提示。
            var first = shot.Distance;
            var fixedBones = new HashSet<string>();
            for (var round = 0; round < MaxCutFixes; round++)
            {
                var (f, u, _) = Orient(shot.Camera, shot.Pivot, new Vector2(shot.AimX * tanH, shot.AimY * tanV), dutch);
                var extra = new List<Vector3>();
                foreach (var cut in ShotCheck.FindCuts(bones, shot.Camera, f, u, tanV, tanH))
                    if (Fixable(size, cut.Joint) && fixedBones.Add(cut.Bone)) extra.AddRange(cut.Fix);
                if (extra.Count == 0) break;
                var widened = new List<Vector3>(points);
                widened.AddRange(extra);
                if (Run(widened, aimX, request.LeadRoom) is not { } next || next.Distance > first * MaxCutGrowth) break;
                points = widened;
                shot = next;
            }
            return (points, shot, fixedBones.Count > 0);
        }
        bool CutFree(Shot at)
        {
            var (f, u, _) = Orient(at.Camera, at.Pivot, new Vector2(at.AimX * tanH, at.AimY * tanV), dutch);
            return ShotCheck.FindCuts(bones, at.Camera, f, u, tanV, tanH).Count == 0;
        }

        if (Build(Points(subject, bones, size)) is not { } built) return null;
        // 半身的下沿落在垂着的前臂上（腰和肘差不多高，切在腰上就是切在肘上）。前臂中段一般两头都躲得开，
        // 但近大远小，偶尔另一条手臂的腕或肘正好落到画框边上，要靠补拍一截（退远）才躲开、或者躲不开：
        // 这时换几个切的位置试，取第一个不用补、也不切关节的；都不行就用原来的
        if (size == ShotSize.Medium && (built.Patched || !CutFree(built.Shot)))
            foreach (var forearm in ForearmCuts)
                if (Build(Points(subject, bones, size, true, forearm)) is { Patched: false } other && CutFree(other.Shot)
                    && other.Shot.Distance <= built.Shot.Distance * MaxForearmGrowth)
                {
                    built = other;
                    break;
                }
        var (points, shot, _) = built;

        var distance = shot.Distance;
        if (request.Size == ShotSize.Wide) distance = Math.Min(distance * WideFactor, MaxDistance);
        var scale = float.IsFinite(request.DistanceScale) ? Math.Clamp(request.DistanceScale, 0.5f, 2f) : 1f;
        distance = Math.Min(distance * scale, MaxDistance);
        var camera = shot.Pivot + CameraOffset(direction, distance, floor is { } y ? y + FloorClearance - shot.Pivot.Y : null);
        // 远景、调了距离时人在画面里的大小变了、离参考点的偏移跟着变：按实际投影把人的左右中点挪回解出来的位置
        var ax = shot.AimX;
        if (MathF.Abs(distance - shot.Distance) > 1e-4f)
            for (var i = 0; i < 4; i++)
            {
                var (f0, _, r0) = Orient(camera, shot.Pivot, new Vector2(ax * tanH, shot.AimY * tanV), dutch);
                ax += shot.Center - CenterX(points, camera, f0, r0, tanH);
            }
        var (forward, up, _) = Orient(camera, shot.Pivot, new Vector2(ax * tanH, shot.AimY * tanV), dutch);
        return new ShotFrame(new ShotPlan(camera, forward, up, Vector3.Distance(camera, shot.Pivot), Vector3.Distance(camera, subject.Face)),
                             points, shot.Pivot);
    }

    /// <summary>为了不切在某种关节上可以补拍进去的景别：手（肘、腕）近景起都可以补；膝七分身起；踝、颈只有全身。</summary>
    private static bool Fixable(ShotSize size, string joint) => joint switch
    {
        "elbow" or "wrist" => size != ShotSize.ExtremeClose,
        "knee" => size is ShotSize.Cowboy or ShotSize.Full,
        _ => size == ShotSize.Full,
    };

    /// <summary>解出的构图：参考点、它在画面里的位置（归一化 x、y）、贴紧时镜头离参考点的距离、镜头位置、要拍的点在画面里的左右中点。</summary>
    private readonly record struct Shot(Vector3 Pivot, float AimX, float AimY, float Distance, Vector3 Camera, float Center);

    /// <summary>
    /// 参考点（镜头对准、按方向退出去的那个点）。水平：要拍的点沿镜头水平右方向的中点——视线前留空是把「人」放到一边，
    /// 手臂往一侧伸得很远时按脸放会空出大半个画面。竖直：特写到半身取脸的高度（眼睛的高度是这些景别构图的锚），
    /// 七分身起取要拍的点上下的中点；沿视线方向：特写到半身取脸，七分身起取中点。
    /// 这几个轴都随角色和机位方向一起转，同一个姿势平移、转身后参考点跟着走，结果不变。
    /// </summary>
    public static Vector3 Pivot(Subject subject, Vector3 direction, IReadOnlyList<Vector3> points, ShotSize size)
    {
        var right = Vector3.Cross(-direction, Vector3.UnitY);
        right = right.LengthSquared() < 1e-10f ? Vector3.UnitX : Vector3.Normalize(right);
        var depth = Vector3.Cross(Vector3.UnitY, right);   // 水平、朝镜头
        if (points.Count == 0) return subject.Face;
        float r0 = float.MaxValue, r1 = float.MinValue, d0 = float.MaxValue, d1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue;
        foreach (var p in points)
        {
            var (r, d) = (Vector3.Dot(p, right), Vector3.Dot(p, depth));
            (r0, r1, d0, d1, y0, y1) = (MathF.Min(r0, r), MathF.Max(r1, r), MathF.Min(d0, d), MathF.Max(d1, d), MathF.Min(y0, p.Y), MathF.Max(y1, p.Y));
        }
        var face = subject.Face;
        if (size is not (ShotSize.Cowboy or ShotSize.Full or ShotSize.Wide)) return face + right * ((r0 + r1) / 2 - Vector3.Dot(face, right));
        return right * ((r0 + r1) / 2) + depth * ((d0 + d1) / 2) + Vector3.UnitY * ((y0 + y1) / 2);
    }

    /// <summary>
    /// 找最近的机位。竖直：参考点在画面里的竖直位置 aimY 在允许范围里搜，每个 aimY 分别二分出「上下都进留白限」和「左右都进留白限」的最近距离，
    /// 两者取大就是这个 aimY 下的最近距离，再取所有 aimY 里最近的。上沿约束随 aimY 变紧、下沿约束随 aimY 变松，
    /// 所以上下决定距离时，最近的那个是上下同时贴紧（画面填得最满）；左右先撑满时有一段 aimY 上下都有富余
    /// （这段里距离只随透视略有起伏，不算数）：取这段的上端（头顶刚好贴到留白），大特写取最靠近 PreferredAim 的。
    /// 水平：要拍的点在画面里的左右中点放在 aimX（留空要的位置）；只有这样会让脸挤到它朝的那一边时才往回挪（见下面的保护）。
    /// 先均匀采样，再在最优附近细化，结果不随角色平移、转身抖动。
    /// </summary>
    private static Shot? Solve(Subject subject, IReadOnlyDictionary<string, Vector3> bones, ShotSize size, List<Vector3> points,
                               Vector3 direction, float? floor, float dutch, float aimX, bool leadRoom, Rule rule, float tanV, float tanH)
    {
        var pivot = Pivot(subject, direction, points, size);
        // 全按相对参考点的坐标算：角色在世界里离原点很远时 float 的精度不拖累结果
        var rel = points.Select(p => p - pivot).ToArray();
        float? minY = floor is { } y ? y + FloorClearance - pivot.Y : null;
        var top = 1 - 2 * rule.Top;
        var bottom = -(1 - 2 * rule.Bottom);
        var side = 1 - 2 * SideMargin;
        // 头在画面里歪过 60° 就算躺着（按头顶方向在画面里的分量）
        var (viewForward, viewUp, _) = Orient(CameraOffset(direction, 1, null), Vector3.Zero, Vector2.Zero, dutch);
        var flatUp = subject.Up - viewForward * Vector3.Dot(subject.Up, viewForward);
        var lying = flatUp.Length() > 0.3f && Vector3.Dot(Vector3.Normalize(flatUp), viewUp) < 0.5f;

        // vertical：只看上下留白（true）或只看左右留白（false）
        bool Fits(float distance, float ax, float ay, bool vertical)
        {
            var c = CameraOffset(direction, distance, minY);
            var (f, u, r) = Orient(c, Vector3.Zero, new Vector2(ax * tanH, ay * tanV), dutch);
            foreach (var p in rel)
            {
                var v = p - c;
                var z = Vector3.Dot(v, f);
                if (z < 0.05f) return false;
                if (vertical)
                {
                    var yy = Vector3.Dot(v, u) / (z * tanV);
                    if (yy > top || yy < bottom) return false;
                }
                else if (MathF.Abs(Vector3.Dot(v, r) / (z * tanH)) > side) return false;
            }
            return true;
        }

        // 某个位置下的最近距离（对数二分：近景要毫米级、远景几十米，按比例收敛）；怎么退都放不下给无穷大
        float Nearest(float ax, float ay, bool vertical)
        {
            if (Fits(MinDistance, ax, ay, vertical)) return MinDistance;
            if (!Fits(MaxDistance, ax, ay, vertical)) return float.PositiveInfinity;
            float lo = MathF.Log(MinDistance), hi = MathF.Log(MaxDistance);
            for (var i = 0; i < 24; i++)
            {
                var mid = (lo + hi) / 2;
                if (Fits(MathF.Exp(mid), ax, ay, vertical)) hi = mid;
                else lo = mid;
            }
            return MathF.Exp(hi);
        }
        float Both(float ax, float ay) => MathF.Max(Nearest(ax, ay, true), Nearest(ax, ay, false));
        // 上下有富余：上下要的距离不比左右要的远（左右先撑满）
        bool Slack(float ax, float ay)
        {
            var dv = Nearest(ax, ay, true);
            return float.IsFinite(dv) && dv <= Nearest(ax, ay, false) * (1 + TieTolerance);
        }
        // 这个位置、这个距离下没有要躲的体检问题：画框边压在关节上、头顶留白不对，要留空时还有脸朝画外
        bool Clean(float ax, float ay, float distance, bool facing)
        {
            var c = pivot + CameraOffset(direction, distance, minY);
            var (f, u, _) = Orient(c, pivot, new Vector2(ax * tanH, ay * tanV), dutch);
            foreach (var issue in ShotCheck.Inspect(subject, bones, new CameraPose(c, f, u, 2 * MathF.Atan(tanV), tanH / tanV), tanV, tanH))
                if (issue.Kind is ShotIssueKind.JointCut or ShotIssueKind.HeadroomLarge or ShotIssueKind.HeadroomTight
                    || facing && issue.Kind == ShotIssueKind.FacingOut) return false;
            return true;
        }

        // 从 start 起往 dirs 给的方向一步步挪（每步 SlideStep，最多 limit），找第一个没问题的位置；
        // 找到后在它和上一步之间二分出边界、再多挪一点余量——边界随姿势连续变化，结果才不会因为浮点误差差一整步
        float? Slide(float start, float limit, int[] dirs, Func<float, bool> clean, Func<float, bool> allowed)
        {
            for (var i = 1; i * SlideStep <= limit + 1e-4f; i++)
                foreach (var dir in dirs)
                {
                    var at = start + dir * i * SlideStep;
                    if (!allowed(at) || !clean(at)) continue;
                    float good = at, bad = start + dir * (i - 1) * SlideStep;
                    for (var k = 0; k < 10; k++)
                    {
                        var mid = (good + bad) / 2;
                        if (clean(mid)) good = mid;
                        else bad = mid;
                    }
                    var margin = good + dir * SlideMargin;
                    return dir * (margin - at) <= 0 && clean(margin) ? margin : at;
                }
            return null;
        }

        // 水平位置定了，搜竖直位置；返回 aimY 和距离
        (float Aim, float Distance)? Vertical(float ax)
        {
            var n = Math.Max(1, (int)MathF.Ceiling((rule.AimMax - rule.AimMin) / AimStep));
            var ys = new float[n + 1];
            var ds = new float[n + 1];
            var slack = new bool[n + 1];
            var k = 0;
            for (var i = 0; i <= n; i++)
            {
                ys[i] = rule.AimMin + (rule.AimMax - rule.AimMin) * i / n;
                var (dv, dh) = (Nearest(ax, ys[i], true), Nearest(ax, ys[i], false));
                ds[i] = MathF.Max(dv, dh);
                slack[i] = float.IsFinite(dv) && dv <= dh * (1 + TieTolerance);
                if (ds[i] < ds[k]) k = i;
            }
            if (float.IsPositiveInfinity(ds[k])) return null;

            // 细化最近点：黄金分割（距离随 aimY 先降后升，或中间一段平）
            var (bestY, bestD) = (ys[k], ds[k]);
            var (x1, x2, f1, f2) = Golden(ys[Math.Max(k - 1, 0)], ys[Math.Min(k + 1, n)], yy => Both(ax, yy));
            if (f1 < bestD) (bestY, bestD) = (x1, f1);
            if (f2 < bestD) (bestY, bestD) = (x2, f2);
            var slackBest = Slack(ax, bestY);

            // 左右先撑满：上下一直有富余的那一段 [left, right]——从最近点往两边找到第一个上下不够的采样，再二分出边界
            float Edge(int step)
            {
                var good = bestY;
                var bad = float.NaN;
                for (var i = step < 0 ? n : 0; i >= 0 && i <= n; i += step < 0 ? -1 : 1)
                {
                    if (step < 0 ? ys[i] >= good : ys[i] <= good) continue;   // 最近点另一侧的采样，跳过
                    if (slack[i]) good = ys[i];
                    else
                    {
                        bad = ys[i];
                        break;
                    }
                }
                if (float.IsNaN(bad)) return good;
                for (var i = 0; i < 16; i++)
                {
                    var mid = (good + bad) / 2;
                    if (Slack(ax, mid)) good = mid;
                    else bad = mid;
                }
                return good;
            }
            // 左右先撑满时多出来的空间放哪：带头顶的景别让头顶仍贴着它的留白（竖直由头顶留白驱动），富余都留到下面；
            // 大特写没有头顶可贴，眼睛放在 PreferredAim
            var aim = bestY;
            float low = bestY, high = bestY;
            if (slackBest)
            {
                (low, high) = (Edge(-1), Edge(1));
                aim = size == ShotSize.ExtremeClose ? Math.Clamp(PreferredAim, low, high) : high;
                // 横着的身体（躺、趴）没有「头顶留白」可言，上下居中；全身时坐着、张开手臂的人两边先撑满，
                // 头顶贴着上沿、下面空一大片不好看，往中间放一些（头顶留白最多再多 MaxCenter 的一半）
                if (lying) aim = (low + high) / 2;
                else if (size == ShotSize.Full) aim = high - MathF.Min(MaxCenter, (high - low) / 2);
            }
            // 躲体检问题：下沿落在哪儿有时是碰巧的（富余都留到下面时尤其如此），可能正好压在肘、腕上；大特写还可能头顶刚好出框一点。
            // 在富余里、或距离不比最近的远出 SlideCost 的范围里上下挪一点躲开（先往下：头顶多留一点比退远好），
            // 比把那截肢体也拍进去（退远很多）好；挪不开再交给 Frame 补点
            if (!Clean(ax, aim, Both(ax, aim), false)
                && Slide(aim, MaxSlide, [-1, 1], yy => Clean(ax, yy, Both(ax, yy), false),
                         yy => yy >= rule.AimMin && yy <= rule.AimMax && (yy >= low && yy <= high || Both(ax, yy) <= bestD * (1 + SlideCost))) is { } moved)
                aim = moved;
            var distance = Both(ax, aim);
            return float.IsPositiveInfinity(distance) ? (bestY, bestD) : (aim, distance);
        }

        // 水平：让要拍的点在画面里的左右中点落在 target。参考点是按正投影取的水平中点，近处的肢体（朝镜头伸的手）透视放大后
        // 画面里并不居中，所以按实际投影再修几轮（割线法；每轮距离可能跟着变，重新搜竖直位置），取误差最小的那一轮
        (float Ax, (float Aim, float Distance) Solved)? Place(float target)
        {
            if (Vertical(target) is not { } first) return null;
            var (ax, solved) = (target, first);
            var error = target - Center(ax, solved);
            var (bestX, bestShot, bestError) = (ax, solved, MathF.Abs(error));
            float prevX = ax, prevError = error, slope = 1;
            for (var i = 0; i < 8 && bestError > 1e-3f; i++)
            {
                var nextX = Math.Clamp(ax + error / slope, -MaxAimX, MaxAimX);
                if (Vertical(nextX) is not { } moved) break;
                (prevX, prevError) = (ax, error);
                (ax, solved) = (nextX, moved);
                error = target - Center(ax, solved);
                if (MathF.Abs(error) < bestError) (bestX, bestShot, bestError) = (ax, solved, MathF.Abs(error));
                // 割线斜率：人的中点随参考点位置移动的比例（一般接近 1；俯拍、荷兰角、近处肢体会让它偏离）
                var s = (prevError - error) / (ax - prevX);
                slope = float.IsFinite(s) && s > 0.2f && s < 5 ? s : 1;
            }
            return (bestX, bestShot);
        }

        if (Place(0) is not { } centered) return null;
        // 留空是「有空间才留」：人已经很宽（手臂往一侧伸开）时再把人往一边放，另一边先顶到留白限，只能靠退远来满足，
        // 结果半身拍成了全身。所以以居中时的距离为准，留空、下面的保护和左右挪都不许让距离超过它的 (1 + LeadCost) 倍；
        // 留空要的偏移放不下时按比例缩小（二分出放得下的最大比例）
        var cap = centered.Solved.Distance * (1 + LeadCost);
        var (ax, solved) = centered;
        if (aimX != 0 && Place(aimX) is { } placed)
        {
            if (placed.Solved.Distance <= cap) (ax, solved) = placed;
            else
            {
                float fit = 0, over = 1;
                for (var i = 0; i < 8; i++)
                {
                    var t = (fit + over) / 2;
                    if (Place(aimX * t) is { } trial && trial.Solved.Distance <= cap)
                    {
                        fit = t;
                        (ax, solved) = trial;
                    }
                    else over = t;
                }
            }
        }
        // 脸朝画外的保护（只在要留空时）：身体偏向身后一侧（比如手臂往后伸）时，人居中放、脸会被挤到它朝的那一边、
        // 视线顶着画框边（体检的 FacingOut）。这时把参考点往回挪，让脸刚好退到体检界线的 FacingGuard 倍处；
        // 挪了可能要退远一点（脸离参考点的偏移跟着变小），所以每试一个位置都重新搜竖直位置，二分出那个位置。退得超过上限的位置不要
        bool Within((float Aim, float Distance) shot) => shot.Distance <= cap;
        if (leadRoom && Facing(ax, solved) is { } start && start.Excess > 0)
        {
            float bad = ax, good = float.NaN;
            var goodShot = solved;
            var step = -start.Excess * start.Sign;
            for (var i = 0; i < 6 && float.IsNaN(good); i++, step *= 2)
            {
                var trialX = bad + step;
                if (MathF.Abs(trialX) > 1 - SideMargin * 2 || Vertical(trialX) is not { } trial) break;
                if (Facing(trialX, trial) is not { Excess: > 0 }) { if (Within(trial)) (good, goodShot) = (trialX, trial); else break; }
                else bad = trialX;
            }
            if (!float.IsNaN(good))
            {
                for (var i = 0; i < 12; i++)
                {
                    var trialX = (good + bad) / 2;
                    if (Vertical(trialX) is not { } trial) break;
                    if (Facing(trialX, trial) is not { Excess: > 0 } && Within(trial)) (good, goodShot) = (trialX, trial);
                    else bad = trialX;
                }
                (ax, solved) = (good, goodShot);
            }
        }
        // 还有要躲的问题（左右边压在关节上，比如往身后伸的手臂肘刚好在画框边上）：左右挪一点让关节整个出框或整个进框，
        // 比把整条手臂拍进去（退远很多）好；挪不开（或要退过上限）再交给 Frame 补点
        if (!Clean(ax, solved.Aim, solved.Distance, leadRoom))
        {
            bool CleanAt(float x) => Vertical(x) is { } t && Within(t) && Clean(x, t.Aim, t.Distance, leadRoom);
            if (Slide(ax, MaxSideSlide, [1, -1], CleanAt, x => MathF.Abs(x) <= MaxAimX) is { } moved && Vertical(moved) is { } trial)
                (ax, solved) = (moved, trial);
        }
        return new Shot(pivot, ax, solved.Aim, solved.Distance, pivot + CameraOffset(direction, solved.Distance, minY), Center(ax, solved));

        // 要拍的点在画面里左右的中点（归一化 x）
        float Center(float axis, (float Aim, float Distance) shot)
        {
            var c = CameraOffset(direction, shot.Distance, minY);
            var (f, _, r) = Orient(c, Vector3.Zero, new Vector2(axis * tanH, shot.Aim * tanV), dutch);
            return CenterX(rel, c, f, r, tanH);
        }

        // 脸朝画外多少：脸朝向镜头右边还是左边（Sign），脸往那边偏出界线多少（Excess，> 0 就是朝画外；归一化 x）。
        // 规则和体检一样（看镜头的水平右方向）；背对镜头、侧得不够、脸在镜头后面时不谈，返回 null
        (float Sign, float Excess)? Facing(float axis, (float Aim, float Distance) shot)
        {
            var c = pivot + CameraOffset(direction, shot.Distance, minY);
            var (f, _, r) = Orient(c, pivot, new Vector2(axis * tanH, shot.Aim * tanV), dutch);
            var flatRight = Vector3.Cross(f, Vector3.UnitY);
            if (flatRight.LengthSquared() < 1e-6f || Vector3.Dot(subject.Forward, f) > ShotCheck.BackFacing) return null;
            var look = Vector3.Dot(subject.Forward, Vector3.Normalize(flatRight));
            var v = subject.Face - c;
            var z = Vector3.Dot(v, f);
            if (MathF.Abs(look) <= ShotCheck.FacingLook || z <= 0.05f) return null;
            var sign = MathF.Sign(look);
            return (sign, Vector3.Dot(v, r) / (z * tanH) * sign - ShotCheck.FacingOffset * FacingGuard);
        }
    }

    /// <summary>一组点在画面里左右的中点（归一化 x；镜头在 camera、视线 forward、右方向 right）。镜头后面的点不算。</summary>
    private static float CenterX(IEnumerable<Vector3> points, Vector3 camera, Vector3 forward, Vector3 right, float tanH)
    {
        float lo = float.MaxValue, hi = float.MinValue;
        foreach (var p in points)
        {
            var v = p - camera;
            var z = Vector3.Dot(v, forward);
            if (z <= 0.05f) continue;
            var x = Vector3.Dot(v, right) / (z * tanH);
            (lo, hi) = (MathF.Min(lo, x), MathF.Max(hi, x));
        }
        return hi >= lo ? (lo + hi) / 2 : 0;
    }

    /// <summary>黄金分割找单峰函数在 [a, b] 里的最小值，返回最后两个试探点和它们的值。</summary>
    private static (float X1, float X2, float F1, float F2) Golden(float a, float b, Func<float, float> f)
    {
        const float g = 0.618034f;
        float x1 = b - g * (b - a), x2 = a + g * (b - a);
        float f1 = f(x1), f2 = f(x2);
        for (var i = 0; i < 20; i++)
        {
            if (f1 <= f2)
            {
                (b, x2, f2) = (x2, x1, f1);
                x1 = b - g * (b - a);
                f1 = f(x1);
            }
            else
            {
                (a, x1, f1) = (x1, x2, f2);
                x2 = a + g * (b - a);
                f2 = f(x2);
            }
        }
        return (x1, x2, f1, f2);
    }

    /// <summary>镜头相对参考点的位置：沿方向退 distance；低于地面限（相对参考点的高度 minY）时抬到地面限上。</summary>
    private static Vector3 CameraOffset(Vector3 direction, float distance, float? minY)
    {
        var c = direction * distance;
        if (minY is { } y && c.Y < y) c.Y = y;
        return c;
    }

    /// <summary>脸朝镜头右边多少：脸朝向点乘镜头的水平右方向（不带荷兰角，按参考点到镜头的水平方向算）。</summary>
    private static float Look(Subject subject, Vector3 direction)
    {
        var right = Vector3.Cross(-direction, Vector3.UnitY);
        return right.LengthSquared() < 1e-10f ? 0f : Vector3.Dot(subject.Forward, Vector3.Normalize(right));
    }

    /// <summary>从参考点指向镜头的方向：脸朝向（水平）按角度（加 Orbit）往 Side 那边转过去，再按高低（加 Lift）抬起 / 压低。</summary>
    public static Vector3 Direction(Subject subject, Quaternion body, ShotRequest request)
    {
        if (request.Toward is { } toward && toward.LengthSquared() > 1e-8f)
        {
            var t = Vector3.Normalize(toward);
            var flat = t with { Y = 0 };
            if (flat.LengthSquared() < 1e-6f) flat = HorizontalFront(subject, body);
            var lift = Math.Clamp(MathF.Asin(Math.Clamp(t.Y, -1f, 1f)), MinElevation * MathF.PI / 180f, MaxElevation * MathF.PI / 180f);
            return Vector3.Normalize(flat) * MathF.Cos(lift) + Vector3.UnitY * MathF.Sin(lift);
        }
        var azimuth = (request.Angle switch
        {
            ShotAngle.Front => 0f,
            ShotAngle.Slight => 18f,
            ShotAngle.ThreeQuarter => 40f,
            ShotAngle.Side => 90f,
            _ => 180f,
        } + request.Orbit) * MathF.PI / 180f;
        var elevation = Math.Clamp(request.Height switch
        {
            ShotHeight.Top => TopElevation(subject),
            ShotHeight.High => 30f,
            ShotHeight.SlightHigh => 12f,
            ShotHeight.SlightLow => -10f,
            ShotHeight.Low => -25f,
            _ => 0f,
        } + request.Lift, MinElevation, MaxElevation) * MathF.PI / 180f;
        var horizontal = Turn(HorizontalFront(subject, body), (request.Side < 0 ? -1 : 1) * azimuth);
        return Vector3.Normalize(horizontal * MathF.Cos(elevation) + Vector3.UnitY * MathF.Sin(elevation));
    }

    /// <summary>
    /// 顶拍的仰角（度）：脸抬得越高镜头越高，脸始终看得见。固定 70° 时站着的人只剩头顶、五官全挡住；
    /// 站着平视给 50°，抬头跟着加，仰躺时接近正上方。
    /// </summary>
    private static float TopElevation(Subject subject)
        => Math.Clamp(50f + MathF.Asin(Math.Clamp(subject.Forward.Y, -1f, 1f)) * 180f / MathF.PI, 40f, 75f);

    /// <summary>
    /// 镜头在 camera、要让 pivot 落在画面 target（视角正切，右、上为正）处、画面歪 dutch 弧度时的视线、上方向、右方向。
    /// 直接解（不迭代）：先把画面歪掉的那部分转回来，得到不歪的镜头里 pivot 该在的位置 (x, y)；
    /// 不歪的镜头只有偏航和俯仰两个量：俯仰让 pivot 的仰角对上，偏航让水平方向对上，各有闭式解。
    /// </summary>
    public static (Vector3 Forward, Vector3 Up, Vector3 Right) Orient(Vector3 camera, Vector3 pivot, Vector2 target, float dutch)
    {
        var toPivot = pivot - camera;
        var w = toPivot.LengthSquared() < 1e-12f ? -Vector3.UnitZ : Vector3.Normalize(toPivot);
        var (cos, sin) = (MathF.Cos(dutch), MathF.Sin(dutch));
        // 歪的镜头里的 (tx, ty) 换到不歪的镜头里：right = r·cos + u·sin、up = u·cos − r·sin
        var x = target.X * cos - target.Y * sin;
        var y = target.X * sin + target.Y * cos;
        // 不歪的镜头：水平朝向 h、俯仰 θ。f = h·cosθ + Y·sinθ，r = h × Y，u = r × f = −h·sinθ + Y·cosθ。
        // pivot 方向 ∝ x·r + y·u + f = x·r + h·(cosθ − y·sinθ) + Y·(sinθ + y·cosθ)
        var horizontal = MathF.Sqrt(w.X * w.X + w.Z * w.Z);
        var k = w.Y / MathF.Max(horizontal, 1e-6f);                       // pivot 仰角的正切
        var c = MathF.Sqrt(1 + y * y);
        var phi = MathF.Atan(y);
        // 竖直：c·sin(θ+φ) = k·sqrt(x² + c²·cos²(θ+φ))，解出 sin(θ+φ)
        var sinA = Math.Clamp(k * MathF.Sqrt(x * x + c * c) / (c * MathF.Sqrt(1 + k * k)), -0.999999f, 0.999999f);
        var theta = MathF.Asin(sinA) - phi;
        var b = MathF.Cos(theta) - y * MathF.Sin(theta);
        // 水平：pivot 的水平方向 = h 转 γ（γ = atan2(x, b)），h 就是 pivot 的水平方向倒转 γ
        var gamma = MathF.Atan2(x, b);
        var (wx, wz) = horizontal > 1e-6f ? (w.X / horizontal, w.Z / horizontal) : (0f, -1f);
        var (cg, sg) = (MathF.Cos(gamma), MathF.Sin(gamma));
        var h = new Vector3(wx * cg + wz * sg, 0, wz * cg - wx * sg);
        var forward = Vector3.Normalize(h * MathF.Cos(theta) + Vector3.UnitY * MathF.Sin(theta));
        var r = Vector3.Normalize(Vector3.Cross(h, Vector3.UnitY));
        var u = Vector3.Cross(r, forward);
        return (forward, u * cos - r * sin, r * cos + u * sin);
    }

    /// <summary>
    /// 要拍进去的点（世界坐标）。头顶、下巴、两耳、后脑按脸的位置和体型推（骨骼里没有）；身体按 Brio 骨骼，缺了按体型推。
    /// 每个景别的下沿（切线）都放在两个关节之间：近景切在胸口、半身切在腰、七分身切在大腿中段，不落在腕、肘、膝、踝上。
    /// limbs = false：半身、七分身不带肘和手（手臂伸得太开、拍全要退很远时用，见 Frame）；forearm：半身时垂着的手臂带到前臂的哪儿（肘 → 腕的比例）。
    /// </summary>
    public static List<Vector3> Points(Subject subject, IReadOnlyDictionary<string, Vector3> bones, ShotSize size, bool limbs = true, float forearm = 0.5f)
    {
        var s = subject.Scale;
        var h = subject.HeadScale;   // 头的大小和体型分开（拉拉菲尔）
        var face = subject.Face;
        var up = subject.Up;
        var forward = subject.Forward;
        var side = Vector3.Cross(up, forward);
        side = side.LengthSquared() < 1e-8f ? Vector3.UnitX : Vector3.Normalize(side);
        if (size == ShotSize.ExtremeClose)
            // 大特写只要眼睛到嘴：头顶、下巴都切出去（这是这个景别的样子，不是没拍全）
            return
            [
                face + up * 0.035f * h,                      // 眉
                face - up * 0.085f * h,                      // 嘴下
                face + side * 0.07f * h, face - side * 0.07f * h,   // 两眼外侧
                face + forward * 0.04f * h,                  // 鼻尖
            ];

        var points = new List<Vector3>
        {
            face + up * 0.13f * h,                       // 头顶
            face - up * 0.15f * h,                       // 下巴下面一点
            face + side * 0.085f * h, face - side * 0.085f * h,   // 两耳
            face - forward * 0.12f * h,                  // 后脑（侧面时撑宽）
            face + forward * 0.04f * h,                  // 鼻尖
        };
        Vector3? Bone(string name) => bones.TryGetValue(name, out var p) ? p : null;
        void Add(params string[] names)
        {
            foreach (var name in names)
                if (Bone(name) is { } p) points.Add(p);
        }
        // 手：腕加上手尖（腕往前臂方向再伸半截），免得切在手指上；没有肘就只有腕
        void Hand(string wrist, string elbow)
        {
            if (Bone(wrist) is not { } w) return;
            points.Add(w);
            if (Bone(elbow) is { } e) points.Add(w + (w - e) * 0.5f);
        }
        var pelvis = Bone("j_kosi") ?? subject.Pelvis ?? face - up * 0.75f * s;
        switch (size)
        {
            case ShotSize.Close:
                break;
            case ShotSize.MediumClose:
                Add("j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r");
                points.Add(Bone("j_sebo_b") ?? face - up * 0.42f * s);   // 胸线
                break;
            case ShotSize.Medium:
            {
                Add("j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r");
                // 腰线：不用骨盆当下沿（切在髋上不好看）
                var waist = Bone("j_sebo_a") ?? face - up * 0.62f * s;
                points.Add(waist);
                if (!limbs) break;
                foreach (var arm in new[] { "l", "r" })
                {
                    if (Bone("j_ude_b_" + arm) is not { } elbow) continue;
                    points.Add(elbow);
                    if (Bone("j_te_" + arm) is not { } wrist) continue;
                    // 举过腰的手整只拍进去（不然抬手的姿势手被切掉）；垂着的手臂带到前臂中段——只带到肘的话，
                    // 靠镜头近的那条手臂在画面里比腰线还低，画框下沿就正好压在肘上
                    if (wrist.Y > waist.Y) Hand("j_te_" + arm, "j_ude_b_" + arm);
                    else points.Add(Vector3.Lerp(elbow, wrist, forearm));
                }
                break;
            }
            case ShotSize.Cowboy:
                Add("j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi");
                if (limbs)
                {
                    Add("j_ude_b_l", "j_ude_b_r");
                    Hand("j_te_l", "j_ude_b_l");
                    Hand("j_te_r", "j_ude_b_r");
                }
                points.Add(pelvis);
                // 两条腿各切在髋到膝的正中（大腿中段），缺骨骼时按体型推
                var thigh = false;
                foreach (var leg in new[] { "l", "r" })
                    if (Bone("j_asi_a_" + leg) is { } hip && Bone("j_asi_c_" + leg) is { } knee)
                    {
                        points.Add(Vector3.Lerp(hip, knee, 0.5f));
                        thigh = true;
                    }
                if (!thigh) points.Add(face - up * 1.0f * s);
                break;
            default:
                Add(FullBody);
                points.Add(pelvis);
                if (subject.Feet is { } feet) points.Add(feet);
                else if (!FullBody.Any(bones.ContainsKey)) points.Add(face - Vector3.UnitY * 1.58f * s);
                break;
        }
        return points;
    }

    private static readonly string[] FullBody =
    [
        "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_sako_l", "j_sako_r", "j_ude_a_l", "j_ude_a_r", "j_ude_b_l", "j_ude_b_r",
        "j_te_l", "j_te_r", "j_asi_a_l", "j_asi_a_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r",
    ];

    /// <summary>脸朝向的水平部分；脸几乎朝正上 / 正下（躺着）时改用身体朝向。</summary>
    private static Vector3 HorizontalFront(Subject subject, Quaternion body)
    {
        var f = subject.Forward with { Y = 0 };
        if (f.Length() < 0.3f) f = Vector3.Transform(Vector3.UnitZ, body) with { Y = 0 };
        return f.LengthSquared() < 1e-8f ? Vector3.UnitZ : Vector3.Normalize(f);
    }

    /// <summary>绕竖直轴转 angle 弧度（从上往下看逆时针）。</summary>
    private static Vector3 Turn(Vector3 v, float angle)
    {
        var (cos, sin) = (MathF.Cos(angle), MathF.Sin(angle));
        return new Vector3(v.X * cos + v.Z * sin, v.Y, -v.X * sin + v.Z * cos);
    }
}
