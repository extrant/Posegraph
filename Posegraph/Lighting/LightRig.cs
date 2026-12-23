using System.Numerics;
using System.Text.Json.Serialization;
using Posegraph.Backend;

namespace Posegraph.Lighting;

/// <summary>
/// 一盏灯相对人物和镜头的摆法（和场景、站位无关，换地图换站位都能直接套）：
/// Azimuth：水平方向，0 = 从镜头那边照过来，正值偏向「脸转过去的那一侧」（窄光，最显脸型），90 = 正侧面，180 = 正后方；
/// Elevation：仰角（度，正 = 从上往下照）；Distance：离脸多远（米，按人族中原的身高，其他体型按比例缩放）；
/// Kelvin：色温；Rgb 给了就不用色温（霓虹这类不在色温线上的颜色）；Power：相对亮度（1 = 一盏正常的主光）。
/// AimYaw / AimPitch：灯头偏离「对准脸」的角度（度，左右 / 上下；0 = 正对着脸），在游戏里用旋转手柄调。
/// Effect：动态灯效（见 LightEffect），EffectSpeed 快慢倍数，EffectAmount 幅度 0～1。
/// Id：这盏灯在当前这套里的编号（套用方案、加灯时给，见 LightingService），「恢复原样」按它找回这盏灯原来的样子。
/// Gobo：遮罩片（游戏贴图路径或 custom:文件名，见 Gobos、CustomGobos；只有聚光、面光投图案），GoboFx：遮罩片（光路中间的片子）放哪、多大、怎么转、反色、叠加…（null 为没加工；见 GoboFx，调它不改灯本身）。
/// Length：灯管长度（米，按人族中原的身高，同 Distance 一起缩放）；Roll：灯绕自身光轴转多少度（灯管横竖、面光的方框转向）；
/// Decay：衰减曲线（换曲线时按灯到人的距离补亮度，人身上的亮度不变，变的是远近的差别）；
/// SkewX / SkewY：面光斜切（度，光束相对灯面斜着射出去：上下 / 左右）；SceneShadows：投影时场景也挡光；Specular：照出高光。
/// GoboMotion：动态遮罩片（只有播放自定义 GIF；null 为不动），见 GoboAnimator。
/// </summary>
public sealed record LightSpec(
    string Name, LightKind Kind, float Azimuth, float Elevation, float Distance, float Kelvin = 5500f, float Power = 1f,
    float SpotAngle = 45f, float Softness = 10f, bool Shadows = false, float Falloff = 1f, float[]? Rgb = null,
    float AimYaw = 0f, float AimPitch = 0f, LightEffect Effect = LightEffect.None, float EffectSpeed = 1f, float EffectAmount = 0.5f,
    string? Id = null, string? Gobo = null, GoboFx? GoboFx = null,
    float Length = 1f, float Roll = 0f, LightDecay Decay = LightDecay.Quadratic, float SkewX = 0f, float SkewY = 0f,
    bool SceneShadows = false, bool Specular = true, GoboMotion? GoboMotion = null);

/// <summary>「添加灯」里的一种灯：名字、说明、摆法（方位、仰角这些同 LightSpec，相对脸和镜头）。</summary>
public sealed record LightPreset(string Name, string Description, LightSpec Spec);

/// <summary>
/// 动态灯效：闪烁（烛火、坏灯管）、呼吸（亮暗缓慢起伏）、环绕（绕着脸转圈）、变色（色相循环，霓虹）、
/// 交替频闪（几盏轮流亮，警灯）、闪电（平时暗，隔几秒一阵快闪）。存档里按数字存，新的只能往后加。
/// </summary>
public enum LightEffect
{
    None,
    Flicker,
    Pulse,
    Orbit,
    Hue,
    Strobe,
    Lightning,
}

/// <summary>
/// 一套布光方案。Tweaks：存方案时的整体亮度、冷暖这些；旧存档、内置方案没有。
/// Sizing：灯距怎么跟体型走。0（旧存档没有这一项）= 按眼睛离地的高度缩短，亮度不跟着变，存的时候什么样还是什么样；
/// 1 = 按身体本身的大小（坐下、躺下不变），灯近了亮度跟着减，脸上一样亮。
/// </summary>
public sealed record LightRig(string Id, string Name, string Description, LightSpec[] Lights, bool Custom = false,
                              RigTweaks? Tweaks = null, int Sizing = 0);

/// <summary>角色的脸（Subject）、身体朝向和骨骼的世界坐标（Brio 骨骼名）。</summary>
public sealed record PersonShape(Subject Subject, Quaternion Rotation, IReadOnlyDictionary<string, Vector3> Bones);

/// <summary>
/// 被照的人：脸的位置（世界）、脸朝向、头顶方向，以及体型比例（人族中原 = 1）。Pelvis / Feet：腰和脚（世界），算打光范围用。
/// Center / Reach / DistanceScale：打光范围（见 LightFraming、LightRigs.Framed）——灯围着 Center 摆、对准 Center，
/// 距离再乘 DistanceScale，聚光的光斑至少罩住半径 Reach（米）；默认就是脸。
/// Side：主光放画面哪一侧（1 右、-1 左）；null 时按脸转过去的方向定（跟随角色自动重摆时锁住，免得脸一转过正面灯就左右翻）。
/// </summary>
public readonly record struct Subject(Vector3 Face, Vector3 Forward, Vector3 Up, float Scale)
{
    public Vector3? Pelvis { get; init; }
    public Vector3? Feet { get; init; }
    public float? Side { get; init; }

    /// <summary>身体本身的大小（人族中原 = 1，按骨骼长度，坐着躺着都一样）；0 = 没量到。Scale 是眼睛离地的高度，坐下就变小。</summary>
    public float Body { get; init; }

    /// <summary>灯按 Scale 挪近、挪远时，亮度跟着减、加，脸上一样亮（见 LightRig.Sizing）。</summary>
    public bool LevelLight { get; init; }

    /// <summary>给 sizing 这种算法的方案用的样子：新算法把 Scale 换成身体本身的大小。</summary>
    public Subject Sized(int sizing) => sizing == 0 ? this : this with { Scale = Body > 0 ? Body : Scale, LevelLight = true };

    /// <summary>身体本身的大小：一条腿和脊柱、脖子各段骨头长度之和（世界坐标），和人族中原站着时的眼高比例对得上。缺骨头为 0。</summary>
    public static float BodySize(IReadOnlyDictionary<string, Vector3> bones)
    {
        var sum = 0f;
        foreach (var chain in SizeChains)
            for (var i = 1; i < chain.Length; i++)
            {
                if (!bones.TryGetValue(chain[i - 1], out var a) || !bones.TryGetValue(chain[i], out var b)) return 0;
                sum += Vector3.Distance(a, b) * (chain[0] == "j_kosi" ? 1f : 0.5f);
            }
        return float.IsFinite(sum) ? Math.Clamp(sum / 1.41f, 0.3f, 1.6f) : 0;
    }

    private static readonly string[][] SizeChains =
    [
        ["j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao"],
        ["j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_d_l"], ["j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_asi_d_r"],
    ];

    /// <summary>头的大小（人族中原 = 1）；0 = 没量，按体型算（见 HeadScale）。各种族头差不多大，拉拉菲尔的体型只有一半、头却不小，所以分开量。</summary>
    public float Head { get; init; }

    /// <summary>头的大小：量过用量的，没量过按体型。</summary>
    public float HeadScale => Head > 0 ? Head : Scale;

    /// <summary>往 target 靠近 k（0~1）：位置线性、方向归一化插值（跟随角色时平滑过渡用）。</summary>
    public Subject Toward(Subject target, float k)
    {
        static Vector3 Dir(Vector3 a, Vector3 b, float k) => Vector3.Normalize(Vector3.Lerp(a, b, k) + new Vector3(0, 1e-6f, 0));
        static Vector3? Opt(Vector3? a, Vector3? b, float k) => a is { } x && b is { } y ? Vector3.Lerp(x, y, k) : b;
        return new Subject(Vector3.Lerp(Face, target.Face, k), Dir(Forward, target.Forward, k), Dir(Up, target.Up, k),
                           Scale + (target.Scale - Scale) * k)
        {
            Pelvis = Opt(Pelvis, target.Pelvis, k), Feet = Opt(Feet, target.Feet, k), Side = target.Side ?? Side,
            Body = Body > 0 && target.Body > 0 ? Body + (target.Body - Body) * k : target.Body,
        };
    }
    public Vector3 Center { get; init; } = Face;
    public float Reach { get; init; } = FaceReach * Scale;
    public float DistanceScale { get; init; } = 1f;

    public const float FaceReach = 0.15f;
}

/// <summary>打光范围：脸（头像、特写）、半身（腰以上）、全身。</summary>
public enum LightFraming
{
    Face,
    Half,
    Full,
}

/// <summary>全局微调：整体亮度、冷暖（色温加减）、灯距倍数、补光倍数（只乘在补光上，见 LightRigs.IsFill；自动调亮度按场景光算）。</summary>
public readonly record struct RigTweaks(float Brightness, float Warmth, float Distance, float Fill = 1f)
{
    public static RigTweaks Default => new(1f, 0f, 1f, 1f);
}

public static class LightRigs
{
    /// <summary>主光亮度 1 时的颜色幅度。Brio 新建灯默认 20，游戏里实测这几套方案用 20 偏亮，取一半。</summary>
    public const float BaseBrightness = 10f;

