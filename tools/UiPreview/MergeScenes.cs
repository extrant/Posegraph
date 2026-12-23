using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace UiPreview;

/// <summary>
/// 合并模式（涂人）的离线检查（不包含在 all 里，需要后端）：主窗口打开一张多人图 → 涂人 → 识别 → 重新打开这张图，
/// 看多人结果是否从识别缓存恢复。环境变量：
/// MERGE_IMAGE 多人图；MERGE_PORT 后端端口（默认 42430）；MERGE_DETECTOR 自动初稿的检测模型（auto / photo / anime）；
/// PAINT_FROM：draft（自动初稿，默认）或一个标签图文件（标签图尺寸、每像素一个字节 0 / k + 1，模拟用户粗涂的「看得见」，人数取最大标签）；
/// PAINT_STROKES：再涂几笔「层,擦除 0/1,被挡住 0/1,x1,y1,x2,y2,半径;…」（标签图像素）。
/// 输出 &lt;名字&gt;-paint.png（涂好）、-after.png（识别后）、-reopen.png（重新打开后）。
/// </summary>
public static class MergeScenes
{
    public static void Register(Dictionary<string, Action<App, string>> scenes)
    {
        RegisterUiCheck(scenes);
        scenes["bench-people"] = (app, _) => MergePeopleCheck.Run(app);   // bench- 开头的不包含在 all 里
        scenes["bench-paint"] = (app, path) =>
        {
            var image = Environment.GetEnvironmentVariable("MERGE_IMAGE") ?? throw new InvalidOperationException("没有设置 MERGE_IMAGE");
            app.Config.BackendPort = int.Parse(Environment.GetEnvironmentVariable("MERGE_PORT") ?? "42430");
            app.Config.MergeDetector = Environment.GetEnvironmentVariable("MERGE_DETECTOR") ?? "auto";
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(40, 40);
            app.Main.Size = new Vector2(520, 720);
            app.Main.SizeCondition = ImGuiCond.Always;
            app.Config.SplitMerge = true;
            app.Config.SplitDock = true;
            app.Split.IsOpen = true;
            app.Masks.Position = new Vector2(40, 40);   // 画布 1600×1000；截涂人窗口时它盖在主窗口上面
            app.Masks.Size = new Vector2(1000, 900);
            app.Masks.PositionCondition = ImGuiCond.Always;
            app.Masks.SizeCondition = ImGuiCond.Always;
            app.SelectTab(0);
            void Draw()
            {
                Host.DrawWindow(app.Main);
                Host.DrawWindow(app.Split);
                Host.DrawWindow(app.Masks);
            }
            string[] main = [app.Main.WindowName, app.Split.WindowName];

            Demo.Open(app, image, Draw);
            var from = Environment.GetEnvironmentVariable("PAINT_FROM") ?? "draft";
            if (from == "draft")
            {
                app.Main.AutoDraft();
                Until(Draw, () => !app.Main.Drafting && app.Main.Paint is not null, 180, "自动初稿");
            }
            else
            {
                app.Main.StartPainting();
                Until(Draw, () => app.Main.Paint is not null, 60, "打开涂人窗口");
                var doc = app.Main.Paint!;
                var labels = File.ReadAllBytes(from);
                if (labels.Length != doc.Visible.Length) throw new InvalidOperationException($"标签图大小不对：{labels.Length} ≠ {doc.Visible.Length}");
                while (doc.Count < labels.Max()) app.Main.AddPerson();
                doc.BeginStep();
                labels.CopyTo(doc.Visible, 0);
                doc.Stroke(Vector2.Zero, Vector2.Zero, 0.1f, 0, false);   // 让版本号变一下（重建叠加层）
            }
            var paint = app.Main.Paint!;
            foreach (var s in (Environment.GetEnvironmentVariable("PAINT_STROKES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var v = s.Split(',').Select(float.Parse).ToArray();
                paint.BeginStep();
                paint.Stroke(new Vector2(v[3], v[4]), new Vector2(v[5], v[6]), v[7], (int)v[0], v[1] > 0, v[2] > 0);
            }
            var actors = new Queue<int>(Demo.Actors.Select(a => a.Index));
            foreach (var p in app.Main.People)
                if (actors.Count > 0) app.Main.SetPersonActor(p, actors.Dequeue());
            app.Masks.IsOpen = true;
            for (var i = 0; i < 8; i++) Host.Current.Frame(Draw);   // 等纹理建好
            app.Shot(path.Replace(".png", "-paint.png"), Draw, [app.Masks.WindowName], frames: 4);
            Console.WriteLine("涂好：" + string.Join("  ", Enumerable.Range(0, paint.Count).Select(k =>
                $"{k + 1}:[{string.Join(",", paint.Box(k, app.Main.SessionImageSize!)?.Select(x => x.ToString("0")) ?? [])}]")));

            app.Main.RecognizePeople();
            Until(Draw, () => !app.Main.Recognizing && app.Main.MergeSessionActive && !app.Main.PeopleChanged, 180, "识别");
            WaitRetarget(app, Draw);
            app.Masks.IsOpen = false;   // 截主窗口和角色列表
            app.Shot(path.Replace(".png", "-after.png"), Draw, main, frames: 4);
            Console.WriteLine("识别后：" + App.Get<string>(app.Main, "_statusText"));

            // 重新打开这张图：涂抹从图库读回来，多人结果从识别缓存恢复（不跑模型）
            Demo.Open(app, image, Draw);
            Until(Draw, () => app.Main.MergeSessionActive && !app.Main.Recognizing, 60, "从缓存恢复");
            WaitRetarget(app, Draw);
            app.Shot(path.Replace(".png", "-reopen.png"), Draw, main, frames: 4);
            Console.WriteLine("重新打开后：" + App.Get<string>(app.Main, "_statusText") + "  "
                              + string.Join("  ", app.Main.People.Select((p, i) => $"{i + 1}:human={p.Human?.ToString() ?? "-"}")));
        };
    }

    /// <summary>
    /// 合并模式的界面检查（需要后端，图片要涂过人并识别过）：打开 MERGE_IMAGE 从识别缓存恢复多人，
    /// 截 3D 页（洋葱皮、平移后）、调整页（整体旋转 / 位移）、面部表情和涂人窗口（主题）。
    /// 输出 &lt;名字&gt;-3d.png、-tuning.png、-face.png、-paint.png。
    /// </summary>
    public static void RegisterUiCheck(Dictionary<string, Action<App, string>> scenes)
    {
        // 灯光窗口：套上「环形光」（不进游戏：灯不会真的生成，只看界面），展开逐盏调整
        scenes["lighting"] = (app, path) =>
        {
            app.Gposing = true;
            // LIGHTING_RIG：套哪一套（默认第一套）；LIGHTING_LIGHT：展开第几盏
            var rigId = Environment.GetEnvironmentVariable("LIGHTING_RIG");
            var rig = Posegraph.Lighting.LightRigs.Builtin.FirstOrDefault(r => r.Id == rigId) ?? Posegraph.Lighting.LightRigs.Builtin[0];
            var lights = rig.Lights.ToList();
            if (Environment.GetEnvironmentVariable("LIGHTING_EXTRA") == "1")
            {
                // 新灯具：窗光（面光、斜切、线性衰减、窗框遮罩片）
                var window = Posegraph.Lighting.LightRigs.Presets.First(p => p.Name == "窗光").Spec;
                lights.Insert(0, window with { Gobo = "bgcommon/hou/indoor/general/1152/texture/fun_b0_m1152_0b_i.tex",
                                               GoboMotion = new Posegraph.Lighting.GoboMotion(Posegraph.Lighting.GoboMotionKind.Play, 0.6f) });
            }
            typeof(Posegraph.Lighting.LightingService).GetProperty("Active")!.SetValue(app.Lighting, rig);
            typeof(Posegraph.Lighting.LightingService).GetProperty("Lights")!.SetValue(app.Lighting, lights);
            // 假的人和镜头：脸在 (0, 1.55, 0) 朝 +z，镜头在前方偏右
            var svc = typeof(Posegraph.Lighting.LightingService);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var face = new Vector3(0, 1.55f, 0);
            svc.GetField("_people", flags)!.SetValue(app.Lighting, new List<Posegraph.Lighting.Subject> { new(face, Vector3.UnitZ, Vector3.UnitY, 1f) });
            List<(Vector3, Vector3)> body =
            [
                (new(0, 0.95f, 0), new(0, 1.25f, 0)), (new(0, 1.25f, 0), new(0, 1.45f, 0)), (new(0, 1.45f, 0), new(0, 1.6f, 0)),
                (new(0, 1.4f, 0), new(0.2f, 1.38f, 0)), (new(0.2f, 1.38f, 0), new(0.25f, 1.1f, 0.05f)), (new(0.25f, 1.1f, 0.05f), new(0.2f, 0.9f, 0.2f)),
                (new(0, 1.4f, 0), new(-0.2f, 1.38f, 0)), (new(-0.2f, 1.38f, 0), new(-0.25f, 1.1f, 0)), (new(-0.25f, 1.1f, 0), new(-0.27f, 0.85f, 0.02f)),
                (new(0, 0.95f, 0), new(0.1f, 0.9f, 0)), (new(0.1f, 0.9f, 0), new(0.12f, 0.48f, 0.02f)), (new(0.12f, 0.48f, 0.02f), new(0.12f, 0.05f, 0)),
                (new(0, 0.95f, 0), new(-0.1f, 0.9f, 0)), (new(-0.1f, 0.9f, 0), new(-0.12f, 0.48f, 0.02f)), (new(-0.12f, 0.48f, 0.02f), new(-0.12f, 0.05f, 0)),
            ];
            svc.GetField("_body", flags)!.SetValue(app.Lighting, body);
            var cam = new Vector3(0.6f, 1.6f, 2.4f);
            svc.GetProperty("CameraPose")!.SetValue(app.Lighting, (Posegraph.CameraPose?)new Posegraph.CameraPose(cam, Vector3.Normalize(face - cam), Vector3.UnitY, 0.8f, 16 / 9f));
            app.Lighting.SelectedLight = int.TryParse(Environment.GetEnvironmentVariable("LIGHTING_LIGHT"), out var open) ? open : 0;
            typeof(Posegraph.UI.LightingWindow).GetField("_openSelected", flags)?.SetValue(app.LightingWindow, true);
            app.LightingWindow.IsOpen = true;
            app.LightingWindow.Position = new Vector2(40, 40);
            app.LightingWindow.Size = new Vector2(float.Parse(Environment.GetEnvironmentVariable("LIGHTING_W") ?? "540"), float.Parse(Environment.GetEnvironmentVariable("LIGHTING_H") ?? "1000"));
            app.Config.LightRigButtons = Environment.GetEnvironmentVariable("LIGHTING_RIG_BUTTONS") == "1";   // 方案显示成按钮
            app.Config.LightRigCardsCollapsed = Environment.GetEnvironmentVariable("LIGHTING_RIG_COLLAPSED") == "1";   // 卡片收起成一行
            app.LightingWindow.SizeCondition = ImGuiCond.Always;
            // LIGHTING_ALPHA：整个界面的透明度（游戏里窗口半透明时看小图有没有接缝）
            if (Environment.GetEnvironmentVariable("LIGHTING_ALPHA") is { Length: > 0 } alpha)
                ImGui.GetStyle().Alpha = float.Parse(alpha, System.Globalization.CultureInfo.InvariantCulture);
            void Draw()
            {
                Host.DrawWindow(app.LightingWindow);
                Host.DrawWindow(app.Gobos);   // 遮罩片窗口（LIGHTING_GOBO 打开时才画）
            }
            // LIGHTING_SCAN=1：窗口高度从 250 扫到 1000，每个高度连画几帧，顶点数前后不一样就是界面在来回跳（抽搐）
            if (Environment.GetEnvironmentVariable("LIGHTING_SCAN") == "1")
            {
                var jitter = 0;
                for (var h = 250; h <= 1000; h += 5)
                {
                    app.LightingWindow.Size = new Vector2(app.LightingWindow.Size!.Value.X, h);
                    var counts = new List<int>();
                    for (var k = 0; k < 8; k++) counts.Add(Host.Current.Frame(Draw).TotalVtxCount);
                    if (counts.Skip(4).Distinct().Count() > 1)
                    {
                        jitter++;
                        Console.WriteLine($"[scan] 高 {h}：{string.Join(",", counts)}");
                    }
                }
                Console.WriteLine($"[scan] 来回跳的高度：{jitter} 个");
            }
            // LIGHTING_CLICKS="x,y;x,y"：截图前依次左键点这些位置（屏幕坐标），用来展开折叠区、打开弹出框
            if (Environment.GetEnvironmentVariable("LIGHTING_CLICKS") is { Length: > 0 } clicks)
            {
                for (var k = 0; k < 3; k++) Host.Current.Frame(Draw);
                foreach (var click in clicks.Split(';'))
                {
                    var xy = click.Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                    Host.Current.MousePos = new Vector2(xy[0], xy[1]);
                    Host.Current.Frame(Draw);
                    Host.Current.MouseDown[0] = true;
                    Host.Current.Frame(Draw);
                    Host.Current.MouseDown[0] = false;
                    Host.Current.Frame(Draw);
                }
                Host.Current.MousePos = new Vector2(-1000, -1000);
            }
            // LIGHTING_GOBO=pick|adjust：打开选中那盏灯的遮罩片窗口（挑图案 / 调片子页），和灯光窗口一起画
            var goboPage = Environment.GetEnvironmentVariable("LIGHTING_GOBO");
            if (goboPage is { Length: > 0 })
            {
                // 摆位置的规则：2560×1440 屏幕上，灯光窗口在左边 / 右边 / 右边贴边时，遮罩片窗口摆哪
                var gobo = new Vector2(560, 540);
                foreach (var (name, at, w) in new[] { ("左边贴边", new Vector2(20, 100), 2560f), ("左边离边 300", new Vector2(300, 100), 2560f),
                                                       ("右边贴边", new Vector2(2000, 100), 2560f), ("1920 屏左边贴边", new Vector2(20, 60), 1920f) })
                    foreach (var button in new[] { 900f, 300f })
                        Console.WriteLine($"[gobo] {w} 宽屏、灯光窗口在{name} {at}、按钮 y={button}：遮罩片窗口摆到 "
                                          + Posegraph.UI.GoboWindow.PlaceBeside(at, new Vector2(540, 1000), gobo, Vector2.Zero, new Vector2(w, w * 9 / 16), 6, button));
                for (var k = 0; k < 3; k++) Host.Current.Frame(Draw);
                app.Gobos.Toggle(app.Lighting.SelectedLight ?? 0, goboPage == "adjust");
                for (var k = 0; k < 3; k++) Host.Current.Frame(Draw);
                Console.WriteLine($"[gobo] 窗口开着={app.Gobos.IsOpen} 调片子页={app.Gobos.AdjustPage}");
            }
            // 点开了弹出框时不按窗口裁（弹出框会伸到窗口外面）
            var whole = Environment.GetEnvironmentVariable("LIGHTING_CLICKS") is { Length: > 0 } || goboPage is { Length: > 0 };
            app.Shot(path, Draw, whole ? [] : [app.LightingWindow.WindowName], frames: 4);
            if (goboPage is { Length: > 0 })
            {
                Console.WriteLine($"[gobo] 截图后还开着={app.Gobos.IsOpen}");
                // 点游戏画面（两个窗口外面）：窗口应该还开着；再点同一个按钮关上
                Host.Current.MousePos = new Vector2(1500, 950);
                Host.Current.MouseDown[0] = true; Host.Current.Frame(Draw);
                Host.Current.MouseDown[0] = false; Host.Current.Frame(Draw); Host.Current.Frame(Draw);
                Console.WriteLine($"[gobo] 点了游戏画面后还开着={app.Gobos.IsOpen}（应为 True）");
                app.Gobos.Toggle(0, goboPage == "adjust");
                Host.Current.Frame(Draw);
                Console.WriteLine($"[gobo] 再点同一个按钮后={app.Gobos.IsOpen}（应为 False）");
            }
            // LIGHTING_CTRLCLICK=1：沿一列逐行 Ctrl+左键，看滑杆能不能进入输入框、松手后还在不在
            if (Environment.GetEnvironmentVariable("LIGHTING_CTRLCLICK") == "1")
            {
                var host = Host.Current;
                var io = ImGui.GetIO();
                var withScene = Environment.GetEnvironmentVariable("LIGHTING_SCENE") == "1";
                app.LightingScene.IsOpen = withScene;
                void DrawOpen()
                {
                    typeof(Posegraph.UI.LightingWindow).GetField("_openSelected", flags)?.SetValue(app.LightingWindow, true);
                    Draw();
                    if (withScene) Host.DrawWindow(app.LightingScene);
                }
                for (var k = 0; k < 4; k++) host.Frame(DrawOpen);
                var x = float.Parse(Environment.GetEnvironmentVariable("LIGHTING_X") ?? "200");
                for (var y = float.Parse(Environment.GetEnvironmentVariable("LIGHTING_Y0") ?? "60"); y < 1000; y += 14)
                {
                    if (withScene)
                    {
                        host.MousePos = new Vector2(40 + 540 + 4 + 100, 40 + 10);   // 3D 窗口标题栏
                        host.MouseDown[0] = true; host.Frame(DrawOpen); host.MouseDown[0] = false; host.Frame(DrawOpen); host.Frame(DrawOpen);
                    }
                    host.MousePos = new Vector2(40 + x, 40 + y);
                    host.Frame(DrawOpen);
                    var hovered = ImGui.IsAnyItemHovered();
                    io.AddKeyEvent(ImGuiKey.LeftCtrl, true);
                    io.AddKeyEvent(ImGuiKey.ModCtrl, true);
                    host.MouseDown[0] = true;
                    host.Frame(DrawOpen);
                    host.MouseDown[0] = false;
                    host.Frame(DrawOpen);
                    var first = io.WantTextInput;
                    io.AddKeyEvent(ImGuiKey.LeftCtrl, false);
                    io.AddKeyEvent(ImGuiKey.ModCtrl, false);
                    for (var k = 0; k < 5; k++) host.Frame(DrawOpen);
                    var later = io.WantTextInput;
                    Console.WriteLine($"y={y,4} hovered={hovered,-5} input={first,-5} after5={later}");
                    // 取消输入
                    io.AddKeyEvent(ImGuiKey.Escape, true); host.Frame(DrawOpen); io.AddKeyEvent(ImGuiKey.Escape, false); host.Frame(DrawOpen);
                }
                host.MousePos = new Vector2(-1000, -1000);
            }
            // 逐盏调整（折叠头默认收起）：单独开一个窗口画那一段
            var drawLights = typeof(Posegraph.UI.LightingWindow).GetMethod("DrawLights",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            void DrawDetail()
            {
                Posegraph.UI.PosegraphTheme.Push();
                ImGui.SetNextWindowPos(new Vector2(40, 40), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(float.Parse(Environment.GetEnvironmentVariable("LIGHTING_W") ?? "460"), 900), ImGuiCond.Always);
                ImGui.Begin("lighting-detail");
                ImGui.SetNextItemOpen(true);
                typeof(Posegraph.UI.LightingWindow).GetField("_openSelected", flags)?.SetValue(app.LightingWindow, true);
                drawLights.Invoke(app.LightingWindow, null);
                ImGui.End();
                Posegraph.UI.PosegraphTheme.Pop();
            }
            app.Shot(path.Replace(".png", "-detail.png"), DrawDetail, ["lighting-detail"], frames: 4);
        };

        // 灯的颜色：套「霓虹双色」，分别展开一盏自选颜色的灯（洋红）和一盏色温灯（正面弱光）。输出 -rgb.png、-kelvin.png
        scenes["lighting-color"] = (app, path) =>
        {
            app.Gposing = true;
            var rig = Posegraph.Lighting.LightRigs.Builtin.First(r => r.Id == "neon");
            var svc = typeof(Posegraph.Lighting.LightingService);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            svc.GetProperty("Active")!.SetValue(app.Lighting, rig);
            svc.GetProperty("Lights")!.SetValue(app.Lighting, rig.Lights.ToList());
            svc.GetField("_people", flags)!.SetValue(app.Lighting,
                new List<Posegraph.Lighting.Subject> { new(new Vector3(0, 1.55f, 0), Vector3.UnitZ, Vector3.UnitY, 1f) });
            var window = typeof(Posegraph.UI.LightingWindow);
            var drawLights = window.GetMethod("DrawLights", flags)!;
            var openSelected = window.GetField("_openSelected", flags)!;
            foreach (var (light, suffix) in new[] { (0, "-rgb.png"), (2, "-kelvin.png") })
            {
                app.Lighting.SelectedLight = light;
                void Draw()
                {
                    openSelected.SetValue(app.LightingWindow, true);
                    Posegraph.UI.PosegraphTheme.Push();
                    ImGui.SetNextWindowPos(new Vector2(40, 40), ImGuiCond.Always);
                    ImGui.SetNextWindowSize(new Vector2(460, 560), ImGuiCond.Always);
                    ImGui.Begin("lighting-color");
                    ImGui.SetNextItemOpen(true);
                    drawLights.Invoke(app.LightingWindow, null);
                    ImGui.End();
                    Posegraph.UI.PosegraphTheme.Pop();
                }
                app.Shot(path.Replace(".png", suffix), Draw, ["lighting-color"], frames: 4);
            }
            // 遮罩片：「环形光」的主光（聚光）挂上「十字窗」、转 15°。离线没有游戏函数，下拉框是禁用的。输出 -gobo.png
            var loop = Posegraph.Lighting.LightRigs.Builtin[0];
            var lights = loop.Lights.ToList();
            lights[0] = lights[0] with { Gobo = Posegraph.Lighting.Gobos.All[0].Path, GoboFx = new(Roll: 15) };
            svc.GetProperty("Active")!.SetValue(app.Lighting, loop);
            svc.GetProperty("Lights")!.SetValue(app.Lighting, lights);
            app.Lighting.SelectedLight = 0;
            void DrawGobo()
            {
                openSelected.SetValue(app.LightingWindow, true);
                Posegraph.UI.PosegraphTheme.Push();
                ImGui.SetNextWindowPos(new Vector2(40, 40), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(460, 620), ImGuiCond.Always);
                ImGui.Begin("lighting-color");
                ImGui.SetNextItemOpen(true);
                typeof(Posegraph.UI.LightingWindow).GetField("_openSelected", flags)?.SetValue(app.LightingWindow, true);
                drawLights.Invoke(app.LightingWindow, null);
                ImGui.End();
                Posegraph.UI.PosegraphTheme.Pop();
            }
            app.Shot(path.Replace(".png", "-gobo.png"), DrawGobo, ["lighting-color"], frames: 4);
        };

        // 遮罩片窗口：缩略图要 GOBO_PNG_DIR（游戏贴图转的 PNG）和 GOBO_CUSTOM_DIR（自定义图片）。
        // 输出 -game.png（窗户页，主光挂着十字窗、没调整）、-adjust.png（调整过 + 叠加图，3D 预览）、-flat.png（同上平面预览）、
        // -baked.png（加工出来的贴图本身）、-custom.png（自定义页）
        scenes["gobo-bench"] = (app, path) =>
        {
            var custom = app.Lighting.Custom!;
            Posegraph.Lighting.GoboImage Load(string gobo)
            {
                for (var k = 0; k < 500; k++)
                {
                    if (custom.Image(new Posegraph.Lighting.GoboRef(gobo, null), out var error) is { } img) return img;
                    if (error is not null) throw new InvalidOperationException(error);
                    Thread.Sleep(10);
                }
                throw new TimeoutException(gobo);
            }
            var cross = Load(Posegraph.Lighting.Gobos.All[0].Path);
            var files = custom.List();
            var big = files.Select(f => Load(Posegraph.Lighting.CustomGobos.IdOf(f))).OrderByDescending(i => i.Width * i.Height).First();
            Console.Error.WriteLine($"[bench] 十字窗 {cross.Width}x{cross.Height}，自定义最大 {big.Width}x{big.Height}");
            var cases = new (string Name, Posegraph.Lighting.GoboImage Image, Posegraph.Lighting.GoboImage? Over, Posegraph.Lighting.GoboFx Fx)[]
            {
                ("十字窗 片子", cross, null, new(Size: 0.5f, Roll: 20)),
                ("十字窗 片子+虚化", cross, null, new(Size: 0.5f, Blur: 0.4f)),
                ("十字窗 片子靠人（小、多给分辨率）", cross, null, new(Position: 0.9f, Size: 0.3f)),
                ("十字窗 叠加", cross, big, new(Size: 0.5f, Overlay: "x", OverlayRoll: 30)),
                ("十字窗 全开", cross, big, new(Size: 0.5f, Tile: true, Blur: 0.4f, Floor: 0.1f, Overlay: "x", OverlayRoll: 30)),
                ("大图 片子", big, null, new(Size: 0.5f)),
                ("大图 全开", big, big, new(Size: 0.5f, Roll: 30, Tile: true, Blur: 0.4f, Overlay: "x", OverlayRoll: 30)),
            };
            foreach (var (name, image, over, fx) in cases)
            {
                Posegraph.Lighting.GoboBaker.Bake(image, over, fx, 0.8f);   // 预热
                var sw = System.Diagnostics.Stopwatch.StartNew();
                const int runs = 5;
                Posegraph.Lighting.GoboImage? result = null;
                for (var k = 0; k < runs; k++) result = Posegraph.Lighting.GoboBaker.Bake(image, over, fx, 0.8f);
                Console.Error.WriteLine($"[bench] {name}: {sw.Elapsed.TotalMilliseconds / runs:F1} ms → {result!.Width}x{result.Height}");
            }
        };

        // 模拟拖滑条：每 16 ms 一帧换一个值，持续 6 秒；每帧像界面 + 游戏那样要「现在的」那份。
        // 统计：拖动中最新值从开始要到做好平均几帧、最多几帧，有没有卡住；松手后正式图要多久。三种加工各跑一遍。
        scenes["gobo-drag"] = (app, path) =>
        {
            var custom = app.Lighting.Custom!;
            var cross = Posegraph.Lighting.Gobos.All[0].Path;
            var overlay = Posegraph.Lighting.CustomGobos.IdOf(custom.List().First(f => f.Contains("光斑")));
            var big = Posegraph.Lighting.CustomGobos.IdOf(custom.List().First(f => f.Contains("校准")));
            var cases = new (string Name, string Gobo, Func<float, Posegraph.Lighting.GoboFx> Fx)[]
            {
                ("十字窗 拖大小", cross, t => new(Size: 0.2f + t)),
                ("十字窗+叠加+虚化 拖左右", cross, t => new(Size: 0.5f, OffsetX: t - 0.75f, Tile: true, Blur: 0.4f, Overlay: overlay, OverlayRoll: 30)),
                ("校准网格+虚化 拖位置", big, t => new(Position: 0.1f + t * 0.5f, Size: 0.4f, Blur: 0.5f, Floor: 0.1f)),
            };
            foreach (var (name, gobo, make) in cases)
            {
                // 先读好原图
                for (var k = 0; k < 500 && custom.Image(new Posegraph.Lighting.GoboRef(gobo, null), out _) is null; k++) Thread.Sleep(10);
                if (overlay is not null)
                    for (var k = 0; k < 500 && custom.Image(new Posegraph.Lighting.GoboRef(overlay, null), out _) is null; k++) Thread.Sleep(10);
                var frames = 0;
                var updates = 0;
                var waits = new List<int>();
                var waiting = 0;
                Posegraph.Lighting.GoboImage? shown = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 6000)
                {
                    var t = (frames % 90) / 60f;   // 来回拖
                    var r = Posegraph.Lighting.GoboRef.Of(gobo, make(t), 0.8f, draft: true);
                    var img = custom.Image(r, out var error) ?? custom.Latest(r);   // 灯和预览上实际挂的
                    if (error is not null) throw new InvalidOperationException(error);
                    if (img is not null && !ReferenceEquals(img, shown))
                    {
                        shown = img;
                        updates++;
                        waits.Add(waiting);
                        waiting = 0;
                    }
                    else waiting++;
                    frames++;
                    Thread.Sleep(16);
                }
                // 松手：要正式的
                var final = Posegraph.Lighting.GoboRef.Of(gobo, make(0.4f), 0.8f);
                var release = System.Diagnostics.Stopwatch.StartNew();
                Posegraph.Lighting.GoboImage? full = null;
                while (release.ElapsedMilliseconds < 5000 && (full = custom.Image(final, out _)) is null) Thread.Sleep(16);
                Console.Error.WriteLine($"[drag] {name}: {frames} 帧里画面更新 {updates} 次（每 {frames / Math.Max(1f, updates):F1} 帧一次），"
                                        + $"两次更新之间最多隔 {(waits.Count > 0 ? waits.Max() : -1)} 帧；"
                                        + $"松手后正式图 {(full is null ? "超时！" : $"{release.ElapsedMilliseconds} ms，{full.Width}x{full.Height}")}");
            }
        };

        // 在真窗口上模拟鼠标：按住「大小」滑条拖到两头再回来、松手；再在平面预览上拖动、滚轮。每帧 16 ms（后台加工照真时间跑）。
        // 打印：滑条的值有没有跟着鼠标走到两头、灯上（同 GameLights 的取法）和预览更新了几次、最长隔几帧、松手后正式图多久换上。
        scenes["gobo-drag-ui"] = (app, path) =>
        {
            app.Gposing = false;
            var svc = typeof(Posegraph.Lighting.LightingService);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var loop = Posegraph.Lighting.LightRigs.Builtin[0];
            var cross = Posegraph.Lighting.Gobos.All[0].Path;
            var lights = loop.Lights.ToList();
            lights[0] = lights[0] with { Gobo = cross };
            svc.GetProperty("Active")!.SetValue(app.Lighting, loop);
            svc.GetProperty("Lights")!.SetValue(app.Lighting, lights);
            svc.GetField("_people", flags)!.SetValue(app.Lighting,
                new List<Posegraph.Lighting.Subject> { new(new Vector3(0, 1.55f, 0), Vector3.UnitZ, Vector3.UnitY, 1f) });
            svc.GetMethod("Rebuild", flags)!.Invoke(app.Lighting, null);
            app.Lighting.SelectedLight = 0;
            var window = app.Gobos;
            window.IsOpen = true;
            window.AdjustPage = true;   // 直接看「调片子」页
            window.Position = new Vector2(40, 40);
            window.Size = new Vector2(760, float.Parse(Environment.GetEnvironmentVariable("GOBO_H") ?? "900"));   // GOBO_H：教程截图用矮一点
            window.SizeCondition = ImGuiCond.Always;
            var custom = app.Lighting.Custom!;
            var previewField = typeof(Posegraph.UI.GoboWindow).GetField("_previewImage", flags)!;
            void Draw() => Host.DrawWindow(window);
            var host = Host.Current;
            for (var k = 0; k < 3; k++) host.Frame(Draw);

            // 跑一段鼠标轨迹，每帧记录
            void Run(string name, IEnumerable<(Vector2 Pos, bool Down, float Wheel)> track, Func<Posegraph.Lighting.LightSpec, string> value)
            {
                var frames = 0;
                var lightUpdates = 0;
                var previewUpdates = 0;
                var gap = 0;
                var maxGap = 0;
                var draftFrames = 0;
                object? lastLight = null, lastPreview = null;
                var values = new List<string>();
                foreach (var (pos, down, wheel) in track)
                {
                    host.MousePos = pos;
                    host.MouseDown[0] = down;
                    host.MouseWheel = wheel;
                    host.Frame(Draw);
                    var spec = app.Lighting.Lights[0];
                    var key = app.Lighting.GoboRefOf(0)!;
                    object? shown = key.Fx is null ? "原图" : (object?)(custom.Image(key, out _) ?? custom.Latest(key));
                    if (shown is not null && !ReferenceEquals(shown, lastLight)) { lightUpdates++; maxGap = Math.Max(maxGap, gap); gap = 0; }
                    else gap++;
                    lastLight = shown ?? lastLight;
                    var preview = previewField.GetValue(window);
                    if (preview is not null && !ReferenceEquals(preview, lastPreview)) previewUpdates++;
                    lastPreview = preview;
                    if (app.Lighting.GoboDragging) draftFrames++;
                    if (frames % 10 == 0) values.Add(value(spec));
                    frames++;
                    Thread.Sleep(16);
                }
                // 松手后再跑 40 帧，看正式图换上没有
                host.MouseDown[0] = false;
                host.MousePos = new Vector2(-1000, -1000);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long? fullAt = null;
                for (var k = 0; k < 40; k++)
                {
                    host.Frame(Draw);
                    var spec = app.Lighting.Lights[0];
                    var key = app.Lighting.GoboRefOf(0)!;
                    if (fullAt is null && (key.Fx is null || custom.Image(key, out _) is not null) && !app.Lighting.GoboDragging)
                        fullAt = sw.ElapsedMilliseconds;
                    Thread.Sleep(16);
                }
                var final = app.Lighting.Lights[0];
                Console.Error.WriteLine($"[ui] {name}: {frames} 帧，灯上更新 {lightUpdates} 次（最长隔 {maxGap} 帧），预览更新 {previewUpdates} 次；"
                                        + $"草稿模式 {draftFrames} 帧、松手后草稿={app.Lighting.GoboDragging}；松手后正式图 {(fullAt is { } ms ? $"{ms} ms" : "没换上！")}");
                Console.Error.WriteLine($"[ui]   值（每 10 帧）：{string.Join(" ", values)}；最后 {value(final)}");
            }

            IEnumerable<(Vector2, bool, float)> Slider(float y, params float[] xs)
            {
                yield return (new Vector2(xs[0], y), false, 0);
                for (var s = 0; s < xs.Length - 1; s++)
                    for (var k = 0; k <= 30; k++)
                        yield return (new Vector2(xs[s] + (xs[s + 1] - xs[s]) * k / 30f, y), true, 0);
            }
            string Scale(Posegraph.Lighting.LightSpec l) => $"{l.GoboFx?.Size ?? 0:F2}m";
            string Offset(Posegraph.Lighting.LightSpec l) => $"({l.GoboFx?.OffsetX ?? 0:F2},{l.GoboFx?.OffsetY ?? 0:F2})";
            string Position(Posegraph.Lighting.LightSpec l) => $"{(l.GoboFx?.Position ?? 0.5f) * 100:F0}%/{l.GoboFx?.Size ?? 0:F2}m";
            // 位置滑条（屏幕 y≈162，x 336～721）：拖到最左、最右、回中间；大小应该从自动定成米数后不再变
            Run("拖「位置」滑条", Slider(172, 528, 300, 760, 500), Position);
            // 大小滑条（y≈192）
            Run("拖「宽」滑条（锁比例）", Slider(200, 528, 300, 760, 500), Scale);
            // 左右滑条（y≈221）
            Run("拖「左右」滑条", Slider(259, 431, 300, 526, 470), Offset);
            // 平面预览上拖动（预览区屏幕 48～328 × 138～418）
            typeof(Posegraph.UI.GoboWindow).GetField("_flatPreview", flags)!.SetValue(window, true);
            host.Frame(Draw);
            Run("平面预览上拖动", Slider(278, 188, 120, 260, 200).Select((t, k) => (t.Item1 with { Y = 278 + MathF.Sin(k / 10f) * 60 }, t.Item2, t.Item3)), Offset);
            Run("平面预览上滚轮", Enumerable.Range(0, 40).Select(k => (new Vector2(188, 278), false, k < 20 ? 1f : -1f)), Scale);
            app.Shot(path.Replace(".png", "-after.png"), Draw, [window.WindowName], frames: 3);
        };

        scenes["gobo-blends"] = (app, path) =>
        {
            // 1. 几个模式的数值和 Photoshop 公式对一下（下层 0.6、上层 0.3）
            var expect = new (Posegraph.Lighting.GoboBlend Mode, float Value)[]
            {
                (Posegraph.Lighting.GoboBlend.Normal, 0.3f), (Posegraph.Lighting.GoboBlend.Multiply, 0.18f), (Posegraph.Lighting.GoboBlend.Screen, 0.72f),
                (Posegraph.Lighting.GoboBlend.Overlay, 0.44f), (Posegraph.Lighting.GoboBlend.SoftLight, 0.504f), (Posegraph.Lighting.GoboBlend.HardLight, 0.36f),
                (Posegraph.Lighting.GoboBlend.ColorDodge, 0.857f), (Posegraph.Lighting.GoboBlend.ColorBurn, 0f), (Posegraph.Lighting.GoboBlend.LinearBurn, 0f),
                (Posegraph.Lighting.GoboBlend.VividLight, 0.333f), (Posegraph.Lighting.GoboBlend.LinearLight, 0.2f), (Posegraph.Lighting.GoboBlend.PinLight, 0.6f),
                (Posegraph.Lighting.GoboBlend.HardMix, 0f), (Posegraph.Lighting.GoboBlend.Exclusion, 0.54f), (Posegraph.Lighting.GoboBlend.Divide, 1f),
                (Posegraph.Lighting.GoboBlend.Subtract, 0.3f), (Posegraph.Lighting.GoboBlend.Difference, 0.3f), (Posegraph.Lighting.GoboBlend.Add, 0.9f),
            };
            var bad = 0;
            foreach (var (mode, value) in expect)
            {
                Span<float> a = [0.6f, 0.6f, 0.6f];
                Posegraph.Lighting.GoboBaker.Mix(mode, a, [0.3f, 0.3f, 0.3f], 1f);
                var ok = MathF.Abs(a[0] - value) < 0.002f;
                if (!ok) bad++;
                Console.Error.WriteLine($"[blend] {mode,-12} {a[0]:F3}（应 {value:F3}）{(ok ? "" : "  ← 不对")}");
            }
            // 颜色类：红色下层（明度 0.3）+ 蓝色上层
            void Show(Posegraph.Lighting.GoboBlend mode, float[] lower, float[] upper)
            {
                Span<float> a = [lower[0], lower[1], lower[2]];
                Posegraph.Lighting.GoboBaker.Mix(mode, a, upper, 1f);
                float Lum(ReadOnlySpan<float> c) => 0.3f * c[0] + 0.59f * c[1] + 0.11f * c[2];
                Console.Error.WriteLine($"[blend] {mode,-12} ({lower[0]},{lower[1]},{lower[2]}) + ({upper[0]},{upper[1]},{upper[2]}) → ({a[0]:F2},{a[1]:F2},{a[2]:F2}) 明度 {Lum(a):F2}");
            }
            float[] red = [0.8f, 0.1f, 0.1f], blue = [0.1f, 0.2f, 0.9f], grey = [0.5f, 0.5f, 0.5f];
            Show(Posegraph.Lighting.GoboBlend.Color, grey, blue);        // 灰的明度 + 蓝色：明度应 0.5
            Show(Posegraph.Lighting.GoboBlend.Hue, red, blue);           // 红的明度、饱和度 + 蓝的色相
            Show(Posegraph.Lighting.GoboBlend.Saturation, red, grey);    // 灰没饱和度：结果是灰，明度同红
            Show(Posegraph.Lighting.GoboBlend.Luminosity, red, grey);    // 红色、灰的明度 0.5
            Show(Posegraph.Lighting.GoboBlend.DarkerColor, red, blue);
            Show(Posegraph.Lighting.GoboBlend.LighterColor, red, blue);
            Console.Error.WriteLine($"[blend] 数值不对的：{bad} 个");

            // 2. 每种模式做一张（彩绘玻璃 + 光斑），拼成一张总图
            static Posegraph.Lighting.GoboImage Read(string file)
            {
                using var bitmap = SkiaSharp.SKBitmap.Decode(file).Copy(SkiaSharp.SKColorType.Rgba8888);
                return Posegraph.Lighting.CustomGobos.Opaque(bitmap.Width, bitmap.Height, bitmap.Bytes, rgbaOrder: true);
            }
            var glass = Posegraph.Lighting.Gobos.All.First(g => g.Group != Posegraph.Lighting.Gobos.All[0].Group);
            var custom = app.Lighting.Custom!;
            var main = Read(Services.GamePng(glass.Path)!);
            var overlayFile = custom.List().First(f => f.Contains("光斑"));
            var overlay = Read(Path.Combine(custom.Folder, overlayFile));
            var modes = Enum.GetValues<Posegraph.Lighting.GoboBlend>();
            const int cell = 256, columns = 7;
            var rows = (modes.Length + 1 + columns - 1) / columns;
            using var sheet = new SkiaSharp.SKBitmap(columns * cell, rows * (cell + 24));
            using var canvas = new SkiaSharp.SKCanvas(sheet);
            canvas.Clear(SkiaSharp.SKColors.Black);
            using var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White, TextSize = 18, IsAntialias = true };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var k = 0; k <= modes.Length; k++)
            {
                var fx = k == 0 ? new Posegraph.Lighting.GoboFx(Size: 1.6f)
                                : new Posegraph.Lighting.GoboFx(Size: 1.6f, Overlay: "x", Blend: modes[k - 1], OverlayScale: 0.8f, OverlayTile: false);
                var baked = Posegraph.Lighting.GoboBaker.Bake(main, k == 0 ? null : overlay, fx, 0.8f, draft: true);
                using var image = SkiaSharp.SKImage.FromPixelCopy(new SkiaSharp.SKImageInfo(baked.Width, baked.Height, SkiaSharp.SKColorType.Bgra8888,
                                                                                           SkiaSharp.SKAlphaType.Opaque), baked.Bgra);
                var x = k % columns * cell;
                var y = k / columns * (cell + 24);
                canvas.DrawImage(image, SkiaSharp.SKRect.Create(x, y + 24, cell, cell));
                canvas.DrawText(k == 0 ? "(main only)" : modes[k - 1].ToString(), x + 4, y + 18, paint);
            }
            Console.Error.WriteLine($"[blend] {modes.Length} 种模式各做一张 256²：共 {sw.ElapsedMilliseconds} ms");
            using (var data = SkiaSharp.SKImage.FromBitmap(sheet).Encode(SkiaSharp.SKEncodedImageFormat.Png, 100))
                File.WriteAllBytes(path.Replace(".png", "-sheet.png"), data.ToArray());
        };

        scenes["gobo-window"] = (app, path) =>
        {
            app.Gposing = false;   // 不在 GPose：Rebuild 只算分组，不生成游戏灯
            var svc = typeof(Posegraph.Lighting.LightingService);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var loop = Posegraph.Lighting.LightRigs.Builtin[0];
            var lights = loop.Lights.ToList();
            svc.GetProperty("Active")!.SetValue(app.Lighting, loop);
            svc.GetField("_people", flags)!.SetValue(app.Lighting,
                new List<Posegraph.Lighting.Subject> { new(new Vector3(0, 1.55f, 0), Vector3.UnitZ, Vector3.UnitY, 1f) });
            app.Lighting.SelectedLight = 0;
            var window = app.Gobos;
            window.IsOpen = true;
            window.AdjustPage = true;   // 直接看「调片子」页
            window.Position = new Vector2(40, 40);
            window.Size = new Vector2(760, float.Parse(Environment.GetEnvironmentVariable("GOBO_H") ?? "900"));   // GOBO_H：教程截图用矮一点
            window.SizeCondition = ImGuiCond.Always;
            void Draw() => Host.DrawWindow(window);
            var custom = app.Lighting.Custom!;
            var overlay = custom.List().FirstOrDefault(f => f.Contains("光斑"));
            void Shot(string suffix, string? gobo, Posegraph.Lighting.GoboFx? fx, bool flat = false)
            {
                lights[0] = lights[0] with { Gobo = gobo, GoboFx = fx };
                svc.GetProperty("Lights")!.SetValue(app.Lighting, lights.ToList());
                svc.GetMethod("Rebuild", flags)!.Invoke(app.Lighting, null);
                typeof(Posegraph.UI.GoboWindow).GetField("_flatPreview", flags)!.SetValue(window, flat);
                // 等后台读图、加工完
                if (gobo is not null)
                    for (var k = 0; k < 500 && custom.Pending(app.Lighting.GoboRefOf(0)!); k++) Thread.Sleep(10);
                window.OnOpen();
                app.Shot(path.Replace(".png", suffix), Draw, [window.WindowName], frames: 6);
            }
            var cross = Posegraph.Lighting.Gobos.All[0].Path;
            Shot("-game.png", cross, null);
            var fx = new Posegraph.Lighting.GoboFx(Position: 0.4f, Size: 0.45f, OffsetX: 0.05f, Roll: 20, Blur: 0.15f, Floor: 0.1f,
                                                   Overlay: overlay is null ? null : Posegraph.Lighting.CustomGobos.IdOf(overlay),
                                                   Blend: Posegraph.Lighting.GoboBlend.Multiply, OverlayScale: 1.3f, OverlayRoll: 30);
            Shot("-adjust.png", cross, fx);
            Shot("-flat.png", cross, fx, true);
            // 「图层」页：选中叠加图（平面预览里蓝框、拖的是叠加图）；再选主图、回「片子」页
            var wt = typeof(Posegraph.UI.GoboWindow);
            var pageType = wt.GetNestedType("Page", System.Reflection.BindingFlags.NonPublic)!;
            wt.GetField("_pickOverlay", flags)!.SetValue(window, true);
            wt.GetField("_jumpPage", flags)!.SetValue(window, Enum.ToObject(pageType, 1));
            Shot("-layers.png", cross, fx, true);
            wt.GetField("_pickOverlay", flags)!.SetValue(window, false);
            Shot("-layers-main.png", cross, fx with { Blend = Posegraph.Lighting.GoboBlend.SoftLight });
            wt.GetField("_jumpPage", flags)!.SetValue(window, Enum.ToObject(pageType, 0));
            Shot("-slide.png", cross, fx with { Stretch = 1.5f });
            void Save(string suffix)
            {
                var key = app.Lighting.GoboRefOf(0)!;
                for (var k = 0; k < 500 && custom.Pending(key); k++) Thread.Sleep(10);
                if (custom.Image(key, out var error) is { } baked)
                {
                    using var image = SkiaSharp.SKImage.FromPixelCopy(new SkiaSharp.SKImageInfo(baked.Width, baked.Height, SkiaSharp.SKColorType.Bgra8888,
                                                                                               SkiaSharp.SKAlphaType.Opaque), baked.Bgra);
                    using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    File.WriteAllBytes(path.Replace(".png", suffix), data.ToArray());
                    Console.Error.WriteLine($"[gobo] {suffix}: 光锥半宽 {key.Beam:F3} m → {baked.Width}x{baked.Height}");
                }
                else Console.Error.WriteLine($"[gobo] {suffix} 没有加工结果：{error}");
            }
            Save("-baked.png");
            // 同一块片子（0.3 m、虚化 0.3）放在离灯 20% / 50% / 85%：靠灯图案大而虚，靠人小而清楚；片子外面照常透光
            foreach (var (pos, name) in new[] { (0.2f, "near-light"), (0.5f, "middle"), (0.85f, "near-person") })
            {
                lights[0] = lights[0] with { Gobo = cross, GoboFx = new(Position: pos, Size: 0.3f, Blur: 0.3f) };
                svc.GetProperty("Lights")!.SetValue(app.Lighting, lights.ToList());
                Save($"-{name}.png");
            }
            // 光斑角度开大一倍：图案在人身上大小不变（贴图里片子占的比例变小），灯本身照的范围变大
            var wide = lights[0] with { GoboFx = new(Position: 0.5f, Size: 0.3f), SpotAngle = lights[0].SpotAngle * 2 };
            svc.GetProperty("Lights")!.SetValue(app.Lighting, lights.Select((l, k) => k == 0 ? wide : l).ToList());
            Save("-wide-angle.png");
            // 翻转：上边往人那边倒 40°（图案上窄下宽的梯形）、再左右翻 -30°；截平面、3D 预览和做出来的图
            lights[0] = lights[0] with { Gobo = cross, GoboFx = new(Position: 0.5f, Size: 0.5f, TiltX: 40f) };
            svc.GetProperty("Lights")!.SetValue(app.Lighting, lights.ToList());
            Save("-tilt-x.png");
            Shot("-tilt-flat.png", cross, new(Position: 0.5f, Size: 0.5f, TiltX: 40f, TiltY: -30f), true);
            Save("-tilt-xy.png");
            Shot("-tilt-3d.png", cross, new(Position: 0.5f, Size: 0.5f, TiltX: 40f, TiltY: -30f));
            // 「立起来」：按每盏灯算翻转角，转回世界坐标看片子法线是否水平、片子的上是否朝天
            var upright = typeof(Posegraph.UI.GoboWindow).GetMethod("UprightTilt", flags)!;
            var all = app.Lighting.Lights.ToList();
            for (var k = 0; k < all.Count; k++)
            {
                if (upright.Invoke(window, [k, 0f]) is not ValueTuple<float, float> tilt || app.Lighting.StateOf(k) is not { } st)
                {
                    Console.Error.WriteLine($"[upright] 第 {k} 盏：算不出（灯竖直照）");
                    continue;
                }
                var (u, v, n) = new Posegraph.Lighting.GoboFx(TiltX: tilt.Item1, TiltY: tilt.Item2).Axes();
                Vector3 World(Vector3 a) => Vector3.Transform(a, st.Rotation);
                var fwd = World(Vector3.UnitZ);
                Console.Error.WriteLine($"[upright] 第 {k} 盏 {all[k].Name}：灯俯角 {MathF.Asin(-fwd.Y) * 180 / MathF.PI:F1}°，" +
                                        $"上下翻 {tilt.Item1}° 左右翻 {tilt.Item2}° → 片子法线 y={World(n).Y:F3}，片子上方 y={World(v).Y:F3}，右方 y={World(u).Y:F3}");
            }
            var up0 = ((float, float))upright.Invoke(window, [0, 0f])!;
            Shot("-upright-3d.png", cross, new(Position: 0.5f, Size: 0.5f, TiltX: up0.Item1, TiltY: up0.Item2));
            Shot("-upright-flat.png", cross, new(Position: 0.5f, Size: 0.5f, TiltX: up0.Item1, TiltY: up0.Item2), true);
            // 校准网格（左上黄点、上绿三角、右蓝块）：3D 预览从灯后面看要和平面预览同向；转 30° 后上下翻 40°（绕片子自己的横中线）
            if (custom.List().FirstOrDefault(f => f.Contains("校准")) is { } calibFile)
            {
                var calib = Posegraph.Lighting.CustomGobos.IdOf(calibFile);
                Shot("-calib-3d.png", calib, new(Position: 0.5f, Size: 0.5f));
                Shot("-calib-flat.png", calib, new(Position: 0.5f, Size: 0.5f), true);
                Shot("-calib-pivot-3d.png", calib, new(Position: 0.5f, Size: 0.5f, Roll: 30, TiltX: 40));
                Shot("-calib-pivot-flat.png", calib, new(Position: 0.5f, Size: 0.5f, Roll: 30, TiltX: 40), true);
                // 站在灯后面顺着光看（同投影仪）：3D 里的片子、投到人那里的图都应和平面预览一样是正的
                void Behind(string suffix, Posegraph.Lighting.GoboFx gfx)
                {
                    Shot(suffix, calib, gfx);
                    var st = app.Lighting.StateOf(0)!;
                    var fwd = Vector3.Transform(Vector3.UnitZ, st.Rotation);
                    var view = App.Get<Posegraph.UI.Scene3D>(window, "_view")!;
                    wt.GetField("_framedLight", flags)!.SetValue(window, 0);
                    view.Target = st.Position + fwd * 1.2f;
                    view.LookFrom(-fwd);
                    view.Distance = 2.2f;
                    app.Shot(path.Replace(".png", suffix), Draw, [window.WindowName], frames: 6);
                }
                Behind("-calib-behind.png", new(Position: 0.5f, Size: 0.5f));
                Behind("-calib-pivot-behind.png", new(Position: 0.5f, Size: 0.5f, Roll: 30, TiltX: 40));
                lights[0] = lights[0] with { Gobo = calib, GoboFx = new(Position: 0.5f, Size: 0.3f, Tile: true) };
                svc.GetProperty("Lights")!.SetValue(app.Lighting, lights.ToList());
                Save("-tile-baked.png");
            }
            var first = custom.List().FirstOrDefault();
            Shot("-custom.png", first is null ? null : Posegraph.Lighting.CustomGobos.IdOf(first), null);
        };

        // 3D 骨骼页（新的透视 3D 视图）：假骨架，选中左肘显示旋转环
        scenes["stick-rings"] = (app, path) =>
        {
            Posegraph.Backend.StickJoint J(string name, float x, float y, float z, string? parent) => new(name, [x, y, z], parent);
            Posegraph.Backend.StickJoint[] joints =
            [
                J("j_kosi", 0, 1.0f, 0, null), J("j_sebo_b", 0, 1.25f, 0, "j_kosi"), J("j_sebo_c", 0, 1.4f, 0, "j_sebo_b"),
                J("j_kubi", 0, 1.52f, 0, "j_sebo_c"), J("j_kao", 0, 1.62f, 0.02f, "j_kubi"),
                J("j_ude_a_l", 0.18f, 1.42f, 0, "j_sebo_c"), J("j_ude_b_l", 0.25f, 1.17f, 0.05f, "j_ude_a_l"), J("j_te_l", 0.22f, 0.95f, 0.2f, "j_ude_b_l"),
                J("j_ude_a_r", -0.18f, 1.42f, 0, "j_sebo_c"), J("j_ude_b_r", -0.25f, 1.17f, 0, "j_ude_a_r"), J("j_te_r", -0.27f, 0.93f, 0.02f, "j_ude_b_r"),
                J("j_asi_a_l", 0.1f, 0.93f, 0, "j_kosi"), J("j_asi_c_l", 0.12f, 0.5f, 0.03f, "j_asi_a_l"), J("j_asi_d_l", 0.12f, 0.08f, 0, "j_asi_c_l"),
                J("j_asi_a_r", -0.1f, 0.93f, 0, "j_kosi"), J("j_asi_c_r", -0.12f, 0.5f, 0.03f, "j_asi_a_r"), J("j_asi_d_r", -0.12f, 0.08f, 0, "j_asi_c_r"),
            ];
            var result = new Posegraph.Backend.RetargetResult("", [], new(), default, null, new Posegraph.Backend.Stick(joints, []), 0, null);
            App.Set(app.Main, "_result", result);
            App.Set(app.Main, "_selected", "j_ude_b_l");
            var view = App.Get<Posegraph.UI.Scene3D>(app.Main, "_stickView")!;
            (view.Yaw, view.Pitch) = (-0.5f, 0.2f);
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(40, 40);
            app.SelectTab(1);
            app.Shot(path, () => Host.DrawWindow(app.Main), [app.Main.WindowName], frames: 4);
        };

        // 构图窗口（不在 GPose：焦距那段显示提示）+ 构图框叠层（在 GPose：竖照片框、三分线、框外压暗）
        // COMPOSITION_CHECK=auto：自动构图摆好以后的样子（手动部分收着）；
        // COMPOSITION_CHECK=issues|clean：改成在 GPose 里（假镜头、假角色，见 CompositionCheck），体检有三个问题 / 没有问题；
        // 叠层上画假骨架和体检的黄圈
        scenes["composition"] = (app, path) =>
        {
            if (Environment.GetEnvironmentVariable("COMPOSITION_CHECK") is { Length: > 0 } mode)
            {
                app.Config.FrameShow = true;
                app.Config.FrameGuides = 1;
                app.Gposing = true;
                var background = CompositionCheck.Setup(app, mode);
                app.Composition.IsOpen = true;
                app.Composition.Position = new Vector2(40, 40);
                App.Set(app.Composition, "_manualOpen", mode != "auto");
                void DrawWindow() => Host.DrawWindow(app.Composition);
                Host.Current.Frame(DrawWindow);   // 发出第一次读骨骼（后台），等它回来再截
                Thread.Sleep(300);
                app.Shot(path, DrawWindow, [app.Composition.WindowName], frames: 4);
                app.Shot(path.Replace(".png", "-overlay.png"), () =>
                {
                    App.Set(app.Composition, "_checkShown", Environment.TickCount64);   // 标记只在页面最近画过时显示
                    background();
                    app.Composition.DrawOverlay();
                }, [], frames: 2);
                CompositionCheck.Camera = null;
                app.Gposing = false;
                return;
            }
            app.Gposing = false;
            app.Config.FrameShow = true;
            app.Config.FrameGuides = 1;
            app.Composition.IsOpen = true;
            app.Composition.Position = new Vector2(40, 40);
            void Draw() => Host.DrawWindow(app.Composition);
            app.Shot(path, Draw, [app.Composition.WindowName], frames: 4);
            app.Gposing = true;
            app.Shot(path.Replace(".png", "-overlay.png"), app.Composition.DrawOverlay, [], frames: 2);
            app.Config.FrameAspect = "21:9";
            app.Config.FrameGuides = 3;
            app.Shot(path.Replace(".png", "-overlay-wide.png"), app.Composition.DrawOverlay, [], frames: 2);
            app.Gposing = false;
        };

        scenes["check-merge-ui"] = (app, path) =>
        {
            var image = Environment.GetEnvironmentVariable("MERGE_IMAGE") ?? throw new InvalidOperationException("没有设置 MERGE_IMAGE");
            app.Config.BackendPort = int.Parse(Environment.GetEnvironmentVariable("MERGE_PORT") ?? "42430");
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(40, 40);
            app.Main.Size = new Vector2(520, 900);
            app.Main.SizeCondition = ImGuiCond.Always;
            app.Config.SplitMerge = true;
            app.Config.SplitDock = true;
            app.Config.ShowOnion = true;
            app.Split.IsOpen = true;
            app.Masks.Position = new Vector2(40, 40);
            app.Masks.Size = new Vector2(900, 700);
            app.Masks.PositionCondition = ImGuiCond.Always;
            app.Masks.SizeCondition = ImGuiCond.Always;
            void Draw()
            {
                Host.DrawWindow(app.Main);
                Host.DrawWindow(app.Split);
                Host.DrawWindow(app.Masks);
            }
            string[] main = [app.Main.WindowName, app.Split.WindowName];

            Demo.Open(app, image, Draw);
            Until(Draw, () => app.Main.MergeSessionActive && !app.Main.Recognizing, 60, "从缓存恢复");
            WaitRetarget(app, Draw);
            app.SelectTab(1);
            for (var i = 0; i < 4; i++) Host.Current.Frame(Draw);
            WaitRetarget(app, Draw);
            var onion = App.Get<Posegraph.Backend.RetargetResult?>(app.Main, "_result")?.Onion;
            Console.WriteLine("洋葱皮：" + (onion is null ? "无" : string.Join("  ", onion.Select(o => $"人{o.Person}:{o.Joints.Length}关节"))));
            app.Shot(path.Replace(".png", "-3d.png"), Draw, main, frames: 4);

            app.SelectTab(2);
            var p = App.Get<Posegraph.Backend.RetargetParams>(app.Main, "_params");
            p.RootRotation[1] = 30;
            p.RootOffset[1] = 0.2f;
            app.Shot(path.Replace(".png", "-tuning.png"), Draw, main, frames: 4);

            // 面部表情：单独开一个窗口画调整页里的那一段（折叠头默认收起）
            var drawFace = typeof(Posegraph.UI.MainWindow).GetMethod("DrawFaceSection",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            void DrawFace()
            {
                ImGui.SetNextWindowPos(new Vector2(40, 40), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(420, 420), ImGuiCond.Always);
                ImGui.Begin("face-check");
                ImGui.SetNextItemOpen(true);
                drawFace.Invoke(app.Main, null);
                ImGui.End();
            }
            var until = DateTime.UtcNow.AddSeconds(30);
            while (App.Get<Posegraph.Backend.FaceResult?>(app.Main, "_face") is null && App.Get<string?>(app.Main, "_faceError") is null
                   && DateTime.UtcNow < until)
            {
                Host.Current.Frame(DrawFace);
                Thread.Sleep(50);
            }
            var face = App.Get<Posegraph.Backend.FaceResult?>(app.Main, "_face");
            Console.WriteLine($"面部：{(face is null ? App.Get<string?>(app.Main, "_faceError") : $"置信度 {face.Confidence:0.00} used={face.Used} {face.Reason}")}");
            app.Shot(path.Replace(".png", "-face.png"), DrawFace, ["face-check"], frames: 4);

            app.Main.StartPainting();
            Until(Draw, () => app.Main.Paint is not null, 60, "打开涂人窗口");
            app.Masks.IsOpen = true;
            for (var i = 0; i < 8; i++) Host.Current.Frame(Draw);
            app.Shot(path.Replace(".png", "-paint.png"), Draw, [app.Masks.WindowName], frames: 4);
        };
    }

    private static void WaitRetarget(App app, Action draw)
    {
        try
        {
            Until(draw, () => !App.Get<bool>(app.Main, "_rtBusy") && App.Get<object?>(app.Main, "_result") is not null, 60, "重定向");
        }
        catch (TimeoutException ex)
        {
            Console.WriteLine($"{ex.Message}；主窗口状态：{App.Get<string>(app.Main, "_statusText")}");
        }
    }

    private static void Until(Action draw, Func<bool> done, int seconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"等待{what}超时");
            Host.Current.Frame(draw);
            Thread.Sleep(50);
        }
    }
}
