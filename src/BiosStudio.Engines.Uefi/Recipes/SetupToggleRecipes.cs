using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

// =====================================================================================================
// Setup-option toggle recipes (virtualization, memory profiles, CPU power/OC knobs, TPM, legacy USB).
// All derive from SetupToggleRecipeBase: one pattern, one target resolution, optional platform gate.
// =====================================================================================================

/// <summary>Enables Intel VT-x / VT-d / IOMMU / AMD SVM &amp; IOMMU (virtualization + VFIO passthrough).</summary>
public sealed class VirtualizationPassthroughRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Intel\s*Virtualization\s*Technology|\bVT-?x\b|\bVT-?d\b|\bIOMMU\b|\bSVM\s*Mode\b|\bAMD-?V\b|Virtualization\s*Technology)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.virtualization-passthrough";
    public override string Name => "Enable Virtualization (VT-x / VT-d / IOMMU / SVM)";
    public override string Description =>
        "Enables Intel Virtualization Technology (VT-x), VT-d / IOMMU, AMD SVM Mode & IOMMU and unlocks them in Setup (useful for VMs, WSL2, Hyper-V and VFIO/GPU passthrough), with setup_var_cv runtime commands.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "virtualization (VT-x/VT-d/IOMMU/SVM)";
    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        if (!HasEnableOption(q)) { value = 0; return false; } // skip selectors without an Enabled option
        value = RecipeSetupHelpers.ResolveEnabledValue(q);
        return true;
    }
}

/// <summary>Enables XMP / DOCP / EXPO memory profiles (with selectable profile preference).</summary>
public sealed class XmpDocpMemoryRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Extreme\s*Memory\s*Profile|\bXMP\b|\bDOCP\b|\bEXPO\b|\bA-XMP\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.xmp-docp-expo";
    public override string Name => "Enable XMP / DOCP / EXPO Memory Profile";
    public override string Description =>
        "Selects the XMP / DOCP / EXPO memory profile (Profile 1 by default, Profile 2 or plain Enabled selectable) and unlocks memory-profile menus in Setup.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Profile", "Memory profile", "Profile1", ["Profile1", "Profile2", "Enabled"],
            "Profile1 selects the first XMP/DOCP/EXPO profile; Profile2 the second; Enabled picks 'Enabled' when the option is a simple toggle."),
        new("Mode", "Apply Mode", "Apply", ApplyModes,
            "Apply sets the ROM default; UnlockOnly only unhides the option and exports runtime commands."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "XMP/DOCP/EXPO memory profile";

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string profile = RecipeSetupHelpers.GetParam(parameters, "Profile", "Profile1");
        string[] preferred = profile.Equals("Profile2", StringComparison.OrdinalIgnoreCase)
            ? ["Profile 2", "XMP 2", "Profile2", "XMP II", "DOCP 2", "EXPO 2"]
            : profile.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                ? ["Enabled", "On", "XMP", "Profile 1", "Profile1"]
                : ["Profile 1", "XMP 1", "Profile1", "XMP I", "DOCP 1", "EXPO 1", "XMP"];

        foreach (string pref in preferred)
        {
            var opt = q.Options.FirstOrDefault(o =>
                o.Text.Contains(pref, StringComparison.OrdinalIgnoreCase) &&
                !o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase));
            if (opt != null) { value = opt.Value; return true; }
        }

        // Fall back to the first non-disabled, non-Auto option (e.g. "XMP 1.0" / "Profile 1 (DDR4-3200)").
        var fallback = q.Options.FirstOrDefault(o =>
            !o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase) &&
            !o.Text.Equals("Off", StringComparison.OrdinalIgnoreCase) &&
            !o.Text.Equals("Auto", StringComparison.OrdinalIgnoreCase));
        if (fallback != null) { value = fallback.Value; return true; }
        return false;
    }
}

