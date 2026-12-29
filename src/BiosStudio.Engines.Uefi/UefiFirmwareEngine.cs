using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Engines.Uefi;

/// <summary>
/// Universal modern UEFI <see cref="IFirmwareEngine"/> supporting AMI Aptio IV/V, InsydeH2O,
/// Phoenix SecureCore Technology (SCT), and generic EDK2 UEFI firmware images.
/// </summary>
public sealed class UefiFirmwareEngine : IFirmwareEngine
{
    public string EngineName => "Universal UEFI Firmware Engine (Aptio / InsydeH2O / Phoenix SCT / EDK2)";

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public int ProbeConfidence(ReadOnlySpan<byte> imageBytes, ContainerInfo container, out FirmwareFamily detectedFamily)
    {
        detectedFamily = FirmwareFamily.Unknown;
        if (imageBytes.Length < 0x48) return 0;

        int fvSig = FfWalker.FindFvSig(imageBytes, 0);
        if (fvSig < 0x28) return 0;

        // Validate at least one _FVH signature has plausible FvLength & Revision
        bool validFv = false;
        int pos = fvSig;
        while (pos >= 0x28)
        {
            int voff = pos - 0x28;
            if (voff + 0x48 <= imageBytes.Length)
            {
                byte rev = imageBytes[voff + 0x37];
                ulong fvLen = BinaryPrimitives.ReadUInt64LittleEndian(imageBytes.Slice(voff + 0x20, 8));
                if ((rev == 1 || rev == 2) && fvLen >= 0x48 && fvLen < 0xFFFFFFFFUL)
                {
                    validFv = true;
                    break;
                }
            }
            pos = FfWalker.FindFvSig(imageBytes, pos + 4);
        }
        if (!validFv) return 0;

        // Classify vendor family using GUIDs & signatures
        if (ContainsSpan(imageBytes, "$BVDT$"u8) || ContainsSpan(imageBytes, "$bvdt$"u8)
            || ContainsSpan(imageBytes, UefiGuids.InsydeSetupUtilityGuid.ToByteArray())
            || container.WrapperKind == WrapperKind.InsydeIFlash)
        {
            detectedFamily = FirmwareFamily.UefiInsydeH2O;
            return 95;
        }

        if (ContainsSpan(imageBytes, UefiGuids.AmiSetupFfsGuid.ToByteArray())
            || ContainsSpan(imageBytes, UefiGuids.AmiTseFfsGuid.ToByteArray())
            || ContainsSpan(imageBytes, UefiGuids.AmiNvramFfsGuid.ToByteArray())
            || ContainsSpan(imageBytes, "_AMIPFAT"u8)
            || container.WrapperKind is WrapperKind.AmiAptioCapsule or WrapperKind.AsusCap)
        {
            detectedFamily = FirmwareFamily.UefiAmiAptio;
            return 95;
        }

        if (ContainsSpan(imageBytes, "Phoenix SecureCore"u8)
            || ContainsSpan(imageBytes, "BCPVPD"u8)
            || container.WrapperKind == WrapperKind.LenovoFl1)
        {
            detectedFamily = FirmwareFamily.UefiPhoenixSct;
            return 92;
        }

        detectedFamily = FirmwareFamily.UefiGeneric;
        return 85;
    }

    public IFirmwareImage Load(byte[] rawBytes, string sourceName, ContainerInfo container, CodecRegistry codecs)
    {
        ProbeConfidence(rawBytes, container, out var family);
        if (family == FirmwareFamily.Unknown) family = FirmwareFamily.UefiGeneric;

        // Walk outer FV headers once (lazy decode — zero upfront LZMA work unless needed!)
        var walker = new FfWalker(rawBytes, codecs, eagerDecode: false);
        walker.ScanImage();
        if (family == FirmwareFamily.UefiGeneric)
        {
            family = RefineFamilyFromDecoded(rawBytes, walker);
        }

        return new UefiFirmwareImage(rawBytes, sourceName, family, container, codecs, walker);
    }

    private static FirmwareFamily RefineFamilyFromDecoded(byte[] rawBytes, FfWalker walker)
    {
        if (InsydeH2OAdapter.FindBvdt(rawBytes, null) != null)
            return FirmwareFamily.UefiInsydeH2O;

        // First check outer FFS GUIDs without decompressing anything
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
            {
                if (f.Guid.StartsWith(UefiGuids.InsydeSetupGuidPrefix, StringComparison.OrdinalIgnoreCase))
                    return FirmwareFamily.UefiInsydeH2O;
                if (f.Guid.StartsWith(UefiGuids.AmiSetupGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
                    f.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase))
                    return FirmwareFamily.UefiAmiAptio;
            }

        // Only decode compressed sections (largest first) if family is still unknown
        var compSecs = new List<FfSection>();
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                    if (s.Type is 0x01 or 0x02 && s.Codec != null)
                        compSecs.Add(s);

        foreach (var s in compSecs.OrderByDescending(x => x.UncompressedLen > 0 ? x.UncompressedLen : x.Size))
        {
            var (ivol, _) = walker.GetOrWalkInnerFv(s);
            if (ivol == null) continue;
            if (ivol.Files.Any(x => x.Guid.StartsWith(UefiGuids.InsydeSetupGuidPrefix, StringComparison.OrdinalIgnoreCase)))
                return FirmwareFamily.UefiInsydeH2O;
            if (ivol.Files.Any(x => x.Guid.StartsWith(UefiGuids.AmiSetupGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
                                    x.Guid.StartsWith(UefiGuids.AmiTseGuidPrefix, StringComparison.OrdinalIgnoreCase)))
                return FirmwareFamily.UefiAmiAptio;
        }

        if (InsydeH2OAdapter.FindBvdt(rawBytes, walker) != null)
            return FirmwareFamily.UefiInsydeH2O;

        if (PhoenixSctAdapter.Inspect(rawBytes, walker).HasSctMarkers)
            return FirmwareFamily.UefiPhoenixSct;

        return FirmwareFamily.UefiGeneric;
    }

    private static bool ContainsSpan(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        haystack.IndexOf(needle) >= 0;
}
