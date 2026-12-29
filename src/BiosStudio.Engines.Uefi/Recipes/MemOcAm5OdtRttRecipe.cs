using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R3 — AM5 ProcODT + DRAM RTT presets (research/memory-oc-recipe-pack-2026-12-28.md §3 R3). The community's #1
/// memory-OC lever: <c>uefi.amd-agesa-memory-oc</c> only unlocks these, this recipe sets the value.
/// <para>
/// Scoped set (43 controls / 17 names on the B850M TUF, 38 on X870E Taichi / B650M PROJECT ZERO):
/// <c>Dram ODT impedance RTT_NOM_RD / RTT_NOM_WR / RTT_WR / RTT_PARK / DQS_RTT_PARK</c> (5 AGESA family stores each),
/// <c>Processor ODT impedance</c>, <c>CA/CK/CS ODT GroupA/B</c> (AmdSetupRPL + OCMR) and the ASUS OCMR twins
/// <c>Rtt Nom Rd / Nom Wr / Wr / Park / Park Dqs</c>. Deliberately NOT matched: the per-P-state / per-rank copies
/// (<c>… P0..P3</c>, <c>Rtt … P0 R0..R3</c>), <c>Processor CA/CK/CS/DQS ODT impedance</c>, <c>Processor ODT impedance
/// PU/PD</c>, <c>Processor ODT P state mode</c> (106 names / 190 questions on the TUF if left unanchored).
/// </para>
/// <para>
/// Values resolve by option TEXT only: RZQ-parenthesis labels ("RZQ (240)", "RZQ/2 (120)", "RZQ/0.5 (480)"), the
/// "NN ohm / NN.N ohm" prefix on <c>Processor ODT impedance</c>, and the Auto / RTT_OFF labels — never by raw value
/// (ASUS Auto=0, ASRock Auto=255, RTT encodings differ per vendor). No "magic triplet" preset is shipped: the corpus
/// is explicit that an RTT set from another board is a coin flip, so the recipe ships per-knob ohm parameters and the
/// sweep procedure in its warnings. Preset=Auto resets every matched knob to Auto (recovery path).
/// </para>
/// </summary>
public sealed class MemOcAm5OdtRttRecipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Dram ODT impedance (RTT_(NOM_RD|NOM_WR|WR|PARK)|DQS_RTT_PARK)|Processor ODT impedance" +
        @"|(CA|CK|CS) ODT Group[AB]|Rtt (Nom Rd|Nom Wr|Park|Park Dqs|Wr))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> RttOhms = ["Keep", "Auto", "RTT_OFF", "240", "120", "80", "60", "48", "40", "34"];
    private static readonly IReadOnlyList<string> GroupOhms = ["Keep", "Auto", "RTT_OFF", "480", "240", "120", "80", "60", "48", "40", "34"];

    public override string Id => "uefi.amd-am5-odt-rtt";
    public override string Name => "AMD AM5 ODT / RTT impedance preset (ProcODT + DRAM RTT NOM/WR/PARK/DQS)";
    public override string Description =>
        "Sets the AMD AM5 (Zen 4/5) DDR5 impedance knobs that uefi.amd-agesa-memory-oc only unlocks: ProcOdt " +
        "(Processor ODT impedance: 40/43.6/48/53.3/60 ohm or Auto) and the DRAM RTT selectors RttNomRd, RttNomWr, " +
        "RttWr, RttPark, RttParkDqs (Auto / RTT_OFF / 240 / 120 / 80 / 60 / 48 / 40 / 34 ohm) across every AGESA family " +
        "store (AmdSetupPHX/STXKRK + AodSetupStx/Rpl/Phx), the ASUS OCMR twins (Rtt Nom Rd / Nom Wr / Wr / Park / Park " +
        "Dqs) and the optional CA/CK/CS ODT GroupA/B selectors. Values resolve by option text (RZQ (240) / RZQ/2 (120) " +
        "/ RZQ/0.5 (480) parenthesis labels, NN ohm prefix, Auto / RTT_OFF) - never by raw value. Per-P-state and " +
        "per-rank RTT copies, Processor CA/CK/CS/DQS ODT impedance and the pull-up/down knobs are deliberately not " +
        "matched. Preset=Auto resets every matched knob to Auto. No 'optimal triplet' preset: sweep ProcODT 40/48 ohm " +
        "first, then one RTT at a time with RMT (Rank Margin Tool) and a timing-reader tool. UnlockOnly (default) exports runtime commands; Apply " +
        "rewrites defaults. A wrong RTT usually fails to POST (clear CMOS) but can also pass POST and error under load.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the selectors and exports runtime commands for the requested ohms; Apply also writes them into the Optimal/Failsafe defaults."),
        new("Preset", "Reset preset", "Keep", ["Keep", "Auto"],
            "Auto = reset every matched knob to its Auto label (recovery path). Keep = per-knob parameters below."),
        new("ProcOdt", "ProcODT (ohm)", "Keep", ["Keep", "Auto", "40", "48", "43.6", "53.3", "60"],
            "Processor ODT impedance: community band 40-48 ohm; 43.6 / 53.3 / 60 only if the board offers the label (it is matched by the NN ohm text)."),
        new("RttNomRd", "RTT_NOM_RD (ohm)", "Keep", RttOhms, "Dram ODT impedance RTT_NOM_RD / Rtt Nom Rd: mapped to the RZQ label of that ohm value."),
        new("RttNomWr", "RTT_NOM_WR (ohm)", "Keep", RttOhms, "Dram ODT impedance RTT_NOM_WR / Rtt Nom Wr."),
        new("RttWr", "RTT_WR (ohm)", "Keep", RttOhms, "Dram ODT impedance RTT_WR / Rtt Wr."),
        new("RttPark", "RTT_PARK (ohm)", "Keep", RttOhms, "Dram ODT impedance RTT_PARK / Rtt Park."),
        new("RttParkDqs", "DQS_RTT_PARK (ohm)", "Keep", RttOhms, "Dram ODT impedance DQS_RTT_PARK / Rtt Park Dqs."),
        new("CaOdtGroupA", "CA ODT GroupA (ohm)", "Keep", GroupOhms, "Optional: CA ODT GroupA (RZQ/0.5 (480) .. RZQ/6 (40)), off by default."),
        new("CaOdtGroupB", "CA ODT GroupB (ohm)", "Keep", GroupOhms, "Optional: CA ODT GroupB, off by default."),
        new("CkOdtGroupA", "CK ODT GroupA (ohm)", "Keep", GroupOhms, "Optional: CK ODT GroupA, off by default."),
        new("CkOdtGroupB", "CK ODT GroupB (ohm)", "Keep", GroupOhms, "Optional: CK ODT GroupB, off by default."),
        new("CsOdtGroupA", "CS ODT GroupA (ohm)", "Keep", GroupOhms, "Optional: CS ODT GroupA, off by default."),
        new("CsOdtGroupB", "CS ODT GroupB (ohm)", "Keep", GroupOhms, "Optional: CS ODT GroupB, off by default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 ODT/RTT impedance";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsAm5(image, setup);
    protected override string PlatformRejectReason => MemOcGates.Am5RejectReason;

    protected override string KnobKey(string n) => n.ToLowerInvariant() switch
    {
        "dram odt impedance rtt_nom_rd" or "rtt nom rd" => "RttNomRd",
        "dram odt impedance rtt_nom_wr" or "rtt nom wr" => "RttNomWr",
        "dram odt impedance rtt_wr" or "rtt wr" => "RttWr",
        "dram odt impedance rtt_park" or "rtt park" => "RttPark",
        "dram odt impedance dqs_rtt_park" or "rtt park dqs" => "RttParkDqs",
        "processor odt impedance" => "ProcOdt",
        "ca odt groupa" => "CaOdtGroupA",
        "ca odt groupb" => "CaOdtGroupB",
        "ck odt groupa" => "CkOdtGroupA",
        "ck odt groupb" => "CkOdtGroupB",
        "cs odt groupa" => "CsOdtGroupA",
        "cs odt groupb" => "CsOdtGroupB",
        _ => n,
    };

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);
        bool isProcOdt = knob.Equals("ProcOdt", StringComparison.OrdinalIgnoreCase);
        string key = knob;

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep");
        if (preset.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!MemOcGates.TryExactLabel(q, "Auto", out long av)) { note = "this selector offers no Auto option"; return false; }
            target = new MemOcTarget(av, true, "Auto");
            return true;
        }
        if (!IsKeep(preset))
        {
            note = $"Preset '{preset}' must be Keep or Auto";
            return false;
        }

        string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
        if (IsKeep(raw)) return TryCurrent(q, out target);          // unlock only; runtime command for the current default

        if (raw.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!MemOcGates.TryExactLabel(q, "Auto", out long av)) { note = "this selector offers no Auto option"; return false; }
            target = new MemOcTarget(av, true, "Auto");
            return true;
        }
        if (raw.Trim().Equals("RTT_OFF", StringComparison.OrdinalIgnoreCase))
        {
            if (!MemOcGates.TryLabelOrPrefix(q, "RTT_OFF", out long ov)) { note = "this selector offers no RTT_OFF option"; return false; }
            target = new MemOcTarget(ov, true, "RTT_OFF");
            return true;
        }
        if (!TryDoubleParam(raw, out double ohms))
        {
            note = $"{key} '{raw}' is not an ohm value";
            return false;
        }

        bool found = isProcOdt
            ? MemOcGates.TryResolveLeadingOhm(q, ohms, out long val)    // "40 ohm" / "43.6 ohm"
            : MemOcGates.TryResolveParenOhm(q, ohms, out val);          // "RZQ/2 (120)" / "RZQ/0.5 (480)"
        if (!found)
        {
            note = $"this board offers no {ohms.ToString(System.Globalization.CultureInfo.InvariantCulture)} ohm label on this selector - skipped, not clamped";
            return false;
        }
        target = new MemOcTarget(val, true, $"{ohms.ToString(System.Globalization.CultureInfo.InvariantCulture)} ohm");
        return true;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode)
    {
        var parts = new List<string> { $"Mode={mode}" };
        foreach (string key in new[] { "Preset", "ProcOdt", "RttNomRd", "RttNomWr", "RttWr", "RttPark", "RttParkDqs",
                     "CaOdtGroupA", "CaOdtGroupB", "CkOdtGroupA", "CkOdtGroupB", "CsOdtGroupA", "CsOdtGroupB" })
        {
            string v = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
            if (!IsKeep(v)) parts.Add($"{key}={v}");
        }
        return string.Join(", ", parts);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Sweep procedure, not a magic triplet: start with ProcODT 40 or 48 ohm, then change NOM_RD / NOM_WR / WR / PARK one at a time with RMT (Rank Margin Tool) and a timing-reader tool. Do not assume Wr >= Park >= Nom, and do not copy an RTT triplet from another board - it is a coin flip.";
        yield return "Not matched on purpose: per-P-state copies (RTT ... P0..P3, Rtt ... P0 R0..R3), Processor CA/CK/CS/DQS ODT impedance, the Processor ODT impedance PU/PD pair and Processor ODT P state mode. Processor ODT impedance (the AOD scalar) is a different knob from the per-P-state table.";
        yield return "MSI AM5 decorates the prompt names (Dram ODT impedance RTT_NOM_RD\\x1b{p200#...); the normaliser is what gets all six copies per knob there. ASUS OCMR Rtt Nom Rd / Nom Wr / Wr / Park / Park Dqs are the same knobs as the AOD copies - both are written so the visible page and AGESA agree.";
        yield return "A wrong RTT usually fails to POST (clear CMOS recovers) rather than corrupting data, but it can also pass POST and error under load. Preset=Auto resets every matched knob to Auto.";
        yield return "Unlock is already available via uefi.amd-agesa-memory-oc - this recipe sets the value. Mode=UnlockOnly (default) leaves ROM defaults untouched.";
    }
}
