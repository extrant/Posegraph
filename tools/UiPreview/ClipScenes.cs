using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using HarmonyLib;
using Posegraph.Backend;
using Posegraph.Lighting;
using Posegraph.UI;
using SkiaSharp;

namespace UiPreview;

/// <summary>
/// 教程网站的短动画（clip-*）：按脚本移动鼠标、逐帧画真实窗口，直接喂给 ffmpeg 压成静音 mp4，另存一张 webp 封面。
/// 环境变量 CLIP_FFMPEG 是 ffmpeg 路径；CLIP_STILL=1 只存每段的第一帧和最后一帧（PNG，找坐标用）。
/// 坐标都按缩放 1 写，实际乘界面缩放。
/// </summary>
public static class ClipScenes
{
    private const int Fps = 30;
    private const int LastFrame = int.MaxValue;   // 封面用最后一帧
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static bool Still => Environment.GetEnvironmentVariable("CLIP_STILL") == "1";

    /// <summary>录一段：rect 是裁切范围（屏幕像素），每次 Step 画一帧。</summary>
    private sealed class Clip : IDisposable
    {
        private readonly string _path;
        private readonly Action _draw;
        private readonly Func<(Vector2 Min, Vector2 Max)> _rect;
        private readonly bool _cursor;
        private readonly Func<bool>? _busy;
        private readonly int _posterFrame;
        private SKRectI _crop;
        private Process? _ffmpeg;
        private byte[] _last = [];
        private int _frames;
        public Vector2 Mouse;
        /// <summary>鼠标旁边写着的按键（比如按住 Shift 时），空着不写。</summary>
        public string Key = "";

        public Clip(string path, Action draw, Func<(Vector2, Vector2)> rect, bool cursor = true, Func<bool>? busy = null, int posterFrame = 0)
            => (_path, _draw, _rect, _cursor, _busy, _posterFrame) = (path, draw, rect, cursor, busy, posterFrame);

