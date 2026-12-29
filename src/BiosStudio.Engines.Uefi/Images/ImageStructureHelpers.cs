using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Engines.Uefi.Images;

/// <summary>
/// Pure-managed binary image format helpers for UEFI boot-logo / gallery / store / freeform surgery:
/// format detection, dimensions, natural end-of-image detection, JPEG COM / PNG bfP0 structural padding,
/// and DIB-to-BMP wrapping. Zero GDI+ dependencies.
/// </summary>
public static class ImageStructureHelpers
{
    public static ImageFormatKind DetectKind(byte[] d, int off)
    {
        if (off < 0 || off + 8 > d.Length) return ImageFormatKind.Unknown;
        if (d[off] == 0xFF && d[off + 1] == 0xD8) return ImageFormatKind.Jpeg;
        if (d[off] == 0x89 && d[off + 1] == 0x50 && d[off + 2] == 0x4E && d[off + 3] == 0x47
            && d[off + 4] == 0x0D && d[off + 5] == 0x0A && d[off + 6] == 0x1A && d[off + 7] == 0x0A)
            return ImageFormatKind.Png;
        if (d[off] == (byte)'G' && d[off + 1] == (byte)'I' && d[off + 2] == (byte)'F' && d[off + 3] == (byte)'8')
            return ImageFormatKind.Gif;
        if (d[off] == (byte)'B' && d[off + 1] == (byte)'M')
            return ImageFormatKind.Bmp;
        return ImageFormatKind.Unknown;
    }