    private static readonly LightRig[] BuiltinRigs =
    [
        new("loop", "环形光", "最常用的自然人像：主光略偏一侧，鼻子下有一小块阴影",
        [
            new("主光", LightKind.Spot, 35, 25, 1.8f, 5200, 1.0f, 50, 15, Shadows: true),
            new("补光", LightKind.Point, -45, 5, 2.2f, 5600, 0.3f),
            new("轮廓光", LightKind.Spot, 155, 35, 1.8f, 6000, 0.7f, 35, 10),
        ]),
        new("rembrandt", "伦勃朗光", "主光更偏更高，暗侧脸颊留一个光三角，有油画感",
        [
            new("主光", LightKind.Spot, 50, 40, 1.8f, 4800, 1.1f, 45, 12, Shadows: true),
            new("补光", LightKind.Point, -50, 0, 2.5f, 5200, 0.12f),
            new("轮廓光", LightKind.Spot, 160, 40, 2.0f, 5500, 0.4f, 35, 10),
        ]),
        new("butterfly", "蝴蝶光", "正面高处打下来，下面再补一点，脸干净、显精致（美妆、写真）",
        [
            new("主光", LightKind.Spot, 0, 45, 1.6f, 5600, 1.0f, 55, 20, Shadows: true),
            new("下补光", LightKind.Flat, 0, -25, 1.4f, 5600, 0.35f, 60, 25),
            new("轮廓光", LightKind.Point, 180, 30, 1.5f, 6000, 0.4f),
        ]),
        new("split", "分割光", "光从正侧面来，半边脸亮半边暗，冷峻、有张力",
        [
            new("主光", LightKind.Spot, 90, 5, 1.6f, 5000, 1.0f, 40, 8, Shadows: true),
            new("轮廓光", LightKind.Spot, -150, 25, 1.8f, 6500, 0.5f, 30, 8),
        ]),
        new("highkey", "高调柔光", "大面积柔光四面包住，几乎没有阴影，明亮清新",
        [
            new("主光", LightKind.Flat, 15, 15, 2.0f, 6000, 0.9f, 70, 30),
            new("左补光", LightKind.Flat, -60, 10, 2.0f, 6000, 0.5f, 70, 30),
            new("右补光", LightKind.Flat, 75, 10, 2.0f, 6000, 0.45f, 70, 30),
            new("轮廓光", LightKind.Point, 180, 40, 1.6f, 6500, 0.6f),
        ]),
        new("lowkey", "低调戏剧", "一盏窄光从侧上方打下，其余沉在暗里，加一道冷轮廓",
        [
            new("主光", LightKind.Spot, 70, 45, 1.8f, 4500, 1.2f, 30, 6, Shadows: true),
            new("轮廓光", LightKind.Spot, -160, 30, 1.8f, 6000, 0.8f, 25, 6),
        ]),
        new("golden", "黄昏暖光", "低角度暖色主光加冷色补光和暖轮廓，像傍晚的太阳",
        [
            new("主光", LightKind.Spot, 65, 10, 2.2f, 2800, 1.2f, 55, 25, Shadows: true),
            new("冷补光", LightKind.Point, -60, 15, 2.5f, 9000, 0.3f),
            new("暖轮廓光", LightKind.Spot, 150, 15, 2.0f, 2600, 0.9f, 40, 15),
        ]),
        new("moon", "月光", "冷蓝色的高处主光和明亮的冷轮廓，安静的夜景",
        [
            new("主光", LightKind.Spot, -55, 50, 2.2f, 9500, 0.6f, 45, 20, Shadows: true),
            new("轮廓光", LightKind.Spot, 160, 35, 2.0f, 11000, 1.0f, 35, 10),
            new("环境光", LightKind.Point, 0, 0, 3.0f, 9000, 0.12f),
        ]),
        new("neon", "霓虹双色", "两侧一洋红一青色，赛博朋克、夜店感",
        [
            new("洋红", LightKind.Point, 80, 5, 1.2f, Power: 0.9f, Rgb: [1f, 0.15f, 0.75f]),
            new("青色", LightKind.Point, -80, 5, 1.2f, Power: 0.9f, Rgb: [0.1f, 0.85f, 1f]),
            new("正面弱光", LightKind.Point, 0, 10, 2.5f, 6500, 0.15f),
        ]),
        new("backlight", "逆光", "两盏灯从背后勾出轮廓，正面只留一点，剪影感",
        [
            new("左轮廓光", LightKind.Spot, 140, 30, 1.8f, 5500, 1.2f, 40, 10),
            new("右轮廓光", LightKind.Spot, -140, 30, 1.8f, 5500, 1.2f, 40, 10),
            new("正面补光", LightKind.Flat, 0, 5, 2.5f, 5500, 0.2f, 60, 25),
        ]),
        new("tubes", "霓虹灯管", "两侧各一根竖着的彩色灯管，脸上一边洋红一边青色的长条光，眼睛里两道竖线反光",
        [
            new("洋红灯管", LightKind.Line, 75, 0, 0.9f, Power: 0.8f, Rgb: [1f, 0.15f, 0.75f], Length: 1.4f, Roll: 90f),
            new("青色灯管", LightKind.Line, -75, 0, 0.9f, Power: 0.8f, Rgb: [0.1f, 0.85f, 1f], Length: 1.4f, Roll: 90f),
            new("正面弱光", LightKind.Point, 0, 10, 2.5f, 6500, 0.12f, Specular: false),
        ]),
        new("candle", "烛光", "低处一盏近距离暖光，衰减快，远处一点暖色环境，火苗轻轻跳动",
        [
            new("烛光", LightKind.Point, 25, -15, 0.7f, 1900, 0.8f, Falloff: 2f, Effect: LightEffect.Flicker, EffectAmount: 0.3f),
            new("暖环境光", LightKind.Point, -70, 20, 3.0f, 2400, 0.15f),
        ]),

        // —— 人像（经典布光，出处见「UI易用性与灯光预设方案」5.3）——
        new("short", "短光", "主光打在离镜头远的那半边脸，靠近镜头的半边暗下去，脸显瘦、有立体感",
        [
            new("主光", LightKind.Spot, 40, 18, 1.8f, 5600, 1.0f, 55, 25, Shadows: true),
            new("补光", LightKind.Point, -45, 0, 2.2f, 5600, 0.25f),
        ]),
        new("broad", "宽光", "主光打在靠近镜头的那半边脸，亮面大，脸显得饱满、温和",
        [
            new("主光", LightKind.Spot, -40, 18, 1.8f, 5600, 1.0f, 55, 25, Shadows: true),
            new("补光", LightKind.Point, 45, 0, 2.2f, 5600, 0.25f),
        ]),
        new("clamshell", "蚌壳光", "正面高处一盏柔光，下巴下面一盏面光往上补，像贝壳上下合拢；皮肤干净、眼睛里两点反光（美妆、头像）",
        [
            new("主光", LightKind.Spot, 0, 45, 1.2f, 5600, 1.0f, 60, 30, Shadows: true),
            new("下补光", LightKind.Flat, 0, -35, 0.8f, 5600, 0.35f, 60, 30),
        ]),
        new("threepoint", "三点光", "最标准的三盏灯：主光、对侧补光（一半亮）、背后的轮廓光（一半亮）",
        [
            new("主光", LightKind.Spot, -26, 45, 1.8f, 5600, 1.0f, 50, 15, Shadows: true),
            new("补光", LightKind.Point, 45, 45, 2.2f, 5600, 0.5f),
            new("轮廓光", LightKind.Spot, 125, 45, 1.8f, 6000, 0.5f, 35, 10),
        ]),
        new("studio", "影棚均匀", "六块面光从四面和头顶包住，几乎没有阴影，衣服的颜色、细节看得最清楚（展示服装、幻化）",
        [
            new("正面", LightKind.Flat, -2, 20, 2.5f, 6000, 0.2f, 80, 40),
            new("左前", LightKind.Flat, -63, 31, 2.5f, 6000, 0.22f, 80, 40),
            new("左后", LightKind.Flat, -117, 39, 2.5f, 6000, 0.22f, 80, 40),
            new("右侧", LightKind.Flat, 97, 30, 2.5f, 6000, 0.08f, 80, 40),
            new("背后", LightKind.Flat, 166, 32, 2.5f, 6000, 0.09f, 80, 40),
            new("顶光", LightKind.Flat, 0, 85, 2.5f, 6000, 0.45f, 80, 40),
        ]),
        new("softfront", "柔和正面", "一盏很软的主光从斜上方照，再加一层均匀的环境光；简单、讨喜",
        [
            new("主光", LightKind.Spot, -27, 42, 1.8f, 5600, 1.0f, 60, 60, Shadows: true),
            new("环境光", LightKind.Point, 0, 0, 3.0f, 6000, 0.33f, Specular: false),
        ]),
        new("dualrim", "双侧轮廓", "两根竖灯管在身后两侧勾出亮边，正面只留一点光，人从背景里跳出来",
        [
            new("左轮廓灯管", LightKind.Line, 135, 25, 1.5f, 6000, 1.2f, Length: 1.4f, Roll: 90f),
            new("右轮廓灯管", LightKind.Line, -135, 25, 1.5f, 6000, 1.2f, Length: 1.4f, Roll: 90f),
            new("正面弱光", LightKind.Point, 0, 10, 2.5f, 5600, 0.2f),
        ]),
        new("idphoto", "证件照", "左右两块面光平平地照、几乎没有阴影，背后再照亮背景；干净的头像",
        [
            new("左面光", LightKind.Flat, -35, 20, 1.8f, 5600, 0.7f, 70, 30),
            new("右面光", LightKind.Flat, 35, 20, 1.8f, 5600, 0.7f, 70, 30),
            new("背景光", LightKind.Point, 180, 10, 2.5f, 6000, 0.4f, Decay: LightDecay.Linear),
        ]),

        // —— 电影感 ——
        new("noir", "黑色电影", "一盏硬光透过百叶窗打在脸上，一条条影子，几乎不补光；侦探片的味道",
        [
            new("主光", LightKind.Spot, 60, 35, 2.5f, 3200, 1.2f, 45, 0, Shadows: true, Gobo: Gobo("竖条百叶")),
            new("补光", LightKind.Point, -45, 0, 2.5f, 4000, 0.12f),
        ]),
        new("tealorange", "青橙", "暖橙色主光、身后另一侧一盏青色光，电影海报最常见的冷暖对比",
        [
            new("暖主光", LightKind.Spot, 45, 20, 1.8f, 3000, 1.0f, 50, 20, Shadows: true),
            new("青色侧逆光", LightKind.Spot, -120, 20, 1.8f, Power: 0.5f, SpotAngle: 40, Softness: 15, Rgb: [0.24f, 0.67f, 0.75f]),
        ]),
        new("horror", "恐怖底光", "一盏偏绿的光从下巴底下往上照，没有补光；鬼故事、手电筒照脸",
        [
            new("底光", LightKind.Point, 0, -50, 0.8f, Power: 0.8f, Rgb: [0.75f, 1f, 0.7f]),
        ]),
        new("bluehour", "蓝调时刻", "日落后的天空：头顶一大片很软的蓝光，背后残留一点暖色的余晖",
        [
            new("天光", LightKind.Flat, 0, 45, 2.5f, 12000, 0.5f, 80, 40),
            new("余晖", LightKind.Spot, 180, 0, 2.0f, 2500, 0.3f, 40, 15),
        ]),
        new("overcast", "阴天", "头顶一大片均匀的白光，阴影很淡，安静、平和",
        [
            new("天光", LightKind.Flat, 0, 65, 2.5f, 6500, 1.0f, 80, 40),
            new("补光", LightKind.Flat, 0, 0, 2.5f, 6500, 0.6f, 80, 40),
        ]),
        new("screen", "屏幕光", "脸前面一块冷白的屏幕光，轻轻闪动，旁边一盏暖色台灯；深夜对着电脑、看电视",
        [
            new("屏幕", LightKind.Flat, 0, 0, 0.5f, 8000, 0.7f, 60, 20, Effect: LightEffect.Flicker, EffectAmount: 0.15f),
            new("台灯", LightKind.Point, -90, 10, 1.2f, 2700, 0.3f),
        ]),
        new("concert", "演唱会", "一盏正面的硬追光，身后两盏洋红和蓝色的灯从高处打下来",
        [
            new("面光", LightKind.Spot, 35, 40, 3.0f, 3200, 1.0f, 25, 5, Shadows: true),
            new("洋红逆光", LightKind.Spot, 150, 55, 1.5f, Power: 1.0f, SpotAngle: 20, Softness: 5, Rgb: [1f, 0.15f, 0.75f]),
            new("蓝色逆光", LightKind.Spot, -150, 55, 1.5f, Power: 1.0f, SpotAngle: 20, Softness: 5, Rgb: [0.2f, 0.35f, 1f]),
        ]),
        new("mccandless", "冷暖双前光", "舞台上的经典打法：左右前方各一盏，一暖一冷，脸上两种颜色自然过渡",
        [
            new("暖光", LightKind.Spot, 45, 45, 2.2f, 3000, 0.8f, 45, 15, Shadows: true),
            new("冷光", LightKind.Spot, -45, 45, 2.2f, 7000, 0.8f, 45, 15),
        ]),
        new("fireice", "冰与火", "一边橙红的火光、一边冰蓝的光，半边脸一种颜色",
        [
            new("火光", LightKind.Spot, 90, 5, 1.6f, Power: 1.0f, SpotAngle: 40, Softness: 8, Shadows: true, Rgb: [1f, 0.45f, 0.1f]),
            new("冰光", LightKind.Spot, -90, 5, 1.6f, Power: 1.0f, SpotAngle: 40, Softness: 8, Rgb: [0.35f, 0.7f, 1f]),
        ]),
        new("spotlight", "舞台追光", "只有一束窄窄的硬光从高处罩住人，其他全黑",
        [
            new("追光", LightKind.Spot, 0, 50, 3.0f, 5600, 1.1f, 15, 2, Shadows: true),
        ]),

        // —— 情景 ——
        new("sunsetblinds", "夕阳百叶", "很低的橙色夕阳穿过百叶窗，一条条光影，亮度随云层缓缓起伏；另一侧一点天空的冷光",
        [
            new("夕阳", LightKind.Spot, 70, 5, 3.0f, 2200, 1.3f, 50, 5, Shadows: true, Gobo: Gobo("竖条百叶"),
                GoboFx: new GoboFx(BlockOutside: true), Effect: LightEffect.Pulse, EffectSpeed: 0.15f, EffectAmount: 0.2f),
            new("天光", LightKind.Point, -60, 30, 2.5f, 9000, 0.15f),
        ]),
        new("campfire", "冒险者篝火", "下方一堆跳动的篝火照亮脸，背后一点冷冷的月光",
        [
            new("篝火", LightKind.Point, 40, -25, 1.0f, 1800, 1.0f, Effect: LightEffect.Flicker, EffectAmount: 0.4f, Decay: LightDecay.Cubic),
            new("月光", LightKind.Spot, 160, 35, 2.0f, 9500, 0.2f, 40, 15),
        ]),
        new("aether", "以太之光", "脚下水晶、魔法阵发出青色的光，一明一暗；头顶洒下云雾一样的青色光斑，身后一道紫色轮廓",
        [
            new("以太底光", LightKind.Point, 0, -45, 0.6f, Power: 0.9f, Rgb: [0.35f, 0.86f, 1f], Effect: LightEffect.Pulse, EffectSpeed: 0.6f, EffectAmount: 0.4f),
            new("光点", LightKind.Spot, 0, 70, 2.5f, Power: 0.4f, SpotAngle: 60, Softness: 20, Rgb: [0.35f, 0.86f, 1f], Gobo: Gobo("云影"),
                GoboFx: new GoboFx(Position: 0.51f, Size: 1.49f, Tile: true, BlockOutside: true)),
            new("紫色轮廓", LightKind.Spot, -150, 30, 1.8f, Power: 0.4f, SpotAngle: 35, Softness: 10, Rgb: [0.6f, 0.3f, 1f]),
        ]),
        new("tavern", "酒馆暖光", "身边一盏暖黄的油灯只照亮近处，远处一扇冷色的窗",
        [
            new("油灯", LightKind.Point, 60, 10, 0.8f, 2700, 1.0f, Decay: LightDecay.Cubic),
            new("窗光", LightKind.Flat, -120, 20, 2.5f, 6500, 0.3f, 60, 25),
        ]),
        new("rainneon", "雨夜霓虹街", "两侧洋红和青色的霓虹灯管（青色那根接触不良、时不时闪一下），头顶一层带水纹的冷光，像湿漉漉的街面反光",
        [
            new("洋红灯管", LightKind.Line, 75, 0, 0.9f, Power: 0.7f, Rgb: [1f, 0.15f, 0.75f], Length: 1.4f, Roll: 90f),
            new("青色灯管", LightKind.Line, -75, 0, 0.9f, Power: 0.7f, Rgb: [0.1f, 0.85f, 1f], Length: 1.4f, Roll: 90f,
                Effect: LightEffect.Flicker, EffectSpeed: 0.6f, EffectAmount: 0.35f),
            new("水光", LightKind.Spot, 0, 70, 2.5f, Power: 0.3f, SpotAngle: 70, Softness: 20, Rgb: [0.5f, 0.75f, 1f], Gobo: Gobo("水波焦散"),
                GoboFx: new GoboFx(Size: 0.8f, Tile: true)),
        ]),
        new("snow", "雪原反光", "冷白的阳光，加上雪地从下面反上来的光，下巴、眼窝都很亮",
        [
            new("阳光", LightKind.Flat, 30, 35, 2.0f, 7000, 1.0f, 60, 15, Shadows: true),
            new("雪地反光", LightKind.Flat, 0, -40, 1.5f, 8000, 0.5f, 80, 40),
        ]),
        new("aurora", "极光夜", "身后高处一片绿紫之间慢慢变色的极光，正面一点冷冷的月光",
        [
            new("极光", LightKind.Flat, 180, 60, 2.0f, Power: 0.6f, SpotAngle: 80, Softness: 40, Rgb: [0.3f, 1f, 0.6f],
                Effect: LightEffect.Hue, EffectSpeed: 0.3f, EffectAmount: 0.6f),
            new("月光", LightKind.Point, 0, 10, 2.5f, 8000, 0.2f),
        ]),
        new("starry", "星空投影", "头顶投下一片星光，微微明灭；一点冷色补光",
        [
            new("星光", LightKind.Spot, 0, 75, 3.0f, 9000, 0.7f, 80, 15, Gobo: Gobo("星光"),
                GoboFx: new GoboFx(BlockOutside: true), Effect: LightEffect.Pulse, EffectSpeed: 0.4f, EffectAmount: 0.3f),
            new("补光", LightKind.Point, 0, 0, 2.5f, 9500, 0.15f),
        ]),
        new("forest", "林荫小道", "阳光穿过树叶落下一块块光斑，风吹过时明暗轻轻跳动；周围一点绿色的环境光",
        [
            new("树影阳光", LightKind.Spot, 50, 55, 2.5f, 5600, 1.0f, 60, 15, Shadows: true, Gobo: Gobo("林间光斑"),
                GoboFx: new GoboFx(BlockOutside: true), Effect: LightEffect.Flicker, EffectSpeed: 0.3f, EffectAmount: 0.15f),
            new("绿色环境光", LightKind.Point, -60, 0, 2.5f, Power: 0.2f, Rgb: [0.6f, 1f, 0.6f]),
        ]),
        new("pool", "泳池边", "头顶水面的波光映在身上，一明一暗地荡漾，侧面一盏暖色的阳光",
        [
            new("水面波光", LightKind.Spot, 0, 70, 2.5f, Power: 0.7f, SpotAngle: 70, Softness: 15, Rgb: [0.7f, 0.95f, 1f], Gobo: Gobo("水波焦散"),
                GoboFx: new GoboFx(Size: 1.0f, Tile: true), Effect: LightEffect.Pulse, EffectSpeed: 0.8f, EffectAmount: 0.25f),
            new("阳光", LightKind.Spot, 45, 25, 1.8f, 3800, 0.8f, 50, 15, Shadows: true),
        ]),
        new("train", "行驶的车窗", "暖色的光透过一排小窗从侧面照进来，窗外的灯一盏盏掠过、光一阵阵明暗（列车、飞空艇）；窗外一点冷光",
        [
            new("车窗光", LightKind.Flat, 80, 10, 2.0f, 3200, 1.0f, 60, 10, Shadows: true, Gobo: Gobo("一排小窗"),
                GoboFx: new GoboFx(BlockOutside: true), Effect: LightEffect.Pulse, EffectSpeed: 1.6f, EffectAmount: 0.5f),
            new("窗外冷光", LightKind.Point, -60, 10, 2.5f, 9000, 0.2f),
        ]),
        new("cathedral", "教堂彩窗", "高处的彩绘玻璃长窗把彩色的光斜斜地投在身上",
        [
            new("彩窗光", LightKind.Spot, 60, 55, 3.0f, 5600, 1.0f, 45, 10, Shadows: true,
                Gobo: "bgcommon/hou/indoor/general/0591/texture/fun_b0_m0591_0a_i.tex",   // 家具：仿制彩绘玻璃窗
                GoboFx: new GoboFx(Position: 0.5f, Size: 1.92f, BlockOutside: true)),
            new("补光", LightKind.Point, -45, 5, 2.5f, 9000, 0.15f),
        ]),
        new("dream", "梦境粉彩", "粉、薄荷绿、淡紫三块柔光从三个方向包住，明亮、低反差，颜色轻轻变化",
        [
            new("粉色", LightKind.Flat, 0, 10, 2.2f, Power: 0.5f, SpotAngle: 80, Softness: 40, Rgb: [1f, 0.75f, 0.85f],
                Effect: LightEffect.Hue, EffectSpeed: 0.2f, EffectAmount: 0.3f),
            new("薄荷绿", LightKind.Flat, 120, 20, 2.2f, Power: 0.4f, SpotAngle: 80, Softness: 40, Rgb: [0.7f, 1f, 0.85f]),
            new("淡紫", LightKind.Flat, -120, 20, 2.2f, Power: 0.4f, SpotAngle: 80, Softness: 40, Rgb: [0.8f, 0.7f, 1f]),
        ]),
        // 下面三套用到交替频闪 / 闪电：要轮流亮的两盏挨着放（编号相邻的两盏正好错开半个周期，见 StrobeWave）；
        // 警灯两盏放在 ±110°（侧后方），不算补光（IsFill），红蓝一样亮
        new("police", "警灯", "身后两侧一红一蓝两盏灯轮流快闪，像停在旁边的警车；正面一点冷光看得清脸。注意：有快速闪光，对闪光敏感的人慎用",
        [
            new("红色警灯", LightKind.Point, 110, 15, 1.4f, Power: 1.2f, Rgb: [1f, 0.08f, 0.05f],
                Effect: LightEffect.Strobe, EffectSpeed: 1.2f, EffectAmount: 1f),
            new("蓝色警灯", LightKind.Point, -110, 15, 1.4f, Power: 1.2f, Rgb: [0.1f, 0.25f, 1f],
                Effect: LightEffect.Strobe, EffectSpeed: 1.2f, EffectAmount: 1f),
            new("正面弱光", LightKind.Point, 0, 10, 2.5f, 7000, 0.12f, Specular: false),
        ]),
        new("storm", "雷暴", "四周一片暗蓝，隔几秒天边一阵冷白的闪电，连闪几下照亮全身、投出清楚的影子。注意：有快速闪光，对闪光敏感的人慎用",
        [
            new("闪电", LightKind.Spot, 120, 55, 3.0f, Power: 1.6f, SpotAngle: 70, Softness: 10, Shadows: true, Rgb: [0.8f, 0.88f, 1f],
                Effect: LightEffect.Lightning, EffectAmount: 1f),
            new("暗蓝环境光", LightKind.Point, -40, 20, 2.5f, Power: 0.2f, Rgb: [0.25f, 0.35f, 0.7f], Specular: false),
        ]),
        new("disco", "迪斯科", "头顶一盏投满光点的灯绕着人转，两侧洋红和青色的灯轮流快闪，身后一盏灯不停变色。注意：有快速闪光，对闪光敏感的人慎用",
        [
            new("光点", LightKind.Spot, 0, 70, 2.5f, 6500, 0.7f, 70, 15, Gobo: Gobo("光点阵"),
                GoboFx: new GoboFx(Tile: true, BlockOutside: true), Effect: LightEffect.Orbit, EffectSpeed: 1f, EffectAmount: 0.3f),
            new("洋红频闪", LightKind.Point, 60, 20, 1.5f, Power: 0.9f, Rgb: [1f, 0.15f, 0.75f],
                Effect: LightEffect.Strobe, EffectSpeed: 1.5f, EffectAmount: 0.9f),
            new("青色频闪", LightKind.Point, -60, 20, 1.5f, Power: 0.9f, Rgb: [0.1f, 0.85f, 1f],
                Effect: LightEffect.Strobe, EffectSpeed: 1.5f, EffectAmount: 0.9f),
            new("彩色逆光", LightKind.Spot, 180, 40, 1.8f, Power: 0.8f, SpotAngle: 35, Softness: 10, Rgb: [1f, 0.3f, 0.3f],
                Effect: LightEffect.Hue, EffectSpeed: 0.8f, EffectAmount: 1f),
        ]),

        // —— 实验：演示「添加灯 → 灯具」里新灯具的用法。灯名就是灯具名，说明里写「试试」改哪个参数，给用户当起点 ——
        new("x_tube", "灯管眼神光", "主光换成一根横着的灯管：脸上一道长条高光，眼睛里一道横线反光。"
                                    + "试试：选中「灯管」，在「光的形状」里把旋转改成 90°（竖起来）、把长度拉长，看反光怎么变",
        [
            new("灯管", LightKind.Line, 30, 20, 1.2f, 5600, 0.6f, Length: 1.2f),
            new("补光", LightKind.Point, -45, 0, 2.2f, 5600, 0.2f),
        ]),
        new("x_softbox", "柔光箱对比硬光", "柔光箱当主光（阴影边缘很软），背后一盏硬光聚光灯勾出锐利的亮边，一软一硬放在一起对比。"
                                          + "试试：把柔光箱的「边缘柔和」拉到 0，看脸上的阴影怎么变硬",
        [
            new("柔光箱", LightKind.Flat, 35, 25, 1.6f, 5600, 1.0f, 75, 35, Shadows: true),
            new("聚光灯", LightKind.Spot, 150, 35, 2.5f, 6000, 0.6f, 25, 2),
        ]),
        new("x_beautydish", "雷达罩与灯管", "正前上方的雷达罩打出干净又立体的脸，身后两根竖灯管勾边，时尚大片常见。"
                                          + "试试：给两根灯管换上「自选颜色」，或把雷达罩往一侧挪（拖方向球）",
        [
            new("雷达罩", LightKind.Spot, 0, 35, 1.3f, 5600, 1.0f, 50, 18, Shadows: true),
            new("灯管", LightKind.Line, 140, 15, 1.4f, 6000, 0.35f, Length: 1.4f, Roll: 90f),
            new("灯管 2", LightKind.Line, -140, 15, 1.4f, 6000, 0.35f, Length: 1.4f, Roll: 90f),
        ]),
        new("x_projector", "聚光灯投图案", "硬光聚光灯的边缘最清楚，挂上遮罩片投出的图案也最锐利。"
                                          + "试试：在「图案」里换一张遮罩片，或调「虚化」让图案变柔",
        [
            new("聚光灯", LightKind.Spot, 30, 40, 2.5f, 5200, 1.1f, 35, 2, Shadows: true, Gobo: Gobo("十字窗")),
            new("补光", LightKind.Point, -45, 0, 2.5f, 6500, 0.15f),
        ]),
        new("x_window", "窗光进屋", "窗光是一大片斜着射进来的面光，线性衰减让身后的墙也被照亮；挂上窗框遮罩片、开着「场景也挡光」，墙和家具会挡出影子。"
                                      + "试试：在「光的形状」里调「光斑倾斜」把窗格拉长",
        [
            new("窗光", LightKind.Flat, 60, 35, 2.5f, 6000, 0.9f, 70, 15, Shadows: true, Gobo: Gobo("十字窗"),
                Decay: LightDecay.Linear, SkewX: 20f, SceneShadows: true),
            new("天光", LightKind.Point, -50, 20, 2.5f, 8000, 0.15f, Specular: false),
        ]),
        new("x_practical", "实用灯夜读", "实用灯（台灯、灯笼）用立方衰减，只照亮身边、远处很快暗下去；窗外一点冷光。"
                                        + "试试：把实用灯的「距离」调近 / 调远看亮的范围，或把「照多远」换成平方对比",
        [
            new("实用灯", LightKind.Point, 60, 0, 0.8f, 2700, 0.7f, Decay: LightDecay.Cubic),
            new("窗光", LightKind.Flat, -120, 30, 2.5f, 9500, 0.25f, 70, 30, Decay: LightDecay.Linear, Specular: false),
        ]),
        new("x_kit", "灯具全家福", "几种灯具放在一起：柔光箱当主光、竖灯管当轮廓、实用灯加一点暖色点缀。"
                                  + "试试：逐盏点眼睛图标关掉，看每盏灯起什么作用，再换成你喜欢的灯具",
        [
            new("柔光箱", LightKind.Flat, 35, 25, 1.6f, 5600, 0.9f, 75, 35, Shadows: true),
            new("灯管", LightKind.Line, -140, 15, 1.4f, 6000, 0.4f, Length: 1.4f, Roll: 90f),
            new("实用灯", LightKind.Point, 70, -10, 0.8f, 2700, 0.35f, Decay: LightDecay.Cubic),
        ]),
    ];

