using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Full result of master firmware detection: unwrapped container, flash layout (IFD/EFS),
/// firmware architecture/vendor family, and human-readable evidence list.
/// </summary>
public sealed class FirmwareDetectionResult
{
    public FirmwareFamily Family { get; init; } = FirmwareFamily.Unknown;
    public int Confidence { get; init; }
    public ContainerInfo Container { get; init; } = new();
    public UnwrapResult Unwrap { get; init; } = new();
    public IntelFlashDescriptor? IntelIfd { get; init; }
    public AmdEfsInfo? AmdEfs { get; init; }
    public List<string> Evidence { get; } = new();
}

/// <summary>
/// Master container + flash-layout + firmware-family detector.
/// Runs: CapsuleUnwrapper -> IntelFlashDescriptor / AmdEfsParser -> UEFI &amp; Legacy family probes.
/// </summary>
public static class FirmwareDetector
{
    private static readonly byte[] AmiSetupGuidBytes = new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21").ToByteArray();
    private static readonly byte[] AmiTseGuidBytes = new Guid("B1DA0ADF-4F77-4070-A88E-BFFE1C60529A").ToByteArray();
    private static readonly byte[] AmiNvramGuidBytes = new Guid("CEF5B9A3-476D-497F-9FDC-E98143E0422C").ToByteArray();
    private static readonly byte[] InsydeSetupGuidBytes = new Guid("FE3542FE-C1D3-4EF8-657C-8048606FF670").ToByteArray();
    private static readonly byte[] FfsV2GuidBytes = new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray();
    private static readonly byte[] FfsV3GuidBytes = new Guid("5473C07A-3DCB-4DCA-BD6F-1E9689E7349A").ToByteArray();
    private static readonly byte[] NvDataFvGuidBytes = new Guid("FFF12B8D-7696-4C8B-A985-2747075B4F50").ToByteArray();

    public static FirmwareDetectionResult Detect(ReadOnlySpan<byte> rawBytes, string? sourceNameHint = null)
    {
        var unwrap = CapsuleUnwrapper.Unwrap(rawBytes, sourceNameHint);
        var container = unwrap.Container;
        ReadOnlySpan<byte> payload = unwrap.Payload;
        var evidence = new List<string>();

        if (container.WrapperKind != WrapperKind.None)
            evidence.Add($"Wrapper: {container.WrapperKind} ({container.Description})");

        IntelFlashDescriptor? ifd = null;
        AmdEfsInfo? efs = null;

        if (IntelFlashDescriptor.TryParse(payload, out ifd) && ifd != null)
        {
            container.Regions.AddRange(ifd.ToFlashRegions());
            evidence.Add($"Intel IFD v{ifd.Version} ({ifd.Regions.Count(r => r.IsUsed)} active regions, HostUnlocked={ifd.IsHostAccessUnlocked})");
        }
        else if (AmdEfsParser.TryParse(payload, out efs) && efs != null)
        {
            container.Regions.AddRange(efs.ToFlashRegions(payload.Length));
            evidence.Add($"AMD EFS/PSP ({efs.Directories.Count} directories)");
        }

        // Narrow signature scan to BIOS region if IFD identified one, while keeping full payload available
        int payloadLen = payload.Length;
        ReadOnlySpan<byte> biosSpan = payload;
        if (ifd != null)
        {
            var biosRegion = container.Regions.FirstOrDefault(r => r.Kind == FlashRegionKind.Bios && r.Length > 0 && r.EndOffset <= payloadLen);
            if (biosRegion != null)
                biosSpan = payload.Slice(biosRegion.Offset, biosRegion.Length);
        }
        // QC D13: an AMD EFS image's "Bios" regions are only the $BL2 slot sub-images (0x62 / 0x68 entries,
        // often a few KB). Narrowing to the first of them hid the real BIOS volume — and every AMI marker in
        // it — so MSI B850 / AM5 boards fell through to UefiGeneric (65%). Scan the whole payload instead.

        // 1. Check UEFI Firmware Volume presence
        int fvhCount = CountValidFirmwareVolumes(biosSpan);
        if (fvhCount == 0 && biosSpan.Length != payload.Length)
            fvhCount = CountValidFirmwareVolumes(payload);

        bool hasAmdBiosReset = efs != null && efs.AllBiosEntries.Any(e => e.Type == 0x62);
        bool isUefi = fvhCount > 0 || hasAmdBiosReset ||
                      container.WrapperKind is WrapperKind.AmiAptioCapsule or WrapperKind.AsusCap or
                                               WrapperKind.UefiCapsule or WrapperKind.UefiFmpCapsule or
                                               WrapperKind.DellPfs or WrapperKind.InsydeIFlash or
                                               WrapperKind.LenovoFl1;

        FirmwareFamily family;
        int confidence;

        if (isUefi)
        {
            if (fvhCount > 0) evidence.Add($"UEFI _FVH volumes: {fvhCount}");
            (family, confidence) = ClassifyUefiVendor(payload, biosSpan, container, evidence);
        }
        else
        {
            (family, confidence) = ClassifyLegacyVendor(payload, container, evidence);

            // Annotate Legacy BootBlock region (top 64KB for >= 128KB legacy ROMs) if not yet populated
            if (family != FirmwareFamily.Unknown && !container.Regions.Any(r => r.Kind == FlashRegionKind.BootBlock) && payload.Length >= 0x20000)
            {
                int bbLen = 0x10000;
                container.Regions.Add(new FlashRegion
                {
                    Kind = FlashRegionKind.BootBlock,
                    Name = "Legacy BootBlock (64 KB)",
                    Offset = payload.Length - bbLen,
                    Length = bbLen,
                    IsReadOnly = true,
                    IsFixedAddress = true,
                    Notes = "Immutable recovery & x86 reset vector region",
                });
            }
        }

        var res = new FirmwareDetectionResult
        {
            Family = family,
            Confidence = confidence,
            Container = container,
            Unwrap = unwrap,
            IntelIfd = ifd,
            AmdEfs = efs,
        };
        res.Evidence.AddRange(evidence);
        return res;
    }

