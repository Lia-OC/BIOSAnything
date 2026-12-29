using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// MSI-only <c>AMD Overclocking</c> (AOD) menu unlock (research/am4-mods-deep-2026-12-27.md sec. 3.2).
/// <para>
/// Only MSI wires the AOD formset into the Setup tree: the <c>AMD Overclocking</c> SubmenuRef
/// <c>Q_00DA_440B41</c> sits in form <c>Advanced CPU Configuration</c>, Access=User, Vis=<c>Suppressed, GrayedOut</c>,
/// and its borrowed VarStore is <c>Setup</c> (the ref itself is <c>Setup+0x0</c> - no variable to write). ASUS,
/// Gigabyte and ASRock ship the same AOD formset but never reference it from Setup, so unlocking it would expose
/// nothing - those boards must be N/A, which is what the Setup-VarStore filter on the ref enforces.
/// </para>
/// <para>
/// Exposing the page buys ECO Mode, Gaming Mode, Manual CPU Overclocking, SoC / VDDG / VDDP voltages and the AOD
/// DRAM timing page. The only value the recipe will optionally set is <c>ECO Mode</c> (AOD_SETUP+0x153): the merged
/// model carries two option-list variants at that offset (<c>Disable=0, Eco-Mode (65W)=2</c> and
/// <c>Disable=0, Eco-Mode (45W)=1</c>), so the row is chosen by resolving the exact <c>Eco-Mode (65W)</c> label and a
/// variant without it is skipped instead of writing an index. Manual CPU Overclocking is never auto-set.
/// </para>
/// </summary>
public sealed class AmdAodMenuUnlockRecipe : Am4DeepBase
{
    private static readonly Regex Pattern = new(@"^AMD Overclocking$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-aod-menu-unlock";
    public override string Name => "AM4 MSI AMD Overclocking (AOD) menu unlock + optional ECO Mode";
    public override string Description =>
        "MSI AM4 only: unhides the 'AMD Overclocking' SubmenuRef (Q_00DA_440B41, form Advanced CPU Configuration, " +
        "Access=User, Vis=Suppressed+GrayedOut, Setup+0x0 - pure IFR suppression, no setup_var command exists) that " +
        "MSI's Setup tree uses to reach the AMD Overclocking (AOD) formset: ECO Mode, Gaming Mode, Manual CPU " +
        "Overclocking, SoC/VDDG/VDDP voltages, DRAM Timing Configuration, Onboard Voltage Controls. ASUS, Gigabyte " +
        "and ASRock ship the same AOD formset but never reference it from Setup, so the recipe reports N/A there " +
        "(the ref must borrow a Setup VarStore). AOD 'ECO Mode' (AOD_SETUP+0x153) is unlocked alongside and, with " +
        "Mode=Apply EcoMode=Eco65W, set to the option whose exact text is 'Eco-Mode (65W)' (a duplicate variant at the " +
        "same offset without that label is skipped). Mode=UnlockOnly (default) changes no value. Manual CPU " +
        "Overclocking / voltages in the page are exposed but never written by this recipe.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the AMD Overclocking ref (+ the AOD ECO Mode row) and exports runtime commands; Apply also sets AOD ECO Mode when EcoMode=Eco65W."),
        new("EcoMode", "AOD ECO Mode target", "Keep", ["Keep", "Eco65W"],
            "Keep (default) leaves the ECO Mode default untouched (it is still unlocked); Eco65W selects the option whose label is 'Eco-Mode (65W)' when Mode=Apply."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AMD Overclocking (AOD) menu hook";
    protected override bool IncludeOneOf => false;
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string NoMatchReason =>
        "No Setup->AOD hook: this AM4 image does not reference an 'AMD Overclocking' (AOD) submenu from its Setup tree " +
        "(ASUS/Gigabyte/ASRock never wire the AOD formset into Setup, so unlocking it would expose nothing).";

    /// <summary>Only an <c>AMD Overclocking</c> ref that borrows a Setup VarStore is a real UI hook (MSI B450T).</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Am4DeepGates.IsSetupStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, EcoMode={RecipeSetupHelpers.GetParam(p, "EcoMode", "Keep")}";

    /// <summary>SubmenuRef rows carry no value, so this is never reached for a match; kept for the base contract.</summary>
    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        note = null;
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<Am4DeepExtra> Extras(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        // AOD ECO Mode: AOD_SETUP+0x153. Two option-list variants exist at that offset (Eco-Mode (65W)=2 and
        // Eco-Mode (45W)=1) and the AOD formset is duplicated, so the merged model carries several rows at that byte.
        // Pick the first row that resolves the exact 'Eco-Mode (65W)' label as the target (never an index), unlock every
        // other copy so the row is visible whichever AOD form instance the board shows, and only write the default on
        // the resolved row.
        SetupQuestion? primary = null;
        long primaryValue = 0;
        var others = new List<SetupQuestion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in setup.AllQuestions)
        {
            if (q.Kind != SetupQuestionKind.OneOf || !Am4DeepGates.IsAodStore(q)) continue;
            if (!CleanName(q).Equals("ECO Mode", StringComparison.OrdinalIgnoreCase)) continue;
            if (q.Options.Count == 0) continue;
            if (!seen.Add($"{q.Id}|{q.QuestionId}")) continue;

            if (primary == null && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "Eco-Mode (65W)"))
            {
                primary = q;
                primaryValue = v;
            }
            else
            {
                others.Add(q);
            }
        }
        if (primary == null) yield break;

        bool want65 = apply && IsParam(parameters, "EcoMode", "Eco65W");
        if (want65)
            yield return new Am4DeepExtra(primary, primaryValue, SetDefault: true, "AOD ECO Mode", EmitCommand: true);
        else
            yield return new Am4DeepExtra(primary, primary.OptimalDefault ?? 0, SetDefault: false, "AOD ECO Mode", EmitCommand: false);

        foreach (var q in others)
            yield return new Am4DeepExtra(q, q.OptimalDefault ?? 0, SetDefault: false,
                "duplicate AOD copy of ECO Mode - unlocked, not written", EmitCommand: false);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The AOD page contains direct VDDG / VDDP / SoC / DRAM-timing numerics - real but sharp; this recipe never writes them. 'Manual CPU Overclocking' (CPU Frequency/Voltage setpoints) is exposed too but not auto-set.";
        yield return "ECO Mode is the safe knob on this page: Eco-Mode (65W) caps the package to a 65 W TDP; the AOD+0x153 offset is shared by a second option-list variant (45W) that this recipe skips unless the exact label resolves.";
        yield return "Unlocking is a pure IFR suppression edit: there is no setup_var_cv / RU.efi command for the AMD Overclocking ref (it is Setup+0x0 and has no variable), so the unlock only lands by reflashing the modified ROM.";
        yield return "Gate: AM4 only, and the ref must borrow a Setup VarStore (MSI). ASUS/Gigabyte/ASRock boards report N/A - their Setup tree never references the AOD formset.";
    }
}