/// <summary>Enables Intel Speed Shift (HWP) / hardware P-state control.</summary>
public sealed class SpeedShiftEppRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Speed\s*Shift|SpeedShift|\bHWP\b|Hardware\s*P-?State|CPU\s*Power\s*Management\s*HWP)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.speed-shift-epp";
    public override string Name => "Enable Intel Speed Shift (HWP)";
    public override string Description =>
        "Intel-only: enables Hardware P-States (Speed Shift / HWP) and unlocks the related power-management options so the OS can drive fast frequency transitions (better ramp-up and idle behaviour).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "Enable", ["Enable", "Disable", "UnlockOnly"],
            "Enable sets Speed Shift/HWP on (recommended), Disable turns it off, UnlockOnly only unhides the option."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Speed Shift / HWP";
    // Name-only matching: Intel SST-PP/CP/BF knobs ("APS rocketing", "Scalability", "SST-CP") only mention
    // Speed Shift / HWP in their help text and are not Hardware P-States switches.
    protected override bool MatchHelpText => false;
    protected override bool IsPlatformSupported(IFirmwareImage image) => !IsAmdImage(image);
    protected override string PlatformRejectReason => "Intel-only recipe (AMD platform detected).";

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "Enable");
        bool disable = mode.Equals("Disable", StringComparison.OrdinalIgnoreCase);
        if (disable ? !HasDisableOption(q) : !HasEnableOption(q)) { value = 0; return false; }
        value = disable ? RecipeSetupHelpers.ResolveDisabledValue(q) : RecipeSetupHelpers.ResolveEnabledValue(q);
        return true;
    }
}

/// <summary>Disables C-States / C1E / EIST for overclocking stability.</summary>
public sealed class CStateC1eOcStabilityRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Enhanced\s*C-?States?|\bC-?States?\b|\bC1E\b|Package\s*C\s*State|CPU\s*C\s*State|\bEIST\b|Enhanced\s*Intel\s*SpeedStep|Processor\s*C\s*States)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.cstate-c1e-stability";
    public override string Name => "Disable C-States / C1E / EIST (OC stability)";
    public override string Description =>
        "Disables CPU C-States, Enhanced C1E, Package C-States and EIST to stabilise high overclocks (recommended temporarily while tuning; raises idle power). UnlockOnly is available to just reveal the options.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "Disable", ["Disable", "Enable", "UnlockOnly"],
            "Disable turns C-States/C1E/EIST off for OC stability; Enable restores them; UnlockOnly only unhides the options."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "C-State / C1E / EIST";
    // Name-only matching: help texts of unrelated VR/command options mention C-states.
    protected override bool MatchHelpText => false;

    // "PKG C-state Lat. Neg." (C-state latency negotiation) is not a C-State enable switch: leave it alone.
    private static readonly Regex LatencyKnobPattern = new(@"(Lat\.?\s*Neg|Latency|Negotiation)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && !LatencyKnobPattern.IsMatch(q.Name);

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "Disable");
        bool enable = mode.Equals("Enable", StringComparison.OrdinalIgnoreCase);
        // Only real toggles: skip list selectors such as "Package C State Limit" or "C-State Auto Demotion"
        // that do not offer the target Disabled/Enabled option.
        if (enable ? !HasEnableOption(q) : !HasDisableOption(q)) { value = 0; return false; }
        value = enable ? RecipeSetupHelpers.ResolveEnabledValue(q) : RecipeSetupHelpers.ResolveDisabledValue(q);
        return true;
    }
}

/// <summary>Disables Spread Spectrum (EMI) for accurate BCLK overclocking.</summary>
public sealed class SpreadSpectrumDisableRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Spread\s*Spectrum|\bSSC\b|EMI\s*(Control|Suppression))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.spread-spectrum-disable";
    public override string Name => "Disable Spread Spectrum (BCLK OC)";
    public override string Description =>
        "Disables Spread Spectrum / SSC modulation so the base clock stays at exactly 100.00 MHz (cleaner BCLK overclocking and more accurate timing); only needed for overclocking, default off otherwise.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Spread Spectrum";
    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        // Only touch real toggles (has a Disabled/Off option); skip "Spread %" numeric entries and lists.
        if (!HasDisableOption(q)) { value = 0; return false; }
        value = RecipeSetupHelpers.ResolveDisabledValue(q);
        return true;
    }
}

