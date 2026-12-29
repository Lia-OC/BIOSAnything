using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// EPYC cTDP / Package Power Limit (SP3) and TDP / PPT (SP5) — enable Manual and set watts
/// (research/recipe-specs-epyc-server.md §A3). The vendor Setup / AmdSetup copies live in H12SSL (Setup+0xF7C..0xF8E)
/// and H13SSL/H13DSH (AmdSetup+0x39E..0x3A5); offsets are discovered from the IFR, never hard-coded.
/// </summary>
public sealed class EpycCtdpPplRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(
        @"^(cTDP Control|cTDP|TDP Control|TDP|PPT Control|PPT|Package Power Limit Control|Package Power Limit)$",
        RegexOptions.Compiled);

    private enum TargetState { Resolved, Keep, Failed }

    public string Id => "uefi.epyc-ctdp-ppl";
    public string Name => "EPYC cTDP / Package Power Limit (SP3) and TDP / PPT (SP5) — enable Manual and set watts";
    public string Description =>
        "Sets cTDP Control -> Manual + cTDP W and Package Power Limit Control -> Manual + Package Power Limit W on EPYC SP3 (H12SSL), and TDP Control -> Manual + TDP W + Package Power Limit (PPT) Control -> Manual + Package Power Limit W on EPYC SP5 (H13SSL/H13DSH), with range/fused-TDP validation and setup_var_cv runtime commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("CtdpWatts", "cTDP (W, SP3)", "0", null,
            "cTDP watt target for SP3 (H12SSL 'cTDP Control'/'cTDP'). 0 = leave untouched."),
        new("PplWatts", "Package Power Limit (W, SP3 PPL)", "0", null,
            "Package Power Limit watt target for SP3 ('Package Power Limit Control'/'Package Power Limit'). 0 = leave untouched."),
        new("TdpWatts", "TDP (W, SP5)", "0", null,
            "TDP watt target for SP5 (H13SSL/H13DSH 'TDP Control'/'TDP'). 0 = leave untouched."),
        new("PptWatts", "PPT (W, SP5 Package Power Limit)", "0", null,
            "PPT / Package Power Limit watt target for SP5 ('Package Power Limit Control'/'Package Power Limit', named PPT in CBS). 0 = leave untouched."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly only unhides the controls and exports runtime setup_var_cv commands; Apply also writes the Optimal/Failsafe defaults."),
        new("Force", "Allow watts above the fused TDP", "false", ["true", "false"],
            "Allow a watt target above the fused TDP default the ROM exposes. Without Force the recipe refuses such values when the ROM carries a plausible fused default (>= 50 W)."),
    ];

    private static bool IsControlQuestion(SetupQuestion q)
    {
        if (!ServerGates.IsEditable(q)) return false;
        string n = q.Name.Trim();
        return n.Equals("cTDP Control", StringComparison.OrdinalIgnoreCase)
            || n.Equals("TDP Control", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Package Power Limit Control", StringComparison.OrdinalIgnoreCase)
            || n.Equals("PPT Control", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup) =>
        ServerGates.IsAmdServerPlatform(image, setup)
        && setup.AllQuestions.Any(IsControlQuestion);

    private static List<ServerGates.ControlGroup> FindGroups(UefiSetupModel setup)
    {
        var matches = setup.AllQuestions.Where(q => ServerGates.IsEditable(q) && TargetPattern.IsMatch(q.Name.Trim()));
        return ServerGates.GroupControls(ServerGates.PreferSetupVarStore(matches));
    }

    private static bool IsControlName(string name) => name.EndsWith("Control", StringComparison.Ordinal);

    private static long WattsFor(string name, bool isSp5, long ctdp, long ppl, long tdp, long ppt) => name switch
    {
        "cTDP Control" or "cTDP" => ctdp,
        "TDP Control" or "TDP" => tdp,
        "PPT Control" or "PPT" => ppt,
        "Package Power Limit Control" or "Package Power Limit" => isSp5 ? ppt : ppl,
        _ => 0,
    };

    private static TargetState ResolveTarget(SetupQuestion q, bool isSp5, long ctdp, long ppl, long tdp, long ppt,
        bool force, out long value, out string note)
    {
        value = 0;
        note = "";
        string name = q.Name.Trim();
        long watts = WattsFor(name, isSp5, ctdp, ppl, tdp, ppt);

        if (IsControlName(name))
        {
            if (watts <= 0) { note = "no watts requested"; return TargetState.Keep; }
            if (ServerGates.TryResolveSemantic(q, ["Manual"], 1, out value))
            {
                note = "Manual";
                return TargetState.Resolved;
            }
            note = "Manual option not offered";
            return TargetState.Failed;
        }

        if (watts <= 0) { note = "no watts requested"; return TargetState.Keep; }
        if (watts > 0xFFFFFFFFL) { note = $"{watts} W is outside the 32-bit range"; return TargetState.Failed; }
        if (q.MinValue.HasValue && watts < q.MinValue.Value) { note = $"{watts} W is below the ROM minimum {q.MinValue.Value}"; return TargetState.Failed; }
        if (q.MaxValue.HasValue && watts > q.MaxValue.Value) { note = $"{watts} W is above the ROM maximum {q.MaxValue.Value}"; return TargetState.Failed; }

        long? fused = q.OptimalDefault;
        if (!force && fused is >= 50 and <= 2000 && watts > fused.Value)
        {
            note = $"{watts} W exceeds the fused TDP default {fused.Value} W (pass Force=true to override)";
            return TargetState.Failed;
        }

        value = watts;
        note = $"{watts} W";
        return TargetState.Resolved;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No EPYC cTDP/TDP/Package Power controls found — AMD EPYC SP3/SP5 Supermicro only (H12SSL/H13SSL/H13DSH); ASRock EPYC, Intel and consumer boards are not targeted.",
            };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No EPYC cTDP/TDP/Package Power options found in Setup IFR." };

        if (!TryGetWatts(parameters, "CtdpWatts", out long ctdp, out string? pErr)
            || !TryGetWatts(parameters, "PplWatts", out long ppl, out pErr)
            || !TryGetWatts(parameters, "TdpWatts", out long tdp, out pErr)
            || !TryGetWatts(parameters, "PptWatts", out long ppt, out pErr))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Invalid watt parameter: {pErr}. Use a decimal number of watts (0 = leave untouched)." };

        bool force = RecipeSetupHelpers.GetBoolParam(parameters, "Force", false);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        bool isSp5 = groups.Any(g => g.Representative.Name.Trim() is "TDP Control" or "TDP" or "PPT Control" or "PPT");
        int hidden = groups.Count(ServerGates.GroupHidden);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {groups.Count} EPYC power control(s) ({hidden} hidden/locked): {string.Join(", ", groups.Select(g => g.Representative.Name.Trim()).Distinct())} ({(isSp5 ? "SP5 TDP/PPT" : "SP3 cTDP/PPL")}; CtdpWatts={ctdp}, PplWatts={ppl}, TdpWatts={tdp}, PptWatts={ppt}, Mode={mode}).",
        };

        int resolved = 0;
        foreach (var g in groups)
        {
            var q = g.Representative;
            var state = ResolveTarget(q, isSp5, ctdp, ppl, tdp, ppt, force, out long target, out string note);
            if (state == TargetState.Resolved)
            {
                resolved++;
                string label = ServerGates.Describe(q, target, note);
                if (IsControlName(q.Name.Trim()))
                {
                    preview.PlannedSteps.Add(apply
                        ? $"Set '{q.Name}' Optimal & Failsafe default -> {target} ({label}) — Control -> Manual first, then the numeric."
                        : $"Unlock '{q.Name}' and export runtime command -> {target} ({label}) (default left unchanged; Mode=UnlockOnly) — Control -> Manual first, then the numeric.");
                }
                else
                {
                    preview.PlannedSteps.Add($"{q.Name} {note} (routed to SMU via Pstate/PPT)." + (apply ? " Set as Optimal & Failsafe default." : " Runtime value; ROM default unchanged (Mode=UnlockOnly)."));
                }
                ServerGates.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
            else if (state == TargetState.Keep)
            {
                preview.PlannedSteps.Add($"Leave '{q.Name}' unchanged ({note}; set a watts parameter to change it).");
            }
            else
            {
                preview.Warnings.Add($"{q.Name}: {note}; skipped.");
                preview.PlannedSteps.Add($"Leave '{q.Name}' unchanged ({note}).");
            }
        }

        if (resolved == 0)
            preview.Warnings.Add("No watts parameter set (CtdpWatts/PplWatts/TdpWatts/PptWatts) — nothing is written; preview only shows the matched controls (set a watt value to arm the recipe).");

        // Report the fused TDP the ROM exposes (numeric default) for operator context.
        var numericRep = groups.Select(g => g.Representative)
            .FirstOrDefault(q => q.Kind == SetupQuestionKind.Numeric && q.Name.Trim() is "cTDP" or "TDP");
        if (numericRep != null)
        {
            long fused = numericRep.OptimalDefault ?? 0;
            preview.PlannedSteps.Add(fused >= 50
                ? $"Fused TDP exposed by the ROM: {fused} W ('{numericRep.Name}' default)." + (force ? " Force=true: exceeding it is allowed." : " Requests above it are refused unless Force=true.")
                : $"Fused TDP exposed by the ROM: {fused} (not populated in this IFR; the SMU validates/clamps out-of-range requests).");
        }

        preview.Warnings.Add("Raising Package Power Limit / cTDP / TDP above the fused/thermal design voids the thermal spec; on retail SKUs the SMU may clamp silently (EnableOcMode rejected on retail Genoa).");
        if (force)
            preview.Warnings.Add("Force=true: watt values outside the ROM's fused TDP range are allowed.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer the exported setup_var_cv commands at runtime instead of reflashing SPI.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "No EPYC cTDP/TDP/Package Power controls found — AMD EPYC SP3/SP5 Supermicro only." };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No EPYC cTDP/TDP/Package Power options found in Setup IFR." };

        if (!TryGetWatts(parameters, "CtdpWatts", out long ctdp, out string? pErr)
            || !TryGetWatts(parameters, "PplWatts", out long ppl, out pErr)
            || !TryGetWatts(parameters, "TdpWatts", out long tdp, out pErr)
            || !TryGetWatts(parameters, "PptWatts", out long ppt, out pErr))
            return new ModRecipeResult { Success = false, Error = $"Invalid watt parameter: {pErr}." };

        bool force = RecipeSetupHelpers.GetBoolParam(parameters, "Force", false);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        bool isSp5 = groups.Any(g => g.Representative.Name.Trim() is "TDP Control" or "TDP" or "PPT Control" or "PPT");

        var runtimeCmds = new List<string>();
        int modified = 0, resolved = 0, skipped = 0;

        foreach (var g in groups)
        {
            var q = g.Representative;
            if (ServerGates.UnlockGroup(setup, g)) modified++;
            var state = ResolveTarget(q, isSp5, ctdp, ppl, tdp, ppt, force, out long target, out _);
            if (state == TargetState.Resolved)
            {
                resolved++;
                ServerGates.AppendRuntimeCommand(setup, q, target, runtimeCmds);
                if (apply)
                {
                    if (setup.SetOptimalDefault(q, target, out _)) modified++;
                    if (setup.SetFailsafeDefault(q, target, out _)) modified++;
                }
            }
            else if (state == TargetState.Failed)
            {
                skipped++;
            }
        }

        if (resolved == 0)
            return new ModRecipeResult { Success = false, Error = "No EPYC cTDP/TDP/PPT watts requested (set CtdpWatts/PplWatts/TdpWatts/PptWatts > 0)." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable EPYC power target changed." : null,
            Summary = $"Prepared EPYC cTDP/TDP/PPT ({resolved} target(s), {skipped} skipped, {modified} change(s); Mode={mode}, {(isSp5 ? "SP5" : "SP3")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static bool TryGetWatts(IReadOnlyDictionary<string, string>? parameters, string key, out long watts, out string? error)
    {
        watts = 0;
        error = null;
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "0");
        if (!long.TryParse(raw, out watts) || watts < 0 || watts > 0xFFFFFFFFL)
        {
            error = $"{key}='{raw}'";
            watts = 0;
            return false;
        }
        return true;
    }
}
