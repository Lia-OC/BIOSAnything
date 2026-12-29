using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Per-question decision returned by <see cref="Am5DeepBase.TryResolve"/>: the value exported in the runtime
/// command, and whether it is also written to the Optimal/Failsafe defaults when the recipe runs in Mode=Apply.
/// </summary>
public readonly record struct Am5Target(long Value, bool SetDefault);

/// <summary>
/// Shared implementation for the AM5-deep recipe wave (research/am5-mods-deep-2026-12-27.md §11).
/// <para>
/// Same contract as the AM4 wave (<see cref="Am4RecipeBase"/>) but gated on <see cref="Am5DeepGates"/> and built for
/// the AM5 AMD surface: a tight anchored question-name list, option values resolved by TEXT (never by value guess or
/// option index — Encodings differ per vendor/store), <c>Mode=UnlockOnly</c> by default, and a risk level that may
/// depend on the mode (<see cref="RiskFor"/>).
/// </para>
/// <para>
/// Two AM5-specific traps are handled here rather than in each recipe:
/// <list type="bullet">
/// <item><description>
/// <b>ASUS triplication + CBS/AOD store copies.</b> The same question name exists in <c>AodSetupRpl</c>,
/// <c>AodSetupStx</c>, <c>AodSetupPhx</c>, <c>AmdSetupRPL/PHX/STXKRK</c> and (ASUS) a third time inside
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c>. <see cref="Distinct"/> collapses duplicate rows the same way
/// <see cref="RecipePlatformGates.DistinctControls"/> does (VarStore + byte offset + kind + width + option list),
/// so a value is previewed/planned once per physical control and every store copy is still covered.
/// </description></item>
/// <item><description>
/// <b>SubmenuRefs at VarStore offset 0.</b> <see cref="RecipePlatformGates.DistinctControls"/> keys on
/// (VarStore, byteOffset), and on AM5 every CBS/AOD SubmenuRef sits at offset 0 — '<c>PROM21 Chipset Common
/// Options</c>' would be collapsed onto '<c>CPU Common Options</c>' and dropped from the match list. SubmenuRefs
/// carry no VarStore write (they are IFR scope gates), so <see cref="Distinct"/> keeps them distinct by
/// (name, questionId) instead.
/// </description></item>
/// </list>
/// </para>
/// </summary>
public abstract class Am5DeepBase : IParameterizedModRecipe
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

    /// <summary>Human label used in summaries / error text, e.g. "AM5 PBO limit".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Also match <see cref="SetupQuestionKind.String"/> questions (unlock-only: BIOS text fields).</summary>
    protected virtual bool IncludeStrings => false;

    /// <summary>Also match <see cref="SetupQuestionKind.SubmenuRef"/> entries (unlock-only: menu visibility).</summary>
    protected virtual bool IncludeSubmenuRefs => false;

    /// <summary>Risk shown in Preview when the mode does not change it (default Warning: OC / voltage / port-map knobs).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Risk for the concrete parameter set (spec risk levels differ between UnlockOnly and a value write).</summary>
    protected virtual SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) => PreviewRiskLevel;

    /// <summary>
    /// Resolves what this recipe wants for one matched question. Return false to leave the question unlock-only
    /// (no default rewrite, no runtime command) - <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note);

    /// <summary>
    /// Additional controls the recipe sets alongside the matched targets without adding them to the match list
    /// (e.g. the AOD <c>Precision Boost Overdrive</c> menu selector must be <c>Advanced</c> before the limit fields
    /// take effect). Returned entries are unlocked and, in Mode=Apply, rewritten to the given value.
    /// </summary>
    protected virtual IEnumerable<(SetupQuestion Q, long Value)> CompanionTargets(
        UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. "Mode=UnlockOnly, Ppt=Keep").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- matching

    protected static string CleanName(SetupQuestion q) => q.Name.Trim();

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    /// <summary>VarStore name of the question, or "" for SubmenuRefs / stubs.</summary>
    protected static string StoreOf(SetupQuestion q) => q.VarRef?.VarStoreName ?? "";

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

    /// <summary>
    /// Dedupe that keeps SubmenuRefs distinct by (name, questionId) — they all sit at VarStore offset 0 on AM5, so
    /// <see cref="RecipePlatformGates.DistinctControls"/> would collapse the one menu gate onto an unrelated
    /// submenu — and delegates every value question to <see cref="RecipePlatformGates.DistinctControls"/>.
    /// </summary>
    protected static List<SetupQuestion> Distinct(IEnumerable<SetupQuestion> matches)
    {
        var all = matches.ToList();
        var result = RecipePlatformGates.DistinctControls(all.Where(q => q.Kind != SetupQuestionKind.SubmenuRef));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in all.Where(q => q.Kind == SetupQuestionKind.SubmenuRef))
            if (seen.Add($"{s.Name.Trim()}:{s.QuestionId}")) result.Add(s);
        return result;
    }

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

    /// <summary>Signed integer text ("-20" / "+10" / "20"); the sign is taken from the text and a bare number is returned unchanged.</summary>
    protected static bool TrySignedParam(string? raw, out long signed)
    {
        signed = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().Replace('\u2212', '-');
        if (TryNumberParam(s, out long n))
        {
            signed = n;
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- value helpers

    /// <summary>Current default of a control (Optimal default, else the first option / IFR minimum) - used for runtime commands in UnlockOnly.</summary>
    protected static bool TryCurrent(SetupQuestion q, out Am5Target target)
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
        target = new Am5Target(cur.Value, false);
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

    /// <summary>
    /// Resolves a OneOf whose option labels carry a unit suffix ("2000 MHz", "6000 MTs", "VDDG voltage 650mV"):
    /// first by numeric equality with the option value (AOD encodes MHz/MTs directly), then by parsing the digits
    /// out of the option text. Returns false when no option offers the requested number.
    /// </summary>
    protected static bool TryResolveNumericLabel(SetupQuestion q, long requested, out long value, out string? note)
    {
        note = null;
        foreach (var o in q.Options)
        {
            if (o.Value == requested)
            {
                value = o.Value;
                return true;
            }
        }
        var digits = new Regex(@"-?\d+");
        foreach (var o in q.Options)
        {
            var m = digits.Match(o.Text);
            if (m.Success && long.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n == requested)
            {
                value = o.Value;
                return true;
            }
        }
        value = 0;
        note = $"no option offers {requested} on this selector";
        return false;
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
        if (!Am5DeepGates.IsAm5Platform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = Am5DeepGates.RejectReason };

        var matches = Distinct(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} option found in Setup IFR." };
        if (RejectMatches(matches, parameters) is { } rejectPreview)
            return new ModRecipePreview { IsApplicable = false, Summary = rejectPreview };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = RiskFor(apply, parameters),
            Summary = $"Found {matches.Count} {TargetLabel} option(s) ({hidden} hidden/locked; {ParamTag(parameters, mode)}).",
        };

        const int MaxSteps = 30;
        int steps = 0;
        foreach (var q in matches)
        {
            string name = CleanName(q);
            bool show = steps < MaxSteps;

            if (q.Kind == SetupQuestionKind.SubmenuRef)
            {
                if (show) { steps++; preview.PlannedSteps.Add($"Unhide submenu '{name}' (menu visibility only - no value to set)."); }
                continue;
            }
            if (!TryResolve(q, apply, parameters, out Am5Target t, out string? note))
            {
                if (show) { steps++; preview.PlannedSteps.Add($"Unhide '{name}' (unlock only{(string.IsNullOrEmpty(note) ? "" : $"; {note}")})."); }
                continue;
            }
            string label = RecipeSetupHelpers.DescribeOption(q, t.Value);
            if (show)
            {
                steps++;
                if (apply && t.SetDefault)
                    preview.PlannedSteps.Add($"Set '{name}' Optimal & Failsafe default -> {t.Value} ({label}) and unlock visibility.");
                else if (t.SetDefault)
                    preview.PlannedSteps.Add($"Unhide '{name}' and export runtime command for {t.Value} ({label}); ROM default left unchanged (Mode={mode}).");
                else
                    preview.PlannedSteps.Add($"Unhide '{name}' (default unchanged; runtime command exported for current default {t.Value}/{label}).");
            }

            AppendCommand(setup, q, t.Value, preview.RuntimeCommands);
        }
        if (matches.Count > MaxSteps)
            preview.PlannedSteps.Add($"... and {matches.Count - MaxSteps} more matched option(s) (all are unlocked; runtime commands below cover every resolved one).");

        foreach (var (cq, cv) in CompanionTargets(setup, apply, parameters))
        {
            string clabel = RecipeSetupHelpers.DescribeOption(cq, cv);
            if (apply)
                preview.PlannedSteps.Add($"Companion: set '{CleanName(cq)}' Optimal & Failsafe default -> {cv} ({clabel}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Companion: unhide '{CleanName(cq)}' (runtime command exported for {cv}/{clabel}).");
            AppendCommand(setup, cq, cv, preview.RuntimeCommands);
        }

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
        if (!Am5DeepGates.IsAm5Platform(image, setup))
            return new ModRecipeResult { Success = false, Error = Am5DeepGates.RejectReason };

        var matches = Distinct(setup.AllQuestions.Where(MatchesQuestion));
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };
        if (RejectMatches(matches, parameters) is { } rejectPlan)
            return new ModRecipeResult { Success = false, Error = rejectPlan };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            if (q.Kind == SetupQuestionKind.SubmenuRef) continue;
            if (!TryResolve(q, apply, parameters, out Am5Target t, out _)) continue;
            resolved++;
            AppendCommand(setup, q, t.Value, runtimeCmds);

            if (apply && t.SetDefault)
            {
                if (setup.SetOptimalDefault(q, t.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, t.Value, out _)) defaults++;
            }
        }

        foreach (var (cq, cv) in CompanionTargets(setup, apply, parameters))
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, cq)) unlocked++;
            AppendCommand(setup, cq, cv, runtimeCmds);
            if (apply)
            {
                if (setup.SetOptimalDefault(cq, cv, out _)) defaults++;
                if (setup.SetFailsafeDefault(cq, cv, out _)) defaults++;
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

    /// <summary>Optional content gate evaluated after the pattern matched; return a reason string to reject the image.</summary>
    protected virtual string? RejectMatches(IReadOnlyList<SetupQuestion> matches, IReadOnlyDictionary<string, string>? parameters) => null;

    /// <summary>Strings and SubmenuRefs never get a numeric setup_var command (ASUS OCMR text fields, menu refs).</summary>
    private static void AppendCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        if (q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric)
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, value, dst);
    }
}
