using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD PBS Primary Video Adaptor (iGPU/PEG hybrid-graphics mode) + NVIDIA DGPU Power Enable on
/// Clevo/XMG AMD laptops (research/recipe-specs-laptops.md §3 L1).
/// Verified layout: NH50Ax RTR2 Q_0004_1513034 Primary Video Adaptor @ AMD_PBS_SETUP+0x4 (GrayedOut,
/// Int Graphics (IGD)=0x1 / Ext Graphics (PEG)=0x2 default); NH5xVR 1.07.11A02 Q_0028_14D7C9E
/// Primary Video Adaptor @ AMD_PBS_SETUP+0x2 (GrayedOut inside Graphics Features) and Q_0030_14D7DEE
/// NVIDIA DGPU Power Enable @ AMD_PBS_SETUP+0x36 (Normal, Disabled=0x0 default / Enabled=0x1).
/// Targets are resolved by option TEXT (IGD / PEG), never by value guess. Default Mode=UnlockOnly;
/// IntGraphics/ExtGraphics write the default and are recovery-class (external HDMI + CMOS-clear /
/// CH341A before flashing; a wrong pick can leave the internal panel black).
/// Known limits: AMI Aptio V laptops are not auto-detected — no container/board marker exists.
/// </summary>
public sealed class AmdPbsGraphicsModeRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Primary Video Adaptor|NVIDIA DGPU Power Enable)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-pbs-graphics-mode";
    public override string Name => "AMD PBS Primary Video Adaptor (iGPU/PEG hybrid mode) + NVIDIA DGPU Power Enable";
    public override string Description =>
        "AMD OEM laptop only (Clevo/XMG AMD PBS): unlocks and optionally selects 'Primary Video Adaptor' " +
        "(Int Graphics (IGD) vs Ext Graphics (PEG), AMD_PBS_SETUP+0x4 on NH50Ax / +0x2 on NH5xVR) and " +
        "'NVIDIA DGPU Power Enable' (AMD_PBS_SETUP+0x36 on NH5xVR). This is the closest thing to a MUX switch " +
        "in BIOS on MUX-less Clevo boards. Targets are resolved by option text (IGD / PEG). Mode=UnlockOnly " +
        "(default) only unhides the options and exports setup_var_cv / RU.efi commands; IntGraphics / ExtGraphics " +
        "rewrite the ROM default (Danger-class: keep an external HDMI display and a software recovery / CH341A " +
        "readback ready — a wrong pick can black the internal panel; NH50Ax/NH5xVR also carry AMD PSB). " +
        "Gate: IsAmdPlatform && IsOemLaptop && VarStoreName=AMD_PBS_SETUP (laptop-only recipe: AMD_PBS_SETUP is " +
        "present in the desktop AMI AMD Setup model too, but the Clevo/XMG graphics-mode layout this recipe " +
        "targets is laptop-only and desktop boards are rejected by the OemLaptop gate). Known limits: AMI Aptio V " +
        "laptops are not auto-detected — no container/board marker exists. Listed under Known limits: HP 840 G6 " +
        "raw .bin (unparsed).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "IntGraphics", "ExtGraphics"],
            "UnlockOnly (default) only unhides the AMD PBS graphics options and exports runtime commands; " +
            "IntGraphics selects the option whose text is 'Int Graphics (IGD)' (internal panel on iGPU); " +
            "ExtGraphics selects 'Ext Graphics (PEG)' (dGPU primary). Writing the primary adaptor is Danger-class."),
        new("DgpuPower", "NVIDIA DGPU power", "Keep", ["Keep", "Enabled", "Disabled"],
            "Target for 'NVIDIA DGPU Power Enable' when a write mode is used; Keep leaves the ROM default unchanged (the option is still unlocked)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AMD PBS graphics";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        OemLaptopGates.IsAmdLaptop(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason =>
        "AMD PBS graphics-mode recipe is laptop-only (requires an AMD OEM laptop — Clevo/XMG AMD_PBS_SETUP 'Primary Video Adaptor' / 'NVIDIA DGPU Power Enable'; desktop AMD_PBS_SETUP boards are rejected by the OemLaptop gate).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q)
        && q.Kind == SetupQuestionKind.OneOf
        && q.Options.Count > 0
        && q.VarRef?.VarStoreName?.Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase) == true;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

        if (q.Name.Trim().Equals("Primary Video Adaptor", StringComparison.OrdinalIgnoreCase))
        {
            if (!apply)
            {
                value = LaptopOptionHelpers.CurrentValue(q);
                return true;
            }
            if (mode.Equals("IntGraphics", StringComparison.OrdinalIgnoreCase))
                return LaptopOptionHelpers.TryResolveContaining(q, out value,
                    "Int Graphics", "IGD", "Integrated Graphics", "Integrated");
            if (mode.Equals("ExtGraphics", StringComparison.OrdinalIgnoreCase))
                return LaptopOptionHelpers.TryResolveContaining(q, out value,
                    "Ext Graphics", "PEG", "External Graphics", "Discrete", "dGPU");
            return LaptopOptionHelpers.TryCurrentOptionValue(q, out value);
        }

        // NVIDIA DGPU Power Enable: write only when DgpuPower asks for it; otherwise leave the current value.
        if (apply)
        {
            string dgpu = RecipeSetupHelpers.GetParam(parameters, "DgpuPower", "Keep");
            if (dgpu.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasEnableOption(q)) return false;
                value = RecipeSetupHelpers.ResolveEnabledValue(q);
                return true;
            }
            if (dgpu.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasDisableOption(q)) return false;
                value = RecipeSetupHelpers.ResolveDisabledValue(q);
                return true;
            }
        }
        return LaptopOptionHelpers.TryCurrentOptionValue(q, out value);
    }
}
