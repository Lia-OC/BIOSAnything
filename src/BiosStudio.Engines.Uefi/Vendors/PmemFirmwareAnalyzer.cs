using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// Intel Optane DC Persistent Memory (PMEM / DCPMM / Apache Pass 100-series / Barlow Pass 200-series)
/// firmware readiness tier for C621 (Purley), C621A (Whitley), and HEDT/workstation boards.
/// </summary>
public enum PmemReadinessTier
{
    /// <summary>
    /// Native PMEM support present (Cascade Lake-SP 0x50657 or Ice Lake-SP 0x606A6 microcode +
    /// CrystalRidge/NVDIMM firmware stack and/or Purley/Whitley PMEM Setup knobs). Ready to unlock/configure.
    /// </summary>
    Tier1NativeHidden,

    /// <summary>
    /// Purley/Whitley (C621/C621A) platform with partial PMEM stack (e.g. Cascade Lake-SP microcode or
    /// SocketMemoryConfig present, but CrystalRidge/FnvSetup modules or PMEM knobs are stripped — cross-flash
    /// or donor-module candidate).
    /// </summary>
    Tier2PartialOrCrossflash,

    /// <summary>
    /// Incompatible or silicon-blocked (Skylake-SP 0x50654-only, Xeon W-3175X, X299 HEDT, consumer desktop, or AMD).
    /// </summary>
    Tier3IncompatibleOrSiliconBlocked,
}

/// <summary>
/// Diagnostic report returned by <see cref="PmemFirmwareAnalyzer.Analyze"/>.
/// </summary>
public sealed class PmemReadinessReport
{
    public PmemReadinessTier Tier { get; init; } = PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked;
    public string Verdict { get; init; } = "";
    public string PlatformSummary { get; init; } = "";
    public bool IsPurleyOrWhitleyPlatform { get; init; }
    public bool IsSiliconBlocked { get; init; }
    public bool HasCascadeLakeSpMicrocode { get; init; }
    public bool HasIceLakeSpMicrocode { get; init; }
    public bool HasSkylakeSpOnlyMicrocode { get; init; }
    public bool HasSocketMemoryConfig { get; init; }
    public bool HasSocketCommonRcConfig { get; init; }
    public int HiddenPmemKnobCount { get; init; }
    public List<string> DetectedMicrocodes { get; } = new();
    public List<string> DetectedPmemModules { get; } = new();
    public List<string> DetectedAcpiTables { get; } = new();
    public List<string> DetectedPmemSetupKnobs { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Recommendations { get; } = new();
}

/// <summary>
/// Analyzes a UEFI firmware image for Intel Optane DC Persistent Memory (PMEM / DCPMM / DDR-T)
/// readiness across C621 (Purley / Apache Pass 100-series), C621A (Whitley / Barlow Pass 200-series),
/// and HEDT/X299 platforms, reporting a Tier 1/2/3 verdict plus actionable prerequisites.
/// </summary>
public static class PmemFirmwareAnalyzer
{
    private const uint CpuidSkylakeSp = 0x00050654;     // Skylake-SP (PMEM silicon-blocked)
    private const uint CpuidCascadeLakeSp = 0x00050657; // Cascade Lake-SP (Apache Pass 100-series)
    private const uint CpuidCascadeLakeB0 = 0x00050656; // Cascade Lake-SP B0 stepping
    private const uint CpuidIceLakeSp = 0x000606A6;     // Ice Lake-SP (Barlow Pass 200-series)
    private const uint CpuidIceLakeD0 = 0x000606A5;     // Ice Lake-SP D0 stepping

