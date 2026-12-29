using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM5 AGESA built-in memory BIST — MBIST (research/am5-mods-deep-2026-12-27.md §11 S10). AM5 has no MemTest86-style
/// Setup item; the built-in memory test is the CBS <c>DDR Memory MBIST</c> form: <c>MBIST Enable</c> q0xDA @+0x179
/// (Disabled=0 / Enabled=1 / Auto=255, Normal), <c>MBIST Test Mode</c> q0xDB @+0x17A (Interface Mode=0, Data Eye
/// Mode=1, Both=2 — <b>GrayedOut</b>), <c>MBIST Aggressors</c> q0xDC @+0x17B (GrayedOut), <c>MBIST Per Bit Slave Die
/// Reporting</c> q0xDD @+0x17C (GrayedOut), <c>Action on BIST Failure</c> q0x26 @+0xB9 (Do nothing / Down-CCD / Auto,
/// Normal), plus the <c>RRW Memory Test Control</c> (Phx/STXKRK), <c>DDR/LPDDR Training Options</c> submenus, the
/// <c>DDR Memory MBIST</c>/<c>LPDDR Memory MBIST</c> submenu refs and the AOD <c>DDR PMU Training</c> submenu.
/// <para>
/// <c>Mode=UnlockOnly</c> (default) clears the suppressions / GrayedOut access on the whole MBIST surface and exports
/// runtime commands with the current defaults; <c>Mode=Apply</c> with <c>Mbist=Enable|Disable</c> sets
/// <c>MBIST Enable</c> and <c>TestMode=InterfaceMode|DataEye|Both</c> sets <c>MBIST Test Mode</c>. MBIST only runs on
/// the next boot and is reported through <c>Action on BIST Failure</c> / POST codes — switch MBIST Enable back to
/// Auto/Disabled afterwards (it slows every POST).
/// </para>
/// </summary>
public sealed class Am5MbistRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(DDR Memory MBIST|LPDDR Memory MBIST|MBIST Enable|MBIST Test Mode|MBIST Aggressors|MBIST Per Bit Slave Die Reporting" +
        @"|Action on BIST Failure|RRW Memory Test Control|DDR Training Options|LPDDR Training Options|DDR PMU Training)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.am5-mbist";
    public override string Name => "AM5 AGESA memory MBIST (MBIST Enable / Test Mode / Aggressors / BIST failure)";
    public override string Description =>
        "Unlocks the AGESA built-in memory BIST (the only built-in memory test on AM5 - there is no MemTest86 item in " +
        "Setup): 'MBIST Enable' (Disabled/Enabled/Auto, Normal), 'MBIST Test Mode' (Interface Mode / Data Eye Mode / " +
        "Both, GrayedOut), 'MBIST Aggressors', 'MBIST Per Bit Slave Die Reporting', 'Action on BIST Failure' " +
        "(Do nothing / Down-CCD / Auto), 'RRW Memory Test Control' (Phx/STXKRK) and the DDR/LPDDR Memory MBIST, " +
        "DDR/LPDDR Training Options and AOD 'DDR PMU Training' submenus. Mode=UnlockOnly (default) unhides the whole " +
        "surface and exports runtime commands; Mode=Apply with Mbist=Enable|Disable sets 'MBIST Enable' and " +
        "TestMode=InterfaceMode|DataEye|Both sets 'MBIST Test Mode' by option text. MBIST runs on the next boot only " +
        "and reports via POST codes / 'Action on BIST Failure' - restore Auto afterwards. Risk=Info.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the MBIST surface and exports runtime commands; Apply also writes MBIST Enable / Test Mode below."),
        new("Mbist", "MBIST Enable", "Keep", ["Keep", "Enable", "Disable"],
            "Written to 'MBIST Enable' in Mode=Apply (Enabled / Disabled by option text). Keep leaves the current default."),
        new("TestMode", "MBIST Test Mode", "Keep", ["Keep", "InterfaceMode", "DataEye", "Both"],
            "Written to 'MBIST Test Mode' in Mode=Apply: Interface Mode / Data Eye Mode / Both by option text. Keep leaves it unchanged."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 MBIST";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Mbist={RecipeSetupHelpers.GetParam(p, "Mbist", "Keep")}, TestMode={RecipeSetupHelpers.GetParam(p, "TestMode", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);

        if (name.Equals("MBIST Enable", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Mbist", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Equals("Enable", StringComparison.OrdinalIgnoreCase) || raw.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                ? ["Enabled", "Enable"]
                : raw.Equals("Disable", StringComparison.OrdinalIgnoreCase) || raw.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                    ? ["Disabled", "Disable"]
                    : [];
            if (labels.Length == 0)
            {
                note = $"Mbist '{raw}' is not Enable or Disable";
                return false;
            }
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
            {
                target = new Am5Target(v, true);
                return true;
            }
            note = $"no '{labels[0]}' option on MBIST Enable";
            return false;
        }

        if (name.Equals("MBIST Test Mode", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "TestMode", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.ToLowerInvariant() switch
            {
                "interfacemode" or "interface mode" or "interface" => ["Interface Mode"],
                "dataeye" or "data eye" or "data eye mode" => ["Data Eye Mode"],
                "both" => ["Both"],
                _ => [],
            };
            if (labels.Length == 0)
            {
                note = $"TestMode '{raw}' is not InterfaceMode / DataEye / Both";
                return false;
            }
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
            {
                target = new Am5Target(v, true);
                return true;
            }
            note = $"no '{labels[0]}' option on MBIST Test Mode";
            return false;
        }

        // Action on BIST Failure, MBIST Aggressors, Per Bit Slave Die Reporting, RRW, submenu refs: unlock only.
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "MBIST only runs on the next boot and is reported through POST codes / 'Action on BIST Failure' (Do nothing / Down-CCD / Auto): set MBIST Enable = Enabled, boot once, then set it back to Auto/Disabled - leaving it on makes every POST train memory BIST.";
        yield return "'MBIST Test Mode', 'MBIST Aggressors' and 'MBIST Per Bit Slave Die Reporting' are GrayedOut on every stock AM5 ROM: UnlockOnly upgrades the access level so the fields become editable (and 'MBIST Test Mode' can be written in Mode=Apply).";
        yield return "There is no MemTest86 / 'Memory Test' Setup item on AM5 (searched 12 ROMs): MBIST is the only built-in memory test; a data-eye report is only visible in AGESA debug output / POST codes.";
        yield return "No AM5 board was flashed here: MBIST behaviour on hardware is untested in this repo.";
    }
}
