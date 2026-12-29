using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Detects CFG Lock (MSR 0xE2), Overclocking Lock (MSR 0x194), UnderVolt Protection, and BIOS Lock
/// questions across AMI/Insyde/Phoenix IFR, unlocks &amp; sets their defaults to Disabled (0), AND
/// exports ready-to-run `setup_var_cv` + `RU.efi` commands for zero-flash runtime unlocking.
/// </summary>
public sealed class CfgLockUnlockRecipe : IModRecipe
{
    private static readonly Regex IntelTargetPattern = new(
        @"(CFG\s*Lock|MSR\s*0xE2|Overclocking\s*Lock|OC\s*Lock|MSR\s*0x194|UnderVolt\s*Protection|BIOS\s*Lock)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AmdTargetPattern = new(
        @"\bBIOS\s*Lock\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.cfg-oc-lock-unlock";
    public string Name => "CFG Lock (MSR 0xE2) & Overclocking Lock Unlock";
    public string Description =>
        "Locates CFG Lock, Overclocking Lock, UnderVolt Protection, and BIOS Lock in UEFI Setup IFR, disables them in ROM defaults (with NVRAM Dual-Sync), and generates zero-flash setup_var_cv / RU.efi commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public static List<SetupQuestion> FindMatchingQuestions(ISetupModel setup, bool isAmdPlatform = false)
    {
        var pat = isAmdPlatform ? AmdTargetPattern : IntelTargetPattern;
        return setup.AllQuestions
            .Where(q => q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
                     && (pat.IsMatch(q.Name) || pat.IsMatch(q.Help)))
            .ToList();
    }

    private static bool IsAmdRom(IFirmwareImage image) =>
        AmdEfsParser.TryParse(image.RawBytes, out _);

    private static long ResolveDisabledValue(SetupQuestion q)
    {
        var opt = q.Options.FirstOrDefault(o =>
            o.Text.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
            o.Text.Equals("Off", StringComparison.OrdinalIgnoreCase));
        return opt?.Value ?? 0L;
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No UEFI Setup IFR model found." };

        bool isAmd = IsAmdRom(image);
        var matches = FindMatchingQuestions(setup, isAmd);
        var preview = new ModRecipePreview
        {
            IsApplicable = matches.Count > 0,
            RiskLevel = image.Security?.HasBrickRisk == true ? SecuritySeverity.Warning : SecuritySeverity.Info,
            Summary = matches.Count > 0
                ? $"Found {matches.Count} {(isAmd ? "BIOS Lock" : "CFG/OC/BIOS Lock")} question(s): {string.Join(", ", matches.Select(m => m.Name).Distinct())}."
                : (isAmd
                    ? "AMD platform detected (Intel MSR 0xE2 CFG Lock does not apply; no BIOS Lock question found)."
                    : "No CFG Lock / Overclocking Lock / BIOS Lock questions found in Setup IFR."),
        };

        foreach (var q in matches)
        {
            long targetVal = ResolveDisabledValue(q);
            preview.PlannedSteps.Add($"Set '{q.Name}' Optimal & Failsafe default -> {targetVal} (Disabled) and unlock visibility.");
            string? cmd = setup.ExportRuntimeCommand(q, targetVal);
            if (!string.IsNullOrEmpty(cmd))
                preview.RuntimeCommands.Add($"{q.Name}: {cmd}");
        }

        if (image.Security?.HasBrickRisk == true && preview.RuntimeCommands.Count > 0)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv / RU.efi commands at runtime instead of reflashing SPI!");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No UEFI Setup IFR model found." };

        bool isAmd = IsAmdRom(image);
        var matches = FindMatchingQuestions(setup, isAmd);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = isAmd ? "AMD platform: no BIOS Lock question found." : "No CFG Lock / Overclocking Lock questions found." };

        var runtimeCmds = new List<string>();
        int modified = 0;
        foreach (var q in matches)
        {
            long targetVal = ResolveDisabledValue(q);
            string? cmd = setup.ExportRuntimeCommand(q, targetVal);
            if (!string.IsNullOrEmpty(cmd)) runtimeCmds.Add($"{q.Name}: {cmd}");

            foreach (var s in q.Suppressions)
                if (s.Active && s.CanToggle) setup.SetSuppressionActive(s, false, out _);
            setup.SetAccessLevel(q, SetupAccessLevel.User, out _);

            bool o1 = setup.SetOptimalDefault(q, targetVal, out _);
            bool o2 = setup.SetFailsafeDefault(q, targetVal, out _);
            if (o1 || o2) modified++;
        }

        var plan = setup.BuildPatchPlan();
        var result = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared CFG/OC Lock unlock for {matches.Count} question(s) ({modified} ROM default(s) updated; {runtimeCmds.Count} runtime command(s) exported).",
            Plan = plan,
        };
        result.RuntimeCommands.AddRange(runtimeCmds);
        return result;
    }
}
