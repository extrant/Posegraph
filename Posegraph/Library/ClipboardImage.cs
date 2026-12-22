using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using Posegraph.UI;

namespace Posegraph.Library;

/// <summary>剪切板里的图：Png 为图片本身（截图、浏览器里「复制图片」），Files 为在资源管理器里复制的图片文件（保留原文件）。</summary>
internal sealed record ClipboardContent(byte[]? Png, string[] Files);

/// <summary>
/// 读剪切板里的图片（最早的版本改编自 PR #1，uiharuayako）。
/// 现在直接用 Windows 剪切板接口在点按钮的那一刻读，不用 Dalamud 的 HasClipboardImage / CreateFromClipboardAsync：
/// - Dalamud 只在剪切板变化的那一刻读一次格式列表缓存起来，那一刻剪切板被别的程序占着（截图工具、浏览器常这样）就记成空，
///   之后按钮一直是灰的，要再复制一次才好；
/// - 它不认资源管理器里「复制」的图片文件（剪切板里只有文件路径 CF_HDROP），按钮也是灰的；
/// - 它读位图要经显卡做纹理再读回，国服 Dalamud 的主线程判断有问题（见 GameThread），多一处出错的地方。
/// 这里按 图片文件 → PNG → DIBV5 → DIB 的顺序取，位图经 WIC 解码、在内存里编码成 PNG，不经过显卡；都没有时才交给 Dalamud 试一次。
/// </summary>
internal static class ClipboardImage
{
    private const uint CfDib = 8;
    private const uint CfHdrop = 15;
    private const uint CfDibV5 = 17;
    private const int OpenRetries = 10;   // 剪切板正被别的程序占着时重试（每次等 30ms）
    private static readonly uint CfPng = RegisterClipboardFormatW("PNG");

    /// <summary>剪切板里可能有图（按钮可不可以点）。只问格式在不在，不打开剪切板，每帧调也没关系。</summary>
    public static bool MayHaveImage(ITextureProvider textures)
    {
        try
        {
            return (CfPng != 0 && IsClipboardFormatAvailable(CfPng)) || IsClipboardFormatAvailable(CfDibV5) || IsClipboardFormatAvailable(CfDib)
                   || IsClipboardFormatAvailable(CfHdrop) || textures.HasClipboardImage();
        }
        catch
        {
            return true;   // 判断不了就让用户点，点了再说没有
        }
    }

    /// <summary>读剪切板。没有图时返回 null；Files 只含图片文件（按扩展名）。</summary>
    public static async Task<ClipboardContent?> ReadAsync(ITextureProvider textures, ITextureReadbackProvider readback,
                                                          CancellationToken ct = default)
    {
        var raw = await Task.Run(() => ReadRaw(ct), ct);
        if (raw.Files.Length > 0) return new ClipboardContent(null, raw.Files);
        if (raw.Png is { } png) return new ClipboardContent(png, []);
        if (raw.Dib is { } dib) return new ClipboardContent(await Task.Run(() => DibToPng(dib), ct), []);
        // 别的格式（比如浏览器拖出来的虚拟文件 FileContents）：交给 Dalamud 试一次
        if (!textures.HasClipboardImage()) return null;
        using var texture = await textures.CreateFromClipboardAsync("Posegraph clipboard", ct);
        return new ClipboardContent(await TextureImages.EncodePngAsync(readback, texture, ct), []);
    }

    /// <summary>读剪切板，统一成一张 PNG（给只要一张图的地方用）：复制的是图片文件时取第一张转成 PNG。</summary>
    public static async Task<byte[]?> ReadPngAsync(ITextureProvider textures, ITextureReadbackProvider readback,
                                                   CancellationToken ct = default)
    {
        var content = await ReadAsync(textures, readback, ct);
        if (content is null) return null;
        return content.Png ?? await FileToPngAsync(textures, readback, content.Files[0], ct);
    }

