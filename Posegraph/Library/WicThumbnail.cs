using System.Runtime.InteropServices;

namespace Posegraph.Library;

/// <summary>
/// 用 Windows 图像组件（WIC，Dalamud 解码图片用的也是它）边解码边缩小，只有缩略图大小的像素进内存。
/// ITextureProvider.CreateFromImageAsync 会先把原图整张做成显存纹理再缩（6000×4000 的手机原图约 96MB），
/// 图库里快速翻几千张图时显存会被冲爆。
/// </summary>
internal static class WicThumbnail
{
    private const uint GenericRead = 0x80000000;
    private const int MetadataCacheOnDemand = 0;
    private const int InterpolationFant = 3;   // 缩小质量好，所有 Windows 版本都有
    private static Guid _rgba32 = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");   // GUID_WICPixelFormat32bppRGBA（直通 alpha）

    /// <summary>解码第一帧，等比缩到长边不超过 maxSide（小图不放大），返回 RGBA 像素。WIC 解不了时抛异常。</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(string path, int maxSide)
    {
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapSource? frame = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;
        try
        {
            factory = (IWICImagingFactory)new WicImagingFactory();
            factory.CreateDecoderFromFilename(path, IntPtr.Zero, GenericRead, MetadataCacheOnDemand, out decoder);
            decoder.GetFrame(0, out frame);
            frame.GetSize(out var width, out var height);
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(width, height));
            var w = Math.Max(1, (int)Math.Round(width * scale));
            var h = Math.Max(1, (int)Math.Round(height * scale));
            factory.CreateBitmapScaler(out scaler);
            scaler.Initialize(frame, (uint)w, (uint)h, InterpolationFant);
            factory.CreateFormatConverter(out converter);
            converter.Initialize((IWICBitmapSource)scaler, ref _rgba32, 0, IntPtr.Zero, 0, 0);
            var pixels = new byte[w * h * 4];
            converter.CopyPixels(IntPtr.Zero, (uint)(w * 4), (uint)pixels.Length, pixels);
            return (pixels, w, h);
        }
        finally
        {
            // 立即释放：解码器开着文件句柄，不放掉的话改名 / 删除会失败
            foreach (var com in new object?[] { converter, scaler, frame, decoder, factory })
                if (com is not null) Marshal.FinalReleaseComObject(com);
        }
    }

    /// <summary>
    /// 动图（GIF）逐帧解码并合成成整幅画面（GIF 每帧只存变了的那一块，按帧的位置、处置方式叠到画布上），
    /// 等比缩到长边不超过 maxSide。帧太多时均匀抽到 maxFrames 帧（时长不变，抽掉的帧的时间并给前一帧）。
    /// 返回每帧的 RGBA 像素和显示时长（秒）。不是动图（只有一帧）也照样返回一帧。WIC 解不了时抛异常。
    /// </summary>
    public static (List<byte[]> Frames, List<float> Seconds, int Width, int Height) DecodeFrames(string path, int maxSide, int maxFrames)
    {
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        var frames = new List<byte[]>();
        var seconds = new List<float>();
        try
        {
            factory = (IWICImagingFactory)new WicImagingFactory();
            factory.CreateDecoderFromFilename(path, IntPtr.Zero, GenericRead, MetadataCacheOnDemand, out decoder);
            decoder.GetFrameCount(out var count);
            if (count == 0) throw new InvalidDataException("no frames");
            // 画布大小：GIF 的逻辑屏幕；读不到（别的格式）就用第一帧的大小
            decoder.GetFrame(0, out var first);
            first.GetSize(out var fw, out var fh);
            Marshal.FinalReleaseComObject(first);
            int canvasW = (int)fw, canvasH = (int)fh;
            if (Reader(decoder) is { } top)
            {
                canvasW = Number(top, "/logscrdesc/Width") is { } w and > 0 ? w : canvasW;
                canvasH = Number(top, "/logscrdesc/Height") is { } h and > 0 ? h : canvasH;
                Marshal.FinalReleaseComObject(top);
            }
            var canvas = new byte[canvasW * canvasH * 4];
            byte[]? saved = null;
            var picked = Pick((int)count, maxFrames);
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(canvasW, canvasH));
            var outW = Math.Max(1, (int)Math.Round(canvasW * scale));
            var outH = Math.Max(1, (int)Math.Round(canvasH * scale));
            for (var index = 0; index < count; index++)
            {
                decoder.GetFrame((uint)index, out var frame);
                try
                {
                    frame.GetSize(out var w, out var h);
                    int left = 0, top2 = 0, disposal = 0;
                    var delay = 10;
                    if (Reader(frame) is { } meta)
                    {
                        left = Number(meta, "/imgdesc/Left") ?? 0;
                        top2 = Number(meta, "/imgdesc/Top") ?? 0;
                        disposal = Number(meta, "/grctlext/Disposal") ?? 0;
                        delay = Number(meta, "/grctlext/Delay") ?? 10;
                        Marshal.FinalReleaseComObject(meta);
                    }
                    if (disposal == 3) saved = (byte[])canvas.Clone();
                    var pixels = Pixels(factory, frame, (int)w, (int)h);
                    // 叠到画布上：透明的点留着下面的
                    for (var y = 0; y < h; y++)
                    {
                        var cy = top2 + y;
                        if (cy < 0 || cy >= canvasH) continue;
                        for (var x = 0; x < w; x++)
                        {
                            var cx = left + x;
                            if (cx < 0 || cx >= canvasW) continue;
                            var src = (y * (int)w + x) * 4;
                            if (pixels[src + 3] == 0) continue;
                            Buffer.BlockCopy(pixels, src, canvas, (cy * canvasW + cx) * 4, 4);
                        }
                    }
                    // 时长：GIF 里 0 / 1（百分之一秒）的帧浏览器都按 0.1 秒放
                    var time = (delay <= 1 ? 10 : delay) / 100f;
                    if (picked.Contains(index))
                    {
                        frames.Add(scale < 1 ? Resize(canvas, canvasW, canvasH, outW, outH) : (byte[])canvas.Clone());
                        seconds.Add(time);
                    }
                    else if (seconds.Count > 0) seconds[^1] += time;
                    // 处置：2 = 这块清成透明，3 = 恢复成画这帧之前
                    if (disposal == 2)
                        for (var y = Math.Max(0, top2); y < Math.Min(canvasH, top2 + (int)h); y++)
                            Array.Clear(canvas, (y * canvasW + Math.Max(0, left)) * 4, Math.Max(0, Math.Min(canvasW, left + (int)w) - Math.Max(0, left)) * 4);
                    else if (disposal == 3 && saved is not null) canvas = saved;
                }
                finally
                {
                    Marshal.FinalReleaseComObject(frame);
                }
            }
            return (frames, seconds, scale < 1 ? outW : canvasW, scale < 1 ? outH : canvasH);
        }
        finally
        {
            foreach (var com in new object?[] { decoder, factory })
                if (com is not null) Marshal.FinalReleaseComObject(com);
        }
    }

    /// <summary>count 帧里均匀挑 max 帧（不超过时全要）。</summary>
    private static HashSet<int> Pick(int count, int max)
        => count <= max ? [.. Enumerable.Range(0, count)] : [.. Enumerable.Range(0, max).Select(i => (int)((long)i * count / max))];

    private static byte[] Pixels(IWICImagingFactory factory, IWICBitmapSource frame, int w, int h)
    {
        factory.CreateFormatConverter(out var converter);
        try
        {
            converter.Initialize(frame, ref _rgba32, 0, IntPtr.Zero, 0, 0);
            var pixels = new byte[w * h * 4];
            converter.CopyPixels(IntPtr.Zero, (uint)(w * 4), (uint)pixels.Length, pixels);
            return pixels;
        }
        finally
        {
            Marshal.FinalReleaseComObject(converter);
        }
    }

    /// <summary>按块取平均缩小（RGBA）。</summary>
    private static byte[] Resize(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (var y = 0; y < dh; y++)
        {
            int y0 = y * sh / dh, y1 = Math.Max(y0 + 1, (y + 1) * sh / dh);
            for (var x = 0; x < dw; x++)
            {
                int x0 = x * sw / dw, x1 = Math.Max(x0 + 1, (x + 1) * sw / dw);
                for (var c = 0; c < 4; c++)
                {
                    var sum = 0;
                    for (var yy = y0; yy < y1; yy++)
                        for (var xx = x0; xx < x1; xx++)
                            sum += src[(yy * sw + xx) * 4 + c];
                    dst[(y * dw + x) * 4 + c] = (byte)(sum / ((y1 - y0) * (x1 - x0)));
                }
            }
        }
        return dst;
    }

    private static IWICMetadataQueryReader? Reader(object source)
    {
        try
        {
            IWICMetadataQueryReader? reader = null;
            if (source is IWICBitmapDecoder d) d.GetMetadataQueryReader(out reader);
            else if (source is IWICBitmapFrameDecode f) f.GetMetadataQueryReader(out reader);
            return reader;
        }
        catch (COMException)
        {
            return null;   // 这种格式没有元数据
        }
    }

    /// <summary>读一个整数元数据（GIF 里是 UI1 / UI2）；没有为 null。</summary>
    private static int? Number(IWICMetadataQueryReader reader, string name)
    {
        var value = Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++) Marshal.WriteByte(value, i, 0);
            if (reader.GetMetadataByName(name, value) != 0) return null;
            var vt = (ushort)Marshal.ReadInt16(value);
            int? result = vt switch
            {
                16 or 17 => Marshal.ReadByte(value, 8),          // VT_I1 / VT_UI1
                2 or 18 => (ushort)Marshal.ReadInt16(value, 8),  // VT_I2 / VT_UI2
                3 or 19 => Marshal.ReadInt32(value, 8),          // VT_I4 / VT_UI4
                _ => null,
            };
            PropVariantClear(value);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(value);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr value);

    // ---- WIC 的 COM 接口：只声明用到的方法；没用到的方法也要按虚表顺序占位，签名无所谓

    [ComImport, Guid("cacaf262-9370-4615-a13b-9f5539da4c0a")]
    private class WicImagingFactory { }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        void CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string filename, IntPtr vendor, uint desiredAccess,
                                       int metadataOptions, out IWICBitmapDecoder decoder);
        void CreateDecoderFromStream();
        void CreateDecoderFromFileHandle();
        void CreateComponentInfo();
        void CreateDecoder();
        void CreateEncoder();
        void CreatePalette();
        void CreateFormatConverter(out IWICFormatConverter converter);
        void CreateBitmapScaler(out IWICBitmapScaler scaler);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability();
        void Initialize();
        void GetContainerFormat();
        void GetDecoderInfo();
        void CopyPalette();
        void GetMetadataQueryReader(out IWICMetadataQueryReader reader);
        void GetPreview();
        void GetColorContexts();
        void GetThumbnail();
        void GetFrameCount(out uint count);
        void GetFrame(uint index, out IWICBitmapSource frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        void GetSize(out uint width, out uint height);
        void GetPixelFormat(out Guid format);
        void GetResolution(out double dpiX, out double dpiY);
        void CopyPalette(IntPtr palette);
        void CopyPixels(IntPtr rect, uint stride, uint bufferSize, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] buffer);
    }

    // COM 互操作不支持接口继承：派生接口要把 IWICBitmapSource 的方法按顺序重新写一遍
    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode
    {
        void GetSize(out uint width, out uint height);
        void GetPixelFormat(out Guid format);
        void GetResolution(out double dpiX, out double dpiY);
        void CopyPalette(IntPtr palette);
        void CopyPixels(IntPtr rect, uint stride, uint bufferSize, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] buffer);
        void GetMetadataQueryReader(out IWICMetadataQueryReader reader);
    }

    [ComImport, Guid("30989668-e1c9-4597-b395-458eedb808df"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICMetadataQueryReader
    {
        void GetContainerFormat();
        void GetLocation();
        [PreserveSig] int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr value);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler
    {
        void GetSize(out uint width, out uint height);
        void GetPixelFormat(out Guid format);
        void GetResolution(out double dpiX, out double dpiY);
        void CopyPalette(IntPtr palette);
        void CopyPixels(IntPtr rect, uint stride, uint bufferSize, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] buffer);
        void Initialize(IWICBitmapSource source, uint width, uint height, int mode);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter
    {
        void GetSize(out uint width, out uint height);
        void GetPixelFormat(out Guid format);
        void GetResolution(out double dpiX, out double dpiY);
        void CopyPalette(IntPtr palette);
        void CopyPixels(IntPtr rect, uint stride, uint bufferSize, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] buffer);
        void Initialize(IWICBitmapSource source, ref Guid format, int dither, IntPtr palette, double alphaThreshold, int paletteType);
    }
}
