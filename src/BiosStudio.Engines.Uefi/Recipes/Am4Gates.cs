using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gate shared by the AM4 recipe wave (research/recipe-specs-am4.md sec. 2.2).
/// <para>
/// <see cref="RecipeSetupHelpers.IsAmdPlatform"/> is deliberately NOT used on its own: it keys on the AMD EFS/PSP
/// directory or an AMD CBS/PBS/AOD/AmdSetup VarStore, and the ASUS X470-F 6254 image has neither in the Setup model
/// (no $PSP, `AMD PSB: Not detected`) while its IFR is full of AM4-only controls (`FCLK Frequency`, `Precision Boost
/// Overdrive`, `VDDG CCD`, `VDDCR SOC`). So AM4 = AMD-and-not-AM5, where "AMD" falls back to an AM4-only question name.
/// </para>
/// <para>
/// The converse trap: AM5 has `FCLK Frequency`, `PPT Limit` and `Curve Optimizer` too, and Intel Z790 has
/// `FCLK Frequency for Early Power On` (CpuSetup+0x127). Those are rejected by <see cref="RecipeSetupHelpers.IsAm5Platform"/>
/// and by <see cref="IntelMarker"/> respectively; AMD HEDT (TRX40/WRX80) is DDR4 with the same AOD_SETUP layout but
/// different PPT/TDC fields and 4/8-channel DRAM strings, so it is rejected by <see cref="HedtMarker"/>.
/// </para>
/// </summary>
internal static class Am4Gates
{
    /// <summary>Reject text shown for Intel, AM5/DDR5 and HEDT/EPYC images (research/recipe-specs-am4.md sec. 2.2).</summary>
    public const string RejectReason = "AMD AM4 only (Intel, AM5/DDR5 or AMD server/HEDT platform detected).";

