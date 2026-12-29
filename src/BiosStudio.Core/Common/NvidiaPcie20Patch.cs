using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>Legacy NVIDIA VBIOS generation family used by the PCI-E 2.0 link-speed mod.</summary>
public enum NvidiaPcieGeneration
{
    Unknown = 0,
    /// <summary>Tesla 1.0 — GeForce 8/9 series (G80/G84/G86/G92/G94/G96/G98).</summary>
    Tesla10 = 1,
    /// <summary>Tesla 2.0 — GT200 / GT21x series.</summary>
    Tesla20 = 2,
    /// <summary>Fermi — GF100/GF104/GF106/GF108/GF110/GF114/GF116/GF119.</summary>
    Fermi = 3,
}

/// <summary>Result of applying the PCI-E 2.0 VBIOS link-speed mod.</summary>
public sealed class NvidiaPcie20PatchResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public NvidiaPcieGeneration Generation { get; init; }
    public bool GenerationAutoDetected { get; init; }
    public byte[] OutputBytes { get; init; } = Array.Empty<byte>();
    public List<string> Changes { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// "PCI-E 2.0 mod" for legacy NVIDIA VBIOSes (Tesla 1.0 / Tesla 2.0 / Fermi): forces the card to
/// advertise/negotiate PCI-Express Gen2 (5.0 GT/s) instead of dropping to Gen1 (2.5 GT/s) on modern
/// boards (notably Intel Z590 and newer, where these old VBIOSes otherwise train at PCIe 1.1).
///
/// Documented hex edits (offsets are from the start of the VBIOS dump):
///   Tesla 1.0 : 0x8C            := 0xFD
///   Tesla 2.0 : 0x107           := 0xFD
///   Fermi     : 0x68 += 2, 0x6B -= 2   (hex byte arithmetic, e.g. 7E+2=80, 78+2=7A)
///
/// Generation is auto-detected from VBIOS board-name strings and PCI device-ID windows; when the
/// generation cannot be established with confidence the patch refuses unless the caller forces one.
/// </summary>
public static class NvidiaPcie20Patch
{
    public const int Tesla10Offset = 0x8C;
    public const int Tesla20Offset = 0x107;
    public const int FermiAddOffset = 0x68;
    public const int FermiSubOffset = 0x6B;
    public const byte TeslaMarker = 0xFD;
    public const byte FermiStep = 2;

    // Device-ID windows (10DE:xxxx) by generation, used only as a secondary signal.
    private static bool IsTesla10Id(ushort id) =>
        (id >= 0x0190 && id <= 0x019F) ||   // G80
        (id >= 0x0400 && id <= 0x04FF) ||   // G84 / G86 / G84M
        (id >= 0x0600 && id <= 0x06BF) ||   // G92 / G94 / G96
        (id >= 0x06E0 && id <= 0x06EF);     // G98

    private static bool IsTesla20Id(ushort id) =>
        (id >= 0x05E0 && id <= 0x05FF) ||   // GT200
        (id >= 0x0A20 && id <= 0x0AFF) ||   // GT21x / G210..G310
        (id >= 0x0CA0 && id <= 0x0CFF);     // GT215 / GT216 / GT218

    private static bool IsFermiId(ushort id) =>
        (id >= 0x06C0 && id <= 0x06DF) ||   // GF100 / GF104 / GF106
        (id >= 0x0DC0 && id <= 0x0DFF) ||   // GF108 / GF119
        (id >= 0x0E00 && id <= 0x0EFF) ||
        (id >= 0x1040 && id <= 0x107F) ||   // GF119 mobile / GT 5xxM
        (id >= 0x1080 && id <= 0x10BF);      // GF110 / GF114 / GF116

    /// <summary>
    /// Best-effort generation detection from VBIOS board-name strings (primary) and the PCI
    /// device-ID window (secondary). Returns Unknown when the evidence is missing/contradictory.
    /// </summary>
    public static NvidiaPcieGeneration DetectGeneration(ReadOnlySpan<byte> rom, GpuVbiosInfo? info = null)
    {
        // Primary: board-name strings embedded in the VBIOS (BIT / board names).
        string text = ExtractAscii(rom, 0, Math.Min(rom.Length, 0x20000));
        bool fermi = text.Contains("Fermi", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF100", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF104", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF106", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF108", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF110", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF114", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF116", StringComparison.OrdinalIgnoreCase)
                  || text.Contains("GF119", StringComparison.OrdinalIgnoreCase);
        bool tesla20 = text.Contains("GT200", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("G200", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("GT215", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("GT216", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("GT218", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("GT21", StringComparison.OrdinalIgnoreCase);
        bool tesla10 = text.Contains("G80", StringComparison.Ordinal)
                    || text.Contains("G84", StringComparison.Ordinal)
                    || text.Contains("G86", StringComparison.Ordinal)
                    || text.Contains("G92", StringComparison.Ordinal)
                    || text.Contains("G94", StringComparison.Ordinal)
                    || text.Contains("G96", StringComparison.Ordinal)
                    || text.Contains("G98", StringComparison.Ordinal);

        int hits = (fermi ? 1 : 0) + (tesla20 ? 1 : 0) + (tesla10 ? 1 : 0);
        if (hits == 1)
            return fermi ? NvidiaPcieGeneration.Fermi : tesla20 ? NvidiaPcieGeneration.Tesla20 : NvidiaPcieGeneration.Tesla10;

        // Secondary: PCI device ID (from the parsed PCIR entry when available).
        if (info != null && info.VendorId == GpuVbiosParser.NvidiaVendorId)
        {
            ushort id = info.DeviceId;
            bool f = IsFermiId(id), t2 = IsTesla20Id(id), t1 = IsTesla10Id(id);
            int idHits = (f ? 1 : 0) + (t2 ? 1 : 0) + (t1 ? 1 : 0);
            if (idHits == 1)
                return f ? NvidiaPcieGeneration.Fermi : t2 ? NvidiaPcieGeneration.Tesla20 : NvidiaPcieGeneration.Tesla10;
        }

        return NvidiaPcieGeneration.Unknown;
    }

    /// <summary>Applies the PCI-E 2.0 mod to a VBIOS dump and repairs the image checksum.</summary>
    public static NvidiaPcie20PatchResult Apply(byte[] romBytes, NvidiaPcieGeneration forceGeneration = NvidiaPcieGeneration.Unknown)
    {
        if (romBytes == null || romBytes.Length < 512)
            return new NvidiaPcie20PatchResult { Success = false, Error = "VBIOS image too small (need >= 512 bytes)." };

        if (BinaryCursor.ReadU16LE(romBytes, 0) != OptionRomParser.RomSignature)
            return new NvidiaPcie20PatchResult { Success = false, Error = "Not a PCI option ROM (missing 0x55AA signature)." };

        GpuVbiosParser.TryParse(romBytes, out var info);
        if (info != null && info.VendorId != 0 && info.VendorId != GpuVbiosParser.NvidiaVendorId)
            return new NvidiaPcie20PatchResult { Success = false, Error = $"VBIOS vendor is 0x{info.VendorId:X4}, not NVIDIA (10DE)." };

        bool auto = forceGeneration == NvidiaPcieGeneration.Unknown;
        var gen = auto ? DetectGeneration(romBytes, info) : forceGeneration;
        if (gen == NvidiaPcieGeneration.Unknown)
            return new NvidiaPcie20PatchResult
            {
                Success = false,
                Error = "Could not determine the GPU generation (Tesla 1.0 / Tesla 2.0 / Fermi) from the VBIOS names or device ID. Pass --gen tesla1|tesla2|fermi explicitly.",
            };

        // Required offset must exist in the image.
        int maxOffset = gen switch
        {
            NvidiaPcieGeneration.Tesla10 => Tesla10Offset,
            NvidiaPcieGeneration.Tesla20 => Tesla20Offset,
            NvidiaPcieGeneration.Fermi => Math.Max(FermiAddOffset, FermiSubOffset),
            _ => 0,
        };
        if (romBytes.Length <= maxOffset)
            return new NvidiaPcie20PatchResult { Success = false, Error = $"VBIOS image ({romBytes.Length} B) is too small for the {gen} patch offset 0x{maxOffset:X}." };

        byte[] output = (byte[])romBytes.Clone();
        var changes = new List<string>();
        var warnings = new List<string>();

        switch (gen)
        {
            case NvidiaPcieGeneration.Tesla10:
                changes.Add($"0x{Tesla10Offset:X}: 0x{romBytes[Tesla10Offset]:X2} -> 0x{TeslaMarker:X2}");
                output[Tesla10Offset] = TeslaMarker;
                break;
            case NvidiaPcieGeneration.Tesla20:
                changes.Add($"0x{Tesla20Offset:X}: 0x{romBytes[Tesla20Offset]:X2} -> 0x{TeslaMarker:X2}");
                output[Tesla20Offset] = TeslaMarker;
                break;
            case NvidiaPcieGeneration.Fermi:
            {
                byte addOld = romBytes[FermiAddOffset], subOld = romBytes[FermiSubOffset];
                byte addNew = unchecked((byte)(addOld + FermiStep));
                byte subNew = unchecked((byte)(subOld - FermiStep));
                if (subOld < FermiStep)
                    warnings.Add($"0x{FermiSubOffset:X} is 0x{subOld:X2}; subtracting 2 wraps to 0x{subNew:X2} — verify the dump is a complete Fermi VBIOS.");
                changes.Add($"0x{FermiAddOffset:X}: 0x{addOld:X2} + 2 -> 0x{addNew:X2}");
                changes.Add($"0x{FermiSubOffset:X}: 0x{subOld:X2} - 2 -> 0x{subNew:X2}");
                output[FermiAddOffset] = addNew;
                output[FermiSubOffset] = subNew;
                break;
            }
        }

        // Repair the legacy image checksum (NVIDIA: last byte of the image makes the 8-bit sum zero).
        if (info != null && info.Images.Count > 0)
        {
            foreach (var img in info.Images)
            {
                if (img.CodeType != 0x00) continue; // legacy x86 image only
                if (img.ChecksumOffset < 0 || img.ChecksumOffset >= img.TotalSize) continue;
                byte ck = GpuVbiosParser.RepairChecksum(output, img);
                changes.Add($"checksum @0x{img.Offset + img.ChecksumOffset:X}: -> 0x{ck:X2}");
            }
        }
        else
        {
            warnings.Add("No PCI ROM image table could be parsed — VBIOS checksum was NOT repaired; fix it with your flasher/editor before flashing.");
        }

        var result = new NvidiaPcie20PatchResult
        {
            Success = true,
            Generation = gen,
            GenerationAutoDetected = auto,
            OutputBytes = output,
        };
        result.Changes.AddRange(changes);
        result.Warnings.AddRange(warnings);
        return result;
    }

    private static string ExtractAscii(ReadOnlySpan<byte> rom, int start, int end)
    {
        var sb = new StringBuilder(Math.Min(4096, end - start));
        for (int i = start; i < end && i < rom.Length; i++)
        {
            byte b = rom[i];
            sb.Append(b >= 0x20 && b <= 0x7E ? (char)b : '\0');
        }
        return sb.ToString();
    }
}
