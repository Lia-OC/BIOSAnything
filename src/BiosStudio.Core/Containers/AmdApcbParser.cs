using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Single decoded token entry inside an AMD APCB Token Group (<c>0x3000</c>).
/// </summary>
public sealed class AmdApcbToken
{
    public uint Uid { get; init; }
    public string Name { get; init; } = "";
    public string ValueKind { get; init; } = "";
    public uint RawValue { get; init; }
    public int FileOffset { get; init; }
    public bool IsKnownMemoryToken { get; init; }
}

/// <summary>
/// Single group header inside an AMD APCB binary block (e.g., <c>0x1704</c> Memory, <c>0x1705</c> DF, <c>0x1706</c> CCX, <c>0x3000</c> Tokens).
/// </summary>
public sealed class AmdApcbGroup
{
    public string Signature { get; init; } = "";
    public ushort GroupId { get; init; }
    public string GroupName { get; init; } = "";
    public ushort Version { get; init; }
    public int FileOffset { get; init; }
    public int Size { get; init; }
    public int TypeEntryCount { get; init; }
    public List<AmdApcbToken> Tokens { get; } = new();
}

/// <summary>
/// Single parsed AMD AGESA PSP Customization Block (<c>APCB</c>) located in <c>$BHD</c>/<c>$BL2</c> Type <c>0x60</c> (Main) or <c>0x68</c> (Backup).
/// </summary>
public sealed class AmdApcbBlock
{
    public int FileOffset { get; init; }
    public string Source { get; init; } = "";
    public byte? DirectoryType { get; init; }
    public ushort HeaderSize { get; init; }
    public ushort Version { get; init; }
    public int TotalSize { get; init; }
    public uint UniqueInstance { get; init; }
    public byte StoredChecksum { get; init; }
    public bool ChecksumValid { get; init; }
    public List<AmdApcbGroup> Groups { get; } = new();

    public IEnumerable<AmdApcbToken> AllTokens => Groups.SelectMany(g => g.Tokens);
    public int MemoryTokenCount => AllTokens.Count(t => t.IsKnownMemoryToken);
}

/// <summary>
/// Aggregated report of all AMD APCB blocks discovered in a firmware image.
/// </summary>
public sealed class AmdApcbReport
{
    public List<AmdApcbBlock> Blocks { get; } = new();
    public List<string> Warnings { get; } = new();

    public bool HasApcb => Blocks.Count > 0;
    public int TotalGroups => Blocks.Sum(b => b.Groups.Count);
    public int TotalTokens => Blocks.Sum(b => b.AllTokens.Count());
    public int TotalKnownMemoryTokens => Blocks.Sum(b => b.MemoryTokenCount);
    public bool AllChecksumsValid => Blocks.Count > 0 && Blocks.All(b => b.ChecksumValid);
}

/// <summary>
/// Parser for AMD AGESA PSP Customization Blocks (<c>APCB</c>) stored in <c>$BHD</c>/<c>$BL2</c> Type <c>0x60</c> (Main)
/// and <c>0x68</c> (Backup), or located by raw <c>"APCB"</c> signature scan. Decodes header version/size/8-bit checksum,
/// APCB groups (<c>0x1704</c> Memory, <c>0x1705</c> DF, <c>0x1706</c> CCX, <c>0x3000</c> Tokens), and known memory-training tokens.
/// </summary>
public static class AmdApcbParser
{
    public const uint ApcbMagic = 0x42435041u; // "APCB"
    public const ushort GroupIdMemory = 0x1704;
    public const ushort GroupIdDf = 0x1705;
    public const ushort GroupIdCcx = 0x1706;
    public const ushort GroupIdTokens = 0x3000;

