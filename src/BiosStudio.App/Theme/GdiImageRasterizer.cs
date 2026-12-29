using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using BiosStudio.Codecs.Legacy;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App.Theme;

/// <summary>
/// GDI+ implementation of <see cref="IImageRasterizer"/> kept strictly inside <c>BiosStudio.App</c>.
/// Supports standard PNG/JPEG/BMP/GIF via GDI+ as well as Legacy Award AWBM/EPA logos via <see cref="LegacyLogoCodec"/>,
/// plus high-speed HSV pixel recolor, whole-theme color remap, resizing, and quality-ladder JPEG encoding.
/// </summary>
public sealed class GdiImageRasterizer : IImageRasterizer
{
    public static GdiImageRasterizer Default { get; } = new();

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public bool TryDecode(ReadOnlySpan<byte> encodedImage, out RawBitmap? bitmap)
    {
        bitmap = null;
        if (encodedImage.Length < 4) return false;

        // First try legacy Award AWBM / EPA v1 decoder (pure managed)
        if (LegacyLogoCodec.TryDecode(encodedImage, out var legacyBmp, out var fmt) &&
            legacyBmp != null && fmt is ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa)
        {
            bitmap = legacyBmp;
            return true;
        }

        // Standard GDI+ decode (JPEG, PNG, BMP, GIF, etc.)
        try
        {
            byte[] bytes = TryWrapRawDibAsBmp(encodedImage, out var wrappedDib) && wrappedDib != null
                ? wrappedDib
                : encodedImage.ToArray();
            using var ms = new MemoryStream(bytes, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            using var normalized = NormalizeTo32BppArgb(img);
            bitmap = ToRawBitmap(normalized);
            return true;
        }
        catch
        {
            // Last resort: uncompressed BMP via LegacyLogoCodec
            if (LegacyLogoCodec.TryDecodeBmp(encodedImage, out var bmpRaw) && bmpRaw != null)
            {
                bitmap = bmpRaw;
                return true;
            }
            return false;
        }
    }

    public byte[] EncodeJpeg(RawBitmap bitmap, int quality)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var bmp = FromRawBitmap(bitmap);
        return EncodeJpeg(bmp, Math.Clamp(quality, 1, 100));
    }

    public byte[] EncodePng(RawBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var bmp = FromRawBitmap(bitmap);
        return EncodePng(bmp);
    }

