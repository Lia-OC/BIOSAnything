using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gate shared by the AM5-deep recipe wave (research/am5-mods-deep-2026-12-27.md §11).
/// <para>
/// AM5 = <see cref="RecipeSetupHelpers.IsAm5Platform"/> (AM5 AodDxe GUID 442BA91E, AM5 EFS/ISH regions, Zen 4/5
/// microcode CPUIDs, or the word-boundary <c>\bEXPO\b</c> / <c>\bDDR5\b</c> / Memory Context Restore / DDR Training
/// Runtime Reduction Setup markers) AND a positive AMD AOD/CBS/PBS marker (the AM5 AodDxe GUID, the AMD EFS
/// <c>$PSP</c> directory, a per-family <c>AodSetup*</c> / <c>AmdSetup*</c> / <c>AMD_PBS_SETUP</c> VarStore, or an
/// AMD-only question name from the AOD/CBS/PBS vocabulary).
/// </para>
/// <para>
/// The AMD marker is what rejects Intel DDR5 boards (Z890 carries dozens of <c>DDR5 …</c> question names, so
/// <see cref="RecipeSetupHelpers.IsAm5Platform"/> alone is TRUE there, but it has no AMD AOD/CBS/PBS content).
/// </para>
/// <para>
/// The vetoes are recipe-local copies of the AM4-wave lists with the two AM5 false positives removed
/// (research/am5-mods-deep-2026-12-27.md §1.1 [VER 12 ROMs]): every stock AM5 ROM carries CBS <c>SEV Control</c>
/// (so <see cref="Am4Gates.EpycMarker"/> would reject all twelve) and the MSI AM5 ROMs carry <c>AVX2 Control</c> and
/// <c>Memory Controller Voltage</c> (so <see cref="Am4Gates.IntelMarker"/> would reject MSI). AM4 is rejected by
/// the <see cref="RecipeSetupHelpers.IsAm5Platform"/> half of the gate (DDR4, no AodDxe 442BA91E), sTRX4/sWRX8/sTR5
/// HEDT and EPYC SP3/SP5 images by <see cref="Am4Gates.IsHedtPlatform"/> plus the server-only question names below.
/// </para>
/// </summary>
internal static class Am5DeepGates
{
    /// <summary>Reject text shown for AM4, Intel and AMD HEDT/EPYC images.</summary>
    public const string RejectReason =
        "AMD AM5 only (requires an AM5/DDR5 image with AMD AOD/CBS/PBS menus; AM4, Intel and AMD HEDT/EPYC platforms are rejected).";

