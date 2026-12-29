using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Xeon Sub-NUMA Clustering (SNC) + UMA-based clustering (research/recipe-specs-epyc-server.md §A8).
///
/// SNC lives in the <c>SocketMpLinkConfig</c> VarStore (2b9b22de-2ad4-4abc-957d-5f18c504a05c) — SPC741D8
/// (q 0x0118, +0x18: AUTO=15*, Disabled=0, Enable SNC2=2, Enable SNC4=4) and GNRD8 (q 0x0105, +0x1A: 0/1/15 with
/// string-ID collision labels). UMA-Based Clustering lives in <c>SocketCommonRcConfig</c> (4402ca38-808f-4279-
/// bcec-5baf8d59092f, q 0xF301 +0x2: Disable=0, Hemisphere=2, Quadrant=4) on the W790 / MS33 workstations.
/// X12SPA (Ice Lake-W) exposes UMA only and no SNC — it is a server board and stays N/A (spec §A8 negative
/// control); the W790 / MS33 path is recognised through the workstation-class filename hint in ServerGates.
///
/// Verb set is unlock + rationale + runtime: Intel server ROMs default to Mode=UnlockOnly because set-default
/// lands inside the Boot Guard / FIT / ACM protected ranges (GNRD8 is blocked even for unhide). On W790 / MS33
/// UMA is outside the protected ranges, so Mode=Apply (set-default) is allowed there.
/// </summary>
public sealed class IntelServerSncRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(
        @"^(SNC|UMA[- ]Based Clustering|1LM Memory Interleave Granularity)$",
        RegexOptions.Compiled);

    private static readonly string[] SocketConfigStores =
        ["SocketMemoryConfig", "SocketCommonRcConfig", "SocketMpLinkConfig", "SocketPowerManagementConfig"];

    private enum TargetState { Resolved, Keep, Failed }

    public string Id => "uefi.intel-server-snc";
    public string Name => "Xeon Sub-NUMA Clustering (SNC) + UMA-based clustering";
    public string Description =>
        "Unlocks Sub-NUMA Clustering in the SocketMpLinkConfig VarStore (SPC741D8 SocketMpLinkConfig+0x18, GNRD8 +0x1A: Disabled=0, SNC2=2, SNC4=4, Auto=15; GNRD8 exposes a binary 0/1/15 option) and UMA-Based Clustering in SocketCommonRcConfig (W790 / MS33 q 0xF301 +0x2: Disable=0, Hemisphere=2, Quadrant=4), resolves values from the generation-stable value table because the multi-HII labels are string-ID collisions, and exports setup_var_cv runtime commands. UnlockOnly by default on the server ROMs (set-default is blocked by the protected-range guard); Mode=Apply (set-default) is offered for the W790 / MS33 workstation path.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Snc", "Sub-NUMA Clustering", "SNC2", ["Disabled", "SNC2", "SNC4", "Auto"],
            "Disabled = 0, SNC2 = 2 (Enable SNC2), SNC4 = 4 (Enable SNC4), Auto = 15. A ROM that only offers a binary SNC option (GNRD8: 0/1/15) maps SNC2 to 1 = Enabled."),
        new("UmaClustering", "UMA-Based Clustering (W790 / MS33)", "Hemisphere", ["Disable", "Hemisphere", "Quadrant"],
            "Disable = 0 (All2All), Hemisphere = 2, Quadrant = 4 (the W790 / MS33 ROM default). Only valid while SNC is disabled."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly splices the visibility gates and exports runtime setup_var_cv commands. Apply also writes the Optimal/Failsafe defaults — set-default is blocked by the protected-range guard on the Xeon 6 server ROMs (GNRD8 is blocked even for unhide) but works on the W790 / MS33 workstation path."),
    ];

    // ---------------------------------------------------------------- platform gate

    /// <summary>
    /// Xeon SNC gate (spec §A8): a SocketMpLinkConfig VarStore + an editable SNC item, or — for the W790 / MS33
    /// workstation class only — UMA-Based Clustering in a Socket* config store with SocketMpLinkConfig present.
    /// X12SPA (UMA, no SNC, server board), X299 / Rampage / TRX40 / WRX80 HEDT boards, EPYC and consumer boards
    /// stay N/A.
    /// </summary>
    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup, IReadOnlyList<ServerGates.ControlGroup> groups)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        // Only the W790 / MS33 workstation generation is targeted (UMA-Based Clustering). Other workstation-class
        // hints (X299 / Rampage / TRX40 / WRX80) share the VarStore but are HEDT boards and must stay N/A.
        if (ServerGates.IsWorkstationClassBoard(image) && !ServerGates.IsW790ClassBoard(image)) return false;
        if (!ServerGates.HasSocketMpLinkConfig(setup)) return false;
        if (groups.Count == 0) return false;
        if (groups.Any(g => g.Representative.Name.Trim().Equals("SNC", StringComparison.Ordinal))) return true;
        return ServerGates.IsW790ClassBoard(image);
    }

    private static bool IsSocketConfigVarStore(SetupQuestion q)
    {
        if (q.VarRef == null) return false;
        if (q.VarRef.VarStoreGuid == UefiGuids.SocketMemoryConfigGuid
            || q.VarRef.VarStoreGuid == UefiGuids.SocketCommonRcConfigGuid
            || q.VarRef.VarStoreGuid == UefiGuids.SocketMpLinkConfigGuid
            || q.VarRef.VarStoreGuid == UefiGuids.SocketPowerManagementConfigGuid)
            return true;
        string n = q.VarRef.VarStoreName ?? "";
        return SocketConfigStores.Any(s => n.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ServerGates.ControlGroup> FindGroups(UefiSetupModel setup)
    {
        var matches = setup.AllQuestions.Where(q => ServerGates.IsEditable(q)
            && TargetPattern.IsMatch(q.Name.Trim())
            && IsSocketConfigVarStore(q));
        return ServerGates.GroupControls(matches);
    }

    // ---------------------------------------------------------------- value resolution (value table first, labels optional)

    /// <summary>
    /// SNC value resolution: clean label first (SPC741D8: 'Disabled', 'Enable SNC2 (2-clusters)', 'Enable SNC4
    /// (4-clusters)', 'AUTO'), then the value table 0 / 2 / 4 / 15. ROMs with a binary SNC option (GNRD8: 0/1/15,
    /// labels 'Hard Drive'/'Removable Drive') map SNC2 to 1 = Enabled.
    /// </summary>
    internal static bool TryResolveSnc(SetupQuestion q, string wanted, out long value, out string semantic)
    {
        value = 0;
        semantic = "";
        switch (wanted.Trim().ToUpperInvariant())
        {
            case "DISABLED":
                semantic = "Disabled";
                if (ServerGates.TryResolveSemantic(q, ["Disabled", "Disable"], 0, out value)) return true;
                semantic = "Disabled (0) is not offered by this ROM";
                return false;

            case "SNC2":
                if (ServerGates.TryResolveByLabelContaining(q, out value, "snc2", "snc 2"))
                {
                    semantic = "Enable SNC2";
                    return true;
                }
                if (ServerGates.HasOptionValue(q, 2)) { value = 2; semantic = "Enable SNC2"; return true; }
                if (ServerGates.HasOptionValue(q, 1))
                {
                    value = 1;
                    semantic = "SNC enabled (binary SNC option on this ROM: 1 = Enabled)";
                    return true;
                }
                semantic = "SNC2 (2) is not offered by this ROM";
                return false;

            case "SNC4":
                if (ServerGates.TryResolveByLabelContaining(q, out value, "snc4", "snc 4"))
                {
                    semantic = "Enable SNC4";
                    return true;
                }
                if (ServerGates.HasOptionValue(q, 4)) { value = 4; semantic = "Enable SNC4"; return true; }
                semantic = "SNC4 (4) is not offered by this ROM";
                return false;

            case "AUTO":
                if (ServerGates.TryResolveByLabelContaining(q, out value, "auto"))
                {
                    semantic = "Auto";
                    return true;
                }
                if (ServerGates.HasOptionValue(q, 15)) { value = 15; semantic = "Auto"; return true; }
                semantic = "Auto (15) is not offered by this ROM";
                return false;

            default:
                semantic = $"'{wanted}' is not Disabled/SNC2/SNC4/Auto";
                return false;
        }
    }

    /// <summary>UMA-Based Clustering: Disable (All2All) = 0, Hemisphere = 2, Quadrant = 4.</summary>
    internal static bool TryResolveUma(SetupQuestion q, string wanted, out long value, out string semantic)
    {
        value = 0;
        long fallback;
        switch (wanted.Trim().ToLowerInvariant())
        {
            case "disable": semantic = "Disable (All2All)"; fallback = 0; break;
            case "hemisphere": semantic = "Hemisphere"; fallback = 2; break;
            case "quadrant": semantic = "Quadrant"; fallback = 4; break;
            default: semantic = $"'{wanted}' is not Disable/Hemisphere/Quadrant"; return false;
        }
        if (ServerGates.TryResolveByLabelContaining(q, out value, semantic)) return true;
        if (ServerGates.HasOptionValue(q, fallback)) { value = fallback; return true; }
        semantic = $"{semantic} ({fallback}) is not offered by this ROM";
        return false;
    }

    private static TargetState ResolveTarget(SetupQuestion q, string snc, string uma, out long value, out string semantic)
    {
        value = 0;
        semantic = "";
        string name = q.Name.Trim();

        if (name.Equals("SNC", StringComparison.Ordinal))
            return TryResolveSnc(q, snc, out value, out semantic) ? TargetState.Resolved : TargetState.Failed;

        if (name.StartsWith("UMA", StringComparison.OrdinalIgnoreCase))
            return TryResolveUma(q, uma, out value, out semantic) ? TargetState.Resolved : TargetState.Failed;

        // 1LM Memory Interleave Granularity: single-valued (3 = 4KB Target, 256B Channel) on MS33 / X12SPA —
        // unlock only, no value parameter.
        semantic = "unlock only (single value offered on this ROM)";
        return TargetState.Keep;
    }

    // ---------------------------------------------------------------- preview

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var groups = FindGroups(setup);
        if (!IsApplicablePlatform(image, setup, groups))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No Xeon Sub-NUMA Clustering found — needs the SocketMpLinkConfig VarStore (2b9b22de-2ad4-4abc-957d-5f18c504a05c) with an SNC item (SPC741D8 / GNRD8 / X13SWA), or a W790 / MS33 workstation with UMA-Based Clustering. X12SPA (UMA only, Ice Lake-W), X299-class HEDT, EPYC and consumer boards are not targeted.",
            };

        string snc = RecipeSetupHelpers.GetParam(parameters, "Snc", "SNC2");
        string uma = RecipeSetupHelpers.GetParam(parameters, "UmaClustering", "Hemisphere");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        bool workstation = ServerGates.IsWorkstationClassBoard(image);
        int hidden = groups.Count(ServerGates.GroupHidden);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {groups.Count} Xeon NUMA clustering option(s) ({hidden} hidden/locked): {string.Join(", ", groups.Select(g => g.Representative.Name.Trim()).Distinct())} (Snc={snc}, UmaClustering={uma}, Mode={mode}).",
        };

        preview.PlannedSteps.Add($"Splice the SuppressIf / GrayOutIf gates of {hidden} hidden clustering item(s) and export setup_var_cv runtime commands.");

        bool binarySnc = false;
        int resolved = 0;
        foreach (var g in groups)
        {
            var q = g.Representative;
            var state = ResolveTarget(q, snc, uma, out long target, out string semantic);
            if (state == TargetState.Resolved)
            {
                resolved++;
                string label = ServerGates.Describe(q, target, semantic);
                if (q.Name.Trim().Equals("SNC", StringComparison.Ordinal) && target == 1) binarySnc = true;
                preview.PlannedSteps.Add($"{q.Name} → {target} ({label})" + (apply
                    ? " — set as Optimal & Failsafe default and unlock."
                    : " — runtime value; ROM default left unchanged (Mode=UnlockOnly)."));
                ServerGates.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
            else if (state == TargetState.Keep)
            {
                preview.PlannedSteps.Add($"Unlock '{q.Name}' only — value left unchanged (current default: {q.OptimalDefault?.ToString() ?? "none"}).");
            }
            else
            {
                preview.Warnings.Add($"{q.Name}: {semantic}; skipped.");
                preview.PlannedSteps.Add($"Unlock '{q.Name}' only — requested value skipped ({semantic}).");
            }
        }

        if (binarySnc)
            preview.Warnings.Add("This ROM exposes a binary SNC option (0 = Disabled, 1 = Enabled, 15 = Auto; labels are string-ID collisions): SNC2 is delivered as 1 = Enabled.");

        if (groups.Any(g => g.Representative.Name.Trim().Equals("SNC", StringComparison.Ordinal)) && resolved > 0
            && !snc.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            preview.Warnings.Add("SNC requires symmetric DIMM population: SNC2 needs left-to-right DIMM symmetry, SNC4 needs full symmetry — otherwise the BIOS silently forces Disabled (Intel EDC 6th-gen tuning guide / Lenovo LP1836). SNC also changes the NUMA topology the OS sees (check 'lscpu' / 'numactl -H' after reboot).");
            if (snc.Equals("SNC4", StringComparison.OrdinalIgnoreCase))
                preview.Warnings.Add("SNC4 is not supported on 5th-gen Xeon Scalable and can create the same IO-bandwidth hotspot issue as EPYC NPS4 — use SNC2 unless you have a measured reason.");
            if (snc.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                preview.Warnings.Add("SNC=Auto lets the BIOS pick the clustering mode from the DIMM population; the resulting topology can differ between boots after a DIMM change.");
        }

        if (uma.Trim().Equals("Hemisphere", StringComparison.OrdinalIgnoreCase) || uma.Trim().Equals("Quadrant", StringComparison.OrdinalIgnoreCase))
            preview.Warnings.Add("UMA-Based Clustering (Hemisphere = 2, Quadrant = 4) is only valid while SNC is disabled; the W790 / MS33 ROM default is Quadrant (4).");

        if (apply && workstation)
            preview.PlannedSteps.Add("Mode=Apply: W790-class set-default builds PASS (0x1114 verified) — UMA-Based Clustering sits in SocketCommonRcConfig, outside the protected ranges.");
        else if (apply)
            preview.Warnings.Add("Mode=Apply writes the Setup default store: on the Xeon 6 server ROMs that write falls inside the Boot Guard / FIT / ACM protected ranges and is refused by the protected-range guard (GNRD8 is blocked even for unhide, spec §A8/§2.4). Use Mode=UnlockOnly and the exported setup_var_cv commands.");
        else if (resolved > 0)
            preview.PlannedSteps.Add("UnlockOnly: the IFR gates are spliced and the values are delivered as setup_var_cv runtime commands — the ROM default is untouched.");

        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected (VerifiedAndMeasured): prefer the exported setup_var_cv runtime commands instead of reflashing SPI.");

        return preview;
    }

    // ---------------------------------------------------------------- build plan

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var groups = FindGroups(setup);
        if (!IsApplicablePlatform(image, setup, groups))
            return new ModRecipeResult { Success = false, Error = "No Xeon Sub-NUMA Clustering found (SocketMpLinkConfig + SNC item, or W790 / MS33 UMA-Based Clustering)." };

        string snc = RecipeSetupHelpers.GetParam(parameters, "Snc", "SNC2");
        string uma = RecipeSetupHelpers.GetParam(parameters, "UmaClustering", "Hemisphere");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int modified = 0, resolved = 0, skipped = 0;

        foreach (var g in groups)
        {
            var q = g.Representative;
            if (ServerGates.UnlockGroup(setup, g)) modified++;
            var state = ResolveTarget(q, snc, uma, out long target, out _);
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
            return new ModRecipeResult { Success = false, Error = "No Xeon SNC / UMA clustering option changed (requested value not offered and nothing to unhide)." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable Xeon SNC / UMA target changed." : null,
            Summary = $"Prepared Xeon SNC / UMA clustering ({resolved} value(s), {skipped} skipped, {modified} change(s); Snc={snc}, UmaClustering={uma}, Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        if (apply && !ServerGates.IsWorkstationClassBoard(image))
            res.Warnings.Add("Mode=Apply on a Xeon server ROM: the Setup default write is expected to be blocked by the protected-range guard (Boot Guard / FIT / ACM).");
        return res;
    }
}
