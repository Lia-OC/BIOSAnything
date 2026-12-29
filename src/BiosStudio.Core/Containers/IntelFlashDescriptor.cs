using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Parsed entry from the Intel SPI Flash Descriptor region table (FREG0..FREG15).
/// </summary>
public sealed class IfdRegionEntry
{
    public int Index { get; init; }
    public FlashRegionKind Kind { get; init; }
    public string Name { get; init; } = "";
    public uint RawFreg { get; init; }
    public int Base { get; init; }
    public int Limit { get; init; }
    public bool IsUsed { get; init; }

    public int Length => IsUsed ? (Limit - Base + 1) : 0;

    public FlashRegion ToFlashRegion(bool isReadOnly = false, int? lengthOverride = null) => new()
    {
        Kind = Kind,
        Name = Name,
        Offset = Base,
        Length = lengthOverride is { } len ? Math.Max(0, len) : Length,
        IsReadOnly = isReadOnly,
        IsFixedAddress = true,
        RegionIndex = Index,
        Notes = $"FREG{Index}=0x{RawFreg:X8}",
    };
}

/// <summary>
/// Parsed Intel Flash Master access register (FLMSTR1 = Host/BIOS, FLMSTR2 = ME/CSME, FLMSTR3 = GbE).
/// </summary>
public sealed class IfdMasterEntry
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public int Offset { get; init; }
    public uint RawValue { get; init; }
    public ushort RequesterId { get; init; }
    public uint ReadAccessMask { get; init; }
    public uint WriteAccessMask { get; init; }

    public bool CanReadRegion(int regionIndex) => regionIndex >= 0 && regionIndex < 32 && ((ReadAccessMask >> regionIndex) & 1u) != 0;
    public bool CanWriteRegion(int regionIndex) => regionIndex >= 0 && regionIndex < 32 && ((WriteAccessMask >> regionIndex) & 1u) != 0;
}

/// <summary>
/// Parsed Intel Flash Descriptor VSCC (Vendor Specific Component Capabilities) SPI flash JEDEC ID entry.
/// </summary>
public sealed class IfdVsccEntry
{
    public int Offset { get; init; }
    public byte ManufacturerId { get; init; }
    public byte DeviceId0 { get; init; }
    public byte DeviceId1 { get; init; }
    public uint RawJid { get; init; }
    public uint RawVscc { get; init; }
    public string JedecHex => $"{ManufacturerId:X2} {DeviceId0:X2} {DeviceId1:X2}";
}

/// <summary>
/// Resolved HAP / MeAltDisable soft-strap location for an Intel Flash Descriptor.
/// The strap word and bit move between ME generations (and between PCH steppings), so the
/// resolution is only <see cref="Resolved"/> when the descriptor geometry (IFD version + PSL +
/// ME partition layout) matches a published table entry; otherwise callers must refuse to patch.
/// </summary>
public sealed record IfdHapStrapInfo
{
    public bool Resolved { get; init; }
    /// <summary>PCHSTRP word index (dword index inside the FPSBA strap table).</summary>
    public int WordIndex { get; init; } = -1;
    /// <summary>Bit index inside the strap dword (16 for HAP, 7 for MeAltDisable on ME 6-10).</summary>
    public int BitIndex { get; init; } = -1;
    /// <summary>File offset of the strap dword inside the descriptor.</summary>
    public int StrapOffset { get; init; } = -1;
    public uint WordValue { get; init; }
    public bool? BitSet { get; init; }
    /// <summary>"IFWI/BPDT (CSME 12+)", "Legacy FPT (ME &lt;= 11)" or "Unknown".</summary>
    public string Layout { get; init; } = "Unknown";
    public string Generation { get; init; } = "Unknown";
    public string Reason { get; init; } = "";

    public static IfdHapStrapInfo Unresolved(string reason) => new()
    {
        Resolved = false,
        Reason = reason,
    };
}

/// <summary>
/// Parser and safe master-access unlocker for Intel SPI Flash Descriptors (IFD v1 &amp; v2),
/// including PCHSTRP HAP / MeAltDisable detection and VSCC SPI JEDEC ID table inspection.
/// </summary>
public sealed class IntelFlashDescriptor
{
    public const uint Magic = 0x0FF0A55Au;
    public const int DescriptorSize = 0x1000;