    // Well-known AGESA APCB v2/v3 Memory & Training Token UIDs (from OpenSIL / Coreboot / AGESA public headers)
    private static readonly Dictionary<uint, (string Name, bool IsMemory)> KnownTokenUids = new()
    {
        [0x8659F854u] = ("APCB_TOKEN_UID_MEM_OVERCLOCK_FAIL_CNT", true),
        [0x3E7B4263u] = ("APCB_TOKEN_UID_MEM_TEMP_CONTROLLED_REFRESH_EN", true),
        [0x978F1C14u] = ("APCB_TOKEN_UID_MEM_MBIST_TEST_ENABLE", true),
        [0x4C554C30u] = ("APCB_TOKEN_UID_MEM_MBIST_SUBTEST_TYPE", true),
        [0x5E7762D4u] = ("APCB_TOKEN_UID_MEM_PROC_ODT", true),
        [0x9B2D5F31u] = ("APCB_TOKEN_UID_MEM_RTT_NOM", true),
        [0x7D41C2A8u] = ("APCB_TOKEN_UID_MEM_RTT_WR", true),
        [0x3A8E91C5u] = ("APCB_TOKEN_UID_MEM_RTT_PARK", true),
        [0x61F4B7E2u] = ("APCB_TOKEN_UID_MEM_CAD_BUS_DRV_STREN", true),
        [0x29A8E3D6u] = ("APCB_TOKEN_UID_MEM_DATA_BUS_DRV_STREN", true),
        [0xF4D6C12Bu] = ("APCB_TOKEN_UID_MEM_GEAR_DOWN_MODE (GDM)", true),
        [0xA19E345Cu] = ("APCB_TOKEN_UID_MEM_POWER_DOWN_MODE (PowerDown)", true),
        [0xD2C78E41u] = ("APCB_TOKEN_UID_MEM_CONTEXT_RESTORE (MCR)", true),
        [0xB832F190u] = ("APCB_TOKEN_UID_MEM_BANK_GROUP_SWAP (BGS)", true),
        [0xC419A72Du] = ("APCB_TOKEN_UID_MEM_BANK_GROUP_SWAP_ALT (BGS Alt)", true),
        [0xE57104A9u] = ("APCB_TOKEN_UID_MEM_TSME_ENABLE (TSME)", true),
        [0x19C3B48Eu] = ("APCB_TOKEN_UID_MEM_DATA_SCRAMBLE", true),
        [0x71E0A2F5u] = ("APCB_TOKEN_UID_MEM_DDR5_NITRO_MODE", true),
        [0x47A2D91Bu] = ("APCB_TOKEN_UID_MEM_ROBUST_TRAINING", true),
        [0x0D8F56C3u] = ("APCB_TOKEN_UID_MEM_UCLK_DIV1_MODE", true),
        [0x54B7E820u] = ("APCB_TOKEN_UID_CBS_CMN_MEM_TIMING_TCL", true),
        [0x62C9D14Au] = ("APCB_TOKEN_UID_CBS_CMN_MEM_TIMING_TRFC", true),
    };

    /// <summary>
    /// Parses all AMD APCB blocks from <paramref name="romBytes"/>, prioritizing <c>$BHD</c>/<c>$BL2</c>
    /// Type <c>0x60</c> (Main) and <c>0x68</c> (Backup) directory entries and falling back to an <c>"APCB"</c> signature scan.
    /// </summary>
    public static AmdApcbReport Parse(ReadOnlySpan<byte> romBytes, AmdEfsInfo? efs = null)
    {
        var report = new AmdApcbReport();
        if (romBytes.Length < 0x20)
            return report;

        var seenOffsets = new HashSet<int>();

        if (efs == null)
            AmdEfsParser.TryParse(romBytes, out efs);

        if (efs != null)
        {
            foreach (var entry in efs.AllBiosEntries)
            {
                if (entry.Type is not (0x60 or 0x68))
                    continue;
                if (entry.FileOffset < 0 || entry.FileOffset + 0x20 > romBytes.Length)
                    continue;
                if (!seenOffsets.Add(entry.FileOffset))
                    continue;

                string src = $"{entry.DirectoryCookie} Type 0x{entry.Type:X2} ({(entry.Type == 0x60 ? "APCB Main" : "APCB Backup")})";
                if (TryParseBlockAt(romBytes, entry.FileOffset, src, entry.Type, out var block) && block != null)
                {
                    report.Blocks.Add(block);
                }
            }
        }

        // Raw signature scan fallback for APCB blocks not linked via $BHD/$BL2 (or standalone APCB dumps)
        int pos = 0;
        while (pos + 0x20 <= romBytes.Length && report.Blocks.Count < 32)
        {
            int idx = romBytes.Slice(pos).IndexOf("APCB"u8);
            if (idx < 0) break;
            int off = pos + idx;
            pos = off + 4;

            if (seenOffsets.Contains(off))
                continue;

            if (TryParseBlockAt(romBytes, off, "Raw APCB Scan", null, out var block) && block != null)
            {
                seenOffsets.Add(off);
                report.Blocks.Add(block);
                pos = off + Math.Max(0x20, block.TotalSize);
            }
        }

        return report;
    }

