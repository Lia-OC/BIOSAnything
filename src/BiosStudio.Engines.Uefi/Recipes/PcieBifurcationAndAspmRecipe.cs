using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Discovers Xeon/Intel <c>SocketIioConfig</c> (<c>DD84017E-7F52-48F9-B16E-50ED9E0DBE27</c>) <c>IOU0/IOU1/IOU2</c>
/// PCIe bifurcation, <c>Above 4G</c>, <c>MMIO High Base</c>/<c>Granularity</c>, and <c>PCIe ASPM</c>/<c>L1 Substates</c>/
/// <c>ClockPM</c>/<c>Native ASPM</c> options, unlocks and applies presets, and emits ready-to-run
/// <c>setup_var_cv</c> + <c>amisetupwriter</c> + GRUB ECAM BAR1 / Linux MMIO templates.
/// </summary>
public sealed class PcieBifurcationAndAspmRecipe : IModRecipe
{
    private static readonly Regex BifurcationPattern = new(
        @"(IOU\s*[0-3]\b|IIO\s*PCIE\s*Port\s*Bifurcation|PCIe\s*Bifurcation|x4x4x4x4|x8x4x4|x8x8)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MmioAbove4GPattern = new(
        @"(Above\s*4G|MMIO\s*High\s*(Base|Granularity|Size)|MMIOH)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AspmPattern = new(
        @"(PCIe?\s*ASPM|ASPM\s*Support|L1\s*Substates?|Clock\s*PM|Native\s*ASPM|PCI\s*Express\s*Native\s*Power)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Optional preferred bifurcation label fragment (e.g. "x4x4x4x4" or "x8x8").</summary>
    public string? PreferredBifurcationPreset { get; set; }

    /// <summary>When true, disables PCIe ASPM / L1 Substates / ClockPM defaults (recommended for GPU/NVMe stability).</summary>
    public bool DisableAspmDefaults { get; set; } = true;

    /// <summary>When true, enables Above 4G Decoding defaults.</summary>
    public bool EnableAbove4G { get; set; } = true;

    public string Id => "uefi.pcie-aspm-mmio";
    public string Name => "PCIe Bifurcation (SocketIioConfig IOU), MMIOH & ASPM Preset";
    public string Description =>
        "Discovers SocketIioConfig IOU0/IOU1/IOU2 bifurcation, Above 4G, MMIO High Base/Granularity, and PCIe ASPM/L1 Substates/ClockPM/Native ASPM; unlocks hidden entries, applies presets, and emits setup_var_cv + GRUB ECAM BAR1 templates.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public static List<SetupQuestion> FindMatchingQuestions(ISetupModel setup)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SetupQuestion>();
        foreach (var q in setup.AllQuestions)
        {
            if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric)) continue;
            // AM4 PBS rows are matched by their HELP text ("x8x4x4"/"x4x4x4x4") and are a different feature (chipset/CPU
            // lane split) than the Intel SocketIioConfig IOU bifurcation this recipe owns. The PBS
            // 'PCIe/GFX Lanes Configuration' pair shares one varinfo (AMD_PBS_SETUP+0x11) and used to be planned twice
            // with conflicting targets (x4x4x4x4 then x16) - skip the AMD PBS varstore here (am4-mods-deep sec. 4.1).
            if (IsAmdPbsQuestion(q)) continue;
            if (!(IsBifurcation(q) || IsMmioOrAbove4G(q) || IsAspm(q))) continue;