    /// <summary>内置方案（都用按身体大小的新算法）。</summary>
    public static readonly LightRig[] Builtin = [.. BuiltinRigs.Select(r => r with { Sizing = 1 })];

    /// <summary>
    /// 「添加灯」的预设：常见的单盏灯，加进正在调的那一套（多人时跟着「调哪一套」走）。
    /// 方位正值偏向主光那一侧（脸转过去的一侧），负值是另一侧。
    /// </summary>
    public static readonly LightPreset[] Presets =
    [
        new("主光", "主要的照明：斜前上方一盏带投影的聚光，决定脸的明暗",
            new("主光", LightKind.Spot, 35, 25, 1.8f, 5200, 1.0f, 50, 15, Shadows: true)),
        new("补光", "主光对侧的弱光，把暗部提亮一点（光比变小）",
            new("补光", LightKind.Point, -45, 5, 2.2f, 5600, 0.3f)),
        new("轮廓光（主光侧）", "从背后斜上方勾出头发、肩膀的亮边，和背景分开",
            new("轮廓光", LightKind.Spot, 150, 35, 1.8f, 6000, 0.8f, 35, 10)),
        new("轮廓光（暗侧）", "从另一侧背后勾亮边，暗的那半边脸也有轮廓",
            new("轮廓光", LightKind.Spot, -150, 35, 1.8f, 6000, 0.8f, 35, 10)),
        new("头发光", "正后方高处往下照，头顶和头发发亮",
            new("头发光", LightKind.Spot, 180, 65, 1.6f, 5800, 0.6f, 35, 12)),
        new("侧光", "侧后方一道窄光，刷亮脸颊和下颌的边（kicker）",
            new("侧光", LightKind.Spot, 110, 15, 1.8f, 5600, 0.6f, 30, 8)),
        new("顶光", "正上方往下照，眼窝、颧骨下有阴影，压抑或聚光灯感",
            new("顶光", LightKind.Spot, 0, 80, 1.8f, 5500, 0.8f, 45, 20, Shadows: true)),
        new("底光", "从下往上的柔光：补下巴阴影；调亮了就是恐怖片效果",
            new("底光", LightKind.Flat, 0, -30, 1.4f, 5600, 0.3f, 60, 25)),
        new("眼神光", "镜头旁边很近、很弱的一点光，眼睛里多一个亮点",
            new("眼神光", LightKind.Point, 5, 8, 0.9f, 6500, 0.1f)),
        new("背景光", "在人身后、灯头朝外，照亮身后的墙或地面",
            new("背景光", LightKind.Spot, 180, 15, 0.6f, 5500, 0.6f, 80, 30, AimYaw: 180)),
        new("环境光", "远处一盏很弱的点光，整体提一点亮度",
            new("环境光", LightKind.Point, 0, 0, 3.0f, 6500, 0.15f)),
        new("彩色点缀", "侧面一盏彩色点光（默认洋红，颜色可改成霓虹、魔法光）",
            new("彩色点缀", LightKind.Point, 90, 10, 1.2f, Power: 0.7f, Rgb: [1f, 0.15f, 0.75f])),
        // 灯具（FirstFixture 起）：按真实器材的样子配好种类、软硬、衰减
        new(FirstFixture, "一根横着的 LED 灯管：光沿着管子铺开，脸上一道长条高光，眼睛里一道横线反光（种类里改旋转可竖起来）",
            new("灯管", LightKind.Line, 30, 20, 1.2f, 5600, 0.8f, Length: 1.2f)),
        new("柔光箱", "一大块方形柔光：阴影边缘很软，皮肤干净，人像最常用的主光",
            new("柔光箱", LightKind.Flat, 35, 25, 1.6f, 5600, 1.0f, 75, 35, Shadows: true)),
        new("雷达罩", "正前上方一盏中等软硬的光：比柔光箱立体、比裸灯柔和，美妆、时尚照",
            new("雷达罩", LightKind.Spot, 0, 35, 1.3f, 5600, 1.0f, 50, 18, Shadows: true)),
        new("硬光聚光灯", "边缘很硬的一圈光斑和清楚的影子，舞台追光；配遮罩片投图案最清楚",
            new("聚光灯", LightKind.Spot, 30, 40, 2.5f, 5200, 1.2f, 25, 2, Shadows: true)),
        new("窗光", "斜上方一大片面光，衰减慢（后面的墙、旁边的人也照到），斜切成斜射进来的样子；配窗框遮罩片更像",
            new("窗光", LightKind.Flat, 60, 35, 2.5f, 6000, 0.9f, 70, 15, Shadows: true, Decay: LightDecay.Linear, SkewX: 20f)),
        new("实用灯", "画面里的台灯、灯笼：近处一盏暖光，衰减很快，只照亮身边",
            new("实用灯", LightKind.Point, 60, 0, 0.8f, 2700, 0.7f, Decay: LightDecay.Cubic)),
    ];

