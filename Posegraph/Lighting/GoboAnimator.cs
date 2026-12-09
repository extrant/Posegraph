using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Posegraph.Lighting;

/// <summary>
/// 遮罩片怎么动：只剩播放动图（自定义 GIF）。流动、摇曳、旋转、水波效果不好已经去掉，
/// 枚举值留着只为读得懂旧配置（读到当成不动）。
/// </summary>
public enum GoboMotionKind
{
    None,
    Drift,
    Sway,
    Spin,
    Water,
    Play,
}

/// <summary>
/// 动态遮罩片：自定义图片里的 GIF 一帧帧投出去。Speed 快慢倍数（Amount、Direction 是旧版留下的，不再用）。
/// 做法：先在后台把每一帧都做成贴图，之后每帧把渲染灯上的贴图换成该放的那一帧（见 GoboAnimator）。
/// </summary>
public sealed record GoboMotion(GoboMotionKind Kind = GoboMotionKind.None, float Speed = 1f, float Amount = 0.5f, int Direction = 0)
{
    public bool Active => Kind == GoboMotionKind.Play;

    /// <summary>不动的（包括旧版的流动、摇曳这些）当成没有（存成 null）。</summary>
    public static GoboMotion? Normalize(GoboMotion? motion) => motion is { Active: true } ? motion : null;
}

/// <summary>
/// 把动图遮罩片做成一套循环的游戏贴图，按时间给出该放的那一帧（GameLights 每帧换到渲染灯上）。
/// <para>
/// 全在主线程调；做图在后台（同一时间只做一套，没人要的那套半路取消）。做好的帧先按每帧几张建游戏贴图（一下子建几十张会卡一下），
/// 全建好才开始放；之前灯上照常挂静止的遮罩片。拖滑条时（GameLights.DraftGobos）不做，松手再做。
/// </para><para>
/// 贴图的生死：这一套的每张贴图本类都拿着一份引用，放的时候只是换指针（渲染灯那份 +1、换下来的 -1），
/// 所以放动画时不会有贴图被释放——不怕渲染线程还在用刚换下来的那张。一套不再用了（几秒没人要），
/// 引用先放进「待释放」，过一秒再减，那时渲染灯早就不指着它了。
/// </para>
/// </summary>
public sealed class GoboAnimator : IDisposable
{
    public const int AnimationSide = 512;      // 动画帧的贴图边长上限（一套几十帧，省内存和显存）
    public const int MaxGifFrames = 60;
    public const int MaxGifSide = 512;
    private const int UploadsPerFrame = 6;      // 每帧最多建几张游戏贴图
    private const long KeepMs = 3000;           // 一套多久没人要就放掉
    private const long StaleMs = 500;           // 正在做的那套多久没人要就取消
    private const long GraveMs = 1000;          // 放掉的贴图过多久再减引用

    private readonly CustomGobos _custom;
    private readonly Dictionary<Key, Clip> _clips = [];
    private readonly List<(nint Texture, long At)> _graveyard = [];
    private Clip? _running;

    private sealed record Key(GoboRef Gobo, GoboMotion Motion);

    private sealed class Clip
    {
        public Task<(GoboImage[] Images, float[] Seconds)>? Task;
        public CancellationTokenSource? Cancel;
        public GoboImage[]? Images;
        public float[]? Seconds;      // 每帧放多久（秒，快慢倍数之前）
        public float Length;          // 一圈多久
        public nint[]? Textures;
        public int Uploaded;
        public string? Error;
        public int Done;              // 后台做好了几帧（进度）
        public int Total;
        public long SeenAt;
    }

    public GoboAnimator(CustomGobos custom)
    {
        _custom = custom;
    }

    /// <summary>
    /// 现在该放的那一帧（Kernel.Texture*，本类拿着引用）；还没做好、用不了时为 0（原因见 ErrorOf，进度见 Progress）。
    /// seconds：时钟（秒，只要一直往前走）；make：没做的要不要开始做（拖滑条时传 false）。
    /// </summary>
    public unsafe nint Texture(GoboRef gobo, GoboMotion motion, double seconds, bool make = true)
    {
        var now = Environment.TickCount64;
        var key = new Key(gobo.WithDraft(false), motion);
        if (!_clips.TryGetValue(key, out var clip))
        {
            if (!make) return 0;
            clip = new Clip();
            _clips[key] = clip;
        }
        clip.SeenAt = now;
        Harvest(clip);
        if (clip.Error is not null) return 0;
        if (clip.Images is null)
        {
            if (clip.Task is null && make) Start(key, clip);
            return 0;
        }
        if (!Upload(clip)) return 0;
        var length = clip.Length / Math.Clamp(motion.Speed, 0.1f, 5f);
        var at = (float)(seconds % length) * Math.Clamp(motion.Speed, 0.1f, 5f);
        var index = 0;
        for (var sum = clip.Seconds![0]; index < clip.Seconds.Length - 1 && at >= sum; sum += clip.Seconds[++index]) { }
        return clip.Textures![index];
    }

    /// <summary>做到第几帧（Done / Total）；没在做或已经好了为 null。</summary>
    public (int Done, int Total)? Progress(GoboRef gobo, GoboMotion motion)
        => _clips.TryGetValue(new Key(gobo.WithDraft(false), motion), out var clip) && clip.Error is null
           && (clip.Images is null || clip.Uploaded < clip.Images.Length)
               ? (clip.Images is null ? clip.Done : clip.Total, Math.Max(clip.Total, 1))
               : null;

