using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Pure UEFI Boot Cleanup recipe: unlocks &amp; disables <c>CSM Support</c> and <c>Wait For 'F1' If Error</c>,
/// and unhides <c>Fast Boot</c> visibility for clean headless/GOP booting.
/// </summary>
public sealed class CsmAndBootCleanupRecipe : IModRecipe
{
    private static readonly Regex CsmPattern = new(@"\bCSM\s*Support\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex F1Pattern = new(@"Wait\s*For\s*'?F1'?\s*If\s*Error", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FastBootPattern = new(@"\bFast\s*Boot\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.csm-boot-cleanup";
    public string Name => "Pure UEFI Boot Cleanup (Disable CSM & F1 Error Halt)";
    public string Description =>
        "Disables CSM Support and Wait For 'F1' If Error in UEFI Setup defaults (with NVRAM Dual-Sync) and unlocks Fast Boot visibility for clean UEFI GOP boots.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private static List<SetupQuestion> FindMatches(ISetupModel setup) =>
        setup.AllQuestions
            .Where(q => q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox
                     && (CsmPattern.IsMatch(q.Name) || F1Pattern.IsMatch(q.Name) || FastBootPattern.IsMatch(q.Name)))
            .ToList();

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindMatches(setup);
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No CSM Support, Wait For 'F1' If Error, or Fast Boot options found." };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {matches.Count} boot cleanup option(s): {string.Join(", ", matches.Select(m => m.Name).Distinct())}.",
        };
        foreach (var q in matches)
        {
            if (FastBootPattern.IsMatch(q.Name))
            {
                preview.PlannedSteps.Add($"Unlock visibility & Access=USER on '{q.Name}'.");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
            else
            {
                long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {dis} ({RecipeSetupHelpers.DescribeOption(q, dis)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, dis, preview.RuntimeCommands);
            }
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindMatches(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No CSM Support, F1 Error Halt, or Fast Boot options found." };

        var runtimeCmds = new List<string>();
        int updated = 0;
        foreach (var q in matches)
        {
            RecipeSetupHelpers.UnlockQuestion(setup, q);
            if (FastBootPattern.IsMatch(q.Name))
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
                continue;
            }
            long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
            bool o1 = setup.SetOptimalDefault(q, dis, out _);
            bool o2 = setup.SetFailsafeDefault(q, dis, out _);
            if (o1 || o2) updated++;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, dis, runtimeCmds);
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared Pure UEFI Boot Cleanup across {matches.Count} option(s) ({updated} default(s) updated).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
