using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Posegraph.Library;

namespace Posegraph.Lighting;

/// <summary>
/// 一键布光：选一套方案，按当前角色的脸和 GPose 相机算出每盏灯摆哪，生成游戏灯。
/// 「跟随镜头」开着时相机动了灯跟着转；「跟随角色」开着时 Posegraph 给这个角色换了姿势、或角色被挪动 / 转身后自动重新读脸再摆：
/// 主光那一侧沿用手动套用时定的（脸转过正面也不左右翻），人的位置、朝向在 FollowSeconds 内平滑过渡过去（视频播放时不跳）。
/// 打光范围（脸 / 半身 / 全身）默认看游戏镜头拍到多少自动换，灯围着那一块的中心摆。有动态灯效的灯每帧更新。主窗口的图在图库里存过灯光时，给角色套这张图的姿势时一并恢复。
/// 照谁（设置 LightPeople）：单人 = 只照主窗口选的角色；一组 = 勾选的人当成一组，一套灯拉远、光斑放宽罩住所有人；
/// 每人一套 = 每个人身上各摆一套（主光都在画面同一侧，灯的范围收紧到主要照自己）；自动 = 离得近的人合用一套、远的另起一套。
/// 多人时可以选中某一套单独调（SelectGroup）：这一套有自己的一份灯，其他套照旧用共用的那份。
/// 人多灯多时最多 MaxLights 盏（离镜头远的组先不打），阴影只给离镜头最近的 MaxShadowGroups 组。
/// 退出 GPose、插件卸载时清掉所有灯。
/// </summary>
public sealed partial class LightingService : IDisposable
{
    private const int MovePollTicks = 30;          // 每隔这么多帧看一次角色挪没挪
    private const float MoveThreshold = 0.01f;     // 挪了 1 厘米以上
    private const float TurnThresholdDeg = 1f;     // 或转了 1° 以上就重新摆
    private const int FramingPollTicks = 15;       // 自动打光范围：每隔这么多帧看一次镜头拍到哪
    private const float ScreenMargin = 0.03f;      // 离画面边缘这么近（画面的比例）以内不算拍到
    private const float FollowSeconds = 0.4f;      // 跟随角色时灯平滑过渡的时间常数
    private const int MaxLights = 32;              // 多人打光时最多生成这么多盏灯（游戏能同时渲染多少还没实测，先保守）
    private const int MaxShadowGroups = 2;         // 只有离镜头最近的这么多组开阴影（阴影最费性能）
    public const float AutoGroupMeters = 2.5f;     // 自动分组：脸的水平距离在这以内的人合用一套灯

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly PoseApplier _applier;
    private readonly Configuration _config;
    private readonly GameLights _lights;
    private readonly List<(nint Handle, LightKind Kind)> _spawned = [];
    private readonly IGameGui _gameGui;
    private readonly Stopwatch _clock = Stopwatch.StartNew();   // 动态灯效的时间
    private List<Subject> _people = [];  // 读到的被照的人（第一个是主窗口选的角色）
    private List<Subject>? _targets;     // 跟随角色读到的新位置：_people 每帧往它靠
    private float? _side;                // 主光那一侧：手动套用时定，跟随时沿用
    private List<(Vector3 A, Vector3 B)> _body = [];
    private Vector3? _lastCamera;
    private int _tick;
    private int? _actor;                 // 打光的角色（同主窗口的选法，null 为 GPose 目标）
    private List<int> _indices = [];     // 读脸时各人的对象序号：盯他们挪没挪
    private List<(Vector3 Position, Quaternion Rotation)> _models = [];
    private bool _following;             // 正在因为角色动了重新摆
    private string? _lastImage;          // 上次套姿势时主窗口的图（换了图才从图库恢复灯光）

    /// <summary>sigs：找遮罩片用的游戏函数；custom：自定义遮罩片图片（离线预览都传 null）。</summary>
    public LightingService(IFramework framework, IClientState clientState, PoseApplier applier, Configuration config, IGameGui gameGui,
                           ISigScanner? sigs = null, CustomGobos? custom = null)
    {
        Custom = custom;
        _lights = new GameLights(sigs, custom);
        _framework = framework;
        _clientState = clientState;
        _applier = applier;
        _config = config;
        _gameGui = gameGui;
        _framework.Update += OnUpdate;
        _applier.Applied += OnPoseApplied;
    }

    /// <summary>当前套用的方案（灯可在界面里逐盏改，改的是这份拷贝）；null 为没有灯。</summary>
    public LightRig? Active { get; private set; }

    /// <summary>
    /// 正在调的灯：选中了某一套就是那一套自己的一份，否则是所有套共用的那份（逐盏调整、3D 布光、照片配色都改它）。
    /// </summary>
    public List<LightSpec> Lights
    {
        get => EditKey is { } key && _overrides.TryGetValue(key, out var own) ? own : _shared;
        private set
        {
            if (EditKey is { } key && _overrides.ContainsKey(key)) _overrides[key] = value;
            else _shared = value;
        }
    }

