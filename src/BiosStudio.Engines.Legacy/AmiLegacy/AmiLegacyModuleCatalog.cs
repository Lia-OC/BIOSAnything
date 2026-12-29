using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Metadata entry describing a standard AMIBIOS6 / AMIBIOS8 (MMTool 3.x) Module ID.
/// </summary>
public readonly record struct AmiModuleDescriptor(
    byte ModuleId,
    string Name,
    string Category,
    FirmwareNodeKind NodeKind,
    bool IsCoreSizeLocked = false);

/// <summary>
/// Complete AMIBIOS6 &amp; AMIBIOS8 Module ID catalog matching MMTool 3.x / AMI ROM Utilities
/// and real hardware ROMs (ASUS X48 P5E3, X58 Rampage II/III).
/// </summary>
public static class AmiLegacyModuleCatalog
{
    private static readonly Dictionary<byte, AmiModuleDescriptor> Known = new()
    {
        [0x00] = new(0x00, "POST", "Core", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x01] = new(0x01, "Runtime", "Core", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x02] = new(0x02, "Setup Server", "Setup", FirmwareNodeKind.LegacyModule),
        [0x03] = new(0x03, "Setup Data (Core 6/7)", "Setup", FirmwareNodeKind.LegacyModule),
        [0x04] = new(0x04, "Setup Client", "Setup", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x05] = new(0x05, "Remote Server", "Management", FirmwareNodeKind.LegacyModule),
        [0x06] = new(0x06, "DMI Data (_AMIDMI_)", "SMBIOS/DMI", FirmwareNodeKind.SmbiosTable),
        [0x08] = new(0x08, "Interface / Runtime Extension", "Core", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x0B] = new(0x0B, "DMI Code", "SMBIOS/DMI", FirmwareNodeKind.SmbiosTable),
        [0x0C] = new(0x0C, "ROM ID / BIOS Tag", "Metadata", FirmwareNodeKind.LegacyModule),
        [0x0E] = new(0x0E, "OEM Logo (Large)", "Logo", FirmwareNodeKind.LegacyModule),
        [0x0F] = new(0x0F, "Small Logo / EPA", "Logo", FirmwareNodeKind.LegacyModule),
        [0x10] = new(0x10, "ACPI AML", "ACPI", FirmwareNodeKind.AcpiTable),
        [0x11] = new(0x11, "P6 CPU Microcode", "Microcode", FirmwareNodeKind.MicrocodeBank),
        [0x12] = new(0x12, "NVRAM / Config Defaults", "Setup", FirmwareNodeKind.NvramStore),
        [0x13] = new(0x13, "DMI / SMBIOS Data (Alt)", "SMBIOS/DMI", FirmwareNodeKind.SmbiosTable),
        [0x14] = new(0x14, "ASF Table", "Management", FirmwareNodeKind.LegacyModule),
        [0x15] = new(0x15, "Early Init / ACPI / USB Helper", "Core/ACPI", FirmwareNodeKind.AcpiTable, IsCoreSizeLocked: true),
        [0x18] = new(0x18, "ADM / ACPI-SMBIOS Support", "ACPI/Display", FirmwareNodeKind.AcpiTable),
        [0x19] = new(0x19, "ADM Font", "Font", FirmwareNodeKind.LegacyModule),
        [0x1A] = new(0x1A, "Small Logo (Alt)", "Logo", FirmwareNodeKind.LegacyModule),
        [0x1B] = new(0x1B, "Single Link Arch BIOS (SLAB)", "Core", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x1C] = new(0x1C, "BIOS Core Extension", "Core", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x1E] = new(0x1E, "USB / Storage Driver", "Driver", FirmwareNodeKind.LegacyModule),
        [0x20] = new(0x20, "PCI AddOn Option ROM", "OptionROM", FirmwareNodeKind.OptionRom),
        [0x21] = new(0x21, "Multilanguage / Setup Strings (GNAL)", "Setup", FirmwareNodeKind.LegacyModule),
        [0x22] = new(0x22, "User Defined / OEM", "OEM", FirmwareNodeKind.LegacyModule),
        [0x23] = new(0x23, "ACPI / SLIC Table", "ACPI", FirmwareNodeKind.AcpiTable),
        [0x25] = new(0x25, "Intel AMT / RAID Extension", "Extension", FirmwareNodeKind.LegacyModule),
        [0x28] = new(0x28, "OEM / SLP / SLIC", "OEM", FirmwareNodeKind.AcpiTable),
        [0x2B] = new(0x2B, "OEM / Setup Extension", "Setup/OEM", FirmwareNodeKind.LegacyModule),
        [0x30] = new(0x30, "OEM BIOS Header / Font ($ASUSAMI$)", "OEM/Font", FirmwareNodeKind.LegacyModule),
        [0x3C] = new(0x3C, "OEM Splash Logo (GIF/BMP)", "Logo", FirmwareNodeKind.LegacyModule),
        [0x55] = new(0x55, "Memory Init (PE32 — UCLK/tRFC)", "Core/MemInit", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        [0x80] = new(0x80, "Language / Font / Core Table", "Language/OEM", FirmwareNodeKind.LegacyModule),
        [0xA2] = new(0xA2, "PE32 Runtime Extension", "Extension", FirmwareNodeKind.LegacyModule),
        [0xE6] = new(0xE6, "OEM Storage/Display Driver (MVDR)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xE7] = new(0xE7, "OEM UI Extension (MVUI)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xF0] = new(0xF0, "Core System Upper (0xF0)", "Core", FirmwareNodeKind.LegacyModule),
        [0xF2] = new(0xF2, "OEM/Board Utility (EZ Flash / Splash)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xF3] = new(0xF3, "OEM Firmware Extension (0xF3)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xF4] = new(0xF4, "OEM/Platform Extension (0xF4)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xF5] = new(0xF5, "OEM/Setup Extension (0xF5)", "OEM", FirmwareNodeKind.LegacyModule),
        [0xFC] = new(0xFC, "SMBIOS / ACPI / Core Upper", "SMBIOS/ACPI", FirmwareNodeKind.SmbiosTable),
        [0xFD] = new(0xFD, "NVRAM / ESCD", "NVRAM", FirmwareNodeKind.NvramStore),
        [0xFE] = new(0xFE, "ROM Hole Descriptor", "Hole", FirmwareNodeKind.RawData),
    };

    public static AmiModuleDescriptor Describe(byte moduleId)
    {
        if (Known.TryGetValue(moduleId, out var d)) return d;
        if (moduleId is >= 0x40 and <= 0x7F)
            return new(moduleId, $"OEM / Chipset Module 0x{moduleId:X2}", "OEM", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0x81 and <= 0xEF)
            return new(moduleId, $"OEM Extension 0x{moduleId:X2}", "OEM", FirmwareNodeKind.LegacyModule);
        if (moduleId is >= 0xF0 and <= 0xFB)
            return new(moduleId, $"Core System Upper 0x{moduleId:X2}", "Core", FirmwareNodeKind.LegacyModule);
        return new(moduleId, $"Module 0x{moduleId:X2}", "Unknown", FirmwareNodeKind.LegacyModule);
    }

    public static string Describe1BSubModuleType(byte subType) => subType switch
    {
        0x00 => "POST Core",
        0x01 => "Runtime Services",
        0x02 => "Setup Control Data",
        0x03 => "Setup Token / Defaults",
        0x04 => "ACPI / DSDT Table",
        0x05 => "SMBIOS / DMI Core",
        0x06 => "BootBlock Interface",
        0x07 => "USB / Legacy Core",
        0x08 => "PCI / PnP Routing",
        _ => $"SLAB SubModule 0x{subType:X2}",
    };

    public static string? FormatSubId(byte moduleId, uint subId)
    {
        if (subId == 0) return null;
        if (moduleId == 0x20)
        {
            ushort venId = (ushort)(subId & 0xFFFF);
            ushort devId = (ushort)(subId >> 16);
            return $"PCI {venId:X4}:{devId:X4}";
        }
        if (moduleId == 0x21)
        {
            // Low 16 bits in real AMIBIOS8 are ASCII lang code (e.g. 0x5553 = 'U','S' -> "US")
            byte hi = (byte)((subId >> 8) & 0xFF);
            byte lo = (byte)(subId & 0xFF);
            if (hi >= 0x20 && hi <= 0x7E && lo >= 0x20 && lo <= 0x7E)
                return Encoding.ASCII.GetString(new[] { hi, lo });
        }
        return $"0x{subId:X8}";
    }
}

/// <summary>
/// Parsed AMIBIOS6 / AMIBIOS8 module record in the ROM linked list.
/// Supports both real AMIBIOSC0800 Core 8.00 20-byte headers (`hdr = linkPos - 8`)
/// and legacy AMIBIOS6/synthetic headers.
/// </summary>
public sealed class AmiModuleEntry
{
    public int Index { get; set; }
    public string NodeId { get; set; } = "";
    public byte ModuleId { get; set; }
    public byte Flags { get; set; }
    public byte Instance { get; set; }
    public byte HeaderChecksum { get; set; }
    public uint Checksum32 { get; set; }
    public bool Checksum32Valid { get; set; } = true;
    public ushort SizeLow16 { get; set; }
    public uint SubId { get; set; }
    public int RomOffset { get; set; }
    public int HeaderLength { get; set; } = 20;
    public int AllocatedSlotLength { get; set; }
    public int OriginalAllocCompSize { get; set; }
    public int AllocCompSize { get; set; }
    public int ExactCompressedSize { get; set; }
    public uint NextModuleAddr { get; set; } = 0xFFFFFFFFu;
    public uint LoadAddress { get; set; }
    public int UncompressedSize { get; set; }
    public int CompressedSize { get; set; }
    public CodecId Codec { get; set; }
    public bool IsFixedAddress { get; set; }
    public bool IsAmi6Format { get; set; }
    public bool IsRealCore8Format { get; set; }

    /// <summary>True when this module lives inside an <c>AMIEBBLK</c> (AMI Extended BootBlock) container, not the main chain.</summary>
    public bool IsExtendedBootBlock { get; set; }
    public byte[] RawHeader { get; set; } = Array.Empty<byte>();
    public byte[] CompressedData { get; set; } = Array.Empty<byte>();
    public byte[]? DecompressedData { get; set; }
    public bool IsModified { get; set; }
    public List<Ami1BSubModuleEntry> SubModules { get; } = new();
}

/// <summary>
/// Internal SLAB sub-module descriptor inside decompressed AMIBIOS8 Module 0x1B.
/// </summary>
public sealed class Ami1BSubModuleEntry
{
    public int Index { get; init; }
    /// <summary>Offset of the segment payload inside the decompressed 0x1B buffer, or -1 when the directory only
    /// describes destination memory segments (real Core 8.00 SLAB: no on-disk payload offset is derivable).</summary>
    public int OffsetIn1B { get; init; }
    public uint DestAddress { get; init; }
    public int Size { get; init; }
    public byte SubModuleType { get; init; }
    public byte Flags { get; init; }
    /// <summary>Segment name from the SLAB name table (real Core 8.00 layout, e.g. `POST_CSEG`); empty for the 12-byte synthetic layout.</summary>
    public string SegmentName { get; init; } = "";
    public string Name => !string.IsNullOrEmpty(SegmentName)
        ? SegmentName
        : AmiLegacyModuleCatalog.Describe1BSubModuleType(SubModuleType);
}

/// <summary>
/// Parses the SLAB sub-module directory at the start of an uncompressed AMIBIOS8 0x1B module.
/// Two layouts are supported:
/// <list type="number">
/// <item>Synthetic 12-byte descriptors starting at hdrSize (offsets/sizes are in-buffer payload slices).</item>
/// <item>Real Core 8.00 SLAB directory: <c>[u16 count][u16 hdrSize]</c> followed by <c>count</c> × 8-byte records
/// <c>{u32 load/destination address, u32 size | 0x80000000 flag}</c> at +4, then a name table up to <c>hdrSize</c>
/// (<c>"4.12\0" / "4.08\0"</c> version banner + padding, then entries <c>u8 type, u16 recordOffset (4 + 8·index),
/// ASCIIZ name</c>). Real records describe destination memory segments: the parser reports name / type / destination
/// address / size and leaves <see cref="Ami1BSubModuleEntry.OffsetIn1B"/> at -1 (no bogus in-buffer slice).</item>
/// </list>
/// </summary>
public static class Ami1BSlabParser
{
    public static List<Ami1BSubModuleEntry> ParseSubModules(ReadOnlySpan<byte> data1B)
    {
        var list = new List<Ami1BSubModuleEntry>();
        if (data1B.Length < 16) return list;

        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data1B.Slice(0, 2));
        ushort hdrSize = BinaryPrimitives.ReadUInt16LittleEndian(data1B.Slice(2, 2));

        if (count == 0 || count > 256) return list;

        // Pattern 1: Classic 12-byte (0x0C) directory starting at hdrSize (4..64)
        if (hdrSize is >= 4 and <= 64 && hdrSize + count * 12 <= data1B.Length)
        {
            for (int i = 0; i < count; i++)
            {
                int pos = hdrSize + i * 12;
                uint offsetIn1B = BinaryPrimitives.ReadUInt32LittleEndian(data1B.Slice(pos + 0, 4));
                uint destAddr = BinaryPrimitives.ReadUInt32LittleEndian(data1B.Slice(pos + 4, 4));
                ushort rawSize = BinaryPrimitives.ReadUInt16LittleEndian(data1B.Slice(pos + 8, 2));
                byte subType = data1B[pos + 10];
                byte flags = data1B[pos + 11];

                if (offsetIn1B >= (uint)data1B.Length || rawSize == 0 || offsetIn1B + (uint)rawSize > (uint)data1B.Length)
                    continue;

                list.Add(new Ami1BSubModuleEntry
                {
                    Index = i,
                    OffsetIn1B = (int)offsetIn1B,
                    DestAddress = destAddr,
                    Size = rawSize,
                    SubModuleType = subType,
                    Flags = flags,
                });
            }
            if (list.Count > 0) return list;
        }

        // Pattern 2: Real AMIBIOS8 Core 8.00 SLAB directory ([u16 count][u16 hdrSize], e.g. count=46, hdrSize=0x422).
        // QC F7: the old "packed descriptors with stride (hdrSize-4)/count" walk mis-read every field on real ROMs
        // (the stride absorbed the name table). The real layout is count × 8-byte records from +4 plus a name table
        // up to hdrSize; records are only accepted when the whole directory is bounds-valid and the name table parses.
        var real = ParseRealCore8Directory(data1B, count, hdrSize);
        if (real.Count > 0) return real;

        return list;
    }

    private static List<Ami1BSubModuleEntry> ParseRealCore8Directory(ReadOnlySpan<byte> data, int count, int hdrSize)
    {
        var list = new List<Ami1BSubModuleEntry>();
        if (hdrSize <= 64 || hdrSize > data.Length) return list;
        if (4 + count * 8 > hdrSize) return list; // records must fit before the name table

        var dest = new uint[count];
        var sizes = new int[count];
        var flags = new byte[count];
        var totalSize = 0L;
        for (int i = 0; i < count; i++)
        {
            int pos = 4 + i * 8;
            dest[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            uint sizeAndFlag = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            uint size = sizeAndFlag & 0x7FFFFFFFu;
            if (size == 0 || size > 0x2000000u) return list; // implausible record -> not this layout
            sizes[i] = (int)size;
            flags[i] = (byte)(sizeAndFlag >> 31);
            totalSize += size;
        }
        if (totalSize == 0) return list;

        // Name table: version banner ("4.12\0" / "4.08\0" …) + padding, then entries
        // [u8 type][u16 recordOffset][ASCIIZ name] where recordOffset = 4 + 8 * recordIndex.
        int tableStart = 4 + count * 8;
        var segmentNames = new string?[count];
        var segmentTypes = new int[count];
        var hasType = new bool[count];
        int cursor = tableStart;
        int maxCursor = hdrSize - 3;
        int parsedEntries = 0;
        while (cursor <= maxCursor)
        {
            ushort recOff = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 1, 2));
            if (recOff < 4 || ((recOff - 4) & 7) != 0) { cursor++; continue; }
            int index = (recOff - 4) / 8;
            if (index >= count) { cursor++; continue; }

            int nameStart = cursor + 3;
            int nameEnd = nameStart;
            while (nameEnd < hdrSize && data[nameEnd] != 0) nameEnd++;
            int nameLen = nameEnd - nameStart;
            if (nameLen < 2 || nameLen > 40 || nameEnd >= hdrSize) { cursor++; continue; }

            bool printable = true;
            for (int p = nameStart; p < nameEnd; p++)
            {
                byte ch = data[p];
                if (ch < 0x20 || ch > 0x7E) { printable = false; break; }
            }
            if (!printable) { cursor++; continue; }

            byte type = data[cursor];
            if (parsedEntries == 0 && index != 0) return list; // first name-table entry must describe record 0
            segmentNames[index] = Encoding.ASCII.GetString(data.Slice(nameStart, nameLen));
            segmentTypes[index] = type;
            hasType[index] = true;
            parsedEntries++;
            cursor = nameEnd + 1;
        }

        if (parsedEntries < 2 || parsedEntries < count / 2) return list; // name table did not decode -> reject layout

        for (int i = 0; i < count; i++)
        {
            list.Add(new Ami1BSubModuleEntry
            {
                Index = i,
                OffsetIn1B = -1, // real SLAB records describe destination segments, not in-buffer slices
                DestAddress = dest[i],
                Size = sizes[i],
                SubModuleType = hasType[i] ? (byte)segmentTypes[i] : (byte)0,
                Flags = flags[i],
                SegmentName = segmentNames[i] ?? "",
            });
        }
        return list;
    }
}
