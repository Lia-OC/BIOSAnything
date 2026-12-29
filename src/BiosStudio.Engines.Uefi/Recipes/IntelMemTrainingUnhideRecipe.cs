using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unhides the hidden Intel memory-training knobs of the ROG MAXIMUS XII APEX
/// (Z490): every suppressed item of the <c>Memory Training Algorithms</c> form (Relaxed JEDEC Reset
/// during Late Command Training, BitCenter Training, Long FlyBy Mode, SenseAmp Offset Retraining,
/// Comp Optimization Training, Rank Margin Tool, ...) and the suppressed
/// <c>Configure Memory Dynamic Frequency Switching</c> submenu that holds <c>SA GV</c>.
/// IFR-level only: the values / defaults are left untouched.
/// </summary>
public sealed class IntelMemTrainingUnhideRecipe : IModRecipe
{
    public string Id => "uefi.intel-mem-training-unhide";
    public string Name => "Intel Memory Training: unhide hidden algorithm items + SA GV submenu";
    public string Description =>
        "Unsuppresses the hidden items of the 'Memory Training Algorithms' form (e.g. Relaxed JEDEC Reset during Late Command Training, "
        + "BitCenter Training, Long FlyBy Mode, SenseAmp Offset Retraining, Comp Optimization Training) and the suppressed "
        + "'Configure Memory Dynamic Frequency Switching' submenu that contains SA GV / SA GV Low|Mid|High Freq. "
        + "IFR visibility only - no default is changed.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiGeneric,
    ];

    private static readonly Regex FormPattern = new(
        @"^(Memory Training Algorithms|Configure Memory Dynamic Frequency Switching)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsTarget(SetupQuestion q)
    {
        if (q.ParentForm != null && FormPattern.IsMatch(q.ParentForm.Title.Trim())) return true;
        // SubmenuRef questions are named after the form they open (their ParentForm is the caller form).
        return FormPattern.IsMatch(q.Name.Trim());
    }

    private static List<SetupQuestion> Candidates(UefiSetupModel setup) =>
        setup.AllQuestions
            .Where(IsTarget)
            .Where(q => q.Suppressions.Any(s => s.Active && s.CanToggle) || q.Visibility != SetupVisibility.Normal)
            .ToList();

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No editable UEFI HII/IFR Setup model found." };
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "Intel-only recipe (loaded firmware is an AMD platform)." };

        var cands = Candidates(setup);
        if (cands.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No hidden item found in the 'Memory Training Algorithms' / 'Configure Memory Dynamic Frequency Switching' forms.",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = image.Security?.HasBrickRisk == true ? SecuritySeverity.CriticalBrickRisk : SecuritySeverity.Warning,
            Summary = $"Will unhide {cands.Count} hidden memory-training item(s): {string.Join(", ", cands.Select(c => c.Name).Distinct().Take(10))}"
                      + (cands.Count > 10 ? $" (+{cands.Count - 10} more)" : "") + ".",
        };
        foreach (var q in cands)
            preview.PlannedSteps.Add($"Unhide '{q.Name}' ({q.Kind}, QID 0x{q.QuestionId:X4}) - splice early End on its control scope(s).");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Hardware boot verification (Boot Guard / PSB) detected; flashing modified SPI may brick unless verified.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No editable UEFI Setup model loaded." };
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "Intel-only recipe (loaded firmware is an AMD platform)." };

        var cands = Candidates(setup);
        if (cands.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No hidden memory-training item found to unhide." };

        int changed = 0;
        var names = new List<string>();
        foreach (var q in cands)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q))
            {
                changed++;
                names.Add(q.Name);
            }
        }
        if (changed == 0)
            return new ModRecipeResult { Success = false, Error = "Memory-training items were already visible (nothing changed)." };

        var plan = setup.BuildPatchPlan();
        return new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Error = plan.IsEmpty ? "Unhide produced no patch operation." : null,
            Summary = $"Unlocked {changed} memory-training item(s): {string.Join(", ", names.Take(8))}" + (names.Count > 8 ? ", ..." : "") + ".",
            Plan = plan,
        };
    }
}