/// <summary>Enables TPM 2.0 / AMD fTPM / Intel PTT (Windows 11 readiness).</summary>
public sealed class TpmPttEnableRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(\bTPM\b|fTPM|\bPTT\b|Trusted\s*Platform|Security\s*Device\s*Support|Firmware\s*TPM)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.tpm-ftpm-ptt-enable";
    public override string Name => "Enable TPM 2.0 / fTPM / PTT";
    public override string Description =>
        "Enables the firmware TPM (AMD fTPM / Intel PTT) and unlocks TPM-related Setup options — required by Windows 11 and BitLocker device encryption. Questions whose options are only device selectors prefer 'Firmware TPM'.";
    public override ModRecipeCategory Category => ModRecipeCategory.Security;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "TPM";
    // Name-only matching: option help texts often mention TPM on unrelated action items.
    protected override bool MatchHelpText => false;

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!base.MatchesQuestion(q)) return false;
        // Skip TPM command/action items (deactivate, clear, reset, hierarchy changes, test) — only config toggles.
        string n = q.Name;
        return !(n.Contains("Deactivate", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Reset", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Clear", StringComparison.OrdinalIgnoreCase)
              || n.Contains("AUX", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Hierarchy", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Command", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Test", StringComparison.OrdinalIgnoreCase));
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        // Plain toggles ("Security Device Support", "TPM State", ...): Enabled.
        var enabled = q.Options.FirstOrDefault(o =>
            o.Text.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
            o.Text.Contains("Enabled", StringComparison.OrdinalIgnoreCase));
        if (enabled != null) { value = enabled.Value; return true; }

        // Device selectors ("TPM Device Selection": Discrete TPM / Firmware TPM): prefer fTPM/PTT.
        foreach (string pref in new[] { "Firmware TPM", "fTPM", "PTT", "Firmware" })
        {
            var opt = q.Options.FirstOrDefault(o => o.Text.Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (opt != null) { value = opt.Value; return true; }
        }
        // "TPM 2.0" version selectors etc. — prefer a "2.0" option over "1.2".
        var v2 = q.Options.FirstOrDefault(o => o.Text.Contains("2.0", StringComparison.OrdinalIgnoreCase));
        if (v2 != null) { value = v2.Value; return true; }
        return false;
    }
}

/// <summary>Enables Legacy USB / XHCI-EHCI hand-off for USB keyboard, mouse and boot from USB devices.</summary>
public sealed class UsbLegacyBootRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Legacy\s*USB|USB\s*Legacy|XHCI\s*Hand-?off|EHCI\s*Hand-?off|USB\s*Keyboard\s*Support|USB\s*Mass\s*Storage\s*Driver|Port\s*60/64\s*Emulation|USB\s*2\.0\s*Controller\s*Mode)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.usb-legacy-boot";
    public override string Name => "Enable Legacy USB / XHCI hand-off (USB boot)";
    public override string Description =>
        "Enables Legacy USB Support, XHCI/EHCI Hand-off, USB keyboard/mass-storage support and port 60/64 emulation so USB keyboards, mice and installers work during POST and in non-UEFI operating systems.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Legacy USB / XHCI hand-off";

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        // "USB 2.0 Controller Mode": HiSpeed is the wanted option, not "Enabled".
        if (q.Name.Contains("Controller Mode", StringComparison.OrdinalIgnoreCase))
        {
            var hi = q.Options.FirstOrDefault(o => o.Text.Contains("HiSpeed", StringComparison.OrdinalIgnoreCase));
            if (hi != null) { value = hi.Value; return true; }
        }
        if (!HasEnableOption(q)) { value = 0; return false; }
        value = RecipeSetupHelpers.ResolveEnabledValue(q);
        return true;
    }
}

