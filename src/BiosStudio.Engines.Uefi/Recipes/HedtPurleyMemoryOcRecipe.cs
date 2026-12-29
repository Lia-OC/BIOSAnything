using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel HEDT &amp; Purley/Whitley Workstation Memory Training &amp; Overclocking recipe (X99, X299, C621, C621A, W790).
/// Unlocks and optionally tunes <c>SocketMemoryConfig</c> / HEDT controls: Rank Margin Tool (RMT),
/// AdvMemTest, Patrol Scrub, Demand Scrub, ECC Support (unlock-only), SNC, Command Timing (1N/2N),
/// Scrambling, primary/secondary timings, RTL/IOL, and Mesh/Uncore ratio &amp; voltage.
/// </summary>
public sealed class HedtPurleyMemoryOcRecipe : IParameterizedModRecipe
{
    private static readonly Regex RmtPattern = new(
        @"(Rank\s*Margin\s*Tool|\bRMT\b|AdvMemTest|Advanced\s*MemTest|Per\s*Bit\s*Margin)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScrubPattern = new(
        @"(Patrol\s*Scrub|Demand\s*Scrub|Data\s*Scrambling|Memory\s*Scrambling)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CommandTimingPattern = new(
        @"(Command\s*Timing|CMD\s*Rate|Command\s*Rate|NMode)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HedtMemOcPattern = new(
        @"(Rank\s*Margin\s*Tool|\bRMT\b|AdvMemTest|Advanced\s*MemTest|Patrol\s*Scrub|Demand\s*Scrub|ECC\s*Support|\bSNC\b|Sub-?NUMA|Command\s*Timing|Command\s*Rate|Scrambling|\btCL\b|\btRCD\b|\btRP\b|\btRAS\b|\btRFC\b|\btREFI\b|\btRRD\b|\btFAW\b|\btWTR\b|\btWR\b|\btCWL\b|\bRTL\b|\bIOL\b|Round\s*Trip\s*Latency|Mesh\s*(Ratio|Max|Min|Voltage)|Uncore\s*(Ratio|Voltage)|Ring\s*Ratio|Memory\s*Frequency|Enforce\s*POR)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.hedt-purley-memory-oc";
    public string Name => "Intel HEDT / Purley Memory Training, RMT & Mesh OC";
    public string Description =>
        "Unlocks and tunes Intel HEDT / Purley / Workstation memory training and OC controls (X99, X299, C621, C621A, W790): Rank Margin Tool (RMT), AdvMemTest, Patrol/Demand Scrub, ECC Support (unlock), SNC, Command Timing (1N/2N), Scrambling, primary/secondary timings, RTL/IOL, and Mesh/Uncore ratio & voltage.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Preset", "Tuning Preset", "UnlockOnly", ["UnlockOnly", "OcLatencyPreset", "DiagnosticRmtPreset"],
            "UnlockOnly = unhide all HEDT/Purley memory & Mesh controls without changing defaults; OcLatencyPreset = disable Patrol/Demand Scrub + Enforce POR (if present); DiagnosticRmtPreset = enable Rank Margin Tool (RMT) for stability margining."),
        new("DisableScrubbing", "Disable Patrol/Demand Scrub", "false", ["false", "true"],
            "Disables Patrol Scrub and Demand Scrub to reduce background memory controller latency (bench/OC use)."),
        new("EnableRmt", "Enable Rank Margin Tool (RMT)", "false", ["false", "true"],
            "Enables Purley/HEDT Rank Margin Tool (RMT) to log per-rank Tx/Rx timing & voltage eye margins during POST."),
        new("CommandTiming", "Command Timing (1N/2N)", "Keep", ["Keep", "1N", "2N"],
            "Keep leaves Command Timing unchanged; 1N lowers latency; 2N improves high-frequency multi-DIMM stability."),
    ];

    public static bool IsIntelHedtOrPurley(IFirmwareImage image, UefiSetupModel setup)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;

        bool hasHedtVarStore = setup.Browser.VarStores.Any(v =>
            v.Guid == UefiGuids.SocketMemoryConfigGuid
            || v.Guid == UefiGuids.SocketIioConfigGuid
            || v.Guid == UefiGuids.SocketCommonRcConfigGuid
            || v.Name.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase)
            || v.Name.Equals("SocketIioConfig", StringComparison.OrdinalIgnoreCase)
            || v.Name.Equals("SocketCommonRcConfig", StringComparison.OrdinalIgnoreCase));

        bool hasServerFfs = image is UefiFirmwareImage uefi
            && (RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.SocketSetupGuid)
                || RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.IntelSetupGuid));

        bool hasHedtSpecificKnob = setup.AllQuestions.Any(q =>
            q.Name.Contains("Mesh", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("Patrol Scrub", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("Demand Scrub", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("AdvMemTest", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("Enforce POR", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("Sub-NUMA", StringComparison.OrdinalIgnoreCase));

        return hasHedtVarStore || hasServerFfs || hasHedtSpecificKnob;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!IsIntelHedtOrPurley(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "Intel HEDT / Purley / Workstation only (no SocketMemoryConfig / Mesh / Purley memory controls detected)." };

        var matches = setup.AllQuestions.Where(q => HedtMemOcPattern.IsMatch(q.Name)).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No HEDT/Purley memory training, RMT, timing, or Mesh OC options found." };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        bool disableScrub = RecipeSetupHelpers.GetBoolParam(parameters, "DisableScrubbing", false)
            || preset.Equals("OcLatencyPreset", StringComparison.OrdinalIgnoreCase);
        bool enableRmt = RecipeSetupHelpers.GetBoolParam(parameters, "EnableRmt", false)
            || preset.Equals("DiagnosticRmtPreset", StringComparison.OrdinalIgnoreCase);
        string cmdTiming = RecipeSetupHelpers.GetParam(parameters, "CommandTiming", "Keep");

        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} HEDT/Purley memory & Mesh OC control(s) ({hidden} hidden). Preset={preset}, DisableScrub={disableScrub}, EnableRmt={enableRmt}, CmdTiming={cmdTiming}.",
        };

        foreach (var q in matches.Take(35))
        {
            long? target = ResolveTarget(q, preset, disableScrub, enableRmt, cmdTiming);
            if (target.HasValue)
            {
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {target.Value} ({RecipeSetupHelpers.DescribeOption(q, target.Value)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock '{q.Name}' (default unchanged).");
                // Only export a command when the question actually has a default — a null default used to
                // become "write 0" on 30+ string/numeric questions (e.g. 'DRAM RTL (CHA R0)').
                if (q.OptimalDefault.HasValue)
                    RecipeSetupHelpers.AppendRuntimeCommand(setup, q, q.OptimalDefault.Value, preview.RuntimeCommands);
            }
        }
        if (matches.Count > 35)
            preview.PlannedSteps.Add($"... and {matches.Count - 35} more HEDT/Purley memory control(s).");

        preview.Warnings.Add("ECC Support is unlocked only (never force-disabled automatically). Disabling Patrol/Demand Scrub is recommended only for latency benchmarking.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!IsIntelHedtOrPurley(image, setup))
            return new ModRecipeResult { Success = false, Error = "Intel HEDT / Purley / Workstation only." };

        var matches = setup.AllQuestions.Where(q => HedtMemOcPattern.IsMatch(q.Name)).ToList();
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No HEDT/Purley memory OC controls found." };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        bool disableScrub = RecipeSetupHelpers.GetBoolParam(parameters, "DisableScrubbing", false)
            || preset.Equals("OcLatencyPreset", StringComparison.OrdinalIgnoreCase);
        bool enableRmt = RecipeSetupHelpers.GetBoolParam(parameters, "EnableRmt", false)
            || preset.Equals("DiagnosticRmtPreset", StringComparison.OrdinalIgnoreCase);
        string cmdTiming = RecipeSetupHelpers.GetParam(parameters, "CommandTiming", "Keep");

        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            long? target = ResolveTarget(q, preset, disableScrub, enableRmt, cmdTiming);
            if (target.HasValue)
            {
                if (setup.SetOptimalDefault(q, target.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, target.Value, out _)) defaults++;
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, runtimeCmds);
            }
            else if (q.OptimalDefault.HasValue)
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, q.OptimalDefault.Value, runtimeCmds);
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable HEDT/Purley memory control changed." : null,
            Summary = $"Prepared HEDT/Purley Memory OC ({unlocked} unlocked, {defaults} default(s) updated; Preset={preset}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static long? ResolveTarget(SetupQuestion q, string preset, bool disableScrub, bool enableRmt, string cmdTiming)
    {
        if (q.Options.Count == 0 && q.Kind != SetupQuestionKind.CheckBox) return null;

        if (disableScrub && ScrubPattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveDisabledValue(q);

        if (enableRmt && RmtPattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveEnabledValue(q);

        if (preset.Equals("OcLatencyPreset", StringComparison.OrdinalIgnoreCase)
            && q.Name.Contains("Enforce POR", StringComparison.OrdinalIgnoreCase))
            return RecipeSetupHelpers.ResolveDisabledValue(q);

        if (!cmdTiming.Equals("Keep", StringComparison.OrdinalIgnoreCase) && CommandTimingPattern.IsMatch(q.Name)
            && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long cmdVal, cmdTiming, cmdTiming + " Mode"))
            return cmdVal;

        return null;
    }
}
