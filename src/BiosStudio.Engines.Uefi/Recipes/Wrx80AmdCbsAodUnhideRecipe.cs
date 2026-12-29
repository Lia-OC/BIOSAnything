using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD CBS / AOD / AMD PBS menu unhide for WRX80 (research/wrx80-modding.md §8.2 <c>uefi.amd-cbs-aod-unhide</c>).
/// <para>
/// Clears the SuppressIf / GrayOutIf predicates (and raises the access level to User) on every named row of the
/// three shared AGESA HII modules of the WRX80 stack: AMD Overclocking (<c>AOD_SETUP</c>, varstore 0xF000 - 255
/// rows, 250 of them suppressed: the whole AMD Overclocking page, its 12 submenu refs, PBO / Curve Optimizer / SoC
/// Voltage / VDDP / VDDG / DRAM Timing rows), AMD CBS (<c>AmdSetup</c>, 0x5000 - 546 rows, 241 suppressed) and
/// AMD PBS (<c>AMD_PBS_SETUP</c>, 0x0001 - 90 rows, 66 suppressed). Witness rows: PBS
/// <c>CoreVoltageVRMOverride Value</c> (numeric, Suppressed unless <c>Core Voltage VRM Override</c> = Enabled) and
/// the AOD <c>SoC Voltage</c> / <c>CPU Voltage</c> / <c>DRAM Timing Configuration</c> rows.
/// </para>
/// <para>
/// Documentation / menu-visibility tier: the recipe never writes a value and never exports a runtime command - it
/// only makes rows addressable. The 117 nameless AOD filler numerics (qid 0x008C..0x00FF, visibility Disabled) are
/// skipped so the menu does not gain blank rows. ASUS's Ai Tweaker override rows live in the vendor OCMR variable
/// and are covered by <c>uefi.wrx80-aod-menu-expose</c>.
/// </para>
/// </summary>
public sealed class Wrx80AmdCbsAodUnhideRecipe : Wrx80Base
{
    private static readonly Regex Pattern = new(@"^.+$", RegexOptions.Compiled);

    public override string Id => "uefi.amd-cbs-aod-unhide";
    public override string Name => "AMD CBS / AMD Overclocking / AMD PBS menu unhide (WRX80)";
    public override string Description =>
        "Clears the SuppressIf / GrayOutIf predicates and access level on every named row of the three shared AGESA " +
        "HII modules of the WRX80 / sWRX8 stack: AMD Overclocking (AOD_SETUP, varstore 0xF000 - the AMD Overclocking " +
        "page, its submenu refs and the PBO / Curve Optimizer / SoC Voltage / VDDP / VDDG / DRAM Timing rows), AMD CBS " +
        "(AmdSetup, 0x5000 - CPU/DF/UMC/NBIO/PCIe options) and AMD PBS (AMD_PBS_SETUP, 0x0001 - including " +
        "'CoreVoltageVRMOverride Value', suppressed unless 'Core Voltage VRM Override' = Enabled). Menu visibility only: " +
        "no value is written, no default rewritten and no runtime command exported. 117 nameless AOD filler numerics " +
        "are skipped; ASUS's OCMR Ai Tweaker rows are handled by uefi.wrx80-aod-menu-expose.";

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "WRX80 AMD HII (AOD/CBS/PBS)";
    protected override bool IncludeStrings => true;
    protected override bool IncludeNumeric => true;
    protected override bool IncludeCheckBox => true;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    /// <summary>Menu visibility only - never more than Info (no value, no default, no runtime command).</summary>
    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        SecuritySeverity.Info;

    protected override string NoMatchReason =>
        "No AMD AOD / CBS / AMD PBS rows found - this WRX80 image carries no merged AMD HII modules.";

    /// <summary>
    /// Blanket match over the three AMD HII variables: every named OneOf/Numeric/CheckBox/String with a VarStore plus
    /// every SubmenuRef (the AOD page entries are refs). Rows without a prompt (name) are skipped.
    /// </summary>
    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (CleanName(q).Length == 0) return false;
        if (!Wrx80Gates.IsAmdHiiStore(q)) return false;
        return q.Kind switch
        {
            SetupQuestionKind.OneOf => q.Options.Count > 0,
            SetupQuestionKind.Numeric or SetupQuestionKind.CheckBox or SetupQuestionKind.String => HasVarStore(q),
            SetupQuestionKind.SubmenuRef => true,
            _ => false,
        };
    }

    /// <summary>Unlock-only: no value is resolved for any row, so nothing is set and no runtime command is exported.</summary>
    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "This is a blanket menu unlock: it clears every SuppressIf / GrayOutIf predicate in AOD_SETUP, AmdSetup and AMD_PBS_SETUP and raises the access level. Expect a long menu tree with duplicated entries and AMD debug / RAS / MPIO / NBIO / DRAM-training rows (memory clear, scrubber, poison, MCA thresholds, xGMI link widths, PCIe AER masks) that the vendor hides on purpose.";
        yield return "Conditional suppression is only a visibility gate: PBS 'CoreVoltageVRMOverride Value' becomes visible but still only takes effect when 'Core Voltage VRM Override' is Enabled; ASUS's '- VDDSOC Voltage Override' style rows belong to the vendor OCMR block and are not touched by this recipe.";
        yield return "Rows hidden by firmware code rather than by an IFR predicate stay hidden - the recipe can only edit the HII/IFR predicates, not the code that skips a form.";
        yield return "No value is written and no runtime command is exported, but any value you change after unlocking is your responsibility: the debug/RAS rows can break POST or cause an MCE storm (CMOS clear restores the defaults).";
        yield return "Supermicro ships every AOD/CBS/PBS module twice; the merged model keeps one copy and the target key (name + VarStore + offset) makes sure each variable byte is planned once.";
    }
}
