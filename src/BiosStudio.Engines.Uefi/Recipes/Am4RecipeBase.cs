using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Per-question decision returned by <see cref="Am4RecipeBase.TryResolve"/>: the value exported in the runtime
/// command, and whether it is also written to the Optimal/Failsafe defaults when the recipe runs in Mode=Apply.
/// </summary>
public readonly record struct Am4Target(long Value, bool SetDefault);

/// <summary>
/// Shared implementation for the AM4 recipe wave (research/recipe-specs-am4.md sec. 3.1-3.6).
/// <para>
/// Every recipe in the wave works the same way: a tight, anchored question-name list (<see cref="TargetPattern"/>),
/// the AM4-only gate (<see cref="Am4Gates"/>), option values resolved by TEXT (never by index - option order and
/// encoding differ per vendor), a preview risk level, and two modes. <c>Mode=UnlockOnly</c> (default) only flips the
/// IFR suppressions / access level and exports <c>setup_var_cv</c> + RU.efi + <c>amisetupwriter</c> commands;
/// <c>Mode=Apply</c> also rewrites the Optimal &amp; Failsafe defaults where a value resolves. String questions
/// (BIOS text fields on ASUS OCMR) are never rewritten and never get a numeric runtime command.
/// </para>
/// </summary>
public abstract class Am4RecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ApplyModes = ["UnlockOnly", "Apply"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public virtual IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi / amisetupwriter runtime commands; Apply also rewrites the Optimal & Failsafe defaults where a value resolves."),
    ];

    /// <summary>Anchored question-name pattern for the controls this recipe owns.</summary>
    protected abstract Regex TargetPattern { get; }

    /// <summary>Human label used in summaries / error text, e.g. "AM4 FCLK Frequency".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Also match <see cref="SetupQuestionKind.String"/> questions (unlock-only: BIOS text fields).</summary>
    protected virtual bool IncludeStrings => false;

    /// <summary>Also match <see cref="SetupQuestionKind.SubmenuRef"/> entries (unlock-only: menu visibility).</summary>
    protected virtual bool IncludeSubmenuRefs => false;

    /// <summary>Risk shown in Preview (default Warning: these are voltage/frequency/OC knobs).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>
    /// Resolves what this recipe wants for one matched question. Return false to leave the question unlock-only
    /// (no default rewrite, no runtime command) - <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note);

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. "Mode=UnlockOnly, Fclk=1800").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- matching

    protected static string CleanName(SetupQuestion q) => q.Name.Trim();

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    /// <summary>
    /// Kind/backing-store gate evaluated AFTER <see cref="TargetPattern"/> matched. Mirrors
    /// <see cref="SetupToggleRecipeBase.MatchesQuestion"/> (no unresolved VarStore "-" stubs, no option-less OneOf)
    /// and adds String / SubmenuRef when the recipe opts in.
    /// </summary>
    protected virtual bool MatchesQuestion(SetupQuestion q)
    {
        if (!TargetPattern.IsMatch(CleanName(q))) return false;
        return q.Kind switch
        {
            SetupQuestionKind.OneOf => HasVarStore(q) && q.Options.Count > 0,
            SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric => HasVarStore(q),
            SetupQuestionKind.String => IncludeStrings && HasVarStore(q),
            SetupQuestionKind.SubmenuRef => IncludeSubmenuRefs,
            _ => false,
        };
    }

    protected static List<SetupQuestion> Distinct(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    // ---------------------------------------------------------------- parameter helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    protected static bool IsKeep(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase);

    protected static bool TryNumberParam(string? raw, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        raw = raw.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // ---------------------------------------------------------------- value helpers

    /// <summary>Current default of a toggle (Optimal default, else the first option / IFR minimum) - used for runtime commands in UnlockOnly.</summary>
    protected static bool TryCurrent(SetupQuestion q, out Am4Target target)
    {
        long? cur = q.OptimalDefault
                    ?? (q.Options.Count > 0 ? (long?)q.Options[0].Value : null)
                    ?? q.FailsafeDefault
                    ?? q.MinValue;
        if (cur is null)
        {
            target = default;
            return false;
        }
        target = new Am4Target(cur.Value, false);
        return true;
    }

    /// <summary>
    /// Fits a user-supplied numeric value to the question's IFR range: below MinValue is refused, above MaxValue is
    /// capped (only when MaxValue is a real range), an IFR step &gt; 1 is aligned to the nearest step, and a
    /// sentinel-range numeric (AMD's 0xFFFFFFFF "auto" max) is never default-rewritten - runtime command only.
    /// </summary>
    protected static bool TryFitNumeric(SetupQuestion q, long requested, out long value, out bool canRewriteDefault, out string? note)
    {
        value = requested;
        note = null;
        long? max = q.MaxValue;
        long min = q.MinValue ?? 0;
        canRewriteDefault = !(max is > 0xFFFF);
        bool realRange = max is not null || q.MinValue is not null;
        if (max is > 0xFFFF)
            note = $"IFR maximum is a sentinel (0x{max.Value:X}) - unlock / runtime command only, default not rewritten";
        if (!realRange) return true;
        if (requested < min)
        {
            note = $"{requested} is below the IFR minimum {min} - not applied";
            return false;
        }
        long step = q.Step ?? 0;
        if (step > 1 && value > min && (value - min) % step != 0)
        {
            long aligned = min + ((value - min + step / 2) / step) * step;
            if (max is { } ms && ms <= 0xFFFF && aligned > ms) aligned -= step;
            note = $"{value} aligned to the IFR step {step} -> {aligned}";
            value = aligned;
        }
        if (max is { } m && m <= 0xFFFF && value > m)
        {
            note = $"{value} capped to the IFR maximum {m}";
            value = m;
        }
        return true;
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
        if (!Am4Gates.IsAm4Platform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = Am4Gates.RejectReason };

        var matches = Distinct(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} option found in Setup IFR." };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = $"Found {matches.Count} {TargetLabel} option(s) ({hidden} hidden/locked; {ParamTag(parameters, mode)}).",
        };

        const int MaxSteps = 40;
        int steps = 0;
        foreach (var q in matches)
        {
            string name = CleanName(q);
            if (steps++ >= MaxSteps) continue;

            if (q.Kind == SetupQuestionKind.SubmenuRef)
            {
                preview.PlannedSteps.Add($"Unhide submenu '{name}' (menu visibility only - no value to set).");
                continue;
            }
            if (!TryResolve(q, apply, parameters, out Am4Target t, out string? note))
            {
                preview.PlannedSteps.Add($"Unhide '{name}' (unlock only{(string.IsNullOrEmpty(note) ? "" : $"; {note}")}).");
                continue;
            }
            string label = RecipeSetupHelpers.DescribeOption(q, t.Value);
            if (apply && t.SetDefault)
                preview.PlannedSteps.Add($"Set '{name}' Optimal & Failsafe default -> {t.Value} ({label}) and unlock visibility.");
            else if (t.SetDefault)
                preview.PlannedSteps.Add($"Unhide '{name}' and export runtime command for {t.Value} ({label}); ROM default left unchanged (Mode={mode}).");
            else
                preview.PlannedSteps.Add($"Unhide '{name}' (default unchanged; runtime command exported for current default {t.Value}/{label}).");

            AppendCommand(setup, q, t.Value, preview.RuntimeCommands);
        }
        if (matches.Count > MaxSteps)
            preview.PlannedSteps.Add($"... and {matches.Count - MaxSteps} more matched option(s) (all are unlocked; runtime commands below cover every resolved one).");

        foreach (string w in Warnings(parameters)) preview.Warnings.Add(w);
        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("AMD PSB / Boot Guard style protection detected: prefer the exported setup_var_cv / amisetupwriter commands at runtime instead of reflashing SPI!");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!Am4Gates.IsAm4Platform(image, setup))
            return new ModRecipeResult { Success = false, Error = Am4Gates.RejectReason };

        var matches = Distinct(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            if (q.Kind == SetupQuestionKind.SubmenuRef) continue;
            if (!TryResolve(q, apply, parameters, out Am4Target t, out _)) continue;
            resolved++;
            AppendCommand(setup, q, t.Value, runtimeCmds);

            if (apply && t.SetDefault)
            {
                if (setup.SetOptimalDefault(q, t.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, t.Value, out _)) defaults++;
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name}: {matches.Count} matched ({resolved} with a resolved value), {unlocked} unlock change(s), {defaults} default change(s) (Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        foreach (string w in Warnings(parameters)) res.Warnings.Add(w);
        return res;
    }

    /// <summary>Strings and SubmenuRefs never get a numeric setup_var command (ASUS OCMR text fields, menu refs).</summary>
    private static void AppendCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        if (q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric)
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, value, dst);
    }
}
