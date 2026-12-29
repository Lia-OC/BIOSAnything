using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unhides hidden CPU Power Limits (PL1/PL2/PL4/Tau), ICCMAX / VR Current Limit, BD PROCHOT, TjMax,
/// C-States, SpeedShift / HWP, and Thermal Configuration options (requires &gt;= 1 hidden match).
/// </summary>
public sealed class PowerThermalLimitsUnlockRecipe : IParameterizedModRecipe
{
    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "UnlockAndDisableBdProchot"],
            "UnlockOnly unhides PL1/PL2/Tau/ICCMAX/PROCHOT/C-States menus; UnlockAndDisableBdProchot also sets BD PROCHOT default to Disabled."),
    ];
    private static readonly Regex PowerThermalPattern = new(
        @"(Power\s*Limit\s*[124]|(Long|Short)\s*Duration\s*(Power\s*Limit|Maintained)|Package\s*Power\s*Time\s*Window|\bICCMAX\b|VR\s*Current\s*Limit|BD\s*PROCHOT|\bTjMax\b|C-?States?|Speed\s*Shift|\bHWP\b|Thermal\s*Configuration)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BdProchotPattern = new(@"BD\s*PROCHOT", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Mode { get; set; } = "UnlockOnly"; // UnlockOnly | UnlockAndDisableBdProchot

    public string Id => "uefi.power-thermal-unlock";
    public string Name => "CPU Power Limits (PL1/PL2/Tau), PROCHOT & C-States Unlock";
    public string Description =>
        "Unhides hidden Power Limit 1/2/4, Package Power Time Window (Tau), ICCMAX / VR Current Limit, BD PROCHOT, TjMax, C-States, SpeedShift/HWP, and Thermal Configuration options.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private static List<SetupQuestion> FindHiddenMatches(ISetupModel setup) =>
        setup.AllQuestions
            .Where(q => (PowerThermalPattern.IsMatch(q.Name) || PowerThermalPattern.IsMatch(q.Help))
                     && RecipeSetupHelpers.IsHiddenOrLocked(q))
            .ToList();

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindHiddenMatches(setup);
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No hidden/locked Power Limit, PROCHOT, or C-States options found." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool disableProchot = mode.Equals("UnlockAndDisableBdProchot", StringComparison.OrdinalIgnoreCase);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = disableProchot ? SecuritySeverity.Warning : SecuritySeverity.Info,
            Summary = $"Found {matches.Count} hidden/locked CPU power & thermal control(s) (Mode={mode}).",
        };
        foreach (var q in matches.Take(25))
        {
            if (disableProchot && BdProchotPattern.IsMatch(q.Name))
            {
                long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {dis} (Disabled).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, dis, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock '{q.Name}' (Visibility={q.Visibility}, Access={q.AccessLevel}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindHiddenMatches(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No hidden/locked Power Limit, PROCHOT, or C-States options found." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool disableProchot = mode.Equals("UnlockAndDisableBdProchot", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int unlocked = 0;
        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            if (disableProchot && BdProchotPattern.IsMatch(q.Name))
            {
                long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
                setup.SetOptimalDefault(q, dis, out _);
                setup.SetFailsafeDefault(q, dis, out _);
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, dis, runtimeCmds);
            }
            else
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Summary = $"Unlocked {unlocked} hidden CPU power/thermal control(s) (Mode={mode}).",
            Error = plan.IsEmpty ? "No editable power/thermal entries changed." : null,
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