    private List<LightSpec> _shared = [];                                    // 所有套共用的灯
    private readonly Dictionary<string, List<LightSpec>> _overrides = new();  // 单独调过的套（键：这套照的人，见 GroupKeys）

    /// <summary>选中单独调的那一套（Groups 的下标）；null 为所有套一起调。</summary>
    public int? SelectedGroup { get; private set; }

    private string? EditKey => SelectedGroup is { } g && g < GroupKeys.Count ? GroupKeys[g] : null;

    /// <summary>每一套照的人（对象序号）和据此生成的键（同一批人换了站位还认得出是同一套）。</summary>
    public IReadOnlyList<int[]> GroupMembers { get; private set; } = [];

    public IReadOnlyList<string> GroupKeys { get; private set; } = [];

    /// <summary>第 g 套用的灯：单独调过的用自己的，否则用共用的。</summary>
    public List<LightSpec> LightsFor(int g) => g < GroupKeys.Count && _overrides.TryGetValue(GroupKeys[g], out var own) ? own : _shared;

    public bool IsOwn(int g) => g < GroupKeys.Count && _overrides.ContainsKey(GroupKeys[g]);

    /// <summary>
    /// 选中某一套单独调：第一次选时从共用的那份复制一份给它。回到「所有套一起调」时，单独那份和共用的一样（没改过）就去掉，
    /// 以后改共用的它也跟着变。
    /// </summary>
    public void SelectGroup(int? group)
    {
        if (SelectedGroup is { } old && old < GroupKeys.Count && _overrides.TryGetValue(GroupKeys[old], out var own) && own.SequenceEqual(_shared))
            _overrides.Remove(GroupKeys[old]);
        SelectedGroup = group is { } g && g >= 0 && g < GroupKeys.Count && GroupKeys.Count > 1 ? g : null;
        if (EditKey is { } key && !_overrides.ContainsKey(key)) _overrides[key] = [.. _shared];
        SelectedLight = null;
    }

    /// <summary>第 g 套恢复成和其他套一样（去掉它单独的那份）。</summary>
    public void ResetGroup(int g)
    {
        if (g < GroupKeys.Count && _overrides.Remove(GroupKeys[g]))
        {
            if (SelectedGroup == g) _overrides[GroupKeys[g]] = [.. _shared];   // 还选着就接着单独调，从共用的重新开始
            Refresh();
        }
    }

    public RigTweaks Tweaks { get; set; } = RigTweaks.Default;

    public bool HasLights => _spawned.Count > 0;

    public string? Error { get; private set; }

    /// <summary>3D 视图里选中的灯（Lights 的下标）。</summary>
    public int? SelectedLight { get; set; }

    /// <summary>独显：只亮这一盏（其他灯保留但不发光）；Muted：关掉的灯。都不改方案本身，存方案时照常保存。</summary>
    public int? Solo { get; set; }

    public HashSet<int> Muted { get; } = [];

    /// <summary>正在调的那一组（选中的那套，否则主角那一组；读到的人已按打光范围、分组定好灯的中心）：3D 视图、拖灯反算用。</summary>
    public Subject? Subject => Groups.Count == 0 ? null : Groups[SelectedGroup is { } g && g < Groups.Count ? g : 0];

    /// <summary>现在打光的各组（第一组含主窗口选的角色），每组一套灯。</summary>
    public IReadOnlyList<Subject> Groups { get; private set; } = [];

    /// <summary>被照的人数；灯太多时没打的组数（离镜头远的）。</summary>
    public int PeopleCount => _people.Count;

    public int DroppedGroups { get; private set; }

    /// <summary>现在打着的每盏灯（世界坐标）：名字、第几套、状态、离那套中心多远（米）。导出到 Blender 用。</summary>
    public IReadOnlyList<(string Name, int Group, LightState State, float Distance)> WorldLights { get; private set; } = [];

    /// <summary>勾选要一起照的其他角色（主窗口角色列表的序号，Plugin 接上：列表里没被去掉勾的）。</summary>
    public Func<IReadOnlyList<int>>? Others { get; set; }

    /// <summary>灯光窗口里去掉勾的角色（不照）。</summary>
    public HashSet<int> Excluded { get; } = [];

    /// <summary>现在的打光范围：设置里选了就是它，「自动」时看游戏镜头拍到多少。</summary>
    public LightFraming Framing { get; private set; }

    /// <summary>读脸时顺带记下的身体骨架（世界坐标线段），3D 视图里画人。</summary>
    public IReadOnlyList<(Vector3 A, Vector3 B)> Body => _body;

    /// <summary>GPose 相机（每帧更新）。摆灯时用它的位置；3D 视图里画镜头。</summary>
    public CameraPose? CameraPose { get; private set; }

