using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-mta-arl-defaults</c> - LGA1851 / Arrow Lake memory-training algorithm preset
/// (research/arrow-lake-lga1851-deep.md section 4, section 6.3 #8).
/// <para>
/// Every stock LGA1851 ROM ships the same 74-row "Memory Training Algorithms" (MTA) menu. ASUS ships it
/// <b>twice</b>: a 70-item copy in <c>VARSTORE_OCMR_SETTINGS_NAME</c> (options <c>Auto=2 / Disabled=0 /
/// Enabled=1</c>, includes <c>CA ODT Optimization</c>) and the 74-row <c>SaSetup</c> copy (options
/// <c>Disabled=0 / Enabled=1</c>) that the memory-init PEIM copies into the FSP-M UPD block at 0xB6C - the IFR->UPD
/// delta is vendor-specific (+0x946 ASUS, +0x966 MSI/Gigabyte, +0x922 ASRock), which is exactly why this recipe
/// matches on question <b>NAME</b> and never on an arithmetic offset. MSI / Gigabyte / ASRock ship the 74 rows in
/// <c>SaSetup</c> only (MSI additionally mirrors some of them in a <c>Setup</c> "DRAM Training Configuration"
/// form with Auto/Disabled/Enabled).
/// </para>
/// <para>
/// The row list below is the 74 unique prompts of section 4.2 (72 training algorithms + <c>Margin Check Limit</c> +
/// <c>Margin Limit Check L2</c>, plus <c>CA ODT Optimization</c> which exists in the ASUS OCMR copy). The vendor
/// spelling drift is folded into the pattern: <c>Read DQS ODT Training*</c> (the asterisk is part of the prompt),
/// <c>Write Equalizationq</c>, <c>CMD/CTL Drive Stength</c>, <c>Turn Around Timing Optimization</c>,
/// <c>RxVref Per-Bit Training</c>.
/// </para>
/// <para>
/// Modes: <c>UnlockOnly</c> (default, Risk=Info) unhides all matched rows and exports runtime commands with their
/// current defaults; <c>Apply</c> (Risk=Warning) writes <c>Preset=SingleRank</c> (default) - Early Command
/// Training, Late Command Training, the Write/Read Timing + Voltage Centering 1D and 2D rows, DIMM DFE Training and
/// Retrain Margin Check set <b>Enabled</b>, and <c>Rmt=Disabled</c> (default) sets Rank Margin Tool and Rank Margin
/// Tool Per Bit <b>Disabled</b>. Rows outside the preset keep their current value. <c>Preset=Keep</c> writes no
/// algorithm state.
/// </para>
/// </summary>
public sealed class ArrowLakeMtaDefaultsRecipe : ArrowLakeBase
{
    /// <summary>The 74 unique LGA1851 "Memory Training Algorithms" prompts (research/arrow-lake-lga1851-deep.md section 4.2).</summary>
    private static readonly string[] TrainingNames =
    [
        "Early Command Training",
        "CA ODT Optimization",
        "SenseAmp Offset Training",
        "Early ReadMPR Timing Centering 2D",
        "Read MPR Training",
        "Receive Enable Training",
        "Jedec Write Leveling",
        "Early Write Time Centering 2D",
        "Early Read Time Centering 2D",
        "Unmatched Write Time Centering 1D",
        "Write Timing Centering 1D",
        "Write Voltage Centering 1D",
        "Read Timing Centering 1D",
        "Read Voltage Centering 1D",
        "DDR5 ODT Timing Config",
        "View Pin Calibration",
        "Read DQS ODT Training",
        "Read DQ ODT Training",
        "Read Equalization Training",
        "Read CTLE Training",
        "Post Package Repair",
        "Write Timing Centering 2D",
        "Read Timing Centering 2D",
        "Write Voltage Centering 2D",
        "Read Voltage Centering 2D",
        "RxVref Per-Bit Training",
        "Command Voltage Centering",
        "Late Command Training",
        "Turn Around Timing Optimization",
        "Rank Margin Tool",
        "LVR Auto Trim",
        "DIMM SPD Alias Test",
        "Retrain Margin Check",
        "Row Hammering Prevention",
        "Dimm ODT Training",
        "DIMM RON Training",
        "TxDqTCO Comp Training",
        "ClkTCO Comp Training",
        "CMD CTL CLK Slew Rate",
        "CMD/CTL Drive Stength",
        "CMD/CTL Tx Equalization",
        "DIMM CA ODT Training",
        "Write DQ/DQS Retrain",
        "Power Saving Meter Update",
        "Pre Training Comp Calibration",
        "Read Vref Decap Training",
        "Vddq Training",
        "Rank Margin Tool Per Bit",
        "DQ/DQS Swizzle Training",
        "Ref PI Calibration",
        "Rx SAL Calibration",
        "VccClk FF Offset Correction",
        "Duty Cycle Correction Training",
        "Duty Cycle Correction Downstream Training",
        "Duty Cycle Correction QCLK Calibration",
        "Duty Cycle Correction Rise/Fall Training",
        "Functional Duty Cycle Correction for DDR5 DQS",
        "Functional Duty Cycle Correction for DDR5 CLK",
        "Functional Duty Cycle Correction for LP5 WCK",
        "Functional Duty Cycle Correction for Data DQ",
        "Data PI Linearity Calibration",
        "Ddr5 Rx Cross-Talk Cancellation",
        "Duty Cycle Correction for LP5 DCA",
        "Unmatched Rx Calibration",
        "Write Rank-to-Rank Training",
        "Read Rank-to-Rank Training",
        "Comp Optimization",
        "DIMM DFE Training",
        "Write Drive Strength",
        "Write Equalizationq",
        "Margin Check Limit",
        "Margin Limit Check L2",
        "DIMM CA ODT Split Training",
        "CMD/CTL Drive Stength Split",
        "CMD CTL CLK Slew Split Rate",
    ];

