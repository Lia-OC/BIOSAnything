using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared implementation for Setup-option toggle recipes: finds matching HII/IFR questions, unlocks
/// their visibility, sets Optimal/Failsafe defaults to the resolved target value, exports
/// <c>setup_var_cv</c> / <c>amisetupwriter</c> runtime commands and builds the patch plan.
/// Subclasses only declare the question pattern, the target-value resolution and (optionally) a
/// platform gate. Two apply modes are always offered: <c>Apply</c> (defaults + unhide) and
/// <c>UnlockOnly</c> (unhide + runtime commands only, ROM default untouched).
/// </summary>
public abstract class SetupToggleRecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ApplyModes = ["Apply", "UnlockOnly"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ModRecipeCategory Category { get; }
    public virtual IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public virtual IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "Apply", ApplyModes,
            "Apply sets the target ROM defaults and unlocks visibility; UnlockOnly only unhides the option and exports runtime commands."),
    ];

    /// <summary>Question-name / help-text pattern this recipe acts on.</summary>
    protected abstract Regex TargetPattern { get; }

    /// <summary>Human label used in summaries, e.g. "virtualization".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Optional platform gate (e.g. Intel-only / AMD-only).</summary>
    protected virtual bool IsPlatformSupported(IFirmwareImage image) => true;
    protected virtual string PlatformRejectReason => "This recipe does not apply to this platform.";

    /// <summary>Resolves the target value for a matched question. Return false to skip the question.</summary>
    protected abstract bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value);

    /// <summary>
    /// Optional content gate evaluated after the pattern matched: return a reason string to reject the
    /// whole image (IsApplicable=false), or null to continue. Lets a recipe demand that the matches include
    /// a real target rather than only loosely related knobs (e.g. dram-voltage-unlock requires at least one
    /// DRAM/DIMM/VDDQ/VPP rail; a bare AOD 'SoC Voltage' VDD_SOC knob is not a DRAM voltage control).
    /// </summary>
    protected virtual string? RejectMatches(IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>When false only the question NAME is matched (helps avoid touching action items / unrelated options whose help text mentions the keyword).</summary>
    protected virtual bool MatchHelpText => true;

    /// <summary>
    /// Risk shown in Preview (default Info). Training-result modifiers and impedance/voltage-shaping presets
    /// override this to Warning: they can stop a kit from training (research/memory-oc-community-methods.md §4).
    /// </summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected virtual bool MatchesQuestion(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        // QC D14: unresolved SubmenuRefs / VarStore "-" entries (AMD CBS/AOD/PBS before the HII merge) must not match.
        && q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-"
        // A OneOf with no option list is a suppressed SubmenuRef / container stub, not an editable toggle:
        // it cannot be resolved to a value and used to make a recipe READY with nothing to change.
        && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0)
        // QC D8: mis-bound AMI string packages produce help-text-shaped names ("Enable - Enables …"); skip them.
        && q.Name.Length <= 80 && !q.Name.Contains(" - ")
        && (TargetPattern.IsMatch(q.Name) || (MatchHelpText && TargetPattern.IsMatch(q.Help)));

    /// <summary>True when the question offers a Disabled/Off style option (i.e. it is a toggle, not a list selector).</summary>
    protected static bool HasDisableOption(SetupQuestion q) =>
        q.Options.Any(o => RecipeSetupHelpers.IsDisabledLabel(o.Text));

    /// <summary>True when the question offers an Enabled/On style option.</summary>
    protected static bool HasEnableOption(SetupQuestion q) =>
        q.Options.Any(o => RecipeSetupHelpers.IsEnabledLabel(o.Text));

    /// <summary>
    /// Collapses duplicate HII copies of the same control (same VarStore + byte offset seen twice) so a
    /// recipe previews/plans/writes each control once. Without this, boards that ship a form in two modules
    /// listed the same option twice and emitted the identical setup_var_cv command twice.
    /// </summary>
    protected static List<SetupQuestion> DistinctMatches(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    protected static bool IsAmdImage(IFirmwareImage image) => AmdEfsParser.TryParse(image.RawBytes, out _);

    private string ModeOf(IReadOnlyDictionary<string, string>? parameters)
    {
        string def = Parameters.FirstOrDefault(p => p.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase))?.DefaultValue ?? "Apply";
        return RecipeSetupHelpers.GetParam(parameters, "Mode", def);
    }

    private bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !ModeOf(parameters).Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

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
                Summary = $"Found {matches.Count} {TargetLabel} candidate(s) but none is a resolvable toggle (list selectors / actions are skipped).",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = $"Found {resolved.Count} {TargetLabel} option(s): {string.Join(", ", resolved.Select(r => r.Q.Name).Distinct())} (Mode={ModeOf(parameters)}).",
        };
        if (skippedNames.Count > 0)
            preview.Warnings.Add($"Skipped {skippedNames.Count} non-toggle candidate(s): {string.Join(", ", skippedNames.Distinct().Take(6))}.");

        foreach (var (q, target) in resolved)
        {
            string label = RecipeSetupHelpers.DescribeOption(q, target);
            if (apply)
                preview.PlannedSteps.Add($"Set '{q.Name}' Optimal & Failsafe default -> {target} ({label}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Unhide '{q.Name}' (default left unchanged; runtime command exported for {target}/{label}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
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
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);

            if (RecipeSetupHelpers.UnlockQuestion(setup, q))
                modified++;

            if (apply)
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
