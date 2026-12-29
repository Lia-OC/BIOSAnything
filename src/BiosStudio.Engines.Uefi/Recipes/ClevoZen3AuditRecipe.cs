using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Report-only Clevo NH5xAx Zen 3 hybrid audit (<c>uefi.clevo-nh5xax-zen3-audit</c>). Classifies the
/// loaded AMD Clevo NH5x-class image and prints an itemised pass/miss checklist plus a verdict:
/// <list type="bullet">
///   <item><c>HYBRID / ZEN3-READY</c> — E22 (NH5xVR, B550) base + B450 FCH PEI/DXE/SMM driver pack +
///   E20 board glue (ClevoDGPU, dual DSDT, NvdPegTb SSDT, E20 DMI) with Vermeer + Cezanne microcodes.</item>
///   <item><c>BASE-ONLY (E22 stock)</c> — Vermeer/Cezanne microcodes present but the B550
///   FchPromontoryPlus drivers and E22 board glue are still in place (lists what the hybrid needs).</item>
///   <item><c>E20 STOCK / BLOCKED</c> — NH50Ax (E20) stock on AGESA Combo PI V1 with no Vermeer/Cezanne
///   microcode; a hybrid image + SPI programmer are required.</item>
///   <item><c>UNKNOWN NH5x VARIANT</c> — anything else in the NH5x family.</item>
/// </list>
/// Never writes: <see cref="BuildPlan"/> returns an empty plan and can only report the verdict.
/// Based on research/xmg-apex15-zen3-hybrid-v11.3-teardown.md §4 and §6.
/// </summary>
public sealed class ClevoZen3AuditRecipe : IModRecipe
{
    public string Id => "uefi.clevo-nh5xax-zen3-audit";
    public string Name => "Clevo NH5xAx Zen 3 Hybrid Audit (report-only)";
    public string Description =>
        "Read-only audit for AMD Clevo NH5x-class firmware (NH50Ax/XMG APEX 15 E20 on B450, NH5xVR/APEX 15 MAX E22 " +
        "on B550, and the v11.x hybrid): walks the FV tree plus the zlib-compressed PEI volume for the B450 vs B550 " +
        "FCH GUID sets, ClevoDGPU, Vermeer/Cezanne microcode CPUIDs, DSDT/NvdPegTb ACPI tables and the E20/E22 DMI " +
        "strings, then prints a pass/miss checklist and a verdict (HYBRID / ZEN3-READY, BASE-ONLY (E22 stock), " +
        "E20 STOCK / BLOCKED or UNKNOWN NH5x VARIANT). Report-only — BuildPlan returns an empty plan (no bytes written).";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        try
        {
            if (image == null)
                return new ModRecipePreview { IsApplicable = false, RiskLevel = SecuritySeverity.Info, Summary = "No firmware image loaded." };

            var rep = ClevoZen3Audit.Analyse(image);
            if (!rep.IsApplicable)
                return new ModRecipePreview { IsApplicable = false, RiskLevel = SecuritySeverity.Info, Summary = rep.RejectReason };

            var preview = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Info,
                Summary = rep.SummaryLine(),
            };

            string board = string.IsNullOrEmpty(rep.BoardName) ? "(unknown)" : rep.BoardName;
            string version = string.IsNullOrEmpty(rep.BiosVersion) ? "(unknown)" : rep.BiosVersion;
            preview.PlannedSteps.Add(
                $"Board id: {board} / BIOS {version} | board-id strings found in the image: {string.Join(", ", rep.BoardTokens)} | " +
                $"DMI: {ClevoZen3Audit.E20DmiString}={(rep.E20Dmi ? "present" : "absent")}, {ClevoZen3Audit.E22DmiString}={(rep.E22Dmi ? "present" : "absent")}.");

            string cpuText = rep.CpuIds.Count == 0 ? "(none)" : string.Join(", ", rep.CpuIds.Select(c => $"0x{c:X4}"));
            preview.PlannedSteps.Add(
                $"AMD microcode CPUIDs ({rep.CpuIds.Count}): {cpuText} — Vermeer (0xA210/0xA212/0xA200) {(rep.HasVermeer ? "present" : "absent")}, " +
                $"Cezanne (0xA500) {(rep.HasCezanne ? "present" : "absent")}.");

            preview.PlannedSteps.Add(
                $"FFS GUID inventory: {rep.TreeFiles} unique GUID(s) from the image tree" +
                (rep.PeiFiles > 0 ? $" + {rep.PeiFiles} from the decoded PEI firmware volume." : " (no PEI firmware volume decoded)."));

            foreach (var check in rep.Checks) preview.PlannedSteps.Add(check.Line);
            foreach (string line in rep.InfoLines) preview.PlannedSteps.Add(line);

            if (rep.Missing.Count > 0)
                preview.PlannedSteps.Add($"Missing for the hybrid: {string.Join("; ", rep.Missing)}.");
            preview.PlannedSteps.Add("Report-only: BuildPlan returns an empty plan — no bytes are written.");
            preview.Warnings.Add("Audit only: this recipe never modifies the image. Building or flashing a hybrid image is a manual, programmer-recovery job.");
            return preview;
        }
        catch (Exception ex)
        {
            // diagnostic recipe: never throw on odd images
            return new ModRecipePreview { IsApplicable = false, RiskLevel = SecuritySeverity.Info, Summary = $"Clevo NH5x Zen 3 audit failed: {ex.Message}" };
        }
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        try
        {
            if (image == null)
                return new ModRecipeResult { Success = false, Error = "No firmware image loaded.", Plan = new FirmwarePatchPlan() };

            var rep = ClevoZen3Audit.Analyse(image);
            if (!rep.IsApplicable)
                return new ModRecipeResult { Success = false, Error = rep.RejectReason, Plan = new FirmwarePatchPlan() };

            string summary = rep.SummaryLine();
            var plan = new FirmwarePatchPlan();
            plan.Notes.Add(summary);
            foreach (var check in rep.Checks) plan.Notes.Add(check.Line);
            return new ModRecipeResult
            {
                Success = true,
                Summary = summary + " Report-only: empty plan (no bytes written).",
                Plan = plan,
            };
        }
        catch (Exception ex)
        {
            return new ModRecipeResult { Success = false, Error = $"Clevo NH5x Zen 3 audit failed: {ex.Message}", Plan = new FirmwarePatchPlan() };
        }
    }
}
