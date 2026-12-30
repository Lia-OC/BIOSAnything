using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Legacy;

/// <summary>
/// Pure-managed decoder and encoder for Legacy BIOS boot logos:
/// - Award EPA v1 (136x84 / 136x126 16-color VGA 8x14 character-cell format)
/// - Award EPA v2 (<c>AWBM</c> 16-color 4-bit planar &amp; 256-color 8-bpp VGA DAC paletted)
/// - Uncompressed 24-bit and 8-bit Windows BMP (<c>BM</c>) helpers.
/// Zero <c>System.Drawing</c> dependencies — operates directly on <see cref="RawBitmap"/>.
/// </summary>
public static class LegacyLogoCodec
{
    /// <summary>Maximum Award EPA v1 dimensions in 8x14 character cells (800x840 pixels), shared by encoder and decoder.</summary>
    public const int EpaV1MaxCols = 100;
    public const int EpaV1MaxRows = 60;

    /// <summary>Standard 16-color VGA / EGA / CGA palette (packed 0xAARRGGBB).</summary>
    public static readonly int[] VgaPalette16 =
    {
        unchecked((int)0xFF000000), // 0: Black
        unchecked((int)0xFF0000AA), // 1: Blue
        unchecked((int)0xFF00AA00), // 2: Green
        unchecked((int)0xFF00AAAA), // 3: Cyan
        unchecked((int)0xFFAA0000), // 4: Red
        unchecked((int)0xFFAA00AA), // 5: Magenta
        unchecked((int)0xFFAA5500), // 6: Brown
        unchecked((int)0xFFAAAAAA), // 7: Light Gray
        unchecked((int)0xFF555555), // 8: Dark Gray
        unchecked((int)0xFF5555FF), // 9: Light Blue
        unchecked((int)0xFF55FF55), // 10: Light Green
        unchecked((int)0xFF55FFFF), // 11: Light Cyan
        unchecked((int)0xFFFF5555), // 12: Light Red
        unchecked((int)0xFFFF55FF), // 13: Light Magenta
        unchecked((int)0xFFFFFF55), // 14: Yellow
        unchecked((int)0xFFFFFFFF), // 15: White
    };

    /// <summary>
    /// Auto-detects and decodes Award <c>AWBM</c> (EPA v2), uncompressed Windows <c>BMP</c>,
    /// or Award EPA v1 into a <see cref="RawBitmap"/>.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out RawBitmap? bitmap, out ImageFormatKind format)
    {
        bitmap = null;
        format = ImageFormatKind.Unknown;

        if (data.Length >= 8 && data[0] == (byte)'A' && data[1] == (byte)'W' && data[2] == (byte)'B' && data[3] == (byte)'M')
        {
            if (TryDecodeAwbm(data, out bitmap))
            {
                format = ImageFormatKind.AwardAwbm;
                return true;
            }
        }

        if (data.Length >= 54 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            if (TryDecodeBmp(data, out bitmap))
            {
                format = ImageFormatKind.Bmp;
                return true;
            }
        }

        if (TryDecodeEpaV1(data, out bitmap))
        {
            format = ImageFormatKind.AwardEpa;
            return true;
        }

        return false;
    }

    // =========================================================================
    //  Award EPA v1 (VGA 8x14 character-cell 16-color format, e.g. 136x84 / 136x126)
    // =========================================================================

