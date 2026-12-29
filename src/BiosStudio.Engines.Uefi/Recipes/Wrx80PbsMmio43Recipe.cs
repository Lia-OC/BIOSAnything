using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// WRX80 Above-4G MMIO window limit (research/wrx80-modding.md §8.2 <c>uefi.wrx80-pbs-mmio-43</c>, §4.3/§5).
/// <para>
/// The knob is a <b>oneof option table</b>, not a byte-patched clamp, so nothing is rewritten at the option level:
/// the recipe unhides the row and (Mode=Apply) selects an existing option by its label text. Two spellings exist in
/// the merged model: the AMD PBS copy <c>Mmio Above 4G Limit</c> (<c>AMD_PBS_SETUP</c> +0x07, qid 0x000C, options
/// Auto/38/39/40/41/42/43, present on ASUS 1901 and ASUS II 1901) and the vendor Setup copy <c>Above 4GB MMIO
/// Limit</c> (Supermicro q0x0198 @+0xD6, ASRock Rack q0x0191 @+0x109, Gigabyte q0x00C7 @+0x81; options
/// 40bit (1TB) / 41bit (2TB) / 42bit (4TB) / 43bit (8TB), default 43bit, GreyedOut). 43-bit (8 TB) is the highest
/// option any WRX80 vendor offers - there is no >43-bit aperture to select.
/// </para>
/// </summary>
public sealed class Wrx80PbsMmio43Recipe : Wrx80Base
{
    private static readonly Regex Pattern = new(
        @"^(Mmio Above 4G Limit|Above 4GB MMIO Limit)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.wrx80-pbs-mmio-43";
    public override string Name => "WRX80 MMIO above 4G limit: unlock + select 38..43 bit (43 default)";
    public override string Description =>
        "Unlocks the AMD PBS 'Mmio Above 4G Limit' selector (AMD_PBS_SETUP+0x07, qid 0x000C, options Auto/38..43 - " +
        "ASUS WRX80E 1901 and II 1901) and the vendor 'Above 4GB MMIO Limit' copies of Supermicro (Setup q0x0198 " +
        "@+0xD6), ASRock Rack (q0x0191 @+0x109) and Gigabyte (q0x00C7 @+0x81; options 40bit (1TB) / 41bit (2TB) / " +
        "42bit (4TB) / 43bit (8TB), default 43bit, greyed). This is a oneof option table, not a patched clamp: no byte " +
        "is rewritten and no option is added - Mode=UnlockOnly (default) only clears the Suppression / GrayOut " +
        "predicate and exports setup_var_cv / amisetupwriter commands, Mode=Apply with Bits=40|41|42|43 selects that " +
        "option by the bit count in its label text (never by value or index). 43-bit is the largest aperture any " +
        "WRX80 vendor offers.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the MMIO limit row and exports runtime commands; Apply also writes the Bits choice below to the Optimal & Failsafe defaults."),
        new("Bits", "MMIO limit (bits)", "43", ["Keep", "40", "41", "42", "43"],
            "MMIO window above 4G in address bits, matched against the label ('43' on the AMD PBS copy, '43bit (8TB)' on the vendor copies). Keep (default is 43) leaves the row at its current value."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "WRX80 MMIO above 4G limit";
    protected override bool IncludeStrings => false;
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        SecuritySeverity.Warning;

    /// <summary>AMD PBS and the vendor Setup copies (Supermicro / ASRock Rack / Gigabyte).</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Wrx80Gates.IsPbsStore(q) || Wrx80Gates.IsSetupStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Bits={RecipeSetupHelpers.GetParam(p, "Bits", "43")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Wrx80Target target, out string? note)
    {
        target = default;
        note = null;
        string raw = RecipeSetupHelpers.GetParam(parameters, "Bits", "43");
        if (!apply || IsKeep(raw)) return TryCurrent(q, out target);

        if (!TryNumberParam(raw, out long bits) || bits < 38 || bits > 43)
        {
            note = $"Bits '{raw}' is outside the 38..43 the selectors offer - refused";
            return false;
        }
        if (TryResolveBitLabel(q, bits, out long v))
        {
            target = new Wrx80Target(v, true);
            return true;
        }
        note = $"no {bits}-bit option on this selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Mmio Above 4G Limit is a oneof option table, not a patched voltage-style clamp: the recipe unhides the row and (Mode=Apply) picks an existing option by label - 'Auto'/'38'..'43' on the AMD PBS copy, '40bit (1TB)'..'43bit (8TB)' on the Supermicro / ASRock Rack / Gigabyte Setup copy. No bytes are rewritten and no option is added (nothing above 43 bits exists on any WRX80 vendor copy).";
        yield return "43-bit (8 TB) is the ceiling. The vendor copies already default to 43bit (8TB) and are greyed: on Supermicro / ASRock Rack / Gigabyte the unlock is a menu-visibility change only, the AMD PBS row is not present in their merged model.";
        yield return "ASUS carries the AMD PBS 'Mmio Above 4G Limit' row (and it is Normal on stock 1901) but no 'Above 4GB MMIO Limit' string in the reachable model; its Above 4G Decoding / Re-Size BAR rows live in the PCI-subsystem store (PCI_COMMON) and are not touched here.";
        yield return "A bigger MMIO window above 4G only helps with Above 4G Decoding and (for GPUs) Re-Size BAR enabled; an add-in card that cannot decode a 64-bit BAR may fail to enumerate - clear CMOS to get back to Auto.";
    }
}