    /// <summary>灯摆的时候用的镜头位置：跟随镜头时是当前镜头，否则是套用 / 重新摆时的镜头。</summary>
    public Vector3? Camera => _config.LightFollowCamera ? CameraPose?.Position ?? _lastCamera : _lastCamera;

    /// <summary>动态灯效的时间（秒）。</summary>
    public float Time => (float)_clock.Elapsed.TotalSeconds;

    /// <summary>主窗口当前的图（图库哈希）和它存的灯光；没有为 null。由 Plugin 接上。</summary>
    public Func<(string Image, SavedLighting? Saved)?>? CurrentImage { get; set; }

    /// <summary>自动做的事（跟随角色、从图库恢复）的结果，给灯光窗口的标题栏显示。</summary>
    public event Action<string, bool>? Notice;

    /// <summary>这个游戏版本能不能让游戏按路径加载遮罩片（见 GameLights；不能时游戏自带的图也自己做贴图挂上去）。</summary>
    public bool GoboSupported => _lights.GoboSupported;

    /// <summary>
    /// 正在拖遮罩片的滑条：加工过的遮罩片先做小图挂上（跟手）；松开（设回 false）时重摆一次，换成正式的（做好之前小图先留着）。
    /// </summary>
    public bool GoboDragging
    {
        get => _lights.DraftGobos;
        set
        {
            if (_lights.DraftGobos == value) return;
            _lights.DraftGobos = value;
            if (!value) Refresh();
        }
    }

    /// <summary>能不能用遮罩片（游戏函数找到了，或能自己做贴图）。</summary>
    public bool GoboAvailable => _lights.GoboAvailable;

    /// <summary>自定义遮罩片（文档\Posegraph\Gobos 里的图片）；离线预览为 null。</summary>
    public CustomGobos? Custom { get; }

    /// <summary>这张遮罩片（加工后）为什么用不了；能用（或还在读、还在加工）时为 null。</summary>
    public string? GoboError(string gobo, GoboFx? fx = null)
    {
        var r = GoboRef.Of(gobo, fx);
        if (r.Baked || !GoboSupported)
            return Custom is null ? r.UsesCustom ? Loc.T("这里用不了自定义图片") : null : Custom.ErrorOf(r);
        return _lights.FailedGobos.Contains(gobo) ? Loc.T("游戏没能加载这张贴图（路径不对，或这个游戏版本没有）") : null;
    }

    /// <summary>重新读自定义图片（文件夹里的图改了）：灯上的先摘掉，按新图重挂。</summary>
    public void ReloadCustom() => _framework.RunOnFrameworkThread(() =>
    {
        _lights.ForgetCustom();
        Custom?.Reload();
        Rebuild();
    });

    /// <summary>第 i 盏灯的遮罩片加工改成 fx（默认值存成 null）。</summary>
    public void SetGoboFx(int i, GoboFx? fx)
    {
        if (i < 0 || i >= Lights.Count) return;
        Lights[i] = Lights[i] with { GoboFx = GoboFx.Normalize(fx) };
        Refresh();
    }

    /// <summary>
    /// 第 i 盏灯（照现在选的那一组）摆出来的样子：位置、朝向、光斑角度、光锥在人那里的半宽（GoboBeam）。没人、没这盏灯为 null。
    /// 遮罩片窗口用它算片子在光路里的位置、拿和灯上同一份加工结果。
    /// </summary>
    public LightState? StateOf(int i)
    {
        if (Subject is not { } subject || i < 0 || i >= Lights.Count) return null;
        var states = LightRigs.Solve(Lights, subject, Camera, Tweaks, Time);
        return i < states.Count ? states[i] : null;
    }

    /// <summary>
    /// 第 i 盏灯的动态遮罩片现在怎样：做到第几帧（Progress）、为什么放不了（Error）。没动、做好了都为 null。
    /// 按第一套灯算（多套时别的套光锥宽窄不同，各做各的）。
    /// </summary>
    public ((int Done, int Total)? Progress, string? Error) MotionStatus(int i)
    {
        if (GoboRefOf(i) is not { } gobo || GoboMotion.Normalize(Lights[i].GoboMotion) is not { } motion) return (null, null);
        gobo = gobo.WithDraft(false);
        return (_lights.MotionProgress(gobo, motion), _lights.MotionError(gobo, motion));
    }

    /// <summary>这里能不能放动态遮罩片（离线预览不能）。</summary>
    public bool MotionAvailable => _lights.MotionAvailable;

    /// <summary>第 i 盏灯挂的遮罩片（和 GameLights 挂到灯上的是同一份：同样的光锥宽窄、草稿与否）。没挂为 null。</summary>
    public GoboRef? GoboRefOf(int i)
    {
        if (i < 0 || i >= Lights.Count || Lights[i] is not { Gobo: { } gobo } light || !LightKinds.HasGobo(light.Kind)) return null;
        var state = StateOf(i);
        return GoboRef.Of(gobo, light.GoboFx, state?.GoboBeam ?? 0f, state?.SpotAngle ?? light.SpotAngle, GoboDragging);
    }