/// <summary>Unlocks Hyper-Threading / SMT and CPU core-count controls (and enables HT when toggled).</summary>
public sealed class HyperThreadingCoresRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Hyper-?Threading|Simultaneous\s*Multithreading|\bSMT\s*(Mode|Control|Support)?\b|Active\s*Processor\s*Cores|Number\s*of\s*CPU\s*Cores|CPU\s*Core\s*(Count|Enable))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.hyperthreading-cores";
    public override string Name => "Unlock Hyper-Threading & CPU core controls";
    public override string Description =>
        "Reveals and enables Hyper-Threading / SMT and unlocks Active Processor Cores / Number of CPU Cores controls (handy on OEM boards that hide them or ship with HT disabled). Numeric core-count questions are only unhidden, never changed.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Hyper-Threading / core-count";
    // Name-only matching: "CLPO Power/Performance Control" etc. only mention HT in their help text.
    protected override bool MatchHelpText => false;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Kind != SetupQuestionKind.OneOf && q.Kind != SetupQuestionKind.CheckBox)
            return false; // numeric core-count questions: unhide only, never rewrite the count
        if (!HasEnableOption(q)) return false;
        value = RecipeSetupHelpers.ResolveEnabledValue(q);
        return true;
    }
}

/// <summary>
/// BIOS-level DRAM / VDIMM / SoC voltage controls (full-tier voltage unlock): reveals hidden
/// DRAM Voltage / DIMM Voltage / VDDQ / VPP / SoC / VCCIO / VCCSA option lists and, when asked, selects
/// the highest voltage the BIOS option list exposes (e.g. the hidden 1.65V / 2.5V / 2.7V tiers that
/// classic Award/AMI boards kept in the IFR option list but never linked into the visible menu).
/// Values ABOVE the stock option list need a board-specific limit patch (see notes §24.2 B) and are
/// never guessed here.
/// <para>
/// G1 (research/older-platforms-lga1150.md §3.2, §4 #4): ASUS LGA1150 stores the Ai Tweaker DRAM rail as an IFR
/// <c>String</c> text field ("DRAM Voltage" @OCMR+0x3CC on Z97-A, +0x3CB on Z87-A, +0x4CA on Maximus VII Hero) with an
/// empty option list, so the old option-list-only matcher answered "Matched only VCCSA — no DRAM rail" on Z97-A/Z87-A
/// while the rail was sitting there visible. The recipe now also matches an exact <c>DRAM Voltage</c> String in a
/// non-HWM varstore: it is unlocked (and reported) but never given a numeric <c>setup_var_cv</c> write — a byte write
/// would corrupt the text field; edit it in BIOS Setup or with RU.efi. Hardware-monitor entries are excluded
/// (<c>SetupHWMOneof</c> "VCCSA"/"DRAM Voltage" = Ignore/Monitor/N/A selectors, not rails — Maximus VII Hero used to
/// latch onto that HWM one-of instead of the real Ai Tweaker rail). Everything else (OneOf DRAM rails such as H81M-E
/// QID 49 / B85M-G, AM4 AOD/CBS rails, AM5) keeps the original behaviour.
/// </para>
/// </summary>
public sealed class DramVoltageUnlockRecipe : Lga1150RecipeBase
{
    private static readonly Regex Pattern = new(
        @"(DRAM\s*Voltage|VDIMM|DIMM\s+Voltage|Memory\s+Voltage|\bVDDQ\b|\bVPP\b|SoC\s*Voltage|VDDCR[_\s]?SOC|VCCIO|VCCSA|DRAM\s+VDD)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>ASUS String-typed AI Tweaker rail — accepted only on this exact name (never "Eventual DRAM Voltage" etc.).</summary>
    private static readonly Regex DramVoltageStringPattern = new(@"^\s*DRAM\s+Voltage\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.dram-voltage-unlock";
    public override string Name => "Unlock DRAM / VDIMM / SoC voltage controls (BIOS level)";
    public override string Description =>
        "Full-tier voltage playbook: reveals hidden DRAM/DIMM/VDIMM/VDDQ/SoC/VCCIO/VCCSA voltage option lists and (Apply mode + SetVoltage=Max) sets the default to the highest voltage the BIOS option list exposes. " +
        "ASUS LGA1150 String-typed rails (DRAM Voltage @OCMR+0x3CC on Z97-A, +0x3CB on Z87-A, +0x4CA on Maximus VII Hero) are matched and unlocked too, but carry no option list: they are unlock-only and edited in BIOS Setup / RU.efi (a numeric setup_var_cv write would corrupt the text field). " +
        "Voltages ABOVE the stock option list need a board-specific limit patch; VCore/SoC caps can also be enforced by AGESA/PMFW and cannot be raised from Setup alone.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default, safe) unhides the voltage option and exports runtime commands; Apply also rewrites the ROM default (only where the varstore is StdDefaults-safe)."),
        new("SetVoltage", "Voltage target", "Keep", ["Keep", "Max"],
            "Keep leaves the current default; Max selects the highest voltage the BIOS option list offers (e.g. a hidden 1.65V / 2.7V entry)."),
    ];
    protected override string TargetLabel => "DRAM/VDIMM/SoC voltage";

