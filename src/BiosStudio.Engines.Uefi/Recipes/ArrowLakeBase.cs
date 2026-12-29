using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Per-question decision returned by <see cref="ArrowLakeBase.TryResolve"/>: the value exported in the runtime
/// command, and whether it is also written to the Optimal/Failsafe defaults when the recipe runs in Mode=Apply.
/// </summary>
public readonly record struct ArrowLakeTarget(long Value, bool SetDefault);

/// <summary>
/// Shared implementation for the Arrow Lake (LGA1851 / 800-series) recipe wave
/// (research/arrow-lake-lga1851-deep.md section 6.3).
/// <para>
/// Same contract as the AM5-deep wave (<see cref="Am5DeepBase"/>) but gated on <see cref="ArrowLakeGates"/> and
/// built for the Intel LGA1851 surface: an anchored question-name list, option values resolved by TEXT (never by
/// value guess or option index - the same toggle is <c>Disabled=0, Enabled=1</c> in <c>CpuSetup</c> and
/// <c>Auto=0, Disabled=1, Enabled=2</c> in the ASUS OCMR store), <c>Mode=UnlockOnly</c> by default, and a risk level
/// that may depend on the mode (<see cref="RiskFor"/>).
/// </para>
/// <para>
/// LGA1851-specific traps handled here rather than in each recipe:
/// <list type="bullet">
/// <item><description>
/// <b>Name spelling drift.</b> The vendor IFRs spell the same item <c>Re-Size BAR Support</c> / <c>Resize BAR
/// Support</c> / <c>Re&#8209;Size BAR Support</c> (non-breaking hyphen), <c>Intel&#174; 200S Boost</c>,
/// <c>Read DQS ODT Training*</c> (the asterisk is part of the prompt), <c>Write Equalizationq</c>,
/// <c>CMD/CTL Drive Stength</c> and <c>Margin Limit Check L2 </c> (trailing space). <see cref="Normalize"/> folds
/// dash variants, drops &#174;/&#8482; and collapses whitespace, so every recipe pattern matches on the normalised
/// name.
/// </description></item>
/// <item><description>
/// <b>Target key = name + (store, offset).</b> The same prompt exists several times per image and the copies are
/// NOT interchangeable: ASUS ships <c>UnderVolt Protection</c> in <c>CpuSetup</c> (the Intel bit) and again in
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c> (the OEM layer), three <c>CEP Enable</c> copies at different
/// <c>CpuSetup</c> offsets, and the training menu twice (OCMR + SaSetup). <see cref="Distinct"/> therefore keys
/// value questions on (normalised name, VarStore, byte offset, kind, width, option list) and <see cref="TargetKey"/>
/// renders exactly that identity in every preview step, so a reader can tell which copy a step refers to.
/// </description></item>
/// <item><description>
/// <b>SubmenuRefs at VarStore offset 0.</b> Submenu links borrow their target form's VarStore and sit at offset 0
/// (<c>Intel OC 200S</c> at <c>AmiOcSetuop+0x0</c>), which would collapse onto an unrelated item of the same store
/// in a (store, offset) key; they are kept distinct by (name, questionId) and never receive a runtime command.
/// </description></item>
/// </list>
/// </para>
/// </summary>
public abstract class ArrowLakeBase : IParameterizedModRecipe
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
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the Optimal & Failsafe defaults where a value resolves."),
    ];

    /// <summary>Anchored question-name pattern for the controls this recipe owns (matched on <see cref="CleanName"/>).</summary>
    protected abstract Regex TargetPattern { get; }

    /// <summary>Human label used in summaries / error text, e.g. "Arrow Lake CEP".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Also match <see cref="SetupQuestionKind.String"/> questions (unlock-only: BIOS text fields).</summary>
    protected virtual bool IncludeStrings => false;

    /// <summary>Also match <see cref="SetupQuestionKind.SubmenuRef"/> entries (unlock-only: menu visibility).</summary>
    protected virtual bool IncludeSubmenuRefs => false;

    /// <summary>Risk shown in Preview when the mode does not change it (default Warning: OC / voltage / training knobs).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Risk for the concrete parameter set (unlock-only vs a default write).</summary>
    protected virtual SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) => PreviewRiskLevel;

    /// <summary>
    /// Resolves what this recipe wants for one matched question. Return false to leave the question unlock-only
    /// (no default rewrite, no runtime command) - <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out ArrowLakeTarget target, out string? note);

    /// <summary>
    /// Additional controls the recipe sets alongside the matched targets without adding them to the match list.
    /// Returned entries are unlocked and, in Mode=Apply, rewritten to the given value.
    /// </summary>
    protected virtual IEnumerable<(SetupQuestion Q, long Value)> CompanionTargets(
        UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. "Mode=UnlockOnly, State=Disabled").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- name normalisation / identity

    /// <summary>
    /// Folds the vendor spelling drift of LGA1851 prompts: every dash variant (&#8209;, &#8210;, &#8211;, &#8212;,
    /// U+2212) becomes '-', &#174; / &#8482; / &#169; are dropped, non-breaking spaces become a normal space and runs
    /// of whitespace collapse to one space. The result is trimmed.
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new StringBuilder(name.Length);
        bool pendingSpace = false;
        foreach (char raw in name)
        {
            char c = raw switch
            {
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-',
                '\u00A0' => ' ',
                '\u00AE' or '\u2122' or '\u00A9' => '\0',
                _ => raw,
            };
            if (c == '\0') continue;
            if (char.IsWhiteSpace(c)) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    protected static string CleanName(SetupQuestion q) => Normalize(q.Name);

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    /// <summary>VarStore name of the question, or "" for SubmenuRefs / stubs.</summary>
    protected static string StoreOf(SetupQuestion q) => q.VarRef?.VarStoreName ?? "";

    /// <summary>
    /// The target identity used in preview steps: normalised prompt name plus backing store and byte offset
    /// (<c>UnderVolt Protection @CpuSetup+0x45B</c>). Submenu links carry no offset of their own and render as
    /// <c>Name @Store (submenu)</c>.
    /// </summary>
    protected static string TargetKey(SetupQuestion q)
    {
        string name = CleanName(q);
        if (q.Kind == SetupQuestionKind.SubmenuRef) return $"{name} @{StoreOf(q)} (submenu)";
        int off = q.VarRef?.ByteOffset ?? -1;
        string store = HasVarStore(q) ? StoreOf(q) : "(unresolved store)";
        return off >= 0 ? $"{name} @{store}+0x{off:X}" : $"{name} @{store}";
    }

    /// <summary>Location suffix for a preview step, e.g. " [CpuSetup+0x45B]" or " [submenu]".</summary>
    protected static string Loc(SetupQuestion q)
    {
        if (q.Kind == SetupQuestionKind.SubmenuRef) return " [submenu]";
        int off = q.VarRef?.ByteOffset ?? -1;
        string store = HasVarStore(q) ? StoreOf(q) : "unresolved store";
        return off >= 0 ? $" [{store}+0x{off:X}]" : $" [{store}]";
    }

    /// <summary>
    /// Kind/backing-store gate evaluated AFTER <see cref="TargetPattern"/> matched: no unresolved VarStore "-"
    /// stubs, no option-less OneOf, plus String / SubmenuRef when the recipe opts in.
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
    /// Dedupe by target key = name + (store, offset): value questions are keyed on (normalised name, VarStore,
    /// byte offset, kind, bit width, option list) so the same physical control listed twice is reported once while
    /// the per-store copies (CpuSetup vs OCMR vs SaSetup) all survive. SubmenuRefs are kept distinct by
    /// (name, questionId) because they all sit at VarStore offset 0.
    /// </summary>
    protected static List<SetupQuestion> Distinct(IEnumerable<SetupQuestion> matches)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SetupQuestion>();
        foreach (var q in matches)
        {
            string key;
            if (q.Kind == SetupQuestionKind.SubmenuRef)
            {
                key = $"sub:{CleanName(q)}:{q.QuestionId}";
            }
            else
            {
                string opts = q.Options.Count == 0
                    ? "-"
                    : string.Join(",", q.Options.Select(o => $"{o.Text}={o.Value}"));
                string store = HasVarStore(q) ? $"{q.VarRef!.VarStoreId}:{StoreOf(q)}" : "-";
                int off = q.VarRef?.ByteOffset ?? -1;
                key = $"{CleanName(q)}|{store}|{off}|{q.Kind}|{q.VarRef?.BitWidth ?? 0}|{opts}";
            }
            if (seen.Add(key)) result.Add(q);
        }
        return result;
    }

    // ---------------------------------------------------------------- parameter helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !ModeOf(parameters).Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Current default of a control (Optimal default, else the first option / IFR minimum) - used for runtime commands in UnlockOnly.</summary>
    protected static bool TryCurrent(SetupQuestion q, out ArrowLakeTarget target)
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
        target = new ArrowLakeTarget(cur.Value, false);
        return true;
    }

    /// <summary>
    /// Fits a user-supplied numeric value to the question's IFR range: below MinValue is refused, above MaxValue is
    /// capped (only when MaxValue is a real range), an IFR step &gt; 1 is aligned to the nearest step, and a
    /// sentinel-range numeric (0xFFFFFFFF "auto" max) is never default-rewritten - runtime command only.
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
    /// Resolves a OneOf toggle by option TEXT. <paramref name="preferredLabels"/> are tried in order: exact
    /// (trimmed, case-insensitive) match first, then a substring match. Returns false when none is offered, so a
    /// missing label skips the question instead of writing a guessed value.
    /// </summary>
    protected static bool TryLabel(SetupQuestion q, out long value, params string[] preferredLabels)
    {
        value = 0;
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;
        foreach (string pref in preferredLabels)
        {
            if (string.IsNullOrWhiteSpace(pref)) continue;
            var exact = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { value = exact.Value; return true; }
        }
        foreach (string pref in preferredLabels)
        {
            if (string.IsNullOrWhiteSpace(pref)) continue;
            var contains = q.Options.FirstOrDefault(o => o.Text.Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (contains != null) { value = contains.Value; return true; }
        }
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
        if (!ArrowLakeGates.IsArrowLake(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = ArrowLakeGates.RejectReason };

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
                if (show) { steps++; preview.PlannedSteps.Add($"Unhide submenu '{name}'{Loc(q)} (menu visibility only - no value to set)."); }
                continue;
            }
            if (!TryResolve(q, apply, parameters, out ArrowLakeTarget t, out string? note))
            {
                if (show)
                {
                    steps++;
                    preview.PlannedSteps.Add($"Unhide '{name}'{Loc(q)} (unlock only{(string.IsNullOrEmpty(note) ? "" : $"; {note}")}).");
                }
                continue;
            }
            string label = RecipeSetupHelpers.DescribeOption(q, t.Value);
            if (show)
            {
                steps++;
                if (apply && t.SetDefault)
                    preview.PlannedSteps.Add($"Set '{name}'{Loc(q)} Optimal & Failsafe default -> {t.Value} ({label}) and unlock visibility.");
                else if (t.SetDefault)
                    preview.PlannedSteps.Add($"Unhide '{name}'{Loc(q)} and export runtime command for {t.Value} ({label}); ROM default left unchanged (Mode={mode}).");
                else
                    preview.PlannedSteps.Add($"Unhide '{name}'{Loc(q)} (default unchanged; runtime command exported for current default {t.Value}/{label}).");
            }

            AppendCommand(setup, q, t.Value, preview.RuntimeCommands);
        }
        if (matches.Count > MaxSteps)
            preview.PlannedSteps.Add($"... and {matches.Count - MaxSteps} more matched option(s) (all are unlocked; runtime commands below cover every resolved one).");

        foreach (var (cq, cv) in CompanionTargets(setup, apply, parameters))
        {
            string clabel = RecipeSetupHelpers.DescribeOption(cq, cv);
            if (apply)
                preview.PlannedSteps.Add($"Companion: set '{CleanName(cq)}'{Loc(cq)} Optimal & Failsafe default -> {cv} ({clabel}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Companion: unhide '{CleanName(cq)}'{Loc(cq)} (runtime command exported for {cv}/{clabel}).");
            AppendCommand(setup, cq, cv, preview.RuntimeCommands);
        }

        foreach (string w in Warnings(parameters)) preview.Warnings.Add(w);

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!ArrowLakeGates.IsArrowLake(image, setup))
            return new ModRecipeResult { Success = false, Error = ArrowLakeGates.RejectReason };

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
            if (!TryResolve(q, apply, parameters, out ArrowLakeTarget t, out _)) continue;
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

    /// <summary>Strings and SubmenuRefs never get a numeric setup_var command (BIOS text fields, menu refs).</summary>
    private static void AppendCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        if (q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric)
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, value, dst);
    }
}
