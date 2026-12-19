using System.Buffers.Binary;
using System.IO.Compression;

namespace Posegraph.UI;

/// <summary>紧凑排列的 8 位像素（从上往下）：Channels = 3 是 RGB，4 是 RGBA（直通 alpha）。</summary>
internal readonly record struct PixelImage(byte[] Pixels, int Width, int Height, int Channels);

/// <summary>
/// 图片后处理全在内存里做：转格式、裁切、转 90°、缩小、编码 PNG。
/// 不建显卡贴图、不在游戏的 D3D 上下文里画东西：截图和缩略图对显卡的操作只剩「拷一块」和「读回一次」（兼容模式连这个都没有）。
/// </summary>
internal static class ShotImage
{
    private const int B8G8R8A8 = 87, B8G8R8X8 = 88, B8G8R8A8Srgb = 91, B8G8R8X8Srgb = 93;
    private const int R8G8B8A8 = 28, R8G8B8A8Srgb = 29, R10G10B10A2 = 24;

    /// <summary>读回像素的 DXGI 格式能不能直接转（游戏交换链和 Dalamud 解码图片常见的 BGRA / RGBA 8 位和 10 位）。</summary>
    public static bool IsSupported(int dxgiFormat)
        => dxgiFormat is B8G8R8A8 or B8G8R8X8 or B8G8R8A8Srgb or B8G8R8X8Srgb or R8G8B8A8 or R8G8B8A8Srgb or R10G10B10A2;

