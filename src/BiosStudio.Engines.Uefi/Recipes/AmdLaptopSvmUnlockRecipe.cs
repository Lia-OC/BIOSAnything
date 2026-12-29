using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD laptop SVM support + SVM Lock (research/recipe-specs-laptops.md §3 L5).
/// Verified layout (NH5xVR 1.07.11A02 only): Q_0053_CDCC60 'SVM support' @ SystemConfig+0xEE
/// (GrayedOut, Disabled=0x0 / Enabled=0x1 default) and Q_0054_CDCC81 'SVM Lock' @ SystemConfig+0xEF
/// (GrayedOut, Disabled=0x0 / Enabled=0x1 default — AMD-V is on but locked). Both are GrayedOut by
/// ('Q 0x00A5' (SystemConfig+0x80) = 2 && 'Q 0x00A4' (SystemConfig+0x81) = 1), CanToggle=True.
/// uefi.virtualization-passthrough only matches IOMMU on this ROM; SVM is not in its regex.
/// Targets are resolved by option text: 'SVM support' → Enabled, 'SVM Lock' → Disabled.
/// NH50Ax has 0 SVM items (Applicable: False). Default Mode=UnlockOnly; Enable also writes the defaults.
/// Known limits: AMI Aptio V laptops are not auto-detected — no container/board marker exists.
/// </summary>
public sealed class AmdLaptopSvmUnlockRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*SVM\s+(support|Lock)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-laptop-svm-unlock";
    public override string Name => "AMD laptop SVM support + SVM Lock unlock (AMD-V)";
    public override string Description =>
        "AMD OEM laptop only (Clevo/XMG SystemConfig): unlocks and optionally sets AMD-V — 'SVM support' " +
        "(SystemConfig+0xEE, target option text Enabled) and 'SVM Lock' (SystemConfig+0xEF, target option " +
        "text Disabled; firmware default is Enabled = locked). Both are GrayedOut on NH5xVR and not covered by " +
        "uefi.virtualization-passthrough (which only matches IOMMU there). Mode=UnlockOnly (default) only " +
        "unhides both options and exports setup_var_cv / RU.efi commands; Enable also rewrites the Optimal & " +
        "Failsafe defaults. NH50Ax has no SVM items. Gate: AMD platform && IsOemLaptop && VarStoreName=" +
        "SystemConfig. Known limits: AMI Aptio V laptops are not auto-detected — no container/board marker exists.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Enable"],
            "UnlockOnly (default) only unhides SVM support / SVM Lock and exports runtime commands; Enable also " +
            "sets SVM support = Enabled and SVM Lock = Disabled in the ROM defaults."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AMD laptop SVM";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        OemLaptopGates.IsAmdLaptop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason =>
        "AMD OEM laptop only (requires IsAmdPlatform && IsOemLaptop with SystemConfig SVM questions).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q)
        && q.Kind == SetupQuestionKind.OneOf
        && q.Options.Count > 0
        && q.VarRef?.VarStoreName?.Equals("SystemConfig", StringComparison.OrdinalIgnoreCase) == true;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string name = q.Name.Trim();
        if (name.Equals("SVM support", StringComparison.OrdinalIgnoreCase))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Enabled", "Enable");
        if (name.Equals("SVM Lock", StringComparison.OrdinalIgnoreCase))
            return RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Disabled", "Disable");
        return false;
    }
}
