using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel VR loadline + VR voltage limit + VR Config Enable (Core/IA · System Agent · GT · VccIn blocks),
/// LGA1151 / LGA1200 consumer desktop (Z170 … Z590, B560/H570).
/// Matched controls (research/recipe-specs-intel-300-500.md §4 C3):
///   • "VR Config Enable" OneOf (CpuSetup+0x326/0x327/0x328 on Z590) — the master switch the firmware
///     checks before honouring the loadline numerics ("AC Loadline" is suppressed while it is Disabled);
///   • "AC Loadline" / "IA AC Load Line" and "DC Loadline" / "IA DC Load Line" Numerics (16-bit raw register
///     units, 0 = Auto; Core/IA &amp; GT max 62500, SA max 6249 — clamp uses each question's maxValue);
///   • "VR Voltage Limit" Numerics (0..7999, mV-style raw);
///   • "Synch ACDC Loadline with VRM Loadline", "Core VR Loadline Override", "DC Loadline value".
/// The OCMR "IA AC/DC Load Line" Strings are skipped (their unnamed numeric companions are scaled 1/1000 of
/// the CpuSetup value — writing only one side creates the classic ASUS split-brain). "VR Current Limit" is
/// deliberately excluded (owned by uefi.power-thermal-unlock).
/// Default Mode=UnlockOnly; Mode=Apply writes AcLoadline / DcLoadline / VrVoltageLimit when supplied, and
/// forces the VR Config Enable selectors to Enabled (VrConfig=Enabled default, changeable to Leave/Disabled).
/// </summary>
public sealed class IntelVrLoadlineRecipe : IntelConsumerRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*((IA\s+)?AC\s+Load\s*Line|AC\s+Loadline|(IA\s+)?DC\s+Load\s*Line|DC\s+Loadline|VR\s+Config\s+Enable|VR\s+Voltage\s+Limit|Synch\s+ACDC\s+Loadline\s+with\s+VRM\s+Loadline|Core\s+VR\s+Loadline\s+Override|DC\s+Loadline\s+value)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-vr-loadline";
    public override string Name => "Intel VR Loadline (AC/DC) + Voltage Limit unlock";
    public override string Description =>
        "Unlocks and (optionally) sets the Intel VR loadline controls on 100–500-series consumer ASUS boards: three to " +
        "four VR blocks (Core/IA, System Agent, GT, VccIn on 400/500). 'VR Config Enable' (CpuSetup+0x326..0x328 on " +
        "Z590) is forced to Enabled on Apply because 'AC Loadline' is suppressed while it is Disabled. AC/DC Loadline " +
        "are raw 16-bit register units (0 = Auto; Core/IA and GT max 62500, SA max 6249 on Z590; Setup+0x5E9/+0x5F1 " +
        "etc. on Z170) — values are clamped to each question's declared maxValue. 'VR Voltage Limit' (0..7999) is " +
        "written when VrVoltageLimit is supplied. The OCMR 'IA AC/DC Load Line' text Strings are skipped. Mode=UnlockOnly " +
        "(default) is a pure unhide + runtime-command export; Mode=Apply rewrites defaults for supplied parameters.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the loadline items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the parameters you supply."),
        new("AcLoadline", "AC Loadline (raw)", "-1",
            Description: "Raw AC Loadline value for every matched AC Loadline numeric (clamped per question: 0..62500 Core/IA & GT, 0..6249 SA). -1 = leave unchanged."),
        new("DcLoadline", "DC Loadline (raw)", "-1",
            Description: "Raw DC Loadline value for every matched DC Loadline numeric (clamped per question). -1 = leave unchanged."),
        new("VrVoltageLimit", "VR Voltage Limit (raw)", "-1",
            Description: "Raw VR Voltage Limit value (0..7999, clamped per question). -1 = leave unchanged."),
        new("VrConfig", "VR Config Enable", "Enabled", ["Enabled", "Disabled", "Leave"],
            "Enabled (default on Apply) forces every 'VR Config Enable' selector to Enabled; Disabled sets Disabled; Leave keeps the ROM default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel VR loadline";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        if (!IntelConsumerGates.IsIntelConsumerDesktop(image, image.Setup as UefiSetupModel)) return false;
        return image.Setup is UefiSetupModel setup && IntelConsumerGates.HasQuestionNamed(setup, "VR Config Enable");
    }
    protected override string PlatformRejectReason =>
        IntelConsumerGates.RejectReason + " Requires at least one 'VR Config Enable' question in the Setup IFR.";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind != SetupQuestionKind.String;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Kind == SetupQuestionKind.String) return false;

        string n = q.Name.Trim();
        int ac = IntelConsumerGates.IntParam(parameters, "AcLoadline");
        int dc = IntelConsumerGates.IntParam(parameters, "DcLoadline");
        int vlimit = IntelConsumerGates.IntParam(parameters, "VrVoltageLimit");

        if (n.Equals("VR Config Enable", StringComparison.OrdinalIgnoreCase))
        {
            string cfg = RecipeSetupHelpers.GetParam(parameters, "VrConfig", "Enabled");
            if (IntelConsumerGates.IsLeave(cfg)) { value = IntelConsumerGates.DefaultTarget(q); return true; }
            bool wantEnabled = cfg.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
            if (!IntelConsumerGates.TryOnOff(q, wantEnabled, out value))
                value = IntelConsumerGates.DefaultTarget(q);
            return true;
        }

        if (q.Kind == SetupQuestionKind.Numeric)
        {
            if (n.Contains("AC Load", StringComparison.OrdinalIgnoreCase))
            {
                value = ac >= 0 ? IntelConsumerGates.ClampToQuestion(q, ac) : IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            if (n.Contains("DC Load", StringComparison.OrdinalIgnoreCase))
            {
                value = dc >= 0 ? IntelConsumerGates.ClampToQuestion(q, dc) : IntelConsumerGates.DefaultTarget(q);
                return true;
            }
            if (n.Equals("VR Voltage Limit", StringComparison.OrdinalIgnoreCase))
            {
                value = vlimit >= 0 ? IntelConsumerGates.ClampToQuestion(q, vlimit) : IntelConsumerGates.DefaultTarget(q);
                return true;
            }
        }

        // "Synch ACDC Loadline with VRM Loadline", "Core VR Loadline Override", "DC Loadline value" (uOhm list): untouched.
        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
