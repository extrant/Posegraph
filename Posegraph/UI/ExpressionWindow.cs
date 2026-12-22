using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.DragDrop;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Posegraph.Backend;
using Posegraph.Faces;
using Posegraph.Library;

namespace Posegraph.UI;

/// <summary>
/// 表情：另一张图只取表情，替换角色现在的表情，身体姿势不动。
/// 选角色 → 拖入 / 粘贴 / 选一张图 → 后端找出里面的脸（不跑 SAM，几十毫秒）→ 选中一张脸就自动套到角色上，拖滑条松手重新套。
/// 自动找不到（全身照的小脸、插画）时点「框选脸」在图上框出来再找。
/// 分项可以「不换」：这一块保持角色原来的样子；「恢复原表情」回到第一次套用前。写入见 ExpressionWriter。
/// </summary>
public sealed class ExpressionWindow : Window, IEmbeddable, IDisposable
{
    private static readonly Vector4 Green = PosegraphTheme.Green;
    private static readonly Vector4 Yellow = PosegraphTheme.Yellow;
    private static readonly Vector4 Red = PosegraphTheme.Red;
    private static readonly Vector4 Grey = PosegraphTheme.Grey;
    private const string ImageFilter = "{.png,.jpg,.jpeg,.webp,.bmp,.gif,.tif,.tiff,.avif,.heic}";
    private const int PreviewMaxSide = 1280;

    private readonly Configuration _config;
    private readonly IDalamudPluginInterface _pi;
    private readonly IClientState _clientState;
    private readonly ITextureProvider _textures;
    private readonly ITextureReadbackProvider _readback;
    private readonly IDragDropManager _dragDrop;
    private readonly MainWindow _main;
    private readonly ExpressionWriter _writer;
    private readonly FileDialogManager _dialog = new();

    private byte[]? _upload;               // 传给后端的图（后端重启、图被挤出缓存时重传）
    private string? _sourcePath;           // 图片文件（剪切板的图为 null）：存进图库时复制它
    private SavedExpression? _restore;     // 从图库打开时要恢复的脸和设置（载入完用掉）
    private string _imageName = "";
    private IDalamudTextureWrap? _texture;
    private ExpressionImage? _image;
    private int _face = -1;
    private bool _loading;
    private bool _framing;                 // 框选脸：在图上拖出一个框
    private Vector2? _dragFrom;            // 框选起点（原图像素）
    private int? _actor;
    private bool _actorPicked;             // 角色是用户在这一页选的：不再跟着主窗口 / GPose 目标变
    private volatile bool _opening;        // 正在打开一张新图：打开完之前默认角色还跟着主窗口
    private ExpressionSolve? _result;
    private string? _appliedActor;         // 最近一次套上的角色名
    private readonly Lock _applyLock = new();
    private bool _applyWanted;             // 有一次套用在排队（_applyLock 保护）
    private bool _applyRunning;
    private volatile bool _applying;
    private string _status = "";
    private Vector4 _statusColor = Grey;
    private int _loadVersion;

    /// <summary>导出游戏表情数据（/posegraph facedump）。</summary>
    public Action? DumpFaceData { get; set; }

    /// <summary>存进图库后让图库窗口刷新（由 Plugin 接上）。</summary>
    public Action? LibraryChanged { get; set; }

    /// <summary>图库里拖出来的图（由 Plugin 接上）。</summary>
    public Func<string[]>? LibraryDragged { get; set; }

