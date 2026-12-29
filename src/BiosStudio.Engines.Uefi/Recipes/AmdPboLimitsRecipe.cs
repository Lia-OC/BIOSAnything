using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 PBO limits (research/recipe-specs-am4.md sec. 3.1): PMS/PBO PPT/TDC/EDC + SoC TDC/EDC limits, the
/// <c>PBO Limits</c> / <c>Precision Boost Overdrive</c> selector, <c>Max CPU Boost Clock Override</c>,
/// <c>Platform Thermal Throttle Limit</c> and <c>PBO Fmax Enhancer</c>.
/// <para>
/// Complementary to <see cref="AmdPboCoSocUnlockRecipe"/> (<c>uefi.amd-pbo-co-soc-unlock</c>), which blanket-unhides
/// the whole PBO / Curve Optimizer / SoC menu (it matches the <c>PBO</c> word in <c>PBO Limits</c>/<c>PBO Fmax Enhancer</c>
/// and the <c>Precision Boost Overdrive</c> selector too). This recipe owns the TIGHT name list for the limit
/// controls and adds the value/preset layer: <c>Limits</c> (Manual/Advanced, Motherboard, Auto), PPT/TDC/EDC/SoC
/// numerics, BoostOverride, ThermalLimit (+ its Manual/Auto sibling) and FmaxEnhancer. TDC/EDC/PPT names are not
/// matched by any other recipe.
/// </para>
/// <para>
/// ASUS OCMR exposes PPT/TDC/EDC/SoC limits and Max CPU Boost Clock Override as String fields (BIOS text boxes,
/// e.g. B550-E OCMR+0x7DD) - those are unlock-only; only Numeric questions are rewritten in Mode=Apply.
/// </para>
/// </summary>
public sealed class AmdPboLimitsRecipe : Am4RecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(PBO Limits|PPT|PPT Limit|PPT Limit \[W\]|TDC|TDC Limit|TDC Limit \[A\]|VDD_CPU_TDC|EDC|EDC Limit" +
        @"|EDC Limit \[A\]|VDD_CPU_EDC|SOC ?TDC( Limit)?( \[A\])?|VDD_SOC_TDC|SOCTDCLimit|SOC ?EDC( Limit)?( \[A\])?|VDD_SOC_EDC|SOCEDCLimit" +
        @"|Max CPU Boost Clock Override|Max CPU Boost Clock Override \(\+\)|Max CPU Boost Clock Override \(-\)" +
        @"|Platform Thermal Throttle Limit|PBO Fmax Enhancer|Precision Boost Overdrive)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-pbo-limits";
    public override string Name => "AM4 PBO limits (PPT/TDC/EDC + SoC TDC/EDC), boost override, thermal limit & Fmax Enhancer";
    public override string Description =>
        "Unlocks and (Mode=Apply) sets the AM4 Precision Boost Overdrive limit controls: PBO Limits / Precision Boost " +
        "Overdrive selector (Limits=Manual|Motherboard|Auto, resolved by option text - Manual=0x2, Advanced=0x2 on AOD), " +
        "PPT/TDC/EDC and SoC TDC/EDC limits (Ppt/Tdc/Edc/SocTdc/SocEdc, Numeric vendors only), Max CPU Boost Clock " +
        "Override (BoostOverride MHz, Numeric + OneOf MHz lists), Platform Thermal Throttle Limit (ThermalLimit degC, plus " +
        "the Manual/Auto sibling selector) and PBO Fmax Enhancer (Enabled/Disabled). ASUS OCMR PPT/TDC/EDC limits are " +
        "String fields -> unlock-only, type the value in BIOS. Complements uefi.amd-pbo-co-soc-unlock (which only " +
        "unhides the PBO/Curve Optimizer/SoC menu set); overlaps on no other recipe. Default Mode=UnlockOnly. " +
        "Limits are menu ceilings only - AGESA/SMU still clamps to the board VRM and fused limits.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults of OneOf selectors and Numeric limits."),
        new("Limits", "PBO limit mode", "Manual", ["Manual", "Motherboard", "Auto"],
            "Applied to 'PBO Limits' (MSI/AOD) and the 'Precision Boost Overdrive' selector (ASUS/AOD) by option label: Manual (or Advanced) = user limits, Motherboard = vendor automatic, Auto = firmware default."),
        new("Ppt", "PPT limit (W)", "Keep", null, "Package power limit in watts (0..10000); applied to Numeric 'PPT Limit [W]' / 'PPT Limit' copies in Mode=Apply and exported as a runtime command."),
        new("Tdc", "TDC limit (A)", "Keep", null, "Sustained current limit in amps; applied to Numeric 'TDC Limit [A]' / 'TDC' / 'VDD_CPU_TDC' copies."),
        new("Edc", "EDC limit (A)", "Keep", null, "Peak current limit in amps; applied to Numeric 'EDC Limit [A]' / 'EDC' / 'VDD_CPU_EDC' copies."),
        new("SocTdc", "SoC TDC limit (A)", "Keep", null, "SoC current limit; applied to Numeric 'SOC TDC Limit [A]' / 'SOC TDC' / 'SOCTDCLimit' / 'VDD_SOC_TDC' copies."),
        new("SocEdc", "SoC EDC limit (A)", "Keep", null, "SoC peak current limit; applied to Numeric 'SOC EDC Limit [A]' / 'SOC EDC' / 'SOCEDCLimit' / 'VDD_SOC_EDC' copies."),
        new("BoostOverride", "Max CPU boost clock override (MHz)", "Keep", null, "0..500 MHz; applied to Numeric 'Max CPU Boost Clock Override (+)/(-)' copies and, by option text ('200MHz'), to the AOD MHz-list selector."),
        new("ThermalLimit", "Platform thermal throttle limit (degC)", "Keep", null, "0..255 degC; applied to the Numeric 'Platform Thermal Throttle Limit' (and flips its Manual/Auto sibling selector to Manual)."),
        new("FmaxEnhancer", "PBO Fmax Enhancer", "Keep", ["Keep", "Enabled", "Disabled"], "Sets 'PBO Fmax Enhancer' (Auto=0xFF, Disabled=0x0, Enabled=0x1) where the board exposes it."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 PBO limit";
    protected override bool IncludeStrings => true;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Limits={RecipeSetupHelpers.GetParam(p, "Limits", "Manual")}, Ppt={RecipeSetupHelpers.GetParam(p, "Ppt", "Keep")}, " +
        $"Tdc={RecipeSetupHelpers.GetParam(p, "Tdc", "Keep")}, Edc={RecipeSetupHelpers.GetParam(p, "Edc", "Keep")}, " +
        $"Boost={RecipeSetupHelpers.GetParam(p, "BoostOverride", "Keep")}, Thermal={RecipeSetupHelpers.GetParam(p, "ThermalLimit", "Keep")}, " +
        $"Fmax={RecipeSetupHelpers.GetParam(p, "FmaxEnhancer", "Keep")}";

    private enum Knob { Selector, Limits, Ppt, Tdc, Edc, SocTdc, SocEdc, Boost, Thermal, Fmax }

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!base.MatchesQuestion(q)) return false;
        string n = CleanName(q);
        // 'Precision Boost Overdrive' is also used for plain Auto/Disabled/Enabled duplicates (and the OCMR/AOD
        // submenu refs): only the real limit selector (Manual or Advanced option) is a candidate here.
        if (n.Equals("Precision Boost Overdrive", StringComparison.OrdinalIgnoreCase))
            return q.Kind == SetupQuestionKind.OneOf
                   && q.Options.Any(o => o.Text.Contains("Manual", StringComparison.OrdinalIgnoreCase)
                                       || o.Text.Contains("Advanced", StringComparison.OrdinalIgnoreCase));
        return true;
    }

    private static Knob? Classify(SetupQuestion q)
    {
        string n = CleanName(q);
        if (n.Equals("PBO Limits", StringComparison.OrdinalIgnoreCase)) return Knob.Limits;
        if (n.Equals("Precision Boost Overdrive", StringComparison.OrdinalIgnoreCase)) return Knob.Selector;
        if (n.Equals("PBO Fmax Enhancer", StringComparison.OrdinalIgnoreCase)) return Knob.Fmax;
        if (n.StartsWith("Max CPU Boost Clock Override", StringComparison.OrdinalIgnoreCase)) return Knob.Boost;
        if (n.Equals("Platform Thermal Throttle Limit", StringComparison.OrdinalIgnoreCase)) return Knob.Thermal;
        bool soc = n.Contains("SOC", StringComparison.OrdinalIgnoreCase);
        if (n.Contains("TDC", StringComparison.OrdinalIgnoreCase)) return soc ? Knob.SocTdc : Knob.Tdc;
        if (n.Contains("EDC", StringComparison.OrdinalIgnoreCase)) return soc ? Knob.SocEdc : Knob.Edc;
        if (n.StartsWith("PPT", StringComparison.OrdinalIgnoreCase)) return Knob.Ppt;
        return null;
    }

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        Knob? knob = Classify(q);
        if (knob is null) return false;

        switch (knob.Value)
        {
            case Knob.Selector:
            case Knob.Limits:
            {
                string mode = RecipeSetupHelpers.GetParam(parameters, "Limits", "Manual");
                string[] labels = mode.Equals("Motherboard", StringComparison.OrdinalIgnoreCase) ? ["Motherboard"]
                    : mode.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? ["Auto"]
                    : ["Manual", "Advanced"];
                if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
                {
                    target = new Am4Target(v, true);
                    return true;
                }
                note = $"no '{labels[0]}' option on this selector";
                return false;
            }
            case Knob.Fmax:
            {
                string mode = RecipeSetupHelpers.GetParam(parameters, "FmaxEnhancer", "Keep");
                if (IsKeep(mode)) return TryCurrent(q, out target);
                if (!q.Options.Any(o => o.Text.Trim().Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                                     || o.Text.Trim().Equals("Disabled", StringComparison.OrdinalIgnoreCase)))
                {
                    note = "selector has no Enabled/Disabled options";
                    return false;
                }
                string want = mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? "Disabled" : "Enabled";
                if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long fv, want))
                {
                    target = new Am4Target(fv, true);
                    return true;
                }
                note = $"no '{want}' option";
                return false;
            }
            case Knob.Thermal:
            {
                string raw = RecipeSetupHelpers.GetParam(parameters, "ThermalLimit", "Keep");
                if (IsKeep(raw)) return TryCurrent(q, out target);
                if (q.Kind == SetupQuestionKind.String)
                {
                    note = "thermal limit is a BIOS text field on this board - set it in BIOS after unlocking";
                    return false;
                }
                if (q.Kind == SetupQuestionKind.OneOf)
                {
                    // Sibling selector of the degC field: Manual=0x1 / Auto=0x0 - a ThermalLimit needs Manual.
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long mv, "Manual"))
                    {
                        target = new Am4Target(mv, true);
                        return true;
                    }
                    note = "selector has no 'Manual' option";
                    return false;
                }
                if (q.Kind != SetupQuestionKind.Numeric)
                {
                    note = "ThermalLimit applies to the Numeric 'Platform Thermal Throttle Limit' only";
                    return false;
                }
                if (!TryNumberParam(raw, out long req))
                {
                    note = $"ThermalLimit '{raw}' is not an integer";
                    return false;
                }
                if (!TryFitNumeric(q, req, out long tv, out bool canDefault, out note)) return false;
                target = new Am4Target(tv, canDefault);
                return true;
            }
            default:
            {
                (string key, string label) = knob.Value switch
                {
                    Knob.Ppt => ("Ppt", "PPT"),
                    Knob.Tdc => ("Tdc", "TDC"),
                    Knob.Edc => ("Edc", "EDC"),
                    Knob.SocTdc => ("SocTdc", "SoC TDC"),
                    Knob.SocEdc => ("SocEdc", "SoC EDC"),
                    _ => ("BoostOverride", "Max CPU Boost Clock Override"),
                };
                string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
                if (IsKeep(raw)) return TryCurrent(q, out target);
                if (q.Kind == SetupQuestionKind.String)
                {
                    note = $"{label} is a BIOS text field on this board (ASUS OCMR) - unlock-only, type the value in BIOS";
                    return false;
                }
                if (!TryNumberParam(raw, out long req))
                {
                    note = $"{key} '{raw}' is not an integer";
                    return false;
                }
                if (knob.Value == Knob.Boost && q.Kind == SetupQuestionKind.OneOf)
                {
                    // AOD 'Max CPU Boost Clock Override' MHz list: 0MHz=0x0, 25MHz=0x19 ... 200MHz=0xC8 (value == MHz).
                    foreach (var o in q.Options)
                    {
                        string t = o.Text.Trim();
                        if (t.Equals($"{req}MHz", StringComparison.OrdinalIgnoreCase)
                            || t.Equals($"{req} MHz", StringComparison.OrdinalIgnoreCase))
                        {
                            target = new Am4Target(o.Value, true);
                            return true;
                        }
                    }
                    note = $"no {req}MHz option on this MHz-list selector (25 MHz steps 25..200)";
                    return false;
                }
                if (q.Kind != SetupQuestionKind.Numeric)
                {
                    note = $"{key} applies to Numeric limits only ({q.Kind} here)";
                    return false;
                }
                if (!TryFitNumeric(q, req, out long nv, out bool canRewrite, out note)) return false;
                target = new Am4Target(nv, canRewrite);
                return true;
            }
        }
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "PBO limits are menu ceilings: AGESA/SMU still clamps PPT/TDC/EDC to the board VRM and fused limits (a B450 TOMAHAWK is an ~88 W PPT class board - 10000 W is menu-only and changes nothing).";
        yield return "ASUS OCMR PPT/TDC/EDC/SoC limits and Max CPU Boost Clock Override are String fields (B550-E OCMR+0x7DD / 0x805 / 0x82D / 0x855 / 0x87D / 0x7B5): unlock-only - type the watt/amp value in BIOS after unlocking.";
        yield return "MSI/AOD boards expose several duplicated PBO copies (Setup + AOD_SETUP + CBS AmdSetup): the recipe writes every copy, so the values must be consistent; numerics whose IFR max is AMD's 0xFFFFFFFF sentinel are runtime-command only and never default-rewritten.";
        yield return "Max CPU Boost Clock Override above the silicon Fmax is unstable and needs strong cooling; Precision Boost Overdrive / SoC changes pair with uefi.amd-pbo-co-soc-unlock (which only unhides the menu set).";
        yield return "No AM4 board was flashed here: default rewrites use the verified set-default path (ASUS OCMR B550-E 0x2B19 and MSI Setup 0x29B9 both Verification=PASS), but values are the user's responsibility.";
    }
}