        private void Cursor()
        {
            if (!_cursor) return;
            var s = Host.Current.Scale;
            var dl = ImGui.GetForegroundDrawList();
            if (Host.Current.MouseDown[0])
                dl.AddCircle(Mouse, 15 * s, ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 0.95f)), 32, 2.5f * s);
            Vector2 P(float x, float y) => Mouse + new Vector2(x, y) * s;
            dl.AddTriangleFilled(P(0, 0), P(0, 19), P(13.5f, 13.5f), 0xFF000000);
            dl.AddTriangleFilled(P(1.5f, 3.5f), P(1.5f, 15.5f), P(10.3f, 12.2f), 0xFFFFFFFF);
            if (Key.Length == 0) return;
            var size = ImGui.CalcTextSize(Key);
            var at = P(18, 14);
            dl.AddRectFilled(at, at + size + new Vector2(14, 8) * s, 0xFFF0F0F0, 5 * s);
            dl.AddText(at + new Vector2(7, 4) * s, 0xFF181210, Key);
        }

        public void Step()
        {
            Interlocked.Exchange(ref _pending, null)?.Invoke();
            var host = Host.Current;
            host.MousePos = _cursor ? Mouse : new Vector2(-1000, -1000);
            // 后端算完再截这一帧，画面跟着鼠标走
            var data = host.Frame(() => { _draw(); Cursor(); });
            if (_busy is not null)
            {
                var until = DateTime.UtcNow.AddSeconds(3);
                while (_busy() && DateTime.UtcNow < until) Thread.Sleep(2);
                data = host.Frame(() => { _draw(); Cursor(); });
            }
            if (_frames == 0)
            {
                var (min, max) = _rect();
                _crop = new SKRectI((int)min.X, (int)min.Y, (int)min.X + ((int)(max.X - min.X) & ~1), (int)min.Y + ((int)(max.Y - min.Y) & ~1));
            }
            using var full = host.Snapshot(data, new SKColor(38, 44, 52));
            using var image = full.Subset(_crop);
            var pixels = new byte[_crop.Width * _crop.Height * 4];
            unsafe
            {
                fixed (byte* p = pixels)
                    image.ReadPixels(new SKImageInfo(_crop.Width, _crop.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), (nint)p, _crop.Width * 4, 0, 0);
            }
            if (_frames == _posterFrame) Save(image);
            if (!Still)
            {
                _ffmpeg ??= Start();
                _ffmpeg.StandardInput.BaseStream.Write(pixels);
            }
            _last = pixels;
            _frames++;
            Interlocked.Increment(ref _tick);
        }

        private void Save(SKImage image)
        {
            using var data = image.Encode(Still ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Webp, 82);
            File.WriteAllBytes(Still ? _path : Path.ChangeExtension(_path, ".webp"), data.ToArray());
        }

        private Process Start()
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("CLIP_FFMPEG")!) { RedirectStandardInput = true, UseShellExecute = false };
            foreach (var a in new[] { "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{_crop.Width}x{_crop.Height}", "-r", $"{Fps}", "-i", "-",
                                      "-c:v", "libx264", "-preset", "slow", "-crf", "23", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-an", Path.ChangeExtension(_path, ".mp4") })
                info.ArgumentList.Add(a);
            return Process.Start(info)!;
        }

        public void Hold(float seconds) { for (var i = 0; i < seconds * Fps; i++) Step(); }

        /// <summary>鼠标缓动到 to。</summary>
        public void Move(Vector2 to, float seconds)
        {
            var from = Mouse;
            var n = Math.Max(1, (int)(seconds * Fps));
            for (var i = 1; i <= n; i++)
            {
                var t = i / (float)n;
                Mouse = Vector2.Lerp(from, to, t * t * (3 - 2 * t));
                Step();
            }
        }

        public void Down() { Host.Current.MouseDown[0] = true; Step(); }
        public void Up() { Host.Current.MouseDown[0] = false; Step(); }
        public void Click() { Down(); Hold(0.1f); Up(); }

        public void RightClick()
        {
            Host.Current.MouseDown[1] = true;
            Hold(0.1f);
            Host.Current.MouseDown[1] = false;
            Step();
        }

        /// <summary>等后端真的算完，最多录 seconds 秒；等待的部分加速一倍播。</summary>
        public void Until(Func<bool> done, float seconds)
        {
            for (var i = 0; i < seconds * Fps && !done(); i++) { Step(); Thread.Sleep(2000 / Fps); }
        }

        public void Dispose()
        {
            Host.Current.MouseDown[0] = false;
            if (_posterFrame == LastFrame && _last.Length > 0)
            {
                using var image = SKImage.FromPixelCopy(new SKImageInfo(_crop.Width, _crop.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), _last, _crop.Width * 4);
                Save(image);
            }
            if (_ffmpeg is not null)
            {
                _ffmpeg.StandardInput.Close();
                _ffmpeg.WaitForExit();
            }
            Console.Error.WriteLine($"[clip] {Path.GetFileNameWithoutExtension(_path)} {_crop.Width}x{_crop.Height} {_frames} 帧 {_frames / (float)Fps:F2} 秒");
        }
    }

    private static Func<(Vector2, Vector2)> Windows(params string[] names) => () =>
    {
        var r = names.Select(Host.WindowRect).OfType<(Vector2 Pos, Vector2 Size)>().ToList();
        var m = new Vector2(10 * Host.Current.Scale);
        return (Vector2.Max(Vector2.Zero, new Vector2(r.Min(x => x.Pos.X), r.Min(x => x.Pos.Y)) - m),
                Vector2.Min(Host.Current.DisplaySize, new Vector2(r.Max(x => x.Pos.X + x.Size.X), r.Max(x => x.Pos.Y + x.Size.Y)) + m));
    };

    public static void Register(Dictionary<string, Action<App, string>> scenes)
    {
        // 编辑器教程里的示意动画：时长正好一个周期，首尾接得上
        foreach (var (name, page, seconds) in new[] { ("editor-drag", 1, 2 * MathF.PI / 1.6f), ("editor-rotate", 2, 2 * MathF.PI / 1.4f),
                                                      ("editor-angles", 4, 2 * MathF.PI / 1.2f), ("editor-snap", 6, 4f) })
            scenes["clip-" + name] = (app, path) =>
            {
                var w = new EditorTutorialWindow(app.Config, Services.PluginInterface(() => []));
                w.Show(false);
                App.Set(w, "_page", page);
                void Draw() => Host.DrawWindow(w);
                ImGui.GetIO().DeltaTime = 1f / Fps;
                Host.Current.MousePos = new Vector2(-1000, -1000);
                for (var i = 0; i < 4; i++) Host.Current.Frame(Draw);
                // 示意图：窗口里页码那一行下面，高 260
                (Vector2, Vector2) Picture()
                {
                    var (pos, size) = Host.WindowRect(w.WindowName)!.Value;
                    var s = Host.Current.Scale;
                    var top = float.Parse(Environment.GetEnvironmentVariable("CLIP_TOP") ?? "57.5") * s;
                    return (pos + new Vector2(8 * s, top), pos + new Vector2(size.X - 8 * s, top + 260 * s));
                }
                while (page == 6 && ImGui.GetTime() % 4 > 1.5 / Fps) Host.Current.Frame(Draw);   // 「贴上去」从第 1 步开始
                using var clip = new Clip(path, Draw, Picture, cursor: false, posterFrame: page == 6 ? 100 : 30);
                for (var i = 0; i < (int)MathF.Round(seconds * Fps); i++) clip.Step();
            };

        // 3D 页：转视角看侧面 → 点右臂 → 拖旋转环
        scenes["clip-joint"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(20, 20);
            app.Main.Size = new Vector2(520, 560);
            app.Main.SizeCondition = ImGuiCond.Always;
            void Draw() => Host.DrawWindow(app.Main);
            Demo.Open(app, Demo.Image("arms-open"), Draw);
            var view = App.Get<Scene3D>(app.Main, "_stickView");
            (view.Yaw, view.Pitch, view.Distance) = (0f, 0.12f, 2.7f);
            app.SelectTab(1);
            ImGui.GetIO().DeltaTime = 1f / Fps;
            for (var i = 0; i < 10; i++) { Host.Current.Frame(Draw); Thread.Sleep(50); }
            Vector2 Joint(string name)
            {
                var j = App.Get<RetargetResult>(app.Main, "_result").Stick!.Joints.First(x => x.Name == name).Pos;
                return view.Project(new Vector3(j[0], j[1], j[2]))!.Value;
            }
            const string bone = "j_ude_a_r";
            using var clip = new Clip(path, Draw, Windows(app.Main.WindowName), busy: () => App.Get<bool>(app.Main, "_rtBusy"), posterFrame: 130);
            var c = view.Origin + view.Size / 2;
            clip.Mouse = c + new Vector2(0.25f, 0.3f) * view.Size;
            clip.Hold(0.4f);
            clip.Down();
            clip.Move(clip.Mouse - new Vector2(75, 0), 1.0f);
            clip.Move(clip.Mouse + new Vector2(110, 0), 1.1f);
            clip.Up();
            clip.Move(Joint(bone), 0.6f);
            clip.Click();
            clip.Hold(0.3f);
            // 绕前后轴（蓝环）抓最好拖的那一点，沿切线拖过去再拖回来
            var (p, tangent) = Ring(app, view, bone, 2);
            clip.Move(p, 0.5f);
            clip.Down();
            var dir = Vector2.Normalize(tangent);
            clip.Move(p + dir * 85 * Host.Current.Scale, 1.0f);
            clip.Hold(0.2f);
            clip.Move(p, 0.9f);
            clip.Up();
            clip.Hold(0.5f);
        };

        // 灯光：依次点几套方案，右边 3D 布光里的灯跟着换
        scenes["clip-light-rigs"] = (app, path) =>
        {
            void Draw() { Host.DrawWindow(app.LightingWindow); Host.DrawWindow(app.LightingScene); }
            SetupLighting(app, 0, 600);
            for (var i = 0; i < 12; i++) Host.Current.Frame(Draw);
            var s = Host.Current.Scale;
            var at = new Vector2(20, 20);
            using var clip = new Clip(path, Draw, Windows(app.LightingWindow.WindowName, app.LightingScene.WindowName), posterFrame: 60);
            clip.Mouse = at + new Vector2(300, 330) * s;
            clip.Hold(0.4f);
            void Go(Vector2 to, float wait)
            {
                clip.Move(to, 0.55f);
                clip.Click();
                clip.Hold(wait);
            }
            Go(CardAt[1], 0.8f);
            Go(CardAt[3], 0.8f);
            CardAt.Clear();
            Go(at + Env("CLIP_TAB", new Vector2(66, 76)) * s, 0.3f);   // 「电影感」页签（英文工具栏多一行，坐标另给）
            Go(CardAt[1], 0.8f);
            Go(CardAt[3], 0.8f);
            Go(CardAt[6], 0.9f);
        };

        // 3D 布光：拖主光绕着脸转，右上角的小球跟着变
        scenes["clip-light-drag"] = (app, path) =>
        {
            void Draw() { Host.DrawWindow(app.LightingWindow); Host.DrawWindow(app.LightingScene); }
            SetupLighting(app, 0, 600);
            for (var i = 0; i < 12; i++) Host.Current.Frame(Draw);
            var view = App.Get<Scene3D>(App.Get<object>(app.LightingScene, "_scene"), "_view");
            Vector2 Light() => view.Project(app.Lighting.StateOf(0)!.Position)!.Value;
            using var clip = new Clip(path, Draw, () =>
            {
                var (pos, size) = Host.WindowRect(app.LightingScene.WindowName)!.Value;
                return (pos, pos + size);
            }, posterFrame: 45);
            var from = Light();
            clip.Mouse = from + new Vector2(60, 90) * Host.Current.Scale;
            clip.Hold(0.3f);
            clip.Move(from, 0.5f);
            clip.Down();
            var c = view.Origin + view.Size / 2;
            foreach (var to in new[] { c + new Vector2(0.02f, -0.3f) * view.Size, c + new Vector2(-0.3f, -0.08f) * view.Size, c + new Vector2(0.05f, 0.22f) * view.Size, from })
                clip.Move(to, 1.1f);
            clip.Up();
            clip.Hold(0.4f);
        };

        // 摆出第一个姿势：从图库拖一张图进来 → 识别 → 两条骨架线 → 应用
        scenes["clip-first-pose"] = (app, path) =>
        {
            var draw = MainAndLibrary(app, new Vector2(440, 500), MainWindow.Page.Recognize);
            app.SelectTab(0);
            app.Main.LibraryDragged = () => app.Library.DraggedImages.ToArray();
            using var clip = new Clip(path, draw, Windows(app.Main.WindowName, app.Library.WindowName), posterFrame: LastFrame);
            clip.Mouse = At("CLIP_FROM", new(1000, 640));
            clip.Hold(0.4f);
            Drag(clip, TileAt["lean-wall"], At("CLIP_DROP", new(390, 390)));
            bool Busy() => App.Get<bool>(app.Main, "_recognizing") || App.Get<bool>(app.Main, "_rtBusy") || App.Get<object?>(app.Main, "_result") is null;
            clip.Until(() => !Busy(), 6);
            clip.Hold(1.2f);
            clip.Move(At("CLIP_APPLY", new(118, 706)), 0.7f);
            clip.Click();
            clip.Hold(1.5f);
        };

        // 图库：点一张、按住 Shift 点另一张，中间的一起选上 → 右键「识别」→ 识别过的右上角出现绿勾
        scenes["clip-library"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Library.IsOpen = true;
            app.Library.Position = new Vector2(20, 20);
            app.Library.Size = new Vector2(660, 420);
            app.Library.SizeCondition = ImGuiCond.Always;
            void Draw() { app.Main.PollBackendIfHidden(); Host.DrawWindow(app.Library); }
            for (var i = 0; i < 60; i++) { Host.Current.Frame(Draw); Thread.Sleep(60); }
            ImGui.GetIO().DeltaTime = 1f / Fps;
            using var clip = new Clip(path, Draw, Windows(app.Library.WindowName), posterFrame: LastFrame);
            clip.Mouse = At("CLIP_FROM", new(700, 560));
            clip.Hold(0.3f);
            clip.Move(TileAt["lean-wall"], 0.6f);
            clip.Click();
            clip.Hold(0.2f);
            clip.Key = "Shift";
            clip.Move(TileAt["arms-open"], 0.6f);
            ImGui.GetIO().AddKeyEvent(ImGuiKey.ModShift, true);
            clip.Click();
            ImGui.GetIO().AddKeyEvent(ImGuiKey.ModShift, false);
            clip.Key = "";
            clip.Hold(0.3f);
            clip.RightClick();
            clip.Hold(0.4f);
            clip.Move(clip.Mouse + Env("CLIP_MENU", new(60, 20)) * Host.Current.Scale, 0.5f);
            clip.Hold(0.2f);
            clip.Click();
            clip.Move(At("CLIP_FROM", new(700, 560)), 0.6f);
            clip.Until(() => !app.Main.Recognition.Busy, 12);
            clip.Hold(1.2f);
        };

        // 角色列表：从图库把图拖到两个角色的格子里，再点「全部应用」
        scenes["clip-split"] = (app, path) =>
        {
            var draw = MainAndLibrary(app, new Vector2(440, 420), MainWindow.Page.Characters);
            using var clip = new Clip(path, draw, Windows(app.Main.WindowName, app.Library.WindowName), posterFrame: 78);
            clip.Mouse = At("CLIP_FROM", new(1000, 560));
            clip.Hold(0.4f);
            Drag(clip, TileAt["lean-wall"], SlotAt[Demo.Actors[0].Index]);
            Drag(clip, TileAt["arms-open"], SlotAt[Demo.Actors[1].Index]);
            clip.Move(At("CLIP_ALL", new(185, 572)), 0.6f);
            clip.Click();
            clip.Hold(2.6f);
        };

        // 灯光选颜色：点常用色，小球和 3D 布光里的光跟着变
        scenes["clip-light-color"] = (app, path) =>
        {
            void Draw() { Host.DrawWindow(app.LightingWindow); Host.DrawWindow(app.LightingScene); }
            SetupLighting(app, LightRigs.Builtin.ToList().FindIndex(r => r.Id == "neon"), 600);
            App.Set(app.LightingWindow, "_openSelected", true);
            for (var i = 0; i < 12; i++) Host.Current.Frame(Draw);
            using var clip = new Clip(path, Draw, Windows(app.LightingWindow.WindowName, app.LightingScene.WindowName), posterFrame: 50);
            clip.Mouse = At("CLIP_FROM", new(420, 420));
            clip.Hold(0.4f);
            var first = At("CLIP_SWATCH", new(303, 751));
            foreach (var i in new[] { 1, 3, 4, 5, 0 })
            {
                clip.Move(first + new Vector2(Env("CLIP_STEP", new(30, 0)).X * i * Host.Current.Scale, 0), 0.45f);
                clip.Click();
                clip.Hold(0.6f);
            }
        };

        // 看提示：3D 页有红点 → 提示页点一下建议 → 警告没了，回 3D 页红点也没了
        scenes["clip-hints"] = (app, path) =>
        {
            App.FakeActors = Demo.Actors;
            app.Gposing = true;
            app.Main.IsOpen = true;
            app.Main.Position = new Vector2(20, 20);
            app.Main.Size = new Vector2(460, 480);
            app.Main.SizeCondition = ImGuiCond.Always;
            app.Main.ShowPage(MainWindow.Page.Recognize);
            void Draw() => Host.DrawWindow(app.Main);
            Demo.WaitBackend(app, Draw);
            Demo.Open(app, Demo.Image("lean-wall"), Draw);
            app.SelectTab(1);
            for (var i = 0; i < 20; i++) { Host.Current.Frame(Draw); Thread.Sleep(50); }
            ImGui.GetIO().DeltaTime = 1f / Fps;
            FakeApply = true;
            using var clip = new Clip(path, Draw, Windows(app.Main.WindowName), posterFrame: 65);
            clip.Mouse = At("CLIP_FROM", new(520, 600));
            clip.Hold(0.9f);
            clip.Move(At("CLIP_HINTS", new(300, 160)), 0.6f);
            clip.Click();
            clip.Hold(0.9f);
            clip.Move(At("CLIP_FIX", new(180, 300)), 0.6f);
            clip.Hold(0.2f);
            clip.Click();
            clip.Until(() => !App.Get<bool>(app.Main, "_rtBusy"), 4);
            clip.Hold(1.0f);
            clip.Move(At("CLIP_3D", new(175, 160)), 0.6f);
            clip.Click();
            clip.Hold(1.4f);
        };

        // 遮罩片叠两层：挑一张树影叠到窗格上 → 拖蓝框 → 下拉里试混合模式。GOBO_CUSTOM_DIR 里放两张图：主图、叠加图（按文件名排序）
        scenes["clip-gobo-layers"] = (app, path) =>
        {
            SetupLighting(app, 0, 560);
            var custom = app.Lighting.Custom!;
            var files = custom.List();
            var main = files.First(f => f.StartsWith('窗') || f.StartsWith("Window"));
            var lights = app.Lighting.Lights.ToList();
            lights[0] = lights[0] with { Gobo = CustomGobos.IdOf(main), GoboFx = new GoboFx(Position: 0.5f, Size: 0.6f, Blur: 0.05f) };
            SetLights(app, LightRigs.Builtin[0], lights);
            app.Lighting.SelectedLight = 0;
            var w = app.Gobos;
            w.IsOpen = true;
            w.AdjustPage = true;
            w.OnOpen();
            App.Set(w, "_flatPreview", true);
            App.Set(w, "_pickOverlay", true);
            var page = typeof(GoboWindow).GetNestedType("Page", BindingFlags.NonPublic)!;
            typeof(GoboWindow).GetField("_jumpPage", Private)!.SetValue(w, Enum.ToObject(page, 1));
            w.Position = new Vector2(20, 20);
            w.Size = new Vector2(700, 500);
            w.SizeCondition = ImGuiCond.Always;
            void Draw() => Host.DrawWindow(w);
            for (var i = 0; i < 40; i++) { Host.Current.Frame(Draw); Thread.Sleep(30); }
            ImGui.GetIO().DeltaTime = 1f / Fps;
            using var clip = new Clip(path, Draw, Windows(w.WindowName),
                                      busy: () => custom.Pending(app.Lighting.GoboRefOf(0)!), posterFrame: 150);
            clip.Mouse = At("CLIP_FROM", new(700, 640));
            clip.Hold(0.5f);
            clip.Move(At("CLIP_PICK", new(470, 431)), 0.6f);
            clip.Click();
            clip.Hold(0.5f);
            clip.Move(At("CLIP_LEAVES", new(180, 436)), 0.6f);
            clip.Hold(0.2f);
            clip.Click();
            clip.Hold(0.8f);
            var pad = At("CLIP_PAD", new(183, 354));
            clip.Move(pad, 0.6f);
            clip.Down();
            clip.Move(pad + new Vector2(50, 35), 0.8f);
            clip.Move(pad + new Vector2(20, -20), 0.7f);
            clip.Up();
            clip.Hold(0.2f);
            clip.Move(At("CLIP_COMBO", new(530, 246)), 0.6f);
            clip.Click();
            clip.Hold(0.3f);
            var first = At("CLIP_BLEND", new(480, 324));
            foreach (var y in (Environment.GetEnvironmentVariable("CLIP_BLENDS") ?? "162,355,0").Split(','))
            {
                clip.Move(first + new Vector2(0, float.Parse(y)), 0.45f);
                clip.Hold(0.6f);
            }
            clip.Click();
            clip.Move(At("CLIP_FROM", new(700, 640)), 0.6f);
            clip.Hold(0.9f);
        };

        // 转换为 idle：拖「转身」「前后」，青色的身体跟着动，再「位置归零」
        scenes["clip-idle"] = (app, path) =>
        {
            var w = IdleDemo.Setup(app);
            App.Set(w, "_rotationDeg", Vector3.Zero);
            w.Position = new Vector2(20, 20);
            w.Size = new Vector2(820, 640);
            w.SizeCondition = ImGuiCond.Always;
            void Draw() => Host.DrawWindow(w);
            for (var i = 0; i < 8; i++) Host.Current.Frame(Draw);
            ImGui.GetIO().DeltaTime = 1f / Fps;
            using var clip = new Clip(path, Draw, Windows(w.WindowName), posterFrame: 70);
            clip.Mouse = At("CLIP_FROM", new(900, 500));
            clip.Hold(0.4f);
            var en = Posegraph.Loc.T("提示") != "提示";
            foreach (var (name, at, dx) in new[] { ("CLIP_TURN", new Vector2(998, 770), en ? 20f : 35f), ("CLIP_FORWARD", new Vector2(652, 724), en ? -20f : -32f) })
            {
                var p = At(name, at);
                clip.Move(p, 0.6f);
                clip.Down();
                clip.Move(p + new Vector2(dx, 0), 1.0f);
                clip.Hold(0.15f);
                clip.Up();
                clip.Hold(0.4f);
            }
            clip.Move(At("CLIP_RESET", new(585, 861)), 0.7f);
            clip.Click();
            clip.Hold(0.8f);
        };

        // 遮罩片：平面预览里拖图案、滚轮改大小、拖旋转
        scenes["clip-gobo"] = (app, path) =>
        {
            SetupLighting(app, 0, 560);
            var custom = app.Lighting.Custom!;
            var lights = app.Lighting.Lights.ToList();
            lights[0] = lights[0] with { Gobo = CustomGobos.IdOf(custom.List().First()), GoboFx = new GoboFx(Position: 0.5f, Size: 0.5f, Blur: 0.05f) };
            SetLights(app, LightRigs.Builtin[0], lights);
            app.Lighting.SelectedLight = 0;
            var w = app.Gobos;
            w.IsOpen = true;
            w.AdjustPage = true;
            App.Set(w, "_flatPreview", true);
            w.Position = new Vector2(20, 20);
            w.Size = new Vector2(620, 500);
            w.SizeCondition = ImGuiCond.Always;
            void Draw() => Host.DrawWindow(w);
            for (var i = 0; i < 40; i++) { Host.Current.Frame(Draw); Thread.Sleep(30); }
            var s = Host.Current.Scale;
            var at = new Vector2(20, 20);
            using var clip = new Clip(path, Draw, Windows(w.WindowName),
                                      busy: () => custom.Pending(app.Lighting.GoboRefOf(0)!), posterFrame: 40);
            var pad = at + GoboPad * s;
            clip.Mouse = pad + new Vector2(60, 90) * s;
            clip.Hold(0.3f);
            clip.Move(pad, 0.5f);
            clip.Down();
            clip.Move(pad + new Vector2(45, -30) * s, 0.7f);
            clip.Move(pad + new Vector2(-40, 25) * s, 0.9f);
            clip.Move(pad, 0.7f);
            clip.Up();
            for (var i = 0; i < 24; i++) { Host.Current.MouseWheel = i < 12 ? 0.5f : -0.5f; clip.Step(); }
            clip.Move(at + GoboRoll * s, 0.7f);
            clip.Down();
            clip.Move(at + (GoboRoll + new Vector2(60, 0)) * s, 0.9f);
            clip.Hold(0.2f);
            clip.Move(at + GoboRoll * s, 0.9f);
            clip.Up();
            clip.Hold(0.3f);
        };
    }

    private static Vector2 Env(string name, Vector2 fallback)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && v.Split(',') is [var x, var y] ? new Vector2(float.Parse(x), float.Parse(y)) : fallback;
    /// <summary>现在画出来的方案卡片：第几张 → 中心的屏幕位置。</summary>
    private static readonly Dictionary<int, Vector2> CardAt = new();

    [HarmonyPatch(typeof(LightingWindow), "DrawRigCard")]
    internal static class CardPatch
    {
        private static void Prefix(int i, Vector2 size) => CardAt[i] = ImGui.GetCursorScreenPos() + size * 0.6f;
    }
    private static Vector2 GoboPad => Env("CLIP_GOBO_PAD", new Vector2(113, 226));
    private static Vector2 GoboRoll => Env("CLIP_GOBO_ROLL", new Vector2(383, 269));

    /// <summary>录像里的坐标：封面图上的像素（窗口都从 (20,20) 开始，四周留 10）。</summary>
    private static Vector2 At(string env, Vector2 v) => new Vector2(20) - new Vector2(10 * Host.Current.Scale) + Env(env, v);

    /// <summary>左边主窗口、右边图库，画到缩略图都出来。</summary>
    private static Action MainAndLibrary(App app, Vector2 main, MainWindow.Page page)
    {
        App.FakeActors = Demo.Actors;
        app.Gposing = true;
        app.Main.IsOpen = true;
        app.Main.Position = new Vector2(20, 20);
        app.Main.Size = main;
        app.Main.SizeCondition = ImGuiCond.Always;
        app.Main.ShowPage(page);
        app.Library.IsOpen = true;
        app.Library.Position = new Vector2(20 + (main.X + 10) * Host.Current.Scale, 20);
        app.Library.Size = main with { X = 440 };
        app.Library.SizeCondition = ImGuiCond.Always;
        void Draw() { Host.DrawWindow(app.Main); Host.DrawWindow(app.Library); }
        Demo.WaitBackend(app, Draw);
        for (var i = 0; i < 60; i++) { Host.Current.Frame(Draw); Thread.Sleep(60); }
        ImGui.GetIO().DeltaTime = 1f / Fps;
        FakeApply = true;
        return Draw;
    }

    private static void Drag(Clip clip, Vector2 from, Vector2 to)
    {
        clip.Move(from, 0.6f);
        clip.Down();
        clip.Hold(0.15f);
        clip.Move(to, 1.0f);
        clip.Hold(0.2f);
        clip.Up();
        clip.Hold(0.4f);
    }

    /// <summary>现在画出来的图库格子（文件名 → 中心）和角色格子（编号 → 中心）。</summary>
    private static readonly Dictionary<string, Vector2> TileAt = new();
    private static readonly Dictionary<int, Vector2> SlotAt = new();

    [HarmonyPatch(typeof(LibraryWindow), "DrawTile")]
    internal static class TilePatch
    {
        private static void Prefix(string[] entries, int index, float tile)
            => TileAt[Path.GetFileNameWithoutExtension(entries[index])] = ImGui.GetCursorScreenPos() + new Vector2(tile / 2);
    }

    [HarmonyPatch(typeof(SplitWindow), "DrawRow")]
    internal static class RowPatch
    {
        private static void Prefix(int index) => SlotAt[index] = ImGui.GetCursorScreenPos() + new Vector2(28 * Host.Current.Scale);
    }

    /// <summary>录像时没有游戏角色：点「应用」只等一会儿就当成功，界面照插件自己的流程走。</summary>
    internal static bool FakeApply;
    private static int _tick;

    [HarmonyPatch(typeof(MainWindow), "PushAsync")]
    internal static class PushPatch
    {
        private static bool Prefix(MainWindow __instance, ref Task __result)
        {
            if (!FakeApply) return true;
            typeof(MainWindow).GetMethod("SetStatus", Private)!.Invoke(__instance, [Posegraph.Loc.T("已应用到角色"), PosegraphTheme.Green]);
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(MainWindow), nameof(MainWindow.ApplyToActorAsync))]
    internal static class ApplyActorPatch
    {
        private static bool Prefix(ref Task<string?> __result)
        {
            if (!FakeApply) return true;
            __result = Wait();
            return false;
        }

        private static async Task<string?> Wait()
        {
            var until = Volatile.Read(ref _tick) + 20;
            while (Volatile.Read(ref _tick) < until) await Task.Delay(1);
            return null;
        }
    }

    private static (Vector2 Point, Vector2 Tangent) Ring(App app, Scene3D view, string bone, int axis)
    {
        var t = typeof(MainWindow);
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var j = App.Get<RetargetResult>(app.Main, "_result").Stick!.Joints.First(x => x.Name == bone).Pos;
        var c = new Vector3(j[0], j[1], j[2]);
        var r = 55f * Host.Current.Scale / view.PixelsPerMeter(c);
        var point = t.GetMethod("RingPoint", flags)!;
        var hit = t.GetMethod("HitRing", flags)!;
        (Vector2, Vector2) best = default;
        var bestY = float.MaxValue;
        for (var k = 0; k < 48; k++)
        {
            var p = (Vector3)point.Invoke(null, [c, r, axis, k])!;
            var s = view.Project(p)!.Value;
            if (hit.Invoke(null, [c, r, s, (Func<Vector3, Vector2>)(x => view.Project(x)!.Value), (Func<Vector3, float>)(x => -view.Depth(x))]) is not ValueTuple<int, Vector2> h || h.Item1 != axis) continue;
            if (s.Y >= bestY) continue;
            (best, bestY) = ((s, h.Item2), s.Y);
        }
        return best;
    }

    private static void SetLights(App app, LightRig rig, List<LightSpec> lights)
    {
        var svc = typeof(LightingService);
        svc.GetProperty("Active")!.SetValue(app.Lighting, rig);
        svc.GetProperty("Lights")!.SetValue(app.Lighting, lights);
        svc.GetMethod("Rebuild", Private)!.Invoke(app.Lighting, null);
    }

    private static void SetupLighting(App app, int rig, float height)
    {
        app.Gposing = false;      // 服务不去碰游戏里的灯，只算位置
        app.UiGposing = true;     // 窗口按「在 GPose 里」显示
        ImGui.GetIO().DeltaTime = 1f / Fps;
        var face = new Vector3(0, 1.55f, 0);
        var svc = typeof(LightingService);
        svc.GetField("_people", Private)!.SetValue(app.Lighting, new List<Subject> { new(face, Vector3.UnitZ, Vector3.UnitY, 1f) });
        svc.GetField("_body", Private)!.SetValue(app.Lighting, OverlayScenes.FakeBody());
        SetLights(app, LightRigs.Builtin[rig], LightRigs.Builtin[rig].Lights.ToList());
        app.Lighting.SelectedLight = 0;
        app.LightingWindow.IsOpen = true;
        app.LightingWindow.Position = new Vector2(20, 20);
        app.LightingWindow.Size = new Vector2(470, height);
        app.LightingWindow.SizeCondition = ImGuiCond.Always;
        app.LightingScene.IsOpen = true;
        app.LightingScene.Size = new Vector2(400, height);
        app.LightingScene.SizeCondition = ImGuiCond.Always;
    }

    /// <summary>离线点方案卡片：没有角色可读，直接换灯、重算位置。</summary>
    [HarmonyPatch(typeof(LightingService), nameof(LightingService.ApplyAsync))]
    internal static class ApplyPatch
    {
        private static bool Prefix(LightingService __instance, LightRig rig, ref Task<string?> __result)
        {
            if (_app is null) return true;
            // 这里在后台线程：留到两帧之间再换，不然界面画到一半灯的列表变了会越界
            var app = _app;
            _pending = () => SetLights(app, rig, rig.Lights.ToList());
            __result = Task.FromResult<string?>(null);
            return false;
        }
    }

    internal static App? _app;
    private static Action? _pending;
}
