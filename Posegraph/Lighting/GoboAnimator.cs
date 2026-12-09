using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Posegraph.Lighting;

/// <summary>遮罩片怎么动：流动（平移，片子自动平铺）、摇曳（树影晃动）、旋转、水波（叠上游戏的水面焦散动画）、播放动图（自定义 GIF）。</summary>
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
/// 动态遮罩片：在遮罩片（GoboFx 加工后）上再加的动画。Speed 快慢倍数；Amount 幅度 0～1（摇曳晃多大、水波多浓）；
/// Direction：流动往哪走（0 右、1 左、2 上、3 下），旋转 0 正转、1 反转。
/// 做法：先在后台把一圈循环（几十帧）都做成贴图，之后每帧把渲染灯上的贴图换成该放的那一帧（见 GoboAnimator）。
/// </summary>
public sealed record GoboMotion(GoboMotionKind Kind = GoboMotionKind.None, float Speed = 1f, float Amount = 0.5f, int Direction = 0)
{
    public bool Active => Kind != GoboMotionKind.None;

    /// <summary>不动的当成没有（存成 null）。</summary>
    public static GoboMotion? Normalize(GoboMotion? motion) => motion is { Active: true } ? motion : null;

    /// <summary>每秒放几帧（动图按自己的时长，只乘快慢）。</summary>
    public float Fps => 12f * Math.Clamp(Speed, 0.1f, 5f);

    /// <summary>一圈循环几帧（水波按游戏焦散的层数，动图按 GIF 自己的）。</summary>
    public int Frames => Kind switch
    {
        GoboMotionKind.Drift => 24,
        GoboMotionKind.Sway => 36,
        GoboMotionKind.Spin => 48,
        _ => 0,
    };

    /// <summary>
    /// 第 k 帧（共 n 帧，循环）的加工：流动按片子的宽 / 高整个挪过去一遍（片子平铺，首尾接得上）；
    /// 摇曳是几个整周期的正弦叠起来（首尾接得上）；旋转转一整圈。width / height：片子的宽高（米，同做图用的光锥宽）。
    /// </summary>
    public GoboFx FrameFx(GoboFx fx, int k, int n, float width, float height)
    {
        var t = (float)k / n;
        var a = Math.Clamp(Amount, 0f, 1f);
        var turn = 2 * MathF.PI * t;
        return Kind switch
        {
            GoboMotionKind.Drift => Direction switch
            {
                1 => fx with { Tile = true, OffsetX = fx.OffsetX - width * t },
                2 => fx with { Tile = true, OffsetY = fx.OffsetY + height * t },
                3 => fx with { Tile = true, OffsetY = fx.OffsetY - height * t },
                _ => fx with { Tile = true, OffsetX = fx.OffsetX + width * t },
            },
            GoboMotionKind.Sway => fx with
            {
                OffsetX = fx.OffsetX + 0.12f * a * width * (MathF.Sin(turn) + 0.35f * MathF.Sin(2 * turn + 1.3f)),
                OffsetY = fx.OffsetY + 0.06f * a * height * MathF.Sin(turn + 2.1f),
                Roll = fx.Roll + 4f * a * MathF.Sin(turn + 0.6f),
            },
            GoboMotionKind.Spin => fx with { Roll = fx.Roll + (Direction == 1 ? -360f : 360f) * t },
            GoboMotionKind.Water => fx with
            {
                Overlay = GoboAnimator.WaterOverlay, Blend = GoboBlend.Multiply, OverlayAmount = 0.25f + 0.75f * a,
                OverlayScale = 0.6f, OverlayTile = true, OverlayInvert = false,
            },
            _ => fx,
        };
    }
}