    public static bool TryDecodeEpaV1(ReadOnlySpan<byte> data, out RawBitmap? bitmap)
    {
        bitmap = null;
        if (data.Length < 4) return false;

        int cols = data[0];
        int rows = data[1];
        if (cols == 0 || rows == 0 || cols > EpaV1MaxCols || rows > EpaV1MaxRows)
            return false;

        int cells = cols * rows;
        int attrOffset = 2;
        int glyphOffset = attrOffset + cells;
        int requiredBytes = glyphOffset + cells * 14;
        if (data.Length < requiredBytes)
            return false;

        int width = cols * 8;
        int height = rows * 14;
        int[] pixels = new int[width * height];

        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int cellIdx = cy * cols + cx;
                byte attr = data[attrOffset + cellIdx];
                int fg = VgaPalette16[attr & 0x0F];
                int bg = VgaPalette16[(attr >> 4) & 0x0F];
                int gOff = glyphOffset + cellIdx * 14;

                for (int gy = 0; gy < 14; gy++)
                {
                    byte bits = data[gOff + gy];
                    int rowBase = (cy * 14 + gy) * width + cx * 8;
                    for (int gx = 0; gx < 8; gx++)
                        pixels[rowBase + gx] = (bits & (0x80 >> gx)) != 0 ? fg : bg;
                }
            }
        }

        bitmap = new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
        return true;
    }

    /// <summary>
    /// Encodes a <see cref="RawBitmap"/> into Award EPA v1 format (width multiple of 8, height multiple of 14).
    /// </summary>
    public static byte[] EncodeEpaV1(RawBitmap bitmap, bool appendAwardTag = true)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Width % 8 != 0 || bitmap.Height % 14 != 0)
            throw new ArgumentException($"EPA v1 requires width multiple of 8 and height multiple of 14 (got {bitmap.Width}x{bitmap.Height}).");
        if (bitmap.PixelsArgb.Length != bitmap.Width * bitmap.Height)
            throw new ArgumentException("RawBitmap pixel array length mismatch.");

        int cols = bitmap.Width / 8;
        int rows = bitmap.Height / 14;
        if (cols > EpaV1MaxCols || rows > EpaV1MaxRows)
            throw new ArgumentException($"EPA v1 dimensions exceed {EpaV1MaxCols}x{EpaV1MaxRows} character cells.");

        int cells = cols * rows;
        byte[] tag = appendAwardTag ? Encoding.ASCII.GetBytes("AWARD SOFTWARE") : Array.Empty<byte>();
        byte[] result = new byte[2 + cells + cells * 14 + tag.Length];
        result[0] = (byte)cols;
        result[1] = (byte)rows;

        int attrOff = 2;
        int glyphOff = attrOff + cells;
        Span<int> counts = stackalloc int[16];
        Span<byte> cellColorIdx = stackalloc byte[8 * 14];

        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                counts.Clear();
                for (int gy = 0; gy < 14; gy++)
                {
                    int rowBase = (cy * 14 + gy) * bitmap.Width + cx * 8;
                    for (int gx = 0; gx < 8; gx++)
                    {
                        byte idx = NearestPaletteIndex(bitmap.PixelsArgb[rowBase + gx], VgaPalette16);
                        cellColorIdx[gy * 8 + gx] = idx;
                        counts[idx]++;
                    }
                }

                // Pick top 2 colors in cell: most frequent = bg, second most frequent = fg
                int bgIdx = 0, bgCnt = -1;
                int fgIdx = 15, fgCnt = -1;
                for (int c = 0; c < 16; c++)
                {
                    if (counts[c] > bgCnt)
                    {
                        fgIdx = bgIdx; fgCnt = bgCnt;
                        bgIdx = c; bgCnt = counts[c];
                    }
                    else if (counts[c] > fgCnt)
                    {
                        fgIdx = c; fgCnt = counts[c];
                    }
                }
                if (fgCnt <= 0) fgIdx = bgIdx;

                int cellIdx = cy * cols + cx;
                result[attrOff + cellIdx] = (byte)((bgIdx << 4) | (fgIdx & 0x0F));

                int gOff = glyphOff + cellIdx * 14;
                for (int gy = 0; gy < 14; gy++)
                {
                    byte mask = 0;
                    for (int gx = 0; gx < 8; gx++)
                    {
                        int px = bitmap.PixelsArgb[(cy * 14 + gy) * bitmap.Width + cx * 8 + gx];
                        long dBg = ColorDistanceSq(px, VgaPalette16[bgIdx]);
                        long dFg = ColorDistanceSq(px, VgaPalette16[fgIdx]);
                        if (dFg < dBg)
                            mask |= (byte)(0x80 >> gx);
                    }
                    result[gOff + gy] = mask;
                }
            }
        }

        if (tag.Length > 0)
            Buffer.BlockCopy(tag, 0, result, 2 + cells + cells * 14, tag.Length);

        return result;
    }

    // =========================================================================
    //  Award EPA v2 ("AWBM" — 16-color 4-plane & 256-color 8-bpp paletted)
    // =========================================================================

    public static bool TryDecodeAwbm(ReadOnlySpan<byte> data, out RawBitmap? bitmap)
    {
        bitmap = null;
        if (data.Length < 8) return false;
        if (data[0] != (byte)'A' || data[1] != (byte)'W' || data[2] != (byte)'B' || data[3] != (byte)'M')
            return false;

        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
        if (width == 0 || height == 0 || width > 4096 || height > 4096)
            return false;

        int rowBytesPlanar = (width + 7) / 8;
        int planarSize = 4 * rowBytesPlanar * height;
        int paletted8Size = 768 + width * height;

        // 256-color AWBM: 8-byte header + 768-byte 6-bit VGA DAC palette + W*H 8-bpp pixels
        if (data.Length >= 8 + paletted8Size)
        {
            int[] palette = DecodeVgaDacPalette(data.Slice(8, 768), 256);
            int[] pixels = new int[width * height];
            ReadOnlySpan<byte> indices = data.Slice(8 + 768, width * height);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = palette[indices[i]];

            bitmap = new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
            return true;
        }

        // 16-color AWBM with embedded 48-byte 6-bit VGA DAC palette + 4 planar bitplanes per scanline
        if (data.Length >= 8 + 48 + planarSize)
        {
            int[] palette = DecodeVgaDacPalette(data.Slice(8, 48), 16);
            int[] pixels = DecodePlanar4(data.Slice(8 + 48, planarSize), width, height, rowBytesPlanar, palette);
            bitmap = new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
            return true;
        }

        // 16-color AWBM without embedded palette (uses standard 16-color VGA palette)
        if (data.Length >= 8 + planarSize)
        {
            int[] pixels = DecodePlanar4(data.Slice(8, planarSize), width, height, rowBytesPlanar, VgaPalette16);
            bitmap = new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
            return true;
        }

        return false;
    }

    /// <summary>Encodes a <see cref="RawBitmap"/> into Award EPA v2 (<c>AWBM</c>) 16-color 4-bit planar format.</summary>
    public static byte[] EncodeAwbm16(RawBitmap bitmap, bool includePalette = true, int[]? customPalette16 = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Width > ushort.MaxValue || bitmap.Height > ushort.MaxValue)
            throw new ArgumentException("Invalid bitmap dimensions for AWBM16.");
        if (bitmap.PixelsArgb.Length != bitmap.Width * bitmap.Height)
            throw new ArgumentException("RawBitmap pixel array length mismatch.");

        int[] palette = customPalette16 != null && customPalette16.Length == 16
            ? customPalette16
            : BuildPaletteFromBitmap(bitmap.PixelsArgb, 16, VgaPalette16);

        int rowBytes = (bitmap.Width + 7) / 8;
        int planarSize = 4 * rowBytes * bitmap.Height;
        int palBytes = includePalette ? 48 : 0;
        byte[] result = new byte[8 + palBytes + planarSize];

        result[0] = (byte)'A'; result[1] = (byte)'W'; result[2] = (byte)'B'; result[3] = (byte)'M';
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4, 2), (ushort)bitmap.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), (ushort)bitmap.Height);

        if (includePalette)
            EncodeVgaDacPalette(palette, result.AsSpan(8, 48));

        int dataOff = 8 + palBytes;
        for (int y = 0; y < bitmap.Height; y++)
        {
            int scanOff = dataOff + y * 4 * rowBytes;
            int rowBase = y * bitmap.Width;
            for (int x = 0; x < bitmap.Width; x++)
            {
                byte idx = NearestPaletteIndex(bitmap.PixelsArgb[rowBase + x], palette);
                int bytePos = x >> 3;
                byte bit = (byte)(0x80 >> (x & 7));
                for (int plane = 0; plane < 4; plane++)
                {
                    if ((idx & (1 << plane)) != 0)
                        result[scanOff + plane * rowBytes + bytePos] |= bit;
                }
            }
        }

        return result;
    }

    /// <summary>Encodes a <see cref="RawBitmap"/> into Award EPA v2 (<c>AWBM</c>) 256-color 8-bpp paletted format.</summary>
    public static byte[] EncodeAwbm256(RawBitmap bitmap, int[]? customPalette256 = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Width > ushort.MaxValue || bitmap.Height > ushort.MaxValue)
            throw new ArgumentException("Invalid bitmap dimensions for AWBM256.");
        if (bitmap.PixelsArgb.Length != bitmap.Width * bitmap.Height)
            throw new ArgumentException("RawBitmap pixel array length mismatch.");

        int[] palette = customPalette256 != null && customPalette256.Length == 256
            ? customPalette256
            : BuildPaletteFromBitmap(bitmap.PixelsArgb, 256, BuildDefault256Palette());

        byte[] result = new byte[8 + 768 + bitmap.Width * bitmap.Height];
        result[0] = (byte)'A'; result[1] = (byte)'W'; result[2] = (byte)'B'; result[3] = (byte)'M';
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4, 2), (ushort)bitmap.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), (ushort)bitmap.Height);

        EncodeVgaDacPalette(palette, result.AsSpan(8, 768));

        int pixelOff = 8 + 768;
        for (int i = 0; i < bitmap.PixelsArgb.Length; i++)
            result[pixelOff + i] = NearestPaletteIndex(bitmap.PixelsArgb[i], palette);

        return result;
    }

    // =========================================================================
    //  Uncompressed Windows BMP Helpers (24-bit BGR, 8-bit Paletted, 4-bit Paletted)
    // =========================================================================

    public static bool TryDecodeBmp(ReadOnlySpan<byte> data, out RawBitmap? bitmap)
    {
        bitmap = null;
        if (data.Length < 54 || data[0] != (byte)'B' || data[1] != (byte)'M')
            return false;

        int pixelOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(10, 4));
        int dibSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
        if (dibSize < 40 || 14 + dibSize > data.Length)
            return false;

        int width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
        bool topDown = rawHeight < 0;
        // Math.Abs(int.MinValue) throws OverflowException; widen before negating so a crafted
        // biHeight of 0x80000000 is rejected by the range check instead of escaping the decoder.
        long heightL = Math.Abs((long)rawHeight);
        if (heightL <= 0 || heightL > 8192)
            return false;
        int height = (int)heightL;
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2));
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(30, 4));
        uint colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(46, 4));

        if (planes != 1 || compression != 0 || width <= 0 || height <= 0 || width > 8192 || height > 8192)
            return false;
        if (bpp != 24 && bpp != 8 && bpp != 4 && bpp != 32)
            return false;

        int stride = ((width * bpp + 31) / 32) * 4;
        if (pixelOffset < 14 + dibSize || (long)pixelOffset + (long)stride * height > data.Length)
            return false;

        int[]? palette = null;
        if (bpp <= 8)
        {
            int palCount = colorsUsed != 0 ? (int)Math.Min(colorsUsed, 256u) : (1 << bpp);
            int palOff = 14 + dibSize;
            if (palOff + palCount * 4 > data.Length)
                return false;
            palette = new int[1 << bpp];
            for (int i = 0; i < palCount; i++)
            {
                byte b = data[palOff + i * 4];
                byte g = data[palOff + i * 4 + 1];
                byte r = data[palOff + i * 4 + 2];
                palette[i] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b));
            }
        }

        int[] pixels = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            int srcY = topDown ? y : (height - 1 - y);
            int rowOff = pixelOffset + srcY * stride;
            int dstRow = y * width;

            if (bpp == 24)
            {
                for (int x = 0; x < width; x++)
                {
                    byte b = data[rowOff + x * 3];
                    byte g = data[rowOff + x * 3 + 1];
                    byte r = data[rowOff + x * 3 + 2];
                    pixels[dstRow + x] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b));
                }
            }
            else if (bpp == 32)
            {
                for (int x = 0; x < width; x++)
                {
                    byte b = data[rowOff + x * 4];
                    byte g = data[rowOff + x * 4 + 1];
                    byte r = data[rowOff + x * 4 + 2];
                    byte a = data[rowOff + x * 4 + 3];
                    pixels[dstRow + x] = unchecked((int)(((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b));
                }
            }
            else if (bpp == 8)
            {
                for (int x = 0; x < width; x++)
                    pixels[dstRow + x] = palette![data[rowOff + x]];
            }
            else if (bpp == 4)
            {
                for (int x = 0; x < width; x++)
                {
                    byte packed = data[rowOff + (x >> 1)];
                    int idx = (x & 1) == 0 ? (packed >> 4) : (packed & 0x0F);
                    pixels[dstRow + x] = palette![idx];
                }
            }
        }

        bitmap = new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
        return true;
    }

    /// <summary>Encodes a <see cref="RawBitmap"/> as an uncompressed bottom-up 24-bit Windows BMP.</summary>
    public static byte[] EncodeBmp24(RawBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.PixelsArgb.Length != bitmap.Width * bitmap.Height)
            throw new ArgumentException("Invalid RawBitmap.");

        int stride = ((bitmap.Width * 24 + 31) / 32) * 4;
        int pixelBytes = stride * bitmap.Height;
        int fileSize = 54 + pixelBytes;
        byte[] bmp = new byte[fileSize];

        WriteBmpHeaders(bmp, bitmap.Width, bitmap.Height, 24, 54, pixelBytes, 0);

        for (int y = 0; y < bitmap.Height; y++)
        {
            int dstRow = 54 + (bitmap.Height - 1 - y) * stride;
            int srcRow = y * bitmap.Width;
            for (int x = 0; x < bitmap.Width; x++)
            {
                int argb = bitmap.PixelsArgb[srcRow + x];
                bmp[dstRow + x * 3] = (byte)(argb & 0xFF);
                bmp[dstRow + x * 3 + 1] = (byte)((argb >> 8) & 0xFF);
                bmp[dstRow + x * 3 + 2] = (byte)((argb >> 16) & 0xFF);
            }
        }

        return bmp;
    }

    /// <summary>Encodes a <see cref="RawBitmap"/> as an uncompressed bottom-up 8-bit paletted Windows BMP.</summary>
    public static byte[] EncodeBmp8(RawBitmap bitmap, int[]? customPalette256 = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.PixelsArgb.Length != bitmap.Width * bitmap.Height)
            throw new ArgumentException("Invalid RawBitmap.");

        int[] palette = customPalette256 != null && customPalette256.Length == 256
            ? customPalette256
            : BuildPaletteFromBitmap(bitmap.PixelsArgb, 256, BuildDefault256Palette());

        int stride = ((bitmap.Width * 8 + 31) / 32) * 4;
        int pixelBytes = stride * bitmap.Height;
        int pixelOffset = 54 + 256 * 4;
        byte[] bmp = new byte[pixelOffset + pixelBytes];

        WriteBmpHeaders(bmp, bitmap.Width, bitmap.Height, 8, pixelOffset, pixelBytes, 256);

        for (int i = 0; i < 256; i++)
        {
            int argb = palette[i];
            int off = 54 + i * 4;
            bmp[off] = (byte)(argb & 0xFF);
            bmp[off + 1] = (byte)((argb >> 8) & 0xFF);
            bmp[off + 2] = (byte)((argb >> 16) & 0xFF);
            bmp[off + 3] = 0;
        }

        for (int y = 0; y < bitmap.Height; y++)
        {
            int dstRow = pixelOffset + (bitmap.Height - 1 - y) * stride;
            int srcRow = y * bitmap.Width;
            for (int x = 0; x < bitmap.Width; x++)
                bmp[dstRow + x] = NearestPaletteIndex(bitmap.PixelsArgb[srcRow + x], palette);
        }

        return bmp;
    }

    // =========================================================================
    //  Internal Palette & Planar Helpers
    // =========================================================================

    private static void WriteBmpHeaders(byte[] bmp, int width, int height, ushort bpp, int pixelOffset, int pixelBytes, uint colorsUsed)
    {
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), (uint)pixelOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40u); // BITMAPINFOHEADER
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(30, 4), 0u); // BI_RGB
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(34, 4), (uint)pixelBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(46, 4), colorsUsed);
    }

    private static int[] DecodeVgaDacPalette(ReadOnlySpan<byte> dacBytes, int colors)
    {
        int[] pal = new int[colors];
        for (int i = 0; i < colors; i++)
        {
            int r6 = dacBytes[i * 3] & 0x3F;
            int g6 = dacBytes[i * 3 + 1] & 0x3F;
            int b6 = dacBytes[i * 3 + 2] & 0x3F;
            int r = (r6 << 2) | (r6 >> 4);
            int g = (g6 << 2) | (g6 >> 4);
            int b = (b6 << 2) | (b6 >> 4);
            pal[i] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b));
        }
        return pal;
    }

    private static void EncodeVgaDacPalette(int[] palette, Span<byte> dacBytes)
    {
        for (int i = 0; i < palette.Length; i++)
        {
            int argb = palette[i];
            dacBytes[i * 3] = (byte)(((argb >> 16) & 0xFF) >> 2);
            dacBytes[i * 3 + 1] = (byte)(((argb >> 8) & 0xFF) >> 2);
            dacBytes[i * 3 + 2] = (byte)((argb & 0xFF) >> 2);
        }
    }

    private static int[] DecodePlanar4(ReadOnlySpan<byte> planar, int width, int height, int rowBytes, int[] palette)
    {
        int[] pixels = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            int scanOff = y * 4 * rowBytes;
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int bytePos = x >> 3;
                byte bit = (byte)(0x80 >> (x & 7));
                int idx = 0;
                for (int plane = 0; plane < 4; plane++)
                {
                    if ((planar[scanOff + plane * rowBytes + bytePos] & bit) != 0)
                        idx |= 1 << plane;
                }
                pixels[rowBase + x] = palette[idx];
            }
        }
        return pixels;
    }

    private static int[] BuildDefault256Palette()
    {
        int[] pal = new int[256];
        Array.Copy(VgaPalette16, pal, 16);
        int idx = 16;
        // 6x6x6 RGB color cube (216 colors)
        for (int r = 0; r < 6; r++)
            for (int g = 0; g < 6; g++)
                for (int b = 0; b < 6; b++)
                {
                    uint rv = (uint)(r * 51);
                    uint gv = (uint)(g * 51);
                    uint bv = (uint)(b * 51);
                    pal[idx++] = unchecked((int)(0xFF000000u | (rv << 16) | (gv << 8) | bv));
                }
        // 24 grayscale ramp entries
        for (int k = 0; k < 24; k++)
        {
            uint v = (uint)(8 + k * 10);
            pal[idx++] = unchecked((int)(0xFF000000u | (v << 16) | (v << 8) | v));
        }
        return pal;
    }

    private static int[] BuildPaletteFromBitmap(int[] pixels, int maxColors, int[] fallback)
    {
        var distinct = new List<int>(maxColors);
        var seen = new HashSet<int>();
        for (int i = 0; i < pixels.Length; i++)
        {
            int opaque = unchecked((int)(0xFF000000u | ((uint)pixels[i] & 0x00FFFFFFu)));
            if (seen.Add(opaque))
            {
                distinct.Add(opaque);
                if (distinct.Count > maxColors)
                    return fallback;
            }
        }

        int[] pal = new int[maxColors];
        for (int i = 0; i < distinct.Count; i++)
            pal[i] = distinct[i];
        for (int i = distinct.Count; i < maxColors; i++)
            pal[i] = fallback[i % fallback.Length];
        return pal;
    }

    private static byte NearestPaletteIndex(int argb, int[] palette)
    {
        int best = 0;
        long bestDist = long.MaxValue;
        for (int i = 0; i < palette.Length; i++)
        {
            long d = ColorDistanceSq(argb, palette[i]);
            if (d == 0) return (byte)i;
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return (byte)best;
    }

    private static long ColorDistanceSq(int c1, int c2)
    {
        long dr = ((c1 >> 16) & 0xFF) - ((c2 >> 16) & 0xFF);
        long dg = ((c1 >> 8) & 0xFF) - ((c2 >> 8) & 0xFF);
        long db = (c1 & 0xFF) - (c2 & 0xFF);
        return dr * dr + dg * dg + db * db;
    }
}
