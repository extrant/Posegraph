using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using Posegraph.UI;

namespace Posegraph.Library;

/// <summary>
/// 纹理转 PNG、图片缩略图（剪切板、HEIC 等转 PNG、导出 .pose 的预览图）。
/// 显卡上只做「拷到暂存贴图读回」一件事，并经 GameThread 从主线程发起；缩小、编码都在内存里做。
/// 不用 Dalamud 的 CreateFromExistingTextureAsync 缩图：它在 Dalamud 自己的后台线程里用 D3D 即时上下文画，
/// 国服 Dalamud 把任何线程都当主线程，会和游戏同时用上下文（原因见 GameThread）。
/// </summary>
internal static class TextureImages
{
    /// <summary>纹理 → PNG 字节。</summary>
    public static async Task<byte[]> EncodePngAsync(ITextureReadbackProvider readback, IDalamudTextureWrap texture,
                                                    CancellationToken ct = default)
    {
        if (await ReadPixelsAsync(readback, texture, ct) is { } image)
            return await Task.Run(() => ShotImage.EncodePng(image), ct);

        // 少见格式（16 位、浮点）：交给 Dalamud 的 WIC 编码（它会先转格式，转的时候要在绘制时画一遍）
        var encoder = readback.GetSupportedImageEncoderInfos()
            .FirstOrDefault(c => c.MimeTypes.Contains("image/png", StringComparer.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(Loc.T("未找到 PNG 图像编码器"));
        using var stream = new MemoryStream();
        await GameThread.Run(() => readback.SaveToStreamAsync(texture, encoder.ContainerGuid, stream, null, true, true, ct));
        return stream.ToArray();
    }

    /// <summary>图片字节 → 原尺寸 PNG（经 Windows 解码：后端解码不了的格式，如装了扩展的 HEIC、JPEG XR）。</summary>
    public static async Task<byte[]> ToPngAsync(ITextureProvider textures, ITextureReadbackProvider readback,
                                                byte[] image, CancellationToken ct = default)
    {
        using var texture = await textures.CreateFromImageAsync(image, "Posegraph image", ct);
        return await EncodePngAsync(readback, texture, ct);
    }

    /// <summary>图片文件 → 长边不超过 maxSide 的 PNG（导出到 Brio 姿势库的预览图）。先用 WIC 边解码边缩，解不了再经 Dalamud。</summary>
    public static async Task<byte[]> ThumbnailPngAsync(ITextureProvider textures, ITextureReadbackProvider readback,
                                                       string path, int maxSide, CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(() =>
            {
                var (rgba, width, height) = WicThumbnail.Decode(path, maxSide);
                return ShotImage.EncodePng(new PixelImage(rgba, width, height, 4));
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using var texture = await textures.CreateFromImageAsync(await File.ReadAllBytesAsync(path, ct), "Posegraph image", ct);
            var image = await ReadPixelsAsync(readback, texture, ct) ?? throw new NotSupportedException(Loc.T("图片格式不支持"));
            return await Task.Run(() => ShotImage.EncodePng(ShotImage.Shrink(image, maxSide)), ct);
        }
    }

    /// <summary>读回整张纹理成 RGBA（只拷到暂存贴图，不画）；格式不认识时返回 null。</summary>
    private static async Task<PixelImage?> ReadPixelsAsync(ITextureReadbackProvider readback, IDalamudTextureWrap texture,
                                                           CancellationToken ct)
    {
        // 必须 new 而不是 default：default 的 Uv1 是 (0,0)，Dalamud 会改走画一遍的路
        var (spec, data) = await GameThread.Run(() => readback.GetRawImageAsync(texture, new TextureModificationArgs(), true, ct));
        if (!ShotImage.IsSupported(spec.DxgiFormat)) return null;
        return await Task.Run(() => ShotImage.Convert(data, spec.Pitch, spec.DxgiFormat, 0, 0, spec.Width, spec.Height, true), ct);
    }
}
