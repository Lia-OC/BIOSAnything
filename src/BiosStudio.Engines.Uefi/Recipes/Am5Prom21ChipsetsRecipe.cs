using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Promontory 21 chipset menu unlock (research/am5-mods-deep-2026-12-27.md §11 S6): the CBS
/// <c>PROM21 Chipset Common Options</c> SubmenuRef (q0x000D, Suppressed, AmdSetupRPL+0x0) that hides the whole
/// chipset surface, its children (<c>PROM21 Chipset PCIe Port Configuration Options</c>, SATA, USB, SI,
/// <c>PROM21 Chipset Specific Features</c>, <c>PROM21L.x USB Port Configuration Options</c>, the <c>Secondary
/// PROM21 …</c> twins, <c>PROM21 Chipset Revision</c>, <c>Dual PROM21 port number/disable</c>) and the nested
/// per-port <c>PCIe Port N</c> / <c>PCIe Port N Target Speed</c> / <c>PCIe Port N Lane Reversal</c> controls
/// (the last two are Suppressed on every port of every stock board).
/// <para>
/// <c>Mode=UnlockOnly</c> (default) only unhides; <c>Mode=Apply</c> additionally writes <c>PCIe Port N Target
/// Speed</c> for one port (<c>Port=N</c>, <c>PortSpeed=GEN1|GEN2|GEN3</c>) when both are given — never by default,
/// because that port can carry the boot NVMe. Nothing is written to <c>PCIe Port N</c> (enable/disable), the
/// revision fields or <c>PROM21 Chipset Specific Features</c>.
/// </para>
/// </summary>
public sealed class Am5Prom21ChipsetsRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(PROM21 Chipset Common Options|PROM21 Chipset PCIe Port Configuration Options|PROM21 Chipset SATA Configuration Options" +
        @"|PROM21 Chipset USB Configuration Options|PROM21 Chipset SI Configuration Options|PROM21 Chipset Specific Features" +
        @"|PROM21 Chipset Revision|Dual PROM21 port number/disable|PCIe Port \d+|PCIe Port \d+ Target Speed" +
        @"|PCIe Port \d+ Lane Reversal|PROM21L\.\d.*|Secondary PROM21.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PortSpeedPattern = new(@"^PCIe Port (\d+) Target Speed$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> Speeds = ["Keep", "GEN1", "GEN2", "GEN3"];

    public override string Id => "uefi.am5-prom21-chipsets";
    public override string Name => "AM5 Promontory 21 chipset menu unlock + chipset PCIe port target speed";
    public override string Description =>
        "Unlocks the AMD CBS 'PROM21 Chipset Common Options' submenu (SubmenuRef q0x000D, Suppressed, AmdSetupRPL+0x0) " +
        "that hides every Promontory 21 chipset control: the chipset PCIe port configuration (PCIe Port 0..11 + the " +
        "Suppressed 'Target Speed' and 'Lane Reversal' per port), SATA / USB / SI configuration, 'PROM21L.x USB Port " +
        "Configuration Options', the Secondary PROM21 twins on X670E/X870E, 'PROM21 Chipset Specific Features', " +
        "'PROM21 Chipset Revision' and 'Dual PROM21 port number/disable'. Mode=UnlockOnly (default, Risk=Warning) " +
        "only unhides and exports runtime commands; Mode=Apply with Port=N and PortSpeed=GEN1|GEN2|GEN3 also writes " +
        "'PCIe Port N Target Speed' (Risk=Danger - that port can carry the boot NVMe; the value lives in the CBS " +
        "NVRAM variable, so a CMOS clear recovers). No port enable/disable or revision field is ever written.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the PROM21 menu tree and exports runtime commands; Apply also writes the optional chipset port target speed below."),
        new("Port", "Chipset PCIe port (0..11) or Keep", "Keep", null,
            "Chipset PCIe port number whose 'PCIe Port N Target Speed' is written in Mode=Apply (e.g. 0). Keep = no port speed write."),
        new("PortSpeed", "Chipset PCIe port target speed", "Keep", Speeds,
            "Target speed for the selected port in Mode=Apply: GEN1 / GEN2 / GEN3 (resolved by option text). Writes only when both Port and PortSpeed are given. Keep = no write."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 PROM21 chipset";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Port={RecipeSetupHelpers.GetParam(p, "Port", "Keep")}, PortSpeed={RecipeSetupHelpers.GetParam(p, "PortSpeed", "Keep")}";

    private static bool WritesPortSpeed(IReadOnlyDictionary<string, string>? p, bool apply) =>
        apply && !IsKeep(RecipeSetupHelpers.GetParam(p, "Port", "Keep"))
              && !IsKeep(RecipeSetupHelpers.GetParam(p, "PortSpeed", "Keep"));

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        WritesPortSpeed(parameters, apply) ? SecuritySeverity.Danger : SecuritySeverity.Warning;

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);
        var m = PortSpeedPattern.Match(name);
        if (!m.Success) return TryCurrent(q, out target);

        string portRaw = RecipeSetupHelpers.GetParam(parameters, "Port", "Keep");
        string speedRaw = RecipeSetupHelpers.GetParam(parameters, "PortSpeed", "Keep");
        if (IsKeep(portRaw) || IsKeep(speedRaw)) return TryCurrent(q, out target);
        if (!int.TryParse(portRaw, out int port) || port < 0 || port > 31)
        {
            note = $"Port '{portRaw}' is not a port number";
            return false;
        }
        if (!int.TryParse(m.Groups[1].Value, out int thisPort) || thisPort != port) return TryCurrent(q, out target);

        string want = speedRaw.Trim().ToUpperInvariant();
        if (!Speeds.Contains(want) || want == "Keep")
        {
            note = $"PortSpeed '{speedRaw}' is not GEN1/GEN2/GEN3";
            return false;
        }
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, want))
        {
            target = new Am5Target(v, true);
            return true;
        }
        note = $"no '{want}' option on this Target Speed selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The chipset PCIe port map decides which physical M.2 / SATA / USB ports come up: writing a Target Speed or disabling a port that carries the boot NVMe is a Danger-class change (the value lives in the CBS NVRAM variable, so a CMOS clear recovers).";
        yield return "Mode=UnlockOnly is the default and writes nothing: it clears the Suppressed state on the 'PROM21 Chipset Common Options' SubmenuRef (q0x000D, AmdSetupRPL+0x0), the PROM21L.x / Secondary PROM21 submenus and the per-port 'Target Speed' / 'Lane Reversal' fields.";
        yield return "CBS PROM21 items exist per family (AmdSetupRPL / AmdSetupPHX / AmdSetupSTXKRK); the Secondary PROM21 items only exist on dual-chipset boards (X670E / X870E). Unlocking all copies is intentional - the store the CPU binds is not decidable from the image.";
        yield return "No board was flashed here: the chipset port speed fields are Suppressed on every stock AM5 board in the research set, so their effect is untested on hardware.";
    }
}