    public ExpressionWindow(Configuration config, IDalamudPluginInterface pi, IClientState clientState, ITextureProvider textures,
                            ITextureReadbackProvider readback, IDragDropManager dragDrop, MainWindow main, ExpressionWriter writer)
        : base(Loc.T("Posegraph 表情") + "###PosegraphExpression")
    {
        _config = config;
        _pi = pi;
        _clientState = clientState;
        _textures = textures;
        _readback = readback;
        _dragDrop = dragDrop;
        _main = main;
        _writer = writer;
        Size = new Vector2(460, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PreDraw() => PosegraphTheme.Push();

    public override void PostDraw() => PosegraphTheme.Pop();

    public override void Draw() => DrawBody();

    /// <summary>窗口和主窗口「表情」页共用的内容。</summary>
    public void DrawBody()
    {
        _dialog.Draw();
        Section(Loc.T("① 选角色和图片"), first: true);
        DrawSource();
        DrawImage();
        if (_image is { } image && _face >= 0 && _face < image.Faces.Length)
        {
            Section(Loc.T("② 调整"));
            DrawFaceInfo(image.Faces[_face]);
            DrawControls();
        }
        Section(_image is not null && _face >= 0 && _face < _image.Faces.Length ? Loc.T("③ 结果") : Loc.T("② 结果"));
        DrawResult();
        if (_status.Length > 0) UiText.Wrapped(_status, _statusColor, ImGui.GetContentRegionAvail().X);
    }

    // ------------------------------------------------------------------ 角色和图片

    /// <summary>选着的角色不在了，或退出了 GPose（由 Plugin 调用）：下次重新按默认选。</summary>
    public void ForgetActor()
    {
        _actor = null;
        _actorPicked = false;
    }

    private void DrawSource()
    {
        var actors = _main.Actors;
        if (_actor is { } a && actors.All(x => x.Index != a)) ForgetActor();
        // 没在这里选过角色：打开图之前一直跟着主窗口 / GPose 目标，打开后固定（不然切目标后调滑条会套到别人脸上）
        if (_actor is null || (!_actorPicked && (_image is null || _opening))) _actor = _main.DefaultActor;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("角色"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160 * ImGuiHelpers.GlobalScale);
        var label = _actor is { } cur ? actors.FirstOrDefault(x => x.Index == cur).Name ?? "?"
                    : actors.Length > 0 ? Loc.T("（选一个角色）") : Loc.T("（没有角色）");
        using (var combo = ImRaii.Combo("##expressionActor", label))
            if (combo)
                foreach (var (index, name) in actors)
                    if (ImGui.Selectable($"{name}##{index}", index == _actor) && index != _actor)
                    {
                        _actor = index;
                        _actorPicked = true;
                        if (_face >= 0) RequestApply();
                    }
        Tip(_clientState.IsGPosing ? Loc.T("表情套到哪个 GPose 角色上（只改脸，身体姿势不动）") : Loc.T("进 GPose 后才能套到角色上"));
        ImGui.SameLine();
        var online = _main.BackendOnline;
        using (ImRaii.Disabled(!online || _loading))
        {
            if (ImGuiComponents.IconButton("##expressionOpen", FontAwesomeIcon.FolderOpen)) OpenDialog();
            Tip(online ? Loc.T("打开图片…") : Loc.T("识别后端没有运行：点左下角的状态，再点「启动后端」"));
            ImGui.SameLine();
            using (ImRaii.Disabled(!ClipboardImage.MayHaveImage(_textures)))
                if (ImGuiComponents.IconButton("##expressionPaste", FontAwesomeIcon.Paste)) _ = PasteAsync();
            Tip(online ? Loc.T("粘贴剪切板里的图片") : Loc.T("识别后端没有运行：点左下角的状态，再点「启动后端」"));
        }
        if (_texture is null) return;
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive], _framing))
            if (ImGuiComponents.IconButton("##expressionFrame", FontAwesomeIcon.Crosshairs))
            {
                _framing = !_framing;
                _dragFrom = null;
            }
        Tip(Loc.T("框选脸：在图上拖出一个框，只在框里找脸（自动没找到、插画、想换一张脸时用）"));
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("##expressionClear", FontAwesomeIcon.Times)) ClearImage();
        Tip(Loc.T("关掉这张图（角色的表情不变）"));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        UiText.Fit(_imageName, Grey);
    }

    private void DrawImage()
    {
        var avail = ImGui.GetContentRegionAvail();
        var scale = ImGuiHelpers.GlobalScale;
        if (_texture is null || _image is null)
        {
            DrawDropZone(new Vector2(avail.X, Math.Clamp(avail.Y * 0.4f, 120 * scale, 220 * scale)));
            return;
        }
        var size0 = new Vector2(_image.ImageSize[0], _image.ImageSize[1]);
        // 还没选脸（要框选）时图放大些，方便框小脸
        var (cap, share) = _face < 0 ? (640f, 0.8f) : (380f, 0.5f);
        var k = Math.Min(avail.X / size0.X, Math.Min(cap * scale, Math.Max(160 * scale, avail.Y * share)) / size0.Y);
        var size = size0 * k;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (avail.X - size.X) / 2);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Image(_texture.Handle, size);
        ImGui.SetCursorScreenPos(origin);
        ImGui.InvisibleButton("##expressionImage", size);
        var hovered = ImGui.IsItemHovered();
        DropTarget();
        var dl = ImGui.GetWindowDrawList();
        var mouse = (ImGui.GetMousePos() - origin) / k;   // 原图像素

        // 脸框：选中的用强调色，鼠标停在上面的加亮，其余灰
        var hover = -1;
        for (var i = 0; i < _image.Faces.Length; i++)
        {
            var b = _image.Faces[i].Box;
            if (hovered && !_framing && mouse.X >= b[0] && mouse.X <= b[2] && mouse.Y >= b[1] && mouse.Y <= b[3]
                && (hover < 0 || Area(b) < Area(_image.Faces[hover].Box)))
                hover = i;
        }
        for (var i = 0; i < _image.Faces.Length; i++)
        {
            var f = _image.Faces[i];
            var color = i == _face ? PosegraphTheme.Accent : i == hover ? new Vector4(1, 1, 1, 0.9f) : Grey with { W = 0.8f };
            if (!f.Used && i != _face) color = Yellow with { W = 0.8f };
            var min = origin + new Vector2(f.Box[0], f.Box[1]) * k;
            var max = origin + new Vector2(f.Box[2], f.Box[3]) * k;
            dl.AddRect(min, max, ImGui.GetColorU32(color), 3 * scale, ImDrawFlags.None, (i == _face ? 2.5f : 1.5f) * scale);
            if (_image.Faces.Length > 1) dl.AddText(min + new Vector2(3, 1) * scale, ImGui.GetColorU32(color), $"{i + 1}");
        }
        if (_image.Faces.Length > 1 && !_framing && hovered) ImGui.SetTooltip(Loc.T("点一张脸，用它的表情"));

        if (_framing)
        {
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
            if (ImGui.IsItemActivated()) _dragFrom = Clamp(mouse, size0);
            if (_dragFrom is { } from)
            {
                var to = Clamp(mouse, size0);
                var a = Vector2.Min(from, to);
                var b = Vector2.Max(from, to);
                dl.AddRectFilled(origin + a * k, origin + b * k, ImGui.GetColorU32(PosegraphTheme.Accent with { W = 0.15f }));
                dl.AddRect(origin + a * k, origin + b * k, ImGui.GetColorU32(PosegraphTheme.Accent), 0, ImDrawFlags.None, 2 * scale);
                if (ImGui.IsItemDeactivated())
                {
                    _dragFrom = null;
                    if ((b - a).X * k > 8 && (b - a).Y * k > 8)
                    {
                        _framing = false;
                        _ = DetectRegionAsync([a.X, a.Y, b.X, b.Y]);
                    }
                }
            }
            else if (hovered) ImGui.SetTooltip(Loc.T("按住拖出一个框，包住要用的那张脸"));
        }
        else if (hover >= 0 && ImGui.IsItemClicked() && hover != _face)
        {
            _face = hover;
            RequestApply();
        }
        if (_loading)
            dl.AddText(origin + new Vector2(6, 4) * scale, ImGui.GetColorU32(Yellow), Loc.T("正在找脸…"));
    }

    private static float Area(float[] b) => (b[2] - b[0]) * (b[3] - b[1]);

    private static Vector2 Clamp(Vector2 p, Vector2 size) => Vector2.Clamp(p, Vector2.Zero, size);

    /// <summary>还没有图时的拖放区：虚线框 + 图标 + 提示，拖着图片悬停时高亮；点一下选图。</summary>
    private void DrawDropZone(Vector2 size)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##expressionDrop", size);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var online = _main.BackendOnline;
        if (ImGui.IsItemClicked() && online && !_loading) OpenDialog();
        DropTarget();
        var scale = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        var accent = PosegraphTheme.Accent;
        var active = _dragDrop.IsDragging || hovered;
        var line = ImGui.GetColorU32(active ? accent : accent with { W = 0.35f });
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(accent with { W = _dragDrop.IsDragging ? 0.10f : hovered ? 0.06f : 0.03f }), 8 * scale);
        var dash = 8 * scale;
        var min = pos + new Vector2(1.5f * scale);
        var max = pos + size - new Vector2(1.5f * scale);
        for (var x = min.X; x < max.X; x += dash * 2)
        {
            dl.AddLine(new Vector2(x, min.Y), new Vector2(Math.Min(x + dash, max.X), min.Y), line, 1.5f * scale);
            dl.AddLine(new Vector2(x, max.Y), new Vector2(Math.Min(x + dash, max.X), max.Y), line, 1.5f * scale);
        }
        for (var y = min.Y; y < max.Y; y += dash * 2)
        {
            dl.AddLine(new Vector2(min.X, y), new Vector2(min.X, Math.Min(y + dash, max.Y)), line, 1.5f * scale);
            dl.AddLine(new Vector2(max.X, y), new Vector2(max.X, Math.Min(y + dash, max.Y)), line, 1.5f * scale);
        }
        var icon = (_loading ? FontAwesomeIcon.Spinner : FontAwesomeIcon.Smile).ToIconString();
        string[] lines = !online ? [Loc.T("识别后端没有运行：点左下角的状态，再点「启动后端」")]
                         : _loading ? [Loc.T("正在找脸…")]
                         : [Loc.T("把要用表情的图片拖到这里"), Loc.T("或点这里选图，也可以点上面的粘贴按钮")];
        var lineH = ImGui.GetTextLineHeightWithSpacing();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            iconSize = ImGui.CalcTextSize(icon) * 2;
        var y0 = pos.Y + (size.Y - (iconSize.Y + 10 * scale + lineH * lines.Length)) / 2;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            dl.AddText(UiBuilder.IconFont, ImGui.GetFontSize() * 2, new Vector2(pos.X + (size.X - iconSize.X) / 2, y0), line, icon);
        y0 += iconSize.Y + 10 * scale;
        for (var i = 0; i < lines.Length; i++)
        {
            var w = ImGui.CalcTextSize(lines[i]).X;
            dl.AddText(new Vector2(pos.X + (size.X - w) / 2, y0 + i * lineH), ImGui.GetColorU32(i == 0 ? ImGuiCol.Text : ImGuiCol.TextDisabled), lines[i]);
        }
    }

    /// <summary>系统拖来的图片，或从图库拖来的图（取第一张）。</summary>
    private void DropTarget()
    {
        if (_dragDrop.CreateImGuiTarget(LibraryWindow.ExternalDragLabel, out var files, out _)
            && files.FirstOrDefault(ImageLibrary.IsImage) is { } dropped)
            OpenFile(dropped);
        if (!ImGui.BeginDragDropTarget()) return;
        var payload = ImGui.AcceptDragDropPayload(LibraryWindow.InternalDragLabel, ImGuiDragDropFlags.None);
        if (!payload.IsNull && LibraryDragged?.Invoke().FirstOrDefault(ImageLibrary.IsImage) is { } path) OpenFromLibrary(path);
        ImGui.EndDragDropTarget();
    }

    private void OpenDialog()
        => _dialog.OpenFileDialog(Loc.T("打开图片"), Loc.T("图片") + ImageFilter, (ok, paths) =>
        {
            if (ok && paths.Count > 0) OpenFile(paths[0]);
        }, 1, Directory.Exists(_config.LastExpressionDir) ? _config.LastExpressionDir : null);

    private void OpenFile(string path)
    {
        _config.LastExpressionDir = Path.GetDirectoryName(path) ?? "";
        _pi.SavePluginConfig(_config);
        _restore = null;
        _ = LoadAsync(Path.GetFileName(path), async () => await File.ReadAllBytesAsync(path), path);
    }

    /// <summary>从图库打开：「表情」分类里存过的图恢复当时选的脸和设置，别的图和打开文件一样。</summary>
    public void OpenFromLibrary(string path)
    {
        var library = _main.Library;
        _restore = File.Exists(path) ? library.ReadExpression(library.Hash(path)) : null;
        _ = LoadAsync(Path.GetFileName(path), async () => await File.ReadAllBytesAsync(path), path);
    }

    private async Task PasteAsync()
    {
        try
        {
            var content = await ClipboardImage.ReadAsync(_textures, _readback);
            if (content is null)
            {
                SetStatus(Loc.T("剪切板里没有图片"), Yellow);
                return;
            }
            _restore = null;
            if (content.Png is { } png) await LoadAsync(Loc.T("剪切板图片"), () => Task.FromResult(png), null);
            else OpenFile(content.Files[0]);   // 资源管理器里复制的图片文件：和打开文件一样
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("读取剪切板失败：{0}", ex.Message), Red);
        }
    }

    /// <summary>载入一张图：预览纹理（文件先缩到长边 1280）、传给后端找脸；找到脸就选最大的一张并套用。</summary>
    private async Task LoadAsync(string name, Func<Task<byte[]>> read, string? path)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        _loading = true;
        _opening = true;
        _framing = false;
        SetStatus(Loc.T("正在找脸…"), Yellow);
        try
        {
            var bytes = await read();
            var texture = await PreviewAsync(bytes, path);
            var (found, upload) = await UploadAsync(bytes);
            if (version != _loadVersion)
            {
                texture.Dispose();
                return;
            }
            var old = _texture;
            (_texture, _upload, _image, _imageName, _result, _sourcePath) = (texture, upload, found, name, null, path);
            old?.Dispose();
            _opening = false;
            _face = found.Faces.Length > 0 ? 0 : -1;
            if (_restore is { } saved && found.Available)
            {
                _restore = null;
                Restore(saved);
                var match = BestMatch(found.Faces, saved.Box);
                if (match >= 0) _face = match;
                else
                {
                    // 存的那张脸自动没找到（当时是框选出来的）：照存的框再框一次
                    _face = -1;
                    await DetectRegionAsync(saved.Box);
                    return;
                }
            }
            if (!found.Available) SetStatus(found.Reason, Red);
            else if (_face < 0) SetStatus(found.Reason.Length > 0 ? found.Reason : Loc.T("没找到脸：在图上框出脸再试一次"), Yellow);
            else
            {
                SetStatus(found.Faces.Length > 1 ? Loc.F("找到 {0} 张脸，用的是最大的一张；点图上的框换一张", found.Faces.Length) : "", Grey);
                RequestApply();
            }
            if (_face < 0 && found.Available) _framing = true;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) SetStatus(Loc.F("载入失败：{0}", ex.Message), Red);
        }
        finally
        {
            if (version == _loadVersion) _loading = _opening = false;
        }
    }

    /// <summary>恢复图库里存的设置（强度、分项、翻转、补全）。</summary>
    private void Restore(SavedExpression saved)
    {
        _config.ExpressionStrength = saved.Strength;
        _config.ExpressionGains = new Dictionary<string, float>(saved.Gains);
        _config.ExpressionKeep = [.. saved.Keep];
        _config.ExpressionMirror = saved.Mirror;
        _config.ExpressionSymmetry = saved.Symmetry;
        _pi.SavePluginConfig(_config);
    }

    /// <summary>和 box 重合最多的那张脸（交并比至少 0.3），没有返回 -1。</summary>
    private static int BestMatch(ExpressionFace[] faces, float[] box)
    {
        var best = -1;
        var bestIou = 0.3f;
        for (var i = 0; i < faces.Length; i++)
        {
            var b = faces[i].Box;
            var w = Math.Min(b[2], box[2]) - Math.Max(b[0], box[0]);
            var h = Math.Min(b[3], box[3]) - Math.Max(b[1], box[1]);
            if (w <= 0 || h <= 0) continue;
            var inter = w * h;
            var iou = inter / (Area(b) + Area(box) - inter);
            if (iou > bestIou) (best, bestIou) = (i, iou);
        }
        return best;
    }

    /// <summary>存进图库的「表情」分类：复制图片（已在里面就不复制，内容相同的不重复存），记下选的脸和现在的设置。</summary>
    private void SaveToLibrary()
    {
        if (_image is not { } image || _face < 0 || _face >= image.Faces.Length) return;
        var box = image.Faces[_face].Box;
        var source = _sourcePath;
        var upload = _upload;
        var saved = new SavedExpression(box, _config.ExpressionStrength, new Dictionary<string, float>(_config.ExpressionGains),
                                        [.. _config.ExpressionKeep], _config.ExpressionMirror, _config.ExpressionSymmetry, DateTime.Now);
        Task.Run(() =>
        {
            try
            {
                var library = _main.Library;
                string target;
                var duplicate = false;
                if (source is not null && File.Exists(source))
                {
                    if (library.IsExpression(source)) (target, duplicate) = (source, true);
                    else
                    {
                        var r = library.Import([source], library.ExpressionRoot, library.ExpressionRoot);
                        (target, duplicate) = r.Added.Count > 0 ? (r.Added[0], false) : (r.Duplicates[0].Existing, true);
                    }
                }
                else if (upload is not null) target = library.SaveClipboard(upload, library.ExpressionRoot, library.ExpressionRoot, out duplicate);
                else return;
                library.WriteExpression(library.Hash(target), saved);
                _sourcePath = target;
                LibraryChanged?.Invoke();
                SetStatus(duplicate ? Loc.F("已更新图库「表情」里的「{0}」", Path.GetFileName(target))
                                    : Loc.F("已存进图库「表情」：{0}", Path.GetFileName(target)), Green);
            }
            catch (Exception ex)
            {
                SetStatus(Loc.F("存进图库失败：{0}", ex.Message), Red);
            }
        });
    }

    private async Task<IDalamudTextureWrap> PreviewAsync(byte[] bytes, string? path)
    {
        if (path is not null)
        {
            try
            {
                var png = await Task.Run(() =>
                {
                    var (rgba, width, height) = WicThumbnail.Decode(path, PreviewMaxSide);
                    return ShotImage.EncodePng(new PixelImage(rgba, width, height, 4));
                });
                return await _textures.CreateFromImageAsync(png, "Posegraph expression");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // WIC 解不了的格式交给 Dalamud
            }
        }
        return await _textures.CreateFromImageAsync(bytes, "Posegraph expression");
    }

    /// <summary>传给后端找脸；后端解不了的格式（HEIC 等）先经 Windows 转成 PNG 再传。返回结果和实际传上去的字节。</summary>
    private async Task<(ExpressionImage Found, byte[] Upload)> UploadAsync(byte[] bytes)
    {
        try
        {
            return (await _main.Client.ExpressionImageAsync(bytes), bytes);
        }
        catch (BackendException ex) when (ex.StatusCode == 400)
        {
            var png = await TextureImages.ToPngAsync(_textures, _readback, bytes);
            return (await _main.Client.ExpressionImageAsync(png), png);
        }
    }

    private async Task DetectRegionAsync(float[] box)
    {
        if (_image is not { } image) return;
        _loading = true;
        SetStatus(Loc.T("正在框里找脸…"), Yellow);
        try
        {
            ExpressionImage found;
            try
            {
                found = await _main.Client.ExpressionDetectAsync(image.ImageId, box);
            }
            catch (BackendException ex) when (ex.StatusCode == 404 && _upload is not null)
            {
                found = await _main.Client.ExpressionImageAsync(_upload);   // 后端重启过：重传再框
                found = await _main.Client.ExpressionDetectAsync(found.ImageId, box);
            }
            _image = found;
            if (found.Found > 0)
            {
                _face = 0;
                SetStatus("", Grey);
                RequestApply();
            }
            else
            {
                _face = Math.Min(_face, found.Faces.Length - 1);
                SetStatus(found.Reason, Yellow);
            }
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("找脸失败：{0}", ex.Message), Red);
        }
        finally
        {
            _loading = false;
        }
    }

    private void ClearImage()
    {
        Interlocked.Increment(ref _loadVersion);
        _texture?.Dispose();
        (_texture, _upload, _image, _imageName, _face, _result, _framing, _loading, _sourcePath) = (null, null, null, "", -1, null, false, false, null);
        SetStatus("", Grey);
    }

    // ------------------------------------------------------------------ 调整

    private void DrawFaceInfo(ExpressionFace f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (_texture is not null && _image is { } image)
        {
            // 脸部放大图：按脸框放大 1.3 倍的正方形裁一块
            var w = image.ImageSize[0];
            var h = image.ImageSize[1];
            var c = new Vector2(f.Box[0] + f.Box[2], f.Box[1] + f.Box[3]) / 2;
            var side = Math.Max(f.Box[2] - f.Box[0], f.Box[3] - f.Box[1]) * 1.3f;
            var uv0 = new Vector2(Math.Max(0, c.X - side / 2) / w, Math.Max(0, c.Y - side / 2) / h);
            var uv1 = new Vector2(Math.Min(w, c.X + side / 2) / w, Math.Min(h, c.Y + side / 2) / h);
            var thumb = 64 * scale;
            var aspect = (uv1.X - uv0.X) * w / Math.Max(1e-3f, (uv1.Y - uv0.Y) * h);
            ImGui.Image(_texture.Handle, aspect >= 1 ? new Vector2(thumb, thumb / aspect) : new Vector2(thumb * aspect, thumb), uv0, uv1);
            ImGui.SameLine();
        }
        using (ImRaii.Group())
        {
            ImGui.TextColored(f.Used ? Green : Yellow, Loc.F("置信度 {0:0%}", f.Confidence));
            ImGui.SameLine();
            ImGui.TextDisabled(Loc.F("左右 {0:0}°，上下 {1:0}°", f.YawDeg, f.PitchDeg));
            var width = ImGui.GetContentRegionAvail().X;
            if (!f.Used && f.Reason.Length > 0) UiText.Wrapped(Loc.F("可能不准：{0}", f.Reason), Yellow, width);
            if (Math.Abs(f.YawDeg) >= 30 && _config.ExpressionSymmetry)
                UiText.Wrapped(Loc.T("侧脸：远侧那半张脸照着看得见的一半来"), Grey, width);
        }
    }

    private void DrawControls()
    {
        var apply = false;
        // 滑条右边的标签对齐成一列：滑条右端都在同一处
        var labels = MainWindow.FaceGroups.Select(g => Loc.T(g.Label)).Append(Loc.T("强度"));
        var labelColumn = labels.Max(l => ImGui.CalcTextSize(l).X) + ImGui.GetStyle().ItemInnerSpacing.X + 4 * ImGuiHelpers.GlobalScale;
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X - labelColumn;
        var strength = _config.ExpressionStrength;
        Slider(Loc.T("强度") + "##expression", right, ref strength, 0, 2, 1, Loc.T("所有表情的幅度倍数：图片表情不明显时调大，夸张时调小"), ref apply);
        _config.ExpressionStrength = strength;

        UiText.Fit(Loc.T("分项：不勾的保持角色原来的样子"), PosegraphTheme.Blue);
        using (ImRaii.PushIndent())
            foreach (var (key, label, tip) in MainWindow.FaceGroups)
            {
                var replace = !_config.ExpressionKeep.Contains(key);
                if (ImGui.Checkbox($"##exprReplace{key}", ref replace))
                {
                    if (replace) _config.ExpressionKeep.Remove(key);
                    else _config.ExpressionKeep.Add(key);
                    apply = true;
                }
                Tip(Loc.T("勾上 = 换成图片里的；不勾 = 保留角色原来的样子"));
                ImGui.SameLine();
                var gain = _config.ExpressionGains.TryGetValue(key, out var g) ? g : 1f;
                using (ImRaii.Disabled(!replace))
                    Slider($"{Loc.T(label)}##exprGain{key}", right, ref gain, 0, 2, 1, Loc.T(tip) + Loc.T("\n和上面的强度相乘；再大也不会超过游戏里这块能动的范围"), ref apply);
                if (Math.Abs(gain - 1f) < 1e-4f) _config.ExpressionGains.Remove(key);
                else _config.ExpressionGains[key] = gain;
            }

        var mirror = _config.ExpressionMirror;
        if (ImGui.Checkbox(Loc.T("左右翻转"), ref mirror))
        {
            _config.ExpressionMirror = mirror;
            apply = true;
        }
        Tip(Loc.T("把表情左右对调：自拍、镜像照片，或者想让歪嘴、眨眼换到另一边时用"));
        ImGui.SameLine();
        var symmetry = _config.ExpressionSymmetry;
        if (ImGui.Checkbox(Loc.T("侧脸补全另一半"), ref symmetry))
        {
            _config.ExpressionSymmetry = symmetry;
            apply = true;
        }
        Tip(Loc.T("侧过 30° 以上时，远侧那半张脸看不清，照着看得见的一半来（左右对称）"));
        if (!apply) return;
        _pi.SavePluginConfig(_config);
        RequestApply();
    }

    /// <summary>滑条，右端到屏幕坐标 right（标签在右边对齐成一列）；右键恢复默认值；松手时 apply 置 true。</summary>
    private static void Slider(string label, float right, ref float value, float min, float max, float reset, string tip, ref bool apply)
    {
        ImGui.SetNextItemWidth(Math.Max(80 * ImGuiHelpers.GlobalScale, right - ImGui.GetCursorScreenPos().X));
        ImGui.SliderFloat(label, ref value, min, max, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit()) apply = true;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && value != reset)
        {
            value = reset;
            apply = true;
        }
        Tip(tip + Loc.T("\n右键恢复默认"));
    }

    // ------------------------------------------------------------------ 结果

    private void DrawResult()
    {
        var gposing = _clientState.IsGPosing;
        var canRestore = _actor is { } actor && _writer.CanRestore(actor);
        using (ImRaii.Disabled(!canRestore || _applying))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.History, Loc.T("恢复原表情")))
                _ = RestoreAsync();
        Tip(Loc.T("把角色的脸放回第一次在这里套用表情之前的样子"));
        ImGui.SameLine();
        using (ImRaii.Disabled(_face < 0 || _applying || !gposing))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Redo, Loc.T("重新套用")))
                RequestApply();
        Tip(Loc.T("再套一次（在 Brio 里改过脸、或者角色换了姿势之后）"));
        ImGui.SameLine();
        using (ImRaii.Disabled(_face < 0 || _image is null))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Bookmark, Loc.T("存进图库")))
                SaveToLibrary();
        Tip(Loc.T("把这张图连同选的脸、强度和分项存进图库的「表情」分类（和识别姿势的图分开）；以后在图库里双击就回到这个表情"));
        if (_applying)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Yellow, Loc.T("正在套用…"));
        }
        if (!gposing)
        {
            UiText.Fit(Loc.T("进 GPose 后才能套到角色上"), Yellow);
            return;
        }
        if (_result is not { } r) return;
        if (r.Applied && r.Bones.Length == 0)
        {
            UiText.Fit(Loc.T("分项都选了不换：角色保持原来的表情"), Grey);
            return;
        }
        if (r.Applied)
        {
            var side = r.Filled switch { "l" => Loc.T("，左半边脸是照右半边补的"), "r" => Loc.T("，右半边脸是照左半边补的"), _ => "" };
            UiText.Fit(Loc.F("已套到 {0}（面部骨架 {1}，{2} 根骨骼）", _appliedActor ?? "?", r.Skeleton ?? "?", r.Bones.Length) + side, Green);
            if (r.Warning.Length > 0) UiText.Fit(Loc.F("这张脸可能不准：{0}", r.Warning), Yellow);
            if (r.Channels is { Count: > 0 } channels)
                UiText.Fit(string.Join("，", channels.OrderByDescending(kv => Math.Abs(kv.Value)).Take(5).Select(kv => $"{kv.Key} {kv.Value:0.00}")), Grey);
            return;
        }
        if (r.Reason.Length > 0) UiText.Wrapped(r.Reason, Yellow, ImGui.GetContentRegionAvail().X);
        if (r.NeedsDump && DumpFaceData is not null)
        {
            if (ImGui.SmallButton(Loc.T("导出游戏表情数据"))) DumpFaceData();
            Tip(Loc.T("从游戏文件里导出各种族的表情动画（一两分钟，只需一次），导出后点「重新套用」"));
        }
    }

    /// <summary>要套用：已经在套就等这次完了再来一次（拖滑条时只保留最新的一次）。</summary>
    private void RequestApply()
    {
        lock (_applyLock)
        {
            _applyWanted = true;
            if (_applyRunning) return;
            _applyRunning = true;
        }
        Task.Run(async () =>
        {
            while (true)
            {
                lock (_applyLock)
                {
                    if (!_applyWanted)
                    {
                        _applyRunning = false;
                        return;
                    }
                    _applyWanted = false;
                }
                _applying = true;
                var actor = _actor;
                try
                {
                    await ApplyOnceAsync(actor);
                }
                catch (Exception ex)
                {
                    SetStatus(Loc.F("套用失败：{0}", ex.Message), Red);
                }
                finally
                {
                    if (actor is { } index) await _writer.ReleaseAsync(index);   // 没套成就让动画接着播
                    _applying = false;
                }
            }
        });
    }

    private async Task ApplyOnceAsync(int? chosen)
    {
        if (_image is not { } image || _face < 0 || _face >= image.Faces.Length) return;
        if (!_clientState.IsGPosing) return;
        if (chosen is not { } actor)
        {
            SetStatus(_main.Actors.Length > 0 ? Loc.T("先在上面选一个角色") : Loc.T("没有可用的角色"), Yellow);
            return;
        }
        var face = _face;
        var (reference, race, error) = await _writer.ReferenceAsync(actor);
        if (error is not null || reference is null)
        {
            SetStatus(error ?? Loc.T("Brio 没有返回角色的姿势"), Red);
            return;
        }
        ExpressionSolve solved;
        try
        {
            solved = await Solve(image.ImageId);
        }
        catch (BackendException ex) when (ex.StatusCode == 404 && _upload is not null)
        {
            // 后端重启过、或者图被挤出缓存：重传（脸按同样的顺序找出来）
            var again = await _main.Client.ExpressionImageAsync(_upload);
            if (face >= again.Faces.Length) throw;
            _image = again;
            solved = await Solve(again.ImageId);
        }
        _result = solved;
        if (!solved.Applied || solved.Pose is null)
        {
            SetStatus("", Grey);
            return;
        }
        var target = FacePose.Parse(solved.Pose);
        var written = await _writer.ApplyAsync(actor, target);
        if (written is not null)
        {
            SetStatus(written, Red);
            return;
        }
        _appliedActor = _main.Actors.FirstOrDefault(x => x.Index == actor).Name;
        SetStatus("", Grey);

        Task<ExpressionSolve> Solve(string imageId)
            => _main.Client.ExpressionSolveAsync(imageId, face, reference, race, _config.ExpressionStrength, new(_config.ExpressionGains),
                                                 [.. _config.ExpressionKeep], _config.ExpressionMirror, _config.ExpressionSymmetry);
    }

    private async Task RestoreAsync()
    {
        if (_actor is not { } actor) return;
        _applying = true;
        try
        {
            var error = await _writer.RestoreAsync(actor);
            if (error is null)
            {
                _result = null;
                SetStatus(Loc.T("已恢复原表情"), Green);
            }
            else SetStatus(error, Red);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("恢复失败：{0}", ex.Message), Red);
        }
        finally
        {
            _applying = false;
        }
    }

    // ------------------------------------------------------------------ 小工具

    private void SetStatus(string text, Vector4 color) => (_status, _statusColor) = (text, color);

    private static void Section(string title, bool first = false)
    {
        if (!first) ImGui.Spacing();
        ImGui.TextDisabled(title);
        ImGui.Separator();
    }

    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text);
    }

    public void Dispose() => _texture?.Dispose();
}
