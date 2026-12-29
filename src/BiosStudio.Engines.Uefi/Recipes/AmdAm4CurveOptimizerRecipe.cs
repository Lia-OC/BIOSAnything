using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 Curve Optimizer preset (research/recipe-specs-am4.md sec. 3.4): unlock the Curve Optimizer submenu + every
/// selector/sign/magnitude copy, and in Mode=Apply set the All-Core preset -
/// selector -> <c>All Cores</c> (0x1), <c>All Core Curve Optimizer Sign</c> -> <c>Negative</c> (0x1) or
/// <c>Positive</c> (0x0), <c>All Core Curve Optimizer Magnitude</c> -> <c>Magnitude</c> (0..30, default 20).
/// <para>
/// Complementary to <see cref="AmdPboCoSocUnlockRecipe"/> (<c>uefi.amd-pbo-co-soc-unlock</c>), whose
/// <c>Curve Optimizer</c> match only un-suppresses the menu/items: this recipe is the value-setting preset
/// (sign + magnitude + selector) and keys a tighter, anchored name list. Per-core
/// <c>Core N Curve Optimizer Sign/Magnitude</c> items and the <c>Curve Optimizer</c> submenu are unlock-only
/// (the user sets per-core values in BIOS after switching the selector to Per Core).
/// <c>GFX Curve Optimizer*</c> (APU iGPU) is never matched.
/// </para>
/// </summary>
public sealed class AmdAm4CurveOptimizerRecipe : Am4RecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Curve Optimizer|All Core Curve Optimizer (Sign|Magnitude)|Core \d+ Curve Optimizer (Sign|Magnitude))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-am4-curve-optimizer";
    public override string Name => "AM4 Curve Optimizer preset (All Cores / Negative / magnitude) + CO menu unlock";
    public override string Description =>
        "Unlocks the hidden AM4 Curve Optimizer submenu and all selector / All-Core sign / All-Core magnitude / per-core " +
        "items (ASUS OCMR+0x6A..0x12C, MSI Setup+0x58F..0x5C1 + 0x7C1.., GB/ASUS/X470-F AOD_SETUP+0x170..0x172). " +
        "Mode=Apply applies a preset: Preset=AllCoreNeg (default) sets 'Curve Optimizer' -> All Cores (0x1), " +
        "'All Core Curve Optimizer Sign' -> Negative (0x1) and 'All Core Curve Optimizer Magnitude' -> Magnitude (default 20, " +
        "0..30); Preset=AllCorePos sets Sign -> Positive (0x0); Preset=UnlockOnly leaves every default untouched. Values are " +
        "resolved by option TEXT. Complements uefi.amd-pbo-co-soc-unlock (unhide only) by setting the preset values. " +
        "Per-core items are unlocked only. Default Mode=UnlockOnly (no default rewrite).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the Curve Optimizer menu/items and exports runtime commands; Apply also writes the preset defaults."),
        new("Preset", "Curve Optimizer preset", "AllCoreNeg", ["AllCoreNeg", "AllCorePos", "UnlockOnly"],
            "AllCoreNeg = All Cores + Negative + Magnitude (used when Mode=Apply); AllCorePos = All Cores + Positive + Magnitude; UnlockOnly = never rewrite defaults."),
        new("Magnitude", "All-core Curve Optimizer magnitude", "20", null,
            "0..30 offset counts (COUNT = magnitude, sign from Preset). 20 is aggressive - start at 5-10 and stress-test; values above the IFR max (30) are skipped."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 Curve Optimizer";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(p, "Preset", "AllCoreNeg")}, Magnitude={RecipeSetupHelpers.GetParam(p, "Magnitude", "20")}";

    private static bool IsPerCore(string name) => name.StartsWith("Core ", StringComparison.OrdinalIgnoreCase);

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        // Per-core items: unlock-only, never part of the All-Core preset.
        if (IsPerCore(n))
        {
            note = "per-core item - switch 'Curve Optimizer' to Per Core in BIOS to use it";
            return false;
        }

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "AllCoreNeg");
        bool active = apply && !preset.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);
        if (!active) return TryCurrent(q, out target);

        if (n.Equals("Curve Optimizer", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.OneOf)
        {
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "All Cores", "All Core"))
            {
                target = new Am4Target(v, true);
                return true;
            }
            note = "no 'All Cores' option on this selector";
            return false;
        }
        if (n.Equals("All Core Curve Optimizer Sign", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.OneOf)
        {
            string want = preset.Equals("AllCorePos", StringComparison.OrdinalIgnoreCase) ? "Positive" : "Negative";
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, want))
            {
                target = new Am4Target(v, true);
                return true;
            }
            note = $"no '{want}' option on this selector";
            return false;
        }
        if (n.Equals("All Core Curve Optimizer Magnitude", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.Numeric)
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Magnitude", "20");
            if (!TryNumberParam(raw, out long mag))
            {
                note = $"Magnitude '{raw}' is not an integer";
                return false;
            }
            if (mag < 0)
            {
                note = $"Magnitude {mag} is invalid (0..30)";
                return false;
            }
            if (q.MaxValue is { } max && mag > max)
            {
                note = $"Magnitude {mag} is above the IFR maximum {max} - skipped";
                return false;
            }
            target = new Am4Target(mag, true);
            return true;
        }
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Complements uefi.amd-pbo-co-soc-unlock: that recipe only un-suppresses the PBO / Curve Optimizer / SoC menu set; this recipe sets the Curve Optimizer preset (selector, sign, magnitude).";
        yield return "20 is not a 'safe' value: start at 5-10, stress-test (CoreCycler / y-cruncher), then raise in steps; >=30 / max is silicon lottery. Do not combine with raised SoC/VDDG; X3D parts already run lower VID.";
        yield return "Per-core items (Core N ... Sign/Magnitude) and the Curve Optimizer submenu are unlock-only - switch the selector to Per Core in BIOS to use them.";
        yield return "Magnitude above the IFR maximum (30) is skipped rather than clamped; values are the user's responsibility and no board was flashed here.";
    }
}
