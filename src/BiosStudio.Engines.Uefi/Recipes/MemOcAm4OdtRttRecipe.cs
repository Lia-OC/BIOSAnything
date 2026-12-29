using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R7 — AM4 ProcODT + RTT value preset (research/memory-oc-recipe-pack-2026-12-28.md §3 R7): sets (not just unlocks)
/// <c>ProcODT</c>, <c>RttNom</c>, <c>RttWr</c>, <c>RttPark</c> and the ASUS OCMR <c>ODT RTT NOM / PARK / WR</c>
/// selectors across both AM4 alphabets.
/// <para>
/// Anchors on the B450-PLUS / C8H (23 / 19 controls): <c>ProcODT</c> ×5 (AmdSetup ×3, AOD_SETUP, OCMR), <c>RttNom</c> /
/// <c>RttWr</c> / <c>RttPark</c> ×5 each (AmdSetup ×3, AOD_SETUP, OCMR) and the OCMR <c>ODT RTT NOM / PARK / WR</c>
/// selectors. <c>Processor ODT impedance</c> is in the pattern for boards that expose the AM5 spelling.
/// </para>
/// <para>
/// Two alphabets, one ohm table: OCMR labels "NN ohms / NN.N ohms" (34.3 → 34) and "Disabled" / "HI-Z", AOD labels
/// "RZQ/n" (RZQ = 240 Ω: RZQ/4 = 60, /5 = 48, /6 = 40, /7 = 34, /3 = 80, /2 = 120, /1 = 240) plus "Rtt_Nom Disable" /
/// "Dynamic ODT Off" / "Hi-Z". Resolution is by label text built from the ohm number, never by value (AOD RZQ/4 = 1,
/// OCMR 60 ohms = 2, Disabled = 1). <c>ProcODT</c> Auto is 255 and 0 is "High Impedance" - Auto is resolved by label only.
/// Default Mode=UnlockOnly; Preset=Auto resets every matched knob.
/// </para>
/// </summary>
public sealed class MemOcAm4OdtRttRecipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(ODT RTT (NOM|PARK|WR)|ProcODT|RttNom|RttWr|RttPark|Processor ODT impedance)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> RzqOhms = ["Keep", "Auto", "34", "40", "48", "60", "80", "120", "240"];
    private static readonly IReadOnlyList<string> ProcOdtOhms = ["Keep", "Auto", "40", "48", "60", "68.6"];

    public override string Id => "uefi.amd-am4-odt-rtt";
    public override string Name => "AMD AM4 ODT / RTT impedance preset (ProcODT + RttNom/Wr/Park, OCMR + AOD)";
    public override string Description =>
        "Sets the AMD AM4 (B350-X570) impedance knobs that uefi.amd-agesa-memory-oc only unlocks: ProcOdt (ProcODT / " +
        "Processor ODT impedance: 40 / 48 / 60 / 68.6 ohm or Auto; AM4 band 28-40 ohm on Zen 2/3, 40-68.6 on Zen 1/2) " +
        "and RttNom / RttWr / RttPark (34 / 40 / 48 / 60 / 80 / 120 / 240 ohm, or Auto) across the AmdSetup, AOD_SETUP and " +
        "ASUS OCMR copies (ProcODT x5, RTT x5 each on the B450-PLUS / C8H) plus the OCMR ODT RTT NOM / PARK / WR " +
        "selectors. Two alphabets, one ohm table: OCMR '34.3 ohms' / '60 ohms' / '80 ohms' / Disabled / HI-Z and AOD " +
        "'RZQ/4' (= 60) .. 'RZQ/1' (= 240) / Rtt_Nom Disable / Dynamic ODT Off - resolved by label text, never by value. " +
        "Preset=Auto resets every matched selector. Does not touch CAD bus, Tvrefdq, DQ drive strength or DDR4 timings; " +
        "AM5 uses uefi.amd-am5-odt-rtt. UnlockOnly (default) exports runtime commands; Apply rewrites defaults.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the selectors and exports runtime commands for the requested ohms; Apply also writes them into the Optimal/Failsafe defaults."),
        new("Preset", "Reset preset", "Keep", ["Keep", "Auto"],
            "Auto = reset every matched selector to its Auto label (recovery path). Keep = per-knob parameters below."),
        new("ProcOdt", "ProcODT (ohm)", "Keep", ProcOdtOhms,
            "ProcODT / Processor ODT impedance: 28-40 ohm on Zen 2/3, 40-68.6 ohm on Zen 1/2; > 60 ohm only for weak memory controllers (Micron). Auto is 255 on AM4 and 0 is High Impedance."),
        new("RttNom", "RttNom (ohm)", "Keep", RzqOhms, "RttNom / ODT RTT NOM: RZQ family ohms (34 = RZQ/7 .. 240 = RZQ/1; OCMR '34.3 ohms' resolves for 34)."),
        new("RttWr", "RttWr (ohm)", "Keep", RzqOhms, "RttWr / ODT RTT WR: the AM4 WR alphabet offers 80 / 120 / 240 ohm only - other requests are skipped with a note."),
        new("RttPark", "RttPark (ohm)", "Keep", RzqOhms, "RttPark / ODT RTT PARK: RZQ family ohms."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 ODT/RTT impedance";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsAm4(image, setup);
    protected override string PlatformRejectReason => MemOcGates.Am4RejectReason;

    protected override string KnobKey(string n) => n.ToLowerInvariant() switch
    {
        "odt rtt nom" or "rttnom" => "RttNom",
        "odt rtt wr" or "rttwr" => "RttWr",
        "odt rtt park" or "rttpark" => "RttPark",
        "procodt" or "processor odt impedance" => "ProcOdt",
        _ => n,
    };

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep").Trim();

        if (preset.Equals("Auto", StringComparison.OrdinalIgnoreCase))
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

        string raw = RecipeSetupHelpers.GetParam(parameters, knob, "Keep");
        if (IsKeep(raw)) return TryCurrent(q, out target);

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

        bool isProcOdt = knob.Equals("ProcOdt", StringComparison.OrdinalIgnoreCase);
        bool found = isProcOdt
            ? MemOcGates.TryResolveLeadingOhm(q, ohms, out long val)                                           // "40 ohm" / "68.6 ohm"
            : MemOcGates.TryResolveLeadingOhm(q, ohms, out val) || MemOcGates.TryResolveRzqToken(q, ohms, out val); // "60 ohms" | "RZQ/4"
        if (!found)
        {
            note = $"{knob}={raw.Trim()}: this selector offers no {raw.Trim()} ohm label (OCMR 'NN ohms' / AOD 'RZQ/n' alphabets) - skipped, not clamped";
            return false;
        }
        target = new MemOcTarget(val, true, $"{ohms.ToString(CultureInfo.InvariantCulture)} ohm");
        return true;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep")}, ProcOdt={RecipeSetupHelpers.GetParam(parameters, "ProcOdt", "Keep")}, " +
        $"RttNom={RecipeSetupHelpers.GetParam(parameters, "RttNom", "Keep")}, RttWr={RecipeSetupHelpers.GetParam(parameters, "RttWr", "Keep")}, RttPark={RecipeSetupHelpers.GetParam(parameters, "RttPark", "Keep")}";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "AM4 has two alphabets for one ohm value: ASUS OCMR labels ('34.3 ohms', '48 ohms', '80 ohms', '120 ohms', '240 ohms', Disabled, HI-Z) and the AOD/AmdSetup RZQ tokens (RZQ/4 = 60, RZQ/5 = 48, RZQ/6 = 40, RZQ/7 = 34, RZQ/3 = 80, RZQ/2 = 120, RZQ/1 = 240). Both resolve by label text built from the ohm number, never by value (AOD RZQ/4 = 1, OCMR 60 ohms = 2, Disabled = 1).";
        yield return "Five copies per knob on the B450-PLUS / C8H (AmdSetup x3, AOD_SETUP, OCMR) all get the value; only the store the firmware reads matters. A request a selector does not offer (e.g. RttWr=40) is skipped with a note.";
        yield return "ProcODT default is Auto=255 (0 is High Impedance) and is resolved by label only. AM4 band: 28-40 ohm on Zen 2/3, 40-68.6 ohm on Zen 1/2; above 60 ohm only for weak memory controllers (Micron). Gear Down Mode interacts with RTT (GDM on forces 1T).";
        yield return "ASUS hides ProcODT behind a condition and suppresses the AOD copies until the AOD menu is unlocked (uefi.amd-aod-menu-unlock); this recipe's unlock step opens the matched controls but the firmware condition still decides what the BIOS page shows.";
        yield return "Not touched: CAD bus (MemCadBus*, CsOdtSetup, AddrCmdSetup), Tvrefdq, Mem/Processor DQ drive strength and DDR4 timings (uefi.amd-dram-timing-clamps). Preset=Auto resets every matched selector; Mode=UnlockOnly (default) leaves ROM defaults untouched.";
    }
}
