using System;
using System.Numerics;

namespace Posegraph.Shots;

/// <summary>
/// 把 GPose 视线拧到目标朝向的闭环控制（纯计算，读写镜头由 GposeCamera.Steer 负责）。
/// 每一步看上一次改 Pan / Roll 实际让画面转了多少，据此修正「改多少参数转多少」的估计，再算下一步。
/// 原来的 SteerView 用固定比例，视频跟拍的小角度够用；镜头大俯角时偏航和滚转缠在一起、比例差好几倍，会来回摆、转不到位。
/// 误差用旋转向量（不拆成偏航 / 俯仰 / 滚转），接近正上 / 正下也没有奇点。
/// </summary>
public sealed class ViewSteer
{
    private const float MaxStep = 0.7f;     // 一步最多改这么多（弧度）
    private const float MaxPanY = 1.5f;

    private readonly float[,] _j = new float[3, 3];   // 参数（Pan.x、Pan.y、Roll）改 1 弧度 → 相机坐标系里转多少（右、上、后三个轴）
    private Quaternion _last;
    private Vector3 _step;
    private bool _started;
    private int _waited;

    /// <summary>
    /// 走一步。forward / up：现在画面的朝向；goalForward / goalUp：目标；pan / roll：现在的参数。
    /// settled = false：这一帧镜头位置刚大幅移动过，朝向的变化不全是参数引起的，不拿来修正估计。
    /// 返回新的参数和修正前的误差（度，含歪的角度）。
    /// </summary>
    public (Vector2 Pan, float Roll, float Error) Step(Vector3 forward, Vector3 up, Vector3 goalForward, Vector3 goalUp, Vector2 pan, float roll,
                                                       bool settled = true)
    {
        var now = Basis(forward, up);
        var error = Between(now, Basis(goalForward, goalUp));
        var degrees = error.Length() * 180f / MathF.PI;
        if (!_started || !settled) Guess(forward, up);
        else if (_step.LengthSquared() > 1e-8f)
        {
            var turned = Between(_last, now);
            var expected = Apply(_step);
            // 画面还没跟上（参数要晚一帧才生效）：等一下，不重复加
            if (turned.Length() < 0.02f * expected.Length() && expected.Length() > 2e-3f && _waited < 3)
            {
                _waited++;
                return (pan, roll, degrees);
            }
            var miss = turned - expected;
            var k = 1f / _step.LengthSquared();
            for (var c = 0; c < 3; c++)
            {
                _j[0, c] += miss.X * _step[c] * k;
                _j[1, c] += miss.Y * _step[c] * k;
                _j[2, c] += miss.Z * _step[c] * k;
            }
        }
        _waited = 0;
        _started = true;
        _last = now;
        var step = Solve(error);
        if (!float.IsFinite(step.X + step.Y + step.Z))
        {
            Guess(forward, up);
            step = Solve(error);
        }
        if (step.Length() > MaxStep) step *= MaxStep / step.Length();
        var next = new Vector2(Wrap(pan.X + step.X), Math.Clamp(pan.Y + step.Y, -MaxPanY, MaxPanY));
        step.Y = next.Y - pan.Y;
        _step = step;
        return (next, Wrap(roll + step.Z), degrees);
    }

    /// <summary>初始估计：Pan.x 绕竖直轴反着转，Pan.y 绕相机的右轴，Roll 绕视线反着转（平视附近的实测规律）。</summary>
    private void Guess(Vector3 forward, Vector3 up)
    {
        var f = Vector3.Normalize(forward);
        var r = Vector3.Normalize(Vector3.Cross(f, up));
        var u = Vector3.Cross(r, f);
        // 竖直轴在相机坐标系里的样子
        (_j[0, 0], _j[1, 0], _j[2, 0]) = (-r.Y, -u.Y, f.Y);
        // 相机歪着时俯仰轴仍是水平的右轴
        var flat = Vector3.Cross(f, Vector3.UnitY);
        flat = flat.LengthSquared() < 1e-6f ? r : Vector3.Normalize(flat);
        (_j[0, 1], _j[1, 1], _j[2, 1]) = (0.95f * Vector3.Dot(flat, r), 0.95f * Vector3.Dot(flat, u), 0);
        (_j[0, 2], _j[1, 2], _j[2, 2]) = (0, 0, -1);
    }

    private Vector3 Apply(Vector3 p) => new(_j[0, 0] * p.X + _j[0, 1] * p.Y + _j[0, 2] * p.Z,
                                            _j[1, 0] * p.X + _j[1, 1] * p.Y + _j[1, 2] * p.Z,
                                            _j[2, 0] * p.X + _j[2, 1] * p.Y + _j[2, 2] * p.Z);

    /// <summary>带阻尼的最小二乘：(JᵀJ + λI) x = Jᵀe。估计接近奇异时步子变小，不会乱跳。</summary>
    private Vector3 Solve(Vector3 e)
    {
        const float damping = 1e-3f;
        var a = new Vector3(_j[0, 0], _j[1, 0], _j[2, 0]);
        var b = new Vector3(_j[0, 1], _j[1, 1], _j[2, 1]);
        var c = new Vector3(_j[0, 2], _j[1, 2], _j[2, 2]);
        float aa = Vector3.Dot(a, a) + damping, bb = Vector3.Dot(b, b) + damping, cc = Vector3.Dot(c, c) + damping;
        float ab = Vector3.Dot(a, b), ac = Vector3.Dot(a, c), bc = Vector3.Dot(b, c);
        float x = Vector3.Dot(a, e), y = Vector3.Dot(b, e), z = Vector3.Dot(c, e);
        var det = aa * (bb * cc - bc * bc) - ab * (ab * cc - bc * ac) + ac * (ab * bc - bb * ac);
        return new Vector3(x * (bb * cc - bc * bc) - ab * (y * cc - bc * z) + ac * (y * bc - bb * z),
                           aa * (y * cc - bc * z) - x * (ab * cc - bc * ac) + ac * (ab * z - y * ac),
                           aa * (bb * z - y * bc) - ab * (ab * z - y * ac) + x * (ab * bc - bb * ac)) / det;
    }

    private static Quaternion Basis(Vector3 forward, Vector3 up)
    {
        var back = -Vector3.Normalize(forward);
        var right = Vector3.Normalize(Vector3.Cross(up, back));
        var u = Vector3.Cross(back, right);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(right.X, right.Y, right.Z, 0, u.X, u.Y, u.Z, 0,
                                                                                      back.X, back.Y, back.Z, 0, 0, 0, 0, 1)));
    }

    /// <summary>从 a 转到 b 的旋转向量（a 的坐标系，弧度）。</summary>
    private static Vector3 Between(Quaternion a, Quaternion b)
    {
        var d = Quaternion.Normalize(Quaternion.Conjugate(a) * b);
        if (d.W < 0) d = -d;
        var v = new Vector3(d.X, d.Y, d.Z);
        var s = v.Length();
        return s < 1e-7f ? v * 2 : v * (2 * MathF.Atan2(s, d.W) / s);
    }

    private static float Wrap(float a) => a - MathF.Tau * MathF.Floor((a + MathF.PI) / MathF.Tau);
}
