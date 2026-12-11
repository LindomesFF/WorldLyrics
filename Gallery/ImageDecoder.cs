using System.Runtime.InteropServices;
using WorldLyrics.Rendering;

namespace WorldLyrics.Gallery;

internal readonly record struct ImageStyle(
    FrameMode FrameMode,
    Vector3 FrameColor,
    float FrameOpacity,
    float CornerRadius,
    bool SoftShadow,
    int MaxTextureSide);

internal sealed record DecodedImage(int Width, int Height, float AspectRatio, byte[] Rgba, bool Framed);

internal static class ImageDecoder
{
    internal const int MaxSourceSide = 16384;
    internal const long MaxSourcePixels = 64_000_000;
    internal const int MaxFileBytes = 16 * 1024 * 1024;

    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid GuidWicPixelFormat32bppRgba = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");
    private const uint ClsctxInprocServer = 1;
    private const uint WicDecodeMetadataCacheOnDemand = 0;
    private const uint WicBitmapInterpolationHighQualityCubic = 4;
    private const uint WicBitmapDitherTypeNone = 0;
    private const uint WicBitmapPaletteTypeCustom = 0;

    internal static DecodedImage DecodeFile(string path, ImageStyle style, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) throw new InvalidDataException("无效的图片路径。");

        byte[] bytes;
        using (new LocalFiles.DirectoryChain(directory))
        {
            using var handle = LocalFiles.OpenEntry(path, directory: false);
            if (!LocalFiles.IsPlain(handle, directory: false))
                throw new InvalidDataException("图片文件不可读或为符号链接。");
            long length = RandomAccess.GetLength(handle);
            if (length is < 12 or > MaxFileBytes)
                throw new InvalidDataException("图片文件大小超出允许范围。");
            using var stream = new FileStream(handle, FileAccess.Read);
            bytes = new byte[(int)length];
            const int chunk = 128 * 1024;
            for (int offset = 0; offset < bytes.Length; offset += chunk)
            {
                token.ThrowIfCancellationRequested();
                stream.ReadExactly(bytes.AsSpan(offset, Math.Min(chunk, bytes.Length - offset)));
            }
        }

