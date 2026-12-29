using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Option-value guards shared by the Above 4G / ReBAR / MMIO recipes.
/// <para>
/// Laptop and some OEM firmware expose <c>Above 4GB MMIO Limit</c> as a bit-count OneOf (35bit..48bit on the
/// Clevo NH50Ax <c>AMD_PBS_SETUP</c>+0x6C, 38bit..43bit on NH5xVR <c>SystemConfig</c>+0xEA) — not an
/// Enable/Disable toggle. <c>uefi.rebar-enabler</c> and <c>uefi.mmio-4g-allocation</c> used to write the boolean
/// "enabled" value 1 into it, a value that is not in the option list, and the exported
/// <c>setup_var_cv … 0x1 0x1</c> would set the limit to 1 bit (research/recipe-specs-laptops.md §5 F1).
/// Anything that writes an option default must check that the value exists in the option list first.
/// </para>
/// </summary>
internal static class SetupOptionGuards
{
    private static readonly Regex BitCountLabel = new(@"^\s*\d+\s*-?\s*bit(\s|\(|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BitCountExtract = new(@"(\d+)\s*-?\s*bit", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when every option label is a "&lt;N&gt;bit" bit-count (e.g. "40bit (1TB)", "47bit (128TB)").</summary>
    public static bool IsBitCountSelector(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.OneOf
        && q.Options.Count >= 2
        && q.Options.All(o => BitCountLabel.IsMatch(o.Text.Trim()));

    /// <summary>The bit count of the option that carries <paramref name="value"/>, or null when it is not a bit-count label.</summary>
    public static int? BitCountOf(SetupQuestion q, long value)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == value);
        if (opt == null) return null;
        var m = BitCountExtract.Match(opt.Text);
        return m.Success && int.TryParse(m.Groups[1].Value, out int bits) ? bits : null;
    }

    /// <summary>The option value whose label is "&lt;bits&gt;bit …", or null when this ROM does not offer that bit count.</summary>
    public static long? FindBitCountOption(SetupQuestion q, int bits) =>
        q.Options.FirstOrDefault(o => BitCountLabel.IsMatch(o.Text.Trim()) && BitCountOf(q, o.Value) == bits)?.Value;

    /// <summary>"35bit … 48bit (14 options)" style range label for previews/warnings.</summary>
    public static string DescribeBitRange(SetupQuestion q)
    {
        var bits = q.Options.Select(o => BitCountOf(q, o.Value)).Where(b => b.HasValue).Select(b => b!.Value).ToList();
        return bits.Count == 0
            ? $"{q.Options.Count} option(s)"
            : $"{bits.Min()}bit..{bits.Max()}bit ({q.Options.Count} options)";
    }

    /// <summary>
    /// Resolved "enable" value that is guaranteed to exist in the option list: an Enabled/On option, or the
    /// non-zero option of a 0/1 OneOf (desynced string tables), or 1 for a CheckBox. False for any list selector
    /// (bit-count MMIO limits, frequency/voltage tables) — those must never be written with a boolean 1.
    /// </summary>
    public static bool TryResolveEnableValue(SetupQuestion q, out long value)
    {
        // A bit-count selector is never a boolean toggle, even when the ROM enumerates its option values 0..N:
        // the 0/1 OneOf fallback below would otherwise hand back 1 for "35bit (512GB)", the exact bug this guard
        // exists to prevent. Checked before the label / 0-1 paths on purpose.
        if (IsBitCountSelector(q)) { value = 0; return false; }
        var opt = q.Options.FirstOrDefault(o => RecipeSetupHelpers.IsEnabledLabel(o.Text));
        if (opt != null) { value = opt.Value; return true; }
        if (q.Kind == SetupQuestionKind.CheckBox) { value = 1; return true; }
        if (q.Kind == SetupQuestionKind.OneOf
            && q.Options.Any(o => o.Value == 0) && q.Options.Any(o => o.Value == 1))
        {
            value = 1;
            return true;
        }
        value = 0;
        return false;
    }
}
