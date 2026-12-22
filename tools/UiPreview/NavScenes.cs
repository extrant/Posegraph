using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Posegraph.UI;

namespace UiPreview;

/// <summary>
/// 0.9.0 主窗口左侧导航：各页截图（MAIN_W 改窗口宽度看窄窗口只剩图标的样子）；
/// main-popped：角色页弹出成独立窗口；main-status：状态点弹出层。
/// </summary>
internal static class NavScenes
{
    private static void Prepare(App app, MainWindow.Page page)
    {
        var width = float.TryParse(Environment.GetEnvironmentVariable("MAIN_W"), out var w) ? w : 560f;
        app.Main.IsOpen = true;
        app.Main.Position = new Vector2(40, 40);
        app.Main.Size = new Vector2(width, 660);
        app.Main.SizeCondition = ImGuiCond.Always;
        app.Main.ShowPage(page);
    }

    public static void Register(Dictionary<string, Action<App, string>> scenes)
    {
        foreach (var (name, page) in new[]
                 {
                     ("main-recognize", MainWindow.Page.Recognize), ("main-characters", MainWindow.Page.Characters),
                     ("main-composition", MainWindow.Page.Composition), ("main-video", MainWindow.Page.Video),
                     ("main-settings", MainWindow.Page.Settings),
                 })
            scenes[name] = (app, path) =>
            {
                Prepare(app, page);
                // 多画 3 秒，等第一次连上后端，状态点不显示「后端离线」
                for (var i = 0; i < 30; i++)
                {
                    Host.Current.Frame(() => Host.DrawWindow(app.Main));
                    System.Threading.Thread.Sleep(100);
                }
                app.Shot(path, () => Host.DrawWindow(app.Main), [app.Main.WindowName], frames: 6);
            };
        // 表情窗口（单独画：主窗口导航的外部窗口箭头离线会空引用）。EXPR_IMAGE 为空时是还没有图的样子；
        // 有图时要带 /expression 接口的后端（端口 EXPR_PORT）。EXPR_GPOSE=1 假装在 GPose 里（套用会因为没有 Brio 失败，看报错的样子）
        scenes["expression"] = (app, path) =>
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("EXPR_PORT"), out var port)) app.Config.BackendPort = port;
            App.FakeActors = Demo.Actors;
            app.Gposing = Environment.GetEnvironmentVariable("EXPR_GPOSE") == "1";
            var w = app.Expression;
            w.IsOpen = true;
            w.Position = new Vector2(40, 40);
            w.Size = new Vector2(float.TryParse(Environment.GetEnvironmentVariable("EXPR_W"), out var ew) ? ew : 460f,
                                 float.TryParse(Environment.GetEnvironmentVariable("EXPR_H"), out var eh) ? eh : 680f);
            w.SizeCondition = ImGuiCond.Always;
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var refreshActors = typeof(MainWindow).GetMethod("RefreshActors", flags)!;
            void Draw()
            {
                // 主窗口不画（同插件里主窗口折叠时）：自己查后端状态、刷新角色列表
                app.Main.PollBackendIfHidden();
                refreshActors.Invoke(app.Main, null);
                Host.DrawWindow(w);
            }
            for (var i = 0; i < 30; i++)
            {
                Host.Current.Frame(Draw);
                System.Threading.Thread.Sleep(100);
            }
            if (Environment.GetEnvironmentVariable("EXPR_IMAGE") is { Length: > 0 } image)
            {
                typeof(ExpressionWindow).GetMethod("OpenFile", flags)!.Invoke(w, [image]);
                for (var i = 0; i < 60; i++)
                {
                    Host.Current.Frame(Draw);
                    System.Threading.Thread.Sleep(100);
                }
            }
            app.Shot(path, Draw, [w.WindowName], frames: 6);
        };
        scenes["main-popped"] = (app, path) =>
        {
            Prepare(app, MainWindow.Page.Characters);
            app.Split.IsOpen = true;
            app.Config.SplitDock = true;
            void Draw()
            {
                Host.DrawWindow(app.Main);
                Host.DrawWindow(app.Split);
            }
            app.Shot(path, Draw, [app.Main.WindowName, app.Split.WindowName], frames: 6);
            app.Split.IsOpen = false;
        };
        // 回归：后端在跑，但主窗口还没查过后端状态（关着 / 刚打开）就从图库打开图片，不该报「后端离线」
        scenes["check-open-cold"] = (app, path) =>
        {
            Prepare(app, MainWindow.Page.Recognize);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            string Status() => (string)typeof(MainWindow).GetField("_statusText", flags)!.GetValue(app.Main)!;
            app.Main.OpenImage(Demo.Image("lean-wall"));
            Console.WriteLine($"[cold] 打开后立刻：{Status()}");
            var seen = new List<string>();
            for (var i = 0; i < 200; i++)
            {
                Host.Current.Frame(() => Host.DrawWindow(app.Main));
                System.Threading.Thread.Sleep(50);
                if (seen.Count == 0 || seen[^1] != Status()) seen.Add(Status());
            }
            Console.WriteLine("[cold] 状态变化：" + string.Join(" → ", seen));
            Console.WriteLine($"[cold] healthTask={(typeof(MainWindow).GetField("_healthTask", flags)!.GetValue(app.Main) as System.Threading.Tasks.Task)?.Status} "
                              + $"retry={typeof(MainWindow).GetField("_retryRecognize", flags)!.GetValue(app.Main) is not null} "
                              + $"error={typeof(MainWindow).GetField("_healthError", flags)!.GetValue(app.Main)} online={app.Main.BackendOnline}");
            app.Shot(path, () => Host.DrawWindow(app.Main), [app.Main.WindowName], frames: 3);
        };
        scenes["main-status"] = (app, path) =>
        {
            Prepare(app, MainWindow.Page.Recognize);
            void Draw() => Host.DrawWindow(app.Main);
            var host = Host.Current;
            for (var i = 0; i < 3; i++) host.Frame(Draw);
            // 点导航底部的状态点：主窗口左下角附近
            host.MousePos = app.Main.WindowPos + new Vector2(30, app.Main.WindowSize.Y - 24);
            host.Frame(Draw);
            host.MouseDown[0] = true;
            host.Frame(Draw);
            host.MouseDown[0] = false;
            host.Frame(Draw);
            host.MousePos = new Vector2(-1000, -1000);
            app.Shot(path, Draw, [app.Main.WindowName, "##statusPop"], frames: 3);
        };
    }
}
