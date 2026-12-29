using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Xeon Scalable RAS policy — Patrol Scrub (+ Interval / Address Mode), ADDDC Sparing, Memory Rank Sparing,
/// Multi Rank Sparing, Mirror Mode, SDDC / SDDC Plus One, Correctable Error Threshold, PPR Type, Enhanced PPR
/// (research/recipe-specs-epyc-server.md §A7).
///
/// The items live in the <c>SocketMemoryConfig</c> VarStore (98cf19ed-4109-4681-b79d-9196757c7824) and, for
/// Mirror Mode, <c>SocketCommonRcConfig</c> (4402ca38-808f-4279-bcec-5baf8d59092f). Values are resolved from
/// the option label first (the current per-module HII string binding resolves the Intel labels cleanly:
/// Disabled = 0, Enabled = 1, Enable at End of POST = 2, PPR Disabled/Hard PPR/Soft PPR = 0/1/2 — Supermicro
/// X12SPA-TF manual MNL-2273 lists the same option order) and fall back to that generation-stable value table
/// when a ROM still returns a string-ID collision label ('Hard Drive', 'Removable Drive'); a rejected label is
/// reported with its numeric meaning. NOTE: the research spec's "On=0 / Off=1" table was an artefact of the
/// older global-string binding — the bound strings read Disabled = 0 / Enabled = 1 on X12SPA, SPC741D8 and
/// GNRD8, and setting 0 would DISABLE the feature. Duplicate names on PchSetup / IoeSetup (SPC741D8) are
/// ignored: only the Socket* config VarStores are matched.
///
/// Verb set is unlock + runtime only: set-default writes on the Intel server ROMs land inside the Boot Guard /
/// FIT / ACM protected ranges and are refused by the protected-range guard (spec §2.4), so the default mode is
/// UnlockOnly — the IFR SuppressIf/GrayOutIf gates are spliced and the chosen values are exported as
/// setup_var_cv commands. Mode=Apply writes the defaults and warns that --force + a recovery path is required.
/// </summary>
public sealed class IntelServerRasPolicyRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(
        @"^(Patrol Scrub|Patrol Scrub Interval|Patrol Scrub Address Mode|ADDDC Sparing|Memory Rank Sparing|Multi Rank Sparing|Mirror Mode|SDDC|SDDC Plus One|Correctable Error Threshold|PPR Type|Enhanced PPR)$",
        RegexOptions.Compiled);

    private const string Keep = "Keep";

    private static readonly string[] SocketConfigStores =
        ["SocketMemoryConfig", "SocketCommonRcConfig", "SocketMpLinkConfig", "SocketPowerManagementConfig"];

    private static readonly string[] Presets = ["UnlockOnly", "Hardened", "Latency"];

    private enum TargetState { Resolved, Keep, Failed }

    public string Id => "uefi.intel-server-ras-policy";
    public string Name => "Xeon Scalable RAS policy — Patrol Scrub, ADDDC, rank sparing, mirroring, SDDC, PPR";
    public string Description =>
        "Unlocks the Xeon Scalable RAS block in the SocketMemoryConfig / SocketCommonRcConfig VarStores (Patrol Scrub + Interval + Address Mode, ADDDC Sparing, Memory Rank Sparing, Multi Rank Sparing, Mirror Mode, SDDC / SDDC Plus One, Correctable Error Threshold, PPR Type, Enhanced PPR) and exports setup_var_cv runtime commands for the chosen values. Preset=Hardened arms the full ECC hardening set, Preset=Latency disables scrubbing (benchmark only), Preset=UnlockOnly (default) only splices the visibility gates. Values are resolved from the generation-stable value table (On=0 / Off=1 / 2=Enable at End of POST / PPR Type 0-1-2) because the multi-HII Intel ROMs return string-ID collision labels; set-default is blocked by the protected-range guard on these ROMs, so Mode=UnlockOnly is the default.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Preset", "RAS preset", "UnlockOnly", ["UnlockOnly", "Hardened", "Latency"],
            "UnlockOnly = splice the visibility gates only and export runtime commands for any explicit value. Hardened = Patrol Scrub On (0), Patrol Scrub Interval 24 h, ADDDC Sparing On (0), Memory Rank Sparing On (0), SDDC On (0), PPR Type Soft (2), Correctable Error Threshold 512, Mirror Mode untouched. Latency = Patrol Scrub Off (1), Interval 0, ADDDC Off (1), SDDC Off (1) — disables ECC scrubbing."),
        new("PatrolScrub", "Patrol Scrub", Keep, [Keep, "On", "Off", "EndOfPost"],
            "On = 0, Off = 1, EndOfPost = 2 (Enable at End of POST). Keep follows the Preset / leaves the ROM value untouched."),
        new("ScrubInterval", "Patrol Scrub Interval (hours)", Keep, null,
            "0..24 hours (X12SPA default 24). Keep leaves the ROM value untouched."),
        new("Adddc", "ADDDC Sparing", Keep, [Keep, "On", "Off"],
            "Adaptive Double Device Data Correction: On = 0, Off = 1 (X12SPA default 1 = Off)."),
        new("RankSparing", "Memory Rank Sparing", Keep, [Keep, "On", "Off"], "On = 0, Off = 1."),
        new("Mirror", "Mirror Mode", Keep, [Keep, "Full", "Partial", "Off"],
            "Full = 1, Partial = 3 (SocketCommonRcConfig). Keep is the default: value 0 ('On' at 0 on X12SPA) is a generation-dependent string collision and is never written blindly; 'Off' is reported and skipped."),
        new("Sddc", "SDDC", Keep, [Keep, "On", "Off"], "Single Device Data Correction: On = 0, Off = 1."),
        new("Cet", "Correctable Error Threshold", Keep, null,
            "0..32767 (X12SPA default 512). Keep leaves the ROM value untouched."),
        new("PprType", "PPR Type", Keep, [Keep, "Disabled", "Hard", "Soft"],
            "Post Package Repair: Disabled = 0, Hard PPR = 1 (X12SPA default), Soft PPR = 2."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly splices the visibility gates and exports runtime setup_var_cv commands (set-default is blocked by the protected-range guard — Boot Guard / FIT / ACM — on X12SPA / SPC741D8 / GNRD8). Apply also writes the Optimal/Failsafe defaults and needs --force plus a recovery path (BMC / SPI programmer)."),
    ];

    // ---------------------------------------------------------------- platform gate

    /// <summary>
    /// Xeon Scalable server RAS gate (spec §A7): the SocketMemoryConfig VarStore is present, at least two RAS
    /// items match, and the board is not an AMD EPYC/CBS platform and not a workstation / HEDT board
    /// (W790 / MS33 / X299 / Rampage / TRX40 / WRX80 share the VarStore but are out of scope — report A7 negative
    /// controls). EPYC has no SocketMemoryConfig; consumer Z890 / AM5 / X299 boards are rejected here.
    /// </summary>
    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup, IReadOnlyList<ServerGates.ControlGroup> groups)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        if (ServerGates.IsWorkstationClassBoard(image)) return false;
        if (!ServerGates.HasSocketMemoryConfig(setup)) return false;
        return groups.Count >= 2;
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

    // ---------------------------------------------------------------- preset + value resolution

    private static string Pick(string explicitValue, string presetValue) =>
        explicitValue.Trim().Equals(Keep, StringComparison.OrdinalIgnoreCase) ? presetValue : explicitValue.Trim();

    private static bool TryApplyPreset(string preset, out string patrol, out string interval, out string adddc,
        out string rankSparing, out string mirror, out string sddc, out string cet, out string pprType)
    {
        bool hardened = preset.Equals("Hardened", StringComparison.OrdinalIgnoreCase);
        bool latency = preset.Equals("Latency", StringComparison.OrdinalIgnoreCase);

        patrol = hardened ? "On" : latency ? "Off" : Keep;
        interval = hardened ? "24" : latency ? "0" : Keep;
        adddc = hardened ? "On" : latency ? "Off" : Keep;
        rankSparing = hardened ? "On" : Keep;
        mirror = Keep;
        sddc = hardened ? "On" : latency ? "Off" : Keep;
        cet = hardened ? "512" : Keep;
        pprType = hardened ? "Soft" : Keep;
        return Presets.Any(p => p.Equals(preset, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryResolveOnOff(SetupQuestion q, string wanted, string semanticOn, string semanticOff,
        out long value, out string semantic)
    {
        // The bound option strings on X12SPA / SPC741D8 / GNRD8 read Disabled=0 / Enabled=1 (verified via
        // `setup search --json`), while the older global-string binding produced On=0 / Off=1. Resolve by exact
        // label first (both spellings), and only fall back to the generation-stable value table when every option
        // label is a string-ID collision — never blindly write 0 when the ROM's clean labels make 0 = Disabled.
        bool allLabelsJunk = q.Options.Count > 0 && q.Options.All(o => ServerGates.IsJunkLabel(o.Text));
        switch (wanted.Trim().ToLowerInvariant())
        {
            case "on":
                if (ServerGates.TryResolveByExactLabels(q, out value, "On", "Enabled", "Enable"))
                {
                    semantic = semanticOn;
                    return true;
                }
                if (allLabelsJunk && ServerGates.HasOptionValue(q, 0))
                {
                    value = 0;
                    semantic = semanticOn;
                    return true;
                }
                value = 0;
                semantic = $"{semanticOn} is not offered by this ROM";
                return false;
            case "off":
                if (ServerGates.TryResolveByExactLabels(q, out value, "Off", "Disabled", "Disable"))
                {
                    semantic = semanticOff;
                    return true;
                }
                if (allLabelsJunk && ServerGates.HasOptionValue(q, 1))
                {
                    value = 1;
                    semantic = semanticOff;
                    return true;
                }
                value = 0;
                semantic = $"{semanticOff} is not offered by this ROM";
                return false;
            default:
                value = 0;
                semantic = $"'{wanted}' is not On/Off";
                return false;
        }
    }

    private static bool TryResolveRange(SetupQuestion q, string raw, long min, long max, string unit,
        out long value, out string semantic)
    {
        value = 0;
        semantic = "";
        if (!long.TryParse(raw.Trim(), out long parsed))
        {
            semantic = $"'{raw}' is not a number";
            return false;
        }
        if (parsed < min || parsed > max)
        {
            semantic = $"{parsed} is outside {min}..{max}";
            return false;
        }
        if (!ServerGates.HasOptionValue(q, parsed))
        {
            semantic = $"{parsed} is not offered by this ROM" + (q.MinValue.HasValue || q.MaxValue.HasValue
                ? $" (range {q.MinValue?.ToString() ?? "?"}..{q.MaxValue?.ToString() ?? "?"})" : "");
            return false;
        }
        value = parsed;
        semantic = $"{parsed} {unit}".Trim();
        return true;
    }

    private static TargetState ResolveTarget(SetupQuestion q, string patrol, string interval, string adddc,
        string rankSparing, string mirror, string sddc, string cet, string pprType, out long value, out string semantic)
    {
        value = 0;
        semantic = "";
        string name = q.Name.Trim();

        switch (name)
        {
            case "Patrol Scrub":
                if (patrol.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                if (patrol.Trim().Equals("EndOfPost", StringComparison.OrdinalIgnoreCase))
                {
                    semantic = "Enable at End of POST";
                    return ServerGates.TryResolveSemantic(q, ["Enable at End of POST", "End of POST", "EndOfPost"], 2, out value)
                        ? TargetState.Resolved : TargetState.Failed;
                }
                return TryResolveOnOff(q, patrol, "On", "Off", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "Patrol Scrub Interval":
                if (interval.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                return TryResolveRange(q, interval, 0, 24, "hours", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "ADDDC Sparing":
                if (adddc.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                return TryResolveOnOff(q, adddc, "On", "Off", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "Memory Rank Sparing":
                if (rankSparing.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                return TryResolveOnOff(q, rankSparing, "On", "Off", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "SDDC":
            case "SDDC Plus One":
                if (sddc.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                return TryResolveOnOff(q, sddc, "On", "Off", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "Correctable Error Threshold":
                if (cet.Equals(Keep, StringComparison.OrdinalIgnoreCase)) { semantic = Keep; return TargetState.Keep; }
                return TryResolveRange(q, cet, 0, 32767, "", out value, out semantic)
                    ? TargetState.Resolved : TargetState.Failed;

            case "PPR Type":
                switch (pprType.Trim().ToLowerInvariant())
                {
                    case "keep": semantic = Keep; return TargetState.Keep;
                    case "disabled":
                        semantic = "PPR Disabled";
                        return ServerGates.TryResolveSemantic(q, ["PPR Disabled", "Disabled"], 0, out value)
                            ? TargetState.Resolved : TargetState.Failed;
                    case "hard":
                        semantic = "Hard PPR";
                        return ServerGates.TryResolveSemantic(q, ["Hard PPR", "Hard"], 1, out value)
                            ? TargetState.Resolved : TargetState.Failed;
                    case "soft":
                        semantic = "Soft PPR";
                        return ServerGates.TryResolveSemantic(q, ["Soft PPR", "Soft"], 2, out value)
                            ? TargetState.Resolved : TargetState.Failed;
                    default:
                        semantic = $"'{pprType}' is not Disabled/Hard/Soft";
                        return TargetState.Failed;
                }

            case "Mirror Mode":
                switch (mirror.Trim().ToLowerInvariant())
                {
                    case "keep": semantic = Keep; return TargetState.Keep;
                    case "full":
                        semantic = "Full Mirror Mode";
                        return ServerGates.TryResolveSemantic(q, ["Full Mirror Mode", "Full"], 1, out value)
                            ? TargetState.Resolved : TargetState.Failed;
                    case "partial":
                        semantic = "Partial Mirror Mode";
                        return ServerGates.TryResolveSemantic(q, ["Partial Mirror Mode", "Partial Mode", "Partial"], 3, out value)
                            ? TargetState.Resolved : TargetState.Failed;
                    case "off":
                        semantic = "Mirror Mode 0 is generation-dependent (the X12SPA label 'On' at value 0 is a string collision) and is never written blindly — clear it in the BIOS menu";
                        return TargetState.Failed;
                    default:
                        semantic = $"'{mirror}' is not Keep/Full/Partial/Off";
                        return TargetState.Failed;
                }

            default:
                // Patrol Scrub Address Mode, Multi Rank Sparing, Enhanced PPR: no preset/param writes them; unlock only.
                semantic = "unlock only (no value parameter)";
                return TargetState.Keep;
        }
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
                Summary = "No Xeon Scalable server RAS policy found — needs the SocketMemoryConfig VarStore (98cf19ed-4109-4681-b79d-9196757c7824) with at least 2 RAS items (Patrol Scrub / ADDDC Sparing / rank sparing / Mirror Mode / SDDC / PPR Type). W790 / MS33 / X299-class workstation boards, EPYC and consumer boards are not targeted.",
            };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        if (!TryApplyPreset(preset, out string pPatrol, out string pInterval, out string pAdddc, out string pRank,
                out string pMirror, out string pSddc, out string pCet, out string pPpr))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Unknown Preset '{preset}'. Use UnlockOnly, Hardened or Latency.",
            };

        string patrol = Pick(RecipeSetupHelpers.GetParam(parameters, "PatrolScrub", Keep), pPatrol);
        string interval = Pick(RecipeSetupHelpers.GetParam(parameters, "ScrubInterval", Keep), pInterval);
        string adddc = Pick(RecipeSetupHelpers.GetParam(parameters, "Adddc", Keep), pAdddc);
        string rankSparing = Pick(RecipeSetupHelpers.GetParam(parameters, "RankSparing", Keep), pRank);
        string mirror = Pick(RecipeSetupHelpers.GetParam(parameters, "Mirror", Keep), pMirror);
        string sddc = Pick(RecipeSetupHelpers.GetParam(parameters, "Sddc", Keep), pSddc);
        string cet = Pick(RecipeSetupHelpers.GetParam(parameters, "Cet", Keep), pCet);
        string pprType = Pick(RecipeSetupHelpers.GetParam(parameters, "PprType", Keep), pPpr);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        int hidden = groups.Count(ServerGates.GroupHidden);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {groups.Count} Xeon Scalable RAS option(s) ({hidden} hidden/locked): {string.Join(", ", groups.Select(g => g.Representative.Name.Trim()).Distinct())} (Preset={preset}, Mode={mode}).",
        };

        preview.PlannedSteps.Add($"Splice the SuppressIf / GrayOutIf gates of {hidden} hidden RAS item(s) (IFR-only change) and export setup_var_cv runtime commands for the values below.");

        int resolved = 0, junkLabelled = 0;
        foreach (var g in groups)
        {
            var q = g.Representative;
            var state = ResolveTarget(q, patrol, interval, adddc, rankSparing, mirror, sddc, cet, pprType,
                out long target, out string semantic);
            if (state == TargetState.Resolved)
            {
                resolved++;
                if (q.Options.Any(o => o.Value == target && ServerGates.IsJunkLabel(o.Text))) junkLabelled++;
                string label = ServerGates.Describe(q, target, semantic);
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

        if (junkLabelled > 0)
            preview.Warnings.Add($"Label pollution: {junkLabelled} option text(s) on this ROM are string-ID collisions ('Hard Drive', 'Removable Drive', 'Change Settings'); values were taken from the generation-stable value table (Patrol Scrub / ADDDC / rank sparing / SDDC: 0 = On, 1 = Off, 2 = Enable at End of POST) and printed with their numeric meaning.");

        if (preset.Equals("Latency", StringComparison.OrdinalIgnoreCase))
            preview.Warnings.Add("Latency preset disables ECC scrubbing (Patrol Scrub=Off, ADDDC=Off, SDDC=Off): that opens a silent data corruption window — benchmark use only, never on production data you care about.");

        if (mirror.Equals("Full", StringComparison.OrdinalIgnoreCase) || mirror.Equals("Partial", StringComparison.OrdinalIgnoreCase))
            preview.Warnings.Add("Mirror Mode halves (Full) or reduces (Partial) the usable memory capacity and requires matched DIMMs; ADDDC / rank sparing and mirroring are mutually exclusive in many Intel memory controllers.");

        if (apply)
            preview.Warnings.Add("Mode=Apply writes the Setup default store: on the Xeon Scalable server ROMs (X12SPA / SPC741D8 / GNRD8) that write falls inside the Boot Guard / FIT / ACM protected ranges and is refused by the protected-range guard (set-default BLOCKED, spec §2.4). Use Mode=UnlockOnly and the exported setup_var_cv commands, or reflash with --force only with a hardware recovery path (BMC / SPI programmer).");
        else if (resolved == 0)
            preview.PlannedSteps.Add("Preset=UnlockOnly: no value is written — pass Preset=Hardened / Preset=Latency or individual PatrolScrub / Adddc / Sddc / PprType / Cet / Mirror values to also export value writes.");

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
            return new ModRecipeResult { Success = false, Error = "No Xeon Scalable server RAS policy found (SocketMemoryConfig VarStore with >= 2 RAS items)." };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        if (!TryApplyPreset(preset, out string pPatrol, out string pInterval, out string pAdddc, out string pRank,
                out string pMirror, out string pSddc, out string pCet, out string pPpr))
            return new ModRecipeResult { Success = false, Error = $"Unknown Preset '{preset}' (UnlockOnly, Hardened or Latency)." };

        string patrol = Pick(RecipeSetupHelpers.GetParam(parameters, "PatrolScrub", Keep), pPatrol);
        string interval = Pick(RecipeSetupHelpers.GetParam(parameters, "ScrubInterval", Keep), pInterval);
        string adddc = Pick(RecipeSetupHelpers.GetParam(parameters, "Adddc", Keep), pAdddc);
        string rankSparing = Pick(RecipeSetupHelpers.GetParam(parameters, "RankSparing", Keep), pRank);
        string mirror = Pick(RecipeSetupHelpers.GetParam(parameters, "Mirror", Keep), pMirror);
        string sddc = Pick(RecipeSetupHelpers.GetParam(parameters, "Sddc", Keep), pSddc);
        string cet = Pick(RecipeSetupHelpers.GetParam(parameters, "Cet", Keep), pCet);
        string pprType = Pick(RecipeSetupHelpers.GetParam(parameters, "PprType", Keep), pPpr);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int modified = 0, resolved = 0, skipped = 0;

        foreach (var g in groups)
        {
            var q = g.Representative;
            if (ServerGates.UnlockGroup(setup, g)) modified++;
            var state = ResolveTarget(q, patrol, interval, adddc, rankSparing, mirror, sddc, cet, pprType,
                out long target, out _);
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

        var plan = setup.BuildPatchPlan();
        if (plan.IsEmpty && runtimeCmds.Count == 0)
            return new ModRecipeResult
            {
                Success = false,
                Error = "Nothing to change: no value requested (Preset=UnlockOnly) and no RAS gate was spliceable on this ROM.",
            };

        var res = new ModRecipeResult
        {
            Success = true,
            Summary = $"Prepared Xeon Scalable RAS policy ({resolved} value(s), {skipped} skipped, {modified} change(s); Preset={preset}, Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        if (apply)
            res.Warnings.Add("Mode=Apply: the Setup default write is expected to be blocked by the protected-range guard on Xeon Scalable server ROMs (Boot Guard / FIT / ACM).");
        if (preset.Equals("Latency", StringComparison.OrdinalIgnoreCase))
            res.Warnings.Add("Latency preset disables ECC scrubbing — silent data corruption window; benchmark use only.");
        return res;
    }
}
