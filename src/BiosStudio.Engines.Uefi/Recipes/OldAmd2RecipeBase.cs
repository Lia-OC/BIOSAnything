using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// One resolved control of an old-AMD/X79 Aptio IV recipe (research/older-platforms-amd-x79.md §4 S6-S9).
/// <para>
/// <see cref="Value"/> is the value the recipe wants for the control (exported as a runtime command and, in
/// Mode=Apply when <see cref="SetDefault"/> is set, rewritten into the Optimal/Failsafe defaults). A null
/// <see cref="Value"/> means "unhide only" (String text fields, OneOf records that hold an option index, and
/// companion controls that are exposed but never written).
/// </para>
/// </summary>
public sealed record OldAmd2Item(SetupQuestion Question, long? Value, bool SetDefault, string? Note = null, bool EmitCommand = true);

/// <summary>
/// Shared plumbing for the Aptio IV (AM3+ / FM2+ / AM1 / X79) recipes added by the OldAmd2 wave
/// (research/older-platforms-amd-x79.md §4 S6-S9).
/// <para>
/// Every recipe resolves its controls by <c>(varStoreGuid, byteOffset)</c> + question NAME (never by QID - qids
/// differ per board of the same generation: P9X79 <c>CPU Strap</c> is 0x048C at OCMR+0x2C, X79-DELUXE 0x0489 at
/// the same offset), collapses repeated HII copies with <see cref="RecipePlatformGates.DistinctControls"/> and
/// follows the Am4RecipeBase two-mode convention: <c>Mode=UnlockOnly</c> (default) only unhides the matched
/// controls and exports <c>setup_var_cv</c> / RU.efi runtime commands; <c>Mode=Apply</c> also rewrites the
/// Optimal &amp; Failsafe defaults for values a parameter asked for. String questions (ASUS OCMR / timing ASCII
/// text fields) are never rewritten and never get a numeric runtime command.
/// </para>
/// </summary>
public abstract class OldAmd2RecipeBase : IParameterizedModRecipe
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
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the values supplied through the recipe parameters."),
    ];

    /// <summary>Human label used in summaries / error text, e.g. "X79 ratio limit".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Risk shown in Preview (research/older-platforms-amd-x79.md §4 per-recipe "Risk").</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Why this recipe does not apply to the image, or null when it does (the platform gate).</summary>
    protected abstract string? Reject(IFirmwareImage image, UefiSetupModel setup);

    /// <summary>Resolves every matched control with the value the recipe wants for it (empty = nothing matched).</summary>
    protected abstract List<OldAmd2Item> Resolve(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters);

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. "Mode=UnlockOnly, Strap=Leave").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- parameter helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    protected static bool IsLeave(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
        || raw.Trim().Equals("Leave", StringComparison.OrdinalIgnoreCase)
        || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase)
        || raw.Trim().Equals("-1", StringComparison.Ordinal);

    /// <summary>Parses a free-text integer parameter ("Leave"/"Keep"/"-1"/"" = not supplied).</summary>
    protected static bool TryIntParam(IReadOnlyDictionary<string, string>? parameters, string key, out int value)
    {
        value = 0;
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (IsLeave(raw)) return false;
        raw = raw.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // ---------------------------------------------------------------- question helpers

    /// <summary>Display name for a question; unnamed HII records (the hidden timing Numerics) get a readable tag.</summary>
    protected static string DisplayName(SetupQuestion q)
    {
        string trimmed = (q.Name ?? "").Trim();
        if (trimmed.Length > 0) return trimmed;
        string store = q.VarRef?.VarStoreName ?? "?";
        int off = q.VarRef?.ByteOffset ?? 0;
        return $"(unnamed {q.Kind} {store}+0x{off:X})";
    }

    protected static bool NameIs(SetupQuestion q, string name) =>
        (q.Name ?? "").Trim().Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Exact option-label lookup (OrdinalIgnoreCase, trimmed). Never resolves by index.</summary>
    protected static bool TryExactLabel(SetupQuestion q, string label, out long value)
    {
        foreach (var o in q.Options)
        {
            if (o.Text.Trim().Equals(label, StringComparison.OrdinalIgnoreCase)) { value = o.Value; return true; }
        }
        value = 0;
        return false;
    }

    /// <summary>Current default of a control (Optimal default, else the first option / IFR minimum).</summary>
    protected static long? CurrentValue(SetupQuestion q) =>
        q.OptimalDefault
        ?? (q.Options.Count > 0 ? q.Options[0].Value : (long?)null)
        ?? q.FailsafeDefault
        ?? q.MinValue;

    protected static void AppendCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        if (q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric)
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, value, dst);
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        string? reject = Reject(image, setup);
        if (reject != null)
            return new ModRecipePreview { IsApplicable = false, Summary = reject };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var items = Resolve(setup, apply, parameters);
        if (items.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} option found in Setup IFR." };

        int hidden = items.Count(i => RecipeSetupHelpers.IsHiddenOrLocked(i.Question));
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = $"Found {items.Count} {TargetLabel} option(s) ({hidden} hidden/locked; {ParamTag(parameters, mode)}).",
        };

        const int MaxSteps = 40;
        int steps = 0;
        foreach (var it in items)
        {
            if (steps++ >= MaxSteps) continue;
            string name = DisplayName(it.Question);

            if (it.Value is not long val)
            {
                preview.PlannedSteps.Add($"Unhide '{name}' (unlock only{(string.IsNullOrEmpty(it.Note) ? "" : $"; {it.Note}")}).");
                continue;
            }

            string label = RecipeSetupHelpers.DescribeOption(it.Question, val);
            string noteSuffix = string.IsNullOrEmpty(it.Note) ? "" : $"; {it.Note}";
            if (apply && it.SetDefault)
                preview.PlannedSteps.Add($"Set '{name}' Optimal & Failsafe default -> {val} ({label}) and unlock visibility{noteSuffix}.");
            else if (it.SetDefault)
                preview.PlannedSteps.Add($"Unhide '{name}' and export runtime command for {val} ({label}); ROM default left unchanged (Mode={mode}).");
            else
                preview.PlannedSteps.Add($"Unhide '{name}' (default unchanged; runtime command exported for current default {val}/{label}{(string.IsNullOrEmpty(it.Note) ? "" : $"; {it.Note}")}).");

            if (it.EmitCommand) AppendCommand(setup, it.Question, val, preview.RuntimeCommands);
        }
        if (items.Count > MaxSteps)
            preview.PlannedSteps.Add($"... and {items.Count - MaxSteps} more matched option(s) (all are unlocked; runtime commands below cover every resolved one).");

        foreach (string w in Warnings(parameters)) preview.Warnings.Add(w);
        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Vendor signature / PSB / Boot Guard style protection detected: prefer the exported setup_var_cv / RU.efi commands at runtime instead of reflashing SPI!");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        string? reject = Reject(image, setup);
        if (reject != null)
            return new ModRecipeResult { Success = false, Error = reject };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var items = Resolve(setup, apply, parameters);
        if (items.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };

        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0;

        foreach (var it in items)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, it.Question)) unlocked++;
            if (it.Value is not long val) continue;
            resolved++;
            if (it.EmitCommand) AppendCommand(setup, it.Question, val, runtimeCmds);
            if (apply && it.SetDefault)
            {
                if (setup.SetOptimalDefault(it.Question, val, out _)) defaults++;
                if (setup.SetFailsafeDefault(it.Question, val, out _)) defaults++;
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name}: {items.Count} matched ({resolved} with a resolved value), {unlocked} unlock change(s), {defaults} default change(s) (Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        foreach (string w in Warnings(parameters)) res.Warnings.Add(w);
        return res;
    }
}
