using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Posegraph.Backend;

/// <summary>
/// 一键包用户的后端更新。插件与后端同版本号、从同一个 git 标签发布：插件经插件库自动更新后，
/// 这里从 GitHub 下载同一标签的源码压缩包（https://github.com/&lt;repo&gt;/archive/refs/tags/vX.Y.Z.zip），
/// 替换一键包里的 backend\src。
/// 新功能要的 Python 包和模型（面捕、深度图…）做成「组件」：新源码里的 components.json 列出每个组件的检查文件和下载地址
/// （GitHub Release 里的 zip，路径相对一键包根目录），缺哪个就下载哪个、校验 SHA-256 后解压进一键包，
/// 老一键包点一次更新就补齐，不用重新下载整个一键包（打包见 packaging/build_backend_components.py）。
/// 新源码要求的运行环境版本（version.json 的 runtime，Python / PyTorch 本身）高于一键包（根目录 runtime.json）时不替换，提示重新下载完整一键包。
/// 源码里的每个文件都要和编译插件时内嵌的 SHA-256 清单对得上（下载可能走第三方加速站），多一个、少一个、改过都不装。
/// 替换前停后端、旧版备份到 src.bak；停后端之后任何一步失败都换回旧版并重新启动（已解压的组件留着，旧版用不到也不影响）。
/// </summary>
public sealed class BackendUpdater : IDisposable
{
    public const string Repository = "extrant/Posegraph";
    private const long MaxArchiveBytes = 64L * 1024 * 1024;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
    // 组件几百 MB，走加速前缀时可能很慢
    private readonly HttpClient _bigHttp = new() { Timeout = TimeSpan.FromHours(2) };

    public sealed record VersionInfo(string Version, int Runtime);

    /// <summary>后端组件（components.json 的一项）。Check：都在才算装了（相对一键包根目录）。</summary>
    public sealed record Component(string Id, string Name, string NameEn, string[] Check, string Url, long Size, string Sha256)
    {
        public string Label => Loc.Lang == "en" ? NameEn : Name;
    }

    /// <summary>这一版插件对应的后端源码：相对 backend/src 的路径 → SHA-256（HashSource）。没有内嵌清单时为空。</summary>
    public IReadOnlyDictionary<string, string> SourceHashes { get; init; } = EmbeddedHashes();

    private static Dictionary<string, string> EmbeddedHashes()
    {
        using var stream = typeof(BackendUpdater).Assembly.GetManifestResourceStream("Posegraph.Backend.src.sha256");
        if (stream is null) return [];
        using var reader = new StreamReader(stream);
        return ParseHashes(reader.ReadToEnd());
    }

    /// <summary>清单每行「SHA-256 路径」。</summary>
    public static Dictionary<string, string> ParseHashes(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[65..].TrimEnd('\r'), l => l[..64], StringComparer.Ordinal);

