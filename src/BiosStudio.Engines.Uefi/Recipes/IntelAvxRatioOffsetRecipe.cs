using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel AVX2 / AVX-512 instruction-core ratio negative offsets + voltage guardband scale factors
/// (LGA1151 / LGA1200 consumer desktop: Z170 … Z590, B560/H570).
/// Three on-ROM encodings exist (research/recipe-specs-intel-300-500.md §4 C1):
///   • Z170/Z270 — plain Numeric "AVX Instruction Core Ratio Negative Offset" (Setup+0x686 / 0x6C8) and
///     "AVX2 Ratio Offset" (CpuSetup).
///   • Z390 / Z490-0088 — OneOf list "AVX Instruction Core Ratio Negative Offset" whose option TEXT is the
///     offset number ("Auto", "0", "1" … "31"; raw values are N+1) + Numeric "AVX2 Ratio Offset".
///   • Z490-3401 / Z590 / B560 / H570 — "User Specify" OneOf pair (AVX2 Ratio Offset to per-core Ratio
///     Limit / AVX2 Ratio Offset Value at OCMR+0x3AE/+0x3AF, AVX512 at +0x3B0/+0x3B1, guardbands at
///     +0x3B2..+0x3B5) plus the CpuSetup numerics the firmware actually reads (CpuSetup+0x1A9 AVX2,
///     +0x20B AVX2 guardband, +0x1AA/+0x20C AVX512 on Z590).
/// Every value is resolved by option TEXT; defaults are only rewritten when Mode=Apply AND the matching
/// value parameter was supplied (Mode=UnlockOnly is the default and previews as a pure unhide).
/// </summary>
public sealed class IntelAvxRatioOffsetRecipe : IntelConsumerRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(AVX(2|512)?\s+(Instruction\s+Core\s+Ratio\s+Negative\s+Offset|Ratio\s+Offset)(\s+Value)?(\s+to\s+per-core\s+Ratio\s+Limit)?|AVX(2|512)?\s+Voltage\s+Guardband\s+Scale\s+Factor(\s+Value)?|AVX\s+Ratio\s+Offset)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Avx512Name = new(@"AVX\s*-?\s*512", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NumericText = new(@"^\d+$", RegexOptions.Compiled);

    public override string Id => "uefi.intel-avx-ratio-offset";
    public override string Name => "Intel AVX2 / AVX-512 Ratio Offset & Guardband (per-core ratio limits)";
    public override string Description =>
        "Unlocks and (optionally) sets the Intel AVX2 / AVX-512 instruction-core ratio negative offsets and " +
        "voltage guardband scale factors on 100–500-series consumer ASUS boards. Covers all three ASUS encodings: " +
        "Z170/Z270 plain numerics (Setup+0x686/0x6C8), Z390/Z490-0088 option-list OneOf (Auto, 0..31 — resolved by " +
        "option text), and Z490-3401/Z590/B560/H570 'User Specify' OneOf + Numeric pairs in " +
        "VARSTORE_OCMR_SETTINGS_NAME (+0x3AE selector / +0x3AF value for AVX2, +0x3B0/+0x3B1 AVX-512, " +
        "+0x3B2..+0x3B5 guardband) together with the hidden CpuSetup numerics (CpuSetup+0x1A9 AVX2, +0x20B AVX2 " +
        "guardband, +0x1AA/+0x20C AVX-512 on Z590; offsets drift per BIOS). Mode=UnlockOnly (default) only unhides " +
        "and exports setup_var_cv / amisetupwriter commands; Mode=Apply rewrites the Optimal & Failsafe defaults " +
        "only for the Avx2Offset / Avx512Offset / Avx2Guardband / Avx512Guardband parameters you supply " +
        "(0..31 ratio, 0..199 guardband, clamped to each question's declared maxValue). A non-zero negative offset " +
        "lowers clocks under AVX/AVX-512 loads — validate stability before flashing.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the AVX items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the supplied offset parameters."),
        new("Avx2Offset", "AVX2 negative ratio offset", "-1",
            Description: "0..31 per-core ratio offset for AVX2 loads (-1 = leave unchanged). Writes the 'User Specify' selector / option-list text on 400/500-series and the numeric copies."),
        new("Avx512Offset", "AVX-512 negative ratio offset", "-1",
            Description: "0..31 per-core ratio offset for AVX-512 loads (-1 = leave unchanged). Not present on Comet Lake (Z490) ROMs."),
        new("Avx2Guardband", "AVX2 voltage guardband scale", "-1",
            Description: "0..199 voltage guardband scale factor for AVX2 (-1 = leave unchanged)."),
        new("Avx512Guardband", "AVX-512 voltage guardband scale", "-1",
            Description: "0..199 voltage guardband scale factor for AVX-512 (-1 = leave unchanged)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel AVX ratio/guardband";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        IntelConsumerGates.IsIntelConsumerDesktop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => IntelConsumerGates.RejectReason;

    private enum Role { Avx2Ratio, Avx512Ratio, Avx2Guard, Avx512Guard }

    private static bool TryRole(SetupQuestion q, out Role role)
    {
        string n = q.Name.Trim();
        bool guard = n.Contains("Voltage Guardband", StringComparison.OrdinalIgnoreCase);
        bool is512 = Avx512Name.IsMatch(n);
        if (n.Contains("Ratio Offset", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Ratio Negative Offset", StringComparison.OrdinalIgnoreCase))
        {
            role = is512 ? Role.Avx512Ratio : Role.Avx2Ratio;
            return true;
        }
        if (guard)
        {
            role = is512 ? Role.Avx512Guard : Role.Avx2Guard;
            return true;
        }
        role = Role.Avx2Ratio;
        return false;
    }

    private static int ParamFor(Role role, IReadOnlyDictionary<string, string>? p) => role switch
    {
        Role.Avx512Ratio => IntelConsumerGates.IntParam(p, "Avx512Offset"),
        Role.Avx512Guard => IntelConsumerGates.IntParam(p, "Avx512Guardband"),
        Role.Avx2Guard => IntelConsumerGates.IntParam(p, "Avx2Guardband"),
        _ => IntelConsumerGates.IntParam(p, "Avx2Offset"),
    };

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (!TryRole(q, out var role)) return false;

        // Strings never carry an editable value in these forms; skip them.
        if (q.Kind == SetupQuestionKind.String) return false;

        int requested = ParamFor(role, parameters);

        if (q.Kind == SetupQuestionKind.Numeric)
        {
            if (requested < 0)
            {
                value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            // Clamp to the question's own IFR range (0..31 / 0..199 / 0..200 across ROMs).
            value = IntelConsumerGates.ClampToQuestion(q, requested);
            return true;
        }

        if (q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0)
        {
            if (requested < 0)
            {
                value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }

            // (a) "Auto / User Specify" selector pair (Z490-3401 / Z500 series).
            if (IntelConsumerGates.TryExactText(q, "User Specify", out long userVal))
            {
                value = userVal;
                return true;
            }
            // (b) Option-list encoding where the option TEXT is the offset number (Z390 / Z490-0088).
            if (q.Options.Any(o => NumericText.IsMatch(o.Text.Trim())))
            {
                long clamped = IntelConsumerGates.ClampToQuestion(q, requested);
                string label = clamped.ToString();
                if (IntelConsumerGates.TryExactText(q, label, out long numVal))
                {
                    value = numVal;
                    return true;
                }
                value = IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            // (c) Any other OneOf (e.g. feature toggle): leave at the ROM default.
            value = IntelConsumerGates.DefaultTarget(q);
            return true;
        }

        // CheckBox or other kinds: leave at the ROM default.
        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
