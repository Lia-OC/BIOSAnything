using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ASUS DIGI+ VRM hidden group. Two shapes are supported:
/// <list type="bullet">
/// <item>100–500-series consumer boards (Z170 … Z590, B560/H570) (research/recipe-specs-intel-300-500.md §4 C6) — the
/// original wave: CPU Current Capability / Current Reporting / VRM Switching Frequency / Power Duty Control / Power Thermal
/// Control / VRM Thermal Control, CPU Graphics LLC / Current Capability / Switching Frequency, DRAM Switching Frequency.</item>
/// <item><b>LGA1150 (Z87/Z97/H81/B85)</b> — the same ASUS <c>DIGI+ VRM</c> form (Z97-A SubmenuRef QID 27) exists on every
/// ASUS 8/9-series board but the 100–500-series CPUID allow-list gated it out (research/older-platforms-lga1150.md §3.2 G8,
/// §4 #1). The LGA1150 form carries 11 items: CPU Load-line Calibration, CPU VRM Switching Frequency, Fixed CPU VRM
/// Switching Frequency(KHz), VRM Spread Spectrum, Active Frequency Mode, CPU Power Phase Control, Power Phase Response,
/// CPU Power Duty Control, CPU Current Capability, iGPU Load-line Calibration, iGPU Current Capability. The Z87/H81/B85
/// variant spells the switching-frequency pair <c>CPU Voltage Frequency</c> / <c>CPU Fixed Frequency(KHz)</c> and makes
/// VRM Spread Spectrum / Active Frequency Mode CheckBoxes. Option strings carry ANSI colour escapes
/// (<c>'\x1b[1;31;m140%'</c>, and "100%%" in several packs) — every label is compared after stripping them.</item>
/// </list>
/// Values are resolved by option TEXT (never by index); numerics clamp to each question's declared range. Mode=UnlockOnly
/// (default) is a pure unhide + runtime-command export; Mode=Apply writes only the parameters you supply — and on LGA1150
/// Apply is refused, because the DIGI+ items live in the Ai Tweaker OCMR varstore whose offsets would fall back into the
/// Setup-layout AMI StdDefaults record (notes §56).
/// </summary>
public sealed class IntelVrmDigiRecipe : IntelConsumerRecipeBase, IParameterizedModRecipe
{
    private static readonly Regex Pattern = new(
        @"^\s*(CPU\s+(Current\s+Capability|Current\s+Reporting|VRM\s+Switching\s+Frequency|Power\s+Duty\s+Control|Power\s+Thermal\s+Control|VRM\s+Thermal\s+Control)|Fixed\s+CPU\s+VRM\s+Switching\s+Frequency.*|CPU\s+Graphics\s+(Load-line\s+Calibration|Current\s+Capability|VRM\s+Switching\s+Frequency)|Fixed\s+CPU\s+Graphics\s+Switching\s+Frequency.*|Fixed\s+DRAM\s+Switching\s+Frequency.*|DRAM\s+Switching\s+Frequency)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The ASUS LGA1150 <c>DIGI+ VRM</c> form (Z87/Z97/H81/B85) — 11 controls, offsets resolved from varRef.</summary>
    private static readonly Regex Lga1150Pattern = new(
        @"^\s*(CPU\s+Load-line\s+Calibration|CPU\s+Voltage\s+Frequency|CPU\s+Fixed\s+Frequency.*|CPU\s+VRM\s+Switching\s+Frequency|Fixed\s+CPU\s+VRM\s+Switching\s+Frequency.*|VRM\s+Spread\s+Spectrum|Active\s+Frequency\s+Mode|CPU\s+Power\s+Phase\s+Control|Power\s+Phase\s+Response|CPU\s+Power\s+Duty\s+Control|CPU\s+Power\s+Thermal\s+Control|CPU\s+Current\s+Capability|iGPU\s+Load-line\s+Calibration|iGPU\s+Current\s+Capability)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The ASUS LGA1155 <c>DIGI+ Power Control</c> form (Z77/Z68/P67; Z68/P67 spell the same controls
    /// <c>Load-line Calibration</c> / <c>VRM Fixed Frequency Mode</c> / <c>Phase Control</c> / <c>Duty Control</c> in Ai Tweaker;
    /// ASRock Z77 Extreme4 uses <c>CPU Load-Line Calibration</c> / <c>IGPU Load-Line Calibration</c> in Setup). 16 controls on
    /// Z77-V DELUXE (VRM Spread Spectrum is a CheckBox and deliberately not part of this set), 17 on Maximus V Gene.
    /// Matched against <see cref="Lga1155Gates.CleanName"/> (strips ANSI escapes / %s placeholders).
    /// </summary>
    private static readonly Regex Lga1155Pattern = new(
        @"^\s*(CPU\s+Load-?line\s+Calibration|CPU\s+Voltage\s+Frequency|CPU\s+Fixed\s+Frequency.*|CPU\s+Power\s+Phase\s+Control|Manual\s+Adjustment|CPU\s+Power\s+Duty\s+Control|CPU\s+Current\s+Capability|CPU\s+Power\s+Thermal\s+Control|CPU\s+Power\s+Response\s+Control|DRAM\s+Power\s+Thermal\s+Control|iGPU\s+Load-?line\s+Calibration|iGPU\s+Current\s+Capability|DRAM\s+Current\s+Capability|DRAM\s+Power\s+Phase\s+Control|DRAM\s+Voltage\s+Frequency|DRAM\s+Fixed\s+Frequency\s+Mode|Load-?line\s+Calibration|VRM\s+Frequency|VRM\s+Fixed\s+Frequency\s+Mode|Phase\s+Control|Duty\s+Control)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Set by <see cref="IsPlatformSupported"/> (called before matching in Preview and BuildPlan).</summary>
    private bool _lga1150;

    /// <summary>Set by <see cref="IsPlatformSupported"/> when the image is an LGA1155 (Sandy/Ivy Bridge) board.</summary>
    private bool _lga1155;

    public override string Id => "uefi.intel-vrm-digi";
    public override string Name => "DIGI+ VRM: Current Capability, Power Duty Control, VRM Switching Frequency, VRM Thermal Control, iGPU LLC";
    public override string Description =>
        "Unlocks and (optionally) sets the ASUS DIGI+ VRM group on 100–500-series consumer boards (form 'DIGI+ VRM' " +
        "on 400/500, 'External Digi+ Power Control' on Z170/Z270/Z390; OCMR varstore, Z590 +0x404..+0x41C) and on LGA1150 " +
        "(Z87/Z97/H81/B85 form 'DIGI+ VRM', 11 items: CPU Load-line Calibration, CPU VRM Switching Frequency, Fixed CPU VRM " +
        "Switching Frequency(KHz), VRM Spread Spectrum, Active Frequency Mode, CPU Power Phase Control, Power Phase Response, " +
        "CPU Power Duty Control, CPU Current Capability, iGPU Load-line Calibration, iGPU Current Capability): " +
        "CPU Current Capability (Auto/100%…140%, 200% on some boards), CPU Current Reporting, CPU VRM Switching " +
        "Frequency (Auto/Manual), Fixed CPU VRM Switching Frequency(KHz) (OneOf '300KHz'..'1000KHz' on 400/500, " +
        "Numeric on Z170/Z270/B560 and LGA1150), CPU Power Duty Control (T.Probe/Extreme), CPU Power Thermal Control " +
        "(Numeric 115..146), CPU VRM Thermal Control, CPU Graphics Load-line Calibration (Auto/Level 1..8), " +
        "CPU Graphics Current Capability and the DRAM / iGPU fixed switching frequency numerics. Option values are " +
        "resolved by option TEXT after stripping ANSI colour escapes; numerics clamp to each question's declared range. " +
        "Mode=UnlockOnly (default) is a pure unhide + runtime-command export; Mode=Apply writes only the parameters you " +
        "supply (100–500-series only — on LGA1150 the DIGI+ items sit in the OCMR varstore, which is not StdDefaults-safe). " +
        "LGA1155 (Z68/P67/Z77, 6/7-series): the ASUS 'DIGI+ Power Control' form carries 16 controls (CPU Load-line Calibration, " +
        "CPU Voltage Frequency, CPU Fixed Frequency, CPU Power Phase Control, Manual Adjustment, CPU Power Duty Control, CPU Current " +
        "Capability, CPU Power Thermal Control, CPU Power Response Control, DRAM Power Thermal Control, iGPU Load-line Calibration, " +
        "iGPU Current Capability, DRAM Current Capability, DRAM Power Phase Control, DRAM Voltage Frequency, DRAM Fixed Frequency Mode; " +
        "offsets from varRef — Z77-V DELUXE OCMR+0x23C..+0x248 / +0x276..+0x27B; Z68/P67 use Ai Tweaker 'Load-line Calibration' / " +
        "'VRM Frequency' / 'VRM Fixed Frequency Mode' / 'Phase Control' / 'Duty Control'; ASRock Setup 'CPU Load-Line Calibration' / " +
        "'IGPU Load-Line Calibration'). Mode=Apply is refused on LGA1155 as well (OCMR varstore not StdDefaults-safe); " +
        "Mode=UnlockOnly exports setup_var_cv commands.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the DIGI+ VRM items and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the parameters you supply (100–500-series only; refused on LGA1150)."),
        new("CpuCurrentCapability", "CPU Current Capability", "Leave",
            ["Leave", "Auto", "100%", "110%", "120%", "130%", "140%", "150%", "160%", "170%", "200%"],
            "Sets 'CPU Current Capability' by option text; Leave keeps the ROM default."),
        new("DutyControl", "CPU Power Duty Control", "Leave", ["Leave", "T.Probe", "Extreme"],
            "Sets 'CPU Power Duty Control' by option text; Leave keeps the ROM default."),
        new("VrmSwitchingFreq", "CPU VRM Switching Frequency", "Leave", ["Leave", "Auto", "Manual"],
            "Sets 'CPU VRM Switching Frequency' (Auto/Manual); Leave keeps the ROM default."),
        new("VrmSwitchingKhz", "Fixed CPU VRM Switching Frequency", "Leave",
            ["Leave", "300KHz", "350KHz", "400KHz", "450KHz", "500KHz", "550KHz", "600KHz", "650KHz", "700KHz", "750KHz", "800KHz", "900KHz", "1000KHz"],
            "Sets 'Fixed CPU VRM Switching Frequency(KHz)': resolved by option text on 400/500 (OneOf) or by leading number on Z170/Z270/B560 (Numeric, clamped to range)."),
        new("VrmThermalControl", "CPU VRM Thermal Control", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "Sets 'CPU VRM Thermal Control' by option text; Leave keeps the ROM default."),
        new("PowerThermalControl", "CPU Power Thermal Control", "-1",
            Description: "Numeric 'CPU Power Thermal Control' (range 115..146 depending on board; clamped). -1 = leave unchanged."),
        new("GraphicsLoadline", "CPU Graphics Load-line Calibration", "Leave",
            ["Leave", "Auto", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5", "Level 6", "Level 7", "Level 8"],
            "Sets 'CPU Graphics Load-line Calibration' by option text (matches 'Level 4:Recommended for OC' too); Leave keeps the ROM default."),
        // ---- LGA1150 (Z87/Z97/H81/B85) DIGI+ VRM items ----
        new("CpuLoadline", "CPU Load-line Calibration", "Leave",
            ["Leave", "Auto", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5", "Level 6", "Level 7", "Level 8", "Level 9", "Regular", "Medium", "High", "Ultra High", "Extreme"],
            "LGA1150: sets 'CPU Load-line Calibration' by option text (Z97-A Auto/Level 1..9; Z87-A Auto/Level 1..8; H81/B85 Auto/Regular/Medium/High/Ultra High/Extreme); Leave keeps the ROM default."),
        new("CpuPhaseControl", "CPU Power Phase Control", "Leave", ["Leave", "Auto", "Standard", "Optimized", "Extreme"],
            "LGA1150: sets 'CPU Power Phase Control' by option text; Leave keeps the ROM default."),
        new("CpuPhaseResponse", "Power Phase Response", "Leave", ["Leave", "Ultra Fast", "Fast", "Medium", "Regular"],
            "LGA1150: sets 'Power Phase Response' by option text (Z97-A/Maximus VII); Leave keeps the ROM default."),
        new("VrmSpreadSpectrum", "VRM Spread Spectrum", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "LGA1150: sets 'VRM Spread Spectrum' (OneOf on Z97-A, CheckBox on Z87/H81/B85); Leave keeps the ROM default."),
        new("ActiveFrequencyMode", "Active Frequency Mode", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "LGA1150: sets 'Active Frequency Mode' (OneOf on Z97-A, CheckBox on Z87/H81/B85); Leave keeps the ROM default."),
        new("IgpuLoadline", "iGPU Load-line Calibration", "Leave", ["Leave", "Auto", "Regular", "High", "Extreme"],
            "LGA1150: sets 'iGPU Load-line Calibration' by option text; Leave keeps the ROM default."),
        new("IgpuCurrentCapability", "iGPU Current Capability", "Leave", ["Leave", "Auto", "100%", "110%", "120%", "130%", "140%"],
            "LGA1150: sets 'iGPU Current Capability' by option text; Leave keeps the ROM default."),
        new("CpuVoltageFrequency", "CPU Voltage Frequency", "Leave", ["Leave", "Auto", "Manual"],
            "LGA1150 Z87/H81/B85 spelling of the switching-frequency selector: sets 'CPU Voltage Frequency' (Auto/Manual); Leave keeps the ROM default."),
        new("CpuFixedFrequencyKhz", "CPU Fixed Frequency(KHz)", "Leave",
            Description: "LGA1150 Z87/H81/B85: numeric 'CPU Fixed Frequency(KHz)' (e.g. 350KHz or 350), clamped to the question's IFR range; Leave/-1 keeps the ROM default."),
    ];

    protected override Regex TargetPattern => _lga1155 ? Lga1155Pattern : _lga1150 ? Lga1150Pattern : Pattern;
    protected override string TargetLabel => _lga1155 ? "DIGI+ Power Control" : _lga1150 ? "LGA1150 DIGI+ VRM" : "Intel DIGI+ VRM";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>LGA1155 names carry ANSI escapes / %s placeholders (ASRock), so match against the cleaned name.</summary>
    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!_lga1155) return base.MatchesQuestion(q);
        string cleaned = Lga1155Gates.CleanName(q.Name);
        return q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.Numeric
            && q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-"
            && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0)
            && cleaned.Length <= 80 && !cleaned.Contains(" - ", StringComparison.Ordinal)
            && Lga1155Pattern.IsMatch(cleaned);
    }

