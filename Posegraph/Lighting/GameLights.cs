using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Posegraph.Lighting;

/// <summary>游戏灯的种类（和游戏里 LightShape 的值一致）。</summary>
public enum LightKind : uint
{
    Point = LightShape.PointLight,   // 向四周发光
    Spot = LightShape.SpotLight,     // 沿自身 +Z 方向的锥形光
    Flat = LightShape.FlatLight,     // 沿自身 +Z 方向的平行四边形面光
    Line = 5,                        // 灯管：沿自身 X 轴、长度 = 场景灯缩放 X 的线光（ClientStructs 没列，见 GameLights 说明）
}

/// <summary>距离衰减曲线（和游戏 Render.Light.FalloffType 的值一致）：线性衰减慢、平方是真实灯、立方很快变暗。</summary>
public enum LightDecay : uint
{
    Linear = 0,
    Quadratic = 1,
    Cubic = 2,
}

public static class LightKinds
{
    /// <summary>能挂遮罩片（投图案）的灯：聚光、面光。</summary>
    public static bool HasGobo(LightKind kind) => kind is LightKind.Spot or LightKind.Flat;

    /// <summary>有朝向的灯（灯头对着哪、旋转有意义）：点光以外的都是。</summary>
    public static bool Aimed(LightKind kind) => kind != LightKind.Point;

    /// <summary>衰减的幂次（线性 1、平方 2、立方 3）。</summary>
    public static int Power(LightDecay decay) => (int)decay + 1;
}

/// <summary>
/// 一盏灯的世界状态。Color 是线性 RGB、不封顶：大小当亮度、比例当色相（游戏默认约 20）。
/// Gobo：遮罩片（游戏贴图路径或 custom:文件名，见 Gobos、CustomGobos）；GoboFx：遮罩片的加工（null 为没加工）；
/// GoboBeam：光锥在人那里的半宽（米，沿灯轴到人的距离 × tan(光斑半角)），遮罩片按米摆在光路里，做图要用。
/// Length：灯管长度（米，只有灯管用）；Decay：衰减曲线；Skew：面光斜切（度，X 上下、Y 左右，只有面光用）；
/// SceneShadows：投影时场景物体也挡光（不只角色）；Specular：照出高光（关掉只给亮度、皮肤眼睛上没有反光点）。
/// GoboMotion：动态遮罩片（null 为不动），见 GoboAnimator。
/// </summary>
public sealed record LightState(
    LightKind Kind, Vector3 Position, Quaternion Rotation, Vector3 Color, float Range,
    float SpotAngle = 45f, float Softness = 0.5f, bool Shadows = false, float Falloff = 1f, string? Gobo = null, GoboFx? GoboFx = null,
    float GoboBeam = 0f, float Length = 0f, LightDecay Decay = LightDecay.Quadratic, Vector2 Skew = default,
    bool SceneShadows = false, bool Specular = true, GoboMotion? GoboMotion = null);

/// <summary>
/// Posegraph 自己生成的游戏灯（除遮罩片外只用 FFXIVClientStructs 公开的结构和函数）。
/// 所有方法都必须在游戏主线程调用；退出 GPose 前要 DestroyAll（游戏切场景时这些灯会失效）。
/// Brio 会把这些灯列进它的「世界灯」候选里，但不会自动接管。
/// <para>
/// 遮罩片（实验）：游戏加载地图里的场景灯时，按灯数据里的 TexturePath 调一个函数（SetTextureSig）把贴图挂到场景灯 +0x98
/// （ProjectedCubemapTexture），场景灯 +0x89 的低 4 位记贴图状态（1 待处理、2 加载中、3 就绪、4 失败）；
/// 之后 UpdateRender 等贴图加载好，把它拷到渲染灯 +0x120（带引用计数），渲染时按它挡光。
/// 这个函数不释放已经挂着的贴图，所以换贴图前先自己把场景灯和渲染灯上的旧贴图都释放掉。
/// 以上是在国服 ffxiv_dx11.exe 里用 IDA 反编译确认的（LGB 灯的初始化、场景灯的 UpdateRender / 析构）。
/// 自定义图片、加工过的图不走这条路：CustomGobos 做好游戏贴图，直接挂到渲染灯上；
/// 特征码找不到（别的版本）时游戏自带的图也这样挂（用 Dalamud 从游戏数据读出来）。
/// </para>
/// <para>
/// 灯管（形状 5）同样是反编译查到的：游戏带 linelighting.shpk；加载地图灯时只有形状 5 会把布局里的缩放拷到场景灯上；
/// 算灯范围的函数对形状 5 把包围半径加上「缩放 X 的一半」（所以灯管沿自身 X 轴、总长 = 缩放 X）；阴影按点光那样用立方体阴影图。
/// 面光斜切（渲染灯 +0x70）游戏按弧度用（直接 sinf），衰减曲线（+0x68）GPose 自己调灯时也会改。
/// </para>
/// </summary>
public sealed unsafe class GameLights : IDisposable
{
    private const string SetTextureSig = "40 53 48 83 EC ?? 48 8B D9 C7 44 24 ?? 78 65 74 00 33 C9";   // 带 "tex" 扩展名常量
    private const string ClassifyPathSig = "40 53 48 83 EC ?? 44 0F BE 02 4C 8B CA 0F BE 42 02 48 8B D9 41 C1 E0 08 44 0B C0 41 81 F8 61 63 00 00";
    private const int TextureStateOffset = 0x89;      // 场景灯：低 4 位是贴图状态（ClientStructs 里这个字节叫 OutlineFlags，灯另作他用）
    private const int RenderTextureOffset = 0x120;    // 渲染灯上的贴图（Kernel.Texture*）
    private const byte StatePending = 1;
    private const byte StateLoading = 2;