    /// <summary>把第 i 盏灯（正在调的那一套）的遮罩片换成 gobo（null 去掉）。加工（大小、位置、叠加…）保留。点光、灯管投不出图案，换成聚光。返回是否改了种类。</summary>
    public bool SetGobo(int i, string? gobo)
    {
        if (i < 0 || i >= Lights.Count) return false;
        var light = Lights[i];
        var toSpot = gobo is not null && !LightKinds.HasGobo(light.Kind);
        Lights[i] = light with { Gobo = gobo, Kind = toSpot ? LightKind.Spot : light.Kind };
        Refresh();
        return toSpot;
    }

    /// <summary>这盏灯现在是否发光（独显 / 关掉之后）。</summary>
    public bool IsLit(int i) => Solo is { } s ? s == i : !Muted.Contains(i);

    /// <summary>所有方案：内置 + 自己存的。</summary>
    public IEnumerable<LightRig> Rigs => LightRigs.Builtin.Concat(CustomRigs);

    public IEnumerable<LightRig> CustomRigs => _config.LightRigs.Select(json =>
    {
        try { return JsonSerializer.Deserialize<LightRig>(json); }
        catch (JsonException) { return null; }
    }).OfType<LightRig>();

    /// <summary>读角色的脸，套用方案。actor 同主窗口（null 为 GPose 目标）。返回失败原因，成功为 null。
    /// follow：跟随角色的自动重摆——主光那一侧沿用之前的，人的位置平滑过渡过去。
    /// fresh：新套一套方案（记下每盏灯原来的样子，「恢复原样」回到这里）；重新摆、跟随角色时为 false。</summary>
    public async Task<string?> ApplyAsync(LightRig rig, int? actor, bool follow = false, bool fresh = true)
    {
        var version = _clearVersion;
        var read = await ReadPeopleAsync(actor);
        if (version != _clearVersion) return Error = null;   // 读脸途中点了「关掉所有灯」或退出了 GPose
        if (read.Count == 0) return Error = Loc.T("读不到角色的脸（不在 GPose、没选角色或 Brio 不可用）");
        if (!follow || _side is null)
            _side = await _framework.RunOnFrameworkThread(() => LightRigs.SideOf(read[0].Subject, GposeCamera.WorldPosition()));
        var people = read.Select(r => r.Subject with { Side = _side }).ToList();
        var samePeople = read.Select(r => r.Index).SequenceEqual(_indices);
        _indices = [.. read.Select(r => r.Index)];
        _models = [.. read.Select(r => (r.Position, r.Rotation))];
        _body = [.. read.SelectMany(r => r.Body)];
        _actor = actor;
        if (follow && samePeople && _people.Count > 0 && Active?.Id == rig.Id && _shared.Count == rig.Lights.Length)
        {
            _targets = people;   // 平滑过渡：OnUpdate 每帧靠过去
            return Error = null;
        }
        _people = people;
        _targets = null;
        Framing = await _framework.RunOnFrameworkThread(() => ResolveFraming(people));
        if (Active?.Id != rig.Id || _shared.Count != rig.Lights.Length)
        {
            SelectedLight = Solo = null;
            Muted.Clear();
        }
        if (Active?.Id != rig.Id)
        {
            _overrides.Clear();
            SelectedGroup = null;
        }
        Active = rig;
        _shared = WithIds(rig.Lights);
        if (fresh)
        {
            UseRigTweaks(rig);
            RememberOriginal();
        }
        if (!follow) _lastCamera = null;   // 新套 / 重新摆：按现在的镜头摆（不跟随镜头时之后就锁在这个镜头上）
        await _framework.RunOnFrameworkThread(() =>
        {
            if (version == _clearVersion) Rebuild();
            else ClearNow();
        });
        return Error = null;
    }

    private volatile int _clearVersion;                          // 关掉所有灯、退出 GPose 时加一：还在读脸的打光作废
    private (RigTweaks Own, RigTweaks Before)? _rigTweaks;       // 现在的整体调整来自自存方案，以及套它之前的

    /// <summary>套自存方案时用它存的整体亮度、冷暖；换到没存这些的方案时回到之前的（中间自己又调过就不动）。</summary>
    private void UseRigTweaks(LightRig rig)
    {
        if (_rigTweaks is { } last && Tweaks == last.Own) Tweaks = last.Before;
        _rigTweaks = null;
        if (rig.Tweaks is not { } own) return;
        _rigTweaks = (own, Tweaks);
        Tweaks = own;
    }

    /// <summary>角色动过后重新读脸，再摆一次。</summary>
    public async Task<string?> ReplaceAsync(int? actor, bool follow = false)
        => Active is { } rig ? await ApplyAsync(rig with { Lights = [.. _shared] }, actor, follow, fresh: false) : null;

    /// <summary>界面改了某盏灯或全局微调：按已读到的脸重摆（不重新读角色）。</summary>
    public void Refresh() => _framework.RunOnFrameworkThread(Rebuild);