/// <summary>
/// 把动态遮罩片做成一套循环的游戏贴图，按时间给出该放的那一帧（GameLights 每帧换到渲染灯上）。
/// <para>
/// 全在主线程调；做图在后台（同一时间只做一套，没人要的那套半路取消）。做好的帧先按每帧几张建游戏贴图（一下子建几十张会卡一下），
/// 全建好才开始放；之前灯上照常挂静止的遮罩片。拖滑条时（GameLights.DraftGobos）不做，松手再做。
/// </para><para>
/// 贴图的生死：这一套的每张贴图本类都拿着一份引用，放的时候只是换指针（渲染灯那份 +1、换下来的 -1），
/// 所以放动画时不会有贴图被释放——不怕渲染线程还在用刚换下来的那张。一套不再用了（几秒没人要），
/// 引用先放进「待释放」，过一秒再减，那时渲染灯早就不指着它了。
/// </para><para>
/// 水波：游戏水面焦散 common/graphics/texture/-caustics.tex 是 256×256×32 的 3D 贴图（L8，32 层就是 32 帧动画，国服数据里查的），
/// 原图偏暗、对比低，按全部帧的亮度分布拉开再用，当叠加图正片叠底到遮罩片上。
/// </para>
/// </summary>
public sealed class GoboAnimator : IDisposable
{
    public const string WaterOverlay = "posegraph:water";
    public const int AnimationSide = 512;      // 动画帧的贴图边长上限（一套几十帧，省内存和显存）
    public const int MaxGifFrames = 60;
    public const int MaxGifSide = 512;
    private const int UploadsPerFrame = 6;      // 每帧最多建几张游戏贴图
    private const long KeepMs = 3000;           // 一套多久没人要就放掉
    private const long StaleMs = 500;           // 正在做的那套多久没人要就取消
    private const long GraveMs = 1000;          // 放掉的贴图过多久再减引用

    private readonly CustomGobos _custom;
    private readonly Func<GoboImage[]>? _readCaustics;
    private Task<GoboImage[]>? _caustics;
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

