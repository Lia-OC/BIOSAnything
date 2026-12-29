using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unhides the Intel "OverClocking Performance Menu" on 100–500-series consumer ASUS boards
/// (Z170 … Z590, B560/H570), plus the reference OC knobs it contains
/// (research/recipe-specs-intel-300-500.md §4 C5):
///   • "OverClocking Performance Menu" SubmenuRef (Advanced form; literal suppression (0 == 0) on Z590);
///   • "OverClocking Feature" OneOf (CpuSetup+0x19E on Z590 — master switch for Unlimited ICCMAX,
///     Per-core HT Disable, PVD Ratio Threshold, PLL Max Banding Ratio and Core N Max Ratio);
///   • "Unlimited ICCMAX" (CpuSetup+0x29C, 400/500 only), "Per-core HT Disable" (CpuSetup+0x209, 0..511),
///     "BCLK Aware Adaptive Voltage" (CpuSetup+0x1EA), "WDT Enable" (PchSetup+0x25).
/// Default Mode=UnlockOnly. On Mode=Apply the master switch 'OverClocking Feature'=Enabled and
/// 'Unlimited ICCMAX'=Enabled are written by default (OverClockingFeature=Enabled / UnlimitedIccmax=true);
/// PerCoreHtDisable / BclkAwareAdaptiveVoltage / Wdt are only written when supplied.
/// </summary>
public sealed class IntelOverclockingMenuRecipe : IntelConsumerRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(OverClocking\s+Performance\s+Menu|OverClocking\s+Feature|Per-core\s+HT\s+Disable|Unlimited\s+ICCMAX|BCLK\s+Aware\s+Adaptive\s+Voltage|WDT\s+Enable)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-overclocking-menu";
    public override string Name => "Intel OverClocking Performance Menu unlock";
    public override string Description =>
        "Unhides the reference Intel 'OverClocking Performance Menu' submenu and its controls on Z170–Z590 / B560 / H570 " +
        "consumer ASUS boards: 'OverClocking Feature' (CpuSetup+0x19E on Z590), 'Unlimited ICCMAX' (CpuSetup+0x29C, " +
        "400/500-series), 'Per-core HT Disable' (CpuSetup+0x209, 0..511 bitmask), 'BCLK Aware Adaptive Voltage' " +
        "(CpuSetup+0x1EA) and 'WDT Enable' (PchSetup+0x25). Mode=UnlockOnly (default) is a pure unhide + " +
        "runtime-command export; Mode=Apply sets 'OverClocking Feature'=Enabled and 'Unlimited ICCMAX'=Enabled by " +
        "default (OverClockingFeature / UnlimitedIccmax params) and writes Per-core HT Disable / BCLK Aware Adaptive " +
        "Voltage / WDT only when supplied. Options are resolved by text (BCLK Aware is Auto/Enabled/Disabled on " +
        "Z170/Z270 and Disabled/Enabled on 400/500).";
    public override ModRecipeCategory Category => ModRecipeCategory.Unlock;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the OC menu and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the parameters you supply."),
        new("OverClockingFeature", "OverClocking Feature", "Enabled", ["Enabled", "Disabled", "Leave"],
            "Enabled (default on Apply) sets the master switch 'OverClocking Feature'=Enabled; Leave keeps the ROM default."),
        new("UnlimitedIccmax", "Unlimited ICCMAX", "true", ["true", "false", "Leave"],
            "true (default on Apply) sets 'Unlimited ICCMAX'=Enabled; false sets Disabled; Leave keeps the ROM default."),
        new("PerCoreHtDisable", "Per-core HT Disable bitmask", "-1",
            Description: "0..511 bitmask written to 'Per-core HT Disable' (clamped to maxValue). -1 = leave unchanged."),
        new("BclkAwareAdaptiveVoltage", "BCLK Aware Adaptive Voltage", "Leave", ["Leave", "Enabled", "Disabled"],
            "Sets 'BCLK Aware Adaptive Voltage' by option text; Leave keeps the ROM default."),
        new("Wdt", "WDT Enable", "Leave", ["Leave", "Enabled", "Disabled"],
            "Sets 'WDT Enable' by option text; Leave keeps the ROM default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel OverClocking Performance Menu";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        if (!IntelConsumerGates.IsIntelConsumerDesktop(image, image.Setup as UefiSetupModel)) return false;
        if (image.Setup is not UefiSetupModel setup) return false;
        return IntelConsumerGates.HasQuestionNamed(setup, "OverClocking Performance Menu")
               || IntelConsumerGates.HasQuestionNamed(setup, "OverClocking Feature");
    }
    protected override string PlatformRejectReason =>
        IntelConsumerGates.RejectReason + " Requires the 'OverClocking Performance Menu' / 'OverClocking Feature' item.";

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (q.Kind == SetupQuestionKind.SubmenuRef)
            return q.Name.Trim().Equals("OverClocking Performance Menu", StringComparison.OrdinalIgnoreCase);
        return base.MatchesQuestion(q);
    }

    private static long ResolveOnOffParam(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, string key, string defaultVal)
    {
        string p = RecipeSetupHelpers.GetParam(parameters, key, defaultVal);
        if (IntelConsumerGates.IsLeave(p)) return IntelConsumerGates.DefaultTarget(q);
        bool wantOn = key.Equals("UnlimitedIccmax", StringComparison.OrdinalIgnoreCase)
            ? IntelConsumerGates.IsTrue(p)
            : p.Equals("Enabled", StringComparison.OrdinalIgnoreCase) || p.Equals("Enable", StringComparison.OrdinalIgnoreCase);
        return IntelConsumerGates.TryOnOff(q, wantOn, out long v) ? v : IntelConsumerGates.DefaultTarget(q);
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Kind == SetupQuestionKind.SubmenuRef)
        {
            value = 0;
            return true;
        }

        string n = q.Name.Trim();

        if (n.Equals("OverClocking Feature", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOnOffParam(q, parameters, "OverClockingFeature", "Enabled");
            return true;
        }
        if (n.Equals("Unlimited ICCMAX", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOnOffParam(q, parameters, "UnlimitedIccmax", "true");
            return true;
        }
        if (n.Equals("Per-core HT Disable", StringComparison.OrdinalIgnoreCase))
        {
            int mask = IntelConsumerGates.IntParam(parameters, "PerCoreHtDisable");
            value = mask >= 0 ? IntelConsumerGates.ClampToQuestion(q, mask) : IntelConsumerGates.DefaultTarget(q);
            return true;
        }
        if (n.Equals("BCLK Aware Adaptive Voltage", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOnOffParam(q, parameters, "BclkAwareAdaptiveVoltage", "Leave");
            return true;
        }
        if (n.Equals("WDT Enable", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveOnOffParam(q, parameters, "Wdt", "Leave");
            return true;
        }

        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
