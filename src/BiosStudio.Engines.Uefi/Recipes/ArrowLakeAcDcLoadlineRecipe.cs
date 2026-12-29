using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-acdc-loadline-unhide</c> - LGA1851 / Arrow Lake IA (and GT/SA) AC / DC load-line unlock
/// (research/arrow-lake-lga1851-deep.md section 3.3, section 6.3 #5).
/// <para>
/// Targets (every AC / DC load-line control, by name):
/// <list type="bullet">
/// <item><description>ASUS: <c>IA AC Load Line</c> 0x2EC7 / <c>IA DC Load Line</c> 0x2EC8 - a visible
/// <see cref="SetupQuestionKind.String"/> placeholder backed by the hidden Numerics 0x00C4 / 0x00C5 at
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c>+0x5D5/0x5D7 (IFR range 0..65535, <c>[Suppressed] always</c>); the real range
/// is the OCMR record: 1..6249 step 1, default 100 (0.01 mohm per LSB, 6.249 mohm ceiling).</description></item>
/// <item><description>MSI: <c>AC Loadline</c> / <c>DC Loadline</c> 0x0275 / 0x0276 at <c>CpuSetup</c>+0x112/0x11E
/// (0..62500) with the GT / SA siblings at +0x114/+0x120 and +0x116/+0x122, plus <c>CPU AC LOADLINE</c> /
/// <c>CPU DC LOADLINE</c> (0..6250, Suppressed + GrayedOut).</description></item>
/// <item><description>Gigabyte: <c>IA AC Loadline</c> / <c>IA DC Loadline</c> 0x0030 / 0x0031 (GrayedOut) and the
/// GT / SA siblings. ASRock: <c>AC Loadline</c> / <c>DC Loadline</c> 0x0282 / 0x0283 at <c>CpuSetup</c>+0x112.</description></item>
/// </list>
/// </para>
/// <para>
/// Mode=UnlockOnly (default, Risk=Info) unhides every copy and exports the runtime command for its current
/// default; the ASUS String placeholder is unlock-only (the value is typed in BIOS and the IFR range of that store
/// is only 0..65535 - the 6249 ceiling lives in the OCMR record, not the IFR). Mode=Apply (Risk=Warning) writes
/// <c>Ac</c> / <c>Dc</c> (raw field units, 0.01 mohm per LSB: 100 = 1.00 mohm) to the Numeric copies, capped at 6249.
/// DC load line should be left equal to the VRM load line: it does not change the operating voltage, only VID and
/// package-power reporting.
/// </para>
/// </summary>
public sealed class ArrowLakeAcDcLoadlineRecipe : ArrowLakeBase
{
    private static readonly Regex Pattern = new(
        @"^(IA|GT|SA|CPU)? ?(AC|DC) ?Load ?Line$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AcRail = new(@"\bAC\b", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DcRail = new(@"\bDC\b", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>OCMR record ceiling for the IA AC / DC Load Line records: 6249 = 6.249 mohm at 0.01 mohm per LSB.</summary>
    private const long MaxLoadline = 6249;

    public override string Id => "uefi.intel-acdc-loadline-unhide";
    public override string Name => "LGA1851: unhide IA AC / DC Load Line (and GT / SA) numerics";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) load-line unlock: matches every AC / DC load-line control by name - " +
        "ASUS 'IA AC Load Line' / 'IA DC Load Line' (the visible String placeholder and the hidden Numeric copies " +
        "0x00C4 / 0x00C5 in VARSTORE_OCMR_SETTINGS_NAME), MSI 'AC Loadline' / 'DC Loadline' + 'CPU AC/DC LOADLINE', " +
        "Gigabyte 'IA AC/DC Loadline' (GrayedOut) and the GT / SA siblings, ASRock 'AC/DC Loadline' - unlocks them " +
        "and exports setup_var_cv / RU.efi commands. Mode=UnlockOnly (default) leaves the ROM defaults alone; " +
        "Mode=Apply writes Ac / Dc (raw field units, 0.01 mohm per LSB so 100 = 1.00 mohm; capped at 6249 = 6.249 mohm, the " +
        "OCMR record ceiling) to the Numeric copies. The ASUS String placeholder is never written. DC load line " +
        "should equal the VRM load line - it only affects VID / package-power reporting, not the voltage itself.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults of the Numeric copies to Ac / Dc."),
        new("Ac", "AC Load Line (0.01 mohm units)", "Keep", null,
            "AC load line in raw field units (0.01 mohm per LSB, so 100 = 1.00 mohm); applied to every Numeric 'AC Loadline' / 'IA AC Load Line' copy. Refused below 1 or above 6249 (6.249 mohm). Keep (default) leaves the value unchanged."),
        new("Dc", "DC Load Line (0.01 mohm units)", "Keep", null,
            "DC load line in raw field units (0.01 mohm per LSB); applied to every Numeric 'DC Loadline' / 'IA DC Load Line' copy. Refused below 1 or above 6249. Keep (default) leaves the value unchanged. Set it equal to the VRM load line."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 AC/DC load-line";
    protected override bool IncludeStrings => true;      // ASUS ships the visible String placeholder
    protected override bool IncludeSubmenuRefs => false;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Ac={RecipeSetupHelpers.GetParam(p, "Ac", "Keep")}, Dc={RecipeSetupHelpers.GetParam(p, "Dc", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (q.Kind == SetupQuestionKind.String)
        {
            // The ASUS visible item is a text placeholder: never written, and the hidden Numeric twin is the real field.
            note = "BIOS text field on this store - the visible placeholder for the hidden Numeric twin, which is what gets written in Mode=Apply";
            return false;
        }
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);
        bool isAc = AcRail.IsMatch(name);
        bool isDc = DcRail.IsMatch(name);
        if (isAc == isDc)
        {
            note = "cannot tell the AC rail from the DC rail on this name - left unlock-only";
            return false;
        }
        string raw = RecipeSetupHelpers.GetParam(parameters, isAc ? "Ac" : "Dc", "Keep");
        if (IsKeep(raw)) return TryCurrent(q, out target);

        if (q.Kind != SetupQuestionKind.Numeric)
        {
            note = $"the {(isAc ? "AC" : "DC")} load line is a Numeric on this store ({q.Kind} here)";
            return false;
        }
        if (!TryNumberParam(raw, out long req))
        {
            note = $"{(isAc ? "Ac" : "Dc")} '{raw}' is not an integer";
            return false;
        }
        if (req < 1)
        {
            note = $"{(isAc ? "Ac" : "Dc")} {req} is below the 1..6249 range of the load-line field - refused";
            return false;
        }
        if (req > MaxLoadline)
        {
            note = $"{(isAc ? "Ac" : "Dc")} {req} is above the {MaxLoadline} ceiling (6.249 mohm at 0.01 mohm per LSB) - refused";
            return false;
        }
        if (!TryFitNumeric(q, req, out long nv, out bool canRewrite, out note)) return false;
        target = new ArrowLakeTarget(nv, canRewrite);
        return true;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "AC / DC load line is the voltage-droop model the VRM and the CPU agree on. Raising the AC load line raises the voltage the CPU asks for under load; raising the DC load line does NOT change the operating voltage, it only makes VID and package-power reporting match the real VRM load line.";
        yield return "Units: the field is in 0.01 mohm per LSB (100 = 1.00 mohm). The ASUS OCMR record for IA AC / DC Load Line tops out at 6249 (6.249 mohm, step 1, default 100); the visible ASUS 'IA AC Load Line' item is a String placeholder whose hidden Numeric twin (range shown as 0..65535 in the IFR) is what this recipe unlocks and writes, and it is capped at 6249 here.";
        yield return "The hidden ASUS Numerics are declared 0..65535 in the IFR with no useful step: writing a value the OCMR record does not accept leaves the BIOS field out of range, so keep to 1..6249 and set DC equal to the board's VRM load line.";
    }
}
