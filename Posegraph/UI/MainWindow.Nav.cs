using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Posegraph.Backend;

namespace Posegraph.UI;

/// <summary>
/// 主窗口左侧导航（0.9.0）：识别 / 角色 / 构图 / 视频 嵌在主窗口里切换（后三个能弹出成独立窗口），
/// 灯光、图库还是独立窗口（导航上带 ↗）；底部是交流与赞助、设置和状态点（点开看后端、显存，启停后端）。
/// 依据见「主窗口与副窗口优化方案.md」：图标配文字（认出比回想容易）、一个功能一个入口、设置和任务分开。
/// </summary>
public sealed partial class MainWindow
{
    public enum Page { Recognize, Characters, Composition, Video, Expression, Settings }

    private Page _page = Page.Recognize;

    /// <summary>当前页（UiPreview 和插件里跳页用）。</summary>
    public Page CurrentPage => _page;

    public IEmbeddable? CharactersPage { get; set; }
    public IEmbeddable? CompositionPage { get; set; }
    public IEmbeddable? VideoPage { get; set; }
    public IEmbeddable? ExpressionPage { get; set; }
    public Func<bool>? LightingOpen { get; set; }
    public Func<bool>? LibraryOpen { get; set; }

    /// <summary>
    /// 合并模式正在用：打开过角色页（合并），或者这张图涂过人 / 找到 2 个以上的人。
    /// 以前等于「角色列表窗口开着且在合并页」；嵌进主窗口后没有「开着」这回事，换图时清掉。
    /// </summary>
    private volatile bool _mergeActive;

    private bool MergeOpen => _config.SplitMerge && (MergeListOpen?.Invoke() == true || _mergeActive);

    /// <summary>打开主窗口并切到某一页；那一页弹出着就把它的窗口提到前面。</summary>
    public void ShowPage(Page page)
    {
        IsOpen = true;
        _page = page;
        if (Embedded(page) is { IsOpen: true } popped) popped.BringToFront();
    }

    private IEmbeddable? Embedded(Page page) => page switch
    {
        Page.Characters => CharactersPage,
        Page.Composition => CompositionPage,
        Page.Video => VideoPage,
        Page.Expression => ExpressionPage,
        _ => null,
    };

