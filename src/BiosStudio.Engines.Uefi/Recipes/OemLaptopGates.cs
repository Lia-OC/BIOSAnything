using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// OEM-laptop / mobile-class image predicate (research/recipe-specs-laptops.md §2).
/// Measured markers, strongest first: container wrapper (Insyde $_IFLASH for Clevo/XMG, Acer,
/// HP consumer, IdeaPad/Legion; Lenovo .FL1 for ThinkPad; HP signed update), an explicit EC region in
/// the flash map (Acer IFD), Clevo/TongFang/Acer $BVDT$ board ids ($NH50Ax, $NH5xVx, $HH514, IH51A,
/// PC50, P7xx, W6xx, N9xx) and the InsydeH2O / Phoenix-SCT families (no desktop Insyde/Phoenix-SCT
/// image exists in the corpus). Vendor strings and SMBIOS chassis DO NOT work: desktop ASUS Z790
/// matches 'Acer'/'MSI' strings and SMBIOS is runtime-only, not present in a ROM.
/// Known false negatives (documented, accepted): AMI Aptio V laptops (MSI Claw E1T41IMS.cap, ASUS
/// .CAP, HP 840 G6 raw .bin) expose no container/board marker that separates them from desktop AMI.
/// </summary>
public static class OemLaptopGates
{
    private static readonly Regex BoardIdRegex = new(
        @"^(NH|IH|HH|PC|PB|PD|P\d|W\d|N\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>OEM-laptop / mobile-class image. Never true for desktop AMI images (AsusCap/AmiAptioCapsule, no EC region, no LenovoFl1/InsydeIFlash wrapper).</summary>
    public static bool IsOemLaptop(IFirmwareImage image)
    {
        if (image == null) return false;

        // 1) container markers: Insyde $_IFLASH (Clevo/XMG, Acer, HP consumer, IdeaPad/Legion), Lenovo .FL1, HP signed
        if (image.Container.WrapperKind is WrapperKind.InsydeIFlash or WrapperKind.LenovoFl1 or WrapperKind.HpSignedUpdate)
            return true;

        // 2) explicit EC region in the flash map (Acer IFD: EC 0x1000-0x41000)
        if (image.Regions.Any(r => r.Kind == FlashRegionKind.EmbeddedController))
            return true;

        // 3) Clevo/TongFang and Acer $BVDT$ board ids (NH50Ax, NH5xVx, HH514, IH51A, PC50, P7xx, W6xx, N9xx)
        if (image.Container.BoardIdHint is { Length: > 0 } b
            && BoardIdRegex.IsMatch(b.Trim().TrimStart('$')))
            return true;

        // 4) Insyde/Phoenix SCT are OEM-laptop-first families (no desktop Insyde/Phoenix-SCT in the corpus)
        if (image.Family is FirmwareFamily.UefiInsydeH2O or FirmwareFamily.UefiPhoenixSct)
            return true;

        return false;
    }

    /// <summary>OEM laptop with a non-AMD platform (Intel ThinkPad / Acer / Clevo).</summary>
    public static bool IsIntelLaptop(IFirmwareImage image, UefiSetupModel? setup = null) =>
        IsOemLaptop(image) && !RecipeSetupHelpers.IsAmdPlatform(image, setup ?? image.Setup as UefiSetupModel);

    /// <summary>OEM laptop on an AMD platform (Clevo/XMG PBS/CBS/AmdSetup images).</summary>
    public static bool IsAmdLaptop(IFirmwareImage image, UefiSetupModel? setup = null) =>
        IsOemLaptop(image) && RecipeSetupHelpers.IsAmdPlatform(image, setup ?? image.Setup as UefiSetupModel);
}

/// <summary>Small text/numeric resolution helpers shared by the laptop recipes.</summary>
internal static class LaptopOptionHelpers
{
    /// <summary>Current default value of a question: OptimalDefault, then the option flagged optimal, then the first option (0 for option-less numerics).</summary>
    public static long CurrentValue(SetupQuestion q)
    {
        if (q.OptimalDefault.HasValue) return q.OptimalDefault.Value;
        var opt = q.Options.FirstOrDefault(o => o.IsOptimalDefault) ?? q.Options.FirstOrDefault();
        return opt?.Value ?? 0L;
    }