    private readonly List<nint> _lights = [];
    private readonly Dictionary<nint, GoboRef> _gobos = [];   // 挂着遮罩片的灯 → 遮罩片
    private readonly delegate* unmanaged<SceneLight*, uint*, byte*, byte> _setTexture;
    private readonly delegate* unmanaged<uint*, byte*, uint*> _classifyPath;
    private readonly CustomGobos? _custom;
    private readonly HashSet<nint> _waiting = [];   // 自己做的贴图还没好、等着挂上去的灯
    private readonly GoboAnimator? _animator;
    private readonly Dictionary<nint, (GoboRef Gobo, GoboMotion Motion)> _motions = [];   // 遮罩片在动的灯
    private readonly long _start = Environment.TickCount64;

    /// <summary>
    /// sigs 为 null（离线预览）或特征码找不到时游戏自带的遮罩片也走自己做贴图那条路；custom 为 null 时只能用游戏自带的
    /// （自己做的贴图直接挂到渲染灯上，不需要那两个游戏函数）。
    /// </summary>
    public GameLights(ISigScanner? sigs = null, CustomGobos? custom = null)
    {
        _custom = custom;
        if (custom is not null) _animator = new GoboAnimator(custom, custom.ReadCaustics);
        if (sigs is null || !sigs.TryScanText(SetTextureSig, out var set) || !sigs.TryScanText(ClassifyPathSig, out var classify)) return;
        _setTexture = (delegate* unmanaged<SceneLight*, uint*, byte*, byte>)set;
        _classifyPath = (delegate* unmanaged<uint*, byte*, uint*>)classify;
    }

    public int Count => _lights.Count;

    /// <summary>这个游戏版本能不能让游戏按路径加载遮罩片（不能时游戏自带的图也自己做贴图挂上去）。</summary>
    public bool GoboSupported => _setTexture != null && _classifyPath != null;

    /// <summary>拖滑条中：加工过的遮罩片先挂小图（草稿），松开后换正式的。</summary>
    public bool DraftGobos { get; set; }

    /// <summary>能不能用遮罩片。</summary>
    public bool GoboAvailable => GoboSupported || _custom is not null;

    /// <summary>游戏没能加载的遮罩片贴图（路径不对、这个版本没有）：不再重试，界面上提示。</summary>
    public HashSet<string> FailedGobos { get; } = [];

    /// <summary>
    /// 每帧调：游戏自带的遮罩片还在加载的灯调 UpdateRender（加载好后游戏会把贴图交给渲染灯）；
    /// 自己做的贴图好了就挂上去。
    /// </summary>
    public void Tick()
    {
        foreach (var handle in _gobos.Keys)
        {
            var light = (SceneLight*)handle;
            if ((*((byte*)light + TextureStateOffset) & 0xF) == StateLoading) light->UpdateRender();
        }
        foreach (var handle in _waiting.ToList())
            if (!_gobos.TryGetValue(handle, out var gobo) || Attach((SceneLight*)handle, gobo))
                _waiting.Remove(handle);
        if (_animator is null) return;
        // 动态遮罩片：做好了就换上这一刻该放的那一帧（没做好时灯上是静止的那张）；拖滑条时不做新的
        var seconds = (Environment.TickCount64 - _start) / 1000.0;
        foreach (var (handle, (gobo, motion)) in _motions)
            if (_animator.Texture(gobo, motion, seconds, make: !DraftGobos) is var frame && frame != 0)
                Put((SceneLight*)handle, (KernelTexture*)frame);
        _animator.Tick();
    }

    /// <summary>动态遮罩片做到第几帧（界面显示「处理中」）；没在做为 null。</summary>
    public (int Done, int Total)? MotionProgress(GoboRef gobo, GoboMotion motion) => _animator?.Progress(gobo, motion);

