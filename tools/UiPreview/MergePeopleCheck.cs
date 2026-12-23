using System.Reflection;
using Posegraph.Backend;
using Posegraph.Library;
using Posegraph.UI;

namespace UiPreview;

/// <summary>
/// 合并模式里各人的修正分开存（场景 bench-people，不需要后端、不截图）：在临时图库里走一遍真实的主窗口代码——
/// 改两个人、点「保存修正」、重新打开、旧存档、删人、换图后才收到编辑器的改动。有一项不对就抛异常。
/// </summary>
public static class MergePeopleCheck
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private static readonly Type Main = typeof(MainWindow);

    private static object? Call(MainWindow main, string name, params object?[] args)
        => Main.GetMethods(Any).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(main, args);

    public static void Run(App app)
    {
        var main = app.Main;
        var dir = Path.Combine(Path.GetTempPath(), "posegraph-people-check-" + Guid.NewGuid().ToString("N")[..8]);
        var field = typeof(ImageLibrary).GetField("<CacheDir>k__BackingField", Any)!;
        var before = field.GetValue(main.Library);
        field.SetValue(main.Library, dir);
        var failures = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
            if (!ok) failures++;
        }
        try
        {
            var stateType = Main.GetNestedType("PaintState", BindingFlags.NonPublic)!;
            const string path = @"C:\图\双人.jpg";
            List<MainWindow.MergePerson> Open(string sha, int count)
            {
                var people = (List<MainWindow.MergePerson>)Call(main, "LoadPeople", sha, count)!;
                var doc = new MaskDocument(8, 8, new byte[8 * 8 * 3], count);
                App.Set(main, "_paint", Activator.CreateInstance(stateType, path, sha, doc, people));
                App.Set(main, "_imagePath", path);
                App.Set(main, "_imageSha1", sha);
                App.Set(main, "_mergeSession", true);
                App.Set(main, "_mergePreset", "photo");
                App.Set(main, "_person", 0);
                for (var i = 0; i < count; i++) people[i].Human = i;
                Call(main, "ShowParamsOf", people[0]);
                return people;
            }
            void Edit(float x) => App.Get<RetargetParams>(main, "_params").RootOffset = [x, 0, 0];
            float Shown() => App.Get<RetargetParams>(main, "_params").RootOffset[0];
            void Switch(int human)
            {
                Call(main, "StorePersonParams");
                App.Set(main, "_person", human);
                Call(main, "ShowParamsOf", main.People[human]);
            }
            bool Unsaved() => (bool)Call(main, "HasUnsavedChanges")!;
            float?[] Stored(string sha) => [.. main.Library.ReadPeople(sha)!.People.Select(p => p?.Params.RootOffset[0])];

            // 各改各的，一次保存全部存好
            var people = Open("A", 3);
            Check(!Unsaved(), "刚打开：没有未保存的调整");
            Edit(1);
            Switch(1);
            Check(Shown() == 0, "切到第 2 个人：显示他自己的（没调过）");
            Check(Unsaved(), "第 1 个人没存：提示有未保存的");
            Edit(2);
            Call(main, "SaveFix", "A");
            Check(Stored("A") is [1f, 2f, null], "点一次保存：第 1、2 个人各存各的，第 3 个人没有");
            Check(main.Library.ReadCorrection("A") is null, "不写进单人模式那份");
            Check(!Unsaved(), "保存后没有未保存的");

            // 换图再打开
            App.Set(main, "_paint", null);
            people = Open("A", 3);
            Check(Shown() == 1 && people[1].Saved?.Params.RootOffset[0] == 2 && people[2].Saved is null, "重新打开：各人是各人的");
            Switch(2);
            Check(Shown() == 0, "没调过的第 3 个人还是默认值");

            // 删掉第 1 个人：后面的往前挪
            main.RemovePersonAt(0);
            Check(Stored("A") is [2f, null], "删掉第 1 个人：他的一起删，其余跟着编号挪");

            // 以前的存档：不分人的一份，大家都照旧用它，之后分开存
            main.Library.WriteCorrection("B", new SavedCorrection("photo", new RetargetParams { RootOffset = [7, 0, 0] }, DateTime.Now));
            Open("B", 2);
            Check(Shown() == 7 && !Unsaved(), "以前的存档：打开后和以前一样");
            Switch(1);
            Check(Shown() == 7, "以前的存档：第 2 个人也一样");
            Edit(8);
            Call(main, "SaveFix", "B");
            Check(Stored("B") is [7f, 8f] && main.Library.ReadCorrection("B")?.Params.RootOffset[0] == 7, "改第 2 个人再存：第 1 个人不变，旧的那份不动");

            // 已经换到别的图，前一张图里那个人的编辑结果才送回来
            var late = main.People[1];
            Open("C", 2);
            Call(main, "StoreFix", "B", late, "photo", new RetargetParams { RootOffset = [9, 0, 0] });
            Check(Stored("B") is [7f, 9f] && main.Library.ReadPeople("C") is null, "换图之后收到的编辑：写进原来那张图的第 2 个人");

            // 单人模式照旧存一份
            App.Set(main, "_mergeSession", false);
            App.Set(main, "_imageSha1", "D");
            Edit(5);
            Call(main, "SaveFix", "D");
            Check(main.Library.ReadCorrection("D")?.Params.RootOffset[0] == 5 && main.Library.ReadPeople("D") is null, "单人模式：还是存成这张图的一份");
        }
        finally
        {
            foreach (var name in new[] { "_paint", "_imagePath", "_imageSha1" }) App.Set(main, name, null);
            App.Set(main, "_mergeSession", false);
            field.SetValue(main.Library, before);
            try { Directory.Delete(dir, true); } catch { }
        }
        // 切换语言：窗口标题跟着换，### 后面的 ID 不变（位置、大小照旧），再切回来也对
        Dalamud.Interface.Windowing.IWindow[] windows = [app.Library, app.Split, app.Masks, app.Update, app.LightingWindow];
        var lang = typeof(Posegraph.Loc).GetProperty("Lang")!;
        var (was, titles) = (Posegraph.Loc.Lang, windows.Select(w => w.WindowName).ToArray());
        lang.SetValue(null, was == "en" ? "zh" : "en");
        Posegraph.Loc.Retitle(windows);
        Check(windows.Zip(titles).All(p => p.First.WindowName != p.Second && p.First.WindowName.Split("###")[1] == p.Second.Split("###")[1]),
              "切换语言：" + string.Join("  ", windows.Select(w => w.WindowName)));
        lang.SetValue(null, was);
        Posegraph.Loc.Retitle(windows);
        Check(windows.Select(w => w.WindowName).SequenceEqual(titles), "切回来：标题和原来一样");
        if (failures > 0) throw new InvalidOperationException($"{failures} 项失败");
        Console.WriteLine("全部通过");
    }
}
