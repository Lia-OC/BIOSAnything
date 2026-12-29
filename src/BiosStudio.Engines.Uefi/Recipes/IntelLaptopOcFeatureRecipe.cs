using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel laptop "OverClocking Feature" → Enabled — the hidden Intel undervolt/OC menu
/// (research/recipe-specs-laptops.md §3 L4).
/// Verified layout: ThinkPad T580 1.44 Q_111E_3C9BC8 @ CpuSetup+0x1AC (Normal, no default set) with
/// two options: 0 = "Press F10 " (Disabled), 1 = TPM-misbound sentence (Enabled). All five voltage/OC
/// submenus (Processor, GT, Uncore, Voltage PLL Trim Controls, Platform Voltage Overrides) plus XTU
/// Interface are suppressed solely by "when 'OverClocking Feature' is 'Press F10 '".
/// The label is NEVER resolved by text (TPM-misbound): the target is the option with numeric value 1.
/// Desktop Z790 also has an "OverClocking Feature" @ CpuSetup+0x1DA (already Enabled) — the recipe is
/// gated on IsOemLaptop && Intel so it never shows there. On T580 the set-default write is refused by
/// the protected-range guard (6 hardware-protected ranges: Intel FIT Table, Startup ACM, FIT IBB…), so
/// ship UnlockOnly default + runtime setup_var line; --force / AllowProtectedRangeOverride = SPI
/// programmer + BiosGuard risk. Pair with Overclocking Lock → 0 (CpuSetup+0xEB, uefi.cfg-oc-lock-unlock)
/// and keep VR Current Limit / IccMax sane.
/// Known limits: AMI Aptio V laptops are not auto-detected — no container/board marker exists; Acer 2.22
/// (Q_1574_C9542B @ CpuSetup+0x1D9) has 0 name hits until the E8 string-binding fix lands.
/// </summary>
public sealed class IntelLaptopOcFeatureRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*OverClocking Feature\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-laptop-oc-feature";
    public override string Name => "Intel laptop OverClocking Feature → Enabled (hidden OC/undervolt menu)";
    public override string Description =>
        "Intel OEM laptop only: unlocks and enables 'OverClocking Feature' (ThinkPad T580 CpuSetup+0x1AC; " +
        "option value 1 = Enabled, never resolved by its TPM-misbound label), which reveals the Processor / " +
        "GT / Uncore voltage offsets, Voltage PLL Trim Controls, Platform Voltage Overrides and XTU Interface " +
        "submenus. Mode=UnlockOnly (default) unhides the switch and exports the setup_var_cv CpuSetup:0x1AC " +
        "runtime command; Enable also rewrites the default. On ThinkPad T580 the ROM write is refused by the " +
        "protected-range guard (Intel FIT Table / Startup ACM / FIT IBB) — do not override unless you have an " +
        "SPI programmer and accept BiosGuard risk. Pair with Overclocking Lock → 0 (uefi.cfg-oc-lock-unlock) " +
        "and keep VR Current Limit / IccMax sane. Gate: IsOemLaptop && Intel (desktop Z790 also carries " +
        "'OverClocking Feature' @ CpuSetup+0x1DA). Known limits: AMI Aptio V laptops are not auto-detected — " +
        "no container/board marker exists; Acer 2.22 has 0 name hits (E8 string-binding).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Enable"],
            "UnlockOnly (default) only unhides 'OverClocking Feature' and exports runtime commands; Enable also " +
            "sets Optimal/Failsafe default to value 1 (on T580 the rebuild is blocked by the protected-range guard)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel OverClocking Feature";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        OemLaptopGates.IsIntelLaptop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason =>
        "Intel OEM laptop only: desktop AMI Z790 also exposes 'OverClocking Feature' and is rejected by the IsOemLaptop gate.";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q)
        && q.Kind == SetupQuestionKind.OneOf
        && q.Options.Count == 2;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        // Target by numeric value 1 (Enabled). T580 labels are TPM-misbound ("Press F10 " = Disabled,
        // "A configuration change … TPM …" = Enabled) so never resolve by label text.
        var byValue = q.Options.FirstOrDefault(o => o.Value == 1);
        if (byValue != null) { value = byValue.Value; return true; }
        if (HasEnableOption(q)) { value = RecipeSetupHelpers.ResolveEnabledValue(q); return true; }
        return false;
    }
}
