// 判断「在 Brio 里改了骨骼」的纯计算（Posegraph/PoseDiff.cs）。
using System.Numerics;
using Posegraph;
using Posegraph.Faces;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
    if (!ok) failures++;
}
static Quaternion Rot(Vector3 axis, float deg) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), deg * MathF.PI / 180);
static float Deg(Quaternion a, Quaternion b) => FacePose.Angle(Quaternion.Normalize(a * Quaternion.Conjugate(b))) * 180 / MathF.PI;

var rng = new Random(3);
float R1() => (float)(rng.NextDouble() * 2 - 1);
string[] names = ["n_hara", "j_kosi", "j_sebo_a", "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_f_eye_l"];
var bones = names.Where(PoseDiff.Counts).ToHashSet();
var pushed = names.ToDictionary(n => n, _ => new BoneXf(new Vector3(R1(), R1(), R1()), Rot(new Vector3(R1(), R1(), R1()), R1() * 170), Vector3.One));

// 游戏自己把脖子转 1.4°、头转 1.8°
Dictionary<string, BoneXf> Turn(Dictionary<string, BoneXf> pose, Quaternion q, params string[] which)
    => pose.ToDictionary(kv => kv.Key, kv => which.Contains(kv.Key) ? kv.Value with { Rotation = Quaternion.Normalize(q * kv.Value.Rotation) } : kv.Value);
var baseline = Turn(Turn(pushed, Rot(Vector3.UnitY, 1.4f), "j_kubi"), Rot(Vector3.UnitY, 1.8f), "j_kao");
string P = FacePose.Build(pushed), B = FacePose.Build(baseline);

Check(!bones.Contains("j_f_eye_l"), "脸部骨骼不参与比较");
Check(PoseDiff.CountEdits(P, B, bones) == 2, "直接和推送的比会误报 2 根（旧做法）");
Check(PoseDiff.CountEdits(B, B, bones) == 0, "和基准比：没改过是 0 根");

// 没改过：换算后正好等于推送的
var same = FacePose.Parse(PoseDiff.Rebase(B, B, P));
Check(bones.All(n => Deg(same[n].Rotation, pushed[n].Rotation) < 0.06f), "没改过时换算结果等于推送的姿势");

// 用户在 Brio 里把上臂转 25°（带着前臂、手），头转 12°
var arm = Rot(new Vector3(1, 0.3f, -0.2f), 25);
var headTurn = Rot(new Vector3(0.2f, 1, 0), 12);
string[] sub = ["j_ude_a_l", "j_ude_b_l", "j_te_l"];
var edited = Turn(Turn(baseline, arm, sub), headTurn, "j_kao");
var want = Turn(Turn(pushed, arm, sub), headTurn, "j_kao");
var E = FacePose.Build(edited);
Check(PoseDiff.CountEdits(B, E, bones) == 4, "真改了：报 4 根（整条胳膊 + 头）");
var got = FacePose.Parse(PoseDiff.Rebase(E, B, P));
Check(bones.All(n => Deg(got[n].Rotation, want[n].Rotation) < 0.06f), "换算后只剩用户转的量，游戏自己转的头颈不混进来");
Check(bones.All(n => Vector3.Distance(got[n].Position, edited[n].Position) < 1e-5f), "位置照读回的");

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures;