    /// <summary>「添加灯」菜单里灯具（柔光箱、灯管这些按器材配好的灯）从哪一个开始，菜单在它前面画分隔线。</summary>
    public const string FirstFixture = "灯管";

    public const string PhotoRigId = "photo";

    /// <summary>灯光窗口方案页签的顺序（自己存的方案都在「我的」）。</summary>
    public static readonly string[] Categories = ["人像", "电影感", "情景", "实验", "我的"];

    /// <summary>方案属于哪个页签。</summary>
    public static string CategoryOf(LightRig rig) => rig.Custom ? "我的" : rig.Id switch
    {
        "lowkey" or "backlight" or "neon" or "tubes" or "noir" or "tealorange" or "horror" or "bluehour" or "overcast"
            or "screen" or "concert" or "mccandless" or "fireice" or "spotlight" => "电影感",
        "golden" or "moon" or "candle" or "sunsetblinds" or "campfire" or "aether" or "tavern" or "rainneon" or "snow"
            or "aurora" or "starry" or "forest" or "pool" or "train" or "cathedral" or "dream"
            or "police" or "storm" or "disco" => "情景",
        _ when rig.Id.StartsWith("x_", StringComparison.Ordinal) => "实验",
        _ => "人像",
    };

    /// <summary>按名字取内置遮罩片的贴图路径（方案里用）。</summary>
    private static string Gobo(string name) => Gobos.All.First(g => g.Name == name).Path;

