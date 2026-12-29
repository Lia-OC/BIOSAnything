using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Report-only GPU vBIOS / GOP diagnostic recipe (<c>uefi.vbios-gop-check</c>). Scans the board ROM's
/// option ROMs (raw + decoded compressed sections), flags VGA-class option ROMs, counts UEFI GOP marker
/// strings, checks for GOP-named FFS modules and runs the discrete-GPU vBIOS parser on the raw image.
/// It never writes: <see cref="BuildPlan"/> returns an empty plan. Read-only diagnostic for
/// "does this board firmware carry a GOP / vBIOS for the dGPU?" (research/modding-possibilities-next.md §6).
/// </summary>
public sealed class VbiosGopCheckRecipe : IModRecipe
{
    private static readonly string[] GopMarkers =
    [
        "GopDriver",
        "GOPDriver",
        "GOP Driver",
        "UEFI GOP",
        "AMD GOP",
    ];

    private sealed class VbiosReport
    {
        public List<(string Source, OptionRomEntry Entry)> OpRoms = new();
        public Dictionary<string, int> MarkerHits = new(StringComparer.Ordinal);
        public int MarkerTotal;
        public List<string> GopModules = new();
        public GpuVbiosInfo? Discrete;
        public int VgaCount;
        public bool Any => OpRoms.Count > 0 || MarkerTotal > 0 || GopModules.Count > 0 || Discrete != null;
        public static bool IsVgaClass(uint classCode) => ((classCode >> 16) & 0xFF) == 0x03;
    }

    public string Id => "uefi.vbios-gop-check";
    public string Name => "GPU vBIOS / GOP Check (report-only)";
    public string Description =>
        "Read-only diagnostic: lists PCI option ROMs (raw + decompressed sections, flagging VGA-class 0x03 devices), " +
        "counts UEFI GOP marker strings, looks for GOP-named FFS modules and runs the discrete-GPU vBIOS parser on the " +
        "image. Reports whether the board carries a GOP for its GPU; no writes and no vBIOS engine exists in this build " +
        "(gpu.* engine E10) — BuildPlan returns an empty plan.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private static VbiosReport Analyze(IFirmwareImage image)
    {
        var rep = new VbiosReport();
        foreach (string m in GopMarkers) rep.MarkerHits[m] = 0;
        try
        {
            var buffers = NextModsHelpers.CollectScannableBuffers(image);
            foreach (var buf in buffers)
            {
                foreach (var rom in OptionRomParser.Scan(buf.Buffer))
                {
                    rep.OpRoms.Add((buf.Source, rom));
                    if (VbiosReport.IsVgaClass(rom.ClassCode)) rep.VgaCount++;
                }
                foreach (string m in GopMarkers)
                {
                    int hits = NextModsHelpers.CountAscii(buf.Buffer, m);
                    if (hits > 0)
                    {
                        rep.MarkerHits[m] += hits;
                        rep.MarkerTotal += hits;
                    }
                }
            }

            // GOP-named FFS modules (outer FV files)
            var walker = NextModsHelpers.WalkerOf(image);
            foreach (var v in walker.Vols)
            {
                foreach (var f in v.Files)
                {
                    if (!string.IsNullOrEmpty(f.UiName) && f.UiName.Contains("Gop", StringComparison.OrdinalIgnoreCase))
                        rep.GopModules.Add($"FFS {f.UiName} ({f.Guid}) @0x{f.Off:X8} ({f.Size:N0} B)");
                }
            }

            if (GpuVbiosParser.TryParse(image.RawBytes, out var gpu)) rep.Discrete = gpu;
        }
        catch
        {
            // diagnostic recipe: never throw on odd images
        }
        return rep;
    }

    private static string SummaryOf(VbiosReport rep)
    {
        string markers = string.Join(", ", rep.MarkerHits.Select(kv => $"{kv.Key}={kv.Value}"));
        return $"GOP/vBIOS check (report-only): {rep.OpRoms.Count} option ROM(s) ({rep.VgaCount} VGA-class 0x03), " +
               $"GOP markers [{markers}], GOP module(s): {rep.GopModules.Count}, " +
               $"discrete GPU vBIOS: {(rep.Discrete != null ? $"{rep.Discrete.VendorName} {rep.Discrete.VendorId:X4}:{rep.Discrete.DeviceId:X4} GOP={rep.Discrete.HasUefiGop}" : "none")} — no writes.";
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };

        var rep = Analyze(image);
        if (!rep.Any)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No option ROMs, GOP markers or discrete-GPU vBIOS found in this image (report-only recipe).",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = SummaryOf(rep),
        };

        for (int i = 0; i < rep.OpRoms.Count; i++)
        {
            var (src, r) = rep.OpRoms[i];
            bool vga = VbiosReport.IsVgaClass(r.ClassCode);
            preview.PlannedSteps.Add(
                $"[{i,2}] {r.VendorId:X4}:{r.DeviceId:X4} {r.CodeTypeName,-18} {r.TotalSize,7:N0} B class=0x{r.ClassCode:X6}" +
                $"{(vga ? " [VGA]" : "")} Csum={(r.ChecksumValid ? "OK" : "BAD")} @0x{r.Offset:X8} ({src})");
        }
        if (rep.Discrete != null)
        {
            preview.PlannedSteps.Add($"Discrete GPU vBIOS: {rep.Discrete.VendorName} {rep.Discrete.VendorId:X4}:{rep.Discrete.DeviceId:X4}, " +
                                     $"IFR={rep.Discrete.HasNvidiaIfrHeader}, UEFI GOP={rep.Discrete.HasUefiGop}, {rep.Discrete.Images.Count} image(s).");
        }
        foreach (string m in rep.GopModules) preview.PlannedSteps.Add($"GOP module: {m}");
        preview.PlannedSteps.Add($"GOP marker scan: {string.Join(", ", rep.MarkerHits.Select(kv => $"{kv.Key}={kv.Value}"))} (raw ROM + decoded compressed sections).");
        preview.PlannedSteps.Add("Report-only: BuildPlan returns an empty plan — no bytes are written.");
        if (rep.VgaCount == 0)
            preview.Warnings.Add("No VGA-class (0x03) option ROM found — GOP may live in a compressed module or be handled by the dGPU vBIOS.");
        preview.Warnings.Add("No vBIOS/GOP writer exists in this build (gpu.* engine E10 not started); this recipe never modifies the image.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        var rep = Analyze(image);
        if (!rep.Any)
            return new ModRecipeResult { Success = false, Error = "No option ROMs, GOP markers or discrete-GPU vBIOS found in this image (nothing to report)." };

        string summary = SummaryOf(rep);
        var plan = new FirmwarePatchPlan();
        plan.Notes.Add(summary);
        return new ModRecipeResult
        {
            Success = true,
            Summary = summary + " Report-only: empty plan (no writes).",
            Plan = plan,
        };
    }
}
