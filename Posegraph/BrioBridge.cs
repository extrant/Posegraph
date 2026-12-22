using Brio.API;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;

namespace Posegraph;

/// <summary>
/// Brio IPC 的薄封装。所有方法必须在游戏主线程调用（由 BridgeServer 负责切换）。
/// </summary>
public sealed class BrioBridge(IDalamudPluginInterface pi)
{
    private readonly ApiVersion _apiVersion = new(pi);
    private readonly IsAvailable _isAvailable = new(pi);
    private readonly GetAllActors _getAllActors = new(pi);
    private readonly GetPoseAsJson _getPoseAsJson = new(pi);
    private readonly LoadPoseFromJson _loadPoseFromJson = new(pi);
    private readonly FreezeActor _freezeActor = new(pi);
    private readonly GetActorSpeed _getActorSpeed = new(pi);
    private readonly SetActorSpeed _setActorSpeed = new(pi);
    private readonly ResetPose _resetPose = new(pi);
    private readonly GetModelTransform _getModelTransform = new(pi);
    private readonly SetModelTransform _setModelTransform = new(pi);

    public (int Breaking, int Feature)? TryGetApiVersion()
    {
        try { return _apiVersion.Invoke(); }
        catch { return null; }
    }

    public bool IsAvailable()
    {
        try { return _isAvailable.Invoke(); }
        catch { return false; }
    }

    /// <summary>Brio 没加载完 / 没启用时 IPC 未注册会抛异常，这里当作没有角色。</summary>
    public IGameObject[] GetActors()
    {
        try { return _getAllActors.Invoke() ?? []; }
        catch (Dalamud.Plugin.Ipc.Exceptions.IpcError) { return []; }
    }

    public string? GetPose(IGameObject actor) => _getPoseAsJson.Invoke(actor);

    public bool ApplyPose(IGameObject actor, string poseJson) => _loadPoseFromJson.Invoke(actor, poseJson);

    /// <summary>
    /// 冻结动画。Brio 导入姿势时会暂停并重置时间轴、导入后恢复原速度，
    /// 姿势以增量叠加在动画帧上，不冻结的话待机动画会继续播放导致姿势漂移。
    /// 注意：Brio 停住动画后，过 4 帧会把它倒回开头，身体会跳一下；之后要按「现在的样子」改姿势的用 Hold。
    /// </summary>
    public bool Freeze(IGameObject actor)
    {
        Keep(actor);
        return _freezeActor.Invoke(actor);
    }

    /// <summary>
    /// 把动画停在当前这一帧（只改播放速度，不像 Freeze 那样倒回开头）。返回停住前的速度（0 表示本来就停着），停不住时 null。
    /// 停住后等几帧再读姿势。
    /// </summary>
    public float? Hold(IGameObject actor)
    {
        var speed = _getActorSpeed.Invoke(actor);
        return speed == 0f || _setActorSpeed.Invoke(actor, 0f) ? speed : null;
    }

    private readonly Dictionary<int, int> _keeps = [];

    /// <summary>
    /// 记一笔「这个角色的动画要一直停着」（套了姿势、表情，或者正在编辑），返回现在的笔数。临时停住动画的一方记下当时的笔数，
    /// 恢复播放前再比一次：多了说明期间别处套了姿势，不能恢复，不然姿势会漂。
    /// </summary>
    public int Keep(IGameObject actor) => _keeps[actor.ObjectIndex] = KeepCount(actor) + 1;

    public int KeepCount(IGameObject actor) => _keeps.GetValueOrDefault(actor.ObjectIndex);

    /// <summary>恢复 Hold 之前的播放速度。</summary>
    public bool SetSpeed(IGameObject actor, float speed) => _setActorSpeed.Invoke(actor, speed);

    /// <summary>
    /// 清除 Brio 的姿势栈（每根骨骼"目标 - 当时姿势"的增量，每帧叠加，换模型后仍按骨骼名保留）。
    /// Brio 的重置会顺带重置模型位置，这里先记下再恢复，角色不会跳回原位。
    /// </summary>
    public bool ResetPoseKeepTransform(IGameObject actor)
    {
        var (position, rotation, scale) = _getModelTransform.Invoke(actor);
        if (!_resetPose.Invoke(actor, false)) return false;
        if (position is not null || rotation is not null || scale is not null)
            _setModelTransform.Invoke(actor, position, rotation, scale, false);
        return true;
    }

    /// <summary>
    /// 角色的身高系数：CharacterBase 0x2A0 和 0x2A4 两个 float 相乘（偏移照 Brio 的 BrioCharacterBase）；读不到为 1。
    /// Brio IPC 给的缩放里没有它，不乘的话身高越偏离默认值，按骨骼算出来的世界坐标偏得越多。必须在主线程调用。
    /// </summary>
    public static unsafe float Height(IGameObject actor)
    {
        var go = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
        if (go == null || go->DrawObject == null) return 1f;
        var draw = (byte*)go->DrawObject;
        var height = *(float*)(draw + 0x2A0) * *(float*)(draw + 0x2A4);
        return height is > 0.05f and < 20f ? height : 1f;
    }

    /// <summary>角色现在的模型位置、旋转、缩放（缩放含身高系数；位置、旋转和 SetModelTransform 一致）。</summary>
    public (System.Numerics.Vector3? Position, System.Numerics.Quaternion? Rotation, System.Numerics.Vector3? Scale) GetModelTransform(IGameObject actor)
    {
        var (position, rotation, scale) = _getModelTransform.Invoke(actor);
        return (position, rotation, scale is { } s ? s * Height(actor) : null);
    }

    /// <summary>移动角色（合并模式复刻站位）：世界坐标与旋转，缩放不变。</summary>
    public bool SetModelTransform(IGameObject actor, System.Numerics.Vector3 position, System.Numerics.Quaternion rotation)
        => _setModelTransform.Invoke(actor, position, rotation, null, false);
}
