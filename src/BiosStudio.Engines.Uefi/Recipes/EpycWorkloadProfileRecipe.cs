using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD EPYC SP5 Workload Profile — unlock the CBS tuning block (NPS / SRAT / SMT / Determinism / APBDIS / IOMMU)
/// by selecting one visible OneOf in the AMI Setup VarStore (research/recipe-specs-epyc-server.md §A1).
/// One byte with the largest blast radius in the EPYC survey: Supermicro hides the whole CBS tuning block behind
/// "Workload Profile" (FAQ 41964) — selecting HPC / Virtualization / Low Latency un-hides it without an IFR splice.
/// Verified on H13SSL 4.0 (Setup+0x6E, qid 0x2733) and H13DSH 3.6 (Setup+0x7F, qid 0x00CB); N/A on H12SSL / ASRock
/// EPYC (their "Workload Profile" copy lives in AmdSetup with a different option set and is not the SP5 gate).
/// </summary>
public sealed class EpycWorkloadProfileRecipe : IParameterizedModRecipe
{
    private static readonly Regex TargetPattern = new(@"^Workload Profile$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> ProfileLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hpc"] = "HPC",
        ["virtualization"] = "Virtualization",
        ["io"] = "I/O",
        ["i/o"] = "I/O",
        ["lowlatency"] = "Low Latency",
        ["low latency"] = "Low Latency",
        ["telconfvi"] = "Telco NFVI",
        ["telco nfvi"] = "Telco NFVI",
        ["telconfvi-fp"] = "Telco NFVI-FP",
        ["telco nfvi-fp"] = "Telco NFVI-FP",
        ["telcoflexran"] = "Telco FlexRAN",
        ["telco flexran"] = "Telco FlexRAN",
        ["disabled"] = "Disabled",
    };

    // The verified subset of CBS items gated on Workload Profile on Supermicro SP5 (H13SSL `setup why`).
    private static readonly string[] GatedItemNames =
    [
        "NUMA Nodes Per Socket",
        "ACPI SRAT L3 Cache As NUMA Domain",
        "SMT Control",
        "Determinism Control",
        "Determinism Enable",
        "Determinism Slider",
        "APBDIS",
        "IOMMU",
    ];

    public string Id => "uefi.epyc-workload-profile";
    public string Name => "AMD EPYC SP5 Workload Profile unlock (CBS block)";
    public string Description =>
        "Sets the Supermicro SP5 'Workload Profile' byte in the AMI Setup VarStore (H13SSL Setup+0x6E, H13DSH Setup+0x7F) to HPC / Virtualization / I/O / Low Latency / Telco profiles (or Disabled) and exports the zero-flash setup_var_cv command. Selecting a profile un-hides the gated CBS tuning block on the next POST (Supermicro FAQ 41964); Unlock=true also splices the SuppressIf gates of the 8 known gated CBS items (NUMA Nodes Per Socket, ACPI SRAT L3 Cache As NUMA Domain, SMT Control, Determinism Control/Enable, APBDIS, IOMMU).";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Profile", "Workload Profile", "HPC",
            ["HPC", "Virtualization", "IO", "LowLatency", "TelcoNFVI", "TelcoNFVI-FP", "TelcoFlexRAN", "Disabled"],
            "Profile to select. 'Disabled' restores the full menu; LowLatency exists on H13SSL only (H13DSH lacks 'Low Latency')."),
        new("Unlock", "Also splice the gated items", "false", ["true", "false"],
            "Also unhide (IFR SuppressIf splice) the 8 known gated items: NUMA Nodes Per Socket, ACPI SRAT L3 Cache As NUMA Domain, SMT Control, Determinism Control/Enable, APBDIS, IOMMU."),
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly leaves the ROM default untouched and exports the runtime setup_var_cv command; Apply also writes the Optimal/Failsafe default (set-default build verified PASS on H13SSL 4.0)."),
    ];

    private static bool IsApplicablePlatform(IFirmwareImage image, UefiSetupModel setup, out SetupQuestion? wp)
    {
        wp = null;
        if (!ServerGates.IsAmdServerPlatform(image, setup)) return false;

        wp = setup.AllQuestions.FirstOrDefault(q =>
            ServerGates.IsEditable(q)
            && TargetPattern.IsMatch(q.Name.Trim())
            && ServerGates.IsSetupVarStore(q)
            && q.Kind == SetupQuestionKind.OneOf
            && ServerGates.TryResolveByExactLabels(q, out _, "HPC"));
        return wp != null;
    }

    private static bool TryResolveProfile(SetupQuestion wp, string profileParam, out long value, out string label)
    {
        value = 0;
        if (!ProfileLabels.TryGetValue(profileParam.Trim(), out label!))
        {
            label = profileParam.Trim();
            return false;
        }
        return ServerGates.TryResolveByExactLabels(wp, out value, label);
    }

    private static List<SetupQuestion> FindGatedItems(UefiSetupModel setup) =>
        setup.AllQuestions.Where(q => ServerGates.IsEditable(q)
                && GatedItemNames.Any(n => q.Name.Trim().Equals(n, StringComparison.Ordinal)))
            .ToList();

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup, out var wp))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No SP5 'Workload Profile' gate found in the AMI Setup VarStore (EPYC SP5 Supermicro H13SSL/H13DSH only; H12SSL/ASRock EPYC and consumer AM5/Intel are not targeted).",
            };

        string profile = RecipeSetupHelpers.GetParam(parameters, "Profile", "HPC");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        bool unlock = RecipeSetupHelpers.GetBoolParam(parameters, "Unlock", false);

        if (!TryResolveProfile(wp!, profile, out long target, out string label))
        {
            string offered = string.Join(", ", wp!.Options.Where(o => !ServerGates.IsJunkLabel(o.Text)).Select(o => o.Text));
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Workload Profile exists at {wp.VarRef?.VarStoreName}+0x{wp.VarRef?.ByteOffset:X} but profile '{profile}' is not offered on this ROM (options: {offered}).",
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found Workload Profile ({wp!.VarRef?.VarStoreName}+0x{wp.VarRef?.ByteOffset:X}, {wp.Options.Count} options) -> {label} ({target}) (Mode={mode}" +
                      (unlock ? ", Unlock=true" : "") + ").",
        };

        if (apply)
            preview.PlannedSteps.Add($"Set 'Workload Profile' Optimal & Failsafe default -> {target} ({label}) so a defaults load lands on {label}.");
        else
            preview.PlannedSteps.Add($"Set 'Workload Profile' -> {target} ({label}) at runtime (ROM default left unchanged; Mode=UnlockOnly).");
        preview.PlannedSteps.Add($"Workload Profile → {label} ({target}); this un-hides NUMA Nodes Per Socket, ACPI SRAT L3 Cache As NUMA Domain, SMT Control, Determinism Control/Enable, APBDIS and IOMMU on the next POST (Supermicro FAQ 41964).");
        ServerGates.AppendRuntimeCommand(setup, wp!, target, preview.RuntimeCommands);

        if (unlock)
        {
            var gated = FindGatedItems(setup);
            var names = gated.Select(q => q.Name.Trim()).Distinct().ToList();
            if (names.Count > 0)
                preview.PlannedSteps.Add($"Unlock=gated: splice the SuppressIf gates of {names.Count} known gated item(s): {string.Join(", ", names)}.");
            else
                preview.Warnings.Add("Unlock=true: none of the 8 known gated items were found in this Setup model.");
        }

        preview.Warnings.Add("Selecting a workload profile hides the options that do not belong to that profile by design (e.g. Virtualization hides SR-IOV — Supermicro FAQ 45746); re-select Disabled to restore the full menu.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer the exported setup_var_cv command at runtime instead of reflashing SPI.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsApplicablePlatform(image, setup, out var wp))
            return new ModRecipeResult { Success = false, Error = "No SP5 'Workload Profile' gate found in the AMI Setup VarStore (EPYC SP5 Supermicro only)." };

        string profile = RecipeSetupHelpers.GetParam(parameters, "Profile", "HPC");
        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");
        bool apply = mode.Equals("Apply", StringComparison.OrdinalIgnoreCase);
        bool unlock = RecipeSetupHelpers.GetBoolParam(parameters, "Unlock", false);

        if (!TryResolveProfile(wp!, profile, out long target, out string label))
            return new ModRecipeResult { Success = false, Error = $"Profile '{profile}' is not offered by Workload Profile on this ROM." };

        var runtimeCmds = new List<string>();
        int modified = 0;

        ServerGates.AppendRuntimeCommand(setup, wp!, target, runtimeCmds);
        if (apply)
        {
            if (setup.SetOptimalDefault(wp!, target, out _)) modified++;
            if (setup.SetFailsafeDefault(wp!, target, out _)) modified++;
        }

        int unlocked = 0;
        if (unlock)
        {
            foreach (var q in FindGatedItems(setup))
                if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No Workload Profile change produced." : null,
            Summary = $"Prepared Workload Profile -> {label} ({target}) for {setup.SourceDescription} ({modified} default change(s), {unlocked} gated item unlock(s); Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