    /// <summary>Real DRAM/DIMM rails. A bare "SoC Voltage" (AMD AOD / VDD_SOC) is NOT a DRAM voltage knob.</summary>
    private static readonly Regex DramRailPattern = new(
        @"(DRAM\s*(Voltage|VDD|VDDQ|VPP)|Memory\s*(Voltage|VDD|VDDQ|VPP)|DIMM\s*(Voltage|VDD)|VDIMM\s*Voltage|\bVDDQ\b|\bVPP\b|\bVDIMM\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Optane NVDIMM management commands that mention "DIMM"/"NVDIMM" but are not voltage controls.</summary>
    private static readonly Regex NotAVoltageControl = new(
        @"(NVDIMM|NFIT|Erase-Arm|Interleave|Mailbox|Scrub|Memory\s*Test|Training\s*Mode)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) => true;
    protected override string PlatformRejectReason => "Requires a UEFI firmware image with an HII/IFR Setup model.";

    /// <summary>Hardware-monitor varstores (SetupHWMOneof "VCCSA"/"DRAM Voltage" = Ignore/Monitor/N/A) are not voltage rails.</summary>
    private static bool IsHardwareMonitorEntry(SetupQuestion q) =>
        q.VarRef != null && q.VarRef.VarStoreName.Contains("HWM", StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesDramVoltageQuestion(SetupQuestion q)
    {
        // CBS SMU current-limit selectors (TDC_VDDCR_SOC / EDC_VDDCR_SOC) contain VDDCR_SOC but are not
        // voltage controls — exclude them so AM5/AM4 boards don't latch onto current limits.
        if (q.Name.Contains("TDC", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("EDC", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Pattern.IsMatch(q.Name)) return false;
        if (NotAVoltageControl.IsMatch(q.Name) && !q.Name.Contains("Voltage", StringComparison.OrdinalIgnoreCase)) return false;
        if (!HasVarStore(q) || IsHardwareMonitorEntry(q)) return false;
        return q.Kind switch
        {
            SetupQuestionKind.OneOf => q.Options.Count > 0,
            SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric => true,
            // ASUS String-typed Ai Tweaker rail: unlock-only (no option list, no numeric write).
            SetupQuestionKind.String => DramVoltageStringPattern.IsMatch(q.Name),
            _ => false,
        };
    }

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(MatchesDramVoltageQuestion);

    protected override string? RejectMatches(IReadOnlyList<SetupQuestion> matches) =>
        matches.Any(q => DramRailPattern.IsMatch(q.Name))
            ? null
            : $"Matched only {string.Join(", ", matches.Select(m => m.Name.Trim()).Distinct().Take(6))} — no DRAM/DIMM/VDDQ/VPP voltage rail in this image. "
              + "AOD / 'SoC Voltage' is the VDD_SOC rail (CPU IOD), not DRAM voltage, so the DRAM voltage unlock does not apply.";

    protected override string DescribeMatch(SetupQuestion q)
    {
        if (q.Kind != SetupQuestionKind.String) return q.Name.Trim();
        string vs = q.VarRef?.VarStoreName switch
        {
            Lga1150Gates.OcmrVarStoreName => "OCMR",
            null or "" => "-",
            var n => n,
        };
        return $"{q.Name.Trim()} [QID 0x{q.QuestionId:X4}, String, {vs}+0x{q.VarRef?.ByteOffset ?? 0:X}]";
    }

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1150Target target, out string? note)
    {
        note = null;
        // ASUS String-typed rail: unlock only, never written (there is no option list and a numeric write would
        // overwrite the first byte of the text field).
        if (q.Kind == SetupQuestionKind.String)
        {
            note = "e.g. 1.50000V";
            target = new Lga1150Target(q.OptimalDefault ?? 0, false);
            return true;
        }
        // Numeric override fields (e.g. "VDDSOC Voltage Override", "VDDP Voltage") are unlocked only:
        // their current value is kept and never rewritten (no Options list, so nothing to choose).
        if (q.Kind == SetupQuestionKind.Numeric)
        {
            if (q.OptimalDefault is not long cur) { target = default; return false; }
            target = new Lga1150Target(cur, false);
            return true;
        }
        if (q.Options.Count == 0) { target = default; return false; }
        string setv = RecipeSetupHelpers.GetParam(parameters, "SetVoltage", "Keep");
        if (setv.Equals("Max", StringComparison.OrdinalIgnoreCase))
        {
            target = new Lga1150Target(q.Options.Max(o => o.Value), true);
            return true;
        }
        target = new Lga1150Target(q.OptimalDefault ?? q.Options[0].Value, true);
        return true;
    }
}

/// <summary>
/// Unhides fan-control menus (Smart Fan / Q-Fan / fan curve / fan speed) so the fan policy can be
/// tuned in Setup. Default mode is UnlockOnly (curves untouched); Apply additionally picks a
/// "Full Speed"/"Enabled" option when the question is a toggle that offers one.
/// </summary>
public sealed class FanControlUnlockRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Fan\s*Control|Q-?Fan|Smart\s*Fan|Fan\s*Speed|Fan\s*Profile|Fan\s*Curve|Fan\s*Mode|Fan\s*Duty|Cooling\s*Fan|Fan\s*Full\s*Speed|Full\s*Speed\s*Fan)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.fan-control-unlock";
    public override string Name => "Unlock fan control menus (Smart Fan / Q-Fan / fan curve)";
    public override string Description =>
        "Reveals hidden fan-control menus (Q-Fan / Smart Fan / Fan Control / fan curve / fan speed) that OEM BIOSes hide; UnlockOnly (default) leaves fan policy alone, Apply selects a Full-Speed/Enabled option where the question is a simple toggle.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the fan menus and exports runtime commands; Apply also picks a Full-Speed/Enabled option where one exists."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "fan control";
    protected override bool MatchHelpText => false; // "Active Trip Point" etc. only mention fans in help text

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        if (!mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase))
        {
            var target = q.Options.FirstOrDefault(o =>
                o.Text.Contains("Full Speed", StringComparison.OrdinalIgnoreCase) ||
                o.Text.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                o.Text.Equals("On", StringComparison.OrdinalIgnoreCase));
            if (target != null) { value = target.Value; return true; }
        }
        if (q.Options.Count == 0) return false;
        value = q.OptimalDefault ?? q.Options[0].Value;
        return true;
    }
}

