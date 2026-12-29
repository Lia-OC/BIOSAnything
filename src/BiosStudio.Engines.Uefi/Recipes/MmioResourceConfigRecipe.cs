using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Universal UEFI MMIO High Base, MMIO High Granularity Size, Above 4G Decoding, Re-Size BAR, and CSM
/// resource configuration recipe (fixes <c>PCI Out of Resources</c> on C621, X299, X99, EPYC, Threadripper, Desktop).
/// <para>
/// <c>Above 4GB MMIO Limit</c> is a bit-count selector (35bit..48bit on Clevo NH50Ax, 38bit..43bit on NH5xVR), not
/// a boolean: it is never written with the "enabled" value 1 (research/recipe-specs-laptops.md §5 F1). It is
/// unlocked and left at its current option unless <c>MmioLimitBits</c> names a bit count the ROM actually offers.
/// </para>
/// </summary>
public sealed class MmioResourceConfigRecipe : IParameterizedModRecipe
{
    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("MmioHighBase", "MMIO High Base", "56T", ["56T", "40T", "1T", "Auto"],
            "64-bit MMIOH base address (keep within CPU physical address space, e.g. 56T/40T/1T for Skylake-E 46-bit)."),
        new("MmioHighGranularity", "MMIO High Granularity", "256G", ["256G", "512G", "64G", "1024G"],
            "Per-stack MMIOH window granularity (increase from 1G/4G to fix PCI Out of Resources with multi-GPU / large BAR1)."),
        new("Above4G", "Above 4G Decoding", "Enabled", ["Enabled", "Keep"],
            "Enable 64-bit prefetchable PCIe BAR allocation above 4 GiB."),
        new("MmioLimitBits", "Above 4GB MMIO Limit (bit count)", "Keep", ["Keep", "40", "42", "43", "46", "47", "48"],
            "Bit-count selector (35bit..48bit depending on the ROM). Keep (default) only unhides it and leaves the current option; a number is written only when this ROM offers that exact '<N>bit' option, otherwise the limit stays unchanged and a warning explains which bit counts exist."),
        new("ReBar", "Re-Size BAR Support", "Keep", ["Keep", "Enabled", "Disabled"],
            "Keep current ReBAR default (unlocked), force Enabled, or force Disabled for tight MMIOH / 64 MiB BAR1 setups."),
        new("Csm", "CSM Support", "Disabled", ["Disabled", "Keep"],
            "Disable legacy CSM for pure UEFI GOP Above 4G resource allocation."),
    ];
    private static readonly Regex Above4GPattern = new(@"Above\s*4G", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MmioLimitPattern = new(@"MMIO\s*Limit", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MmioBasePattern = new(@"MMIO\s*High\s*Base|MMIOH\s*Base", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MmioGranPattern = new(@"MMIO\s*High\s*(Granularity|Size)|MMIOH\s*(Granularity|Size)|PCIe?\s*Resource", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReBarPattern = new(@"(Re-?Size\s*BAR|Resizable\s*BAR)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CsmPattern = new(@"\bCSM\s*Support\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string MmioHighBase { get; set; } = "56T";
    public string MmioHighGranularity { get; set; } = "256G";
    public string Above4G { get; set; } = "Enabled";
    public string MmioLimitBits { get; set; } = "Keep";
    public string ReBar { get; set; } = "Keep";
    public string Csm { get; set; } = "Disabled";

    public string Id => "uefi.mmio-4g-allocation";
    public string Name => "MMIO High Size, Base & Above 4G Resource Config";
    public string Description =>
        "Configures MMIO High Base, MMIO High Granularity Size, Above 4G Decoding, Re-Size BAR, and CSM Support in UEFI Setup (Dual-Sync) to resolve PCI Out of Resources errors across workstation, server, and desktop boards. 'Above 4GB MMIO Limit' is a bit-count selector (35bit..48bit) and is only written when MmioLimitBits names an option the ROM actually offers; it is never written as a boolean 1.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private enum Role { None, Above4G, MmioBase, MmioGran, MmioLimit, ReBar, Csm }

    private static Role Classify(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric))
            return Role.None;
        // "Above 4GB MMIO Limit" (bit count) must be classified before the generic "Above 4G" pattern.
        if (MmioLimitPattern.IsMatch(q.Name)
            || (q.Name.Contains("MMIO", StringComparison.OrdinalIgnoreCase) && SetupOptionGuards.IsBitCountSelector(q)))
            return Role.MmioLimit;
        if (Above4GPattern.IsMatch(q.Name)) return Role.Above4G;
        if (MmioBasePattern.IsMatch(q.Name)) return Role.MmioBase;
        if (MmioGranPattern.IsMatch(q.Name)) return Role.MmioGran;
        if (ReBarPattern.IsMatch(q.Name)) return Role.ReBar;
        if (CsmPattern.IsMatch(q.Name)) return Role.Csm;
        return Role.None;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = setup.AllQuestions.Where(q => Classify(q) != Role.None).ToList();
        bool hasMmioOr4G = matches.Any(q => Classify(q) is Role.Above4G or Role.MmioBase or Role.MmioGran or Role.MmioLimit);
        if (!hasMmioOr4G)
            return new ModRecipePreview { IsApplicable = false, Summary = "No Above 4G Decoding or MMIO High Base/Granularity questions found." };

        string pBase = RecipeSetupHelpers.GetParam(parameters, "MmioHighBase", MmioHighBase);
        string pGran = RecipeSetupHelpers.GetParam(parameters, "MmioHighGranularity", MmioHighGranularity);
        string p4g = RecipeSetupHelpers.GetParam(parameters, "Above4G", Above4G);
        string pLimit = RecipeSetupHelpers.GetParam(parameters, "MmioLimitBits", MmioLimitBits);
        string pRebar = RecipeSetupHelpers.GetParam(parameters, "ReBar", ReBar);
        string pCsm = RecipeSetupHelpers.GetParam(parameters, "Csm", Csm);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} MMIO/4G/ReBAR/CSM option(s) (Base={pBase}, Granularity={pGran}, Above4G={p4g}, MmioLimitBits={pLimit}, ReBar={pRebar}, CSM={pCsm}).",
        };

        foreach (var q in matches)
        {
            var role = Classify(q);
            if (role == Role.MmioLimit)
            {
                long? limitTarget = ResolveMmioLimit(q, pLimit);
                if (limitTarget.HasValue)
                {
                    preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {limitTarget.Value} ({RecipeSetupHelpers.DescribeOption(q, limitTarget.Value)}).");
                    RecipeSetupHelpers.AppendRuntimeCommand(setup, q, limitTarget.Value, preview.RuntimeCommands);
                }
                else
                {
                    preview.PlannedSteps.Add($"Unlock '{q.Name}' only — bit-count selector ({SetupOptionGuards.DescribeBitRange(q)}); default kept at {RecipeSetupHelpers.DescribeOption(q, q.OptimalDefault ?? 0)} (never written as a boolean 1).");
                    RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
                    if (!pLimit.Equals("Keep", StringComparison.OrdinalIgnoreCase))
                        preview.Warnings.Add($"MMIO Limit {pLimit}bit is not offered by this ROM ({SetupOptionGuards.DescribeBitRange(q)}) — left at the current option.");
                }
                continue;
            }

            long? target = ResolveTarget(q, role, pBase, pGran, p4g, pRebar, pCsm);
            if (target.HasValue)
            {
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {target.Value} ({RecipeSetupHelpers.DescribeOption(q, target.Value)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock visibility & Access=USER on '{q.Name}' (keeping current default).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var matches = setup.AllQuestions.Where(q => Classify(q) != Role.None).ToList();
        if (!matches.Any(q => Classify(q) is Role.Above4G or Role.MmioBase or Role.MmioGran or Role.MmioLimit))
            return new ModRecipeResult { Success = false, Error = "No Above 4G Decoding or MMIO High Base/Granularity questions found." };

        string pBase = RecipeSetupHelpers.GetParam(parameters, "MmioHighBase", MmioHighBase);
        string pGran = RecipeSetupHelpers.GetParam(parameters, "MmioHighGranularity", MmioHighGranularity);
        string p4g = RecipeSetupHelpers.GetParam(parameters, "Above4G", Above4G);
        string pLimit = RecipeSetupHelpers.GetParam(parameters, "MmioLimitBits", MmioLimitBits);
        string pRebar = RecipeSetupHelpers.GetParam(parameters, "ReBar", ReBar);
        string pCsm = RecipeSetupHelpers.GetParam(parameters, "Csm", Csm);

        var runtimeCmds = new List<string>();
        int updated = 0;
        int limitKept = 0;

        foreach (var q in matches)
        {
            RecipeSetupHelpers.UnlockQuestion(setup, q);
            var role = Classify(q);
            long? target = role == Role.MmioLimit
                ? ResolveMmioLimit(q, pLimit)
                : ResolveTarget(q, role, pBase, pGran, p4g, pRebar, pCsm);
            if (target.HasValue)
            {
                bool o1 = setup.SetOptimalDefault(q, target.Value, out _);
                bool o2 = setup.SetFailsafeDefault(q, target.Value, out _);
                if (o1 || o2) updated++;
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, runtimeCmds);
            }
            else
            {
                if (role == Role.MmioLimit) limitKept++;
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
            Summary = $"Prepared MMIO/Above4G config across {matches.Count} option(s) ({updated} default(s) updated; Base={pBase}, Granularity={pGran}" +
                      (limitKept > 0 ? $"; {limitKept} bit-count MMIO Limit selector(s) unlocked only" : "") + ").",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    /// <summary>
    /// "Above 4GB MMIO Limit": Keep → null (unlock only); a bit count → the ROM's own "&lt;N&gt;bit" option value,
    /// or null when this ROM does not offer it (never a boolean 1).
    /// </summary>
    private static long? ResolveMmioLimit(SetupQuestion q, string pLimit)
    {
        if (pLimit.Equals("Keep", StringComparison.OrdinalIgnoreCase)) return null;
        string digits = pLimit.Trim();
        if (digits.EndsWith("bit", StringComparison.OrdinalIgnoreCase)) digits = digits[..^3];
        if (!int.TryParse(digits, out int bits)) return null;
        return SetupOptionGuards.FindBitCountOption(q, bits);
    }

    private static long? ResolveTarget(SetupQuestion q, Role role, string pBase, string pGran, string p4g, string pRebar, string pCsm)
    {
        return role switch
        {
            Role.Above4G => p4g.Equals("Keep", StringComparison.OrdinalIgnoreCase) ? null : RecipeSetupHelpers.ResolveEnabledValue(q),
            Role.MmioBase => pBase.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                ? RecipeSetupHelpers.ResolveByPreferredLabels(q, "Auto", "56T", "40T", "1T")
                : RecipeSetupHelpers.ResolveByPreferredLabels(q, pBase, "56T", "40T", "1T"),
            Role.MmioGran => RecipeSetupHelpers.ResolveByPreferredLabels(q, pGran, "256G", "512G", "64G", "1024G"),
            Role.ReBar => pRebar.Equals("Keep", StringComparison.OrdinalIgnoreCase)
                ? null
                : (pRebar.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                    ? RecipeSetupHelpers.ResolveDisabledValue(q)
                    : RecipeSetupHelpers.ResolveEnabledValue(q)),
            Role.Csm => pCsm.Equals("Keep", StringComparison.OrdinalIgnoreCase) ? null : RecipeSetupHelpers.ResolveDisabledValue(q),
            _ => null,
        };
    }
}
