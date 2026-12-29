using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Strictly Intel / non-AMD recipe that disables Undervolt Protection (Plundervolt), IA/SA CEP
/// (Current Excursion Protection), Overclocking Lock, and Power Limit Lock, and unlocks voltage offset /
/// XTU Interface / SVID Behavior controls in UEFI Setup (with Dual-Sync + <c>setup_var_cv</c> / <c>RU.efi</c>).
/// </summary>
public sealed class UndervoltProtectionUnlockRecipe : IParameterizedModRecipe
{
    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockAndApplyDefaults", ["UnlockAndApplyDefaults", "UnlockOnly"],
            "UnlockAndApplyDefaults disables UV Protection/OC Lock/CEP in ROM defaults; UnlockOnly unhides menus without changing defaults."),
        new("DisableCep", "Disable IA/SA CEP", "true", ["true", "false"],
            "Also disable Current Excursion Protection (IA CEP / SA CEP) to prevent clock stretching when undervolting."),
    ];
    private static readonly Regex ProtectionLockPattern = new(
        @"(Under\s*Volt\s*Protection|Plundervolt|Overclocking\s*Lock|OC\s*Lock|Power\s*Limit\s*Lock)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CepPattern = new(
        @"(\bIA\s*CEP\b|\bSA\s*CEP\b|Current\s*Excursion\s*Protection)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VoltageControlPattern = new(
        @"(XTU\s*Interface|Core\s*Voltage\s*Offset|SVID\s*Behavior)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Mode { get; set; } = "UnlockAndApplyDefaults"; // UnlockAndApplyDefaults | UnlockOnly
    public bool DisableCep { get; set; } = true;

    public string Id => "uefi.undervolt-protection-unlock";
    public string Name => "Disable Undervolt Protection, CEP & OC Lock";
    public string Description =>
        "Intel-only: disables Undervolt Protection (Plundervolt), Overclocking Lock, and IA/SA CEP (Current Excursion Protection), unlocks Core Voltage Offset / XTU Interface / SVID Behavior, and exports setup_var_cv + RU.efi commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private enum Role { None, ProtectionLock, Cep, VoltageControl }

    private static Role Classify(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric))
            return Role.None;
        if (ProtectionLockPattern.IsMatch(q.Name) || ProtectionLockPattern.IsMatch(q.Help)) return Role.ProtectionLock;
        if (CepPattern.IsMatch(q.Name) || CepPattern.IsMatch(q.Help)) return Role.Cep;
        if (VoltageControlPattern.IsMatch(q.Name) || VoltageControlPattern.IsMatch(q.Help)) return Role.VoltageControl;
        return Role.None;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (AmdEfsParser.TryParse(image.RawBytes, out _))
            return new ModRecipePreview { IsApplicable = false, Summary = "Intel-only recipe (AMD platform detected)." };

        var matches = setup.AllQuestions.Where(q => Classify(q) != Role.None).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No Undervolt Protection, CEP, OC Lock, or voltage offset controls found." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool disableCep = RecipeSetupHelpers.GetBoolParam(parameters, "DisableCep", DisableCep);
        bool applyDefaults = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} Intel UV/CEP/OC control(s) (Mode={mode}, DisableCep={disableCep}).",
        };

        foreach (var q in matches)
        {
            var role = Classify(q);
            if (applyDefaults && (role == Role.ProtectionLock || (role == Role.Cep && disableCep)))
            {
                long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {dis} ({RecipeSetupHelpers.DescribeOption(q, dis)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, dis, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock visibility & Access=USER on '{q.Name}'.");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (AmdEfsParser.TryParse(image.RawBytes, out _))
            return new ModRecipeResult { Success = false, Error = "Intel-only recipe (AMD platform detected)." };

        var matches = setup.AllQuestions.Where(q => Classify(q) != Role.None).ToList();
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No Undervolt Protection, CEP, or OC Lock options found." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool disableCep = RecipeSetupHelpers.GetBoolParam(parameters, "DisableCep", DisableCep);
        bool applyDefaults = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int updated = 0;

        foreach (var q in matches)
        {
            var role = Classify(q);
            RecipeSetupHelpers.UnlockQuestion(setup, q);
            if (applyDefaults && (role == Role.ProtectionLock || (role == Role.Cep && disableCep)))
            {
                long dis = RecipeSetupHelpers.ResolveDisabledValue(q);
                bool o1 = setup.SetOptimalDefault(q, dis, out _);
                bool o2 = setup.SetFailsafeDefault(q, dis, out _);
                if (o1 || o2) updated++;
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
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared Intel Undervolt Protection / CEP / OC Lock unlock across {matches.Count} option(s) ({updated} default(s) updated, Mode={mode}, DisableCep={disableCep}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
