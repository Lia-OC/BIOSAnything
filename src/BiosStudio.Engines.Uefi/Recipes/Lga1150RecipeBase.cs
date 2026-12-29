using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// What a recipe wants for one matched question: the value exported in the runtime command, and whether it may
/// also be written into the Optimal/Failsafe ROM defaults when running Mode=Apply.
/// </summary>
public readonly record struct Lga1150Target(long Value, bool SetDefault);

/// <summary>
/// Shared implementation for the LGA1150 (Haswell / Broadwell-C, AMI Aptio IV) recipe wave
/// (research/older-platforms-lga1150.md §4). Modeled on <see cref="Am4RecipeBase"/> because the LGA1150
/// Ai Tweaker menus store ASUS rails/timings as IFR <c>String</c> text fields next to hidden numeric twins.
/// <para>
/// Rules that every recipe in the wave follows:
/// <list type="bullet">
/// <item>Default <c>Mode=UnlockOnly</c>: unhide (suppression splice + USER access) and export runtime commands only.</item>
/// <item><c>Mode=Apply</c> rewrites Optimal &amp; Failsafe defaults ONLY for controls whose varstore is safe to
/// dual-sync (<see cref="CanWriteRomDefault"/>): the main Setup varstore or an engine-excluded aux varstore.
/// The ASUS Ai Tweaker OCMR/TIMING varstores (C05FBA7D / 93C483A1) are not on the engine's aux list and would
/// fall back into the Setup-layout AMI StdDefaults record — so their defaults are never rewritten.</item>
/// <item><c>String</c> questions are unlock-only and never get a numeric <c>setup_var_cv</c> command
/// (writing a byte into a text field corrupts it).</item>
/// <item>Option values are resolved by (ANSI-stripped) option TEXT, never by raw index.</item>
/// </list>
/// </para>
/// </summary>
public abstract class Lga1150RecipeBase : IParameterizedModRecipe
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
            "UnlockOnly (default) unhides the matched controls and exports setup_var_cv / RU.efi / amisetupwriter runtime commands; " +
            "Apply also rewrites the Optimal & Failsafe defaults — only for controls in the main Setup varstore " +
            "(Ai Tweaker OCMR/TIMING defaults are never rewritten because the AMI StdDefaults dual-sync record is Setup-layout)."),
    ];

    /// <summary>Human label used in summaries / error text, e.g. "LGA1150 CPU Strap".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Risk shown in Preview.</summary>
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Platform + structural gate. Return false with a reason for a non-LGA1150 / wrong-shape ROM.</summary>
    protected abstract bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup);
    protected virtual string PlatformRejectReason => Lga1150Gates.GateRejectReason;

    /// <summary>The questions this recipe acts on.</summary>
    protected abstract IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters);

    /// <summary>Resolves the target for one match. Return false to leave the question unlock-only.</summary>
    protected abstract bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1150Target target, out string? note);

    /// <summary>Optional content gate evaluated after matching: return a reason string to reject the whole image.</summary>
    protected virtual string? RejectMatches(IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>How a matched question is named in previews (defaults to its trimmed name).</summary>
    protected virtual string DescribeMatch(SetupQuestion q) => q.Name.Trim();

    /// <summary>Recipe-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply) => [];

    /// <summary>Summary line for a preview (overridable for a richer platform-specific verdict).</summary>
    protected virtual string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters) =>
        $"Found {resolved} {TargetLabel} option(s): {string.Join(", ", matches.Select(DescribeMatch).Distinct())} (Mode={mode}).";

    // ---------------------------------------------------------------- helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    protected static List<SetupQuestion> Distinct(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    /// <summary>Only real value controls carry a numeric runtime command (String fields / menu refs do not).</summary>
    protected static bool HasNumericValue(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric;

    /// <summary>
    /// True when <see cref="UefiSetupModel.SetOptimalDefault"/> can rewrite this question's default without the
    /// engine's StdDefaults/MfgDefaults dual-sync fallback writing this varstore's offsets into the Setup-layout
    /// AMI StdDefaults record (the notes §56 corruption class). Mirrors the engine rule: the main Setup varstore
    /// is safe (StdDefaults IS Setup-shaped), the AMD aux varstores are excluded from the fallback by the engine,
    /// an exact NVRAM record named after the varstore is safe, and a ROM with no StdDefaults/MfgDefaults record
    /// never falls back. Everything else (ASUS LGA1150 OCMR C05FBA7D / TIMING 93C483A1) is refused.
    /// </summary>
    protected static bool CanWriteRomDefault(UefiSetupModel setup, SetupQuestion q)
    {
        var vr = q.VarRef;
        if (vr == null || vr.IsLegacyCmos) return false;
        Guid? g = vr.VarStoreGuid;
        if (g == UefiGuids.AmiSetupVarGuid) return true;
        if (g is { } gv && (gv == UefiGuids.AmdAodSetupVarGuid || gv == UefiGuids.AmdCbsVarGuid
                            || gv == UefiGuids.AmdPbsVarGuid || gv == UefiGuids.OcmrSettingsVarGuid))
            return true;
        if (setup.NvramDefaults.Any(n => n.Name.Equals(vr.VarStoreName, StringComparison.OrdinalIgnoreCase)))
            return true;
        return !setup.NvramDefaults.Any(n => n.Name.Equals("StdDefaults", StringComparison.OrdinalIgnoreCase)
                                             || n.Name.Equals("MfgDefaults", StringComparison.OrdinalIgnoreCase));
    }

    private static void AppendCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        if (HasNumericValue(q)) RecipeSetupHelpers.AppendRuntimeCommand(setup, q, value, dst);
    }

    private static ModRecipePreview NotApplicable(string summary) =>
        new() { IsApplicable = false, Summary = summary };

    /// <summary>
    /// Parameter validation shared by every LGA1150 recipe: an unknown key or a value outside the parameter's
    /// AllowedValues is refused instead of silently falling through (a "Mode=Applyy" typo must not enable the
    /// default-rewriting Apply path, and a misspelled key must not be ignored).
    /// </summary>
    private string? ValidateParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters == null) return null;
        foreach (var kv in parameters)
        {
            var p = Parameters.FirstOrDefault(x => x.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
            if (p == null)
                return $"unknown parameter '{kv.Key}' (supported: {string.Join(", ", Parameters.Select(x => x.Key))})";
            if (p.AllowedValues is { Count: > 0 } allowed
                && !allowed.Any(a => a.Equals(kv.Value?.Trim(), StringComparison.OrdinalIgnoreCase)))
                return $"invalid value '{kv.Value}' for parameter '{p.Key}' (allowed: {string.Join(", ", allowed)})";
        }
        return null;
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return NotApplicable("Requires a UEFI firmware image with an HII/IFR Setup model.");
        if (ValidateParameters(parameters) is { } paramError)
            return NotApplicable(paramError);
        if (!IsPlatformSupported(image, setup))
            return NotApplicable(PlatformRejectReason);

        var matches = Distinct(FindMatches(setup, parameters));
        if (matches.Count == 0)
            return NotApplicable($"No {TargetLabel} option found in Setup IFR.");
        if (RejectMatches(matches) is { } reject)
            return NotApplicable(reject);

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var resolved = new List<(SetupQuestion Q, Lga1150Target Target, string? Note)>();
        foreach (var q in matches)
        {
            if (TryResolve(setup, q, apply, parameters, out Lga1150Target t, out string? note)) resolved.Add((q, t, note));
        }
        if (resolved.Count == 0)
            return NotApplicable($"Found {matches.Count} {TargetLabel} candidate(s) but none is a resolvable control (list selectors / actions are skipped).");

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = BuildSummary(setup, resolved.Select(r => r.Q).ToList(), resolved.Count, mode, parameters),
        };

        bool refusedDefault = false;
        foreach (var (q, target, note) in resolved)
        {
            string name = DescribeMatch(q);
            if (q.Kind == SetupQuestionKind.String)
            {
                preview.PlannedSteps.Add($"Unhide '{name}' (String-typed BIOS text field — unlock only, no numeric value; " +
                                         $"enter the value in BIOS Setup or edit the text with RU.efi{NoteSuffix(note)}).");
                continue;
            }
            string label = Lga1150Gates.DescribeValue(q, target.Value);
            if (apply && target.SetDefault && CanWriteRomDefault(setup, q))
            {
                preview.PlannedSteps.Add($"Set '{name}' Optimal & Failsafe default -> {target.Value} ({label}) and unlock visibility.");
            }
            else if (apply && target.SetDefault)
            {
                refusedDefault = true;
                preview.PlannedSteps.Add($"Unhide '{name}'; ROM default NOT rewritten ({q.VarRef?.VarStoreName}+0x{q.VarRef?.ByteOffset:X} " +
                                         $"is not safe to dual-sync) — runtime command exported for {target.Value}/{label}.");
            }
            else
            {
                preview.PlannedSteps.Add($"Unhide '{name}' (default left unchanged; runtime command exported for {target.Value}/{label}).");
            }
            AppendCommand(setup, q, target.Value, preview.RuntimeCommands);
        }

        if (refusedDefault)
            preview.Warnings.Add("Mode=Apply: the Ai Tweaker varstore (VARSTORE_OCMR_SETTINGS_NAME C05FBA7D / " +
                                 "VARSTORE_OCMR_TIMING_SETTINGS_NAME 93C483A1) is not on the engine's aux-varstore list, so " +
                                 "SetOptimalDefault would fall back into the Setup-layout AMI StdDefaults record and corrupt " +
                                 "unrelated Setup defaults — the ROM default is left alone; use the exported setup_var_cv command " +
                                 "(runtime, zero-flash) or set the value in BIOS.");

        foreach (string w in Warnings(parameters, apply)) preview.Warnings.Add(w);
        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv / RU.efi commands at runtime instead of reflashing SPI!");

        return preview;
    }

    private static string NoteSuffix(string? note) => string.IsNullOrWhiteSpace(note) ? "" : $"; {note}";

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (ValidateParameters(parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!IsPlatformSupported(image, setup))
            return new ModRecipeResult { Success = false, Error = PlatformRejectReason };

        var allMatches = FindMatches(setup, parameters).ToList();
        var matches = Distinct(allMatches);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} option found in Setup IFR." };
        if (RejectMatches(matches) is { } reject)
            return new ModRecipeResult { Success = false, Error = reject };

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0, refused = 0;

        // Unhide EVERY matched copy (e.g. the hidden "CPU Configuration" twin of `Overclocking lock` shares
        // varstore+offset with the Main copy, so DistinctControls keeps only one for value/command work).
        foreach (var q in allMatches)
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;

        foreach (var q in matches)
        {
            if (!TryResolve(setup, q, apply, parameters, out Lga1150Target t, out _)) continue;
            resolved++;
            AppendCommand(setup, q, t.Value, runtimeCmds);

            if (apply && t.SetDefault && q.Kind != SetupQuestionKind.String)
            {
                if (!CanWriteRomDefault(setup, q)) { refused++; continue; }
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
            Summary = $"Prepared {Name}: {matches.Count} matched ({resolved} resolved), {unlocked} unlock change(s), " +
                      $"{defaults} default change(s){(refused > 0 ? $", {refused} default(s) refused (varstore not StdDefaults-safe)" : "")} (Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        if (refused > 0)
            res.Warnings.Add("Mode=Apply: Ai Tweaker varstore defaults were NOT rewritten (StdDefaults dual-sync would corrupt unrelated Setup defaults); use the exported runtime commands.");
        foreach (string w in Warnings(parameters, apply)) res.Warnings.Add(w);
        return res;
    }
}