    /// <summary>源码文件的 SHA-256：文本先把 CRLF 换成 LF（和编译时算清单的一致，见 Posegraph.csproj）。</summary>
    public static string HashSource(byte[] data)
    {
        if (Array.IndexOf(data, (byte)0) < 0) data = [.. data.Where((b, i) => !(b == '\r' && i + 1 < data.Length && data[i + 1] == '\n'))];
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    /// <summary>压缩包里的后端源码和清单不一样的第一个文件；全都一样为 null。</summary>
    private string? Mismatch(ZipArchive zip, string srcPrefix)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(srcPrefix, StringComparison.Ordinal) && !e.FullName.EndsWith('/')))
        {
            var path = entry.FullName[srcPrefix.Length..];
            using var stream = entry.Open();
            using var data = new MemoryStream();
            stream.CopyTo(data);
            if (!seen.Add(path) || !SourceHashes.TryGetValue(path, out var hash) || HashSource(data.ToArray()) != hash) return path;
        }
        return SourceHashes.Keys.FirstOrDefault(p => !seen.Contains(p));
    }

    public volatile bool Busy;
    public string? Status { get; private set; }

    public static Version PluginVersion => typeof(BackendUpdater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>与插件同版本的后端标签，如 v0.3.1。</summary>
    public static string PluginTag => $"v{PluginVersion.Major}.{PluginVersion.Minor}.{PluginVersion.Build}";

    /// <summary>已安装后端的版本（backend\src\posegraph\version.json）；读不到为 null（旧版本或路径不对）。</summary>
    public static VersionInfo? Installed(string backendDir)
        => ReadVersion(Path.Combine(backendDir, "src", "posegraph", "version.json"));

    /// <summary>一键包的运行环境版本（一键包根目录 runtime.json）；null 表示不是一键包（源码安装请用 git 更新）。</summary>
    public static int? PackageRuntime(string backendDir)
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(backendDir.TrimEnd('\\', '/'))) ?? "", "runtime.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.GetProperty("runtime").GetInt32();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 一键包的 Python 版本（runtime.json 的 python，安装脚本写的）；没写的是发布的一键包（3.11）。
    /// 安装脚本给 AMD 显卡（ROCm）装的是 3.12，组件里编译好的包只能给 3.11 用。
    /// </summary>
    public static string PackagePython(string backendDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(PackageRoot(backendDir), "runtime.json")));
            return doc.RootElement.TryGetProperty("python", out var py) ? py.GetString() ?? "3.11" : "3.11";
        }
        catch
        {
            return "3.11";
        }
    }

    /// <summary>已安装的后端是否比插件旧，或者缺组件（需要更新）。版本读不到也算旧。</summary>
    public static bool NeedsUpdate(string backendDir)
        => Installed(backendDir) is not { } v || !System.Version.TryParse(v.Version, out var installed) || installed < Trim(PluginVersion)
           || MissingComponents(backendDir).Length > 0;

    /// <summary>一键包根目录（backend 的上一级）。</summary>
    private static string PackageRoot(string backendDir) => Path.GetDirectoryName(Path.GetFullPath(backendDir.TrimEnd('\\', '/'))) ?? "";

    /// <summary>已安装的源码要求、但一键包里还没有的组件（旧版源码没有 components.json 时为空）。</summary>
    public static Component[] MissingComponents(string backendDir)
    {
        try
        {
            var path = Path.Combine(backendDir, "src", "posegraph", "components.json");
            return File.Exists(path) ? Missing(ParseComponents(File.ReadAllText(path)), PackageRoot(backendDir)) : [];
        }
        catch
        {
            return [];
        }
    }

    private static Component[] Missing(IEnumerable<Component> all, string root)
        => all.Where(c => c.Check.Any(p => !File.Exists(Path.Combine(root, p)))).ToArray();

    private static Component[] ParseComponents(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("components").EnumerateArray().Select(c => new Component(
            c.GetProperty("id").GetString()!, c.GetProperty("name").GetString()!,
            c.TryGetProperty("nameEn", out var en) ? en.GetString()! : c.GetProperty("name").GetString()!,
            c.GetProperty("check").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            c.GetProperty("url").GetString()!, c.GetProperty("size").GetInt64(), c.GetProperty("sha256").GetString()!)).ToArray();
    }

    private static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static VersionInfo? ReadVersion(string path)
    {
        try { return Parse(File.ReadAllText(path)); }
        catch { return null; }
    }

    private static VersionInfo Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new VersionInfo(doc.RootElement.GetProperty("version").GetString() ?? "", doc.RootElement.GetProperty("runtime").GetInt32());
    }

    /// <summary>
    /// 下载并安装与插件同版本的后端源码。stopBackend：停掉正在运行的后端并等它退出；
    /// startAndCheck：启动后端并确认新版本能正常响应。返回错误信息，成功为 null。
    /// </summary>
    public async Task<string?> UpdateAsync(string backendDir, string proxyPrefix, Func<Task> stopBackend, Func<string, Task<bool>> startAndCheck)
    {
        if (Busy) return Loc.T("正在更新中");
        Busy = true;
        try
        {
            RestoreInterrupted(backendDir);
            var runtime = PackageRuntime(backendDir);
            if (runtime is null) return Loc.T("不是一键包安装（缺少 runtime.json），源码安装请用 git 更新");

            var tag = PluginTag;
            var url = $"{proxyPrefix.Trim()}https://github.com/{Repository}/archive/refs/tags/{tag}.zip";
            Status = Loc.F("下载 {0}…", tag);
            byte[] data;
            using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (!resp.IsSuccessStatusCode) return Loc.F("下载失败：HTTP {0}（{1}）", (int)resp.StatusCode, url);
                if (resp.Content.Headers.ContentLength > MaxArchiveBytes) return Loc.T("下载的文件过大，已取消");
                data = await resp.Content.ReadAsByteArrayAsync();
            }

            Status = Loc.T("校验…");
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            var root = zip.Entries.FirstOrDefault()?.FullName.Split('/')[0] + "/";
            var srcPrefix = root + "backend/src/";
            var versionEntry = zip.GetEntry(srcPrefix + "posegraph/version.json");
            if (versionEntry is null) return Loc.T("压缩包里没有后端源码（backend/src/posegraph/version.json）");
            VersionInfo incoming;
            using (var reader = new StreamReader(versionEntry.Open()))
                incoming = Parse(await reader.ReadToEndAsync());
            if ("v" + incoming.Version != tag) return Loc.F("版本不符：压缩包是 {0}，需要 {1}", incoming.Version, tag);
            if (SourceHashes.Count == 0) return Loc.T("这个插件里没有后端文件清单，不能核对下载的后端，已取消");
            if (Mismatch(zip, srcPrefix) is { } bad)
                return Loc.F("下载的后端和这版插件对不上（{0}），没有安装。可能是下载加速站给的内容不对：换一个加速前缀或清空后再试", bad);
            if (incoming.Runtime > runtime)
                return Loc.F("新版后端需要运行环境 {0}，一键包是 {1}：请再运行一键安装脚本 Install-Posegraph.bat，选这个文件夹", incoming.Runtime, runtime);

            // 新源码要的组件：缺的先全部下载、校验好（这时后端还在跑），停后端后再解压
            var packageRoot = PackageRoot(backendDir);
            var manifest = zip.GetEntry(srcPrefix + "posegraph/components.json");
            Component[] missing = [];
            if (manifest is not null)
                using (var reader = new StreamReader(manifest.Open()))
                    missing = Missing(ParseComponents(await reader.ReadToEndAsync()), packageRoot);
            var downloads = new List<string>();
            if (missing.Length > 0 && !PackagePython(backendDir).StartsWith("3.11", StringComparison.Ordinal))
                return Loc.F("这个后端是安装脚本装的 Python {0} 环境（AMD 显卡），新组件要用安装脚本补：再运行 Install-Posegraph.bat，选这个文件夹",
                             PackagePython(backendDir));
            if (missing.Length > 0)
            {
                var need = missing.Sum(c => c.Size) * 3;   // 压缩包 + 解压后，留余量
                var free = new DriveInfo(Path.GetPathRoot(packageRoot)!).AvailableFreeSpace;
                if (free < need) return Loc.F("磁盘空间不够：组件需要约 {0:0.0} GB，{1} 只剩 {2:0.0} GB", need / 1e9, Path.GetPathRoot(packageRoot), free / 1e9);
                foreach (var c in missing)
                {
                    var (file, error) = await DownloadComponentAsync(c, packageRoot, proxyPrefix);
                    if (error is not null) return error;
                    downloads.Add(file!);
                }
            }

            var src = Path.Combine(backendDir, "src");
            var staged = src + ".new";
            var backup = src + ".bak";
            if (Directory.Exists(staged)) Directory.Delete(staged, true);
            var stagedFull = Path.GetFullPath(staged) + Path.DirectorySeparatorChar;
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(srcPrefix) && e.FullName.Length > srcPrefix.Length))
            {
                var target = Path.GetFullPath(Path.Combine(staged, entry.FullName[srcPrefix.Length..]));
                if (!target.StartsWith(stagedFull, StringComparison.OrdinalIgnoreCase)) return Loc.T("压缩包里有不安全的路径，已取消");
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }

            Status = Loc.T("停止后端…");
            await stopBackend();
            try
            {
                for (var i = 0; i < downloads.Count; i++)
                {
                    Status = Loc.F("安装组件 {0}…", missing[i].Label);
                    if (Extract(downloads[i], packageRoot) is not { } error) continue;
                    await TryStart(startAndCheck, "");
                    return error;
                }
                // src 还在才能删上一次的备份：它可能是唯一一份能用的
                if (Directory.Exists(src))
                {
                    if (Directory.Exists(backup)) await RetryAsync(() => Directory.Delete(backup, true));
                    await RetryAsync(() => Directory.Move(src, backup));
                }
                await RetryAsync(() => Directory.Move(staged, src));
            }
            catch (Exception ex)
            {
                // 换到一半（文件被占用、没有权限）：换回旧版再启动，不留下没有 src 的后端
                RestoreInterrupted(backendDir);
                await TryStart(startAndCheck, "");
                return Loc.F("更新失败，仍在用旧版：{0}", ex.Message);
            }

            foreach (var file in downloads)
                try { File.Delete(file); } catch { }
            Status = Loc.T("启动新版后端…");
            if (await TryStart(startAndCheck, incoming.Version)) return null;
            if (_disposed) return null;   // 等新版启动时插件被卸载 / 重载：后端是被一起关掉的，不是新版坏了，留着新版

            // 回滚：新版起不来就换回旧版
            Status = Loc.T("新版启动失败，回滚…");
            await stopBackend();
            var failed = src + ".failed";
            await RetryAsync(() =>
            {
                if (Directory.Exists(failed)) Directory.Delete(failed, true);
                Directory.Move(src, failed);
            });
            await RetryAsync(() => Directory.Move(backup, src));
            await TryStart(startAndCheck, "");
            return Loc.F("新版后端启动失败，已回滚到旧版（新版保留在 {0}）", failed);
        }
        catch (Exception ex)
        {
            return Loc.F("更新失败：{0}", ex.Message);
        }
        finally
        {
            Busy = false;
            Status = null;
        }
    }

    /// <summary>上次更新断在半路（src 已经移走、新版没换上）时，把备份换回来。src 还在时什么都不做。</summary>
    public static void RestoreInterrupted(string backendDir)
    {
        var src = Path.Combine(backendDir, "src");
        try
        {
            if (!Directory.Exists(src) && Directory.Exists(src + ".bak")) Directory.Move(src + ".bak", src);
        }
        catch { }   // 还被占用：备份还在，下次启动后端或更新时再换
    }

    /// <summary>启动失败（包括抛异常，例如 python.exe 打不开）都算没启动。</summary>
    private static async Task<bool> TryStart(Func<string, Task<bool>> startAndCheck, string version)
    {
        try { return await startAndCheck(version); }
        catch { return false; }
    }

    /// <summary>刚停掉的后端、杀毒软件可能还占着文件：隔一会儿再试，几次都不行才算失败。</summary>
    private static async Task RetryAsync(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (i < 5 && ex is (IOException or UnauthorizedAccessException)) { await Task.Delay(400); }
        }
    }

    /// <summary>下载一个组件到一键包根目录的 .download\（上次下完、校验对的直接用），返回文件路径或错误信息。</summary>
    private async Task<(string? File, string? Error)> DownloadComponentAsync(Component c, string root, string proxyPrefix)
    {
        var dir = Path.Combine(root, ".download");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, c.Id + ".zip");
        if (File.Exists(file) && new FileInfo(file).Length == c.Size && await Sha256Async(file) == c.Sha256) return (file, null);
        var url = proxyPrefix.Trim() + c.Url;
        Status = Loc.F("下载组件 {0}（{1:0} MB）…", c.Label, c.Size / 1048576.0);
        try
        {
            using var resp = await _bigHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return (null, Loc.F("下载组件失败：HTTP {0}（{1}）", (int)resp.StatusCode, url));
            await using (var input = await resp.Content.ReadAsStreamAsync())
            await using (var output = File.Create(file))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                int n;
                while ((n = await input.ReadAsync(buffer)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n));
                    done += n;
                    if (done > c.Size) return (null, Loc.F("组件 {0} 比预期的大，已取消（{1}）", c.Label, url));
                    Status = Loc.F("下载组件 {0}：{1:0} / {2:0} MB", c.Label, done / 1048576.0, c.Size / 1048576.0);
                }
            }
        }
        catch (Exception ex)
        {
            return (null, Loc.F("下载组件 {0} 失败：{1}（可以在下面填下载加速前缀后重试，已下载的组件不用重下）", c.Label, ex.Message));
        }
        Status = Loc.F("校验组件 {0}…", c.Label);
        if (new FileInfo(file).Length != c.Size || await Sha256Async(file) != c.Sha256)
        {
            try { File.Delete(file); } catch { }
            return (null, Loc.F("组件 {0} 下载不完整或被改动过（校验不符），请重试", c.Label));
        }
        return (file, null);
    }

    private static async Task<string> Sha256Async(string file)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    /// <summary>把组件压缩包解压到一键包根目录（覆盖同名文件）；路径不安全时整个不装。</summary>
    private static string? Extract(string file, string root)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(file);
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
            if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(Path.Combine(rootFull, "backend", "src"), StringComparison.OrdinalIgnoreCase))
                return Loc.T("组件压缩包里有不安全的路径，已取消");
        }
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
        return null;
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _http.Dispose();
        _bigHttp.Dispose();
    }
}
