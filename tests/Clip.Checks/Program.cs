// 片段重算后存到哪个文件（Posegraph/Video/Clip.cs 的 SaveRebuilt）：不能盖掉别的片段。全部在临时文件夹里做。
using System.Text.Json.Nodes;
using Posegraph.Video;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
    if (!ok) failures++;
}

var root = Path.Combine(Path.GetTempPath(), "posegraph-clip-checks-" + Guid.NewGuid().ToString("N"));
var folder = "";
void Fresh(string name) => Directory.CreateDirectory(folder = Path.Combine(root, name));
string At(string file) => Path.Combine(folder, file);
string[] Clips() => Directory.GetFiles(folder, "*.pgclip").Select(f => Path.GetFileName(f)!).OrderBy(f => f, StringComparer.Ordinal).ToArray();

// 后端结果：value 当作这次算出来的内容
static string Result(string race, double value) => new JsonObject
{
    ["fps"] = 10, ["start"] = 0, ["smooth"] = 0.5, ["times"] = new JsonArray(0), ["imageSize"] = new JsonArray(100, 100),
    ["people"] = new JsonArray(new JsonObject
    {
        ["race"] = race, ["bones"] = new JsonArray("j_kao"), ["frames"] = new JsonArray(new JsonArray(value, 0, 0, 0, 0, 0, 1, 1, 1, 1)),
    }),
    ["camera"] = new JsonArray(),
}.ToJsonString();

static ClipKey Key(double time) => new() { Time = time, Bones = { ["j_kao"] = [0.1f, 0.2f, 0.3f, 0.9f] } };

Clip Make(string file, string race, string raw, double value, ClipView? view = null, params ClipKey[] edits)
{
    File.WriteAllText(At(raw), "raw");
    var json = JsonNode.Parse(Result(race, value))!.AsObject();
    var meta = new JsonObject { ["name"] = "舞 " + Posegraph.Races.Label(race), ["base"] = "舞", ["video"] = "舞.mp4", ["race"] = race, ["raw"] = raw };
    if (view is not null) meta["view"] = view.ToJson();
    if (edits.Length > 0) meta["edits"] = new JsonArray(edits.Select(k => (JsonNode)k.ToJson()).ToArray());
    json["meta"] = meta;
    File.WriteAllText(At(file), json.ToJsonString());
    return Clip.Load(At(file));
}

float Value(string file) => Clip.Load(At(file)).People[0].Frames[0][0];

