using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Microcode;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Detected Skylake -> Coffee Lake SMM CPUID spoof site inside a DXE/SMM PE32 module.
/// </summary>
public sealed class SmmCpuidSpoofSite
{
    public int SectionOffset { get; init; } = -1; // Outer compressed section offset (-1 if raw FV)
    public int OffsetInBuffer { get; init; }      // Offset of the 4-byte CPUID entry (`E0 06 04 00` or `E0 06 05 00`)
    public int PatchByteOffset => OffsetInBuffer + 2; // Exact 1-byte `04`/`05` -> `09` byte offset
    public byte OriginalModelByte { get; init; }
    public byte PatchedModelByte { get; init; } = 0x09;
    public string ModuleName { get; init; } = "";
    public string ModuleGuid { get; init; } = "";
    public string Description { get; init; } = "";
}

/// <summary>
/// Intel 6th/7th-gen -> 8th/9th-gen (Coffee Lake) SMM CPUID spoof recipe and ASUS/Gigabyte FFS detector:
///  - Scans decompressed DXE/SMM PE32 modules (prioritizing <c>PiSmmCpuDxeSmm</c>) for Skylake CPUID table entries
///    <c>E0 06 04 00</c> (0x000406E0) / <c>E0 06 05 00</c> (0x000506E0) and plans the exact 1-byte
///    <c>04/05 -&gt; 09</c> (<c>0x000906E0</c>) spoof patch.
///  - Detects already-patched <c>E0 06 09 00</c> Coffee Lake SMM tables.
///  - Detects ASUS/Gigabyte ME Recovery FFS (<c>63F23E9D-5FDA-415E-9C2A-64C4E2A6ECE8</c>) and
///    ASUS Personal Data FFS (<c>FD44820B-F1AB-41C0-AE4E-0C55556EB9BD</c>) for safe board-data preservation.
/// </summary>
public sealed class SmmCpuidSpoofRecipe : IModRecipe
{
    private static readonly byte[] SklU_Cpuid = { 0xE0, 0x06, 0x04, 0x00 }; // 0x000406E0
    private static readonly byte[] SklS_Cpuid = { 0xE0, 0x06, 0x05, 0x00 }; // 0x000506E0
    private static readonly byte[] Cfl_Cpuid = { 0xE0, 0x06, 0x09, 0x00 };  // 0x000906E0

    // Intel Xeon-SP / HEDT / Server CPUIDs that share EDK2 PiSmmCpuDxeSmm tables but MUST NEVER receive SMM CPUID spoofing!
    private static readonly HashSet<uint> XeonHedtCpuIds = new()
    {
        0x000306F2u, 0x000306F4u, // Haswell-EP / EX
        0x000406F1u,              // Broadwell-EP / EX
        0x00050652u, 0x00050654u, 0x00050656u, 0x00050657u, // Skylake-SP / Cascade Lake-SP (C621 Purley)
        0x000606A6u, 0x000806F8u, // Ice Lake-SP / Sapphire Rapids
    };

    // Intel 100/200/300-series LGA1151 Skylake / Kaby Lake / Coffee Lake CPUIDs
    private static readonly HashSet<uint> Lga1151CpuIds = new()
    {
        0x000506E3u, 0x000506E8u,
        0x000906E9u, 0x000906EAu, 0x000906EBu, 0x000906ECu, 0x000906EDu,
    };

    /// <summary>
    /// Strict platform eligibility gate: rejects AMD boards, Intel Xeon/HEDT/Purley (C621/X299/X99) boards,
    /// and non-LGA1151 Intel boards so shared EDK2 PiSmmCpuDxeSmm CPUID tables never false-positive.
    /// </summary>
    public static bool IsPlatformEligible(IFirmwareImage image, out string? rejectionReason)
    {
        rejectionReason = null;
        if (image is not UefiFirmwareImage uefi)
        {
            rejectionReason = $"SMM CPUID spoof only applies to UEFI Intel 100/200-series boards (loaded: {image.Family}).";
            return false;
        }

        // 1. Reject AMD boards (EFS / PSP / AMD microcode) — use the image's memoised engine (QC 2026-12-28 perf:
        // a fresh AmdMicrocodeEngine().ScanBytes did a full 32 MB byte-by-byte scan on every Preview).
        if (AmdEfsParser.TryParse(uefi.RawBytes, out _) || uefi.MicrocodeEngine.Amd.Scan(uefi).Count > 0)
        {
            rejectionReason = "Not an Intel 100/200-series LGA1151 Skylake/Kaby Lake platform (AMD platform detected).";
            return false;
        }

        // 2. Reject Xeon / HEDT / Purley boards (SocketIioConfig GUID present in Setup or ROM)
        if (HasSocketIioConfig(uefi))
        {
            rejectionReason = "Not an Intel 100/200-series LGA1151 platform (Intel Xeon/HEDT SocketIioConfig detected).";
            return false;
        }

        // 3. Inspect Intel microcodes when present: reject Xeon/HEDT microcodes & require LGA1151 Skylake/Kaby/Coffee microcode
        var intelUcodes = uefi.MicrocodeEngine.Intel.Scan(uefi);
        if (intelUcodes.Count > 0)
        {
            var allCpuIds = intelUcodes.SelectMany(m => m.CoveredCpuIds).ToHashSet();
            var xeonHit = allCpuIds.FirstOrDefault(id => XeonHedtCpuIds.Contains(id));
            if (xeonHit != 0)
            {
                rejectionReason = $"Not an Intel 100/200-series LGA1151 platform (Xeon/HEDT microcode CPUID 0x{xeonHit:X} detected).";
                return false;
            }
            if (!allCpuIds.Any(id => Lga1151CpuIds.Contains(id)))
            {
                rejectionReason = "Not an Intel 100/200-series LGA1151 Skylake/Kaby Lake platform (no LGA1151 microcode found).";
                return false;
            }
        }

        return true;
    }

