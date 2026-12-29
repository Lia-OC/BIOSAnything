using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Local base class for the Intel 100–500-series recipe wave (copied from <see cref="SetupToggleRecipeBase"/>
/// so the wave never edits the shared base). Differences from the shared base:
///   • <see cref="MatchesQuestion"/> is overridable to also match <c>SubmenuRef</c> questions
///     ("Thermal Velocity Boost", "OverClocking Performance Menu") and form-scoped rows;
///   • a matched SubmenuRef is unlocked (suppression splice / access level) but never gets a runtime
///     <c>setup_var_cv</c> command — its VarRef is borrowed from the target form with ByteOffset 0, which
///     would otherwise print a bogus write to offset 0;
///   • Mode default is UnlockOnly and the summary uses "option(s)" wording like the shared base.
/// </summary>
public abstract class IntelConsumerRecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ApplyModes = ["Apply", "UnlockOnly"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ModRecipeCategory Category { get; }
    public virtual IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public virtual IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the option and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
    ];

    /// <summary>Question-name pattern this recipe acts on.</summary>
    protected abstract Regex TargetPattern { get; }

    /// <summary>Human label used in summaries, e.g. "Intel AVX ratio/guardband".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Platform gate (Intel 100–500-series consumer desktop for this wave).</summary>
    protected virtual bool IsPlatformSupported(IFirmwareImage image) => true;
    protected virtual string PlatformRejectReason => "This recipe does not apply to this platform.";

    /// <summary>Resolves the target value for a matched question. Return false to skip the question.</summary>
    protected abstract bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value);

    /// <summary>Optional content gate evaluated after the pattern matched.</summary>
    protected virtual string? RejectMatches(IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>When false only the question NAME is matched.</summary>
    protected virtual bool MatchHelpText => false;

    /// <summary>Risk shown in Preview (Warning for every recipe in this wave).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected virtual bool MatchesQuestion(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        && q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-"
        && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0)
        && q.Name.Length <= 80 && !q.Name.Contains(" - ")
        && (TargetPattern.IsMatch(q.Name) || (MatchHelpText && TargetPattern.IsMatch(q.Help)));

    protected static List<SetupQuestion> DistinctMatches(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    private string ModeOf(IReadOnlyDictionary<string, string>? parameters)
    {
        string def = Parameters.FirstOrDefault(p => p.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase))?.DefaultValue ?? "UnlockOnly";
        return RecipeSetupHelpers.GetParam(parameters, "Mode", def);
    }

    private bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !ModeOf(parameters).Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    /// <summary>Runtime commands for real value controls only — a SubmenuRef carries no variable of its own.</summary>
    private static void AppendRuntime(UefiSetupModel setup, SetupQuestion q, long target, List<string> dst)
    {
        if (q.Kind == SetupQuestionKind.SubmenuRef) return;
        RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, dst);
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsPlatformSupported(image))
            return new ModRecipePreview { IsApplicable = false, Summary = PlatformRejectReason };

        var matches = DistinctMatches(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} option found in Setup IFR." };
        if (RejectMatches(matches) is { } rejectPreview)
            return new ModRecipePreview { IsApplicable = false, Summary = rejectPreview };

        bool apply = IsApplyMode(parameters);
        var resolved = new List<(SetupQuestion Q, long Target)>();
        var skippedNames = new List<string>();
        foreach (var q in matches)
        {
            if (TryResolveTarget(q, parameters, out long tv)) resolved.Add((q, tv));
            else skippedNames.Add(q.Name);
        }
        if (resolved.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Found {matches.Count} {TargetLabel} candidate(s) but none is a resolvable control (list selectors / actions are skipped).",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = $"Found {resolved.Count} {TargetLabel} option(s): {string.Join(", ", resolved.Select(r => r.Q.Name.Trim()).Distinct())} (Mode={ModeOf(parameters)}).",
        };
        if (skippedNames.Count > 0)
            preview.Warnings.Add($"Skipped {skippedNames.Count} non-editable candidate(s): {string.Join(", ", skippedNames.Distinct().Take(6))}.");

        foreach (var (q, target) in resolved)
        {
            if (q.Kind == SetupQuestionKind.SubmenuRef)
            {
                preview.PlannedSteps.Add($"Unhide submenu '{q.Name.Trim()}' (visibility only — submenu reference, no runtime variable).");
                continue;
            }
            string label = RecipeSetupHelpers.DescribeOption(q, target);
            if (apply)
                preview.PlannedSteps.Add($"Set '{q.Name}' Optimal & Failsafe default -> {target} ({label}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Unhide '{q.Name}' (default left unchanged; runtime command exported for {target}/{label}).");
            AppendRuntime(setup, q, target, preview.RuntimeCommands);
        }

        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv / RU.efi commands at runtime instead of reflashing SPI!");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsPlatformSupported(image))
            return new ModRecipeResult { Success = false, Error = PlatformRejectReason };

        var matches = DistinctMatches(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };
        if (RejectMatches(matches) is { } rejectPlan)
            return new ModRecipeResult { Success = false, Error = rejectPlan };

        bool apply = IsApplyMode(parameters);
        var runtimeCmds = new List<string>();
        int modified = 0, skipped = 0;

        foreach (var q in matches)
        {
            if (!TryResolveTarget(q, parameters, out long target))
            {
                skipped++;
                continue;
            }
            AppendRuntime(setup, q, target, runtimeCmds);

            if (RecipeSetupHelpers.UnlockQuestion(setup, q))
                modified++;

            if (apply && q.Kind != SetupQuestionKind.SubmenuRef)
            {
                bool o1 = setup.SetOptimalDefault(q, target, out _);
                bool o2 = setup.SetFailsafeDefault(q, target, out _);
                if (o1 || o2) modified++;
            }
        }

        if (matches.Count - skipped == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option had a resolvable target value." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name} for {matches.Count - skipped} option(s) ({modified} change(s); Mode={ModeOf(parameters)}" +
                      (skipped > 0 ? $"; {skipped} skipped" : "") + ").",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
