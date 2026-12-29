using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM5 PBO limits (research/am5-mods-deep-2026-12-27.md §11 S1): the AMD Overclocking <c>Precision Boost Overdrive</c>
/// form on AM5 — <c>PBO Limits</c>, <c>PPT Limit [mW]</c>, <c>TDC Limit [mA]</c>, <c>EDC Limit [mA]</c>,
/// <c>SOC TDC/EDC Limit [mA]</c> (Stx/Phx), <c>Precision Boost Overdrive Scalar Ctrl</c> + <c>… Scalar</c> (1X..10X),
/// <c>CPU Boost Clock Override</c> + <c>Max CPU Boost Clock Override(+)</c> / <c>(-)</c>,
/// <c>Platform Thermal Throttle Ctrl</c> + <c>Platform Thermal Throttle Limit</c>.
/// <para>
/// Verified layout (TUF B850M 1816, identical on 11/12 ROMs, GB +0 for this block; qids drift 0x98..0xA8 on
/// GB/ASRock): <c>PBO Limits</c> q0x9E @AodSetupRpl+0x9B · <c>PPT Limit [mW]</c> 0x9F/+0x9C (u32) · <c>TDC</c> 0xA0/+0xA0 ·
/// <c>EDC</c> 0xA1/+0xA4 · <c>Scalar Ctrl</c> 0xA2/+0xA8 · <c>Scalar</c> 0xA3/+0xA9 · <c>Boost Override</c> 0xA4/+0xAD ·
/// <c>Override(+)</c> 0xA5/+0xAE · <c>Override(-)</c> 0xA6/+0xAF (u16) · <c>Thermal Ctrl</c> 0xA7/+0xB1 ·
/// <c>Thermal Limit</c> 0xA8/+0xB2. Offsets and qids are documented for evidence only — every target is resolved by
/// question NAME and every value by option TEXT.
/// </para>
/// <para>
/// <c>uefi.amd-pbo-limits</c> is AM4-gated (and AM5 has no <c>Fmax Enhancer</c>), so this is the AM5 counterpart. The
/// controls are Suppressed on every stock board; the <c>Precision Boost Overdrive</c> menu selector itself is Normal
/// (Auto) and is switched to <c>Advanced</c> as a companion when a limit/scalar/boost/thermal value is written.
/// PPT/TDC/EDC numerics carry AMD's 0xFFFFFFFF sentinel maximum, so a value is exported as a runtime command and
/// never default-rewritten (the same rule the AM4 wave uses). 0 is not "unlimited" on AM5 — it is the Auto encoding —
/// so a zero request is refused with a note.
/// </para>
/// </summary>
public sealed class Am5PboLimitsRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(PBO Limits|PPT Limit \[mW\]|TDC Limit \[mA\]|EDC Limit \[mA\]|SOC TDC Limit \[mA\]|SOC EDC Limit \[mA\]" +
        @"|Precision Boost Overdrive Scalar Ctrl|Precision Boost Overdrive Scalar|CPU Boost Clock Override" +
        @"|Max CPU Boost Clock Override\s?\(\+\)|Max CPU Boost Clock Override\s?\(-\)|Platform Thermal Throttle Ctrl|Platform Thermal Throttle Limit)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.am5-pbo-limits";
    public override string Name => "AM5 PBO limits (PPT/TDC/EDC), scalar, boost override & thermal limit";
    public override string Description =>
        "Unlocks and (Mode=Apply) sets the AMD AM5 Precision Boost Overdrive limit surface in the AOD / ASUS OCMR " +
        "stores: PBO Limits (Auto/Disable/Motherboard/Manual), PPT Limit [mW], TDC/EDC Limit [mA] (+ SOC TDC/EDC on " +
        "the Stx/Phx copies), Precision Boost Overdrive Scalar Ctrl + Scalar (1X..10X = 100..1000), CPU Boost Clock " +
        "Override + Max CPU Boost Clock Override(+)/(-) and Platform Thermal Throttle Ctrl + Limit. Every target is " +
        "matched by question NAME (AodSetupRpl/Stx/Phx, ASUS OCMR) and every value by option TEXT; the AOD " +
        "'Precision Boost Overdrive' selector is switched to Advanced as a companion when a value is written. " +
        "PPT/TDC/EDC are u32 fields with AMD's 0xFFFFFFFF sentinel maximum, so in Mode=Apply they are exported as " +
        "runtime commands (setup_var_cv) and never default-rewritten. 0 is the Auto encoding on AM5 and is refused as " +
        "a limit. Default Mode=UnlockOnly (Risk=Info); Mode=Apply is Risk=Warning. Complements " +
        "uefi.amd-am5-training-policy / uefi.amd-pbo-co-soc-unlock (which only blankets the menu).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults where a value resolves."),
        new("Limits", "PBO Limits mode", "Keep", ["Keep", "Manual", "Motherboard", "Auto"],
            "Applied to 'PBO Limits' by option label in Mode=Apply. Keep (default) leaves it unchanged unless PPT/TDC/EDC numerics are given, in which case Manual is used."),
        new("PptMw", "PPT limit (mW)", "Keep", null,
            "Package power limit in MILLIWATTS (e.g. 162000 = 162 W, 230000 = 230 W); applied to the Numeric 'PPT Limit [mW]' copies. 0 is refused (it is the Auto encoding on AM5)."),
        new("TdcA", "TDC limit (A)", "Keep", null,
            "Sustained current limit in AMPS (e.g. 120); written as mA (value x 1000) to the Numeric 'TDC Limit [mA]' copies."),
        new("EdcA", "EDC limit (A)", "Keep", null,
            "Peak current limit in AMPS (e.g. 180); written as mA (value x 1000) to the Numeric 'EDC Limit [mA]' copies."),
        new("SocTdcA", "SoC TDC limit (A)", "Keep", null,
            "SoC current limit in AMPS; written as mA to 'SOC TDC Limit [mA]' (Stx/Phx AOD stores only)."),
        new("SocEdcA", "SoC EDC limit (A)", "Keep", null,
            "SoC peak current limit in AMPS; written as mA to 'SOC EDC Limit [mA]' (Stx/Phx AOD stores only)."),
        new("Scalar", "PBO scalar (100..1000 = 1X..10X)", "Keep", null,
            "Precision Boost Overdrive Scalar: 100 = 1X … 1000 = 10X. Writes 'Precision Boost Overdrive Scalar Ctrl' = Manual and the 1X..10X option by value/label."),
        new("BoostPlus", "Max CPU boost clock override + (MHz)", "Keep", null,
            "Positive boost override in MHz (AOD range 25..200 step 25; ASUS OCMR 0..255). Also sets 'CPU Boost Clock Override' = Enabled (Positive)."),
        new("BoostMinus", "Max CPU boost clock override - (MHz)", "Keep", null,
            "Negative boost override in MHz (25..1000). Also sets 'CPU Boost Clock Override' = Enabled (Negative). Cannot be combined with BoostPlus."),
        new("ThermalLimit", "Platform thermal throttle limit (degC)", "Keep", null,
            "Platform Thermal Throttle Limit in degC (40..115 accepted); also sets 'Platform Thermal Throttle Ctrl' = Manual."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 PBO limit";
    protected override bool IncludeStrings => true;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Limits={RecipeSetupHelpers.GetParam(p, "Limits", "Keep")}, Ppt={RecipeSetupHelpers.GetParam(p, "PptMw", "Keep")}, " +
        $"Tdc={RecipeSetupHelpers.GetParam(p, "TdcA", "Keep")}, Edc={RecipeSetupHelpers.GetParam(p, "EdcA", "Keep")}, " +
        $"Scalar={RecipeSetupHelpers.GetParam(p, "Scalar", "Keep")}, BoostPlus={RecipeSetupHelpers.GetParam(p, "BoostPlus", "Keep")}, " +
        $"Thermal={RecipeSetupHelpers.GetParam(p, "ThermalLimit", "Keep")}";

    private enum Knob
    {
        Limits, Ppt, Tdc, Edc, SocTdc, SocEdc, ScalarCtrl, Scalar,
        BoostSelector, BoostPlus, BoostMinus, ThermalCtrl, ThermalLimit,
    }

    private static Knob? Classify(SetupQuestion q)
    {
        string n = CleanName(q);
        if (n.Equals("PBO Limits", StringComparison.OrdinalIgnoreCase)) return Knob.Limits;
        if (n.Equals("PPT Limit [mW]", StringComparison.OrdinalIgnoreCase)) return Knob.Ppt;
        if (n.Equals("TDC Limit [mA]", StringComparison.OrdinalIgnoreCase)) return Knob.Tdc;
        if (n.Equals("EDC Limit [mA]", StringComparison.OrdinalIgnoreCase)) return Knob.Edc;
        if (n.Equals("SOC TDC Limit [mA]", StringComparison.OrdinalIgnoreCase)) return Knob.SocTdc;
        if (n.Equals("SOC EDC Limit [mA]", StringComparison.OrdinalIgnoreCase)) return Knob.SocEdc;
        if (n.Equals("Precision Boost Overdrive Scalar Ctrl", StringComparison.OrdinalIgnoreCase)) return Knob.ScalarCtrl;
        if (n.Equals("Precision Boost Overdrive Scalar", StringComparison.OrdinalIgnoreCase)) return Knob.Scalar;
        if (n.Equals("CPU Boost Clock Override", StringComparison.OrdinalIgnoreCase)) return Knob.BoostSelector;
        if (n.StartsWith("Max CPU Boost Clock Override", StringComparison.OrdinalIgnoreCase))
            return n.Contains('+') ? Knob.BoostPlus : Knob.BoostMinus;
        if (n.Equals("Platform Thermal Throttle Ctrl", StringComparison.OrdinalIgnoreCase)) return Knob.ThermalCtrl;
        if (n.Equals("Platform Thermal Throttle Limit", StringComparison.OrdinalIgnoreCase)) return Knob.ThermalLimit;
        return null;
    }

    private static readonly string[] LimitKeys = ["PptMw", "TdcA", "EdcA", "SocTdcA", "SocEdcA"];

    /// <summary>True when at least one PPT/TDC/EDC/SoC-limit parameter is a usable positive number.</summary>
    private static bool HasLimitNumber(IReadOnlyDictionary<string, string>? parameters)
    {
        foreach (string key in LimitKeys)
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
            if (!IsKeep(raw) && TryNumberParam(raw, out long v) && v > 0) return true;
        }
        return false;
    }

    private static bool TryPositiveNumber(string raw, out long value, out string? note)
    {
        note = null;
        if (!TryNumberParam(raw, out value)) { note = $"'{raw}' is not an integer"; return false; }
        if (value <= 0) { note = "0 is the Auto encoding on AM5, not an unlimited limit - refused (use Keep for Auto)"; return false; }
        return true;
    }

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        Knob? knob = Classify(q);
        if (knob is null) return false;

        string limitsMode = RecipeSetupHelpers.GetParam(parameters, "Limits", "Keep");
        string scalarRaw = RecipeSetupHelpers.GetParam(parameters, "Scalar", "Keep");
        string boostPlusRaw = RecipeSetupHelpers.GetParam(parameters, "BoostPlus", "Keep");
        string boostMinusRaw = RecipeSetupHelpers.GetParam(parameters, "BoostMinus", "Keep");
        string thermalRaw = RecipeSetupHelpers.GetParam(parameters, "ThermalLimit", "Keep");
        // Only a POSITIVE numeric counts as a limit: PptMw=0 is refused below (0 is the Auto encoding on AM5) and
        // must not drag 'PBO Limits' to Manual or flip the menu selector to Advanced.
        bool anyLimit = HasLimitNumber(parameters);

        if (!apply) return TryCurrent(q, out target);

        switch (knob.Value)
        {
            case Knob.Limits:
            {
                string want = limitsMode;
                if (IsKeep(want)) want = anyLimit ? "Manual" : "Keep";
                if (IsKeep(want)) return TryCurrent(q, out target);
                if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, want))
                {
                    target = new Am5Target(v, true);
                    return true;
                }
                note = $"no '{want}' option on this selector";
                return false;
            }
            case Knob.ScalarCtrl:
            case Knob.ThermalCtrl:
            {
                bool want = knob.Value == Knob.ScalarCtrl ? !IsKeep(scalarRaw) : !IsKeep(thermalRaw);
                if (!want) return TryCurrent(q, out target);
                if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "Manual"))
                {
                    target = new Am5Target(v, true);
                    return true;
                }
                note = "selector has no 'Manual' option";
                return false;
            }
            case Knob.Scalar:
            {
                if (IsKeep(scalarRaw)) return TryCurrent(q, out target);
                if (!TryNumberParam(scalarRaw, out long req) || req < 100 || req > 1000)
                {
                    note = $"Scalar '{scalarRaw}' is outside 100..1000 (1X..10X)";
                    return false;
                }
                if (q.Kind == SetupQuestionKind.OneOf)
                {
                    // AOD encodes the multiplier directly (1X=100 … 10X=1000); other builds index the options, so
                    // fall back to the label ('5X' / '5x' -> 500) — resolved by TEXT, never by value guess.
                    var byValue = q.Options.FirstOrDefault(o => o.Value == req);
                    if (byValue != null)
                    {
                        target = new Am5Target(byValue.Value, true);
                        return true;
                    }
                    foreach (var o in q.Options)
                    {
                        var m = Regex.Match(o.Text.Trim(), @"^(\d+)\s*[xX]$");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int mult) && mult * 100 == req)
                        {
                            target = new Am5Target(o.Value, true);
                            return true;
                        }
                    }
                }
                // ASUS OCMR spells the scalar selector 'Precision Boost Overdrive Scalar' with Auto/Manual options.
                if (q.Kind == SetupQuestionKind.OneOf && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long mv, "Manual"))
                {
                    note = "this store has an Auto/Manual scalar selector only - selecting Manual; set the multiplier in BIOS";
                    target = new Am5Target(mv, true);
                    return true;
                }
                note = $"no {req} (={req / 100}X) option on this scalar selector";
                return false;
            }
            case Knob.BoostSelector:
            {
                bool plus = !IsKeep(boostPlusRaw), minus = !IsKeep(boostMinusRaw);
                if (plus && minus)
                {
                    note = "BoostPlus and BoostMinus cannot both be set (the AOD selector takes one direction)";
                    return false;
                }
                if (!plus && !minus) return TryCurrent(q, out target);
                string want = plus ? "Enabled (Positive)" : "Enabled (Negative)";
                if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, want))
                {
                    target = new Am5Target(v, true);
                    return true;
                }
                note = $"no '{want}' option";
                return false;
            }
            case Knob.Ppt:
            case Knob.Tdc:
            case Knob.Edc:
            case Knob.SocTdc:
            case Knob.SocEdc:
            case Knob.BoostPlus:
            case Knob.BoostMinus:
            case Knob.ThermalLimit:
            {
                (string key, string label) = knob.Value switch
                {
                    Knob.Ppt => ("PptMw", "PPT"),
                    Knob.Tdc => ("TdcA", "TDC"),
                    Knob.Edc => ("EdcA", "EDC"),
                    Knob.SocTdc => ("SocTdcA", "SoC TDC"),
                    Knob.SocEdc => ("SocEdcA", "SoC EDC"),
                    Knob.BoostPlus => ("BoostPlus", "Max CPU Boost Clock Override(+)"),
                    Knob.BoostMinus => ("BoostMinus", "Max CPU Boost Clock Override(-)"),
                    _ => ("ThermalLimit", "Platform Thermal Throttle Limit"),
                };
                string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
                if (IsKeep(raw)) return TryCurrent(q, out target);
                if (q.Kind == SetupQuestionKind.String)
                {
                    note = $"{label} is a BIOS text field on this store (ASUS OCMR) - unlock-only, type the value in BIOS";
                    return false;
                }
                if (q.Kind == SetupQuestionKind.OneOf)
                {
                    // ASUS OCMR's 'Platform Thermal Throttle Limit' OneOf is the Manual/Auto sibling of the degC numeric.
                    if (knob.Value == Knob.ThermalLimit && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long mv, "Manual"))
                    {
                        target = new Am5Target(mv, true);
                        return true;
                    }
                    note = $"{label} applies to the Numeric field only ({q.Kind} here)";
                    return false;
                }
                long req;
                if (knob.Value == Knob.ThermalLimit)
                {
                    if (!TryNumberParam(raw, out req)) { note = $"ThermalLimit '{raw}' is not an integer"; return false; }
                    if (req < 40 || req > 115) { note = $"ThermalLimit {req} outside 40..115 degC - refused"; return false; }
                }
                else if (knob.Value is Knob.Ppt or Knob.Tdc or Knob.Edc or Knob.SocTdc or Knob.SocEdc)
                {
                    if (!TryPositiveNumber(raw, out req, out note)) return false;
                    bool amps = knob.Value is Knob.Tdc or Knob.Edc or Knob.SocTdc or Knob.SocEdc;
                    if (amps) req *= 1000;                                   // [mA] fields; parameter is amps
                    long ceiling = knob.Value == Knob.Ppt ? 500_000 : 500_000; // 500 W / 500 A sanity ceiling
                    if (req > ceiling) { note = $"{label} {req} is above the {ceiling} sanity ceiling - refused"; return false; }
                }
                else
                {
                    if (!TryNumberParam(raw, out req) || req < 0) { note = $"{label} '{raw}' is not a non-negative integer"; return false; }
                    if (knob.Value == Knob.BoostMinus && req > 1000) { note = "BoostMinus above 1000 MHz is not offered by the AOD field - refused"; return false; }
                }
                if (!TryFitNumeric(q, req, out long nv, out bool canRewrite, out note)) return false;
                target = new Am5Target(nv, canRewrite);
                return true;
            }
            default:
                return TryCurrent(q, out target);
        }
    }

    /// <summary>
    /// The AOD <c>Precision Boost Overdrive</c> menu selector (q0x9D, options Auto/Disable/Enabled/Advanced) gates the
    /// whole PBO form; it must be <c>Advanced</c> before any limit field takes effect. Set as a companion when a
    /// limit/scalar/boost/thermal value is written in Mode=Apply.
    /// </summary>
    protected override IEnumerable<(SetupQuestion Q, long Value)> CompanionTargets(
        UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!apply) yield break;
        bool writes = HasLimitNumber(parameters)
                      || !IsKeep(RecipeSetupHelpers.GetParam(parameters, "Scalar", "Keep"))
                      || !IsKeep(RecipeSetupHelpers.GetParam(parameters, "BoostPlus", "Keep"))
                      || !IsKeep(RecipeSetupHelpers.GetParam(parameters, "BoostMinus", "Keep"))
                      || !IsKeep(RecipeSetupHelpers.GetParam(parameters, "ThermalLimit", "Keep"));
        if (!writes) yield break;
        foreach (var q in Distinct(setup.AllQuestions.Where(x =>
                     x.Kind == SetupQuestionKind.OneOf
                     && CleanName(x).Equals("Precision Boost Overdrive", StringComparison.OrdinalIgnoreCase)
                     && x.Options.Any(o => o.Text.Trim().Equals("Advanced", StringComparison.OrdinalIgnoreCase)))))
        {
            var opt = q.Options.First(o => o.Text.Trim().Equals("Advanced", StringComparison.OrdinalIgnoreCase));
            yield return (q, opt.Value);
        }
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "AM5 PBO limits are menu ceilings only: AGESA/SMU still clamps PPT/TDC/EDC to the board VRM and the fused limits, and a 65 W-class board will not deliver a 230 W PPT whatever the field says.";
        yield return "PPT is in MILLIWATTS, TDC/EDC are in MILLIAMPS in firmware: PptMw=162000 is 162 W; TdcA=120 is written as 120000 mA. 0 is the Auto encoding on AM5 - the recipe refuses it instead of writing 'unlimited'.";
        yield return "PPT/TDC/EDC numerics carry AMD's 0xFFFFFFFF sentinel maximum, so in Mode=Apply they are exported as setup_var_cv runtime commands only (the ROM default is not rewritten). The 1X..10X scalar selector, boost override and thermal limit are rewritten.";
        yield return "The AOD Precision Boost Overdrive selector (Auto/Disable/Enabled/Advanced) is switched to Advanced only in Mode=Apply when a value is written; UnlockOnly leaves it Auto.";
        yield return "No AM5 board was flashed here: values are the user's responsibility, and a boost override above the silicon Fmax or a thermal limit below ~75 degC will throttle or fail to POST (cleared by CMOS).";
    }
}
