using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// WRX80 memory clock selector (research/wrx80-modding.md §8.2 <c>uefi.wrx80-cbs-memclk-2000</c>, §4.2).
/// <para>
/// The AMD CBS <c>Memory Clock Speed</c> selector (q0x0067, <c>AmdSetup</c> +0xD5, varstore 0x5000) and its AOD
/// twin (q0x002C, <c>AOD_SETUP</c> +0x49) are Suppressed on every stock WRX80 ROM. The live IFR carries the full
/// frequency table: 71 options, <c>Auto</c> (0xFF) then 800MHz to 4000MHZ (0x18..0x69, e.g. 2000MHz = 0x3C, steeper
/// steps above 1733MHz). The research note read a single 0x91-byte record at PE 0x2105A and saw the table stop at
/// 1733MHz; the merged model parses the whole record, so <b>no option opcode is added and no byte is patched</b> -
/// the recipe unhides the two selectors and, in <c>Mode=Apply</c>, selects the requested frequency by the NUMBER in
/// the option label ("2000MHz").
/// </para>
/// <para>
/// Target identity is name + (VarStore, offset): the CBS and AOD rows are two different variable bytes and both are
/// written. Supermicro's vendor Setup copy (q0x273F, Auto/2666/2933/3200) is deliberately left alone - it is the
/// board's own 4-step list, not the AGESA selector.
/// </para>
/// </summary>
public sealed class Wrx80CbsMemclk2000Recipe : Wrx80Base
{
    private static readonly Regex Pattern = new(@"^Memory Clock Speed$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.wrx80-cbs-memclk-2000";
    public override string Name => "WRX80 CBS/AOD Memory Clock Speed unlock + target MHz (2000 default)";
    public override string Description =>
        "Unlocks the two AMD Memory Clock Speed selectors of the WRX80 AGESA stack - CBS AmdSetup+0xD5 (q0x0067) and " +
        "AOD_SETUP+0x49 (q0x002C) - which are Suppressed on all five stock ROMs and already carry the complete " +
        "frequency table (Auto + 800MHz..4000MHZ, 71 options: 1733MHz = 0x34, 2000MHz = 0x3C). Nothing is added to the " +
        "option table and no bytes are patched: Mode=UnlockOnly (default) only clears the suppression and exports " +
        "setup_var_cv / amisetupwriter commands for the current default; Mode=Apply with ClockMhz=<n> (default 2000) " +
        "selects the option whose label carries that frequency (resolved by the number in the option TEXT, never by " +
        "value or index). Risk: Warning for UnlockOnly, Danger for Apply - 2000 MHz is DDR4-4000 on a DDR4-3200 " +
        "platform and needs an exceptional IMC bin. Supermicro's vendor Setup copy (Auto/2666/2933/3200) and the " +
        "ASUS OCMR 'Memory Frequency' row are not touched.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides both Memory Clock Speed selectors and exports runtime commands for the current default; Apply also rewrites the Optimal & Failsafe defaults to ClockMhz."),
        new("ClockMhz", "Memory clock (MHz)", "2000", null,
            "Memory clock in MHz, matched against the NUMBER in the option label ('2000MHz', '2100MHZ', ...). The selectors offer 800..4000 in 33.33 MHz steps above 1733 (2000 = DDR4-4000). Outside 800..4000 is refused."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "WRX80 Memory Clock Speed";
    protected override bool IncludeStrings => false;
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>Spec §8.2 calls this one high risk: Warning for the menu unlock, Danger for an actual clock write.</summary>
    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Danger : SecuritySeverity.Warning;

    /// <summary>AMD CBS and the AOD overclocking page only (not Supermicro's vendor 4-step Setup copy).</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Wrx80Gates.IsCbsStore(q) || Wrx80Gates.IsAodStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, ClockMhz={RecipeSetupHelpers.GetParam(p, "ClockMhz", "2000")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string raw = RecipeSetupHelpers.GetParam(parameters, "ClockMhz", "2000");
        if (IsKeep(raw)) return TryCurrent(q, out target);
        if (!TryNumberParam(raw, out long mhz))
        {
            note = $"ClockMhz '{raw}' is not an integer";
            return false;
        }
        if (mhz < 800 || mhz > 4000)
        {
            note = $"ClockMhz {mhz} is outside the 800..4000 MHz the selectors offer - refused";
            return false;
        }
        if (TryResolveMhzLabel(q, mhz, out long v))
        {
            target = new Wrx80Target(v, true);
            return true;
        }
        note = $"no option labelled {mhz}MHz on this selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The option table is already complete on stock WRX80 (Auto + 800MHz..4000MHZ, 71 options): the research note read one 0x91-byte record and saw it stop at 1733MHz, but the merged IFR carries the whole list. Nothing is added to the table and no bytes are patched - the recipe only unhides the selector and picks an existing option by label text.";
        yield return "Memory Clock Speed is the DRAM clock in MHz: 2000 MHz = DDR4-4000. WRX80 is a DDR4-3200 (1600 MHz) platform; above 1733 MHz (DDR4-3466) nothing is validated by AMD on sWRX8, and 2000 MHz needs an exceptional Zen 3 IMC bin plus 1-DIMM-per-channel RDIMMs. Most boards will not POST - clear CMOS (the selector lives in NVRAM) to recover.";
        yield return "Both the CBS selector (AmdSetup+0xD5) and the AOD selector (AOD_SETUP+0x49) are written so the page the firmware actually reads agrees; they are two distinct variable bytes, keyed on name + (VarStore, offset).";
        yield return "Supermicro's own 'Memory Clock Speed' Setup row (Auto/2666/2933/3200) and ASUS's OCMR 'Memory Frequency' row are not touched by this recipe.";
        yield return "No board was flashed here: the value is the user's responsibility and a failed memory training leaves the board off until the CMOS clear.";
    }
}
