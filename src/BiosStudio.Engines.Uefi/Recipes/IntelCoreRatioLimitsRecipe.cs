using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel per-core &amp; turbo ratio limits (LGA1151 / LGA1200 consumer desktop: Z170 … Z590, B560/H570).
/// Matched controls (research/recipe-specs-intel-300-500.md §4 C2):
///   • "CPU Core Ratio" (OneOf: Auto / Sync All Cores / By Core Usage / Per Core / AI Optimized, OCMR)
///   • "Per Core Ratio Override" (CpuSetup, Disabled/Enabled) and "Core Ratio Extension Mode"
///   • "Core N Max Ratio" (CpuSetup, 0..120; Z490-3401 / Z590 only — absent on Z490-0088 launch BIOS)
///   • "Turbo Ratio Limit CoreN" / "Turbo Ratio Limit CoreN (TRLC)" (CpuSetup, 0..255) and
///     "Turbo Ratio Limit RatioN (TRLR)" (CpuSetup, 0..83/0..255)
///   • "N-Core Ratio Limit Override" (Z170/Z270/Z390 Setup numerics, 0..83 / 0..255)
/// The ASUS "N-Core Ratio Limit" / "CoreN Specific Ratio Limit" / "Turbo Ratio Limit 0..7" Strings are
/// text mirrors and are skipped (the firmware reads the numerics).
/// Params: Ratio=NN + Cores=All|N (+ PerCore, Sync, ExtensionMode). Default Mode=UnlockOnly; Mode=Apply only
/// rewrites defaults for parameters that were supplied, clamping Ratio to each question's declared maxValue.
/// </summary>
public sealed class IntelCoreRatioLimitsRecipe : IntelConsumerRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(\d+\s*-?\s*Core\s+Ratio\s+Limit(\s+Override)?|Turbo\s+Ratio\s+Limit\s+(\d+|Core\d+|Ratio\d+)\s*(\(TRL[CR]\))?|Core\s+\d+\s+Max\s+Ratio|Per\s+Core\s+Ratio\s+Override|Core\s+Ratio\s+Extension\s+Mode|CPU\s+Core\s+Ratio|Core\d+\s+Specific\s+Ratio\s+Limit)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CoreMaxRatio = new(@"^Core\s+(\d+)\s+Max\s+Ratio$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrlCore = new(@"^Turbo\s+Ratio\s+Limit\s+Core(\d+)(\s*\(TRLC\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrlRatio = new(@"^Turbo\s+Ratio\s+Limit\s+Ratio(\d+)(\s*\(TRLR\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NxCoreOverride = new(@"^(\d+)\s*-?\s*Core\s+Ratio\s+Limit\s+Override$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-core-ratio-limits";
    public override string Name => "Intel Per-Core / Turbo Ratio Limits (Core N Max Ratio, TRLC/TRLR, Sync All Cores)";
    public override string Description =>
        "Unlocks and (optionally) sets the Intel per-core / turbo ratio limits on 100–500-series consumer ASUS boards: " +
        "'CPU Core Ratio' (OCMR+0x390 on Z590: Auto / Sync All Cores / By Core Usage / AI Optimized), " +
        "'Per Core Ratio Override' (CpuSetup+0x291), 'Core N Max Ratio' (CpuSetup+0x292..0x29B, 0..120), " +
        "'Turbo Ratio Limit Core0..7' (Setup/CpuSetup+0xE7..0xEE, 0..255), 'Turbo Ratio Limit Ratio0..7 (TRLR)' " +
        "(+0xD7..0xDE, 0..83), 'N-Core Ratio Limit Override' (Z390/Z170/Z270 numerics) and 'Core Ratio Extension Mode'. " +
        "The ASUS 'N-Core Ratio Limit' / 'CoreN Specific Ratio Limit' / 'Turbo Ratio Limit 0..7' text Strings are skipped " +
        "(the firmware reads the numerics). Mode=UnlockOnly (default) is a pure unhide; Mode=Apply writes Ratio " +
        "(clamped to each question's maxValue) when Ratio=NN is supplied, with Cores=All (default) applying to every " +
        "matched numeric or Cores=N limiting the write to the knob labelled N; PerCore=true sets 'Per Core Ratio " +
        "Override'=Enabled (required for Core N Max Ratio to be honoured), Sync=SyncAll sets 'CPU Core Ratio'='Sync All " +
        "Cores', ExtensionMode=true enables 'Core Ratio Extension Mode'.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the ratio items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the parameters you supply."),
        new("Ratio", "Target ratio (0 = Auto)", "-1",
            Description: "Ratio limit to write (e.g. 50 for 5.0 GHz; clamped to each question's declared maxValue: 120 for Core N Max Ratio, 83/255 for TRLR/TRLC). -1 = leave unchanged."),
        new("Cores", "Which cores to apply Ratio to", "All",
            Description: "All (default) writes every matched per-core/turbo ratio numeric; N limits the write to the knob whose label ends in N (e.g. Core 3 Max Ratio)."),
        new("PerCore", "Per Core Ratio Override", "Leave", ["Leave", "true", "false"],
            "true sets 'Per Core Ratio Override'=Enabled; false sets Disabled; Leave keeps the ROM default."),
        new("Sync", "CPU Core Ratio mode", "Leave", ["Leave", "Auto", "SyncAll", "ByCore"],
            "SyncAll selects 'Sync All Cores'; ByCore selects 'By Core Usage' (or 'Per Core' on Z170/Z270); Auto selects 'Auto'; Leave keeps the ROM default."),
        new("ExtensionMode", "Core Ratio Extension Mode", "Leave", ["Leave", "true", "false"],
            "true enables 'Core Ratio Extension Mode'; false disables it; Leave keeps the ROM default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel per-core/turbo ratio";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        IntelConsumerGates.IsIntelConsumerDesktop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => IntelConsumerGates.RejectReason;

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind != SetupQuestionKind.String;

    /// <summary>Core index encoded in a per-core knob name, or -1 when the knob is not core-indexed.</summary>
    private static int CoreIndex(string trimmedName)
    {
        Match m = CoreMaxRatio.Match(trimmedName);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = TrlCore.Match(trimmedName);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = TrlRatio.Match(trimmedName);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = NxCoreOverride.Match(trimmedName);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        return -1;
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Kind == SetupQuestionKind.String) return false;

        string n = q.Name.Trim();
        string ratioRaw = RecipeSetupHelpers.GetParam(parameters, "Ratio", "-1");
        int ratio = IntelConsumerGates.IntParam(parameters, "Ratio", -1);
        string cores = RecipeSetupHelpers.GetParam(parameters, "Cores", "All").Trim();

        // Numeric ratio knobs (Core N Max Ratio / TRLC / TRLR / N-Core Ratio Limit Override).
        if (q.Kind == SetupQuestionKind.Numeric && CoreIndex(n) is int idx && idx >= 0)
        {
            if (ratio < 0 || ratioRaw.Length == 0)
            {
                value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            if (!cores.Equals("All", StringComparison.OrdinalIgnoreCase)
                && (!int.TryParse(cores, out int only) || only != idx))
            {
                value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            value = IntelConsumerGates.ClampToQuestion(q, ratio);
            return true;
        }

        if (q.Kind == SetupQuestionKind.OneOf)
        {
            if (n.Equals("CPU Core Ratio", StringComparison.OrdinalIgnoreCase))
            {
                string sync = RecipeSetupHelpers.GetParam(parameters, "Sync", "Leave");
                if (IntelConsumerGates.IsLeave(sync)) { value = IntelConsumerGates.DefaultTarget(q); return true; }
                bool ok = sync.Equals("SyncAll", StringComparison.OrdinalIgnoreCase)
                    ? RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Sync All Cores")
                    : sync.Equals("ByCore", StringComparison.OrdinalIgnoreCase)
                        ? RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "By Core Usage", "Per Core")
                        : sync.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                          && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Auto");
                if (!ok) value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }

            if (n.Equals("Per Core Ratio Override", StringComparison.OrdinalIgnoreCase)
                || n.Equals("Core Ratio Extension Mode", StringComparison.OrdinalIgnoreCase))
            {
                bool isPerCore = n.StartsWith("Per Core", StringComparison.OrdinalIgnoreCase);
                string param = RecipeSetupHelpers.GetParam(parameters, isPerCore ? "PerCore" : "ExtensionMode", "Leave");
                if (IntelConsumerGates.IsLeave(param)) { value = IntelConsumerGates.DefaultTarget(q); return true; }
                if (!IntelConsumerGates.TryOnOff(q, IntelConsumerGates.IsTrue(param), out value))
                    value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }
        }

        // Any other matched control (OneOf selector variants, etc.): keep the ROM default.
        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
