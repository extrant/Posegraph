using System.Text.Json;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

namespace Posegraph;

/// <summary>插件界面用的姿势读写（HTTP 接口走 BridgeServer，写入也用这里的 WriteAsync）。</summary>
public sealed class PoseApplier(IFramework framework, IClientState clientState, ITargetManager targetManager, BrioBridge brio)
{
    private const int FreezeSettleTicks = 5;

    /// <summary>从差异很大的姿势切换时，Brio 首次应用会残留最多约 1° 偏差（头颈、手指），隔一会儿再应用一次即收敛。</summary>
    private const int SecondApplyTicks = 30;

    /// <summary>Brio 上一次导入还没执行完时最多等多久。</summary>
    private const int PendingRetryTicks = 30;

    /// <summary>Brio 的 IPC 导入过 4 帧才执行，再留几帧让读回的骨骼刷新。</summary>
    private const int ReadSettleTicks = 15;

    private readonly BrioDirectPose _direct = new();

    /// <summary>actor 为 ObjectIndex，null 表示 GPose 当前目标。必须在主线程调用。</summary>
    public IGameObject? Resolve(int? actor)
        => actor is null ? targetManager.GPoseTarget : brio.GetActors().FirstOrDefault(a => a.ObjectIndex == actor);

    public Task<string?> GetPoseAsync(int? actor) => framework.RunOnFrameworkThread(() =>
        clientState.IsGPosing && Resolve(actor) is { } a ? brio.GetPose(a) : null);

    /// <summary>读回的姿势，以及同一帧里 Brio 对这些骨骼的增量（BrioDirectPose.Stacks，读不到时 null）。</summary>
    public sealed record PoseReading(string Pose, string? Stacks);

    /// <summary>读回姿势，用来判断用户有没有在 Brio 里改过 bones。settle：刚套完，先等 Brio 把最后一遍导入执行完。</summary>
    public async Task<PoseReading?> ReadAsync(int index, IReadOnlySet<string> bones, bool settle = false)
    {
        if (settle) await framework.DelayTicks(ReadSettleTicks);
        return await framework.RunOnFrameworkThread(() =>
            clientState.IsGPosing && Resolve(index) is { } a && brio.GetPose(a) is { } pose ? new PoseReading(pose, _direct.Stacks(a, bones)) : null);
    }

    /// <summary>
    /// 角色"身份"。Key：是哪个角色（ObjectIndex + 类型 + BaseId + 名字，Glamourer 换外貌不变，Brio 删掉再新建会变）；
    /// Signature：这个角色当前的样子（Key + 骨架编号 + 外貌数据，Glamourer 换种族 / 体型时会变）。
    /// 界面按 Key 区分"换了一个角色"和"同一个角色换了外貌"：只有后者需要丢弃参考姿势、清除 Brio 残留姿势
    /// （旧角色的骨长套到新种族上会把身体拉长或压扁）。
    /// ModelReady：模型已加载（Glamourer 换种族时会重建模型，期间读到的骨长不可靠）。
    /// FaceKey：Key + 骨架编号 + 部族、脸型（只有这些会换脸部骨架，换发色、妆容不变）。
    /// </summary>
    public sealed record ActorIdentity(int Index, string Key, string Signature, string? Race, bool ModelReady, string FaceKey);

    /// <summary>必须在主线程调用。</summary>
    public unsafe ActorIdentity? Identify(int? actor)
    {
        if (!clientState.IsGPosing || Resolve(actor) is not { } a) return null;
        var model = Races.FromModel(a);
        var race = model ?? Races.FromCharacter(a);
        var customize = a is ICharacter ch ? Convert.ToHexString(ch.Customize) : "";
        var key = $"{a.ObjectIndex}:{a.ObjectKind}:{a.BaseId}:{a.Name.TextValue}";
        var face = a is ICharacter { Customize: { } c } && c.Length > (int)CustomizeIndex.FaceType
            ? $"{c[(int)CustomizeIndex.Tribe]}:{c[(int)CustomizeIndex.FaceType]}" : "";
        return new ActorIdentity(a.ObjectIndex, key, $"{key}:{race}:{customize}", race, model is not null, $"{key}:{race}:{face}");
    }

    public Task<ActorIdentity?> IdentifyAsync(int? actor) => framework.RunOnFrameworkThread(() => Identify(actor));

    /// <summary>清除 Brio 姿势栈（保留模型位置），等几帧让 Brio 读到的骨骼刷新。</summary>
    public async Task<bool> ResetPoseAsync(int? actor)
    {
        var ok = await framework.RunOnFrameworkThread(() =>
            clientState.IsGPosing && Resolve(actor) is { } a && brio.ResetPoseKeepTransform(a));
        if (ok) await framework.DelayTicks(FreezeSettleTicks);
        return ok;
    }

    /// <summary>角色现在的模型变换（合并模式复刻站位）；读不到为 null。</summary>
    public Task<Backend.ModelPose?> GetTransformAsync(int actor) => framework.RunOnFrameworkThread(() =>
    {
        if (!clientState.IsGPosing || Resolve(actor) is not { } a) return null;
        var (position, rotation, scale) = brio.GetModelTransform(a);
        if (position is not { } p || rotation is not { } r) return null;
        var s = scale ?? System.Numerics.Vector3.One;
        return new Backend.ModelPose([p.X, p.Y, p.Z], [r.X, r.Y, r.Z, r.W], [s.X, s.Y, s.Z]);
    });