    /// <summary>Current value guaranteed to exist in the option list (falls back to the first/default option for OneOf).</summary>
    public static bool TryCurrentOptionValue(SetupQuestion q, out long value)
    {
        long cur = CurrentValue(q);
        if (q.Options.Count == 0) { value = cur; return true; }
        if (q.Options.Any(o => o.Value == cur)) { value = cur; return true; }
        var opt = q.Options.FirstOrDefault(o => o.IsOptimalDefault) ?? q.Options[0];
        value = opt.Value;
        return true;
    }

    /// <summary>Exact option-text match (trimmed, case-insensitive) over the listed spellings.</summary>
    public static bool TryResolveExact(SetupQuestion q, out long value, params string[] labels)
    {
        foreach (string label in labels)
        {
            if (string.IsNullOrWhiteSpace(label)) continue;
            var opt = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(label, StringComparison.OrdinalIgnoreCase));
            if (opt != null) { value = opt.Value; return true; }
        }
        value = 0;
        return false;
    }

    /// <summary>Option-text fragment match (trimmed, case-insensitive), trying the fragments in order.</summary>
    public static bool TryResolveContaining(SetupQuestion q, out long value, params string[] fragments)
    {
        foreach (string frag in fragments)
        {
            if (string.IsNullOrWhiteSpace(frag)) continue;
            var opt = q.Options.FirstOrDefault(o => o.Text.Contains(frag, StringComparison.OrdinalIgnoreCase));
            if (opt != null) { value = opt.Value; return true; }
        }
        value = 0;
        return false;
    }

    /// <summary>Resolves a numeric option label ("25" / "25 mV" / "100") — never a value guess and never a prefix of a longer number.</summary>
    public static bool TryResolveNumberLabel(SetupQuestion q, long number, out long value)
    {
        string num = number.ToString(CultureInfo.InvariantCulture);
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Equals(num, StringComparison.Ordinal)) { value = o.Value; return true; }
            if (t.StartsWith(num, StringComparison.Ordinal) && !char.IsDigit(t[num.Length]))
            {
                value = o.Value;
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>Resolves a temperature option label ("71 C", "71°C", "71 C°") by its degree value.</summary>
    public static bool TryResolveTempC(SetupQuestion q, int degrees, out long value)
    {
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            int end = 0;
            while (end < t.Length && char.IsDigit(t[end])) end++;
            if (end == 0) continue;
            string num = t[..end];
            string rest = t[end..].Trim();
            bool isCelsius = rest.Length == 0
                             || rest.Equals("C", StringComparison.OrdinalIgnoreCase)
                             || rest.Equals("°C", StringComparison.OrdinalIgnoreCase)
                             || rest.Equals("C°", StringComparison.OrdinalIgnoreCase);
            if (isCelsius && int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) && parsed == degrees)
            {
                value = o.Value;
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>Enable target: the option whose value is 1 (TPM-misbound labels on ThinkPad), else the Enabled/Enable label, else the current value.</summary>
    public static bool TryResolveEnableValue(SetupQuestion q, out long value)
    {
        var byVal = q.Options.FirstOrDefault(o => o.Value == 1);
        if (byVal != null) { value = byVal.Value; return true; }
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long lbl, "Enabled", "Enable", "On"))
        {
            value = lbl;
            return true;
        }
        value = CurrentValue(q);
        return true;
    }

    /// <summary>Clamps a raw Numeric target to the recipe range AND the question's own Min/Max/Step.</summary>
    public static long ClampNumeric(SetupQuestion q, long desired, long recipeMin, long recipeMax)
    {
        long lo = recipeMin, hi = recipeMax;
        if (q.MinValue is long qlo) lo = Math.Max(lo, qlo);
        if (q.MaxValue is long qhi && qhi > 0) hi = Math.Min(hi, qhi);
        if (hi < lo) { lo = recipeMin; hi = recipeMax; }
        long v = Math.Clamp(desired, lo, hi);
        if (q.Step is long step && step > 1)
        {
            long baseLo = q.MinValue ?? lo;
            if (v > baseLo) v = baseLo + ((v - baseLo) / step) * step;
        }
        return v;
    }
}