    public static (int W, int H) Dims(ImageFormatKind kind, byte[] d, int off)
    {
        try
        {
            switch (kind)
            {
                case ImageFormatKind.Jpeg: return JpegDims(d, off);
                case ImageFormatKind.Png:
                    if (off + 24 > d.Length) return (0, 0);
                    return (BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off + 16, 4)),
                            BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(off + 20, 4)));
                case ImageFormatKind.Gif:
                    if (off + 10 > d.Length) return (0, 0);
                    return (d[off + 6] | (d[off + 7] << 8), d[off + 8] | (d[off + 9] << 8));
                case ImageFormatKind.Bmp:
                    if (off + 26 > d.Length) return (0, 0);
                    return (BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 18, 4)),
                            Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 22, 4))));
                case ImageFormatKind.Dib:
                    if (off + 34 > d.Length) return (0, 0);
                    return (BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 26, 4)),
                            Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 30, 4))));
            }
        }
        catch { }
        return (0, 0);
    }

    private static (int W, int H) JpegDims(byte[] d, int off)
    {
        int i = off + 2;
        int end = d.Length;
        while (i + 9 <= end)
        {
            if (d[i] != 0xFF) { i++; continue; }
            int m = d[i + 1];
            if (m == 0x01 || (m >= 0xD0 && m <= 0xD9)) { i += 2; continue; }
            int sz = (d[i + 2] << 8) | d[i + 3];
            if (sz < 2) break;
            if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                return ((d[i + 7] << 8) | d[i + 8], (d[i + 5] << 8) | d[i + 6]);
            i += 2 + sz;
        }
        return (0, 0);
    }

    public static int NaturalEnd(byte[] d, int off, ImageFormatKind k)
    {
        if (k == ImageFormatKind.Jpeg)
        {
            int e = LastEoi(d, off, d.Length - off);
            return e >= 0 ? e + 2 : -1;
        }
        if (k == ImageFormatKind.Png)
        {
            int i = LastIend(d, off, d.Length - off);
            return i >= 0 ? i + 12 : -1;
        }
        if (k == ImageFormatKind.Bmp)
        {
            if (off + 6 > d.Length) return -1;
            int bf = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 2, 4));
            if (bf < 26 || (long)off + bf > d.Length) return -1;
            return off + bf;
        }
        if (k == ImageFormatKind.Gif)
        {
            for (int i = d.Length - 1; i >= off + 13; i--)
                if (d[i] == 0x3B) return i + 1;
            return -1;
        }
        return -1;
    }

    public static int PngChunkWalk(byte[] d, int off, int maxLen)
    {
        int p = off + 8, end = off + maxLen;
        while (p + 8 <= end)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(p, 4));
            if (len < 0 || (long)p + 12 + len > end) return -1;
            bool iend = d[p + 4] == (byte)'I' && d[p + 5] == (byte)'E' && d[p + 6] == (byte)'N' && d[p + 7] == (byte)'D';
            p += 12 + len;
            if (iend) return p - off;
        }
        return -1;
    }

    public static bool GalTail(byte[] d, int imgOff, int imgLen, ImageFormatKind k)
    {
        long end = (long)imgOff + imgLen;
        if (end > d.Length) return false;
        switch (k)
        {
            case ImageFormatKind.Jpeg:
                return end >= 2 && d[end - 2] == 0xFF && d[end - 1] == 0xD9;
            case ImageFormatKind.Png:
                return end >= 8
                    && d[end - 8] == (byte)'I' && d[end - 7] == (byte)'E' && d[end - 6] == (byte)'N' && d[end - 5] == (byte)'D'
                    && d[end - 4] == 0xAE && d[end - 3] == 0x42 && d[end - 2] == 0x60 && d[end - 1] == 0x82;
            case ImageFormatKind.Gif:
                return end >= 1 && d[end - 1] == 0x3B;
            case ImageFormatKind.Bmp:
                if (imgOff + 6 > d.Length) return false;
                return BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(imgOff + 2, 4)) == (uint)imgLen;
        }
        return false;
    }

    public static bool GalDibOk(byte[] d, int off, int imgLen)
    {
        if (imgLen < 34 || off + 34 > d.Length) return false;
        int biSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 22, 4));
        if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return false;
        int w = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 26, 4));
        int h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 30, 4)));
        return w >= 1 && w <= 8192 && h >= 1 && h <= 8192;
    }

    public static byte[] WrapDib(byte[] dib)
    {
        if (dib.Length < 34) return dib;
        int biSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(22, 4));
        if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124) || 22 + biSize > dib.Length) return dib;
        int w = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(26, 4));
        int h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(30, 4)));
        int bpp = biSize >= 40 ? (dib[36] | (dib[37] << 8)) : (dib[32] | (dib[33] << 8));
        if (w < 1 || w > 8192 || h < 1 || h > 8192 || bpp < 1) return dib;
        int rowBytes = ((w * bpp + 31) / 32) * 4;
        int avail = dib.Length - 22 - biSize;
        int biSizeImage = biSize >= 40 ? BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(42, 4)) : 0;
        int imgRows = biSizeImage > 0 ? biSizeImage / rowBytes : avail / rowBytes;
        if (imgRows > h) imgRows = h;
        if (imgRows * rowBytes > avail) imgRows = avail / rowBytes;
        if (imgRows < 1) return dib;

        int len = 14 + biSize + imgRows * rowBytes;
        var b = new byte[len];
        b[0] = (byte)'B'; b[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2, 4), len);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(10, 4), 14);
        Buffer.BlockCopy(dib, 22, b, 14, biSize);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(22, 4), imgRows);
        if (biSize >= 40)
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(34, 4), imgRows * rowBytes);
        Buffer.BlockCopy(dib, 22 + biSize, b, 14 + biSize, imgRows * rowBytes);
        return b;
    }

    public static byte[] TrimImageAt(byte[] d, int off, int len)
    {
        if (len <= 0) return Array.Empty<byte>();
        var k = DetectKind(d, off);
        if (k == ImageFormatKind.Jpeg)
        {
            int eoi = LastEoi(d, off, len);
            if (eoi >= 0) return d[off..(eoi + 2)];
        }
        else if (k == ImageFormatKind.Png)
        {
            int iend = LastIend(d, off, len);
            if (iend >= 0) return d[off..(iend + 12)];
        }
        else if (k == ImageFormatKind.Bmp && off + 6 <= d.Length)
        {
            int bf = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(off + 2, 4));
            if (bf >= 26 && bf <= len) return d[off..(off + bf)];
        }
        else if (k == ImageFormatKind.Gif)
        {
            for (int i = off + len - 1; i >= off + 13; i--)
                if (d[i] == 0x3B) return d[off..(i + 1)];
        }
        return d[off..(off + len)];
    }

    public static int PlaceImage(byte[] img, ImageFormatKind ikind, byte[] padBytes, byte[] buf, int pos, int budget)
    {
        int pad = padBytes.Length;
        int start = pos;
        if ((long)img.Length + pad != budget)
            throw new InvalidOperationException($"Image {img.Length:N0} + pad {pad:N0} != budget {budget:N0}.");

        bool structural = false;
        if (ikind == ImageFormatKind.Jpeg && pad > 0)
        {
            int eoi = LastEoi(img, 0, img.Length);
            var parts = eoi >= 0 ? ComParts(pad) : null;
            if (eoi >= 0 && parts != null)
            {
                Buffer.BlockCopy(img, 0, buf, pos, eoi); pos += eoi;
                int consumed = 0;
                foreach (int t in parts)
                {
                    buf[pos++] = 0xFF; buf[pos++] = 0xFE;
                    buf[pos++] = (byte)(((t - 2) >> 8) & 0xFF); buf[pos++] = (byte)((t - 2) & 0xFF);
                    Buffer.BlockCopy(padBytes, consumed, buf, pos, t - 4);
                    consumed += t - 4; pos += t - 4;
                }
                buf[pos++] = 0xFF; buf[pos++] = 0xD9;
                structural = true;
            }
        }
        else if (ikind == ImageFormatKind.Png && pad > 0)
        {
            int iend = LastIend(img, 0, img.Length);
            if (iend >= 0 && pad >= 12)
            {
                int dataLen = pad - 12;
                Buffer.BlockCopy(img, 0, buf, pos, iend); pos += iend;
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(pos, 4), dataLen); pos += 4;
                buf[pos++] = (byte)'b'; buf[pos++] = (byte)'f'; buf[pos++] = (byte)'P'; buf[pos++] = (byte)'0';
                int typeAt = pos - 4;
                Buffer.BlockCopy(padBytes, 0, buf, pos, dataLen); pos += dataLen;
                uint crc = Checksums.Crc32(buf.AsSpan(typeAt, dataLen + 4));
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), crc); pos += 4;
                Buffer.BlockCopy(img, iend, buf, pos, img.Length - iend); pos += img.Length - iend;
                structural = true;
            }
        }

        if (!structural)
        {
            Buffer.BlockCopy(img, 0, buf, pos, img.Length); pos += img.Length;
            if (pad > 0) { Buffer.BlockCopy(padBytes, 0, buf, pos, pad); pos += pad; }
        }
        if (pos != start + budget)
            throw new InvalidOperationException($"Placement ended at {pos} != {start + budget}.");
        return pos;
    }

    public static List<int>? ComParts(int pad)
    {
        if (pad == 0) return new List<int>();
        if (pad < 4) return null;
        var parts = new List<int>();
        int rem = pad;
        while (rem > 0)
        {
            int t = Math.Min(rem, 65535);
            int left = rem - t;
            if (left > 0 && left < 4) t -= (4 - left);
            parts.Add(t);
            rem -= t;
        }
        return parts;
    }

    public static int LastEoi(byte[] d, int off, int len)
    {
        for (int i = off + len - 2; i >= off; i--)
            if (d[i] == 0xFF && d[i + 1] == 0xD9) return i;
        return -1;
    }

    public static int LastIend(byte[] d, int off, int len)
    {
        for (int i = off + len - 8; i >= off + 4; i--)
            if (d[i] == (byte)'I' && d[i + 1] == (byte)'E' && d[i + 2] == (byte)'N' && d[i + 3] == (byte)'D'
                && d[i - 4] == 0 && d[i - 3] == 0 && d[i - 2] == 0 && d[i - 1] == 0)
                return i - 4;
        return -1;
    }

    public static byte[] EncodeRawBitmapTo32BppBmp(RawBitmap bmp)
    {
        int rowBytes = bmp.Width * 4;
        int pixLen = rowBytes * bmp.Height;
        int total = 14 + 40 + pixLen;
        var data = new byte[total];
        data[0] = (byte)'B'; data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2, 4), total);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18, 4), bmp.Width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22, 4), bmp.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28, 2), 32);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(34, 4), pixLen);

        // Bottom-up BGRA rows
        int dst = 54;
        for (int y = bmp.Height - 1; y >= 0; y--)
        {
            int row = y * bmp.Width;
            for (int x = 0; x < bmp.Width; x++)
            {
                int argb = bmp.PixelsArgb[row + x];
                data[dst++] = (byte)(argb & 0xFF);
                data[dst++] = (byte)((argb >> 8) & 0xFF);
                data[dst++] = (byte)((argb >> 16) & 0xFF);
                data[dst++] = (byte)((argb >> 24) & 0xFF);
            }
        }
        return data;
    }
}