    /// <summary>
    /// 把读回的像素（按 DXGI 格式，每行 pitch 字节）里 (x, y, w, h) 那块转成紧凑的 RGB（alpha = false，丢掉透明度）或 RGBA。
    /// </summary>
    public static PixelImage Convert(byte[] data, int pitch, int dxgiFormat, int x, int y, int w, int h, bool alpha = false)
    {
        if (w <= 0 || h <= 0) throw new InvalidOperationException(Loc.T("构图框太小，截不出图"));
        if (!IsSupported(dxgiFormat))
            throw new NotSupportedException(Loc.F("游戏画面格式 {0} 不支持，请在截图选项里打开兼容模式", dxgiFormat));
        var channels = alpha ? 4 : 3;
        var opaque = dxgiFormat is B8G8R8X8 or B8G8R8X8Srgb;
        var output = new byte[w * h * channels];
        for (var row = 0; row < h; row++)
        {
            var src = (y + row) * pitch + x * 4;
            var dst = row * w * channels;
            for (var i = 0; i < w; i++, src += 4, dst += channels)
            {
                byte r, g, b, a;
                switch (dxgiFormat)
                {
                    case R8G8B8A8 or R8G8B8A8Srgb:
                        (r, g, b, a) = (data[src], data[src + 1], data[src + 2], data[src + 3]);
                        break;
                    case R10G10B10A2:
                        var v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(src));
                        (r, g, b) = ((byte)((v & 0x3FF) >> 2), (byte)(((v >> 10) & 0x3FF) >> 2), (byte)(((v >> 20) & 0x3FF) >> 2));
                        a = (byte)((v >> 30) * 85);
                        break;
                    default:   // BGRA / BGRX
                        (r, g, b, a) = (data[src + 2], data[src + 1], data[src], opaque ? (byte)255 : data[src + 3]);
                        break;
                }
                output[dst] = r;
                output[dst + 1] = g;
                output[dst + 2] = b;
                if (alpha) output[dst + 3] = a;
            }
        }
        return new PixelImage(output, w, h, channels);
    }

    /// <summary>按 0~1 的构图框算像素矩形（和 Dalamud 截视口时一样四舍五入），夹在图内。</summary>
    public static (int X, int Y, int W, int H) CropRect(int width, int height, float u0, float v0, float u1, float v1)
    {
        var left = Math.Clamp((int)MathF.Round(width * u0), 0, width);
        var top = Math.Clamp((int)MathF.Round(height * v0), 0, height);
        var right = Math.Clamp((int)MathF.Round(width * u1), left, width);
        var bottom = Math.Clamp((int)MathF.Round(height * v1), top, height);
        return (left, top, right - left, bottom - top);
    }

    /// <summary>转 90°：1 顺时针、-1 逆时针、0 不转。</summary>
    public static PixelImage Rotate(PixelImage image, int rotation)
    {
        if (rotation == 0) return image;
        int w = image.Width, h = image.Height, c = image.Channels;
        var src = image.Pixels;
        var dst = new byte[src.Length];
        // 转完是 h 宽 × w 高。顺时针：目标 (x, y) ← 源 (y, h − 1 − x)；逆时针：← 源 (w − 1 − y, x)
        for (var y = 0; y < w; y++)
        for (var x = 0; x < h; x++)
        {
            var s = rotation > 0 ? ((h - 1 - x) * w + y) * c : (x * w + (w - 1 - y)) * c;
            Buffer.BlockCopy(src, s, dst, (y * h + x) * c, c);
        }
        return new PixelImage(dst, h, w, c);
    }

    /// <summary>等比缩到长边不超过 maxSide（小图不放大），按面积平均取色（缩略图用，质量接近 WIC 的 Fant）。</summary>
    public static PixelImage Shrink(PixelImage image, int maxSide)
    {
        int w = image.Width, h = image.Height, c = image.Channels;
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(w, h));
        if (scale >= 1) return image;
        int nw = Math.Max(1, (int)(w * scale)), nh = Math.Max(1, (int)(h * scale));
        var output = new byte[nw * nh * c];
        var sums = new long[c];
        for (var y = 0; y < nh; y++)
        {
            int y0 = y * h / nh, y1 = Math.Max(y0 + 1, (y + 1) * h / nh);
            for (var x = 0; x < nw; x++)
            {
                int x0 = x * w / nw, x1 = Math.Max(x0 + 1, (x + 1) * w / nw);
                Array.Clear(sums);
                for (var sy = y0; sy < y1; sy++)
                for (var sx = x0; sx < x1; sx++)
                {
                    var s = (sy * w + sx) * c;
                    for (var k = 0; k < c; k++) sums[k] += image.Pixels[s + k];
                }
                var count = (y1 - y0) * (x1 - x0);
                var d = (y * nw + x) * c;
                for (var k = 0; k < c; k++) output[d + k] = (byte)((sums[k] + count / 2) / count);
            }
        }
        return new PixelImage(output, nw, nh, c);
    }

    /// <summary>存成 PNG。先写临时文件再改名，存一半不会留下坏图。</summary>
    public static void SavePng(PixelImage image, string path)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, EncodePng(image));
        File.Move(temp, path, true);
    }

    /// <summary>编码成 8 位 RGB / RGBA 的 PNG（每行挑压得最小的过滤方式）。</summary>
    public static byte[] EncodePng(PixelImage image)
    {
        using var file = new MemoryStream(image.Pixels.Length / 2 + 1024);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], image.Height);
        ihdr[8] = 8;                                       // 位深
        ihdr[9] = (byte)(image.Channels == 4 ? 6 : 2);     // RGBA / RGB
        WriteChunk(file, "IHDR"u8, ihdr);
        WriteChunk(file, "IDAT"u8, Compress(image));
        WriteChunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    private static byte[] Compress(PixelImage image)
    {
        var stride = image.Width * image.Channels;
        var prev = new byte[stride];
        var filtered = new byte[5][];
        for (var f = 0; f < 5; f++) filtered[f] = new byte[stride];
        using var buffer = new MemoryStream(image.Pixels.Length / 2);
        using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, true))
        {
            var row = new byte[stride];
            for (var y = 0; y < image.Height; y++)
            {
                Buffer.BlockCopy(image.Pixels, y * stride, row, 0, stride);
                var best = FilterRow(row, prev, image.Channels, filtered);
                zlib.WriteByte((byte)best);
                zlib.Write(filtered[best]);
                (prev, row) = (row, prev);
            }
        }
        return buffer.ToArray();
    }

    /// <summary>PNG 的五种行过滤都算一遍，挑「残差绝对值之和」最小的（libpng 的默认做法）。bpp 是每像素字节数。</summary>
    private static int FilterRow(byte[] row, byte[] prev, int bpp, byte[][] outputs)
    {
        var best = 0;
        var bestSum = long.MaxValue;
        for (var f = 0; f < 5; f++)
        {
            var o = outputs[f];
            long sum = 0;
            for (var i = 0; i < row.Length; i++)
            {
                int a = i >= bpp ? row[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                var predictor = f switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                var v = (byte)(row[i] - predictor);
                o[i] = v;
                sum += v < 128 ? v : 256 - v;
            }
            if (sum < bestSum) (best, bestSum) = (f, sum);
        }
        return best;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        type.CopyTo(header[4..]);
        stream.Write(header);
        stream.Write(data);
        var crc = Crc32(Crc32(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        stream.Write(tail);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
