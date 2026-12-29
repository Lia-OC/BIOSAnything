using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared base for AM4 "vendor SoC-voltage route" recipes. On AM4 the AMD Overclocking (AodSetupDxe)
/// <c>SoC Voltage</c> numeric stops at 1550 mV (top of AMD's VID encoding: 1.55 V − VID × 6.25 mV), so
/// the only real &gt;1.55 V routes are the vendor-overclocking-menu controls: ASUS VDDSOC Voltage Override
/// string (0.750–1.800 V), MSI Override Mode numeric, Gigabyte VCORE SOC numeric, ASRock Fixed Mode
/// numeric. These recipes unhide those controls (IFR un-suppress + access) and optionally flip the
/// vendor mode selector to the override option. Values are never changed: the user sets them in BIOS.
/// </summary>
public abstract class Am4SocVendorRecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ModeChoices = ["UnlockOnly", "Apply"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public virtual IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ModeChoices,
            "UnlockOnly (default) only unhides the vendor SoC-voltage control(s) and exports runtime commands; Apply also flips the mode selector default to the vendor override mode (voltage value itself is left at its current default — set it in BIOS)."),
    ];

    /// <summary>Regex for the vendor mode selector / voltage control question (e.g. CPU SOC Voltage).</summary>
    protected abstract Regex SelectorPattern { get; }

    /// <summary>Regex for companion questions to unhide (override value string, offset fields, sibling numerics).</summary>
    protected abstract Regex CompanionPattern { get; }

    /// <summary>Option text fragment of the vendor override mode ("Manual", "Override", "Fixed Mode"); empty if the selector is a bare numeric.</summary>
    protected abstract string OverrideOptionText { get; }

    /// <summary>Short description of the vendor route, used in summaries.</summary>
    protected abstract string VendorRoute { get; }

    protected static string Clean(string s)
    {
        s = s.Trim();
        while (s.StartsWith("-", StringComparison.Ordinal)) s = s[1..].Trim();
        return s;
    }

    protected virtual IEnumerable<SetupQuestion> FindCompanions(UefiSetupModel setup, SetupQuestion selector)
    {
        if (string.IsNullOrEmpty(OverrideOptionText) && CompanionPattern.ToString().Length == 0) yield break;
        foreach (var q in setup.AllQuestions)
            if (!ReferenceEquals(q, selector) && CompanionPattern.IsMatch(Clean(q.Name)))
                yield return q;
    }

    internal static bool IsSelectorQuestion(SetupQuestion q, Regex pattern) => pattern.IsMatch(Clean(q.Name));

    private static bool IsApply(IReadOnlyDictionary<string, string>? p) =>
        !RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    private static string ModeOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly");

    private static SetupOption? ResolveOverrideOption(SetupQuestion q, string fragment) =>
        string.IsNullOrEmpty(fragment)
            ? null
            : q.Options.FirstOrDefault(o => o.Text.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static long TargetValue(SetupQuestion q, bool apply, string fragment)
    {
        if (apply)
        {
            var ov = ResolveOverrideOption(q, fragment);
            if (ov != null) return ov.Value;
        }
        return q.OptimalDefault ?? 0L;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (RecipeSetupHelpers.IsAm5Platform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "AM5 (DDR5 / Zen 4-5) platform detected — AM4 0.750–1.800 V SoC override routes do not apply (SoC > 1.30 V risks AM5 CPU degradation)." };
        if (!Am4Gates.IsAm4Platform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires an AMD AM4 UEFI firmware image (AM4 marker, no Intel / AM5 / AMD HEDT / EPYC identity detected) — HEDT/workstation and EPYC images are not targeted." };

        var selectors = setup.AllQuestions.Where(q => IsSelectorQuestion(q, SelectorPattern)).ToList();
        if (selectors.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {VendorRoute} control found in Setup IFR." };

        var companions = new List<SetupQuestion>();
        foreach (var s in selectors)
            companions.AddRange(FindCompanions(setup, s));
        companions = companions.Distinct().ToList();

        bool apply = IsApply(parameters);
        int hidden = selectors.Count(RecipeSetupHelpers.IsHiddenOrLocked) + companions.Count(RecipeSetupHelpers.IsHiddenOrLocked);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {selectors.Count} {VendorRoute} selector(s) + {companions.Count} companion field(s), {hidden} hidden/locked (Mode={ModeOf(parameters)}).",
        };

        foreach (var s in selectors)
        {
            string opts = s.Options.Count > 0 ? string.Join("/", s.Options.Select(o => o.Text)) : "(numeric)";
            if (apply)
            {
                var ov = ResolveOverrideOption(s, OverrideOptionText);
                if (ov != null)
                    preview.PlannedSteps.Add($"Unhide '{Clean(s.Name)}' [{opts}] and set default -> {ov.Text} ({ov.Value}).");
                else
                    preview.PlannedSteps.Add($"Unhide '{Clean(s.Name)}' [{opts}] (no '{OverrideOptionText}' option on this board — default left unchanged).");
            }
            else
            {
                preview.PlannedSteps.Add($"Unhide '{Clean(s.Name)}' [{opts}] (default left unchanged; runtime command exported).");
            }
            if (s.Kind != SetupQuestionKind.String)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, s, TargetValue(s, apply, OverrideOptionText), preview.RuntimeCommands);
        }

        foreach (var c in companions)
        {
            string extra = c.VarRef != null ? $"{c.VarRef.VarStoreName}+0x{c.VarRef.ByteOffset:X}" : "-";
            preview.PlannedSteps.Add($"Unhide companion '{Clean(c.Name)}' ({c.Kind}, {extra}).");
            if (c.Kind != SetupQuestionKind.String)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, c, (long?)c.OptimalDefault, preview.RuntimeCommands);
        }

        preview.Warnings.Add("SoC voltage on AM4: ~1.10–1.15 V covers DDR4-3600–3800 1:1; above ~1.35 V is bench-only and sustained 1.5 V+ can degrade the IOD/memory controller. APUs couple VDD_SOC to the iGPU; X3D parts pin SoC (~1.1 V) — never raise on X3D.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("PSB / Boot Guard style protection detected — prefer the exported setup_var_cv / amisetupwriter commands at runtime over reflashing SPI.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (RecipeSetupHelpers.IsAm5Platform(image, setup))
            return new ModRecipeResult { Success = false, Error = "AM5 (DDR5 / Zen 4-5) platform detected — AM4 SoC override routes are blocked on AM5." };
        if (!Am4Gates.IsAm4Platform(image, setup))
            return new ModRecipeResult { Success = false, Error = "Requires an AMD AM4 UEFI firmware image (AM4 marker, no Intel / AM5 / AMD HEDT / EPYC identity detected) — HEDT/workstation and EPYC images are not targeted." };

        var selectors = setup.AllQuestions.Where(q => IsSelectorQuestion(q, SelectorPattern)).ToList();
        if (selectors.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {VendorRoute} control found in Setup IFR." };

        bool apply = IsApply(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0;

        foreach (var s in selectors)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, s)) unlocked++;
            long tv = TargetValue(s, apply, OverrideOptionText);
            if (s.Kind != SetupQuestionKind.String)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, s, tv, runtimeCmds);

            if (apply)
            {
                var ov = ResolveOverrideOption(s, OverrideOptionText);
                if (ov != null)
                {
                    if (setup.SetOptimalDefault(s, ov.Value, out _)) defaults++;
                    if (setup.SetFailsafeDefault(s, ov.Value, out _)) defaults++;
                }
            }

            foreach (var c in FindCompanions(setup, s).Distinct())
            {
                if (RecipeSetupHelpers.UnlockQuestion(setup, c)) unlocked++;
                if (c.Kind != SetupQuestionKind.String)
                    RecipeSetupHelpers.AppendRuntimeCommand(setup, c, (long?)c.OptimalDefault, runtimeCmds);
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced."
                : null,
            Summary = $"Prepared {Name} ({unlocked} unlock change(s), {defaults} default change(s); Mode={ModeOf(parameters)}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}

/// <summary>ASUS AM4: Ai Tweaker 'CPU SOC Voltage' (Auto / Manual mode / Offset mode) + hidden VDDSOC Voltage Override / Offset strings (0.750–1.800 V override per manual).</summary>
public sealed class AsusAm4SocOverrideRecipe : Am4SocVendorRecipeBase
{
    public override string Id => "uefi.asus-am4-soc-override";
    public override string Name => "ASUS AM4 SoC voltage override unlock (VDDSOC 0.750–1.800 V route)";
    public override string Description =>
        "Unhides the ASUS Ai Tweaker SoC voltage controls (CPU SOC Voltage / VDDCR SOC Voltage selector and the VDDSOC Voltage Override / Offset strings) that bypass the 1550 mV AMD Overclocking ceiling. Apply also flips the selector default to Manual mode.";
    protected override Regex SelectorPattern { get; } = new(@"^(CPU\s*SOC\s*Voltage|VDDCR\s*SOC\s*Voltage)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override Regex CompanionPattern { get; } = new(@"^(VDDSOC|VDDCR\s*SOC)\s*(Voltage\s*(Override|Offset)|Offset\s*(Voltage|Mode\s*Sign))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override string OverrideOptionText => "Manual";
    protected override string VendorRoute => "ASUS VDDSOC override route (0.750–1.800 V)";
}

/// <summary>MSI AM4: 'CPU NB/SoC Voltage' (Auto / Override Mode / Offset Mode / AMD Overclocking) + 'Override CPU NB/SoC Voltage' and 'CPU NB/SoC Offset Voltage' numerics.</summary>
public sealed class MsiAm4SocOverrideRecipe : Am4SocVendorRecipeBase
{
    public override string Id => "uefi.msi-am4-soc-override";
    public override string Name => "MSI AM4 SoC voltage override unlock (Override Mode route)";
    public override string Description =>
        "Unhides MSI's Overclocking menu CPU NB/SoC Voltage selector variants and their Override/Offset value fields, which sit above the 1550 mV AMD Overclocking ceiling. Apply also flips the selector default to Override Mode.";
    protected override Regex SelectorPattern { get; } = new(@"^CPU\s*NB/SoC\s*Voltage$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override Regex CompanionPattern { get; } = new(@"^(Override\s+CPU\s*NB/SoC\s*Voltage|CPU\s*NB/SoC\s*Offset\s*(Voltage|Mode\s*Mark))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override string OverrideOptionText => "Override";
    protected override string VendorRoute => "MSI Override Mode route";
}

/// <summary>Gigabyte AM4: 'VCORE SOC' numeric (IFR 0–65535, range code-validated, ~1.81 V reported) + Dynamic VCORE SOC(DVID) + loadline.</summary>
public sealed class GbAm4SocVoltageRecipe : Am4SocVendorRecipeBase
{
    public override string Id => "uefi.gb-am4-soc-voltage";
    public override string Name => "Gigabyte AM4 VCORE SOC unlock (Advanced Voltage Settings numeric)";
    public override string Description =>
        "Unhides Gigabyte's Advanced Voltage Settings VCORE SOC numeric (plus Dynamic VCORE SOC(DVID) and Vcore SOC Loadline Calibration). The numeric's IFR range is 0–65535 and its real ceiling is validated in code (~1.81 V reported by users) — above the 1550 mV AMD Overclocking limit. Unlock-only: set the value in BIOS.";
    protected override Regex SelectorPattern { get; } = new(@"^VCORE\s+SOC$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override Regex CompanionPattern { get; } = new(@"^(Dynamic\s+VCORE\s+SOC\(DVID\)|Vcore\s+SOC\s+Loadline\s+Calibration)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override string OverrideOptionText => "";
    protected override string VendorRoute => "Gigabyte VCORE SOC numeric route";
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly"],
            "Unlock-only recipe: the VCORE SOC numeric has no mode selector; set the voltage in BIOS after flashing (or use the exported runtime command)."),
    ];
}

/// <summary>ASRock AM4: X570-class 'CPU VDDCR_SOC Voltage' (Auto / Offset Mode / Fixed Mode) + its paired 'Fixed Voltage(V)' numeric (0–1.70 V, 6.25 mV step), and B450M-class 'SOC Voltage(VID)' / 'SoC/Uncore OC Voltage(VID)' numerics.</summary>
public sealed class AsrockAm4SocFixedRecipe : Am4SocVendorRecipeBase
{
    public override string Id => "uefi.asrock-am4-soc-fixed";
    public override string Name => "ASRock AM4 SoC Fixed Mode unlock (VDDCR_SOC 0–1.70 V route)";
    public override string Description =>
        "Unhides ASRock's CPU VDDCR_SOC Voltage selector (Auto / Offset Mode / Fixed Mode) and pairs it with its own Fixed Voltage(V) numeric (0–1.70 V, 6.25 mV steps — matched by varstore offset so the CPU Vcore Fixed Voltage is not touched); on B450M-class boards it unhides SOC Voltage(VID) / SoC/Uncore OC Voltage(VID). Apply also flips the selector default to Fixed Mode.";
    protected override Regex SelectorPattern { get; } = new(@"^(CPU\s*VDDCR_SOC\s*Voltage|SOC\s*Voltage\(VID\)|SoC/Uncore\s*OC\s*Voltage\(VID\))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override Regex CompanionPattern { get; } = new(@"Fixed\s+Voltage\s*\(V\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    protected override string OverrideOptionText => "Fixed Mode";
    protected override string VendorRoute => "ASRock VDDCR_SOC Fixed Mode route";

    protected override IEnumerable<SetupQuestion> FindCompanions(UefiSetupModel setup, SetupQuestion selector)
    {
        // Pair only the Fixed Voltage(V) numeric that belongs to the SoC selector: same varstore, offset +1.
        if (selector.VarRef == null || selector.Options.All(o => !o.Text.Contains("Fixed", StringComparison.OrdinalIgnoreCase)))
            yield break;
        foreach (var q in setup.AllQuestions)
        {
            if (ReferenceEquals(q, selector) || !CompanionPattern.IsMatch(Clean(q.Name))) continue;
            if (q.VarRef == null || selector.VarRef == null) continue;
            if (q.VarRef.VarStoreId == selector.VarRef.VarStoreId && q.VarRef.ByteOffset == selector.VarRef.ByteOffset + 1)
                yield return q;
        }
    }
}
