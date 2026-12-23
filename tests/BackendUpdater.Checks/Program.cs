// 一键包后端更新（BackendUpdater）的检查：在临时目录里摆一个「旧一键包」，本机 HTTP 冒充 GitHub
// （下载加速前缀填本机地址，请求路径就是原来的 GitHub 地址），真跑一遍下载源码 + 补组件 + 替换 + 回滚。
//   dotnet run -c Release                          小的假组件
//   dotnet run -c Release -- <组件 zip 目录>        用 packaging/build_backend_components.py 打出来的真组件和 components.json
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Posegraph.Backend;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}

var realDir = args.Length > 0 ? args[0] : null;
var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
var files = new Dictionary<string, byte[]>();     // 请求路径（不含前导 /）→ 内容
var hits = new Dictionary<string, int>();

// 组件：真组件读 components.json 和 zip；假组件现场做两个小 zip
string manifestJson;
if (realDir is not null)
{
    var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "backend/src/posegraph/components.json")));
    foreach (var c in manifest.RootElement.GetProperty("components").EnumerateArray())
    {
        var url = c.GetProperty("url").GetString()!;
        files[url] = File.ReadAllBytes(Path.Combine(realDir, url[(url.LastIndexOf('/') + 1)..]));
    }
    manifestJson = File.ReadAllText(Path.Combine(repo, "backend/src/posegraph/components.json"));
}
else
{
    var list = new List<object>();
    foreach (var (id, check) in new[] { ("face", "python/Lib/site-packages/fakeface/__init__.py"), ("depth", "backend/checkpoints/fakedepth/model.pt") })
    {
        var data = Zip(new() { [check] = Encoding.UTF8.GetBytes(id + " component") });
        var url = $"https://github.com/extrant/Posegraph/releases/download/backend-components-test/{id}.zip";
        files[url] = data;
        list.Add(new { id, name = id, nameEn = id, check = new[] { check }, url, size = data.Length, sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() });
    }
    manifestJson = JsonSerializer.Serialize(new { tag = "test", components = list });
}

// 「GitHub 源码压缩包」：v0.5.0，带 components.json
var source = Zip(new()
{
    ["Posegraph-0.5.0/README.md"] = "x"u8.ToArray(),
    ["Posegraph-0.5.0/backend/src/posegraph/version.json"] = """{"version": "0.5.0", "runtime": 1}"""u8.ToArray(),
    ["Posegraph-0.5.0/backend/src/posegraph/components.json"] = Encoding.UTF8.GetBytes(manifestJson),
    ["Posegraph-0.5.0/backend/src/posegraph/app.py"] = "# new"u8.ToArray(),
});
files["https://github.com/extrant/Posegraph/archive/refs/tags/v0.5.0.zip"] = source;

using var server = new Server(files, hits);
var proxy = $"http://127.0.0.1:{server.Port}/";

string NewPackage()
{
    var root = Path.Combine(Path.GetTempPath(), "posegraph-updater-check-" + Guid.NewGuid().ToString("N")[..8], "Posegraph-Backend");
    Directory.CreateDirectory(Path.Combine(root, "backend/src/posegraph"));
    Directory.CreateDirectory(Path.Combine(root, "python/Lib/site-packages"));
    File.WriteAllText(Path.Combine(root, "runtime.json"), """{"runtime": 1}""");
    File.WriteAllText(Path.Combine(root, "backend/src/posegraph/version.json"), """{"version": "0.4.0", "runtime": 1}""");
    File.WriteAllText(Path.Combine(root, "backend/src/posegraph/app.py"), "# old");
    return root;
}

var started = new List<string>();
Task Stop() => Task.CompletedTask;
Task<bool> Start(string version)
{
    started.Add(version);
    return Task.FromResult(true);
}

// 1. 旧一键包：缺两个组件，更新一次全部补齐
var pkg = NewPackage();
var backend = Path.Combine(pkg, "backend");
var hashes = Hashes(source);
using var updater = new BackendUpdater { SourceHashes = hashes };
Check(BackendUpdater.NeedsUpdate(backend), "旧版本需要更新");
var error = await updater.UpdateAsync(backend, proxy, Stop, Start);
Check(error is null, $"更新成功 {error}");
Check(BackendUpdater.Installed(backend)?.Version == "0.5.0", "源码换成 0.5.0");
Check(File.ReadAllText(Path.Combine(backend, "src.bak/posegraph/app.py")) == "# old", "旧源码备份在 src.bak");
var manifestCheck = JsonDocument.Parse(manifestJson).RootElement.GetProperty("components").EnumerateArray()
                                .SelectMany(c => c.GetProperty("check").EnumerateArray().Select(x => x.GetString()!)).ToArray();
