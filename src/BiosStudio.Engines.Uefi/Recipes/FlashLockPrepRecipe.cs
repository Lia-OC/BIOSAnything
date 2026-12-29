using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Reuses <see cref="UefiSetupModel.FindFlashLockQuestions"/> (<c>BIOS Lock</c>, <c>FPRR</c>,
/// <c>Flash Protection Range</c>, <c>SMI Lock</c>, <c>SMM Lock</c>, <c>HMRFPO</c>, <c>Me FW Image Re-Flash</c>)
/// to unlock &amp; disable SPI flash write-protection locks (FPT Error 280/368) and emit ready-to-run
/// <c>setup_var_cv</c> + <c>amisetupwriter</c> commands.
/// </summary>
public sealed class FlashLockPrepRecipe : IModRecipe
{
    public string Id => "uefi.flash-lock-prep";
    public string Name => "BIOS Flash-Lock Unlock Prep (FPT Error 280/368)";
    public string Description =>
        "Locates BIOS Lock, FPRR, Flash Protection Range, SMI/SMM Lock, HMRFPO, and ME FW Image Re-Flash in UEFI Setup, unlocks & configures ROM defaults (Dual-Sync), and exports setup_var_cv + AMISetupWriter commands.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var locks = setup.FindFlashLockQuestions();
        if (locks.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No BIOS Lock / FPRR / SMI Lock / HMRFPO / ME Re-Flash options found." };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {locks.Count} flash-protection option(s): {string.Join(", ", locks.Select(l => l.Question.Name).Distinct())}.",
        };
        foreach (var l in locks)
        {
            preview.PlannedSteps.Add($"Unlock & set '{l.Question.Name}' -> {l.RecommendedValue} ({l.RecommendedLabel}).");
            string cmd = string.Join("  |  ", new[] { l.SetupVarCommand, l.AmiSetupWriterCommand, l.RuEfiHint }.Where(x => !string.IsNullOrEmpty(x)));
            if (!string.IsNullOrEmpty(cmd))
                preview.RuntimeCommands.Add($"{l.Question.Name}: {cmd}");
        }
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };

        var locks = setup.FindFlashLockQuestions();
        if (locks.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No BIOS Lock / FPRR / SMI Lock / HMRFPO / ME Re-Flash options found." };

        var runtimeCmds = new List<string>();
        int updated = 0;
        foreach (var l in locks)
        {
            RecipeSetupHelpers.UnlockQuestion(setup, l.Question);
            bool o1 = setup.SetOptimalDefault(l.Question, l.RecommendedValue, out _);
            bool o2 = setup.SetFailsafeDefault(l.Question, l.RecommendedValue, out _);
            if (o1 || o2) updated++;

            string cmd = string.Join("  |  ", new[] { l.SetupVarCommand, l.AmiSetupWriterCommand, l.RuEfiHint }.Where(x => !string.IsNullOrEmpty(x)));
            if (!string.IsNullOrEmpty(cmd))
                runtimeCmds.Add($"{l.Question.Name}: {cmd}");
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared Flash-Lock Unlock Prep for {locks.Count} option(s) ({updated} ROM default(s) updated; {runtimeCmds.Count} runtime command(s) exported).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }
}
