using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// Hexadecimal formatting, parsing, little-endian integer packing, and digest helpers.
/// </summary>
public static class HexUtil
{
    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    public static string ToHex(byte[] buffer, int offset, int length) =>
        Convert.ToHexString(buffer.AsSpan(offset, length));

    public static byte[] Slice(byte[] buffer, int offset, int length)
    {
        var copy = new byte[length];
        Buffer.BlockCopy(buffer, offset, copy, 0, length);
        return copy;
    }

    public static ulong ReadLE(ReadOnlySpan<byte> data, int offset, int size)
    {
        if (size < 1 || size > 8) throw new ArgumentOutOfRangeException(nameof(size));
        ulong value = 0;
        for (int i = size - 1; i >= 0; i--)
            value = (value << 8) | data[offset + i];
        return value;
    }

    public static byte[] WriteLE(int size, ulong value)
    {
        if (size < 1 || size > 8) throw new ArgumentOutOfRangeException(nameof(size));
        var result = new byte[size];
        for (int i = 0; i < size; i++)
        {
            result[i] = (byte)(value & 0xFF);
            value >>= 8;
        }
        return result;
    }

    public static bool TryParseHex(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text)) return false;

        string cleaned = text.Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[2..];
        cleaned = cleaned.Replace(" ", "").Replace("-", "").Replace("_", "");
        if (cleaned.Length == 0 || (cleaned.Length & 1) != 0)
            return false;

        var buf = new byte[cleaned.Length / 2];
        for (int i = 0; i < buf.Length; i++)
        {
            if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out buf[i]))
                return false;
        }

        bytes = buf;
        return true;
    }

    public static string FormatHexDump(ReadOnlySpan<byte> data, long baseOffset = 0, int bytesPerLine = 16)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < data.Length; i += bytesPerLine)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:X8}  ", baseOffset + i);
            int lineLen = Math.Min(bytesPerLine, data.Length - i);
            for (int j = 0; j < bytesPerLine; j++)
            {
                if (j < lineLen) sb.AppendFormat(CultureInfo.InvariantCulture, "{0:X2} ", data[i + j]);
                else sb.Append("   ");
                if (j == 7) sb.Append(' ');
            }
            sb.Append(" |");
            for (int j = 0; j < lineLen; j++)
            {
                byte b = data[i + j];
                sb.Append(b >= 0x20 && b <= 0x7E ? (char)b : '.');
            }
            sb.AppendLine("|");
        }
        return sb.ToString();
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string ComputeMd5Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
}