Check(manifestCheck.All(p => File.Exists(Path.Combine(pkg, p))), "组件都装进一键包");
Check(BackendUpdater.MissingComponents(backend).Length == 0 && !BackendUpdater.NeedsUpdate(backend), "装完不再提示更新");
Check(!Directory.Exists(Path.Combine(pkg, ".download")) || Directory.GetFiles(Path.Combine(pkg, ".download")).Length == 0, "下载的压缩包已删除");
Check(started.SequenceEqual(["0.5.0"]), "启动新版检查一次");
if (realDir is not null)
{
    var dist = Path.Combine(repo, "../Posegraph-dist/Posegraph-Backend");
    foreach (var p in manifestCheck.Where(p => File.Exists(Path.Combine(dist, p))))
        Check(File.ReadAllBytes(Path.Combine(pkg, p)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(dist, p))), $"和一键包里的 {p} 一模一样");
}

// 2. 组件删掉一个：只补这一个，源码照样换
var componentUrls = files.Keys.Where(k => k.Contains("/releases/download/")).ToArray();
var before = componentUrls.ToDictionary(u => u, u => hits.GetValueOrDefault(u));
File.Delete(Path.Combine(pkg, manifestCheck[0]));
Check(BackendUpdater.NeedsUpdate(backend), "缺组件也提示更新");
error = await updater.UpdateAsync(backend, proxy, Stop, Start);
Check(error is null, "补装成功");
Check(componentUrls.Count(u => hits.GetValueOrDefault(u) > before[u]) == 1, "只下载缺的那一个组件");

// 3. 组件被改过（校验不符）：不装、不换源码
var pkg2 = NewPackage();
var url0 = componentUrls[0];
var good = files[url0];
files[url0] = good.Select((b, i) => i == good.Length / 2 ? (byte)(b ^ 0xFF) : b).ToArray();
error = await updater.UpdateAsync(Path.Combine(pkg2, "backend"), proxy, Stop, Start);
Check(error is not null && error.Contains("校验不符"), $"校验不符时拒绝：{error}");
Check(BackendUpdater.Installed(Path.Combine(pkg2, "backend"))?.Version == "0.4.0", "校验失败时源码不动");
files[url0] = good;

// 4. 新版启动失败：回滚源码
var pkg3 = NewPackage();
error = await updater.UpdateAsync(Path.Combine(pkg3, "backend"), proxy, Stop, v => Task.FromResult(v == ""));
Check(error is not null && BackendUpdater.Installed(Path.Combine(pkg3, "backend"))?.Version == "0.4.0", "启动失败回滚到旧版");

// 5. 手动放进 .download 的组件（朋友传的、浏览器下的）：校验对得上就直接装，不再下载
var pkg4 = NewPackage();
var predownloaded = JsonDocument.Parse(manifestJson).RootElement.GetProperty("components").EnumerateArray().ToArray();
Directory.CreateDirectory(Path.Combine(pkg4, ".download"));
foreach (var c in predownloaded)
    File.WriteAllBytes(Path.Combine(pkg4, ".download", c.GetProperty("id").GetString() + ".zip"), files[c.GetProperty("url").GetString()!]);
var hitsBefore = componentUrls.Sum(u => hits.GetValueOrDefault(u));
error = await updater.UpdateAsync(Path.Combine(pkg4, "backend"), proxy, Stop, Start);
Check(error is null && componentUrls.Sum(u => hits.GetValueOrDefault(u)) == hitsBefore, "手动放进 .download 的组件直接安装、不再下载");
Check(BackendUpdater.MissingComponents(Path.Combine(pkg4, "backend")).Length == 0, "手动放进的组件装好了");

// 6. 换目录时文件被占用：换回旧版并重新启动，再试一次能成功（以前会剩一个没有 src 的后端，再试还会删掉唯一的备份）
var pkg5 = NewPackage();
var backend5 = Path.Combine(pkg5, "backend");
string App5() => File.ReadAllText(Path.Combine(backend5, "src/posegraph/app.py"));
FileStream? hold = null;
started.Clear();
error = await updater.UpdateAsync(backend5, proxy,
    () => { hold = new FileStream(Path.Combine(backend5, "src/posegraph/app.py"), FileMode.Open, FileAccess.Read, FileShare.Read); return Task.CompletedTask; }, Start);
hold!.Dispose();
Check(error is not null && App5() == "# old" && started.SequenceEqual([""]), $"旧源码被占用：旧版没动，重新启动了旧版（{error}）");

started.Clear();
error = await updater.UpdateAsync(backend5, proxy,
    () => { hold = new FileStream(Path.Combine(backend5, "src.new/posegraph/app.py"), FileMode.Open, FileAccess.Read, FileShare.Read); return Task.CompletedTask; }, Start);
