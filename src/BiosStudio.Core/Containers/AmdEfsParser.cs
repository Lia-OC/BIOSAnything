using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Represents a single entry inside an AMD PSP ($PSP/$PL2) or BIOS ($BHD/$BL2) directory table.
/// </summary>
public sealed class AmdDirectoryEntry
{
    public string DirectoryCookie { get; init; } = "";
    public byte Type { get; init; }
    public string TypeName { get; init; } = "";
    public byte SubProgram { get; init; }
    public byte RegionType { get; init; }
    public byte Flags { get; init; }
    public uint Size { get; init; }
    public ulong RawLocation { get; init; }
    public ulong DestinationAddress { get; init; }
    public int FileOffset { get; init; } = -1;
    public int AddressMode { get; init; }

    public bool IsResetImage => (Flags & 0x01) != 0;
    public bool IsCopyImage => (Flags & 0x02) != 0;
    public bool IsReadOnly => (Flags & 0x04) != 0;
    public bool IsCompressed => (Flags & 0x08) != 0;
}

/// <summary>
/// Parsed AMD $PSP, $PL2, $BHD, or $BL2 directory table.
/// </summary>
public sealed class AmdDirectoryTable
{
    public string Cookie { get; init; } = "";
    public int FileOffset { get; init; }
    public int TableByteLength { get; init; }
    public uint StoredChecksum { get; init; }
    public uint ComputedChecksum { get; init; }
    public bool ChecksumValid => StoredChecksum == ComputedChecksum;
    public uint AdditionalInfo { get; init; }
    public bool IsBiosDirectory => Cookie is "$BHD" or "$BL2";
    public List<AmdDirectoryEntry> Entries { get; } = new();
}

/// <summary>
/// Parsed AMD Embedded Firmware Structure (EFS) and all reachable PSP/BIOS directories
/// (including AM5 EFS Gen 2 Image Slot Headers 0x48/0x4A -> $PL2 -> Type 0x49 $BL2).
/// </summary>
public sealed class AmdEfsInfo
{
    public int EfsOffset { get; init; } = -1;
    public uint ImcFwPtr { get; init; }
    public uint GecFwPtr { get; init; }
    public uint XhciFwPtr { get; init; }
    public List<AmdDirectoryTable> Directories { get; } = new();
    public List<string> Warnings { get; } = new();

    public IEnumerable<AmdDirectoryEntry> AllPspEntries =>
        Directories.Where(d => !d.IsBiosDirectory).SelectMany(d => d.Entries);

    public IEnumerable<AmdDirectoryEntry> AllBiosEntries =>
        Directories.Where(d => d.IsBiosDirectory).SelectMany(d => d.Entries);

    public List<FlashRegion> ToFlashRegions(int imageLength)
    {
        var regions = new List<FlashRegion>();
        var seenBiosRegions = new HashSet<(FlashRegionKind, int, int)>();

        if (EfsOffset >= 0 && EfsOffset + 0x40 <= imageLength)
        {
            regions.Add(new FlashRegion
            {
                Kind = FlashRegionKind.AmdEfs,
                Name = "AMD EFS",
                Offset = EfsOffset,
                Length = Math.Min(0x1000, imageLength - EfsOffset),
                IsFixedAddress = true,
                Notes = "Embedded Firmware Structure (0x55AA55AA)",
            });
        }

        foreach (var dir in Directories)
        {
            regions.Add(new FlashRegion
            {
                Kind = dir.IsBiosDirectory ? FlashRegionKind.AmdBiosDirectory : FlashRegionKind.AmdPspDirectory,
                Name = $"AMD {dir.Cookie} Directory",
                Offset = dir.FileOffset,
                Length = dir.TableByteLength,
                IsFixedAddress = true,
                Notes = $"Entries={dir.Entries.Count}, Fletcher32={(dir.ChecksumValid ? "OK" : "BAD")}",
            });

            foreach (var e in dir.Entries)
            {
                if (e.FileOffset < 0 || e.FileOffset >= imageLength || e.Size == 0)
                    continue;
                if (!e.IsCompressed && (long)e.FileOffset + e.Size > imageLength)
                    continue;

                int regionLen = e.IsCompressed
                    ? (int)Math.Min(e.Size, (uint)(imageLength - e.FileOffset))
                    : (int)e.Size;

                if (dir.IsBiosDirectory && (e.Type == 0x62 || e.Type == 0x68))
                {
                    if (!seenBiosRegions.Add((FlashRegionKind.Bios, e.FileOffset, regionLen)))
                        continue;
                    regions.Add(new FlashRegion
                    {
                        Kind = FlashRegionKind.Bios,
                        Name = e.Type == 0x62 ? "AMD BIOS Reset Image (0x62)" : "AMD Secondary BIOS Volume (0x68)",
                        Offset = e.FileOffset,
                        Length = regionLen,
                        IsReadOnly = e.IsReadOnly,
                        Notes = $"Flags=0x{e.Flags:X2}, Compressed={e.IsCompressed}, DeclaredSize=0x{e.Size:X}",
                    });
                }
                else if (dir.IsBiosDirectory && e.Type == 0x66)
                {
                    if (!seenBiosRegions.Add((FlashRegionKind.Microcode, e.FileOffset, regionLen)))
                        continue;
                    regions.Add(new FlashRegion
                    {
                        Kind = FlashRegionKind.Microcode,
                        Name = $"AMD Microcode Patch (0x66, Sub={e.SubProgram})",
                        Offset = e.FileOffset,
                        Length = regionLen,
                        Notes = $"Dest=0x{e.DestinationAddress:X}",
                    });
                }
            }
        }

        return regions;
    }
}

