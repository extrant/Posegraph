using System.Numerics;
using Dalamud.Plugin.Services;

namespace Posegraph.Faces;

/// <summary>
/// 表情窗口的写入：只写脸部骨骼（j_f_），身体、头、头发都不动。
/// - 原表情：第一次套用前读一次角色的脸部骨骼，按相对头记下（换了身体姿势也能放回原处）。之后每次换算都拿「现在的身体 + 原来的脸」
///   当参考（ReferenceAsync）：不换的部分保持原样，换过又改成「不换」的部分也能回到原样。
/// - 换身体姿势：Brio 记的脸部位移不会跟着头转，头转得多时脸会变形。所以主窗口套完新姿势后，把现在的表情按新的头重新写一次（FollowBodyAsync）。
/// - 写入：先把动画停在当前帧、等画面稳定再读头（不然游戏的眨眼、表情动画还在播，叠在一起会乱；读完再停的话脸会按旧的头写错位置）→ BrioDirectPose 只清、只写这些骨骼（用不了时走 Brio IPC）。
/// - 校准：脸部骨骼在 Brio 里属于分部骨架，Brio 按脸接回头部之前的姿势算增量，头被身体姿势改过时整张脸会多一个刚体变换 T
///   （姿势编辑器拖视线时遇到过，见 PoseEditor.CalibrateGaze）。所以写完读回，按「写的 → 实际」拟合 T，
///   再按 T 的逆重写，直到差在 0.3mm / 0.3° 内（最多 MaxRounds 次）。T 按角色记住，下次直接先乘上。
/// 所有 Brio 调用都在游戏主线程。
/// </summary>
public sealed class ExpressionWriter
{
    private const int FreezeSettleTicks = 5;     // 停住动画后等几帧再读、写（同 PoseApplier）
    private const int DirectSettleTicks = 3;     // 直接写：排进下一次骨骼更新，等几帧再读回
    private const int IpcSettleTicks = 8;        // IPC：Brio 导入要等 4 帧才生效
    private const int BodySettleTicks = 12;      // 主窗口套完姿势：最后一遍走 IPC（4 帧），Brio 再过 4 帧整理一次头部
    private const int PendingRetryTicks = 30;    // Brio 上一次导入还没执行完时最多等多久
    private const int MaxRounds = 3;
    private const float PositionTolerance = 0.0003f;                 // 米
    private static readonly float AngleTolerance = 0.3f * MathF.PI / 180f;

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly BrioBridge _brio;
    private readonly PoseApplier _applier;
    private readonly IPluginLog _log;
    private readonly BrioDirectPose _direct = new();
    private readonly Dictionary<int, State> _states = [];
    private readonly Dictionary<int, (float Speed, int Keep)> _held = [];   // 这里停住的动画：原来的速度、当时的 Keep 笔数（只在主线程用）
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed class State(string faceKey, Dictionary<string, BoneXf> original)
    {
        public string FaceKey { get; } = faceKey;                        // 记原表情时是谁、什么脸型：换了以后旧的脸部位置不能再用
        public Dictionary<string, BoneXf> Original { get; } = original;   // 第一次套用前的脸部骨骼（相对头）
        public HashSet<string> Written { get; } = [];
        public Dictionary<string, BoneXf> Current { get; } = [];         // 写过的骨骼现在的样子（相对头）
        public BoneXf Head { get; set; }                                 // 最近一次 ReferenceAsync 时的头
        public (Quaternion R, Vector3 C) Fix { get; set; } = (Quaternion.Identity, Vector3.Zero);   // 实际 = R·写入 + C
    }

    public ExpressionWriter(IFramework framework, IClientState clientState, BrioBridge brio, PoseApplier applier, IPluginLog log)
    {
        _framework = framework;
        _clientState = clientState;
        _brio = brio;
        _applier = applier;
        _log = log;
        applier.Applied += applied => _ = FollowBodyAsync(applied);
        applier.Moved += applied => _ = FollowBodyAsync(applied);
    }

