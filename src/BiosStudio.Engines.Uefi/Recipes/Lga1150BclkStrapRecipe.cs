using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1150 (Haswell / Devil's Canyon, ASUS Z87/Z97 Ai Tweaker) non-K BCLK overclock: the hidden
/// <c>CPU Strap</c> selectors (125 MHz / 167 MHz), <c>PLL Selection</c>, <c>Filter PLL</c>, the
/// <c>BCLK Frequency</c> text field and the <c>BCLK Frequency : DRAM Frequency Ratio</c> selector
/// (research/older-platforms-lga1150.md §4 #2, §2.3).
/// <para>
/// Gate: AMI Aptio IV + Haswell/Broadwell-C microcode + a <c>CPU Strap</c> OneOf that actually offers a
/// <c>125MHz</c> option + the <c>BCLK Frequency : DRAM Frequency Ratio</c> selector. Offsets are resolved
/// from each question's <c>varRef</c>, never hard-coded (H81M-E/B85M-G place the cluster 2 bytes earlier:
/// CPU Strap 0x04/0x05, Filter PLL 0x07, BCLK 0x0A, ratio 0x6C).
/// </para>
/// <para>
/// Everything lives in the Ai Tweaker OCMR varstore (C05FBA7D-7A92-49E0-BCEE-233B14DCA803), which is not on
/// the engine's aux-varstore list: the recipe therefore never rewrites ROM defaults, it unhides the controls
/// and exports the exact <c>setup_var_cv</c> writes (both CPU Strap twins must be written — the display
/// selector at +0x06/Z97 and the numeric twin at +0x07/Z97). <c>BCLK Frequency</c> is an ASUS String text
/// field: unlock only (a numeric write would corrupt it). Warning: 306C3 rev 0x24+ closes BCLK overclocking.
/// </para>
/// </summary>
public sealed class Lga1150BclkStrapRecipe : Lga1150RecipeBase
{
    private const string StrapName = "CPU Strap";
    private const string PllSelectionName = "PLL Selection";
    private const string FilterPllName = "Filter PLL";
    private const string BclkName = "BCLK Frequency";
    private const string RatioName = "BCLK Frequency : DRAM Frequency Ratio";

    public override string Id => "uefi.lga1150-bclk-strap";
    public override string Name => "LGA1150 non-K BCLK: CPU Strap 125/167 MHz + PLL Selection + Filter PLL + BCLK Frequency";
    public override string Description =>
        "Reveals and exports the hidden ASUS LGA1150 (Z87/Z97 Ai Tweaker, OCMR varstore C05FBA7D) BCLK overclock controls: " +
        "CPU Strap (125MHz/167MHz — the display selector and its numeric twin, both written), PLL Selection (Auto/LC PLL/SB PLL), " +
        "Filter PLL (Auto/Low BCLK Mode/High BCLK Mode), the BCLK Frequency string (unlock only) and the BCLK Frequency : DRAM " +
        "Frequency Ratio selector. Mode=UnlockOnly (default) exports setup_var_cv/amisetupwriter runtime commands; the ROM default is " +
        "never rewritten (the OCMR varstore is not StdDefaults-safe). Warning: Intel closed the BCLK loophole with 306C3 rev 0x24 " +
        "(the 2018 re-issue every ASUS 3503/3602 BIOS carries) — a strap overclock needs an older microcode revision.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the strap/PLL controls and exports runtime commands (the OCMR varstore default is never rewritten)."),
        new("Strap", "CPU Strap", "125MHz", ["Leave", "125MHz", "167MHz", "250MHz"],
            "CPU Strap option to select on both CPU Strap twins (125MHz = the everyday non-K strap; 167MHz needs a strong IMC/BCLK). Leave keeps each selector's current default."),
        new("FilterPll", "Filter PLL", "High", ["Leave", "Auto", "Low", "High"],
            "Filter PLL: High = 'High BCLK Mode' (value 2) for straps above 100 MHz; Low = 'Low BCLK Mode'. Defaults to High whenever Strap is set, Leave when Strap=Leave."),
        new("PllSelection", "PLL Selection", "Leave", ["Leave", "Auto", "LC PLL", "SB PLL"],
            "PLL Selection: SB PLL is the ASUS recommendation when BCLK is far from 100 MHz (it may affect devices that need precise clock jitter). Leave keeps the ROM default."),
        new("DramRatio", "BCLK : DRAM Ratio", "Leave", ["Leave", "Auto", "100:133", "100:100"],
            "BCLK Frequency : DRAM Frequency Ratio selector; Leave keeps the ROM default (Auto)."),
    ];

    protected override string TargetLabel => "LGA1150 CPU Strap/BCLK";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1150Gates.IsLga1150Platform(image, setup)) return false;
        if (!Lga1150Gates.HasOcmrVarStore(setup)) return false;
        bool has125 = setup.AllQuestions.Any(q =>
            q.Name.Trim().Equals(StrapName, StringComparison.OrdinalIgnoreCase)
            && q.Kind == SetupQuestionKind.OneOf
            && Lga1150Gates.TryResolveLabel(q, "125MHz", out _));
        bool hasRatio = Lga1150Gates.Named(setup, RatioName).Count > 0;
        return has125 && hasRatio;
    }

    protected override string PlatformRejectReason =>
        Lga1150Gates.GateRejectReason + " Requires a 'CPU Strap' OneOf that offers 125MHz and the 'BCLK Frequency : DRAM Frequency Ratio' selector.";

    private static readonly HashSet<string> TargetNames = new(StringComparer.OrdinalIgnoreCase)
    {
        StrapName, PllSelectionName, FilterPllName, BclkName, RatioName,
    };

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(q =>
            TargetNames.Contains(q.Name.Trim())
            && Lga1150Gates.IsInVarStore(q, Lga1150Gates.OcmrVarStoreName, Lga1150Gates.OcmrVarStoreGuid)
            && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.Numeric or SetupQuestionKind.String
            && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0));

    private static string StrapOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Strap", "125MHz");

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1150Target target, out string? note)
    {
        target = default;
        note = null;
        string n = q.Name.Trim();
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);

        if (n.Equals(BclkName, StringComparison.OrdinalIgnoreCase))
        {
            // ASUS String text field ("BCLK Frequency" @OCMR+0x0C, help: Min 80.0MHz | Max 300.0MHz).
            note = "e.g. 125.0 or 167.0";
            target = new Lga1150Target(current, false);
            return true;
        }

        if (n.Equals(StrapName, StringComparison.OrdinalIgnoreCase))
        {
            string strap = StrapOf(parameters);
            if (Lga1150Gates.IsLeave(strap)) { target = new Lga1150Target(current, false); return true; }
            if (!Lga1150Gates.TryResolveLabel(q, strap, out long sv))
            {
                note = $"this CPU Strap selector has no '{strap}' option";
                target = new Lga1150Target(current, false);
                return true;
            }
            target = new Lga1150Target(sv, true);
            return true;
        }

        if (n.Equals(FilterPllName, StringComparison.OrdinalIgnoreCase))
        {
            bool strapLeave = Lga1150Gates.IsLeave(StrapOf(parameters));
            string want = RecipeSetupHelpers.GetParam(parameters, "FilterPll", strapLeave ? "Leave" : "High");
            if (Lga1150Gates.IsLeave(want)) { target = new Lga1150Target(current, false); return true; }
            string? label = want.ToUpperInvariant() switch
            {
                "HIGH" => "High BCLK Mode",
                "LOW" => "Low BCLK Mode",
                "AUTO" => "Auto",
                _ => null,
            };
            if (label == null || !Lga1150Gates.TryResolveLabel(q, label, out long fv))
            {
                note = $"FilterPll '{want}' is not offered by this selector";
                target = new Lga1150Target(current, false);
                return true;
            }
            target = new Lga1150Target(fv, true);
            return true;
        }

        if (n.Equals(PllSelectionName, StringComparison.OrdinalIgnoreCase))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "PllSelection", "Leave");
            if (Lga1150Gates.IsLeave(want)) { target = new Lga1150Target(current, false); return true; }
            string label = want.ToUpperInvariant() switch
            {
                "AUTO" => "Auto",
                "LC" or "LC PLL" => "LC PLL",
                "SB" or "SB PLL" => "SB PLL",
                _ => want,
            };
            if (!Lga1150Gates.TryResolveLabel(q, label, out long pv))
            {
                note = $"PLL Selection '{want}' is not offered by this selector";
                target = new Lga1150Target(current, false);
                return true;
            }
            target = new Lga1150Target(pv, true);
            return true;
        }

        // BCLK Frequency : DRAM Frequency Ratio
        string ratio = RecipeSetupHelpers.GetParam(parameters, "DramRatio", "Leave");
        if (Lga1150Gates.IsLeave(ratio)) { target = new Lga1150Target(current, false); return true; }
        if (!Lga1150Gates.TryResolveLabel(q, ratio, out long rv))
        {
            note = $"ratio '{ratio}' is not offered by this selector";
            target = new Lga1150Target(current, false);
            return true;
        }
        target = new Lga1150Target(rv, true);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string strap = StrapOf(parameters);
        var parts = new List<string>();
        foreach (var q in matches.OrderBy(m => m.VarRef?.ByteOffset ?? int.MaxValue))
        {
            string off = $"+0x{q.VarRef?.ByteOffset ?? 0:X}";
            string name = q.Name.Trim();
            if (name.Equals(StrapName, StringComparison.OrdinalIgnoreCase))
            {
                TryResolve(setup, q, false, parameters, out Lga1150Target t, out _);
                parts.Add($"Q{q.QuestionId} CPU Strap={(q.Options.Count > 0 ? Lga1150Gates.DescribeValue(q, t.Value) : t.Value.ToString())} @{off}");
            }
            else if (name.Equals(BclkName, StringComparison.OrdinalIgnoreCase))
                parts.Add($"BCLK Frequency String @{off}");
            else
            {
                TryResolve(setup, q, false, parameters, out Lga1150Target t, out _);
                parts.Add($"{name}={Lga1150Gates.DescribeValue(q, t.Value)} @{off}");
            }
        }
        return $"Found {resolved} LGA1150 CPU Strap/BCLK option(s) (Strap={strap}; OCMR {Lga1150Gates.OcmrVarStoreGuid.ToString().ToUpperInvariant()}: " +
               $"{string.Join("; ", parts)}; Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "CPU Strap 125/167 MHz is the ASUS non-K BCLK path — it needs a Z87/Z97 board AND a pre-2016 microcode revision: " +
                     "Intel closed the base-clock loophole with the 2016 microcode refresh (306C3 rev 0x24 on every ASUS 3503/3602 BIOS; " +
                     "bit-tech Feb 2016). On rev 0x24+ the strap is accepted by Setup but ignored at POST.";
        yield return "Both CPU Strap selectors must be written (display OneOf @+0x06 and numeric twin @+0x07 on Z97-A/Z87-A; @+0x04/+0x05 on " +
                     "H81M-E/B85M-G — offsets are read from each question's varRef). Filter PLL must be High BCLK Mode (2) for straps above 100 MHz.";
        yield return "BCLK Frequency is an ASUS String text field — unlock only; type the value in BIOS Setup (or RU.efi). PLL Selection " +
                     "SB PLL may disturb devices that need precise clock jitter; leave it at Auto unless the strap is far from 100 MHz.";
        yield return "A failed strap (no POST) is recovered with Clear CMOS. Default Mode=UnlockOnly leaves every ROM default unchanged.";
    }
}
