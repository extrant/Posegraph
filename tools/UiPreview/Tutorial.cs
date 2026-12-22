using System.Numerics;
using Dalamud.Bindings.ImGui;
using Posegraph.UI;

namespace UiPreview;

/// <summary>
/// 教程截图场景（tut-*），配合 --demo 使用：示例图在临时图库里，主窗口真实识别（需要本机后端在线）。
/// 按顺序运行：tut-image 识别示例图，之后的 3D / 调整 / 提示页沿用同一个结果。
/// </summary>
public static class Tutorial
{
    private static readonly Vector2 MainSize = new(560, 660);

    private static void PrepareMain(App app, int tab)
    {
        App.FakeActors = Demo.Actors;
        app.Gposing = true;
        app.Main.IsOpen = true;
        app.Main.Position = new Vector2(40, 40);
        app.Main.Size = MainSize;
        app.Main.SizeCondition = ImGuiCond.Always;
        app.SelectTab(tab);
    }

    private static void DrawMain(App app) => Host.DrawWindow(app.Main);

    private static Action<App, string> MainTab(int tab) => (app, path) =>
    {
        PrepareMain(app, tab);
        app.Shot(path, () => DrawMain(app), [app.Main.WindowName], frames: 6);
    };

    public static void Register(Dictionary<string, Action<App, string>> scenes)
    {
        scenes["tut-empty"] = (app, path) =>
        {
            PrepareMain(app, 0);
            Demo.WaitBackend(app, () => DrawMain(app));
            app.Shot(path, () => DrawMain(app), [app.Main.WindowName], frames: 6);
        };
        scenes["tut-image"] = (app, path) =>
        {
            PrepareMain(app, 0);
            Demo.Open(app, Demo.Image("lean-wall"), () => DrawMain(app));
            app.SelectTab(0);
            // 识别时模型占着显存：多画 6 秒，等显存读数（5 秒一次）刷新，导航底部的状态点回到「就绪」
            for (var i = 0; i < 60; i++)
            {
                Host.Current.Frame(() => DrawMain(app));
                Thread.Sleep(100);
            }
            app.Shot(path, () => DrawMain(app), [app.Main.WindowName], frames: 6);
        };
        scenes["tut-3d"] = (app, path) =>
        {
            var view = App.Get<Posegraph.UI.Scene3D>(app.Main, "_stickView")!;   // 斜侧视角，看得出前后深度
            (view.Yaw, view.Pitch) = (-0.6f, 0.2f);
            MainTab(1)(app, path);
        };
        scenes["tut-tuning"] = MainTab(2);
        scenes["tut-hints"] = MainTab(3);
        scenes["tut-settings"] = MainTab(4);
        scenes["tut-library"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Library.IsOpen = true;
            app.Library.Position = new Vector2(40, 40);
            app.Library.Size = new Vector2(760, 520);
            app.Library.SizeCondition = ImGuiCond.Always;
            // 列目录和缩略图都在后台：多画一会儿
            for (var i = 0; i < 40; i++)
            {
                Host.Current.Frame(() => Host.DrawWindow(app.Library));
                Thread.Sleep(100);
            }
            app.Shot(path, () => Host.DrawWindow(app.Library), [app.Library.WindowName]);
        };
        scenes["tut-split"] = (app, path) =>
        {
            // 0.9.0 起角色列表嵌在主窗口的「角色」页
            PrepareMain(app, 0);
            app.Main.ShowPage(Posegraph.UI.MainWindow.Page.Characters);
            void Draw() => DrawMain(app);
            for (var i = 0; i < 3; i++) Host.Current.Frame(Draw);   // 进入 GPose 时绑定会清空，之后再绑
            Demo.Bind(app.Split, 201, Demo.Image("lean-wall"));
            Demo.Bind(app.Split, 202, Demo.Image("sit-wall"));
            var status = App.Get<System.Collections.Concurrent.ConcurrentDictionary<string, (string, Vector4)>>(app.Split, "_rowStatus");
            status[$"201:{Demo.Actors[0].Name}"] = (Posegraph.Loc.T("已应用"), PosegraphTheme.Green);
            for (var i = 0; i < 60; i++)
            {
                Host.Current.Frame(Draw);
                Thread.Sleep(100);   // 缩略图后台解码（同时最多两张）
            }
            app.Shot(path, Draw, [app.Main.WindowName]);
            app.Main.ShowPage(Posegraph.UI.MainWindow.Page.Recognize);
        };
        scenes["tut-aux"] = (app, path) =>
        {
            // 图库右键「辅助视角」子菜单的内容，画在一个像菜单的小窗口里
            var image = Demo.Image("lean-wall");
            const string name = "##auxDemo";
            void Draw()
            {
                PosegraphTheme.Push();
                ImGui.SetNextWindowPos(new Vector2(40, 40));
                ImGui.Begin(name, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove);
                app.Main.AuxMenu!.Draw(image, [], (_, _) => { });
                ImGui.End();
                PosegraphTheme.Pop();
            }
            app.Shot(path, Draw, [name]);
        };
        // 3D 页选中一个关节：旋转环和下面的微调滑杆（接在 tut-image 后面）
        scenes["tut-rings"] = (app, path) =>
        {
            PrepareMain(app, 1);
            var view = App.Get<Scene3D>(app.Main, "_stickView")!;
            (view.Yaw, view.Pitch) = (-0.6f, 0.2f);
            App.Set(app.Main, "_selected", "j_ude_a_l");
            app.Shot(path, () => DrawMain(app), [app.Main.WindowName], frames: 6);
            App.Set(app.Main, "_selected", null!);
        };
        // 构图页：假镜头、假角色，自动构图已经摆好的样子
        scenes["tut-composition"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Config.FrameShow = true;
            app.Config.FrameGuides = 1;
            CompositionCheck.Setup(app, "auto");
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(40, 40);
            app.Main.Size = MainSize;
            app.Main.SizeCondition = ImGuiCond.Always;
            app.Main.ShowPage(MainWindow.Page.Composition);
            Demo.WaitBackend(app, () => DrawMain(app));
            for (var i = 0; i < 10; i++) { Host.Current.Frame(() => DrawMain(app)); Thread.Sleep(50); }
            app.Shot(path, () => DrawMain(app), [app.Main.WindowName], frames: 4);
            CompositionCheck.Camera = null;
            app.Main.ShowPage(MainWindow.Page.Recognize);
        };
        // 合并模式：双人示例图自动初稿、识别好、分给两个角色（左边识别页，右边弹出的角色窗口）
        scenes["tut-merge"] = (app, path) =>
        {
            PrepareMain(app, 0);
            app.Main.Size = new Vector2(460, 480);
            app.Config.SplitMerge = true;
            app.Config.SplitDock = true;   // 贴在主窗口右边
            app.Split.IsOpen = true;
            app.Split.Position = new Vector2(510, 40);
            app.Split.Size = new Vector2(400, 480);
            app.Split.PositionCondition = app.Split.SizeCondition = ImGuiCond.Always;
            App.Set(app.Main, "_actors", Demo.Actors);   // 左上角的角色下拉框读的是这个字段
            void Draw() { DrawMain(app); Host.DrawWindow(app.Split); }
            void Until(Func<bool> done, string what)
            {
                var end = DateTime.UtcNow.AddSeconds(60);
                while (!done())
                {
                    if (DateTime.UtcNow > end) throw new TimeoutException(what);
                    Host.Current.Frame(Draw);
                    Thread.Sleep(50);
                }
            }
            Demo.Open(app, Demo.Image("kalaripayattu"), Draw);
            app.Main.AutoDraft();
            Until(() => !app.Main.Drafting && app.Main.Paint is not null, "自动初稿");
            app.Masks.IsOpen = false;
            Until(() => !app.Main.Recognizing && app.Main.People.Count >= 2, "识别");
            if (app.Main.People.Any(p => p.Human is null))
            {
                app.Main.RecognizePeople();
                Until(() => !app.Main.Recognizing && app.Main.People.All(p => p.Human is not null), "识别每个人");
            }
            for (var i = 0; i < Math.Min(app.Main.People.Count, Demo.Actors.Length); i++) app.Main.SetPersonActor(app.Main.People[i], Demo.Actors[i].Index);
            for (var i = 0; i < 60; i++) { Host.Current.Frame(Draw); Thread.Sleep(50); }
            app.Shot(path, Draw, [app.Main.WindowName, app.Split.WindowName], frames: 4);
            app.Split.IsOpen = false;
            app.Config.SplitMerge = false;
        };
        // 表情页：示例图里的侧脸，已经找到脸
        scenes["tut-expression"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            var w = app.Expression;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            w.IsOpen = true;
            w.Position = new Vector2(40, 40);
            w.Size = new Vector2(460, 700);
            w.SizeCondition = ImGuiCond.Always;
            var refresh = typeof(MainWindow).GetMethod("RefreshActors", flags)!;
            void Draw() { app.Main.PollBackendIfHidden(); refresh.Invoke(app.Main, null); Host.DrawWindow(w); }
            for (var i = 0; i < 30; i++) { Host.Current.Frame(Draw); Thread.Sleep(100); }
            App.Set(w, "_actor", Demo.Actors[0].Index);
            App.Set(w, "_actorPicked", true);
            typeof(ExpressionWindow).GetMethod("OpenFile", flags)!.Invoke(w, [Demo.Image("lean-wall")]);
            for (var i = 0; i < 60; i++) { Host.Current.Frame(Draw); Thread.Sleep(100); }
            app.Shot(path, Draw, [w.WindowName], frames: 6);
            w.IsOpen = false;
        };
        scenes["tut-changelog"] = (app, path) =>
        {
            app.Update.IsOpen = true;
            app.Shot(path, () => Host.DrawWindow(app.Update), [app.Update.WindowName]);
            app.Update.IsOpen = false;
        };
    }
}
