using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Posegraph.Backend;
using Posegraph.Library;
using Posegraph.Lighting;

namespace Posegraph.UI;

/// <summary>
/// 灯光窗口：上面是方案（点一下就给当前角色打好光），中间是整体亮度 / 冷暖 / 灯距 / 补光，
/// 3D 布光（拖灯、拖对准点、光锥和光照预览球）在贴着右边的 LightingSceneWindow 里，点「3D 布光」展开 / 收起；
/// 方案最前面是「照片同款」：按主窗口照片里人物脸上的明暗估出主光，照着摆（后端 lighting.py）；「照片配色」只按照片换颜色。
/// 方案下面是跟随角色、自动调亮度这些开关，和把灯光存进主窗口当前图片（图库）。
/// 「照谁」：单人 / 一组（一套灯罩住勾选的人）/ 每人一套 / 自动（近的合一套、远的各一套），人散开的大场景也都照得到。
/// 下面「逐盏调整」给熟悉打光的人：每盏灯的方位、仰角、距离、颜色、光斑、灯头偏角都能改，可独显 / 关掉，改好可存成自己的方案；
/// 还能加灯（主光、轮廓光、头发光这些预设，加进正在调的那一套）、删灯，单盏 / 整套恢复成方案原样。
/// 灯光窗口和 3D 布光共用一份撤销记录：改参数、拖灯、加删灯、换方案都能撤销 / 重做（只有按钮：Ctrl+Z 留给 Brio，它选中镜头时也用 Ctrl+Z 撤销）。
/// </summary>
public sealed class LightingWindow : Window
{
    private static readonly Vector4 Green = PosegraphTheme.Green;
    private static readonly Vector4 Yellow = PosegraphTheme.Yellow;
    private static readonly Vector4 Grey = PosegraphTheme.Grey;

    private readonly LightingService _service;
    private readonly Configuration _config;
    private readonly IDalamudPluginInterface _pi;
    private readonly Func<int?> _actor;
    private readonly Func<bool> _inGpose;
    private readonly Func<bool> _hasPhoto;
    private readonly Func<Task<PhotoLighting?>> _photoLighting;
    private readonly Func<string?> _imageSha1;
    private readonly ImageLibrary _library;
    private readonly Func<(int Index, string Name)[]> _actors;
    private string _status = "";
    private Vector4 _statusColor = Grey;
    private PhotoLighting? _photo;        // 最近一次从照片估的光（画照片颜色色块用）和它对应的图
    private string? _photoImage;
    private bool _busy;
    private string? _ok;                  // 动作自己给的成功提示（盖过 Run 的默认提示）
    private string _saveName = "";
    private bool _openSelected;   // 下一帧把选中的灯在「逐盏调整」里展开