        return DecodeBytes(bytes, style, token);
    }

    internal static unsafe DecodedImage DecodeBytes(byte[] bytes, ImageStyle style, CancellationToken token, int maxBytes = MaxFileBytes)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length < 12 || bytes.Length > maxBytes)
            throw new InvalidDataException("图片数据大小超出允许范围。");

        IWICImagingFactory? factory = null;
        IWICStream? wicStream = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frame = null;
        IWICBitmapFlipRotator? rotator = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;

        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var factoryGuid = typeof(IWICImagingFactory).GUID;
            int hr = CoCreateInstance(in ClsidWicImagingFactory, 0, ClsctxInprocServer, in factoryGuid, out object factoryObj);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            factory = (IWICImagingFactory)factoryObj;

            factory.CreateStream(out wicStream);
            wicStream.InitializeFromMemory((byte*)pinned.AddrOfPinnedObject(), (uint)bytes.Length);
            factory.CreateDecoderFromStream(wicStream, 0, WicDecodeMetadataCacheOnDemand, out decoder);
            decoder.GetFrame(0, out frame);

            frame.GetSize(out uint srcW, out uint srcH);
            if (srcW == 0 || srcH == 0 || srcW > MaxSourceSide || srcH > MaxSourceSide ||
                (long)srcW * srcH > MaxSourcePixels)
                throw new InvalidDataException($"图片尺寸超出安全限制 ({srcW}x{srcH})。");

            token.ThrowIfCancellationRequested();

            IWICBitmapSource current = frame;
            uint transform = ReadExifTransform(frame);
            if (transform != 0)
            {
                factory.CreateBitmapFlipRotator(out rotator);
                rotator.Initialize(current, transform);
                current = rotator;
                current.GetSize(out srcW, out srcH);
            }

            int maxSide = Math.Clamp(style.MaxTextureSide, 256, 2048);
            int dstW = (int)srcW;
            int dstH = (int)srcH;
            if (srcW > maxSide || srcH > maxSide)
            {
                double scale = (double)maxSide / Math.Max(srcW, srcH);
                dstW = Math.Max(1, (int)Math.Round(srcW * scale));
                dstH = Math.Max(1, (int)Math.Round(srcH * scale));
                factory.CreateBitmapScaler(out scaler);
                scaler.Initialize(current, (uint)dstW, (uint)dstH, WicBitmapInterpolationHighQualityCubic);
                current = scaler;
            }

            token.ThrowIfCancellationRequested();

            factory.CreateFormatConverter(out converter);
            converter.Initialize(current, in GuidWicPixelFormat32bppRgba, WicBitmapDitherTypeNone, 0, 0.0, WicBitmapPaletteTypeCustom);

            int stride = checked(dstW * 4);
            var rgba = new byte[checked(stride * dstH)];
            fixed (byte* dst = rgba)
                converter.CopyPixels(0, (uint)stride, (uint)rgba.Length, dst);

            token.ThrowIfCancellationRequested();

            bool shouldFrame = style.FrameMode switch
            {
                FrameMode.Always => true,
                FrameMode.None => false,
                _ => !HasEdgeTransparency(rgba, dstW, dstH),
            };

            if (!shouldFrame)
                return new(dstW, dstH, (float)dstW / dstH, rgba, Framed: false);

            return ApplyMinimalFrame(rgba, dstW, dstH, style, token);
        }
        finally
        {
            Release(converter);
            Release(scaler);
            Release(rotator);
            Release(frame);
            Release(decoder);
            Release(wicStream);
            Release(factory);
            if (pinned.IsAllocated) pinned.Free();
        }
    }

    internal static bool HasEdgeTransparency(byte[] rgba, int width, int height)
    {
        if (width < 4 || height < 4) return false;
        int transparent = 0;
        int sampled = 0;
        int stepX = Math.Max(1, width / 32);
        int stepY = Math.Max(1, height / 32);

        for (int x = 0; x < width; x += stepX)
        {
            if (rgba[x * 4 + 3] < 245) transparent++;
            if (rgba[((height - 1) * width + x) * 4 + 3] < 245) transparent++;
            sampled += 2;
        }
        for (int y = 0; y < height; y += stepY)
        {
            if (rgba[(y * width) * 4 + 3] < 245) transparent++;
            if (rgba[(y * width + (width - 1)) * 4 + 3] < 245) transparent++;
            sampled += 2;
        }
        bool cornerTransparent =
            rgba[3] < 245 ||
            rgba[(width - 1) * 4 + 3] < 245 ||
            rgba[((height - 1) * width) * 4 + 3] < 245 ||
            rgba[((height - 1) * width + width - 1) * 4 + 3] < 245;
        return cornerTransparent || transparent * 20 > sampled;
    }

    private static DecodedImage ApplyMinimalFrame(byte[] src, int w, int h, ImageStyle style, CancellationToken token)
    {
        int pad = style.SoftShadow ? 10 : 3;
        int outW = w + pad * 2;
        int outH = h + pad * 2;
        var dst = new byte[checked(outW * outH * 4)];

        float halfW = w * 0.5f;
        float halfH = h * 0.5f;
        float cx = pad + halfW;
        float cy = pad + halfH;
        float radius = Math.Clamp(style.CornerRadius, 0f, MathF.Min(halfW, halfH) * 0.4f);
        float bx = halfW - radius;
        float by = halfH - radius;

        const float borderWidth = 1.5f;
        float borderR = Math.Clamp(style.FrameColor.X, 0f, 1f);
        float borderG = Math.Clamp(style.FrameColor.Y, 0f, 1f);
        float borderB = Math.Clamp(style.FrameColor.Z, 0f, 1f);
        float borderA = Math.Clamp(style.FrameOpacity, 0.05f, 1f);
        bool shadow = style.SoftShadow;

        for (int y = 0; y < outH; y++)
        {
            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
            float py = y + 0.5f - cy;
            float ay = MathF.Abs(py) - by;
            float sy = y + 0.5f - (cy + 2.5f);
            float say = MathF.Abs(sy) - by;
            int srcY = Math.Clamp(y - pad, 0, h - 1);

            for (int x = 0; x < outW; x++)
            {
                float px = x + 0.5f - cx;
                float ax = MathF.Abs(px) - bx;

                float d = SignedDistanceRoundedRect(ax, ay, radius);
                int outIdx = (y * outW + x) * 4;

                float r = 0f, g = 0f, b = 0f, a = 0f;

                if (shadow && d > -1.0f)
                {
                    float sd = SignedDistanceRoundedRect(ax, say, radius);
                    if (sd > 0f && sd < pad)
                    {
                        float sa = 0.22f * MathF.Exp(-sd * 0.42f) * (1f - sd / pad);
                        a = sa;
                    }
                }

                float inside = Math.Clamp(0.5f - d, 0f, 1f);
                if (inside > 0f)
                {
                    int srcX = Math.Clamp(x - pad, 0, w - 1);
                    int srcIdx = (srcY * w + srcX) * 4;
                    float ir = src[srcIdx] / 255f;
                    float ig = src[srcIdx + 1] / 255f;
                    float ib = src[srcIdx + 2] / 255f;
                    float ia = (src[srcIdx + 3] / 255f) * inside;
                    BlendOver(ref r, ref g, ref b, ref a, ir, ig, ib, ia);
                }

                float ringDist = MathF.Abs(d + borderWidth * 0.5f) - borderWidth * 0.5f;
                float ringMask = Math.Clamp(0.5f - ringDist, 0f, 1f);
                if (ringMask > 0f)
                {
                    BlendOver(ref r, ref g, ref b, ref a, borderR, borderG, borderB, borderA * ringMask);
                }

                if (a > 0.001f)
                {
                    float invA = 1f / a;
                    dst[outIdx] = (byte)Math.Clamp(MathF.Round(r * invA * 255f), 0f, 255f);
                    dst[outIdx + 1] = (byte)Math.Clamp(MathF.Round(g * invA * 255f), 0f, 255f);
                    dst[outIdx + 2] = (byte)Math.Clamp(MathF.Round(b * invA * 255f), 0f, 255f);
                    dst[outIdx + 3] = (byte)Math.Clamp(MathF.Round(a * 255f), 0f, 255f);
                }
            }
        }

        return new(outW, outH, (float)outW / outH, dst, Framed: true);
    }

    private static float SignedDistanceRoundedRect(float qx, float qy, float radius)
    {
        float ox = MathF.Max(qx, 0f);
        float oy = MathF.Max(qy, 0f);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0f) - radius;
    }

    private static void BlendOver(ref float dstR, ref float dstG, ref float dstB, ref float dstA,
                                  float srcR, float srcG, float srcB, float srcA)
    {
        if (srcA <= 0f) return;
        float inv = 1f - srcA;
        dstR = srcR * srcA + dstR * inv;
        dstG = srcG * srcA + dstG * inv;
        dstB = srcB * srcA + dstB * inv;
        dstA = srcA + dstA * inv;
    }

    private static uint ReadExifTransform(IWICBitmapFrameDecode frame)
    {
        IWICMetadataQueryReader? reader = null;
        try
        {
            if (frame.GetMetadataQueryReader(out reader) < 0 || reader == null) return 0;
            var prop = new PropVariant();
            try
            {
                if (reader.GetMetadataByName("/app1/ifd/{ushort=274}", ref prop) < 0 &&
                    reader.GetMetadataByName("/xmp/tiff:Orientation", ref prop) < 0)
                    return 0;
                ushort orientation = prop.Vt switch
                {
                    18 => prop.UInt16Value,
                    2 => (ushort)prop.Int16Value,
                    _ => 1,
                };
                return orientation switch
                {
                    2 => 8,
                    3 => 2,
                    4 => 16,
                    5 => 3 | 8,
                    6 => 1,
                    7 => 1 | 8,
                    8 => 3,
                    _ => 0,
                };
            }
            finally
            {
                _ = PropVariantClear(ref prop);
            }
        }
        catch
        {
            return 0;
        }
        finally
        {
            Release(reader);
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid,
                                               [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public short Int16Value;
        [FieldOffset(8)] public ushort UInt16Value;
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        void CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFilename, nint pguidVendor,
                                       uint dwDesiredAccess, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromStream(IWICStream pIStream, nint pguidVendor, uint metadataOptions,
                                     out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromFileHandle(nint hFile, nint pguidVendor, uint metadataOptions,
                                         out IWICBitmapDecoder ppIDecoder);
        void CreateComponentInfo(in Guid clsidComponent, out nint ppIInfo);
        void CreateDecoder(in Guid guidContainerFormat, nint pguidVendor, out IWICBitmapDecoder ppIDecoder);
        void CreateEncoder(in Guid guidContainerFormat, nint pguidVendor, out nint ppIEncoder);
        void CreatePalette(out nint ppIPalette);
        void CreateFormatConverter(out IWICFormatConverter ppIFormatConverter);
        void CreateBitmapScaler(out IWICBitmapScaler ppIBitmapScaler);
        void CreateBitmapClipper(out nint ppIBitmapClipper);
        void CreateBitmapFlipRotator(out IWICBitmapFlipRotator ppIBitmapFlipRotator);
        void CreateStream(out IWICStream ppIWICStream);
    }

    [ComImport, Guid("135ff860-22b7-4ddf-b0f6-218f4f299a43"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICStream
    {
        void Read(nint pv, uint cb, out uint pcbRead);
        void Write(nint pv, uint cb, out uint pcbWritten);
        void Seek(long dlibMove, uint dwOrigin, out ulong plibNewPosition);
        void SetSize(ulong libNewSize);
        void CopyTo(nint pstm, ulong cb, out ulong pcbRead, out ulong pcbWritten);
        void Commit(uint grfCommitFlags);
        void Revert();
        void LockRegion(ulong libOffset, ulong cb, uint dwLockType);
        void UnlockRegion(ulong libOffset, ulong cb, uint dwLockType);
        void Stat(nint pstatstg, uint grfStatFlag);
        void Clone(out nint ppstm);
        void InitializeFromIStream(nint pIStream);
        void InitializeFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFileName, uint dwDesiredAccess);
        unsafe void InitializeFromMemory(byte* pbBuffer, uint cbBufferSize);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability(nint pIStream, out uint pdwCapability);
        void Initialize(nint pIStream, uint cacheOptions);
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetDecoderInfo(out nint ppIDecoderInfo);
        void CopyPalette(nint pIPalette);
        void GetMetadataQueryReader(out IWICMetadataQueryReader ppIMetadataQueryReader);
        void GetPreview(out IWICBitmapSource ppIBitmapSource);
        void GetColorContexts(uint cCount, nint ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out IWICBitmapSource ppIThumbnail);
        void GetFrameCount(out uint pCount);
        void GetFrame(uint index, out IWICBitmapFrameDecode ppIBitmapFrame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(nint pIPalette);
        unsafe void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, byte* pbBuffer);
    }

    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new unsafe void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, byte* pbBuffer);
        [PreserveSig]
        int GetMetadataQueryReader(out IWICMetadataQueryReader ppIMetadataQueryReader);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new unsafe void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, byte* pbBuffer);
        void Initialize(IWICBitmapSource pISource, uint uiWidth, uint uiHeight, uint mode);
    }

    [ComImport, Guid("5009834f-2d6a-41ce-9e1b-17c5aff7a782"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFlipRotator : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new unsafe void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, byte* pbBuffer);
        void Initialize(IWICBitmapSource pISource, uint options);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new unsafe void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, byte* pbBuffer);
        void Initialize(IWICBitmapSource pISource, in Guid dstFormat, uint dither, nint pIPalette,
                        double alphaThresholdPercent, uint paletteTranslate);
    }

    [ComImport, Guid("30989668-e1c9-4597-b395-458eedb808df"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICMetadataQueryReader
    {
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetLocation(uint cchMaxLength, nint wzNamespace, out uint pcchActualLength);
        [PreserveSig]
        int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string wzName, ref PropVariant pvarValue);
    }
}
