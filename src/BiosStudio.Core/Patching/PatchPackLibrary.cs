using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;

namespace BiosStudio.Core.Patching;

/// <summary>
/// Compatibility classification of a <see cref="PatchPack"/> against a loaded firmware image.
/// Ordered by relevance so sorting ascending places <see cref="Compatible"/> first.
/// </summary>
public enum PatchPackMatchLevel
{
    Compatible = 0,
    Possible = 1,
    Incompatible = 2,
}

/// <summary>
/// Result of evaluating a <see cref="PatchPack"/> against a specific loaded <see cref="IFirmwareImage"/>.
/// </summary>
public sealed record PatchPackAssessment(
    PatchPack Pack,
    PatchPackMatchLevel Level,
    string Reason);

/// <summary>
/// Named, verified community UEFIPatch rule bundle ready for dry-run preview and one-click application.
/// </summary>
public sealed class PatchPack
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Platform { get; init; } = "";
    public SecuritySeverity RiskLevel { get; init; } = SecuritySeverity.Warning;
    public string PatchesText { get; init; } = "";
    public IReadOnlyList<PatchRule> Rules { get; init; } = Array.Empty<PatchRule>();

    public IReadOnlyList<FirmwareFamily> TargetFamilies { get; init; } = Array.Empty<FirmwareFamily>();
    public CpuArch? TargetArch { get; init; }
    public string? VendorKeyword { get; init; }
    public IReadOnlyList<Guid> RequiredGuids { get; init; } = Array.Empty<Guid>();

    /// <summary>
    /// Applicability (2026-12-26): optional AND-gate on module presence. Every GUID listed here must be in the
    /// FFS tree for the pack to stay Compatible/Possible. <see cref="RequiredGuids"/> is deliberately any-of
    /// (a board ships one of three AodSetupDxe copies), so a chipset-family marker cannot be expressed there.
    /// Used only for markers verified on the pack's own boards: the ASUS AM5 packs require AodDxe
    /// 442BA91E-B0A8-499F-94F7-2E922C9AAE0D (absent from the AM4/X570 Setup modules they used to list as
    /// Compatible with 0 hits), the X299/C422 packs require the client-PCH PowerMgmtDxe
    /// F7731B4C-58A2-4DF4-8980-5645D39ECE58 (absent on the W790/C621 server PCH boards).
    /// </summary>
    public IReadOnlyList<Guid> AlsoRequiredGuids { get; init; } = Array.Empty<Guid>();

    /// <summary>
    /// Applicability (2026-12-26): optional veto. If ANY GUID listed here is present in the FFS tree the image
    /// belongs to a different chipset family and the pack is Incompatible (e.g. the C621/server packs veto the
    /// X299 client-PCH PowerMgmtDxe, the EPYC CBS packs veto the AM4/WRX80 AodSetupDxe copies).
    /// </summary>
    public IReadOnlyList<Guid> ExcludeGuids { get; init; } = Array.Empty<Guid>();

    public bool ExcludeXeonOrHedt { get; init; }
    public bool RequireXeonOrHedt { get; init; }

    /// <summary>
    /// QC D11: optional expected hit count for boards this pack was verified on. A dry-run that reports a
    /// different number of hits means the ROM is a different build — the CLI then warns about the mismatch.
    /// <para>
    /// Counts matching byte sites in a ROM, not rules: a single rule may contribute several hits; do not compare
    /// with <see cref="Rules"/>.Count. (E.g. one 16-byte OCMR pattern matches 22–62 records on its board.)
    /// </para>
    /// </summary>
    public int? ExpectedHits { get; set; }

    /// <summary>
    /// Optional any-of FFS module GUID gate (QC2-010). Every pack in <see cref="RequiredGuids"/> is an any-of list
    /// already, but a pack may need a second, independent any-of marker set (e.g. "an Intel platform module must
    /// be present"); unlike <see cref="AlsoRequiredGuids"/> (AND over all entries) at least one entry must match.
    /// </summary>
    public IReadOnlyList<Guid> AnyRequiredGuids { get; init; } = Array.Empty<Guid>();

    /// <summary>
    /// Optional board/platform keyword gate (QC2-010) over the ROM filename + container hints
    /// (<c>SourceName</c>/<c>VendorHint</c>/<c>BoardIdHint</c>/<c>Description</c>). Any listed token must appear
    /// for the pack to be Compatible (e.g. <c>W790</c>, or the verified refresh-board models). Used only where
    /// chipset family cannot be expressed with module GUIDs (same GUIDs shared across several generations).
    /// </summary>
    public IReadOnlyList<string> RequiredPlatformHints { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Optional board/platform keyword veto (QC2-010): if any token appears in the ROM filename + container hints
    /// the image is a different board family (e.g. <c>W790</c>/<c>MS33</c> for the C621/C622 packs) and the pack
    /// is Incompatible.
    /// </summary>
    public IReadOnlyList<string> ExcludedPlatformHints { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Built-in library of forum-verified community UEFIPatch packs (ASRock AM5 600/800, ReBarUEFI,
/// MSR 0xE2 CFG Lock, Gigabyte $BDR Bypass, ASUS C6H VRM, and Skylake->Coffee Lake SMM CPUID Spoof),
/// with strict platform/vendor/arch/GUID compatibility assessment.
/// </summary>
public static class PatchPackLibrary
{
    private static readonly FirmwareFamily[] AllUefiFamilies =
    {
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    };

    private static readonly FirmwareFamily[] AmiAptioOnly =
    {
        FirmwareFamily.UefiAmiAptio,
    };

    /// <summary>AMIBIOS8 (Core 8.00, X58-era) ROMs — legacy patch packs only.</summary>
    private static readonly FirmwareFamily[] LegacyAmiBios8Only =
    {
        FirmwareFamily.LegacyAmiBios8,
    };

    private static readonly Guid SocketIioConfigGuid = new("DD84017E-7F52-48F9-B16E-50ED9E0DBE27");
    private static readonly byte[] SocketIioConfigGuidBytes = SocketIioConfigGuid.ToByteArray();

    private static readonly string[] KnownVendorMarkers =
    {
        "ASUS", "ASRock", "Gigabyte", "MSI", "EVGA", "Supermicro", "Dell", "HP", "Lenovo", "Acer", "Clevo",
    };

    // Chipset-family markers for AlsoRequiredGuids / ExcludeGuids. Presence is checked in the FFS tree
    // (CollectTreeGuids), never in raw bytes (compressed sections hide raw GUIDs). Verified on the 42-ROM
    // corpus: research/recipe-applicability-matrix.md §3.3 (the Compatible-but-0-hit pack noise).
    /// <summary>AodDxe 442BA91E — AM5/sTR5 AMD Overclocking HII module; absent from every AM4/X570/TRX40/WRX80 ROM.</summary>
    internal static readonly Guid Am5AodDxeMarkerGuid = new("442BA91E-B0A8-499F-94F7-2E922C9AAE0D");
    /// <summary>PowerMgmtDxe F7731B4C — client-PCH power-management Dxe (X299/C422 and Z170–Z790; absent on W790/C621/Z890).</summary>
    private static readonly Guid ClientPchPowerMgmtMarkerGuid = new("F7731B4C-58A2-4DF4-8980-5645D39ECE58");
    /// <summary>SiInitPreMemFsp 5B7CC220 — LGA1851 (Z890/B860) memory PEIM; only Z890 ROMs carry it.</summary>
    private static readonly Guid Lga1851FspMarkerGuid = new("5B7CC220-E183-481C-87F4-27A92D8DB88F");
    /// <summary>ASUS W790 OCMR_SETTINGS HII provider 1CBC329B — W790 V3 OCMR tail (W790E-SAGE 2003); absent on X299/C621/Whitley/Eagle Stream/Z890.</summary>
    private static readonly Guid W790OcmrHiiMarkerGuid = new("1CBC329B-CE88-4C76-8728-6B697A9A766D");
    /// <summary>Common Intel platform module markers (any-of) used by the Intel-only ASUS training pack gate.</summary>
    private static readonly Guid SiInitPreMemMarkerGuid = new("A8499E65-A6F6-48B0-96DB-45C266030D83");
    private static readonly Guid SiInitMarkerGuid = new("299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9");
    /// <summary>
    /// PiSmmCpuDxeSmm A3FF0EF5 is an AMI-generic module also carried by AMD AM4 boards (X470-F), so it is only a
    /// weak Intel tie-breaker: used when an image has neither IFD/EFS layout nor AMD/Intel family markers.
    /// </summary>
    private static readonly Guid GenericSmmCpuMarkerGuid = new("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014");
    /// <summary>Modern AMD HII modules whose FFS GUIDs prove an AMD CPU platform when no EFS/PSP layout is present (X470-F 6254).</summary>
    private static readonly Guid[] AmdFamilyMarkerGuids =
    {
        new("442BA91E-B0A8-499F-94F7-2E922C9AAE0D"), // AodDxe (AM5)
        new("8E38A88A-C267-4131-A8CD-C0BC80A24CB5"), // CbsSetupDxeSSP / CbsSetupDxe
        new("BBB77CB9-762D-436C-AC40-8EE4901C3446"), // AmdPbsSetupDxe
        new("07D279A1-34E4-4168-993B-178B3ACC68EF"), // AodSetupDxe (AM4/HEDT)
        new("55538D1E-B4C5-4BD5-B594-9B5BA9774F1E"),
        new("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5"),
        new("B54299AD-B521-4BB8-A361-689249FE72B9"), // AodSmm (AM5)
    };
    /// <summary>Intel-only FFS modules proving an Intel platform when IFD/ME layout is absent (e.g. stripped dumps).</summary>
    private static readonly Guid[] IntelFamilyMarkerGuids =
    {
        new("F7731B4C-58A2-4DF4-8980-5645D39ECE58"), // Client-PCH PowerMgmtDxe
        new("5B7CC220-E183-481C-87F4-27A92D8DB88F"), // LGA1851 SiInitPreMemFsp
        new("A8499E65-A6F6-48B0-96DB-45C266030D83"), // SiInitPreMem
        new("299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9"), // SiInit
        new("ABBCE13D-E25A-4D9F-A1F9-2F7710786892"), // IntelSetup (Purley/C621, W790)
        new("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666"), // SocketSetup (SocketPowerManagementConfig)
        new("D9117BD7-0807-4F38-B773-AD86A791EAFC"), // LGA1700 SiInitPreMemFsp
    };
    /// <summary>AodSetupDxe copies 07D279A1 / 55538D1E / A2702A3C — AM4/X570/TRX40/WRX80 HII providers (EPYC SP3 has no AOD HII).</summary>
    private static readonly Guid[] AodSetupDxeMarkerGuids =
    {
        new("07D279A1-34E4-4168-993B-178B3ACC68EF"),
        new("55538D1E-B4C5-4BD5-B594-9B5BA9774F1E"),
        new("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5"),
    };

    private static readonly IReadOnlyList<PatchPack> BuiltInPacks = BuildPacks();

    /// <summary>Verified hit counts (QC D11). Boards that differ from these get a warning on dry-run/apply.</summary>
    private static readonly Dictionary<string, int> ExpectedHitsByPack = new(StringComparer.OrdinalIgnoreCase)
    {
        ["asus-x299-core-override-2100"] = 40,
        ["asus-w790-vcore-2000"] = 62,
        ["asus-w790-dram-2070"] = 2,
        ["asus-z890-ocmr-other-ceilings"] = 22,
        ["am4-strix-ocmr-dram-2155"] = 2,
        ["intel-server-pl12-ifr-cap"] = 2,
        ["lenovo-thinkpad-t580-unlock"] = 6,
        ["acer-an515-58-runtime-unlock"] = 6,
        // asus-x299-vccsa-2000 is intentionally not in this single-value table: dry-run on all 10 ASUS X299 boards
        // gives 1 hit on 8 of them but 2 hits on Rampage VI Extreme 4401 and Rampage VI Apex 4401 (the pack's own
        // platform text says so), so one fixed ExpectedHits would refuse boards it was verified on (QC2-011).
        ["asus-x299-vccin-2900"] = 3,
        ["asus-x299-vttddr-1400"] = 2,
        ["asus-x299-vccio-2000"] = 1,
        // Verified packs added 2026-12-26 (dry-run counts in research/memory-oc-amd-deep.md §5 and memory-oc-intel-fsp-deep.md §6).
        ["am5-aod-ddr5-nitro-training"] = 7,
        ["intel-lga1851-fsp-highdram-2070"] = 1,
        ["intel-lga1851-fsp-vpp-2300"] = 1,
        ["asus-z790-fsp-dramclamp-1600"] = 2,
        ["asus-z790-fsp-dramclamp-2070"] = 1,
    };

    static PatchPackLibrary()
    {
        foreach (var p in BuiltInPacks)
            if (ExpectedHitsByPack.TryGetValue(p.Id, out int n)) p.ExpectedHits = n;
    }

    public static IReadOnlyList<PatchPack> All => BuiltInPacks;

    public static bool TryGet(string id, out PatchPack? pack)
    {
        pack = BuiltInPacks.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return pack != null;
    }

    /// <summary>
    /// Assesses whether <paramref name="pack"/> is compatible with <paramref name="image"/>,
    /// checking firmware family, CPU architecture (Intel vs AMD), Xeon/HEDT exclusion,
    /// required FFS GUID presence, and vendor hints.
    /// </summary>
    public static PatchPackAssessment AssessCompatibility(
        PatchPack pack,
        IFirmwareImage image,
        FirmwareDetectionResult? detection = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(image);

        // 1. Firmware family check
        if (pack.TargetFamilies.Count > 0 && !pack.TargetFamilies.Contains(image.Family))
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires {string.Join("/", pack.TargetFamilies)} (loaded image is {image.Family}).");
        }

        // 2. CPU architecture check (QC2-010: EFS/PSP vs IFD/ME, plus AMD/Intel FFS family markers for ROMs whose
        // EFS/IFD layout is missing — e.g. ASUS X470-F has no EFS region and used to pass every Intel pack's arch check;
        // unknown arch is downgraded to Possible instead of silently passing).
        var treeGuids = CollectTreeGuids(image.RootNode);
        bool isAmd = detection?.AmdEfs != null ||
                     image.Regions.Any(r => r.Kind is FlashRegionKind.AmdEfs or FlashRegionKind.AmdPspDirectory or FlashRegionKind.AmdBiosDirectory) ||
                     (detection == null && AmdEfsParser.TryParse(image.RawBytes, out _)) ||
                     AmdFamilyMarkerGuids.Any(treeGuids.Contains);

        bool isIntel = detection?.IntelIfd != null ||
                       image.Regions.Any(r => r.Kind is FlashRegionKind.FlashDescriptor or FlashRegionKind.IntelMe) ||
                       (detection == null && IntelFlashDescriptor.TryParse(image.RawBytes, out _)) ||
                       IntelFamilyMarkerGuids.Any(treeGuids.Contains);

        // Weak tie-breaker for synthetic/minimal Intel test ROMs with no IFD/EFS layout and no family markers:
        // PiSmmCpuDxeSmm is AMI-generic (also on AM4), so only use it when no AMD proof is present.
        if (!isAmd && !isIntel && treeGuids.Contains(GenericSmmCpuMarkerGuid)) isIntel = true;

        if ((pack.TargetArch == CpuArch.Amd || pack.TargetArch == CpuArch.Intel) && !isAmd && !isIntel)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Possible,
                $"Cannot determine the CPU platform (Intel vs AMD) from this ROM's layout/modules; confirm the board is {pack.Platform} before applying.");
        }

        if (pack.TargetArch == CpuArch.Amd && isIntel && !isAmd)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires AMD platform ({pack.Platform}); loaded ROM is Intel.");
        }

        if (pack.TargetArch == CpuArch.Intel && isAmd && !isIntel)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires Intel platform ({pack.Platform}); loaded ROM is AMD.");
        }

        // 3. Xeon / HEDT / Purley exclusion or requirement
        bool isXeonOrHedt = IsXeonOrHedtPlatform(image);
        if (pack.ExcludeXeonOrHedt && isXeonOrHedt)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                "Requires Intel 100/200-series LGA1151 (Xeon/HEDT platform detected — excluded to prevent SMM corruption).");
        }

        if (pack.RequireXeonOrHedt && !isXeonOrHedt)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires HEDT / Xeon workstation platform ({pack.Platform}).");
        }

        // 4. Required FFS GUID presence check
        if (pack.RequiredGuids.Count > 0)
        {
            bool anyRequiredPresent = pack.RequiredGuids.Any(treeGuids.Contains);
            if (!anyRequiredPresent)
            {
                string reqList = string.Join(", ", pack.RequiredGuids.Select(g => g.ToString().ToUpperInvariant()[..8]));
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Incompatible,
                    $"Required FFS module GUID ({reqList}...) not present in ROM.");
            }
        }

        // 4b. Chipset-family gates (2026-12-26, research/recipe-applicability-matrix.md §3.3): a pack whose
        // RequiredGuids/VendorKeyword are shared across several chipset generations used to be listed
        // Compatible on boards it can never hit (ASUS AM5 packs on AM4/X570, X299 packs on W790, C621 packs
        // on X299/W790, EPYC CBS packs on AM4/WRX80). AlsoRequiredGuids is an AND-gate of family markers
        // (every GUID must be present); ExcludeGuids is a veto (any present GUID means another family).
        if (pack.AlsoRequiredGuids.Count > 0)
        {
            var missing = pack.AlsoRequiredGuids.Where(g => !treeGuids.Contains(g)).ToList();
            if (missing.Count > 0)
            {
                string missingList = string.Join(", ", missing.Select(g => g.ToString().ToUpperInvariant()[..8]));
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Incompatible,
                    $"Requires a {pack.Platform} family module ({missingList}...) that is not present in this ROM (different chipset family).");
            }
        }

        if (pack.ExcludeGuids.Count > 0)
        {
            Guid? veto = pack.ExcludeGuids.Where(treeGuids.Contains).Select(g => (Guid?)g).FirstOrDefault();
            if (veto != null)
            {
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Incompatible,
                    $"Targets {pack.Platform}; this ROM carries module {veto.Value.ToString().ToUpperInvariant()[..8]}..., which identifies a different chipset family.");
            }
        }

        // 4c. Any-of family marker GUID gate (QC2-010): an independent marker set that must intersect the tree
        // (e.g. asus-intel-training-ifr-defaults requires at least one Intel-only platform module).
        if (pack.AnyRequiredGuids.Count > 0 && !pack.AnyRequiredGuids.Any(treeGuids.Contains))
        {
            string anyList = string.Join(", ", pack.AnyRequiredGuids.Select(g => g.ToString().ToUpperInvariant()[..8]));
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires an Intel platform family module ({anyList}...) that is not present in this ROM.");
        }

        // 4d. Board/platform keyword gates (QC2-010): used where two chipset generations share the same module GUIDs
        // (W790 vs X299/C621, C621 vs W790/MS33, AM4 Strix refresh vs other ASUS AM4 boards).
        string hintHaystack = BuildVendorHaystack(image, detection);
        if (pack.ExcludedPlatformHints.Count > 0)
        {
            string? vetoHint = pack.ExcludedPlatformHints.FirstOrDefault(h => hintHaystack.Contains(h, StringComparison.OrdinalIgnoreCase));
            if (vetoHint != null)
            {
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Incompatible,
                    $"Targets {pack.Platform}; the ROM name/container hint identifies a different board family ('{vetoHint}').");
            }
        }

        if (pack.RequiredPlatformHints.Count > 0 &&
            !pack.RequiredPlatformHints.Any(h => hintHaystack.Contains(h, StringComparison.OrdinalIgnoreCase)))
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Incompatible,
                $"Requires one of the verified {pack.Platform} board names ({string.Join(", ", pack.RequiredPlatformHints)}) in the ROM name/container hint; this ROM does not identify as one.");
        }

        // 5. Vendor keyword check (only reject if a DIFFERENT explicit vendor is clearly identified)
        if (!string.IsNullOrWhiteSpace(pack.VendorKeyword))
        {
            string haystack = BuildVendorHaystack(image, detection);
            if (haystack.Contains(pack.VendorKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Compatible,
                    $"Matches {pack.VendorKeyword} platform and required module(s).");
            }

            string? otherVendor = KnownVendorMarkers.FirstOrDefault(v =>
                !v.Equals(pack.VendorKeyword, StringComparison.OrdinalIgnoreCase) &&
                haystack.Contains(v, StringComparison.OrdinalIgnoreCase));

            if (otherVendor != null)
            {
                return new PatchPackAssessment(
                    pack,
                    PatchPackMatchLevel.Incompatible,
                    $"Targeted at {pack.VendorKeyword} boards (loaded ROM appears to be {otherVendor}).");
            }

            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Possible,
                $"Required modules present; confirm board vendor is {pack.VendorKeyword}.");
        }

        // 6. Generic platform match: Compatible if required or rule GUIDs are present, else Possible
        if (pack.RequiredGuids.Count > 0)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Compatible,
                "Target platform and required module(s) present.");
        }

        bool anyRuleGuidPresent = pack.Rules.Any(r => r.FileGuid.HasValue && treeGuids.Contains(r.FileGuid.Value));
        if (anyRuleGuidPresent)
        {
            return new PatchPackAssessment(
                pack,
                PatchPackMatchLevel.Compatible,
                "Target platform and matching FFS module(s) present.");
        }

        return new PatchPackAssessment(
            pack,
            PatchPackMatchLevel.Possible,
            "Platform matches; run Dry-Run Preview to verify exact byte patterns.");
    }

    /// <summary>
    /// Assesses all built-in packs against <paramref name="image"/> and returns them sorted
    /// by compatibility (<see cref="PatchPackMatchLevel.Compatible"/> -> <see cref="PatchPackMatchLevel.Possible"/> -> <see cref="PatchPackMatchLevel.Incompatible"/>).
    /// </summary>
    public static IReadOnlyList<PatchPackAssessment> AssessAll(
        IFirmwareImage image,
        FirmwareDetectionResult? detection = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        return BuiltInPacks
            .Select(p => AssessCompatibility(p, image, detection))
            .OrderBy(a => a.Level)
            .ThenBy(a => a.Pack.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsXeonOrHedtPlatform(IFirmwareImage image)
    {
        // 1. Setup VarStore SocketIioConfig (Purley C621 / Skylake-SP / Cascade Lake-SP / X299)
        if (image.Setup != null && image.Setup.AllQuestions.Any(q =>
                q.VarRef?.VarStoreGuid == SocketIioConfigGuid ||
                (q.VarRef?.VarStoreName.Equals("SocketIioConfig", StringComparison.OrdinalIgnoreCase) ?? false)))
            return true;

        // 2. SocketIioConfig GUID bytes in raw image or decoded nodes
        if (image.RawBytes.AsSpan().IndexOf(SocketIioConfigGuidBytes) >= 0)
            return true;

        // 3. Source name / board hint markers (Intel & AMD HEDT / Workstation / Server)
        string nameHint = $"{image.SourceName} {image.Container.BoardIdHint} {image.Container.Description}";
        if (nameHint.Contains("C621", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("C620", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("C422", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("W790", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("X299", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("X99", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("X79", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("X58", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("Xeon", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("Rampage VI", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("TRX40", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("WRX80", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("TRX50", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("WRX90", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("X399", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("Zenith II", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("Threadripper", StringComparison.OrdinalIgnoreCase) ||
            nameHint.Contains("EPYC", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static HashSet<Guid> CollectTreeGuids(FirmwareNode root)
    {
        var set = new HashSet<Guid>();
        void Walk(FirmwareNode n)
        {
            if (n.FileGuid.HasValue) set.Add(n.FileGuid.Value);
            foreach (var c in n.Children) Walk(c);
        }
        Walk(root);
        return set;
    }

    private static string BuildVendorHaystack(IFirmwareImage image, FirmwareDetectionResult? detection) =>
        $"{image.SourceName} {image.Container.VendorHint} {image.Container.BoardIdHint} {image.Container.Description} {detection?.Container.VendorHint} {detection?.Container.BoardIdHint}";

    private static IReadOnlyList<PatchPack> BuildPacks()
    {
        return new[]
        {
            CreatePack(
                id: "asrock-am5-600-800",
                name: "ASRock AM5 600/800 OC & SoC Unlock",
                platform: "ASRock AM5 (X670/B650/A620/B850/X600)",
                description: "Unlocks Fixed Mode voltage controls (>1.3V SoC), raises SoC ceiling 1.3V->1.6V/2.5V (Setup & AodDXE without LN2), unlocks PBO Advanced, LCLK floor, LLC, and AMI Advanced Form 0x2712.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASRock",
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                patchesText: """
                # Unlock Fixed Mode voltage controls (>1.3V SoC on 3.30-4.60)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A8246020907:0A8247020907
                # Raise Max SoC Voltage 1.300V (0x0514) -> 1.600V (0x0640) in AmiSetup
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0794F301F401F72701F106011411000014050500:0794F301F401F72701F106011411000040060500
                # Lift VSOC 1.3V limit without LN2 Mode in AodDXE (PI 1.3.0.1+)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A69016A01DB0001F08B011012000000001405000005000000:079A69016A01DB0001F08B01101200000000C409000005000000
                # Unlock PBO Advanced option in AodDXE (preserves StringIds via ..)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:00101000FF000907..001000FF0907..000000000907..000000012902:00101000FF000907..001000FF0907..000000000907..000000022902
                # Unhide extra AodDXE controls
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0A82450A01000000000000000F0F:0A8247020A824702170229020F0F
                # Allow LCLK floor on Zen4 / Zen4 ES (Min 1029 -> 150)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079477017801261001F0A60114110504C4090000:079477017801261001F0A60114119600C4090000
                # Unlock LLC on mITX/mATX & DeskMini X600
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:00002902290229020A82460219821206:00002902290229020A82470219821206
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A8246020794C3:0A8247020794C3
                # Repurpose suppressed Subtitle bytes into Ref -> FormId 0x2712 (AMI Advanced for SCEWin)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A821206....00000287020000000029020287..08000000:0F0F1D00020002000000FFFF0012275F4300000000000000
                # Optional / HIGH RISK: VRM safety controls (overtemperature protection, over-stress threshold; from asrock_600_308.txt)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A8246020791:0A8247020791
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:000000290229020A8246020591:000000290229020A8247020591
                """),

            CreatePack(
                id: "am5-aod-vdd-clamp",
                name: "AM5 AOD VDD clamp 1650 -> 2070 mV (all 5 AOD copies)",
                platform: "AMD AM5 boards with AOD (AodDxe 442BA91E, AodSmm B54299AD, AodSetup 08F2392D / A2F41B2D, DRIVER 66BB09D1)",
                description: "Raises the AMD Overclocking (AOD) voltage ceiling immediate from 1650 mV (0x672) to 2070 mV (0x816) in AodDxe and AodSmm - the same patch Gigabyte shipped in the X670E AORUS MASTER 'GK' F35a build. Bench-only: 2.07 V destroys DDR5 without extreme cooling; Zen4 model 60h / Zen5 model 40h CPUs still resolve to 1400 mV via CPUID.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D"), new Guid("B54299AD-B521-4BB8-A361-689249FE72B9"), new Guid("08F2392D-0968-4295-9541-169CCE53A4DA"), new Guid("A2F41B2D-65B0-4CD5-B993-D5697C54CEC1"), new Guid("66BB09D1-DAEB-466B-A02E-56244FA43335") },
                excludeXeonOrHedt: false,
                patchesText: """
                # AodDxe: mov eax, 0x672 (1650 mV) -> mov eax, 0x816 (2070 mV)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:B872060000:B816080000
                # AodSmm: same immediate in the AOD SMM range routine (unique in .text)
                B54299AD-B521-4BB8-A361-689249FE72B9 10 P:B872060000:B816080000
                # The B850M-AYW 9963 image carries the same clamp 5x - 3 more AOD-family modules:
                # AodSetup (Phoenix), AodSetup (Raptor Lake), and unnamed AOD DRIVER 66BB09D1
                08F2392D-0968-4295-9541-169CCE53A4DA 10 P:B872060000:B816080000
                A2F41B2D-65B0-4CD5-B993-D5697C54CEC1 10 P:B872060000:B816080000
                66BB09D1-DAEB-466B-A02E-56244FA43335 10 P:B872060000:B816080000
                """),

            CreatePack(
                id: "am4-aod-soc-ceiling",
                name: "AM4 AOD SoC Voltage 1550 -> 1800 mV (AodSetupDxe copies)",
                platform: "AMD AM4 with AMD Overclocking HII: AodSetupDxe 07D279A1 / A2702A3C / 55538D1E (ASUS, MSI, Gigabyte, ASRock IFR layouts)",
                description: "Raises the SoC Voltage numeric max in the AM4 AMD Overclocking (AOD) IFR from 1550 mV (0x60E) to 1800 mV (0x708): 5 vendor question patterns x 3 AOD HII module GUIDs = 15 rules, only the matching vendor rows hit (2 hits on ASRock B450M Pro4 3.90, 3 hits per board on the other 6 verified AM4 ROMs). Menu-level only: AMD's VID encoding and the vendor override paths (ASUS OCMR 0.75-1.80 V, ASRock Fixed Mode, GB VCORE SOC) are the real >1.55 V routes. X3D parts and APUs couple VSOC to FCLK/GFX - bench only.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("07D279A1-34E4-4168-993B-178B3ACC68EF"), new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5"), new Guid("55538D1E-B4C5-4BD5-B594-9B5BA9774F1E") },
                excludeXeonOrHedt: false,
                patchesText: """
                # ASUS pattern qid 0x00F9 / 0x014F across AOD copies
                07D279A1-34E4-4168-993B-178B3ACC68EF 10 P:079AAF01B001F90000F04F011012000000000E06000000000000:079AAF01B001F90000F04F011012000000000807000000000000
                55538D1E-B4C5-4BD5-B594-9B5BA9774F1E 10 P:079AAF01B001F90000F04F011012000000000E06000000000000:079AAF01B001F90000F04F011012000000000807000000000000
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079AAF01B001F90000F04F011012000000000E06000000000000:079AAF01B001F90000F04F011012000000000807000000000000
                # MSI pattern qid 0x0079 / 0x014F across AOD copies
                07D279A1-34E4-4168-993B-178B3ACC68EF 10 P:079ABD01BE01790000F04F011012000000000E06000000000000:079ABD01BE01790000F04F011012000000000807000000000000
                55538D1E-B4C5-4BD5-B594-9B5BA9774F1E 10 P:079ABD01BE01790000F04F011012000000000E06000000000000:079ABD01BE01790000F04F011012000000000807000000000000
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079ABD01BE01790000F04F011012000000000E06000000000000:079ABD01BE01790000F04F011012000000000807000000000000
                # GB pattern qid 0x0071 / 0x014F across AOD copies
                07D279A1-34E4-4168-993B-178B3ACC68EF 10 P:079AB901BA01710000F04F011012000000000E06000000000000:079AB901BA01710000F04F011012000000000807000000000000
                55538D1E-B4C5-4BD5-B594-9B5BA9774F1E 10 P:079AB901BA01710000F04F011012000000000E06000000000000:079AB901BA01710000F04F011012000000000807000000000000
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079AB901BA01710000F04F011012000000000E06000000000000:079AB901BA01710000F04F011012000000000807000000000000
                # ASRock B450M pattern qid 0x0078 / 0x016C across AOD copies
                07D279A1-34E4-4168-993B-178B3ACC68EF 10 P:079A89018A01780001006C011012000000000E06000000000000:079A89018A01780001006C011012000000000807000000000000
                55538D1E-B4C5-4BD5-B594-9B5BA9774F1E 10 P:079A89018A01780001006C011012000000000E06000000000000:079A89018A01780001006C011012000000000807000000000000
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079A89018A01780001006C011012000000000E06000000000000:079A89018A01780001006C011012000000000807000000000000
                # ASRock X570 pattern qid 0x007E / 0x0163 across AOD copies
                07D279A1-34E4-4168-993B-178B3ACC68EF 10 P:079ABB01BC017E0000F063011012000000000E06000000000000:079ABB01BC017E0000F063011012000000000807000000000000
                55538D1E-B4C5-4BD5-B594-9B5BA9774F1E 10 P:079ABB01BC017E0000F063011012000000000E06000000000000:079ABB01BC017E0000F063011012000000000807000000000000
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079ABB01BC017E0000F063011012000000000E06000000000000:079ABB01BC017E0000F063011012000000000807000000000000
                """),

            CreatePack(
                id: "am4-soc-fixed-vendor",
                name: "ASRock AM4 SoC fixed-mode ceilings (SOC Voltage(VID) 1.70 V / Fixed Voltage 1.90 V)",
                platform: "ASRock AM4: B450M Pro4 3.90 (OC Tweaker SOC Voltage(VID) 6.25 mV numeric) and X570 Phantom Gaming 4 5.60 (Fixed Voltage(V) VDDCR_SOC fixed)",
                description: "Board-specific ASRock OC Tweaker numerics: B450M Pro4 SOC Voltage(VID) 1.55 -> 1.70 V (Setup+0x264) and X570 PG4 Fixed Voltage(V) 1.70 -> 1.90 V (Setup+0x19E). These are vendor fixed-mode values beyond the 1.55 V AOD cap; rule bytes match only the listed BIOS versions - dry-run first.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASRock",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # ASRock B450M Pro4 3.90: OC Tweaker 'SOC Voltage(VID)' numeric (Setup+0x264, 6.25 mV units)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:079A540B550BEA2901006402141200000000785D020071020000:079A540B550BEA29010064021412000000001098020071020000
                # ASRock X570 Phantom Gaming 4 5.60: 'Fixed Voltage(V)' (VDDCR_SOC fixed, Setup+0x19E)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:079AC70485044D2801009E011412000000001098020071020000:079AC70485044D2801009E0114120000000030E6020071020000
                """),

            CreatePack(
                id: "asus-z170d3-vdimm-2000",
                name: "ASUS Z170-P D3 DRAM ceiling 1.800 -> 2.000 V (OCMR record + override block)",
                platform: "ASUS Z170-P D3 (DDR3) 2604 - Setup PE32 899407D7 (qid 0x28AC DRAM Voltage record @0x792C and 40-byte override @0x79C0)",
                description: "The genuine 1.8 V VDIMM wall: DRAM Voltage record max 1800 mV plus the 40-byte override block that Setup copies over the record at init (so a max-only patch reverts). Rule rewrites both copies to 2000 mV (0x7D0); for other targets edit the first dword (e.g. 2200 = 0x898, 2700 = 0xA8C). DDR3 above 1.8 V is LN2 territory - JEDEC 1.5 V +/-0.075, abs max ~1.975 V; verify the board VRM DAC with a multimeter.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # both the record (@0x792C) and the override block (@0x79C0) hold 1800,1000,5,1000 -> 2000,1000,5,1000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:08070000E803000005000000E8030000:D0070000E803000005000000E8030000
                """),

            CreatePack(
                id: "asus-am5-high-dram-2070",
                name: "ASUS AM5 DDR5: force the High DRAM Voltage Mode 2.070 V branch",
                platform: "ASUS AM5 (B850M-AYW 9963 Setup PE32 @+0x6EED; AGESA 1.3-class OCMR record array)",
                description: "ASUS AM5 implements the DDR5 PMIC split in Setup code: High DRAM Voltage Mode (OCMR_SETTINGS+0x275, Auto/Disabled/Enabled) selects max 1.435 V step 5 mV (default branch) or 2.070 V step 10 mV (high branch), applied to the 12 VDD/VDDQ records via mask 0x0C183060C3. Rule nops the 'jne' so the 2.070 V branch always runs (commented alternative: raise the default-branch constants 143500->207000, step 500->1000 at +0x6F89). Firmware half only: a secure PMIC still clamps at 1.435 V.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Am5AodDxeMarkerGuid }, // AM5 only: the shared ASUS Setup 899407D7 also exists on AM4/X570/WRX80 (0 hits there)
                patchesText: """
                # cmp byte [r8+0x275],2 ; lea rcx,[records] ; mov r11d,0x2C33 ; jne default_branch -> nop the jne
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:41BB332C00007564:41BB332C00009090
                # alternative (use instead of the line above): default branch max 143500->207000, step 500->1000
                #899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:C74144F4010000C7413C8C300200:C74144E8030000C7413C98280300
                """),

            CreatePack(
                id: "intel-lga1700-ddr5-clamp-2070",
                name: "Intel LGA1700 DDR5 clamp 1435 -> 2070 mV (SiInitPreMemFsp)",
                platform: "ASUS + Gigabyte Z690/Z790/B660/W680 (SiInitPreMemFsp PEIM D9117BD7-...; TE section 0x12). MSI/ASRock FSPs have no such clamp",
                description: "The 1.435 V DDR5 wall is a code clamp inside SiInitPreMemFsp (mov edx, 0x59B = 1435 mV; 800 mV min in mov ecx, 0x320). Rule rewrites the 1435 immediate to 0x816 (2070 mV) in both FSP copies. Note: the 'High DRAM Voltage Mode' branch clamps at 2.000 V (0x7D0), so 2.070 V is only reachable through this clamp raise. PMIC must still be unlocked (secure PMICs stop at 1.435 V).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC") },
                excludeXeonOrHedt: false,
                patchesText: """
                # SiInitPreMemFsp is a TE image section (0x12): mov edx, 0x59B (1435 mV) -> mov edx, 0x816 (2070 mV)
                D9117BD7-0807-4F38-B773-AD86A791EAFC 12 P:BA9B050000:BA16080000
                """),

            CreatePack(
                id: "msi-z690-dram-2500",
                name: "MSI Z690/Z790 DRAM Voltage / VDDQ IFR ceiling 2070 -> 2500 mV",
                platform: "MSI Z690 (ACE 7D27 v1A 16 hits) / Z790 (Edge 7D89 16 hits) / Z890 (CARBON 1AC0 16 hits) - step-50 DRAM Voltage & DRAM VDDQ numerics",
                description: "MSI keeps the DDR5 ceiling in the Setup IFR numerics: DRAM Voltage and DRAM VDDQ are 0..2070 mV step 50 (4 DIMM copies each). Rule rewrites the u32 max 0x816 -> 0x9C4 (2500 mV) in every matching question (16 hits on Z690 ACE).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "MSI",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # IFR u16 max 2070 (0x0816) + step 50 (0x0032) + EFI_IFR_DEFAULT -> max 2500 (0x09C4)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:160832005B070000010000:C40932005B070000010000
                """),

            CreatePack(
                id: "asrock-z690-dram-2000",
                name: "ASRock Z690 SaSetup Memory Voltage / VDDQ 1435 -> 2000 mV",
                platform: "ASRock Z690 Steel Legend 2.10 (SaSetup Memory Voltage + Memory VDDQ IFR numerics)",
                description: "ASRock Z690 caps the SaSetup Memory Voltage and Memory VDDQ numerics at 1435 mV; raise to 2000 mV (0x7D0), two rules (qids 0x08A9 / 0x08AA).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASRock",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:079420092109A90805000300101100009B0505005B070000010000:079420092109A9080500030010110000D00705005B070000010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:079422092309AA080500F403101100009B0505005B070000010000:079422092309AA080500F40310110000D00705005B070000010000
                """),

            CreatePack(
                id: "hedt-x299-dram-2200",
                name: "ASUS X299/C422 OCMR DRAM 2.100 -> 2.200 V",
                platform: "ASUS X299 / C422 (STRIX X299-E 4401, WS C422 PRO/SE 4902 verified: 4 hits each)",
                description: "OCMR record max 21000 (0x5208) -> 22000 (0x55F0 = 2.200 V) on the 4 DRAM Voltage records (min 10000, step 50, default 10000).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0200000008520000102700003200000010270000:02000000F0550000102700003200000010270000
                """),

            CreatePack(
                id: "hedt-rampagevi-dram-2200",
                name: "ASUS RAMPAGE VI EXTREME OCMR DRAM 2.100 -> 2.200 V (step-100 variant)",
                platform: "ASUS ROG RAMPAGE VI EXTREME 4401 (X299; 4 hits)",
                description: "Same OCMR DRAM records as hedt-x299-dram-2200 (max 21000 -> 22000 = 0x55F0) but step 100 variant (step=0x64).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0200000008520000102700006400000010270000:02000000F0550000102700006400000010270000
                """),

            CreatePack(
                id: "hedt-trx40-soc-1800",
                name: "TRX40 AMD Overclocking SoC Voltage 1550 -> 1800 mV (AodSetupDxe)",
                platform: "TRX40 ASUS + Gigabyte (Zenith II / Zenith II Alpha / STRIX TRX40-E; GB TRX40 AORUS) - AodSetupDxe A2702A3C qid 0x0075",
                description: "AOD SoC Voltage numeric IFR max 1550 -> 1800 mV (0x60E -> 0x708) in AodSetupDxe (prompt/help wildcarded, qid 0x75 + varinfo 0x15C anchor).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079A........750001005C011012000000000E06000000000000:079A........750001005C011012000000000807000000000000
                """),

            CreatePack(
                id: "hedt-wrx80-soc-1800",
                name: "WRX80 AMD Overclocking SoC Voltage 1550 -> 1800 mV (AodSetupDxe)",
                platform: "ASUS Pro WS WRX80E-SAGE SE WIFI 1901 (qid 0x007B, vsid 0xF000, varinfo 0x14F)",
                description: "AOD SoC Voltage numeric IFR max 1550 -> 1800 mV in AodSetupDxe.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079A........7B0000F04F011012000000000E06000000000000:079A........7B0000F04F011012000000000807000000000000
                """),

            CreatePack(
                id: "c621-intelsetup-volt-limits",
                name: "C621/C622 IntelSetup voltage ceilings: Core Override 2000->2500 mV, SVID 2500->3000, VCCin VID 459->500, Core Offset 1000->1500",
                platform: "ROG Dominus Extreme 0901, GB C621 AORUS XTREME F4b, EVGA SR-3 DARK (4 hits each); 0 on WS C621E SAGE / X11DPH-T (GUID_DEFINED AMI-LZMA IntelSetup unreachable)",
                description: "Raises the cap fields of 4 IntelSetup voltage Numeric questions (Core Voltage Override, SVID Voltage Override, CPU VCCin Voltage Level VRD12.5 VID, Core Voltage Offset) — 20 rules, 4/board. In-ROM default only; apply per ROM, verify 4/4. From research/c621-c622-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // D10: multi-vendor (ASUS ROG / Gigabyte / EVGA / Supermicro) — GUID gates it instead
                requiredGuids: new[] { new Guid("ABBCE13D-E25A-4D9F-A1F9-2F7710786892") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                excludeGuids: new[] { ClientPchPowerMgmtMarkerGuid, W790OcmrHiiMarkerGuid }, // veto X299/C422 (client PCH) and ASUS W790 (OCMR_SETTINGS HII)
                excludedPlatformHints: new[] { "W790", "MS33", "X12", "X13", "SPC", "GNR" }, // C621/C622 only: not W790/MS33 (W790 PCH) or Whitley/Eagle/Birch (0 hits)
                patchesText: """
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07948D068E0641040100170110110000D0070100:07948D068E0641040100170110110000C4090100  # SAGE Core Voltage Override max 2000->2500 @PE+0x1BCBD
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07940B070C0753040100340110110000C4090100:07940B070C0753040100340110110000B80B0100  # SAGE SVID Voltage Override max 2500->3000 @PE+0x1C11A
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079487068806540401003E0110116601CB010100:079487068806540401003E0110116601F4010100  # SAGE CPU VCCin Voltage Level (VRD12.5 VID) max 459->500 @PE+0x1C140
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07948F06900643040100190110110000E8030100:07948F06900643040100190110110000DC050100  # SAGE Core Voltage Offset max 1000->1500 @PE+0x1BD11
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079421062206DA040100170110110000D0070100:079421062206DA040100170110110000C4090100  # DOM Core Voltage Override max 2000->2500 @PE+0x1E856
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07949F06A006EC040100340110110000C4090100:07949F06A006EC040100340110110000B80B0100  # DOM SVID Voltage Override max 2500->3000 @PE+0x1ECB3
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07941B061C06ED0401003E0110116601CB010100:07941B061C06ED0401003E0110116601F4010100  # DOM CPU VCCin Voltage Level (VRD12.5 VID) max 459->500 @PE+0x1ECD9
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079423062406DC040100190110110000E8030100:079423062406DC040100190110110000DC050100  # DOM Core Voltage Offset max 1000->1500 @PE+0x1E8AA
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:0794FB05FC05AB040100140110110000D0070100:0794FB05FC05AB040100140110110000C4090100  # GB Core Voltage Override max 2000->2500 @PE+0x23348
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079479067A06BD040100310110110000C4090100:079479067A06BD040100310110110000B80B0100  # GB SVID Voltage Override max 2500->3000 @PE+0x237A5
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:0794F505F605BE0401003B0110116601CB010100:0794F505F605BE0401003B0110116601F4010100  # GB CPU VCCin Voltage Level (VRD12.5 VID) max 459->500 @PE+0x237CB
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:0794FD05FE05AD040100160110110000E8030100:0794FD05FE05AD040100160110110000DC050100  # GB Core Voltage Offset max 1000->1500 @PE+0x2339C
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07941F06200648040100170110110000D0070100:07941F06200648040100170110110000C4090100  # EVGA Core Voltage Override max 2000->2500 @PE+0x1CF4B
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07949D069E065A040100340110110000C4090100:07949D069E065A040100340110110000B80B0100  # EVGA SVID Voltage Override max 2500->3000 @PE+0x1D3A8
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079419061A065B0401003E0110116601CB010100:079419061A065B0401003E0110116601F4010100  # EVGA CPU VCCin Voltage Level (VRD12.5 VID) max 459->500 @PE+0x1D3CE
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:0794210622064A040100190110110000E8030100:0794210622064A040100190110110000DC050100  # EVGA Core Voltage Offset max 1000->1500 @PE+0x1CF9F
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07946B066C06D90401001A0110110000D0070100:07946B066C06D90401001A0110110000C4090100  # SM Core Voltage Override max 2000->2500 @PE+0x1DD73
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:0794E906EA06EB040100370110110000C4090100:0794E906EA06EB040100370110110000B80B0100  # SM SVID Voltage Override max 2500->3000 @PE+0x1E1D0
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:079465066606EC040100410110116601CB010100:079465066606EC040100410110116601F4010100  # SM CPU VCCin Voltage Level (VRD12.5 VID) max 459->500 @PE+0x1E1F6
                ABBCE13D-E25A-4D9F-A1F9-2F7710786892 10 P:07946D066E06DB0401001C0110110000E8030100:07946D066E06DB0401001C0110110000DC050100  # SM Core Voltage Offset max 1000->1500 @PE+0x1DDC7
                """),

            CreatePack(
                id: "c621-socketsetup-mem-power",
                name: "C621/C622 SocketSetup ceilings: Memory Voltage 1850->2000 mV, PL1/PL2 32767->65535 W",
                platform: "ROG Dominus Extreme 0901, GB C621 AORUS XTREME F4b, EVGA SR-3 DARK (3 hits each); 0 on WS C621E SAGE / X11DPH-T",
                description: "Raises SocketMemoryConfig cap fields in the SocketSetup HII (6B6FD380): Memory Voltage 1850->2000 mV and both power limits 32767->65535 W — 15 rules, 3/board. From research/c621-c622-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // D10: multi-vendor (ASUS / Gigabyte / EVGA / Supermicro)
                requiredGuids: new[] { new Guid("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                excludeGuids: new[] { ClientPchPowerMgmtMarkerGuid, W790OcmrHiiMarkerGuid }, // veto X299/C422 (client PCH) and ASUS W790 (OCMR_SETTINGS HII)
                excludedPlatformHints: new[] { "W790", "MS33", "X12", "X13", "SPC", "GNR" }, // C621/C622 only: not W790/MS33 (W790 PCH) or Whitley/Eagle/Birch (0 hits)
                patchesText: """
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07940C180D18111404007600101184033A070500:07940C180D1811140400760010118403D0070500  # SAGE Memory Voltage (SocketMemoryConfig+0x76) max 1850->2000 @PE+0x5333E
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079AF31AF41A5E150500E400101200000000FF7F000001000000:079AF31AF41A5E150500E400101200000000FFFF000001000000  # SAGE PL1 Power Limit W max 32767->65535 @PE+0x56E1D
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079A011B021B61150500EB00101200000000FF7F000001000000:079A011B021B61150500EB00101200000000FFFF000001000000  # SAGE PL2 Power Limit W max 32767->65535 @PE+0x56EA7
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:0794FE17FF17BB1604007600101184033A070500:0794FE17FF17BB160400760010118403D0070500  # DOM Memory Voltage (SocketMemoryConfig+0x76) max 1850->2000 @PE+0x5640F
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079AD71AD81A04180500E300101200000000FF7F000001000000:079AD71AD81A04180500E300101200000000FFFF000001000000  # DOM PL1 Power Limit W max 32767->65535 @PE+0x59C0F
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079AE51AE61A07180500EA00101200000000FF7F000001000000:079AE51AE61A07180500EA00101200000000FFFF000001000000  # DOM PL2 Power Limit W max 32767->65535 @PE+0x59C99
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07947E177F17ED1504007600101184033A070500:07947E177F17ED150400760010118403D0070500  # GB Memory Voltage (SocketMemoryConfig+0x76) max 1850->2000 @PE+0x5AC81
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079A431A441A001705009600101200000000FF7F000001000000:079A431A441A001705009600101200000000FFFF000001000000  # GB PL1 Power Limit W max 32767->65535 @PE+0x5D9FC
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079A511A521A031705009D00101200000000FF7F000001000000:079A511A521A031705009D00101200000000FFFF000001000000  # GB PL2 Power Limit W max 32767->65535 @PE+0x5DA86
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:0794E217E3170A1404007600101184033A070500:0794E217E3170A140400760010118403D0070500  # EVGA Memory Voltage (SocketMemoryConfig+0x76) max 1850->2000 @PE+0x518A6
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079AB81AB91A52150500E300101200000000FF7F000001000000:079AB81AB91A52150500E300101200000000FFFF000001000000  # EVGA PL1 Power Limit W max 32767->65535 @PE+0x55085
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079AC61AC71A55150500EA00101200000000FF7F000001000000:079AC61AC71A55150500EA00101200000000FFFF000001000000  # EVGA PL2 Power Limit W max 32767->65535 @PE+0x5510F
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07941B181C18C21605007800101184033A070500:07941B181C18C2160500780010118403D0070500  # SM Memory Voltage (SocketMemoryConfig+0x76) max 1850->2000 @PE+0x58E84
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079A191B1A1B10180600E300101200000000FF7F000001000000:079A191B1A1B10180600E300101200000000FFFF000001000000  # SM PL1 Power Limit W max 32767->65535 @PE+0x5C8F2
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079A271B281B13180600EA00101200000000FF7F000001000000:079A271B281B13180600EA00101200000000FFFF000001000000  # SM PL2 Power Limit W max 32767->65535 @PE+0x5C97C
                """),

            CreatePack(
                id: "epyc-cbs-pbo-default",
                name: "AMD EPYC SP3 CBS: move PBO (Precision Boost Overdrive) OneOf default flag to the enabled option",
                platform: "ASRock Rack ROMED8-2T 4.10 / 4.30, Supermicro H12SSL-i 3.7: 1 hit each (CbsSetupDxeSSP 8E38A88A); 0 on pre-flipped images",
                description: "Moves the IFR OneOf (default) bit (0x10) on the CBS PBO question (SSP q 0x0103, varstore 0x5000 offset 0x171; the PBO option at 0x29 replaces the stock default at 0x14) so PBO is the boot default. Verified dry-run 1 hit on ROMED8-2T 4.10/4.30 and H12SSL-i 3.7; applied to ROMED8 4.30 with verify PASS. From research/epyc-server-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // D10: multi-vendor (ASRock Rack / Supermicro)
                requiredGuids: new[] { new Guid("8E38A88A-C267-4131-A8CD-C0BC80A24CB5") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                excludeGuids: AodSetupDxeMarkerGuids, // EPYC SP3 has no AOD HII; AM4/X570/WRX80 (the other CbsSetupDxeSSP carriers) do
                patchesText: """
                8E38A88A-C267-4131-A8CD-C0BC80A24CB5 10 P:0907140010000f090746000000000907450000000109072900000002:0907140000000f090746000000000907450000000109072900100002
                """),

            CreatePack(
                id: "epyc-cbs-ctdp-default",
                name: "AMD EPYC SP3 CBS: cTDP Control OneOf default flag flip",
                platform: "ASRock Rack ROMED8-2T 4.10 / 4.30, Supermicro H12SSL-i 3.7: 1 hit each (CbsSetupDxeSSP)",
                description: "Moves the IFR OneOf (default) flag on the CBS cTDP Control question (SSP q 0x0185, offset 0x185 region): the cTDP option becomes the boot default. Verified dry-run 1 hit on ROMED8-2T 4.10/4.30 and H12SSL-i 3.7. From research/epyc-server-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // D10: multi-vendor (ASRock Rack / Supermicro)
                requiredGuids: new[] { new Guid("8E38A88A-C267-4131-A8CD-C0BC80A24CB5") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                excludeGuids: AodSetupDxeMarkerGuids, // EPYC SP3 has no AOD HII; AM4/X570/WRX80 (the other CbsSetupDxeSSP carriers) do
                patchesText: """
                8E38A88A-C267-4131-A8CD-C0BC80A24CB5 10 P:0591................850110100001000907290000000109071400100000:0591................850110100001000907290010000109071400000000
                """),

            CreatePack(
                id: "epyc-cbs-tdp-control-default",
                name: "AMD EPYC SP5/SP6 CBS: TDP Control OneOf default flag flip (Genoa/Turin CbsSetupDxeRS)",
                platform: "Supermicro H13SSL-Nx 4.0, ASRock Rack SIENAD8-2L2T 10.06, TURIN2D24G 11.14: 1 hit each (CbsSetupDxeRS 2E1B8E61); 0 elsewhere",
                description: "SP5/SP6 dropped PBO/cTDP/TDC/EDC/Curve Optimizer from CBS; the remaining tuning knobs are OC Mode (Customized), Custom P-state0, TDP Control/TDP (q 0x39F/0x3A0), PPT Control/PPT (0x3A4/0x3A5) and BoostFmax. This rule flips the TDP Control OneOf default flag. Verified dry-run 1 hit on H13SSL-Nx 4.0, SIENAD8 10.06, TURIN2D24G 11.14; applied to H13SSL 4.0 with verify PASS (33,554,432 B, 4/4 AMD dirs Fletcher-32). From research/epyc-server-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // D10: multi-vendor (Supermicro / ASRock Rack / Tyan)
                requiredGuids: new[] { new Guid("2E1B8E61-9D16-466B-A802-3B1E92EA95EC") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                patchesText: """
                2E1B8E61-9D16-466B-A802-3B1E92EA95EC 10 P:0591................9f0310100001000907710100000109071900100000:0591................9f0310100001000907710110000109071900000000
                """),


            CreatePack(
                id: "asus-z890-ocmr-other-ceilings",
                name: "ASUS Z890 OCMR V3 ceilings (GT+SA 2000, VPP 2300, Memory Controller 2000, VNNAON 1600)",
                platform: "ASUS ROG MAXIMUS Z890 HERO 3503 / STRIX Z890-A 3503 / STRIX B860-F 3410: GT+SA 8/8/5 · VPP 5/5/5 · Memory Controller 5/5/4 · VNNAON 4/4/2 (4 rules, 22/22/22 hits); MSI/GB/ASRock: 0 (OCMR is ASUS-only)",
                description: "4 rules against the new LGA1851 OCMR V3 tail (default at +0x4C; patterns stop at step +0x38..+0x47). Raises the ASUS V3 record ceilings shipped in this pack: GT+SA 170000 -> 200000; DRAM VPP 213500 -> 230000; Memory Controller 180000 -> 200000; VNNAON 140000 -> 160000. Dry-run verified 22 hits (8 GT+SA + 5 VPP + 5 MC + 4 VNNAON), 4/4 rules on the Z890 HERO 3503 preset. The other V3 groups named in the old text are NOT in this pack: DRAM VDD/VDDQ 143500 -> 207000 and Core Override 172000 -> 200000 are shipped by asus-z890-ocmr-dram-2070 / asus-z890-ocmr-vcore-2000, and no P-core/E-core/Ring 170000 rule is shipped here (stale rule-count text corrected, D-PACK-2). From research/arrow-lake-lga1851-deep.md (rule file lga1851-verified-rules.txt).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS", // D10: OCMR V3 is ASUS-only
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                alsoRequiredGuids: new[] { Lga1851FspMarkerGuid }, // LGA1851 (Z890/B860) only
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:022800001098020070110100f4010000:02280000400d030070110100f4010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02280000fc410300f0490200f4010000:0228000070820300f0490200f4010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0228000020bf0200905f0100e8030000:02280000400d0300905f0100e8030000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02280000e0220200c82c0100e8030000:0228000000710200c82c0100e8030000
                """),


            CreatePack(
                id: "intel-server-pl12-ifr-cap",
                name: "Intel server (Whitley / Eagle Stream / Birch Stream): PL1 & PL2 IFR caps raised (Whitley 32767->65535 W; Eagle/Birch 4095->16383 W)",
                platform: "Super Micro X12SPA-TF 2.7, X13SWA-TF 2.7; ASRock Rack SPC621D8 1.53, SPC741D8-2L2T/BCM 11.04, GNRD8-2L2T 2.07, GNRAP2D24G-2L+ 1.15; Gigabyte MS33-AR1 R24: 2 hits (2/14 rules) each",
                description: "14 rules, 2 hits per board (one PL1 + one PL2). Raises the SocketSetup (6B6FD380) SocketPowerManagementConfig IFR Numeric caps: Whitley boards 0x7FFF -> 0xFFFF W; Eagle/Birch boards 0xFFF -> 0x3FFF W. These retail boards are Boot Guard VerifiedAndMeasured — do not flash; use runtime setup_var only on unlocked hardware. From research/server-intel-whitley-eaglestream.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // D10: multi-vendor (Supermicro / ASRock Rack / Gigabyte)
                requiredGuids: new[] { new Guid("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                excludeGuids: new[] { ClientPchPowerMgmtMarkerGuid, W790OcmrHiiMarkerGuid }, // veto X299/C422 (client PCH) and ASUS W790 (OCMR_SETTINGS HII, 0 hits)
                excludedPlatformHints: new[] { "W790" }, // Whitley/Eagle/Birch only; GB MS33-AR1 (verified, 2 hits) has "MS33" not "W790"
                patchesText: """
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07947C147D1447170600AF0110110000FF7F0100:07947C147D1447170600AF0110110000FFFF0100  # X12SPA-TF PL1 Power Limit (SocketPowerManagementConfig+0x1AF) max 32767->65535 W
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:0794841485144A170600B40110110000FF7F0100:0794841485144A170600B40110110000FFFF0100  # X12SPA-TF PL2 Power Limit (+0x1B4)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07948C118D116E1D0500AF0110110000FF7F0100:07948C118D116E1D0500AF0110110000FFFF0100  # SPC621D8 PL1 Power Limit (+0x1AF)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079494119511711D0500B40110110000FF7F0100:079494119511711D0500B40110110000FFFF0100  # SPC621D8 PL2 Power Limit (+0x1B4)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07948E13901319110500B10010110000FF0F0100:07948E13901319110500B10010110000FF3F0100  # X13SWA-TF PL1 Power Limit (+0xB1) max 4095->16383 W
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:0794951397131B110500B50010110000FF0F0100:0794951397131B110500B50010110000FF3F0100  # X13SWA-TF PL2 Power Limit (+0xB5)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07949D129E12DE440600410110110000FF0F0100:07949D129E12DE440600410110110000FF3F0100  # SPC741D8 PL1 Power Limit (+0x141)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:0794A412A512E0440600450110110000FF0F0100:0794A412A512E0440600450110110000FF3F0100  # SPC741D8 PL2 Power Limit (+0x145)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079462136313D43D0500410110110000FF0F0100:079462136313D43D0500410110110000FF3F0100  # GB MS33-AR1 PL1 Power Limit (+0x141)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079469136A13D63D0500450110110000FF0F0100:079469136A13D63D0500450110110000FF3F0100  # GB MS33-AR1 PL2 Power Limit (+0x145)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079463096409CD010600580010110000FF0F0100:079463096409CD010600580010110000FF3F0100  # GNRD8-2L2T PL1 Power Limit (+0x58) max 4095->16383 W
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:079469096A09CF0106005C0010110000FF0F0100:079469096A09CF0106005C0010110000FF3F0100  # GNRD8-2L2T PL2 Power Limit (+0x5C)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07946709680998010600580010110000FF0F0100:07946709680998010600580010110000FF3F0100  # GNRAP2D24G PL1 Power Limit (+0x58)
                6B6FD380-2C55-42C6-98BF-CBBC5A9AA666 10 P:07946D096E099A0106005C0010110000FF0F0100:07946D096E099A0106005C0010110000FF3F0100  # GNRAP2D24G PL2 Power Limit (+0x5C)
                """),

            CreatePack(
                id: "lenovo-thinkpad-t580-unlock",
                name: "Lenovo ThinkPad T580 1.44: Advanced menu + WWAN-whitelist patch (7 rules, 6 hits)",
                platform: "Lenovo ThinkPad T580 N1QET87W 1.44 (0AN2700.FL1): 6 hits, 6/7 rules matched — 32442D09 x1, 721C8B66 x1, 60C7BF59 GUI variant x1, LenovoWmaPolicyDxe 79E0EDD7 x3",
                description: "Same-byte UEFIPatch rules for the Lenovo Advanced-menu unlock (32442D09 / 721C8B66 / GUI module 60C7BF59 — 16-byte code patches, verified 6 hits on T580 1.44 per research/oem-systems-unlocks.md; the easier route is the zero-flash F1 Left-Ctrl+Left-Shift key combo) plus 3 whitelist code patches in LenovoWmaPolicyDxe. Apply only to a dump of the same BIOS version; expect 6 hits.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AllUefiFamilies,
                targetArch: CpuArch.Intel,
                vendorKeyword: "Lenovo", // D10: Lenovo .FL1 reports VendorHint "Lenovo/Phoenix"
                requiredGuids: new[] { new Guid("32442D09-1D11-4E27-8AAB-90FE6ACB0489"), new Guid("721C8B66-426C-4E86-8E99-3457C46AB0B9"), new Guid("79E0EDD7-9D1D-4F41-AE1A-F896169E5216") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                patchesText: """
                32442D09-1D11-4E27-8AAB-90FE6ACB0489 10 P:04320B483CC2E14ABB16A73FADDA475F:778B1D826D24964E8E103467D56AB1BA
                721C8B66-426C-4E86-8E99-3457C46AB0B9 10 P:04320B483CC2E14ABB16A73FADDA475F:778B1D826D24964E8E103467D56AB1BA
                32442D09-1D11-4E27-8AAB-90FE6ACB0489 10 P:60C7BF59823A5646B1E1D90A499AEA84:778B1D826D24964E8E103467D56AB1BA
                79E0EDD7-9D1D-4F41-AE1A-F896169E5216 10 P:0BC8394B040F8437020000:0BC8394B04E93802000000
                79E0EDD7-9D1D-4F41-AE1A-F896169E5216 10 P:C8390B7516:C8390B7500
                79E0EDD7-9D1D-4F41-AE1A-F896169E5216 10 P:83F802752A:83F8027500
                79E0EDD7-9D1D-4F41-AE1A-F896169E5216 10 P:ECA8047404:ECA804EB04
                """),

            CreatePack(
                id: "acer-an515-58-runtime-unlock",
                name: "Acer Nitro AN515-58 2.14: Insyde runtime-patch unlock rules (3 rules, 6 hits)",
                platform: "Acer Nitro 5 AN515-58 HH514x64 v2.14 (AN515-58_HH514x64.fd): 6 hits, 3/3 rules — derived from the vendor runtime-patch config (57 of 69 IFR-opcode unlock rules hit)",
                description: "The three runtime-patch rules Acer ships in its runtime-patch config for the AN515-58: two SuppressIf operator rewrites in SetupUtility (FE3542FE) and one GrayOutIf flip. From research/oem-systems-unlocks.md (runtime-patch importer idea).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AllUefiFamilies,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // D10: the Acer .fd reports VendorHint "Insyde" (no "Acer" token), so a vendor keyword would downgrade its own board to Possible; GUID gates it instead
                requiredGuids: new[] { new Guid("FE3542FE-C1D3-4EF8-657C-8048606FF670") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: false,
                patchesText: """
                FE3542FE-C1D3-4EF8-657C-8048606FF670 10 P:0A82120603000100:0A82470600000000
                FE3542FE-C1D3-4EF8-657C-8048606FF670 10 P:0A82140A2000020000000100:0A82470A0000000000000000
                FE3542FE-C1D3-4EF8-657C-8048606FF670 10 P:198246020591D3:198247020591D3
                """),

            CreatePack(
                id: "am4-strix-ocmr-dram-2155",
                name: "ASUS AM4 Strix: DRAM Voltage ceiling 1.35 -> 2.155 V (OCMR record)",
                platform: "ROG STRIX X570-E GAMING / X570-E GAMING WIFI II 5044, B550-E, B550-XE GAMING WIFI 3645, B550-F GAMING WIFI (II) 3645/3646: 2 hits each; 0 on Crosshair VIII Hero / Dark Hero (their wall is already 2.155 V)",
                description: "Raises the Strix AM4 OCMR DRAM Voltage record from 135000 uV (max 1.35 V, record 135000/120000/500/100000) to 215500 uV (2.155 V) — same as the Crosshair boards. Apply + verify PASS was tested on X570-E II. From research/asus-refresh-boards.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: true,
                requireXeonOrHedt: false,
                excludeGuids: new[] { Am5AodDxeMarkerGuid }, // AM4/X570 only: AM5 boards carry AodDxe 442BA91E
                requiredPlatformHints: new[] { "X570-E", "B550-E", "B550-F", "B550-XE" }, // only the verified Strix AM4 refresh boards (2 hits each); 0-1 hits elsewhere (QC2-010)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:580F0200C0D40100F4010000A0860100:CC490300C0D40100F4010000A0860100
                """),

            CreatePack(
                id: "asus-x299-vccio-2000",
                name: "ASUS X299 (all 10 boards incl. Encore/Omega): VCCIO ceiling 1.800 -> 2.000 V (both step variants)",
                platform: "Rampage VI Extreme / Encore 2201 / Omega 4401 / Apex 4401, Strix X299-E / II, PRIME X299-DELUXE / II, WS X299 SAGE / 10G: 1 hit per rule (step 500 uV on Rampage family, step 625 uV on the rest)",
                description: "Raises the X299 OCMR VCCIO record (180000 uV, min 90000) to 200000 uV via two step-specific rules. The X299 refresh boards did not raise any voltage ceiling vs 2018. From research/asus-x299-refresh-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0200000020BF0200905F0100F4010000A0860100:02000000400D0300905F0100F4010000A0860100
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0200000020BF0200905F010071020000A0860100:02000000400D0300905F010071020000A0860100
                """),

            CreatePack(
                id: "asus-x299-vccsa-2000",
                name: "ASUS X299 (all 10 boards): VCCSA ceiling 1.800 -> 2.000 V (1 hit on 8 boards, 2 hits on R6E/APEX)",
                platform: "X299 OCMR VCCSA record (180000 uV, min 70000): 1 hit on PRIME X299-DELUXE/II, Strix X299-E/II, WS X299 SAGE/10G, R6EE 2201 and R6E Omega 4401; 2 hits on Rampage VI Extreme 4401 and Rampage VI Apex 4401 (dry-run verified on all 10 ASUS X299 ROMs, 2026-12-27)",
                description: "Raises the X299 OCMR VCCSA record to 200000 uV. The hit count is 1 on eight of the ten verified boards and 2 on R6E 4401 / Apex 4401, so the pack intentionally carries no single ExpectedHits value (a fixed 1 refused the R6E/Apex boards it was verified on; QC2-011). From research/asus-x299-refresh-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0200000020BF020070110100F4010000A0860100:02000000400D030070110100F4010000A0860100
                """),

            CreatePack(
                id: "asus-x299-vccin-2900",
                name: "ASUS X299: VCCIN (VCCIO? record 2700 mV) ceiling 2.700 -> 2.900 V (3 hits)",
                platform: "X299 OCMR 2700 mV record, 0x320 step: 3 hits on every ASUS X299 board (R6E/Encore/Omega/Apex/Strix/PRIME/SAGE)",
                description: "Raises the 270000 uV X299 OCMR record (VCCIN/VCCIO 2.700 V) to 290000 uV (0x46C4? encoded 0x0B54). From research/asus-x299-refresh-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:020000008C0A0000200300000A000000E8030000:02000000540B0000200300000A000000E8030000
                """),

            CreatePack(
                id: "asus-x299-core-override-2100",
                name: "ASUS X299: Core Voltage Override ceiling 1.920 -> 2.100 V (main + 18 per-core mirrors, 40 hits)",
                platform: "All ASUS X299 boards (R6E, Encore 2201, Omega 4401, Apex, Strix X299-E/II, PRIME X299-DELUXE/II, WS SAGE/10G): 40 hits — the main record and per-core mirrors; expect exactly 40 per board",
                description: "Raises every Core Voltage Override OCMR record from 1920000? (encoded 0x0780 = 1920) to 0x0834 (2100 = 2.100 V) — the LN2-on help-text ceiling. Count must be 40 per ROM; a different count means a different BIOS build. From research/asus-x299-refresh-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02000000800700000100000001000000E8030000:02000000340800000100000001000000E8030000
                """),

            CreatePack(
                id: "asus-x299-vttddr-1400",
                name: "ASUS X299: VTTDDR ceiling 1.300 -> 1.400 V (2 hits)",
                platform: "All ASUS X299 boards: 2 hits on the 130000 uV VTTDDR record (step 0x271 = 625)",
                description: "Raises the VTTDDR OCMR record 130000 -> 140000 uV. From research/asus-x299-refresh-mods.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // X299/C422 client PCH; W790/C621 are server PCH (no PowerMgmtDxe)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02000000D0FB010050C3000071020000A0860100:02000000A0DE010050C3000071020000A0860100
                """),

            CreatePack(
                id: "wrx80-aod-cpu-1800",
                name: "WRX80 AMD Overclocking CPU Voltage 1550 -> 1800 mV (AodSetupDxe)",
                platform: "sWRX8: ASUS Pro WS WRX80E-SAGE SE WIFI 1901 (+II), Supermicro M12SWA-TF 2.4a, Gigabyte WRX80-SU8-IPMI F6, ASRock Rack WRX80D8-2T 11.16 (qid 0x0016, vs 0xF000, off 0x2A)",
                description: "AOD CPU Voltage numeric IFR max 1550 -> 1800 mV in AodSetupDxe A2702A3C. Verified dry-run 5/5 WRX80 boards (ASUS @+0x18925, SM 2x @+0x18EC5, GB @+0x18AA5, AR @+0x18EC5). From research/wrx80-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // D10: multi-vendor sWRX8 (ASUS / Supermicro / Gigabyte / ASRock Rack)
                requiredGuids: new[] { new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5 10 P:079A........160000F02A001012000000000E06000000000000:079A........160000F02A001012000000000807000000000000
                """),

            CreatePack(
                id: "wrx80-pbs-vrm-2000",
                name: "WRX80 AMD PBS Core Voltage VRM Override 1.69 -> 2.00 V (BBB77CB9)",
                platform: "sWRX8: ASUS Pro WS WRX80E-SAGE SE WIFI (1901) @+0x7E53, Supermicro M12SWA-TF x2 @+0x76E9, ASRock Rack WRX80D8-2T @+0x795F; Gigabyte WRX80-SU8-IPMI: numeric absent (0 hits)",
                description: "AMD PBS CoreVoltageVRMOverride Value (qid 0x000B, vs 0x0001, off 0x05) max 0x10F (1.69 V) -> 0x140 (2.00 V), 6.25 mV/LSB. The PBS OneOf 'Core Voltage VRM Override' must be enabled (this rule only raises the Value cap; the OneOf is conditionally suppressed by qid 0x000A: pattern 0A 82 12 06 0A 00 00 00). SMU/VRM accepts SVI3 VID codes. From research/wrx80-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // D10: multi-vendor sWRX8 (ASUS / Supermicro / ASRock Rack)
                requiredGuids: new[] { new Guid("BBB77CB9-762D-436C-AC40-8EE4901C3446") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                alsoRequiredGuids: new[] { new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5") }, // sWRX8 carries AodSetupDxe; EPYC SP3 has no AOD
                patchesText: """
                BBB77CB9-762D-436C-AC40-8EE4901C3446 10 P:0794........0B00010005001011F7000F010000:0794........0B00010005001011F70040010000
                """),

            CreatePack(
                id: "asus-w790-dram-2070",
                name: "ASUS W790 (V3 OCMR tail) DRAM VDD/VDDQ 1.435 -> 2.070 V",
                platform: "ASUS Pro WS W790E-SAGE SE 2003 (2 hits @+0x30FF0/+0x31058), Pro WS W790-ACE 2003 (2 hits @+0x309D0/+0x30A38); 0 on X299/C422 (V1 tail)",
                description: "W790 uses the NEW OCMR record tail (flags 0x2802/0x2804, default at +0x4C; X299/TRX40/WRX80/WRX90 keep default at +0x48). Raises the two DRAM VDD/VDDQ OCMR records 143500 (1.435 V) -> 207000 (2.070 V). Menu ceiling only: W790 has no LGA1700-style clamp. From research/hedt-ws-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                excludeGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // veto X299/C422 (client PCH); W790 has no PowerMgmtDxe
                requiredPlatformHints: new[] { "W790" }, // ASUS Pro WS W790E-SAGE SE / W790-ACE only (QC2-010)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:022800008c30020080380100f4010000:022800009828030080380100f4010000
                """),

            CreatePack(
                id: "asus-w790-vcore-2000",
                name: "ASUS W790 (V3 OCMR tail) Core Override 1.700 -> 2.000 V (62 per-core records)",
                platform: "ASUS Pro WS W790E-SAGE SE 2003 and Pro WS W790-ACE 2003: 62 hits each (@+0x30AA8/+0x31A18/+0x31BB8 ...); 0 on X299/C422",
                description: "Raises every per-core Core Override OCMR record on the V3 tail from 170000 (1.700 V) to 200000 (2.000 V). 62 mirrors per ROM (one per core) — expect exactly 62 hits per W790E/W790-ACE ROM; a different count means a different BIOS build. From research/hedt-ws-modding.md.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                excludeGuids: new[] { ClientPchPowerMgmtMarkerGuid }, // veto X299/C422 (client PCH); W790 has no PowerMgmtDxe
                requiredPlatformHints: new[] { "W790" }, // ASUS Pro WS W790E-SAGE SE / W790-ACE only (QC2-010)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:022800001098020060ea000064000000:02280000400d030060ea000064000000
                """),

            CreatePack(
                id: "hedt-wrx90-trx50-soc-1800",
                name: "WRX90 / TRX50 SoC Voltage 1300 -> 1800 mV (AodDxe, AM5-style)",
                platform: "ASUS Pro WS WRX90E-SAGE SE 1405 / Pro WS TRX50-SAGE WIFI 1405 (AodDxe 442BA91E, qid 0x0078, vsid 0xF003, off 0x209)",
                description: "sTR5 AOD SoC Voltage numeric 0..1300 mV step 5 -> 1800 mV (the LN2 twin 0x0079 is 2500).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........780003F009021012000000001405000005000000:079A........780003F009021012000000000807000005000000
                """),

            CreatePack(
                id: "hedt-trx40-vsoc-1800",
                name: "ASUS TRX40 / WRX80 VDDSOC Voltage Override 1.500 -> 1.800 V (OCMR record)",
                platform: "ASUS TRX40 (Zenith II / Alpha / STRIX TRX40-E) + WRX80E-SAGE (OCMR varstore c05fba7d)",
                description: "OCMR record: max 150000 (1.5 V) -> 180000 (0x2BF20 = 20 BF 02 00); min 75000, step 625, default 100000.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02000000F0490200F824010071020000A0860100:0200000020BF0200F824010071020000A0860100
                """),

            CreatePack(
                id: "hedt-trx40-vddg-2000",
                name: "ASUS TRX40 VDDG CCD / IOD ceiling 1800 -> 2000 mV (2 OCMR records)",
                platform: "ASUS TRX40 (Zenith II / Alpha / STRIX TRX40-E)",
                description: "OCMR records f38=4: max 1800 (08 07 00 00) -> 2000 (D0 07 00 00); min 700, step 1, default 1000.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0400000008070000BC02000001000000E8030000:04000000D0070000BC02000001000000E8030000
                """),

            CreatePack(
                id: "hedt-trx40-dram-2250",
                name: "ASUS TRX40 DRAM AB / CD 2.150 -> 2.250 V (3 OCMR records)",
                platform: "ASUS TRX40 (Zenith II / Alpha / STRIX TRX40-E)",
                description: "OCMR record max 0x347D8 (215000) -> 0x36EE8 (225000); min 50000, step 1000, default 100000.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02000000D847030050C30000E8030000A0860100:02000000E86E030050C30000E8030000A0860100
                """),

            CreatePack(
                id: "hedt-wrx80-dram-2100",
                name: "ASUS WRX80 DRAM ABCD / EFGH 2.000 -> 2.100 V (2 OCMR records)",
                platform: "ASUS Pro WS WRX80E-SAGE SE WIFI 1901",
                description: "OCMR record max 0x30D40 (200000) -> 0x33450 (210000); min 50000, step 1000, default 100000.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                requireXeonOrHedt: true,
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02000000400D030050C30000E8030000A0860100:020000005034030050C30000E8030000A0860100
                """),

            CreatePack(
                id: "intel-z390-dram-ifr-ceiling",
                name: "ASRock Z390 DRAM/VCCIO/VCCSA IFR ceiling 1.55 V -> 2.0 V",
                platform: "ASRock Z390 (Z39PG4 4.30 verified; Phantom Gaming 4-class IFR layout)",
                description: "Raises the ASRock Z390 DDR4 voltage ceilings coded in the Setup IFR: DRAM Voltage 1550 -> 2000 mV (step 50), VCCIO 1200 -> 2000 mV, VCCSA 1300 -> 2000 mV (max u16 0E06/0B04/1405 -> D007). Board-specific: the 4 rules match the ASRock Z390 Phantom Gaming 4 4.30 Setup PE32 - run --dry-run on another model first. VCCIO/VCCSA above ~1.35 V can damage the CPU memory controller; bench only.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASRock",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # ASRock Z390 Phantom Gaming 4 4.30 (Setup 899407D7 PE32) - Numeric question {prompt id varid min max ...}
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0794741B751B1A2B01001F13141100000E0632005B070000010000:0794741B751B1A2B01001F1314110000D00732005B070000010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0794741B751B1F2B01001F13141100000E0632005B070000010000:0794741B751B1F2B01001F1314110000D00732005B070000010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0794781B7C1B172B0100171314110000B0040A005B070000010000:0794781B7C1B172B0100171314110000D0070A005B070000010000
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:07947A1B7D1B182B010019131411000014050A005B070000010000:07947A1B7D1B182B0100191314110000D0070A005B070000010000
                """),

            CreatePack(
                id: "intel-z370-128gb-cap",
                name: "Intel Z170/Z270 128 GB DRAM cap (SiInitPreMem 0x8000 -> 0x10000)",
                platform: "Intel Z170/Z270 (SiInitPreMem A8499E65 TE section; verified Z270 Maximus IX Hero 1301)",
                description: "128 GB memory cap patch (Win-RAID 33716): SiInitPreMem cmp eax,0x8000 'C7 86 67 25 00 00 00 80 00 00' becomes ... 00 00 01 00, lifting the MRC memory-size limit from 64 GB to 128 GB. Patches both FV copies (TE section 0x12). Z390 boards already carry 0x10000 (rule matches nothing there). Caveats: disable Above 4GB MMIO BIOS assignment, ME HAP required, may hit PCIe resource errors.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("A8499E65-A6F6-48B0-96DB-45C266030D83") },
                excludeXeonOrHedt: false,
                patchesText: """
                # SiInitPreMem (MRC) is a TE image: section type 0x12, not 0x10
                A8499E65-A6F6-48B0-96DB-45C266030D83 12 P:C7866725000000800000:C7866725000000000100
                """),

            CreatePack(
                id: "asus-am5-aod-soc-unlock",
                name: "ASUS AM5 AOD VDD Misc / SoC numeric ceiling 1.3 V -> 1.5 V (AodDxe IFR numeric)",
                platform: "ASUS AM5 (B850/B650/X670/X870) with AodDxe",
                description: "Raises the AodDxe IFR numeric maximum at AOD_SETUP+0x18B (prompt 0x17B = VDD Misc Voltage on ASUS AM5, the 1300/2500 LN2 pair) from 1300 mV (0x0514) to 1500 mV (0x05DC); rule 2 also lifts a u16 SoC numeric. NOTE: the true SoC Voltage numeric (+0x189, prompt 0x175) is already 0..2800 mV on ASUS; see notes §39.1. Menu-level only: AGESA/SVI3 clamps remain; bench-only, can degrade X3D CPUs.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                patchesText: """
                # AodDxe IFR: SoC Voltage numeric max 1300 mV (0x0514) -> 1500 mV (0x05DC)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A6A016B01DB0001F08B011012000000001405000005000000:079A6A016B01DB0001F08B01101200000000DC05000005000000
                # AodDxe IFR: SoC Voltage numeric (u16 twin) 1300 -> 1500 mV
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079465016601281001F088011411000014050500:079465016601281001F0880114110000DC050500
                """),

            CreatePack(
                id: "asus-am5-soc-offset-unlock",
                name: "ASUS X670E Crosshair GENE 2204 - non-LN2 SoC offset unlock",
                platform: "ASUS ROG Crosshair X670E GENE, BIOS 2204 (board/BIOS specific)",
                description: "Unconditionally unlocks the AMD Overclocking 'SoC Voltage' offset mode and allows a positive VSOC offset without LN2 mode. Taken from a public 2204 patch ('coffee', overclock.net #19257) - the author warns it is board/BIOS specific; dry-run preview first.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Am5AodDxeMarkerGuid }, // AM5 only (X670E GENE 2204)
                patchesText: """
                # AmiSetup IFR: unconditionally unlock SoC Voltage offset mode
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A821286D60304001206D8030200150229020907E60A00000229022902:0907E60A0000020A821286D60304001206D80302001502290229022902
                # AmiSetup IFR: unlock positive VSOC offset
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0A821286D60304001206D8030200150229020A8212869C2B0200170229020591FC0AFD0A2F002600220210100001000907EC0A0000010A821206D70300000907EB0A100000290229021C90FE0AFF0A9E2B2600550E1400140029020A8246020794FE0AFF0A30002600230200110000FFFF01005B0700000100002902290229022902:0A8212869C2B0200170229020591FC0AFD0A2F002600220210100001000907EC0A0000010907EB0A1000000A821206D7030000290229021C90FE0AFF0A9E2B2600550E1400140029020A8246020794FE0AFF0A30002600230200110000FFFF01005B0700000100002902290229020A821286D60304001206D8030200150229022902
                """),

            CreatePack(
                id: "legacy-ami8-x58-mc-cfg-unlock",
                name: "AMIBIOS8 X58: Memory Configuration (MC_CFG) page unlock — NOP the gate call in module 0x1B",
                platform: "ASUS Rampage III Extreme 1502 and Rampage III Black Edition 0602 (1 hit each @+0xC2F6 / +0xD16D); 0 on Rampage II Extreme; other AMIBIOS8 builds: verify count = 1",
                description: "In AMIBIOS8 module 0x1B the Memory Configuration page is gated by `75 03 E8 1E 00 C3`; replacing with `75 03 90 90 90 C3` NOPs the call and exposes the page. Note: cfg bit 7 (0x81/82/83) is NOT a hidden flag on these ROMs — do not use the old 010106B71681 pattern. From research/mined-legacy-unlocks.md §2.",
                risk: SecuritySeverity.Warning,
                targetFamilies: LegacyAmiBios8Only,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                MOD:1B P:7503E81E00C3:7503909090C3
                """),

            CreatePack(
                id: "legacy-ami8-x58-uclk-unlock",
                name: "AMIBIOS8 X58: UCLK multiplier unlock (force 1/1 FSB straps in module 0x1B)",
                platform: "Stock ASUS Rampage III Extreme 1502 and Rampage III Black Edition 0602: 4 hits (2 per pattern); 0 on already-modded ROMs",
                description: "Two pattern rules flip the UCLK multiplier cap bytes inside AMIBIOS8 module 0x1B: B3 04 F6 E3 2C 03 -> B3 01 … and B3 03 F6 E3 2C 05 -> B3 01 …, exposing the higher Uncore multipliers. From research/mined-legacy-unlocks.md §3 (gasseluk/community mod turned into byte rules).",
                risk: SecuritySeverity.Danger,
                targetFamilies: LegacyAmiBios8Only,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                MOD:1B P:B304F6E32C03:B301F6E32C03
                MOD:1B P:B303F6E32C05:B301F6E32C05
                """),

            CreatePack(
                id: "legacy-ami8-x58-trfc-lut-511",
                name: "AMIBIOS8 X58: tRFC enum ceiling 30 -> 511 in Memory Init module 0x55",
                platform: "ASUS X58 AMIBIOS8 with an AMIEBBLK module 0x55 (Rampage III Extreme 1502: 1 hit @0x1DA9EE; Rampage III Black Edition 0602: 1 hit @0x1DA9C9; P6T Deluxe V2 1202: 1 hit @0x1DA7AF); 0 on already-modded ROMs",
                description: "Patches the 15-entry tRFC enum lookup prologue of the Memory Init PE32 (module 0x55, active AMIEBBLK copy): `mov word [ebp-0x2C], 0x1E` (the '30 DRAM Clocks' option) becomes 0x1FF (511). The rule targets MOD:55, which only resolves inside AMIEBBLK; when a board carries an earlier duplicate AMIEBBLK copy (Rampage III Extreme @0x20018 + 0x1C0018, P6T/Sabertooth @0x10018 + 0x1C0018) only the active copy closest to the BootBlock is patched, so already-modded ROMs report 0 hits. Verify memory stability after flashing. From research/mined-legacy-unlocks.md §3.4.",
                risk: SecuritySeverity.Warning,
                targetFamilies: LegacyAmiBios8Only,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                MOD:55 P:66C745D41E00:66C745D4FF01
                """),

            CreatePack(
                id: "legacy-ami8-x58-uclk-check-bypass",
                name: "AMIBIOS8 X58: UCLK range-check bypass (2 sites in Memory Init module 0x55)",
                platform: "ASUS X58 AMIBIOS8 with an AMIEBBLK module 0x55 (Rampage III Extreme 1502: 2 hits @0x1C8F66 + 0x1C9002; Rampage III Black Edition 0602: 2 hits @0x1C8F41 + 0x1C8FDD); 0 on already-modded ROMs",
                description: "Bypasses the two UCLK range checks of the Memory Init PE32 (module 0x55, active AMIEBBLK copy): `cmp ecx,eax; jle +0x23` (3B C8 7E 23) and `cmp ecx,edx; jle +0x1F` (3B CA 7E 1F) become `cmp eax,eax; jle …` (39 C0 7E …), so the up-adjust branch is always taken and the higher Uncore multipliers stay reachable. Pairs with legacy-ami8-x58-uclk-unlock (module 0x1B). Benchmark on hardware before trusting it: uncore above the stock strap can be unstable. From research/mined-legacy-unlocks.md §3.4.",
                risk: SecuritySeverity.Warning,
                targetFamilies: LegacyAmiBios8Only,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                MOD:55 P:3BC87E23:39C07E23
                MOD:55 P:3BCA7E1F:39C07E1F
                """),

            CreatePack(
                id: "rebar-uefi",
                name: "ReBarUEFI Core Firmware Patches",
                platform: "Intel 2nd–9th Gen & Legacy UEFI",
                description: "Removes <4GB / <16GB BAR limits in PciBus/PciHostBridge, expands Haswell/Broadwell NBPEI CPU physical address bits (36->39), and removes NvramSmi ReBarState write whitelist.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AllUefiFamilies,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                # NBPEI: Expand EFI_HOB_TYPE_CPU SizeOfMemorySpace 36-bit (0x24) -> 39-bit (0x27) on Haswell/Broadwell
                79AA6086-035A-4AD9-A89A-A6D5AA27F0E2 10 P:C64424..24:C64424..27
                # PciBus: Prevent 64-bit BAR downgrade to 32-bit (<16GB limit)
                3C1DE39F-D207-408A-AACC-731CFB7F1DD7 10 P:483D0000000004000000:483D0000000080000000
                # PciHostBridge: Expand 4GB MMIO limit check
                8D6756B9-E55E-4D6A-A3A5-5E4D72DDF772 10 P:48B8FFFFFFFF00000000:48B8FFFFFFFF0F000000
                # NvramSmiDxe: Bypass ReBarState NVRAM write filter
                54B070F3-9EB8-47CC-ADAF-39029C853CBB 10 P:75..48B80500000000000080:EB..48B80500000000000080
                """),

            CreatePack(
                id: "cfg-lock-msr-e2",
                name: "MSR 0xE2 / 0x1AA CFG Lock Binary Unlock",
                platform: "Intel Sandy Bridge – Skylake-X / C620 / X299",
                description: "Clears bit 15 (0x8000) lock write to MSR 0xE2 inside PowerMgmtDxe, PowerManagement, PpmInitialize, and SiInit.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AllUefiFamilies,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: Array.Empty<Guid>(),
                excludeXeonOrHedt: false,
                patchesText: """
                # PowerMgmtDxe (Haswell / Haswell-E): clear MSR 0xE2 lock bit 15 (0x8000)
                F7731B4C-58A2-4DF4-8980-5645D39ECE58 10 P:B9E20000000F320D00800000:B9E20000000F320D00000000
                # PowerManagement (Sandy / Ivy Bridge): clear MSR 0xE2 lock bit 15
                8C783970-F02A-4A4D-AF09-8797A51EEC8D 10 P:B9E20000000F320D00800000:B9E20000000F320D00000000
                # PpmInitialize (Broadwell-E / Skylake-X / X299 / C620): clear MSR 0xE2 lock bit 15
                3FFCAE95-23CF-4967-94F5-16352F68E43B 10 P:B9E20000000F320D00800000:B9E20000000F320D00000000
                # SiInit (Skylake / Kaby Lake PE32 & TE): clear MSR 0xE2 lock bit 15
                299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9 10 P:B9E20000000F320D00800000:B9E20000000F320D00000000
                299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9 12 P:B9E20000000F320D00800000:B9E20000000F320D00000000
                # patches.txt-style variants: skip the MSR 0xE2 lock write instead of clearing the mask
                F7731B4C-58A2-4DF4-8980-5645D39ECE58 10 P:75080FBAE80F89442430:EB080FBAE80F89442430
                F7731B4C-58A2-4DF4-8980-5645D39ECE58 10 P:0FBA6C24380F:0FBA7424380F
                8C783970-F02A-4A4D-AF09-8797A51EEC8D 10 P:75080FBAE80F89442430:EB080FBAE80F89442430
                8C783970-F02A-4A4D-AF09-8797A51EEC8D 10 P:0FBA6C24380F:0FBA7424380F
                """),

            CreatePack(
                id: "gigabyte-bdr-bypass",
                name: "Gigabyte $BDR 'Invalid BIOS Image' Bypass",
                platform: "Gigabyte / AORUS UEFI",
                description: "Disables Gigabyte BiosDataRecord ($BDR + 0x63 == 0x01 -> 0x02) volume integrity flash block in FFS 56E14F88-234B-4C34-B204-299670447247.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AllUefiFamilies,
                targetArch: null,
                vendorKeyword: null, // Strictly gated by Gigabyte's unique $BDR FFS GUID!
                requiredGuids: new[] { new Guid("56E14F88-234B-4C34-B204-299670447247") },
                excludeXeonOrHedt: false,
                patchesText: """
                # Gigabyte BiosDataRecord ($BDR): disable volume verification byte at +0x63 (01 -> 02)
                56E14F88-234B-4C34-B204-299670447247 19 O:63:02
                """),

            CreatePack(
                id: "asus-c6h-vrm",
                name: "ASUS Crosshair VI Hero VRM 800 kHz Unlock",
                platform: "ASUS AM4 Crosshair VI Hero",
                description: "Raises CPU Voltage Frequency Numeric Max from 500 kHz (0x01F4) to 800 kHz (0x0320) in Setup IFR.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # Lift CPU Voltage Frequency Numeric Max 500kHz (F4 01) -> 800kHz (20 03)
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:079419041A04F6011F003E0610112C01F4013200:079419041A04F6011F003E0610112C0120033200
                """),

            CreatePack(
                id: "skl-to-cfl-smm-cpuid",
                name: "Skylake -> Coffee Lake PiSmmCpuDxeSmm CPUID Spoof",
                platform: "Intel 100/200-Series LGA1151 (SMM CPUID Fix)",
                description: "Replaces unused Skylake-U entry 0x000406E0 with Coffee Lake 0x000906E0 (1-byte change: 04 -> 09) in PiSmmCpuDxeSmm to fix POST code 62 SMM hang.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AllUefiFamilies,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014") },
                excludeXeonOrHedt: true,
                patchesText: """
                # PiSmmCpuDxeSmm (A3FF0EF5-0C28-42F5-B544-8C7DE1E80014): 0x000406E0 -> 0x000906E0 before 0x000506E0
                A3FF0EF5-0C28-42F5-B544-8C7DE1E80014 10 P:E0060400E0060500:E0060900E0060500
                """),

            CreatePack(
                id: "am5-vddmisc-1300-2500",
                name: "AM5 AOD VDD Misc (SoC) numeric ceiling 1300 -> 2500 mV (AodDxe 442BA91E)",
                platform: "ASUS / ASRock / Gigabyte AM5 with AodDxe 442BA91E (B650/X670/B850/X870/A620; hits verified on TUF B850-PLUS 1816, GENE X670E, PRIME A620M-K 4016, ASRock B650M Pro RS 4.70, GB X670E AORUS MASTER F35)",
                description: "Raises the AOD 'VDD Misc Voltage' numeric (AOD_SETUP+0x18B, the 1300/2500 LN2 pair; prompt 0x17B ASUS / 0x17A ASRock) IFR max 1300 (14 05 00 00) -> 2500 (C4 09 00 00) mV via three wildcarded rules keyed on qid E3/DB/DC + varinfo 0x018B. The GB F35 hits are its two SoC Voltage numerics (0..1300, step 5). See notes 39.1 for the SoC-vs-VDD-Misc correction.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                patchesText: """
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........E30001F08B011012000000001405000005000000:079A........E30001F08B01101200000000C409000005000000
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........DB0001F08B011012000000001405000005000000:079A........DB0001F08B01101200000000C409000005000000
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........DC0001F08B011012000000001405000005000000:079A........DC0001F08B01101200000000C409000005000000
                # 2025-26 builds: GB X870E F13 q0xE4/E5, MSI X870E/B850 q0xE6 (q0xE7 twin already 2500)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........E40001F08B011012000000001405000005000000:079A........E40001F08B01101200000000C409000005000000
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........E50001F08B011012000000001405000005000000:079A........E50001F08B01101200000000C409000005000000
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........E60001F08B011012000000001405000005000000:079A........E60001F08B01101200000000C409000005000000
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:079A........E70001F08B011012000000001405000005000000:079A........E70001F08B01101200000000C409000005000000
                """),

            CreatePack(
                id: "asus-am5-ocmr-vsoc-1500",
                name: "ASUS AM5 OCMR VDDSOC Voltage Override max 1300 -> 1500 mV",
                platform: "ASUS AM5 B850/X670/X870/A620 (verified: 1 hit TUF B850-PLUS 1816 & PRIME A620M-K 4016; 4 hits X670E HERO 4104 / X870E HERO 2604)",
                description: "OCMR record tail (max,min,step,default u32 LE): 130000/80000/500/100000 or 130000/62500/500/100000 -> max 150000 (20 4A 02 00 = 1.5 V). NOTE: the AM5 report printed 50 C3 01 00 for 150000 - wrong arithmetic (0x1C350 = 115536); correct 150000 = 0x24A20. Two rules (one per min layout). Matches 1-4 records per ROM; AGESA/PMFW may still clamp the SVI3 target.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Am5AodDxeMarkerGuid }, // AM5 only: same OCMR record shape on AM4/X570/WRX80 (0 hits there)
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:D0FB010080380100F4010000A0860100:204A020080380100F4010000A0860100
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:D0FB010024F40000F4010000A0860100:204A020024F40000F4010000A0860100
                """),

            CreatePack(
                id: "asus-vcore-ocmr-2700",
                name: "ASUS OCMR record: CPU Core Voltage Override max 1700 -> 2700 mV (bench-only)",
                platform: "ASUS Z390 M11G 2203 (rule 1) and ROG STRIX Z490-H 2301 (rule 2); same 0x68-byte OCMR record table on Z270-Z590 (add per-board rules)",
                description: "ASUS Aptio V 'string' voltage ceilings live in 0x68-byte OCMR records in Setup PE32 .data (max@+0x3C, min@+0x40, step@+0x44). Rule 1 rewrites M11G's qid 0x29BB record max 1700 (A4 06 00 00) -> 2700 (8C 0A 00 00); rule 2 does the same for Strix Z490-H qid 0x2BFD. Dry-run verified 1/2 on M11G CAP. 2.7 V Vcore is LN2/bench-only - Danger.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                patchesText: """
                # M11G Z390 2203: qid 0x29BB record @0x52FD0, max 1700 -> 2700
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:bb29000074b8a3a336768241ba1ef52c584494e300000000407405000000000069030000000000006703000000000000a32e00000000000002000000a4060000:bb29000074b8a3a336768241ba1ef52c584494e300000000407405000000000069030000000000006703000000000000a32e000000000000020000008c0a0000
                # Strix Z490-H 2301: qid 0x2BFD record @0x400D0, max 1700 -> 2700
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:fd2b000074b8a3a336768241ba1ef52c584494e300000000a07d040000000000a3090000000000008e000000000000009b3900000000000002000000a4060000:fd2b000074b8a3a336768241ba1ef52c584494e300000000a07d040000000000a3090000000000008e000000000000009b39000000000000020000008c0a0000
                """),

            CreatePack(
                id: "intel-lga1851-ddr5-clamp-2070",
                name: "Intel LGA1851 DDR5 clamp 1435 -> 2070 mV (SiInitPreMemFsp 5B7CC220)",
                platform: "ASUS Z890/B860 (Z890 HERO 2 hits, B860-F 2, STRIX Z890-A 2) + GB Z890 MASTER (2) - Core Ultra 200S FSP-M PEIM 5B7CC220-E183-481C-87F4-27A92D8DB88F. MSI/ASRock Z890 FSPs: 0 hits",
                description: "LGA1851 replaced the LGA1700 memory PEIM D9117BD7 with 5B7CC220-E183-481C-87F4-27A92D8DB88F (same 1.435 V DDR5 clamp: mov edx,0x59B / 800 mV min). Rule rewrites BA 9B 05 00 00 -> BA 16 08 00 00 (2070 mV) in both copies. The 'high' tier branch keeps 2000 mV (BE D0 07 00 00 / 6A 0A).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null,
                requiredGuids: new[] { new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F") },
                excludeXeonOrHedt: false,
                patchesText: """
                # LGA1851 SiInitPreMemFsp (TE section 0x12): mov edx, 0x59B (1435) -> 0x816 (2070)
                5B7CC220-E183-481C-87F4-27A92D8DB88F 12 P:BA9B050000:BA16080000
                """),

            CreatePack(
                id: "asus-z890-ocmr-dram-2070",
                name: "ASUS Z890 OCMR DRAM VDD/VDDQ records 1435 -> 2070 mV (20 records)",
                platform: "ASUS Z890 HERO 2001 (Z890 OCMR layout: stride 0x68, flags +0x38 = 0x2802, MAX +0x3C, MIN +0x40, STEP +0x44, +0x48 = 1, default +0x4C, tail FFx4)",
                description: "ASUS Z890 DRAM VDD/VDDQ records are 143500/80000/500 (0x0228/0x30 8C/0x80 38/0x01F4) -> 207000/80000/1000 (0x0328/0x28 98/0x80 38/0x03E8). Rule matches the 16-byte tail: qid-high 02280000 | max 8C300200 | min 80380100 | step F4010000. Dry-run: 20 hits on ASUS Z890 HERO (every 143500/500 record).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Lga1851FspMarkerGuid }, // LGA1851 (Z890/B860) only; 0 hits on Z170-Z790/X299/W790/C621 OCMR tables
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:022800008c30020080380100f4010000:022800009828030080380100e8030000
                """),

            CreatePack(
                id: "asus-z890-ocmr-vcore-2000",
                name: "ASUS Z890 OCMR CPU Core Voltage Override 1720 -> 2000 mV (3 records)",
                platform: "ASUS Z890 HERO 2001 (/Core Override / Boot / Reset copies); LGA1700 was 155000/80000/500, Z890 is 172000/90000/500 (qid 0x2E69 @0x53C50)",
                description: "OCMR record tail 02280000 | e09f0200 (172000) | 905f0100 (90000) | f4010000 (500) -> max 0328/40 0D (=200000, 0x030D40). Dry-run: 3 hits on ASUS Z890 HERO (@ +0x53C88, +0x53D58, +0x53DC0).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Lga1851FspMarkerGuid }, // LGA1851 (Z890/B860) only
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:02280000e09f0200905f0100f4010000:02280000400d0300905f0100f4010000
                """),

            CreatePack(
                id: "asus-intel-training-ifr-defaults",
                name: "ASUS Z490–Z890: Memory-Training optional defaults flipped in Setup IFR (SenseAmp / Margin Check / Retrain Margin / Relaxed JEDEC / Long FlyBy / DCC)",
                platform: "Build-specific windows: ROG MAXIMUS XII HERO 3401 (3 hits), XIII HERO 2501 (1), Z690 HERO 4701 (2), Z790 HERO 3301 (1), Z890 HERO (2) — other builds: 0 hits by design (qids are build-specific)",
                description: "Flips the IFR default flag (option opcode 09 07 <sid> <flags> <val>; 0x30/0x10 = default) of selected 'Memory Training Algorithms' OneOf items inside the AMI Setup PE32: Z490 M12 Hero: Relaxed JEDEC Reset during Late Command Training -> Enabled, Long FlyBy Mode -> Enabled, Duty Cycle Correction -> Enabled; Z590 M13 Hero: SenseAmp Offset Training -> Disabled; Z690/Z790 Hero: Margin Check Limit -> Both, Retrain Margin Check -> Enabled; Z890 Hero: SenseAmp Offset Training -> Disabled, Margin Check Limit -> Both. From research/z-training-re.md §10 (single-rank OC preset ingredients). No relocation; same-size 1-byte edits inside the Setup module.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21") },
                excludeXeonOrHedt: false,
                // QC2-010: Intel-only any-of family marker gate that cannot be skipped (the 899407D7 Setup GUID exists
                // on every ASUS AM4 board too, and PiSmmCpuDxeSmm A3FF0EF5 is an AMI-generic module carried by AM4).
                // Z490–Z790 carry Client-PCH PowerMgmtDxe, Z890 carries the LGA1851 FSP.
                anyRequiredGuids: new[] { ClientPchPowerMgmtMarkerGuid, Lga1851FspMarkerGuid, SiInitPreMemMarkerGuid, SiInitMarkerGuid },
                patchesText: """
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0591C809C809770904002702101000010009070400000000090703003000012902:0591C809C809770904002702101000010009070400300000090703000000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0591150A160ABE090400C1021010000300090704000000000907170A3000010907180A0000020907190A0000032902:0591150A160ABE090400C1021010000300090704000000000907170A0000010907180A0000020907190A3000032902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0591AC09AD091C07040012041010000300090704003000000907AE090000010907AF090000020907B0090000032902:0591AC09AD091C07040012041010000300090704000000000907AE090000010907AF090000020907B0093000032902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:05918C098C09210704001F02101000010009070400300000090703000000012902:05918C098C09210704001F02101000010009070400000000090703003000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:05910607070765060600BF01101000010009070400000000090703003000012902:05910607070765060600BF01101000010009070400300000090703000000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0591422A432A17051600DC0110100002000907060030000209070400000000090703000000012902:0591422A432A17051600DC0110100002000907060000000209070400000000090703003000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:0591402A412A16051600DB0110100002000907060030000209070400000000090703000000012902:0591402A412A16051600DB0110100002000907060000000209070400000000090703003000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:05919606960644051600D80110100002000907060030000209070400000000090703000000012902:05919606960644051600D80110100002000907060000000209070400000000090703003000012902
                899407D7-99FE-43D8-9A21-79EC328CAC21 10 P:059191099109190704001F02101000010009070400300000090703000000012902:059191099109190704001F02101000010009070400000000090703003000012902
                """),

            CreatePack(
                id: "am5-aod-ddr5-nitro-training",
                name: "AM5 AOD DDR5 Nitro / Robust full-retrain defaults (7 IFR default flags, 7 hits)",
                platform: "AMD AM5 boards with AodDxe 442BA91E (AOD_SETUP): ASRock X870E Taichi 4.60, GB X870E ELITE, MSI X870E CARBON, MSI B850 TOMAHAWK, ASUS TUF B850M-PLUS WIFI 1816 — 7 hits each; 0 on Raptor-Lake AodSetupRpl builds (different qids 0x20-0x27)",
                description: "Flips the AMD Overclocking (AOD) DDR5 training OneOf defaults out of Auto=255 into the community 'full retrain' profile: DDR5 Nitro Mode -> Enable, Robust -> Enable, Nitro Rx/Tx Burst Length -> 8x, Nitro RX/TX DFE Taps -> 4, Power Down Enable -> Disabled (7 rules, one per question; 7 hits per verified ROM). Rules only move the IFR OneOfOption default flag 0x10 — length-preserving, no gate rewrite, no varstore layout change. Defaults take effect on a NVRAM clear / first boot; longer memory training and higher idle power, no voltage change. Bench/tuning candidate: expect exactly 7 hits per board; a different count means a different AOD build. Report source: research/memory-oc-amd-deep.md §5.1.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // multi-vendor AM5 (ASUS / ASRock / MSI / Gigabyte)
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                patchesText: """
                # AodDxe 442BA91E IFR OneOfOption default flag (0x10) moved from Auto=255 to the tuning option.
                # DDR5 Nitro Mode q0x001C @+0x1BD (Auto=255 -> Enable=1)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........1C00....BD01101000FF000907....1000FF0907....000001:0591........1C00....BD01101000FF000907....0000FF0907....100001
                # Robust q0x001D @+0x1BE (Auto=255 -> Enable=1)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........1D00....BE01101000FF000907....1000FF0907....000001:0591........1D00....BE01101000FF000907....0000FF0907....100001
                # Nitro Rx Burst Length q0x0021 @+0x1C2 (Auto=255 -> 8x=3)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........2100....C201101000FF000907....1000FF0907....0000000907....0000010907....0000020907....000003:0591........2100....C201101000FF000907....0000FF0907....0000000907....0000010907....0000020907....100003
                # Nitro Tx Burst Length q0x0022 @+0x1C3 (Auto=255 -> 8x=3)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........2200....C301101000FF000907....1000FF0907....0000000907....0000010907....0000020907....000003:0591........2200....C301101000FF000907....0000FF0907....0000000907....0000010907....0000020907....100003
                # Nitro RX DFE Taps q0x008D @+0x1B7 (Auto=255 -> 4)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........8D00....B701101001FF000907....1000FF0907....0000010907....0000020907....0000030907....000004:0591........8D00....B701101001FF000907....0000FF0907....0000010907....0000020907....0000030907....100004
                # Nitro TX DFE Taps q0x008E @+0x1B8 (Auto=255 -> 4)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........8E00....B801101001FF000907....1000FF0907....0000010907....0000020907....0000030907....000004:0591........8E00....B801101001FF000907....0000FF0907....0000010907....0000020907....0000030907....100004
                # Power Down Enable q0x0082 @+0x1B0 (Auto=255 -> Disabled=1, Auto flag moved to the second option)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0591........8200....9000101000FF000907....0000000907....0000010907....1000FF:0591........8200....9000101000FF000907....0000000907....1000010907....0000FF
                """),

            CreatePack(
                id: "intel-lga1851-fsp-highdram-2070",
                name: "Intel LGA1851 FSP high-DRAM-voltage tier 2000 -> 2070 mV (SiInitPreMemFsp 5B7CC220)",
                platform: "ASUS Z890 HERO / Z890-A / B860-F + Gigabyte Z890 MASTER: 1 hit each (Core Ultra 200S SiInitPreMemFsp PEIM 5B7CC220 TE 0x12). MSI/ASRock Z890 FSPs: 0 hits",
                description: "The FSP clamp has two tiers: default 1435 mV and a 'High DRAM Voltage Mode' branch capped at 0x7D0 (2000 mV). Rule rewrites that high-tier immediate BE D0 07 00 00 -> BE 16 08 00 00 (2070 mV) at the single VDD/VDDQ site; the default branch still clamps at 1435 mV, so this is only meaningful together with the 1435->2070 rule (intel-lga1851-ddr5-clamp-2070) and High DRAM Voltage Mode = Enabled. Do not duplicate the 1435->2070 rule here (already verified in intel-lga1851-ddr5-clamp-2070). 2.07 V is above Intel production spec for secure PMICs (1.435 V max). From research/memory-oc-intel-fsp-deep.md §6.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // ASUS + Gigabyte share this FSP immediate
                requiredGuids: new[] { new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F") },
                excludeXeonOrHedt: false,
                patchesText: """
                # high-tier branch immediate BE D0 07 00 00 (2000 mV) -> BE 16 08 00 00 (2070 mV) with context
                5B7CC220-E183-481C-87F4-27A92D8DB88F 12 P:80E420BED00700006A0A:80E420BE160800006A0A
                """),

            CreatePack(
                id: "intel-lga1851-fsp-vpp-2300",
                name: "Intel LGA1851 FSP DRAM VPP clamp 2135 -> 2300 mV (SiInitPreMemFsp 5B7CC220)",
                platform: "ASUS Z890 HERO / Z890-A / B860-F + Gigabyte Z890 MASTER: 1 hit each (SiInitPreMemFsp PEIM 5B7CC220 TE 0x12). MSI/ASRock Z890 FSPs: 0 hits",
                description: "Raises the FSP DRAM VPP clamp immediate 0x857 (2135 mV) -> 0x8FC (2300 mV) with a 9-byte lead-in context (mov ecx,0x5DC / 0x857). VPP is rarely the OC limiter; optional companion to the DRAM VDD/VDDQ clamp packs. From research/memory-oc-intel-fsp-deep.md §6.",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: null, // ASUS + Gigabyte share this FSP immediate
                requiredGuids: new[] { new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F") },
                excludeXeonOrHedt: false,
                patchesText: """
                # VPP clamp mov eax,0x857 (2135 mV) -> 0x8FC (2300 mV), with lead-in context
                5B7CC220-E183-481C-87F4-27A92D8DB88F 12 P:B9DC0500003BF17614B8570800003BF0:B9DC0500003BF17614B8FC0800003BF0
                """),

            CreatePack(
                id: "asus-z790-fsp-dramclamp-1600",
                name: "ASUS Z790 (DDR4) FSP DRAM clamp 1435 -> 1600 mV (DDR4-safe, both sites)",
                platform: "ASUS ROG MAXIMUS Z790 HERO 3301: 2 hits (SiInitPreMemFsp D9117BD7 TE 0x12, sites @+0xA20C5 and @+0xA21D3). MSI Z690/Z790 FSPs: 0 hits. DDR4 boards only",
                description: "DDR4-safe ceiling: rewrites the two SiInitPreMemFsp 1435 mV clamp immediates BA 9B 05 00 00 -> BA 40 06 00 00 (1600 mV) on ASUS Z790 (DDR4). CONFLICTS by design with intel-lga1700-ddr5-clamp-2070 (same two sites, 2070 mV target for DDR5) — apply one or the other, never both. From research/memory-oc-intel-fsp-deep.md §6 (rpl_asus_clamp_1600).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC") },
                excludeXeonOrHedt: false,
                patchesText: """
                # SiInitPreMemFsp (TE 0x12): mov edx, 0x59B (1435 mV) -> 0x640 (1600 mV) — both sites
                D9117BD7-0807-4F38-B773-AD86A791EAFC 12 P:BA9B050000:BA40060000
                """),

            CreatePack(
                id: "asus-z790-fsp-dramclamp-2070",
                name: "ASUS Z790 FSP DRAM clamp 1435 -> 2070 mV (site-1 context anchor, bench)",
                platform: "ASUS ROG MAXIMUS Z790 HERO 3301: 1 hit (site 1 @+0xA2099 with 13-byte context). Alternative anchor to intel-lga1700-ddr5-clamp-2070, which already covers both sites with the bare 5-byte pattern",
                description: "Context-anchored version of the ASUS Z790 1435 -> 2070 mV clamp rewrite (B9 20 03 00 00 / BA 9B 05 00 00 / 6A 05 58 -> BA 16 08 00 00). It hits only the first of the two clamp sites, so prefer intel-lga1700-ddr5-clamp-2070 (2 hits) when that pack is compatible; this pack exists for builds where the bare 5-byte pattern over-matches. 2.07 V DDR4 is bench/LN2 territory; secure PMICs still clamp. From research/memory-oc-intel-fsp-deep.md §6 (rpl_asus_clamp_2070).",
                risk: SecuritySeverity.Danger,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Intel,
                vendorKeyword: "ASUS",
                requiredGuids: new[] { new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC") },
                excludeXeonOrHedt: false,
                patchesText: """
                # site 1 with 13-byte context: 1435 -> 2070 mV
                D9117BD7-0807-4F38-B773-AD86A791EAFC 12 P:B920030000BA9B0500006A0558:B920030000BA160800006A0558
                """),

            CreatePack(
                id: "am5-aod-suppress1-clear",
                name: "AM5 AOD: clear the always-hide SuppressIf{Uint64 1} idiom in AodDxe (AOD_SETUP)",
                platform: "AMD AM5/sTR5 with AodDxe 442BA91E (AOD_SETUP): ASRock X870E Taichi 4.60 (10 hits), ASRock B650M Pro RS 4.70 (10), GB X670E AORUS MASTER F35 (9), GB X870E (12); ASUS AM5 AOD: 0 hits (ASUS wraps hidden blocks in a literal SuppressIf TRUE 0A 82 46 02 instead)",
                description: "Rewrites the AMD-specific always-hide idiom SuppressIf { Uint64 1 } (0A 82 45 0A 01 00 00 00 00 00 00 00 -> ... 00 ...) to SuppressIf { 0 } in the AodDxe HII PE32. On GIGABYTE this un-greys the VDDIO / VPP / PMIC controls; on ASRock it exposes SoC Voltage, SoC/Uncore OC Mode and Onboard Voltage Control (3 voltage Refs on X870E). One 12-byte length-preserving rule, every matching site in the module is rewritten (10 on ASRock X870E, 12 on GB X870E, 0 on ASUS). Caveats: the remaining sites gate items the IFR walker does not attribute (7 of 10 on ASRock) - re-dump the patched image before flashing; AGESA/PMFW may ignore options this exposes (menu-level only, not a training or voltage write); dry-run first. From research/training-amd-platforms.md §6.3/§7 (R4). ExpectedHits intentionally unset: the count differs per vendor/build (ASRock 10, GB 9-12), so a fixed fingerprint would hard-block the intended GB boards.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // multi-vendor AM5 (ASRock / Gigabyte); ASUS AOD carries 0 hits by design
                requiredGuids: new[] { new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D") },
                excludeXeonOrHedt: false,
                patchesText: """
                # AodDxe 442BA91E PE32: SuppressIf { Uint64 1 } -> SuppressIf { 0 } (same length, value 01 -> 00)
                442BA91E-B0A8-499F-94F7-2E922C9AAE0D 10 P:0A82450A0100000000000000:0A82450A0000000000000000
                """),

            CreatePack(
                id: "am5-pbs-suppress1-clear",
                name: "AM5 PBS: clear the always-hide SuppressIf{Uint64 1} idiom in AmdPbsSetupDxe (AMD_PBS_SETUP)",
                platform: "AM5 boards with AmdPbsSetupDxe BBB77CB9 and AodDxe 442BA91E: ASRock X870E Taichi 4.60 (6 hits), ASRock B650M Pro RS 4.70 (hits); GB X870E / ASUS AM5 PBS: 0 hits (only the AOD half matches there)",
                description: "Same idiom clear as am5-aod-suppress1-clear, applied to the AMD PBS HII PE32 (AmdPbsSetupDxe BBB77CB9): SuppressIf { Uint64 1 } (0A 82 45 0A 01 00 00 00 00 00 00 00) -> SuppressIf { 0 }. On ASRock X870E this exposes the PBS items that were wrapped in the literal always-true SuppressIf (6 sites); GB and ASUS AM5 PBS builds carry none (0 hits, rule unmatched). Gated to AM5 via the AodDxe 442BA91E marker: AM4 / X570 / WRX80 / EPYC PBS modules share BBB77CB9 and are not this pack (their 1-2 sites are a different menu generation). Caveats: menu-level only - AGESA may ignore the exposed options; re-dump the patched image before flashing; dry-run first. From research/training-amd-platforms.md §6.3/§7 (R5). ExpectedHits intentionally unset: 6 on ASRock AM5, 0 on GB/ASUS AM5.",
                risk: SecuritySeverity.Warning,
                targetFamilies: AmiAptioOnly,
                targetArch: CpuArch.Amd,
                vendorKeyword: null, // multi-vendor AM5 (ASRock; GB/ASUS 0 hits)
                requiredGuids: new[] { new Guid("BBB77CB9-762D-436C-AC40-8EE4901C3446") },
                excludeXeonOrHedt: false,
                alsoRequiredGuids: new[] { Am5AodDxeMarkerGuid }, // AM5/sTR5 only: BBB77CB9 alone is also on AM4/X570/WRX80/EPYC
                patchesText: """
                # AmdPbsSetupDxe BBB77CB9 PE32: SuppressIf { Uint64 1 } -> SuppressIf { 0 } (same length, value 01 -> 00)
                BBB77CB9-762D-436C-AC40-8EE4901C3446 10 P:0A82450A0100000000000000:0A82450A0000000000000000
                """),

        };
    }

    private static PatchPack CreatePack(
        string id,
        string name,
        string platform,
        string description,
        SecuritySeverity risk,
        IReadOnlyList<FirmwareFamily> targetFamilies,
        CpuArch? targetArch,
        string? vendorKeyword,
        IReadOnlyList<Guid> requiredGuids,
        bool excludeXeonOrHedt,
        string patchesText,
        bool requireXeonOrHedt = false,
        IReadOnlyList<Guid>? alsoRequiredGuids = null,
        IReadOnlyList<Guid>? excludeGuids = null,
        IReadOnlyList<Guid>? anyRequiredGuids = null,
        IReadOnlyList<string>? requiredPlatformHints = null,
        IReadOnlyList<string>? excludedPlatformHints = null)
    {
        var rules = UniversalPatchEngine.ParsePatchesText(patchesText, out var errs);
        if (errs.Count > 0)
            throw new InvalidOperationException($"Built-in patch pack '{id}' failed self-parse: {string.Join("; ", errs)}");

        return new PatchPack
        {
            Id = id,
            Name = name,
            Platform = platform,
            Description = description,
            RiskLevel = risk,
            TargetFamilies = targetFamilies,
            TargetArch = targetArch,
            VendorKeyword = vendorKeyword,
            RequiredGuids = requiredGuids,
            AlsoRequiredGuids = alsoRequiredGuids ?? Array.Empty<Guid>(),
            ExcludeGuids = excludeGuids ?? Array.Empty<Guid>(),
            AnyRequiredGuids = anyRequiredGuids ?? Array.Empty<Guid>(),
            RequiredPlatformHints = requiredPlatformHints ?? Array.Empty<string>(),
            ExcludedPlatformHints = excludedPlatformHints ?? Array.Empty<string>(),
            ExcludeXeonOrHedt = excludeXeonOrHedt,
            RequireXeonOrHedt = requireXeonOrHedt,
            PatchesText = patchesText.Trim(),
            Rules = rules,
        };
    }
}