    private static (FirmwareFamily Family, int Confidence) ClassifyUefiVendor(
        ReadOnlySpan<byte> fullPayload,
        ReadOnlySpan<byte> biosSpan,
        ContainerInfo container,
        List<string> evidence)
    {
        int amiScore = 0;
        int insydeScore = 0;
        int phoenixScore = 0;

        // AMI Aptio signals
        if (container.WrapperKind is WrapperKind.AmiAptioCapsule or WrapperKind.AsusCap) { amiScore += 45; evidence.Add("AMI/ASUS capsule header"); }
        if (biosSpan.IndexOf(AmiSetupGuidBytes) >= 0) { amiScore += 40; evidence.Add("AMI Setup GUID (899407D7)"); }
        if (biosSpan.IndexOf(AmiTseGuidBytes) >= 0) { amiScore += 30; evidence.Add("AMITSE GUID (B1DA0ADF)"); }
        if (biosSpan.IndexOf(AmiNvramGuidBytes) >= 0) { amiScore += 20; evidence.Add("AMI NVRAM GUID (CEF5B9A3)"); }
        if (biosSpan.IndexOf("NVAR"u8) >= 0) { amiScore += 10; evidence.Add("NVAR signature"); }
        if (biosSpan.IndexOf("AMITSE"u8) >= 0 || biosSpan.IndexOf("Aptio"u8) >= 0) { amiScore += 15; evidence.Add("AMI Aptio text marker"); }

        // InsydeH2O signals
        if (container.WrapperKind == WrapperKind.InsydeIFlash) { insydeScore += 50; evidence.Add("Insyde $_IFLASH container"); }
        if (fullPayload.IndexOf("$BVDT$"u8) >= 0 || fullPayload.IndexOf("$bvdt$"u8) >= 0) { insydeScore += 45; evidence.Add("Insyde $BVDT$ version table"); }
        if (biosSpan.IndexOf(InsydeSetupGuidBytes) >= 0) { insydeScore += 40; evidence.Add("Insyde SetupUtility GUID (FE3542FE)"); }
        if (biosSpan.IndexOf("InsydeH2O"u8) >= 0 || biosSpan.IndexOf("Insyde"u8) >= 0) { insydeScore += 20; evidence.Add("InsydeH2O text marker"); }

        // Phoenix SCT signals
        if (container.WrapperKind is WrapperKind.LenovoFl1 or WrapperKind.LenovoFl2) { phoenixScore += 40; evidence.Add("Lenovo .FL1/.FL2 capsule"); }
        if (biosSpan.IndexOf("SecureCore"u8) >= 0) { phoenixScore += 45; evidence.Add("Phoenix SecureCore marker"); }
        if (biosSpan.IndexOf("BcpDefaults"u8) >= 0 || biosSpan.IndexOf("BIOS_CONFIG"u8) >= 0) { phoenixScore += 25; evidence.Add("Phoenix SCT BCP table"); }
        if (biosSpan.IndexOf("Phoenix Technologies"u8) >= 0) { phoenixScore += 25; evidence.Add("Phoenix Technologies marker"); }

        int best = Math.Max(amiScore, Math.Max(insydeScore, phoenixScore));
        if (best >= 25)
        {
            if (insydeScore >= amiScore && insydeScore >= phoenixScore)
                return (FirmwareFamily.UefiInsydeH2O, Math.Min(100, 50 + insydeScore / 2));
            if (phoenixScore >= amiScore && phoenixScore > insydeScore)
                return (FirmwareFamily.UefiPhoenixSct, Math.Min(100, 50 + phoenixScore / 2));
            return (FirmwareFamily.UefiAmiAptio, Math.Min(100, 50 + amiScore / 2));
        }

        return (FirmwareFamily.UefiGeneric, 65);
    }