    /// <summary>照片配色：按照片给现在的灯换颜色（见 LightRigs.WithPhotoColors）。返回换了颜色的盏数和加上的盏数。</summary>
    public (int Changed, int Added) ApplyPhotoColors(Backend.PhotoLighting photo)
    {
        var before = Lights;
        Lights = WithIds(LightRigs.WithPhotoColors(before, photo));
        var changed = before.Where((l, i) => !LightRigs.SameColor(l, Lights[i])).Count();
        if (Lights.Count != before.Count) Solo = null;
        Refresh();
        return (changed, Lights.Count - before.Count);
    }

    public void Clear() => _framework.RunOnFrameworkThread(ClearNow);

    /// <summary>退出了 GPose（由 Plugin 和 OnUpdate 调用）：灯清掉，读到的人、位置也作废，下次进来重新读。</summary>
    public void LeaveGpose()
    {
        ClearNow();
        ClearHistory();
        _people = [];
        _targets = null;
        _indices = [];
        _models = [];
        _body = [];
        _side = null;
        _lastCamera = null;
    }

    private void ClearNow()
    {
        _clearVersion++;
        _lights.DestroyAll();
        _spawned.Clear();
        Active = null;
        WorldLights = [];
        _shared = [];
        _overrides.Clear();
        SelectedGroup = null;
        SelectedLight = Solo = null;
        Muted.Clear();
    }

    /// <summary>把当前的灯（含逐盏改过的）存成自己的方案，并把它当成现在套着的方案：之后「恢复原样」回到存的这一份。</summary>
    public void SaveCustom(string name)
    {
        var rig = new LightRig($"custom-{DateTime.Now:yyyyMMddHHmmss}", name, Loc.T("自己存的方案"), [.. Lights], Custom: true, Tweaks, Active?.Sizing ?? 1);
        _config.LightRigs.Add(JsonSerializer.Serialize(rig));
        Active = rig;
        _original = [.. rig.Lights];
        _base = rig.Lights.Where(l => l.Id is not null).ToDictionary(l => l.Id!, l => l);
    }

    public void DeleteCustom(LightRig rig)
        => _config.LightRigs.RemoveAll(json => json.Contains($"\"{rig.Id}\"", StringComparison.Ordinal));

    /// <summary>现在的灯（含逐盏改过的、整体亮度这些微调），存进图库用。没有灯时为 null。</summary>
    public SavedLighting? Snapshot()
        => Active is { } rig ? new SavedLighting(rig with { Lights = [.. _shared], Tweaks = null }, Tweaks, DateTime.Now) : null;

    /// <summary>设置改了打光范围：马上按新的范围重摆。</summary>
    public void RefreshFraming() => _framework.RunOnFrameworkThread(() =>
    {
        if (_people.Count > 0) Framing = ResolveFraming(_people);
        Rebuild();
    });

    /// <summary>
    /// 打光范围：设置里选了就用选的；「自动」时看脚、腰有没有在游戏画面里——谁的脚拍到了是全身，腰拍到了是半身，否则照脸。
    /// 必须在主线程调用。
    /// </summary>
    private LightFraming ResolveFraming(IReadOnlyList<Subject> people)
    {
        switch (_config.LightFraming)
        {
            case "face": return LightFraming.Face;
            case "half": return LightFraming.Half;
            case "full": return LightFraming.Full;
        }
        if (people.Any(s => s.Feet is { } feet && OnScreen(feet))) return LightFraming.Full;
        if (people.Any(s => s.Pelvis is { } pelvis && OnScreen(pelvis))) return LightFraming.Half;
        return LightFraming.Face;
    }

    /// <summary>按「照谁」把读到的人分组，每组合成一个打光对象（第一组含主窗口选的角色）。</summary>
    private List<Subject> ComputeGroups()
    {
        var people = _people;
        if (people.Count == 0) return [];
        var all = Enumerable.Range(0, people.Count).ToList();
        List<List<int>> sets = _config.LightPeople switch
        {
            "group" => [all],
            "each" => [.. all.Select(i => new List<int> { i })],
            "auto" => LightRigs.Cluster(people, AutoGroupMeters),
            _ => [[0]],
        };
        var indices = _indices;
        GroupMembers = [.. sets.Select(set => set.Where(i => i < indices.Count).Select(i => indices[i]).Order().ToArray())];
        GroupKeys = [.. GroupMembers.Select(m => string.Join(",", m))];
        if (SelectedGroup is { } selected && selected >= GroupKeys.Count) SelectedGroup = null;
        var sizing = Active?.Sizing ?? 1;
        return [.. sets.Select(set => LightRigs.Group([.. set.Select(i => people[i].Sized(sizing))], Framing))];
    }