    private static readonly Regex PmemModuleNamePattern = new(
        @"(CrystalRidge|FnvSetup|FnvDxe|FnvSmm|Dcpmm|Ngn|Nvdimm|JedecNvdimm|Aep|Nfit|Pcat|Pmtt)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PmemKnobPattern = new(
        @"(Volatile\s*Memory\s*Mode|Persistent\s*Memory|App\s*Direct|\b1LM\b|\b2LM\b|\bADR\b|Asynchronous\s*DRAM\s*Refresh|Freeze\s*Lock|Security\s*Freeze|DDR-?T|DCPMM|NVDIMM|AEP|MMIO\s*High\s*(Base|Granularity|Size)|MMIOH|Extended\s*ADR|eADR|Factory\s*Reset\s*Clear|Snoopy\s*Mode\s*for\s*2LM)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] PmemAcpiSignatures = ["NFIT", "PCAT", "PMTT", "HMAT"];

    public static PmemReadinessReport Analyze(UefiFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var microcodes = new List<string>();
        var pmemModules = new List<string>();
        var acpiTables = new List<string>();
        var pmemKnobs = new List<string>();
        var warnings = new List<string>();
        var recommendations = new List<string>();

        // 1. Reject AMD immediately
        if (AmdEfsParser.TryParse(image.RawBytes, out _))
        {
            warnings.Add("AMD platform detected — Intel Optane DC Persistent Memory (DDR-T / Apache Pass / Barlow Pass) is Intel Xeon Scalable (C621/C621A) only.");
            return BuildReport(PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked,
                "Tier 3 — Incompatible (AMD platform)",
                "AMD platform (non-Intel)",
                isPurleyOrWhitley: false, isSiliconBlocked: true,
                hasClx: false, hasIcx: false, hasSklOnly: false,
                hasSockMem: false, hasSockCommon: false, hiddenCount: 0,
                microcodes, pmemModules, acpiTables, pmemKnobs, warnings, recommendations);
        }

        // 2. Microcode stepping analysis
        bool hasClx = false, hasIcx = false, hasSkl = false;
        var intelUcodes = image.MicrocodeEngine.Intel.Scan(image);
        foreach (var mc in intelUcodes)
        {
            var sigs = mc.CoveredCpuIds.Length > 0 ? mc.CoveredCpuIds : new[] { mc.PrimaryCpuId };
            foreach (uint sig in sigs)
            {
                string tag = $"0x{sig:X5} (rev 0x{mc.Revision:X})";
                if (!microcodes.Contains(tag)) microcodes.Add(tag);

                if (sig is CpuidCascadeLakeSp or CpuidCascadeLakeB0) hasClx = true;
                else if (sig is CpuidIceLakeSp or CpuidIceLakeD0) hasIcx = true;
                else if (sig == CpuidSkylakeSp) hasSkl = true;
            }
        }
        bool hasSklOnly = hasSkl && !hasClx && !hasIcx;

        // 3. Scan FFS modules & ACPI NFIT/PCAT/PMTT/HMAT tables across outer & inner FVs
        var seenMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAcpi = new HashSet<string>(StringComparer.Ordinal);
        bool hasPurleyFfs = false;

        void InspectVolume(FfVolume vol)
        {
            foreach (var f in vol.Files)
            {
                if (f.ParsedGuid == UefiGuids.SocketSetupGuid || f.ParsedGuid == UefiGuids.IntelSetupGuid)
                    hasPurleyFfs = true;

                if (!string.IsNullOrEmpty(f.UiName) && PmemModuleNamePattern.IsMatch(f.UiName) && seenMods.Add(f.UiName))
                    pmemModules.Add($"{f.UiName} ({f.Guid[..8]})");

                foreach (var s in f.Sections)
                {
                    if (!string.IsNullOrEmpty(s.UiName) && PmemModuleNamePattern.IsMatch(s.UiName) && seenMods.Add(s.UiName))
                        pmemModules.Add($"{s.UiName} ({f.Guid[..8]})");

                    if (s.Type is 0x01 or 0x02 && s.Codec != null)
                    {
                        var (ivol, _) = image.Walker.GetOrWalkInnerFv(s);
                        if (ivol != null) InspectVolume(ivol);
                    }
                    else if (s.Type is 0x19 or 0x18) // RAW / FREEFORM_SUBTYPE_GUID (common for ACPI tables)
                    {
                        byte[]? payload = s.Decoded;
                        if (payload == null && s.Off >= 0 && s.Off + s.Size <= image.RawBytes.Length && s.Size >= 40)
                        {
                            int start = s.Off + s.HdrSize;
                            int len = (int)s.Size - s.HdrSize;
                            if (start >= 0 && len >= 36 && start + len <= image.RawBytes.Length)
                                ScanAcpiSignatures(image.RawBytes.AsSpan(start, len), seenAcpi, acpiTables);
                        }
                        else if (payload != null && payload.Length >= 36)
                        {
                            ScanAcpiSignatures(payload, seenAcpi, acpiTables);
                        }
                    }
                }
            }
        }

        foreach (var vol in image.Walker.Vols)
            InspectVolume(vol);

        // Also scan raw ROM for uncompressed ACPI NFIT/PCAT/PMTT/HMAT headers
        ScanAcpiSignatures(image.RawBytes, seenAcpi, acpiTables);

        // 4. Inspect HII/IFR Setup VarStores & PMEM knobs
        bool hasSockMem = false, hasSockCommon = false, hasSockIio = false, hasFnvSetup = false;
        int hiddenCount = 0;
        var setup = image.UefiSetup;
        if (setup != null)
        {
            foreach (var vs in setup.Browser.VarStores)
            {
                if (vs.Guid == UefiGuids.SocketMemoryConfigGuid || vs.Name.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase))
                    hasSockMem = true;
                if (vs.Guid == UefiGuids.SocketCommonRcConfigGuid || vs.Name.Equals("SocketCommonRcConfig", StringComparison.OrdinalIgnoreCase))
                    hasSockCommon = true;
                if (vs.Guid == UefiGuids.SocketIioConfigGuid || vs.Name.Equals("SocketIioConfig", StringComparison.OrdinalIgnoreCase))
                    hasSockIio = true;
                if (vs.Name.Contains("Fnv", StringComparison.OrdinalIgnoreCase) || vs.Name.Contains("CrSetup", StringComparison.OrdinalIgnoreCase))
                    hasFnvSetup = true;
            }

            foreach (var q in setup.AllQuestions)
            {
                if (PmemKnobPattern.IsMatch(q.Name) || PmemKnobPattern.IsMatch(q.Help))
                {
                    if (!pmemKnobs.Contains(q.Name))
                        pmemKnobs.Add(q.Name);
                    if (RecipeSetupHelpers.IsHiddenOrLocked(q))
                        hiddenCount++;
                }
            }
        }

        // 5. Determine platform & X299/Skylake-SP silicon-block status
        bool isPurleyOrWhitley = hasSockMem || hasSockCommon || hasSockIio || hasPurleyFfs || hasClx || hasIcx || hasFnvSetup;
        bool isX299Hint = !hasSockMem && !hasPurleyFfs && !hasClx && !hasIcx
            && (image.SourceName.Contains("X299", StringComparison.OrdinalIgnoreCase)
                || (setup?.Browser.VarStores.Any(v => v.Name.Equals("SaSetup", StringComparison.OrdinalIgnoreCase)) == true && !hasSockMem));

        bool isSiliconBlocked = hasSklOnly || isX299Hint || !isPurleyOrWhitley;

        // 6. Tier classification
        PmemReadinessTier tier;
        string verdict;
        string platformSummary;

        if (isSiliconBlocked)
        {
            tier = PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked;
            if (hasSklOnly)
            {
                platformSummary = "Intel Purley (Skylake-SP 0x50654 microcode only — no Cascade Lake-SP 0x50657)";
                verdict = "Tier 3 — Silicon-Blocked (Skylake-SP 0x50654 does not support Optane DC PMEM; requires Cascade Lake-SP 0x50657 CPU + microcode)";
                warnings.Add("Skylake-SP (0x50654) and Xeon W-3175X lack DDR-T/PMEM hardware support in silicon. Upgrade to a Cascade Lake-SP (2nd Gen Xeon Scalable, 0x50657) CPU and update microcode.");
            }
            else if (isX299Hint)
            {
                platformSummary = "Intel X299 HEDT (LGA2066)";
                verdict = "Tier 3 — Incompatible / Silicon-Blocked (X299 / Core-X IMC lacks DDR-T & PMEM support)";
                warnings.Add("X299 HEDT (LGA2066) consumer/HEDT silicon does not support Optane DC Persistent Memory (DDR-T). Use C621 (LGA3647 + Cascade Lake-SP) or C621A (LGA4189 + Ice Lake-SP).");
            }
            else
            {
                platformSummary = "Non-Purley/Whitley Intel platform";
                verdict = "Tier 3 — Incompatible (no C621/C621A Purley/Whitley SocketMemoryConfig or Xeon Scalable PMEM microcode found)";
            }
        }
        else if ((hasClx || hasIcx) && (pmemModules.Count > 0 || pmemKnobs.Count > 0 || acpiTables.Count > 0 || hasFnvSetup))
        {
            tier = PmemReadinessTier.Tier1NativeHidden;
            string gen = hasIcx ? "Intel Whitley (C621A / Ice Lake-SP 0x606A6 — Barlow Pass 200-series)" : "Intel Purley (C621 / Cascade Lake-SP 0x50657 — Apache Pass 100-series)";
            platformSummary = gen;
            verdict = hiddenCount > 0
                ? $"Tier 1 — Native PMEM Ready ({hiddenCount} hidden PMEM Setup knob(s) can be unlocked via uefi.c621-pmem-enable)"
                : "Tier 1 — Native PMEM Ready (microcode + PMEM firmware stack/knobs present)";
        }
        else
        {
            tier = PmemReadinessTier.Tier2PartialOrCrossflash;
            platformSummary = hasIcx ? "Intel Whitley (C621A / Ice Lake-SP)" : "Intel Purley (C621 / Cascade Lake-SP)";
            verdict = "Tier 2 — Partial PMEM Support / Cross-Flash Candidate (Purley/Whitley base detected, but CrystalRidge/FnvSetup or Cascade Lake-SP microcode is incomplete)";
            if (!hasClx && !hasIcx)
                warnings.Add("No Cascade Lake-SP (0x50657) or Ice Lake-SP (0x606A6) microcode detected — inject/update microcode before installing Optane DCPMMs.");
            if (pmemModules.Count == 0)
                warnings.Add("No CrystalRidge / FnvSetup / NVDIMM DXE modules detected — OEM workstation boards (e.g. ASUS WS C621E SAGE) may require server-sibling BIOS cross-flash or module transplant.");
        }

        // 7. Actionable recommendations for Tier 1 & Tier 2
        if (tier != PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked)
        {
            recommendations.Add("Set MMIO High Base >= 56T (or 40T) and MMIO High Granularity >= 256G/512G in SocketCommonRcConfig so large DCPMM regions do not starve PCIe BARs.");
            recommendations.Add("Enable 'Disable Freeze Lock' (or disable Security Freeze Lock) in Setup so 'ipmctl' / 'ndctl' can provision namespaces and goals from Linux/Windows.");
            recommendations.Add("For 2LM Memory Mode: pair DDR4 DRAM with DCPMMs at 1:4 to 1:8 capacity ratio per channel; for App Direct: configure ADR (Asynchronous DRAM Refresh) Enabled.");
            if (hasClx && !hasIcx)
                recommendations.Add("Apache Pass 100-series DCPMM requires Cascade Lake-SP (2nd Gen Xeon Scalable, CPUID 0x50657) with DDR4-2666/2933 RDIMM/LRDIMM.");
            else if (hasIcx)
                recommendations.Add("Barlow Pass 200-series DCPMM requires Ice Lake-SP (3rd Gen Xeon Scalable, CPUID 0x606A6) on C621A (Whitley).");
        }

        return BuildReport(tier, verdict, platformSummary,
            isPurleyOrWhitley, isSiliconBlocked, hasClx, hasIcx, hasSklOnly,
            hasSockMem, hasSockCommon, hiddenCount,
            microcodes, pmemModules, acpiTables, pmemKnobs, warnings, recommendations);
    }