            // One target per variable: two matched rows that share (VarStore, offset) would otherwise get two
            // default writes (the second silently wins) and two conflicting preview steps.
            string key = string.IsNullOrEmpty(q.VarRef?.VarStoreName) || q.VarRef!.ByteOffset < 0
                ? $"q:{q.Name.Trim()}:{q.QuestionId}:{q.Kind}"
                : $"vs:{q.VarRef.VarStoreName}:{q.VarRef.ByteOffset}:{q.Kind}";
            if (seen.Add(key)) result.Add(q);
        }
        return result;
    }

    /// <summary>AMD PBS variable (<c>AMD_PBS_SETUP</c>): lane/bifurcation options owned by the AM4 PBS recipes.</summary>
    private static bool IsAmdPbsQuestion(SetupQuestion q) =>
        q.VarRef?.VarStoreName?.Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase) == true;

    // Narrowly match genuine bifurcation questions (never blanket-match all 200+ SocketIioConfig questions!)
    private static bool IsBifurcation(SetupQuestion q) =>
        BifurcationPattern.IsMatch(q.Name) || BifurcationPattern.IsMatch(q.Help);

    private static bool IsMmioOrAbove4G(SetupQuestion q) =>
        MmioAbove4GPattern.IsMatch(q.Name) || MmioAbove4GPattern.IsMatch(q.Help);

    private static bool IsAspm(SetupQuestion q) =>
        AspmPattern.IsMatch(q.Name) || AspmPattern.IsMatch(q.Help);

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No UEFI Setup IFR model found." };

        var matches = FindMatchingQuestions(setup);
        int bifCount = matches.Count(IsBifurcation);
        int mmioCount = matches.Count(IsMmioOrAbove4G);
        int aspmCount = matches.Count(IsAspm);

        var preview = new ModRecipePreview
        {
            IsApplicable = matches.Count > 0,
            RiskLevel = SecuritySeverity.Warning,
            Summary = matches.Count > 0
                ? $"Found {matches.Count} PCIe/MMIO/ASPM option(s) (Bifurcation={bifCount}, Above4G/MMIOH={mmioCount}, ASPM={aspmCount})."
                : "No PCIe bifurcation, MMIOH, or ASPM options found in Setup IFR.",
        };

        foreach (var q in matches)
        {
            long target = ResolveTargetValue(q);
            preview.PlannedSteps.Add($"Unlock & configure '{q.Name}' -> {target} ({DescribeOption(q, target)}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
        }

        if (matches.Count > 0)
        {
            preview.RuntimeCommands.Add(
                "GRUB ECAM 64 MiB BAR1 (+0xbb0/+0xbc0, AD106M/GA100 — see 'uefi.mobile-gpu-4070m-fix' for full guarded script): " +
                "write_word <cmd> 0x0000 0x0002; write_dword <bar1_0xbc0> 0x00000600 0x00001f00; write_word <cmd> <orig> 0x0002  |  kernel: pcie_aspm=off");
        }

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No UEFI Setup IFR model found." };

        var matches = FindMatchingQuestions(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No PCIe bifurcation, Above 4G/MMIOH, or ASPM options found." };

        var runtimeCmds = new List<string>();
        int modified = 0;

        foreach (var q in matches)
        {
            long target = ResolveTargetValue(q);
            foreach (var s in q.Suppressions)
                if (s.Active && s.CanToggle) setup.SetSuppressionActive(s, false, out _);
            setup.SetAccessLevel(q, SetupAccessLevel.User, out _);

            bool o1 = setup.SetOptimalDefault(q, target, out _);
            bool o2 = setup.SetFailsafeDefault(q, target, out _);
            if (o1 || o2) modified++;

            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
        }

        runtimeCmds.Add(
            "GRUB ECAM 64 MiB BAR1 (+0xbb0/+0xbc0, AD106M/GA100 — see 'uefi.mobile-gpu-4070m-fix' for full guarded script): " +
            "write_word <cmd> 0x0000 0x0002; write_dword <bar1_0xbc0> 0x00000600 0x00001f00; write_word <cmd> <orig> 0x0002  |  kernel: pcie_aspm=off");

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared PCIe/MMIO/ASPM preset for {matches.Count} option(s) ({modified} default(s) updated).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private long ResolveTargetValue(SetupQuestion q)
    {
        if (IsBifurcation(q))
        {
            string want = string.IsNullOrWhiteSpace(PreferredBifurcationPreset) ? "x4x4x4x4" : PreferredBifurcationPreset!;
            var match = q.Options.FirstOrDefault(o => o.Text.Contains(want, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Value;
            return q.OptimalDefault ?? q.Options.FirstOrDefault()?.Value ?? 0L;
        }

        if (IsMmioOrAbove4G(q))
        {
            if (q.Name.Contains("Above", StringComparison.OrdinalIgnoreCase))
            {
                var opt = q.Options.FirstOrDefault(o =>
                    o.Text.Contains(EnableAbove4G ? "Enabled" : "Disabled", StringComparison.OrdinalIgnoreCase));
                return opt?.Value ?? (EnableAbove4G ? 1L : 0L);
            }
            // MMIO High Granularity / Base: prefer 256G or largest reasonable preset if present
            var gran = q.Options.FirstOrDefault(o => o.Text.Contains("256G", StringComparison.OrdinalIgnoreCase) || o.Text.Contains("512G", StringComparison.OrdinalIgnoreCase));
            return gran?.Value ?? q.OptimalDefault ?? 0L;
        }

        // ASPM / L1 Substates / ClockPM / Native ASPM
        if (DisableAspmDefaults)
        {
            var dis = q.Options.FirstOrDefault(o =>
                o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
                o.Text.Equals("Off", StringComparison.OrdinalIgnoreCase));
            return dis?.Value ?? 0L;
        }
        return q.OptimalDefault ?? 0L;
    }

    private static string DescribeOption(SetupQuestion q, long val)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == val);
        return opt != null ? opt.Text : $"0x{val:X}";
    }
}