    private bool OnScreen(Vector3 world)
    {
        if (!_gameGui.WorldToScreen(world, out var screen)) return false;
        var vp = ImGuiHelpers.MainViewport;
        var uv = (screen - vp.Pos) / vp.Size;
        return uv.X > ScreenMargin && uv.X < 1 - ScreenMargin && uv.Y > ScreenMargin && uv.Y < 1 - ScreenMargin;
    }

    private void Rebuild()
    {
        var groups = ComputeGroups();
        Groups = groups;
        if (groups.Count == 0 || !_clientState.IsGPosing) return;
        // 不跟随镜头时锁在套方案那一刻的镜头上：改颜色、换遮罩片之类重摆时灯不会跟着现在的镜头跳
        var camera = _config.LightFollowCamera || _lastCamera is null ? GposeCamera.WorldPosition() : _lastCamera;
        _lastCamera = camera;
        // 灯太多时离镜头远的组先不打（主角那一组总是打）；阴影只给离镜头最近的几组
        var keep = Math.Max(1, MaxLights / Math.Max(1, _shared.Count));
        var byDistance = Enumerable.Range(0, groups.Count)
                                   .OrderBy(g => g == 0 ? -1f : camera is { } c ? Vector3.Distance(c, groups[g].Center) : g).ToList();
        DroppedGroups = Math.Max(0, groups.Count - keep);
        var states = new List<LightState>();
        var world = new List<(string, int, LightState, float)>();
        foreach (var g in byDistance.Take(keep).Order())
        {
            var shadows = byDistance.IndexOf(g) < MaxShadowGroups;
            var specs = LightsFor(g);
            var solved = LightRigs.Solve(specs, groups[g], camera, Tweaks, Time, tight: groups.Count > 1);
            for (var i = 0; i < solved.Count; i++)
            {
                if (!IsLit(i)) solved[i] = solved[i] with { Color = Vector3.Zero };
                if (!shadows) solved[i] = solved[i] with { Shadows = false };
                if (IsLit(i)) world.Add((specs[i].Name, g, solved[i], Vector3.Distance(solved[i].Position, groups[g].Center)));
            }
            states.AddRange(solved);
        }
        WorldLights = world;
        // 原地改现有的灯（避免闪）：位置、种类都对得上的用原来那盏，其余拿同种类里多出来的；不够才新生成，用不上的最后去掉
        var old = _spawned.ToList();
        var handles = new nint[states.Count];
        for (var i = 0; i < states.Count && i < old.Count; i++)
            if (old[i].Kind == states[i].Kind)
                (handles[i], old[i]) = (old[i].Handle, (0, old[i].Kind));
        for (var i = 0; i < states.Count; i++)
            if (handles[i] == 0 && old.FindIndex(o => o.Handle != 0 && o.Kind == states[i].Kind) is var k and >= 0)
                (handles[i], old[k]) = (old[k].Handle, (0, old[k].Kind));
        _spawned.Clear();
        for (var i = 0; i < states.Count; i++)
        {
            if (handles[i] != 0) _lights.Update(handles[i], states[i]);
            else if ((handles[i] = _lights.Spawn(states[i])) == 0)
            {
                Error = Loc.T("游戏没能生成灯");
                continue;
            }
            _spawned.Add((handles[i], states[i].Kind));
        }
        foreach (var o in old.Where(o => o.Handle != 0)) _lights.Destroy(o.Handle);
    }

    private void OnUpdate(IFramework framework)
    {
        CameraPose = _clientState.IsGPosing ? GposeCamera.Pose() : null;
        if (_spawned.Count == 0) return;
        if (!_clientState.IsGPosing)
        {
            // 退出 GPose：游戏会切场景，灯必须在那之前清掉
            LeaveGpose();
            return;
        }
        _lights.Tick();   // 遮罩片贴图加载好了就交给渲染灯
        _tick++;
        if (_config.LightFollowSubject && _tick % MovePollTicks == 0 && !_following && _indices.Count > 0)
            _ = CheckMovedAsync();
        if (_targets is { } targets && targets.Count == _people.Count)
        {
            var k = 1f - MathF.Exp(-(float)framework.UpdateDelta.TotalSeconds / FollowSeconds);
            var next = _people.Zip(targets, (current, target) => current.Toward(target, k)).ToList();
            var done = next.Zip(targets).All(p => Vector3.Distance(p.First.Face, p.Second.Face) < 0.002f
                                                  && Vector3.Dot(p.First.Forward, p.Second.Forward) > 0.9999f);
            _people = done ? targets : next;
            if (done) _targets = null;
            Rebuild();
            return;
        }
        if (_config.LightFraming == "auto" && _tick % FramingPollTicks == 0 && _people.Count > 0)
        {
            var framing = ResolveFraming(_people);
            if (framing != Framing)
            {
                Framing = framing;
                Rebuild();
            }
        }
        if (_shared.Concat(_overrides.Values.SelectMany(l => l)).Any(l => l.Effect != LightEffect.None))
        {
            Rebuild();
            return;
        }
        if (!_config.LightFollowCamera || _tick % 6 != 0) return;
        if (GposeCamera.WorldPosition() is { } cam && (_lastCamera is not { } last || Vector3.Distance(cam, last) > 0.02f))
            Rebuild();
    }

