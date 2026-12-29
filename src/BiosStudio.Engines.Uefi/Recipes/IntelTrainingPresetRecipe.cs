using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel Memory Training Algorithms OC preset — sets the "Memory Training Algorithms" OneOf items that
/// exist on the board (SaSetup copy and/or OCMR copy) to the community-proven single-rank high-frequency
/// preset (community MAXIMUS XII APEX 0888 mod: boots DDR4-5200 19-19 1T ambient):
///   Disabled: Early Command Training, Early Write Time Centering 2D, Early Read Time Centering 2D,
///             Command Voltage Centering, Rank Margin Tool (single-rank), CMD Drive Strength and Tx
///             Equalization, Trace Centering, Long FlyBy Mode, Relaxed JEDEC Reset during Late Command
///             Training, LPDDR4 Write DQ DQS Retraining, MRC Fast Boot.
///   Enabled : Late Command Training, Force Single Rank, Retrain Margin Check, Round Trip Latency,
///             SenseAmp Offset Training; Margin Check Limit = Both when offered.
/// DualRankStable = same but Rank Margin Tool Enabled.
/// Works on any Intel board that exposes these questions (Z170–Z890, X99/X299, C621/C622, W790) — nothing
/// here is C621-specific. See research/ram-oc-training-practice.md §4/§6 and research/z-training-re.md.
/// </summary>
public sealed class IntelTrainingPresetRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Early\s+Command\s+Training|Late\s+Command\s+Training|Command\s+Voltage\s+Centering|Rank\s+Margin\s+Tool|" +
        @"CMD\s+Drive\s+Strength\s+and\s+Tx\s+Equalization|Trace\s+Centering|LPDDR4\s+Write\s+DQ\s+DQS\s+Retraining|" +
        @"Early\s+Write\s+Time\s+Centering\s+2D|Early\s+Read\s+Time\s+Centering\s+2D|Long\s+FlyBy\s+Mode|" +
        @"Relaxed\s+JEDEC\s+Reset\s+during\s+Late\s+Command\s+Training|MRC\s+Fast\s+Boot|Force\s+Single\s+Rank|" +
        @"Retrain\s+Margin\s+Check|Margin\s+Check\s+Limit|Round\s+Trip\s+Latency|SenseAmp\s+Offset\s+Training)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DisableForSingleRank = new(StringComparer.OrdinalIgnoreCase)
    {
        "Early Command Training",
        "LPDDR4 Write DQ DQS Retraining",
        "Early Write Time Centering 2D",
        "Early Read Time Centering 2D",
        "Command Voltage Centering",
        "Rank Margin Tool",
        "CMD Drive Strength and Tx Equalization",
        "Trace Centering",
        "Long FlyBy Mode",
        "Relaxed JEDEC Reset during Late Command Training",
        "MRC Fast Boot",
    };

    private static readonly HashSet<string> EnableForSingleRank = new(StringComparer.OrdinalIgnoreCase)
    {
        "Late Command Training",
        "Force Single Rank",
        "Retrain Margin Check",
        "Round Trip Latency",
        "SenseAmp Offset Training",
    };

    public override string Id => "uefi.intel-training-oc-preset";
    public override string Name => "Intel Memory Training Algorithms: single-rank high-frequency OC preset";
    public override string Description =>
        "Sets the 'Memory Training Algorithms' items the way the community MAXIMUS XII APEX 0088 mod did for single-rank " +
        "high-frequency RAM OC: ECT / Early 2D centering / Command Voltage Centering / Rank Margin Tool / CMD drive " +
        "strength + TxEQ / Trace Centering / Relaxed JEDEC / Long FlyBy / LPDDR4 retrain / MRC Fast Boot Disabled; " +
        "Late Command Training, Force Single Rank, Retrain Margin Check, Round Trip Latency and SenseAmp Offset " +
        "Training Enabled (Margin Check Limit = Both). DualRankStable = same but Rank Margin Tool Enabled. Any Intel " +
        "board with these questions (Z170–Z890, X99/X299, C621/C622, W790). In UnlockOnly mode only visibility is " +
        "changed and the target values are exported as setup_var_cv runtime commands.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Training preset", "SingleRankHighFreq", ["SingleRankHighFreq", "DualRankStable"],
            "SingleRankHighFreq = Rank Margin Tool Disabled (1 DIMM per channel). DualRankStable = Rank Margin Tool Enabled for dual-rank modules."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel Memory Training Algorithms";
    protected override bool MatchHelpText => false;
    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => "Intel-only recipe (AMD training knobs are owned by AGESA CBS/AOD modules).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "SingleRankHighFreq");
        string name = q.Name.Trim();

        if (name.Equals("Margin Check Limit", StringComparison.OrdinalIgnoreCase))
        {
            var both = q.Options.FirstOrDefault(o => o.Text.Contains("Both", StringComparison.OrdinalIgnoreCase));
            if (both == null) return false;
            value = both.Value;
            return true;
        }

        if (name.Equals("Rank Margin Tool", StringComparison.OrdinalIgnoreCase)
            && preset.Equals("DualRankStable", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasEnableOption(q)) return false;
            value = RecipeSetupHelpers.ResolveEnabledValue(q);
            return true;
        }

        if (EnableForSingleRank.Contains(name))
        {
            if (!HasEnableOption(q)) return false;
            value = RecipeSetupHelpers.ResolveEnabledValue(q);
            return true;
        }
        if (DisableForSingleRank.Contains(name))
        {
            if (!HasDisableOption(q)) return false;
            value = RecipeSetupHelpers.ResolveDisabledValue(q);
            return true;
        }
        return false;
    }
}