    /// <param name="readCaustics">读游戏的焦散动画（后台线程调）；null 时没有水波。</param>
    public GoboAnimator(CustomGobos custom, Func<GoboImage[]>? readCaustics)
    {
        _custom = custom;
        _readCaustics = readCaustics;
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

    /// <summary>开始在后台做这一套：原图（和叠加图）要先读好；同一时间只做一套。</summary>
    private void Start(Key key, Clip clip)
    {
        if (_running is { Task.IsCompleted: false }) return;
        var (gobo, motion) = key;
        var fx = gobo.Fx ?? GoboFx.Default;
        GoboImage? main = null;
        string? gif = null;
        if (motion.Kind == GoboMotionKind.Play)
        {
            if (!CustomGobos.IsCustom(gobo.Gobo) || !IsGif(gobo.Gobo))
            {
                clip.Error = Loc.T("只有自定义图片里的 GIF 动图能播放");
                return;
            }
            gif = _custom.PathOf(gobo.Gobo);
        }
        else
        {
            main = _custom.SourceOf(gobo.Gobo, out var error);
            if (error is not null) clip.Error = error;
            if (main is null) return;
        }
        GoboImage? overlay = null;
        if (motion.Kind != GoboMotionKind.Water && fx.Overlay is { } over)
        {
            overlay = _custom.SourceOf(over, out var error);
            if (error is not null) clip.Error = error;
            if (overlay is null) return;
        }
        if (motion.Kind == GoboMotionKind.Water)
        {
            if (_readCaustics is null)
            {
                clip.Error = Loc.T("这里读不到游戏的水波贴图");
                return;
            }
            _caustics ??= Task.Run(_readCaustics);
            if (!_caustics.IsCompleted) return;
            if (!_caustics.IsCompletedSuccessfully)
            {
                clip.Error = Loc.F("水波贴图读不了：{0}", _caustics.Exception?.InnerException?.Message ?? Loc.T("未知错误"));
                return;
            }
        }
        var water = motion.Kind == GoboMotionKind.Water ? _caustics!.Result : null;
        var beam = gobo.Beam > 1e-3f ? gobo.Beam : 1f;
        var tan = gobo.Tan;
        var cancel = new CancellationTokenSource();
        clip.Cancel = cancel;
        clip.Done = 0;
        clip.Total = motion.Kind switch
        {
            GoboMotionKind.Water => water!.Length,
            GoboMotionKind.Play => 0,
            _ => motion.Frames,
        };
        clip.Task = Task.Run(() =>
        {
            var token = cancel.Token;
            List<GoboImage> sources;
            List<float> seconds;
            if (gif is not null)
            {
                var (frames, times, w, h) = Library.WicThumbnail.DecodeFrames(gif, MaxGifSide, MaxGifFrames);
                sources = [.. frames.Select(f => CustomGobos.Opaque(w, h, f, rgbaOrder: true))];
                seconds = times;
                clip.Total = sources.Count;
            }
            else
            {
                var n = water?.Length ?? motion.Frames;
                sources = [.. Enumerable.Repeat(main!, n)];
                seconds = [.. Enumerable.Repeat(1f / 12f, n)];
            }
            var images = new GoboImage[sources.Count];
            for (var k = 0; k < sources.Count; k++)
            {
                token.ThrowIfCancellationRequested();
                var image = sources[k];
                var (width, height) = fx.SlideSize(beam, (float)image.Width / image.Height);
                var frameFx = motion.FrameFx(fx, k, sources.Count, width, height);
                images[k] = GoboBaker.Bake(image, water?[k] ?? overlay, frameFx, beam, tan, false, token, AnimationSide);
                clip.Done = k + 1;
            }
            return (images, seconds.ToArray());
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

    /// <summary>
    /// 游戏的水面焦散动画（32 帧）：Lumina 读 3D 贴图的原始数据（文件头之后按层排的 L8），按全部帧的亮度分布拉开对比
    /// （2% 处当黑、99.5% 处当白，再压一点暗部让光纹更亮），转成灰度 BGRA。
    /// </summary>
    public static Func<GoboImage[]> CausticsReader(Dalamud.Plugin.Services.IDataManager data)
        => () => ReadCaustics(path => data.GetFile<Lumina.Data.Files.TexFile>(path));

    /// <summary>同 CausticsReader，读文件的办法自己给（离线检查用 Lumina 直接读）。</summary>
    public static GoboImage[] ReadCaustics(Func<string, Lumina.Data.Files.TexFile?> read)
    {
        const string path = "common/graphics/texture/-caustics.tex";
        var tex = read(path) ?? throw new FileNotFoundException(Loc.F("游戏里没有这张贴图：{0}", path));
        int w = tex.Header.Width, h = tex.Header.Height, d = Math.Max((int)tex.Header.Depth, 1);
        var raw = tex.Data;
        var offset = raw.Length - w * h * d;
        if (offset < 0) throw new InvalidDataException(path);
        var histogram = new long[256];
        for (var i = offset; i < raw.Length; i++) histogram[raw[i]]++;
        int Percentile(double p)
        {
            var target = (long)(p * w * h * d);
            long sum = 0;
            for (var v = 0; v < 256; v++)
                if ((sum += histogram[v]) >= target) return v;
            return 255;
        }
        var lo = Percentile(0.02);
        var hi = Math.Max(Percentile(0.995), lo + 1);
        var lut = new byte[256];
        for (var v = 0; v < 256; v++)
            lut[v] = (byte)Math.Round(255 * MathF.Pow(Math.Clamp((v - lo) / (float)(hi - lo), 0f, 1f), 1.4f));
        var frames = new GoboImage[d];
        for (var z = 0; z < d; z++)
        {
            var bgra = GC.AllocateUninitializedArray<byte>(w * h * 4, pinned: true);
            for (var i = 0; i < w * h; i++)
            {
                var v = lut[raw[offset + z * w * h + i]];
                bgra[i * 4] = bgra[i * 4 + 1] = bgra[i * 4 + 2] = v;
                bgra[i * 4 + 3] = 255;
            }
            frames[z] = new GoboImage(w, h, bgra);
        }
        return frames;
    }

    /// <summary>必须在主线程调：全部取消、贴图引用马上减掉（灯已经销毁或摘掉了遮罩片）。</summary>
    public unsafe void Dispose()
    {
        foreach (var clip in _clips.Values) Drop(clip, 0);
        _clips.Clear();
        foreach (var (texture, _) in _graveyard) ((KernelTexture*)texture)->DecRef();
        _graveyard.Clear();
    }
}
