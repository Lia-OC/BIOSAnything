using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD laptop Max Voltage Offset — the CBS "SMU Common Options" laptop-only CPU voltage ceiling
/// (research/recipe-specs-laptops.md §3 L2; help text: "Limit maximum CPU voltage for compact coolers,
/// small form factor, or performance tuning.").
/// Verified layout: NH50Ax RTR2 Q_00E8_152A059 @ AmdSetup+0x244 (Suppressed), NH5xVR 1.07.11A02
/// Q_0103_152984F @ AmdSetup+0x24B (Suppressed); options Auto=0x0 default, 25=0x19, 50=0x32,
/// 75=0x4B, 100=0x64. NH5xVR write path proven: set-default 0x0103 optimal 25 → SizePreserved=True,
/// Verification=PASS, re-search shows 25=0x19 default (so Apply/CapNN is allowed).
/// Targets are resolved by option TEXT ("Auto" / "NN"), never by value guess. Default Mode=UnlockOnly;
/// Cap25/50/75/100 and Auto set the ROM default. Not present on desktop ASUS B850M.
/// Known limits: AMI Aptio V laptops are not auto-detected — no container/board marker exists.
/// </summary>
public sealed class AmdLaptopMaxVoltageOffsetRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*Max Voltage Offset\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-laptop-max-voltage-offset";
    public override string Name => "AMD laptop Max Voltage Offset (CBS SMU CPU voltage cap)";
    public override string Description =>
        "AMD OEM laptop only (Clevo/XMG CBS 'SMU Common Options'): unlocks and optionally caps the CPU " +
        "maximum voltage via 'Max Voltage Offset' (AmdSetup+0x244 on NH50Ax, +0x24B on NH5xVR; options " +
        "Auto / 25 / 50 / 75 / 100 mV-equivalent steps). A lower cap reduces voltage and heat on compact " +
        "coolers at the cost of boost. Options are resolved by option text (Auto / NN). Mode=UnlockOnly " +
        "(default) only unhides the option and exports setup_var_cv / amisetupwriter commands; Auto / " +
        "Cap25 / Cap50 / Cap75 / Cap100 rewrite the Optimal & Failsafe default (set-default verified PASS " +
        "on NH5xVR: 25=0x19). Gate: AMD platform && IsOemLaptop && VarStoreName=AmdSetup. Known limits: " +
        "AMI Aptio V laptops are not auto-detected — no container/board marker exists.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly",
            ["UnlockOnly", "Auto", "Cap25", "Cap50", "Cap75", "Cap100"],
            "UnlockOnly (default) only unhides the option and exports runtime commands; Auto resets the cap " +
            "to the Auto option; Cap25/Cap50/Cap75/Cap100 select the option whose text is 25/50/75/100."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AMD laptop Max Voltage Offset";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        OemLaptopGates.IsAmdLaptop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason =>
        "AMD OEM laptop only (requires IsAmdPlatform && IsOemLaptop with AmdSetup questions).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q)
        && q.Kind == SetupQuestionKind.OneOf
        && q.Options.Count > 0
        && q.VarRef?.VarStoreName?.Equals("AmdSetup", StringComparison.OrdinalIgnoreCase) == true;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        if (mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase))
            return LaptopOptionHelpers.TryCurrentOptionValue(q, out value);

        if (mode.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return LaptopOptionHelpers.TryResolveExact(q, out value, "Auto");

        if (mode.StartsWith("Cap", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(mode.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out long cap))
            return LaptopOptionHelpers.TryResolveNumberLabel(q, cap, out value);

        return false;
    }
}
