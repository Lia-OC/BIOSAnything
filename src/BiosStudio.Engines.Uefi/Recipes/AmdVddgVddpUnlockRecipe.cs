using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 VDDG CCD / VDDG IOD / VDDP / CLDO_VDDP unlock with optional mV set (research/recipe-specs-am4.md sec. 3.3).
/// <para>
/// Covered names: VDDG CCD Voltage Control, VDDG IOD Voltage Control, VDDG Voltage Control, VDDG Voltage,
/// VDDG CCD/IOD Voltage Control Mode, CLDO_VDDP Control / CLDO_VDDP voltage / CLDO VDDP Voltage Control,
/// CLDO VDDG CCD/IOD Voltage Control, VDDP Voltage / VDDP Voltage Control, ASRock's `a1#f3#w2850#VDDPp200#...`.
/// Deliberately excludes <c>VDDP Standby Voltage</c> (already visible, standby rail) and the AOD per-CCD/global
/// VID-step numerics (0..2047), which are not mV fields.
/// </para>
/// <para>
/// No other recipe matches VDDG/VDDP: <c>uefi.dram-voltage-unlock</c> covers DRAM/VDDCR_SOC only and
/// <c>uefi.memory-training-unlock</c> only hits MSI's "VDDP Voltage" via help text. ASUS OCMR VDDG/VDDP items are
/// String fields (B550-E OCMR+0x14AD / +0x14D5) -> unlock-only; MSI Setup (0..2000), AOD (700..65535), ASRock
/// (0..1550 step 10) and CBS CLDO_VDDP numerics accept the mV params in Mode=Apply (clamped to the IFR range).
/// </para>
/// </summary>
public sealed class AmdVddgVddpUnlockRecipe : Am4RecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(.*CLDO[ _]?VDD[GP].*|VDDG (CCD|IOD) Voltage( Control)?|VDDG Voltage( Control)?|VDDG CCD/IOD Voltage Control Mode" +
        @"|VDDP Voltage( Control)?|VDDPp200.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-vddg-vddp-unlock";
    public override string Name => "AM4 VDDG CCD/IOD + VDDP / CLDO_VDDP unlock (optional mV set)";
    public override string Description =>
        "Unlocks the hidden AM4 fabric/IO rail controls: VDDG CCD Voltage Control, VDDG IOD Voltage Control, VDDG Voltage " +
        "Control / VDDG Voltage, VDDG CCD/IOD Voltage Control Mode, VDDP Voltage / VDDP Voltage Control, CLDO_VDDP Control / " +
        "CLDO_VDDP voltage / CLDO VDDP Voltage Control and CLDO VDDG CCD/IOD Voltage Control (ASUS OCMR, MSI Setup, AOD_SETUP, " +
        "CBS AmdSetup, ASRock Setup). Mode=Apply additionally writes VddgCcd/VddgIod/Vddp mV to the Numeric questions only " +
        "(clamped to the IFR range / step); ASUS String fields stay unlock-only. Excludes VDDP Standby Voltage. " +
        "Default Mode=UnlockOnly.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the rails and exports runtime commands; Apply also writes the mV params to Numeric VDDG/VDDP questions."),
        new("VddgCcd", "VDDG CCD (mV)", "Keep", null, "e.g. 950..1050 mV; applied to Numeric 'VDDG CCD Voltage Control' / 'CLDO VDDG CCD Voltage Control' copies."),
        new("VddgIod", "VDDG IOD (mV)", "Keep", null, "e.g. 1000..1100 mV; applied to Numeric 'VDDG IOD Voltage Control' / 'CLDO VDDG IOD Voltage Control' copies."),
        new("Vddp", "VDDP (mV)", "Keep", null, "e.g. 900..1000 mV; applied to Numeric 'VDDP Voltage Control' / 'VDDP Voltage' / 'CLDO_VDDP voltage' copies."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 VDDG/VDDP";
    protected override bool IncludeStrings => true;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, VddgCcd={RecipeSetupHelpers.GetParam(p, "VddgCcd", "Keep")}, VddgIod={RecipeSetupHelpers.GetParam(p, "VddgIod", "Keep")}, Vddp={RecipeSetupHelpers.GetParam(p, "Vddp", "Keep")}";

    private enum Rail { VddgCcd, VddgIod, VddgGlobal, Vddp }

    private static Rail? Classify(SetupQuestion q)
    {
        string n = CleanName(q);
        if (n.Contains("VDDP", StringComparison.OrdinalIgnoreCase)) return Rail.Vddp;
        if (!n.Contains("VDDG", StringComparison.OrdinalIgnoreCase)) return null;
        if (n.Contains("CCD/IOD", StringComparison.OrdinalIgnoreCase)) return null; // Synchronous/Asynchronous mode selector
        if (n.Contains("CCD", StringComparison.OrdinalIgnoreCase)) return Rail.VddgCcd;
        if (n.Contains("IOD", StringComparison.OrdinalIgnoreCase)) return Rail.VddgIod;
        return Rail.VddgGlobal;
    }

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        Rail? rail = Classify(q);
        if (rail is null) return false;

        string key = rail.Value switch
        {
            Rail.VddgCcd => "VddgCcd",
            Rail.VddgIod => "VddgIod",
            Rail.Vddp => "Vddp",
            _ => "VddgCcd",
        };
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
        if (rail == Rail.VddgGlobal)
        {
            // Bare 'VDDG Voltage' / 'VDDG Voltage Control' carries the global VDDG rail: use whichever the user set.
            string ccd = RecipeSetupHelpers.GetParam(parameters, "VddgCcd", "Keep");
            string iod = RecipeSetupHelpers.GetParam(parameters, "VddgIod", "Keep");
            raw = !IsKeep(ccd) ? ccd : iod;
            if (IsKeep(raw)) return TryCurrent(q, out target);
            key = !IsKeep(ccd) ? "VddgCcd" : "VddgIod";
        }
        if (IsKeep(raw)) return TryCurrent(q, out target);

        if (q.Kind == SetupQuestionKind.String)
        {
            note = $"{key} is a BIOS text field on this board (ASUS OCMR) - unlock-only, type the value in BIOS";
            return false;
        }
        if (q.Kind != SetupQuestionKind.Numeric)
        {
            note = $"{key} applies to the Numeric rail controls only ({q.Kind} here - set the selector in BIOS)";
            return false;
        }
        if (!TryNumberParam(raw, out long req))
        {
            note = $"{key} '{raw}' is not an integer mV value";
            return false;
        }
        if (q.MaxValue is 0 && req > 0)
        {
            note = "IFR range is 0..0 - not applied";
            return false;
        }
        if (!TryFitNumeric(q, req, out long v, out bool canDefault, out note)) return false;
        target = new Am4Target(v, canDefault);
        return true;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "VDDG IOD above ~1.10 V or VDDG CCD above ~1.05 V usually destabilises the fabric; VDDP 0.90-1.00 V is typical. Raising VDDG helps FCLK 1800+ only marginally - set FCLK first.";
        yield return "ASUS OCMR VDDG/VDDP items are String fields (B550-E OCMR+0x14AD / +0x14D5): unlock-only - the mV params only touch Numeric rails (MSI Setup 0..2000, AOD 700..65535, ASRock 0..1550 step 10, CBS CLDO_VDDP).";
        yield return "On AOD boards the rail Numeric only takes effect when its 'VDDG Voltage Control' / 'VDDP Voltage Control' selector is Manual - set that selector in BIOS after unlocking.";
        yield return "Numerics whose IFR maximum is AMD's sentinel (0xFFFFFFFF, e.g. CBS CLDO_VDDP voltage) are runtime-command only and never default-rewritten; values are the user's responsibility.";
    }
}