    /// <summary>
    /// Posegraph 给某个角色套了姿势：主窗口的图换过且图库里存了灯光 → 恢复那套灯；否则打着光的正是这个角色 → 按新姿势重新摆。
    /// </summary>
    private void OnPoseApplied(PoseApplier.AppliedPose applied) => _ = Task.Run(async () =>
    {
        try
        {
            if (!_clientState.IsGPosing) return;
            // 套姿势要几十帧：这期间 GPose 目标换了人，就按实际套到的角色打光
            var actor = applied.Actor ?? ((await _applier.IdentifyAsync(null))?.Index == applied.Index ? null : applied.Index);
            // 拆分模式给别的角色套另一张图：主窗口这张图存的灯光和它无关
            var current = applied.Foreign ? null : CurrentImage?.Invoke();
            var newImage = current is { } c && c.Image != _lastImage;
            if (current is { } cur) _lastImage = cur.Image;
            if (newImage && _config.LightRestoreFromLibrary && current?.Saved is { } saved)
            {
                _rigTweaks = null;
                Tweaks = saved.Tweaks;
                var error = await ApplyAsync(saved.Rig, actor);
                Notice?.Invoke(error ?? Loc.F("已按图库里这张图存的灯光打光（{0}）", Loc.T(saved.Rig.Name)), error is null);
                return;
            }
            if (Active is null || !_config.LightFollowSubject || !await SameActorAsync(actor)) return;
            await FollowAsync();
        }
        catch (Exception ex)
        {
            Notice?.Invoke(ex.Message, false);
        }
    });

    private async Task<bool> SameActorAsync(int? actor)
        => actor == _actor || (await _applier.IdentifyAsync(actor))?.Index is { } a && _indices.Contains(a);

    private async Task FollowAsync()
    {
        if (_following) return;
        _following = true;
        try
        {
            var error = await ReplaceAsync(_actor, follow: true);
            if (error is not null) Notice?.Invoke(error, false);
        }
        finally { _following = false; }
    }