hold.Dispose();
Check(error is not null && App5() == "# old" && started.SequenceEqual([""]), $"新源码换不上：旧版已换回并重新启动（{error}）");
error = await updater.UpdateAsync(backend5, proxy, Stop, Start);
Check(error is null && App5() == "# new" && File.ReadAllText(Path.Combine(backend5, "src.bak/posegraph/app.py")) == "# old", "再试一次：更新成功，旧版在备份里");

// 7. 文件只被占用一小会儿（刚停掉的后端还没退干净）：等一下就能换上
var pkg6 = NewPackage();
var backend6 = Path.Combine(pkg6, "backend");
error = await updater.UpdateAsync(backend6, proxy, () =>
{
    var brief = new FileStream(Path.Combine(backend6, "src/posegraph/app.py"), FileMode.Open, FileAccess.Read, FileShare.Read);
    _ = Task.Run(async () => { await Task.Delay(700); brief.Dispose(); });
    return Task.CompletedTask;
}, Start);
Check(error is null && BackendUpdater.Installed(backend6)?.Version == "0.5.0", $"短暂占用：更新成功 {error}");

// 8. 上次断在半路（只剩 src.bak，例如旧版插件留下的）：启动后端前换回来
Directory.Move(Path.Combine(backend6, "src"), Path.Combine(backend6, "src.gone"));
BackendUpdater.RestoreInterrupted(backend6);
Check(File.ReadAllText(Path.Combine(backend6, "src/posegraph/app.py")) == "# old", "只剩备份：换回旧版");

// 9. 启动新版时抛异常（python.exe 打不开）：也要回滚
var pkg7 = NewPackage();
error = await updater.UpdateAsync(Path.Combine(pkg7, "backend"), proxy, Stop, v => v == "" ? Task.FromResult(true) : throw new InvalidOperationException("打不开"));
Check(error is not null && BackendUpdater.Installed(Path.Combine(pkg7, "backend"))?.Version == "0.4.0", $"启动时抛异常：回滚到旧版（{error}）");

// 10. 组件解压失败（目标文件被占用）：源码不动，旧版重新启动
var pkg8 = NewPackage();
var lockedFile = Path.Combine(pkg8, manifestCheck[1]);
started.Clear();
error = await updater.UpdateAsync(Path.Combine(pkg8, "backend"), proxy, () =>
{
    Directory.CreateDirectory(lockedFile);   // 同名文件夹占着位置，解压写不进去
    return Task.CompletedTask;
}, Start);
Check(error is not null && BackendUpdater.Installed(Path.Combine(pkg8, "backend"))?.Version == "0.4.0" && started.SequenceEqual([""]), $"组件装不上：旧版重新启动（{error}）");

// 11. 等新版启动时插件被卸载（后端跟着被关掉）：不是新版坏了，留着新版
var pkg9 = NewPackage();
var leaving = new BackendUpdater { SourceHashes = hashes };
error = await leaving.UpdateAsync(Path.Combine(pkg9, "backend"), proxy, Stop, _ => { leaving.Dispose(); return Task.FromResult(false); });
Check(error is null && BackendUpdater.Installed(Path.Combine(pkg9, "backend"))?.Version == "0.5.0", $"更新途中插件被卸载：不回滚新版 {error}");

// 12. 源码逐个核对：改过、多出、缺少文件的压缩包都不装，也不去碰正在跑的后端；行尾是 CRLF 还是 LF 不算改过
var pkg10 = NewPackage();
var backend10 = Path.Combine(pkg10, "backend");
const string SourceUrl = "https://github.com/extrant/Posegraph/archive/refs/tags/v0.5.0.zip";
async Task<string?> Tampered(Action<Dictionary<string, byte[]>> change, BackendUpdater with)
{
    var entries = Entries(source);
    change(entries);
    files[SourceUrl] = Zip(entries);
    started.Clear();
    var stopped = false;
    var result = await with.UpdateAsync(backend10, proxy, () => { stopped = true; return Task.CompletedTask; }, Start);
    if (result is not null) Check(!stopped && started.Count == 0 && File.ReadAllText(Path.Combine(backend10, "src/posegraph/app.py")) == "# old", "  旧后端没停、没动");
    return result;
}
const string Src = "Posegraph-0.5.0/backend/src/posegraph/";
error = await Tampered(e => e[Src + "app.py"] = "# evil"u8.ToArray(), updater);
Check(error?.Contains("posegraph/app.py") == true, $"文件被改过：拒绝（{error}）");
error = await Tampered(e => e[Src + "sitecustomize.py"] = "# evil"u8.ToArray(), updater);
Check(error?.Contains("sitecustomize.py") == true, "多出一个文件：拒绝");
error = await Tampered(e => e.Remove(Src + "components.json"), updater);
Check(error?.Contains("components.json") == true, "少一个文件：拒绝");
error = await Tampered(_ => { }, new BackendUpdater { SourceHashes = new Dictionary<string, string>() });
Check(error is not null, "插件里没有清单：拒绝");
error = await Tampered(e => e["Posegraph-0.5.0/README.md"] = "changed"u8.ToArray(), updater);
Check(error is null, $"后端以外的文件不管 {error}");
Check(BackendUpdater.HashSource("a\r\nb\n"u8.ToArray()) == BackendUpdater.HashSource("a\nb\n"u8.ToArray())
      && BackendUpdater.HashSource([0, 13, 10]) != BackendUpdater.HashSource([0, 10]), "行尾不同算同一个文本文件，二进制原样算");
