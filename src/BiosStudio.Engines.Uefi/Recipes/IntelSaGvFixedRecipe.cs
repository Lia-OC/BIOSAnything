using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel SA GV / SAGV policy — System Agent Geyserville frequency switching. Disabling it pins the MRC to a
/// single operating point, which is the community requirement for a deterministic memory training run
/// (community preset; "SA GV Disabled = one MRC operating point").
/// Matched questions (verified):
///   ASUS Z890 HERO  SAGV Q_04CF / Q_08B3 SaSetup+0x217  (Disabled / Enabled)
///   ASUS Z790 HERO  SA GV Q_0236 / Q_05FE SaSetup+0x1F3 (Disabled / Enabled / Fixed to 1st..4th Point, Enabled=5)
///   MSI  Z690 ACE   SA GV Q_276B SaSetup+0x1F1 (6 options: Disabled/Enabled/Fixed to 1st..4th Point)
///                   + GrayedOut copy Q_1253 Setup+0xF0F (Disabled/Enabled/Auto=6)
///   GB Z790 ELITE   SA GV SaSetup+0x1F1 (same 6-option list)
/// Preset=Disabled (default) / Enabled / Fixed1st..Fixed4th. On boards that do not offer "Fixed to nth Point"
/// (ASUS only has Disabled/Enabled) the Fixed* presets resolve to Disabled — on those boards SA GV has no
/// per-point selector at all, so Disabled is the only single-point choice. Options are resolved by text
/// (MSI numbers Enabled=5, GB numbers Auto differently). Default Mode=UnlockOnly.
/// </summary>
public sealed class IntelSaGvFixedRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(@"^\s*SA\s*GV\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-sa-gv-fixed";
    public override string Name => "Intel SA GV / SAGV: single-point memory frequency policy";
    public override string Description =>
        "Unlocks and sets Intel SA GV / SAGV (System Agent Geyserville) to one memory operating point. " +
        "Preset=Disabled (default) selects 'Disabled'; Fixed1st..Fixed4th select 'Fixed to 1st..4th Point' where the " +
        "board offers them (MSI/GB 6-option list: Disabled/Enabled/Fixed to 1st-4th Point; ASUS only has " +
        "Disabled/Enabled, so Fixed* falls back to Disabled there); Enabled selects 'Enabled'. " +
        "Deterministic MRC training for RAM OC — see research/memory-oc-community-methods.md §4 R7.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knob and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "SA GV policy", "Disabled", ["Disabled", "Enabled", "Fixed1st", "Fixed2nd", "Fixed3rd", "Fixed4th"],
            "Disabled = one MRC operating point (memory OC default); Fixed1st-Fixed4th = 'Fixed to nth Point' where offered (else Disabled); Enabled = rebuild the default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel SA GV / SAGV";
    protected override bool MatchHelpText => false;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => "Intel-only recipe (AMD uses UCLK DIV1 MODE / FCLK dividers instead of SA GV).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    private static bool TryLabel(SetupQuestion q, out long value, params string[] labels)
    {
        value = 0;
        return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, labels);
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Disabled").Trim();

        if (preset.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            return TryLabel(q, out value, "Enabled", "Enable", "On");

        if (preset.StartsWith("Fixed", StringComparison.OrdinalIgnoreCase))
        {
            string nth = preset.Length > 5 ? preset[5..] : "1"; // "1st" / "2nd" / "3rd" / "4th"
            if (TryLabel(q, out value, $"Fixed to {nth} Point", $"Fixed to {nth} point", $"Fixed {nth} Point"))
                return true;
            // ASUS SAGV has no per-point selector: Disabled is the single-operating-point equivalent.
            return TryLabel(q, out value, "Disabled", "Disable");
        }

        return TryLabel(q, out value, "Disabled", "Disable", "Off");
    }
}
