using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// SR-IOV + Above 4G + Re-Size BAR unlock/enable (research\mined-local-uefi-unlocks.md §1 #5, §3 C5;
/// research\unlock-methodologies-survey.md §5). Verified on the ASUS TUF GAMING B850M-PLUS WIFI CAP:
/// <c>SR-IOV Support</c> Q_0246 [OneOf] Setup+0x91 Suppressed, GrayedOut, Disabled=0/Enabled=1;
/// siblings <c>Above 4G Decoding</c> Setup+0x8F, <c>Resize BAR Support</c> Setup+0x90 (Disabled/Enabled),
/// and on other boards <c>Above 4GB MMIO BIOS assignment</c>. No recipe matched SR-IOV before this one.
/// Every target must be a toggle that actually offers a Disabled option; the enable value is resolved by
/// option TEXT (Enabled/Enable, then Auto, then the non-disabled choice) and never guessed.
/// </summary>
public sealed class SriovAbove4gRecipe : IParameterizedModRecipe
{
    private static readonly Regex Pattern = new(
        @"^\s*(SR-?IOV\s+Support|Above\s+4G(?:B)?\s+Decoding|Re-?[Ss]ize\s+BAR\s+Support|(?:PCIe\s+)?Resizable\s+BAR\s+Support|Above\s+4G(?:B)?\s+MMIO\s+BIOS\s+assignment)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.sriov-above4g";
    public string Name => "SR-IOV + Above 4G Decoding + Re-Size BAR Support: unhide & enable";
    public string Description =>
        "Unhides and enables SR-IOV Support (e.g. ASUS TUF B850M Q_0246, Setup+0x91, Suppressed+GrayedOut, Disabled=0/Enabled=1), Above 4G Decoding (Setup+0x8F), " +
        "Re-Size / Resize BAR Support (Setup+0x90; X299 Q 0x2779 PCI_COMMON+0x4 Disabled/Auto) and Above 4GB MMIO BIOS assignment where the Setup model exposes them. " +
        "Mode=UnlockOnly (default) only unhides and exports setup_var_cv / amisetupwriter commands; Mode=Apply also sets the Optimal & Failsafe default to the enable option (resolved by label). " +
        "BIOS-side SR-IOV/ReBAR still needs ACS + ARI on the host bridge, CSM Disabled and a GPU/UEFI that supports ReBAR; pair with uefi.rebar-enabler.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly (default) only unhides the matched options and exports runtime commands; Apply also rewrites their Optimal & Failsafe defaults to the enable option."),
    ];

    private static bool ApplyOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("Apply", StringComparison.OrdinalIgnoreCase);

    private static List<SetupQuestion> Matches(UefiSetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions.Where(q =>
            q.Kind == SetupQuestionKind.OneOf && q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName)
            && q.VarRef.VarStoreName != "-" && q.Options.Count > 0
            && !string.IsNullOrWhiteSpace(q.Name) && q.Name.Length <= 80 && Pattern.IsMatch(q.Name)));

    /// <summary>
    /// Enable value by option TEXT: Enabled/Enable, then On, then Auto (X299 "Disabled=0 / Auto=1"), then —
    /// only when the question has a Disabled option and exactly one other choice — that choice.
    /// </summary>
    private static bool TryResolveEnable(SetupQuestion q, out long value, out string how)
    {
        value = 0;
        how = "";
        foreach (string label in new[] { "Enabled", "Enable", "On", "Auto" })
        {
            var opt = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(label, StringComparison.OrdinalIgnoreCase));
            if (opt != null) { value = opt.Value; how = opt.Text.Trim(); return true; }
        }
        var disabled = q.Options.Where(o => RecipeSetupHelpers.IsDisabledLabel(o.Text)).ToList();
        if (disabled.Count > 0)
        {
            var rest = q.Options.Where(o => !RecipeSetupHelpers.IsDisabledLabel(o.Text)).ToList();
            if (rest.Count == 1 && rest[0].Value != disabled[0].Value)
            {
                value = rest[0].Value;
                how = rest[0].Text.Trim();
                return true;
            }
        }
        return false;
    }

    /// <summary>Per-question gate: the option must really be a toggle (offers a Disabled/Off choice).</summary>
    private static bool HasDisableOption(SetupQuestion q) =>
        q.Options.Any(o => RecipeSetupHelpers.IsDisabledLabel(o.Text));

    private static string Where(SetupQuestion q) => q.VarRef != null
        ? $"{q.VarRef.VarStoreName}+0x{q.VarRef.ByteOffset:X}"
        : "no varstore";

    private static string Visibility(SetupQuestion q) =>
        q.Visibility == SetupVisibility.Normal ? "Normal" : q.Visibility.ToString();

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (image.Family != FirmwareFamily.UefiAmiAptio)
            return new ModRecipePreview { IsApplicable = false, Summary = "AMI Aptio Setup models only (SR-IOV / Above 4G / Re-Size BAR items are read from the AMI Setup IFR)." };

        var candidates = Matches(setup);
        if (candidates.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No SR-IOV Support / Above 4G Decoding / Re-Size BAR Support / Above 4G MMIO BIOS assignment option found in the Setup IFR.",
            };

        var matched = new List<(SetupQuestion Q, long Target, string Label)>();
        var skipped = new List<string>();
        foreach (var q in candidates)
        {
            if (!HasDisableOption(q) || !TryResolveEnable(q, out long tv, out string how))
            {
                skipped.Add($"{q.Name.Trim()} [{Where(q)}, options: {string.Join("/", q.Options.Select(o => o.Text.Trim()))}]");
                continue;
            }
            matched.Add((q, tv, how));
        }
        if (matched.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Found {candidates.Count} SR-IOV/Above 4G/BAR candidate(s) but none offers a Disabled option plus an enable choice: {string.Join("; ", skipped)}.",
            };

        bool apply = ApplyOf(parameters);
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matched.Count} option(s): " + string.Join(", ", matched.Select(m => $"{m.Q.Name.Trim()} [QID 0x{m.Q.QuestionId:X4}, {Where(m.Q)}, {Visibility(m.Q)}]"))
                    + $" (Mode={(apply ? "Apply" : "UnlockOnly")}).",
        };
        foreach (var (q, target, label) in matched)
        {
            if (apply)
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (QID 0x{q.QuestionId:X4}, {Where(q)}) and set Optimal & Failsafe default -> {target} ({label}).");
            else
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (QID 0x{q.QuestionId:X4}, {Where(q)}) (default unchanged; runtime command exported for {target}/{label}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
        }
        if (skipped.Count > 0)
            preview.Warnings.Add($"Skipped {skipped.Count} candidate(s) without a Disabled option: {string.Join("; ", skipped.Take(4))}.");
        preview.Warnings.Add("SR-IOV needs ACS (Access Control Services) + ARI forward on the host bridge and a hypervisor that supports it; boards with no ACS/ARI question in the parsed Setup (e.g. ASUS AM5 hides them in AMD CBS/NBIO) may still block it — verify in the OS (lspci -vvv, dmesg).");
        preview.Warnings.Add("Re-Size BAR / Above 4G need CSM (Compatibility Support Module) Disabled and a GPU whose UEFI driver supports Resizable BAR; pair with uefi.rebar-enabler.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv command at runtime instead of reflashing SPI!");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (image.Family != FirmwareFamily.UefiAmiAptio)
            return new ModRecipeResult { Success = false, Error = "AMI Aptio Setup models only." };

        var candidates = Matches(setup);
        if (candidates.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No SR-IOV / Above 4G / Re-Size BAR option found in the Setup IFR." };

        bool apply = ApplyOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, modified = 0, skipped = 0;
        foreach (var q in candidates)
        {
            if (!HasDisableOption(q) || !TryResolveEnable(q, out long target, out _))
            {
                skipped++;
                continue;
            }
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
            if (apply)
            {
                bool o1 = setup.SetOptimalDefault(q, target, out _);
                bool o2 = setup.SetFailsafeDefault(q, target, out _);
                if (o1 || o2) modified++;
            }
        }
        if (unlocked == 0 && modified == 0 && apply)
            return new ModRecipeResult
            {
                Success = false,
                Error = "SR-IOV / Above 4G / Re-Size BAR options were already visible and at the enable value — nothing to change in Mode=Apply.",
            };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No editable Setup target changed and no runtime command was produced." : null,
            Summary = $"{(apply ? "Unlocked and enabled" : "Unlocked")} {candidates.Count - skipped} SR-IOV / Above 4G / Re-Size BAR option(s) ({unlocked} visibility change(s), {modified} default change(s); Mode={(apply ? "Apply" : "UnlockOnly")}"
                    + (skipped > 0 ? $"; {skipped} skipped" : "") + ").",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        res.Warnings.Add("BIOS-side SR-IOV/ReBAR needs ACS+ARI, CSM Disabled and GPU support; this recipe does not prove the OS will enable it.");
        return res;
    }
}
