using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>
/// Parsed PCI Expansion / Option ROM entry (Legacy x86 VBIOS/RAID/PXE or UEFI GOP/EFI OpROM).
/// </summary>
public sealed class OptionRomEntry
{
    public int Offset { get; init; }
    public int TotalSize { get; init; }
    public byte InitSize512 { get; init; }
    public ushort PcirOffset { get; init; }
    public ushort VendorId { get; init; }
    public ushort DeviceId { get; init; }
    public ushort StructureLength { get; init; }
    public byte StructureRevision { get; init; }
    public uint ClassCode { get; init; }
    public ushort ImageLength512 { get; init; }
    public ushort CodeRevision { get; init; }
    public byte CodeType { get; init; }
    public byte Indicator { get; init; }
    public bool IsLastImage => (Indicator & 0x80) != 0;
    public bool ChecksumValid { get; init; }
    public string CodeTypeName => CodeType switch
    {
        0x00 => "PC-AT x86 Legacy",
        0x01 => "Open Firmware",
        0x02 => "HP PA-RISC",
        0x03 => "EFI / UEFI",
        _ => $"Unknown (0x{CodeType:X2})",
    };

    public string DisplayId => $"{VendorId:X4}:{DeviceId:X4} ({CodeTypeName}, {TotalSize} B)";
}

/// <summary>
/// Scanner, validator, checksum repairer, extractor, and safe in-place replacer for PCI Option ROMs (0x55 0xAA + PCIR).
/// </summary>
public static class OptionRomParser
{
    public const ushort RomSignature = 0xAA55;
    public const uint PcirSignature = 0x52494350u; // "PCIR"

    /// <summary>
    /// Scans <paramref name="buffer"/> for valid PCI Option ROMs (including chained multi-image ROMs).
    /// </summary>
    public static List<OptionRomEntry> Scan(ReadOnlySpan<byte> buffer, bool aligned512Only = false)
    {
        var results = new List<OptionRomEntry>();
        int step = aligned512Only ? 512 : 1;
        int pos = 0;

        while (pos + 512 <= buffer.Length)
        {
            if (buffer[pos] == 0x55 && buffer[pos + 1] == 0xAA && TryParseAt(buffer, pos, out var entry) && entry != null)
            {
                results.Add(entry);
                // Advance cleanly to next chained image (or past current image)
                pos += Math.Max(512, entry.TotalSize);
                if (aligned512Only && (pos & 511) != 0)
                    pos = BinaryCursor.AlignUp(pos, 512);
            }
            else
            {
                pos += step;
            }
        }

        return results;
    }

    /// <summary>
    /// Attempts to parse a single PCI Option ROM starting at <paramref name="offset"/>.
    /// </summary>
    public static bool TryParseAt(ReadOnlySpan<byte> buffer, int offset, out OptionRomEntry? entry)
    {
        entry = null;
        if (offset < 0 || offset + 0x40 > buffer.Length)
            return false;

        if (BinaryCursor.ReadU16LE(buffer, offset) != RomSignature)
            return false;

        byte initSize512 = buffer[offset + 2];
        ushort pcirOff = BinaryCursor.ReadU16LE(buffer, offset + 0x18);
        if (pcirOff < 0x1A || pcirOff > 0x1000 || offset + pcirOff + 24 > buffer.Length)
            return false;

        int p = offset + pcirOff;
        if (BinaryCursor.ReadU32LE(buffer, p) != PcirSignature)
            return false;

        ushort vid = BinaryCursor.ReadU16LE(buffer, p + 4);
        ushort did = BinaryCursor.ReadU16LE(buffer, p + 6);
        ushort structLen = BinaryCursor.ReadU16LE(buffer, p + 10);
        byte structRev = buffer[p + 12];
        uint classCode = (uint)(buffer[p + 13] | (buffer[p + 14] << 8) | (buffer[p + 15] << 16));
        ushort imgLen512 = BinaryCursor.ReadU16LE(buffer, p + 16);
        ushort codeRev = BinaryCursor.ReadU16LE(buffer, p + 18);
        byte codeType = buffer[p + 20];
        byte indicator = buffer[p + 21];

        if (structLen < 24 || structLen > 64)
            return false;

        int blocks = imgLen512 > 0 ? imgLen512 : initSize512;
        if (blocks == 0)
            return false;

        int totalSize = blocks * 512;
        if (offset + totalSize > buffer.Length)
            return false;

        bool checksumValid = codeType != 0x00 || VerifyChecksum(buffer.Slice(offset, totalSize));

        entry = new OptionRomEntry
        {
            Offset = offset,
            TotalSize = totalSize,
            InitSize512 = initSize512,
            PcirOffset = pcirOff,
            VendorId = vid,
            DeviceId = did,
            StructureLength = structLen,
            StructureRevision = structRev,
            ClassCode = classCode,
            ImageLength512 = imgLen512,
            CodeRevision = codeRev,
            CodeType = codeType,
            Indicator = indicator,
            ChecksumValid = checksumValid,
        };
        return true;
    }

    public static bool VerifyChecksum(ReadOnlySpan<byte> romImage) =>
        romImage.Length >= 512 && Checksums.VerifySum8(romImage);

    /// <summary>
    /// Repairs the legacy x86 Option ROM 8-bit zero-sum checksum by setting the final byte of <paramref name="romImage"/>.
    /// </summary>
    public static byte RepairChecksum(Span<byte> romImage)
    {
        if (romImage.Length < 512)
            throw new ArgumentException("Option ROM image must be at least 512 bytes.", nameof(romImage));
        return Checksums.FixSum8InPlace(romImage, romImage.Length - 1);
    }

    public static byte[] Extract(ReadOnlySpan<byte> buffer, OptionRomEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return buffer.Slice(entry.Offset, entry.TotalSize).ToArray();
    }

    /// <summary>
    /// Replaces <paramref name="target"/> inside a copy of <paramref name="buffer"/> with <paramref name="replacement"/>
    /// (must fit within <c>target.TotalSize</c>). Pads trailing unused space with 0xFF and repairs legacy x86 checksum if requested.
    /// </summary>
    public static byte[] ReplaceInCopy(
        ReadOnlySpan<byte> buffer,
        OptionRomEntry target,
        ReadOnlySpan<byte> replacement,
        bool fixChecksum = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (replacement.Length < 512 || (replacement.Length % 512) != 0)
            throw new ArgumentException("Replacement Option ROM must be a non-empty multiple of 512 bytes.", nameof(replacement));
        if (replacement.Length > target.TotalSize)
            throw new InvalidOperationException($"Replacement Option ROM ({replacement.Length} B) exceeds target slot ({target.TotalSize} B).");
        if (!TryParseAt(replacement, 0, out var parsedRep) || parsedRep == null)
            throw new InvalidDataException("Replacement bytes do not form a valid PCI Option ROM (0x55AA + PCIR).");

        byte[] copy = buffer.ToArray();
        replacement.CopyTo(copy.AsSpan(target.Offset, replacement.Length));

        if (fixChecksum && parsedRep.CodeType == 0x00)
            RepairChecksum(copy.AsSpan(target.Offset, replacement.Length));

        int leftover = target.TotalSize - replacement.Length;
        if (leftover > 0)
            copy.AsSpan(target.Offset + replacement.Length, leftover).Fill(0xFF);

        return copy;
    }
}