files[SourceUrl] = source;

// 13. 编译好的插件里内嵌的清单，和 git 里的 backend/src 完全一致（多了没提交的文件、漏了文件，用户就会更新不了）
var dll = Path.Combine(repo, "Posegraph/bin/Release/Posegraph.dll");
if (File.Exists(dll))
{
    using var stream = System.Reflection.Assembly.LoadFrom(dll).GetManifestResourceStream("Posegraph.Backend.src.sha256")!;
    var embedded = BackendUpdater.ParseHashes(new StreamReader(stream).ReadToEnd());
    var tracked = Git("ls-files -z backend/src").Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p["backend/src/".Length..]).ToList();
    if (tracked.Count == 0) Console.WriteLine("跳过 不在 git 仓库里，没核对内嵌清单");
    else
    {
        Check(embedded.Keys.Order().SequenceEqual(tracked.Order()), $"内嵌清单的文件和 git 一样多（{embedded.Count} / {tracked.Count}）："
              + string.Join("、", embedded.Keys.Except(tracked).Concat(tracked.Except(embedded.Keys)).Take(5)));
        var different = tracked.Where(p => embedded.TryGetValue(p, out var h) && h != BackendUpdater.HashSource(File.ReadAllBytes(Path.Combine(repo, "backend/src", p)))).ToList();
        Check(different.Count == 0, "内嵌清单和工作区的后端源码一致（不一致就重新编译）：" + string.Join("、", different.Take(5)));
        if (Git("status --porcelain -- backend/src").Trim().Length > 0) Console.WriteLine("注意 backend/src 有没提交的改动：发版要在提交之后编译");
    }
}

foreach (var dir in new[] { pkg, pkg2, pkg3, pkg4, pkg5, pkg6, pkg7, pkg8, pkg9, pkg10 })
    try { Directory.Delete(Path.GetDirectoryName(dir)!, true); } catch { }
Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;

string Git(string arguments)
{
    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", arguments)
        { WorkingDirectory = repo, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
    var text = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return text;
}

static Dictionary<string, byte[]> Entries(byte[] archive)
{
    using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
    return zip.Entries.ToDictionary(e => e.FullName, e =>
    {
        using var data = new MemoryStream();
        using var stream = e.Open();
        stream.CopyTo(data);
        return data.ToArray();
    });
}

static Dictionary<string, string> Hashes(byte[] archive)
    => Entries(archive).Where(e => e.Key.Contains("/backend/src/")).ToDictionary(e => e.Key[(e.Key.IndexOf("/backend/src/") + 13)..], e => BackendUpdater.HashSource(e.Value));

static byte[] Zip(Dictionary<string, byte[]> entries)
{
    using var ms = new MemoryStream();
    using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        foreach (var (name, data) in entries)
        {
            using var s = z.CreateEntry(name).Open();
            s.Write(data);
        }
    return ms.ToArray();
}

internal sealed class Server : IDisposable
{
    private readonly HttpListener _listener = new();
    public int Port { get; }

    public Server(Dictionary<string, byte[]> files, Dictionary<string, int> hits)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (_listener.IsListening)
                {
                    var ctx = await _listener.GetContextAsync();
                    // 加速前缀后面接的就是原地址：/https://github.com/...（HttpListener 会把 // 并成 /）
                    var path = ctx.Request.RawUrl!.TrimStart('/').Replace("https:/github.com", "https://github.com");
                    lock (hits) hits[path] = hits.GetValueOrDefault(path) + 1;
                    if (files.TryGetValue(path, out var data))
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = data.Length;
                        await ctx.Response.OutputStream.WriteAsync(data);
                    }
                    else ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
            }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
        });
    }

    public void Dispose() => _listener.Close();
}