    public const string ManualRigId = "manual";

    /// <summary>灯名在界面上的样子：翻译；同名加的第二盏起带编号（「轮廓光 2」），编号前面照样翻译。</summary>
    public static string DisplayName(string name)
    {
        var space = name.LastIndexOf(' ');
        return space > 0 && int.TryParse(name.AsSpan(space + 1), out _) ? Loc.T(name[..space]) + name[space..] : Loc.T(name);
    }

    /// <summary>
    /// 照片同款：按照片估出的灯（backend lighting.py）搭一套方案。主光用带投影的聚光，软硬按估出的柔和度；
    /// 估出第二盏时照样加上（在背后的叫轮廓光）；照片里的环境光换成主光对侧的一盏补光，颜色见 FillColor；
    /// 背景不暗时加一盏从人背后朝外照的背景光，颜色用照片背景的颜色（照片配色）。
    /// 光比接近 1:1 时方向不可信，换成正面的大面积柔光。距离照片里看不出来，用常见的摆法。
    /// </summary>
    public static LightRig FromPhoto(PhotoLighting photo)
    {
        var lights = photo.Lights ?? [];
        var specs = new List<LightSpec>();
        var flat = photo.Flat || lights.Length == 0;
        if (flat)
        {
            var color = lights.Length > 0 ? lights[0].Color : null;
            specs.Add(Colored(new("柔光", LightKind.Flat, 0, 15, 2.0f, 5500, 0.9f, 70, 30), color));
            specs.Add(Colored(new("补光", LightKind.Point, -50, 5, 2.4f, 5500, 0.3f), FillColor(photo) ?? color, vivid: true));
        }
        else
        {
            var key = lights[0];
            specs.Add(Colored(new("主光", LightKind.Spot, key.Azimuth, Math.Clamp(key.Elevation, -60f, 85f), 1.8f, 5500, 1f,
                                  50, 8 + Math.Clamp(key.Softness, 0f, 1.5f) * 20, Shadows: true), key.Color));
            foreach (var l in lights.Skip(1))
                specs.Add(Colored(new(MathF.Abs(l.Azimuth) > 110 ? "轮廓光" : "第二盏灯", LightKind.Spot, l.Azimuth,
                                      Math.Clamp(l.Elevation, -60f, 85f), 1.8f, 5500, Math.Clamp(l.Power, 0.15f, 1.5f), 40,
                                      8 + Math.Clamp(l.Softness, 0f, 1.5f) * 20), l.Color, vivid: MathF.Abs(l.Azimuth) > 110));
            specs.Add(Colored(new("补光", LightKind.Point, key.Azimuth >= 0 ? -45 : 45, 5, 2.2f, 5500,
                                  Math.Clamp(photo.Ambient * 0.8f, 0.05f, 0.6f)), FillColor(photo) ?? key.Color, vivid: true));
        }
        if (photo.Background is { Brightness: >= BackgroundMinBrightness } bg)
            specs.Add(Colored(BackgroundLight(bg.Brightness), bg, vivid: true));
        var description = flat
            ? Loc.T("照片里是均匀的正面光（光比接近 1:1）：用正面柔光")
            : Loc.F("按照片估的光：主光方位 {0:0}°、仰角 {1:0}°，光比约 {2:0.#}:1", lights[0].Azimuth, lights[0].Elevation, photo.Ratio);
        if (photo.Source == "body") description = Loc.T("照片里没有脸，按身上露出的皮肤估的。") + description;
        if (photo.Source == "coarse") description = Loc.T("照片里没有脸、露出的皮肤也少，按衣服的明暗强制估的，只当个大概。") + description;
        return new LightRig(PhotoRigId, "照片同款", description, [.. specs], Sizing: 1);
    }

