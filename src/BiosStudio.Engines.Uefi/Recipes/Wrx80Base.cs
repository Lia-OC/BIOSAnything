using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Per-question decision returned by <see cref="Wrx80Base.TryResolve"/>: the value exported in the runtime command,
/// and whether it is also written to the Optimal/Failsafe defaults when the recipe runs in Mode=Apply.
/// </summary>
public readonly record struct Wrx80Target(long Value, bool SetDefault);

/// <summary>
/// Companion edit returned by <see cref="Wrx80Base.Extras"/>: a question unlocked (and optionally set) alongside the
/// matched set without inflating the <c>Found N</c> count. <see cref="Note"/> is shown in the preview step.
/// </summary>
public readonly record struct Wrx80Extra(SetupQuestion Question, long Value, bool SetDefault, string Note, bool EmitCommand = true);

/// <summary>
/// Shared implementation for the WRX80 / Threadripper PRO recipe wave (research/wrx80-modding.md).
/// <para>
/// Same contract as the AM4-deep / AM5-deep waves (<see cref="Am4DeepBase"/>, <see cref="Am5DeepBase"/>) - tight
/// anchored question-name list, option values resolved by TEXT (never by value guess or option index: AOD and CBS
/// spell the same NPS / memory-clock selector with the options in a different order, and the vendor copies spell
/// the MMIO limit '43' vs '43bit (8TB)'), <c>Mode=UnlockOnly</c> by default and a risk level that may depend on the
/// mode (<see cref="RiskFor"/>) - but gated on <see cref="Wrx80Gates"/> (AMD EFS + WRX80 / sWRX8 marker) instead of
/// the AM4/AM5 gates.
/// </para>
/// <para>
/// Target identity is <b>name + (VarStore, byte offset)</b> (<see cref="TargetKey"/>): Supermicro ships every
/// AOD/CBS/PBS module twice and the merged model can carry the same row from several copies, so a value is
/// previewed/planned once per physical variable byte. The WRX80 surface is the shared AGESA HII set: the AMD
/// Overclocking module (<c>AOD_SETUP</c>, varstore id 0xF000), AMD CBS (<c>AmdSetup</c>, 0x5000) and AMD PBS
/// (<c>AMD_PBS_SETUP</c>, 0x0001), plus ASUS's own <c>VARSTORE_OCMR_SETTINGS_NAME</c> Ai Tweaker block and the
/// vendor Setup copies of a few knobs (Supermicro / ASRock Rack / Gigabyte).
/// </para>
/// </summary>
public abstract class Wrx80Base : IParameterizedModRecipe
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

    /// <summary>Human label used in summaries / error text, e.g. \"WRX80 CBS NPS\".</summary>
    protected abstract string TargetLabel { get; }

    protected virtual bool IncludeOneOf => true;
    protected virtual bool IncludeNumeric => true;
    protected virtual bool IncludeCheckBox => true;
    protected virtual bool IncludeStrings => false;
    protected virtual bool IncludeSubmenuRefs => false;

    /// <summary>Risk shown in Preview when the mode does not change it (default Warning: OC / voltage / memory knobs).</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Risk for the concrete parameter set (spec risk levels differ between UnlockOnly and a value write).</summary>
    protected virtual SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) => PreviewRiskLevel;

    /// <summary>Reject text when the WRX80 platform matched but the recipe's own names are absent.</summary>
    protected virtual string NoMatchReason => $"No {TargetLabel} option found in Setup IFR.";

    /// <summary>
    /// Resolves what this recipe wants for one matched question. Return false to leave the question unlock-only
    /// (no default rewrite, no runtime command) - <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note);

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Short parameter tag appended to the preview summary (e.g. \"Mode=UnlockOnly, Bits=43\").</summary>
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    /// <summary>Recipe-specific store filter evaluated after <see cref="TargetPattern"/> matched.</summary>
    protected virtual bool ExtraMatches(SetupQuestion q) => true;

    /// <summary>
    /// Extra gate reason returned after a non-empty match set: null when the match set is usable, otherwise the
    /// reason shown instead of \"Applicable: True\".
    /// </summary>
    protected virtual string? GateRejectReason(IFirmwareImage image, UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>Companion rows unlocked / set alongside the matched set. Not counted in Found N.</summary>
    protected virtual IEnumerable<Wrx80Extra> Extras(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters) => [];

    // ---------------------------------------------------------------- matching

    protected static string CleanName(SetupQuestion q) => q.Name.Trim();

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    protected static string StoreOf(SetupQuestion q) => q.VarRef?.VarStoreName ?? "";

    /// <summary>
    /// Kind/backing-store gate evaluated AFTER <see cref="TargetPattern"/> matched: no unresolved VarStore \"-\"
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

    /// <summary>Target identity: question name + (VarStore, byte offset) - two rows that share it are one firmware byte.</summary>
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
    protected static bool TryCurrent(SetupQuestion q, out Wrx80Target target)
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
        target = new Wrx80Target(cur.Value, false);
        return true;
    }

    /// <summary>
    /// Resolves a OneOf option by its TEXT: exact match first (case-insensitive, trimmed), then the first option
    /// whose text contains the wanted token as a whole word. Never falls back to a value or an index.
    /// </summary>
    protected static bool TryResolveByText(SetupQuestion q, string wanted, out long value)
    {
        value = 0;
        string want = wanted.Trim();
        if (want.Length == 0) return false;
        var exact = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(want, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            value = exact.Value;
            return true;
        }
        var token = Regex.Match(want, @"^[A-Za-z0-9.]+");
        if (!token.Success) return false;
        string tokenText = token.Value;
        var loose = q.Options.FirstOrDefault(o =>
        {
            var m = Regex.Match(o.Text.Trim(), @"^[A-Za-z0-9.]+");
            return m.Success && m.Value.Equals(tokenText, StringComparison.OrdinalIgnoreCase);
        });
        if (loose != null)
        {
            value = loose.Value;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves a memory-clock style option ("2000MHz", "2000 MHZ") by the NUMBER in its label text. Returns false
    /// when no option offers the requested frequency.
    /// </summary>
    protected static bool TryResolveMhzLabel(SetupQuestion q, long mhz, out long value)
    {
        foreach (var o in q.Options)
        {
            var m = Regex.Match(o.Text, @"(\d+)\s*MHz", RegexOptions.IgnoreCase);
            if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n == mhz)
            {
                value = o.Value;
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>
    /// Resolves an MMIO-limit style option by the BIT COUNT in its label text: '43' on the AMD PBS copy
    /// (Auto/38..43) and '43bit (8TB)' on the Supermicro / ASRock Rack / Gigabyte Setup copies.
    /// </summary>
    protected static bool TryResolveBitLabel(SetupQuestion q, long bits, out long value)
    {
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Equals(bits.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
            var m = Regex.Match(t, @"^(\d+)\s*(?:bit|bits)\b", RegexOptions.IgnoreCase);
            if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n == bits)
            {
                value = o.Value;
                return true;
            }
        }
        value = 0;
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
        if (!Wrx80Gates.IsWrx80(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = Wrx80Gates.RejectReason };

        var matches = Dedupe(setup.AllQuestions.Where(MatchesQuestion));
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
            RiskLevel = RiskFor(apply, parameters),
            Summary = $"Found {matches.Count} {TargetLabel} option(s) ({hidden} hidden/locked; {ParamTag(parameters, mode)}).",
        };

        const int MaxSteps = 40;
        int steps = 0;
        foreach (var q in matches)
        {
            string name = CleanName(q);
            if (steps >= MaxSteps) continue;

            if (q.Kind == SetupQuestionKind.SubmenuRef)
            {
                steps++;
                preview.PlannedSteps.Add($"Unhide submenu '{name}' (menu visibility only - no value to set).");
                continue;
            }
            if (!TryResolve(q, apply, parameters, out Wrx80Target t, out string? note))
            {
                steps++;
                preview.PlannedSteps.Add($"Unhide '{name}' (unlock only{(string.IsNullOrEmpty(note) ? "" : $"; {note}")}).");
                continue;
            }
            string label = RecipeSetupHelpers.DescribeOption(q, t.Value);
            steps++;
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
        if (!Wrx80Gates.IsWrx80(image, setup))
            return new ModRecipeResult { Success = false, Error = Wrx80Gates.RejectReason };

        var matches = Dedupe(setup.AllQuestions.Where(MatchesQuestion));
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
            if (!TryResolve(q, apply, parameters, out Wrx80Target t, out _)) continue;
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
