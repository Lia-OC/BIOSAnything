using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared implementation for the Training-wave recipes (research/memory-training-mods-deep-2026-12-27.md §4
/// C1–C4). Modelled on <see cref="SetupToggleRecipeBase"/> (same <c>Mode=Apply|UnlockOnly</c> contract, same
/// <see cref="RecipeSetupHelpers.UnlockQuestion"/> / <c>SetOptimalDefault</c> / runtime-command helpers) and adds
/// the three things a training policy needs on top of a plain toggle recipe:
/// <list type="bullet">
/// <item><description><b>Unlock-only extras</b> — questions that are matched only to be made visible and are NOT
/// counted as value targets (e.g. <c>MRC Memory Scrubbing</c>, the <c>DDR PMU Training</c> submenu refs).</description></item>
/// <item><description><b>String twins</b> — AMI exposes the <c>Mrc Training Loop Count</c> numeric a second time as an
/// EFI_IFR_STRING. The twin is unlocked and counted, but its default is never rewritten: the default writers patch
/// IFR OneOf/CheckBox flags, the SetupData <c>+53</c> byte and the varstore slice at <c>ByteOffset</c>, all of which
/// would corrupt a string record.</description></item>
/// <item><description><b>Numeric / enum "keep"</b> — knobs that must be exposed but left at the firmware default
/// (option-text resolution returns the current default rather than inventing a value).</description></item>
/// </list>
/// Option values are always resolved by option TEXT (Enabled/Enable, Disabled/Disable, "Both", "Margin 2D", "8x", ...);
/// the vendor value encodings differ per store (ASUS OCMR <c>Auto=0xFF</c>, Gear Down / burst values 0..3, ...).
/// </summary>
public abstract class TrainingRecipeBase : IParameterizedModRecipe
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
            "UnlockOnly (default) only unhides the option and exports runtime commands; Apply also sets the target ROM defaults and unlocks visibility."),
    ];

    /// <summary>Question-name pattern of the value targets. Applied to the raw IFR name (leading spaces allowed via <c>^\s*</c>).</summary>
    protected abstract Regex TargetPattern { get; }

    /// <summary>
    /// Optional question-name pattern of items that are only unlocked (made visible) and never counted as value
    /// targets or default-written. Evaluated only for questions the <see cref="TargetPattern"/> does not claim.
    /// </summary>
    protected virtual Regex? UnlockOnlyPattern => null;

    /// <summary>Human label used in summaries, e.g. "Intel full-retrain".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Also match EFI_IFR_STRING questions (C3 counts/unhides the <c>Mrc Training Loop Count</c> String twin).</summary>
    protected virtual bool AllowStringQuestions => false;

    /// <summary>Also match SubmenuRef questions — only ever as unlock-only extras (C4 unhides the <c>DDR PMU Training</c> submenu).</summary>
    protected virtual bool AllowSubmenuRefUnlock => false;

    /// <summary>When false only the question NAME is matched (the training policy names are distinctive; help text is generic prose).</summary>
    protected virtual bool MatchHelpText => false;

    /// <summary>Risk shown in Preview. Training policies and diagnostic margin/RMT recipes state Warning by default.</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Optional advisory line appended to <see cref="ModRecipePreview.Warnings"/>.</summary>
    protected virtual string? AdvisoryWarning => null;

    /// <summary>Optional platform gate (Intel desktop / AMD / AM5).</summary>
    protected virtual bool IsPlatformSupported(IFirmwareImage image) => true;
    protected virtual string PlatformRejectReason => "This recipe does not apply to this platform.";

    /// <summary>Resolves the target value for a matched target question. Return false to skip it.</summary>
    protected abstract bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value);

    /// <summary>
    /// Extra target-name rule for questions that are not in <see cref="TargetPattern"/> (e.g. the Z890 rename
    /// <c>Fast Boot</c> at <c>SaSetup+0x1C1</c>, which must be told apart from the Setup-varstore OS boot toggle).
    /// </summary>
    protected virtual bool IsExtraTarget(SetupQuestion q) => false;

    // ---------------------------------------------------------------- matching helpers

    private static bool KindAllowed(SetupQuestion q, bool allowString, bool allowRef) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        || (allowString && q.Kind == SetupQuestionKind.String)
        || (allowRef && q.Kind == SetupQuestionKind.SubmenuRef);

    private bool IsTargetMatch(SetupQuestion q)
    {
        if (q.Kind == SetupQuestionKind.SubmenuRef) return false;
        return TargetPattern.IsMatch(q.Name) || IsExtraTarget(q) || (MatchHelpText && TargetPattern.IsMatch(q.Help));
    }

    private bool IsUnlockOnlyMatch(SetupQuestion q)
    {
        if (UnlockOnlyPattern == null || IsTargetMatch(q)) return false;
        return UnlockOnlyPattern.IsMatch(q.Name) || (MatchHelpText && UnlockOnlyPattern.IsMatch(q.Help));
    }

    /// <summary>A question this recipe acts on: a resolvable target or an unlock-only extra.</summary>
    protected virtual bool MatchesQuestion(SetupQuestion q)
    {
        if (!KindAllowed(q, AllowStringQuestions, AllowSubmenuRefUnlock)) return false;
        // Unresolved SubmenuRefs / VarStore "-" entries (AMD CBS/AOD/PBS before the HII merge) are not editable.
        if (q.VarRef == null || string.IsNullOrEmpty(q.VarRef.VarStoreName) || q.VarRef.VarStoreName == "-") return false;
        // A OneOf with no option list is a container stub, not an editable toggle.
        if (q.Kind == SetupQuestionKind.OneOf && q.Options.Count == 0) return false;
        // Mis-bound AMI string packages produce help-text-shaped names ("Enable - Enables ..."); skip them.
        if (q.Name.Length > 80 || q.Name.Contains(" - ")) return false;
        if (q.Kind == SetupQuestionKind.SubmenuRef) return IsUnlockOnlyMatch(q);
        return IsTargetMatch(q) || IsUnlockOnlyMatch(q);
    }

    protected static List<SetupQuestion> DistinctMatches(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    /// <summary>
    /// Splits the matched questions into the distinct controls (keyed by varstore + offset + kind + options, see
    /// <see cref="RecipePlatformGates.DistinctControls"/>) and the duplicate HII copies that share that exact key.
    /// AMI boards ship the same form in several modules and ASUS duplicates SaSetup questions in its OCMR mirror, so
    /// one control can have 2+ question records at the same varstore byte (e.g. z790hero <c>MRC Fast Boot</c> at
    /// SaSetup+0x191, <c>Margin Check Limit</c> / <c>Margin Limit Check L2</c> at SaSetup+0x412/+0x413). The distinct
    /// list defines the recipe's target count; the duplicates are unlocked (and, in Apply mode, set to the same
    /// resolved value) so every IFR copy of the control agrees — "write both".
    /// </summary>
    private static List<SetupQuestion> DistinctWithDuplicates(List<SetupQuestion> all, out List<SetupQuestion> duplicates)
    {
        var distinct = DistinctMatches(all);
        var kept = new HashSet<SetupQuestion>(distinct, ReferenceEqualityComparer.Instance);
        duplicates = all.Where(q => !kept.Contains(q)).ToList();
        return distinct;
    }

    // ---------------------------------------------------------------- value helpers

    /// <summary>True when a OneOf offers a Disabled/Off style option.</summary>
    protected static bool HasDisableOption(SetupQuestion q) =>
        q.Options.Any(o => RecipeSetupHelpers.IsDisabledLabel(o.Text));

    /// <summary>True when a OneOf offers an Enabled/On style option.</summary>
    protected static bool HasEnableOption(SetupQuestion q) =>
        q.Options.Any(o => RecipeSetupHelpers.IsEnabledLabel(o.Text));

    /// <summary>Resolve a Disabled/Off option by text (Disabled, Disable, Off).</summary>
    protected static bool TryDisabled(SetupQuestion q, out long value) =>
        RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Disabled", "Disable", "Off");

    /// <summary>Resolve an Enabled/On option by text (Enabled, Enable, On).</summary>
    protected static bool TryEnabled(SetupQuestion q, out long value) =>
        RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Enabled", "Enable", "On");

    /// <summary>
    /// Keep the firmware default: the option flagged optimal (OneOf), else OptimalDefault, else the first option.
    /// Never invents a value and never returns true without a real value (a skipped question is reported in the preview).
    /// </summary>
    protected static bool TryKeep(SetupQuestion q, out long value)
    {
        // EFI_IFR_STRING (the Mrc Training Loop Count twin): never default-written, so a null IFR default is fine —
        // the item is still resolvable (unlock + count) with the firmware-backed value 0 in its runtime hint.
        if (q.Kind == SetupQuestionKind.String) { value = q.OptimalDefault ?? 0; return true; }
        if (q.Kind == SetupQuestionKind.OneOf)
        {
            var opt = q.Options.FirstOrDefault(o => o.IsOptimalDefault);
            if (opt != null) { value = opt.Value; return true; }
            if (q.OptimalDefault is long cur && q.Options.Any(o => o.Value == cur)) { value = cur; return true; }
            if (q.Options.Count > 0) { value = q.Options[0].Value; return true; }
            value = 0;
            return false;
        }
        if (q.OptimalDefault is long d) { value = d; return true; }
        value = 0;
        return false;
    }

    /// <summary>Clamp a desired Numeric value to the question's IFR range (min/max are the IFR G0/G1 fields).</summary>
    protected static long ClampNumeric(SetupQuestion q, long desired)
    {
        long min = q.MinValue ?? long.MinValue;
        long max = q.MaxValue ?? long.MaxValue;
        if (min > max) (min, max) = (max, min);
        return Math.Clamp(desired, min, max);
    }

    protected static string Describe(SetupQuestion q, long value)
    {
        if (q.Kind == SetupQuestionKind.OneOf)
        {
            var opt = q.Options.FirstOrDefault(o => o.Value == value);
            if (opt != null) return opt.Text;
        }
        return q.Kind is SetupQuestionKind.Numeric or SetupQuestionKind.String ? value.ToString() : $"0x{value:X}";
    }

    // ---------------------------------------------------------------- parameters

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    private bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !ModeOf(parameters).Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    /// <summary>Current value of the recipe's Preset parameter when it declares one (else null).</summary>
    protected string? PresetOf(IReadOnlyDictionary<string, string>? parameters)
    {
        var p = Parameters.FirstOrDefault(x => x.Key.Equals("Preset", StringComparison.OrdinalIgnoreCase));
        return p == null ? null : RecipeSetupHelpers.GetParam(parameters, "Preset", p.DefaultValue);
    }

    private string ParamSuffix(IReadOnlyDictionary<string, string>? parameters)
    {
        string? preset = PresetOf(parameters);
        return $"Mode={ModeOf(parameters)}" + (preset == null ? "" : $"; Preset={preset}");
    }

    // ---------------------------------------------------------------- preview / plan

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

        var matches = DistinctWithDuplicates(setup.AllQuestions.Where(MatchesQuestion).ToList(), out var duplicates);
        var targets = matches.Where(q => !IsUnlockOnlyMatch(q)).ToList();
        var extras = matches.Where(IsUnlockOnlyMatch).ToList();
        var dupTargets = duplicates.Where(q => !IsUnlockOnlyMatch(q)).ToList();
        var dupExtras = duplicates.Where(IsUnlockOnlyMatch).ToList();
        if (targets.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} option found in Setup IFR." };

        bool apply = IsApplyMode(parameters);
        var resolved = new List<(SetupQuestion Q, long Target)>();
        var skippedNames = new List<string>();
        foreach (var q in targets)
        {
            if (TryResolveTarget(q, parameters, out long tv)) resolved.Add((q, tv));
            else skippedNames.Add(q.Name.Trim());
        }
        if (resolved.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Found {targets.Count} {TargetLabel} candidate(s) but none is a resolvable toggle (list selectors / actions are skipped).",
            };

        var distinctNames = resolved.Select(r => r.Q.Name.Trim()).Distinct().ToList();
        string names = string.Join(", ", distinctNames.Take(12)) + (distinctNames.Count > 12 ? $", +{distinctNames.Count - 12} more" : "");
        string summary = $"Found {resolved.Count} {TargetLabel} option(s): {names} ({ParamSuffix(parameters)}).";
        if (extras.Count > 0)
        {
            var extraNames = extras.Select(q => q.Name.Trim()).Distinct().ToList();
            summary += $" Plus {extras.Count} unlock-only item(s): {string.Join(", ", extraNames.Take(4))}"
                       + (extraNames.Count > 4 ? ", ..." : "") + ".";
        }
        if (duplicates.Count > 0)
            summary += $" Plus {duplicates.Count} duplicate HII qid copy(ies) of the matched controls (same varstore/offset) are unlocked{(apply ? " and set" : "")} with them.";

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = summary,
        };
        if (skippedNames.Count > 0)
            preview.Warnings.Add($"Skipped {skippedNames.Count} non-toggle candidate(s): {string.Join(", ", skippedNames.Distinct().Take(6))}.");

        foreach (var (q, target) in resolved)
        {
            string label = Describe(q, target);
            if (q.Kind == SetupQuestionKind.String)
            {
                preview.PlannedSteps.Add(apply
                    ? $"Unhide '{q.Name.Trim()}' ({q.Kind} twin; kept at firmware default — String defaults are never rewritten)."
                    : $"Unhide '{q.Name.Trim()}' ({q.Kind} twin, default left unchanged).");
                continue;
            }
            if (apply)
                preview.PlannedSteps.Add($"Set '{q.Name.Trim()}' Optimal & Failsafe default -> {target} ({label}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (default left unchanged; runtime command exported for {target}/{label}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
        }
        foreach (var q in extras)
        {
            preview.PlannedSteps.Add($"Unlock '{q.Name.Trim()}' (visibility only; default left unchanged).");
            if (q.Kind != SetupQuestionKind.String && q.OptimalDefault.HasValue)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, q.OptimalDefault.Value, preview.RuntimeCommands);
        }
        if (dupTargets.Count > 0)
        {
            var dupNames = dupTargets.Select(q => q.Name.Trim()).Distinct().ToList();
            preview.PlannedSteps.Add((apply ? "Also set and unlock" : "Also unhide")
                + $" {dupTargets.Count} duplicate HII qid copy(ies) of the targets at the same varstore offset(s)"
                + (dupNames.Count > 0 ? $" ({string.Join(", ", dupNames.Take(6))}{(dupNames.Count > 6 ? ", ..." : "")})" : "") + ".");
        }
        if (dupExtras.Count > 0)
            preview.PlannedSteps.Add($"Also unlock {dupExtras.Count} duplicate HII qid copy(ies) of the unlock-only item(s).");

        if (AdvisoryWarning is { Length: > 0 } advice)
            preview.Warnings.Add(advice);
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

        var matches = DistinctWithDuplicates(setup.AllQuestions.Where(MatchesQuestion).ToList(), out var duplicates);
        var targets = matches.Where(q => !IsUnlockOnlyMatch(q)).ToList();
        var extras = matches.Where(IsUnlockOnlyMatch).ToList();
        var dupTargets = duplicates.Where(q => !IsUnlockOnlyMatch(q)).ToList();
        var dupExtras = duplicates.Where(IsUnlockOnlyMatch).ToList();
        if (targets.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };

        bool apply = IsApplyMode(parameters);
        var runtimeCmds = new List<string>();
        int modified = 0, skipped = 0, resolvedCount = 0;

        foreach (var q in targets)
        {
            if (!TryResolveTarget(q, parameters, out long target))
            {
                skipped++;
                continue;
            }
            resolvedCount++;

            if (q.Kind == SetupQuestionKind.String)
            {
                // String twins are unlocked only — see the class remarks (writing a byte default corrupts them).
                if (RecipeSetupHelpers.UnlockQuestion(setup, q)) modified++;
                continue;
            }

            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) modified++;
            if (apply)
            {
                if (setup.SetOptimalDefault(q, target, out _)) modified++;
                if (setup.SetFailsafeDefault(q, target, out _)) modified++;
            }
        }

        foreach (var q in extras)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) modified++;
            if (q.Kind != SetupQuestionKind.String && q.OptimalDefault.HasValue)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, q.OptimalDefault.Value, runtimeCmds);
        }

        // Duplicate HII copies of the same varstore control (same offset + kind + options): unlock every copy and, in
        // Apply mode, write the same resolved value so each IFR question record agrees. No extra runtime commands.
        foreach (var q in dupTargets)
        {
            if (!TryResolveTarget(q, parameters, out long dupTarget)) continue;
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) modified++;
            if (apply && q.Kind != SetupQuestionKind.String)
            {
                if (setup.SetOptimalDefault(q, dupTarget, out _)) modified++;
                if (setup.SetFailsafeDefault(q, dupTarget, out _)) modified++;
            }
        }
        foreach (var q in dupExtras)
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) modified++;

        if (resolvedCount == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option had a resolvable target value." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name} for {resolvedCount} option(s) ({modified} change(s); {ParamSuffix(parameters)}" +
                      (skipped > 0 ? $"; {skipped} skipped" : "") +
                      (extras.Count > 0 ? $"; {extras.Count} unlock-only" : "") +
                      (duplicates.Count > 0 ? $"; {duplicates.Count} duplicate copy(ies)" : "") + ").",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