    /// <summary>照片背景比脸暗这么多以下（亮度比）就不加背景光：暗背景本来就没光照着。</summary>
    private const float BackgroundMinBrightness = 0.25f;

    /// <summary>背景光：在人背后一点、灯头朝外（背离镜头）照向身后的墙或地面，亮度跟照片背景相对脸的亮度走。</summary>
    private static LightSpec BackgroundLight(float brightness)
        => new("背景光", LightKind.Spot, 180, 15, 0.6f, 5500, Math.Clamp(brightness * 0.6f, 0.2f, 1.2f), 80, 30, AimYaw: 180);

    /// <summary>
    /// 补光的颜色：补光多是周围环境反射来的，照片有背景时用背景色往白里掺一半（环境不只是看得见的那块背景）；
    /// 没有背景时用估出的环境光颜色（暗部皮肤透光偏红，只当备用）。
    /// </summary>
    public static PhotoColor? FillColor(PhotoLighting photo)
    {
        if (photo.Background is not { } bg) return photo.AmbientColor;
        var rgb = bg.Rgb is { Length: 3 } c ? c.Select(v => (v + 1f) / 2f).ToArray() : null;
        return new PhotoColor((bg.Kelvin + 5500f) / 2f, rgb, bg.Tinted);
    }

    /// <summary>
    /// 按照片的颜色上色。主光照着脸，只在彩色（离色温线远）时用 RGB，否则用色温（「冷暖」微调对它有效）；
    /// vivid：补光、轮廓光、背景光直接用照片的 RGB 再加点饱和度（Vivid），不然淡蓝、淡橙这类颜色在游戏里几乎看不出来。
    /// </summary>
    private static LightSpec Colored(LightSpec spec, PhotoColor? color, bool vivid = false) => color switch
    {
        null => spec,
        { Rgb: { Length: 3 } rgb } when vivid => spec with { Rgb = Vivid(rgb) },
        { Rgb: { Length: 3 } rgb } when color.Tinted => spec with { Rgb = rgb },
        _ => spec with { Kelvin = color.Kelvin, Rgb = null },
    };

    /// <summary>照片的颜色在游戏里会被冲淡：离白色的距离放大 VividGain 倍（往纯色推），白、灰的还是白。</summary>
    private static float[] Vivid(float[] rgb) => [.. rgb.Select(v => Math.Clamp(1f - (1f - v) * VividGain, 0f, 1f))];

    private const float VividGain = 1.5f;

    /// <summary>两盏灯的颜色是否一样（色温和 RGB）。</summary>
    public static bool SameColor(LightSpec a, LightSpec b)
        => MathF.Abs(a.Kelvin - b.Kelvin) < 1 && (a.Rgb, b.Rgb) switch
        {
            (null, null) => true,
            ({ } x, { } y) => x.Length == y.Length && x.Zip(y).All(t => MathF.Abs(t.First - t.Second) < 0.005f),
            _ => false,
        };

    /// <summary>
    /// 照片配色：不动灯的位置，只按照片给现有方案的灯换颜色——第一盏（主光）用照片主光的颜色，在背后的（轮廓光）用照片背景色，
    /// 其余（补光等）用补光的颜色（FillColor）；照片背景不暗、方案里又没有背景光时加一盏。
    /// </summary>
    public static List<LightSpec> WithPhotoColors(IReadOnlyList<LightSpec> lights, PhotoLighting photo)
    {
        var key = photo.Lights is { Length: > 0 } l ? l[0].Color : null;
        var ambient = FillColor(photo) ?? key;
        var result = new List<LightSpec>();
        for (var i = 0; i < lights.Count; i++)
        {
            var spec = lights[i];
            result.Add(i == 0 ? Colored(spec, key) : Colored(spec, MathF.Abs(spec.Azimuth) > 110 ? photo.Background ?? ambient : ambient, vivid: true));
        }
        if (photo.Background is { Brightness: >= BackgroundMinBrightness } bg && lights.All(s => s.Name != "背景光"))
            result.Add(Colored(BackgroundLight(bg.Brightness), bg, vivid: true));
        return result;
    }

    /// <summary>
    /// 按打光范围换灯的中心：脸 = 脸；半身 = 脸和腰之间；全身 = 脸到脚之间偏上（脸比脚要紧）。
    /// 范围越大灯离得越远（头和脚离灯的远近差得少，光更均匀），聚光的光斑放宽到罩得住 Reach。读不到腰 / 脚时退回照脸。
    /// </summary>
    public static Subject Framed(Subject s, LightFraming framing) => (framing, s.Pelvis, s.Feet) switch
    {
        (LightFraming.Half, { } pelvis, _) => s with
        {
            Center = Vector3.Lerp(s.Face, pelvis, 0.45f), Reach = Vector3.Distance(s.Face, pelvis) * 0.65f + 0.1f * s.Scale,
            DistanceScale = 1.3f,
        },
        (LightFraming.Full, _, { } feet) => s with
        {
            Center = Vector3.Lerp(s.Face, feet, 0.42f), Reach = Vector3.Distance(s.Face, feet) * 0.62f + 0.15f * s.Scale,
            DistanceScale = 1.8f,
        },
        _ => s with { Center = s.Face, Reach = Subject.FaceReach * s.Scale, DistanceScale = 1f },
    };

    /// <summary>
    /// 几个人合成一组打光：灯围着整组的中心摆，聚光的光斑罩住所有人，灯拉远到至少 GroupDistance 倍半径
    /// （近处、远处的人离灯的远近差得少，亮度差不多），Solve 按距离平方把亮度补回来。只有一个人时同 Framed。
    /// 打光范围决定算哪些点：脸 = 各人的脸；半身 = 脸和腰；全身 = 脸和脚。朝向取各人脸朝向的平均（转圈站时退回第一个人的）。
    /// </summary>
    public static Subject Group(IReadOnlyList<Subject> people, LightFraming framing)
    {
        if (people.Count == 1) return Framed(people[0], framing);
        var points = new List<Vector3>();
        foreach (var p in people)
        {
            points.Add(p.Face);
            if (framing == LightFraming.Half && p.Pelvis is { } pelvis) points.Add(pelvis);
            if (framing == LightFraming.Full && p.Feet is { } feet) points.Add(feet);
        }
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        var center = (min + max) / 2;
        var scale = people.Average(p => p.Scale);
        var reach = points.Max(p => Vector3.Distance(p, center)) + 0.2f * scale;
        var forward = people.Aggregate(Vector3.Zero, (a, p) => a + p.Forward);
        forward = forward.Length() > 0.3f * people.Count ? Vector3.Normalize(forward) : people[0].Forward;
        var up = Vector3.Normalize(people.Aggregate(Vector3.Zero, (a, p) => a + p.Up));
        var face = people.Aggregate(Vector3.Zero, (a, p) => a + p.Face) / people.Count;
        var single = Framed(people[0], framing).DistanceScale;
        return new Subject(face, forward, up, scale)
        {
            Pelvis = people[0].Pelvis, Feet = people[0].Feet, Side = people[0].Side, LevelLight = people[0].LevelLight,
            Center = center, Reach = reach,
            DistanceScale = MathF.Max(single, GroupDistance * reach / (KeyDistance * scale)),
        };
    }

