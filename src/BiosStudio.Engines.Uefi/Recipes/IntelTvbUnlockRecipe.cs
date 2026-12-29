using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Thermal Velocity Boost: unhide the TVB submenu, Overclocking TVB boost profiles, TVB Voltage
/// Optimizations, V-Max Stress, TVB Ratio Clipping and the TVB temperature thresholds
/// (LGA1151 / LGA1200 consumer desktop: Z390 flat + Z490/Z590/B560/H570 full submenu).
/// Matched controls (research/recipe-specs-intel-300-500.md §4 C4):
///   • the "Thermal Velocity Boost" SubmenuRef (Extreme Tweaker) whose literal suppression is (1 == 0);
///   • name-matched items: Overclocking TVB (Auto/Disabled/Enabled/+1Boost Profile/+2Boost Profile,
///     OCMR+0x3BB), TVB Voltage Optimizations (OCMR 3-way + CpuSetup 2-way copies — both written to avoid
///     the split-brain), V-Max Stress / Vmax Stress, TVB Ratio Clipping (OCMR + CpuSetup), TVB Temperature
///     Threshold 0/1 and the Down Bins deltas;
///   • every editable question whose Form is "Thermal Velocity Boost" (the per-core-count table:
///     1..10-Core Active, Temperature A/B, Negative Ratio Offset A/B, Ratio Offset — 77 controls on Z590).
///     Those per-core rows are unlocked only (defaults never rewritten).
/// The per-core rows are further gated at runtime by volatile question Q 0x13CD (OCMR+0x000E 0..10) and by
/// 'Overclocking TVB' — the recipe sets Overclocking TVB to Enabled / +1Boost Profile / +2Boost Profile when
/// asked (parameters OverclockingTvb, TvbVoltageOpt, VmaxStress, TvbRatioClipping, TvbTemp0/1).
/// Default Mode=UnlockOnly; Mode=Apply rewrites defaults only for supplied parameters.
/// </summary>
public sealed class IntelTvbUnlockRecipe : IntelConsumerRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Thermal\s+Velocity\s+Boost|TVB\s+Voltage\s+Optimizations|V-?Max\s+Stress|Overclocking\s+TVB|TVB\s+Ratio\s+Clipping|TVB\s+Temperature\s+Threshold\s+[01]\s+\(degrees\s+C\)|Down\s+Bins\s+\(delta\).*)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string TvbFormTitle = "Thermal Velocity Boost";

    public override string Id => "uefi.intel-tvb-unlock";
    public override string Name => "Thermal Velocity Boost (TVB) submenu unlock";
    public override string Description =>
        "Unlocks the Thermal Velocity Boost submenu and every control of the 'Thermal Velocity Boost' form on " +
        "Z390/Z490/Z590/B560/H570 consumer ASUS boards: Overclocking TVB (Auto / Disabled / Enabled / +1Boost " +
        "Profile / +2Boost Profile; OCMR+0x3BB), TVB Voltage Optimizations (both the 3-way OCMR+0x61 copy and the " +
        "2-way CpuSetup+0x31E copy), V-Max Stress / Vmax Stress, TVB Ratio Clipping (OCMR+0x62 + CpuSetup+0x31D), " +
        "TVB Temperature Threshold 0/1 (CpuSetup+0x3DB/+0x3DC, 0..100 °C), Down Bins deltas and the 77 per-core-count " +
        "table rows (1..10-Core Active, Temperature A/B, Negative Ratio Offset A/B, Ratio Offset). Per-core rows are " +
        "unhide-only; the per-core table stays volatile-gated by Q 0x13CD and 'Overclocking TVB' at runtime. " +
        "Mode=UnlockOnly (default); Mode=Apply writes OverclockingTvb / TvbVoltageOpt / VmaxStress / " +
        "TvbRatioClipping / TvbTemp0 / TvbTemp1 only when supplied (options resolved by text, +1/+2 mapped to " +
        "'+1Boost Profile'/'+2Boost Profile'). Z170/Z270 have no TVB items; Z790 is excluded by the platform gate.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the TVB items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the parameters you supply."),
        new("OverclockingTvb", "Overclocking TVB", "Leave",
            ["Leave", "Auto", "Disabled", "Enabled", "+1", "+2"],
            "Overclocking TVB mode: +1 = '+1Boost Profile', +2 = '+2Boost Profile' (required for the per-core table to become visible at runtime)."),
        new("TvbVoltageOpt", "TVB Voltage Optimizations", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "Sets both the 3-way OCMR and the 2-way CpuSetup copies by option text (Auto only exists on the OCMR copy)."),
        new("VmaxStress", "V-Max Stress", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "Sets V-Max Stress / Vmax Stress by option text."),
        new("TvbRatioClipping", "TVB Ratio Clipping", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "Sets TVB Ratio Clipping by option text; Disabled (= default 0 on the CpuSetup copy) keeps TVB bins un-clipped."),
        new("TvbTemp0", "TVB Temperature Threshold 0 (°C)", "-1",
            Description: "0..100 °C (clamped to maxValue). -1 = leave unchanged."),
        new("TvbTemp1", "TVB Temperature Threshold 1 (°C)", "-1",
            Description: "0..100 °C (clamped to maxValue). -1 = leave unchanged."),
        new("UnhideTvbForm", "Unhide the Thermal Velocity Boost form", "true", ["true", "false"],
            "true (default) matches every editable question of the 'Thermal Velocity Boost' form (per-core-count table); false skips them."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Thermal Velocity Boost";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        if (!IntelConsumerGates.IsIntelConsumerDesktop(image, image.Setup as UefiSetupModel)) return false;
        if (image.Setup is not UefiSetupModel setup) return false;
        return setup.AllQuestions.Any(q =>
            q.Name.Contains("TVB", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("Thermal Velocity Boost", StringComparison.OrdinalIgnoreCase)
            || (q.ParentForm != null && q.ParentForm.Title.Trim().Equals(TvbFormTitle, StringComparison.OrdinalIgnoreCase)));
    }
    protected override string PlatformRejectReason =>
        IntelConsumerGates.RejectReason + " Requires at least one TVB / 'Thermal Velocity Boost' item (Z170/Z270 have none).";

    private static bool IsTvbFormQuestion(SetupQuestion q) =>
        q.ParentForm != null
        && q.ParentForm.Title.Trim().Equals(TvbFormTitle, StringComparison.OrdinalIgnoreCase);

    private static bool IsEditable(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        && q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-"
        && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0)
        && q.Name.Length <= 80 && !q.Name.Contains(" - ");

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        // The TVB submenu reference (Extreme Tweaker) carries its own suppression records.
        if (q.Kind == SetupQuestionKind.SubmenuRef)
            return q.Name.Trim().Equals(TvbFormTitle, StringComparison.OrdinalIgnoreCase);
        if (IsTvbFormQuestion(q) && IsEditable(q)) return true;
        return base.MatchesQuestion(q);
    }

    private static string MapTvbMode(string v)
    {
        string s = v.Trim();
        if (s.Equals("+1", StringComparison.OrdinalIgnoreCase) || s.Equals("+1Boost", StringComparison.OrdinalIgnoreCase)
            || s.Equals("+1Boost Profile", StringComparison.OrdinalIgnoreCase)) return "+1Boost Profile";
        if (s.Equals("+2", StringComparison.OrdinalIgnoreCase) || s.Equals("+2Boost", StringComparison.OrdinalIgnoreCase)
            || s.Equals("+2Boost Profile", StringComparison.OrdinalIgnoreCase)) return "+2Boost Profile";
        return s;
    }

    /// <summary>Resolves a OneOf option by option TEXT; missing label leaves the ROM default.</summary>
    private static long ResolveOneOfText(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string p = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (IntelConsumerGates.IsLeave(p)) return IntelConsumerGates.DefaultTarget(q);
        string label = MapTvbMode(p);
        if (IntelConsumerGates.TryExactText(q, label, out long v)) return v;
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out v, label)) return v;
        return IntelConsumerGates.DefaultTarget(q);
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;

        // SubmenuRef: unlock only (no varstore value).
        if (q.Kind == SetupQuestionKind.SubmenuRef)
        {
            value = 0;
            return true;
        }

        string n = q.Name.Trim();
        bool nameMatched = Pattern.IsMatch(q.Name);
        bool formOnly = !nameMatched && IsTvbFormQuestion(q);

        if (formOnly)
        {
            // Per-core-count table rows: unhide only, never rewrite defaults.
            if (!RecipeSetupHelpers.GetBoolParam(parameters, "UnhideTvbForm", true)) return false;
            value = IntelConsumerGates.DefaultTarget(q);
            return true;
        }

        if (n.Equals("Overclocking TVB", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOneOfText(q, parameters, "OverclockingTvb");
            return true;
        }
        if (n.Equals("TVB Voltage Optimizations", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOneOfText(q, parameters, "TvbVoltageOpt");
            return true;
        }
        if (n.Equals("V-Max Stress", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Vmax Stress", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOneOfText(q, parameters, "VmaxStress");
            return true;
        }
        if (n.Equals("TVB Ratio Clipping", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOneOfText(q, parameters, "TvbRatioClipping");
            return true;
        }

        if (q.Kind == SetupQuestionKind.Numeric)
        {
            if (n.Equals("TVB Temperature Threshold 0 (degrees C)", StringComparison.OrdinalIgnoreCase))
            {
                int t0 = IntelConsumerGates.IntParam(parameters, "TvbTemp0");
                value = t0 >= 0 ? IntelConsumerGates.ClampToQuestion(q, t0) : IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            if (n.Equals("TVB Temperature Threshold 1 (degrees C)", StringComparison.OrdinalIgnoreCase))
            {
                int t1 = IntelConsumerGates.IntParam(parameters, "TvbTemp1");
                value = t1 >= 0 ? IntelConsumerGates.ClampToQuestion(q, t1) : IntelConsumerGates.DefaultTarget(q);
                return true;
            }
        }

        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
