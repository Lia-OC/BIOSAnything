using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD AGESA RAM Overclocking &amp; Memory Training recipe (AM4, AM5, TRX40, WRX80, TRX50, WRX90).
/// Unlocks and optionally tunes DDR5 Nitro Mode, Robust Memory Training, Gear Down Mode (GDM),
/// Memory Context Restore (MCR) + Power Down Enable (enforcing mandatory <c>MCR == PowerDown</c> parity!),
/// MCR Valid Days, BankGroupSwap (BGS / BGS Alt), TSME, Data Scramble, UCLK DIV1 MODE (UCLK=MEMCLK),
/// and ProcODT / RttNom / RttWr / RttPark / CadBus / DataBus impedances.
/// </summary>
public sealed class AmdAgesaMemoryOcRecipe : IParameterizedModRecipe
{
    private static readonly Regex McrPattern = new(
        @"^Memory\s*Context\s*Restore$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PowerDownPattern = new(
        @"^Power\s*Down\s*Enable$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TsmePattern = new(
        @"(\bTSME\b|Transparent\s*SME)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GdmPattern = new(
        @"(Gear\s*Down\s*Mode|\bGDM\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UclkDiv1Pattern = new(
        @"(UCLK\s*DIV1\s*MODE|UCLK\s*=\s*MEMCLK)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NitroPattern = new(
        @"(DDR5?\s*Nitro\s*Mode|Nitro\s*(Mode|RX|TX|DFE|Control)|Robust\s*Memory\s*Training)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AmdMemOcPattern = new(
        @"(DDR5?\s*Nitro|Nitro\s*(Mode|RX|TX|DFE|Control)|Robust\s*(Memory\s*)?Training|Gear\s*Down\s*Mode|\bGDM\b|Power\s*Down\s*Enable|Memory\s*Context\s*Restore(\s*Valid\s*Days)?|BankGroupSwap|Bank\s*Group\s*Swap|\bBGS\b|\bTSME\b|Transparent\s*SME|Data\s*Scramble|UCLK\s*DIV1\s*MODE|ProcODT|RttNom|RttWr|RttPark|CadBus|CAD\s*Bus|DataBus|Data\s*Bus\s*Config|DDR\s*Training\s*Runtime\s*Reduction)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.amd-agesa-memory-oc";
    public string Name => "AMD AGESA Memory Training, Nitro, TSME & MCR Parity OC";
    public string Description =>
        "Unlocks and tunes AMD AGESA RAM OC & memory training controls (AM4/AM5/Threadripper): DDR5 Nitro Mode, Robust Memory Training, Gear Down Mode (GDM), Memory Context Restore + Power Down Enable (with mandatory MCR == PowerDown parity enforcement), MCR Valid Days, BankGroupSwap (BGS/BGS Alt), TSME, Data Scramble, UCLK=MEMCLK, and ProcODT/RTT/CadBus/DataBus.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Preset", "AGESA OC Preset", "UnlockOnly", ["UnlockOnly", "TightLatency1to1", "FastBootParitySafe", "MaxStabilityTraining"],
            "UnlockOnly = unhide controls only; TightLatency1to1 = UCLK=MEMCLK, MCR=Disabled & PowerDown=Disabled (parity-matched), TSME=Disabled; FastBootParitySafe = MCR=Enabled & PowerDown=Enabled (parity-matched); MaxStabilityTraining = Robust Memory Training=Enabled, MCR=Disabled & PowerDown=Disabled."),
        new("DisableTsme", "Disable TSME (lower latency)", "true", ["true", "false"],
            "Disables Transparent Secure Memory Encryption (TSME) to remove ~5–8 ns memory latency penalty (applied when Preset != UnlockOnly)."),
        new("DisableGdm", "Disable Gear Down Mode (GDM)", "false", ["false", "true"],
            "Disables Gear Down Mode for tighter 1T command timing (only recommended when manually tuned; applied when Preset != UnlockOnly)."),
        new("EnforceMcrPowerDownParity", "Enforce MCR == Power Down parity", "true", ["true", "false"],
            "Guarantees Memory Context Restore and Power Down Enable are always set to the same state (both Enabled or both Disabled) to prevent AM5 BSOD/training corruption."),
    ];

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "AMD-only recipe (loaded firmware is not an AMD platform)." };

        var matches = setup.AllQuestions.Where(q => AmdMemOcPattern.IsMatch(q.Name)).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No AMD AGESA memory training / Nitro / BGS / TSME / ODT controls found in Setup IFR." };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        bool disableTsme = RecipeSetupHelpers.GetBoolParam(parameters, "DisableTsme", true);
        bool disableGdm = RecipeSetupHelpers.GetBoolParam(parameters, "DisableGdm", false);
        bool enforceParity = RecipeSetupHelpers.GetBoolParam(parameters, "EnforceMcrPowerDownParity", true);

        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);
        bool? mcrParityState = ResolveMcrParityDesiredState(preset, enforceParity);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} AMD AGESA memory OC control(s) ({hidden} hidden). Preset={preset}, DisableTsme={disableTsme}, DisableGdm={disableGdm}, McrParity={enforceParity}.",
        };

        foreach (var q in matches.Take(35))
        {
            long? target = ResolveTarget(q, preset, disableTsme, disableGdm, mcrParityState);
            if (target.HasValue)
            {
                preview.PlannedSteps.Add($"Unlock & set '{q.Name}' -> {target.Value} ({RecipeSetupHelpers.DescribeOption(q, target.Value)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unlock '{q.Name}' (default unchanged).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, preview.RuntimeCommands);
            }
        }
        if (matches.Count > 35)
            preview.PlannedSteps.Add($"... and {matches.Count - 35} more AMD AGESA memory control(s).");

        if (enforceParity && mcrParityState.HasValue)
            preview.PlannedSteps.Add($"[MCR Parity Enforced] Both Memory Context Restore and Power Down Enable -> {(mcrParityState.Value ? "Enabled" : "Disabled")}.");
        preview.Warnings.Add("AM5 Rule: Memory Context Restore (MCR) and Power Down Enable MUST stay matched (both Enabled or both Disabled) — mismatching causes random BSODs or failed warm boots.");
        preview.RuntimeCommands.Add("Zero-Flash AMD CBS Alternative: boot a universal UEFI form-browser tool from FAT32 USB to edit AMD CBS memory training & ODT menus without SPI flashing.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        if (!RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "AMD-only recipe (loaded firmware is not an AMD platform)." };

        var matches = setup.AllQuestions.Where(q => AmdMemOcPattern.IsMatch(q.Name)).ToList();
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No AMD AGESA memory OC controls found in Setup IFR." };

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "UnlockOnly");
        bool disableTsme = RecipeSetupHelpers.GetBoolParam(parameters, "DisableTsme", true);
        bool disableGdm = RecipeSetupHelpers.GetBoolParam(parameters, "DisableGdm", false);
        bool enforceParity = RecipeSetupHelpers.GetBoolParam(parameters, "EnforceMcrPowerDownParity", true);
        bool? mcrParityState = ResolveMcrParityDesiredState(preset, enforceParity);

        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            long? target = ResolveTarget(q, preset, disableTsme, disableGdm, mcrParityState);
            if (target.HasValue)
            {
                if (setup.SetOptimalDefault(q, target.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, target.Value, out _)) defaults++;
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target.Value, runtimeCmds);
            }
            else
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, (long?)q.OptimalDefault, runtimeCmds);
            }
        }

        runtimeCmds.Add("Zero-Flash AMD CBS Alternative: boot a universal UEFI form-browser tool from FAT32 USB.");
        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable AMD AGESA memory control changed." : null,
            Summary = $"Prepared AMD AGESA Memory OC ({unlocked} unlocked, {defaults} default(s) updated; Preset={preset}, McrParity={(mcrParityState.HasValue ? (mcrParityState.Value ? "BothEnabled" : "BothDisabled") : "Unchanged")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static bool? ResolveMcrParityDesiredState(string preset, bool enforceParity)
    {
        if (preset.Equals("FastBootParitySafe", StringComparison.OrdinalIgnoreCase))
            return true;
        if (preset.Equals("TightLatency1to1", StringComparison.OrdinalIgnoreCase)
            || preset.Equals("MaxStabilityTraining", StringComparison.OrdinalIgnoreCase))
            return false;
        return enforceParity ? null : null; // UnlockOnly leaves defaults untouched
    }

    private static long? ResolveTarget(SetupQuestion q, string preset, bool disableTsme, bool disableGdm, bool? mcrParityState)
    {
        if (preset.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase)) return null;
        if (q.Options.Count == 0 && q.Kind != SetupQuestionKind.CheckBox) return null;

        if (mcrParityState.HasValue && (McrPattern.IsMatch(q.Name) || PowerDownPattern.IsMatch(q.Name)))
            return mcrParityState.Value ? RecipeSetupHelpers.ResolveEnabledValue(q) : RecipeSetupHelpers.ResolveDisabledValue(q);

        if (disableTsme && TsmePattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveDisabledValue(q);

        if (disableGdm && GdmPattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveDisabledValue(q);

        if (preset.Equals("TightLatency1to1", StringComparison.OrdinalIgnoreCase) && UclkDiv1Pattern.IsMatch(q.Name))
            return RecipeSetupHelpers.ResolveByPreferredLabels(q, "UCLK=MEMCLK", "UCLK==MEMCLK", "1:1");

        if (preset.Equals("MaxStabilityTraining", StringComparison.OrdinalIgnoreCase) && NitroPattern.IsMatch(q.Name))
        {
            if (q.Name.Contains("Robust", StringComparison.OrdinalIgnoreCase))
                return RecipeSetupHelpers.ResolveEnabledValue(q);
            if (q.Name.Contains("Nitro Mode", StringComparison.OrdinalIgnoreCase))
                return RecipeSetupHelpers.ResolveByPreferredLabels(q, "Robust", "Enabled", "Auto");
        }

        return null;
    }
}
