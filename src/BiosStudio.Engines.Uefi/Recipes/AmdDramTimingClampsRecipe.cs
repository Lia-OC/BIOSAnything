using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 DDR4 sub-timing menu unlock + optional tRFC / tFAW / tWTR_S / tWTR_L / Command Rate clamps
/// (research/recipe-specs-am4.md sec. 3.5).
/// <para>
/// Unlocks the DDR4 sub-timing sets that no other recipe touches: MSI Setup tCL/tRCDRD/tRCDWR/tRP/tRAS/tRC/tRCPAGE/
/// tRFC/tRFC1/tRFC2/tRFC4/tWR/tWTR_S/tWTR_L/tRRD_S/tRRD_L/tRTP/tFAW/tCWL/tCKE/Command Rate (148 copies on the
/// B450 TOMAHAWK), GB B550 Setup tCL..tRFC4 (72 copies), ASUS OCMR Strings (Trcdrd/Trcdwr/Tfaw/TwtrS/TwtrL/Trfc*/
/// DRAM CAS# Latency ...) and the CBS/AOD T*/t* duplicates; plus the companions Memory Overclock, DRAM Latency Enhance
/// and AORUS Memory Boost. <c>uefi.memory-training-unlock</c> only catches tRFC/Trfc of this set; Tvrefdq / ProcODT /
/// Gear Down Mode / RTT / CadBus stay with uefi.amd-agesa-memory-oc.
/// </para>
/// <para>
/// Default Mode=UnlockOnly. Mode=Apply is bench-grade: Trfc/Tfaw/TwtrS/TwtrL are written ONLY to Numeric questions
/// (ASUS Strings are skipped), clamped to the IFR min/max and aligned to the IFR step; CommandRate is written only
/// to OneOf selectors that offer the label (Auto / 1T / 2T / Gear Down Mode) - the bare 0..2 Numeric copies are
/// skipped. tRFC2/tRFC4 are never written from Trfc (they derive from tRFC in training). A wrong value can stop
/// the board from POSTing - clear CMOS recovers.
/// </para>
/// </summary>
public sealed class AmdDramTimingClampsRecipe : Am4RecipeBase
{
    private static readonly Regex TimingPattern = new(
        @"^(t(CL|RCDRD|RCDWR|RP|RAS|RC|RCPAGE|RFC|RFC1|RFC2|RFC4|WR|WTR_S|WTR_L|RRD_S|RRD_L|RTP|FAW|CWL|CKE|RDRDSC_L|RDRDSC|RDRDSD|RDRDDD|WRWRSC_L|WRWRSC|WRWRSD|WRWRDD)" +
        @"|T(CL|RCDRD|RCDWR|RFC|RFC2|RFC4|FAW|WR|RTP|CWL|CKE)|Trcdrd|Trcdwr|Trfc|Trfc2|Trfc4|Tfaw|TwtrS|TwtrL|Trtp|Tcwl|Tcke" +
        @"|Command Rate|DRAM Command Rate|DRAM COMMAND Mode|DRAM CAS# Latency|DRAM RAS# to CAS# Delay|DRAM RAS# PRE Time" +
        @"|DRAM RAS# ACT Time|DRAM Row Cycle Time|DRAM READ to PRE Time|DRAM RAS# to RAS# Delay|DRAM RAS# to RAS# Delay L" +
        @"|DRAM WRITE to READ Delay|DRAM RAS# to CAS# Read Delay|DRAM RAS# to CAS# Write Delay)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CompanionPattern = new(
        @"^(Memory Overclock|DRAM Latency Enhance|AORUS Memory Boost)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-dram-timing-clamps";
    public override string Name => "AM4 DDR4 sub-timing menu unlock (+ optional tRFC/tFAW/tWTR/Command Rate clamps)";
    public override string Description =>
        "Unlocks the hidden AM4 DDR4 sub-timing controls (tCL, tRCDRD, tRCDWR, tRP, tRAS, tRC, tRCPAGE, tRFC/tRFC1/2/4, tWR, " +
        "tWTR_S/L, tRRD_S/L, tRTP, tFAW, tCWL, tCKE, tRDRDSC*/tRDRDSD/tRDRDDD/tWRWRSC*/tWRWRSD/tWRWRDD, Command Rate, " +
        "DRAM CAS# Latency / RAS# ... Strings) plus Memory Overclock / DRAM Latency Enhance / AORUS Memory Boost. " +
        "Mode=Apply (bench-grade, off by default) clamps Trfc/Tfaw/TwtrS/TwtrL on Numeric copies only (0..IFR max, step-aligned; " +
        "ASUS Strings skipped, tRFC2/tRFC4 left alone) and sets CommandRate=Auto|1T|2T|GearDown on OneOf command-rate " +
        "selectors only. Default Mode=UnlockOnly: unhide + runtime commands, defaults untouched. Overlaps " +
        "uefi.memory-training-unlock only on tRFC/Trfc; does not touch Tvrefdq/ProcODT/Gear Down/RTT.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the timing controls and exports runtime commands; Apply also rewrites the Numeric tRFC/tFAW/tWTR_S/tWTR_L defaults and the Command Rate selector."),
        new("Trfc", "tRFC (cycles)", "Keep", null, "Applied to Numeric 'tRFC' / 'tRFC1' / 'Trfc' copies (clamped 0..IFR max, step-aligned). tRFC2/tRFC4 are not written."),
        new("Tfaw", "tFAW (cycles)", "Keep", null, "Applied to Numeric 'tFAW' / 'Tfaw' copies."),
        new("TwtrS", "tWTR_S (cycles)", "Keep", null, "Applied to Numeric 'tWTR_S' / 'TwtrS' copies."),
        new("TwtrL", "tWTR_L (cycles)", "Keep", null, "Applied to Numeric 'tWTR_L' / 'TwtrL' copies."),
        new("CommandRate", "Command Rate", "Keep", ["Keep", "Auto", "1T", "2T", "GearDown"],
            "Applied to OneOf 'Command Rate' selectors that offer the label (Auto=0xFF, 1T=0x0, 2T=0x1, Gear Down Mode=0x2 on MSI); bare Numeric 0..2 copies are skipped."),
    ];

    protected override Regex TargetPattern => TimingPattern;
    protected override string TargetLabel => "AM4 DDR4 timing";
    protected override bool IncludeStrings => true;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Trfc={RecipeSetupHelpers.GetParam(p, "Trfc", "Keep")}, Tfaw={RecipeSetupHelpers.GetParam(p, "Tfaw", "Keep")}, " +
        $"TwtrS={RecipeSetupHelpers.GetParam(p, "TwtrS", "Keep")}, TwtrL={RecipeSetupHelpers.GetParam(p, "TwtrL", "Keep")}, CommandRate={RecipeSetupHelpers.GetParam(p, "CommandRate", "Keep")}";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        (TimingPattern.IsMatch(CleanName(q)) && base.MatchesQuestion(q))
        || (CompanionPattern.IsMatch(CleanName(q)) && CompanionAllowed(q));

    private static bool CompanionAllowed(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.OneOf ? HasVarStore(q) && q.Options.Count > 0
        : q.Kind is SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric && HasVarStore(q);

    private enum Knob { Trfc, Tfaw, TwtrS, TwtrL, CommandRate, Other }

    private static Knob Classify(string n)
    {
        if (n.Equals("tRFC", StringComparison.OrdinalIgnoreCase)
            || n.Equals("tRFC1", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Trfc", StringComparison.OrdinalIgnoreCase)) return Knob.Trfc;
        if (n.Equals("tFAW", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Tfaw", StringComparison.OrdinalIgnoreCase)) return Knob.Tfaw;
        if (n.Equals("tWTR_S", StringComparison.OrdinalIgnoreCase)
            || n.Equals("TwtrS", StringComparison.OrdinalIgnoreCase)) return Knob.TwtrS;
        if (n.Equals("tWTR_L", StringComparison.OrdinalIgnoreCase)
            || n.Equals("TwtrL", StringComparison.OrdinalIgnoreCase)) return Knob.TwtrL;
        if (n.Equals("Command Rate", StringComparison.OrdinalIgnoreCase)
            || n.Equals("DRAM Command Rate", StringComparison.OrdinalIgnoreCase)
            || n.Equals("DRAM COMMAND Mode", StringComparison.OrdinalIgnoreCase)) return Knob.CommandRate;
        return Knob.Other;
    }

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        if (CompanionPattern.IsMatch(n))
        {
            note = "companion menu switch - unlock only";
            return false;
        }
        if (q.Kind == SetupQuestionKind.String)
        {
            note = "BIOS text field (ASUS OCMR) - unlock-only, type the timing in BIOS";
            return false;
        }

        Knob knob = Classify(n);
        if (knob == Knob.CommandRate)
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "CommandRate", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            if (q.Kind != SetupQuestionKind.OneOf)
            {
                note = "CommandRate applies to the OneOf command-rate selectors only (bare 0..2 Numeric copies are skipped)";
                return false;
            }
            string[] labels = raw.ToUpperInvariant() switch
            {
                "AUTO" => ["Auto"],
                "1T" => ["1T"],
                "2T" => ["2T"],
                "GEARDOWN" or "GEAR DOWN" or "GEAR DOWN MODE" => ["Gear Down Mode", "GearDown", "Gear Down"],
                _ => [],
            };
            if (labels.Length == 0)
            {
                note = $"CommandRate '{raw}' must be Keep, Auto, 1T, 2T or GearDown";
                return false;
            }
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long cv, labels))
            {
                target = new Am4Target(cv, true);
                return true;
            }
            note = $"no '{labels[0]}' option on this selector";
            return false;
        }
        if (knob == Knob.Other) return TryCurrent(q, out target);

        (string key, string label) = knob switch
        {
            Knob.Trfc => ("Trfc", "tRFC"),
            Knob.Tfaw => ("Tfaw", "tFAW"),
            Knob.TwtrS => ("TwtrS", "tWTR_S"),
            _ => ("TwtrL", "tWTR_L"),
        };
        string val = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
        if (IsKeep(val)) return TryCurrent(q, out target);
        if (q.Kind != SetupQuestionKind.Numeric)
        {
            note = $"{label} applies to Numeric timing fields only ({q.Kind} here)";
            return false;
        }
        if (!TryNumberParam(val, out long req))
        {
            note = $"{key} '{val}' is not an integer";
            return false;
        }
        if (!TryFitNumeric(q, req, out long fitted, out bool canDefault, out note)) return false;
        target = new Am4Target(fitted, canDefault);
        return true;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Mode=Apply is bench-grade: a wrong tRFC/tFAW/tWTR_S/tWTR_L value can stop the board from POSTing (clear CMOS to recover). The default Mode=UnlockOnly never rewrites defaults; no auto-tightening.";
        yield return "Each Numeric is clamped to the IFR min/max and aligned to the IFR step; ASUS OCMR timing Strings (Trcdrd/TwtrS/TwtrL/Tfaw/Trfc... / DRAM CAS# Latency) are unlock-only - enter the timing in BIOS.";
        yield return "tRFC2 / tRFC4 (and Trfc2 / Trfc4) are never written from Trfc: they derive from tRFC during memory training. Trfc applies to tRFC / tRFC1 / Trfc only.";
        yield return "Overlaps uefi.memory-training-unlock on tRFC/Trfc only and uefi.amd-agesa-memory-oc on nothing (Tvrefdq/ProcODT/Gear Down Mode/RTT/CadBus stay there).";
        yield return "Values are the user's responsibility; no AM4 board was flashed here.";
    }
}
