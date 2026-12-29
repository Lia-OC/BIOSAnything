using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>
/// Parsed image entry inside a discrete GPU VBIOS ROM (AMD Legacy+GOP or NVIDIA IFR/PCIR/NPDS/NPDE/VN).
/// </summary>
public sealed class GpuVbiosImageEntry
{
    public int Index { get; init; }
    public int Offset { get; init; }
    public int TotalSize { get; init; }
    public ushort VendorId { get; init; }
    public ushort DeviceId { get; init; }
    public byte CodeType { get; init; }
    public byte PcirIndicator { get; init; }
    public byte? NpdeIndicator { get; init; }
    public bool HasNpds { get; init; }
    public bool HasNpde { get; init; }
    public bool IsSpecialVnImage { get; init; }
    public int ChecksumOffset { get; init; }
    public bool ChecksumValid { get; init; }
    public string CodeTypeName => CodeType switch
    {
        0x00 => "Legacy x86 VBIOS",
        0x03 => "UEFI GOP",
        0xE0 => "NVIDIA Special",
        _ => $"Type 0x{CodeType:X2}",
    };
}

/// <summary>
/// Parsed discrete GPU VBIOS container (AMD or NVIDIA).
/// </summary>
public sealed class GpuVbiosInfo
{
    public string VendorName { get; init; } = "Unknown";
    public ushort VendorId { get; init; }
    public ushort DeviceId { get; init; }
    public bool HasNvidiaIfrHeader { get; init; }
    public int FirstRomOffset { get; init; }
    public bool HasUefiGop => Images.Any(i => i.CodeType == 0x03);
    public List<GpuVbiosImageEntry> Images { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Discrete GPU VBIOS / UEFI GOP parser and checksum repairer (AMD @ 0x21 vs NVIDIA last-byte + NPDS/NPDE).
/// </summary>
public static class GpuVbiosParser
{
    public const ushort AmdVendorId = 0x1002;
    public const ushort NvidiaVendorId = 0x10DE;
    public const ushort IntelVendorId = 0x8086;

    private static ReadOnlySpan<byte> PcirTag => "PCIR"u8;
    private static ReadOnlySpan<byte> NpdsTag => "NPDS"u8;
    private static ReadOnlySpan<byte> NpdeTag => "NPDE"u8;
    private static ReadOnlySpan<byte> NvgiTag => "NVGI"u8;

    public static bool TryParse(ReadOnlySpan<byte> romBytes, out GpuVbiosInfo? info)
    {
        info = null;
        if (romBytes.Length < 512)
            return false;

        int pos = 0;
        bool hasIfr = false;

        // Detect optional NVIDIA IFR header ("NVGI" at +0x00) preceding first 0x55AA image
        if (romBytes.Slice(0, 4).SequenceEqual(NvgiTag))
        {
            hasIfr = true;
            pos = FindNextRomSig(romBytes, 0x200);
            if (pos < 0) return false;
        }
        else if (BinaryCursor.ReadU16LE(romBytes, 0) != OptionRomParser.RomSignature)
        {
            return false;
        }

        int firstOff = pos;
        var images = new List<GpuVbiosImageEntry>();
        ushort primaryVid = 0;
        ushort primaryDid = 0;
        int imgIdx = 0;

        while (pos + 0x40 <= romBytes.Length && imgIdx < 16)
        {
            ushort sig = BinaryCursor.ReadU16LE(romBytes, pos);
            bool isVn = sig == 0x564E; // "NV" / "VN" special NVIDIA image
            if (sig != OptionRomParser.RomSignature && !isVn)
                break;

            ushort pcirOff = BinaryCursor.ReadU16LE(romBytes, pos + 0x18);
            if (pcirOff < 0x1A || pos + pcirOff + 24 > romBytes.Length)
                break;

            int p = pos + pcirOff;
            if (!romBytes.Slice(p, 4).SequenceEqual(PcirTag))
                break;

            ushort vid = BinaryCursor.ReadU16LE(romBytes, p + 4);
            ushort did = BinaryCursor.ReadU16LE(romBytes, p + 6);
            ushort imgLen512 = BinaryCursor.ReadU16LE(romBytes, p + 16);
            byte codeType = romBytes[p + 20];
            byte pcirInd = romBytes[p + 21];

            int blocks = imgLen512 > 0 ? imgLen512 : romBytes[pos + 2];
            int totalSize = blocks * 512;
            if (totalSize < 512 || pos + totalSize > romBytes.Length)
                break;
            if (p + 24 > pos + totalSize)
                break; // PCIR lies outside its own declared image -> would make scanEnd < p below

            if (primaryVid == 0)
            {
                primaryVid = vid;
                primaryDid = did;
            }

            // Detect NVIDIA NPDS / NPDE extended headers near PCIR
            int scanEnd = Math.Min(pos + totalSize, p + 0x100);
            var extSlice = romBytes.Slice(p, scanEnd - p);
            bool hasNpds = extSlice.IndexOf(NpdsTag) >= 0;
            int npdeRel = extSlice.IndexOf(NpdeTag);
            bool hasNpde = npdeRel >= 0 && npdeRel + 16 <= extSlice.Length;
            byte? npdeInd = hasNpde ? extSlice[npdeRel + 10] : null;

            // Checksum offset: AMD Legacy x86 ROM stores checksum byte at +0x21 (right after "IBM"),
            // whereas NVIDIA / Intel store checksum byte at the final byte of the image!
            int csumOff = (vid == AmdVendorId && codeType == 0x00) ? 0x21 : (totalSize - 1);
            bool csumValid = (vid == AmdVendorId && codeType == 0x03)
                ? true // AMD UEFI GOP compressed image is not 8-bit checksummed
                : Checksums.VerifySum8(romBytes.Slice(pos, totalSize));

            images.Add(new GpuVbiosImageEntry
            {
                Index = imgIdx++,
                Offset = pos,
                TotalSize = totalSize,
                VendorId = vid,
                DeviceId = did,
                CodeType = codeType,
                PcirIndicator = pcirInd,
                NpdeIndicator = npdeInd,
                HasNpds = hasNpds,
                HasNpde = hasNpde,
                IsSpecialVnImage = isVn,
                ChecksumOffset = csumOff,
                ChecksumValid = csumValid,
            });

            bool isLast = hasNpde ? ((npdeInd!.Value & 0x80) != 0) : ((pcirInd & 0x80) != 0);
            pos += totalSize;
            if (isLast) break;
        }

        if (images.Count == 0 || (primaryVid != AmdVendorId && primaryVid != NvidiaVendorId && primaryVid != IntelVendorId))
            return false;

        string vendor = primaryVid switch
        {
            AmdVendorId => "AMD / ATI",
            NvidiaVendorId => "NVIDIA",
            IntelVendorId => "Intel",
            _ => $"0x{primaryVid:X4}",
        };

        var res = new GpuVbiosInfo
        {
            VendorName = vendor,
            VendorId = primaryVid,
            DeviceId = primaryDid,
            HasNvidiaIfrHeader = hasIfr,
            FirstRomOffset = firstOff,
        };
        res.Images.AddRange(images);
        if (primaryVid == NvidiaVendorId)
            res.Warnings.Add("NVIDIA VBIOS signatures are invalidated by edits; flashing modified NVIDIA VBIOS requires a patched nvflash (and Secure Boot off for custom GOP).");

        info = res;
        return true;
    }

    /// <summary>
    /// Repairs the 8-bit checksum of <paramref name="entry"/> in-place inside <paramref name="romBytes"/>
    /// (writing +0x21 for AMD Legacy ROM or last byte for NVIDIA/Intel).
    /// </summary>
    public static byte RepairChecksum(Span<byte> romBytes, GpuVbiosImageEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var slice = romBytes.Slice(entry.Offset, entry.TotalSize);
        return Checksums.FixSum8InPlace(slice, entry.ChecksumOffset);
    }

    private static int FindNextRomSig(ReadOnlySpan<byte> data, int start)
    {
        for (int i = start; i + 512 <= data.Length; i += 512)
        {
            if (BinaryCursor.ReadU16LE(data, i) == OptionRomParser.RomSignature)
                return i;
        }
        return -1;
    }
}
