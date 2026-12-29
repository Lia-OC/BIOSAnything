using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.Award;

/// <summary>
/// Metadata entry describing a standard Award / Phoenix-Award CBROM Module ID.
/// </summary>
public readonly record struct AwardModuleDescriptor(
    ushort ModuleId,
    string CbRomSwitch,
    string Description,
    FirmwareNodeKind NodeKind,
    bool IsCoreSizeLocked = false);

/// <summary>
/// Complete Award 4.51PG &amp; Phoenix-Award 6.00PG CBROM Module ID catalog.
/// </summary>
public static class AwardModuleCatalog
{
    public static AwardModuleDescriptor Describe(ushort moduleId, string? filename = null)
    {
        if (moduleId == 0x5000)
            return new(0x5000, "/MAIN", "System BIOS (original.tmp / SYSBIOS.BIN)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true);
        if (moduleId == 0x4000)
            return new(0x4000, "/EPA", "EPA Boot Logo", FirmwareNodeKind.LegacyModule);
        if (moduleId == 0x4001)
            return new(0x4001, "/NCPUCODE", "CPU Microcode (NCPUCODE.BIN)", FirmwareNodeKind.MicrocodeBank);
        if (moduleId == 0x4003 && (string.IsNullOrEmpty(filename) || filename.Contains("ACPI", StringComparison.OrdinalIgnoreCase)))
            return new(0x4003, "/ACPI", "ACPI Table Module (time_field 0x4003)", FirmwareNodeKind.AcpiTable);
        if (moduleId is >= 0x4002 and <= 0x4007)
            return new(moduleId, $"/OEM{moduleId - 0x4002}", $"OEM Module {moduleId - 0x4002}", FirmwareNodeKind.LegacyModule);
        if (moduleId == 0x400E && !string.IsNullOrEmpty(filename) && filename.Contains("YGROUP", StringComparison.OrdinalIgnoreCase))
            return new(0x400E, "/YGROUP", "YGROUP Extension Code (time_field 0x400E)", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0x4008 and <= 0x400E)
            return new(moduleId, $"/EPA{moduleId - 0x4007}", $"Secondary EPA / Logo {moduleId - 0x4007}", FirmwareNodeKind.LegacyModule);
        if (moduleId is 0x400F or 0x4010)
            return new(moduleId, moduleId == 0x400F ? "/LOGO" : "/LOGO1", "Full-Screen Boot Logo", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0x4011 and <= 0x401F)
            return new(moduleId, "/ISA", "ISA Option ROM / Extension", FirmwareNodeKind.OptionRom);
        if (moduleId is >= 0x4020 and <= 0x4028)
            return new(moduleId, "/PCI", "PCI Option ROM (VGA/RAID/PXE)", FirmwareNodeKind.OptionRom);
        if (moduleId is >= 0x4029 and <= 0x4032)
            return new(moduleId, "/GROUP", $"GROUP ROM (time_field 0x{moduleId:X4})", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0x4040 and <= 0x404F)
            return new(moduleId, "/GV3", "Intel SpeedStep (GV3) / VSA", FirmwareNodeKind.LegacyModule);
        if (moduleId == 0x4060)
            return new(0x4060, "/ACPI", "ACPI Table Module (ACPITBL.BIN)", FirmwareNodeKind.AcpiTable);
        if (moduleId == 0x407F)
            return new(0x407F, "/XGROUP", "XGROUP Extension Code (awardext.rom)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true);
        if (moduleId is >= 0x4070 and <= 0x407E)
            return new(moduleId, "/YGROUP", "YGROUP / MIB / SLP Extension", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0x4080 and <= 0x4085)
        {
            if (!string.IsNullOrEmpty(filename) && filename.Contains("awardext", StringComparison.OrdinalIgnoreCase))
                return new(moduleId, "/XGROUP", "Award Extension ROM (awardext.rom)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true);
            return new(moduleId, "/VGA", $"VGA Option ROM / Extension (0x{moduleId:X4})", FirmwareNodeKind.OptionRom);
        }
        if (moduleId is >= 0x4086 and <= 0x409F)
        {
            if (!string.IsNullOrEmpty(filename) && filename.Contains("awardeyt", StringComparison.OrdinalIgnoreCase))
                return new(moduleId, "/XGROUP", "Award Extension ROM (awardeyt.rom)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true);
            return new(moduleId, "/PCI", $"PCI Option ROM / Extension (0x{moduleId:X4})", FirmwareNodeKind.OptionRom);
        }
        if (moduleId == 0x6000)
            return new(0x6000, "/FLASH", "Built-in BIOS Flash Utility", FirmwareNodeKind.LegacyModule);
        if (moduleId == 0x7000)
            return new(0x7000, "/EXT", "Extended System BIOS / Helper", FirmwareNodeKind.LegacyModule);
        if (moduleId >= 0x8000)
            return new(moduleId, "/HOLE", $"Fixed ROM Hole 0x{moduleId:X4}", FirmwareNodeKind.RawData);

        if (!string.IsNullOrEmpty(filename))
        {
            if (filename.Equals("original.tmp", StringComparison.OrdinalIgnoreCase))
                return new(moduleId, "/MAIN", "System BIOS (original.tmp)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true);
            if (filename.Contains("CPUCODE", StringComparison.OrdinalIgnoreCase))
                return new(moduleId, "/NCPUCODE", "CPU Microcode", FirmwareNodeKind.MicrocodeBank);
            if (filename.Contains("ACPI", StringComparison.OrdinalIgnoreCase))
                return new(moduleId, "/ACPI", "ACPI Table Module", FirmwareNodeKind.AcpiTable);
        }

        return new(moduleId, $"/ID_{moduleId:X4}", $"Award Module 0x{moduleId:X4}", FirmwareNodeKind.LegacyModule);
    }
}

/// <summary>
/// Parsed Award LHA Level-0 / Level-1 module entry in an Award 4.51PG / Phoenix-Award 6.00PG ROM.
/// </summary>
public sealed class AwardModuleEntry
{
    public int Index { get; set; }
    public string NodeId { get; set; } = "";
    public int RomOffset { get; set; }
    public int BaseHeaderSize { get; set; }        // byte[0] value; total base header = BaseHeaderSize + 2
    public int TotalHeaderLength { get; set; }     // Base header + Level-1 extended headers
    public byte HeaderChecksum { get; set; }
    public bool HeaderChecksumValid { get; set; }
    public string Method { get; set; } = "-lh5-";  // "-lh5-" or "-lh0-"
    public CodecId Codec => Method == "-lh0-" ? CodecId.Lh0 : CodecId.Lh5;
    public int SkipSize { get; set; }              // Compressed payload + ext headers
    public int CompressedSize { get; set; }
    public int UncompressedSize { get; set; }
    public ushort LoadOffset { get; set; }
    public ushort ModuleId { get; set; }           // LoadSegment / Award Type ID (e.g., 0x5000, 0x4000, 0x4001)
    public byte Attribute { get; set; } = 0x20;
    public byte LevelId { get; set; } = 0x01;
    public string Filename { get; set; } = "";
    public ushort FileCrc16 { get; set; }
    public byte OsId { get; set; } = 0x20;
    public bool HasTrailing2ByteChecksum { get; set; }
    public ushort TrailingChecksum { get; set; }
    public int TotalDiskFootprint => TotalHeaderLength + CompressedSize + (HasTrailing2ByteChecksum ? 2 : 0);
    public bool IsFixedAddress => ModuleId >= 0x8000;
    public byte[] RawHeader { get; set; } = Array.Empty<byte>();
    public byte[] CompressedData { get; set; } = Array.Empty<byte>();
    public byte[]? DecompressedData { get; set; }
    public bool IsModified { get; set; }
}

/// <summary>
/// Exact Award LHA Level-0 &amp; Level-1 module chain parser and writer.
/// Handles `-lh5-` / `-lh0-`, 8-bit HeaderChecksum, repurposed DOS Time/Date (LoadOffset / ModuleId),
/// CRC-16-ARC uncompressed verification, `OsId = 0x20`, Level-1 extended headers, and Award 6.00PG 2-byte trailing checksums.
/// </summary>
public static class AwardLhaContainer
{
    public static bool TryParseModuleAt(ReadOnlySpan<byte> rom, int offset, int maxEnd, out AwardModuleEntry? entry)
    {
        entry = null;
        if (offset < 0 || offset + 24 > maxEnd || maxEnd > rom.Length)
            return false;

        byte hdrSize = rom[offset + 0x00];
        if (hdrSize < 20 || offset + 2 + hdrSize > maxEnd)
            return false;

        byte storedCksum = rom[offset + 0x01];
        string method = Encoding.ASCII.GetString(rom.Slice(offset + 0x02, 5));
        if (method != "-lh5-" && method != "-lh0-")
            return false;

        byte computedCksum = Checksums.Sum8(rom.Slice(offset + 0x02, hdrSize));
        bool hdrOk = computedCksum == storedCksum;

        uint skipSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(offset + 0x07, 4));
        uint origSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(offset + 0x0B, 4));
        ushort loadOffset = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(offset + 0x0F, 2));
        ushort moduleId = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(offset + 0x11, 2));
        byte attr = rom[offset + 0x13];
        byte levelId = rom[offset + 0x14];
        byte nameLen = rom[offset + 0x15];

        if (levelId > 1) return false;
        if (0x16 + nameLen + 2 > 2 + hdrSize) return false;

        string filename = Encoding.ASCII.GetString(rom.Slice(offset + 0x16, nameLen));
        ushort fileCrc = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(offset + 0x16 + nameLen, 2));

        byte osId = 0x20;
        int totalExtLen = 0;
        int baseTotal = 2 + hdrSize;

        if (levelId == 1 && 0x16 + nameLen + 5 <= baseTotal)
        {
            osId = rom[offset + 0x16 + nameLen + 2];
            ushort nextExtSize = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(offset + 0x16 + nameLen + 3, 2));
            int extCursor = offset + baseTotal;

            int extHeaderCount = 0;
            while (nextExtSize > 0)
            {
                // A Level-1 ext header may legitimately be 2 bytes long — the trailing size field itself, whose value
                // is the size of the following ext header (e.g. MEMINIT.BIN on a real 990FXA board: ext size 2, then a
                // 0x0000 terminator; the payload starts right after). Real modules were being rejected by the old
                // `nextExtSize < 3` rule, which dropped them from the parsed chain so the rebuild could overwrite
                // them. Bound the walk so a malformed self-referencing size cannot loop forever.
                if (nextExtSize < 2 || extCursor > maxEnd - nextExtSize)
                    return false;
                if (++extHeaderCount > 32)
                    return false;

                // Optional Award extended header containing 2-byte Module ID (ExtType 0x40/0x50)
                byte extType = rom[extCursor];
                if ((extType == 0x40 || extType == 0x50) && nextExtSize >= 5 && moduleId == 0)
                    moduleId = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(extCursor + 1, 2));

                if (totalExtLen > maxEnd - offset - nextExtSize)
                    return false;
                totalExtLen += nextExtSize;
                int nextSizePos = extCursor + nextExtSize - 2;
                extCursor += nextExtSize;
                nextExtSize = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(nextSizePos, 2));
            }
        }

        // QC F12: a skipSize >= 0x80000000 used to cast to a negative int and slip past the end-of-ROM bound check,
        // so a malformed header made rom.Slice() throw ArgumentOutOfRangeException on Load. Validate the unsigned
        // compressed length (and origSize) against the remaining ROM bytes before narrowing to int.
        if (skipSize < (uint)totalExtLen) return false;
        uint compSizeU = skipSize - (uint)totalExtLen;
        int totalHdrLen = baseTotal + totalExtLen;
        if (totalHdrLen < 0 || offset > maxEnd - totalHdrLen) return false;
        if (compSizeU > (uint)(maxEnd - offset - totalHdrLen)) return false;
        if (origSize > int.MaxValue) return false;
        int compSize = (int)compSizeU;

        // Detect Award 6.00PG 2-byte trailing checksum immediately after compressed payload
        int afterPayload = offset + totalHdrLen + compSize;
        bool hasTrailing = false;
        ushort trailingVal = 0;

        if (afterPayload + 2 <= maxEnd)
        {
            // If bytes right at afterPayload do NOT start a new LHA header, and either afterPayload+2 starts a new LHA
            // header or matches the Award 8-bit/16-bit block checksum, treat as 2-byte trailing checksum.
            bool nextStartsImmediate = LooksLikeLhaAt(rom, afterPayload, maxEnd);
            bool nextStartsAfter2 = LooksLikeLhaAt(rom, afterPayload + 2, maxEnd);
            byte blockSum8 = Checksums.Sum8(rom.Slice(offset, totalHdrLen + compSize));
            ushort cand16 = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(afterPayload, 2));

            if (!nextStartsImmediate && (nextStartsAfter2 || (cand16 == blockSum8) || (rom[afterPayload] == blockSum8 && rom[afterPayload + 1] == 0x00)))
            {
                hasTrailing = true;
                trailingVal = cand16;
            }
        }

        entry = new AwardModuleEntry
        {
            RomOffset = offset,
            BaseHeaderSize = hdrSize,
            TotalHeaderLength = totalHdrLen,
            HeaderChecksum = storedCksum,
            HeaderChecksumValid = hdrOk,
            Method = method,
            SkipSize = totalExtLen + compSize,
            CompressedSize = compSize,
            UncompressedSize = (int)origSize,
            LoadOffset = loadOffset,
            ModuleId = moduleId,
            Attribute = attr,
            LevelId = levelId,
            Filename = filename,
            FileCrc16 = fileCrc,
            OsId = osId,
            HasTrailing2ByteChecksum = hasTrailing,
            TrailingChecksum = trailingVal,
            RawHeader = rom.Slice(offset, totalHdrLen).ToArray(),
            CompressedData = rom.Slice(offset + totalHdrLen, compSize).ToArray(),
        };
        return true;
    }

    public static List<AwardModuleEntry> ScanChain(ReadOnlySpan<byte> rom, int bootBlockOffset)
    {
        var list = new List<AwardModuleEntry>();
        int limit = Math.Min(bootBlockOffset, rom.Length);

        // Locate first LHA header near start of ROM (usually offset 0x00). Some Award images start with a
        // 0xFF hole / loader and the first module sits far in (X58A-UD3R @0x80000, 990FXA-UD3 @0x340000).
        int cursor = FindNextLhaOffset(rom, 0, Math.Min(limit, 0x2000));
        if (cursor < 0)
            cursor = FindNextLhaOffset(rom, 0, limit);
        int idx = 0;

        while (cursor >= 0 && cursor < limit && idx < 256)
        {
            if (TryParseModuleAt(rom, cursor, limit, out var mod) && mod != null)
            {
                mod.Index = idx;
                mod.NodeId = $"AWD_{mod.ModuleId:X4}_{idx}";
                list.Add(mod);
                idx++;

                int next = cursor + mod.TotalDiskFootprint;
                if (next >= limit) break;

                // Advance past small 0x00/0xFF inter-module alignment padding (up to 64 bytes) or locate next LHA block
                if (LooksLikeLhaAt(rom, next, limit))
                {
                    cursor = next;
                }
                else
                {
                    int scan = FindNextLhaOffset(rom, next, limit);
                    cursor = scan;
                }
            }
            else
            {
                cursor = FindNextLhaOffset(rom, cursor + 1, limit);
            }
        }

        return list;
    }

    /// <summary>
    /// Serializes an Award LHA Level-1 (or Level-0) module with exact HeaderSize, HeaderChecksum,
    /// LoadOffset, ModuleId, CRC-16-ARC over uncompressed bytes, OsId=0x20, and optional 2-byte trailing checksum.
    /// </summary>
    public static byte[] SerializeModule(
        string filename,
        ushort moduleId,
        ushort loadOffset,
        ReadOnlySpan<byte> uncompressedData,
        ReadOnlySpan<byte> compressedData,
        bool isCompressedLh5,
        bool includeTrailing2ByteChecksum = true,
        byte levelId = 1)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(filename);
        if (nameBytes.Length > 200)
            throw new ArgumentException($"Award LHA filename too long ({nameBytes.Length} bytes).", nameof(filename));

        ushort crc16 = Checksums.Crc16Arc(uncompressedData);
        // Level-1 base header excluding first 2 bytes:
        // method(5) + skip(4) + orig(4) + loadOff(2) + modId(2) + attr(1) + level(1) + nameLen(1) + name(N) + crc(2) + osId(1) + nextExt(2)
        int baseBodyLen = levelId == 1 ? (25 + nameBytes.Length) : (22 + nameBytes.Length);
        int totalHdrLen = 2 + baseBodyLen;
        int totalSize = totalHdrLen + compressedData.Length + (includeTrailing2ByteChecksum ? 2 : 0);

        var output = new byte[totalSize];
        output[0x00] = (byte)baseBodyLen;
        // output[0x01] = HeaderChecksum (computed below)
        Encoding.ASCII.GetBytes(isCompressedLh5 ? "-lh5-" : "-lh0-").CopyTo(output.AsSpan(0x02, 5));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x07, 4), (uint)compressedData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x0B, 4), (uint)uncompressedData.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x0F, 2), loadOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x11, 2), moduleId);
        output[0x13] = 0x20; // Archive attribute
        output[0x14] = levelId;
        output[0x15] = (byte)nameBytes.Length;
        nameBytes.CopyTo(output.AsSpan(0x16, nameBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x16 + nameBytes.Length, 2), crc16);

        if (levelId == 1)
        {
            output[0x18 + nameBytes.Length] = 0x20; // Award OS ID = ASCII space
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x19 + nameBytes.Length, 2), 0x0000); // No ext headers
        }

        // LHA 8-bit header checksum over bytes [0x02 .. 0x02 + baseBodyLen - 1]
        output[0x01] = Checksums.Sum8(output.AsSpan(0x02, baseBodyLen));

        // Copy compressed payload
        compressedData.CopyTo(output.AsSpan(totalHdrLen));

        // Award 6.00PG 2-byte trailing module checksum
        if (includeTrailing2ByteChecksum)
        {
            byte sum8 = Checksums.Sum8(output.AsSpan(0, totalHdrLen + compressedData.Length));
            output[totalHdrLen + compressedData.Length] = sum8;
            output[totalHdrLen + compressedData.Length + 1] = 0x00;
        }

        return output;
    }

    public static bool LooksLikeLhaAt(ReadOnlySpan<byte> rom, int offset, int limit)
    {
        if (offset < 0 || offset + 24 > limit || limit > rom.Length) return false;
        byte hdrSize = rom[offset];
        if (hdrSize < 20 || offset + 2 + hdrSize > limit) return false;
        if (rom[offset + 2] != (byte)'-' || rom[offset + 3] != (byte)'l' || rom[offset + 4] != (byte)'h' || rom[offset + 6] != (byte)'-')
            return false;
        if (rom[offset + 5] != (byte)'5' && rom[offset + 5] != (byte)'0')
            return false;
        return Checksums.Sum8(rom.Slice(offset + 2, hdrSize)) == rom[offset + 1];
    }

    public static int FindNextLhaOffset(ReadOnlySpan<byte> rom, int startOffset, int limit)
    {
        int end = Math.Min(limit, rom.Length) - 24;
        for (int i = Math.Max(0, startOffset); i <= end; i++)
        {
            if (rom[i + 2] == (byte)'-' && rom[i + 3] == (byte)'l' && rom[i + 4] == (byte)'h' && rom[i + 6] == (byte)'-'
                && (rom[i + 5] == (byte)'5' || rom[i + 5] == (byte)'0'))
            {
                if (LooksLikeLhaAt(rom, i, limit))
                    return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Locates fixed-address Award NCPUCODE microcode blocks that live OUTSIDE the LHA module chain. They are
    /// terminated by an <c>*ALIN16*</c> footer: <c>"*ALIN16*" | u32 blockSize | u32 0 | "NCPUCODE.BIN\0…"</c>, and the
    /// block itself is <c>[footerOffset - blockSize, footerOffset)</c> (the start offset can be odd, e.g. GA-X58A-UD3R
    /// F8a: footer @0x1E3FE0, size 0x10801 → block @0x1D37DF holding 8 Intel microcodes).
    /// </summary>
    public static List<AwardNcpuCodeBlock> FindAlin16Blocks(ReadOnlySpan<byte> rom, int limit)
    {
        var blocks = new List<AwardNcpuCodeBlock>();
        int search = 0;
        int bound = Math.Min(limit, rom.Length);
        while (search >= 0 && search < bound)
        {
            int hit = LegacyBinaryHelpers.IndexOfAscii(rom, "*ALIN16*", search);
            if (hit < 0 || hit >= bound) break;
            search = hit + 8;
            if (hit + 0x18 > bound) continue;

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(hit + 8, 4));
            uint zero = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(hit + 12, 4));
            if (zero != 0 || size < 0x40 || size > (uint)hit) continue;

            int start = hit - (int)size;
            if (start < 0) continue;
            string footerName = LegacyBinaryHelpers.ReadNullTerminatedAsciiSafe(rom, hit + 16, 32);
            blocks.Add(new AwardNcpuCodeBlock
            {
                FooterOffset = hit,
                Offset = start,
                Length = (int)size,
                FooterName = footerName,
            });
        }
        return blocks;
    }

    /// <summary>
    /// Scans the gap regions of a parsed LHA chain for valid LHA module headers the chain walk did not consume (an
    /// unusual extended-header shape, a bad file CRC, …). Their extent is resolved from the header <c>skipSize</c>
    /// and clamped to the chain span so the rebuild treats them as fixed, protected blocks instead of overwriting
    /// them — a silently overwritten sibling module is the worst possible rebuild failure. Only gaps are scanned, so
    /// a stray <c>-lh5-</c> byte pattern inside a compressed payload can never be flagged.
    /// </summary>
    public static List<LegacyByteRange> FindOrphanLhaBlocks(
        ReadOnlySpan<byte> rom,
        int chainStart,
        int chainEnd,
        IReadOnlyList<LegacyByteRange> moduleFootprints,
        int limit)
    {
        var found = new List<LegacyByteRange>();
        int end = Math.Min(chainEnd, Math.Min(limit, rom.Length));
        if (chainEnd <= chainStart + 24 || end <= chainStart + 24) return found;

        var sorted = moduleFootprints.Where(f => !f.IsEmpty).OrderBy(f => f.Start).ToList();
        int cursor = chainStart;
        foreach (var fp in sorted)
        {
            int gapEnd = Math.Min(fp.Start, end);
            ScanGap(rom, cursor, gapEnd, limit, end, found);
            if (fp.End > cursor) cursor = fp.End;
            if (cursor >= end) break;
        }
        ScanGap(rom, cursor, end, limit, end, found);
        return LegacyRebuildInvariants.MergeRanges(found, 0, rom.Length);
    }

    private static void ScanGap(ReadOnlySpan<byte> rom, int start, int gapEnd, int limit, int chainEnd, List<LegacyByteRange> found)
    {
        for (int i = Math.Max(0, start); i + 24 <= gapEnd; i++)
        {
            if (rom[i + 2] != '-' || rom[i + 3] != 'l' || rom[i + 4] != 'h' || rom[i + 6] != '-') continue;
            if (rom[i + 5] != '5' && rom[i + 5] != '0') continue;
            if (!LooksLikeLhaAt(rom, i, limit)) continue;

            byte hdrSize = rom[i];
            uint skip = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(i + 7, 4));
            long blockEnd = (long)i + 2 + hdrSize + skip;
            if (blockEnd > chainEnd) blockEnd = chainEnd;
            if (blockEnd <= i) continue;
            found.Add(new LegacyByteRange(i, (int)blockEnd));
            i = (int)blockEnd - 1;
        }
    }
}

/// <summary>
/// Fixed-address Award NCPUCODE microcode block terminated by an <c>*ALIN16*</c> footer and stored outside the LHA
/// module chain (see <see cref="AwardLhaContainer.FindAlin16Blocks"/>). Never relocated; only same-size payload
/// swaps are accepted.
/// </summary>
public sealed class AwardNcpuCodeBlock
{
    public int FooterOffset { get; init; }
    public int Offset { get; init; }
    public int Length { get; init; }
    public int EndOffset => Offset + Length;
    public string FooterName { get; init; } = "";
    public string NodeId => $"AWARD_NCPUCODE_ALIN16_{Offset:X}";
}