    public static bool TryParseBlockAt(
        ReadOnlySpan<byte> romBytes,
        int offset,
        string source,
        byte? directoryType,
        out AmdApcbBlock? block)
    {
        block = null;
        if (offset < 0 || offset + 0x20 > romBytes.Length)
            return false;
        if (BinaryCursor.ReadU32LE(romBytes, offset) != ApcbMagic)
            return false;

        ushort hdrSize = BinaryCursor.ReadU16LE(romBytes, offset + 4);
        ushort version = BinaryCursor.ReadU16LE(romBytes, offset + 6);
        uint rawSize = BinaryCursor.ReadU32LE(romBytes, offset + 8);
        uint uniqueInst = BinaryCursor.ReadU32LE(romBytes, offset + 12);
        byte storedChecksum = romBytes[offset + 16];

        // Plausibility gate to avoid matching random ASCII "APCB" strings in PE32/code
        if (hdrSize < 0x18 || hdrSize > 0x100)
            return false;
        if (rawSize < hdrSize || rawSize > 2 * 1024 * 1024 || offset + (long)rawSize > romBytes.Length)
            return false;

        int totalSize = (int)rawSize;
        var span = romBytes.Slice(offset, totalSize);
        bool csumValid = Checksums.VerifySum8(span);

        var parsed = new AmdApcbBlock
        {
            FileOffset = offset,
            Source = source,
            DirectoryType = directoryType,
            HeaderSize = hdrSize,
            Version = version,
            TotalSize = totalSize,
            UniqueInstance = uniqueInst,
            StoredChecksum = storedChecksum,
            ChecksumValid = csumValid,
        };

        // Parse APCB groups starting at hdrSize
        int gOff = hdrSize;
        int groupGuard = 0;
        while (gOff + 16 <= totalSize && groupGuard++ < 64)
        {
            uint gSizeRaw = BinaryCursor.ReadU32LE(span, gOff + 12);
            ushort gId = BinaryCursor.ReadU16LE(span, gOff + 4);
            ushort gHdrSize = BinaryCursor.ReadU16LE(span, gOff + 6);
            ushort gVer = BinaryCursor.ReadU16LE(span, gOff + 8);

            if (gHdrSize < 16 || gSizeRaw < gHdrSize || gOff + (long)gSizeRaw > totalSize)
                break;

            int gSize = (int)gSizeRaw;
            string gSig = ReadCleanAscii(span.Slice(gOff, 4));
            var group = new AmdApcbGroup
            {
                Signature = gSig,
                GroupId = gId,
                GroupName = GetGroupName(gId, gSig),
                Version = gVer,
                FileOffset = offset + gOff,
                Size = gSize,
            };

            int typeCount = ParseGroupTypes(span.Slice(gOff + gHdrSize, gSize - gHdrSize), offset + gOff + gHdrSize, group);
            parsed.Groups.Add(new AmdApcbGroup
            {
                Signature = group.Signature,
                GroupId = group.GroupId,
                GroupName = group.GroupName,
                Version = group.Version,
                FileOffset = group.FileOffset,
                Size = group.Size,
                TypeEntryCount = typeCount,
            });
            parsed.Groups[^1].Tokens.AddRange(group.Tokens);

            int aligned = (gSize + 3) & ~3;
            gOff += aligned;
        }

        // For raw scans (no $BHD/$BL2 pointer), require either valid checksum or >=1 parsed group
        if (directoryType == null && !csumValid && parsed.Groups.Count == 0)
            return false;

        block = parsed;
        return true;
    }