    public LightingWindow(LightingService service, Configuration config, IDalamudPluginInterface pi, Func<int?> actor, Func<bool> inGpose,
                          Func<bool> hasPhoto, Func<Task<PhotoLighting?>> photoLighting, Func<string?> imageSha1, ImageLibrary library,
                          Func<(int Index, string Name)[]> actors)
        : base(Loc.Title("Posegraph 灯光", "PosegraphLighting"))
    {
        _service = service;
        _config = config;
        _pi = pi;
        _actor = actor;
        _inGpose = inGpose;
        _hasPhoto = hasPhoto;
        _photoLighting = photoLighting;
        _imageSha1 = imageSha1;
        _library = library;
        _actors = actors;
        _service.Notice += (text, ok) => SetStatus(text, ok ? Green : Yellow);
        Size = new Vector2(540, 760);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(380, 360), MaximumSize = new Vector2(4000, 4000) };
        // 竖滚动条一直留着：窗口里好几处按宽度决定换不换行（按钮挤到下一行、卡片条、文字），
        // 滚动条一会儿有一会儿没有时宽度跟着变、内容高度又跟着变，正好卡在临界高度时界面每帧来回跳
        Flags |= ImGuiWindowFlags.AlwaysVerticalScrollbar;
    }

    public override void PreDraw()
    {
        // 提示放在标题栏：不占窗口里的位置，出现、消失时下面的按钮不会跳
        var title = Loc.T("Posegraph 灯光");
        if (_status.Length > 0)
            title += "  ·  " + (_statusColor == Yellow ? Loc.T("注意：") : "") + _status.Replace('\n', ' ');
        WindowName = title + "###PosegraphLighting";
        PosegraphTheme.Push();
    }

    public override void PostDraw() => PosegraphTheme.Pop();

    /// <summary>窗口关掉时遮罩片窗口一起关。</summary>
    public override void OnClose() => GoboWindow?.Close();

    /// <summary>3D 布光窗口（Plugin 接上），点「3D 布光」展开 / 收起。</summary>
    public Window? SceneWindow { get; set; }

    /// <summary>遮罩片窗口（Plugin 接上）：遮罩片下拉框旁边的按钮打开。</summary>
    public GoboWindow? GoboWindow { get; set; }

    /// <summary>窗口的位置和大小（3D 布光窗口贴在它右边）。</summary>
    public Vector2 WindowPos { get; private set; }

    public Vector2 WindowSize { get; private set; }

    /// <summary>选中第 i 盏灯，并在「逐盏调整」里展开它（3D 布光窗口点灯按钮用）；null 为取消选中。</summary>
    public void OpenLight(int? i)
    {
        _service.SelectedLight = i;
        _openSelected = i is not null;
    }

    public override void Draw()
    {
        WindowPos = ImGui.GetWindowPos();
        WindowSize = ImGui.GetWindowSize();
        if (!_inGpose())
        {
            ImGui.TextColored(Yellow, Loc.T("进入 GPose 后才能打光"));
            return;
        }
        DrawToolbar();
        DrawPhotoSwatches();
        DrawRigs();
        DrawTweaks();
        ImGui.Separator();
        DrawLights();
    }

    /// <summary>撤销、重做两个按钮（灯光窗口和 3D 布光窗口都有）。</summary>
    public void DrawUndoRedo()
    {
        using (ImRaii.Disabled(!_service.CanUndo || _busy))
            if (ImGuiComponents.IconButton("##lightUndo", FontAwesomeIcon.Undo)) Undo();
        Tip(Loc.T("撤销"));
        ImGui.SameLine();
        using (ImRaii.Disabled(!_service.CanRedo || _busy))
            if (ImGuiComponents.IconButton("##lightRedo", FontAwesomeIcon.Redo)) Redo();
        Tip(Loc.T("重做"));
    }

    private void Undo()
    {
        if (_busy || !_service.CanUndo) return;
        _service.Undo();
        SetStatus(Loc.T("已撤销"), Grey);
    }

    private void Redo()
    {
        if (_busy || !_service.CanRedo) return;
        _service.Redo();
        SetStatus(Loc.T("已重做"), Grey);
    }

    /// <summary>
    /// 最上面一行：撤销 / 重做、照片同款 / 照片配色；右边是重新摆、3D 布光、存进图库、选项（⚙）。
    /// 设一次就不动的开关（跟随镜头、跟随角色、打光范围、照谁）都收在 ⚙ 里，不占主界面。
    /// </summary>
    private void DrawToolbar()
    {
        DrawUndoRedo();
        ImGui.SameLine();
        DrawPhotoButtons();
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var button = ImGui.GetFrameHeight() + 8 * ImGuiHelpers.GlobalScale;   // 图标按钮比行高略宽
        var count = SceneWindow is null ? 4 : 5;
        var x = ImGui.GetWindowContentRegionMax().X - button * count - spacing * (count - 1);
        if (ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + spacing <= x) ImGui.SameLine(x);
        using (ImRaii.Disabled(_busy || _service.Active is null))
            if (ImGuiComponents.IconButton("##lightReplace", FontAwesomeIcon.SyncAlt))
                Run(() => _service.ReplaceAsync(_actor()), Loc.T("已按角色现在的位置重新摆"));
        Tip(Loc.T("重新摆：角色挪动、换了姿势后点这里，重新读脸的位置和朝向"));
        // 在游戏画面里摆灯（LightingOverlay 照这个开关画手柄）
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.55f }, _config.LightInGameHandles))
            if (ImGuiComponents.IconButton("##lightInGame", FontAwesomeIcon.HandPointer))
            {
                _config.LightInGameHandles = !_config.LightInGameHandles;
                _pi.SavePluginConfig(_config);
            }
        Tip(Loc.T("在画面里摆灯：在游戏画面上直接拖灯\n拖灯：绕脸转；按住 Shift 拖：改远近\n点灯：选中；拖选中那盏的菱形：改灯头朝哪"));
        if (SceneWindow is { } scene)
        {
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.55f }, scene.IsOpen))
                if (ImGuiComponents.IconButton("##lightScene", FontAwesomeIcon.Cube))
                    scene.IsOpen = !scene.IsOpen;
            Tip(Loc.T("展开 / 收起 3D 布光窗口：贴在这个窗口右边，拖灯、拖对准点"));
        }
        ImGui.SameLine();
        DrawLibraryButton();
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("##lightOptions", FontAwesomeIcon.Cog)) ImGui.OpenPopup("##lightOptionsPopup");
        Tip(Loc.T("选项：跟随镜头、跟随角色、打光范围、照谁（多人）、关掉所有灯"));
        DrawOptionsPopup();
    }

    /// <summary>⚙ 弹出的选项：跟随镜头 / 角色、打光范围、照谁、关掉所有灯。</summary>
    private void DrawOptionsPopup()
    {
        ImGui.SetNextWindowSizeConstraints(new Vector2(340 * ImGuiHelpers.GlobalScale, 0), new Vector2(640 * ImGuiHelpers.GlobalScale, 4000));
        if (!ImGui.BeginPopup("##lightOptionsPopup")) return;
        if (Check(Loc.T("跟随镜头"), _config.LightFollowCamera, v => _config.LightFollowCamera = v,
                  Loc.T("转镜头时灯跟着转，始终从镜头这一侧照亮脸")))
            _pi.SavePluginConfig(_config);
        ImGui.SameLine();
        if (Check(Loc.T("跟随角色"), _config.LightFollowSubject, v => _config.LightFollowSubject = v,
                  Loc.T("角色换了姿势、被挪动或转身后自动重新摆灯（在 Brio 里手动改骨骼后点「重新摆」）")))
            _pi.SavePluginConfig(_config);
        DrawFraming();
        DrawPeople();
        ImGui.Separator();
        using (ImRaii.Disabled(_busy || _service.Active is null))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Trash, Loc.T("关掉所有灯")))
            {
                _service.Checkpoint();
                _service.Clear();
                SetStatus(Loc.T("已关掉 Posegraph 打的灯"), Grey);
                ImGui.CloseCurrentPopup();
            }
        Tip(Loc.T("去掉 Posegraph 打的所有灯（可以撤销）"));
        ImGui.EndPopup();
    }

    /// <summary>存进图库的按钮：这张图存过灯光时图标是绿的；点开是存 / 更新、删除、套姿势时恢复。</summary>
    private void DrawLibraryButton()
    {
        var sha1 = _imageSha1();
        var saved = sha1 is not null && _library.HasLighting(sha1);
        using (ImRaii.PushColor(ImGuiCol.Text, Green, saved))
            if (ImGuiComponents.IconButton("##lightLibrary", FontAwesomeIcon.Save)) ImGui.OpenPopup("##lightLibraryPopup");
        Tip(saved ? Loc.T("这张图存了灯光：点开更新或删除")
                  : Loc.T("把现在的灯存进主窗口当前的图（图库），以后套这张图的姿势时一并恢复"));
        if (!ImGui.BeginPopup("##lightLibraryPopup")) return;
        DrawLibraryRow();
        ImGui.EndPopup();
    }

    /// <summary>照片同款、照片配色（要主窗口识别过照片）。</summary>
    private void DrawPhotoButtons()
    {
        var active = _service.Active?.Id == LightRigs.PhotoRigId;
        var hasPhoto = _hasPhoto();
        using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.55f }, active))
        using (ImRaii.Disabled(_busy || !hasPhoto))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Image, Loc.T("照片同款")))
            {
                _service.Checkpoint();
                Run(ApplyPhotoAsync, Loc.F("已打上「{0}」", Loc.T("照片同款")));
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            var tip = Loc.T("按主窗口照片里人物脸上的明暗，估出主光从哪来、软硬、冷暖和光比，照着摆灯。\n"
                            + "没有脸（没拍到头、背对、脸太小）时改看身上露出的皮肤；皮肤也少时按衣服的明暗强制估，只当个大概。色温只分得出冷暖。第一次点要算几秒");
            ImGui.SetTooltip(!hasPhoto ? Loc.T("主窗口先识别一张照片") : active ? tip + "\n\n" + _service.Active!.Description : tip);
        }
        UiText.SameLineIfFits(UiText.IconButtonWidth(Loc.T("照片配色")));
        using (ImRaii.Disabled(_busy || !hasPhoto || _service.Active is null))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Palette, Loc.T("照片配色")))
            {
                _service.Checkpoint();
                Run(ApplyPhotoColorsAsync, Loc.T("已按照片换了灯的颜色"));
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!hasPhoto ? Loc.T("主窗口先识别一张照片")
                             : Loc.T("灯的位置不动，只按照片换颜色：主光用照片主光的颜色，补光用照片里环境光的颜色，\n"
                                     + "背后的灯用照片背景的颜色；照片背景不暗时再加一盏照向身后的背景光。先选一套方案"));
    }

    private string _rigSearch = "";
    private string? _tabRig;   // 页签上次跟着跳的方案

    private string _rigCategory = LightRigs.Categories[0];   // 现在看的页签

    /// <summary>
    /// 方案：按「人像 / 电影感 / 情景 / 实验 / 我的」分页签，点一下就打上。两种显示（右上角切换，记在配置里）：
    /// 卡片（灯照在球上的小图 + 名字，可收起成一行左右滑）和按钮（只有名字，换行排开）。
    /// 页签行右边：上一个 / 下一个（在当前页签或搜索结果里挨个试）、切换显示、搜索框；搜索框有字时列出名字或说明里带这几个字的方案。
    /// </summary>
    private void DrawRigs()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var query = _rigSearch.Trim();
        // 换了方案（撤销、套图库里的灯、3D 布光里加灯……）时跳到它所在的页签
        string? jump = null;
        if (_service.Active?.Id != _tabRig)
        {
            _tabRig = _service.Active?.Id;
            if (_service.Active is { } active && active.Id != LightRigs.PhotoRigId && active.Id != LightRigs.ManualRigId)
            {
                jump = LightRigs.CategoryOf(active);
                _rigCategory = jump;
                _scrollToActive = true;
            }
        }
        var rigs = query.Length > 0
            ? _service.Rigs.Where(r => Loc.T(r.Name).Contains(query, StringComparison.OrdinalIgnoreCase)
                                       || r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                       || Loc.T(r.Description).Contains(query, StringComparison.OrdinalIgnoreCase)).ToList()
            : _service.Rigs.Where(r => LightRigs.CategoryOf(r) == _rigCategory).ToList();

        // 页签和右边的按钮放在两列表格里：页签只占左列，挤了自己缩，不会被右边的按钮盖住
        var searchW = 96 * scale;
        var iconW = ImGui.GetFrameHeight() + 4 * scale;
        var rightW = searchW + 3 * iconW + 3 * spacing;
        using (var table = ImRaii.Table("##rigHeader", 2, ImGuiTableFlags.None))
        {
            if (table)
            {
                ImGui.TableSetupColumn("##rigTabs", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##rigTools", ImGuiTableColumnFlags.WidthFixed, rightW);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.BeginTabBar("##rigTabs"))
                {
                    foreach (var category in LightRigs.Categories)
                    {
                        var open = ImGui.BeginTabItem(Loc.T(category) + "##rigTab" + category,
                                                      category == jump ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
                        Tip(Loc.T("点一个方案，给主窗口当前的角色打光（灯跟着人和镜头摆）"));
                        if (!open) continue;
                        if (jump is null && _rigCategory != category)
                        {
                            _rigCategory = category;
                            _scrollToActive = true;
                        }
                        ImGui.EndTabItem();
                    }
                    ImGui.EndTabBar();
                }
                ImGui.TableNextColumn();
                using (ImRaii.Disabled(_busy || rigs.Count == 0))
                {
                    if (ImGuiComponents.IconButton("##rigPrev", FontAwesomeIcon.ChevronLeft)) StepRig(rigs, -1);
                    Tip(Loc.T("上一个方案"));
                    ImGui.SameLine();
                    if (ImGuiComponents.IconButton("##rigNext", FontAwesomeIcon.ChevronRight)) StepRig(rigs, 1);
                    Tip(Loc.T("下一个方案：一个个点过去试，不用找"));
                }
                ImGui.SameLine();
                if (ImGuiComponents.IconButton("##rigView", _config.LightRigButtons ? FontAwesomeIcon.ThLarge : FontAwesomeIcon.ThList))
                {
                    _config.LightRigButtons = !_config.LightRigButtons;
                    _pi.SavePluginConfig(_config);
                }
                Tip(_config.LightRigButtons ? Loc.T("改成卡片：每个方案一张小图，看得出灯从哪边照")
                                            : Loc.T("改成按钮：只列名字，更紧凑"));
                ImGui.SameLine();
                ImGui.SetNextItemWidth(searchW);
                ImGui.InputTextWithHint("##rigSearch", Loc.T("搜索方案"), ref _rigSearch, 40);
                Tip(Loc.T("按名字或说明找方案"));
            }
        }

        if (query.Length > 0)
        {
            if (rigs.Count == 0) ImGui.TextDisabled(Loc.T("没有找到这样的方案"));
            else DrawRigList(rigs);
            return;
        }
        if (_rigCategory == "我的")
        {
            DrawMyRigs(rigs);
            return;
        }
        if (_rigCategory == "实验")
        {
            // 只占一行（放不下就截断，悬停看全文）：自动换行的话行数随窗口竖滚动条出没变化，也会让界面来回跳
            var hint = Loc.T("这一页演示「添加灯」菜单里新灯具的用法：套上后点开每盏灯，照着说明里的「试试」改参数，调好了存成自己的方案");
            ImGui.TextColored(Grey, UiText.Ellipsize(hint, ImGui.GetContentRegionAvail().X));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        }
        DrawRigList(rigs);
    }

    /// <summary>上一个 / 下一个：在 rigs 里接着现在用的那个往前 / 往后（现在用的不在里面时从头 / 从尾开始），首尾相接。</summary>
    private void StepRig(IReadOnlyList<LightRig> rigs, int step)
    {
        if (_busy || rigs.Count == 0) return;
        var index = -1;
        for (var i = 0; i < rigs.Count; i++)
            if (rigs[i].Id == _service.Active?.Id) index = i;
        var next = index < 0 ? (step > 0 ? 0 : rigs.Count - 1) : ((index + step) % rigs.Count + rigs.Count) % rigs.Count;
        _scrollToActive = true;
        Apply(rigs[next]);
    }

    /// <summary>
    /// 按钮显示：照样换行排开。卡片显示：展开时换行排开，收起时排成一行左右滑；下面一个「收起 / 展开」切换（记在配置里）。
    /// </summary>
    private void DrawRigList(IReadOnlyList<LightRig> rigs)
    {
        if (_config.LightRigButtons)
        {
            DrawRigButtons(rigs);
            return;
        }
        var collapsed = _config.LightRigCardsCollapsed;
        if (collapsed) DrawRigStrip(rigs);
        else DrawRigCards(rigs);
        // 收起 / 展开：透明的小按钮贴在卡片下面左边，不抢眼
        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.PushColor(ImGuiCol.Button, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.Text, Grey))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(6 * scale, 1 * scale)))
            if (ImGuiComponents.IconButtonWithText(collapsed ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronUp,
                                                   collapsed ? Loc.T("展开") + "##rigFold" : Loc.T("收起") + "##rigFold"))
            {
                _config.LightRigCardsCollapsed = !collapsed;
                _scrollToActive = true;
                _pi.SavePluginConfig(_config);
            }
        Tip(collapsed ? Loc.T("展开：所有方案排成几行，一眼看全") : Loc.T("收起：方案排成一行，左右滑动查看，省出地方给下面的灯"));
    }

    /// <summary>按钮显示：只有名字，等宽、自动换行；正在用的高亮。自己存的方案右键删除。</summary>
    private void DrawRigButtons(IReadOnlyList<LightRig> rigs)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var avail = RigRowWidth();
        var widest = rigs.Max(r => ImGui.CalcTextSize(Loc.T(r.Name)).X) + style.FramePadding.X * 2 + 6 * scale;
        var width = Math.Clamp(widest, 72 * scale, Math.Max(72 * scale, avail));
        var columns = Math.Max(1, (int)((avail + style.ItemSpacing.X) / (width + style.ItemSpacing.X)));
        width = (avail - (columns - 1) * style.ItemSpacing.X) / columns;
        for (var i = 0; i < rigs.Count; i++)
        {
            var rig = rigs[i];
            if (i % columns != 0) ImGui.SameLine();
            var active = _service.Active?.Id == rig.Id;
            bool clicked;
            using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.45f }, active))
            using (ImRaii.PushColor(ImGuiCol.Border, PosegraphTheme.Accent, active))
            using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1.5f * scale, active))
                clicked = ImGui.Button(UiText.Ellipsize(Loc.T(rig.Name), width - style.FramePadding.X * 2) + "##rigb" + rig.Id + "_" + i, new Vector2(width, 0));
            if (clicked && !_busy) Apply(rig);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.T(rig.Name) + "\n" + (rig.Custom ? Loc.T("自己存的方案；右键删除") : Loc.T(rig.Description)));
            RigMenu(rig);
        }
    }

    /// <summary>
    /// 方案一行能用的宽度：按窗口宽度算、总留出竖滚动条的位置，和滚动条现在出没出现无关。
    /// 不能用「可用宽度 + 有没有滚动条」来凑：ImGui 决定出不出滚动条和 ScrollMaxY 在临界高度上不一致，
    /// 宽度会每帧在两个值之间跳（名字一帧省略一帧不省略，界面抽搐）。
    /// </summary>
    private static float RigRowWidth()
    {
        var style = ImGui.GetStyle();
        return ImGui.GetWindowWidth() - ImGui.GetCursorPosX() - style.WindowPadding.X - style.ScrollbarSize;
    }

    /// <summary>自己存的方案：右键菜单删除（卡片、按钮共用，紧跟在那一项后面调）。</summary>
    private void RigMenu(LightRig rig)
    {
        if (!rig.Custom) return;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("##rigMenu" + rig.Id);
        if (!ImGui.BeginPopup("##rigMenu" + rig.Id)) return;
        if (ImGui.BeginMenu(Loc.T("删除这个方案")))
        {
            if (ImGui.MenuItem(Loc.T("确定删除")))
            {
                _service.DeleteCustom(rig);
                _pi.SavePluginConfig(_config);
            }
            ImGui.EndMenu();
        }
        ImGui.EndPopup();
    }

    /// <summary>「我的」页签：自己存的方案，下面把现在的灯存成新方案。</summary>
    private void DrawMyRigs(IReadOnlyList<LightRig> rigs)
    {
        if (rigs.Count == 0) ImGui.TextDisabled(Loc.T("还没有自己存的方案：调好灯以后在下面起个名字存起来"));
        else DrawRigList(rigs);
        ImGui.SetNextItemWidth(Math.Min(200 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.6f));
        ImGui.InputTextWithHint("##saveName", Loc.T("方案名字"), ref _saveName, 40);
        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_saveName) || _service.Active is null))
            if (ImGui.Button(Loc.T("存成我的方案")))
            {
                _service.SaveCustom(_saveName.Trim());
                _pi.SavePluginConfig(_config);
                SetStatus(Loc.F("已存成「{0}」：换地图、换站位都能直接用；「整套恢复原样」之后回到存的这一份", _saveName.Trim()), Green);
                _saveName = "";
            }
        Tip(Loc.T("把现在的灯（逐盏改过的、整体亮度和冷暖都算）存成自己的方案"));
    }

    /// <summary>
    /// 展开时的卡片：排成几行（自动换行，不用横着滑）。
    /// 卡片最窄 84，按一行放得下的个数平分宽度（宽度见 RigRowWidth，不随滚动条出没变）。自己存的方案右键删除。
    /// </summary>
    private void DrawRigCards(IReadOnlyList<LightRig> rigs)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var radius = 23 * scale;
        var avail = RigRowWidth();
        var minW = 84 * scale;
        var columns = Math.Max(1, (int)((avail + style.ItemSpacing.X) / (minW + style.ItemSpacing.X)));
        var cardW = Math.Max(minW, (avail - (columns - 1) * style.ItemSpacing.X) / columns);
        var size = new Vector2(cardW, radius * 2 + ImGui.GetTextLineHeight() + 14 * scale);
        for (var i = 0; i < rigs.Count; i++)
        {
            if (i % columns != 0) ImGui.SameLine();
            DrawRigCard(rigs[i], i, size, radius);
        }
    }

    private bool _scrollToActive;   // 换了方案 / 页签 / 收起后，把收起的那一行滚到正在用的方案

    /// <summary>
    /// 收起时的卡片：排成一行，放不下时下面出现横向滚动条（拖滚动条、Shift+滚轮；窗口本身不用上下滚时直接滚轮也行）。
    /// 高度固定（总给滚动条留位置）：要是按放不放得下变高变矮，窗口竖滚动条出没会让宽度变、放不放得下跟着变，界面每帧抽一下。
    /// </summary>
    private void DrawRigStrip(IReadOnlyList<LightRig> rigs)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var cardW = 84 * scale;
        var radius = 23 * scale;
        var size = new Vector2(cardW, radius * 2 + ImGui.GetTextLineHeight() + 14 * scale);
        var contentW = rigs.Count * cardW + (rigs.Count - 1) * style.ItemSpacing.X;
        var overflow = contentW > ImGui.GetContentRegionAvail().X;
        var parentScrolls = ImGui.GetScrollMaxY() > 0;
        var height = size.Y + style.ScrollbarSize + 2 * scale;
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
        using (var strip = ImRaii.Child("##rigStrip", new Vector2(0, height), false, ImGuiWindowFlags.HorizontalScrollbar))
        {
            if (!strip) return;
            // 窗口不用上下滚时，滚轮直接左右滚卡片（要上下滚的窗口里滚轮留给窗口，Shift+滚轮左右滚）
            var wheel = ImGui.GetIO().MouseWheel;
            if (overflow && !parentScrolls && wheel != 0 && ImGui.IsWindowHovered())
                ImGui.SetScrollX(ImGui.GetScrollX() - wheel * (cardW + style.ItemSpacing.X));
            for (var i = 0; i < rigs.Count; i++)
            {
                if (i > 0) ImGui.SameLine();
                DrawRigCard(rigs[i], i, size, radius);
                if (_scrollToActive && _service.Active?.Id == rigs[i].Id) ImGui.SetScrollHereX(0.5f);
            }
        }
        _scrollToActive = false;
    }

    /// <summary>一张方案卡片：小图（灯照在球上，从镜头看）+ 名字；正在用的描边。点一下打上，自己存的方案右键删除。</summary>
    private void DrawRigCard(LightRig rig, int i, Vector2 size, float radius)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##rig" + rig.Id + "_" + i, size) && !_busy) Apply(rig);
        var hovered = ImGui.IsItemHovered();
        if (hovered)
            ImGui.SetTooltip(Loc.T(rig.Name) + "\n" + (rig.Custom ? Loc.T("自己存的方案；右键删除") : Loc.T(rig.Description)));
        RigMenu(rig);
        var active = _service.Active?.Id == rig.Id;
        var rounding = 6 * scale;
        dl.AddRectFilled(pos, pos + size, active ? ImGui.GetColorU32(PosegraphTheme.Accent with { W = 0.3f })
                                                 : ImGui.GetColorU32(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), rounding);
        if (active) dl.AddRect(pos, pos + size, ImGui.GetColorU32(PosegraphTheme.Accent), rounding, ImDrawFlags.None, 1.5f * scale);
        LightBall.DrawRig(dl, new Vector2(pos.X + size.X / 2, pos.Y + 5 * scale + radius), radius, rig);
        var name = UiText.Ellipsize(Loc.T(rig.Name), size.X - 6 * scale);
        var textW = ImGui.CalcTextSize(name).X;
        dl.AddText(new Vector2(pos.X + (size.X - textW) / 2, pos.Y + 8 * scale + radius * 2), ImGui.GetColorU32(ImGuiCol.Text), name);
    }

    /// <summary>第 g 套的名字：「第 N 套：角色名…」，单独调过的加标记。</summary>
    public string GroupLabel(int g)
    {
        var names = _actors().ToDictionary(a => a.Index, a => a.Name);
        var members = g < _service.GroupMembers.Count ? _service.GroupMembers[g] : [];
        var who = string.Join("、", members.Select(i => names.GetValueOrDefault(i, "?")));
        return Loc.F("第 {0} 套：{1}", g + 1, who) + (_service.IsOwn(g) ? Loc.T("（单独调过）") : "");
    }

    /// <summary>
    /// 多人打光时选调哪一套：所有套一起调，或者单独调某一套（其他套不变）；单独调过的可以恢复成和其他套一样。
    /// 3D 布光窗口顶上和「逐盏调整」上面都有。只有一套灯时不显示。
    /// </summary>
    public void DrawGroupPicker()
    {
        var count = _service.Groups.Count;
        if (count < 2) return;
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("调哪一套"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(260 * scale, Math.Max(120 * scale, ImGui.GetContentRegionAvail().X * 0.6f)));
        var current = _service.SelectedGroup is { } g ? GroupLabel(g) : Loc.T("所有套一起调");
        if (ImGui.BeginCombo("##lightGroup", current))
        {
            if (ImGui.Selectable(Loc.T("所有套一起调"), _service.SelectedGroup is null)) Select(null);
            for (var i = 0; i < count; i++)
                if (ImGui.Selectable(GroupLabel(i) + "##group" + i, _service.SelectedGroup == i)) Select(i);
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Loc.T("所有套一起调：改的灯所有人都跟着变（单独调过的那几套除外）。\n"
                                   + "选某一套：只改这一套，别的套不变。在 3D 布光里点别的那套的灯或圈也能选中它"));
        if (_service.SelectedGroup is { } selected && _service.IsOwn(selected))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(Loc.T("恢复成和其他套一样")))
            {
                _service.Checkpoint();
                _service.ResetGroup(selected);
                SetStatus(Loc.F("第 {0} 套已恢复成和其他套一样", selected + 1), Grey);
            }
        }

        void Select(int? group)
        {
            _service.SelectGroup(group);
            _service.Refresh();
        }
    }

    private static readonly (string Key, string Label, string Tip)[] PeopleModes =
    [
        ("single", "单人", "只照主窗口选的角色"),
        ("group", "一组", "勾选的人当成一组：一套灯拉远、光斑放宽罩住所有人，光线统一。人离得很远（十几米）时会偏暗、偏平"),
        ("each", "每人一套", "每个勾选的人身上各摆一套同样的灯（主光都在画面同一侧），人散得再开都照得到；人多时灯多，可能掉帧"),
        ("auto", "自动", "离得近（约 2.5 米内）的人合用一套灯，离得远的各自另起一套"),
    ];

    /// <summary>照谁：单人 / 一组 / 每人一套 / 自动；不是单人时列出 GPose 角色勾选（默认全选，主窗口选的角色总是照）。改了马上重摆。</summary>
    private void DrawPeople()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var changed = false;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.T("照谁"));
        foreach (var (key, label, tip) in PeopleModes)
        {
            ImGui.SameLine();
            if (ImGui.RadioButton(Loc.T(label) + "##people" + key, _config.LightPeople == key) && _config.LightPeople != key)
            {
                _config.LightPeople = key;
                _pi.SavePluginConfig(_config);
                changed = true;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T(tip));
        }
        if (_config.LightPeople != "single")
        {
            var primary = _actor();
            var first = true;
            foreach (var (index, name) in _actors())
            {
                var label = index == primary ? Loc.F("{0}（主）", name) : name;
                if (!first) UiText.SameLineIfFits(UiText.CheckboxWidth(label));
                first = false;
                var on = index == primary || !_service.Excluded.Contains(index);
                using (ImRaii.Disabled(index == primary))
                    if (ImGui.Checkbox(label + "##light" + index, ref on))
                    {
                        if (on) _service.Excluded.Remove(index);
                        else _service.Excluded.Add(index);
                        changed = true;
                    }
                if (index == primary && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(Loc.T("主窗口选的角色总是照（灯的方向按他定）"));
            }
        }
        if (changed && _service.Active is not null)
            Run(() => _service.ReplaceAsync(_actor()), Loc.T("已按新的「照谁」重新摆"));
    }

    private static readonly string[] FramingKeys = ["auto", "face", "half", "full"];

    /// <summary>打光范围：自动（看游戏镜头拍到多少）/ 脸 / 半身 / 全身。</summary>
    private void DrawFraming()
    {
        string Name(LightFraming f) => f switch
        {
            LightFraming.Half => Loc.T("半身"),
            LightFraming.Full => Loc.T("全身"),
            _ => Loc.T("脸"),
        };
        var current = Math.Max(0, Array.IndexOf(FramingKeys, _config.LightFraming));
        string[] labels = [Loc.F("自动（{0}）", Name(_service.Framing)), Loc.T("脸"), Loc.T("半身"), Loc.T("全身")];
        ImGui.SetNextItemWidth(110 * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo(Loc.T("打光范围"), ref current, labels, labels.Length))
        {
            _config.LightFraming = FramingKeys[current];
            _pi.SavePluginConfig(_config);
            _service.RefreshFraming();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Loc.T("灯围着哪一块摆、照多大一片：脸（头像、特写）、半身（腰以上）、全身。\n"
                                   + "自动：看游戏镜头拍到多少——拍到脚是全身，拍到腰是半身，否则照脸。\n"
                                   + "范围大时灯会离远一些、光斑放宽，整个人都照得到"));
    }

    /// <summary>存进图库的弹出框：把现在的灯存进主窗口当前的图，以后给角色套这张图的姿势时一并恢复。</summary>
    private void DrawLibraryRow()
    {
        var sha1 = _imageSha1();
        var saved = sha1 is not null && _library.HasLighting(sha1);
        using (ImRaii.Disabled(sha1 is null || _service.Active is null))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Save, saved ? Loc.T("更新这张图的灯光") : Loc.T("存进这张图")))
            {
                if (_service.Snapshot() is { } snapshot)
                {
                    _library.WriteLighting(sha1!, snapshot);
                    SetStatus(Loc.T("已把灯光存进主窗口当前的图：以后套这张图的姿势时一并恢复"), Green);
                }
                ImGui.CloseCurrentPopup();
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(sha1 is null ? Loc.T("主窗口先打开一张图库里的图")
                             : Loc.T("把现在的灯（逐盏改过的、整体亮度都算）存进主窗口当前的图。\n"
                                     + "灯的位置相对脸和镜头，换站位、换地图都能直接用"));
        ImGui.SameLine();
        using (ImRaii.Disabled(!saved))
            if (ImGuiComponents.IconButton("##deleteLight", FontAwesomeIcon.Trash)) ImGui.OpenPopup("##deleteLightConfirm");
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(Loc.T("删除这张图存的灯光（现在的灯不变）"));
        if (ImGui.BeginPopup("##deleteLightConfirm"))
        {
            ImGui.TextUnformatted(Loc.T("删掉后找不回来"));
            if (ImGui.MenuItem(Loc.T("确定删除")) && saved)
            {
                _library.DeleteLighting(sha1!);
                SetStatus(Loc.T("已删除这张图存的灯光"), Grey);
            }
            ImGui.EndPopup();
        }
        if (Check(Loc.T("套姿势时恢复"), _config.LightRestoreFromLibrary, v => _config.LightRestoreFromLibrary = v,
                  Loc.T("给角色套主窗口的图时，这张图存过灯光就一并打上")))
            _pi.SavePluginConfig(_config);
        if (saved) ImGui.TextColored(Green, Loc.T("这张图存了灯光"));
    }

    private bool _moreTweaks;

    /// <summary>整体调整：常用的亮度、冷暖一行；灯距、补光、恢复默认在「更多」里。右键滑杆单独恢复默认。</summary>
    private void DrawTweaks()
    {
        var t = _service.Tweaks;
        var d = RigTweaks.Default;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var moreLabel = _moreTweaks ? Loc.T("收起") : Loc.T("更多");
        var moreW = ImGui.CalcTextSize(moreLabel).X + ImGui.GetStyle().FramePadding.X * 2;
        var half = (ImGui.GetContentRegionAvail().X - moreW - spacing * 2) / 2;
        var brightness = t.Brightness;
        var warmth = t.Warmth;
        var distance = t.Distance;
        var fill = t.Fill;
        var changed = false;
        changed |= Slider("##brightness", ref brightness, 0.1f, 3f, Loc.T("整体亮度") + " %.2f",
                          Loc.T("所有灯一起变亮 / 变暗（右键恢复默认）"), d.Brightness, half);
        ImGui.SameLine();
        changed |= Slider("##warmth", ref warmth, -2500f, 2500f, Loc.T("冷暖") + (warmth >= 0 ? " +%.0f K" : " %.0f K"),
                          Loc.T("负值更暖、正值更冷（加在每盏灯的色温上；自选颜色的灯不受影响）。右键恢复默认"), d.Warmth, half);
        ImGui.SameLine();
        if (ImGui.Button(moreLabel + "##moreTweaks")) _moreTweaks = !_moreTweaks;
        Tip(Loc.T("灯距、补光，和整体调整全部恢复默认"));
        if (_moreTweaks)
        {
            changed |= Slider("##distance", ref distance, 0.5f, 2.5f, Loc.T("灯距") + " ×%.2f",
                              Loc.T("所有灯离脸的距离倍数：近了光更硬更集中。右键恢复默认"), d.Distance, half);
            ImGui.SameLine();
            changed |= Slider("##fillScale", ref fill, 0f, 1.5f, Loc.T("补光") + " ×%.2f",
                              Loc.T("补光（主光以外、在脸前面的灯）的亮度倍数：小了光比更大、更有立体感；场景本身已经很亮时调小。右键恢复默认"),
                              d.Fill, half);
            ImGui.SameLine();
            using (ImRaii.Disabled(t == d))
                if (ImGui.Button(Loc.T("恢复默认") + "##tweaksReset"))
                {
                    _service.Checkpoint();
                    _service.Tweaks = d;
                    _service.Refresh();
                }
            Tip(Loc.T("整体亮度、冷暖、灯距、补光全部回到默认（不动每盏灯自己的参数）"));
        }
        if (!changed) return;
        _service.Tweaks = t with { Brightness = brightness, Warmth = warmth, Distance = distance, Fill = fill };
        _service.Refresh();
    }

    /// <summary>
    /// 灯列表（一行一盏：开关、颜色、名字和种类、亮度、独显、更多）和下面选中的那盏灯的参数。
    /// 没选中时自动选第一盏。UiPreview 也按名字调这个方法。
    /// </summary>
    private void DrawLights()
    {
        if (_service.Active is null)
        {
            ImGui.TextDisabled(Loc.T("先在上面选一个方案，或者从空白开始加灯："));
            DrawAddLight();
            return;
        }
        DrawGroupPicker();
        DrawPeopleInfo();
        if (_service.SelectedLight is not { } current || current >= _service.Lights.Count)
            _service.SelectedLight = _service.Lights.Count > 0 ? 0 : null;
        var changed = false;
        using (ImRaii.PushStyle(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, 0.5f)))
            for (var i = 0; i < _service.Lights.Count; i++)
            {
                var action = DrawLightRow(i);
                if (action == LightAction.Removed) break;   // 下标变了，下一帧再画
                changed |= action == LightAction.Changed;
            }
        if (changed) _service.Refresh();
        DrawAddLight();
        ImGui.SameLine();
        using (ImRaii.Disabled(!_service.IsRigModified))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.UndoAlt, Loc.T("整套恢复原样")))
            {
                _service.Checkpoint();
                _service.ResetRig();
                SetStatus(Loc.T("已恢复成刚套方案时的样子"), Grey);
            }
        Tip(_service.IsManual
                ? Loc.T("这些灯是从空白开始加的，没有原样可回；先在「我的」页签存成我的方案，之后就能恢复成存的样子")
                : Loc.T("所有灯恢复成刚套方案时的样子：逐盏改的参数、加删的灯、单独调过的套、关掉的灯都去掉（整体亮度这些不动）"));
        DrawInspector();
        _openSelected = false;
    }

    /// <summary>多人时：照了几个人、几套灯；灯太多没打的组。</summary>
    private void DrawPeopleInfo()
    {
        if (_config.LightPeople == "single" || _service.PeopleCount == 0) return;
        var info = Loc.F("照 {0} 个人，{1} 套灯", _service.PeopleCount, _service.Groups.Count - _service.DroppedGroups);
        if (_service.DroppedGroups > 0)
            WrappedColored(Yellow, info + Loc.F("；灯太多，离镜头远的 {0} 组没打（可以改用「一组」或「自动」）", _service.DroppedGroups));
        else ImGui.TextDisabled(info);
    }

    private static string KindName(LightKind kind) => kind switch
    {
        LightKind.Spot => Loc.T("聚光"),
        LightKind.Flat => Loc.T("面光"),
        LightKind.Line => Loc.T("灯管"),
        _ => Loc.T("点光"),
    };

    /// <summary>灯列表的一行：开关、颜色块、名字（点了选中）、亮度（左右拖）、独显、更多（恢复原样、删掉）。</summary>
    private LightAction DrawLightRow(int i)
    {
        var l = _service.Lights[i];
        using var id = ImRaii.PushId(i);
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var frame = ImGui.GetFrameHeight();
        var action = LightAction.None;
        var muted = _service.Muted.Contains(i);
        if (ImGuiComponents.IconButton("##mute", muted ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye))
        {
            _service.Checkpoint();
            if (!_service.Muted.Remove(i)) _service.Muted.Add(i);
            action = LightAction.Changed;
        }
        Tip(muted ? Loc.T("打开这盏灯") : Loc.T("关掉这盏灯（方案里保留，存方案时照常保存）"));
        ImGui.SameLine();
        var color = LightBall.ColorOf(l with { Power = 1 });
        color /= MathF.Max(MathF.Max(color.X, MathF.Max(color.Y, color.Z)), 1e-4f);
        if (ImGui.ColorButton("##color", new Vector4(Gamma(color.X), Gamma(color.Y), Gamma(color.Z), 1),
                              ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, new Vector2(frame * 0.6f, frame)))
            _service.SelectedLight = i;
        ImGui.SameLine();
        var dragW = 58 * scale;
        var button = frame + 8 * scale;
        var nameW = MathF.Max(ImGui.GetContentRegionAvail().X - dragW - button * 2 - spacing * 3, 40 * scale);
        var selected = _service.SelectedLight == i;
        var name = LightRigs.DisplayName(l.Name) + "  ·  " + KindName(l.Kind) + (_service.IsModified(i) ? " *" : "");
        using (ImRaii.PushColor(ImGuiCol.Text, Grey, muted))
            if (ImGui.Selectable(UiText.Ellipsize(name, nameW - 8 * scale) + "##row", selected, ImGuiSelectableFlags.None, new Vector2(nameW, frame)))
                _service.SelectedLight = i;
        Tip(Loc.T("点一下在下面调这盏灯"));
        ImGui.SameLine();
        var power = l.Power;
        ImGui.SetNextItemWidth(dragW);
        if (ImGui.DragFloat("##power", ref power, 0.01f, 0f, 3f, "%.2f"))
        {
            _service.Lights[i] = l with { Power = Math.Clamp(power, 0f, 3f) };
            action = LightAction.Changed;
        }
        if (ImGui.IsItemActivated()) _service.Checkpoint();
        Tip(Loc.T("亮度：左右拖，双击或 Ctrl+点击输入数字"));
        ImGui.SameLine();
        var solo = _service.Solo == i;
        using (ImRaii.PushColor(ImGuiCol.Button, PosegraphTheme.Accent with { W = 0.7f }, solo))
            if (ImGuiComponents.IconButton("##solo", FontAwesomeIcon.Crosshairs))
            {
                _service.Solo = solo ? null : i;
                action = LightAction.Changed;
            }
        Tip(solo ? Loc.T("取消独显") : Loc.T("独显：只亮这一盏，看它单独的效果"));
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("##more", FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup("##lightMore");
        Tip(Loc.T("恢复原样、删掉这盏灯"));
        if (ImGui.BeginPopup("##lightMore"))
        {
            using (ImRaii.Disabled(!_service.IsModified(i)))
                if (ImGui.MenuItem(Loc.T("恢复原样")))
                {
                    _service.Checkpoint();
                    _service.ResetLight(i);
                    action = LightAction.Changed;
                }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(Loc.T("这盏灯恢复原样（方案里的样子，或刚加进来时的样子）"));
            ImGui.Separator();
            if (ImGui.MenuItem(Loc.T("删掉这盏灯")))
            {
                _service.Checkpoint();
                _service.RemoveLight(i);
                ImGui.EndPopup();
                return LightAction.Removed;
            }
            ImGui.EndPopup();
        }
        return action;
    }

    /// <summary>
    /// 选中的那盏灯：上面是常用的（种类、影子、方向球、距离、亮度、颜色），
    /// 其余分进「光的形状」「图案」「动态与高级」三个折叠区（折叠头右边写着现在的值）。
    /// </summary>
    private void DrawInspector()
    {
        if (_service.SelectedLight is not { } i || i >= _service.Lights.Count) return;
        var l = _service.Lights[i];
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.Spacing();
        ImGui.Separator();
        if (_openSelected) ImGui.SetScrollHereY(0.15f);
        using var id = ImRaii.PushId("inspector");
        var az = l.Azimuth;
        var el = l.Elevation;
        var dist = l.Distance;
        var kelvin = l.Kelvin;
        var rgb = l.Rgb;
        var power = l.Power;
        var angle = l.SpotAngle;
        var soft = l.Softness;
        var shadows = l.Shadows;
        var aimYaw = l.AimYaw;
        var aimPitch = l.AimPitch;
        var gobo = l.Gobo;
        var kind = Math.Max(Array.IndexOf(KindOrder, l.Kind), 0);
        var length = l.Length;
        var roll = l.Roll;
        var decay = (int)l.Decay;
        var skewX = l.SkewX;
        var skewY = l.SkewY;
        var sceneShadows = l.SceneShadows;
        var specular = l.Specular;
        var motion = l.GoboMotion;
        var effect = (int)l.Effect;
        var speed = l.EffectSpeed;
        var amount = l.EffectAmount;
        var c = false;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(LightRigs.DisplayName(l.Name));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(90 * scale);
        c |= Discrete(ImGui.Combo("##kind", ref kind, [Loc.T("点光"), Loc.T("聚光"), Loc.T("面光"), Loc.T("灯管")], KindOrder.Length));
        Tip(Loc.T("点光：向四周发光；聚光：锥形光斑；面光：一块方形的平行光；\n灯管：一根发光的长管（LED 灯条、霓虹灯管），光沿着管子铺开，眼睛里是一道长条反光"));
        UiText.SameLineIfFits(UiText.CheckboxWidth(Loc.T("影子")));
        c |= Discrete(ImGui.Checkbox(Loc.T("影子"), ref shadows));
        Tip(Loc.T("这盏灯照出影子（吃性能；多人分组打光时只有离镜头最近的两组开）"));

        var ball = Math.Clamp(ImGui.GetContentRegionAvail().X * 0.26f, 84 * scale, 130 * scale);
        ImGui.BeginGroup();
        c |= DrawDirectionBall(l, ref az, ref el, ball);
        ImGui.EndGroup();
        ImGui.SameLine();
        ImGui.BeginGroup();
        c |= Slider(Loc.T("距离"), ref dist, 0.2f, 8f, "%.2f m", Loc.T("灯离脸多远（按人族中原的身高）：近了光更集中、明暗过渡更快"));
        c |= Slider(Loc.T("亮度"), ref power, 0f, 3f, "%.2f");
        c |= DrawLightColor(l.Id ?? i.ToString(), ref kelvin, ref rgb);
        ImGui.EndGroup();

        var newKind = KindOrder[kind];
        string[] decayNames = [Loc.T("很远也亮（线性）"), Loc.T("真实的灯（平方）"), Loc.T("只照近处（立方）")];
        var shapeSummary = decayNames[Math.Clamp(decay, 0, 2)]
                           + (newKind is LightKind.Spot or LightKind.Flat ? $" · {angle:0}°" : "")
                           + (newKind == LightKind.Line ? $" · {length:0.0} m" : "");
        if (Fold(Loc.T("光的形状") + "###shape", shapeSummary))
        {
            ImGui.SetNextItemWidth(170 * scale);
            c |= Discrete(ImGui.Combo(Loc.T("照多远"), ref decay, decayNames, 3));
            Tip(Loc.T("离灯越远暗得多快。人身上的亮度不变，变的是前后的差别：\n线性：远处的背景、后排的人也照得到，像大窗户、天光；\n平方：真实的灯；\n立方：只照亮近处，背景很快沉下去，像烛火、台灯"));
            if (newKind is LightKind.Spot or LightKind.Flat)
            {
                c |= Slider(Loc.T("光斑角度"), ref angle, 5f, 120f, "%.0f°", Loc.T("光斑多大：小了是一束集中的光，大了照一大片"));
                c |= Slider(Loc.T("边缘柔和"), ref soft, 0f, 60f, "%.0f°", Loc.T("光斑边缘多虚：0 是一刀切的硬边"));
            }
            if (newKind == LightKind.Flat)
            {
                c |= Slider(Loc.T("旋转"), ref roll, -90f, 90f, "%.0f°", Loc.T("方形光斑绕着光轴转（遮罩片的图案跟着转）。右键归零"), 0f);
                c |= Slider(Loc.T("光斑倾斜（上下）"), ref skewX, -80f, 80f, "%.0f°", Loc.T("灯面不动、光斜着射出去：光斑往上 / 下拉成斜的一条（窗户斜照进来的光）。右键归零"), 0f);
                c |= Slider(Loc.T("光斑倾斜（左右）"), ref skewY, -80f, 80f, "%.0f°", Loc.T("同上，往左 / 右斜。右键归零"), 0f);
            }
            if (newKind == LightKind.Line)
            {
                c |= Slider(Loc.T("长度"), ref length, 0.1f, 4f, "%.2f m", Loc.T("灯管多长（按人族中原的身高，其他体型按比例）"));
                c |= Slider(Loc.T("旋转"), ref roll, -90f, 90f, "%.0f°", Loc.T("灯管绕着对准脸的方向转：0 = 横着，±90 = 竖着。右键归零"), 0f);
            }
        }
        if (LightKinds.HasGobo(newKind))
        {
            var goboSummary = gobo is null ? Loc.T("无") : Gobos.DisplayName(gobo)
                              + (motion is { Active: true } ? " · " + Loc.T("播放动图") : "");
            if (Fold(Loc.T("图案") + "###gobo", goboSummary))
            {
                c |= DrawGobo(i, l.GoboFx, ref gobo);
                if (gobo is not null) c |= DrawGoboMotion(i, gobo, ref motion);
            }
        }
        // 顺序同 LightEffect（按数字存）
        string[] effects = [Loc.T("无"), Loc.T("闪烁"), Loc.T("呼吸"), Loc.T("环绕"), Loc.T("变色"), Loc.T("交替频闪"), Loc.T("闪电")];
        if (Fold(Loc.T("动态与高级") + "###advanced", effect != 0 ? effects[Math.Clamp(effect, 0, effects.Length - 1)] : null))
        {
            ImGui.SetNextItemWidth(120 * scale);
            c |= Discrete(ImGui.Combo(Loc.T("动态"), ref effect, effects, effects.Length));
            Tip(Loc.T("闪烁：烛火、坏灯管那样不规则地跳；呼吸：亮暗缓慢起伏；环绕：绕着脸转圈；变色：色相循环（霓虹）；\n"
                      + "交替频闪：一亮一灭地快闪，同一套里的几盏轮流亮（警灯红蓝交替）；闪电：平时暗，隔几秒来一阵连闪几下（雷雨夜）"));
            if ((LightEffect)effect is LightEffect.Strobe or LightEffect.Lightning)
                WrappedColored(Yellow, Loc.T("注意：会快速闪光，可能引起光敏性癫痫。对闪光敏感的话请别用，截图、录像时也留意"));
            if (effect != 0)
            {
                c |= Slider(Loc.T("快慢"), ref speed, 0.1f, 5f, "×%.1f",
                            Loc.T("频闪：×1 时每秒闪 2 下，最慢 1 下、最快 4 下；闪电：×1 时每隔 3～15 秒来一阵"));
                c |= Slider(Loc.T("幅度"), ref amount, 0f, 1f, "%.2f",
                            Loc.T("闪烁、呼吸：暗下去多少；环绕：转多快；变色：颜色多鲜艳；频闪、闪电：灭的时候暗下去多少（1 = 全黑）"));
            }
            if (shadows)
            {
                c |= Discrete(ImGui.Checkbox(Loc.T("场景也挡光"), ref sceneShadows));
                Tip(Loc.T("不只角色，墙、柱子、树这些场景物体也投出影子（实验）"));
                ImGui.SameLine();
            }
            c |= Discrete(ImGui.Checkbox(Loc.T("高光"), ref specular));
            Tip(Loc.T("照出高光（皮肤、眼睛、金属上的亮点）。补光、环境光关掉更干净，只提亮度不多出反光点"));
            c |= Slider(Loc.T("方位"), ref az, -180f, 180f, "%.0f°", Loc.T("精确的方向（和方向球是同一个值）：0 = 从镜头这边照，正值偏向脸转过去的一侧，±90 = 正侧面，±180 = 正后方"));
            c |= Slider(Loc.T("仰角"), ref el, -60f, 85f, "%.0f°", Loc.T("正值从上往下照，负值从下往上"));
            if (LightKinds.Aimed(newKind))
            {
                c |= Slider(Loc.T("偏离脸（左右）"), ref aimYaw, -90f, 90f, "%.0f°", Loc.T("灯头偏离「对准脸」的角度（3D 视图里拖菱形点也是改这个）。右键归零"), 0f);
                c |= Slider(Loc.T("偏离脸（上下）"), ref aimPitch, -90f, 90f, "%.0f°", Loc.T("正值往上偏。右键归零"), 0f);
            }
        }
        if (!c) return;
        _service.Lights[i] = l with
        {
            Kind = KindOrder[kind], Azimuth = az, Elevation = el, Distance = dist, Kelvin = kelvin, Rgb = rgb,
            Power = power, SpotAngle = angle, Softness = soft, Shadows = shadows, AimYaw = aimYaw, AimPitch = aimPitch,
            Effect = (LightEffect)effect, EffectSpeed = speed, EffectAmount = amount, Gobo = gobo,
            Length = length, Roll = roll, Decay = (LightDecay)decay, SkewX = skewX, SkewY = skewY,
            SceneShadows = sceneShadows, Specular = specular, GoboMotion = GoboMotion.Normalize(motion),
        };
        _service.Refresh();
    }

    /// <summary>折叠区标题；右边灰字写着现在的值（收起时也看得到）。</summary>
    private static bool Fold(string label, string? summary)
    {
        var open = ImGui.CollapsingHeader(label, ImGuiTreeNodeFlags.AllowItemOverlap);
        if (string.IsNullOrEmpty(summary)) return open;
        var visible = label[..Math.Max(label.IndexOf("##", StringComparison.Ordinal), 0)];
        var room = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(visible).X - ImGui.GetFrameHeight() * 2;
        var text = UiText.Ellipsize(summary, MathF.Max(room, 20 * ImGuiHelpers.GlobalScale));
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(text).X - ImGui.GetStyle().FramePadding.X * 2);
        ImGui.TextDisabled(text);
        return open;
    }

    /// <summary>
    /// 方向球：从镜头看过去的一个球，被这盏灯照着；拖圆点改方位 / 仰角（画面右边就是画面右边）。
    /// 实心点 = 灯在人前面（镜头这一侧），空心 = 在人后面；下面的按钮换前后。
    /// </summary>
    private bool DrawDirectionBall(LightSpec l, ref float az, ref float el, float size)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var side = _service.Subject is { } subject ? LightRigs.SideOf(subject, _service.Camera) : 1f;
        var pos = ImGui.GetCursorScreenPos();
        var radius = size / 2 - 4 * scale;
        var center = pos + new Vector2(size / 2);
        ImGui.InvisibleButton("##ball", new Vector2(size));
        var changed = false;
        if (ImGui.IsItemActivated()) _service.Checkpoint();
        var dir = LightBall.Direction(az, el, side);
        var front = dir.Z >= 0;
        if (ImGui.IsItemActive())
        {
            var m = (ImGui.GetIO().MousePos - center) / radius;
            var (x, y) = (m.X, -m.Y);
            var r = MathF.Sqrt(x * x + y * y);
            if (r > 1) (x, y) = (x / r, y / r);
            var z = MathF.Sqrt(MathF.Max(0, 1 - x * x - y * y)) * (front ? 1 : -1);
            var newAz = MathF.Atan2(x, z) * 180f / MathF.PI * side;
            var newEl = Math.Clamp(MathF.Asin(Math.Clamp(y, -1f, 1f)) * 180f / MathF.PI, -60f, 85f);
            if (MathF.Abs(newAz - az) > 0.05f || MathF.Abs(newEl - el) > 0.05f)
            {
                (az, el) = (MathF.Round(newAz), MathF.Round(newEl));
                changed = true;
                dir = LightBall.Direction(az, el, side);
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Loc.T("拖圆点改灯从哪个方向照（从镜头看过去，右边就是画面右边）。\n实心 = 灯在人前面，空心 = 在人后面；点下面的按钮换前后"));
        var dl = ImGui.GetWindowDrawList();
        LightBall.DrawLights(dl, center, radius, [(dir, LightBall.ColorOf(l with { Power = MathF.Max(l.Power, 0.8f) }))]);
        var guide = ImGui.GetColorU32(ImGuiCol.Border);
        dl.AddLine(center - new Vector2(radius, 0), center + new Vector2(radius, 0), guide);
        dl.AddLine(center - new Vector2(0, radius), center + new Vector2(0, radius), guide);
        var p = center + new Vector2(dir.X, -dir.Y) * radius;
        var accent = ImGui.GetColorU32(PosegraphTheme.Accent);
        if (dir.Z >= 0)
        {
            dl.AddCircleFilled(p, 5.5f * scale, accent);
            dl.AddCircle(p, 5.5f * scale, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.9f)), 16, 1.5f * scale);
        }
        else dl.AddCircle(p, 5.5f * scale, accent, 16, 2.5f * scale);
        if (ImGui.Button((dir.Z >= 0 ? Loc.T("在人前面") : Loc.T("在人后面")) + "##ballSide", new Vector2(size, 0)))
        {
            _service.Checkpoint();
            var screen = az * side;
            screen = (screen >= 0 ? 180f : -180f) - screen;
            az = screen * side;
            changed = true;
        }
        Tip(Loc.T("把灯换到人的前面 / 后面（左右、高低不变）"));
        return changed;
    }

    /// <summary>
    /// 自定义图片里的 GIF：勾上就一帧帧投出去（投影仪）。第一次要在后台把每帧做好（几秒），做好之前灯上是静止的第一帧。
    /// </summary>
    private bool DrawGoboMotion(int light, string gobo, ref GoboMotion? motion)
    {
        if (!CustomGobos.IsCustom(gobo) || !GoboAnimator.IsGif(gobo))
        {
            if (motion is null) return false;
            motion = null;   // 换成了不是 GIF 的图：旧的动态（包括旧版的流动、摇曳）去掉
            return true;
        }
        var play = motion is { Active: true };
        var changed = Discrete(ImGui.Checkbox(Loc.T("播放动图"), ref play));
        Tip(Loc.T("把 GIF 一帧帧投出去（投影仪）。第一次要在后台做几秒，做好之前是静止的"));
        if (!play)
        {
            motion = null;
            return changed;
        }
        var m = motion is { Active: true } ? motion : new GoboMotion(GoboMotionKind.Play);
        var speed = m.Speed;
        changed |= Slider(Loc.T("动态快慢"), ref speed, 0.1f, 5f, "×%.1f", Loc.T("右键归零"), 1f);
        var (progress, error) = _service.MotionStatus(light);
        if (!_service.MotionAvailable) ImGui.TextDisabled(Loc.T("这里不放动画（只在游戏里放）"));
        else if (error is not null) WrappedColored(Yellow, error);
        else if (progress is { } p) ImGui.TextDisabled(Loc.F("正在做动画帧 {0}/{1}…", p.Done, p.Total));
        motion = m with { Speed = speed };
        return changed;
    }

    /// <summary>「种类」下拉框里灯的顺序。</summary>
    private static readonly LightKind[] KindOrder = [LightKind.Point, LightKind.Spot, LightKind.Flat, LightKind.Line];

    /// <summary>「自选颜色」下面那排常用色（线性 RGB，同 LightSpec.Rgb）。</summary>
    private static readonly (string Name, float[] Rgb)[] ColorSwatches =
    [
        ("洋红", [1f, 0.15f, 0.75f]),
        ("青色", [0.1f, 0.85f, 1f]),
        ("紫色", [0.45f, 0.12f, 1f]),
        ("火橙", [1f, 0.35f, 0.05f]),
        ("月蓝", [0.25f, 0.45f, 1f]),
        ("翠绿", [0.15f, 1f, 0.3f]),
        ("暖黄", [1f, 0.75f, 0.25f]),
    ];

    /// <summary>
    /// 一盏灯的颜色：「色温」（暖白到冷白的自然光，整体「冷暖」对它有效）或「自选颜色」（任意颜色，霓虹、魔法光）。
    /// 自选颜色用取色器：界面显示 sRGB，存进 LightSpec.Rgb 的是线性 RGB（和色温、照片颜色同一个约定），不归一化——选暗色灯就暗。
    /// 色温换成自选时从当前色温的颜色开始，不会突然变色。连续拖取色器按 key 合成一步撤销。
    /// </summary>
    private bool DrawLightColor(string key, ref float kelvin, ref float[]? rgb)
    {
        var changed = false;
        var mode = rgb is { Length: 3 } ? 1 : 0;
        var widest = MathF.Max(ImGui.CalcTextSize(Loc.T("色温")).X, ImGui.CalcTextSize(Loc.T("自选颜色")).X);
        ImGui.SetNextItemWidth(MathF.Max(120 * ImGuiHelpers.GlobalScale, widest + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2));
        if (Discrete(ImGui.Combo(Loc.T("颜色##lightColor"), ref mode, [Loc.T("色温"), Loc.T("自选颜色")], 2)))
        {
            if (mode == 1 && rgb is not { Length: 3 })
            {
                var k = LightRigs.KelvinToRgb(kelvin);
                rgb = [k.X, k.Y, k.Z];
            }
            else if (mode == 0) rgb = null;
            changed = true;
        }
        Tip(Loc.T("色温：暖白到冷白的自然光，整体「冷暖」对它有效\n自选颜色：任意颜色（霓虹、魔法光），点色块打开取色器；不受「冷暖」影响"));
        ImGui.SameLine();
        if (rgb is not { Length: 3 } c)
            return changed | Slider(Loc.T("色温"), ref kelvin, 1500f, 12000f, "%.0f K");

        var shown = new Vector3(Gamma(c[0]), Gamma(c[1]), Gamma(c[2]));
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.ColorEdit3("##lightRgb", ref shown, ImGuiColorEditFlags.PickerHueWheel | ImGuiColorEditFlags.InputRgb))
        {
            _service.Checkpoint("color" + key);
            rgb = [Linear(shown.X), Linear(shown.Y), Linear(shown.Z)];
            changed = true;
        }
        // 常用色：点一下换上
        var size = new Vector2(ImGui.GetFrameHeight());
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(Loc.T("常用色："));
        foreach (var (name, swatch) in ColorSwatches)
        {
            ImGui.SameLine();
            if (ImGui.ColorButton("##swatch" + name, new Vector4(Gamma(swatch[0]), Gamma(swatch[1]), Gamma(swatch[2]), 1),
                                  ImGuiColorEditFlags.NoTooltip, size))
            {
                _service.Checkpoint();
                rgb = [.. swatch];
                changed = true;
            }
            Tip(Loc.T(name));
        }
        return changed;
    }

    private static float Linear(float srgb) => MathF.Pow(Math.Clamp(srgb, 0f, 1f), 2.2f);

    private string _goboPath = "";   // 遮罩片菜单里手填的游戏贴图路径

    /// <summary>
    /// 遮罩片（实验）：聚光 / 面光透过一张游戏贴图投出图案（窗框、彩绘玻璃、光斑，见 Gobos）。
    /// 下拉菜单按分组列出，最下面能手填游戏里别的贴图路径。片子放哪、多大、怎么转在遮罩片窗口里调。
    /// 用不了时整个禁用；贴图加载失败时在下面提示。左边的按钮打开 / 关上遮罩片窗口（套到这盏灯）。
    /// </summary>
    private bool DrawGobo(int light, GoboFx? fx, ref string? gobo)
    {
        var changed = false;
        var available = _service.GoboAvailable;
        var custom = _service.Custom;
        var preview = gobo is null ? Loc.T("无") : Gobos.DisplayName(gobo) + (fx is null ? "" : Loc.T("（调整过）"));
        var label = Loc.T("遮罩片（实验）");
        var panel = GoboWindow;
        var expanded = panel?.ShowsLight(light) == true;   // 遮罩片窗口开着、调的是这盏：按钮亮着
        if (PanelButton("##gobos", FontAwesomeIcon.Images, expanded && !panel!.AdjustPage)) panel?.Toggle(light, adjust: false);
        Tip(Loc.T("看着缩略图挑图案（也能用自己的图片）"));
        if (gobo is not null)
        {
            ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
            if (PanelButton("##goboAdjust", FontAwesomeIcon.SlidersH, expanded && panel!.AdjustPage)) panel?.Toggle(light, adjust: true);
            Tip(Loc.T("调片子：在光路里的位置、大小、旋转，叠一张图、选混合模式"));
        }
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(label).X - ImGui.GetStyle().ItemInnerSpacing.X * 2);
        using (ImRaii.Disabled(!available))
        {
            if (ImGui.BeginCombo(label, preview, ImGuiComboFlags.HeightLarge))
            {
                if (ImGui.Selectable(Loc.T("无") + "##noGobo", gobo is null) && gobo is not null)
                {
                    _service.Checkpoint();
                    gobo = null;
                    changed = true;
                }
                if (custom?.List() is { Count: > 0 } files)
                {
                    ImGui.Spacing();
                    ImGui.TextDisabled(Loc.T("自定义图片"));
                    foreach (var file in files)
                    {
                        var id = CustomGobos.IdOf(file);
                        if (ImGui.Selectable(Path.GetFileNameWithoutExtension(file) + "##" + id, gobo == id) && gobo != id)
                        {
                            _service.Checkpoint();
                            gobo = id;
                            changed = true;
                        }
                    }
                }
                foreach (var group in Gobos.Groups)
                {
                    ImGui.Spacing();
                    ImGui.TextDisabled(Loc.T(group));
                    foreach (var preset in Gobos.All.Where(g => g.Group == group))
                        if (ImGui.Selectable(Loc.T(preset.Name) + "##" + preset.Path, gobo == preset.Path) && gobo != preset.Path)
                        {
                            _service.Checkpoint();
                            gobo = preset.Path;
                            changed = true;
                        }
                }
                ImGui.Spacing();
                ImGui.TextDisabled(Loc.T("其他游戏贴图"));
                ImGui.SetNextItemWidth(260 * ImGuiHelpers.GlobalScale);
                ImGui.InputTextWithHint("##goboPath", "bg/…/texture/…_i.tex", ref _goboPath, 260);
                ImGui.SameLine();
                var path = _goboPath.Trim().Replace('\\', '/');
                using (ImRaii.Disabled(!path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
                    if (ImGui.Button(Loc.T("用这张")))
                    {
                        _service.Checkpoint();
                        gobo = path;
                        changed = true;
                        ImGui.CloseCurrentPopup();
                    }
                ImGui.EndCombo();
            }
        }
        Tip(available
                ? Loc.T("在光路中间放一块带图案的片子，投出窗框、百叶、彩绘玻璃、树影光斑。只有聚光、面光有；\n左边两个按钮打开遮罩片窗口：看着缩略图挑图案、调片子放哪、多大、怎么转，不改灯本身。彩绘玻璃配白光最能看出颜色")
                : Loc.T("这里用不了遮罩片"));
        if (gobo is not null && _service.GoboError(gobo, fx) is { } error)
            WrappedColored(Yellow, error);
        return changed;
    }

    /// <summary>打开 / 关上遮罩片窗口的图标按钮：开着时按钮亮起来。</summary>
    private static bool PanelButton(string id, FontAwesomeIcon icon, bool on)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive), on);
        return ImGuiComponents.IconButton(id, icon);
    }

    /// <summary>点一下就改完的控件（下拉框、勾选框）：改了先记一步撤销。</summary>
    private bool Discrete(bool changed)
    {
        if (changed) _service.Checkpoint();
        return changed;
    }

    /// <summary>
    /// 「添加灯」按钮和它的菜单（主光、轮廓光、头发光……），灯加进正在调的那一套；还没打光时从空白开始。
    /// 3D 布光窗口灯按钮那一排也有一个。
    /// </summary>
    public void DrawAddLight()
    {
        using (ImRaii.Disabled(_busy))
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plus, Loc.T("添加灯")))
                ImGui.OpenPopup("##addLight");
        Tip(_service.Groups.Count > 1
                ? _service.SelectedGroup is { } g ? Loc.F("加一盏灯到第 {0} 套（只这一套有）", g + 1) : Loc.T("加一盏灯到所有套（单独调过的那几套除外）")
                : Loc.T("加一盏灯：主光、补光、轮廓光、头发光这些常用的灯，加好再逐盏调"));
        if (!ImGui.BeginPopup("##addLight")) return;
        foreach (var preset in LightRigs.Presets)
        {
            if (preset.Name == LightRigs.FirstFixture)
            {
                ImGui.Separator();
                ImGui.TextDisabled(Loc.T("灯具"));
            }
            if (ImGui.MenuItem(Loc.T(preset.Name)))
            {
                _service.Checkpoint();
                var name = Loc.T(preset.Name);
                Run(() => _service.AddLightAsync(preset, _actor()), Loc.F("已加上「{0}」，在下面改参数", name));
                _openSelected = true;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T(preset.Description));
        }
        ImGui.EndPopup();
    }

    private enum LightAction
    {
        None,
        Changed,
        Removed,
    }

    private static bool Check(string label, bool value, Action<bool> set, string? tip = null)
    {
        var v = value;
        var changed = ImGui.Checkbox(label, ref v);
        if (tip is not null) Tip(tip);
        if (changed) set(v);
        return changed;
    }

    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text);
    }

    /// <summary>照片里取到的颜色（主光、补光、背景），点过「照片同款」或「照片配色」后显示，看得出取到了什么颜色。</summary>
    private void DrawPhotoSwatches()
    {
        if (_photo is not { Found: true } photo || _photoImage != _imageSha1()) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(Loc.T("照片的颜色："));
        var size = new Vector2(ImGui.GetFrameHeight());
        void Swatch(string name, PhotoColor? color)
        {
            if (color is null) return;
            ImGui.SameLine();
            var rgb = color.Rgb is { Length: 3 } c ? new Vector3(c[0], c[1], c[2]) : LightRigs.KelvinToRgb(color.Kelvin);
            var shown = new Vector4(Gamma(rgb.X), Gamma(rgb.Y), Gamma(rgb.Z), 1);
            var selected = _service.SelectedLight is { } sel && sel < _service.Lights.Count ? sel : (int?)null;
            if (ImGui.ColorButton("##sw" + name, shown, ImGuiColorEditFlags.NoTooltip, size) && selected is { } target)
            {
                // 点照片的颜色：套到选中的灯上（彩色用 RGB，不是彩色的用色温，「冷暖」照样有效）
                _service.Checkpoint();
                var light = _service.Lights[target];
                _service.Lights[target] = color.Tinted && color.Rgb is { Length: 3 } tinted
                    ? light with { Rgb = [.. tinted] }
                    : light with { Kelvin = color.Kelvin, Rgb = null };
                _service.Refresh();
                SetStatus(Loc.F("已把照片的{0}颜色套到「{1}」", Loc.T(name), LightRigs.DisplayName(light.Name)), Green);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip((color.Tinted ? Loc.F("{0}：彩色", Loc.T(name)) : Loc.F("{0}：约 {1:0} K", Loc.T(name), color.Kelvin)) + "\n"
                                 + (selected is null ? Loc.T("在逐盏调整里选中一盏灯后，点色块把这个颜色套上去") : Loc.T("点一下把这个颜色套到选中的灯上")));
            ImGui.SameLine();
            ImGui.TextDisabled(Loc.T(name));
        }
        Swatch("主光", photo.Lights is { Length: > 0 } l ? l[0].Color : null);
        Swatch("补光", LightRigs.FillColor(photo));
        Swatch("照片背景", photo.Background);
    }

    private static float Gamma(float linear) => MathF.Pow(Math.Clamp(linear, 0f, 1f), 1 / 2.2f);

    private async Task<string?> ApplyPhotoColorsAsync()
    {
        var photo = await FetchPhotoAsync();
        if (photo is null) return Loc.T("主窗口先识别一张照片");
        if (!photo.Found) return Loc.F("照片里估不出光：{0}", photo.Reason);
        var (changed, added) = _service.ApplyPhotoColors(photo);
        if (changed == 0 && added == 0)
            return Loc.T("颜色没变：现在的灯已经是照片的颜色（「照片同款」本来就带照片配色）");
        _ok = added > 0 ? Loc.F("已按照片换了 {0} 盏灯的颜色，加了背景光", changed) : Loc.F("已按照片换了 {0} 盏灯的颜色", changed);
        return null;
    }

    /// <summary>从主窗口的照片估光，记下来画颜色色块。</summary>
    private async Task<PhotoLighting?> FetchPhotoAsync()
    {
        var image = _imageSha1();
        var photo = await _photoLighting();
        (_photo, _photoImage) = (photo, image);
        return photo;
    }

    private async Task<string?> ApplyPhotoAsync()
    {
        var photo = await FetchPhotoAsync();
        if (photo is null) return Loc.T("主窗口先识别一张照片");
        if (!photo.Found) return Loc.F("照片里估不出光：{0}", photo.Reason);
        return await _service.ApplyAsync(LightRigs.FromPhoto(photo), _actor());
    }

    private void Apply(LightRig rig)
    {
        _service.Checkpoint();
        Run(() => _service.ApplyAsync(rig, _actor()), Loc.F("已打上「{0}」", Loc.T(rig.Name)));
    }

    private void Run(Func<Task<string?>> action, string ok)
    {
        _busy = true;
        Task.Run(async () =>
        {
            try
            {
                _ok = null;
                var error = await action();
                SetStatus(error ?? _ok ?? ok, error is null ? Green : Yellow);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, Yellow);
            }
            finally { _busy = false; }
        });
    }

    private static void WrappedColored(Vector4 color, string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, color)) ImGui.TextWrapped(text);
    }

    private void SetStatus(string text, Vector4 color) => (_status, _statusColor) = (text, color);

    /// <summary>滑杆：开始拖的那一下记一步撤销；给了 reset 时右键恢复成它。</summary>
    private bool Slider(string label, ref float value, float min, float max, string format, string? tip = null, float? reset = null,
                        float? width = null)
    {
        ImGui.SetNextItemWidth(width ?? ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(label, true).X - ImGui.GetStyle().ItemInnerSpacing.X * 2);
        var changed = ImGui.SliderFloat(label, ref value, min, max, format);
        if (ImGui.IsItemActivated()) _service.Checkpoint();
        if (reset is { } r && ImGui.IsItemClicked(ImGuiMouseButton.Right) && value != r)
        {
            _service.Checkpoint();
            value = r;
            changed = true;
        }
        if (tip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
        return changed;
    }
}
