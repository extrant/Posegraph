using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;

namespace Posegraph.UI;

/// <summary>
/// 能嵌进主窗口当一页、也能弹出成独立窗口的功能（角色列表、构图、视频）。
/// 窗口 IsOpen = 弹出着；没弹出时主窗口在自己的页面里调 DrawBody 画同一份内容。
/// 不用 ImGui Docking（Dalamud 的 DockBuilder 是内部接口），自己管「嵌入 / 弹出」两种状态。
/// </summary>
public interface IEmbeddable
{
    /// <summary>弹出的独立窗口开着。</summary>
    bool IsOpen { get; set; }

    /// <summary>窗口和主窗口页面共用的内容。</summary>
    void DrawBody();

    void BringToFront();
}

public static class EmbeddedPage
{
    /// <summary>弹出的窗口标题栏上加一个「放回主窗口」按钮。</summary>
    public static void AddDockBackButton(Window window, Action? showInMain)
    {
        window.TitleBarButtons ??= [];
        window.TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.SignInAlt,
            IconOffset = new Vector2(1.5f, 1),
            Click = _ =>
            {
                window.IsOpen = false;
                showInMain?.Invoke();
            },
            ShowTooltip = () => ImGui.SetTooltip(Loc.T("放回主窗口")),
        });
    }
}