    /// <summary>被照的人里有人被挪动或转身（Brio 移动、换站位）：位置或朝向变了就重新读脸再摆。</summary>
    private async Task CheckMovedAsync()
    {
        var indices = _indices;
        var models = _models;
        for (var i = 0; i < indices.Count && i < models.Count; i++)
        {
            var model = await _applier.GetTransformAsync(indices[i]);
            if (model is null || _following || !ReferenceEquals(indices, _indices)) return;
            var position = new Vector3(model.Position[0], model.Position[1], model.Position[2]);
            var rotation = new Quaternion(model.Rotation[0], model.Rotation[1], model.Rotation[2], model.Rotation[3]);
            var turned = 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(rotation, models[i].Rotation)), 0f, 1f)) * 180f / MathF.PI;
            if (Vector3.Distance(position, models[i].Position) < MoveThreshold && turned < TurnThresholdDeg) continue;
            await FollowAsync();
            return;
        }
    }

    /// <summary>读到的一个人：打光对象、对象序号、模型位置朝向（盯挪动用）、身体骨架（3D 视图里画人）。</summary>
    private sealed record Person(Subject Subject, int Index, Vector3 Position, Quaternion Rotation, List<(Vector3 A, Vector3 B)> Body,
                                 Dictionary<string, Vector3> World);

    /// <summary>角色的脸、身体朝向和所有骨骼的世界坐标（自动镜头用）；读不到（不在 GPose、Brio 没响应）为 null。</summary>
    public async Task<PersonShape?> ReadShapeAsync(int? actor)
        => await ReadPersonAsync(actor) is { } person ? new PersonShape(person.Subject, person.Rotation, person.World) : null;

    /// <summary>读要照的人：主窗口选的角色在前；不是「单人」时再加上勾选的其他角色（同一个角色只算一次）。主角读不到时返回空。</summary>
    private async Task<List<Person>> ReadPeopleAsync(int? primary)
    {
        var actors = new List<int?> { primary };
        if (_config.LightPeople != "single" && Others?.Invoke() is { } others)
            actors.AddRange(others.Where(i => i != primary).Select(i => (int?)i));
        var result = new List<Person>();
        foreach (var actor in actors)
        {
            var person = await ReadPersonAsync(actor);
            if (person is null)
            {
                if (actor == primary && result.Count == 0) return [];
                continue;
            }
            if (result.All(p => p.Index != person.Index)) result.Add(person);
        }
        return result;
    }

    /// <summary>
    /// 读角色的脸：Brio 姿势里两只眼睛的中点当脸的位置，头顶方向 = 脖子 → 头，
    /// 脸朝向 = 头顶 × 角色右手方向（再用鼻子校正正负）；体型比例 = 眼睛离脚底的高度 / 人族中原的眼高。
    /// </summary>
    private async Task<Person?> ReadPersonAsync(int? actor)
    {
        if (await _applier.IdentifyAsync(actor) is not { } id) return null;
        var poseJson = await _applier.GetPoseAsync(actor);
        var model = await _applier.GetTransformAsync(id.Index);
        if (poseJson is null || model is null) return null;
        Dictionary<string, Vector3> bones;
        try
        {
            using var doc = JsonDocument.Parse(poseJson);
            bones = doc.RootElement.GetProperty("Bones").EnumerateObject()
                       .Where(b => b.Value.TryGetProperty("Position", out _))
                       .ToDictionary(b => b.Name, b => ParseVector(b.Value.GetProperty("Position").GetString()));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
        if (!bones.TryGetValue("j_kao", out var head) || !bones.TryGetValue("j_kubi", out var neck)) return null;
        var position = new Vector3(model.Position[0], model.Position[1], model.Position[2]);
        var rotation = new Quaternion(model.Rotation[0], model.Rotation[1], model.Rotation[2], model.Rotation[3]);
        var scale = new Vector3(model.Scale[0], model.Scale[1], model.Scale[2]);
        Vector3 World(Vector3 p) => position + Vector3.Transform(p * scale, rotation);

        var hasEyes = bones.TryGetValue("j_f_eye_l", out var eyeL) & bones.TryGetValue("j_f_eye_r", out var eyeR);
        var faceModel = hasEyes ? (eyeL + eyeR) / 2 : head + Vector3.Normalize(head - neck) * 0.08f;
        var face = World(faceModel);
        var up = Vector3.Normalize(World(head) - World(neck));
        Vector3 forward;
        if (hasEyes)
        {
            var right = World(eyeR) - World(eyeL);
            forward = Vector3.Normalize(Vector3.Cross(up, right));
            if (bones.TryGetValue("j_f_uhana", out var nose) && Vector3.Dot(forward, World(nose) - face) < 0) forward = -forward;
        }
        else forward = Vector3.Transform(Vector3.UnitZ, rotation);
        var eyeHeight = faceModel.Y * scale.Y;
        List<(Vector3 A, Vector3 B)> body = [.. BodyBones.Where(b => bones.ContainsKey(b.Child) && bones.ContainsKey(b.Parent))
                                                         .Select(b => (World(bones[b.Parent]), World(bones[b.Child])))];
        // 脚：脚踝、脚尖里最低的那个（站着、坐着、躺着都是离地最近的一点）
        var feet = FeetBones.Where(bones.ContainsKey).Select(b => World(bones[b])).OrderBy(p => p.Y).Cast<Vector3?>().FirstOrDefault();
        var world = bones.ToDictionary(b => b.Key, b => World(b.Value));
        var subject = new Subject(face, forward, up, Math.Clamp(eyeHeight / 1.58f, 0.4f, 1.5f))
        {
            Pelvis = bones.TryGetValue("j_kosi", out var pelvis) ? World(pelvis) : null,
            Feet = feet,
            Body = Lighting.Subject.BodySize(world),
        };
        return new Person(subject, id.Index, position, rotation, body, world);
    }

    private static readonly string[] FeetBones = ["j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r"];

    /// <summary>3D 视图里画的身体骨架（子 → 父）。</summary>
    private static readonly (string Child, string Parent)[] BodyBones =
    [
        ("j_sebo_a", "j_kosi"), ("j_sebo_b", "j_sebo_a"), ("j_sebo_c", "j_sebo_b"), ("j_kubi", "j_sebo_c"), ("j_kao", "j_kubi"),
        ("j_sako_l", "j_sebo_c"), ("j_ude_a_l", "j_sako_l"), ("j_ude_b_l", "j_ude_a_l"), ("j_te_l", "j_ude_b_l"),
        ("j_sako_r", "j_sebo_c"), ("j_ude_a_r", "j_sako_r"), ("j_ude_b_r", "j_ude_a_r"), ("j_te_r", "j_ude_b_r"),
        ("j_asi_a_l", "j_kosi"), ("j_asi_c_l", "j_asi_a_l"), ("j_asi_d_l", "j_asi_c_l"), ("j_asi_e_l", "j_asi_d_l"),
        ("j_asi_a_r", "j_kosi"), ("j_asi_c_r", "j_asi_a_r"), ("j_asi_d_r", "j_asi_c_r"), ("j_asi_e_r", "j_asi_d_r"),
    ];

    private static Vector3 ParseVector(string? s)
    {
        var p = (s ?? "").Split(',');
        return new Vector3(float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture),
                           float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture),
                           float.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture));
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _applier.Applied -= OnPoseApplied;
        // 卸载插件可能不在主线程：同步回主线程清灯
        _framework.RunOnFrameworkThread(() =>
        {
            _lights.DestroyAll();
            _spawned.Clear();
            Custom?.Dispose();
        }).Wait(TimeSpan.FromSeconds(2));
    }
}