    /// <summary>为什么做不了；能做或还在做为 null。</summary>
    public string? ErrorOf(GoboRef gobo, GoboMotion motion)
        => _clips.GetValueOrDefault(new Key(gobo.WithDraft(false), motion))?.Error;

    /// <summary>每帧调：放掉几秒没人要的那几套，减掉放了一秒的引用。</summary>
    public unsafe void Tick()
    {
        var now = Environment.TickCount64;
        if (_running is { } running && running.Task is { IsCompleted: false } && now - running.SeenAt > StaleMs) running.Cancel?.Cancel();
        foreach (var (key, clip) in _clips.Where(kv => now - kv.Value.SeenAt > KeepMs).ToList())
        {
            Drop(clip, now);
            _clips.Remove(key);
        }
        for (var i = _graveyard.Count - 1; i >= 0; i--)
            if (now - _graveyard[i].At > GraveMs)
            {
                ((KernelTexture*)_graveyard[i].Texture)->DecRef();
                _graveyard.RemoveAt(i);
            }
    }

    /// <summary>开始在后台做这一套：解出 GIF 的每一帧，按片子的加工做成贴图（叠加图要先读好）；同一时间只做一套。</summary>
    private void Start(Key key, Clip clip)
    {
        if (_running is { Task.IsCompleted: false }) return;
        var (gobo, motion) = key;
        var fx = gobo.Fx ?? GoboFx.Default;
        if (motion.Kind != GoboMotionKind.Play || !CustomGobos.IsCustom(gobo.Gobo) || !IsGif(gobo.Gobo))
        {
            clip.Error = Loc.T("只有自定义图片里的 GIF 动图能播放");
            return;
        }
        var gif = _custom.PathOf(gobo.Gobo);
        GoboImage? overlay = null;
        if (fx.Overlay is { } over)
        {
            overlay = _custom.SourceOf(over, out var error);
            if (error is not null) clip.Error = error;
            if (overlay is null) return;
        }
        var beam = gobo.Beam > 1e-3f ? gobo.Beam : 1f;
        var tan = gobo.Tan;
        var cancel = new CancellationTokenSource();
        clip.Cancel = cancel;
        clip.Done = 0;
        clip.Total = 0;
        clip.Task = Task.Run(() =>
        {
            var token = cancel.Token;
            var (frames, times, w, h) = Library.WicThumbnail.DecodeFrames(gif, MaxGifSide, MaxGifFrames);
            var sources = frames.Select(f => CustomGobos.Opaque(w, h, f, rgbaOrder: true)).ToList();
            clip.Total = sources.Count;
            var images = new GoboImage[sources.Count];
            for (var k = 0; k < sources.Count; k++)
            {
                token.ThrowIfCancellationRequested();
                images[k] = GoboBaker.Bake(sources[k], overlay, fx, beam, tan, false, token, AnimationSide);
                clip.Done = k + 1;
            }
            return (images, times.ToArray());
        }, cancel.Token);
        _running = clip;
    }

    /// <summary>后台做完了：收下结果（取消的清掉，下次再要时重做；失败的记下原因）。</summary>
    private static void Harvest(Clip clip)
    {
        if (clip.Task is not { IsCompleted: true } task) return;
        if (task.IsCompletedSuccessfully)
        {
            clip.Images = task.Result.Images;
            clip.Seconds = task.Result.Seconds;
            clip.Length = Math.Max(clip.Seconds.Sum(), 1e-3f);
            clip.Textures = new nint[clip.Images.Length];
        }
        else if (!task.IsCanceled)
            clip.Error = Loc.F("加工失败：{0}", task.Exception?.InnerException?.Message ?? Loc.T("未知错误"));
        clip.Task = null;
        clip.Cancel?.Dispose();
        clip.Cancel = null;
    }

    /// <summary>建游戏贴图：每帧最多建 UploadsPerFrame 张；全建好返回 true。</summary>
    private static unsafe bool Upload(Clip clip)
    {
        var images = clip.Images!;
        for (var budget = UploadsPerFrame; clip.Uploaded < images.Length && budget > 0; budget--)
        {
            var image = images[clip.Uploaded];
            var texture = KernelTexture.CreateTexture2D(image.Width, image.Height, 1, TextureFormat.B8G8R8A8_UNORM,
                                                         TextureFlags.TextureType2D | TextureFlags.Managed | TextureFlags.Immutable, 7);
            bool ok = texture != null;
            if (ok)
                fixed (byte* data = image.Bgra) ok = texture->InitializeContents(data);
            if (!ok)
            {
                if (texture != null) texture->DecRef();
                clip.Error = Loc.T("游戏没能建贴图");
                return false;
            }
            clip.Textures![clip.Uploaded++] = (nint)texture;
        }
        return clip.Uploaded == images.Length;
    }

    /// <summary>不要这一套了：还在做就取消，贴图的引用过一会儿再减（见类说明）。</summary>
    private void Drop(Clip clip, long now)
    {
        clip.Cancel?.Cancel();
        if (clip.Textures is { } textures)
            foreach (var texture in textures.Where(t => t != 0)) _graveyard.Add((texture, now));
        clip.Textures = null;
        clip.Uploaded = 0;
        if (_running == clip) _running = null;
    }

    public static bool IsGif(string gobo) => gobo.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>必须在主线程调：全部取消、贴图引用马上减掉（灯已经销毁或摘掉了遮罩片）。</summary>
    public unsafe void Dispose()
    {
        foreach (var clip in _clips.Values) Drop(clip, 0);
        _clips.Clear();
        foreach (var (texture, _) in _graveyard) ((KernelTexture*)texture)->DecRef();
        _graveyard.Clear();
    }
}
