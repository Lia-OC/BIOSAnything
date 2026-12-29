using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD AM5 extended Nitro / PHY training tuning (research/memory-training-mods-deep-2026-12-27.md §4 C4) — the
/// knobs beyond <c>uefi.amd-am5-training-policy</c>: Nitro gain biases and DFE Vref-offset limits, the RX2D/TX2D
/// TrainOpt / DFE / step-size / multiplier family, RX/TX DFE taps, PHY and PMU pinning values, preambles,
/// ARdPtrInitVal, Disable Auto Precharge and the suppressed <c>DDR PMU Training</c> submenu.
/// <para>
/// Gate: <see cref="Am5DeepGates.IsAm5Platform"/> (AM5/DDR5 marker plus a positive AMD AOD/CBS/PBS marker —
/// rejects AM4, Intel DDR5 and AMD HEDT/EPYC).
/// </para>
/// <para>
/// Every distinct copy is written (name + varstore + offset): the same knob exists in <c>AmdSetupRPL/PHX/STXKRK</c>,
/// <c>AodSetupStx/Rpl/Phx</c> and ASUS <c>OCMR</c>, up to 5 copies per knob and ~120 distinct entries on TUF B850M
/// 1816 after the AMD HII merge. Values are resolved by option text per copy (ASUS "Enabled"/"Disabled" vs AGESA
/// "Enable"/"Disable", burst labels 1x..8x, taps "4 Taps" vs "4").
/// </para>
/// <para>
/// Preset=Training: DDR5 Nitro Mode + DDR5 Robust Training Mode Enable, Nitro RX Data 1 / TX Data 2 / Control Line 1,
/// Nitro Rx+Tx Burst Length 8x, RX2D_TrainOpt + TX2D_TrainOpt Manual, RX2D_DFE + TX2D_DFE Enable, RX/TX DFE Taps 4,
/// DFE Read Training Enable; gain bias / DFE Vref limits / step sizes / pinning numerics / preambles / Auto Precharge
/// are unlocked and kept. Preset=Keep = unlock only (everything Auto/kept). The <c>DDR PMU Training</c> submenu refs
/// are unlock-only extras (never counted as targets). Mode=UnlockOnly default. Risk: Warning (bad Nitro/burst values
/// can stop memory training).
/// </para>
/// </summary>
public sealed class AmdTrainingNitroExtendedRecipe : TrainingRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(DDR5\s*Nitro\s*Mode|DDR5\s*Robust\s*Training\s*Mode|Nitro\s*(RX|TX)\s*Data|Nitro\s*Control\s*Line" +
        @"|Nitro\s*(Rx|Tx)\s*Burst\s*Length|Nitro\s*DFE\s*Vref\s*Offset\s*Limits|Nitro\s*(Rx|Tx)DFE\s*Gain\s*Bias(\s*P0)?" +
        @"|RX2D_TrainOpt|RX2D_DFE|RX2D\s*(Voltage|Delay)\s*Step\s*Size\s*\(2\^n\)" +
        @"|TX2D_TrainOpt|TX2D_DFE|TX2D\s*(Voltage|Delay)\s*Step\s*(Size\s*)?(Multiplier|\(2\^n\))" +
        @"|RX\s*DFE\s*Taps|TX\s*DFE\s*Taps|DFE\s*Read\s*Training|PHY\s*VrefDAC[01]\s*P0(\s*Control)?" +
        @"|PMU\s*DQ\s*Vref\s*P0(\s*Control)?|Read\s*Preamble\s*P0|Write\s*Preamble\s*P0|ARdPtrInitVal\s*P0(\s*Control)?" +
        @"|Disable\s*Auto\s*Precharge|PHY\s*(RX|TX)\s*Data\s*P0(\s*Ctrl)?|PHY\s*Control\s*Line\s*P0(\s*Ctrl)?" +
        @"|DDR\s*PMU\s*Training)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>SubmenuRef only: the <c>DDR PMU Training</c> form is Suppressed in AodSetupRpl and OCMR — unhide it, never default-write it.</summary>
    private static readonly Regex UnlockOnly = new(@"^\s*DDR\s*PMU\s*Training\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Preset=Training label targets, resolved by option text per copy.</summary>
    private static readonly Dictionary<string, string[]> TrainingLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DDR5 Nitro Mode"] = ["Enabled", "Enable"],
        ["DDR5 Robust Training Mode"] = ["Enabled", "Enable"],
        ["Nitro RX Data"] = ["1"],
        ["Nitro TX Data"] = ["2"],
        ["Nitro Control Line"] = ["1"],
        ["Nitro Rx Burst Length"] = ["8x"],
        ["Nitro Tx Burst Length"] = ["8x"],
        ["RX2D_TrainOpt"] = ["Manual"],
        ["TX2D_TrainOpt"] = ["Manual"],
        ["RX2D_DFE"] = ["Enabled", "Enable"],
        ["TX2D_DFE"] = ["Enabled", "Enable"],
        ["RX DFE Taps"] = ["4 Taps", "4"],
        ["TX DFE Taps"] = ["4 Taps", "4"],
        ["DFE Read Training"] = ["Enabled", "Enable"],
    };

    public override string Id => "uefi.amd-training-nitro-extended";
    public override string Name => "AMD AM5 extended Nitro / PHY training tuning";
    public override string Description =>
        "Unlocks and (Preset=Training) sets the AMD AM5 DDR5 training knobs beyond the Nitro family: DDR5 Nitro Mode / " +
        "Robust Training Mode, Nitro RX/TX Data + Control Line + Rx/Tx Burst Length, Nitro DFE Vref Offset Limits and " +
        "Tx/Rx DFE Gain Bias, RX2D/TX2D TrainOpt + DFE + Voltage/Delay step sizes + multipliers, RX/TX DFE Taps, DFE " +
        "Read Training, PHY VrefDAC0/1, PMU DQ Vref, Read/Write Preamble, ARdPtrInitVal, PHY RX/TX/Control P0 pinning, " +
        "Disable Auto Precharge and the DDR PMU Training submenu. Preset=Training: Nitro/Robust Enable, RX 1 / TX 2 / " +
        "Control 1, burst 8x, TrainOpt Manual, 2D DFE Enable, 4 DFE taps, DFE Read Enable — the rest (gain bias, DFE " +
        "Vref limits, step sizes, pinning values, preambles) unlocked and kept at the firmware default. Every varstore " +
        "copy is written; values resolve by option text. Preset=Keep = unlock only. Mode=UnlockOnly (default) exports " +
        "setup_var_cv commands; Apply rewrites defaults. AM5 only.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Preset", "Training", ["Training", "Keep"],
            "Training = Nitro/Robust Enable, RX 1 / TX 2 / CL 1, burst 8x, RX2D/TX2D TrainOpt Manual + DFE Enable, 4 DFE taps, DFE Read Enable; Keep = unlock only, everything stays at the firmware default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override Regex? UnlockOnlyPattern => UnlockOnly;
    protected override string TargetLabel => "AM5 extended Nitro/PHY training";
    protected override bool AllowSubmenuRefUnlock => true;
    protected override string? AdvisoryWarning =>
        "Unlock-only first: a wrong Nitro RX/TX/Control value, burst length or step size can stop memory training and leave the board without POST; keep a clear-CMOS / backup path.";

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsAm5TrainingPlatform(image, setup);
    protected override string PlatformRejectReason => TrainingGates.Am5RejectReason;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Kind == SetupQuestionKind.Numeric)
            return TryKeep(q, out value);
        if (q.Options.Count == 0) return false;

        if (RecipeSetupHelpers.GetParam(parameters, "Preset", "Training").Equals("Keep", StringComparison.OrdinalIgnoreCase))
            return TryKeep(q, out value);

        string name = q.Name.Trim();
        if (TrainingLabels.TryGetValue(name, out var labels))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, labels);

        // Gain bias / DFE Vref limits / step sizes / multipliers / preambles / pinning / Auto Precharge: unlock and keep.
        return TryKeep(q, out value);
    }
}
