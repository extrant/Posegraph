using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using Lumina.Data.Files;
using Posegraph.Library;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Posegraph.Lighting;

/// <summary>
/// 自己做的遮罩片贴图：自定义图片（「文档\Posegraph\Gobos」里自己放的 PNG、JPG、BMP、WEBP、TIFF）和加工过的图（GoboFx）。
/// 自定义图片白色透光、黑色挡光、透明的地方当黑色（挡光），彩色就投出彩色的光；长边超过 MaxSide 等比缩小。
/// 灯的 Gobo 存成「custom:文件名」，换电脑、发给别人时图片要一起带上。
/// <para>
/// 流程（都在主线程调，读图、加工在后台）：原图——自定义图片用 WIC 解码（WicThumbnail），游戏贴图用 Lumina 从游戏数据读出来解压——读成 BGRA，
/// 全在 CPU 上，不碰显卡。（原来用 Dalamud 先建显存纹理再读回，读回在后台线程里 Map 设备上下文，和游戏渲染撞上时显卡驱动崩溃，2026-12-07 实际崩过一次）；
/// 按 GoboFx 加工（GoboBaker）；要挂到灯上时再建一张游戏贴图（Kernel.Texture），
/// GameLights 把它直接挂到渲染灯上（渲染灯只认贴图本身，不用走资源加载）。界面预览只要加工好的像素，不建游戏贴图。
/// </para>
/// <para>
/// 拖滑条时每帧都是新的一份加工：同一时间只做一份；正在做的正式图过了 StaleMs 没人要了（值已经变了）就取消，马上做现在要的；
/// 草稿（拖动中的小图）很快，不取消，保证拖的时候一直有更新。做完了没人要的结果也收下来，按最近用过的留 KeepBaked 份，
/// 现在要的和正在做的永远不丢。挂在灯上的贴图灯自己有引用，缓存丢了不影响。
/// 拖动时每帧的值都不一样，「现在的值」那份总是刚开始做、下一帧又换了，永远等不到——所以灯和预览先用同一张图
/// 最近做好的那份（Latest，落后一两帧），同时接着做最新的；松手后正式图做好再换上。
/// 自定义图片的修改时间最多每秒查一次（每帧好几个地方要图）。
/// </para>
/// </summary>
public sealed class CustomGobos : IDisposable
{
    public const string Prefix = "custom:";
    public const int MaxSide = 1024;
    private const int KeepBaked = 10;
    private const long StaleMs = 120;           // 正在做的正式图这么久没人要就取消
    private const long StampCheckMs = 1000;     // 自定义图片的修改时间多久查一次

    public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff", ".gif"];   // GIF 静止时用第一帧，动态遮罩片能播放

    private readonly Func<string, GoboImage> _readGame;
    private readonly Dictionary<string, Source> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<GoboRef, Baked> _baked = [];
    private Baked? _running;   // 正在后台做的那份
    private readonly Dictionary<string, Baked> _latest = [];   // 每张图（主图 + 叠加图）最近做好的那份：拖动时先挂它
    private long _clock;

    private sealed class Source
    {
        public DateTime Stamp;
        public long CheckedAt;
        public Task<GoboImage>? Decode;
        public GoboImage? Image;
        public string? Error;
    }

    private sealed class Baked
    {
        public GoboImage? From, FromOverlay;   // 用哪两张原图做的（原图重新读过就重做）
        public bool Draft;
        public string Lineage = "";   // 同一张图（主图 + 叠加图），见 _latest
        public Task<GoboImage>? Task;
        public CancellationTokenSource? Cancel;
        public GoboImage? Image;
        public nint Texture;
        public string? Error;
        public long Used;     // 第几次被要（留最近用过的）
        public long SeenAt;   // 最后一次被要的时间（毫秒）
    }

    /// <param name="readGame">读游戏贴图（后台线程调）：游戏里用 GameReader（Lumina），离线预览给自己的。</param>
    /// <param name="readCaustics">读游戏的水面焦散动画（后台线程调，见 GoboAnimator.CausticsReader）；null 时动态遮罩片没有水波。</param>
    public CustomGobos(Func<string, GoboImage> readGame, string? folder = null, Func<GoboImage[]>? readCaustics = null)
    {
        _readGame = readGame;
        ReadCaustics = readCaustics;
        Folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Posegraph", "Gobos");
    }

    public Func<GoboImage[]>? ReadCaustics { get; }

