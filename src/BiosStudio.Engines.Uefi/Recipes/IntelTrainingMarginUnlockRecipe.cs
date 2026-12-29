using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel training-margin diagnostics: unlock + set the RMT / BDAT / Time Measure observability knobs
/// (research/memory-training-mods-deep-2026-12-27.md §4 C3).
/// <para>
/// Gate: Intel desktop — not AMD, not X299/W790/C621 SocketMemoryConfig HEDT/Purley, not an OEM laptop — and at
/// least one match; no DDR5 requirement (RMT works on Z490/Z590 DDR4 too).
/// </para>
/// <para>
/// Targets: <c>Rank Margin Tool</c>, <c>Rank Margin Tool Per Bit</c>, <c>Rank Margin Tool Per Task</c>,
/// <c>Rank Margin Tool Loop Count</c> (Numeric), <c>Retrain Margin Check</c>, <c>Margin Check Limit</c>,
/// <c>Margin Limit Check L2</c> (Numeric, IFR name carries a trailing space — GrayedOut, unlocked via the existing
/// GrayOutIf scope toggle), <c>Memory Test</c>, <c>Memory Test on Warm Boot</c>, <c>BDAT ACPI Table Support</c>,
/// <c>BDAT Memory Test Type</c> (GrayedOut OneOf → unlocked and set to Margin 2D), <c>Time Measure</c>,
/// <c>Mrc Training Loop Count</c> (Numeric + its EFI_IFR_STRING twin), <c>MRC Memory Scrubbing</c>.
/// </para>
/// <para>
/// Preset=Diagnostic (with Mode=Apply): RMT / RMT Per Bit / RMT Per Task / Retrain Margin Check / Memory Test /
/// Memory Test on Warm Boot / BDAT ACPI Table Support / Time Measure Enabled on every copy, Margin Check Limit = Both,
/// BDAT Memory Test Type = Margin 2D where selectable; the numerics (RMT Loop Count, Margin Limit Check L2,
/// Mrc Training Loop Count) and MRC Memory Scrubbing are unlocked and kept. Preset=Keep = unlock only.
/// Mode=UnlockOnly default. Measured: 19 targets on z790hero.cap, 16 on out_z890_preset.cap. Risk: Warning (RMT
/// re-trains the worst-byte-per-rank state and slows POST; BDAT adds an ACPI table).
/// </para>
/// </summary>
public sealed class IntelTrainingMarginUnlockRecipe : TrainingRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Rank\s*Margin\s*Tool(\s*Per\s*(Bit|Task))?|Rank\s*Margin\s*Tool\s*Loop\s*Count|Retrain\s*Margin\s*Check" +
        @"|Margin\s*Check\s*Limit|Margin\s*Limit\s*(Check\s*)?L2|Memory\s*Test(\s*on\s*Warm\s*Boot)?" +
        @"|BDAT\s*(ACPI\s*Table\s*Support|Memory\s*Test\s*Type)|Time\s*Measure|Mrc\s*Training\s*Loop\s*Count" +
        @"|MRC\s*Memory\s*Scrubbing)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> EnableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rank Margin Tool",
        "Rank Margin Tool Per Bit",
        "Rank Margin Tool Per Task",
        "Retrain Margin Check",
        "Memory Test",
        "Memory Test on Warm Boot",
        "BDAT ACPI Table Support",
        "Time Measure",
    };

    public override string Id => "uefi.intel-training-margin-unlock";
    public override string Name => "Intel training margin diagnostics (RMT, BDAT, Time Measure)";
    public override string Description =>
        "Unlocks and sets the Intel training-margin / observability knobs: Rank Margin Tool (+Per Bit / Per Task), " +
        "Rank Margin Tool Loop Count, Retrain Margin Check, Margin Check Limit, Margin Limit Check L2, Memory Test " +
        "(+on Warm Boot), BDAT ACPI Table Support, BDAT Memory Test Type, Time Measure, Mrc Training Loop Count " +
        "(Numeric + String twin) and MRC Memory Scrubbing. Preset=Diagnostic (Mode=Apply) enables RMT / Per Bit / " +
        "Per Task / Retrain Margin Check / Memory Test / Memory Test on Warm Boot / BDAT ACPI Table Support / Time " +
        "Measure, sets Margin Check Limit = Both and BDAT Memory Test Type = Margin 2D (where selectable) and keeps " +
        "the numerics; the GrayedOut BDAT Memory Test Type / Margin Limit Check L2 and the Suppressed BDAT ACPI Table " +
        "Support / MRC Memory Scrubbing / Mrc Training Loop Count are unlocked. Preset=Keep = unlock only. " +
        "Mode=UnlockOnly (default) exports setup_var_cv commands; Apply rewrites defaults. Intel desktop only.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Preset", "Diagnostic", ["Diagnostic", "Keep"],
            "Diagnostic = enable RMT / Per Bit / Per Task / Retrain Margin Check / Memory Test / BDAT / Time Measure and set Margin Check Limit=Both, BDAT Memory Test Type=Margin 2D; Keep = unlock only, every default stays at the firmware value."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel margin-diagnostic";
    protected override bool AllowStringQuestions => true;
    protected override string? AdvisoryWarning =>
        "Rank Margin Tool changes the trained state (it re-centres on the worst byte per rank) and logs per-rank/per-bit margins; BDAT exports the training data as an ACPI table. Expect longer POST while enabled.";

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsIntelTrainingDesktop(image, setup);
    protected override string PlatformRejectReason => TrainingGates.IntelDesktopRejectReason;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        // EFI_IFR_STRING twin (Mrc Training Loop Count): unlock + count only, defaults are never rewritten for strings.
        if (q.Kind == SetupQuestionKind.String) return TryKeep(q, out value);

        if (RecipeSetupHelpers.GetParam(parameters, "Preset", "Diagnostic").Equals("Keep", StringComparison.OrdinalIgnoreCase))
            return TryKeep(q, out value);

        string name = q.Name.Trim();
        if (q.Kind == SetupQuestionKind.OneOf && name.Equals("Margin Check Limit", StringComparison.OrdinalIgnoreCase))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Both");
        if (q.Kind == SetupQuestionKind.OneOf && name.Equals("BDAT Memory Test Type", StringComparison.OrdinalIgnoreCase))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Margin 2D");

        if (EnableNames.Contains(name))
            return q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0 && TryEnabled(q, out value);

        // Numeric knobs (RMT Loop Count, Margin Limit Check L2, Mrc Training Loop Count) and MRC Memory Scrubbing: keep.
        return TryKeep(q, out value);
    }
}