/// <summary>
/// Parser for AMD Embedded Firmware Structure (0x55AA55AA) and $PSP / $PL2 / 2PSP / $BHD / $BL2 / 2BHD directories,
/// including AM5 EFS Gen 2 Image Slot Headers (Type 0x48 / 0x4A -> $PL2 -> Type 0x49 $BL2).
/// </summary>
public static class AmdEfsParser
{
    public const uint EfsMagic = 0x55AA55AAu;
    public const uint PspCookie = 0x50535024u;     // "$PSP"
    public const uint PspL2Cookie = 0x324C5024u;   // "$PL2"
    public const uint ComboPspCookie = 0x50535032u;// "2PSP"
    public const uint BhdCookie = 0x44484224u;     // "$BHD"
    public const uint BhdL2Cookie = 0x324C4224u;   // "$BL2"
    public const uint ComboBhdCookie = 0x44484232u;// "2BHD"

    private static readonly int[] StandardEfsOffsets =
    {
        0x020000,
        0x100000,
        0x200000,
        0x400000,
        0x800000,
        0x820000,
        0xC20000,
        0xE20000,
        0xF20000,
        0xFA0000,
        0x000000,
    };

    public static bool TryParse(ReadOnlySpan<byte> imageBytes, out AmdEfsInfo? efsInfo)
    {
        efsInfo = null;
        if (imageBytes.Length < 0x40)
            return false;

        var candidateOffsets = new List<int>();
        foreach (int off in StandardEfsOffsets)
        {
            if (off + 0x40 <= imageBytes.Length)
                candidateOffsets.Add(off);
            int hi32 = 0x1000000 + off;
            if (imageBytes.Length > 0x1000000 && hi32 + 0x40 <= imageBytes.Length)
                candidateOffsets.Add(hi32);
        }

        int[] fromEndOffsets = { 0x60000, 0xE0000, 0x1E0000, 0x3E0000, 0x7E0000 };
        foreach (int rel in fromEndOffsets)
        {
            int off = imageBytes.Length - rel;
            if (off >= 0 && off + 0x40 <= imageBytes.Length && !candidateOffsets.Contains(off))
                candidateOffsets.Add(off);
        }

        foreach (int efsOff in candidateOffsets)
        {
            if (BinaryCursor.ReadU32LE(imageBytes, efsOff) != EfsMagic)
                continue;

            var parsed = ParseAtEfsOffset(imageBytes, efsOff);
            if (parsed.Directories.Count > 0)
            {
                efsInfo = parsed;
                return true;
            }
        }

        // Fallback: direct scan on 4KB boundaries for $PSP or $BHD (e.g. partial AMD dumps)
        var fallback = new AmdEfsInfo { EfsOffset = -1 };
        var visited = new HashSet<int>();
        for (int off = 0; off + 16 <= imageBytes.Length; off += 0x1000)
        {
            uint c = BinaryCursor.ReadU32LE(imageBytes, off);
            if (c == PspCookie || c == PspL2Cookie || c == BhdCookie || c == BhdL2Cookie)
                TryParseDirectoryRecursive(imageBytes, off, fallback, visited);
        }

        if (fallback.Directories.Count > 0)
        {
            efsInfo = fallback;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Recalculates and writes the Fletcher-32 checksum at offset 0x04 over bytes [0x08 .. end] of an AMD directory table.
    /// </summary>
    public static uint RecalculateDirectoryChecksum(Span<byte> directoryTableBytes)
    {
        if (directoryTableBytes.Length < 16)
            throw new ArgumentException("AMD directory table must be at least 16 bytes.", nameof(directoryTableBytes));
        uint fletcher = Checksums.Fletcher32(directoryTableBytes[8..]);
        BinaryCursor.WriteU32LE(directoryTableBytes, 4, fletcher);
        return fletcher;
    }

    private static AmdEfsInfo ParseAtEfsOffset(ReadOnlySpan<byte> imageBytes, int efsOff)
    {
        var info = new AmdEfsInfo
        {
            EfsOffset = efsOff,
            ImcFwPtr = BinaryCursor.ReadU32LE(imageBytes, efsOff + 0x14),
            GecFwPtr = BinaryCursor.ReadU32LE(imageBytes, efsOff + 0x18),
            XhciFwPtr = BinaryCursor.ReadU32LE(imageBytes, efsOff + 0x1C),
        };

        var visited = new HashSet<int>();
        // Include +0x14 (used for $PSP #1 on AM5 EFS Gen 2 like B850M-AYW!) as well as +0x18..+0x44;
        // TryParseDirectoryRecursive strictly checks for valid directory magic cookies before parsing.
        int[] ptrOffsets = { 0x14, 0x18, 0x1C, 0x20, 0x24, 0x28, 0x2C, 0x30, 0x34, 0x38, 0x3C, 0x40, 0x44, 0x48, 0x4C };
        foreach (int rel in ptrOffsets)
        {
            if (efsOff + rel + 4 > imageBytes.Length) break;
            uint ptr = BinaryCursor.ReadU32LE(imageBytes, efsOff + rel);
            int dirOff = TranslatePointer(ptr, imageBytes.Length);
            if (dirOff < 0) continue;
            TryParseDirectoryRecursive(imageBytes, dirOff, info, visited);
        }

        return info;
    }

    private static void TryParseDirectoryRecursive(
        ReadOnlySpan<byte> imageBytes,
        int dirOffset,
        AmdEfsInfo info,
        HashSet<int> visited)
    {
        // Depth/cycle guard: visited blocks cycles, the cap blocks pathological deep chains.
        if (visited.Count > 256) return;
        if (dirOffset < 0 || dirOffset + 16 > imageBytes.Length || !visited.Add(dirOffset))
            return;

        uint cookieVal = BinaryCursor.ReadU32LE(imageBytes, dirOffset);
        if (cookieVal == ComboPspCookie || cookieVal == ComboBhdCookie)
        {
            ParseComboDirectory(imageBytes, dirOffset, info, visited);
            return;
        }

        bool isPsp = cookieVal == PspCookie || cookieVal == PspL2Cookie;
        bool isBhd = cookieVal == BhdCookie || cookieVal == BhdL2Cookie;
        if (!isPsp && !isBhd)
            return;

        uint storedCsum = BinaryCursor.ReadU32LE(imageBytes, dirOffset + 4);
        uint totalEntries = BinaryCursor.ReadU32LE(imageBytes, dirOffset + 8);
        uint addInfo = BinaryCursor.ReadU32LE(imageBytes, dirOffset + 12);

        if (totalEntries == 0 || totalEntries > 256)
            return;

        int entrySize = isBhd ? 24 : 16;
        int tableLen = 16 + (int)totalEntries * entrySize;
        if (dirOffset + tableLen > imageBytes.Length)
            return;

        uint computed = Checksums.Fletcher32(imageBytes.Slice(dirOffset + 8, tableLen - 8));
        string cookieStr = Encoding.ASCII.GetString(imageBytes.Slice(dirOffset, 4));

        var table = new AmdDirectoryTable
        {
            Cookie = cookieStr,
            FileOffset = dirOffset,
            TableByteLength = tableLen,
            StoredChecksum = storedCsum,
            ComputedChecksum = computed,
            AdditionalInfo = addInfo,
        };

        if (!table.ChecksumValid)
            info.Warnings.Add($"AMD {cookieStr} at 0x{dirOffset:X} has Fletcher-32 mismatch (stored 0x{storedCsum:X8}, computed 0x{computed:X8}).");

        // Record child directory offsets to recurse after adding current table
        var childDirOffsets = new List<int>();

        for (int i = 0; i < totalEntries; i++)
        {
            int eOff = dirOffset + 16 + i * entrySize;
            if (isPsp)
            {
                byte type = imageBytes[eOff];
                byte subProg = imageBytes[eOff + 1];
                uint size = BinaryCursor.ReadU32LE(imageBytes, eOff + 4);
                ulong loc = BinaryCursor.ReadU64LE(imageBytes, eOff + 8);
                int addrMode = (int)((loc >> 62) & 0x3UL);
                int fileOff = TranslateEntryLocation(loc, addrMode, dirOffset, imageBytes.Length);

                table.Entries.Add(new AmdDirectoryEntry
                {
                    DirectoryCookie = cookieStr,
                    Type = type,
                    TypeName = GetPspTypeName(type),
                    SubProgram = subProg,
                    Size = size,
                    RawLocation = loc,
                    FileOffset = fileOff,
                    AddressMode = addrMode,
                });

                if ((type == 0x40 || type == 0x49 || type == 0x70) && fileOff >= 0)
                {
                    // Direct L2 PSP ($PL2) or L2 BIOS ($BL2) directory pointer
                    childDirOffsets.Add(fileOff);
                }
                else if ((type == 0x48 || type == 0x4A) && fileOff >= 0 && fileOff + 0x20 <= imageBytes.Length)
                {
                    // AM5 / Zen 3+ 32-byte Image Slot Header (ISH):
                    // +0x00 Fletcher32, +0x04 BootPriority, +0x08 UpdateRetries, +0x0C GlitchRetries,
                    // +0x10 u32 L2Location ($PL2 offset!), +0x14 u32 PspId, +0x18 u32 SlotMaxSize
                    uint l2Ptr = BinaryCursor.ReadU32LE(imageBytes, fileOff + 0x10);
                    int l2Off = TranslatePointer(l2Ptr, imageBytes.Length);
                    if (l2Off >= 0)
                        childDirOffsets.Add(l2Off);
                }
            }
            else
            {
                byte type = imageBytes[eOff];
                byte regionType = imageBytes[eOff + 1];
                byte flags = imageBytes[eOff + 2];
                byte subProg = imageBytes[eOff + 3];
                uint size = BinaryCursor.ReadU32LE(imageBytes, eOff + 4);
                ulong srcAddr = BinaryCursor.ReadU64LE(imageBytes, eOff + 8);
                ulong dstAddr = BinaryCursor.ReadU64LE(imageBytes, eOff + 16);
                int addrMode = (int)((srcAddr >> 62) & 0x3UL);
                int fileOff = TranslateEntryLocation(srcAddr, addrMode, dirOffset, imageBytes.Length);

                table.Entries.Add(new AmdDirectoryEntry
                {
                    DirectoryCookie = cookieStr,
                    Type = type,
                    TypeName = GetBiosTypeName(type),
                    RegionType = regionType,
                    Flags = flags,
                    SubProgram = subProg,
                    Size = size,
                    RawLocation = srcAddr,
                    DestinationAddress = dstAddr,
                    FileOffset = fileOff,
                    AddressMode = addrMode,
                });

                if (type == 0x70 && fileOff >= 0)
                    childDirOffsets.Add(fileOff);
            }
        }

        info.Directories.Add(table);

        foreach (int childOff in childDirOffsets)
            TryParseDirectoryRecursive(imageBytes, childOff, info, visited);
    }

    private static void ParseComboDirectory(
        ReadOnlySpan<byte> imageBytes,
        int dirOffset,
        AmdEfsInfo info,
        HashSet<int> visited)
    {
        if (dirOffset + 32 > imageBytes.Length) return;
        uint totalEntries = BinaryCursor.ReadU32LE(imageBytes, dirOffset + 8);
        if (totalEntries == 0 || totalEntries > 64) return;
        if (dirOffset + 32 + (int)totalEntries * 16 > imageBytes.Length) return;

        for (int i = 0; i < totalEntries; i++)
        {
            int eOff = dirOffset + 32 + i * 16;
            ulong ptr = BinaryCursor.ReadU64LE(imageBytes, eOff + 8);
            int target = TranslatePointer((uint)(ptr & 0xFFFFFFFFUL), imageBytes.Length);
            if (target >= 0)
                TryParseDirectoryRecursive(imageBytes, target, info, visited);
        }
    }

    public static int TranslatePointer(uint ptr, int imageLength)
    {
        if (ptr == 0 || ptr == 0xFFFFFFFFu)
            return -1;

        if (ptr < (uint)imageLength)
            return (int)ptr;

        if ((ptr & 0xF0000000u) == 0xF0000000u)
        {
            ulong baseAddr = 0x100000000UL - (ulong)imageLength;
            if (ptr >= baseAddr)
            {
                long off = (long)(ptr - baseAddr);
                if (off >= 0 && off < imageLength)
                    return (int)off;
            }

            uint mask = imageLength > 0x2000000 ? 0x03FFFFFFu
                : (imageLength > 0x1000000 ? 0x01FFFFFFu : 0x00FFFFFFu);
            int masked = (int)(ptr & mask);
            if (masked < imageLength)
                return masked;
        }

        return -1;
    }

    private static int TranslateEntryLocation(ulong rawLocation, int addrMode, int dirOffset, int imageLength)
    {
        ulong addr = rawLocation & 0x3FFFFFFFFFFFFFFFUL;
        if (addr == 0 || rawLocation == 0xFFFFFFFFFFFFFFFFUL)
            return -1;

        return addrMode switch
        {
            0 => addr <= 0xFFFFFFFFUL ? TranslatePointer((uint)addr, imageLength) : -1,
            1 => addr < (ulong)imageLength ? (int)addr : -1,
            2 => (long)dirOffset + (long)addr >= 0 && (long)dirOffset + (long)addr < imageLength
                ? dirOffset + (int)addr
                : -1,
            3 => addr < (ulong)imageLength ? (int)addr : -1,
            _ => -1,
        };
    }

    public static string GetPspTypeName(byte type) => type switch
    {
        0x00 => "AMD Public Key",
        0x01 => "PSP Bootloader",
        0x02 => "PSP Secure OS",
        0x03 => "PSP Recovery Bootloader",
        0x04 => "PSP NVRAM",
        0x05 => "BIOS RTM Public Key",
        0x06 => "BIOS RTM Volume",
        0x07 => "BIOS RTM Signature",
        0x08 => "SMU Offchip Firmware",
        0x09 => "AMD Secure Debug Key",
        0x0A => "OEM Public Key",
        0x0B => "Soft Fuse Chain",
        0x12 => "SMU Firmware 2",
        0x21 => "Wrapped iKEK",
        0x24 => "Security Policy Binary",
        0x30 => "AGESA Bootloader 0 (ABL0)",
        0x40 => "Level 2 PSP Directory ($PL2)",
        0x48 => "L2A Image Slot Header (ISH)",
        0x49 => "Level 2 BIOS Directory ($BL2)",
        0x4A => "L2B Image Slot Header (ISH)",
        0x50 => "KVM Engine",
        0x55 => "SPL Table",
        0x73 => "PSP Firmware / MP2",
        0x76 => "SMU / MP5 Firmware",
        _ => $"PSP Entry 0x{type:X2}",
    };

    public static string GetBiosTypeName(byte type) => type switch
    {
        0x60 => "APCS / APOB NV Copy",
        0x61 => "APOB (AGESA Output Block)",
        0x62 => "BIOS Reset Image (UEFI FV)",
        0x63 => "APOR / BIOS NV",
        0x64 => "PMU Firmware Code",
        0x65 => "PMU Firmware Data",
        0x66 => "x86 Microcode Patch (MPB)",
        0x67 => "Coreboot/APCB Data",
        0x68 => "Secondary BIOS Volume",
        0x6A => "MP2 Firmware",
        0x70 => "Level 2 BIOS Directory ($BL2)",
        0x73 => "AGESA / PSP FW",
        0x76 => "SMU / MP5 FW",
        _ => $"BIOS Entry 0x{type:X2}",
    };
}