    private static bool HasSocketIioConfig(UefiFirmwareImage uefi)
    {
        if (uefi.RawBytes.AsSpan().IndexOf(UefiGuids.SocketIioConfigGuidBytes) >= 0)
            return true;
        if (uefi.UefiSetup != null && uefi.UefiSetup.Browser.VarStores.Any(v =>
            v.Guid == UefiGuids.SocketIioConfigGuid ||
            v.Name.Equals("SocketIioConfig", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public string Id => "uefi.intel-smm-cpuid-spoof";
    public string Name => "Intel SMM CPUID Spoof (Skylake -> Coffee Lake 0x906E0)";
    public string Description =>
        "Scans PiSmmCpuDxeSmm / SMM DXE PE32 modules for Skylake CPUID entries (0x406E0/0x506E0), plans the 1-byte -> 0x906E0 spoof patch, and detects ASUS/Gigabyte ME Recovery & ASUS Personal Data FFS files.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public static (List<SmmCpuidSpoofSite> Sites, bool AlreadyHasCoffeeLakeSmm, List<string> SpecialFfsNotes) Analyze(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var uefi = image as UefiFirmwareImage;
        var codecs = uefi?.Codecs ?? CodecRegistry.Default;
        FfWalker walker;
        if (uefi != null)
        {
            walker = uefi.Walker;
        }
        else
        {
            walker = new FfWalker(image.RawBytes, codecs, eagerDecode: false);
            walker.ScanImage();
        }

        var sites = new List<SmmCpuidSpoofSite>();
        var specialNotes = new List<string>();
        bool alreadyCfl = false;

        void CheckSpecialFfs(FfFile f, string where)
        {
            if (f.ParsedGuid == UefiGuids.AsusMeRecoveryFfsGuid)
                specialNotes.Add($"Detected ASUS/Gigabyte ME Recovery FFS ({UefiGuids.AsusMeRecoveryFfsGuid}) at {where} ({f.Size:N0} B).");
            else if (f.ParsedGuid == UefiGuids.AsusPersonalDataFfsGuid)
                specialNotes.Add($"Detected ASUS Personal Data FFS ({UefiGuids.AsusPersonalDataFfsGuid}) at {where} ({f.Size:N0} B — preserve MAC/UUID/serial!).");
        }

        void ScanPeFile(byte[] buf, FfFile f, int outerSecOff)
        {
            CheckSpecialFfs(f, outerSecOff >= 0 ? $"sec 0x{outerSecOff:X8}+0x{f.Off:X}" : $"0x{f.Off:X8}");

            bool isSmmModule = f.FileType is 0x0A or 0x0C or 0x0D
                || (!string.IsNullOrEmpty(f.UiName) &&
                    (f.UiName.Contains("PiSmmCpu", StringComparison.OrdinalIgnoreCase) ||
                     f.UiName.Contains("SmmCpu", StringComparison.OrdinalIgnoreCase)));
            if (!isSmmModule) return;

            foreach (var sec in f.Sections)
            {
                if (sec.Type != 0x10) continue; // EFI_SECTION_PE32
                int start = sec.Off + sec.HdrSize;
                int len = (int)sec.Size - sec.HdrSize;
                if (start < 0 || len < 16 || start + len > buf.Length) continue;

                var span = buf.AsSpan(start, len);
                if (span.IndexOf(Cfl_Cpuid) >= 0) alreadyCfl = true;

                ScanPeSpanForSkylakeCpuid(buf, start, len, outerSecOff, f, sites);
            }
        }

        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                ScanPeFile(image.RawBytes, f, outerSecOff: -1);

                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                    var (ivol, _) = walker.GetOrWalkInnerFv(s);
                    if (ivol == null || s.Decoded == null) continue;
                    foreach (var innerFile in ivol.Files)
                        ScanPeFile(s.Decoded, innerFile, outerSecOff: s.Off);
                }
            }
        }

        return (sites, alreadyCfl, specialNotes);
    }