    /// <summary>
    /// Question names that exist in the AM4-era AMD Setup IFR (CBS/AOD/OCMR/vendor overclocking pages).
    /// Deliberately excludes generic DDR4 timing names (<c>tRFC</c>, <c>Command Rate</c>): those also exist on
    /// pre-Zen FM2+/AM3+ DDR3 boards (ASUS A88X-PRO 2603) and made the AM4 wave READY there (QC2-009).
    /// </summary>
    public static readonly Regex Am4Marker = new(
        @"(Precision\s*Boost\s*Overdrive|Curve\s*Optimizer|FCLK\s*Frequency|VDDG\s*(CCD|IOD)|VDDP\s*Voltage|VDDCR[_\s]?SOC|SoC/Uncore\s*OC|Core\s*Performance\s*Boost|PPT\s*Limit|TDC\s*Limit|EDC\s*Limit|PBO\s*Limits|D\.O\.C\.P|A-XMP|Infinity\s*Fabric\s*Frequency|Power\s*Supply\s*Idle\s*Control)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Board/platform strings for AMD HEDT/workstation images (sTRX4/sWRX8/sTR5). Used in addition to the
    /// question-name <see cref="HedtMarker"/>: the ASRock Rack WRX80D8-2T 11.16 ROM exposes the AM4 CBS/AOD
    /// vocabulary with none of the 4-/8-channel <c>(CHA, …)</c> DRAM question names, so a question-only gate
    /// made the whole AM4 wave READY there (QC2-008). Matches substrings (not word-boundary anchored) because
    /// real names are <c>WRX80D8-2T</c> / <c>Pro-WS-WRX80E-SAGE</c>.
    /// </summary>
    public static readonly Regex HedtBoardMarker = new(
        @"(sWRX8|sTRX4|sTRX8|sTR5|WRX80|WRX90|TRX40|TRX50|Threadripper|EPYC|Zenith\s*II|Zenith|X399|M12SWA)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>HEDT/workstation board strings WITHOUT the EPYC server token (used by EPYC recipes to veto HEDT only).
    /// <c>M12SWA</c> is the Supermicro WRX80 board (M12SWA-TF) whose filename carries no "WRX80" string.</summary>
    public static readonly Regex HedtWorkstationBoardMarker = new(
        @"(sWRX8|sTRX4|sTRX8|sTR5|WRX80|WRX90|TRX40|TRX50|Threadripper|Zenith\s*II|Zenith|X399|M12SWA)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>HEDT/workstation question-name markers without the EPYC server token.</summary>
    public static readonly Regex HedtWorkstationQuestionMarker = new(
        @"(\(\s*CHA\s*,|\bCHC\s*,\s*CHD\b|\(CHE\s*,\s*CHF|\bsTRX4\b|\bsWRX8\b|\bTRX40\b|\bWRX80\b|\bTRX50\b|\bWRX90\b|\bThreadripper\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Intel-only Setup names (belt &amp; braces on top of <see cref="Am4Marker"/>): VT-x/VT-d, Intel Speed Shift,
    /// IA CEP, Turbo Boost, Hybrid P/E-cores, Ring Down Bin, AVX2, Intel DDR5 Gear4 / IMC voltage, RST/Optane.
    /// Deliberately avoids bare "Intel" (NIC/LAN question names exist on ASUS AM4 boards) and bare "RST"
    /// (AM4 setups have "...warm rst" timing names).
    /// </summary>
    public static readonly Regex IntelMarker = new(
        @"(\bVT[-\s]?x\b|\bVT[-\s]?d\b|Speed\s*Shift|\bIA\s+CEP\b|Hyper[-\s]?Threading|Intel\s+Turbo\s+Boost|\bE[-\s]?cores?\b|\bP[-\s]?cores?\b|Ring\s+Down\s+Bin|Intel\s+Adaptive\s+Thermal|Thermal\s+Velocity|\bAVX[-\s]?2\b|DDR5\s+On[-\s]?die|Gear\s*4\s*Mode|Memory\s+Controller\s+Voltage|Intel\s+Rapid\s+Storage|\bOptane\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// AMD HEDT / workstation markers: TRX40/WRX80 expose 4-/8-channel DRAM strings such as
    /// "DRAM Current Capability(CHA, CHB, CHC, CHD)" / "(CHE, CHF, CHG, CHH)" and the sTRX4/sWRX8 platform names.
    /// No AM4 setup in the corpus carries any of these.
    /// </summary>
    public static readonly Regex HedtMarker = new(
        @"(\(\s*CHA\s*,|\bCHC\s*,\s*CHD\b|\(CHE\s*,\s*CHF|\bsTRX4\b|\bsWRX8\b|\bTRX40\b|\bWRX80\b|\bTRX50\b|\bWRX90\b|\bThreadripper\b|\bEPYC\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// AMD EPYC (SP3 Naples/Rome/Milan, SP5 Genoa/Turin) server markers. An EPYC Setup model mirrors the AM4 CBS/AOD
    /// vocabulary almost name for name (it has <c>FCLK Frequency</c>, <c>PPT Limit</c>, <c>VDDG Voltage Control</c>,
    /// <c>Power Supply Idle Control</c>, the full DDR4 timing set and <c>Command Rate</c>), so <see cref="Am4Marker"/>
    /// alone lets server images through. These names exist only in the server firmware (SEV control, xGMI links,
    /// multi-socket/NTB topology, PSP version page): none of the nine AM4 images checked
    /// (B450-F, X470-F, TUF B450-PLUS, B550-E, PRIME X570-PRO, C8DH, MSI B450T, GB B550 AP, ASRock B450M)
    /// carries any of them. Deliberately omits <c>BMC Support</c> (AM4 Pro WS boards have a BMC) and
    /// <c>NUMA ... per socket</c> (an AM4 CBS copy spells it lower-case).
    /// </summary>
    public static readonly Regex EpycMarker = new(
        @"(\bSEV Control\b|\bSEV-SNP\b|\bxGMI Link Configuration\b|\bPSP Firmware Versions\b|\bNumber of Sockets\b|^CPU\d+ NBIO\d+ PCIe\d+ Bridge \d+$|\bSocket-\d+ P\d+ (NTB|Link Speed|Start Lane|End Lane)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// True when the image carries an AMD HEDT / server board identity: a HEDT question name, or a board/filename/
    /// container hint (source name, <c>VendorHint</c>/<c>BoardIdHint</c>/<c>Description</c>, merged HII module name)
    /// matching <see cref="HedtBoardMarker"/>. The hint check is what catches the ASRock Rack WRX80D8-2T 11.16
    /// ROM (QC2-008), whose Setup IFR carries none of the question-name markers.
    /// </summary>
    public static bool IsHedtPlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (setup.AllQuestions.Any(q => HedtMarker.IsMatch(q.Name))) return true;
        if (HedtBoardMarker.IsMatch(BoardHaystack(image, setup))) return true;
        // Raw WRX80 / sWRX8 / ChagallWS marker: catches Supermicro M12SWA-TF images whose filename has no "WRX80".
        return Wrx80Gates.HasWrx80Marker(image, setup);
    }

    /// <summary>
    /// True for an AMD HEDT/workstation board (sTRX4/sWRX8/sTR5; TRX40/WRX80/WRX90/Threadripper) but NOT for an
    /// EPYC server image whose filename happens to contain "EPYC" — used by the EPYC recipes to veto HEDT boards.
    /// Also true when the image carries a raw WRX80 / sWRX8 / ChagallWS marker (e.g. Supermicro M12SWA-TF, which
    /// names no WRX80 string in its filename or Setup questions but embeds sWRX8/ChagallWS in the raw image).
    /// </summary>
    public static bool IsHedtWorkstationPlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (setup.AllQuestions.Any(q => HedtWorkstationQuestionMarker.IsMatch(q.Name))) return true;
        if (HedtWorkstationBoardMarker.IsMatch(BoardHaystack(image, setup))) return true;
        return Wrx80Gates.HasWrx80Marker(image, setup);
    }

    private static string BoardHaystack(IFirmwareImage image, UefiSetupModel setup)
    {
        var hay = new System.Text.StringBuilder();
        hay.Append(image.SourceName).Append(' ')
           .Append(image.Container.VendorHint).Append(' ')
           .Append(image.Container.BoardIdHint).Append(' ')
           .Append(image.Container.Description);
        foreach (var fp in setup.FormPackages)
            if (!string.IsNullOrWhiteSpace(fp.ModuleName)) hay.Append(' ').Append(fp.ModuleName);
        return hay.ToString();
    }

    /// <summary>
    /// True when the image carries a positive AM4-era (Zen) marker: an AMD CBS / PBS / AOD / AodSetup FFS module
    /// or VarStore, or an AM4-only question name (<see cref="Am4Marker"/>). Deliberately NOT satisfied by
    /// <c>IsAmdPlatform</c> alone: pre-Zen FM2+/AM3+ boards (ASUS A88X-PRO 2603) expose a bare <c>$PSP</c>
    /// directory so <c>IsAmdPlatform</c> is true there, yet they have none of these markers and are DDR3 (QC2-009).
    /// </summary>
    public static bool HasAm4Marker(IFirmwareImage image, UefiSetupModel setup)
    {
        if (setup.AllQuestions.Any(q => Am4Marker.IsMatch(q.Name))) return true;
        if (ServerGates.AllVarStores(setup).Any(v =>
                v.Name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (setup.FormPackages.Any(f => !string.IsNullOrWhiteSpace(f.ModuleName)
                && (f.ModuleName.Contains("CbsSetup", StringComparison.OrdinalIgnoreCase)
                    || f.ModuleName.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)
                    || f.ModuleName.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)
                    || f.ModuleName.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase))))
            return true;
        if (image is UefiFirmwareImage uefi)
        {
            if (RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.Am4AodSetupDxeGuid1)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.Am4AodSetupDxeGuid2)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.Am4AodSetupDxeGuid3)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmdCbsSetupDxeGuid)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmdPbsSetupDxeGuid))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True for an AMD AM4 (B350-X570, plus AM4 laptops) Setup model: AMD platform with a positive AM4-era marker
    /// (AodSetup/CBS/PBS FFS or VarStore, or an AM4-only question name), and not AM5, Intel, HEDT/EPYC or a
    /// pre-Zen FM2+/AM3+ board (QC2-008 / QC2-009).
    /// </summary>
    public static bool IsAm4Platform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (RecipeSetupHelpers.IsAm5Platform(image, setup)) return false;
        if (setup.AllQuestions.Any(q => IntelMarker.IsMatch(q.Name))) return false;
        if (IsHedtPlatform(image, setup)) return false;
        if (setup.AllQuestions.Any(q => EpycMarker.IsMatch(q.Name))) return false;
        return HasAm4Marker(image, setup);
    }
}