    public const float GroupDistance = 1.6f;   // 一组打光：灯离中心至少这么多倍的半径
    private const float KeyDistance = 2f;      // 方案里主光的一般距离（米，人族中原），换算灯要拉多远用

    /// <summary>
    /// 按远近分组：脸的水平距离在 meters 以内的人（连着也算）合成一组。返回每组的人的下标，组按第一个人的下标排，组里按下标排。
    /// </summary>
    public static List<List<int>> Cluster(IReadOnlyList<Subject> people, float meters)
    {
        var group = Enumerable.Range(0, people.Count).ToArray();
        int Find(int i) => group[i] == i ? i : group[i] = Find(group[i]);
        for (var i = 0; i < people.Count; i++)
            for (var j = i + 1; j < people.Count; j++)
            {
                var d = people[i].Face - people[j].Face;
                if (MathF.Sqrt(d.X * d.X + d.Z * d.Z) <= meters) group[Find(j)] = Find(i);
            }
        return [.. Enumerable.Range(0, people.Count).GroupBy(Find).Select(g => g.OrderBy(i => i).ToList()).OrderBy(g => g[0])];
    }

    /// <summary>主光在哪一侧（1 右、-1 左），见 Frame。</summary>
    public static float SideOf(Subject subject, Vector3? camera) => Frame(subject with { Side = null }, camera).Side;

