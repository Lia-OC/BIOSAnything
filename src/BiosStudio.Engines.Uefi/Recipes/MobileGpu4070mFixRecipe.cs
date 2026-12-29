using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Dedicated RTX 4070M LP / RTX 4060M LP and other Laptop-GPU-in-Desktop Fix recipe (ASPM + MMIOH + BAR1):
///  - Unlocks &amp; sets Optimal/Failsafe defaults (with NVRAM Dual-Sync) across <c>SocketIioConfig</c>,
///    <c>IntelRCSetup</c>, <c>PchSetup</c>, <c>Setup</c>, and <c>AmdSetup</c> for PCIe ASPM, L1 Substates,
///    ClockPM/CLKREQ#, PCH/DMI/Native ASPM, Above 4G Decoding, MMIO High Base (56T/40T/1T),
///    MMIO High Granularity Size (256G/512G/64G), and CSM Support.
///  - Emits per-question <c>setup_var_cv</c> / <c>RU.efi</c> / <c>amisetupwriter</c> commands, the verified
///    AD106M &amp; GA100 GRUB ECAM <c>+0xbb0</c>/<c>+0xbc0</c> 64 MiB BAR1 script (with primary-display
///    <c>BOOTFB</c> PCI Cmd bit 1 save/clear/restore before <c>echo</c>), and the Linux
///    <c>/etc/modprobe.d/nvidia-graphics-drivers.conf</c> RTD3/S0ix shadow fix.
/// </summary>
public sealed class MobileGpu4070mFixRecipe : IParameterizedModRecipe
{
    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("DisableReBarForSmallBar1", "Disable Re-Size BAR", "false", ["false", "true"],
            "When false, unlocks Re-Size BAR visibility; when true, defaults Re-Size BAR to Disabled for tight MMIOH / 64 MiB BAR1 setups."),
        new("MmioHighBase", "MMIO High Base", "56T", ["56T", "40T", "1T"],
            "Preferred 64-bit MMIOH base address (56T/40T/1T within Skylake-E 46-bit physical space)."),
        new("MmioHighGranularity", "MMIO High Granularity", "256G", ["256G", "512G", "64G"],
            "Preferred per-stack MMIOH granularity (256G/512G for 4x A100 + 4070M, or 64G when all BAR1s are capped to 64 MiB)."),
    ];
    private static readonly Regex AspmDisablePattern = new(
        @"(Global\s*IIO\s*ASPM|PCIe?\s*ASPM|Link\s*ASPM|ASPM\s*Support|L1\s*Substates?|Clock\s*Power\s*Management|Clock\s*PM|CLKREQ|PCH\s*PCIe?\s*ASPM|DMI\s*(Link\s*)?ASPM|Native\s*ASPM|PCI\s*Express\s*Native\s*Power)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Above4GPattern = new(
        @"Above\s*4G",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MmioHighBasePattern = new(
        @"MMIO\s*High\s*Base|MMIOH\s*Base",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MmioHighGranPattern = new(
        @"MMIO\s*High\s*Granularity|MMIOH\s*(Granularity|Size)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CsmPattern = new(
        @"\bCSM\s*Support\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReBarPattern = new(
        @"(Re-?Size\s*BAR|Resizable\s*BAR)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// When false (default), Re-Size BAR Support is unlocked &amp; left visible.
    /// When true, sets Re-Size BAR Support default to Disabled (0) for tight MMIOH / 64 MiB BAR1 setups.
    /// </summary>
    public bool DisableReBarForSmallBar1 { get; set; }
    public string MmioHighBase { get; set; } = "56T";
    public string MmioHighGranularity { get; set; } = "256G";

    public string Id => "uefi.mobile-gpu-4070m-fix";
    public string Name => "RTX 4070M LP / 4060M LP / Mobile-GPU-in-Desktop Fix (ASPM + MMIOH + BAR1)";
    public string Description =>
        "Fixes laptop-GPU-in-a-desktop issues — RTX 4070 Laptop (AD106M 10de:2860) / RTX 4060 Laptop (AD107M 10de:28E0) LP cards and other mobile GPUs on desktop boards — such as bus-drop (Xid 79), no display, and multi-GPU MMIOH exhaustion. Works on ANY UEFI board with ASPM / Above 4G / MMIOH options (Intel Z170–Z890, X99/X299, C621/C622; AMD AM4/AM5, TRX40/WRX80), not C621-specific: disables BIOS PCIe/IIO/PCH/DMI/Native ASPM, L1 Substates, ClockPM and CSM; enables Above 4G and MMIO High Base/Granularity; and emits the verified GRUB ECAM 64 MiB BAR1 (+0xbb0/+0xbc0) script plus the Linux RTD3/S0ix shadow fix.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    private enum FixRole { None, AspmDisable, Above4G, MmioBase, MmioGran, CsmDisable, ReBar }

    private static FixRole Classify(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric))
            return FixRole.None;

        string text = q.Name;
        string help = q.Help;
        if (AspmDisablePattern.IsMatch(text) || AspmDisablePattern.IsMatch(help)) return FixRole.AspmDisable;
        if (Above4GPattern.IsMatch(text)) return FixRole.Above4G;
        if (MmioHighBasePattern.IsMatch(text)) return FixRole.MmioBase;
        if (MmioHighGranPattern.IsMatch(text)) return FixRole.MmioGran;
        if (CsmPattern.IsMatch(text)) return FixRole.CsmDisable;
        if (ReBarPattern.IsMatch(text)) return FixRole.ReBar;
        return FixRole.None;
    }

    public static List<SetupQuestion> FindMatchingQuestions(ISetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions.Where(q => Classify(q) != FixRole.None));

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindMatchingQuestions(setup);
        bool hasCoreTarget = matches.Any(q => Classify(q) is FixRole.AspmDisable or FixRole.Above4G or FixRole.MmioBase or FixRole.MmioGran or FixRole.ReBar);
        if (!hasCoreTarget)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No ASPM/ClockPM/L1-Substates or Above 4G/MMIOH/ReBAR Setup questions found in this image.",
            };
        }

        bool disableRebar = RecipeSetupHelpers.GetBoolParam(parameters, "DisableReBarForSmallBar1", DisableReBarForSmallBar1);
        string pBase = RecipeSetupHelpers.GetParam(parameters, "MmioHighBase", MmioHighBase);
        string pGran = RecipeSetupHelpers.GetParam(parameters, "MmioHighGranularity", MmioHighGranularity);

        int aspmCnt = matches.Count(q => Classify(q) == FixRole.AspmDisable);
        int mmioCnt = matches.Count(q => Classify(q) is FixRole.Above4G or FixRole.MmioBase or FixRole.MmioGran);
        int csmCnt = matches.Count(q => Classify(q) == FixRole.CsmDisable);
        int rebarCnt = matches.Count(q => Classify(q) == FixRole.ReBar);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} target Setup option(s): ASPM/ClockPM/L1={aspmCnt}, Above4G/MMIOH={mmioCnt} (Base={pBase}, Gran={pGran}), CSM={csmCnt}, ReBAR={rebarCnt}.",
        };

        foreach (var q in matches)
        {
            var role = Classify(q);
            if (role == FixRole.ReBar && !disableRebar)
            {
                preview.PlannedSteps.Add($"Unlock visibility & Access=USER on '{q.Name}' (leaving default unchanged; set DisableReBarForSmallBar1=true to default Disabled).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
            else
            {
                long target = ResolveTargetValue(q, role, pBase, pGran);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {target} ({DescribeOption(q, target)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
        }

        AppendGrubAndLinuxGuides(preview.RuntimeCommands);
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = FindMatchingQuestions(setup);
        bool hasCoreTarget = matches.Any(q => Classify(q) is FixRole.AspmDisable or FixRole.Above4G or FixRole.MmioBase or FixRole.MmioGran or FixRole.ReBar);
        if (!hasCoreTarget)
            return new ModRecipeResult { Success = false, Error = "No ASPM/ClockPM/L1-Substates or Above 4G/MMIOH/ReBAR Setup questions found." };

        bool disableRebar = RecipeSetupHelpers.GetBoolParam(parameters, "DisableReBarForSmallBar1", DisableReBarForSmallBar1);
        string pBase = RecipeSetupHelpers.GetParam(parameters, "MmioHighBase", MmioHighBase);
        string pGran = RecipeSetupHelpers.GetParam(parameters, "MmioHighGranularity", MmioHighGranularity);

        var runtimeCmds = new List<string>();
        int modified = 0;

        foreach (var q in matches)
        {
            var role = Classify(q);
            foreach (var s in q.Suppressions)
                if (s.Active && s.CanToggle) setup.SetSuppressionActive(s, false, out _);
            setup.SetAccessLevel(q, SetupAccessLevel.User, out _);

            if (role == FixRole.ReBar && !disableRebar)
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
                continue;
            }

            long target = ResolveTargetValue(q, role, pBase, pGran);
            bool o1 = setup.SetOptimalDefault(q, target, out _);
            bool o2 = setup.SetFailsafeDefault(q, target, out _);
            if (o1 || o2) modified++;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
        }

        AppendGrubAndLinuxGuides(runtimeCmds);

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared RTX 4070M LP / 4060M LP / Mobile-GPU-in-Desktop Fix across {matches.Count} Setup option(s) ({modified} default(s) updated; Base={pBase}, Gran={pGran}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static long ResolveTargetValue(SetupQuestion q, FixRole role, string prefBase, string prefGran)
    {
        switch (role)
        {
            case FixRole.AspmDisable:
            case FixRole.CsmDisable:
            case FixRole.ReBar:
                return RecipeSetupHelpers.ResolveDisabledValue(q);
            case FixRole.Above4G:
                return RecipeSetupHelpers.ResolveEnabledValue(q);
            case FixRole.MmioBase:
                return RecipeSetupHelpers.ResolveByPreferredLabels(q, prefBase, "56T", "40T", "1T");
            case FixRole.MmioGran:
                return RecipeSetupHelpers.ResolveByPreferredLabels(q, prefGran, "256G", "512G", "64G");
            default:
                return q.OptimalDefault ?? 0L;
        }
    }

    private static string DescribeOption(SetupQuestion q, long val)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == val);
        return opt != null ? opt.Text : $"0x{val:X}";
    }

    public static string BuildGrubEcamBar1Script() =>
        """
        # === GRUB ECAM 64 MiB BAR1 Script (/boot/grub/custom.cfg) ===
        # ECAM formula: cfg = mcfg_base + (bus << 20) + (dev << 15) + (fn << 12)
        # Example (Gigabyte C621 MCFG 0x80000000): 17:00.0 -> 0x81700000, 18:00.0 -> 0x81800000
        # NOTE: Wrap GRUB regexp in SINGLE quotes and restore PCI Cmd bit 1 (0x0002) BEFORE any echo for BOOTFB safety!
        # Validate with: sudo grub-script-check /boot/grub/custom.cfg
        insmod memrw
        insmod regexp
        function ad106m_set_bar1_64m {
          set cfg=$1; set cmd=$2; set rebar=$3; set bar1=$4
          read_dword $cfg id
          if [ "$id" != "286010de" ]; then return; fi
          read_word $rebar cap
          if [ "$cap" != "15" ]; then return; fi
          read_dword $bar1 b1
          if ! regexp '^[0-9a-f]*[19]$' "$b1"; then return; fi
          read_word $cmd orig_cmd
          write_word $cmd 0x0000 0x0002
          write_dword $bar1 0x00000600 0x00001f00
          write_word $cmd $orig_cmd 0x0002
        }
        function ga100_set_bar1_64m {
          set cfg=$1; set cmd=$2; set rebar=$3; set bar1=$4
          read_dword $cfg id
          if [ "$id" != "20b510de" ]; then return; fi
          read_word $rebar cap
          if [ "$cap" != "15" ]; then return; fi
          read_dword $bar1 b1
          if ! regexp '^[0-9a-f]*[19]$' "$b1"; then return; fi
          read_word $cmd orig_cmd
          write_word $cmd 0x0000 0x0002
          write_dword $bar1 0x00000600 0x00001f00
          write_word $cmd $orig_cmd 0x0002
        }
        # Invoke before linux/initrd (adjust addresses for your MCFG base + BDF):
        # ad106m_set_bar1_64m 0x81700000 0x81700004 0x81700bb0 0x81700bc0
        # ga100_set_bar1_64m  0x80300000 0x80300004 0x80300bb0 0x80300bc0
        """.Trim();

    public static string BuildLinuxRtd3ShadowGuide() =>
        """
        # === Linux Kernel & nvidia-open Mobile RTD3 / S0ix Shadow Fix ===
        # 1. Kernel cmdline (/etc/default/grub): add pcie_aspm=off (and pci=realloc=on if needed; NO nomodeset)
        # 2. Shadow EXACT filename /etc/modprobe.d/nvidia-graphics-drivers.conf (do NOT use 99-*.conf!):
        options nvidia NVreg_EnableS0ixPowerManagement=0
        options nvidia NVreg_DynamicPowerManagement=0x00
        # 3. Rebuild initramfs & verify after reboot:
        sudo update-initramfs -u -k $(uname -r)
        grep -E 'DynamicPowerManagement|S0ix' /proc/driver/nvidia/params
        """.Trim();

    private static void AppendGrubAndLinuxGuides(List<string> dst)
    {
        dst.Add(BuildGrubEcamBar1Script());
        dst.Add(BuildLinuxRtd3ShadowGuide());
    }
}