/// <summary>
/// SATA / storage-mode cleanup: sets a SATA Mode Selection (RAID/RST vs AHCI) question to AHCI and turns
/// Intel VMD / RST / Optane / StoreMI / RaidXpert controllers Off. This is the fix for "Windows setup sees
/// no drives" on OEM laptops/desktops that ship with VMD or RAID enabled by default, and the usual prep
/// before switching a SATA controller to plain AHCI.
/// </summary>
public sealed class StorageAhciVmdOffRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(SATA\s*(Mode|Operation|Controller\s*Mode|Mode\s*Selection|Configuration|RAID\s*Mode)|SATA\s*RAID|NVMe\s*RAID|RAID\s*(Mode|Configuration|Option\s*ROM)|VMD(\s*(Controller|Mode|Support|Enable|Configuration|Setup))?\b|Intel\s*RST\b|Rapid\s*Storage|RST\s*(Premium|Mode|Option|Control|Feature)|Optane|StoreMI|RaidXpert)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.sata-ahci-vmd";
    public override string Name => "SATA AHCI + disable Intel VMD / RST / Optane";
    public override string Description =>
        "Sets a SATA Mode Selection question to AHCI and disables Intel VMD, RST/RAID, Optane and Radeon StoreMI/RaidXpert controllers — the fix for 'Windows setup sees no drives' on boards that default to VMD/RAID. " +
        "A bare 'SATA Mode' that is only an Enabled/Disabled SATA-device toggle (LGA1155 ASUS Setup+0x152 next to 'SATA Mode Selection') is never matched or switched off; only real mode selectors offering AHCI are set (MSI's 'SATA Mode' with AHCI Mode/RAID Mode is a real selector). " +
        "Changing the SATA/VMD mode on an installed OS can make it unbootable until the matching storage driver is set; use before installing or after switching drivers.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "SATA mode / VMD / RST";
    protected override bool MatchHelpText => false;

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!(base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox)) return false;
        // S9 (LGA1155 wave, M1): 6/7-series ASUS boards ship a bare 'SATA Mode' (Setup+0x152, Enabled/Disabled, help
        // "Enable or disable SATA Device") right next to 'SATA Mode Selection' (IDE/AHCI/RAID, Setup+0x153). The bare
        // name is a controller enable, not the mode selector — never target it (the old recipe flipped it to 0=Disabled).
        // MSI's 'SATA Mode' offers AHCI Mode / RAID Mode and stays matched as the real selector.
        if (q.Name.Trim().Equals("SATA Mode", StringComparison.OrdinalIgnoreCase)
            && !q.Options.Any(o => o.Text.Contains("AHCI", StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;

        // SATA mode selector: prefer an explicit AHCI option (RAID/RST = 0, AHCI = 1 on most AMI menus).
        var ahci = q.Options.FirstOrDefault(o => o.Text.Contains("AHCI", StringComparison.OrdinalIgnoreCase));
        if (ahci != null) { value = ahci.Value; return true; }

        // Every other switch (VMD controller, RST/Optane, StoreMI, RaidXpert ...): turn it off.
        if (HasDisableOption(q)) { value = RecipeSetupHelpers.ResolveDisabledValue(q); return true; }
        return false;
    }
}

/// <summary>
/// Disables UEFI Secure Boot in Setup defaults (Secure Boot / Secure Boot Control -> Disabled, or the
/// legacy "Other OS" choice). Needed to boot Linux/non-WHQL drivers, DOS/Ventoy media, or after key
/// management changes. "Secure Boot Mode" (Standard/Custom) is left at Standard unless it offers Disabled.
/// </summary>
public sealed class SecureBootDisableRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(\bSecure\s*Boot\b(\s*(Mode|Control|Support|Enable|State|Configuration|Config))?|\bOS\s*Type\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.secure-boot-disable";
    public override string Name => "Disable Secure Boot";
    public override string Description =>
        "Sets Secure Boot / Secure Boot Control to Disabled (or the legacy 'Other OS' option) in Setup defaults and unlocks the option when hidden — required to boot Linux/non-WHQL drivers, Ventoy/DOS or unsigned bootloaders. 'Secure Boot Mode' (Standard/Custom) is not forced to Custom.";
    public override ModRecipeCategory Category => ModRecipeCategory.Security;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Secure Boot";
    protected override bool MatchHelpText => false;

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        if (HasDisableOption(q)) { value = RecipeSetupHelpers.ResolveDisabledValue(q); return true; }
        // Older AMI menus: Secure Boot = [Windows UEFI mode] / [Other OS]
        var other = q.Options.FirstOrDefault(o => o.Text.Contains("Other OS", StringComparison.OrdinalIgnoreCase));
        if (other != null) { value = other.Value; return true; }
        return false; // Secure Boot Mode Standard/Custom etc. — leave alone
    }
}

