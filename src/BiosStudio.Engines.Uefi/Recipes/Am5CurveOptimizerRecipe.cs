using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM5 Curve Optimizer / Curve Shaper (research/am5-mods-deep-2026-12-27.md §11 S2): the AOD <c>Curve Optimizer</c>
/// trio, the 15-region <c>Curve Shaper</c> submenu (Zen 5) and the vendor per-core / per-CCD copies.
/// <para>
/// Verified layout (TUF B850M 1816, AodSetupRpl): <c>Curve Optimizer</c> q0xAF @+0xB6 (Disable/All Cores/Per Core/
/// <b>Per CCD=3</b>, Rpl only), <c>All Core Curve Optimizer Sign</c> 0xB0 @+0xB7, <c>… Magnitude</c> 0xB1 @+0xB8
/// (0..30), <c>Curve Shaper</c> SubmenuRef 0xAB (15 regions, OneOf stride 3 from q0xB2 @+0x1D9: region, Sign = +1,
/// Magnitude = +2). ASUS OCMR adds <c>Curve Optimizer</c> (Auto/All Cores/Per Core/Per CCD), <c>Core 0..63 Curve
/// Optimizer Sign/Magnitude</c> and <c>CCD 0/1 Curve Optimizer Sign/Magnitude</c>; MSI <c>Setup</c> adds
/// <c>Core 0..15</c> + <c>CCD 0/1</c>. GB/ASRock carry no per-core or per-CCD copy. Every value is resolved by option
/// TEXT / numeric range, never by the documented offsets.
/// </para>
/// <para>
/// Modes: <c>UnlockOnly</c> (default — unhides the trio, the Shaper submenu, the 15 region triplets and the vendor
/// per-core / per-CCD copies, exports runtime commands with the current defaults); <c>AllCoreNeg</c> (Curve Optimizer
/// = All Cores, Sign = Negative, Magnitude = <c>Magnitude</c>); <c>PerCcdNeg</c> (Curve Optimizer = Per CCD plus
/// <c>CCD 0/1</c> sign+magnitude from <c>Ccd0</c>/<c>Ccd1</c>); <c>ShaperBand</c> (one Shaper region triplet set to
/// Enable + Sign + Magnitude from <c>ShaperRegion</c>/<c>ShaperMagnitude</c>).
/// </para>
/// </summary>
public sealed class Am5CurveOptimizerRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(Curve Optimizer|All Core Curve Optimizer Sign|All Core Curve Optimizer Magnitude|Curve Shaper" +
        @"|(Min|Low|Med|High|Max) Frequency - (Low|Med|High) Temperature( Sign| Magnitude)?" +
        @"|GFX Curve Optimizer|CCD \d Curve Optimizer (Sign|Magnitude)|Core \d+ Curve Optimizer (Sign|Magnitude))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RegionPattern = new(
        @"^(Min|Low|Med|High|Max) Frequency - (Low|Med|High) Temperature( Sign| Magnitude)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> Modes = ["UnlockOnly", "AllCoreNeg", "PerCcdNeg", "ShaperBand"];

    public override string Id => "uefi.am5-curve-optimizer";
    public override string Name => "AM5 Curve Optimizer, Curve Shaper & per-core / per-CCD CO unlock";
    public override string Description =>
        "AM5 (Zen 4/5) Curve Optimizer surface: AOD 'Curve Optimizer' (Disable/All Cores/Per Core/Per CCD - the " +
        "Per CCD option exists only in AodSetupRpl), 'All Core Curve Optimizer Sign' + '… Magnitude' (0..30), the " +
        "'Curve Shaper' submenu with its 15 regions x (Auto/Enable/Disable + Sign + Magnitude) and the vendor " +
        "per-core / per-CCD copies (ASUS OCMR 'Core 0..63' + 'CCD 0/1', MSI Setup 'Core 0..15' + 'CCD 0/1'). " +
        "Mode=UnlockOnly (default) unhides everything and exports runtime commands with the current defaults; " +
        "AllCoreNeg sets Curve Optimizer=All Cores, Sign=Negative, Magnitude=<Magnitude>; PerCcdNeg sets Curve " +
        "Optimizer=Per CCD and CCD 0/1 sign+magnitude from Ccd0/Ccd1; ShaperBand sets one Shaper region triplet " +
        "(ShaperRegion / ShaperMagnitude) to Enable + Sign + Magnitude. All values resolve by option text. " +
        "Risk=Warning (a -30 offset on a weak CCX is a no-POST, cleared by CMOS). Per-core CO is unlocked but never " +
        "written (per-silicon).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Preset", "UnlockOnly", Modes,
            "UnlockOnly (default) = unhide + runtime commands only; AllCoreNeg = All Cores negative offset of Magnitude; PerCcdNeg = Per CCD with CCD 0/1 offsets from Ccd0/Ccd1; ShaperBand = enable one Curve Shaper region at ShaperMagnitude."),
        new("Magnitude", "All-core magnitude (0..30)", "20", null,
            "Magnitude for Mode=AllCoreNeg (0..30; ASUS OCMR copies allow up to 60). Sign is Negative."),
        new("Ccd0", "CCD 0 offset (signed, or Keep)", "Keep", null,
            "Signed magnitude for 'CCD 0 Curve Optimizer Sign/Magnitude' in Mode=PerCcdNeg, e.g. -20 (Negative, 20) or +10 (Positive, 10)."),
        new("Ccd1", "CCD 1 offset (signed, or Keep)", "Keep", null,
            "Signed magnitude for 'CCD 1 Curve Optimizer Sign/Magnitude' in Mode=PerCcdNeg."),
        new("ShaperRegion", "Curve Shaper region (or Keep)", "Keep", null,
            "Region for Mode=ShaperBand, matched by name: 'Min|Low|Med|High|Max Frequency - Low|Med|High Temperature' (a unique fragment such as 'Max Frequency - High Temperature' or 'max high' also works)."),
        new("ShaperMagnitude", "Curve Shaper offset (signed, or Keep)", "Keep", null,
            "Signed magnitude for Mode=ShaperBand, e.g. -15 (Negative sign, magnitude 15); the region's Auto/Enable/Disable OneOf is set to Enable."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 Curve Optimizer";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Magnitude={RecipeSetupHelpers.GetParam(p, "Magnitude", "20")}, " +
        $"Ccd0={RecipeSetupHelpers.GetParam(p, "Ccd0", "Keep")}, Ccd1={RecipeSetupHelpers.GetParam(p, "Ccd1", "Keep")}, " +
        $"ShaperRegion={RecipeSetupHelpers.GetParam(p, "ShaperRegion", "Keep")}, ShaperMagnitude={RecipeSetupHelpers.GetParam(p, "ShaperMagnitude", "Keep")}";

    private enum Knob { CurveOptimizer, AllCoreSign, AllCoreMagnitude, ShaperSubmenu, ShaperRegion, ShaperSign, ShaperMagnitude, Gfx, CcdSign, CcdMagnitude, CoreSign, CoreMagnitude }

    private static Knob? Classify(SetupQuestion q)
    {
        string n = CleanName(q);
        if (n.Equals("Curve Optimizer", StringComparison.OrdinalIgnoreCase)) return Knob.CurveOptimizer;
        if (n.Equals("All Core Curve Optimizer Sign", StringComparison.OrdinalIgnoreCase)) return Knob.AllCoreSign;
        if (n.Equals("All Core Curve Optimizer Magnitude", StringComparison.OrdinalIgnoreCase)) return Knob.AllCoreMagnitude;
        if (n.Equals("Curve Shaper", StringComparison.OrdinalIgnoreCase)) return Knob.ShaperSubmenu;
        if (n.Equals("GFX Curve Optimizer", StringComparison.OrdinalIgnoreCase)) return Knob.Gfx;
        if (RegionPattern.IsMatch(n))
            return n.EndsWith(" Sign", StringComparison.OrdinalIgnoreCase) ? Knob.ShaperSign
                : n.EndsWith(" Magnitude", StringComparison.OrdinalIgnoreCase) ? Knob.ShaperMagnitude
                : Knob.ShaperRegion;
        if (n.StartsWith("CCD ", StringComparison.OrdinalIgnoreCase))
            return n.EndsWith("Sign", StringComparison.OrdinalIgnoreCase) ? Knob.CcdSign : Knob.CcdMagnitude;
        if (n.StartsWith("Core ", StringComparison.OrdinalIgnoreCase))
            return n.EndsWith("Sign", StringComparison.OrdinalIgnoreCase) ? Knob.CoreSign : Knob.CoreMagnitude;
        return null;
    }

    private static bool IsPerCcdMode(string mode) => mode.Equals("PerCcdNeg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Question name without the " Sign" / " Magnitude" suffix of a Curve Shaper region triplet.</summary>
    private static string ShaperBase(string name)
    {
        if (name.EndsWith(" Sign", StringComparison.OrdinalIgnoreCase)) return name[..^5].Trim();
        if (name.EndsWith(" Magnitude", StringComparison.OrdinalIgnoreCase)) return name[..^10].Trim();
        return name.Trim();
    }

    private static bool RegionMatches(string wanted, string region)
    {
        string w = Regex.Replace(wanted.Trim().Replace('_', ' '), @"\s+", " ");
        if (w.Length < 3) return false;
        if (region.Equals(w, StringComparison.OrdinalIgnoreCase)) return true;
        if (region.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        var tokens = w.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0 && tokens.All(t => t.Length >= 2 && region.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static string SignLabel(long signed) => signed < 0 ? "Negative" : "Positive";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        Knob? knob = Classify(q);
        if (knob is null) return false;

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        if (mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase)) return TryCurrent(q, out target);

        string name = CleanName(q);

        if (mode.Equals("AllCoreNeg", StringComparison.OrdinalIgnoreCase))
        {
            string magRaw = RecipeSetupHelpers.GetParam(parameters, "Magnitude", "20");
            if (!TryNumberParam(magRaw, out long mag) || mag < 0 || mag > 60)
            {
                note = $"Magnitude '{magRaw}' is outside 0..60";
                return false;
            }
            switch (knob.Value)
            {
                case Knob.CurveOptimizer:
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "All Cores"))
                    {
                        target = new Am5Target(v, true);
                        return true;
                    }
                    note = "selector has no 'All Cores' option";
                    return false;
                case Knob.AllCoreSign:
                    if (mag == 0) return TryCurrent(q, out target);
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long sv, "Negative"))
                    {
                        target = new Am5Target(sv, true);
                        return true;
                    }
                    note = "sign selector has no 'Negative' option";
                    return false;
                case Knob.AllCoreMagnitude:
                    if (q.Kind != SetupQuestionKind.Numeric) { note = "magnitude is not numeric on this store"; return false; }
                    if (!TryFitNumeric(q, mag, out long nv, out bool rewrite, out note)) return false;
                    target = new Am5Target(nv, rewrite);
                    return true;
                default:
                    return TryCurrent(q, out target);
            }
        }

        if (IsPerCcdMode(mode))
        {
            switch (knob.Value)
            {
                case Knob.CurveOptimizer:
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "Per CCD"))
                    {
                        target = new Am5Target(v, true);
                        return true;
                    }
                    note = "no 'Per CCD' option on this selector (AodSetupRpl / ASUS OCMR / MSI Setup only; AodSetupStx/Phx and GB/ASRock lack it)";
                    return false;
                case Knob.CcdSign:
                case Knob.CcdMagnitude:
                {
                    bool ccd1 = name.StartsWith("CCD 1", StringComparison.OrdinalIgnoreCase);
                    string raw = RecipeSetupHelpers.GetParam(parameters, ccd1 ? "Ccd1" : "Ccd0", "Keep");
                    if (IsKeep(raw)) return TryCurrent(q, out target);
                    if (!TrySignedParam(raw, out long signed) || Math.Abs(signed) > 60)
                    {
                        note = $"{(ccd1 ? "Ccd1" : "Ccd0")} '{raw}' is not a signed offset in -60..60";
                        return false;
                    }
                    if (knob.Value == Knob.CcdSign)
                    {
                        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long sv, SignLabel(signed)))
                        {
                            target = new Am5Target(sv, true);
                            return true;
                        }
                        note = $"sign selector has no '{SignLabel(signed)}' option";
                        return false;
                    }
                    if (q.Kind != SetupQuestionKind.Numeric) { note = "CCD magnitude is not numeric on this store"; return false; }
                    if (!TryFitNumeric(q, Math.Abs(signed), out long nv, out bool rewrite, out note)) return false;
                    target = new Am5Target(nv, rewrite);
                    return true;
                }
                default:
                    return TryCurrent(q, out target);
            }
        }

        if (mode.Equals("ShaperBand", StringComparison.OrdinalIgnoreCase))
        {
            string regionRaw = RecipeSetupHelpers.GetParam(parameters, "ShaperRegion", "Keep");
            string shaperRaw = RecipeSetupHelpers.GetParam(parameters, "ShaperMagnitude", "Keep");
            if (IsKeep(regionRaw) || IsKeep(shaperRaw))
            {
                note = "ShaperBand needs ShaperRegion and ShaperMagnitude";
                return TryCurrent(q, out target);
            }
            if (!TrySignedParam(shaperRaw, out long signed) || Math.Abs(signed) > 60)
            {
                note = $"ShaperMagnitude '{shaperRaw}' is not a signed offset in -60..60";
                return TryCurrent(q, out target);
            }
            if (knob.Value is not (Knob.ShaperRegion or Knob.ShaperSign or Knob.ShaperMagnitude))
                return TryCurrent(q, out target);
            if (!RegionMatches(regionRaw, ShaperBase(name)))
                return TryCurrent(q, out target);
            switch (knob.Value)
            {
                case Knob.ShaperRegion:
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long ev, "Enable"))
                    {
                        target = new Am5Target(ev, true);
                        return true;
                    }
                    note = "Shaper region selector has no 'Enable' option";
                    return false;
                case Knob.ShaperSign:
                    if (signed == 0) return TryCurrent(q, out target);
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long sv, SignLabel(signed)))
                    {
                        target = new Am5Target(sv, true);
                        return true;
                    }
                    note = $"sign selector has no '{SignLabel(signed)}' option";
                    return false;
                case Knob.ShaperMagnitude:
                    if (q.Kind != SetupQuestionKind.Numeric) { note = "Shaper magnitude is not numeric on this store"; return false; }
                    if (!TryFitNumeric(q, Math.Abs(signed), out long nv, out bool rewrite, out note)) return false;
                    target = new Am5Target(nv, rewrite);
                    return true;
            }
        }

        return TryCurrent(q, out target);
    }

    /// <summary>Mode=ShaperBand with a ShaperRegion that names no region on this board rejects the whole image.</summary>
    protected override string? RejectMatches(IReadOnlyList<SetupQuestion> matches, IReadOnlyDictionary<string, string>? parameters)
    {
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        if (!mode.Equals("ShaperBand", StringComparison.OrdinalIgnoreCase)) return null;
        string region = RecipeSetupHelpers.GetParam(parameters, "ShaperRegion", "Keep");
        string mag = RecipeSetupHelpers.GetParam(parameters, "ShaperMagnitude", "Keep");
        if (IsKeep(region) || IsKeep(mag)) return null;
        var names = matches.Where(q => RegionPattern.IsMatch(CleanName(q)))
            .Select(q => ShaperBase(CleanName(q))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!names.Any(n => RegionMatches(region, n)))
            return $"No Curve Shaper region matches ShaperRegion='{region}'. Regions on this image: {string.Join("; ", names)}.";
        return null;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "A negative Curve Optimizer offset of -20..-30 on a weak CCX is a no-POST; recover with a CMOS clear (the values live in the AOD/CBS NVRAM variable, so a clear resets them). Start at -10..-15.";
        yield return "Per CCD (option 3) exists only in AodSetupRpl and the ASUS OCMR / MSI Setup copies; AodSetupStx/Phx and GB/ASRock carry no per-CCD copy, so Mode=PerCcdNeg only sets the selector there.";
        yield return "Curve Shaper is Zen 5 only: present in every AOD store on AGESA 1.2.0.x+ but ignored by Ryzen 7000. A Shaper region is Auto/Enable/Disable + Sign + Magnitude (15 regions x 3).";
        yield return "Per-core CO (ASUS OCMR 'Core 0..63 Curve Optimizer Sign/Magnitude', MSI Setup 'Core 0..15') is unlocked by this recipe but never written - per-core offsets are per-silicon.";
        yield return "ASUS enumerates the AOD/CBS forms three times (AodSetupRpl/Stx/Phx + OCMR): the preview dedupes by (VarStore, byte offset, kind, width, option list) so each physical control is listed once, but the same name still appears once per store.";
    }
}
