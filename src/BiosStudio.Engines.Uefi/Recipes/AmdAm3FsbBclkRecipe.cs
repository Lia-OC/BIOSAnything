using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S2 <c>uefi.amd-am3-fsb-bclk</c> - AM3+ reference-clock (CPU Bus Frequency / BCLK) + PCIE Frequency unlock/set
/// (research/older-platforms-amd-x79.md §4 S2, §2.1).
/// <para>
/// Targets: <c>Ai Overclock Tuner</c> (OneOf at OCMR+0x00, 2 copies per board; resolved to <c>Manual</c> by option
/// text first - the AM3+ IFR only exposes the manual BCLK/PCIe fields in Manual/D.O.C.P. mode),
/// <c>CPU Bus Frequency</c> (IFR <c>String</c>, help "Valid input value: 100.0Mhz - 600.0Mhz"; OCMR+0x58 on
/// M5A99FX, +0x59 on Crosshair V, +0x82 on M5A97 -> offset read from the model, never hardcoded or keyed on QID)
/// and <c>PCIE Frequency</c> (IFR <c>String</c>, OCMR+0x84 on M5A99FX; the Setup+631 "Go Button File" copy is
/// ignored because only the OCMR varstore is matched).
/// </para>
/// <para>
/// Gate: AGESA <c>OrochiPI</c> marker or the <c>SR5690ASetup</c> 990FX varstore, plus a <c>CPU Bus Frequency</c>
/// question in the ASUS OCMR varstore (required - MSI 990FXA-GD80 keeps everything in Setup and uses
/// "Adjust CPU FSB Frequency" instead, so it does not fire here).
/// Risk = Danger (BCLK OC; PCIe/SATA corruption above ~110 MHz).
/// </para>
/// </summary>
public sealed class AmdAm3FsbBclkRecipe : OldAmdRecipeBase
{
    public const string RecipeId = "uefi.amd-am3-fsb-bclk";

