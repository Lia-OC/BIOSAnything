using System.Buffers.Binary;

namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// Firmware checksum and CRC primitives used across UEFI (FV/FFS/FIT/ACPI/SMBIOS/AMD $PSP/$BHD/Dell PFS)
/// and Legacy BIOSes (AMIBIOS6/8, Award LHA/6.00PG, Phoenix 4.0, PCI Option ROMs, Intel/AMD microcode).
/// </summary>
public static class Checksums
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>8-bit additive byte sum (mod 256). Used by FFS, ACPI, SMBIOS, Option ROM, Award LHA headers, AMI/Award ROMs.</summary>
    public static byte Sum8(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i++) sum += data[i];
        return (byte)(sum & 0xFF);
    }

    /// <summary>Computes the 8-bit two's-complement corrector byte such that (Sum8(data) + corrector) mod 256 == 0.</summary>
    public static byte FixSum8(ReadOnlySpan<byte> dataWithoutChecksumByte) =>
        (byte)((0x100u - Sum8(dataWithoutChecksumByte)) & 0xFFu);

    /// <summary>Computes and writes the 8-bit zero-sum corrector byte at <paramref name="checksumOffset"/>.</summary>
    public static byte FixSum8InPlace(Span<byte> buffer, int checksumOffset)
    {
        buffer[checksumOffset] = 0;
        byte c = FixSum8(buffer);
        buffer[checksumOffset] = c;
        return c;
    }

    public static bool VerifySum8(ReadOnlySpan<byte> data) => Sum8(data) == 0;

    /// <summary>16-bit little-endian word additive sum (mod 65536). Used by UEFI FV headers and Phoenix global ROM checksums.</summary>
    public static ushort Sum16LE(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        for (; i + 1 < data.Length; i += 2)
            sum += BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(i, 2));
        if (i < data.Length)
            sum += data[i];
        return (ushort)(sum & 0xFFFF);
    }

    /// <summary>Computes the 16-bit LE corrector word such that (Sum16LE(data) + corrector) mod 65536 == 0.</summary>
    public static ushort FixSum16LE(ReadOnlySpan<byte> dataWithoutChecksumWord) =>
        (ushort)((0x10000u - Sum16LE(dataWithoutChecksumWord)) & 0xFFFFu);

    /// <summary>Computes and writes the 16-bit LE zero-sum corrector word at <paramref name="checksumOffset"/>.</summary>
    public static ushort FixSum16LEInPlace(Span<byte> buffer, int checksumOffset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(checksumOffset, 2), 0);
        ushort c = FixSum16LE(buffer);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(checksumOffset, 2), c);
        return c;
    }

    public static bool VerifySum16LE(ReadOnlySpan<byte> data) => Sum16LE(data) == 0;

    /// <summary>32-bit little-endian DWORD additive sum (mod 2^32). Used by Intel Microcode (must equal 0) and AMD MPB.</summary>
    public static uint Sum32LE(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i + 3 < data.Length; i += 4)
            sum += BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
        return sum;
    }

    public static bool VerifySum32LE(ReadOnlySpan<byte> data) => Sum32LE(data) == 0;

    /// <summary>
    /// Standard Fletcher-32 checksum over 16-bit LE words. Required for AMD $PSP / $PL2 / $BHD / $BL2 directory headers
    /// (computed starting at byte offset 0x08 through end of directory table).
    /// </summary>
    public static uint Fletcher32(ReadOnlySpan<byte> data)
    {
        uint c0 = 0xFFFF;
        uint c1 = 0xFFFF;
        int words = data.Length / 2;
        int idx = 0;

        while (words > 0)
        {
            int chunk = words > 359 ? 359 : words;
            words -= chunk;
            for (int i = 0; i < chunk; i++)
            {
                c0 += BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(idx, 2));
                c1 += c0;
                idx += 2;
            }
            c0 = (c0 & 0xFFFF) + (c0 >> 16);
            c1 = (c1 & 0xFFFF) + (c1 >> 16);
        }

        if ((data.Length & 1) != 0)
        {
            c0 += data[idx];
            c1 += c0;
        }

        c0 = (c0 & 0xFFFF) + (c0 >> 16);
        c1 = (c1 & 0xFFFF) + (c1 >> 16);
        return (c1 << 16) | c0;
    }

    /// <summary>CRC-16-ARC / IBM (poly 0xA001 reflected, init 0x0000). Required for Award LHA FileCrc16.</summary>
    public static ushort Crc16Arc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0x0000;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    /// <summary>Standard IEEE 802.3 CRC-32 (poly 0xEDB88320 reflected). Used by UEFI CRC32 sections, PNG chunks, Dell PFS.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint v = i;
            for (int k = 0; k < 8; k++)
                v = (v & 1) != 0 ? 0xEDB88320u ^ (v >> 1) : v >> 1;
            table[i] = v;
        }
        return table;
    }
}
