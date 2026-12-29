using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Single 32-byte partition entry inside an Intel ME/CSME Flash Partition Table ($FPT).
/// </summary>
public sealed class IntelMePartitionEntry
{
    public string Name { get; init; } = "";
    public string Owner { get; init; } = "";
    public uint Offset { get; init; }
    public uint Length { get; init; }
    public uint Tokens { get; init; }
    public uint MaxTokens { get; init; }
    public uint Flags { get; init; }
    public bool IsCodePartition => (Flags & 0x7Fu) == 0;
}

/// <summary>
/// Parsed Intel Management Engine / CSME / TXE region metadata ($FPT, version, SKU, $CPD, OEM key hash).
/// </summary>
public sealed class IntelMeInfo
{
    public int RegionOffset { get; init; }
    public int RegionLength { get; init; }
    public int FptOffset { get; init; }
    public byte HeaderVersion { get; init; }
    public byte EntryVersion { get; init; }
    public byte HeaderLength { get; init; }
    /// <summary>
    /// True when the $FPT header version stores an 8-bit zero-sum checksum at +0x0B (versions 0x10 and 0x20).
    /// Version 0x21 headers (CSME 12/14/16/18/19) store 0x00 there, so <see cref="FptChecksumValid"/> is not meaningful.
    /// </summary>
    public bool FptChecksumApplicable { get; init; }
    public bool FptChecksumValid { get; init; }
    public ushort MajorVersion { get; init; }
    public ushort MinorVersion { get; init; }
    public ushort HotfixVersion { get; init; }
    public ushort BuildVersion { get; init; }
    public string VersionString => MajorVersion > 0 ? $"{MajorVersion}.{MinorVersion}.{HotfixVersion}.{BuildVersion}" : "Unknown";
    public string SkuHint { get; init; } = "Unknown";
    public bool HasCpd { get; init; }
    public bool? HapOrMeAltDisable { get; init; }
    public List<IntelMePartitionEntry> Partitions { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Parser for Intel ME / CSME / TXE regions ($FPT partition table, 8-bit checksum, version/SKU detection),
/// plus IFD region extract/replace and dual-SPI split/merge utilities.
/// </summary>
public static class IntelMeParser
{
    private static ReadOnlySpan<byte> FptMagic => "$FPT"u8;
    private static ReadOnlySpan<byte> CpdMagic => "$CPD"u8;
    private static ReadOnlySpan<byte> Mn2Magic => "$MN2"u8;

    /// <summary>
    /// Parses the Intel ME/CSME region from a full SPI ROM (via <paramref name="ifd"/>) or a standalone ME region file.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> imageBytes, IntelFlashDescriptor? ifd, out IntelMeInfo? meInfo)
    {
        meInfo = null;
        if (ifd == null)
            IntelFlashDescriptor.TryParse(imageBytes, out ifd);

        int regOff = 0;
        int regLen = imageBytes.Length;
        if (ifd != null)
        {
            var meReg = ifd.Regions.FirstOrDefault(r => r.Kind == FlashRegionKind.IntelMe && r.IsUsed && r.Length >= 0x40);
            if (meReg == null || meReg.Base + meReg.Length > imageBytes.Length)
                return false;
            regOff = meReg.Base;
            regLen = meReg.Length;
        }

        if (regLen < 0x40 || regOff + regLen > imageBytes.Length)
            return false;

        var meSpan = imageBytes.Slice(regOff, regLen);

        int fptRel = -1;
        if (meSpan.Length >= 0x30 && meSpan.Slice(0x10, 4).SequenceEqual(FptMagic))
            fptRel = 0x10;
        else if (meSpan.Length >= 0x20 && meSpan.Slice(0x00, 4).SequenceEqual(FptMagic))
            fptRel = 0x00;

        // Not at the conventional start: some real images (e.g. an ASUS Z390 image after a
        // partial ME re-wrap) carry a valid $FPT deeper in the region. Scan the WHOLE ME region
        // for a structurally plausible table, preferring one whose header checksum validates.
        if (fptRel < 0)
        {
            int searchFrom = 0, fallback = -1;
            while (searchFrom + 0x20 <= meSpan.Length)
            {
                int idx = meSpan.Slice(searchFrom).IndexOf(FptMagic);
                if (idx < 0) break;
                int cand = searchFrom + idx;
                if (IsPlausibleFpt(meSpan, cand, out bool candCsum))
                {
                    if (candCsum) { fptRel = cand; break; }
                    if (fallback < 0) fallback = cand;
                }
                searchFrom = cand + 4;
            }
            if (fptRel < 0 && fallback >= 0) fptRel = fallback;
        }

        if (fptRel < 0 || fptRel + 0x20 > meSpan.Length)
            return false;

        uint numEntries = BinaryCursor.ReadU32LE(meSpan, fptRel + 4);
        byte hdrVer = meSpan[fptRel + 8];
        byte entVer = meSpan[fptRel + 9];
        byte hdrLen = meSpan[fptRel + 10];
        if (hdrLen < 0x20 || hdrLen > 0x60) hdrLen = 0x20;
        if (numEntries == 0 || numEntries > 128 || fptRel + hdrLen + (int)numEntries * 32 > meSpan.Length)
            return false;

        // The 8-bit zero-sum header checksum exists only in FPT header versions 0x10 and 0x20;
        // version 0x21 stores 0x00 at +0x0B and does not sum to zero.
        bool csumApplicable = FptHeaderHasZeroSumChecksum(hdrVer);
        bool csumOk = !csumApplicable || Checksums.VerifySum8(meSpan.Slice(fptRel, hdrLen));

        var partitions = new List<IntelMePartitionEntry>((int)numEntries);
        int entriesStart = fptRel + hdrLen;
        for (int i = 0; i < numEntries; i++)
        {
            int e = entriesStart + i * 32;
            string name = Encoding.ASCII.GetString(meSpan.Slice(e, 4)).TrimEnd('\0', ' ');
            string owner = Encoding.ASCII.GetString(meSpan.Slice(e + 4, 4)).TrimEnd('\0', ' ');
            uint off = BinaryCursor.ReadU32LE(meSpan, e + 8);
            uint len = BinaryCursor.ReadU32LE(meSpan, e + 12);
            uint tokens = BinaryCursor.ReadU32LE(meSpan, e + 16);
            uint maxTokens = BinaryCursor.ReadU32LE(meSpan, e + 20);
            uint flags = BinaryCursor.ReadU32LE(meSpan, e + 28);

            partitions.Add(new IntelMePartitionEntry
            {
                Name = name,
                Owner = owner,
                Offset = off,
                Length = len,
                Tokens = tokens,
                MaxTokens = maxTokens,
                Flags = flags,
            });
        }

        bool hasCpd = meSpan.Slice(0, Math.Min(meSpan.Length, 0x40000)).IndexOf(CpdMagic) >= 0;
        var (maj, min, hot, bld) = ExtractMeVersion(meSpan, partitions);
        string sku = InferSku(regLen, partitions, hasCpd, maj);

        var info = new IntelMeInfo
        {
            RegionOffset = regOff,
            RegionLength = regLen,
            FptOffset = regOff + fptRel,
            HeaderVersion = hdrVer,
            EntryVersion = entVer,
            HeaderLength = hdrLen,
            FptChecksumApplicable = csumApplicable,
            FptChecksumValid = csumOk,
            MajorVersion = maj,
            MinorVersion = min,
            HotfixVersion = hot,
            BuildVersion = bld,
            SkuHint = sku,
            HasCpd = hasCpd,
            HapOrMeAltDisable = ifd?.HapOrMeAltDisableSet,
        };
        info.Partitions.AddRange(partitions);
        if (!csumOk)
            info.Warnings.Add($"$FPT header at 0x{info.FptOffset:X} failed 8-bit zero-sum checksum.");

        meInfo = info;
        return true;
    }

    /// <summary>
    /// Structural sanity check for a candidate $FPT header at <paramref name="rel"/> inside the ME region:
    /// header length 0x20..0x60, 1..128 entries, whole table inside the region, printable partition
    /// tags, and reports whether the 8-bit header checksum validates.
    /// </summary>
    private static bool IsPlausibleFpt(ReadOnlySpan<byte> meSpan, int rel, out bool checksumOk)
    {
        checksumOk = false;
        if (rel < 0 || rel + 0x20 > meSpan.Length) return false;
        uint numEntries = BinaryCursor.ReadU32LE(meSpan, rel + 4);
        byte hdrLen = meSpan[rel + 10];
        if (hdrLen < 0x20 || hdrLen > 0x60) return false;
        if (numEntries == 0 || numEntries > 128) return false;
        if ((long)rel + hdrLen + (long)numEntries * 32 > meSpan.Length) return false;

        int entriesStart = rel + hdrLen;
        for (int i = 0; i < (int)Math.Min(numEntries, 8u); i++)
        {
            int e = entriesStart + i * 32;
            for (int j = 0; j < 4; j++)
            {
                byte c = meSpan[e + j];
                if (c != 0 && (c < 0x20 || c > 0x7E)) return false;
            }
        }
        byte hdrVer = meSpan[rel + 8];
        checksumOk = !FptHeaderHasZeroSumChecksum(hdrVer) || Checksums.VerifySum8(meSpan.Slice(rel, hdrLen));
        return true;
    }

    private static bool FptHeaderHasZeroSumChecksum(byte headerVersion) => headerVersion is 0x10 or 0x20;

    /// <summary>
    /// Extracts a named Flash Descriptor region (BIOS, Intel ME, GbE, PDR, EC, Descriptor) from a full SPI ROM.
    /// </summary>
    public static byte[] ExtractRegion(ReadOnlySpan<byte> romBytes, IntelFlashDescriptor ifd, FlashRegionKind kind)
    {
        ArgumentNullException.ThrowIfNull(ifd);
        var reg = ifd.Regions.FirstOrDefault(r => r.Kind == kind && r.IsUsed && r.Length > 0)
                  ?? throw new InvalidOperationException($"Intel IFD does not contain an active {kind} region.");
        if (reg.Base + reg.Length > romBytes.Length)
            throw new ArgumentOutOfRangeException(nameof(romBytes), $"Region {kind} extends beyond ROM length.");
        return romBytes.Slice(reg.Base, reg.Length).ToArray();
    }

    /// <summary>
    /// Safely replaces a Flash Descriptor region inside a copy of <paramref name="romBytes"/>,
    /// padding shorter replacements with 0xFF and rejecting oversized payloads.
    /// </summary>
    public static byte[] ReplaceRegionInCopy(
        ReadOnlySpan<byte> romBytes,
        IntelFlashDescriptor ifd,
        FlashRegionKind kind,
        ReadOnlySpan<byte> replacement)
    {
        ArgumentNullException.ThrowIfNull(ifd);
        var reg = ifd.Regions.FirstOrDefault(r => r.Kind == kind && r.IsUsed && r.Length > 0)
                  ?? throw new InvalidOperationException($"Intel IFD does not contain an active {kind} region.");
        if (replacement.Length > reg.Length)
            throw new InvalidOperationException($"Replacement {kind} blob ({replacement.Length:N0} B) exceeds region size ({reg.Length:N0} B).");
        if (reg.Base + reg.Length > romBytes.Length)
            throw new ArgumentOutOfRangeException(nameof(romBytes));

        byte[] copy = romBytes.ToArray();
        replacement.CopyTo(copy.AsSpan(reg.Base, replacement.Length));
        if (replacement.Length < reg.Length)
            copy.AsSpan(reg.Base + replacement.Length, reg.Length - replacement.Length).Fill(0xFF);
        return copy;
    }

    /// <summary>
    /// Splits a combined dual-SPI image (e.g., 24 MB = 8 MB + 16 MB) into two chip images at <paramref name="chip1Size"/>.
    /// </summary>
    public static (byte[] Chip1, byte[] Chip2) SplitDualSpi(ReadOnlySpan<byte> combinedImage, int chip1Size)
    {
        if (chip1Size <= 0 || chip1Size >= combinedImage.Length)
            throw new ArgumentOutOfRangeException(nameof(chip1Size), "Chip 1 split offset must lie strictly inside combined image.");
        return (combinedImage.Slice(0, chip1Size).ToArray(), combinedImage.Slice(chip1Size).ToArray());
    }

    /// <summary>
    /// Merges two dumped dual-SPI chip images back into a single linear flash image.
    /// </summary>
    public static byte[] MergeDualSpi(ReadOnlySpan<byte> chip1, ReadOnlySpan<byte> chip2)
    {
        byte[] merged = new byte[chip1.Length + chip2.Length];
        chip1.CopyTo(merged.AsSpan(0, chip1.Length));
        chip2.CopyTo(merged.AsSpan(chip1.Length, chip2.Length));
        return merged;
    }

    private static (ushort Major, ushort Minor, ushort Hotfix, ushort Build) ExtractMeVersion(
        ReadOnlySpan<byte> meSpan,
        List<IntelMePartitionEntry> partitions)
    {
        // Search FTPR partition first (or first 512 KB of ME region) for "$MN2" manifest header (version u16x4 at +0x1C)
        var ftpr = partitions.FirstOrDefault(p => p.Name.Equals("FTPR", StringComparison.OrdinalIgnoreCase));
        int searchStart = ftpr != null && ftpr.Offset < (uint)meSpan.Length ? (int)ftpr.Offset : 0;
        int searchLen = ftpr != null && ftpr.Length > 0
            ? (int)Math.Min(ftpr.Length, (uint)(meSpan.Length - searchStart))
            : Math.Min(meSpan.Length, 0x80000);

        if (searchLen >= 0x40)
        {
            var slice = meSpan.Slice(searchStart, searchLen);
            int mn2 = slice.IndexOf(Mn2Magic);
            if (mn2 >= 0 && mn2 + 0x24 <= slice.Length)
            {
                ushort maj = BinaryCursor.ReadU16LE(slice, mn2 + 0x1C);
                ushort min = BinaryCursor.ReadU16LE(slice, mn2 + 0x1E);
                ushort hot = BinaryCursor.ReadU16LE(slice, mn2 + 0x20);
                ushort bld = BinaryCursor.ReadU16LE(slice, mn2 + 0x22);
                if (maj >= 1 && maj <= 30 && min <= 100)
                    return (maj, min, hot, bld);
            }
        }
        return (0, 0, 0, 0);
    }

    private static string InferSku(int regionLen, List<IntelMePartitionEntry> partitions, bool hasCpd, ushort major)
    {
        if (partitions.Count == 1 && partitions[0].Name.Equals("FTPR", StringComparison.OrdinalIgnoreCase))
            return "Cleaned / Minimal (FTPR-only)";
        if (major >= 11 || hasCpd)
            return regionLen >= 4 * 1024 * 1024 ? "CSME Corporate (H/AMT)" : "CSME Consumer (LP/H)";
        return regionLen >= 4 * 1024 * 1024 ? "ME Corporate (5MB+)" : "ME Consumer (1.5-2MB)";
    }
}