    /// <summary>放自定义图片的文件夹（第一次用时建）。</summary>
    public string Folder { get; }

    public static bool IsCustom(string? gobo) => gobo?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static string NameOf(string gobo) => gobo[Prefix.Length..];

    public static string IdOf(string fileName) => Prefix + fileName;

    public string PathOf(string gobo) => Path.Combine(Folder, NameOf(gobo));

    /// <summary>文件夹里的图片（文件名，按名字排）。</summary>
    public List<string> List()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            return [.. Directory.EnumerateFiles(Folder)
                                .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                                .Select(Path.GetFileName).OfType<string>()
                                .Order(StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// 这张图（加工后）为什么用不了；能用或还在读、还在加工时为 null。
    /// 只看已经知道的结果，不为了查错开始加工（界面每帧都查，拖滑条时不能多做一份正式图）；没加工的会开始读原图（便宜）。
    /// </summary>
    public string? ErrorOf(GoboRef gobo)
    {
        if (gobo.Fx is null)
        {
            SourceImage(gobo.Gobo, out var error);
            return error;
        }
        foreach (var source in new[] { gobo.Gobo, gobo.Fx.Overlay })
            if (source is not null && _sources.TryGetValue(source, out var s) && s.Error is not null) return s.Error;
        // 同一张图、同样加工的（不管草稿、光锥宽窄）做失败过就报
        return _baked.Where(kv => kv.Key.Gobo == gobo.Gobo && kv.Key.Fx == gobo.Fx).Select(kv => kv.Value.Error).FirstOrDefault(e => e is not null);
    }

    public string? ErrorOf(string gobo) => ErrorOf(new GoboRef(gobo, null));

    /// <summary>还在读图或加工（界面上显示「处理中」）。</summary>
    public bool Pending(GoboRef gobo) => Image(gobo, out var error) is null && error is null;

    /// <summary>
    /// 主线程调：加工好的图（没加工就是原图）；还没好或用不了时为 null（用不了的原因在 error）。第一次调用开始在后台读图 / 加工。
    /// </summary>
    public GoboImage? Image(GoboRef gobo, out string? error)
    {
        Harvest();
        var image = SourceImage(gobo.Gobo, out error);
        GoboImage? overlay = null;
        if (error is null && gobo.Fx?.Overlay is { } over) overlay = SourceImage(over, out error);
        if (error is not null) return null;
        if (image is null || (gobo.Fx?.Overlay is not null && overlay is null)) return null;
        if (!_baked.TryGetValue(gobo, out var entry) || !ReferenceEquals(entry.From, image) || !ReferenceEquals(entry.FromOverlay, overlay))
        {
            if (entry is not null) Drop(entry);
            entry = new Baked { From = image, FromOverlay = overlay, Draft = gobo.Draft, Lineage = LineageOf(gobo) };
            if (gobo.Fx is null) entry.Image = image;   // 没加工：原图直接用
            _baked[gobo] = entry;
        }
        var now = Environment.TickCount64;
        entry.Used = ++_clock;
        entry.SeenAt = now;
        Evict(entry);
        error = entry.Error;
        if (entry.Image is not null || error is not null) return entry.Image;
        if (entry.Task is not null) return null;   // 还在做（做完了 Harvest 会收下）
        if (_running is { Task: { IsCompleted: false } } running)
        {
            // 同时只做一份。正在做的正式图已经没人要了（拖滑条，值变了）：取消，下一帧做现在要的
            if (!running.Draft && now - running.SeenAt > StaleMs) running.Cancel?.Cancel();
            return null;
        }
        var fx = gobo.Fx!;
        var draft = gobo.Draft;
        var beam = gobo.Beam;
        var tan = gobo.Tan;
        var cancel = new CancellationTokenSource();
        entry.Cancel = cancel;
        entry.Task = Task.Run(() => GoboBaker.Bake(image, overlay, fx, beam, tan, draft, cancel.Token), cancel.Token);
        _running = entry;
        return null;
    }

    private static string LineageOf(GoboRef gobo) => gobo.Gobo + "|" + gobo.Fx?.Overlay;

    /// <summary>
    /// 同一张图（主图、叠加图都一样）最近做好的一份（加工的值可能不是现在的）：拖滑条时先给灯和预览用。没有为 null。
    /// 原图重新读过（文件改了）的旧结果不算。
    /// </summary>
    public GoboImage? Latest(GoboRef gobo)
    {
        Harvest();
        return LatestEntry(gobo)?.Image;
    }

    private Baked? LatestEntry(GoboRef gobo)
    {
        if (!_latest.TryGetValue(LineageOf(gobo), out var entry) || entry.Image is null) return null;
        var image = _sources.GetValueOrDefault(gobo.Gobo)?.Image;
        var overlay = gobo.Fx?.Overlay is { } o ? _sources.GetValueOrDefault(o)?.Image : null;
        return ReferenceEquals(entry.From, image) && ReferenceEquals(entry.FromOverlay, overlay) ? entry : null;
    }

    /// <summary>后台做完的都收下来（不管现在还有没有人要）：成功的留着图，取消的清掉（再要时重做），失败的记下原因。</summary>
    private void Harvest()
    {
        foreach (var entry in _baked.Values)
            if (entry.Task is { IsCompleted: true } task)
            {
                if (task.IsCompletedSuccessfully)
                {
                    entry.Image = task.Result;
                    _latest[entry.Lineage] = entry;
                }
                else if (!task.IsCanceled)
                    entry.Error = Loc.F("加工失败：{0}", task.Exception?.InnerException?.Message ?? Loc.T("未知错误"));
                entry.Task = null;
                entry.Cancel?.Dispose();
                entry.Cancel = null;
            }
        if (_running is { Task: null } or { Task.IsCompleted: true }) _running = null;
    }

    /// <summary>
    /// 主线程调（只在游戏里）：加工好的图做成的游戏贴图（Kernel.Texture*，本类持有一份引用）；还没好或用不了时为 0（原因见 ErrorOf）。
    /// </summary>
    public nint Texture(GoboRef gobo)
        => Image(gobo, out _) is not null && _baked.TryGetValue(gobo, out var entry) ? TextureOf(entry) : 0;

    /// <summary>主线程调（只在游戏里）：Latest 那份做成的游戏贴图；没有为 0。</summary>
    public nint LatestTexture(GoboRef gobo)
    {
        Harvest();
        return LatestEntry(gobo) is { } entry ? TextureOf(entry) : 0;
    }

    private unsafe nint TextureOf(Baked entry)
    {
        if (entry.Image is not { } image || entry.Error is not null) return 0;
        if (entry.Texture != 0) return entry.Texture;
        var texture = KernelTexture.CreateTexture2D(image.Width, image.Height, 1, TextureFormat.B8G8R8A8_UNORM,
                                                     TextureFlags.TextureType2D | TextureFlags.Managed | TextureFlags.Immutable, 7);
        if (texture == null)
        {
            entry.Error = Loc.T("游戏没能建贴图");
            return 0;
        }
        bool ok;
        fixed (byte* data = image.Bgra) ok = texture->InitializeContents(data);
        if (!ok)
        {
            texture->DecRef();
            entry.Error = Loc.T("游戏没能建贴图");
            return 0;
        }
        entry.Texture = (nint)texture;
        return entry.Texture;
    }

    /// <summary>主线程调：原图（没加工的，动态遮罩片做每一帧用）；还在读或用不了时为 null（原因在 error）。</summary>
    public GoboImage? SourceOf(string gobo, out string? error) => SourceImage(gobo, out error);

    /// <summary>原图：自定义图片从文件读（文件改了重读，修改时间最多每秒查一次），游戏贴图从游戏数据读。</summary>
    private GoboImage? SourceImage(string gobo, out string? error)
    {
        error = null;
        var custom = IsCustom(gobo);
        var path = custom ? PathOf(gobo) : gobo;
        var now = Environment.TickCount64;
        _sources.TryGetValue(gobo, out var entry);
        var stamp = entry?.Stamp ?? default;
        if (custom && (entry is null || now - entry.CheckedAt >= StampCheckMs))
        {
            stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
            if (entry is not null) entry.CheckedAt = now;
        }
        if (entry is null || entry.Stamp != stamp)
        {
            entry = new Source { Stamp = stamp, CheckedAt = now };
            _sources[gobo] = entry;
            if (custom && stamp == default)
                entry.Error = Loc.F("找不到图片：{0}", path);
            else
                entry.Decode = Task.Run(() => custom ? DecodeFile(path) : _readGame(path));
        }
        if (entry.Image is not null || entry.Error is not null)
        {
            error = entry.Error;
            return entry.Image;
        }
        if (entry.Decode is not { IsCompleted: true } decode) return null;
        entry.Decode = null;
        if (decode.IsCompletedSuccessfully) entry.Image = decode.Result;
        else entry.Error = Loc.F("图片读不了：{0}", decode.Exception?.InnerException?.Message ?? Loc.T("未知错误"));
        error = entry.Error;
        return entry.Image;
    }

    /// <summary>自定义图片：WIC 解码（纯 CPU），长边缩到 MaxSide 以内。</summary>
    private static GoboImage DecodeFile(string path)
    {
        var (rgba, width, height) = WicThumbnail.Decode(path, MaxSide);
        return Opaque(width, height, rgba, rgbaOrder: true);
    }

    /// <summary>游戏贴图：Lumina 读 .tex 并在 CPU 上解压（DXT1、BC7 等都行），长边超过 MaxSide 时缩小。</summary>
    public static Func<string, GoboImage> GameReader(IDataManager data) => path =>
    {
        var tex = data.GetFile<TexFile>(path) ?? throw new FileNotFoundException(Loc.F("游戏里没有这张贴图：{0}", path));
        var bgra = tex.ImageData;   // 第一层，B8G8R8A8
        return Shrink(Opaque(tex.Header.Width, tex.Header.Height, bgra, rgbaOrder: false), MaxSide);
    };

    /// <summary>转成不透明的 BGRA：透明的地方乘成黑色（挡光）。</summary>
    public static GoboImage Opaque(int width, int height, byte[] pixels, bool rgbaOrder)
    {
        var bgra = GC.AllocateUninitializedArray<byte>(width * height * 4, pinned: true);   // 固定地址：没加工的自定义图片直接交给游戏建贴图
        for (var p = 0; p < width * height * 4; p += 4)
        {
            var a = pixels[p + 3];
            var (r, g, b) = rgbaOrder ? (pixels[p], pixels[p + 1], pixels[p + 2]) : (pixels[p + 2], pixels[p + 1], pixels[p]);
            bgra[p] = (byte)(b * a / 255);
            bgra[p + 1] = (byte)(g * a / 255);
            bgra[p + 2] = (byte)(r * a / 255);
            bgra[p + 3] = 255;
        }
        return new GoboImage(width, height, bgra);
    }

    /// <summary>长边超过 maxSide 时按整数倍取平均缩小（游戏贴图最大 1024，一般不用缩）。</summary>
    private static GoboImage Shrink(GoboImage image, int maxSide)
    {
        var factor = (Math.Max(image.Width, image.Height) + maxSide - 1) / maxSide;
        if (factor <= 1) return image;
        int w = Math.Max(1, image.Width / factor), h = Math.Max(1, image.Height / factor);
        var result = GC.AllocateUninitializedArray<byte>(w * h * 4, pinned: true);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 4; c++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < factor; dy++)
                        for (var dx = 0; dx < factor; dx++)
                            sum += image.Bgra[((y * factor + dy) * image.Width + x * factor + dx) * 4 + c];
                    result[(y * w + x) * 4 + c] = (byte)(sum / (factor * factor));
                }
        return new GoboImage(w, h, result);
    }

