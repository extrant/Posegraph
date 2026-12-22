// 表情窗口写入用的纯计算（Posegraph/Faces/FacePose.cs）：Brio 姿势读写、相对头换算、写入偏差的刚体拟合。
// 用法：dotnet run [后端 /expression/.../solve 返回的 pose 存成的文件]
using System.Numerics;
using Posegraph.Faces;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
    if (!ok) failures++;
}
static bool Near(BoneXf a, BoneXf b, float mm = 0.01f, float deg = 0.01f)
    => Vector3.Distance(a.Position, b.Position) * 1000 <= mm
       && FacePose.Angle(Quaternion.Normalize(a.Rotation * Quaternion.Conjugate(b.Rotation))) * 180 / MathF.PI <= deg
       && Vector3.Distance(a.Scale, b.Scale) < 1e-5f;

var rng = new Random(7);
float R1() => (float)(rng.NextDouble() * 2 - 1);
Quaternion RandRot(float maxDeg) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(R1(), R1(), R1())), R1() * maxDeg * MathF.PI / 180);
BoneXf RandBone() => new(new Vector3(R1(), R1() + 1.5f, R1()) * 0.1f, RandRot(170), Vector3.One);

// 1) 读写往返
var bones = Enumerable.Range(0, 40).ToDictionary(i => $"j_f_test{i}", _ => RandBone());
var parsed = FacePose.Parse(FacePose.Build(bones));
Check(parsed.Count == bones.Count && bones.All(kv => Near(kv.Value, parsed[kv.Key], 1e-4f, 1e-3f)), "Build → Parse 往返（40 根骨骼）");

// 2) Replace 只换指定骨骼
var full = FacePose.Build(bones.Append(new("j_kao", RandBone())).Append(new("j_kosi", RandBone())));
var swapped = new Dictionary<string, BoneXf> { ["j_f_test3"] = RandBone() };
var replaced = FacePose.Parse(FacePose.Replace(full, swapped));
Check(Near(replaced["j_f_test3"], swapped["j_f_test3"], 1e-4f, 1e-3f) && Near(replaced["j_f_test4"], bones["j_f_test4"], 1e-4f, 1e-3f)
      && replaced.ContainsKey("j_kosi"), "Replace 只换指定骨骼，其余原样");

// 3) 相对头往返；头动了以后脸跟着头走
var head = new BoneXf(new Vector3(0.02f, 1.55f, 0.03f), RandRot(60), new Vector3(1.1f));
var rel = bones.ToDictionary(kv => kv.Key, kv => FacePose.ToHead(head, kv.Value));
Check(bones.All(kv => Near(FacePose.FromHead(head, rel[kv.Key]), kv.Value)), "ToHead → FromHead 往返（头有旋转、缩放 1.1）");
var head2 = head with { Position = head.Position + new Vector3(0.1f, -0.2f, 0.05f), Rotation = Quaternion.Normalize(RandRot(40) * head.Rotation) };
var moved = rel.ToDictionary(kv => kv.Key, kv => FacePose.FromHead(head2, kv.Value));
var rel2 = moved.ToDictionary(kv => kv.Key, kv => FacePose.ToHead(head2, kv.Value));
Check(rel.All(kv => Near(kv.Value, rel2[kv.Key])), "换了身体姿势（头移动、转动）后，相对头的脸不变");

// 4) 写入偏差：Brio 给整张脸多乘一个刚体变换 T，拟合出 T，按 T 的逆写一次就到位
foreach (var deg in new[] { 0f, 3f, 25f, 120f })
{
    var t = (R: RandRot(deg), C: new Vector3(R1(), R1(), R1()) * 0.05f);
    BoneXf Apply((Quaternion R, Vector3 C) x, BoneXf b) => b with { Position = Vector3.Transform(b.Position, x.R) + x.C, Rotation = Quaternion.Normalize(x.R * b.Rotation) };
    var want = bones;
    var actual1 = want.ToDictionary(kv => kv.Key, kv => Apply(t, kv.Value));   // 第一次照原样写
    var fit = FacePose.Fit(want.Keys.Select(k => (want[k], actual1[k])));
    var actual2 = want.ToDictionary(kv => kv.Key, kv => Apply(t, FacePose.Unfix(fit, kv.Value)));   // 按拟合的逆重写
    var (dp, da) = FacePose.Residual(want.Keys.Select(k => (want[k], actual2[k])));
    Check(dp < 1e-4f && da < 0.05f * MathF.PI / 180, $"偏差 {deg}°+平移：拟合后重写差 {dp * 1000:0.000}mm / {da * 180 / MathF.PI:0.000}°");
}
var (p0, a0) = FacePose.Residual(bones.Select(kv => (kv.Value, kv.Value)));
Check(p0 == 0 && a0 < 1e-3f, "没有偏差时残差为 0");
var identity = FacePose.Fit(bones.Select(kv => (kv.Value, kv.Value)));
Check(FacePose.Angle(identity.R) < 1e-3f && identity.C.Length() < 1e-6f, "没有偏差时拟合出单位变换");

// 5) 骨骼过滤
Check(FacePose.IsFaceBone("j_f_umlip_01l") && !FacePose.IsFaceBone("j_f_noanim_a") && !FacePose.IsFaceBone("j_kao") && !FacePose.IsFaceBone("j_ago"),
      "只写 j_f_（不含 j_f_noanim、头、下巴骨 j_ago）");

// 6) 后端真实输出（可选）
if (args.Length > 0)
{
    var real = FacePose.Parse(File.ReadAllText(args[0]));
    Check(real.Count > 0 && real.Keys.All(FacePose.IsFaceBone), $"后端返回的姿势读出 {real.Count} 根骨骼，全是脸部骨骼");
    var again = FacePose.Parse(FacePose.Build(real));
    Check(real.All(kv => Near(kv.Value, again[kv.Key], 1e-4f, 1e-3f)), "后端姿势 → Build → Parse 不丢精度");
}

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;