/// <summary>
/// Sets the "Restore on AC Power Loss" / "AC Power Recovery" policy to Power On (for headless servers,
/// test benches, mining/rigs that must come back after mains power returns).
/// </summary>
public sealed class AcPowerLossOnRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"(Restore\s*(on|after)\s*AC|AC\s*Power\s*(Loss|Recovery|Restore)|After\s*Power\s*(Loss|Failure)|Power\s*Loss\s*(State|Behavior)|Restore\s*AC\s*Power|PWRON\s*After\s*G3|Soft[-\s]?Off\s*Power)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.ac-power-loss-on";
    public override string Name => "Restore on AC Power Loss → Power On";
    public override string Description =>
        "Sets the AC power loss / power recovery policy to Power On so the machine starts again by itself after mains power returns (servers, render nodes, test benches). Leaves 'Power Off' or 'Last State' alone if the firmware does not offer a Power On option.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AC power loss policy";
    protected override bool MatchHelpText => false;

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        var on = q.Options.FirstOrDefault(o => o.Text.Contains("Power On", StringComparison.OrdinalIgnoreCase))
              ?? q.Options.FirstOrDefault(o => o.Text.Contains("Always On", StringComparison.OrdinalIgnoreCase))
              ?? q.Options.FirstOrDefault(o => o.Text.Contains("Turn On", StringComparison.OrdinalIgnoreCase))
              ?? q.Options.FirstOrDefault(o => o.Text.Equals("On", StringComparison.OrdinalIgnoreCase));
        if (on != null) { value = on.Value; return true; }
        return false;
    }
}

