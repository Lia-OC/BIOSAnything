using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Report-only Intel FSP swap plan recipe (<c>uefi.intel-fsp-swap-plan</c>). Decodes the ROM's
/// FSP_INFO_HEADER (FSPH) components or headerless FSP-class modules, prints the FSP map
/// (spec/header revision, ImageBase, UPD config template) and a swap verdict
/// (cml-on-300s14 target/donor class, or why no profile exists). It never writes: <see cref="BuildPlan"/>
/// returns an empty plan, and no FSP, proxy-header, shim or rules-block bytes are ever synthesised.
/// Based on research/cml-fsp-swap-viability.md section 5.2–5.4.
/// </summary>
public sealed class IntelFspSwapPlanRecipe : IModRecipe
{
    private static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string Show(string s) => string.IsNullOrEmpty(s) ? "(none)" : s;

    public string Id => "uefi.intel-fsp-swap-plan";
    public string Name => "Intel FSP Swap Plan (report-only)";
    public string Description =>
        "Read-only FSP map and swap-verdict report: decodes FSP_INFO_HEADER (FSPH) components (FSP-T/M/S), " +
        "spec/header revisions, ImageBase and the UPD config template, classifies the FSP set (CFL/CML/MTL) and " +
        "reports the cml-on-300s14 swap plan or why no profile exists. Never writes or synthesises FSP/shim bytes " +
        "- BuildPlan returns an empty plan.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private sealed record FspVerdict(string? Profile, string Verdict, string Detail);

    private static FspScanResult? TryScan(IFirmwareImage image)
    {
        if (image is not UefiFirmwareImage uefi) return null;
        try
        {
            return FspHeaderScanner.Scan(uefi.RawBytes, 0, uefi.Walker);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasIntelFsp(FspScanResult? scan) =>
        scan != null && (scan.Components.Count > 0 || scan.BareModules.Count > 0);

    private static FspVerdict AnalyzeVerdict(FspScanResult scan)
    {
        if (!scan.HasHeaders)
            return new FspVerdict(null, "BLOCKED",
                "headerless FSP (no FSPH) - version unknown; no verified swap profile, manual modding only");

        bool cflTarget = scan.Components.Any(c => c.Component == "FSP-S" && c.ImageId == "$CFLFSP$" && c.SpecVersionRaw == 0x20)
                         && scan.Components.Any(c => c.ImageId == "$CFLFSP$");
        if (cflTarget)
            return new FspVerdict("cml-on-300s14 (target class)", "REVIEW",
                "target is a CFL 2.0/hrev3 FspFv set matching the cml-on-300s14 target class - swap requires CometLakeS " +
                "FSP-M/FSP-S donor build irev 0x09033050 (Maximus XII Apex 1003), proxy headers, UPD translation shim, " +
                "ASUS rules block and per-board patches; manual mod only");

        if (scan.Components.Any(c => c.ImageId == "$CMLFSP$"))
            return new FspVerdict("cml-on-300s14 (donor class)", "REVIEW",
                "donor-class Comet Lake FSP 2.1/hrev4 set ($CMLFSP$) - usable as donor for cml-on-300s14 targets " +
                "(pin build irev 0x09033050); no self-swap; no bytes synthesised");

        if (scan.Components.Any(c => c.SpecVersionRaw > 0x21) || scan.Components.Any(c => c.ImageId == "$MTLFSP$"))
        {
            var c0 = scan.Components.FirstOrDefault(c => c.SpecVersionRaw > 0x21) ?? scan.Components[0];
            return new FspVerdict(null, "BLOCKED",
                $"FSP {c0.SpecVersion} {c0.ImageId} set - no verified swap profile; the spec step vs 2.0/2.1 is not " +
                "bridgeable with a UPD template alone");
        }

        var first = scan.Components[0];
        return new FspVerdict(null, "BLOCKED",
            $"no verified FSP-swap profile for {first.ImageId} {first.SpecVersion} ({scan.SetLabel}) - manual modding only");
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        try
        {
            if (image == null || !SupportedFamilies.Contains(image.Family))
                return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image." };

            var scan = TryScan(image);
            if (!HasIntelFsp(scan))
                return new ModRecipePreview
                {
                    IsApplicable = false,
                    Summary = "No Intel FSP_INFO_HEADER (FSPH) or FSP-class modules (A8499E65/299D6F8B) found - not an Intel FSP image.",
                };

            var verdict = AnalyzeVerdict(scan!);
            var preview = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"FSP map: {scan!.Summary} | Swap verdict: {verdict.Verdict} - {verdict.Detail} (report-only, no bytes written).",
            };

            foreach (var c in scan.Components)
                preview.PlannedSteps.Add(
                    $"{c.Component}: {c.ImageId} {c.SpecLabel} irev 0x{c.ImageRevision:X8} size 0x{c.ImageSize:X} ({N(c.ImageSize)} B) " +
                    $"base 0x{c.ImageBase:X8} cfg +0x{c.CfgRegionOffset:X}/0x{c.CfgRegionSize:X} ({Show(c.CfgTemplateSignature)}) API {c.ApiEntryCount} " +
                    $"(FSPH @0x{c.PayloadOffset:X8}).");
            foreach (var b in scan.BareModules)
                preview.PlannedSteps.Add(
                    $"Headerless {b.Name} ({b.Guid}) {N(b.Size)} B {b.Format} @0x{b.PayloadOffset:X8} ({b.FspClass}) - version unknown.");
            preview.PlannedSteps.Add($"Profile: {verdict.Profile ?? "(none)"} | Verdict: {verdict.Verdict} - {verdict.Detail}.");
            preview.PlannedSteps.Add("Report-only: BuildPlan returns an empty plan - no bytes are written or synthesised.");
            preview.Warnings.Add("FSP swap is a manual, per-board reverse-engineering job (translation shim, proxy headers, rules block, boot-volume patches); this recipe never emits FSP or shim bytes.");
            return preview;
        }
        catch (Exception ex)
        {
            return new ModRecipePreview { IsApplicable = false, Summary = $"FSP scan failed: {ex.Message}" };
        }
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        try
        {
            if (image == null || !SupportedFamilies.Contains(image.Family))
                return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image.", Plan = new FirmwarePatchPlan() };

            var scan = TryScan(image);
            if (!HasIntelFsp(scan))
                return new ModRecipeResult { Success = false, Error = "No Intel FSP structures found (nothing to report).", Plan = new FirmwarePatchPlan() };

            var verdict = AnalyzeVerdict(scan!);
            string summary = $"FSP map: {scan!.Summary} | Swap verdict: {verdict.Verdict} - {verdict.Detail}";
            var plan = new FirmwarePatchPlan();
            plan.Notes.Add(summary);
            return new ModRecipeResult
            {
                Success = true,
                Summary = summary + " Report-only: empty plan (no bytes written or synthesised).",
                Plan = plan,
            };
        }
        catch (Exception ex)
        {
            return new ModRecipeResult { Success = false, Error = $"FSP scan failed: {ex.Message}", Plan = new FirmwarePatchPlan() };
        }
    }
}
