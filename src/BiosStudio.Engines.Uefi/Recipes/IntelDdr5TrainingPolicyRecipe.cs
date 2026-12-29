using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel DDR5 memory-training policy — the "retrain every POST while tuning" regime the RAM-OC community
/// prescribes (community DDR5 RAM-OC notes, DDR5 guides §5.4/§5.10/§6.9, OCN Z790 thread p441), with the
/// Z890 renames handled:
///   MRC Fast Boot (Z490-Z790)  ->  Fast Boot (Z890, SaSetup+0x1C1; the Setup-varstore "Fast Boot" is the
///                                  Windows/boot toggle and is skipped — see IsMemoryFastBootCopy)
///   Memory Fast Boot (MSI)     ->  Setup+0xE4C, 5 options incl. Slow Training (No Training is never picked)
///   Turn Around Timing Training -> Turn Around Timing Optimization (Z890, OCMR+0x511 / SaSetup+0x240)
///   Round Trip Latency is absent on Z890 (pakt §6.9) -> simply no match there
/// Preset=MaxFrequency (default): MRC/Memory/Fast Boot, Early Command Training, Command Voltage Centering,
///   Early Write/Read Time Centering 2D, Turn Around Timing Training|Optimization, Rank Margin Tool (+Per Bit),
///   Vddq Training, Memory Test (+on Warm Boot) = Disabled; Late Command Training = Enabled.
/// Preset=Daily: the fast-boot trio Enabled (reuse trained data), everything else left at the firmware default.
/// Unlisted matches (DIMM DFE / Read CTLE / RxVref Per-Bit / SenseAmp Offset / Retrain Margin Check / Margin
/// Check Limit) are unlocked and kept at their current default — pakt: leave them Auto / one at a time.
/// Mode=UnlockOnly default (unhide + setup_var_cv commands); Apply also rewrites the Optimal/Failsafe defaults.
/// See research/memory-oc-community-methods.md §4 R2.
/// </summary>
public sealed class IntelDdr5TrainingPolicyRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot|Fast\s*Boot" +
        @"|Early\s*Command\s*Training|Late\s*Command\s*Training|Command\s*Voltage\s*Centering" +
        @"|Early\s*(Write|Read)\s*Time\s*Centering\s*2D" +
        @"|Turn\s*Around\s*Timing\s*(Training|Optimization)" +
        @"|Rank\s*Margin\s*Tool(\s*Per\s*Bit)?|Vddq\s*Training|Retrain\s*Margin\s*Check|Margin\s*Check\s*Limit" +
        @"|SenseAmp\s*Offset\s*Training|DIMM\s*DFE\s*Training|Read\s*CTLE\s*Training|RxVref\s*Per-?Bit\s*Training" +
        @"|Memory\s*Test(\s*on\s*Warm\s*Boot)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> FastBootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MRC Fast Boot", "Memory Fast Boot", "Fast Boot",
    };

    private static readonly HashSet<string> DisableForMax = new(StringComparer.OrdinalIgnoreCase)
    {
        "MRC Fast Boot", "Memory Fast Boot", "Fast Boot",
        "Early Command Training",
        "Command Voltage Centering",
        "Early Write Time Centering 2D",
        "Early Read Time Centering 2D",
        "Turn Around Timing Training",
        "Turn Around Timing Optimization",
        "Rank Margin Tool",
        "Rank Margin Tool Per Bit",
        "Vddq Training",
        "Memory Test",
        "Memory Test on Warm Boot",
    };

    private static readonly HashSet<string> EnableForMax = new(StringComparer.OrdinalIgnoreCase)
    {
        "Late Command Training",
    };

    public override string Id => "uefi.intel-ddr5-training-policy";
    public override string Name => "Intel DDR5 memory training policy unlock & presets";
    public override string Description =>
        "Unlocks and sets the Intel DDR5 memory-training policy knobs (ASUS Z690-Z890 / MSI / GIGABYTE), with the " +
        "Z890 renames (MRC Fast Boot -> Fast Boot in SaSetup, Turn Around Timing Training -> Turn Around Timing " +
        "Optimization, no Round Trip Latency). Preset=MaxFrequency: MRC/ Memory/ Fast Boot, Early Command Training, " +
        "Command Voltage Centering, Early Write/Read Time Centering 2D, Turn Around Timing (Training|Optimization), " +
        "Rank Margin Tool (+Per Bit), Vddq Training and Memory Test Disabled; Late Command Training Enabled; " +
        "DIMM DFE / Read CTLE / RxVref / SenseAmp / Margin Check items unlocked and kept. Preset=Daily: fast boot " +
        "re-enabled, the rest left at firmware defaults. UnlockOnly (default) exports setup_var_cv commands; Apply " +
        "rewrites the ROM defaults. Full retrain every POST can take 10-60 s+ per boot.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Training policy", "MaxFrequency", ["MaxFrequency", "Daily"],
            "MaxFrequency = full-retrain OC policy (fast boot off, ECT/CVC/2D centering/TAT/RMT off, LCT on, 2D centering off); Daily = fast-boot trio Enabled, everything else at the firmware default."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel DDR5 training policy";
    protected override bool MatchHelpText => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override bool IsPlatformSupported(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup) return false;
        // AMD -> uefi.amd-am5-training-policy; X299 / W790 / C621 training knobs live in SocketMemoryConfig
        // with a desynced string table (options resolve to "Network Card"/"BEV Device"/"AssetTag"), so a
        // text-resolved policy must not run there — uefi.hedt-purley-memory-oc / uefi.c621-* own those
        // boards (research §4 R2 gate).
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        if (HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup)) return false;
        // OEM laptops (Acer AN515-58, ThinkPad T580, Clevo/XMG) expose the same reference labels — the
        // Acer AN515-58 even carries SiInitPreMemFsp — but their DRAM is DDR4/LPDDR and the recipe's
        // reject text has always said desktop only (research/recipe-specs-laptops.md §2: every
        // Intel-laptop name also matches a desktop Z790).
        if (OemLaptopGates.IsOemLaptop(image)) return false;
        // DDR5 desktop gate (research/recipe-applicability-matrix.md A8): the recipe used to be READY on
        // DDR4 Z170/Z390/Z490 (same MRC Fast Boot / Early Command Training names, DDR4 training knobs).
        // Require BOTH a DDR5 platform marker — the LGA1700 SiInitPreMemFsp PEIM D9117BD7 or the LGA1851
        // one 5B7CC220, absent on Z170/Z390/Z490 — AND DDR5 vocabulary in the Setup model (Z690/Z790/Z890
        // expose 'DDR5 ...' training questions; DDR4 Z690/Z790 variants do not).
        bool hasDdr5Fsp = image is UefiFirmwareImage uefi
            && (RecipeSetupHelpers.HasFfsGuid(uefi, Lga1700SiInitPreMemFspGuid)
                || RecipeSetupHelpers.HasFfsGuid(uefi, Lga1851SiInitPreMemFspGuid));
        bool hasDdr5Vocabulary = setup.AllQuestions.Any(q => q.Name.Contains("DDR5", StringComparison.OrdinalIgnoreCase));
        return hasDdr5Fsp && hasDdr5Vocabulary;
    }
    protected override string PlatformRejectReason =>
        "Intel DDR5 desktop (LGA1700/LGA1851: Z690/Z790/Z890) only — DDR4 platforms (Z170/Z390/Z490 and DDR4 Z690/Z790 boards) have no DDR5 training knobs, OEM laptops are excluded, AMD uses uefi.amd-am5-training-policy and X299/W790/C621 SocketMemoryConfig labels are string-desynced (use uefi.hedt-purley-memory-oc).";

    /// <summary>SiInitPreMemFsp PEIM on LGA1700 (Alder Lake / Raptor Lake): mov edx, 0x59B (1435 mV) clamp.</summary>
    private static readonly Guid Lga1700SiInitPreMemFspGuid = new("D9117BD7-0807-4F38-B773-AD86A791EAFC");
    /// <summary>SiInitPreMemFsp PEIM on LGA1851 (Arrow Lake, Z890/B860).</summary>
    private static readonly Guid Lga1851SiInitPreMemFspGuid = new("5B7CC220-E183-481C-87F4-27A92D8DB88F");

    /// <summary>
    /// True for the System Agent "Fast Boot" (MRC fast path, SaSetup varstore — help "fast path thru the MRC"
    /// on MSI). The Setup-varstore "Fast Boot" is the Windows/boot toggle and must never be matched here.
    /// </summary>
    private static bool IsMemoryFastBootCopy(SetupQuestion q)
    {
        string vs = q.VarRef?.VarStoreName ?? "";
        if (vs.Contains("SaSetup", StringComparison.OrdinalIgnoreCase))
            return true;
        return (q.Help ?? "").Contains("MRC", StringComparison.OrdinalIgnoreCase);
    }

    protected override bool MatchesQuestion(SetupQuestion q)
    {
        if (!base.MatchesQuestion(q)) return false;
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox)) return false;
        if (q.Name.Trim().Equals("Fast Boot", StringComparison.OrdinalIgnoreCase) && !IsMemoryFastBootCopy(q))
            return false; // the boot-menu Fast Boot is a different knob (uefi.fast-boot-disable)
        return true;
    }

    // ASUS/MSI/GIGABYTE spell the pair "Enabled"/"Disabled"; some AGESA/OEM modules use "Enable"/"Disable".
    private static bool TryDisabled(SetupQuestion q, out long value) =>
        RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Disabled", "Disable", "Off");

    private static bool TryEnabled(SetupQuestion q, out long value) =>
        RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, "Enabled", "Enable", "On");

    /// <summary>Keep the firmware default (the report's "rest Auto"): never invents a value, never emits write-0.</summary>
    private static bool TryKeep(SetupQuestion q, out long value)
    {
        if (q.OptimalDefault is long cur)
        {
            value = cur;
            return true;
        }
        value = 0;
        return false;
    }

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "MaxFrequency").Trim();
        string name = q.Name.Trim();

        if (preset.Equals("Daily", StringComparison.OrdinalIgnoreCase))
            return FastBootNames.Contains(name) ? TryEnabled(q, out value) : TryKeep(q, out value);

        if (DisableForMax.Contains(name)) return TryDisabled(q, out value);
        if (EnableForMax.Contains(name)) return TryEnabled(q, out value);
        return TryKeep(q, out value);
    }
}