    private void DrawNavAndPage()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var compact = ImGui.GetContentRegionAvail().X < 470 * scale;
        var navWidth = compact ? ImGui.GetFrameHeight() + 14 * scale : NavWidth();
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(4, 4) * scale))
        using (var nav = ImRaii.Child("##nav", new Vector2(navWidth, 0), false, ImGuiWindowFlags.NoScrollbar))
            if (nav) DrawNav(compact);
        // 竖分隔线
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddLine(new Vector2(max.X + 3 * scale, min.Y), new Vector2(max.X + 3 * scale, max.Y),
                                          ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.SameLine(0, 8 * scale);
        using var body = ImRaii.Child("##page", Vector2.Zero);
        if (!body) return;
        switch (_page)
        {
            case Page.Recognize: DrawRecognizePage(); break;
            case Page.Settings: DrawSettingsPage(); break;
            case Page.Characters:
                if (CharactersPage is not null && _config.SplitMerge) _mergeActive = true;
                DrawEmbeddedPage(CharactersPage, Loc.T("角色列表"));
                break;
            case Page.Composition: DrawEmbeddedPage(CompositionPage, Loc.T("构图与截图")); break;
            case Page.Video: DrawEmbeddedPage(VideoPage, Loc.T("视频")); break;
            case Page.Expression: DrawEmbeddedPage(ExpressionPage, Loc.T("表情")); break;
        }
    }

    // ------------------------------------------------------------------ 导航

    // 导航文字自带英文：「识别」「角色」在别处已有不同含义的译文（Recognizing / Actor），不能共用 Loc 的键
    private static readonly (Page Page, FontAwesomeIcon Icon, string Zh, string En)[] NavPages =
    [
        (Page.Recognize, FontAwesomeIcon.Child, "识别", "Recognize"),
        (Page.Characters, FontAwesomeIcon.Users, "角色", "Characters"),
        (Page.Composition, FontAwesomeIcon.CropAlt, "构图", "Composition"),
        (Page.Video, FontAwesomeIcon.Film, "视频", "Video"),
        (Page.Expression, FontAwesomeIcon.Smile, "表情", "Expression"),
    ];

    private static string Nav(string zh, string en) => Loc.Lang == "en" ? en : zh;

    private float NavWidth()
    {
        var scale = ImGuiHelpers.GlobalScale;
        string[] labels = [.. NavPages.Select(p => Nav(p.Zh, p.En)), Nav("灯光", "Lighting"), Nav("图库", "Library"), Nav("赞助", "Support"), Nav("设置", "Settings")];
        var text = Math.Max(labels.Max(l => ImGui.CalcTextSize(l).X), ImGui.CalcTextSize(OverallStatus().Word).X - 14 * scale);
        return Math.Max(76 * scale, text + 52 * scale);
    }

    private void DrawNav(bool compact)
    {
        foreach (var (page, icon, zh, en) in NavPages)
        {
            var badge = page == Page.Characters && _page != Page.Characters && MergeOpen && Paint is null;
            var popped = Embedded(page)?.IsOpen == true;
            if (NavItem(page.ToString(), icon, Nav(zh, en), _page == page, compact, external: popped, badge: badge,
                        tip: page switch
                        {
                            Page.Recognize => Loc.T("识别照片、调姿势、套用到角色"),
                            Page.Characters => Loc.T("角色列表：多个角色各绑一张图（拆分），或者一张图里的多个人分给各个角色（合并）"),
                            Page.Composition => Loc.T("构图框、等效焦距、一键截图"),
                            Page.Expression => Loc.T("从另一张图只取表情，换掉角色现在的表情，身体姿势不动"),
                            _ => Loc.T("逐帧识别视频里的动作和镜头，在游戏里播放"),
                        }))
                ShowPage(page);
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        if (NavItem("lighting", FontAwesomeIcon.Lightbulb, Nav("灯光", "Lighting"), false, compact, external: true,
                    open: LightingOpen?.Invoke() == true, tip: Loc.T("灯光（独立窗口）：一键给当前角色打光，跟着脸和镜头摆")))
            ToggleLighting?.Invoke();
        if (NavItem("library", FontAwesomeIcon.Images, Nav("图库", "Library"), false, compact, external: true,
                    open: LibraryOpen?.Invoke() == true, tip: Loc.T("图库（独立窗口）：导入、分类、批量识别；双击图片打开到识别页")))
            ToggleLibrary?.Invoke();

        // 底部：赞助、设置、状态点
        var itemH = NavItemHeight() + ImGui.GetStyle().ItemSpacing.Y;
        var bottom = ImGui.GetContentRegionMax().Y - itemH * 3;
        if (ImGui.GetCursorPosY() < bottom) ImGui.SetCursorPosY(bottom);
        if (NavItem("support", FontAwesomeIcon.Heart, Nav("赞助", "Support"), false, compact, iconColor: Community.Heart,
                    tip: Loc.T("交流群与赞助（所有功能免费，赞助自愿）")))
            ShowSupport?.Invoke();
        if (NavItem(nameof(Page.Settings), FontAwesomeIcon.Cog, Nav("设置", "Settings"), _page == Page.Settings, compact,
                    tip: Loc.T("语言、识别设备、后端、操作习惯")))
            ShowPage(Page.Settings);
        var (color, word) = OverallStatus();
        if (NavItem("status", FontAwesomeIcon.Circle, word, false, compact, iconColor: color,
                    tip: Loc.T("状态：Brio、GPose、后端、显存。点开看详情，启动 / 停止后端")))
            ImGui.OpenPopup("##statusPop");
        DrawStatusPopup();
    }

    private static float NavItemHeight() => ImGui.GetFrameHeight() + 4 * ImGuiHelpers.GlobalScale;

    /// <summary>
    /// 导航项：图标 + 文字（窗口窄时只剩图标，文字进提示框）。external：点了打开独立窗口（带 ↗）；
    /// open：那个独立窗口开着（文字高亮）；badge：右上角黄点（比如找到多人、合并页还没涂）。
    /// </summary>
    private static bool NavItem(string id, FontAwesomeIcon icon, string label, bool selected, bool compact,
                                bool external = false, bool open = false, bool badge = false, Vector4? iconColor = null,
                                string? tip = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var h = NavItemHeight();
        var w = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.Selectable("##nav" + id, selected, ImGuiSelectableFlags.None, new Vector2(w, h));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var dl = ImGui.GetWindowDrawList();
        var textColor = selected || open ? PosegraphTheme.Accent : ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
        var glyph = icon.ToIconString();
        Vector2 glyphSize;
        float iconX;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            glyphSize = ImGui.CalcTextSize(glyph);
            var slot = 18 * scale;
            iconX = compact ? min.X + (w - glyphSize.X) / 2 : min.X + 6 * scale + (slot - glyphSize.X) / 2;
            dl.AddText(new Vector2(iconX, min.Y + (h - glyphSize.Y) / 2), ImGui.GetColorU32(iconColor ?? textColor), glyph);
            if (external && !compact)
            {
                var arrow = FontAwesomeIcon.ExternalLinkAlt.ToIconString();
                var size = ImGui.CalcTextSize(arrow) * 0.7f;
                dl.AddText(UiBuilder.IconFont, UiBuilder.IconFont.FontSize * 0.7f,
                           new Vector2(min.X + w - size.X - 5 * scale, min.Y + (h - size.Y) / 2),
                           ImGui.GetColorU32(PosegraphTheme.Grey), arrow);
            }
        }
        if (badge)
            dl.AddCircleFilled(new Vector2(iconX + glyphSize.X + 1 * scale, min.Y + 5 * scale), 3.5f * scale,
                               ImGui.GetColorU32(PosegraphTheme.Yellow));
        if (!compact)
        {
            var x = min.X + 30 * scale;
            var room = w - 30 * scale - (external ? 18 * scale : 4 * scale);
            dl.AddText(new Vector2(x, min.Y + (h - ImGui.GetTextLineHeight()) / 2), ImGui.GetColorU32(textColor),
                       UiText.Ellipsize(label, room));
        }
        if (hovered && (compact || tip is not null))
            ImGui.SetTooltip(compact && tip is not null ? label + "\n" + tip : tip ?? label);
        return clicked;
    }

    // ------------------------------------------------------------------ 状态

    /// <summary>导航底部状态点：颜色 + 一两个字，按要紧程度挑第一个问题。</summary>
    private (Vector4 Color, string Word) OverallStatus()
    {
        var brio = _pi.InstalledPlugins.FirstOrDefault(p => p.InternalName == "Brio");
        if (brio is null || !brio.IsLoaded) return (Red, Loc.T("缺 Brio"));
        if (_health is { } h)
        {
            if (h.Model.Error is not null) return (Red, Loc.T("模型出错"));
            if (h.Model.Loading) return (Yellow, Loc.T("加载中"));
        }
        else return _process.IsRunning ? (Yellow, Loc.T("启动中")) : (Grey, Loc.T("后端离线"));
        var vramOk = ModelReady || _probe.VramFreeMB is null || _probe.VramFreeMB >= _probe.NeedVramMB(_backendOutdated) || _config.BackendDevice == "cpu";
        if (!vramOk) return (Yellow, Loc.T("显存紧张"));
        if (_backendOutdated) return (Yellow, Loc.T("可更新"));
        if (!_clientState.IsGPosing) return (Grey, Loc.T("未进 GPose"));
        return (Green, Loc.T("就绪"));
    }

    /// <summary>状态详情：以前只放在图标提示框里的内容直接写出来，加上启停后端、加载 / 释放模型。</summary>
    private void DrawStatusPopup()
    {
        // 状态点在导航最下面：弹出层往上开，不跑出窗口
        if (ImGui.IsPopupOpen("##statusPop"))
            ImGui.SetNextWindowPos(ImGui.GetItemRectMin(), ImGuiCond.Appearing, new Vector2(0, 1));
        if (!ImGui.BeginPopup("##statusPop")) return;
        var width = 340 * ImGuiHelpers.GlobalScale;
        foreach (var (icon, color, text) in StatusRows())
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                ImGui.TextColored(color, icon.ToIconString());
            ImGui.SameLine(26 * ImGuiHelpers.GlobalScale);
            UiText.Wrapped(text, ImGui.GetStyle().Colors[(int)ImGuiCol.Text], width);
        }
        ImGui.Separator();
        if (BackendOnline || _process.IsRunning)
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.PowerOff, Loc.T("停止后端"))) StopBackend();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("释放显存与内存"));
        }
        else
        {
            var problem = BackendProcess.Validate(_config);
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plug, Loc.T("启动后端")))
            {
                if (problem is null) StartBackend();
                else
                {
                    SetError(problem);
                    _page = Page.Settings;
                    ImGui.CloseCurrentPopup();
                }
            }
            if (problem is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(problem);
        }
        ImGui.SameLine();
        if (ModelReady)
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Eject, Loc.T("释放模型")))
                _ = Run(async () => { await _client.UnloadModelAsync(); SetStatus(Loc.T("已释放模型")); });
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("释放模型显存（下次识别会重新加载）"));
        }
        else
        {
            using (ImRaii.Disabled(!BackendOnline || _health?.Model.Loading == true))
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Download, Loc.T("预加载模型")))
                    _ = Run(async () => { await _client.LoadModelAsync(); SetStatus(Loc.T("模型加载中…")); });
        }
        ImGui.EndPopup();
    }

    /// <summary>状态详情的每一行：图标、颜色、文字。</summary>
    private List<(FontAwesomeIcon Icon, Vector4 Color, string Text)> StatusRows()
    {
        List<(FontAwesomeIcon, Vector4, string)> rows = [];
        var brio = _pi.InstalledPlugins.FirstOrDefault(p => p.InternalName == "Brio");
        var brioIpc = brio is { IsLoaded: true } && _brio.IsAvailable();
        if (brio is null) rows.Add((FontAwesomeIcon.TimesCircle, Red, Loc.T("Brio：未安装")));
        else if (!brio.IsLoaded) rows.Add((FontAwesomeIcon.PauseCircle, Yellow, Loc.F("Brio {0}：已安装但未启用", brio.Version)));
        else rows.Add((FontAwesomeIcon.CheckCircle, brioIpc ? Green : Yellow,
                       brioIpc ? Loc.F("Brio {0}：可用", brio.Version) : Loc.F("Brio {0}：已启用，IPC 暂不可用", brio.Version)));

        rows.Add((FontAwesomeIcon.Camera, _clientState.IsGPosing ? Green : Grey,
                  _clientState.IsGPosing ? Loc.T("GPose：已进入") : Loc.T("GPose：未进入（只能预览和导出，不能应用到角色）")));
        if (_clientState.IsGPosing && _actorIvcs is { } ivcs)
            rows.Add((FontAwesomeIcon.HandPaper, ivcs ? Green : Yellow,
                      ivcs ? Loc.T("IVCS：已加载") : Loc.T("IVCS：未检测到（手指第三节的弯曲已合并到第二节；装上 IVCS 手指会更准）")));

        var (icon, color, tip) = BackendState();
        rows.Add((icon, color, tip));

        var needVram = _probe.NeedVramMB(_backendOutdated);
        var vramOk = ModelReady || _probe.VramFreeMB >= needVram || _config.BackendDevice == "cpu";
        var vramText = _probe.VramFreeMB is { } free
            ? Loc.F("{0}\n显存可用 {1:0.0} / {2:0.0} GB", _probe.GpuName, free / 1024f, _probe.VramTotalMB / 1024f)
            : _probe.GpuError ?? Loc.T("读取中…");
        vramText += ModelReady ? Loc.F("\n模型已加载（{0}）", DeviceLabel(_health?.Model.Device))
                                 + (_health?.Model.ResidentBlocks is not null ? Loc.T("\n显存不够放下整个模型，正在分块使用显卡：结果几乎一样，稍慢一点") : "")
            : _config.BackendDevice == "cpu" ? Loc.T("\n识别设备：CPU（不占显存）")
            : Loc.F("\nGPU 识别约需 {0:0.0} GB", needVram / 1024f) + (vramOk ? ""
                : _config.BackendDevice == "auto" ? Loc.T("，当前不足：将自动改用 CPU（每张约 3～10 秒）")
                : Loc.T("，当前不足：显存溢出到共享内存后识别会极慢，游戏也可能崩溃。建议在设置里改为“自动”或“CPU”"));
        rows.Add((FontAwesomeIcon.Microchip, _probe.VramFreeMB is null ? Grey : vramOk ? Green : Yellow, vramText));
        var ramOk = ModelReady || _probe.RamAvailMB >= SystemProbe.RequiredRamMB;
        rows.Add((FontAwesomeIcon.Memory, _probe.RamTotalMB == 0 ? Grey : ramOk ? Green : Yellow,
                  Loc.F("内存可用 {0:0.0} / {1:0.0} GB", _probe.RamAvailMB / 1024f, _probe.RamTotalMB / 1024f) +
                  (ramOk ? "" : Loc.F("\n加载模型约需 {0:0.0} GB，当前不足", SystemProbe.RequiredRamMB / 1024f))));
        return rows;
    }

    // ------------------------------------------------------------------ 页面

    private void DrawRecognizePage()
    {
        DrawToolbar();
        DrawBrioEditsBanner();

        // 底栏：按钮一行 + 状态文字（按宽度换行，最多占四行）
        var statusH = ImGui.CalcTextSize(_statusText, false, ImGui.GetContentRegionAvail().X).Y;
        var footer = ImGui.GetFrameHeightWithSpacing() + Math.Min(statusH, ImGui.GetTextLineHeight() * 4) + ImGui.GetStyle().ItemSpacing.Y;
        if (ImGui.BeginTabBar("##tabs"))
        {
            Tab(0, Loc.T("图像"), DrawImageTab, footer);
            Tab(1, "3D", DrawStickTab, footer);
            Tab(2, Loc.T("调整"), DrawTuningTab, footer);
            var warnings = _result?.Warnings.Count(w => w.Level != "note") ?? 0;
            Tab(3, warnings > 0 ? Loc.F("提示 ({0})###warn", warnings) : Loc.T("提示###warn"), DrawWarningsTab, footer);
            _selectTab = null;
            ImGui.EndTabBar();
        }
        DrawFooter();
    }

    private void DrawSettingsPage()
    {
        var statusH = ImGui.CalcTextSize(_statusText, false, ImGui.GetContentRegionAvail().X).Y;
        var footer = Math.Min(statusH, ImGui.GetTextLineHeight() * 4) + ImGui.GetStyle().ItemSpacing.Y * 2;
        using (var child = ImRaii.Child("##settings", new Vector2(0, -footer)))
            if (child) DrawSettingsTab();
        using (ImRaii.PushColor(ImGuiCol.Text, _statusColor))
            ImGui.TextWrapped(_statusText);
    }

    /// <summary>嵌在主窗口里的功能页：标题行右边是「弹出」；弹出着就只显示「放回主窗口」。</summary>
    private void DrawEmbeddedPage(IEmbeddable? page, string title)
    {
        if (page is null) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(title);
        var popped = page.IsOpen;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - UiText.IconButtonWidth(popped ? Loc.T("放回主窗口") : Loc.T("弹出")));
        if (popped)
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.SignInAlt, Loc.T("放回主窗口"))) page.IsOpen = false;
        }
        else if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ExternalLinkAlt, Loc.T("弹出")))
        {
            page.IsOpen = true;
            page.BringToFront();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(popped ? Loc.T("收回到主窗口里") : Loc.T("单独开一个窗口，可以和识别页并排看"));
        ImGui.Separator();
        if (popped)
        {
            ImGui.Spacing();
            UiText.Wrapped(Loc.T("这一页现在是独立窗口。点上面的「放回主窗口」，或者窗口标题栏上的同一个按钮收回来。"), Grey, ImGui.GetContentRegionAvail().X);
            if (ImGui.Button(Loc.T("把窗口提到前面"))) page.BringToFront();
            return;
        }
        using var child = ImRaii.Child("##embedded", Vector2.Zero);
        if (child) page.DrawBody();
    }
}
