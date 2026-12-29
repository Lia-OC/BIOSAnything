using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel C621 (Purley / Apache Pass 100-series) &amp; C621A (Whitley / Barlow Pass 200-series)
/// Optane DC Persistent Memory (PMEM / DCPMM / DDR-T) enablement &amp; configuration recipe.
/// Unlocks hidden <c>SocketMemoryConfig</c> / <c>SocketCommonRcConfig</c> / <c>FnvSetup</c> knobs,
/// applies Dual-Sync defaults, reports <see cref="PmemFirmwareAnalyzer"/> Tier 1/2/3 readiness,
/// and emits <c>setup_var_cv</c> / <c>ipmctl</c> / <c>ndctl</c> post-flash guidance.
/// </summary>
public sealed class C621PmemEnableRecipe : IParameterizedModRecipe
{
    private static readonly Regex PmemModePattern = new(
        @"(Volatile\s*Memory\s*Mode|Memory\s*Mode\s*(Selection)?|1LM/2LM)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AppDirectPattern = new(
        @"(Persistent\s*Memory|App\s*Direct|AppDirect|PMem\s*Mode|NVDIMM\s*Interleave|Factory\s*Reset\s*Clear|Snoopy\s*Mode\s*for\s*2LM)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FreezeLockPattern = new(
        @"(Freeze\s*Lock|Security\s*Freeze\s*Lock|Disable\s*Freeze\s*Lock)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AdrPattern = new(
        @"(\bADR\b|Asynchronous\s*DRAM\s*Refresh|Extended\s*ADR|\beADR\b|ADR\s*on\s*Pmem)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MmiohBasePattern = new(
        @"(MMIO\s*High\s*Base|MMIOH\s*Base)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MmiohSizePattern = new(
        @"(MMIO\s*High\s*(Granularity|Size)|MMIOH\s*(Granularity|Size))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SncPattern = new(
        @"(\bSNC\b|Sub-?NUMA\s*Cluster)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyPmemPattern = new(
        @"(Volatile\s*Memory\s*Mode|Persistent\s*Memory|App\s*Direct|AppDirect|\bADR\b|Asynchronous\s*DRAM\s*Refresh|Freeze\s*Lock|DDR-?T|DCPMM|NVDIMM|AEP|MMIO\s*High\s*(Base|Granularity|Size)|MMIOH|\bSNC\b|Sub-?NUMA|Snoopy\s*Mode\s*for\s*2LM|Factory\s*Reset\s*Clear)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.c621-pmem-enable";
    public string Name => "Intel C621/Whitley Optane DC Persistent Memory (PMEM / DCPMM) Enabler";
    public string Description =>
        "Unlocks and configures Intel Optane DC Persistent Memory (Apache Pass / Barlow Pass) controls in SocketMemoryConfig & SocketCommonRcConfig: Volatile Memory Mode (1LM/2LM), App Direct, ADR, Disable Freeze Lock (required for ipmctl), MMIOH (56T / 256G-512G), and SNC, with Tier 1/2/3 readiness diagnostics.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("MemoryMode", "PMEM Memory Mode", "2LM", ["2LM", "AppDirect", "Mixed", "UnlockOnly"],
            "2LM = Two-Level Memory (DRAM cache + DCPMM volatile); AppDirect = 1LM + Persistent App Direct; Mixed = 2LM + App Direct; UnlockOnly = unhide knobs without changing defaults."),
        new("DisableFreezeLock", "Disable Freeze Lock (ipmctl)", "true", ["true", "false"],
            "Disables NVDIMM Security Freeze Lock so 'ipmctl' and 'ndctl' can create goals and namespaces from OS."),
        new("EnableAdr", "Enable ADR", "true", ["true", "false"],
            "Enables Asynchronous DRAM Refresh (ADR) to flush memory controller write-pending queues to DCPMM on power loss."),
        new("ConfigureMmioh", "Configure MMIOH (56T / 256G+)", "true", ["true", "false"],
            "Raises MMIO High Base to 56T (or 40T) and MMIO High Granularity to 256G/512G to accommodate large Optane DCPMM address ranges."),
        new("Snc", "Sub-NUMA Clustering (SNC)", "Keep", ["Keep", "Auto", "Disabled"],
            "Keep leaves SNC unchanged; Disabled avoids NUMA split issues on 2LM; Auto enables platform default."),
    ];

    public static bool IsPurleyWhitleyPlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;

        // Explicitly reject X299 / consumer desktop SaSetup-only boards
        // QC D5: SocketIioConfig exists on X299/W790 too, so it is NOT a Purley/Whitley marker.
        bool hasServerVarStore = setup.Browser.VarStores.Any(v =>
            v.Guid == UefiGuids.SocketMemoryConfigGuid
            || v.Guid == UefiGuids.SocketCommonRcConfigGuid
            || v.Name.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase)
            || v.Name.Equals("SocketCommonRcConfig", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("Fnv", StringComparison.OrdinalIgnoreCase));

        bool hasServerFfs = image is UefiFirmwareImage uefi
            && (RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.SocketSetupGuid)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.IntelSetupGuid));

        // NOTE: generic knob names are NOT platform evidence. Consumer/mobile Intel boards (e.g. the
        // MSI Claw A1M, Meteor Lake) expose 'PMC ADR Configuration', 'ADR enable', 'ADR timer …',
        // 'Disable Sanitize Freeze Lock' (AhciSetup) and MMIOH/SNC items without any Purley/Whitley
        // memory stack - matching on those names made the C621 PMEM recipe show up as READY there.
        // Require an actual server marker: the SocketMemoryConfig / SocketCommonRcConfig /
        // SocketIioConfig / Fnv* varstores or the SocketSetup (6B6FD380) / IntelSetup (ABBCE13D) FFS.
        if (!hasServerVarStore && !hasServerFfs)
            return false;

        // X299 / W790 are HEDT/WS RC platforms with SocketSetup but no Optane DC PMEM support:
        // reject by name as well (they carry SocketIioConfig and can carry SocketMemoryConfig).
        if (image.SourceName.Contains("X299", StringComparison.OrdinalIgnoreCase)
            || image.SourceName.Contains("W790", StringComparison.OrdinalIgnoreCase)
            || image.SourceName.Contains("RAMPAGE", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!IsPurleyWhitleyPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "Purley/Whitley (C621/C621A Xeon Scalable) only — X299, consumer desktop, and AMD platforms do not support Optane DC PMEM." };

        var matches = setup.AllQuestions.Where(q => AnyPmemPattern.IsMatch(q.Name) || AnyPmemPattern.IsMatch(q.Help)).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No Optane PMEM / SocketMemoryConfig / MMIOH controls found in Setup IFR." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "MemoryMode", "2LM");
        bool unlockOnly = mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);
        bool disableFreeze = RecipeSetupHelpers.GetBoolParam(parameters, "DisableFreezeLock", true);
        bool enableAdr = RecipeSetupHelpers.GetBoolParam(parameters, "EnableAdr", true);
        bool cfgMmioh = RecipeSetupHelpers.GetBoolParam(parameters, "ConfigureMmioh", true);
        string snc = RecipeSetupHelpers.GetParam(parameters, "Snc", "Keep");

        PmemReadinessReport? report = image is UefiFirmwareImage uefi ? PmemFirmwareAnalyzer.Analyze(uefi) : null;
        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = report?.Tier == PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked
                ? SecuritySeverity.CriticalBrickRisk
                : SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} PMEM/MMIOH/SNC knob(s) ({hidden} hidden). Mode={mode}"
                      + (report != null ? $" | {report.Verdict}" : "."),
        };

        foreach (var q in matches)
        {
            long? target = unlockOnly ? null : ResolveTarget(q, mode, disableFreeze, enableAdr, cfgMmioh, snc);
            if (target.HasValue)
            {
                string label = RecipeSetupHelpers.DescribeOption(q, target.Value);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {target.Value} ({label}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock '{q.Name}' (default unchanged).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }

        if (report != null)
        {
            foreach (var w in report.Warnings) preview.Warnings.Add(w);
            foreach (var rec in report.Recommendations) preview.PlannedSteps.Add($"[PMEM Checklist] {rec}");
        }
        AppendIpmctlCommands(preview.RuntimeCommands, mode);
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!IsPurleyWhitleyPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "Purley/Whitley (C621/C621A) only — X299, consumer desktop, and AMD platforms are rejected." };

        var matches = setup.AllQuestions.Where(q => AnyPmemPattern.IsMatch(q.Name) || AnyPmemPattern.IsMatch(q.Help)).ToList();
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No Optane PMEM / SocketMemoryConfig / MMIOH controls found in Setup IFR." };

        string mode = RecipeSetupHelpers.GetParam(parameters, "MemoryMode", "2LM");
        bool unlockOnly = mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);
        bool disableFreeze = RecipeSetupHelpers.GetBoolParam(parameters, "DisableFreezeLock", true);
        bool enableAdr = RecipeSetupHelpers.GetBoolParam(parameters, "EnableAdr", true);
        bool cfgMmioh = RecipeSetupHelpers.GetBoolParam(parameters, "ConfigureMmioh", true);
        string snc = RecipeSetupHelpers.GetParam(parameters, "Snc", "Keep");

        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            long? target = unlockOnly ? null : ResolveTarget(q, mode, disableFreeze, enableAdr, cfgMmioh, snc);
            if (target.HasValue)
            {
                if (setup.SetOptimalDefault(q, target.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, target.Value, out _)) defaults++;
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, runtimeCmds);
            }
            else
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
            }
        }

        AppendIpmctlCommands(runtimeCmds, mode);
        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable PMEM Setup target changed." : null,
            Summary = $"Prepared C621/Whitley Optane PMEM ({unlocked} unlocked, {defaults} default(s) updated; Mode={mode}, DisableFreezeLock={disableFreeze}, ADR={enableAdr}, MMIOH={cfgMmioh}, SNC={snc}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static long? ResolveTarget(SetupQuestion q, string mode, bool disableFreeze, bool enableAdr, bool cfgMmioh, string snc)
    {
        if (q.Options.Count == 0 && q.Kind != SetupQuestionKind.CheckBox) return null;

        if (PmemModePattern.IsMatch(q.Name))
        {
            return mode.ToUpperInvariant() switch
            {
                "2LM" or "MIXED" => RecipeSetupHelpers.ResolveByPreferredLabels(q, "2LM", "Memory Mode", "Mixed", "Auto"),
                "APPDIRECT" => RecipeSetupHelpers.ResolveByPreferredLabels(q, "1LM", "App Direct", "AppDirect"),
                _ => null,
            };
        }

        if (AppDirectPattern.IsMatch(q.Name))
        {
            if (mode.Equals("AppDirect", StringComparison.OrdinalIgnoreCase) || mode.Equals("Mixed", StringComparison.OrdinalIgnoreCase))
                return RecipeSetupHelpers.ResolveByPreferredLabels(q, "App Direct", "AppDirect", "Enabled", "Enable");
            if (mode.Equals("2LM", StringComparison.OrdinalIgnoreCase))
                return RecipeSetupHelpers.ResolveByPreferredLabels(q, "Disabled", "Disable");
        }

        if (FreezeLockPattern.IsMatch(q.Name) && disableFreeze)
        {
            // "Disable Freeze Lock" -> Enabled; "Security Freeze Lock" -> Disabled
            return q.Name.Contains("Disable", StringComparison.OrdinalIgnoreCase)
                ? RecipeSetupHelpers.ResolveEnabledValue(q)
                : RecipeSetupHelpers.ResolveDisabledValue(q);
        }

        if (AdrPattern.IsMatch(q.Name) && enableAdr)
            return RecipeSetupHelpers.ResolveEnabledValue(q);

        if (cfgMmioh && MmiohBasePattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveByPreferredLabels(q, "56T", "40T", "32T", "16T");

        if (cfgMmioh && MmiohSizePattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveByPreferredLabels(q, "512G", "256G", "128G", "64G");

        if (SncPattern.IsMatch(q.Name) && !snc.Equals("Keep", StringComparison.OrdinalIgnoreCase))
        {
            return snc.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                ? RecipeSetupHelpers.ResolveDisabledValue(q)
                : RecipeSetupHelpers.ResolveByPreferredLabels(q, "Auto", "Enabled");
        }

        return null;
    }

    private static void AppendIpmctlCommands(List<string> dst, string mode)
    {
        dst.Add("Post-flash OS check: ipmctl show -dimm && ipmctl show -topology");
        if (mode.Equals("AppDirect", StringComparison.OrdinalIgnoreCase))
            dst.Add("Provision App Direct: ipmctl create -goal PersistentMemoryType=AppDirect && reboot && ndctl create-namespace -m fsdax");
        else if (mode.Equals("Mixed", StringComparison.OrdinalIgnoreCase))
            dst.Add("Provision Mixed (50% 2LM / 50% App Direct): ipmctl create -goal MemoryMode=50 PersistentMemoryType=AppDirect");
        else
            dst.Add("Provision 2LM Memory Mode: ipmctl create -goal MemoryMode=100 && reboot");
    }
}