    /// <summary>True when the image is an ASUS LGA1150 board with the DIGI+ VRM form (Z87-A/Z97-A/H81M-E/B85M-G).</summary>
    internal static bool IsLga1150DigiTarget(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup) return false;
        if (!Lga1150Gates.IsLga1150Platform(image, setup)) return false;
        if (!IntelConsumerGates.HasFormTitleContaining(setup, "DIGI+")) return false;
        return IntelConsumerGates.HasQuestionNamed(setup, "CPU Load-line Calibration");
    }

    /// <summary>
    /// True when the image is an LGA1155 (Sandy/Ivy Bridge) board carrying DIGI+ controls: the ASUS 'DIGI+ Power Control' form
    /// (Z77-V DELUXE / Maximus V Gene), the Z68/P67 Ai Tweaker set ('Load-line Calibration' + 'Duty Control') or ASRock's
    /// 'CPU Load-Line Calibration'. MSI Z77A-GD65 has none of these by name -> rejected.
    /// </summary>
    internal static bool IsLga1155DigiTarget(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup) return false;
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        bool hasLlc = setup.AllQuestions.Any(q =>
        {
            string n = Lga1155Gates.CleanName(q.Name);
            return q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.Numeric
                && (n.Equals("CPU Load-line Calibration", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("Load-line Calibration", StringComparison.OrdinalIgnoreCase));
        });
        return hasLlc;
    }

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        var setup = image.Setup as UefiSetupModel;
        if (setup == null) return false;
        _lga1150 = false;
        _lga1155 = false;
        if (IntelConsumerGates.IsIntelConsumerDesktop(image, setup))
            return IntelConsumerGates.HasFormTitleContaining(setup, "Digi+");
        // LGA1150 (Z87/Z97/H81/B85, Haswell/Broadwell-C): same ASUS 'DIGI+ VRM' form, different CPUID allow-list.
        if (IsLga1150DigiTarget(image)) { _lga1150 = true; return true; }
        // LGA1155 (Z68/P67/Z77, Sandy/Ivy Bridge): 'DIGI+ Power Control' form / Ai Tweaker set / ASRock Setup names.
        if (IsLga1155DigiTarget(image)) { _lga1155 = true; return true; }
        return false;
    }

    protected override string PlatformRejectReason =>
        IntelConsumerGates.RejectReason + " / " + Lga1155Gates.GateRejectReason +
        " Requires the ASUS 'DIGI+ VRM' / 'DIGI+ Power Control' / 'External Digi+ Power Control' form (or the Z68/P67 Ai Tweaker load-line block).";

    // ---------------------------------------------------------------- LGA1150 Apply guard
    // IntelConsumerRecipeBase.BuildPlan writes Optimal/Failsafe defaults for every resolved question whenever Mode=Apply.
    // On LGA1150 the DIGI+ VRM items live in the Ai Tweaker OCMR varstore (C05FBA7D), which is not on the engine's
    // aux-varstore exclusion list: SetOptimalDefault would dual-sync OCMR offsets into the Setup-layout AMI StdDefaults
    // record and corrupt unrelated Setup defaults (notes §56). Re-implement the interface so the LGA1150 Apply request is
    // refused with a clear reason instead (UnlockOnly + exported setup_var_cv commands remain fully available).

    private static bool IsApplyRequested(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    private const string Lga1150ApplyRefused =
        "LGA1150 DIGI+ VRM: Mode=Apply is not available — the DIGI+ items live in the Ai Tweaker OCMR varstore " +
        "(VARSTORE_OCMR_SETTINGS_NAME C05FBA7D), where the AMI StdDefaults dual-sync record is Setup-layout and would " +
        "corrupt unrelated Setup defaults. Use Mode=UnlockOnly (default) and the exported setup_var_cv / amisetupwriter commands.";

    private const string Lga1155ApplyRefused =
        "LGA1155 DIGI+ Power Control: Mode=Apply is not available — the DIGI+ items live in the Ai Tweaker OCMR varstore " +
        "(VARSTORE_OCMR_SETTINGS_NAME C05FBA7D), where the AMI StdDefaults dual-sync record is Setup-layout and would " +
        "corrupt unrelated Setup defaults. Use Mode=UnlockOnly (default) and the exported setup_var_cv / amisetupwriter commands.";

    public new ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public new ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public new ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (IsLga1150DigiTarget(image) && IsApplyRequested(parameters))
            return new ModRecipePreview { IsApplicable = false, Summary = Lga1150ApplyRefused };
        if (IsLga1155DigiTarget(image) && IsApplyRequested(parameters))
            return new ModRecipePreview { IsApplicable = false, Summary = Lga1155ApplyRefused };
        var preview = base.Preview(image, parameters);
        if (!_lga1155) return preview;
        var clean = new ModRecipePreview
        {
            IsApplicable = preview.IsApplicable,
            RiskLevel = preview.RiskLevel,
            Summary = Lga1155Gates.CleanName(preview.Summary),
        };
        clean.PlannedSteps.AddRange(preview.PlannedSteps.Select(Lga1155Gates.CleanName));
        clean.Warnings.AddRange(preview.Warnings.Select(Lga1155Gates.CleanName));
        clean.RuntimeCommands.AddRange(preview.RuntimeCommands.Select(Lga1155Gates.CleanName));
        return clean;
    }

    public new ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (IsLga1150DigiTarget(image) && IsApplyRequested(parameters))
            return new ModRecipeResult { Success = false, Error = Lga1150ApplyRefused };
        if (IsLga1155DigiTarget(image) && IsApplyRequested(parameters))
            return new ModRecipeResult { Success = false, Error = Lga1155ApplyRefused };
        var result = base.BuildPlan(image, parameters);
        if (!_lga1155) return result;
        var clean = new ModRecipeResult
        {
            Success = result.Success,
            Summary = Lga1155Gates.CleanName(result.Summary),
            Error = result.Error,
            Plan = result.Plan,
        };
        clean.Warnings.AddRange(result.Warnings.Select(Lga1155Gates.CleanName));
        clean.RuntimeCommands.AddRange(result.RuntimeCommands.Select(Lga1155Gates.CleanName));
        return clean;
    }

    // ---------------------------------------------------------------- resolution

    private static long ResolveLabel(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string p = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (IntelConsumerGates.IsLeave(p)) return IntelConsumerGates.DefaultTarget(q);
        // ANSI-stripped text match first (ASUS LGA1150 option strings carry '\x1b[1;31;m140%' and "100%%").
        if (Lga1150Gates.TryResolveLabel(q, p, out long stripped)) return stripped;
        if (IntelConsumerGates.TryExactText(q, p, out long v)) return v;
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out v, p)) return v;
        return IntelConsumerGates.DefaultTarget(q);
    }

    /// <summary>CheckBox variant (Z87/H81/B85 'VRM Spread Spectrum'): Disabled/Enabled -> 0/1, anything else keeps the default.</summary>
    private static long ResolveCheckBox(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string p = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (IntelConsumerGates.IsLeave(p)) return IntelConsumerGates.DefaultTarget(q);
        if (RecipeSetupHelpers.IsEnabledLabel(p)) return 1;
        if (RecipeSetupHelpers.IsDisabledLabel(p)) return 0;
        return IntelConsumerGates.DefaultTarget(q);
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string n = _lga1155 ? Lga1155Gates.CleanName(q.Name) : q.Name.Trim();

        if (n.Equals("CPU Current Capability", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuCurrentCapability");
            return true;
        }
        if (n.Equals("CPU Power Duty Control", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "DutyControl");
            return true;
        }
        if (n.Equals("CPU VRM Switching Frequency", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "VrmSwitchingFreq");
            return true;
        }
        if (n.StartsWith("Fixed CPU VRM Switching Frequency", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind == SetupQuestionKind.Numeric)
            {
                int khz = IntelConsumerGates.LeadingIntParam(parameters, "VrmSwitchingKhz");
                value = khz >= 0 ? IntelConsumerGates.ClampToQuestion(q, khz) : IntelConsumerGates.DefaultTarget(q);
            }
            else
            {
                value = ResolveLabel(q, parameters, "VrmSwitchingKhz");
            }
            return true;
        }
        if (n.Equals("CPU VRM Thermal Control", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "VrmThermalControl");
            return true;
        }
        if (n.Equals("CPU Power Thermal Control", StringComparison.OrdinalIgnoreCase))
        {
            int temp = IntelConsumerGates.IntParam(parameters, "PowerThermalControl");
            value = temp >= 0 ? IntelConsumerGates.ClampToQuestion(q, temp) : IntelConsumerGates.DefaultTarget(q);
            return true;
        }
        if (n.Equals("CPU Graphics Load-line Calibration", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "GraphicsLoadline");
            return true;
        }

        // ---- LGA1150 DIGI+ VRM form (Z87/Z97/H81/B85) ----
        if (n.Equals("CPU Load-line Calibration", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuLoadline");
            return true;
        }
        if (n.Equals("CPU Power Phase Control", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuPhaseControl");
            return true;
        }
        if (n.Equals("Power Phase Response", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuPhaseResponse");
            return true;
        }
        if (n.Equals("VRM Spread Spectrum", StringComparison.OrdinalIgnoreCase))
        {
            value = q.Kind == SetupQuestionKind.CheckBox
                ? ResolveCheckBox(q, parameters, "VrmSpreadSpectrum")
                : ResolveLabel(q, parameters, "VrmSpreadSpectrum");
            return true;
        }
        if (n.Equals("Active Frequency Mode", StringComparison.OrdinalIgnoreCase))
        {
            value = q.Kind == SetupQuestionKind.CheckBox
                ? ResolveCheckBox(q, parameters, "ActiveFrequencyMode")
                : ResolveLabel(q, parameters, "ActiveFrequencyMode");
            return true;
        }
        if (n.Equals("iGPU Load-line Calibration", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "IgpuLoadline");
            return true;
        }
        if (n.Equals("iGPU Current Capability", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "IgpuCurrentCapability");
            return true;
        }
        if (n.Equals("CPU Voltage Frequency", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuVoltageFrequency");
            return true;
        }
        if (n.StartsWith("CPU Fixed Frequency", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind == SetupQuestionKind.Numeric)
            {
                int khz = IntelConsumerGates.LeadingIntParam(parameters, "CpuFixedFrequencyKhz");
                value = khz >= 0 ? IntelConsumerGates.ClampToQuestion(q, khz) : IntelConsumerGates.DefaultTarget(q);
            }
            else
            {
                value = ResolveLabel(q, parameters, "CpuFixedFrequencyKhz");
            }
            return true;
        }

        // ---- LGA1155 DIGI+ Power Control form (Z68/P67/Z77, ASRock) ----
        // Names that exist on ASUS LGA1150 are resolved by the branches above (CPU Load-line Calibration, CPU Power
        // Phase Control, CPU Current Capability, CPU Power Thermal Control, iGPU Load-line / Current Capability, ...).
        if (n.Equals("Load-line Calibration", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuLoadline");
            return true;
        }
        if (n.Equals("Phase Control", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuPhaseControl");
            return true;
        }
        if (n.Equals("Duty Control", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "DutyControl");
            return true;
        }
        if (n.Equals("VRM Frequency", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "VrmSwitchingFreq");
            return true;
        }
        if (n.Equals("VRM Fixed Frequency Mode", StringComparison.OrdinalIgnoreCase)
            || n.Equals("DRAM Fixed Frequency Mode", StringComparison.OrdinalIgnoreCase))
        {
            int khz = IntelConsumerGates.LeadingIntParam(parameters, "CpuFixedFrequencyKhz");
            value = khz >= 0 ? IntelConsumerGates.ClampToQuestion(q, khz) : IntelConsumerGates.DefaultTarget(q);
            return true;
        }
        if (n.Equals("CPU Power Response Control", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Manual Adjustment", StringComparison.OrdinalIgnoreCase))
        {
            value = ResolveLabel(q, parameters, "CpuPhaseResponse");
            return true;
        }

        // CPU Current Reporting, CPU Graphics Current Capability, CPU Graphics VRM Switching Frequency,
        // DRAM Switching Frequency, Fixed DRAM / CPU Graphics Switching Frequency(KHz): untouched.
        value = IntelConsumerGates.DefaultTarget(q);
        return true;
    }
}
