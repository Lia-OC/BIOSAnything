using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ASUS WRX80 Ai Tweaker / AMD Overclocking menu expose (research/wrx80-modding.md §8.2
/// <c>uefi.wrx80-aod-menu-expose</c>).
/// <para>
/// On the two ASUS Pro WS WRX80E-SAGE SE WIFI builds the Ai Tweaker page lives in ASUS's own
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c> variable (not in AMD CBS/AOD) and every overclocking row is conditionally
/// suppressed: <c>Ai Overclock Tuner</c> (q0x2A16 Auto/Manual and q0x2A17 Auto/Manual/D.O.C.P. - both at OCMR@0x0),
/// <c>D.O.C.P.</c> profile selectors (q0x2A18/0x2A19 @0x7, q0x2A1A @0x8), <c>Memory Frequency</c> (q0x2A1D @0x6,
/// 52 options), <c>Custom CPU Core Ratio</c> (q0x2A1E @0xB) and <c>CPU Core Ratio</c> (q0x2A1F, text field), plus the
/// voltage override/offset text fields that only appear once <c>CPU Core Voltage</c> / <c>CPU SOC Voltage</c> are
/// switched to override/offset mode: <c>- CPU Core Voltage Override</c>, <c>- CPU Core Voltage Offset</c>,
/// <c>- VDDSOC Voltage Offset</c>, <c>- VDDSOC Voltage Override</c>, <c>CLDO VDDP voltage</c>.
/// </para>
/// <para>
/// ASUS-only by construction: the rows only exist in the OCMR store, so the other three WRX80 vendors (Supermicro,
/// ASRock Rack, Gigabyte) report N/A. <c>Mode=UnlockOnly</c> (default) only clears the SuppressIf/GrayOutIf
/// predicates and exports runtime commands; <c>Mode=Apply</c> with <c>Tuner=Manual|Auto</c> / <c>Docp=Profile #1|
/// Profile #2</c> selects that option of the matching selector by option TEXT. The AMD Overclocking form itself is a
/// separate HII module that the ASUS Setup tree does not reference, so it cannot be exposed from here -
/// <c>uefi.amd-cbs-aod-unhide</c> covers the AOD/CBS/PBS rows.
/// </para>
/// </summary>
public sealed class Wrx80AodMenuExposeRecipe : Wrx80Base
{
    private static readonly Regex Pattern = new(
        @"^(Ai Overclock Tuner|D\.O\.C\.P\.|Memory Frequency|Custom CPU Core Ratio|CPU Core Ratio" +
        @"|- CPU Core Voltage Override|- CPU Core Voltage Offset|- VDDSOC Voltage Offset|- VDDSOC Voltage Override" +
        @"|CLDO VDDP voltage)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.wrx80-aod-menu-expose";
    public override string Name => "ASUS WRX80 Ai Tweaker / D.O.C.P. & voltage-override menu expose";
    public override string Description =>
        "Unlocks the conditionally suppressed ASUS Ai Tweaker rows of the WRX80 Pro WS boards (VARSTORE_OCMR_SETTINGS_NAME): " +
        "'Ai Overclock Tuner' (Auto/Manual and the Auto/Manual/D.O.C.P. copy), the three 'D.O.C.P.' profile selectors, " +
        "'Memory Frequency', 'Custom CPU Core Ratio', the 'CPU Core Ratio' text field and the override/offset text fields " +
        "that sit behind the CPU Core Voltage / CPU SOC Voltage mode selectors ('- CPU Core Voltage Override/Offset', " +
        "'- VDDSOC Voltage Offset/Override', 'CLDO VDDP voltage'). Mode=UnlockOnly (default) only clears the SuppressIf / " +
        "GrayOutIf predicates and exports setup_var_cv / amisetupwriter commands; Mode=Apply with Tuner=Manual|Auto or " +
        "Docp=Profile #1|Profile #2 selects that option by label TEXT. ASUS-only (the OCMR block exists on no other " +
        "WRX80 vendor); the AMD Overclocking / CBS / PBS modules are covered by uefi.amd-cbs-aod-unhide.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the Ai Tweaker rows and exports runtime commands; Apply also writes the Tuner / Docp choice below."),
        new("Tuner", "Ai Overclock Tuner", "Keep", ["Keep", "Auto", "Manual"],
            "Written in Mode=Apply to 'Ai Overclock Tuner' by option label. Keep (default) leaves it unchanged. Manual switches the board to manual tuning - only useful with a valid CPU Core Ratio / memory setting."),
        new("Docp", "D.O.C.P. profile", "Keep", ["Keep", "Profile #1", "Profile #2"],
            "Written in Mode=Apply to the 'D.O.C.P.' selector by option label (the profile slot the saved DRAM profile is read from). Keep (default) leaves it unchanged."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "ASUS WRX80 Ai Tweaker OC";
    protected override bool IncludeStrings => true;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string NoMatchReason =>
        "No ASUS WRX80 Ai Tweaker (OCMR) overclocking rows found - this WRX80 image carries no ASUS VARSTORE_OCMR_SETTINGS_NAME block.";

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    /// <summary>ASUS-only: the rows live in the OCMR variable, never in CBS/AOD/PBS or the AMI Setup store.</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Wrx80Gates.IsOcmrStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Tuner={RecipeSetupHelpers.GetParam(p, "Tuner", "Keep")}, Docp={RecipeSetupHelpers.GetParam(p, "Docp", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        if (n.Equals("Ai Overclock Tuner", StringComparison.OrdinalIgnoreCase))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "Tuner", "Keep");
            if (!apply || IsKeep(want)) return TryCurrent(q, out target);
            if (TryResolveByText(q, want, out long v))
            {
                target = new Wrx80Target(v, true);
                return true;
            }
            note = $"no '{want}' option on this selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
            return false;
        }

        if (n.Equals("D.O.C.P.", StringComparison.OrdinalIgnoreCase))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "Docp", "Keep");
            if (!apply || IsKeep(want)) return TryCurrent(q, out target);
            if (TryResolveByText(q, want, out long v))
            {
                target = new Wrx80Target(v, true);
                return true;
            }
            note = $"'{want}' is not offered by this profile selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
            return false;
        }

        // Memory Frequency, Custom CPU Core Ratio, CPU Core Ratio (text field) and the override/offset text fields:
        // unlock-only, the current default is exported for the runtime command.
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The Ai Tweaker rows are conditionally suppressed in the ASUS IFR (SuppressIf on the Ai Overclock Tuner / CPU Core Voltage / CPU SOC Voltage mode selectors): clearing the predicate makes the row visible where the firmware allows it, but a row the board's CPU/DIMM capability table does not cover can still stay absent.";
        yield return "The AMD Overclocking page is a separate HII module (AodSetupDxe) that the ASUS Setup tree does not reference, so this recipe cannot create a menu reference to it; use uefi.amd-cbs-aod-unhide for the AOD / CBS / AMD PBS rows themselves.";
        yield return "Most 'Memory Frequency' options in the ASUS OCMR record carry an empty label (the encoding is numeric only): only the Auto row and the D.O.C.P. profile slots are addressable by text. Leave Memory Frequency on Auto and let D.O.C.P. or the CBS Memory Clock Speed selector pick the clock.";
        yield return "ASUS ships the WRX80E as a signed .CAP: a modified CAP is not accepted by USB BIOS Flashback unless it is re-signed, so prefer the exported setup_var_cv / amisetupwriter runtime commands.";
    }
}
