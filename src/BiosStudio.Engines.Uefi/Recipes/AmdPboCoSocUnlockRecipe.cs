using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Unhides AMD Precision Boost Overdrive (PBO Advanced), Curve Optimizer, LN2 Mode, Fixed Voltage,
/// SoC Voltage, and AMD CBS / PBS Setup options and emits <c>setup_var_cv</c> + zero-flash form-browser guidance.
/// Strictly gated on AMD platforms — never appears on Intel boards!
/// </summary>
public sealed class AmdPboCoSocUnlockRecipe : IModRecipe
{
    public static readonly Guid AodDxeGuid = new("442BA91E-B0A8-499F-94F7-2E922C9AAE0D");

    private static readonly Regex AmdOcPattern = new(
        @"(Precision\s*Boost\s*Overdrive|\bPBO\b|Curve\s*Optimizer|LN2\s*Mode|Fixed\s*Voltage|SoC\s*Voltage|VSOC|VDDCR_SOC|AMD\s*CBS|AMD\s*PBS|AmdCbs|AmdPbs)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.amd-pbo-co-soc-unlock";
    public string Name => "AMD PBO Advanced, Curve Optimizer & CBS/PBS Unlock";
    public string Description =>
        "Unhides hidden AMD PBO Advanced, Curve Optimizer, LN2 Mode, Fixed/SoC Voltage, and AMD CBS/PBS menus & options, and emits setup_var_cv + zero-flash form-browser hints.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public static bool IsAmdPlatform(IFirmwareImage image, UefiSetupModel? setup)
    {
        if (AmdEfsParser.TryParse(image.RawBytes, out _)) return true;
        if (image is UefiFirmwareImage uefi)
        {
            foreach (var v in uefi.Walker.Vols)
            {
                if (v.Files.Any(f => f.ParsedGuid == AodDxeGuid)) return true;
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                        var (ivol, _) = uefi.Walker.GetOrWalkInnerFv(s);
                        if (ivol != null && ivol.Files.Any(x => x.ParsedGuid == AodDxeGuid)) return true;
                    }
            }
        }
        if (setup != null && setup.Browser.VarStores.Any(v =>
            v.Name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase) ||
            v.Name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase) ||
            v.Name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static List<SetupQuestion> FindAmdOcQuestions(ISetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions.Where(q =>
            // SoC current-limit selectors (TDC_VDDCR_SOC / EDC_VDDCR_SOC) are not PBO/CO/voltage controls.
            !q.Name.Contains("TDC", StringComparison.OrdinalIgnoreCase)
            && !q.Name.Contains("EDC", StringComparison.OrdinalIgnoreCase)
            && (AmdOcPattern.IsMatch(q.Name) || AmdOcPattern.IsMatch(q.Help)
                || (q.VarRef != null && (q.VarRef.VarStoreName.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)
                                      || q.VarRef.VarStoreName.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase))))));

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!IsAmdPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "AMD-only recipe (loaded firmware is not an AMD platform)." };

        var matches = FindAmdOcQuestions(setup);
        var hidden = matches.Where(RecipeSetupHelpers.IsHiddenOrLocked).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No AMD PBO / Curve Optimizer / SoC / CBS / PBS options found in Setup IFR." };

        var preview = new ModRecipePreview
        {
            IsApplicable = hidden.Count > 0 || matches.Count > 0,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} AMD PBO/CO/SoC/CBS/PBS option(s) ({hidden.Count} hidden/locked).",
        };
        foreach (var q in (hidden.Count > 0 ? hidden : matches).Take(25))
        {
            preview.PlannedSteps.Add($"Unlock '{q.Name}' (VarStore={q.VarRef?.VarStoreName ?? "-"}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
        }
        preview.RuntimeCommands.Add("Zero-Flash AMD CBS/PBS Alternative: boot a universal UEFI form-browser tool from FAT32 USB (Secure Boot disabled) to edit AMD CBS/PBS without SPI flashing.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsAmdPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "AMD-only recipe (not an AMD platform)." };

        var matches = FindAmdOcQuestions(setup);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No AMD PBO / Curve Optimizer / CBS / PBS options found." };

        var runtimeCmds = new List<string>();
        int unlocked = 0;
        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
        }
        runtimeCmds.Add("Zero-Flash AMD CBS/PBS Alternative: boot a universal UEFI form-browser tool from FAT32 USB (Secure Boot disabled).");

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared AMD PBO/CO/SoC/CBS/PBS unlock ({unlocked} hidden option(s) unlocked; {matches.Count} total matched).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
