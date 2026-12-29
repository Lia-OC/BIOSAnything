using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// WRX80 CBS DRAM ECC / parity rows (research/wrx80-modding.md §8.2 <c>uefi.wrx80-cbs-ecc</c>, §4.2).
/// <para>
/// The AMD CBS module (<c>AmdSetup</c>, varstore 0x5000) is identical on all five WRX80 vendors and carries the
/// memory-RAS surface: the <c>ECC Configuration</c> submenu, <c>DRAM ECC Enable</c> (q0x00B6, +0x11B; Disabled=0 /
/// Enabled=1 / Auto=0xFF), <c>DRAM ECC Symbol Size</c> (q0x00B5, +0x11A; x4=0 / x8=1 / x16=2 / Auto=0xFF),
/// <c>DRAM UECC Retry</c> (q0x00B7, +0x11C), the DIMM parity pair <c>RCD Parity</c> (q0x00AD, +0x113) and
/// <c>DRAM Address Command Parity Retry</c> (q0x00AE, +0x114), <c>Max Parity Error Replay</c> (q0x00AF, +0x115,
/// greyed numeric) and the platform RAS rows <c>Platform First Error Handling</c> (q0x0011, +0x22, suppressed) and
/// <c>Disable Memory Error Injection</c> (q0x00B3, +0x119).
/// </para>
/// <para>
/// Offsets and qids are evidence only - every target is resolved by question NAME and every value by option TEXT.
/// <c>Mode=UnlockOnly</c> (default) keeps/normalises the rows visible and exports runtime commands; <c>Mode=Apply</c>
/// writes <c>Ecc=Enable|Disable</c> to <c>DRAM ECC Enable</c>, <c>SymbolSize=x4|x8|x16</c> to <c>DRAM ECC Symbol
/// Size</c> and <c>UeccRetry=Enable|Disable</c> to <c>DRAM UECC Retry</c>.
/// </para>
/// </summary>
public sealed class Wrx80CbsEccRecipe : Wrx80Base
{
    private static readonly Regex Pattern = new(
        @"^(ECC Configuration|DRAM ECC Enable|DRAM ECC Symbol Size|DRAM UECC Retry|RCD Parity" +
        @"|DRAM Address Command Parity Retry|Max Parity Error Replay|Platform First Error Handling" +
        @"|Disable Memory Error Injection)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.wrx80-cbs-ecc";
    public override string Name => "WRX80 CBS DRAM ECC Enable / Symbol Size / UECC Retry + parity unlock";
    public override string Description =>
        "Unlocks and optionally sets the AMD CBS memory-RAS rows of the WRX80 AGESA stack (AmdSetup varstore 0x5000, " +
        "identical on ASUS, Supermicro, ASRock Rack and Gigabyte): 'ECC Configuration' submenu, 'DRAM ECC Enable' " +
        "(q0x00B6 @+0x11B), 'DRAM ECC Symbol Size' (q0x00B5 @+0x11A), 'DRAM UECC Retry' (q0x00B7 @+0x11C), 'RCD Parity' " +
        "(q0x00AD @+0x113), 'DRAM Address Command Parity Retry' (q0x00AE @+0x114), 'Max Parity Error Replay' " +
        "(q0x00AF @+0x115), 'Platform First Error Handling' (q0x0011 @+0x22) and 'Disable Memory Error Injection' " +
        "(q0x00B3 @+0x119). Mode=UnlockOnly (default) only unhides the rows and exports setup_var_cv / amisetupwriter " +
        "commands; Mode=Apply writes Ecc=Enable|Disable, SymbolSize=x4|x8|x16 and UeccRetry=Enable|Disable by option " +
        "TEXT (the option order differs between copies, so no index or value is ever assumed).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the ECC / parity rows and exports runtime commands; Apply also rewrites the defaults of the rows a parameter names."),
        new("Ecc", "DRAM ECC Enable", "Keep", ["Keep", "Enable", "Disable"],
            "Written in Mode=Apply to 'DRAM ECC Enable' by option label (Enabled / Disabled). Keep (default) leaves the default untouched."),
        new("SymbolSize", "DRAM ECC Symbol Size", "Keep", ["Keep", "x4", "x8", "x16"],
            "Written in Mode=Apply to 'DRAM ECC Symbol Size' by option label (x4 / x8 / x16). Must match the DRAM device width; Keep (default) leaves it unchanged."),
        new("UeccRetry", "DRAM UECC Retry", "Keep", ["Keep", "Enable", "Disable"],
            "Written in Mode=Apply to 'DRAM UECC Retry' by option label. Keep (default) leaves it unchanged."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "WRX80 CBS ECC";
    protected override bool IncludeStrings => false;
    protected override bool IncludeNumeric => true;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    /// <summary>AMD CBS only: these rows are not repeated in the AOD overclocking page.</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Wrx80Gates.IsCbsStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Ecc={RecipeSetupHelpers.GetParam(p, "Ecc", "Keep")}, SymbolSize={RecipeSetupHelpers.GetParam(p, "SymbolSize", "Keep")}, " +
        $"UeccRetry={RecipeSetupHelpers.GetParam(p, "UeccRetry", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        if (n.Equals("DRAM ECC Enable", StringComparison.OrdinalIgnoreCase))
            return ResolveToggle(q, "Ecc", parameters, apply, out target, out note);
        if (n.Equals("DRAM UECC Retry", StringComparison.OrdinalIgnoreCase))
            return ResolveToggle(q, "UeccRetry", parameters, apply, out target, out note);

        if (n.Equals("DRAM ECC Symbol Size", StringComparison.OrdinalIgnoreCase))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "SymbolSize", "Keep");
            if (!apply || IsKeep(want)) return TryCurrent(q, out target);
            if (TryResolveByText(q, want, out long v))
            {
                target = new Wrx80Target(v, true);
                return true;
            }
            note = $"'{want}' is not offered by this selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
            return false;
        }

        return TryCurrent(q, out target);
    }

    /// <summary>Enable/Disable toggle resolved by option label ('Enabled' / 'Enabled'/'Disable' spellings differ per store).</summary>
    private static bool ResolveToggle(SetupQuestion q, string key, IReadOnlyDictionary<string, string>? parameters, bool apply,
        out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        string want = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
        if (!apply || IsKeep(want)) return TryCurrent(q, out target);

        string[] labels = want.Equals("Disable", StringComparison.OrdinalIgnoreCase)
            ? ["Disabled", "Disable"]
            : ["Enabled", "Enable"];
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
        {
            target = new Wrx80Target(v, true);
            return true;
        }
        note = $"no {labels[0]} option on this selector - refused to guess";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "On all five stock WRX80 ROMs the ECC rows are already Normal (visible) in the merged CBS model - UnlockOnly therefore mostly normalises visibility and prepares the runtime commands; Mode=Apply is what writes a value.";
        yield return "DRAM ECC Enable only does something with ECC memory (RDIMM / LRDIMM / ECC UDIMM): a non-ECC UDIMM ignores it, and forcing Enabled on a mixed/non-ECC population can fail memory training (cleared by CMOS).";
        yield return "DRAM ECC Symbol Size must match the DRAM device width (x4 / x8): a wrong setting makes the controller check the wrong bits and shows up as an MCE storm or a training failure, not as a clean error.";
        yield return "DRAM UECC Retry retries an uncorrectable error instead of halting the machine - leave it Auto unless you are chasing a RAS failure path; 'Max Parity Error Replay' and 'Platform First Error Handling' are unlocked but their values are left alone.";
    }
}