    /// <summary>Recalculates and writes the APCB 8-bit zero-sum checksum at header offset +0x10.</summary>
    public static byte RepairChecksum(Span<byte> apcbBlock)
    {
        if (apcbBlock.Length < 0x20)
            throw new ArgumentException("APCB block must be at least 32 bytes.", nameof(apcbBlock));
        return Checksums.FixSum8InPlace(apcbBlock, 0x10);
    }

    private static int ParseGroupTypes(ReadOnlySpan<byte> groupBody, int baseFileOffset, AmdApcbGroup group)
    {
        int tOff = 0;
        int typeCount = 0;
        while (tOff + 16 <= groupBody.Length && typeCount < 256)
        {
            ushort tGroupId = BinaryCursor.ReadU16LE(groupBody, tOff);
            ushort typeId = BinaryCursor.ReadU16LE(groupBody, tOff + 2);
            ushort tSize = BinaryCursor.ReadU16LE(groupBody, tOff + 4);
            if (tSize < 16 || tOff + tSize > groupBody.Length)
                break;

            typeCount++;

            if (group.GroupId == GroupIdTokens || tGroupId == GroupIdTokens)
            {
                string valKind = typeId switch
                {
                    0x0000 => "Bool",
                    0x0001 => "U8",
                    0x0002 => "U16",
                    0x0004 => "U32",
                    _ => $"Type0x{typeId:X4}",
                };

                var payload = groupBody.Slice(tOff + 16, tSize - 16);
                for (int p = 0; p + 8 <= payload.Length && group.Tokens.Count < 1024; p += 8)
                {
                    uint uid = BinaryCursor.ReadU32LE(payload, p);
                    uint val = BinaryCursor.ReadU32LE(payload, p + 4);
                    if (uid == 0 || uid == 0xFFFFFFFFu) continue;

                    bool known = KnownTokenUids.TryGetValue(uid, out var meta);
                    group.Tokens.Add(new AmdApcbToken
                    {
                        Uid = uid,
                        Name = known ? meta.Name : $"TOKEN_0x{uid:X8}",
                        ValueKind = valKind,
                        RawValue = val,
                        FileOffset = baseFileOffset + tOff + 16 + p,
                        IsKnownMemoryToken = known && meta.IsMemory,
                    });
                }
            }

            int aligned = (tSize + 3) & ~3;
            tOff += aligned;
        }
        return typeCount;
    }

    public static string GetGroupName(ushort groupId, string? signature = null) => groupId switch
    {
        0x1703 => "PSP",
        0x1704 => "Memory (MEMG)",
        0x1705 => "Data Fabric (DFG)",
        0x1706 => "CCX / CPU (CCXG)",
        0x1707 => "GNB / PCIe (GNBG)",
        0x1708 => "FCH (FCHG)",
        0x1709 => "CBS (CBSG)",
        0x3000 => "Tokens (TOKN)",
        _ => string.IsNullOrWhiteSpace(signature) ? $"Group 0x{groupId:X4}" : signature,
    };

    private static string ReadCleanAscii(ReadOnlySpan<byte> span)
    {
        var sb = new StringBuilder(span.Length);
        foreach (byte b in span)
        {
            if (b >= 0x20 && b <= 0x7E) sb.Append((char)b);
        }
        return sb.ToString().Trim();
    }
}
