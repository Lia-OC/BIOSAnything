using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel DDR5 ODT / RTT / RON impedance selection — the highest-leverage community memory-OC lever
/// (community RAM-OC notes: "Setting ODT RTTs (Wr, Nom, Park) correctly will *massively* impact how far you can take
/// your OC"; DDR5 timing guide §5.9). Acts on the ASUS "Skew Control" / "Basic Dimm ODT Control" /
/// "Advanced Dimm ODT Control" OneOf questions (OCMR_SETTINGS varstore):
///   Z890 HERO  RTT WR Q_303E (OCMR+0x3EA), RTT NOM RD Q_303F (+0x3EC), RTT NOM WR Q_3040 (+0x3EE),
///              RTT PARK Q_3041 (+0x3F0), RTT PARK DQS Q_3042 (+0x3F2); GroupA CA ODT Q_3043 (+0x412),
///              GroupB CA ODT Q_3046 (+0x42A); Pull-up/Pull-down Output Driver Impedance (RON) Q_3049 (+0x442)
///              / Q_304A (+0x444). Option lists: Auto / Disabled / 34-240 ohm.
///   Z790 HERO  DQ RTT WR Q_0241 (OCMR+0x2BA) ... "0/34/40/.../240 DRAM Clock" text.
/// Values are resolved by OPTION TEXT (never by value: ASUS numbers the list Auto=0, Disabled=1, 34 ohm=2 ...).
/// Presets (research/memory-oc-community-methods.md §4 R5):
///   Ocn8600  RTT WR 40, NOM RD 40, NOM WR 34, PARK 34, PARK DQS 34, RON PU/PD 48/40, GroupA CA ODT 40,
///            GroupB CA ODT 60 (the report's 8600 example: "Group B CA ODT 60/40/40");
///   Pakt8000 same RTT set only (RON / CA ODT left untouched);
///   Auto     reset every matched item to Auto.
/// MSI / GIGABYTE expose RTT only as suppressed per-channel Numeric knobs (Rtt Wr (CHA/D0) 0..255) — those are
/// NOT touched here (a numeric mV/ohm guess is a different risk class); the recipe only applies to boards with
/// the OneOf impedance selectors. Default Mode=UnlockOnly (unhide + export setup_var_cv commands).
/// </summary>
public sealed class IntelOdtRttDdr5Recipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*((DQ\s+)?RTT\s+(WR|NOM\s+RD|NOM\s+WR|PARK|PARK\s+DQS)" +
        @"|Pull[\s-]?(up|down)\s+Output\s+Driver\s+Impedance" +
        @"|Group\s*[AB]\s+CA\s+ODT)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-odt-rtt-ddr5";
    public override string Name => "Intel DDR5 ODT / RTT / RON impedance preset (Skew Control + Basic/Advanced Dimm ODT)";
    public override string Description =>
        "Unlocks and sets the ASUS DDR5 ODT/RTT/RON impedance selectors (Skew Control, Basic Dimm ODT Control, " +
        "Advanced Dimm ODT Control; OCMR_SETTINGS varstore, e.g. Z890 RTT WR 0x303E / RTT NOM RD 0x303F / " +
        "GroupA CA ODT 0x3043 / GroupB CA ODT 0x3046). Preset=Ocn8600: RTT WR 40, NOM RD 40, NOM WR 34, PARK 34, " +
        "PARK DQS 34, RON Pull-up 48 / Pull-down 40, GroupA CA ODT 40, GroupB CA ODT 60. Preset=Pakt8000: the RTT " +
        "set only (RON and CA ODT untouched). Preset=Auto: reset to Auto. Covers every DIMM/channel copy of each " +
        "record. Values are resolved by option text (Auto / Disabled / 34-240 ohm / 'N DRAM Clock'). Not for " +
        "MSI/GIGABYTE boards that only carry suppressed per-channel numeric RTT knobs. RTT/RON copied from " +
        "another board is a coin flip: sweep it with anta777/RMT and export the runtime commands first.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Impedance preset", "Ocn8600", ["Ocn8600", "Pakt8000", "Auto"],
            "Ocn8600 = RTT 40/40/34/34/34 + RON 48/40 + GroupA CA ODT 40 / GroupB CA ODT 60; Pakt8000 = RTT set only; Auto = reset every matched item to Auto."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel DDR5 ODT/RTT/RON";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup) return false;
        // X299 / W790 / C621 expose their training knobs in SocketMemoryConfig with a string table that is
        // desynced from the question ids (e.g. "MCH Full Check" resolves to an unrelated option list), so a
        // text-resolved preset must never run there — uefi.hedt-purley-memory-oc owns those boards.
        return !RecipeSetupHelpers.IsAmdPlatform(image, setup)
               && !HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup);
    }
    protected override string PlatformRejectReason =>
        "Intel desktop (LGA1700/LGA1851) only: AMD ODT/RTT lives in the AOD/CBS HII modules and X299/W790/C621 SocketMemoryConfig labels are string-desynced (use uefi.hedt-purley-memory-oc).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind == SetupQuestionKind.OneOf;

    /// <summary>ASUS DDR4/DDR5 labels: "40 ohm" (Z890) / "40 DRAM Clock" (Z790, B760) — and RZQ style "RZQ/6 (40)".</summary>
    private static bool TryResolveOhm(SetupQuestion q, int ohms, out long value)
    {
        value = 0;
        string num = ohms.ToString(CultureInfo.InvariantCulture);
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Length == 0) continue;
            if (t.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                || t.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                || t.Equals("ODT Off", StringComparison.OrdinalIgnoreCase))
                continue;
            bool hit = false;
            if (t.StartsWith(num, StringComparison.Ordinal))
            {
                string rest = t[num.Length..].TrimStart();
                hit = rest.Length == 0
                      || rest.StartsWith("ohm", StringComparison.OrdinalIgnoreCase)
                      || rest.StartsWith("DRAM Clock", StringComparison.OrdinalIgnoreCase);
            }
            if (!hit && t.EndsWith($"({num})", StringComparison.Ordinal)) hit = true;
            if (hit)
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    private static bool TryResolveAuto(SetupQuestion q, out long value)
    {
        value = 0;
        foreach (var o in q.Options)
            if (o.Text.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
        return false;
    }

    /// <summary>Ohm target for a matched question name under a preset, or null when the preset leaves it alone.</summary>
    private static int? TargetOhms(string name, string preset)
    {
        bool pakt = preset.Equals("Pakt8000", StringComparison.OrdinalIgnoreCase);
        if (name.Equals("RTT WR", StringComparison.OrdinalIgnoreCase)) return 40;
        if (name.Equals("RTT NOM RD", StringComparison.OrdinalIgnoreCase)) return 40;
        if (name.Equals("RTT NOM WR", StringComparison.OrdinalIgnoreCase)) return 34;
        if (name.Equals("RTT PARK", StringComparison.OrdinalIgnoreCase)) return 34;
        if (name.Equals("RTT PARK DQS", StringComparison.OrdinalIgnoreCase)) return 34;
        if (pakt) return null;
        if (name.Equals("Pull-up Output Driver Impedance", StringComparison.OrdinalIgnoreCase)) return 48;
        if (name.Equals("Pull-down Output Driver Impedance", StringComparison.OrdinalIgnoreCase)) return 40;
        if (name.Equals("GroupA CA ODT", StringComparison.OrdinalIgnoreCase)) return 40;
        if (name.Equals("GroupB CA ODT", StringComparison.OrdinalIgnoreCase)) return 60;
        return null;
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Ocn8600");
        if (preset.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return TryResolveAuto(q, out value);

        // "DQ RTT WR" (Z790/B760) and "RTT WR" (Z890) are the same knob.
        string name = q.Name.Trim();
        if (name.StartsWith("DQ ", StringComparison.OrdinalIgnoreCase)) name = name[3..].Trim();
        int? ohms = TargetOhms(name, preset);
        if (ohms is null) return false;
        return TryResolveOhm(q, ohms.Value, out value);
    }
}