/// <summary>
/// Disables Fast Boot (including Ultra Fast Boot) so the POST stays visible, USB boot keys are honoured
/// and there is time to enter Setup — the usual companion fix on boards that hide the boot-menu key or
/// skip USB initialisation when Fast Boot is enabled.
/// </summary>
public sealed class FastBootDisableRecipe : SetupToggleRecipeBase
{
    // Anchored: "Attempt Fast Boot" / "MemTest On Fast Boot" / "RMT On Cold Fast Boot" / "MRC Fast Boot" are
    // memory-training switches that merely share the words "Fast Boot" and must not be disabled here.
    private static readonly Regex Pattern = new(
        @"^\s*(UEFI\s+OS\s+)?(Ultra\s+)?Fast\s*Boot(\s*(Mode|Support|Configuration|Enable))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.fast-boot-disable";
    public override string Name => "Disable Fast Boot";
    public override string Description =>
        "Sets Fast Boot / Ultra Fast Boot to Disabled in Setup defaults so POST stays visible, USB keyboards/installers work and the boot-menu key is honoured. Unhides the option when hidden.";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Fast Boot";
    protected override bool MatchHelpText => false;

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        if (HasDisableOption(q)) { value = RecipeSetupHelpers.ResolveDisabledValue(q); return true; }
        return false;
    }
}