try
{
    Fresh("同名");
    Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1);
    var second = Make("舞 中原 男 (2).pgclip", "c0101", "舞 (2).pgraw", 2, new ClipView { Zoom = 1.5f }, Key(0));
    var before = File.ReadAllBytes(At("舞 中原 男.pgclip"));
    var saved = Clip.SaveRebuilt(Result("c0101", 20), second, "body");
    Check(saved == second.Path && Value("舞 中原 男 (2).pgclip") == 20, "同名的第二个片段重算：写回它自己");
    Check(File.ReadAllBytes(At("舞 中原 男.pgclip")).SequenceEqual(before), "同名的第一个片段一个字节都没变");
    var again = Clip.Load(saved);
    Check(again.RawPath == At("舞 (2).pgraw") && again.Body == "body" && again.View.Zoom == 1.5f && again.Edits.Count == 1,
          "原始数据、体型、镜头调整和修正都留着");

    Fresh("改过名");
    var renamed = Make("我的舞.pgclip", "c0101", "舞.pgraw", 1);
    Clip.SaveRebuilt(Result("c0101", 10), renamed, null);
    Check(Clips() is ["我的舞.pgclip"] && Value("我的舞.pgclip") == 10, "用户改过名的片段：写回原文件，不多出一个");

    Fresh("换种族");
    var man = Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1);
    var cat = Clip.SaveRebuilt(Result("c0801", 5), man, null);
    Check(cat == At("舞 猫魅 女.pgclip") && Value("舞 中原 男.pgclip") == 1, "换种族：另存一份，原来种族的不动");
    var back = Clip.SaveRebuilt(Result("c0101", 7), Clip.Load(cat), null);
    Check(back == man.Path && Clips().Length == 2, "换回来：覆盖同一份原始数据算的那个，文件不会越换越多");

    Fresh("换种族遇到别的片段");
    man = Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1);
    Make("舞 猫魅 女.pgclip", "c0801", "舞 (2).pgraw", 2);
    Check(Clip.SaveRebuilt(Result("c0801", 5), man, null) == At("舞 猫魅 女 (2).pgclip") && Value("舞 猫魅 女.pgclip") == 2,
          "换种族时同名的是另一次识别的：加编号");

    Fresh("换种族遇到修正");
    man = Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1, null, Key(0));
    Make("舞 猫魅 女.pgclip", "c0801", "舞.pgraw", 2, null, Key(0), Key(1));
    Check(Clip.SaveRebuilt(Result("c0801", 5), man, null) == At("舞 猫魅 女 (2).pgclip") && Clip.Load(At("舞 猫魅 女.pgclip")).Edits.Count == 2,
          "那个种族的版本有别的修正：加编号，修正不丢");
    Check(Clip.SaveRebuilt(Result("c0801", 6), man, null) == At("舞 猫魅 女 (2).pgclip") && Clips().Length == 3, "再来一次：用回刚才加编号的那个");

    Fresh("换种族遇到镜头调整");
    man = Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1);
    Make("舞 猫魅 女.pgclip", "c0801", "舞.pgraw", 2, new ClipView { Pan = 10 });
    Check(Clip.SaveRebuilt(Result("c0801", 5), man, null) == At("舞 猫魅 女 (2).pgclip"), "那个种族的版本调过镜头：加编号");

    Fresh("读不了");
    man = Make("舞 中原 男.pgclip", "c0101", "舞.pgraw", 1);
    File.WriteAllText(At("舞 猫魅 女.pgclip"), "坏文件");
    Check(Clip.SaveRebuilt(Result("c0801", 5), man, null) == At("舞 猫魅 女 (2).pgclip") && File.ReadAllText(At("舞 猫魅 女.pgclip")) == "坏文件",
          "同名文件读不了：不碰它");
    // 舞蹈走位（DanceMotion）：片段里先转身再往自己的前面走。从转过身的那一刻截取，烘焙出来也要往前走
    Fresh("舞蹈");
    foreach (var deg in new[] { 0, 90, 180, -120 })
    {
        var yaw = deg * Math.PI / 180;
        var json = JsonNode.Parse(Result("c0101", 0))!.AsObject();
        json["fps"] = 30;
        json["times"] = new JsonArray(Enumerable.Range(0, 31).Select(k => (JsonNode)(k / 30.0)).ToArray());
        json["people"]![0]!["frames"] = new JsonArray(Enumerable.Range(0, 31).Select(_ => (JsonNode)new JsonArray(0, 1, 0, 0, 0, 0, 1, 1, 1, 1)).ToArray());
        json["root"] = new JsonArray(Enumerable.Range(0, 31).Select(k => (JsonNode)new JsonArray(5 + Math.Sin(yaw) * k / 30, 0, -3 + Math.Cos(yaw) * k / 30, yaw)).ToArray());
        json["meta"] = new JsonObject { ["name"] = "舞" };
        File.WriteAllText(At($"{deg}.pgclip"), json.ToJsonString());
        var last = Posegraph.Dance.DanceMotion.FromClip(Clip.Load(At($"{deg}.pgclip")), 0, 0, 1, Posegraph.Dance.RootMode.Keep, 0).Frames[^1][0].Translation;
        Check((last - new System.Numerics.Vector3(0, 1, 1)).Length() < 0.01f, $"起点已经转过身 {deg}°：还是往前走 1 米（{last.X:0.00}, {last.Z:0.00}）");
    }
    Check(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0, "没有留下临时文件");
}
finally { Directory.Delete(root, true); }

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;