    /// <summary>动态遮罩片为什么放不了；没问题为 null。</summary>
    public string? MotionError(GoboRef gobo, GoboMotion motion) => _animator?.ErrorOf(gobo, motion);

    /// <summary>这里能不能放动态遮罩片（离线预览不能）。</summary>
    public bool MotionAvailable => _animator is not null;

    /// <summary>
    /// 自定义图片换过（文件夹里的图改了、点了刷新）：挂着自定义图片的灯先摘掉，下次 Apply 重新挂。
    /// </summary>
    public void ForgetCustom()
    {
        foreach (var (handle, gobo) in _gobos.Where(kv => kv.Value.UsesCustom).ToList())
        {
            ClearGobo((SceneLight*)handle);
            _gobos.Remove(handle);
            _waiting.Remove(handle);
        }
    }

    /// <summary>
    /// 把自己做的贴图直接挂到渲染灯上（加一份引用，换掉的那张减一份）。之前挂的图在新图做好之前一直留着（拖滑条不闪）。
    /// 挂之前把游戏按路径加载的贴图资源释放掉，再让游戏按「没有资源贴图」处理完（状态从待处理变成就绪），
    /// 之后游戏的 UpdateRender 不会再动渲染灯上的贴图。
    /// 返回 true 表示处理完了（挂上了，或这张图用不了、不用再等——用不了时摘掉旧图）。
    /// </summary>
    private bool Attach(SceneLight* light, GoboRef gobo)
    {
        if (_custom is null) return true;
        var texture = (KernelTexture*)_custom.Texture(gobo);
        if (texture == null)
        {
            if (_custom.ErrorOf(gobo) is not null)
            {
                ClearGobo(light);
                return true;
            }
            // 还没做好：先挂同一张图最近做好的那份（拖滑条时灯跟着走，落后一两帧），接着等现在这份
            if ((KernelTexture*)_custom.LatestTexture(gobo) is var latest && latest != null) Put(light, latest);
            return false;
        }
        Put(light, texture);
        return true;
    }

    /// <summary>把贴图挂到渲染灯上（见 Attach）。</summary>
    private static void Put(SceneLight* light, KernelTexture* texture)
    {
        if (light->ProjectedCubemapTexture is var resource && resource != null)
        {
            light->ProjectedCubemapTexture = null;
            ((ResourceHandle*)resource)->DecRef();
            SetState(light, StatePending);
        }
        if ((*((byte*)light + TextureStateOffset) & 0xF) == StatePending) light->UpdateRender();
        var slot = (KernelTexture**)((byte*)light->RenderLight + RenderTextureOffset);
        var old = *slot;
        if (old == texture) return;
        texture->IncRef();
        *slot = texture;
        if (old != null) old->DecRef();
    }

    public nint Spawn(LightState state)
    {
        var light = SceneLight.Create((LightShape)state.Kind, default(InteropGenerator.Runtime.CStringPointer), null);   // 不指定灯池名（同 GPose 里新建的灯）
        if (light == null) return 0;
        if (light->RenderLight == null)
        {
            Free(light);
            return 0;
        }
        var render = light->RenderLight;
        render->Transform = (Transform*)&light->Position;     // 渲染用的灯读场景对象自己的位置 / 朝向 / 缩放
        render->MaxRange = RenderLight.UnlimitedMaxRange;      // 和 GPose 自带的灯一样不按范围剔除
        render->CharacterShadowRange = 110f;   // 游戏算范围时把这里当包围半径（灯管再加半长），给大一点不被剔掉
        render->ShadowPlaneNear = 0.01f;
        render->ShadowPlaneFar = 17f;
        Apply(light, state);
        _lights.Add((nint)light);
        return (nint)light;
    }

    /// <summary>改一盏已生成的灯；不是本类生成的或已经销毁的忽略。</summary>
    public bool Update(nint handle, LightState state)
    {
        if (!_lights.Contains(handle)) return false;
        Apply((SceneLight*)handle, state);
        return true;
    }

    public void SetVisible(nint handle, bool visible)
    {
        if (_lights.Contains(handle)) ((SceneLight*)handle)->IsVisible = visible;
    }

    public void Destroy(nint handle)
    {
        _gobos.Remove(handle);
        _waiting.Remove(handle);
        _motions.Remove(handle);
        if (_lights.Remove(handle)) Free((SceneLight*)handle);
    }

    public void DestroyAll()
    {
        foreach (var handle in _lights) Free((SceneLight*)handle);
        _lights.Clear();
        _gobos.Clear();
        _waiting.Clear();
        _motions.Clear();
    }

    public void Dispose()
    {
        DestroyAll();
        _animator?.Dispose();
    }

