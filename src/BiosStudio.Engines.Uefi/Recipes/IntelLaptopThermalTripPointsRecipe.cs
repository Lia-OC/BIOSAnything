using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel laptop BIOS fan curve — Active Trip Point 0/1 temperatures + their Fan Speed numerics,
/// the Active Trip Points enable and CPU Fan Speed (research/recipe-specs-laptops.md §3 L3).
/// Verified layout: ThinkPad T580 1.44 — Active Trip Point 0 @ Setup+0x2C8 (15..119 C, 71 C default),
/// AP0 Fan Speed +0x2CA (0..100), AP1 +0x2C7 (55 C default), AP1 Fan Speed +0x2C9, Active Trip Points
/// +0x2D0 (TPM-misbound labels, value 1 = enabled), CPU Fan Speed +0x2DE (1..100).
/// MSI Claw E1T41IMS — AP0 @ Setup+0x732 (40..110 C, 70 C default, Disabled=0x7F), speeds +0x734/+0x733,
/// AP1 +0x731, Active Trip Points +0x73A, CPU Fan Speed +0x74A.
/// The question names also match desktop Z790 boards, so the recipe is gated on IsOemLaptop && Intel
/// (desktop AMI wrappers are rejected). Temperatures resolve by option text ("NN C"), never by value;
/// fan speeds are clamped to 0..100 (CPU Fan Speed 1..100) and to the question's own Min/Max.
/// Mode=UnlockOnly (default); Aggressive = AP1 47 C / 100 %, AP0 71 C / 100 %, CPU fan 100 %;
/// Quiet = AP1 55 C / 30 %, AP0 75 C / 50 %, CPU fan 40 %; Custom reads TripPoint1_C/TripPoint0_C/
/// FanSpeed1_Pct/FanSpeed0_Pct/CpuFanSpeed_Pct. Known limits: AMI Aptio V laptops (MSI Claw, ASUS .CAP)
/// are not auto-detected — no container/board marker exists; Acer's mis-bound IP4_CONFIG2 strings are
/// skipped until the E8 string-binding fix lands.
/// </summary>
public sealed class IntelLaptopThermalTripPointsRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Active Trip Point [01]|Active Trip Point [01] Fan Speed|Active Trip Points|CPU Fan Speed)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-laptop-thermal-trip-points";
    public override string Name => "Intel laptop thermal trip points + fan speeds (BIOS fan curve)";
    public override string Description =>
        "Intel OEM laptop only: unlocks and sets the BIOS fan curve — 'Active Trip Point 0/1' temperature " +
        "trip points (resolved by option text 'NN C'), their 'Fan Speed' percentages, the 'Active Trip Points' " +
        "enable and 'CPU Fan Speed' (ThinkPad T580 Setup+0x2C8..+0x2DE, MSI Claw Setup+0x731..+0x74A). " +
        "Presets: Aggressive (AP1 47 C / 100 %, AP0 71 C / 100 %, CPU fan 100 %), Quiet (AP1 55 C / 30 %, " +
        "AP0 75 C / 50 %, CPU fan 40 %), Custom (TripPoint1_C, TripPoint0_C, FanSpeed1_Pct, FanSpeed0_Pct, " +
        "CpuFanSpeed_Pct). Fan speeds are clamped 0..100 (CPU Fan Speed 1..100) and to the ROM's own Min/Max; " +
        "trip points outside the ROM's option list are refused. Mode=UnlockOnly (default) only unhides the " +
        "options + exports setup_var_cv / RU.efi commands. Thermal risk: verify temperatures on the real " +
        "machine. Gate: IsOemLaptop && Intel (the names alone match desktop Z790 boards). Known limits: " +
        "AMI Aptio V laptops (MSI Claw / ASUS .CAP) are not auto-detected — no container/board marker exists; " +
        "Acer IP4_CONFIG2 speed strings are mis-bound and skipped until E8. Listed under Known limits: HP 840 G6.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Aggressive", "Quiet", "Custom"],
            "UnlockOnly (default) only unhides the options and exports runtime commands; Aggressive = AP1 47 C / " +
            "100 %, AP0 71 C / 100 %, CPU fan 100 %; Quiet = AP1 55 C / 30 %, AP0 75 C / 50 %, CPU fan 40 %; " +
            "Custom uses the TripPoint*/FanSpeed*/CpuFanSpeed_Pct parameters."),
        new("TripPoint1_C", "Active Trip Point 1 (C)", "47", null,
            "Trip point 1 temperature for Mode=Custom (must exist in the ROM's option list; never below 45 C recommended)."),
        new("TripPoint0_C", "Active Trip Point 0 (C)", "71", null,
            "Trip point 0 temperature for Mode=Custom (must exist in the ROM's option list)."),
        new("FanSpeed1_Pct", "Active Trip Point 1 Fan Speed (%)", "100", null,
            "Fan speed for trip point 1 in Mode=Custom (clamped 0..100)."),
        new("FanSpeed0_Pct", "Active Trip Point 0 Fan Speed (%)", "100", null,
            "Fan speed for trip point 0 in Mode=Custom (clamped 0..100)."),
        new("CpuFanSpeed_Pct", "CPU Fan Speed (%)", "100", null,
            "CPU fan speed in Mode=Custom (clamped 1..100)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel laptop thermal trip-point";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        OemLaptopGates.IsIntelLaptop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason =>
        "Intel OEM laptop only: desktop AMI images (AsusCap/AmiAptioCapsule/Z790) expose the same Active Trip Point names and are rejected by the IsOemLaptop gate.";

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!base.MatchesQuestion(q)) return false;
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.Numeric)) return false;
        string name = q.Name.Trim();
        // The real CPU Fan Speed is a 0..100 Numeric; ThinkPad also ships a GrayedOut OneOf with an
        // empty option label ("CPU Fan Speed" @ Setup+0x7, Hardware Health Monitor) that must be skipped.
        if (name.Equals("CPU Fan Speed", StringComparison.OrdinalIgnoreCase))
            return q.Kind == SetupQuestionKind.Numeric;
        if (q.Kind == SetupQuestionKind.OneOf)
            return q.Options.Count > 0 && q.Options.All(o => !string.IsNullOrWhiteSpace(o.Text));
        return true;
    }

    private static bool TryGetInt(IReadOnlyDictionary<string, string>? parameters, string key, int def, out int value)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, def.ToString(CultureInfo.InvariantCulture));
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);
        string name = q.Name.Trim();

        // Preset / custom targets
        int tp1 = 47, tp0 = 71, fs1 = 100, fs0 = 100, cpu = 100;
        if (apply)
        {
            if (mode.Equals("Aggressive", StringComparison.OrdinalIgnoreCase))
            {
                (tp1, tp0, fs1, fs0, cpu) = (47, 71, 100, 100, 100);
            }
            else if (mode.Equals("Quiet", StringComparison.OrdinalIgnoreCase))
            {
                (tp1, tp0, fs1, fs0, cpu) = (55, 75, 30, 50, 40);
            }
            else if (mode.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetInt(parameters, "TripPoint1_C", 47, out tp1)) tp1 = 47;
                if (!TryGetInt(parameters, "TripPoint0_C", 71, out tp0)) tp0 = 71;
                if (!TryGetInt(parameters, "FanSpeed1_Pct", 100, out fs1)) fs1 = 100;
                if (!TryGetInt(parameters, "FanSpeed0_Pct", 100, out fs0)) fs0 = 100;
                if (!TryGetInt(parameters, "CpuFanSpeed_Pct", 100, out cpu)) cpu = 100;
            }
            else
            {
                return false;
            }
        }

        if (name.Equals("Active Trip Point 0", StringComparison.OrdinalIgnoreCase))
            return ResolveTripPoint(q, apply, tp0, out value);
        if (name.Equals("Active Trip Point 1", StringComparison.OrdinalIgnoreCase))
            return ResolveTripPoint(q, apply, tp1, out value);
        if (name.Equals("Active Trip Point 0 Fan Speed", StringComparison.OrdinalIgnoreCase))
            return ResolveFanSpeed(q, apply, fs0, 0, out value);
        if (name.Equals("Active Trip Point 1 Fan Speed", StringComparison.OrdinalIgnoreCase))
            return ResolveFanSpeed(q, apply, fs1, 0, out value);
        if (name.Equals("CPU Fan Speed", StringComparison.OrdinalIgnoreCase))
            return ResolveFanSpeed(q, apply, cpu, 1, out value);
        if (name.Equals("Active Trip Points", StringComparison.OrdinalIgnoreCase))
        {
            if (!apply) return LaptopOptionHelpers.TryCurrentOptionValue(q, out value);
            return LaptopOptionHelpers.TryResolveEnableValue(q, out value);
        }
        return false;
    }

    private static bool ResolveTripPoint(SetupQuestion q, bool apply, int degrees, out long value)
    {
        value = 0;
        if (!apply) return LaptopOptionHelpers.TryCurrentOptionValue(q, out value);
        if (q.Kind == SetupQuestionKind.Numeric)
        {
            // Raw numeric degrees (if a ROM exposes it that way): clamp to the question's own Min/Max.
            value = LaptopOptionHelpers.ClampNumeric(q, degrees, 0, 255);
            return true;
        }
        // OneOf: refuse a temperature that is not one of the ROM's own option labels.
        return LaptopOptionHelpers.TryResolveTempC(q, degrees, out value);
    }

    private static bool ResolveFanSpeed(SetupQuestion q, bool apply, int percent, long min, out long value)
    {
        long desired = apply ? percent : LaptopOptionHelpers.CurrentValue(q);
        value = LaptopOptionHelpers.ClampNumeric(q, desired, min, 100);
        return true;
    }
}
