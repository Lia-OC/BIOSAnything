using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// EPYC NUMA topology — NUMA Nodes Per Socket (NPS1/2/4) + ACPI SRAT L3 Cache as NUMA Domain + Memory interleaving
/// (+ size on SP3), research/recipe-specs-epyc-server.md §A2. Name-regex over the EPYC vendor Setup copies
/// (H12SSL Setup+0xF94..0xF97) and the SP5 CBS copies (H13SSL/H13DSH AmdSetup). Offsets move ±1 between SP5 builds —
/// never hard-coded.
/// </summary>
public sealed class EpycNpsTopologyRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(
        @"^(NUMA Nodes Per Socket|ACPI SRAT L3 Cache As NUMA Domain|Memory [Ii]nterleaving( size)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private enum TargetState { Resolved, Keep, Failed }

    public string Id => "uefi.epyc-nps-topology";
    public string Name => "EPYC NPS topology + SRAT L3 domain + interleaving";
    public string Description =>
        "Sets NUMA Nodes Per Socket (NPS0/NPS1/NPS2/NPS4/Auto), ACPI SRAT L3 Cache As NUMA Domain and Memory interleaving (+ size on SP3) on AMD EPYC SP3/SP5 Supermicro boards, splices the SP5 Workload Profile SuppressIf gates and exports setup_var_cv runtime commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Nps", "NUMA Nodes Per Socket", "1", ["0", "1", "2", "4", "Auto"],
            "NPS0 = 0, NPS1 = 1, NPS2 = 2, NPS4 = 3, Auto = 7 (identical values on H12SSL/H13SSL/H13DSH)."),
        new("SratL3", "ACPI SRAT L3 Cache As NUMA Domain", "enable", ["enable", "disable", "keep"],
            "enable = Enabled (1), disable = Disabled (0), keep = leave the ROM value untouched."),
        new("Interleave", "Memory interleaving", "keep", ["keep", "Auto", "Disabled"],
            "keep = leave untouched; Auto = 7; Disabled = 0."),
        new("InterleaveSize", "Memory interleaving size (SP3)", "keep", ["keep", "auto", "256B", "512B", "1KB", "2KB", "4KB"],
            "SP3 only (H12SSL Setup+0xF97): 256B = 0 … 4KB = 4, auto = 7; keep = leave untouched."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly only unhides the options and exports runtime setup_var_cv commands; Apply also writes the Optimal/Failsafe defaults (set-default build verified PASS on H12SSL)."),
    ];

    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!ServerGates.IsAmdServerPlatform(image, setup)) return false;
        // The primary knob must exist (H12SSL/H13SSL/H13DSH). ASRock EPYC ROMs expose only Memory interleaving /
        // SRAT in their CBS module — not an NPS selector — and stay N/A per the report's negative controls.
        return setup.AllQuestions.Any(q => ServerGates.IsEditable(q)
            && q.Name.Trim().Equals("NUMA Nodes Per Socket", StringComparison.OrdinalIgnoreCase));
    }

    private static List<ServerGates.ControlGroup> FindGroups(UefiSetupModel setup)
    {
        var matches = setup.AllQuestions.Where(q => ServerGates.IsEditable(q) && TargetPattern.IsMatch(q.Name.Trim()));
        return ServerGates.GroupControls(ServerGates.PreferSetupVarStore(matches));
    }

    private static TargetState ResolveTarget(SetupQuestion q, string nps, string srat, string interleave, string size,
        out long value, out string semantic)
    {
        value = 0;
        semantic = "";
        string name = q.Name.Trim();

        if (name.Equals("NUMA Nodes Per Socket", StringComparison.OrdinalIgnoreCase))
        {
            string key = nps.Trim().ToUpperInvariant();
            string label = key switch { "0" => "NPS0", "1" => "NPS1", "2" => "NPS2", "4" => "NPS4", "AUTO" => "Auto", _ => "NPS1" };
            long fallback = key switch { "0" => 0, "1" => 1, "2" => 2, "4" => 3, "AUTO" => 7, _ => 1 };
            semantic = label;
            return ServerGates.TryResolveSemantic(q, [label], fallback, out value) ? TargetState.Resolved : TargetState.Failed;
        }

        if (name.StartsWith("ACPI SRAT L3 Cache", StringComparison.OrdinalIgnoreCase))
        {
            switch (srat.Trim().ToLowerInvariant())
            {
                case "enable":
                    semantic = "Enabled";
                    return ServerGates.TryResolveSemantic(q, ["Enabled", "Enable"], 1, out value) ? TargetState.Resolved : TargetState.Failed;
                case "disable":
                    semantic = "Disabled";
                    return ServerGates.TryResolveSemantic(q, ["Disabled", "Disable"], 0, out value) ? TargetState.Resolved : TargetState.Failed;
                default:
                    semantic = "keep";
                    return TargetState.Keep;
            }
        }

        if (name.StartsWith("Memory interleaving size", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Memory Interleaving Size", StringComparison.OrdinalIgnoreCase))
        {
            switch (size.Trim().ToLowerInvariant())
            {
                case "keep": semantic = "keep"; return TargetState.Keep;
                case "auto":
                    semantic = "Auto";
                    return ServerGates.TryResolveSemantic(q, ["Auto"], 7, out value) ? TargetState.Resolved : TargetState.Failed;
                case "256b":
                    semantic = "256 Bytes";
                    return ServerGates.TryResolveSemantic(q, ["256 Bytes", "256 B", "256B"], 0, out value) ? TargetState.Resolved : TargetState.Failed;
                case "512b":
                    semantic = "512 Bytes";
                    return ServerGates.TryResolveSemantic(q, ["512 Bytes", "512 B", "512B"], 1, out value) ? TargetState.Resolved : TargetState.Failed;
                case "1kb":
                    semantic = "1 KB";
                    return ServerGates.TryResolveSemantic(q, ["1 KB", "1KB"], 2, out value) ? TargetState.Resolved : TargetState.Failed;
                case "2kb":
                    semantic = "2 KB";
                    return ServerGates.TryResolveSemantic(q, ["2 KB", "2KB"], 3, out value) ? TargetState.Resolved : TargetState.Failed;
                case "4kb":
                    semantic = "4 KB";
                    return ServerGates.TryResolveSemantic(q, ["4 KB", "4KB"], 4, out value) ? TargetState.Resolved : TargetState.Failed;
                default: semantic = "keep"; return TargetState.Keep;
            }
        }

        // Memory interleaving
        switch (interleave.Trim().ToLowerInvariant())
        {
            case "auto":
                semantic = "Auto";
                return ServerGates.TryResolveSemantic(q, ["Auto"], 7, out value) ? TargetState.Resolved : TargetState.Failed;
            case "disabled":
                semantic = "Disabled";
                return ServerGates.TryResolveSemantic(q, ["Disabled", "Disable"], 0, out value) ? TargetState.Resolved : TargetState.Failed;
            default:
                semantic = "keep";
                return TargetState.Keep;
        }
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
                Summary = "No EPYC NUMA topology (NUMA Nodes Per Socket) found — AMD EPYC SP3/SP5 Supermicro only (H12SSL/H13SSL/H13DSH); ASRock EPYC, Intel and consumer boards are not targeted.",
            };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No EPYC NUMA topology option found in Setup IFR." };

        string nps = RecipeSetupHelpers.GetParam(parameters, "Nps", "1");
        string srat = RecipeSetupHelpers.GetParam(parameters, "SratL3", "enable");
        string interleave = RecipeSetupHelpers.GetParam(parameters, "Interleave", "keep");
        string size = RecipeSetupHelpers.GetParam(parameters, "InterleaveSize", "keep");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        int hidden = groups.Count(ServerGates.GroupHidden);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {groups.Count} EPYC NUMA topology option(s) ({hidden} hidden/locked): {string.Join(", ", groups.Select(g => g.Representative.Name.Trim()).Distinct())} (Nps={nps}, SratL3={srat}, Interleave={interleave}, Mode={mode}).",
        };

        foreach (var g in groups)
        {
            var q = g.Representative;
            var state = ResolveTarget(q, nps, srat, interleave, size, out long target, out string semantic);
            if (state == TargetState.Resolved)
            {
                string label = ServerGates.Describe(q, target, semantic);
                preview.PlannedSteps.Add(apply
                    ? $"Set '{q.Name}' Optimal & Failsafe default -> {target} ({label}) and unlock visibility."
                    : $"Unlock '{q.Name}' and export runtime command -> {target} ({label}) (default left unchanged; Mode=UnlockOnly).");
                ServerGates.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
            else if (state == TargetState.Keep)
            {
                preview.PlannedSteps.Add($"Leave '{q.Name}' unchanged (current default: {q.OptimalDefault?.ToString() ?? "none"}).");
            }
            else
            {
                preview.Warnings.Add($"{q.Name}: requested value is not offered by this ROM (options: {string.Join(", ", q.Options.Select(o => o.Text))}); skipped — never rounded to a neighbour.");
                preview.PlannedSteps.Add($"Leave '{q.Name}' unchanged (requested value not offered).");
            }
        }

        if (!nps.Trim().Equals("1", StringComparison.OrdinalIgnoreCase) && !nps.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            preview.Warnings.Add(nps.Trim() == "0"
                ? "NPS0 interleaves memory across both sockets — valid on 2P systems only; AMD recommends NPS1 for most workloads."
                : "NPS2/NPS4 split each socket into 2/4 NUMA domains; AMD engineers recommend using them only with a clear reason — NPS4 can create IO bandwidth hotspots and the OS must see the domains (check 'numactl -H' after reboot).");
        }
        if (srat.Trim().Equals("enable", StringComparison.OrdinalIgnoreCase))
            preview.Warnings.Add("SRAT-L3 adds one NUMA domain per CCX/L3 cache — this changes the CPU list the OS sees.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer the exported setup_var_cv commands at runtime instead of reflashing SPI.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "No EPYC NUMA topology (NUMA Nodes Per Socket) found — AMD EPYC SP3/SP5 Supermicro only." };

        var groups = FindGroups(setup);
        if (groups.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No EPYC NUMA topology option found in Setup IFR." };

        string nps = RecipeSetupHelpers.GetParam(parameters, "Nps", "1");
        string srat = RecipeSetupHelpers.GetParam(parameters, "SratL3", "enable");
        string interleave = RecipeSetupHelpers.GetParam(parameters, "Interleave", "keep");
        string size = RecipeSetupHelpers.GetParam(parameters, "InterleaveSize", "keep");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int modified = 0, resolved = 0, skipped = 0;

        foreach (var g in groups)
        {
            var q = g.Representative;
            if (ServerGates.UnlockGroup(setup, g)) modified++;
            var state = ResolveTarget(q, nps, srat, interleave, size, out long target, out _);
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

        if (resolved == 0 && modified == 0)
            return new ModRecipeResult { Success = false, Error = "No EPYC NUMA topology option changed (requested values not offered and nothing to unhide)." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable NUMA topology target changed." : null,
            Summary = $"Prepared EPYC NUMA topology ({resolved} option(s) set, {skipped} skipped, {modified} change(s); Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
