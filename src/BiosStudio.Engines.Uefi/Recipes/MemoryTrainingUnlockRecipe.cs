using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unhides hidden Memory Training, MRC, Memory Timing, DRAM Voltage, Gear Mode, Memory Context Restore,
/// Power Down, tRFC, and XMP/EXPO Setup questions &amp; submenu references.
/// Strictly requires at least 1 hidden/suppressed/restricted memory tuning question.
/// </summary>
public sealed class MemoryTrainingUnlockRecipe : IModRecipe
{
    private static readonly Regex MemPattern = new(
        @"(Memory\s*(Configuration|Training|Timing|Context\s*Restore|Fast\s*Boot|Failure\s*Retry|OC\s*Retry|Test\s*on\s*Warm\s*Boot)|MRC\b|DRAM\s*(Voltage|Timing)|Gear\s*Mode|Power\s*Down(\s*Enable|\s*Mode)?|\btRFC\b|\bXMP\b|\bEXPO\b|DDR\s*Training\s*Runtime\s*Reduction|Runtime\s*Reduction|Robust\s*(Memory\s*)?Training|DDR5?\s*Nitro|Nitro\s+(RX|TX|DFE|Control)|DFE\b|Vref|ODT\b|Preamble|Rx2D|Tx2D|Turn\s*Around(\s*Timing)?|\bTAT\b|Refresh\s*(Interval|Mode|Rate)|Retry\s*Count|Fail\s*Count|\bRetry\b|Valid\s*Days|MRC\s*Fast\s*Boot|Attemp?t\s*Fast\s*Boot|DDR\s*PMU\s*Training|Full\s*Memory\s*Training\s*Prompt|\bCKD\b|CUDIMM|\bRMT\b|Rank\s*Margin\s*Tool|\bRTL\b|\bIOL\b|Tx\s*Eq|Rx\s*Eq|\bCTLE\b|Weak\s*Lock|SPD\s*Write\s*Disable|Comp\s*Override)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.memory-training-unlock";
    public string Name => "Memory Training, Timings & DRAM Voltage Menu Unlock";
    public string Description =>
        "Unhides hidden Memory Configuration, Memory Training, MRC, Memory Timing, DRAM Voltage, Gear Mode, Memory Context Restore, Power Down, tRFC, XMP/EXPO and the DDR5 training knobs (DDR Training Runtime Reduction, Robust Training, DDR5 Nitro, DFE/Vref/ODT, Rx2D/Tx2D, retry counts, PMU Training).";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public static List<SetupQuestion> FindHiddenMemoryQuestions(ISetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions
            .Where(q => RecipePlatformGates.IsEditableOption(q)
                     && (MemPattern.IsMatch(q.Name) || MemPattern.IsMatch(q.Help))
                     && RecipeSetupHelpers.IsHiddenOrLocked(q)));

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindHiddenMemoryQuestions(setup);
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No hidden/locked Memory Training, Timing, or DRAM Voltage options found." };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {matches.Count} hidden/locked memory tuning option(s) ready to unlock.",
        };
        foreach (var q in matches.Take(25))
        {
            preview.PlannedSteps.Add($"Unlock '{q.Name}' (Visibility={q.Visibility}, Access={q.AccessLevel}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
        }
        if (matches.Count > 25)
            preview.PlannedSteps.Add($"... and {matches.Count - 25} more hidden memory tuning option(s).");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindHiddenMemoryQuestions(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No hidden/locked memory tuning options found." };

        var runtimeCmds = new List<string>();
        int unlocked = 0;
        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Summary = $"Unlocked {unlocked} hidden/locked memory tuning option(s).",
            Error = plan.IsEmpty ? "No editable memory tuning suppressions/access entries changed." : null,
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
