using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unlocks &amp; configures Intel iGPU DVMT Pre-Allocated, DVMT Total Gfx Mem, Aperture Size, and GTT Size
/// in UEFI Setup (with Dual-Sync + <c>setup_var_cv</c> / <c>RU.efi</c> export).
/// <para>
/// S7 (LGA1155 wave): ASUS 6/7-series boards spell DVMT Pre-Allocated <c>iGPU Memory</c> (Setup+0x21F on Z77-V DELUXE:
/// Auto / 32M / 64M / 96M / 128M / …; twins at QID 0x0161/0x0162). It is matched as the DVMT pre-alloc role — with
/// precedence over <c>GTT Size</c>, which is a different knob (GTT is skipped whenever an <c>iGPU Memory</c> question
/// exists, so the Z77 'Hackintosh 64 MB DVMT' target is actually set). LGA1150 (DVMT Pre-Allocated) and boards without
/// <c>iGPU Memory</c> (P67, ASRock, MSI) keep the original behaviour
/// (research/older-platforms-lga1155-x58-lga775.md §3.3 M2, §4 S7).
/// </para>
/// </summary>
public sealed class IgpuDvmtApertureRecipe : IParameterizedModRecipe
{
    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("DvmtPreAlloc", "DVMT Pre-Allocated", "64M", ["64M", "128M", "32M"],
            "Pre-allocated iGPU framebuffer memory (64M/128M required for 4K HiDPI / Hackintosh)."),
        new("ApertureSize", "Aperture Size", "512M", ["512M", "1024M", "256M"],
            "iGPU PCIe graphics aperture window size."),
        new("Mode", "Apply Mode", "UnlockAndApplyDefaults", ["UnlockAndApplyDefaults", "UnlockOnly"],
            "Apply defaults in ROM (with Dual-Sync) or only unhide the DVMT/Aperture menus."),
    ];
    private static readonly Regex DvmtPrePattern = new(@"DVMT\s*Pre-?Allocated", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DvmtTotalPattern = new(@"DVMT\s*Total\s*Gfx\s*Mem", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AperturePattern = new(@"\bAperture\s*Size\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GttPattern = new(@"\bGTT\s*Size\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>
    /// LGA1155 (Z68/P67/Z77) ASUS spells DVMT Pre-Allocated <c>iGPU Memory</c> (Setup+0x21F on Z77-V DELUXE:
    /// Auto / 32M / 64M / 96M / 128M / …). It is the real DVMT pre-alloc on that generation and takes precedence over
    /// <c>GTT Size</c>, which is a different knob (research/older-platforms-lga1155-x58-lga775.md §3.3 M2, §4 S7).
    /// </summary>
    private static readonly Regex IgpuMemoryPattern = new(@"^\s*iGPU\s+Memory\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string DvmtPreAlloc { get; set; } = "64M";
    public string ApertureSize { get; set; } = "512M";
    public string Mode { get; set; } = "UnlockAndApplyDefaults";

    public string Id => "uefi.igpu-dvmt-aperture";
    public string Name => "Intel iGPU DVMT Pre-Allocated & Aperture Boost";
    public string Description =>
        "Unlocks and sets DVMT Pre-Allocated (64M/128M/32M), DVMT Total Gfx Mem (MAX), Aperture Size (512M/1024M/256M), and GTT Size for high-DPI/Hackintosh/iGPU workloads. " +
        "On LGA1155 ASUS boards (Z68/P67/Z77) DVMT Pre-Allocated is spelled 'iGPU Memory' (Setup+0x21F on Z77-V DELUXE) and is the primary target — GTT Size is only used when no 'iGPU Memory' control exists.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private enum Role { None, DvmtPre, DvmtTotal, Aperture, Gtt }

    private static Role Classify(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.Numeric)) return Role.None;
        if (IgpuMemoryPattern.IsMatch(q.Name)) return Role.DvmtPre; // LGA1155 ASUS 'iGPU Memory' (real DVMT pre-alloc)
        if (DvmtPrePattern.IsMatch(q.Name)) return Role.DvmtPre;
        if (DvmtTotalPattern.IsMatch(q.Name)) return Role.DvmtTotal;
        if (AperturePattern.IsMatch(q.Name)) return Role.Aperture;
        if (GttPattern.IsMatch(q.Name)) return Role.Gtt;
        return Role.None;
    }

    /// <summary>
    /// All matching questions. When the firmware exposes <c>iGPU Memory</c> (LGA1155 ASUS), <c>GTT Size</c> is a
    /// fallback only: it is counted in the match summary but never stepped/planned (it is a different knob).
    /// </summary>
    private static List<SetupQuestion> CollectMatches(UefiSetupModel setup) =>
        setup.AllQuestions.Where(q => Classify(q) != Role.None).ToList();

    private static bool SkipQuestion(IReadOnlyList<SetupQuestion> matches, SetupQuestion q) =>
        Classify(q) == Role.Gtt && matches.Any(m => IgpuMemoryPattern.IsMatch(m.Name.Trim()));

    private static string Where(SetupQuestion q) =>
        q.VarRef == null || string.IsNullOrEmpty(q.VarRef.VarStoreName) ? "" : $" [{q.VarRef.VarStoreName}+0x{q.VarRef.ByteOffset:X}]";

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = CollectMatches(setup);
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No Intel iGPU DVMT Pre-Allocated, Aperture Size, or GTT Size options found." };

        string dvmt = RecipeSetupHelpers.GetParam(parameters, "DvmtPreAlloc", DvmtPreAlloc);
        string aper = RecipeSetupHelpers.GetParam(parameters, "ApertureSize", ApertureSize);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool applyDefaults = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {matches.Count} iGPU DVMT/Aperture option(s) (DvmtPreAlloc={dvmt}, ApertureSize={aper}, Mode={mode}).",
        };
        foreach (var q in matches)
        {
            if (SkipQuestion(matches, q)) continue;
            if (applyDefaults)
            {
                long target = ResolveTarget(q, Classify(q), dvmt, aper);
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}'{Where(q)} -> {target} ({RecipeSetupHelpers.DescribeOption(q, target)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock visibility & Access=USER on '{q.Name}'{Where(q)}.");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = CollectMatches(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No Intel iGPU DVMT / Aperture options found." };

        string dvmt = RecipeSetupHelpers.GetParam(parameters, "DvmtPreAlloc", DvmtPreAlloc);
        string aper = RecipeSetupHelpers.GetParam(parameters, "ApertureSize", ApertureSize);
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", Mode);
        bool applyDefaults = !mode.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

        var runtimeCmds = new List<string>();
        int updated = 0;
        foreach (var q in matches)
        {
            if (SkipQuestion(matches, q)) continue;
            RecipeSetupHelpers.UnlockQuestion(setup, q);
            if (applyDefaults)
            {
                long target = ResolveTarget(q, Classify(q), dvmt, aper);
                bool o1 = setup.SetOptimalDefault(q, target, out _);
                bool o2 = setup.SetFailsafeDefault(q, target, out _);
                if (o1 || o2) updated++;
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
            }
            else
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared iGPU DVMT/Aperture boost across {matches.Count} option(s) ({updated} default(s) updated; Dvmt={dvmt}, Aperture={aper}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static long ResolveTarget(SetupQuestion q, Role role, string dvmt, string aper) => role switch
    {
        Role.DvmtPre => RecipeSetupHelpers.ResolveByPreferredLabels(q, dvmt, "64M", "128M", "32M"),
        Role.DvmtTotal => RecipeSetupHelpers.ResolveByPreferredLabels(q, "MAX", "256M"),
        Role.Aperture => RecipeSetupHelpers.ResolveByPreferredLabels(q, aper, "512M", "1024M", "256M"),
        Role.Gtt => RecipeSetupHelpers.ResolveByPreferredLabels(q, "8MB", "4MB", "2MB"),
        _ => q.OptimalDefault ?? 0L,
    };
}
