using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Memory-training preset — the normalised training vocabulary (research\training-architecture.md §4.1–4.4)
/// for Intel FSP-M consumer boards (Z490/Z590/Z690/Z790/Z890 and their B/H siblings). Ported from the
/// original research prototype and gated to Intel consumer
/// AMI Aptio Setup models: AMD AGESA boards are refused (their training knobs live in CBS/AOD/PBS and are
/// owned by the AM5/AGESA recipes) and HEDT/server (X99/X299/C621/C422/W790, Socket* varstores) is refused
/// (uefi.hedt-purley-memory-oc owns those).
/// It resolves each matched training question to a desired option LABEL (never a hardcoded number), unlocks
/// the whole training class, and — only when Mode=Apply — writes the label as the new Optimal/Failsafe default.
/// Presets: SingleRankHighFreq (fewest training passes, lowest latency), DualRankStable (most thorough),
/// DiagnosticMargin (Rank Margin Tool family on), Stock (Auto where the firmware offers Auto).
/// Supersedes uefi.intel-training-oc-preset on consumer Z-series boards (4 presets, 10 classes); that recipe
/// stays registered for HEDT/server boards whose labels are string-desynced.
/// </summary>
public sealed class MemoryTrainingPresetRecipe : IParameterizedModRecipe
{
    public string Id => "uefi.memory-training-preset";
    public string Name => "Memory Training Preset (Intel consumer unlock + normalised training profile)";
    public string Description =>
        "Cross-platform training vocabulary applied to Intel consumer AMI Aptio boards (Z490/Z590/Z690/Z790/Z890 and B/H siblings; older Z170–Z390 carry the same knobs). " +
        "Matches the normalised training-knob classes (per-stage training enables, margin tools, MRC fast-boot & context caching, power-down, DTRR/Robust/Nitro, refresh, ECC/scrub, interleave) " +
        "and resolves each to the preset's desired OPTION TEXT (never a fixed value). Mode=UnlockOnly (default) only unhides + exports runtime commands; Mode=Apply also rewrites Optimal/Failsafe defaults. " +
        "AMD AGESA boards and HEDT/server platforms are refused (they use their own recipes). Supersedes uefi.intel-training-oc-preset on Z-series consumer boards.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("PlatformPreset", "Platform preset", "SingleRankHighFreq",
            ["SingleRankHighFreq", "DualRankStable", "DiagnosticMargin", "Stock"],
            "SingleRankHighFreq = disable optional training passes that cost latency on 1R (SenseAmp, Turn-Around, 2D early centering, CMD drive/slew, DQ DFE, RMT) and force full retrain (MCR/PDE/DTRR/MRC fast boot off, Robust/Nitro on). " +
            "DualRankStable = enable every optional pass (SenseAmp, Turn-Around, 2D centering, DFE/ODT training, RMT) and reuse trained context (MCR=PDE=Enabled, DTRR/Robust/Nitro on, MRC fast boot on). " +
            "DiagnosticMargin = only switch the Rank Margin Tool family on (RMT, Per Bit, Per Task, Retrain Margin Check, Margin Check Limit). " +
            "Stock = choose 'Auto' wherever the firmware offers it; leave the rest untouched."),
        new("Mode", "Apply mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly (default) unhides the matched training options and exports setup_var_cv / amisetupwriter commands at the preset values. Apply also sets the Optimal and Failsafe defaults."),
        new("IncludeHedt", "Include server/HEDT classes (RMT, scrub, ECC, interleave)", "true", ["true", "false"],
            "When true the recipe also unlocks the RC server/HEDT classes (SocketMemoryConfig / SocketIioConfig names: Rank Margin Tool, Patrol/Demand Scrub, ECC, SNC, interleaving, 1N/2N command timing) if a board exposes them. Never auto-disables ECC or scrubbing."),
    ];

    private const string RejectReason =
        "Intel Z490/Z590/Z690/Z790/Z890 consumer desktop only (AMI Aptio Setup with Intel FSP-M training knobs). " +
        "AMD AGESA boards are covered by the AM5/AGESA memory recipes; HEDT/server boards (X99/X299/C621/C422/W790) by uefi.hedt-purley-memory-oc.";

    /// <summary>
    /// Consumer-Intel gate: AMI Aptio UEFI image, not AMD (EFS / AodDxe / AmdSetup / AmdCbs / AmdPbs),
    /// not Intel HEDT/Purley (Socket* varstores, SocketSetup/IntelSetup FFS, Mesh / Patrol Scrub / AdvMemTest /
    /// Enforce POR / Sub-NUMA knobs). Keeps the recipe off every board where the training labels belong to
    /// another recipe family.
    /// </summary>
    public static bool IsIntelConsumerTrainingPlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        if (HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup)) return false;
        return true;
    }

    // ---- normalised class patterns -------------------------------------------------------------
    private static readonly (string Class, Regex Pattern)[] Classes =
    [
        ("IntelStage", new(@"^(Early\s*Command\s*Training|Late\s*Command\s*Training|SenseAmp\s*Offset\s*(Training|Retraining)|Senseamp\s*Offset\s*(Training|Retraining)|Early\s*ReadMPR\s*Timing\s*Centering\s*2D|Read\s*MPR\s*(Timing\s*)?Training|Receive\s*Enable\s*(Training|Centering\s*1D)|Jedec\s*Write\s*Leveling|Early\s*(Write|Read)\s*(Timing|Time)\s*Centering\s*2D|Write\s*Timing\s*Centering\s*[12]D|Read\s*Timing\s*Centering\s*[12]D|Write\s*Voltage\s*Centering\s*[12]D|Read\s*Voltage\s*Centering\s*[12]D|Command\s*Voltage\s*Centering|Dim+m\s*ODT\s*Training\*?|DIMM\s*RON\s*Training\*?|Write\s*Drive\s*Strength.*|Write\s*Slew\s*Rate\s*Training\*?|Read\s*ODT\s*Training\*?|Read\s*DQS\s*ODT\s*Training\*?|Read\s*DQ\s*ODT\s*Training|Read\s*Equalization\s*Training\*?|Read\s*Amplifier\s*Training\*?|Round\s*Trip\s*Latency|Turn\s*Around\s*Timing\s*Training|DIMM\s*DFE\s*Training|DQ\s*DFE\s*Training|EARLY\s*DIMM\s*DFE\s*Training|DIMM\s*CA\s*ODT\s*Training|Duty\s*Cycle\s*(Correction\s*)?Training|Enable/Disable\s*Duty\s*Cycle\s*Training|Cmd\s*Normalization|LPDDR4\s*Write\s*DQ\s*DQS\s*Retraining|CMD\s*Slew\s*Rate\s*Training|CMD\s*Drive\s*Strength.*|Tx\s*Dq.*Comp\s*Training\*?|TxDqsTCO\s*Comp\s*Training\*?|ClkTCO\s*Comp\s*Training\*?|VccDLL\s*Bypass\s*Training|PanicVttDnLp\s*Training\*?|Read\s*Vref\s*Decap\s*Training\*?|Vddq\s*Training|Tx\s*Dqs\s*Dcc\s*Training|DRAM\s*DCA\s*Training|DQS\s*OFFSET\s*ADJUST\s*Training|DRAM\s*EMPHASIS\s*Training|Comp\s*Optimization\s*Training|BitCenter\s*Training|Relaxed\s*JEDEC\s*Reset\s*during\s*Late\s*Command\s*Training|Long\s*FlyBy\s*Mode|RxVref\s*Per-?Bit\s*Training|RxVref\s*(Training)|CmdVref\s*(Training)|DRAM\s*Training|Enhanced\s*Training\s*\(CH[A-F]\)|DRAM\s*RXEQ\s*Training|RX\s*MOD\s*CTLE\s*Training|Halt\s*on\s*mem\s*Training\s*Error|Allow\s*Correctables(\s*during\s*(Training|MemTest))?|Turnaround\s*Time\s*Optimization|One\s*Rank\s*Timing\s*Mode|PDA|Training\s*Result\s*Offset|MF_EXT_POST_TRAINING|Asus\s*Training\s*Override)$")),
        ("TrainingOverride", new(@"^(Offset\s*(TxDq|RxDq|TxVref|RxVref|CmdAll|CmdVref|CtlAll|RecEnDelay)|Adv\s*MemTest\s*(tREFI|Pause)|MemTest\s*Loops?|MemTest(\s*On\s*Fast\s*Boot)?|MF_MEMTEST_EN)$")),
        ("IntelMargin", new(@"^(Rank\s*Margin\s*Tool(\s*Per\s*(Bit|Task))?|Retrain\s*Margin\s*Check|Margin\s*Check\s*Limit|Margin\s*Limit\s*Check(\s*L2)?|DIMM\s*SPD\s*Alias\s*Test|Rank\s*Margin\s*Tool\s*Loop\s*Count|Backside\s*(RMT|Margining)|Per\s*Bit\s*Margin(ing)?|RMT\s*Pattern\s*Length.*|RMT\s*On\s*Cold\s*Fast\s*Boot|BSSA\s*(Rank\s*Margin\s*Tool|RMT\s*on\s*Fast\s*Cold\s*Boot)|MF_RANK_MARGIN_EN|Early\s*Read\s*ID\s*Margining|NVMDIMM\s*BCOM\s*Margining\s*Support)$")),
        ("MrcPolicy", new(@"^(MRC\s*ULT\s*Safe\s*Config|Safe\s*Mode\s*Support|MRC\s*Safe\s*Mode\s*Override|MC\s*Safe\s*Mode\s*Support|DDR\s*PHY\s*Safe\s*Mode\s*Support|Retrain\s*on\s*Fast\s*Fail|Exit\s*On\s*Failure\s*\(MRC\)|New\s*Features\s*[12]\s*-\s*MRC|Memory\s*Test\s*on\s*Warm\s*Boot|Memory\s*Test|Time\s*Measure|Force\s*ColdReset|Memory\s*OC\s*Retry\s*Count|Memory\s*Fast\s*Boot\s*When\s*OC\s*Fail|OC\s*Retry\s*Count|Memory\s*Failure\s*Retry(\s*Count)?|Training\s*Profile|Training\s*Consistency|Training\s*Tracing|Mrc\s*Training\s*Loop\s*Count|BDAT\s*Memory\s*Test\s*Type|Write0)$")),
        ("FastBootCache", new(@"^(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot|Memory\s*Context\s*Restore(\s*Valid\s*Days)?|Power\s*Down\s*Enable|DDR\s*Training\s*Runtime\s*Reduction|Full\s*Memory\s*Training\s*Prompt\s*Message(\s*Times\(Seconds\))?|Mem\s*Over\s*Clock\s*Fail\s*Count|DDR5?\s*Nitro\s*Mode|DDR5?\s*Robust\s*(Memory\s*)?Training(\s*Mode)?|Nitro\s*(RX\s*Data|TX\s*Data|Control\s*Line|Rx\s*Burst\s*Length|Tx\s*Burst\s*Length))$")),
        ("PowerDown", new(@"^(Power\s*Down\s*Mode|Power\s*Down\s*Unused\s*Lanes|Allow\s*Opp\s*Ref\s*Below\s*Write\s*Thre?shold)$")),
        ("Timing", new(@"^(Command\s*Timing|CMD\s*Rate|Command\s*Rate|NMode|Gear\s*Down\s*Mode|GDM|DRAM\s*Timing\s*Mode)$")),
        ("Refresh", new(@"^(Per\s*Bank\s*Refresh|MC\s*Refresh\s*Rate|DRAM\s*Refresh\s*Interval|Refresh\s*(Interval|Mode|Rate)|Bank\s*Refresh\s*Mode|Custom\s*Refresh\s*(Enable|Rate)|2x\s*Refresh\s*Enable|REFRESH_2X_MODE)$")),
        ("EccScrub", new(@"^(ECC\s*Support|ECC\s*Checking|Patrol\s*Scrub|Demand\s*Scrub|Patrol\s*Scrub\s*(Interval|Address\s*Mode)|Data\s*(Scrambling|Scramble)|Memory\s*Scrambling|TSME|Transparent\s*SME)$")),
        ("Interleave", new(@"^(\bIMC\s*Interleaving|Channel\s*Interleaving|Rank\s*Interleaving|Ch\s*Hash\s*(Support|Interleaved\s*Bit)|SNC|Sub-?NUMA(\s*Clustering)?|NUMA\s*Enable)$")),
        ("AmdElectrical", new(@"^(ProcODT|ODT\s*RTT\s*(NOM|WR|PARK)|Dram\s*ODT\s*impedance\s*(RTT_NOM_WR|RTT_NOM_RD|RTT_WR|RTT_PARK|DQS_RTT_PARK)|Processor\s*ODT\s*impedance.*|MemCadBus\w+|MemCsOdt\w+|CsOdtSetup|CkeSetup|AddrCmdSetup|Dram\s*DQ\s*drive\s*strength.*|Processor\s*DQ\s*drive\s*strength.*|Tvrefdq|Vddq\s*Training)$")),
        ("AmdPolicy", new(@"^(\bUCLK\s*DIV1\s*MODE|BankGroupSwap(\s*Alt)?|Data\s*Scramble|Power\s*Down\s*Enable)$")),
    ];

    // False positives seen on real ROMs: VRM "Voltage training" (DIGI+VRM), PCIe link training, USB PHY.
    private static readonly Regex Exclude = new(
        @"^(Voltage\s*training|Link\s*Training\s*(Retry|Timeout.*)|Target\s*Link\s*Speed|SB\s*Clock\s*Spread\s*Spectrum)$|PCIe|PCI\s*Express|USB\s*Phy",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---- preset -> (class, name pattern, desired option label) ---------------------------------
    private sealed record Want(string Class, Regex Name, string Label);

    private static readonly Want[] SingleRankWants =
    [
        new("IntelStage", new(@"^(SenseAmp|Senseamp)\s*Offset\s*(Training|Retraining)$"), "Disabled"),
        new("IntelStage", new(@"^Turn\s*Around\s*Timing\s*Training$"), "Disabled"),
        new("IntelStage", new(@"^Read\s*Timing\s*Centering\s*1D$"), "Enabled"),
        new("IntelStage", new(@"^Round\s*Trip\s*Latency$"), "Enabled"),
        new("IntelStage", new(@"^Late\s*Command\s*Training$"), "Enabled"),
        new("IntelStage", new(@"^Early\s*(Write|Read)\s*(Time|Timing)\s*Centering\s*2D$"), "Disabled"),
        new("IntelStage", new(@"^Command\s*Voltage\s*Centering$"), "Disabled"),
        new("IntelStage", new(@"^CMD\s*(Drive\s*Strength.*|Slew\s*Rate\s*Training)$"), "Disabled"),
        new("IntelStage", new(@"^(DIMM\s*DFE\s*Training|DQ\s*DFE\s*Training|EARLY\s*DIMM\s*DFE\s*Training)$"), "Disabled"),
        new("IntelStage", new(@"^LPDDR4\s*Write\s*DQ\s*DQS\s*Retraining$"), "Disabled"),
        new("IntelMargin", new(@"^Rank\s*Margin\s*Tool.*$"), "Disabled"),
        new("FastBootCache", new(@"^(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot)$"), "Disabled"),
        new("FastBootCache", new(@"^Memory\s*Context\s*Restore$"), "Disabled"),
        new("FastBootCache", new(@"^Power\s*Down\s*Enable$"), "Disabled"),
        new("FastBootCache", new(@"^DDR\s*Training\s*Runtime\s*Reduction$"), "Disabled"),
        new("FastBootCache", new(@"^DDR5?\s*Robust\s*(Memory\s*)?Training(\s*Mode)?$"), "Enabled"),
        new("FastBootCache", new(@"^DDR5?\s*Nitro\s*Mode$"), "Enabled"),
        new("PowerDown", new(@"^Power\s*Down\s*Mode$"), "No Power Down"),
        new("Timing", new(@"^Gear\s*Down\s*Mode$"), "Disabled"),
        new("Timing", new(@"^Command\s*Timing$"), "1N"),
    ];

    private static readonly Want[] DualRankWants =
    [
        new("IntelStage", new(@"^SenseAmp\s*Offset\s*(Training|Retraining)$"), "Enabled"),
        new("IntelStage", new(@"^Turn\s*Around\s*Timing\s*Training$"), "Enabled"),
        new("IntelStage", new(@"^(Read|Write)\s*Timing\s*Centering\s*2D$"), "Enabled"),
        new("IntelStage", new(@"^(DIMM|DQ)\s*DFE\s*Training$"), "Enabled"),
        new("IntelStage", new(@"^DIMM\s*ODT\s*Training\*?$"), "Enabled"),
        new("IntelStage", new(@"^Round\s*Trip\s*Latency$"), "Enabled"),
        new("IntelMargin", new(@"^Rank\s*Margin\s*Tool$"), "Enabled"),
        new("IntelMargin", new(@"^Retrain\s*Margin\s*Check$"), "Enabled"),
        new("MrcPolicy", new(@"^(Retrain\s*on\s*Fast\s*Fail|Memory\s*Test\s*on\s*Warm\s*Boot)$"), "Enabled"),
        new("FastBootCache", new(@"^(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot)$"), "Enabled"),
        new("FastBootCache", new(@"^Memory\s*Context\s*Restore$"), "Enabled"),
        new("FastBootCache", new(@"^Power\s*Down\s*Enable$"), "Enabled"),
        new("FastBootCache", new(@"^DDR\s*Training\s*Runtime\s*Reduction$"), "Enabled"),
        new("FastBootCache", new(@"^DDR5?\s*Robust\s*(Memory\s*)?Training(\s*Mode)?$"), "Enabled"),
        new("FastBootCache", new(@"^DDR5?\s*Nitro\s*Mode$"), "Enabled"),
        new("Timing", new(@"^Gear\s*Down\s*Mode$"), "Enabled"),
        new("Timing", new(@"^Command\s*Timing$"), "2N"),
    ];

    private static readonly Want[] DiagnosticWants =
    [
        new("IntelMargin", new(@"^Rank\s*Margin\s*Tool(\s*Per\s*(Bit|Task))?$"), "Enabled"),
        new("IntelMargin", new(@"^Retrain\s*Margin\s*Check$"), "Enabled"),
        new("IntelMargin", new(@"^Margin\s*Check\s*Limit$"), "Enabled"),
    ];

    // ---------------------------------------------------------------------------------------------
    private static readonly Regex KnownToggleVocab = new(
        @"^(Auto|Disabled?|Enabled?|Off|On|Ignore|Smart|No Power Down|APD|PPD.*|1N|2N|2N Mode|Standard|User Profile|Keep Current Settings)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Intel RC SocketMemoryConfig option prompts are occasionally resolved against the wrong string package
    // (C621 Dominus 0901: Patrol Scrub / Rank Margin Tool / MemTest show SocketIioConfig strings). Treat a
    // question whose every option text is outside the toggle vocabulary as label-suspect and resolve by VALUE.
    public static bool IsLabelSuspect(SetupQuestion q) =>
        q.Options.Count is >= 2 and <= 4 && q.Options.All(o => !KnownToggleVocab.IsMatch((o.Text ?? "").Trim()));

    private static IEnumerable<(SetupQuestion Q, string Class)> Matches(UefiSetupModel setup, bool includeHedt)
    {
        foreach (var q in setup.AllQuestions)
        {
            bool numericAllowed = q.Kind == SetupQuestionKind.Numeric;
            if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox) && !numericAllowed) continue;
            string n = q.Name.Trim();
            if (string.IsNullOrEmpty(n) || Exclude.IsMatch(n)) continue;
            foreach (var (cls, rx) in Classes)
            {
                if (cls is "EccScrub" or "Interleave") { if (!includeHedt) continue; }
                if (cls is "AmdElectrical" or "AmdPolicy") { if (!includeHedt) continue; }
                if (cls == "TrainingOverride" && !numericAllowed) { if (q.Kind != SetupQuestionKind.OneOf) continue; }
                else if (numericAllowed) continue;
                if (rx.IsMatch(n)) { yield return (q, cls); break; }
            }
        }
    }

    /// <summary>
    /// Collapses duplicate copies of the same control (same VarStore + byte offset + kind + option list) so a
    /// board that ships the same form twice does not list/set the same option twice. Distinct varstore copies
    /// (e.g. SaSetup + VARSTORE_OCMR_SETTINGS_NAME) are kept because both must be written.
    /// </summary>
    private static List<(SetupQuestion Q, string Class)> DistinctMatches(List<(SetupQuestion Q, string Class)> matches)
    {
        var keep = new HashSet<SetupQuestion>(RecipePlatformGates.DistinctControls(matches.Select(m => m.Q)));
        return matches.Where(m => keep.Contains(m.Q)).ToList();
    }

    private static bool TryResolveLabel(SetupQuestion q, string label, out long value)
    {
        value = 0;
        if (q.Kind == SetupQuestionKind.CheckBox && q.Options.Count == 0)
        {
            if (label.Equals("Enabled", StringComparison.OrdinalIgnoreCase)) { value = 1; return true; }
            if (label.Equals("Disabled", StringComparison.OrdinalIgnoreCase)) { value = 0; return true; }
            return false;
        }
        var exact = q.Options.FirstOrDefault(o => (o.Text ?? "").Trim().Equals(label, StringComparison.OrdinalIgnoreCase));
        if (exact != null) { value = exact.Value; return true; }
        // Label-suspect question: the option prompts came from the wrong HII string package, and the
        // value->meaning mapping differs per question in Intel RC (Auto=0/Enabled=1/Disabled=2 vs
        // Auto=0/Ignore=1/Enabled=2/Smart=3), so value fallback would be a guess. Unlock only.
        if (IsLabelSuspect(q)) return false;
        var contains = q.Options.FirstOrDefault(o => (o.Text ?? "").Contains(label, StringComparison.OrdinalIgnoreCase));
        if (contains != null) { value = contains.Value; return true; }
        return false;
    }

    private static string? WantLabel(string preset, string cls, string name)
    {
        Want[] wants = preset switch
        {
            "DualRankStable" => DualRankWants,
            "DiagnosticMargin" => DiagnosticWants,
            "Stock" => [],
            _ => SingleRankWants,
        };
        if (preset == "Stock")
        {
            if (cls is "EccScrub" or "Interleave") return null; // never blanket-Auto ECC/interleave
            return "Auto";
        }
        if (cls is "EccScrub" or "Interleave" or "Refresh" or "AmdElectrical" or "AmdPolicy" or "MrcPolicy") return null;
        foreach (var w in wants)
            if (w.Class == cls && w.Name.IsMatch(name)) return w.Label;
        // classes without a want in this preset fall back to their class default: keep value, unlock only
        return null;
    }

    private static string PresetOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "PlatformPreset", "SingleRankHighFreq");

    private static bool ApplyOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("Apply", StringComparison.OrdinalIgnoreCase);

    private static bool HedtOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetBoolParam(p, "IncludeHedt", true);

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsIntelConsumerTrainingPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = RejectReason };

        string preset = PresetOf(parameters);
        bool hedt = HedtOf(parameters);
        bool apply = ApplyOf(parameters);
        var matches = DistinctMatches(Matches(setup, hedt).ToList());
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No training-class question found in the Setup IFR." };

        var byClass = matches.GroupBy(m => m.Class).ToDictionary(g => g.Key, g => g.Count());
        var resolved = new List<(SetupQuestion Q, string Class, long Target, string Label)>();
        foreach (var (q, cls) in matches)
        {
            string? label = WantLabel(preset, cls, q.Name.Trim());
            if (label == null) continue;
            if (TryResolveLabel(q, label, out long v)) resolved.Add((q, cls, v, label));
        }

        int hidden = matches.Count(m => RecipeSetupHelpers.IsHiddenOrLocked(m.Q));
        int suspect = matches.Count(m => IsLabelSuspect(m.Q));
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = apply ? SecuritySeverity.Warning : SecuritySeverity.Info,
            Summary = $"Preset={preset}: {matches.Count} training-class question(s) ({hidden} hidden); "
                    + $"{resolved.Count} resolvable to the preset labels; {suspect} label-suspect (unlock only, no value fallback). Classes: "
                    + string.Join(", ", byClass.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}")).TrimEnd('.')
                    + $" (Mode={(apply ? "Apply" : "UnlockOnly")}).",
        };
        foreach (var (q, cls, target, label) in resolved.Take(40))
        {
            preview.PlannedSteps.Add($"{(apply ? "Set" : "Unhide")} '{q.Name}' [{cls}] -> {target} ({RecipeSetupHelpers.DescribeOption(q, target)}) [want '{label}'].");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
        }
        if (resolved.Count > 40) preview.PlannedSteps.Add($"... and {resolved.Count - 40} more resolved training option(s).");
        if (preset == "SingleRankHighFreq")
            preview.Warnings.Add("SingleRankHighFreq lowers latency at the cost of training margin: validate with MCR/fast-boot DISABLED runs and memtest before keeping it.");
        preview.Warnings.Add("MCR and Power Down Enable must be set to the same state (both Enabled or both Disabled) on AM5; the preset vectors keep them paired.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsIntelConsumerTrainingPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = RejectReason };

        string preset = PresetOf(parameters);
        bool hedt = HedtOf(parameters);
        bool apply = ApplyOf(parameters);
        var matches = DistinctMatches(Matches(setup, hedt).ToList());
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No training-class question found in the Setup IFR." };

        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolvedCount = 0;
        foreach (var (q, cls) in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            string? label = WantLabel(preset, cls, q.Name.Trim());
            if (label != null && TryResolveLabel(q, label, out long target))
            {
                resolvedCount++;
                if (apply)
                {
                    if (setup.SetOptimalDefault(q, target, out _)) defaults++;
                    if (setup.SetFailsafeDefault(q, target, out _)) defaults++;
                }
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
            }
            else
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, q.OptimalDefault ?? 0L, runtimeCmds);
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No training-class question changed." : null,
            Summary = $"Memory training preset {preset}: {matches.Count} matched, {unlocked} unlocked, {resolvedCount} resolved to preset labels, {defaults} default(s) rewritten (Mode={(apply ? "Apply" : "UnlockOnly")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
