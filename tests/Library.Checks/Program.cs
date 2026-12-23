// 图库索引（Posegraph/Library/ImageLibrary.cs）坏掉时的离线检查：不能把标签和收藏清空覆盖。全部在临时文件夹里跑。
// 先编译插件：dotnet build Posegraph/Posegraph.csproj -c Release；再 dotnet run --project tests/Library.Checks
using System.Reflection;
using Posegraph.Library;

var hooks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"XIVLauncherCN\addon\Hooks\dev");
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(hooks, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
Console.OutputEncoding = System.Text.Encoding.UTF8;
return Checks.All();

internal static class Checks
{
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
        if (!ok) _failures++;
    }

    public static int All()
    {
        var root = Path.Combine(Path.GetTempPath(), "posegraph-library-check-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var a = @"C:\图\a.jpg";
            var b = @"C:\图\b.jpg";
            (ImageLibrary Lib, string Index) New(string name, Action<string>? prepare = null)
            {
                var dir = Path.Combine(root, name);
                Directory.CreateDirectory(dir);
                prepare?.Invoke(Path.Combine(dir, "library.json"));
                var ctor = typeof(ImageLibrary).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string), typeof(string)])!;
                return ((ImageLibrary)ctor.Invoke([dir, dir]), Path.Combine(dir, "library.json"));
            }
            string[] Bad(string index) => Directory.GetFiles(Path.GetDirectoryName(index)!, "library.json.bad-*");

            var (lib, index) = New("正常");
            Check(lib.IndexProblem is null && !File.Exists(index), "第一次用：空图库，不报问题");
            lib.SetTags(a, ["坐姿"]);
            lib.SetFavorite(b, true);
            (lib, index) = New("正常");
            Check(lib.IndexProblem is null && lib.Meta(a)?.Tags[0] == "坐姿" && lib.Meta(b)?.Favorite == true, "重新打开：标签和收藏都在");

            var full = File.ReadAllBytes(index);
            var damaged = full[..(full.Length / 2)];
            File.WriteAllBytes(index, damaged);
            (lib, index) = New("正常");
            Check(lib.IndexProblem is { FromBackup: true } && lib.Meta(a)?.Tags[0] == "坐姿", "索引断了一半：从备份恢复，标签还在");
            Check(Bad(index).Length == 1 && File.ReadAllBytes(Bad(index)[0]).AsSpan().SequenceEqual(damaged), "坏的文件改名留底，内容没动");
            lib.SetFavorite(a, true);
            (lib, index) = New("正常");
            Check(lib.IndexProblem is null && lib.Meta(a) is { Favorite: true, Tags: ["坐姿"] }, "恢复后接着改、再打开：正常");

            (lib, index) = New("没有备份", p => File.WriteAllText(p, "{\"Images\":{\"c:"));
            Check(lib.IndexProblem is { FromBackup: false } && lib.Meta(a) is null, "索引坏了又没有备份：从空的开始，并报告");
            lib.SetFavorite(a, true);
            Check(Bad(index).Length == 1 && File.ReadAllText(Bad(index)[0]) == "{\"Images\":{\"c:", "没有备份时，原文件也留底，没有被盖掉");

            foreach (var (name, text) in new[] { ("空文件", ""), ("全是零", new string('\0', 64)), ("null", "null"), ("缺字段", "{\"Images\":null}") })
            {
                (lib, index) = New(name, p => File.WriteAllText(p, text));
                lib.SetFavorite(a, true);
                Check(lib.IndexProblem is not null && Bad(index).Length == 1 && lib.AllTags().Length == 0, $"索引是「{name}」：不崩溃，原文件留底");
            }

            (_, index) = New("占用");
            lib = New("占用").Lib;
            lib.SetFavorite(a, true);
            lib.SetFavorite(b, true);
            var before = File.ReadAllBytes(index);
            using (new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                lib = New("占用").Lib;
                lib.SetTags(a, ["新"]);
            }
            Check(File.ReadAllBytes(index).AsSpan().SequenceEqual(before), "索引一直被别的程序占着：不覆盖它");
            lib.SetTags(b, ["新"]);
            Check(Bad(index).Length == 1 && File.ReadAllBytes(Bad(index)[0]).AsSpan().SequenceEqual(before) && New("占用").Lib.Meta(a)?.Tags[0] == "新",
                  "放开以后：原文件留底，新改的存得进去");

            (_, index) = New("短占用");
            lib = New("短占用").Lib;
            lib.SetFavorite(a, true);
            var hold = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.None);
            _ = Task.Run(async () => { await Task.Delay(150); hold.Dispose(); });
            lib = New("短占用").Lib;
            Check(lib.IndexProblem is null && lib.Meta(a)?.Favorite == true, "索引只被占用一小会儿：等到读出来，不算损坏");

            // 移动文件夹：名字开头一样的别的文件夹可以放进去，自己的子文件夹不行
            var move = New("移动");
            var place = Path.GetDirectoryName(move.Index)!;
            string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([place, .. parts])).FullName;
            string pose = Dir("姿势"), pose2 = Dir("姿势2"), inner = Dir("姿势2", "里面");
            Check(move.Lib.Move([pose], pose2).Count == 0 && Directory.Exists(Path.Combine(pose2, "姿势")), "「姿势」能移进「姿势2」（以前误当成自己的子文件夹）");
            Check(move.Lib.Move([pose2], inner).Count == 1 && Directory.Exists(pose2), "不能移进自己的子文件夹");

            // 合并模式各人的修正：和单人模式那份互不相干，第几个人存在第几格
            var (people, _) = New("各人");
            const string sha = "ABC123";
            SavedCorrection Fix(float x) => new("photo", new Posegraph.Backend.RetargetParams { RootOffset = [x, 0, 0] }, DateTime.Now);
            Check(people.ReadPeople(sha) is null && !people.HasPeopleCorrection(sha), "各人的修正：没存过读出来是空");
            people.WritePeople(sha, new SavedPeople([null, null]));
            Check(people.ReadPeople(sha) is { People: [null, null] } && !people.HasPeopleCorrection(sha), "都没调整过：有记录，图库不显示有修正");
            people.WriteCorrection(sha, Fix(9));
            people.WritePeople(sha, new SavedPeople([null, Fix(2)]));
            people = New("各人").Lib;
            Check(people.ReadPeople(sha) is { People: [null, { } second] } && second.Params.RootOffset[0] == 2 && people.HasPeopleCorrection(sha), "第 2 个人的修正存在第 2 格");
            Check(people.ReadCorrection(sha)?.Params.RootOffset[0] == 9, "单人模式那份没被动过");
            people.WritePeople(sha, new SavedPeople([null, Fix(2)], new SavedRecognition("ABC123-m1", [1])));
            Check(New("各人").Lib.ReadPeople(sha) is { Recognized: { Key: "ABC123-m1", Layers: [1] } }, "识别结果在哪份缓存、对应哪个图层，重开后还在");
            File.WriteAllText(Directory.GetFiles(root, sha + ".people.json", SearchOption.AllDirectories).Single(), "{\"People\":[null]}");
            Check(New("各人").Lib.ReadPeople(sha) is { People: [null], Recognized: null }, "以前的版本存的（没有这一项）照样能读");
            people.WritePaint(sha, [1, 2, 3]);
            people.DeletePaint(sha);
            Check(people.ReadPeople(sha) is null && !people.HasPeopleCorrection(sha) && people.HasCorrection(sha), "涂抹删掉：各人的修正跟着删，单人模式的留着");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        LightSizeChecks.Run(Check);
        Console.WriteLine(_failures == 0 ? "全部通过" : $"{_failures} 项失败");
        return _failures == 0 ? 0 : 1;
    }
}