    /// <summary>
    /// 主窗口给角色套了新姿势。把现在的表情按新的头重新写一次，原表情的记录留着；姿势里带的脸部骨骼（存过的视线、还原用的备份）以姿势为准，不重写。
    /// 套过的表情全被新姿势盖掉（连脸一起换了）、没套过表情，或者换了脸型：忘掉记录，原表情下次重新记。
    /// </summary>
    private async Task FollowBodyAsync(PoseApplier.AppliedPose applied)
    {
        try
        {
            State? state;
            lock (_states)
            {
                if (!_states.TryGetValue(applied.Index, out state)) return;
                if (state.Written.Count == 0 || (!applied.Restored && state.Written.All(applied.Bones.Contains)))
                {
                    _states.Remove(applied.Index);
                    return;
                }
            }
            await _framework.DelayTicks(BodySettleTicks);
            await _gate.WaitAsync();
            try
            {
                var faceKey = (await _applier.IdentifyAsync(applied.Index))?.FaceKey;
                if (await _applier.GetPoseAsync(applied.Index) is not { } pose) return;
                var actual = FacePose.Parse(pose);
                if (!actual.TryGetValue(FacePose.Head, out var head)) return;
                Dictionary<string, BoneXf> follow;
                lock (_states)
                {
                    // 等的时候可能已经恢复原表情了
                    if (!_states.TryGetValue(applied.Index, out var now) || now != state) return;
                    if (faceKey != state.FaceKey)
                    {
                        _states.Remove(applied.Index);
                        return;
                    }
                    foreach (var bone in state.Written.Where(b => applied.Bones.Contains(b) && actual.ContainsKey(b)))
                        state.Current[bone] = FacePose.ToHead(head, actual[bone]);
                    follow = state.Current.Where(kv => !applied.Bones.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => FacePose.FromHead(head, kv.Value));
                }
                if (follow.Count == 0) return;
                _direct.Invalidate();
                var error = await WriteCalibratedAsync(applied.Index, state, follow);
                if (error is not null) _log.Warning("Posegraph expression: could not follow the new body pose: {Error}", error);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Posegraph expression: could not follow the new body pose");
        }
    }

    /// <summary>把动画停在当前帧，刚停住时等几帧。找不到角色时 false。</summary>
    private async Task<bool> HoldAsync(int actor)
    {
        _direct.Invalidate();   // Brio 可能重载过
        var speed = await _framework.RunOnFrameworkThread(() =>
        {
            if (!_clientState.IsGPosing || _applier.Resolve(actor) is not { } a || _brio.Hold(a) is not { } before) return (float?)null;
            if (before != 0f) _held[actor] = (before, _brio.KeepCount(a));
            return before;
        });
        if (speed is null) return false;
        if (speed != 0f) await _framework.DelayTicks(FreezeSettleTicks);
        return true;
    }

    /// <summary>表情写上了：动画要一直停着（姿势编辑器退出时别恢复播放）。</summary>
    private Task KeepAsync(int actor) => _framework.RunOnFrameworkThread(() =>
    {
        if (_applier.Resolve(actor) is not { } a) return;
        var before = _brio.KeepCount(a);
        var now = _brio.Keep(a);
        if (_held.TryGetValue(actor, out var held) && held.Keep == before) _held[actor] = held with { Keep = now };
    });

    /// <summary>角色身上没有我们写的表情（没套成，或者已经恢复原表情）：这里停住的动画接着播。期间别处给它套了姿势、在编辑，就让它停着。</summary>
    public async Task ReleaseAsync(int actor)
    {
        if (CanRestore(actor)) return;
        try
        {
            await _framework.RunOnFrameworkThread(() =>
            {
                if (_held.Remove(actor, out var held) && _clientState.IsGPosing && _applier.Resolve(actor) is { } a && _brio.KeepCount(a) == held.Keep)
                    _brio.SetSpeed(a, held.Speed);
            });
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Posegraph expression: could not resume the animation");
        }
    }

    /// <summary>退出 GPose：角色都没了，下次进来编号会重新分配，记录全部作废（不然会把上次的表情写到新的角色上）。</summary>
    public void ForgetAll()
    {
        lock (_states) _states.Clear();
        _held.Clear();
    }

    /// <summary>这个角色套过表情、能恢复原表情。</summary>
    public bool CanRestore(int actor)
    {
        lock (_states) return _states.TryGetValue(actor, out var s) && s.Written.Count > 0;
    }

    /// <summary>角色现在的姿势，脸部骨骼换成第一次套用前的原样；种族编号。读不到时 Error 说明原因。</summary>
    public async Task<(string? Reference, string? Race, string? Error)> ReferenceAsync(int actor)
    {
        if (!await HoldAsync(actor)) return (null, null, _clientState.IsGPosing ? Loc.T("找不到角色（请在 GPose 中选中目标）") : Loc.T("不在 GPose 中"));
        var read = await _framework.RunOnFrameworkThread<(string? Pose, PoseApplier.ActorIdentity? Id, string? Error)>(() =>
        {
            if (!_clientState.IsGPosing) return (null, null, Loc.T("不在 GPose 中"));
            var a = _applier.Resolve(actor);
            if (a is null) return (null, null, Loc.T("找不到角色（请在 GPose 中选中目标）"));
            return (_brio.GetPose(a), _applier.Identify(actor), null);
        });
        if (read.Error is { } error) return (null, null, error);
        if (read.Pose is not { } pose || read.Id is not { } identity) return (null, null, Loc.T("Brio 没有返回角色的姿势"));
        var bones = FacePose.Parse(pose);
        if (!bones.TryGetValue(FacePose.Head, out var head)) return (null, null, Loc.T("角色姿势里没有头部骨骼"));
        State state;
        lock (_states)
        {
            if (!_states.TryGetValue(actor, out state!) || state.FaceKey != identity.FaceKey)
            {
                var original = bones.Where(kv => FacePose.IsFaceBone(kv.Key)).ToDictionary(kv => kv.Key, kv => FacePose.ToHead(head, kv.Value));
                _states[actor] = state = new State(identity.FaceKey, original);
            }
            state.Head = head;
        }
        var face = state.Original.ToDictionary(kv => kv.Key, kv => FacePose.FromHead(head, kv.Value));
        return (FacePose.Replace(pose, face), identity.Race, null);
    }

    /// <summary>把脸部骨骼写成 target（模型空间，按 ReferenceAsync 时的头算的）。之前写过、这次不在 target 里的骨骼放回原样。
    /// 返回错误信息，成功为 null。</summary>
    public async Task<string?> ApplyAsync(int actor, IReadOnlyDictionary<string, BoneXf> target)
    {
        await _gate.WaitAsync();
        try
        {
            State? state;
            lock (_states) _states.TryGetValue(actor, out state);
            if (state is null) return Loc.T("请重新套用");
            if (!await HoldAsync(actor)) return Loc.T("找不到角色（请在 GPose 中选中目标）");
            var head = await HeadAsync(actor);
            if (head is null) return Loc.T("找不到角色（请在 GPose 中选中目标）");
            // 按相对头的位置写：算表情期间身体姿势换过也放得对
            var face = target.Where(kv => FacePose.IsFaceBone(kv.Key)).ToDictionary(kv => kv.Key, kv => FacePose.ToHead(state.Head, kv.Value));
            foreach (var bone in state.Written.Where(b => !face.ContainsKey(b) && state.Original.ContainsKey(b)))
                face[bone] = state.Original[bone];
            if (face.Count == 0) return null;
            var error = await WriteCalibratedAsync(actor, state, face.ToDictionary(kv => kv.Key, kv => FacePose.FromHead(head.Value, kv.Value)));
            if (error is not null) return error;
            lock (_states)
            {
                state.Written.UnionWith(face.Keys);
                foreach (var (bone, xf) in face) state.Current[bone] = xf;
            }
            await KeepAsync(actor);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>恢复原表情：写过的骨骼全部放回第一次套用前的样子，之后忘掉这个角色的记录。</summary>
    public async Task<string?> RestoreAsync(int actor)
    {
        await _gate.WaitAsync();
        try
        {
            State? state;
            lock (_states) _states.TryGetValue(actor, out state);
            if (state is null || state.Written.Count == 0) return null;
            if (await _applier.IdentifyAsync(actor) is { } identity && identity.FaceKey != state.FaceKey)
            {
                // 换了种族 / 脸型：记的是旧脸的位置，写上去会变形
                lock (_states) _states.Remove(actor);
                return Loc.T("角色换过脸型，原来的表情记录不能用了，请重新套用");
            }
            if (!await HoldAsync(actor)) return Loc.T("找不到角色（请在 GPose 中选中目标）");
            var head = await HeadAsync(actor);
            if (head is null) return Loc.T("找不到角色（请在 GPose 中选中目标）");
            var want = state.Written.Where(state.Original.ContainsKey)
                .ToDictionary(b => b, b => FacePose.FromHead(head.Value, state.Original[b]));
            var error = want.Count > 0 ? await WriteCalibratedAsync(actor, state, want) : null;
            if (error is not null) return error;
            lock (_states) _states.Remove(actor);
            await ReleaseAsync(actor);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BoneXf?> HeadAsync(int actor)
    {
        var pose = await _framework.RunOnFrameworkThread(() => _applier.Resolve(actor) is { } a ? _brio.GetPose(a) : null);
        return pose is not null && FacePose.Parse(pose).TryGetValue(FacePose.Head, out var head) ? head : null;
    }

    private async Task<string?> WriteCalibratedAsync(int actor, State state, IReadOnlyDictionary<string, BoneXf> want)
    {
        var bones = want.Keys.ToHashSet();
        for (var round = 0; round < MaxRounds; round++)
        {
            var written = want.ToDictionary(kv => kv.Key, kv => FacePose.Unfix(state.Fix, kv.Value));
            var error = await WriteAsync(actor, FacePose.Build(written), bones);
            if (error is not null) return error;
            var pose = await _framework.RunOnFrameworkThread(() => _applier.Resolve(actor) is { } a ? _brio.GetPose(a) : null);
            if (pose is null) return Loc.T("Brio 没有返回角色的姿势");
            var actual = FacePose.Parse(pose);
            var pairs = want.Keys.Where(actual.ContainsKey).ToArray();
            if (pairs.Length == 0) return null;
            var (dp, da) = FacePose.Residual(pairs.Select(b => (want[b], actual[b])));
            if (dp <= PositionTolerance && da <= AngleTolerance) return null;
            state.Fix = FacePose.Fit(pairs.Select(b => (written[b], actual[b])));
            _log.Debug("Posegraph expression: round {Round} off by {Mm:0.00}mm / {Deg:0.00}°, refit face offset {FixDeg:0.0}°",
                       round + 1, dp * 1000, da * 180 / MathF.PI, FacePose.Angle(state.Fix.R) * 180 / MathF.PI);
        }
        return null;   // 还差一点也不报错：已经按拟合的偏差写了 MaxRounds 次
    }

    /// <summary>写一次：直接写（BrioDirectPose，上一次没执行完就等），用不了时走 IPC；返回错误信息。</summary>
    private async Task<string?> WriteAsync(int actor, string json, HashSet<string> bones)
    {
        for (var tick = 0; tick < PendingRetryTicks; tick++)
        {
            var result = await _framework.RunOnFrameworkThread<(bool Done, bool Ipc, string? Error)>(() =>
            {
                if (!_clientState.IsGPosing || _applier.Resolve(actor) is not { } a) return (false, false, Loc.T("找不到角色（请在 GPose 中选中目标）"));
                switch (_direct.Apply(a, json, bones))
                {
                    case true: return (true, false, null);
                    case false: return (false, false, null);
                    default:
                        _log.Debug("Posegraph expression: direct write unavailable ({Problem}), using IPC", _direct.Problem ?? "?");
                        return _brio.ApplyPose(a, json) ? (true, true, null) : (false, true, Loc.T("Brio 应用姿势失败"));
                }
            });
            if (result.Error is { } e) return e;
            if (result.Done)
            {
                await _framework.DelayTicks(result.Ipc ? IpcSettleTicks : DirectSettleTicks);
                return null;
            }
            await _framework.DelayTicks(1);
        }
        return Loc.T("Brio 一直在忙，表情没写进去，请再试一次");
    }
}
