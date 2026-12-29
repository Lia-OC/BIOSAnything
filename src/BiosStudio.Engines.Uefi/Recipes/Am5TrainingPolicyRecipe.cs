using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD AM5 DDR5 training policy (Zen 4 / Zen 5). Same intent as the Intel DDR5 policy but the knobs are
/// AGESA/AOD names, mirrored into the AMI Setup/OCMR model by ASUS (TUF B850M-PLUS WIFI 1816, verified) and
/// MSI (X870E CARBON, research/memory-oc-community-methods.md §1.5):
///   DDR5 Nitro Mode (OCMR+0x33F, Q_01D8, Suppressed), Nitro RX Data (+0x341) / TX Data (+0x342) /
///   Control Line (+0x343), Nitro Rx/Tx Burst Length (+0x344 / +0x345), DDR5 Robust Training Mode (+0x340),
///   DFE Read Training, RX2D_DFE (+0x34A), TX2D_DFE (+0x34E), Power Down Enable (+0x32A),
///   Gear Down Mode (+0x333), Memory Context Restore (+0x32B), DDR Training Runtime Reduction (+0x33E).
/// Preset=Training (default, the OCN/overclock.net full-train recipe): Nitro Enabled with RX 1 / TX 2 /
///   Control 1 and Rx/Tx Burst 8x/8x, Robust Enabled, DFE Read Enabled, Power Down / Gear Down / Memory
///   Context Restore / DDR Training Runtime Reduction Disabled. RX2D_DFE / TX2D_DFE unlocked and kept.
/// Preset=Daily: Memory Context Restore + Power Down Enable Enabled (fast POST), everything else kept.
/// Option encodings differ per vendor (ASUS Auto=0xFF, Disabled=0x1 for Gear Down Mode) so every value is
/// resolved by option text. Mode=UnlockOnly default. See research/memory-oc-community-methods.md §4 R13 and
/// research/memory-oc-amd-deep.md §6 (AMD Ryzen Master DDR Nitro Mode definitions).
/// </summary>
public sealed class Am5TrainingPolicyRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(DDR5\s+Nitro\s+Mode|DDR5\s+Robust\s+Training\s+Mode|Nitro\s+(RX|TX)\s+Data|Nitro\s+Control\s+Line" +
        @"|Nitro\s+(Rx|Tx)\s+Burst\s+Length|RX2D_DFE|TX2D_DFE|DFE\s+Read\s+Training|Power\s+Down\s+Enable" +
        @"|Gear\s+Down\s+Mode|Memory\s+Context\s+Restore|DDR\s+Training\s+Runtime\s+Reduction)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Training-preset label targets (resolved by text; "1"/"2"/"8x" are the literal Nitro option labels).</summary>
    private static readonly Dictionary<string, string[]> TrainingLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        // ASUS spells these "Enabled"/"Disabled"; the AGESA AOD modules spell them "Enable"/"Disable" (0x1/0x0).
        ["DDR5 Nitro Mode"] = ["Enabled", "Enable"],
        ["DDR5 Robust Training Mode"] = ["Enabled", "Enable"],
        ["Nitro RX Data"] = ["1"],
        ["Nitro TX Data"] = ["2"],
        ["Nitro Control Line"] = ["1"],
        ["Nitro Rx Burst Length"] = ["8x"],
        ["Nitro Tx Burst Length"] = ["8x"],
        ["DFE Read Training"] = ["Enabled", "Enable"],
        ["Power Down Enable"] = ["Disabled", "Disable", "Off"],
        ["Gear Down Mode"] = ["Disabled", "Disable"],
        ["Memory Context Restore"] = ["Disabled", "Disable"],
        ["DDR Training Runtime Reduction"] = ["Disabled", "Disable"],
    };

    /// <summary>Daily-preset label targets: fast POST (memory context reuse), rest kept.</summary>
    private static readonly Dictionary<string, string[]> DailyLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Memory Context Restore"] = ["Enabled", "Enable"],
        ["Power Down Enable"] = ["Enabled", "Enable"],
    };

    public override string Id => "uefi.amd-am5-training-policy";
    public override string Name => "AMD AM5 DDR5 training policy (Nitro, Robust, DFE, GDM, Power Down, MCR, DTRR)";
    public override string Description =>
        "Unlocks and sets the AMD AM5 (Zen 4/5) DDR5 training policy: DDR5 Nitro Mode + Nitro RX/TX Data + Nitro " +
        "Control Line + Nitro Rx/Tx Burst Length, DDR5 Robust Training Mode, DFE Read Training, RX2D_DFE/TX2D_DFE, " +
        "Power Down Enable, Gear Down Mode, Memory Context Restore and DDR Training Runtime Reduction. " +
        "Preset=Training (default): Nitro Enabled (RX 1 / TX 2 / Control Line 1, burst 8x/8x), Robust + DFE Read " +
        "Enabled, Power Down / Gear Down / MCR / DTRR Disabled — the community full-retrain recipe. " +
        "Preset=Daily: MCR + Power Down Enabled (fast boot), everything else kept. Options are resolved by text " +
        "(ASUS Auto=0xFF, Gear Down Mode Disabled=0x1). UnlockOnly (default) exports runtime commands; Apply " +
        "rewrites the ROM defaults.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Training policy", "Training", ["Training", "Daily"],
            "Training = full-retrain OC preset (Nitro on, Robust/DFE on, Power Down/GDM/MCR/DTRR off); Daily = Memory Context Restore + Power Down Enable Enabled, rest kept."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 DDR5 training policy";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsAm5TrainingPlatform(image, setup);
    protected override string PlatformRejectReason =>
        "AM5-only recipe (requires an AMD AM5/DDR5 image with the Nitro / Memory Context Restore training knobs; AM4, Intel and AMD HEDT/EPYC boards have none of them).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    private static bool TryKeep(SetupQuestion q, out long value)
    {
        if (q.OptimalDefault is long cur)
        {
            value = cur;
            return true;
        }
        value = 0;
        return false;
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Training").Trim();
        string name = q.Name.Trim();
        bool daily = preset.Equals("Daily", StringComparison.OrdinalIgnoreCase);

        var map = daily ? DailyLabels : TrainingLabels;
        if (map.TryGetValue(name, out var labels))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, labels);

        // Not covered by the preset (RX2D_DFE / TX2D_DFE, or the other preset's items): unlock + keep.
        return TryKeep(q, out value);
    }
}
