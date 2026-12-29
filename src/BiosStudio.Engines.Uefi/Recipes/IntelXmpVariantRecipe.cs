using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel XMP / DOCP / AEMP variant selector. The ASUS "Ai Overclock Tuner" is an 11-option OneOf on the
/// OCMR_SETTINGS varstore (Z890 HERO Q_2E13 OCMR+0x0 ; Z790 HERO the same record is Suppressed — Auto / Manual /
/// XMP I / XMP II / XMP Tweaked / D.O.C.P. I / D.O.C.P. II / D.O.C.P. Tweaked / AEMP II / ROG Certified / ROG Mode); MSI and
/// GIGABYTE call the same selector "Extreme Memory Profile(XMP)" (Setup varstore; Disabled / Profile 1 / 2 / 3 /
/// User Profile 1 / 2). "XMP Tweaked" / "AEMP II" / "ROG Certified" flip training algorithms and sub-timings
/// behind the scenes (community notes) — hence Mode=UnlockOnly default: the point is to expose the
/// selector and hand back the exact setup_var_cv line, not to silently pick a variant.
/// Not the plain XMP enable toggle (uefi.xmp-docp-expo already does Profile 1/2) — this one selects the variant.
/// </summary>
public sealed class IntelXmpVariantRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Ai\s+Overclock\s+Tuner|Extreme\s+Memory\s+Profile\s*\(XMP\))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-xmp-variant";
    public override string Name => "Intel XMP / DOCP / AEMP variant selector (Ai Overclock Tuner)";
    public override string Description =>
        "Unlocks and selects the memory-profile VARIANT on Intel boards: ASUS 'Ai Overclock Tuner' (Auto, Manual, " +
        "XMP I, XMP II, XMP Tweaked, D.O.C.P. I/II/Tweaked, AEMP II, ROG Certified, ROG Mode; OCMR_SETTINGS+0x0) " +
        "and MSI/GIGABYTE 'Extreme Memory Profile(XMP)' (Profile 1/2/3). Preset=Xmp1 (default), Xmp2, XmpTweaked, " +
        "Aemp2, RogCertified, Manual or Auto. Options are resolved by text, so each vendor's numbering is respected. " +
        "UnlockOnly (default) exposes the selector and exports the runtime command; Apply also rewrites the default.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the selector and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Profile variant", "Xmp1", ["Xmp1", "Xmp2", "XmpTweaked", "Aemp2", "RogCertified", "Manual", "Auto"],
            "Xmp1 = XMP I / Profile 1; Xmp2 = XMP II / Profile 2; XmpTweaked = XMP Tweaked; Aemp2 = AEMP II; RogCertified = ROG Certified; Manual; Auto = Auto/Disabled."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel XMP variant";
    protected override bool MatchHelpText => false;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => "Intel-only recipe (AMD boards use EXPO/DOCP through the AMD Overclocking module).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind == SetupQuestionKind.OneOf;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Xmp1").Trim();

        string[] labels = preset.ToLowerInvariant() switch
        {
            "xmp1" => ["XMP I", "XMP1", "XMP 1", "Profile 1"],
            "xmp2" => ["XMP II", "XMP2", "XMP 2", "Profile 2"],
            "xmptweaked" => ["XMP Tweaked", "XMP Tweaked Mode"],
            "aemp2" => ["AEMP II", "AEMP2", "AEMP 2"],
            "rogcertified" => ["ROG Certified"],
            "manual" => ["Manual"],
            "auto" => ["Auto", "Disabled"],
            _ => [],
        };
        if (labels.Length == 0) return false;
        return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, labels);
    }
}