    /// <summary>把角色移到世界坐标 position、朝向 rotation（合并模式复刻站位），等几帧让 Brio 读到的位置刷新。</summary>
    public async Task<bool> MoveAsync(int actor, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation)
    {
        var ok = await framework.RunOnFrameworkThread(() =>
            clientState.IsGPosing && Resolve(actor) is { } a && brio.SetModelTransform(a, position, rotation));
        if (ok) await framework.DelayTicks(FreezeSettleTicks);
        return ok;
    }

    /// <summary>
    /// 套好的一次姿势。Actor：ApplyAsync 的参数（null 是当时的 GPose 目标）；Index：实际套到的角色；Bones：姿势里有哪些骨骼；
    /// Restored：套的是备份（还原），不是新姿势；Foreign：不是主窗口现在开着的那张图（拆分模式给每个角色各套一张）。
    /// </summary>
    public sealed record AppliedPose(int? Actor, int Index, IReadOnlySet<string> Bones, bool Restored, bool Foreign = false);

    /// <summary>姿势成功套到角色上之后。灯光按新姿势重新摆、从图库恢复灯光、表情跟着头重新放用。</summary>
    public event Action<AppliedPose>? Applied;

    /// <summary>
    /// 不走 ApplyAsync 改的姿势（姿势编辑器点完成、HTTP 接口写姿势）写好之后：只有表情要跟着头走。
    /// 不触发 Applied——那会按图库恢复灯光、忘掉主窗口记着的姿势。
    /// </summary>
    public event Action<AppliedPose>? Moved;

    public void NotifyMoved(int index, IReadOnlySet<string> bones) => Moved?.Invoke(new AppliedPose(index, index, bones, false));

    /// <summary>冻结动画、等几帧再导入（否则待机动画会让姿势漂移），之后再应用一次。返回错误信息，成功为 null。</summary>
    public async Task<string?> ApplyAsync(int? actor, string poseJson, bool restored = false, bool foreign = false)
        => (await ApplyToAsync(actor, poseJson, restored, foreign)).Error;

    /// <summary>同 ApplyAsync，另外返回实际套到的角色（ObjectIndex）。</summary>
    public async Task<(string? Error, int Index)> ApplyToAsync(int? actor, string poseJson, bool restored = false, bool foreign = false)
    {
        // 开始时就定下是哪个角色：中途切换 GPose 目标，后半段不会套到别人身上
        var (error, index) = await framework.RunOnFrameworkThread<(string?, int)>(() =>
        {
            if (!clientState.IsGPosing) return (Loc.T("不在 GPose 中"), 0);
            var a = Resolve(actor);
            if (a is null) return (Loc.T("找不到角色（请在 GPose 中选中目标）"), 0);
            brio.Freeze(a);
            return (null, a.ObjectIndex);
        });
        if (error is not null) return (error, index);
        await framework.DelayTicks(FreezeSettleTicks);
        if (!await WriteAsync(index, poseJson)) return (Loc.T("Brio 应用姿势失败"), index);
        Applied?.Invoke(new AppliedPose(actor, index, BoneNames(poseJson) ?? [], restored, foreign));
        return (null, index);
    }

    /// <summary>
    /// 把姿势写到角色上（冻结、等待由调用方先做好）。第一遍直接写（BrioDirectPose）：先清掉这些骨骼上的旧增量，尤其是在 Brio 里
    /// 用 IK 拖手脚留下的——那种增量每帧都会重新解算，不清的话会把刚套好的胳膊、腿又拉走；同一帧里清完就写，画面不闪，
    /// 不在这份姿势里的骨骼（头发、用户调的表情）不动。第二遍走 IPC：收掉残差，也让 Brio 记一步撤销。
    /// once：只写第一遍（动画还在播时用，IPC 导入会把动画倒回开头）。直接写用不了时两遍都走 IPC。
    /// </summary>
    public async Task<bool> WriteAsync(int index, string poseJson, bool once = false)
    {
        _direct.Invalidate();   // Brio 可能重载过
        if (!await WriteCleanAsync(index, poseJson)) return false;
        if (once) return true;
        await framework.DelayTicks(SecondApplyTicks);
        return await framework.RunOnFrameworkThread(() => Resolve(index) is { } a && brio.ApplyPose(a, poseJson));
    }

    private async Task<bool> WriteCleanAsync(int index, string poseJson)
    {
        var bones = BoneNames(poseJson);
        for (var tick = 0; bones is { Count: > 0 } && tick < PendingRetryTicks; tick++)
        {
            // 找不到角色时 found 为 false；written 同 BrioDirectPose.Apply
            var (found, written) = await framework.RunOnFrameworkThread<(bool, bool?)>(() =>
                clientState.IsGPosing && Resolve(index) is { } a ? (true, _direct.Apply(a, poseJson, bones)) : (false, null));
            if (!found) return false;
            if (written is true) return true;
            if (written is null) break;
            await framework.DelayTicks(1);
        }
        return await framework.RunOnFrameworkThread(() => Resolve(index) is { } a && brio.ApplyPose(a, poseJson));
    }

    /// <summary>姿势 JSON 里的骨骼名；读不了时 null。</summary>
    public static HashSet<string>? BoneNames(string poseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(poseJson.TrimStart('\uFEFF'));
            return doc.RootElement.TryGetProperty("Bones", out var bones) ? [.. bones.EnumerateObject().Select(b => b.Name)] : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
