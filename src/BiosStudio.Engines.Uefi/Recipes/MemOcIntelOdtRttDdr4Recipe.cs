using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R6 — Intel DDR4 ODT / RTT presets (research/memory-oc-recipe-pack-2026-12-28.md §3 R6): the DDR4 twin of
/// <c>uefi.intel-odt-rtt-ddr5</c>, acting on the six <c>ODT RTT NOM/PARK/WR (CHA)/(CHB)</c> OneOfs in ASUS
/// "Skew Control" (OCMR_SETTINGS) plus the <c>Max RTT_WR</c> ohm selector.
/// <para>
/// Labels: "34/40/48/60/80/120/240 DRAM Clock" (NOM/PARK) and "0/80/120/240/255 DRAM Clock" (WR); values are resolved
/// by option TEXT, never by index (ASUS numbers NOM/PARK Auto=0, 0=1, 34=2, 40=3, 48=4, 60=5, 80=6, 120=7, 240=8 and
/// WR Auto=0, 0=1, 80=2, 120=3, 240=4, 255=5). A request the list does not offer is skipped with a note, not clamped.
/// </para>
/// <para>
/// Presets are the corpus's DDR4 triplets in Wr-Nom-Park order: Wr80Nom34Park48 = 80/34/48, Wr80Nom40Park48 = 80/40/48, Auto =
/// reset every selector. <c>Max RTT_WR</c> (Memory Training Algorithms, GrayedOut, ODT Off / 120 Ohms) is unlocked but
/// never written and <c>RttWr</c> is NOT mapped onto it (different semantics: a max cap, 120 Ω only). Z690/Z790/Z890
/// have no (CHA)/(CHB) selectors - they use <c>uefi.intel-odt-rtt-ddr5</c>. Default Mode=UnlockOnly.
/// </para>
/// </summary>
public sealed class MemOcIntelOdtRttDdr4Recipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(ODT RTT (NOM|PARK|WR) \(CH[AB]\)|Max RTT_WR)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> RttWrValues = ["Keep", "Auto", "0", "80", "120", "240", "255"];
    private static readonly IReadOnlyList<string> RttValues = ["Keep", "Auto", "0", "34", "40", "48", "60", "80", "120", "240"];

    public override string Id => "uefi.intel-odt-rtt-ddr4";
    public override string Name => "Intel DDR4 ODT / RTT impedance preset (Skew Control CHA/CHB)";
    public override string Description =>
        "Sets the ASUS DDR4 ODT/RTT impedance selectors in Skew Control (OCMR_SETTINGS): ODT RTT WR / NOM / PARK (CHA) " +
        "and (CHB) - the DDR4 twin of uefi.intel-odt-rtt-ddr5, which does not apply to DDR4 boards. Presets in " +
        "Wr-Nom-Park order: Wr80Nom34Park48 = 80/34/48 ohm, Wr80Nom40Park48 = 80/40/48 ohm, Auto = reset every selector to Auto; " +
        "per-knob RttWr (0/80/120/240/255), RttNom and RttPark (0/34/40/48/60/80/120/240) override the preset. Values " +
        "resolve by option text ('34 DRAM Clock', '80 DRAM Clock', '255 DRAM Clock', Auto) - never by index, because " +
        "ASUS encodes NOM/PARK and WR differently per question; a request the selector does not offer is skipped with " +
        "a note. Max RTT_WR (ODT Off / 120 Ohms max cap) is unlocked but never written and RttWr is not mapped onto it. " +
        "Z690/Z790/Z890 (DDR5) have no (CHA)/(CHB) selectors - use uefi.intel-odt-rtt-ddr5. UnlockOnly (default) " +
        "exports runtime commands; Apply rewrites defaults. RTT from another board is a coin flip: sweep it.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the selectors and exports runtime commands for the requested ohms; Apply also writes them into the Optimal/Failsafe defaults."),
        new("Preset", "Impedance preset", "Keep", ["Keep", "Wr80Nom34Park48", "Wr80Nom40Park48", "Auto"],
            "Wr80Nom34Park48 = Wr 80 / Nom 34 / Park 48 ohm; Wr80Nom40Park48 = Wr 80 / Nom 40 / Park 48 ohm; Auto = reset every matched selector to Auto."),
        new("RttWr", "RTT_WR (ohm)", "Keep", RttWrValues,
            "Overrides Preset for ODT RTT WR (CHA/CHB): 0 (ODT off) / 80 / 120 / 240 / 255 DRAM Clock, or Auto."),
        new("RttNom", "RTT_NOM (ohm)", "Keep", RttValues,
            "Overrides Preset for ODT RTT NOM (CHA/CHB): 0 (ODT off) / 34 / 40 / 48 / 60 / 80 / 120 / 240 DRAM Clock, or Auto."),
        new("RttPark", "RTT_PARK (ohm)", "Keep", RttValues,
            "Overrides Preset for ODT RTT PARK (CHA/CHB): 0 (ODT off) / 34 / 40 / 48 / 60 / 80 / 120 / 240 DRAM Clock, or Auto."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel DDR4 ODT/RTT selector";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsIntelDesktop(image, setup);
    protected override string PlatformRejectReason =>
        "Intel DDR4 (Z390/Z490/Z590) ODT selectors only: requires the ODT RTT NOM/PARK/WR (CHA)/(CHB) OneOfs - Z690/Z790/Z890 DDR5 boards have none (use uefi.intel-odt-rtt-ddr5), AMD/HEDT/laptops are excluded.";

    protected override string? RejectMatches(IReadOnlyList<SetupQuestion> matches)
    {
        int channels = matches.Count(q => q.Kind == SetupQuestionKind.OneOf && KnobKey(Clean(q)) is "RttWr" or "RttNom" or "RttPark");
        return channels >= 2 ? null : "Requires at least two of the six ODT RTT NOM/PARK/WR (CHA)/(CHB) selectors - a stray Max RTT_WR alone is not enough.";
    }

    protected override string KnobKey(string n) => n.ToLowerInvariant() switch
    {
        "odt rtt wr (cha)" or "odt rtt wr (chb)" => "RttWr",
        "odt rtt nom (cha)" or "odt rtt nom (chb)" => "RttNom",
        "odt rtt park (cha)" or "odt rtt park (chb)" => "RttPark",
        "max rtt_wr" => "Max RTT_WR",
        _ => n,
    };

    private static int? PresetOhms(string preset, string knob) => preset.Trim().ToLowerInvariant() switch
    {
        "wr80nom34park48" => knob switch { "RttWr" => 80, "RttNom" => 34, "RttPark" => 48, _ => null },
        "wr80nom40park48" => knob switch { "RttWr" => 80, "RttNom" => 40, "RttPark" => 48, _ => null },
        _ => null,
    };

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);
        if (knob == "Max RTT_WR")
        {
            note = "2-option max RTT_WR cap (ODT Off / 120 Ohms) - unlocked only, never written by a preset";
            return false;
        }

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep").Trim();
        string raw = RecipeSetupHelpers.GetParam(parameters, knob, "Keep");

        if (preset.Equals("Auto", StringComparison.OrdinalIgnoreCase) && IsKeep(raw))
        {
            if (!MemOcGates.TryExactLabel(q, "Auto", out long av)) { note = "this selector offers no Auto option"; return false; }
            target = new MemOcTarget(av, true, "Auto");
            return true;
        }

        if (!IsKeep(raw))
        {
            if (raw.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                if (!MemOcGates.TryExactLabel(q, "Auto", out long av)) { note = "this selector offers no Auto option"; return false; }
                target = new MemOcTarget(av, true, "Auto");
                return true;
            }
            if (!TryDoubleParam(raw, out double ohms))
            {
                note = $"{knob} '{raw}' is not an ohm value";
                return false;
            }
            if (!MemOcGates.TryResolveLeadingOhm(q, ohms, out long v))
            {
                note = $"{knob}={raw}: this selector offers no {raw} DRAM Clock option - skipped, not clamped";
                return false;
            }
            target = new MemOcTarget(v, true, $"{raw.Trim()} DRAM Clock");
            return true;
        }

        int? presetOhms = PresetOhms(preset, knob);
        if (presetOhms is { } po)
        {
            if (!MemOcGates.TryResolveLeadingOhm(q, po, out long v))
            {
                note = $"Preset {preset}: this selector offers no {po} DRAM Clock option";
                return false;
            }
            target = new MemOcTarget(v, true, $"{po.ToString(CultureInfo.InvariantCulture)} DRAM Clock");
            return true;
        }

        if (!IsKeep(preset))
        {
            note = $"Preset '{preset}' must be Keep, Wr80Nom34Park48, Wr80Nom40Park48 or Auto";
            return false;
        }

        return TryCurrent(q, out target);
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep")}, RttWr={RecipeSetupHelpers.GetParam(parameters, "RttWr", "Keep")}, " +
        $"RttNom={RecipeSetupHelpers.GetParam(parameters, "RttNom", "Keep")}, RttPark={RecipeSetupHelpers.GetParam(parameters, "RttPark", "Keep")}";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "DDR4 RTT values exist only in the set the selectors offer: WR 0/80/120/240/255, NOM/PARK 0/34/40/48/60/80/120/240 DRAM Clock. A request the selector does not offer (e.g. RttWr=40) is skipped with a note, never clamped.";
        yield return "Values resolve by option text, never by index: ASUS numbers NOM/PARK Auto=0, 0=1, 34=2, 40=3, 48=4, 60=5, 80=6, 120=7, 240=8 and WR Auto=0, 0=1, 80=2, 120=3, 240=4, 255=5.";
        yield return "Do not assume Wr >= Park >= Nom, and RTT values copied from another board are a coin flip - sweep them (drop 0, rank by memory stress-test errors) at the VDIMM you actually run: 1.45 V+ interacts with ODT.";
        yield return "Max RTT_WR (Memory Training Algorithms, ODT Off / 120 Ohms) is a max cap: unlocked but never written by the presets, and RttWr is not mapped onto it.";
        yield return "Z690/Z790/Z890 (DDR5) have no (CHA)/(CHB) selectors - uefi.intel-odt-rtt-ddr5 owns those. Preset=Auto resets every matched selector; Mode=UnlockOnly (default) leaves ROM defaults untouched.";
    }
}
