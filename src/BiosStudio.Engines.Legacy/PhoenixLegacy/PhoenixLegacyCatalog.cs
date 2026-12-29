using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Legacy.PhoenixLegacy;

/// <summary>
/// Metadata entry describing a PhoenixBIOS 4.0 / FirstBIOS module class character.
/// </summary>
public readonly record struct PhoenixClassDescriptor(
    char ClassChar,
    string Prefix,
    string Description,
    FirmwareNodeKind NodeKind,
    bool IsCoreSizeLocked = false);

/// <summary>
/// Complete PhoenixBIOS 4.0 Release 6.x / FirstBIOS module class catalog (matching phnxdeco / PBE / PhoenixTool).
/// </summary>
public static class PhoenixLegacyCatalog
{
    private static readonly Dictionary<char, PhoenixClassDescriptor> Known = new()
    {
        ['A'] = new('A', "ACPI", "ACPI Tables (DSDT/FACP/RSDT/SLIC)", FirmwareNodeKind.AcpiTable),
        ['B'] = new('B', "BIOSCOD", "Main BIOS Code (POST/Runtime/Whitelist)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['C'] = new('C', "UPDATE", "CPU Microcode Updates", FirmwareNodeKind.MicrocodeBank),
        ['D'] = new('D', "DISPLAY", "Display Manager", FirmwareNodeKind.LegacyModule),
        ['E'] = new('E', "SETUP", "Setup Execution Engine", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['F'] = new('F', "FONT", "VGA / International Font Table", FirmwareNodeKind.LegacyModule),
        ['G'] = new('G', "DECOMPC", "Decompressor Stub (LZINT/LH5/LZSS)", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['H'] = new('H', "HOLE", "Fixed ROM Hole (NVRAM/OEM)", FirmwareNodeKind.RawData),
        ['L'] = new('L', "LOGO", "Boot Splash Logo (RLE/BMP/PCX)", FirmwareNodeKind.LegacyModule),
        ['M'] = new('M', "MISER", "Power Management / Thermal Control", FirmwareNodeKind.LegacyModule),
        ['N'] = new('N', "ROMPILOT", "Network / ROMPilot Agent", FirmwareNodeKind.LegacyModule),
        ['O'] = new('O', "OPROM", "PCI Option ROM (VGA/SATA/PXE)", FirmwareNodeKind.OptionRom),
        ['P'] = new('P', "POST", "POST Module", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['R'] = new('R', "ROMEXEC", "ROM Executive / Early Init", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['S'] = new('S', "STRINGS", "Setup String Dictionary", FirmwareNodeKind.LegacyModule),
        ['T'] = new('T', "TEMPLAT", "Setup Menu Template & Jump Tables", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['U'] = new('U', "USER", "User / OEM Extension Module", FirmwareNodeKind.LegacyModule),
        ['V'] = new('V', "VPD", "Vital Product Data / DMI", FirmwareNodeKind.SmbiosTable),
        ['X'] = new('X', "ROMEXEC", "ROM Executive / Extended PCI", FirmwareNodeKind.LegacyModule, IsCoreSizeLocked: true),
        ['$'] = new('$', "TCPA", "TPM / TCPA / Special System Module", FirmwareNodeKind.SmbiosTable),
    };

    public static PhoenixClassDescriptor Describe(char classChar)
    {
        if (Known.TryGetValue(classChar, out var d)) return d;
        return new(classChar, $"MOD_{classChar}", $"Phoenix Module Class '{classChar}'", FirmwareNodeKind.LegacyModule);
    }

    public static bool IsKnownClassByte(byte b) =>
        Known.ContainsKey((char)b) || (b >= (byte)'A' && b <= (byte)'Z');

    /// <summary>Compression bytes this engine can decode and re-encode faithfully.</summary>
    public static bool IsKnownCompressionByte(byte compByte) =>
        compByte is 0x00 or 0xFF or 0x01 or 0x02 or 0x05;

    public static CodecId CompressionByteToCodec(byte compByte) => compByte switch
    {
        0x00 or 0xFF => CodecId.None,
        0x01 => CodecId.PhoenixLzss,
        0x02 => CodecId.PhoenixLzint,
        0x05 => CodecId.Lh5,
        _ => CodecId.PhoenixLzint,
    };

    public static byte CodecToCompressionByte(CodecId codec, byte originalCompByte) => codec switch
    {
        CodecId.None or CodecId.Lh0 => originalCompByte == 0xFF ? (byte)0xFF : (byte)0x00,
        CodecId.PhoenixLzss => 0x01,
        CodecId.PhoenixLzint => 0x02,
        CodecId.Lh5 => 0x05,
        _ => originalCompByte,
    };
}

/// <summary>
/// Parsed Phoenix BIOS Configuration Parameters (BCP) block: BCPSYS, BCPVPD, BCPNV, BCPSM, BCPMOD, etc.
/// </summary>
public sealed class PhoenixBcpBlock
{
    public string Signature { get; init; } = "";
    public byte Version { get; init; }
    public int Length { get; init; }
    public int RomOffset { get; init; }
    public byte[] RawBytes { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Parsed PhoenixBIOS 4.0 / FirstBIOS module entry with exact 27-byte (0x1B) header layout.
/// </summary>
public sealed class PhoenixModuleEntry
{
    public const int HeaderSize27 = 27; // 0x1B

    public int Index { get; set; }
    public string NodeId { get; set; } = "";
    public int RomOffset { get; set; }
    public int HeaderLength { get; set; } = HeaderSize27;
    public int AllocatedSlotLength { get; set; }
    public uint PrevAddr { get; set; } = 0xFFFFFFFFu;
    public char ClassChar { get; set; }
    public byte Instance { get; set; }
    public byte CompressionByte { get; set; }
    public CodecId Codec { get; set; }
    public ushort DestOffset { get; set; }
    public ushort DestSegment { get; set; }
    public int CompressedSize { get; set; }
    public int ExpandedSize { get; set; }
    public uint NextFragAddr { get; set; } = 0xFFFFFFFFu;
    public uint FragLengthOrFlags { get; set; }
    public bool IsFixedAddress => ClassChar == 'H';
    public string FileName => $"{PhoenixLegacyCatalog.Describe(ClassChar).Prefix}{Instance}.ROM";
    public byte[] RawHeader { get; set; } = Array.Empty<byte>();
    public byte[] CompressedData { get; set; } = Array.Empty<byte>();
    public byte[]? DecompressedData { get; set; }
    public bool IsModified { get; set; }
}