    public int SignatureOffset { get; init; }
    public int Version { get; init; } // 1 (ICH8-PCH9 incl. 8/9-series) or 2 (PCH100+/Skylake+)
    public uint FlMap0 { get; init; }
    public uint FlMap1 { get; init; }
    public uint FlMap2 { get; init; }

    public int Fcba { get; init; }
    public int FlashChipCount { get; init; }
    public int Frba { get; init; }
    public int NumberOfRegionsField { get; init; }
    /// <summary>Number of FREG slots the region table really spans (bounded by the next descriptor structure, max 16).</summary>
    public int RegionTableSlots { get; init; }
    /// <summary>Length of the image the descriptor was parsed from (0 when unknown).</summary>
    public int ImageLength { get; init; }
    public int Fmba { get; init; }
    public int NumberOfMasters { get; init; }
    public int Fpsba { get; init; }
    public int PchStrapLength { get; init; }
    public int Fmsba { get; init; }
    public int MeStrapLength { get; init; }

    /// <summary>PCHSTRP0 raw DWORD if FPSBA is valid inside the 4 KB descriptor.</summary>
    public uint? PchStrap0 { get; init; }

    /// <summary>
    /// Resolved HAP / MeAltDisable strap (word index, bit, file offset, generation cue). When the ME
    /// generation / descriptor geometry cannot be determined safely this stays unresolved and
    /// <see cref="HapOrMeAltDisableSet"/> is null (previously the app always read bit 16 of PCHSTRP0,
    /// which is an unrelated strap on CSME 12+ and bit 0 of PCHSTRP0 on ME 6-10 where HAP is PCHSTRP10[7]).
    /// </summary>
    public IfdHapStrapInfo HapStrap { get; private set; } = IfdHapStrapInfo.Unresolved("descriptor not parsed");

    /// <summary>True only when the resolved HAP / MeAltDisable strap bit is set; null when unresolved.</summary>
    public bool? HapOrMeAltDisableSet => HapStrap.BitSet;

    public string HapFlagName => HapStrap.Resolved
        ? $"{(HapStrap.BitIndex == 7 ? "MeAltDisable" : "HAP")} (PCHSTRP{HapStrap.WordIndex}[{HapStrap.BitIndex}])"
        : "HAP (unresolved — ME generation/PSL unknown)";

    public List<IfdRegionEntry> Regions { get; } = new();
    public List<IfdMasterEntry> Masters { get; } = new();
    public List<IfdVsccEntry> VsccEntries { get; } = new();

    public IfdMasterEntry? HostMaster => Masters.Count > 0 ? Masters[0] : null;

