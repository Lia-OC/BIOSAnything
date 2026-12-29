using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 FCLK Frequency unlock + MHz set (research/recipe-specs-am4.md sec. 3.2).
/// <para>
/// Anchored exact names only: <c>FCLK Frequency</c> (ASUS OCMR, MSI Setup x3, CBS AmdSetup copies) and
/// <c>Infinity Fabric Frequency and Dividers</c> (ASRock Setup + the AM4 AOD_SETUP copy). Intel's
/// <c>FCLK Frequency for Early Power On</c> (Z790 CpuSetup+0x127) and AM5's own <c>FCLK Frequency</c> never match:
/// the pattern is fully anchored and <see cref="Am4Gates"/> rejects AM5/Intel.
/// </para>
/// <para>
/// Values are resolved by option TEXT: <c>1800MHz</c> = 0x13 (19) on ASUS B550-E (OCMR+0x8, verified with
/// <c>setup set-default 0x2B19 optimal 19</c> -> Verification=PASS), <c>1800MHz</c>=0x13 / <c>1900MHz</c>=0x16 on
/// MSI (Setup+0x4FA/+0x63F/+0x71F), ASRock 667MHz=0x0 ... (Setup+0x22C). <c>Auto</c> = 0xFF.
/// </para>
/// </summary>
public sealed class AmdAm4FclkRecipe : Am4RecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(FCLK Frequency|Infinity Fabric Frequency and Dividers)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-am4-fclk";
    public override string Name => "AM4 FCLK Frequency unlock + MHz set (Infinity Fabric 1:1)";
    public override string Description =>
        "Unlocks the hidden AM4 FCLK Frequency selector (ASUS OCMR+0x8 / B450-F +0x64 / C8H +0xE, MSI Setup+0x4FA/+0x63F/+0x71F, " +
        "ASRock 'Infinity Fabric Frequency and Dividers' Setup+0x22C, AM4 AOD_SETUP+0x87, CBS AmdSetup copies) and optionally sets it " +
        "to a chosen fabric clock (Fclk=1800|1900|2000|... MHz or Auto) by option text, e.g. 1800MHz=0x13. Default Mode=UnlockOnly " +
        "(unhide + runtime commands). Apply rewrites the Optimal & Failsafe defaults (set-default path verified on ASUS B550-E: " +
        "0x2B19 optimal 19 -> Verification=PASS). Never matches Intel's 'FCLK Frequency for Early Power On' or AM5.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the selector and exports the runtime command; Apply also rewrites the Optimal & Failsafe defaults to the resolved option."),
        new("Fclk", "FCLK frequency (MHz)", "Keep", null,
            "Keep (default, unlock only) | Auto | an integer 667..4000 MHz resolved by option text (e.g. 1800, 1900, 2000 -> '1800MHz'). 1800 MHz pairs with DDR4-3600 at 1:1."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 FCLK Frequency";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Fclk={RecipeSetupHelpers.GetParam(p, "Fclk", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        string raw = RecipeSetupHelpers.GetParam(parameters, "Fclk", "Keep");
        if (IsKeep(raw)) return TryCurrent(q, out target);

        if (raw.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind == SetupQuestionKind.OneOf && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long av, "Auto"))
            {
                target = new Am4Target(av, true);
                return true;
            }
            if (q.Kind == SetupQuestionKind.Numeric)
            {
                // 8-bit selectors encode Auto as 0xFF; a numeric MHz field has no Auto value.
                note = "Auto is only an option on the OneOf selectors (0xFF)";
                return false;
            }
            note = "no 'Auto' option on this selector";
            return false;
        }

        if (!TryNumberParam(raw, out long mhz))
        {
            note = $"Fclk '{raw}' is neither Auto nor an integer MHz value";
            return false;
        }
        if (mhz < 667 || mhz > 4000)
        {
            note = $"Fclk {mhz} MHz is outside the 667..4000 MHz range";
            return false;
        }

        if (q.Kind == SetupQuestionKind.Numeric)
        {
            if (!TryFitNumeric(q, mhz, out long nv, out bool canDefault, out note)) return false;
            target = new Am4Target(nv, canDefault);
            return true;
        }
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;

        // Option text equality only (ASUS mixes '1800MHz' and '2133MHZ', AM5 uses '1800 MHz').
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Equals($"{mhz}MHz", StringComparison.OrdinalIgnoreCase)
                || t.Equals($"{mhz} MHz", StringComparison.OrdinalIgnoreCase))
            {
                target = new Am4Target(o.Value, true);
                return true;
            }
        }
        note = $"no {mhz}MHz option on this selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Keep FCLK 1:1 with MCLK for latency: 1800 MHz -> DDR4-3600, 1900 -> DDR4-3800 (2:1 FCLK decoupling is bench-only).";
        yield return "FCLK above ~1800 MHz depends on IOD/SoC voltage and is frequently unstable or throws WHEA errors; Ryzen X3D parts should stay <= 1900 MHz.";
        yield return "The recipe resolves option TEXT (1800MHz=0x13 on ASUS/MSI, 1900MHz=0x16, Auto=0xFF; ASRock 667MHz=0x0) and never writes an index.";
        yield return "Apply path verified mechanically on ASUS B550-E (set-default 0x2B19 optimal 19 -> Verification=PASS); no board was flashed here.";
    }
}