    private static void ScanAcpiSignatures(ReadOnlySpan<byte> buf, HashSet<string> seen, List<string> outList)
    {
        if (buf.Length < 36) return;
        foreach (string sig in PmemAcpiSignatures)
        {
            if (seen.Contains(sig)) continue;
            byte b0 = (byte)sig[0], b1 = (byte)sig[1], b2 = (byte)sig[2], b3 = (byte)sig[3];
            for (int i = 0; i + 36 <= buf.Length; i++)
            {
                if (buf[i] != b0 || buf[i + 1] != b1 || buf[i + 2] != b2 || buf[i + 3] != b3) continue;
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(i + 4, 4));
                if (len < 36 || len > 0x100000 || i + len > buf.Length) continue;
                // Verify 8-bit ACPI SDT checksum
                byte sum = 0;
                for (int k = 0; k < (int)len; k++) sum = unchecked((byte)(sum + buf[i + k]));
                if (sum != 0) continue;
                seen.Add(sig);
                outList.Add($"{sig} (len={len} B, rev={buf[i + 8]})");
                break;
            }
        }
    }

    private static PmemReadinessReport BuildReport(
        PmemReadinessTier tier, string verdict, string platformSummary,
        bool isPurleyOrWhitley, bool isSiliconBlocked,
        bool hasClx, bool hasIcx, bool hasSklOnly,
        bool hasSockMem, bool hasSockCommon, int hiddenCount,
        List<string> microcodes, List<string> pmemModules, List<string> acpiTables,
        List<string> pmemKnobs, List<string> warnings, List<string> recommendations)
    {
        var r = new PmemReadinessReport
        {
            Tier = tier,
            Verdict = verdict,
            PlatformSummary = platformSummary,
            IsPurleyOrWhitleyPlatform = isPurleyOrWhitley,
            IsSiliconBlocked = isSiliconBlocked,
            HasCascadeLakeSpMicrocode = hasClx,
            HasIceLakeSpMicrocode = hasIcx,
            HasSkylakeSpOnlyMicrocode = hasSklOnly,
            HasSocketMemoryConfig = hasSockMem,
            HasSocketCommonRcConfig = hasSockCommon,
            HiddenPmemKnobCount = hiddenCount,
        };
        r.DetectedMicrocodes.AddRange(microcodes);
        r.DetectedPmemModules.AddRange(pmemModules);
        r.DetectedAcpiTables.AddRange(acpiTables);
        r.DetectedPmemSetupKnobs.AddRange(pmemKnobs);
        r.Warnings.AddRange(warnings);
        r.Recommendations.AddRange(recommendations);
        return r;
    }
}