    public bool VerifyCanOpen(ReadOnlySpan<byte> encodedImage, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (encodedImage.Length < 4) return false;

        if (LegacyLogoCodec.TryDecode(encodedImage, out var legacyBmp, out var fmt) &&
            legacyBmp != null && fmt is ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa)
        {
            width = legacyBmp.Width;
            height = legacyBmp.Height;
            return width > 0 && height > 0;
        }

        try
        {
            byte[] bytes = TryWrapRawDibAsBmp(encodedImage, out var wrappedDib) && wrappedDib != null
                ? wrappedDib
                : encodedImage.ToArray();
            using var ms = new MemoryStream(bytes, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            width = img.Width;
            height = img.Height;
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    // ---- GDI+ Helpers for BiosStudio.App Views ----

    public static Bitmap? DecodeToBitmap(ReadOnlySpan<byte> encodedImage)
    {
        if (encodedImage.Length < 4) return null;

        if (LegacyLogoCodec.TryDecode(encodedImage, out var legacyBmp, out var fmt) &&
            legacyBmp != null && fmt is ImageFormatKind.AwardAwbm or ImageFormatKind.AwardEpa)
        {
            return FromRawBitmap(legacyBmp);
        }

        try
        {
            byte[] bytes = TryWrapRawDibAsBmp(encodedImage, out var wrappedDib) && wrappedDib != null
                ? wrappedDib
                : encodedImage.ToArray();
            using var ms = new MemoryStream(bytes, writable: false);
            using var tmp = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            return NormalizeTo32BppArgb(tmp);
        }
        catch
        {
            if (LegacyLogoCodec.TryDecodeBmp(encodedImage, out var bmpRaw) && bmpRaw != null)
                return FromRawBitmap(bmpRaw);
            return null;
        }
    }

    /// <summary>
    /// Wraps a headerless Windows DIB (<c>BITMAPINFOHEADER</c> / <c>BITMAPV4HEADER</c> / <c>BITMAPV5HEADER</c>,
    /// common in UEFI PE32 <c>.rsrc</c> <c>RT_BITMAP</c> and vendor splash blobs) with a 14-byte <c>BITMAPFILEHEADER</c>
    /// so GDI+ can decode it cleanly.
    /// </summary>
    public static bool TryWrapRawDibAsBmp(ReadOnlySpan<byte> data, out byte[]? bmpWithHeader)
    {
        bmpWithHeader = null;
        if (data.Length < 44) return false;
        // Already has 'BM' file header
        if (data[0] == (byte)'B' && data[1] == (byte)'M') return false;

        int biSize = BitConverter.ToInt32(data.Slice(0, 4));
        if (biSize is not (40 or 52 or 56 or 108 or 124) || biSize > data.Length) return false;

        int width = BitConverter.ToInt32(data.Slice(4, 4));
        int height = BitConverter.ToInt32(data.Slice(8, 4));
        ushort planes = BitConverter.ToUInt16(data.Slice(12, 2));
        ushort bpp = BitConverter.ToUInt16(data.Slice(14, 2));
        uint compression = BitConverter.ToUInt32(data.Slice(16, 4));
        uint clrUsed = BitConverter.ToUInt32(data.Slice(32, 4));

        int absH = height == int.MinValue ? 0 : Math.Abs(height);
        if (width < 1 || width > 16384 || absH < 1 || absH > 16384) return false;
        if (planes != 1) return false;
        if (bpp is not (1 or 4 or 8 or 16 or 24 or 32)) return false;
        if (compression > 3) return false; // BI_RGB(0), BI_RLE8(1), BI_RLE4(2), BI_BITFIELDS(3)

        int paletteEntries = bpp <= 8
            ? (clrUsed > 0 && clrUsed <= 256 ? (int)clrUsed : (1 << bpp))
            : (compression == 3 && biSize == 40 ? 3 : 0);
        int bfOffBits = 14 + biSize + paletteEntries * 4;
        if (bfOffBits >= 14 + data.Length) return false;

        var buf = new byte[14 + data.Length];
        buf[0] = (byte)'B';
        buf[1] = (byte)'M';
        BitConverter.TryWriteBytes(buf.AsSpan(2, 4), buf.Length);
        BitConverter.TryWriteBytes(buf.AsSpan(10, 4), bfOffBits);
        data.CopyTo(buf.AsSpan(14));
        bmpWithHeader = buf;
        return true;
    }

    public static byte[] EncodeGif(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Gif);
        return ms.ToArray();
    }

    public static Bitmap NormalizeTo32BppArgb(Image src)
    {
        var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
        return bmp;
    }

    public static Bitmap ResizeBitmap(Bitmap src, int width, int height)
    {
        var dst = new Bitmap(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        return dst;
    }

    public static byte[] EncodePng(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    public static byte[] EncodeJpeg(Bitmap bmp, long quality)
    {
        using var ms = new MemoryStream();
        if (JpegCodec == null)
        {
            bmp.Save(ms, ImageFormat.Jpeg);
            return ms.ToArray();
        }
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 1L, 100L));
        bmp.Save(ms, JpegCodec, ep);
        return ms.ToArray();
    }

    public static byte[] EncodeJpegQualityLadder(Bitmap bmp, int maxBytes, int startQ = 92, int minQ = 20)
    {
        byte[] best = EncodeJpeg(bmp, startQ);
        if (best.Length <= maxBytes) return best;

        int lo = minQ, hi = startQ - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            byte[] candidate = EncodeJpeg(bmp, mid);
            if (candidate.Length <= maxBytes)
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    public static RawBitmap ToRawBitmap(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int[] px = ReadArgb(bmp);
        return new RawBitmap { Width = w, Height = h, PixelsArgb = px };
    }

    public static Bitmap FromRawBitmap(RawBitmap raw)
    {
        var dst = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, raw.Width, raw.Height);
        var data = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(raw.PixelsArgb, 0, data.Scan0, raw.PixelsArgb.Length);
        }
        finally
        {
            dst.UnlockBits(data);
        }
        return dst;
    }

    public static int[] ReadArgb(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var rect = new Rectangle(0, 0, w, h);
        var px = new int[w * h];

        if (src.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb)
        {
            var sd = src.LockBits(rect, ImageLockMode.ReadOnly, src.PixelFormat);
            try
            {
                int stride = Math.Abs(sd.Stride);
                if (stride == w * 4)
                {
                    Marshal.Copy(sd.Scan0, px, 0, px.Length);
                }
                else
                {
                    var row = new byte[w * 4];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(IntPtr.Add(sd.Scan0, y * stride), row, 0, w * 4);
                        Buffer.BlockCopy(row, 0, px, y * w * 4, w * 4);
                    }
                }
            }
            finally
            {
                src.UnlockBits(sd);
            }
            return px;
        }

        using var tmp = NormalizeTo32BppArgb(src);
        return ReadArgb(tmp);
    }