    private static void ScanPeSpanForSkylakeCpuid(
        byte[] buf,
        int start,
        int len,
        int outerSecOff,
        FfFile f,
        List<SmmCpuidSpoofSite> sites)
    {
        int end = start + len;
        string modName = string.IsNullOrEmpty(f.UiName) ? f.Guid : f.UiName;

        for (int i = start; i + 4 <= end; i++)
        {
            bool isSklU = buf[i] == SklU_Cpuid[0] && buf[i + 1] == SklU_Cpuid[1] && buf[i + 2] == SklU_Cpuid[2] && buf[i + 3] == SklU_Cpuid[3];
            bool isSklS = !isSklU && buf[i] == SklS_Cpuid[0] && buf[i + 1] == SklS_Cpuid[1] && buf[i + 2] == SklS_Cpuid[2] && buf[i + 3] == SklS_Cpuid[3];
            if (!isSklU && !isSklS) continue;

            // Verify x86 immediate/table context (avoid random data hits):
            // Preceded by cmp eax, imm32 (0x3D) / mov/sub/cmp (0x81) / OR within 64B of CPUID instruction (0F A2) / adjacent Intel Fam 6 CPUID entry
            bool contextOk = (i > start && (buf[i - 1] == 0x3D || buf[i - 1] == 0xB8 || buf[i - 1] == 0xB9 || buf[i - 1] == 0xBA))
                          || (i >= start + 2 && buf[i - 2] == 0x81)
                          || HasNearbyCpuidContext(buf, start, end, i);
            if (!contextOk) continue;

            byte origModel = buf[i + 2];
            sites.Add(new SmmCpuidSpoofSite
            {
                SectionOffset = outerSecOff,
                OffsetInBuffer = i,
                OriginalModelByte = origModel,
                PatchedModelByte = 0x09,
                ModuleName = modName,
                ModuleGuid = f.Guid,
                Description = $"SMM CPUID spoof in {modName} @0x{i:X}: CPUID 0x000{origModel:X}06E0 -> 0x000906E0 (1 byte @+2: 0x{origModel:X2}->0x09)",
            });
        }
    }

    private static bool HasNearbyCpuidContext(byte[] buf, int start, int end, int pos)
    {
        int lo = Math.Max(start, pos - 64);
        int hi = Math.Min(end, pos + 64);
        for (int k = lo; k + 2 <= hi; k++)
        {
            if (buf[k] == 0x0F && buf[k + 1] == 0xA2) return true; // CPUID instruction
            if (k != pos && k + 4 <= hi && buf[k + 1] == 0x06 && buf[k + 3] == 0x00 && buf[k + 2] is >= 0x03 and <= 0x0A)
                return true; // Adjacent Intel Family 6 CPUID signature table entry
        }
        return false;
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };
        if (!IsPlatformEligible(image, out string? rejectReason))
            return new ModRecipePreview { IsApplicable = false, Summary = rejectReason ?? "Incompatible platform." };

        var (sites, alreadyCfl, specialNotes) = Analyze(image);
        var preview = new ModRecipePreview
        {
            IsApplicable = sites.Count > 0,
            RiskLevel = SecuritySeverity.Warning,
            Summary = sites.Count > 0
                ? $"Found {sites.Count} Skylake SMM CPUID spoof site(s) ready for 0x04/0x05 -> 0x09 (Coffee Lake 0x906E0)."
                : alreadyCfl
                    ? "Coffee Lake CPUID (0x000906E0) is ALREADY present in SMM CPU module (no Skylake spoof needed)."
                    : "No Skylake SMM CPUID check sites detected in PiSmmCpuDxeSmm / SMM modules.",
        };

        foreach (var s in sites)
            preview.PlannedSteps.Add(s.Description);
        foreach (var note in specialNotes)
            preview.Warnings.Add(note);

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };
        if (!IsPlatformEligible(image, out string? rejectReason))
            return new ModRecipeResult { Success = false, Error = rejectReason ?? "Incompatible platform." };

        var (sites, alreadyCfl, specialNotes) = Analyze(image);
        if (sites.Count == 0)
        {
            return new ModRecipeResult
            {
                Success = false,
                Error = alreadyCfl
                    ? "Coffee Lake CPUID (0x000906E0) is already patched in SMM module."
                    : "No Skylake SMM CPUID spoof sites found.",
            };
        }

        var plan = new FirmwarePatchPlan();
        int seq = 0;
        foreach (var s in sites)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = s.SectionOffset,
                Offset = s.PatchByteOffset,
                PreviousBytes = new[] { s.OriginalModelByte },
                NewBytes = new[] { s.PatchedModelByte },
                Description = s.Description,
                Sequence = ++seq,
            });
        }

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Planned {sites.Count} SMM 1-byte CPUID spoof(s) (-> 0x000906E0)." +
                      (specialNotes.Count > 0 ? $" Notes: {string.Join(" ", specialNotes)}" : ""),
            Plan = plan,
        };
    }
}