    private static (FirmwareFamily Family, int Confidence) ClassifyLegacyVendor(
        ReadOnlySpan<byte> rom,
        ContainerInfo container,
        List<string> evidence)
    {
        // 1. Legacy AMIBIOS8 / AMIBIOS6
        int amiIdx = rom.IndexOf("AMIBIOSC"u8);
        if (amiIdx >= 0)
        {
            bool isAmi8 = (amiIdx + 12 <= rom.Length && rom.Slice(amiIdx + 8, 2).SequenceEqual("08"u8)) ||
                          rom.IndexOf("AMIBIOSC0800"u8) >= 0 ||
                          rom.IndexOf("AMIEBBLK"u8) >= 0;
            bool isAmi6 = amiIdx + 12 <= rom.Length &&
                          (rom.Slice(amiIdx + 8, 2).SequenceEqual("06"u8) || rom.Slice(amiIdx + 8, 2).SequenceEqual("07"u8));

            evidence.Add(isAmi8 ? "AMIBIOSC0800 Core 8 signature" : "AMIBIOSC Legacy Core signature");
            if (rom.IndexOf("AMIBOOT.ROM"u8) >= 0) evidence.Add("AMIBOOT.ROM BootBlock recovery string");

            if (isAmi6 && !isAmi8)
                return (FirmwareFamily.LegacyAmiBios6, 92);
            return (FirmwareFamily.LegacyAmiBios8, isAmi8 ? 96 : 85);
        }

        if (rom.IndexOf("AMIBOOT.ROM"u8) >= 0)
        {
            evidence.Add("AMIBOOT.ROM recovery string");
            return (FirmwareFamily.LegacyAmiBios8, 80);
        }

        // 2. Award / Phoenix-Award (LHA -lh5- / -lh0- chain)
        bool hasLha = rom.IndexOf("-lh5-"u8) >= 0 || rom.IndexOf("-lh0-"u8) >= 0;
        bool hasPhoenixAward = rom.IndexOf("Phoenix - Award"u8) >= 0 ||
                               rom.IndexOf("6.00PG"u8) >= 0 ||
                               rom.IndexOf("v6.00P"u8) >= 0;
        bool hasAward = rom.IndexOf("Award Modular BIOS"u8) >= 0 ||
                        rom.IndexOf("Award BootBlock"u8) >= 0 ||
                        rom.IndexOf("original.tmp"u8) >= 0 ||
                        rom.IndexOf("AWARDEPA"u8) >= 0;

        if (hasPhoenixAward && (hasLha || hasAward))
        {
            evidence.Add("Phoenix-Award 6.00PG markers" + (hasLha ? " + LHA chain" : ""));
            return (FirmwareFamily.LegacyPhoenixAward, 95);
        }
        if (hasAward || (hasLha && rom.IndexOf("awardext.rom"u8) >= 0))
        {
            evidence.Add("Award Legacy BIOS markers" + (hasLha ? " + LHA chain" : ""));
            return (FirmwareFamily.LegacyAward, 92);
        }

        // 3. PhoenixBIOS 4.0 / FirstBIOS
        bool hasBcpSys = rom.IndexOf("BCPSYS"u8) >= 0;
        bool hasPhoenixTag = rom.IndexOf("$PHOENIX"u8) >= 0 ||
                             rom.IndexOf("PhoenixBIOS 4.0"u8) >= 0 ||
                             rom.IndexOf("FirstBIOS"u8) >= 0 ||
                             container.WrapperKind == WrapperKind.PhoenixWph;

        if (hasBcpSys || hasPhoenixTag)
        {
            if (hasBcpSys) evidence.Add("Phoenix BCPSYS configuration chain");
            if (hasPhoenixTag) evidence.Add("Phoenix 4.0 / FirstBIOS signature");
            return (FirmwareFamily.LegacyPhoenix, hasBcpSys && hasPhoenixTag ? 96 : 85);
        }

        // Fallback LHA heuristic if no explicit brand string
        if (hasLha)
        {
            evidence.Add("LHA -lh5-/-lh0- archive chain (likely Award)");
            return (FirmwareFamily.LegacyAward, 70);
        }

        return (FirmwareFamily.Unknown, 0);
    }

    private static int CountValidFirmwareVolumes(ReadOnlySpan<byte> data)
    {
        int count = 0;
        int pos = 0;
        while (pos + 0x38 <= data.Length)
        {
            int idx = data.Slice(pos).IndexOf("_FVH"u8);
            if (idx < 0) break;
            int sigOff = pos + idx;
            int hdrStart = sigOff - 0x28;
            if (hdrStart >= 0 && hdrStart + 0x38 <= data.Length)
            {
                ushort hdrLen = BinaryCursor.ReadU16LE(data, hdrStart + 0x30);
                ulong fvLen = BinaryCursor.ReadU64LE(data, hdrStart + 0x20);
                var fsGuid = data.Slice(hdrStart + 0x10, 16);
                bool knownGuid = fsGuid.SequenceEqual(FfsV2GuidBytes) ||
                                 fsGuid.SequenceEqual(FfsV3GuidBytes) ||
                                 fsGuid.SequenceEqual(NvDataFvGuidBytes);

                if (hdrLen >= 0x38 && hdrStart + hdrLen <= data.Length && fvLen >= hdrLen &&
                    (knownGuid || Checksums.VerifySum16LE(data.Slice(hdrStart, hdrLen))))
                {
                    count++;
                }
            }
            pos = sigOff + 4;
        }
        return count;
    }
}