    /// <summary>
    /// HSV pixel shift with optional low-saturation gray protection.
    /// </summary>
    public static Bitmap RecolorHsv(Bitmap src, int hueShiftDeg, int satShiftPct, int valShiftPct, bool protectGrays)
    {
        int w = src.Width, h = src.Height;
        int[] px = ReadArgb(src);

        if (hueShiftDeg != 0 || satShiftPct != 0 || valShiftPct != 0)
        {
            float hs = hueShiftDeg / 360f;
            float ss = satShiftPct / 100f;
            float vs = valShiftPct / 100f;

            for (int i = 0; i < px.Length; i++)
            {
                int p = px[i];
                int a = (p >>> 24) & 0xFF;
                int r = (p >>> 16) & 0xFF;
                int g = (p >>> 8) & 0xFF;
                int b = p & 0xFF;
                RgbToHsv(r, g, b, out float hh, out float sat, out float val);
                if (protectGrays && sat < 0.30f) continue;

                hh = (hh + hs % 1f + 1f) % 1f;
                sat = Math.Clamp(sat + ss, 0f, 1f);
                val = Math.Clamp(val + vs, 0f, 1f);
                HsvToRgb(hh, sat, val, out int r2, out int g2, out int b2);
                px[i] = (a << 24) | (r2 << 16) | (g2 << 8) | b2;
            }
        }

        return FromRawBitmap(new RawBitmap { Width = w, Height = h, PixelsArgb = px });
    }

    /// <summary>
    /// Whole-theme HSV-delta color remap targeting pixels within RGB Euclidean distance <paramref name="tolerance"/>.
    /// </summary>
    public static Bitmap RemapThemeColor(Bitmap src, Color from, Color to, int tolerance, bool protectGrays)
    {
        int w = src.Width, h = src.Height;
        int[] px = ReadArgb(src);

        RgbToHsv(from.R, from.G, from.B, out float fh, out float fs, out float fv);
        RgbToHsv(to.R, to.G, to.B, out float th, out float ts, out float tv);
        float dh = th - fh, ds = ts - fs, dv = tv - fv;
        long tol2 = (long)tolerance * tolerance;

        for (int i = 0; i < px.Length; i++)
        {
            int p = px[i];
            int a = (p >>> 24) & 0xFF;
            int r = (p >>> 16) & 0xFF;
            int g = (p >>> 8) & 0xFF;
            int b = p & 0xFF;
            long dr = r - from.R, dg = g - from.G, db = b - from.B;
            if (dr * dr + dg * dg + db * db > tol2) continue;

            RgbToHsv(r, g, b, out float ph, out float ps, out float pv);
            if (protectGrays && ps < 0.25f) continue;

            ph = (ph + dh % 1f + 1f) % 1f;
            ps = Math.Clamp(ps + ds, 0f, 1f);
            pv = Math.Clamp(pv + dv, 0f, 1f);
            HsvToRgb(ph, ps, pv, out int r2, out int g2, out int b2);
            px[i] = (a << 24) | (r2 << 16) | (g2 << 8) | b2;
        }

        return FromRawBitmap(new RawBitmap { Width = w, Height = h, PixelsArgb = px });
    }

    public static void RgbToHsv(int r8, int g8, int b8, out float h, out float s, out float v)
    {
        float r = r8 / 255f, g = g8 / 255f, b = b8 / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        v = max;
        float d = max - min;
        s = max <= 0f ? 0f : d / max;
        if (d <= 0f) { h = 0f; return; }
        if (max == r) h = (g - b) / d % 6f;
        else if (max == g) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h /= 6f;
        if (h < 0f) h += 1f;
    }

    public static void HsvToRgb(float h, float s, float v, out int r8, out int g8, out int b8)
    {
        if (s <= 0f)
        {
            r8 = g8 = b8 = (int)Math.Round(v * 255f);
            return;
        }
        float hh = h * 6f;
        int i = (int)Math.Floor(hh);
        float f = hh - i;
        float p = v * (1 - s);
        float q = v * (1 - s * f);
        float t = v * (1 - s * (1 - f));
        float r, g, b;
        switch (((i % 6) + 6) % 6)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
        r8 = (int)Math.Round(r * 255f);
        g8 = (int)Math.Round(g * 255f);
        b8 = (int)Math.Round(b * 255f);
    }
}