    /// <summary>按人物和镜头位置算出每盏灯的世界状态。camera 为 null 时把脸朝向当成镜头方向。
    /// tight：每人一套灯时收紧灯的照射范围（主要只照到自己这一组，旁边的人不会被几套灯叠着照得过亮）。</summary>
    public static List<LightState> Solve(IEnumerable<LightSpec> lights, Subject subject, Vector3? camera, RigTweaks tweaks, float time = 0,
                                         bool tight = false)
    {
        var up = Vector3.UnitY;
        var (toCamera, camRight, side) = Frame(subject, camera);
        var result = new List<LightState>();
        var index = 0;
        foreach (var spec in lights)
        {
            var i = index++;
            var (l, gain) = Animate(spec, time, i);
            if (IsFill(spec, i)) gain *= tweaks.Fill;
            var az = l.Azimuth * MathF.PI / 180f * side;
            var el = l.Elevation * MathF.PI / 180f;
            var horizontal = toCamera * MathF.Cos(az) + camRight * MathF.Sin(az);
            var dir = Vector3.Normalize(horizontal * MathF.Cos(el) + up * MathF.Sin(el));
            var distance = l.Distance * subject.Scale * tweaks.Distance * subject.DistanceScale;
            var position = subject.Center + dir * distance;
            // 范围大时灯拉远了：按平方衰减补回来，脸上的亮度和照脸时差不多；体型小、灯跟着挪近时同样减回去
            var level = subject.LevelLight ? subject.Scale * subject.Scale : 1f;
            var color = (l.Rgb is { Length: 3 } rgb ? new Vector3(rgb[0], rgb[1], rgb[2]) : KelvinToRgb(l.Kelvin + tweaks.Warmth))
                        * (BaseBrightness * l.Power * tweaks.Brightness * gain * level * subject.DistanceScale * subject.DistanceScale
                           * DecayGain(l.Decay, distance));
            // 光斑至少罩住要照的范围（照脸时几乎不影响，照全身时窄光会被放宽）。遮罩片是光路里按米摆的片子，光斑放宽不改图案在人身上的大小
            var angle = l.Kind == LightKind.Point ? l.SpotAngle
                : MathF.Max(l.SpotAngle, 2 * MathF.Atan(subject.Reach * 1.1f / distance) * 180f / MathF.PI);
            // 面光斜切：光束斜着射出去，到人那里整块偏开 distance×tan(斜切角)。斜切的方向游戏里还没实测，
            // 不按方向挪灯，而是把光斑放宽到往哪边偏都还罩得住人（斜切 0 时不变）
            if (l.Kind == LightKind.Flat && (l.SkewX != 0 || l.SkewY != 0))
            {
                var skew = MathF.Min(MathF.Max(MathF.Abs(l.SkewX), MathF.Abs(l.SkewY)), 75f) * MathF.PI / 180f;
                var shift = distance * MathF.Tan(skew);
                angle = MathF.Max(angle, MathF.Min(2 * MathF.Atan((shift + subject.Reach * 1.1f) / distance) * 180f / MathF.PI, 170f));
            }
            var range = tight ? MathF.Max(distance + subject.Reach * 2f + 0.5f, 2.5f) : MathF.Max(distance * 2.5f + 2f, 5f);
            if (l.Decay == LightDecay.Linear) range *= 2f;   // 线性衰减远处还亮：范围放大，免得在范围边上一刀切
            var rotation = LookRotation(Aim(subject.Center - position, l.AimYaw, l.AimPitch));
            if (LightKinds.Aimed(l.Kind) && l.Roll != 0f)
                rotation = Quaternion.Normalize(rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, l.Roll * MathF.PI / 180f));
            var gobo = LightKinds.HasGobo(l.Kind) ? l.Gobo : null;
            var beam = 0f;
            if (gobo is not null)
            {
                // 光锥在人那里的半宽：沿灯轴到人（过 Center、垂直灯轴的平面）的距离 × tan(半角)
                var depth = MathF.Max(Vector3.Dot(subject.Center - position, Vector3.Transform(Vector3.UnitZ, rotation)), 0.2f * subject.Scale);
                beam = depth * MathF.Tan(MathF.Min(angle, 170f) / 2 * MathF.PI / 180f);
            }
            var length = l.Length * subject.Scale * tweaks.Distance * subject.DistanceScale;
            result.Add(new LightState(l.Kind, position, rotation, color, range, angle, l.Softness, l.Shadows, l.Falloff,
                                      gobo, gobo is null ? null : l.GoboFx, beam, length, l.Decay, new Vector2(l.SkewX, l.SkewY),
                                      l.SceneShadows, l.Specular, gobo is null ? null : GoboMotion.Normalize(l.GoboMotion)));
        }
        return result;
    }

    /// <summary>
    /// 换衰减曲线时的亮度补偿：方案按平方衰减调的亮度，换成线性 / 立方后乘上 distance^(n-2)，人（离灯 distance 米）身上亮度不变。
    /// 依据：游戏按「亮度 ÷ (FalloffFactor/51) 的 n 次方根」算灯的照射范围（反编译 GPose 调灯后调的范围函数），即衰减按 1/d^n。
    /// </summary>
    public static float DecayGain(LightDecay decay, float distance)
        => MathF.Pow(MathF.Max(distance, 0.3f), LightKinds.Power(decay) - 2);

    /// <summary>补光：第一盏（主光）以外、在脸前半圈、不是背景光的灯。整体微调里的「补光」和自动调亮度扣场景光只动这些。</summary>
    public static bool IsFill(LightSpec l, int index)
        => index > 0 && MathF.Abs(l.Azimuth) < 110 && l.Name != "背景光" && !l.Name.StartsWith("主光", StringComparison.Ordinal);

    /// <summary>
    /// 动态灯效在 time 秒时的样子：返回改过方位 / 颜色的灯和亮度倍数。index 错开各盏灯的相位，几盏一起闪时不会同步。
    /// </summary>
    public static (LightSpec Spec, float Gain) Animate(LightSpec l, float time, int index)
    {
        if (l.Effect == LightEffect.None || time <= 0) return (l, 1f);
        var t = time * Math.Clamp(l.EffectSpeed, 0.05f, 10f) + index * 1.7f;
        var amount = Math.Clamp(l.EffectAmount, 0f, 1f);
        switch (l.Effect)
        {
            case LightEffect.Flicker:
                // 几个不成倍数的正弦叠在一起：不规则的跳动（0～1）
                var n = (MathF.Sin(t * 7.3f) + MathF.Sin(t * 13.1f + 1f) + MathF.Sin(t * 23.7f + 2f) * 0.6f + 2.6f) / 5.2f;
                return (l, 1f - amount * n);
            case LightEffect.Pulse:
                return (l, 1f - amount * (0.5f - 0.5f * MathF.Cos(t * MathF.PI)));
            case LightEffect.Orbit:
                return (l with { Azimuth = l.Azimuth + t * 30f * (0.2f + amount) }, 1f);
            case LightEffect.Hue:
                var baseColor = l.Rgb is { Length: 3 } rgb ? new Vector3(rgb[0], rgb[1], rgb[2]) : KelvinToRgb(l.Kelvin);
                var hued = HueShift(baseColor, t * 60f, amount);
                return (l with { Rgb = [hued.X, hued.Y, hued.Z] }, 1f);
            case LightEffect.Strobe:
                return (l, 1f - amount * (1f - StrobeWave(time, l.EffectSpeed, index)));
            case LightEffect.Lightning:
                return (l, 1f - amount * (1f - LightningFlash(time * Math.Clamp(l.EffectSpeed, 0.05f, 10f), index)));
            default:
                return (l, 1f);
        }
    }

    /// <summary>交替频闪的频率范围（Hz）：快慢 ×1 = 2 Hz，×0.5 以下 1 Hz，×2 以上 4 Hz。</summary>
    public const float StrobeMinHz = 1f, StrobeMaxHz = 4f;

    /// <summary>交替频闪亮灭交界处的过渡占一个周期的多少（2 Hz 时约 25 毫秒），免得一刀切太刺眼。</summary>
    private const float StrobeEdge = 0.05f;

    /// <summary>
    /// 交替频闪在 time 秒时亮不亮（0～1）：方波，亮、灭各占半个周期；第 index 盏错开半个周期，
    /// 相邻两盏正好轮流亮（警灯红蓝交替）。亮灭交界处用很短的平滑过渡（见 StrobeEdge）。
    /// </summary>
    public static float StrobeWave(float time, float speed, int index)
    {
        var hz = Math.Clamp(2f * speed, StrobeMinHz, StrobeMaxHz);
        var phase = time * hz + index * 0.5f;
        var p = phase - MathF.Floor(phase);
        return p < 0.5f ? SmoothStep(p / StrobeEdge) : 1f - SmoothStep((p - 0.5f) / StrobeEdge);
    }

    private static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    /// <summary>闪电：一阵开始的时刻落在每 LightningSlot 秒里的前 LightningJitter 秒内，所以两阵之间隔 3～15 秒（快慢 ×1 时）。</summary>
    public const float LightningSlot = 9f, LightningJitter = 6f;

    /// <summary>一阵闪电从第一下到最后一下余光散尽最多多久（秒）：最多 5 下、间隔最多 0.2 秒，再加余光。</summary>
    private const float LightningBurst = 1.5f;

    /// <summary>
    /// 闪电在 t 秒（已乘快慢）时多亮（0～1）：平时 0；每隔 3～15 秒来一阵，一阵 2～5 下快闪，每下亮度不一样，
    /// 一下 = 15 毫秒亮起、再按 70 毫秒的指数衰减暗下去。随机数按（灯的编号 index、第几阵、第几下）算哈希，
    /// 不存状态、不用 Random：同一时刻算出来永远一样，每次打开都能复现。
    /// </summary>
    public static float LightningFlash(float t, int index)
    {
        var slot = (int)MathF.Floor(t / LightningSlot);
        var result = 0f;
        for (var k = slot - 1; k <= slot; k++)
        {
            var start = k * LightningSlot + Hash01(index, k, 0) * LightningJitter;
            var dt = t - start;
            if (dt < 0 || dt > LightningBurst) continue;
            var count = 2 + (int)(Hash01(index, k, 1) * 4f);   // 2～5 下
            var at = 0f;
            for (var j = 0; j < count; j++)
            {
                if (j > 0) at += 0.06f + 0.14f * Hash01(index, k, 10 + j);   // 两下之间 60～200 毫秒
                var peak = 0.45f + 0.55f * Hash01(index, k, 20 + j);
                var since = dt - at;
                if (since < 0) break;
                var env = since < 0.015f ? since / 0.015f : MathF.Exp(-(since - 0.015f) / 0.07f);
                result = MathF.Max(result, peak * env);
            }
        }
        return result;
    }

    /// <summary>三个整数 → 0～1 的伪随机数（整数哈希，同样的输入永远同样的输出）。</summary>
    private static float Hash01(int a, int b, int c)
    {
        unchecked
        {
            var h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            h *= 0x297A2D39u;
            h ^= h >> 15;
            return (h >> 8) * (1f / 16777216f);
        }
    }

    /// <summary>颜色的色相转 degrees 度；amount 越大越往纯色靠（白光也能变出颜色）。最大分量保持 1。</summary>
    private static Vector3 HueShift(Vector3 c, float degrees, float amount)
    {
        var max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        var min = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
        float h;
        if (max - min < 1e-4f) h = 0;
        else if (max == c.X) h = 60f * ((c.Y - c.Z) / (max - min) % 6f);
        else if (max == c.Y) h = 60f * ((c.Z - c.X) / (max - min) + 2f);
        else h = 60f * ((c.X - c.Y) / (max - min) + 4f);
        h = ((h + degrees) % 360f + 360f) % 360f;
        var sat = Math.Clamp(Math.Max((max - min) / MathF.Max(max, 1e-4f), amount), 0f, 1f);
        var x = 1f - MathF.Abs(h / 60f % 2f - 1f);
        var (r, g, b) = h switch
        {
            < 60 => (1f, x, 0f),
            < 120 => (x, 1f, 0f),
            < 180 => (0f, 1f, x),
            < 240 => (0f, x, 1f),
            < 300 => (x, 0f, 1f),
            _ => (1f, 0f, x),
        };
        return Vector3.Lerp(Vector3.One, new Vector3(r, g, b), sat);
    }

    /// <summary>摆灯用的水平参考：朝镜头的方向、镜头右手方向，以及窄光在哪一侧（+1 / -1）。</summary>
    private static (Vector3 ToCamera, Vector3 CamRight, float Side) Frame(Subject subject, Vector3? camera)
    {
        var toCamera = Flat(camera is { } c ? c - subject.Center : subject.Forward, subject.Forward);
        var camRight = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, toCamera));
        // 窄光：主光放在脸转过去的那一侧；脸几乎正对镜头时默认画面右侧（Side 锁住时照它）
        var side = subject.Side ?? (Vector3.Dot(Flat(subject.Forward, toCamera), camRight) < -0.05f ? -1f : 1f);
        return (toCamera, camRight, side);
    }

    /// <summary>Solve 的反算：灯被拖到世界坐标 position 后，对应的方位、仰角、距离（度、度、米，未乘体型和灯距倍数）。</summary>
    public static (float Azimuth, float Elevation, float Distance) Place(Vector3 position, Subject subject, Vector3? camera, RigTweaks tweaks)
    {
        var (toCamera, camRight, side) = Frame(subject, camera);
        var offset = position - subject.Center;
        var length = MathF.Max(offset.Length(), 0.05f);
        var dir = offset / length;
        var elevation = MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)) * 180f / MathF.PI;
        var azimuth = MathF.Atan2(Vector3.Dot(dir, camRight), Vector3.Dot(dir, toCamera)) * 180f / MathF.PI * side;
        return (azimuth, elevation, length / MathF.Max(subject.Scale * tweaks.Distance * subject.DistanceScale, 0.01f));
    }

    /// <summary>对准方向 toFace 再偏 yaw（左右）/ pitch（上下）度后的方向。</summary>
    public static Vector3 Aim(Vector3 toFace, float yaw, float pitch)
    {
        if (yaw == 0 && pitch == 0) return toFace;
        var (x, y, z) = Axes(toFace);
        var (sy, cy) = MathF.SinCos(yaw * MathF.PI / 180f);
        var (sp, cp) = MathF.SinCos(pitch * MathF.PI / 180f);
        return x * (sy * cp) + y * sp + z * (cy * cp);
    }

    /// <summary>Aim 的反算：灯头实际朝 forward 时，相对「对准脸」偏了多少（度）。</summary>
    public static (float Yaw, float Pitch) AimOf(Vector3 toFace, Vector3 forward)
    {
        var (x, y, z) = Axes(toFace);
        var f = Vector3.Normalize(forward);
        return (MathF.Atan2(Vector3.Dot(f, x), Vector3.Dot(f, z)) * 180f / MathF.PI,
                MathF.Asin(Math.Clamp(Vector3.Dot(f, y), -1f, 1f)) * 180f / MathF.PI);
    }

    /// <summary>LookRotation 的三根轴（右、上、前）。</summary>
    private static (Vector3 X, Vector3 Y, Vector3 Z) Axes(Vector3 forward)
    {
        var z = Vector3.Normalize(forward);
        var x = Vector3.Cross(Vector3.UnitY, z);
        x = x.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(x);
        return (x, Vector3.Cross(z, x), z);
    }

    /// <summary>朝向：灯沿自身 +Z 发光，让 +Z 指向 forward、头顶尽量朝上。</summary>
    public static Quaternion LookRotation(Vector3 forward)
    {
        var z = Vector3.Normalize(forward);
        var x = Vector3.Cross(Vector3.UnitY, z);
        x = x.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(x);
        var y = Vector3.Cross(z, x);
        var m = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
    }

    /// <summary>色温 → 线性 RGB（最大分量 1）。近似公式，1000K～40000K。</summary>
    public static Vector3 KelvinToRgb(float kelvin)
    {
        var t = Math.Clamp(kelvin, 1000f, 40000f) / 100f;
        float r, g, b;
        if (t <= 66)
        {
            r = 255;
            g = 99.4708025861f * MathF.Log(t) - 161.1195681661f;
            b = t <= 19 ? 0 : 138.5177312231f * MathF.Log(t - 10) - 305.0447927307f;
        }
        else
        {
            r = 329.698727446f * MathF.Pow(t - 60, -0.1332047592f);
            g = 288.1221695283f * MathF.Pow(t - 60, -0.0755148492f);
            b = 255;
        }
        var srgb = new Vector3(Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255)) / 255f;
        var linear = new Vector3(MathF.Pow(srgb.X, 2.2f), MathF.Pow(srgb.Y, 2.2f), MathF.Pow(srgb.Z, 2.2f));
        return linear / MathF.Max(linear.X, MathF.Max(linear.Y, linear.Z));
    }

    private static Vector3 Flat(Vector3 v, Vector3 fallback)
    {
        var f = new Vector3(v.X, 0, v.Z);
        if (f.LengthSquared() > 1e-6f) return Vector3.Normalize(f);
        var g = new Vector3(fallback.X, 0, fallback.Z);
        return g.LengthSquared() > 1e-6f ? Vector3.Normalize(g) : Vector3.UnitZ;
    }
}
