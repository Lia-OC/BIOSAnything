using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Companion edit returned by <see cref="Am4DeepBase.Extras"/>: a question that is not part of the recipe's
/// <see cref="Am4DeepBase.TargetPattern"/> set but must be unlocked (and optionally set) alongside it - e.g. the
/// <c>Curve Optimizer</c> selector for the per-core Curve Optimizer recipe, or the AOD <c>ECO Mode</c> row for the
/// AMD Overclocking menu unlock. <see cref="Note"/> is shown in the preview step.
/// </summary>
public readonly record struct Am4DeepExtra(SetupQuestion Question, long Value, bool SetDefault, string Note, bool EmitCommand = true);

/// <summary>
/// Shared implementation for the AM4-deep recipe wave (research/am4-mods-deep-2026-12-27.md sec. 3.1-3.5).
/// <para>
/// Same contract as <see cref="Am4RecipeBase"/> - tight anchored name pattern, AM4-only gate, option values resolved
/// by TEXT (never by index), <c>Mode=UnlockOnly</c> default, preview risk level - with three additions the deep wave
/// needs:
/// </para>
/// <list type="bullet">
/// <item><b>Target identity is name + (VarStore, offset).</b> The merged AMD HII model carries the same question
/// name at the same offset from several duplicated AOD/OCMR form copies (<c>PCIe/GFX Lanes Configuration</c> twice at
/// AMD_PBS_SETUP+0x11, <c>Core N Curve Optimizer</c> twice per AOD copy, <c>ECO Mode</c> with two different option
/// lists at AOD+0x153). Matching by name only made two recipes plan different values for one byte; every match is
/// de-duplicated on <see cref="TargetKey"/> before anything is planned or written, and VarStore filters
/// (<see cref="Am4DeepGates"/>) keep a recipe off copies the board does not read.</item>
/// <item><b>Gate reasons beyond "no match".</b> <see cref="GateRejectReason"/> lets a recipe refuse an AM4 board that
/// has the names only in an unreachable VarStore (e.g. Curve Optimizer in AOD_SETUP on ASUS 400-series), with the
/// reason printed in the preview.</item>
/// <item><b>Companion edits.</b> <see cref="Extras"/> adds unlock-only/set rows that sit next to the matched set
/// (selector, ECO Mode) without inflating the <c>Found N</c> count.</item>
/// </list>
/// </summary>
public abstract class Am4DeepBase : IParameterizedModRecipe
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

    /// <summary>Human label used in summaries / error text, e.g. "AM4 CBS ACS/DMA".</summary>
    protected abstract string TargetLabel { get; }

    protected virtual bool IncludeOneOf => true;
    protected virtual bool IncludeNumeric => true;
    protected virtual bool IncludeCheckBox => true;
    protected virtual bool IncludeStrings => false;
    protected virtual bool IncludeSubmenuRefs => false;

    /// <summary>Risk shown in Preview (default Warning: these are chipset/voltage/OC knobs).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Reject text when the AM4 platform matched but the recipe's own names are absent.</summary>
    protected virtual string NoMatchReason => $"No {TargetLabel} option found in Setup IFR.";

    /// <summary>
    /// Resolves what this recipe wants for one matched question. Return false to leave the question unlock-only
    /// (no default rewrite, no runtime command) - <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note);

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. "Mode=UnlockOnly, Acs=Enable").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- hooks

    /// <summary>Recipe-specific filter evaluated after <see cref="TargetPattern"/> matched (VarStore / name pairing).</summary>
    protected virtual bool ExtraMatches(SetupQuestion q) => true;

    /// <summary>
    /// Extra gate reason returned after a non-empty match set: null when the match set is usable, otherwise the
    /// reason shown instead of "Applicable: True" (e.g. "only in AOD_SETUP, which this board's Setup does not read").
    /// </summary>
    protected virtual string? GateRejectReason(IFirmwareImage image, UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>Companion rows unlocked / set alongside the matched set (selector, ECO Mode). Not counted in Found N.</summary>
    protected virtual IEnumerable<Am4DeepExtra> Extras(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters) => [];

    // ---------------------------------------------------------------- matching

    protected static string CleanName(SetupQuestion q) => q.Name.Trim();

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    /// <summary>
    /// Kind/backing-store gate evaluated AFTER <see cref="TargetPattern"/> matched. No unresolved VarStore "-"
    /// stubs and no option-less OneOf stubs; SubmenuRefs carry no VarStore of their own.
    /// </summary>
    protected virtual bool MatchesQuestion(SetupQuestion q)
    {
        if (!TargetPattern.IsMatch(CleanName(q))) return false;
        if (!ExtraMatches(q)) return false;
        return q.Kind switch
        {
            SetupQuestionKind.OneOf => IncludeOneOf && HasVarStore(q) && q.Options.Count > 0,
            SetupQuestionKind.Numeric => IncludeNumeric && HasVarStore(q),
            SetupQuestionKind.CheckBox => IncludeCheckBox && HasVarStore(q),
            SetupQuestionKind.String => IncludeStrings && HasVarStore(q),
            SetupQuestionKind.SubmenuRef => IncludeSubmenuRefs,
            _ => false,
        };
    }

    /// <summary>
    /// Parameter-aware overload (defaults to <see cref="MatchesQuestion(SetupQuestion)"/>): lets a recipe drop rows
    /// based on a parameter, e.g. AlsoUnlockParents=false skipping the container submenus.
    /// </summary>
    protected virtual bool MatchesQuestion(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters) => MatchesQuestion(q);

    /// <summary>
    /// Target identity: question name + (VarStore, byte offset). Two rows that share it are the same firmware byte
    /// (duplicated AOD/OCMR form copies), so the first match wins and the rest are dropped.
    /// </summary>
    protected static string TargetKey(SetupQuestion q) =>
        $"{q.Name.Trim()}|{(q.VarRef?.VarStoreName ?? "-")}|{q.VarRef?.ByteOffset.ToString(CultureInfo.InvariantCulture) ?? "-"}";

    protected static List<SetupQuestion> Dedupe(IEnumerable<SetupQuestion> matches)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SetupQuestion>();
        foreach (var q in matches)
            if (seen.Add(TargetKey(q))) result.Add(q);
        return result;
    }

    // ---------------------------------------------------------------- parameter helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    protected static bool IsKeep(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase);

    protected static bool IsParam(IReadOnlyDictionary<string, string>? parameters, string key, string value) =>
        RecipeSetupHelpers.GetParam(parameters, key, "Keep").Equals(value, StringComparison.OrdinalIgnoreCase);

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

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!Am4DeepGates.IsAm4(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = Am4DeepGates.RejectReason };

        var matches = Dedupe(setup.AllQuestions.Where(q => MatchesQuestion(q, parameters)));
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = NoMatchReason };
        if (GateRejectReason(image, setup, matches) is { } gateReason)
            return new ModRecipePreview { IsApplicable = false, Summary = gateReason };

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

        foreach (var x in Extras(setup, apply, parameters))
        {
            string en = CleanName(x.Question);
            string el = RecipeSetupHelpers.DescribeOption(x.Question, x.Value);
            if (!x.EmitCommand)
                preview.PlannedSteps.Add($"Unhide '{en}' ({x.Note}).");
            else if (apply && x.SetDefault)
                preview.PlannedSteps.Add($"Set '{en}' ({x.Note}) Optimal & Failsafe default -> {x.Value} ({el}) and unlock visibility.");
            else
                preview.PlannedSteps.Add($"Unhide '{en}' ({x.Note}; default unchanged; runtime command exported for current default {x.Value}/{el}).");
            if (x.EmitCommand) AppendCommand(setup, x.Question, x.Value, preview.RuntimeCommands);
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
        if (!Am4DeepGates.IsAm4(image, setup))
            return new ModRecipeResult { Success = false, Error = Am4DeepGates.RejectReason };

        var matches = Dedupe(setup.AllQuestions.Where(q => MatchesQuestion(q, parameters)));
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = NoMatchReason };
        if (GateRejectReason(image, setup, matches) is { } gateReason)
            return new ModRecipeResult { Success = false, Error = gateReason };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0, extras = 0;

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

        foreach (var x in Extras(setup, apply, parameters))
        {
            extras++;
            if (RecipeSetupHelpers.UnlockQuestion(setup, x.Question)) unlocked++;
            if (x.EmitCommand) AppendCommand(setup, x.Question, x.Value, runtimeCmds);
            if (apply && x.SetDefault)
            {
                if (setup.SetOptimalDefault(x.Question, x.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(x.Question, x.Value, out _)) defaults++;
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name}: {matches.Count} matched ({resolved} with a resolved value), {unlocked} unlock change(s), {defaults} default change(s)"
                      + (extras > 0 ? $", {extras} companion edit(s)" : "") + $" (Mode={mode}).",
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