    /// <summary>
    /// True when FLMSTR1 (Host CPU / BIOS) has full read &amp; write permissions on Descriptor, BIOS, and any active ME/GbE regions.
    /// </summary>
    public bool IsHostAccessUnlocked
    {
        get
        {
            var host = HostMaster;
            if (host == null) return false;
            foreach (var r in Regions)
            {
                if (!r.IsUsed) continue;
                if (r.Index > 11) continue;
                if (Version == 1 && r.Index > 7) continue;
                if (!host.CanReadRegion(r.Index) || !host.CanWriteRegion(r.Index))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Attempts to locate and parse an Intel Flash Descriptor at offset 0x10 (ICH9+) or 0x00 (ICH8/ICH10R).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> imageBytes, out IntelFlashDescriptor? descriptor)
    {
        descriptor = null;
        if (imageBytes.Length < DescriptorSize)
            return false;

        int sigOff = -1;
        if (BinaryCursor.ReadU32LE(imageBytes, 0x10) == Magic)
            sigOff = 0x10;
        else if (BinaryCursor.ReadU32LE(imageBytes, 0x00) == Magic)
            sigOff = 0x00;

        if (sigOff < 0 || sigOff + 0x10 > imageBytes.Length)
            return false;

        uint flMap0 = BinaryCursor.ReadU32LE(imageBytes, sigOff + 0x04);
        uint flMap1 = BinaryCursor.ReadU32LE(imageBytes, sigOff + 0x08);
        uint flMap2 = BinaryCursor.ReadU32LE(imageBytes, sigOff + 0x0C);

        int fcba = (int)((flMap0 & 0xFFu) << 4);
        int nc = (int)(((flMap0 >> 8) & 0x3u) + 1);
        int frba = (int)(((flMap0 >> 16) & 0xFFu) << 4);
        int nrField = (int)((flMap0 >> 24) & 0x7u);

        int fmba = (int)((flMap1 & 0xFFu) << 4);
        int nm = (int)(((flMap1 >> 8) & 0x7u) + 1);
        int fpsba = (int)(((flMap1 >> 16) & 0xFFu) << 4);
        int psl = (int)((flMap1 >> 24) & 0xFFu);

        int fmsba = (int)((flMap2 & 0xFFu) << 4);
        int msl = (int)((flMap2 >> 8) & 0xFFu);

        if (frba <= 0 || frba + 20 > DescriptorSize || fmba <= 0 || fmba + 4 > DescriptorSize)
            return false;

        // QC2-005: the region table (FREG0..FREG15) ends at the next descriptor structure — FMBA, FCBA,
        // FPSBA, FMSBA or the FLUMAP1 dword at 0xEFC, whichever comes first (the same extent ifdtool derives
        // max_regions from). Never read a slot beyond that extent nor beyond the 16 FREG registers.
        int regionTableEnd = DescriptorSize;
        foreach (int sectionOff in new[] { fcba, fmba, fpsba, fmsba, 0x0EFC })
            if (sectionOff > frba && sectionOff < regionTableEnd) regionTableEnd = sectionOff;
        int maxSlotsBySpace = Math.Clamp((regionTableEnd - frba) / 4, 0, 16);
        if (maxSlotsBySpace <= 0)
            return false;

        var (version, fregMask) = DetectIfdVersionAndMask(imageBytes, fcba, frba, fmba, nrField, maxSlotsBySpace);
        // IFD v2 reserves all 16 FREG slots before FMBA and vendors write NR = 0, so the table extent (not
        // NR) is the honest slot count. IFD v1 has 8 FREG slots and writes NR as the highest index in use
        // (5 slots minimum on ICH8/9/10 parts). Both are capped by the table extent: a short table
        // (FMBA close to FRBA) used to be over-read because the v2 count was floored at 5 slots.
        int regionCount = version == 2
            ? maxSlotsBySpace
            : Math.Min(maxSlotsBySpace, Math.Clamp(Math.Max(nrField + 1, 5), 5, 8));

        uint? pchStrap0 = null;
        if (fpsba >= 0x40 && fpsba + 4 <= DescriptorSize && psl > 0)
        {
            uint s0 = BinaryCursor.ReadU32LE(imageBytes, fpsba);
            if (s0 != 0xFFFFFFFFu)
                pchStrap0 = s0;
        }

        var ifd = new IntelFlashDescriptor
        {
            SignatureOffset = sigOff,
            Version = version,
            FlMap0 = flMap0,
            FlMap1 = flMap1,
            FlMap2 = flMap2,
            Fcba = fcba,
            FlashChipCount = nc,
            Frba = frba,
            NumberOfRegionsField = nrField,
            RegionTableSlots = regionCount,
            ImageLength = imageBytes.Length,
            Fmba = fmba,
            NumberOfMasters = nm,
            Fpsba = fpsba,
            PchStrapLength = psl,
            Fmsba = fmsba,
            MeStrapLength = msl,
            PchStrap0 = pchStrap0,
        };

        bool hasValidDescriptorRegion = false;

        for (int i = 0; i < regionCount; i++)
        {
            int off = frba + i * 4;
            if (off + 4 > regionTableEnd) break;
            uint raw = BinaryCursor.ReadU32LE(imageBytes, off);
            if (raw == 0xFFFFFFFFu || raw == 0x00007FFFu || raw == 0x00001FFFu)
            {
                ifd.Regions.Add(CreateUnusedRegion(i, raw));
                continue;
            }

            int rBase = (int)((raw & fregMask) << 12);
            int rLimit = (int)((((raw >> 16) & fregMask) << 12) | 0x0FFFu);
            bool used = rBase <= rLimit && rBase < imageBytes.Length;

            if (i == 0 && used && rBase == 0 && rLimit >= 0x0FFF)
                hasValidDescriptorRegion = true;

            if (used && rLimit >= imageBytes.Length)
                rLimit = imageBytes.Length - 1;

            var (kind, name) = ClassifyRegion(i);
            ifd.Regions.Add(new IfdRegionEntry
            {
                Index = i,
                Kind = kind,
                Name = name,
                RawFreg = raw,
                Base = used ? rBase : 0,
                Limit = used ? rLimit : 0,
                IsUsed = used,
            });
        }

        if (!hasValidDescriptorRegion)
            return false;

        // QC2-004: a real descriptor tiles the flash — the active FREG ranges (descriptor, BIOS, ME and the
        // optional GbE / PDR / EC / device-expansion / PTT slots) never overlap (checked on ICH8..Arrow
        // Lake / CSME 19 corpus images). Overlapping "active" entries mean the bytes at FRBA are not a
        // region table at all: an AMIBIOS8 image whose first DWORD happens to be 0x0FF0A55A (X58 R3E,
        // 1502) decoded as "IFD v1" with a GbE region inside the BIOS region and a PDR region on top of
        // both. Refuse it instead of handing out bogus protected zones.
        if (HasOverlappingRegions(ifd.Regions))
            return false;

        int masterCount = Math.Clamp(nm, 1, 6);
        for (int m = 0; m < masterCount; m++)
        {
            int off = fmba + m * 4;
            if (off + 4 > DescriptorSize) break;
            uint raw = BinaryCursor.ReadU32LE(imageBytes, off);
            if (raw == 0xFFFFFFFFu && m >= 3) break;

            ushort reqId;
            uint readMask;
            uint writeMask;
            if (version == 2)
            {
                reqId = (ushort)(raw & 0xFFu);
                readMask = (raw >> 8) & 0xFFFu;
                writeMask = (raw >> 20) & 0xFFFu;
            }
            else
            {
                reqId = (ushort)(raw & 0xFFFFu);
                readMask = (raw >> 16) & 0xFFu;
                writeMask = (raw >> 24) & 0xFFu;
            }

            ifd.Masters.Add(new IfdMasterEntry
            {
                Index = m,
                Name = ClassifyMaster(m),
                Offset = off,
                RawValue = raw,
                RequesterId = reqId,
                ReadAccessMask = readMask,
                WriteAccessMask = writeMask,
            });
        }

        ParseVsccTable(imageBytes, ifd.VsccEntries);

        // Resolve the HAP/MeAltDisable strap word from descriptor geometry + ME partition layout.
        // This runs after Regions are populated so the ME region can be parsed for its $FPT layout.
        ifd.HapStrap = ResolveHapStrap(imageBytes, ifd);

        descriptor = ifd;
        return true;
    }

    /// <summary>
    /// Resolves the HAP / MeAltDisable strap word. The strap index moved across ME generations:
    /// ME 6-10 (IFD v1) uses PCHSTRP10[7]; ME 11 (legacy FPT) PCHSTRP0[16]; CSME 12+ (IFWI/BPDT)
    /// uses a PSL-dependent word per ifdtool's csme_strap_words[] and the me_cleaner PSL table
    /// (PSL 70 -> PCHSTRP31, 90 -> PCHSTRP32, 114 -> PCHSTRP52, 115 -> PCHSTRP55). Anything else
    /// (PSL 139 Purley, PSL 179 Arrow Lake / CSME 19, missing/unknown ME layout) stays unresolved
    /// so the caller refuses instead of corrupting an unrelated strap bit.
    /// </summary>
    private static IfdHapStrapInfo ResolveHapStrap(ReadOnlySpan<byte> imageBytes, IntelFlashDescriptor ifd)
    {
        string layout = "Unknown";
        if (IntelMeParser.TryParse(imageBytes, ifd, out var me) && me != null)
        {
            bool hasFtpr = me.Partitions.Any(p => p.Name.Equals("FTPR", StringComparison.OrdinalIgnoreCase));
            bool hasIfwi = me.Partitions.Any(p => p.Name is "PSVN" or "UEP" or "UTOK" or "FITC" or "CDMD" or "MFS"
                                                        or "RSTR" or "IMDP" or "HVMP" or "FLOG" or "ELOG" or "EFS");
            layout = hasIfwi ? "IFWI/BPDT (CSME 12+)" : hasFtpr ? "Legacy FPT (ME <= 11)" : "Unknown";
        }

        int fpsba = ifd.Fpsba;
        int psl = ifd.PchStrapLength;
        if (fpsba < 0x40 || psl <= 0 || fpsba + 4 > DescriptorSize)
            return IfdHapStrapInfo.Unresolved($"no valid PCH strap table (FPSBA=0x{fpsba:X}, PSL={psl})") with { Layout = layout };

        int word;
        int bit;
        string generation;
        string cue;

        if (ifd.Version == 1)
        {
            if (psl < 11)
                return IfdHapStrapInfo.Unresolved($"IFD v1 with PSL={psl}: ME <= 5 uses ICHSTRP0[0]/MCHSTRP0[0] and ME 6-10 needs PCHSTRP10[7] — no safe strap for this geometry") with { Layout = layout };
            word = 10;
            bit = 7;
            generation = "ME 6-10 / TXE 1-2";
            cue = $"IFD v1, PSL={psl}";
        }
        else if (layout.StartsWith("Legacy FPT", StringComparison.Ordinal))
        {
            word = 0;
            bit = 16;
            generation = "ME 11 (SKL/KBL)";
            cue = $"IFD v2 legacy FPT, PSL={psl}";
        }
        else if (layout.StartsWith("IFWI", StringComparison.Ordinal))
        {
            switch (psl)
            {
                case 70:
                    word = 31; bit = 16; generation = "CSME 15 LP / 16 PCH-P/N"; break;
                case 90:
                    word = 32; bit = 16; generation = "CSME 12 H / 14 S"; break;
                case 114:
                    word = 52; bit = 16; generation = "CSME 16/16.1 PCH-S A0"; break;
                case 115:
                    word = 55; bit = 16; generation = "CSME 16/16.1 PCH-S B0 / RPL-S"; break;
                default:
                    return IfdHapStrapInfo.Unresolved($"CSME IFWI/BPDT layout with PSL={psl} — no published HAP strap for this generation (CSME 18/19, Purley CSME 4 or unknown); refusing") with { Layout = layout };
            }
            cue = $"IFD v2 IFWI/BPDT, PSL={psl}";
        }
        else
        {
            return IfdHapStrapInfo.Unresolved("IFD v2 but the ME region layout is unknown (no $FPT partition table parsed) — refusing") with { Layout = layout };
        }

        int off = fpsba + word * 4;
        if (off + 4 > DescriptorSize || word >= psl || off + 4 > imageBytes.Length)
            return IfdHapStrapInfo.Unresolved($"computed strap PCHSTRP{word} @0x{off:X} lies outside the descriptor / PSL={psl} strap table") with { Layout = layout };

        uint value = BinaryCursor.ReadU32LE(imageBytes, off);
        if (value == 0xFFFFFFFFu)
            return IfdHapStrapInfo.Unresolved($"strap PCHSTRP{word} @0x{off:X} is erased (0xFFFFFFFF)") with { Layout = layout };

        return new IfdHapStrapInfo
        {
            Resolved = true,
            WordIndex = word,
            BitIndex = bit,
            StrapOffset = off,
            WordValue = value,
            BitSet = (value & (1u << bit)) != 0,
            Layout = layout,
            Generation = generation,
            Reason = $"{generation} — {cue}",
        };
    }

    /// <summary>
    /// Converts active IFD regions into universal <see cref="FlashRegion"/> descriptors. Regions that start
    /// outside the parsed image are dropped and a region that runs past the image is clipped to it
    /// (QC2-005: a 16 MB descriptor may define its BIOS/PTT region at a higher address than the image we
    /// were handed — e.g. a partial read or a capsule payload without its trailer).
    /// </summary>
    public List<FlashRegion> ToFlashRegions()
    {
        var list = new List<FlashRegion>();
        var host = HostMaster;
        foreach (var r in Regions)
        {
            if (!r.IsUsed || r.Length <= 0) continue;
            int length = r.Length;
            if (ImageLength > 0)
            {
                if (r.Base < 0 || r.Base >= ImageLength) continue;
                length = Math.Min(length, ImageLength - r.Base);
                if (length <= 0) continue;
            }
            bool readOnly = host != null && !host.CanWriteRegion(r.Index);
            list.Add(r.ToFlashRegion(readOnly, length));
        }
        return list;
    }

    /// <summary>
    /// Returns a copy of <paramref name="romBytes"/> with FLMSTR1 (Host CPU / BIOS) read &amp; write permissions unlocked
    /// across all regions (preserving requester ID bits). Does not mutate the input buffer.
    /// </summary>
    public byte[] UnlockHostAccess(ReadOnlySpan<byte> romBytes)
    {
        if (HostMaster == null)
            throw new InvalidOperationException("Flash Descriptor does not contain a valid FLMSTR1 entry.");
        if (HostMaster.Offset + 4 > romBytes.Length)
            throw new ArgumentOutOfRangeException(nameof(romBytes), "Buffer too small for FLMSTR1.");

        byte[] copy = romBytes.ToArray();
        uint cur = BinaryCursor.ReadU32LE(copy, HostMaster.Offset);
        uint unlocked = Version == 2
            ? (cur & 0x000000FFu) | 0xFFFFFF00u
            : (cur & 0x0000FFFFu) | 0xFFFF0000u;

        BinaryCursor.WriteU32LE(copy, HostMaster.Offset, unlocked);
        return copy;
    }

    /// <summary>
    /// Returns a copy of <paramref name="romBytes"/> with the resolved HAP (CSME / ME 11) or MeAltDisable
    /// (ME 6-10) strap bit toggled. Refuses with a clear error when the strap location could not be
    /// resolved safely (unknown ME generation / descriptor PSL) — the old implementation blindly wrote
    /// PCHSTRP0[16] on every v2 descriptor, which corrupts an unrelated strap on CSME 12+.
    /// </summary>
    public byte[] SetHapBitInCopy(ReadOnlySpan<byte> romBytes, bool enabled)
    {
        if (!HapStrap.Resolved)
            throw new InvalidOperationException(
                $"Refusing to modify the HAP/MeAltDisable strap: {HapStrap.Reason}. " +
                "The strap word is generation-specific (ME 6-10: PCHSTRP10[7]; ME 11: PCHSTRP0[16]; CSME 12+: PSL-dependent PCHSTRP). " +
                "Blindly setting PCHSTRP0[16] corrupts an unrelated strap on CSME 12+; flashing a descriptor change also needs an SPI programmer or HDA_SDO pin override.");

        int off = HapStrap.StrapOffset;
        if (off < 0 || off + 4 > romBytes.Length)
            throw new InvalidOperationException($"HAP strap PCHSTRP{HapStrap.WordIndex} offset 0x{off:X} is outside the image.");

        byte[] copy = romBytes.ToArray();
        uint cur = BinaryCursor.ReadU32LE(copy, off);
        uint bit = 1u << HapStrap.BitIndex;
        uint next = enabled ? (cur | bit) : (cur & ~bit);
        BinaryCursor.WriteU32LE(copy, off, next);
        return copy;
    }

    /// <summary>
    /// Authoritatively determines IFD v1 vs v2 (for FLMSTR bit layout) and FREG base/limit bitmask (0x1FFF vs 0x7FFF).
    /// Handles Intel 8/9-series PCH (Lynx/Wildcat Point: Z87/Z97/HM87) which use 0x00007FFF unused FREG sentinels
    /// while retaining IFD v1 FMBA=0x60, NR>0, and v1 FLMSTR [23:16]=Read / [31:24]=Write!
    /// </summary>
    private static (int Version, uint FregMask) DetectIfdVersionAndMask(
        ReadOnlySpan<byte> data,
        int fcba,
        int frba,
        int fmba,
        int nrField,
        int maxSlots)
    {
        int probeCount = Math.Min(maxSlots, 12);
        bool sawV2Sentinel = false;
        bool anyActiveUsesUpperBits = false;

        for (int i = 0; i < probeCount; i++)
        {
            uint freg = BinaryCursor.ReadU32LE(data, frba + i * 4);
            if (freg == 0xFFFFFFFFu) continue;
            if (freg == 0x00007FFFu)
            {
                sawV2Sentinel = true;
                continue;
            }
            if (freg == 0x00001FFFu) continue;

            uint b15 = freg & 0x7FFFu;
            uint l15 = (freg >> 16) & 0x7FFFu;
            if (b15 <= l15 && (freg & 0x60006000u) != 0)
                anyActiveUsesUpperBits = true;
        }

        // 1. Definitive IFD v2 structural markers (Skylake/PCH 100+):
        //    - Active FREG uses 15-bit upper address bits (>32 MB SPI)
        //    - Image exceeds 16 MB
        //    - FMBA >= 0x80 (12+ FREG slots) AND (NR == 0 reserved OR FREG table has > 8 slots)
        if (anyActiveUsesUpperBits || data.Length > 16 * 1024 * 1024)
            return (2, 0x7FFFu);

        // 2. Definitive IFD v1 structural markers (ICH8..9-series PCH):
        //    - FMBA <= 0x60 (typically 0x60 on 6/7/8/9-series, 0x50/0x60 on ICH9/10) AND NR > 0
        //    - Note: 8/9-series uses 0x7FFF FREG mask/sentinel even though FLMSTR is v1!
        if (fmba <= 0x60 && nrField > 0)
            return (1, sawV2Sentinel ? 0x7FFFu : 0x1FFFu);

        // 3. Skylake+ IFD v2 sets NR == 0 (reserved) and allocates >= 8 FREG slots before FMBA (typically FMBA=0x80)
        if (nrField == 0 && (fmba >= 0x80 || maxSlots >= 8))
            return (2, 0x7FFFu);

        // 4. Larger FMBA (>= 0x80) with v2 sentinel or >5 slots -> check FLMSTR1 shape
        if (fmba >= 0x80 && sawV2Sentinel)
        {
            // Verify FLMSTR1 doesn't look strictly like v1 (where bits [15:0] are 16-bit Requester ID 0x0000/0x0118 and bits [31:16] are masks)
            uint m1 = BinaryCursor.ReadU32LE(data, fmba);
            if ((m1 & 0x0000FF00u) != 0 || (m1 & 0xFFF00000u) != 0 && (m1 & 0x000FFF00u) != 0)
                return (2, 0x7FFFu);
        }

        // 5. Check FLCOMP density field as final tie-breaker
        if (fcba > 0 && fcba + 4 <= DescriptorSize)
        {
            uint flComp = BinaryCursor.ReadU32LE(data, fcba);
            uint c0Density = flComp & 0x0Fu;
            if (c0Density >= 6 && c0Density <= 8 && nrField == 0)
                return (2, 0x7FFFu);
        }

        return (1, sawV2Sentinel ? 0x7FFFu : 0x1FFFu);
    }

    private static void ParseVsccTable(ReadOnlySpan<byte> imageBytes, List<IfdVsccEntry> entries)
    {
        // Descriptor Upper Map sits at 0x0EFC: bits [7:0] = VTBA (VSCC Table Base Address << 4), bits [15:8] = VTL (length in DWORDs)
        uint flumap1 = BinaryCursor.ReadU32LE(imageBytes, 0x0EFC);
        if (flumap1 == 0xFFFFFFFFu || flumap1 == 0)
            return;

        int vtba = (int)((flumap1 & 0xFFu) << 4);
        int vtlDwords = (int)((flumap1 >> 8) & 0xFFu);
        if (vtba < 0x100 || vtlDwords < 2 || vtba + vtlDwords * 4 > DescriptorSize)
            return;

        int count = vtlDwords / 2;
        for (int i = 0; i < count; i++)
        {
            int off = vtba + i * 8;
            uint jid = BinaryCursor.ReadU32LE(imageBytes, off);
            uint vscc = BinaryCursor.ReadU32LE(imageBytes, off + 4);
            if (jid == 0xFFFFFFFFu || jid == 0) continue;

            entries.Add(new IfdVsccEntry
            {
                Offset = off,
                ManufacturerId = (byte)(jid & 0xFFu),
                DeviceId0 = (byte)((jid >> 8) & 0xFFu),
                DeviceId1 = (byte)((jid >> 16) & 0xFFu),
                RawJid = jid,
                RawVscc = vscc,
            });
        }
    }

    private static IfdRegionEntry CreateUnusedRegion(int index, uint raw)
    {
        var (kind, name) = ClassifyRegion(index);
        return new IfdRegionEntry
        {
            Index = index,
            Kind = kind,
            Name = name,
            RawFreg = raw,
            IsUsed = false,
        };
    }

    /// <summary>
    /// True when two active regions claim the same flash bytes. See the call site in <see cref="TryParse"/>.
    /// </summary>
    private static bool HasOverlappingRegions(List<IfdRegionEntry> regions)
    {
        int maxLimit = -1;
        foreach (var r in regions.Where(r => r.IsUsed).OrderBy(r => r.Base).ThenBy(r => r.Limit))
        {
            if (r.Base <= maxLimit) return true;
            if (r.Limit > maxLimit) maxLimit = r.Limit;
        }
        return false;
    }

    /// <summary>
    /// Region names follow the Intel descriptor definition as used by ifdtool
    /// (0 FD, 1 BIOS, 2 ME, 3 GbE, 4 PDR, 5 DevExp1, 6 BIOS2, 7 reserved, 8 EC, 9 DevExp2, 10 IE,
    /// 11/12 10GbE, 15 PTT). QC2-005: index 9 is Device Expansion 2 — it is NOT the GbE region (index 3 is);
    /// the descriptor tools also use it as the "rest of the low address space" filler next to ME/BIOS on
    /// W790 (43 MB) and Z890 (6 MB), so labelling it GbE made the safety gate emit a blocking "Intel GbE
    /// region — holds MAC/VPD" zone over an unrelated 43 MB span.
    /// </summary>
    private static (FlashRegionKind Kind, string Name) ClassifyRegion(int index) => index switch
    {
        0 => (FlashRegionKind.FlashDescriptor, "Flash Descriptor (IFD)"),
        1 => (FlashRegionKind.Bios, "BIOS Region"),
        2 => (FlashRegionKind.IntelMe, "Intel ME / CSME"),
        3 => (FlashRegionKind.Gbe, "Gigabit Ethernet (GbE)"),
        4 => (FlashRegionKind.PlatformData, "Platform Data (PDR)"),
        5 => (FlashRegionKind.Unknown, "Device Expansion 1"),
        6 => (FlashRegionKind.Bios, "Secondary BIOS"),
        7 => (FlashRegionKind.Unknown, "Reserved (FREG7)"),
        8 => (FlashRegionKind.EmbeddedController, "Embedded Controller (EC)"),
        9 => (FlashRegionKind.Unknown, "Device Expansion 2"),
        10 => (FlashRegionKind.Unknown, "Innovation Engine (IE)"),
        11 => (FlashRegionKind.Gbe, "10GbE 0"),
        12 => (FlashRegionKind.Gbe, "10GbE 1"),
        13 => (FlashRegionKind.Unknown, "Reserved (FREG13)"),
        14 => (FlashRegionKind.Unknown, "Reserved (FREG14)"),
        15 => (FlashRegionKind.Unknown, "PTT (FREG15)"),
        _ => (FlashRegionKind.Unknown, $"Extended Region {index}"),
    };

    private static string ClassifyMaster(int index) => index switch
    {
        0 => "Host CPU / BIOS (FLMSTR1)",
        1 => "Intel ME / CSME (FLMSTR2)",
        2 => "GbE Controller (FLMSTR3)",
        3 => "Reserved / IE (FLMSTR4)",
        4 => "Embedded Controller (FLMSTR5)",
        _ => $"Master {index + 1} (FLMSTR{index + 1})",
    };
}