    /// <summary>
    /// 换遮罩片：和现在挂的一样就不动。自己做贴图的（自定义图片、加工过的、游戏函数找不到时）等贴图好了换上去（旧图先留着）；
    /// 让游戏按路径加载的，先释放旧的（场景灯上的贴图资源、渲染灯上的贴图），状态回到「待处理」，
    /// 再让游戏加载新的，状态变成「加载中」，Tick 里等它加载好。点光不投图案，传 null。
    /// </summary>
    private void SetGobo(SceneLight* light, GoboRef? gobo)
    {
        var key = (nint)light;
        var current = _gobos.GetValueOrDefault(key);
        if (current == gobo) return;
        // 遮罩片在动的灯也自己挂（动画帧要换到渲染灯上，游戏按路径加载的会把它盖掉）
        if (gobo is not null && _custom is not null && (gobo.Baked || !GoboSupported || _motions.ContainsKey(key)))
        {
            _gobos[key] = gobo;
            if (Attach(light, gobo)) _waiting.Remove(key);
            else _waiting.Add(key);   // 图还在读 / 加工：Tick 里好了再挂
            return;
        }
        if (current is not null || light->ProjectedCubemapTexture != null)
        {
            ClearGobo(light);
            _gobos.Remove(key);
            _waiting.Remove(key);
        }
        if (gobo is null || gobo.Baked) return;
        var path = gobo.Gobo;
        if (!GoboSupported || FailedGobos.Contains(path)) return;
        var bytes = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        var category = uint.MaxValue;
        byte ok;
        fixed (byte* p = bytes)
        {
            _classifyPath(&category, p);   // 按路径定资源分类（bg / bgcommon …），游戏加载场景灯时也是先这样算
            ok = _setTexture(light, &category, p);
        }
        if (ok == 0)
        {
            FailedGobos.Add(path);
            SetState(light, StatePending);   // 游戏把状态记成失败了：改回待处理，灯照常亮（没有图案）
            return;
        }
        _gobos[key] = gobo;
        light->UpdateRender();   // 贴图已经在缓存里的话这一下就交给渲染灯了
    }

    private static void ClearGobo(SceneLight* light)
    {
        var resource = light->ProjectedCubemapTexture;
        light->ProjectedCubemapTexture = null;
        if (resource != null) ((ResourceHandle*)resource)->DecRef();
        var slot = (KernelTexture**)((byte*)light->RenderLight + RenderTextureOffset);
        var texture = *slot;
        *slot = null;
        if (texture != null) texture->DecRef();
        SetState(light, StatePending);
    }

    private static void SetState(SceneLight* light, byte state)
    {
        var flags = (byte*)light + TextureStateOffset;
        *flags = (byte)((*flags & 0xF0) | state);
    }

    private void Apply(SceneLight* light, LightState s)
    {
        light->Position = s.Position;
        light->Rotation = s.Rotation;
        light->Scale = s.Kind == LightKind.Line ? new Vector3(MathF.Max(s.Length, 0.05f), 1f, 1f) : Vector3.One;
        var render = light->RenderLight;
        render->LightShape = (LightShape)s.Kind;
        render->FalloffType = (LightFalloffType)s.Decay;
        render->FlatLightSkewAngleDegrees = s.Kind == LightKind.Flat ? s.Skew * (MathF.PI / 180f) : Vector2.Zero;   // 名字叫度，游戏按弧度用
        render->Color = s.Color;
        render->Intensity = 1f;
        render->Range = s.Range;
        render->FalloffFactor = s.Falloff;
        render->SpotLightAngleDegrees = s.SpotAngle;
        render->AngularFalloffDegrees = s.Softness;
        render->LightFlags = (s.Specular ? LightFlags.SpecularHighlights : 0)
                             | (s.Shadows ? LightFlags.DynamicShadows | LightFlags.CharacterShadows : 0)
                             | (s.Shadows && s.SceneShadows ? LightFlags.ObjectShadows : 0);
        light->IsVisible = true;
        var gobo = !LightKinds.HasGobo(s.Kind) || s.Gobo is null ? null : GoboRef.Of(s.Gobo, s.GoboFx, s.GoboBeam, s.SpotAngle, DraftGobos);
        var key = (nint)light;
        if (gobo is not null && GoboMotion.Normalize(s.GoboMotion) is { } motion && _animator is not null)
            _motions[key] = (gobo, motion);
        else if (_motions.Remove(key) && _gobos.ContainsKey(key))
        {
            // 不动了：灯上还挂着动画的某一帧，摘掉重新挂静止的
            ClearGobo(light);
            _gobos.Remove(key);
            _waiting.Remove(key);
        }
        SetGobo(light, gobo);
        light->UpdateTransforms(false);
        light->UpdateCulling();
        light->UpdateMaterials();
    }

    private static void Free(SceneLight* light)
    {
        light->CleanupRender();
        light->Dtor(1);
    }
}