    public override string Id => RecipeId;
    public override string Name => "AM3+ CPU Bus Frequency (BCLK) + PCIE Frequency unlock/set";
    public override string Description =>
        "Unlocks and optionally sets the two hidden AM3+ reference-clock String fields in the ASUS OCMR varstore: CPU Bus Frequency (BCLK, help range 100.0-600.0 MHz; OCMR+0x58 on M5A99FX, +0x59 on Crosshair V, +0x82 on M5A97 - resolved by name, offset read from the model) and PCIE Frequency (100-150 MHz; the Setup 'Go Button File' copy is ignored). " +
        "Also unhides the Ai Overclock Tuner selector (OCMR+0x00) and resolves it to Manual by option text, because the AM3+ IFR only exposes the manual BCLK/PCIE fields in Manual/D.O.C.P. mode. " +
        "String questions carry their min/max only in the help text and have no numeric default record, so values are validated against the parsed help range and emitted as an ASCII setup_var_cv runtime write (Mode=UnlockOnly default); Mode=Apply additionally rewrites the OneOf defaults and unhides. " +
        "Gate: AGESA OrochiPI or SR5690ASetup varstore && CPU Bus Frequency present in the OCMR varstore; AM4/AM5/modern boards are refused. Danger: BCLK overclock - PCIe/SATA clocks drift above ~105-110 MHz.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the OneOf defaults (Ai Overclock Tuner=Manual) where a value resolves. String fields are never default-rewritten in either mode."),
        new("Bclk", "CPU Bus Frequency (MHz)", "Keep", null,
            "Value to type into the CPU Bus Frequency String field (help range 100.0-600.0 MHz, e.g. 105). Keep leaves the field untouched (unlock only). Emitted as an ASCII runtime write at the resolved OCMR offset."),
        new("Pcie", "PCIE Frequency (MHz)", "Keep", null,
            "Value to type into the PCIE Frequency String field (help range 100-150 MHz, e.g. 100; keep 100 for SATA/NVMe safety). Keep leaves the field untouched."),
    ];

    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Danger;
    protected override string TargetLabel => "AM3+ reference-clock/PCIe control(s)";
    protected override string RejectReason => OldAmdGates.Am3RejectReason + " A CPU Bus Frequency String question in the c05fba7d OCMR varstore is required.";

    private static readonly string[] TargetNames = ["Ai Overclock Tuner", "CPU Bus Frequency", "PCIE Frequency"];

    protected override bool Gate(IFirmwareImage image, UefiSetupModel setup) =>
        OldAmdGates.IsAm3Orochi(image, setup)
        && OldAmdGates.HasOcmrVarStore(setup)
        && setup.AllQuestions.Any(q => OldAmdHelpers.IsOldOcmrStore(q) && OldAmdHelpers.NameIs(q, "CPU Bus Frequency"));

    protected override List<SetupQuestion> SelectTargets(UefiSetupModel setup) =>
        OldAmdHelpers.DistinctByStoreOffset(setup.AllQuestions.Where(q =>
            OldAmdHelpers.IsOldOcmrStore(q)
            && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.String or SetupQuestionKind.Numeric
            && TargetNames.Any(n => OldAmdHelpers.NameIs(q, n))));

    protected override TargetPlan PlanTarget(IFirmwareImage image, UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        string name = q.Name.Trim();
        string spot = OldAmdHelpers.Spot(q);

        if (name.Equals("Ai Overclock Tuner", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind != SetupQuestionKind.OneOf || !OldAmdHelpers.TryResolveOption(q, "Manual", out long manual))
                return new TargetPlan([$"Unhide 'Ai Overclock Tuner' ({spot}) - no Manual option on this copy (options: {OldAmdHelpers.OfferList(q)})."]);
            string step = apply
                ? $"Set 'Ai Overclock Tuner' Optimal & Failsafe default -> {manual} ({RecipeSetupHelpers.DescribeOption(q, manual)}) and unlock visibility ({spot}) - the selector gates the manual BCLK/PCIe String fields."
                : $"Unhide 'Ai Overclock Tuner' and export runtime command for {manual} ({RecipeSetupHelpers.DescribeOption(q, manual)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? manual : null, manual);
        }

        if (name.Equals("CPU Bus Frequency", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PCIE Frequency", StringComparison.OrdinalIgnoreCase))
        {
            bool isBclk = name.StartsWith("CPU", StringComparison.OrdinalIgnoreCase);
            string key = isBclk ? "Bclk" : "Pcie";
            string label = isBclk ? "BCLK" : "PCIe clock";
            string example = isBclk ? "105" : "100";
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");

            if (IsKeep(raw))
                return new TargetPlan([$"Unhide '{name}' [String] at {spot} (no {label} value requested; pass --param {key}=<MHz>, e.g. {example}, to emit a String write)."]);

            string value = raw.Trim();
            if (!OldAmdHelpers.TryParseDecimal(value, out double num))
                return new TargetPlan([$"Unhide '{name}' [String] at {spot}; {key} '{value}' is not a number - value not written."]);
            if (!OldAmdHelpers.IsPrintableAscii(value))
                return new TargetPlan([$"Unhide '{name}' [String] at {spot}; {key} '{value}' is not printable ASCII - value not written."]);
            if (OldAmdHelpers.TryParseHelpRange(q.Help, out double lo, out double hi) && (num < lo || num > hi))
                return new TargetPlan([$"Unhide '{name}' [String] at {spot}; {key} {value} is outside the help range {lo:0.#}-{hi:0.#} MHz - value not written."]);

            string bytes = OldAmdHelpers.AsciiHex(value);
            string cmd = OldAmdHelpers.AsciiRuntimeCommand(q, value);
            string step = apply
                ? $"Unhide '{name}' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {bytes}); IFR String fields have no numeric default record, so type it in BIOS Setup or use the exported runtime command (ROM default not rewritten)."
                : $"Unhide '{name}' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {bytes}) via runtime command; ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], null, null, cmd);
        }

        return new TargetPlan([$"Unhide '{name}' at {spot}."]);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) =>
    [
        "Danger: CPU Bus Frequency (BCLK) is the reference clock feeding CPU, memory, HT and PCIe. Above ~105-110 MHz the PCIe/SATA clocks drift and storage can corrupt data; the 990FX NB/HT/DRAM re-clock with BCLK too.",
        "PCIE Frequency above 100 MHz overclocks the PCIe bus (100-150 MHz per the IFR help text); keep 100 for SATA/NVMe safety.",
        "Ai Overclock Tuner is resolved to Manual by option text because the AM3+ IFR only exposes the manual BCLK/PCIe String fields in Manual/D.O.C.P. mode; the two Ai Overclock Tuner copies share one (store, offset) and are deduped by (store, offset), never by QID.",
        "CPU Bus Frequency / PCIE Frequency are IFR String questions (range only in the help text, MinValue/MaxValue 0/0): no ROM default is rewritten - the value is typed in BIOS Setup or written as ASCII bytes with the exported setup_var_cv command (model-level only, not hardware-verified).",
    ];
}