    /// <summary>图片文件 → 原尺寸 PNG：先用 WIC，解不了再经 Dalamud。</summary>
    public static async Task<byte[]> FileToPngAsync(ITextureProvider textures, ITextureReadbackProvider readback, string file,
                                                    CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(() =>
            {
                var (rgba, width, height) = WicThumbnail.Decode(file, int.MaxValue);
                return ShotImage.EncodePng(new PixelImage(rgba, width, height, 4));
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await TextureImages.ToPngAsync(textures, readback, await File.ReadAllBytesAsync(file, ct), ct);
        }
    }

    private sealed record Raw(byte[]? Png, byte[]? Dib, string[] Files);

    private static Raw ReadRaw(CancellationToken ct)
    {
        for (var i = 0; !OpenClipboard(IntPtr.Zero); i++)
        {
            if (i >= OpenRetries) throw new IOException(Loc.T("剪切板正被别的程序占用，请稍后再试"));
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(30);
        }
        try
        {
            var files = IsClipboardFormatAvailable(CfHdrop) ? DroppedFiles() : [];
            if (files.Length > 0) return new Raw(null, null, files);
            if (CfPng != 0 && IsClipboardFormatAvailable(CfPng) && Bytes(CfPng) is { Length: > 8 } png && IsPng(png))
                return new Raw(png, null, []);
            foreach (var format in new[] { CfDibV5, CfDib })
                if (IsClipboardFormatAvailable(format) && Bytes(format) is { Length: > 40 } dib)
                    return new Raw(null, dib, []);
            return new Raw(null, null, []);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool IsPng(byte[] data) => data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G';

    /// <summary>剪切板某个格式的全部字节（要先 OpenClipboard）。</summary>
    private static byte[]? Bytes(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        var size = (long)GlobalSize(handle);
        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            if (size <= 0) return null;
            var data = new byte[size];
            Marshal.Copy(ptr, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    /// <summary>资源管理器复制的文件里的图片（要先 OpenClipboard）。</summary>
    private static string[] DroppedFiles()
    {
        var handle = GetClipboardData(CfHdrop);
        if (handle == IntPtr.Zero) return [];
        var count = DragQueryFileW(handle, 0xFFFFFFFF, null, 0);
        var files = new List<string>();
        for (uint i = 0; i < count; i++)
        {
            var length = DragQueryFileW(handle, i, null, 0);
            var buffer = new char[length + 1];
            if (DragQueryFileW(handle, i, buffer, (uint)buffer.Length) == 0) continue;
            var path = new string(buffer, 0, (int)length);
            if (File.Exists(path) && ImageLibrary.IsImage(path)) files.Add(path);
        }
        return [.. files];
    }

    /// <summary>剪切板位图（BITMAPINFO + 像素，没有文件头）→ PNG：补上 BMP 文件头写成临时文件，经 WIC 解码。</summary>
    private static byte[] DibToPng(byte[] dib)
    {
        var headerSize = BitConverter.ToInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colorsUsed = BitConverter.ToUInt32(dib, 32);
        var colors = colorsUsed > 0 ? colorsUsed : bitCount <= 8 ? 1u << bitCount : 0u;
        // 老式 40 字节头的 BI_BITFIELDS / BI_ALPHABITFIELDS：三个 / 四个颜色掩码跟在头后面
        var masks = headerSize == 40 ? compression switch { 3 => 12, 6 => 16, _ => 0 } : 0;
        var offset = 14 + headerSize + masks + (int)colors * 4;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BitConverter.GetBytes(file.Length).CopyTo(file, 2);
        BitConverter.GetBytes(offset).CopyTo(file, 10);
        dib.CopyTo(file, 14);
        var path = Path.Combine(Path.GetTempPath(), $"posegraph-clipboard-{Guid.NewGuid():N}.bmp");
        try
        {
            File.WriteAllBytes(path, file);
            var (rgba, width, height) = WicThumbnail.Decode(path, int.MaxValue);
            // 32 位截图常常不写 alpha（全 0）：整张都透明时当成不透明
            if (bitCount == 32 && AllTransparent(rgba))
                for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
            return ShotImage.EncodePng(new PixelImage(rgba, width, height, 4));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static bool AllTransparent(byte[] rgba)
    {
        for (var i = 3; i < rgba.Length; i += 4)
            if (rgba[i] != 0) return false;
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr handle);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr drop, uint index, char[]? file, uint length);
}