    /// <summary>Vendor spelling variants tolerated per canonical prompt name.</summary>
    private static readonly Dictionary<string, string> Variants = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Write Equalizationq"] = "Write Equalizationq?",
        ["CMD/CTL Drive Stength"] = "CMD/CTL Drive (Stength|Strength)",
        ["CMD/CTL Drive Stength Split"] = "CMD/CTL Drive (Stength|Strength) Split",
        ["Turn Around Timing Optimization"] = "Turn Around Timing (Optimization|Training)",
        ["RxVref Per-Bit Training"] = "RxVref Per[- ]Bit Training",
    };

    private static readonly Regex Pattern = BuildPattern();

    private static Regex BuildPattern()
    {
        var parts = TrainingNames.Select(n =>
            Variants.TryGetValue(n, out string? alt) ? alt : Regex.Escape(n));
        return new Regex(@"^(?:" + string.Join("|", parts) + @")\*?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }

    /// <summary>Prompts the single-rank preset turns ON (ECT, LCT, 1D/2D timing + voltage centering, DIMM DFE, retrain margin check).</summary>
    private static readonly HashSet<string> EnableSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "Early Command Training",
        "Late Command Training",
        "Write Timing Centering 1D",
        "Write Voltage Centering 1D",
        "Read Timing Centering 1D",
        "Read Voltage Centering 1D",
        "Write Timing Centering 2D",
        "Read Timing Centering 2D",
        "Write Voltage Centering 2D",
        "Read Voltage Centering 2D",
        "DIMM DFE Training",
        "Retrain Margin Check",
    };

    /// <summary>Prompts the preset turns OFF (Rank Margin Tool switches its own UART/console reporting).</summary>
    private static readonly HashSet<string> RmtSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rank Margin Tool",
        "Rank Margin Tool Per Bit",
    };

    private static readonly IReadOnlyList<string> Presets = ["SingleRank", "Keep"];
    private static readonly IReadOnlyList<string> RmtStates = ["Disabled", "Enabled", "Keep"];

    public override string Id => "uefi.intel-mta-arl-defaults";
    public override string Name => "LGA1851: Arrow Lake memory-training algorithm defaults (MTA preset)";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) Memory Training Algorithms preset: matches the 74 MTA prompts by " +
        "name (ASUS ships them twice - the 70-item Auto/Disabled/Enabled OCMR copy and the 74-row SaSetup copy that " +
        "feeds the FSP-M UPD block at 0xB6C; MSI / Gigabyte / ASRock ship the SaSetup rows, MSI also mirrors them in " +
        "a Setup 'DRAM Training Configuration' form), unlocks every row and exports setup_var_cv / RU.efi commands. " +
        "Mode=UnlockOnly (default) changes no value. Mode=Apply writes Preset=SingleRank: Early Command Training, " +
        "Late Command Training, Write/Read Timing Centering 1D+2D, Write/Read Voltage Centering 1D+2D, DIMM DFE " +
        "Training and Retrain Margin Check -> Enabled, and Rmt=Disabled: Rank Margin Tool " +
        "+ Rank Margin Tool Per Bit -> Disabled. Values resolve by option TEXT (the OCMR copy is Auto=2 / Disabled=0 " +
        "/ Enabled=1, SaSetup is Disabled=0 / Enabled=1). Offsets are never computed - only names are matched.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults per the preset."),
        new("Preset", "Training preset", "SingleRank", Presets,
            "SingleRank (default): ECT/LCT, 1D/2D timing + voltage centering, DIMM DFE Training and Retrain Margin Check -> Enabled. Keep: no algorithm state is written (unlock / runtime commands only)."),
        new("Rmt", "Rank Margin Tool state", "Disabled", RmtStates,
            "Rank Margin Tool and Rank Margin Tool Per Bit in Mode=Apply: Disabled (default), Enabled, or Keep (leave the current value)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 memory-training";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(p, "Preset", "SingleRank")}, Rmt={RecipeSetupHelpers.GetParam(p, "Rmt", "Disabled")}";

    /// <summary>Resolves a Disabled/Enabled state by option TEXT; a CheckBox is its 1/0 value.</summary>
    private static bool TryState(SetupQuestion q, bool enabled, out long value, out string? note)
    {
        note = null;
        value = 0;
        if (q.Kind == SetupQuestionKind.OneOf)
        {
            if (TryLabel(q, out value, enabled ? "Enabled" : "Disabled")) return true;
            note = $"this store has no '{(enabled ? "Enabled" : "Disabled")}' option";
            return false;
        }
        if (q.Kind == SetupQuestionKind.CheckBox)
        {
            value = enabled ? 1 : 0;
            return true;
        }
        note = $"{q.Kind} cannot be set to {(enabled ? "Enabled" : "Disabled")}";
        return false;
    }

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);
        if (RmtSet.Contains(name))
        {
            string rmt = RecipeSetupHelpers.GetParam(parameters, "Rmt", "Disabled");
            if (IsKeep(rmt)) return TryCurrent(q, out target);
            if (TryState(q, rmt.Equals("Enabled", StringComparison.OrdinalIgnoreCase), out long rv, out note))
            {
                target = new ArrowLakeTarget(rv, true);
                return true;
            }
            return false;
        }

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "SingleRank");
        if (preset.Equals("Keep", StringComparison.OrdinalIgnoreCase)) return TryCurrent(q, out target);

        if (EnableSet.Contains(name))
        {
            if (TryState(q, true, out long ev, out note))
            {
                target = new ArrowLakeTarget(ev, true);
                return true;
            }
            return false;
        }
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The MTA prompts are the FSP-M memory-training algorithm switches (UPD block 0xB6C). Turning 1D/2D centering, DIMM DFE or the retrain margin check back on makes memory bring-up longer and can fail a marginal overclock into a boot loop - recover with a CMOS clear and re-test one change at a time.";
        yield return "ASUS ships the menu twice: a 70-item copy in VARSTORE_OCMR_SETTINGS_NAME with Auto=2 / Disabled=0 / Enabled=1 and the 74-row SaSetup copy with Disabled=0 / Enabled=1. Only the SaSetup copy is what the memory-init PEIM copies into the FSP-M UPD, but the OCMR copy is matched and unlocked too (and written in Mode=Apply), so the two cannot disagree.";
        yield return "Offsets differ per store and per vendor (the IFR to UPD delta is +0x946 on ASUS, +0x966 on MSI/Gigabyte, +0x922 on ASRock): every target is matched by NAME and resolved by option TEXT, never by arithmetic, so the vendor deltas and the ASUS out-of-sequence RxVref/Command Voltage Centering rows are handled automatically.";
        yield return "MSI additionally mirrors some MTA prompts in a Setup 'DRAM Training Configuration' form (Auto=0 / Disabled=1 / Enabled=2, GrayedOut). Those copies are matched by name as well and get the same state in Mode=Apply.";
        yield return "Rank Margin Tool (RMT) prints margin data on the debug UART/serial console and slows boot; it is a measurement tool, not a stability fix, which is why the preset leaves RMT Disabled.";
    }
}