    /// <summary>
    /// AMD AM5 AOD/CBS/PBS question vocabulary. None of these names exists in an Intel Setup IFR (the Z890/Alder
    /// Lake-R DDR5 boards spell their memory knobs 'DDR5 ODT Timing Config', 'DDR5 MR7 WICA support', 'Gear 4
    /// Mode', 'Memory Controller Voltage', ...) and none exists on AM4 (which lacks AOD's DVE/DDR5 surface).
    /// </summary>
    public static readonly Regex Am5AmdMarker = new(
        @"(Precision\s*Boost\s*Overdrive|PBO\s*Limits|PBO\s*Scalar|Curve\s*Optimizer|Curve\s*Shaper" +
        @"|DDR5\s+Nitro\s+Mode|DDR5\s+Robust\s+Training\s+Mode|UCLK\s+DIV1\s+MODE|Infinity\s+Fabric\s+Frequency" +
        @"|VDDG\s+Voltage\s+Control|Global\s+VDDG\s+(CCD|IOD)\s+Voltage|VDDP\s+Voltage\s+Control|VDDIO\s+Ctrl|VPP\s+Ctrl" +
        @"|VDD\s+Misc\s+Control|SoC\s+Voltage|PROM21\s+Chipset|DDR\s+Memory\s+MBIST|MBIST\s+Enable" +
        @"|Platform\s+Thermal\s+Throttle\s+(Ctrl|Limit)|PCIe/GFX\s+Lanes\s+Configuration|Active\s+Memory\s+Timing\s+Settings" +
        @"|DRAM\s+ODT\s+Impedance|Nitro\s+RX\s+Data|Nitro\s+TX\s+Data|Fclk\s+VDCI\s+Mode\s+Pref|USBC\s+Configuration\s+Options" +
        @"|USB4\s+Configuration\s+Options|GPP[01]\s+SSC\s+control|Unused\s+GPP\s+Clocks\s+Off|Clock\s+Power\s+Management\(CLKREQ#\))" +
        @"|DDR\s+Training\s+Runtime\s+Reduction|Memory\s+Context\s+Restore",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Intel-only Setup names (same list as <see cref="Am4Gates.IntelMarker"/> minus <c>AVX2</c> and
    /// <c>Memory Controller Voltage</c>, which MSI's AM5 CBS/Setup copies carry: 'AVX2 Control',
    /// 'Memory Controller Voltage'). Belt and braces only: the positive AM5 marker already rejects Intel.
    /// </summary>
    public static readonly Regex IntelMarker = new(
        @"(\bVT[-\s]?x\b|\bVT[-\s]?d\b|Speed\s*Shift|\bIA\s+CEP\b|Hyper[-\s]?Threading|Intel\s+Turbo\s+Boost" +
        @"|\bE[-\s]?cores?\b|\bP[-\s]?cores?\b|Ring\s+Down\s+Bin|Intel\s+Adaptive\s+Thermal|Thermal\s+Velocity" +
        @"|DDR5\s+On[-\s]?die|Gear\s*4\s*Mode|Intel\s+Rapid\s+Storage|\bOptane\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// EPYC (SP3 Naples/Rome/Milan, SP5 Genoa/Turin) server-only names: <see cref="Am4Gates.EpycMarker"/> without
    /// <c>SEV Control</c>, which every stock AM5 consumer ROM carries inside AMD CBS (SEV Control / SEV ASID Count /
    /// SEV-ES ASID Space Limit) and which therefore cannot veto AM5.
    /// </summary>
    public static readonly Regex EpycMarker = new(
        @"(\bSEV-SNP\b|\bxGMI Link Configuration\b|\bPSP Firmware Versions\b|\bNumber of Sockets\b" +
        @"|^CPU\d+ NBIO\d+ PCIe\d+ Bridge \d+$|\bSocket-\d+ P\d+ (NTB|Link Speed|Start Lane|End Lane)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---------------------------------------------------------------- VarStore name helpers

    /// <summary>AMD AOD (AMD Overclocking) variable: <c>AodSetupRpl</c> / <c>AodSetupStx</c> / <c>AodSetupPhx</c> / <c>AOD_SETUP</c>.</summary>
    public static bool IsAodVarStoreName(string name) =>
        name.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AOD_SETUP", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD CBS variable: <c>AmdSetupRPL</c> / <c>AmdSetupPHX</c> / <c>AmdSetupSTXKRK</c> (GUID 3a997502-…) or the AM4 <c>AmdSetup</c>.</summary>
    public static bool IsCbsVarStoreName(string name) =>
        name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase);

    /// <summary>AMD PBS variable: <c>AMD_PBS_SETUP</c> (GUID a339d746-…).</summary>
    public static bool IsPbsVarStoreName(string name) =>
        name.Contains("AMD_PBS", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase);

    public static bool IsAmdVarStoreName(string name) =>
        IsAodVarStoreName(name) || IsCbsVarStoreName(name) || IsPbsVarStoreName(name);

    public static bool IsAodStore(SetupQuestion q) => IsAodVarStoreName(q.VarRef?.VarStoreName ?? "");

    public static bool IsCbsStore(SetupQuestion q) => IsCbsVarStoreName(q.VarRef?.VarStoreName ?? "");

    public static bool IsPbsStore(SetupQuestion q) => IsPbsVarStoreName(q.VarRef?.VarStoreName ?? "");

    /// <summary>
    /// True when the image carries a positive AMD AM5 marker: the AM5 <c>AodDxe</c> GUID, the AMD EFS <c>$PSP</c>
    /// directory, a per-family AOD/CBS/PBS VarStore (<c>AodSetupRpl/Stx/Phx</c>, <c>AmdSetupRPL/PHX/STXKRK</c>,
    /// <c>AMD_PBS_SETUP</c>) or an AMD-only AM5 question name (<see cref="Am5AmdMarker"/>). Deliberately does NOT
    /// accept the ASUS <c>VARSTORE_OCMR_SETTINGS_NAME</c> store alone: ASUS Intel boards carry OCMR too.
    /// </summary>
    public static bool HasAm5AmdMarker(IFirmwareImage image, UefiSetupModel setup)
    {
        if (image is UefiFirmwareImage uefi && RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.Am5AodDxeGuid)) return true;
        if (AmdEfsParser.TryParse(image.RawBytes, out _)) return true;
        if (setup.Browser.VarStores.Any(v => IsAmdVarStoreName(v.Name))) return true;
        foreach (var q in setup.AllQuestions)
            if (Am5AmdMarker.IsMatch(q.Name)) return true;
        return false;
    }

    /// <summary>
    /// AM5/DDR5 Setup name markers, matched with real word boundaries (<c>\b</c>). The same two name patterns
    /// (<c>\bEXPO\b</c> / <c>\bDDR5\b</c>) live in <see cref="RecipeSetupHelpers.IsAm5Platform"/> and that check
    /// DOES fire — it is exactly why EPYC 9004 SP5 images (DDR5 question names + Zen 4 microcode) are classified
    /// as "AM5" by the shared helper. This recipe-local copy lets <see cref="IsAm5Platform"/> re-check the name
    /// vocabulary and combine it with the server veto below without editing the shared helper; the server veto
    /// (<see cref="EpycMarker"/>), not a broken name regex, is what keeps SP5 out of AM5.
    /// </summary>
    public static readonly Regex Am5Ddr5NameMarker = new(
        @"(\bEXPO\b|\bDDR5\b|Memory\s+Context\s+Restore|DDR\s+Training\s+Runtime\s+Reduction)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// True for an AMD AM5 image: (<see cref="RecipeSetupHelpers.IsAm5Platform"/> or an AM5/DDR5 Setup name marker)
    /// plus a positive AMD AM5 marker, and NOT Intel, AMD HEDT/workstation or EPYC.
    /// </summary>
    public static bool IsAm5Platform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!RecipeSetupHelpers.IsAm5Platform(image, setup)
            && !setup.AllQuestions.Any(q => Am5Ddr5NameMarker.IsMatch(q.Name)))
            return false;
        if (setup.AllQuestions.Any(q => IntelMarker.IsMatch(q.Name))) return false;
        if (Am4Gates.IsHedtPlatform(image, setup)) return false;
        if (setup.AllQuestions.Any(q => EpycMarker.IsMatch(q.Name))) return false;
        return HasAm5AmdMarker(image, setup);
    }
}