    /// <summary>加工结果只留最近用过的 KeepBaked 份；现在要的（keep）和正在做的不丢。</summary>
    private void Evict(Baked keep)
    {
        if (_baked.Count <= KeepBaked) return;
        foreach (var (key, entry) in _baked.Where(kv => kv.Value != keep && kv.Value != _running && !_latest.ContainsValue(kv.Value))
                                           .OrderBy(kv => kv.Value.Used)
                                           .Take(_baked.Count - KeepBaked).ToList())
        {
            Drop(entry);
            _baked.Remove(key);
        }
    }

    /// <summary>不要这份了：还在做就取消，游戏贴图减一份引用。</summary>
    private static void Drop(Baked entry)
    {
        entry.Cancel?.Cancel();
        Release(entry);
    }

    /// <summary>丢掉缓存（文件夹里的图换了）：下次重新读。已经挂在灯上的贴图灯自己有引用，不受影响。必须在主线程调用。</summary>
    public void Reload()
    {
        foreach (var entry in _baked.Values) Drop(entry);
        _baked.Clear();
        _latest.Clear();
        _sources.Clear();
    }

    private static unsafe void Release(Baked entry)
    {
        if (entry.Texture != 0) ((KernelTexture*)entry.Texture)->DecRef();
        entry.Texture = 0;
    }

    /// <summary>必须在主线程调用。</summary>
    public void Dispose() => Reload();
}
