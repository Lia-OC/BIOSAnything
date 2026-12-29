using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Images;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Boot logo swap recipe — wraps the existing <see cref="UefiImageSlotEngine"/> capability behind a
/// <c>uefi.*</c> id so the recipe list, risk badge and parameter UI can reach it. Scans the image's
/// image/logo slots (AMI Gallery / section / ASUS / Gigabyte models), selects a tagged boot-logo slot
/// (<c>Slot</c>, 0 = primary boot logo) and replaces it with a user-supplied PNG/BMP/JPEG (<c>ReplaceLogo</c>).
/// The slot byte budget is enforced exactly like <c>logo &lt;rom&gt; swap</c>: an image larger than the slot
/// budget is refused because the CLI path has no rasterizer to re-encode it. The actual preparation
/// (format detection, LZMA re-encode / pinned budget, self-verify) is delegated to the slot engine.
/// </summary>
public sealed class LogoSwapRecipe : IParameterizedModRecipe
{
    public string Id => "uefi.logo-swap";
    public string Name => "Boot Logo Swap (image slot replace)";
    public string Description =>
        "Wraps the boot-logo swapper (`logo <rom> swap`): lists the embedded boot-logo slots, selects one by Slot " +
        "(0 = primary boot logo) and replaces it with a user-supplied PNG/BMP/JPEG (ReplaceLogo=<path>). The slot byte " +
        "budget is enforced: an image larger than the slot budget is refused (no IImageRasterizer in the CLI path). " +
        "Preparation is delegated to the UEFI image-slot engine (LZMA re-encode / pinned gallery budget); risk Info.";
    public ModRecipeCategory Category => ModRecipeCategory.Custom;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Slot", "Boot logo slot index", "0", null,
            "0-based index into the tagged boot-logo list shown by `logo <rom> list` (default 0 = primary boot logo; falls back to all image slots when nothing is tagged)."),
        new("ReplaceLogo", "Replacement image path", NextModsHelpers.NoneValue, null,
            "Path to a PNG/BMP/JPEG boot logo image (--param ReplaceLogo=C:\\logo.png). '(none)' = preview the slots only. Oversize images (> slot budget) are refused."),
    ];

    private static bool IsBootLogoSlot(ImageSlot slot)
    {
        if (string.IsNullOrEmpty(slot.Description)) return false;
        return slot.Description.Contains("[Boot Logo]", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("Boot Logo", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("Splash", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("OemLogo", StringComparison.OrdinalIgnoreCase)
            || slot.Description.Contains("EPA", StringComparison.OrdinalIgnoreCase);
    }

    private static UefiImageSlotEngine EngineOf(IFirmwareImage image) =>
        (image as UefiFirmwareImage)?.ImageEngine ?? new UefiImageSlotEngine(NextModsHelpers.CodecsOf(image));

    private sealed class SlotScan
    {
        public required UefiImageSlotEngine Engine { get; init; }
        public required List<ImageSlot> All { get; init; }
        public required List<(int GlobalIndex, ImageSlot Slot)> Tagged { get; init; }
    }

    private static SlotScan Scan(IFirmwareImage image)
    {
        var engine = EngineOf(image);
        var all = engine.Scan(image).ToList();
        var tagged = all.Select((s, i) => (GlobalIndex: i, Slot: s)).Where(x => IsBootLogoSlot(x.Slot)).ToList();
        return new SlotScan { Engine = engine, All = all, Tagged = tagged };
    }

    private static bool TryPickSlot(SlotScan scan, string slotSel, out int pickedGlobal, out ImageSlot? picked, out string? error)
    {
        pickedGlobal = -1;
        picked = null;
        error = null;
        if (!int.TryParse(slotSel?.Trim(), out int n) || n < 0)
        {
            error = $"Slot '{slotSel}' is not a non-negative integer index.";
            return false;
        }
        if (scan.Tagged.Count > 0)
        {
            if (n >= scan.Tagged.Count)
            {
                error = $"Slot {n} is out of range: {scan.Tagged.Count} tagged boot logo slot(s) available (0..{scan.Tagged.Count - 1}).";
                return false;
            }
            pickedGlobal = scan.Tagged[n].GlobalIndex;
            picked = scan.Tagged[n].Slot;
            return true;
        }
        if (n >= scan.All.Count)
        {
            error = $"Slot {n} is out of range: {scan.All.Count} image slot(s) available and none is tagged as a boot logo (0..{scan.All.Count - 1}).";
            return false;
        }
        pickedGlobal = n;
        picked = scan.All[n];
        return true;
    }

    private static void AddSlotSteps(ModRecipePreview preview, SlotScan scan)
    {
        var list = scan.Tagged.Count > 0
            ? scan.Tagged
            : scan.All.Select((s, i) => (GlobalIndex: i, Slot: s)).Take(12).ToList();
        int shown = 0;
        foreach (var (idx, s) in list)
        {
            if (shown++ >= 24)
            {
                preview.PlannedSteps.Add($"… and {list.Count - 24} more slot(s) (use `logo <rom> list` for the full list).");
                break;
            }
            preview.PlannedSteps.Add($"Slot [{idx,2}] {s.Format,-4} {s.Width,4}x{s.Height,-4} Budget={s.ByteBudget,8:N0} B @0x{s.Offset:X} ({s.Model}) {s.Description}");
        }
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Not applicable to {image.Family} firmware." };

        SlotScan scan;
        try { scan = Scan(image); }
        catch (Exception ex)
        {
            return new ModRecipePreview { IsApplicable = false, Summary = $"Boot logo scan failed: {ex.Message}" };
        }

        if (scan.All.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = "No embedded boot logo / image slots found in this image." };

        string slotSel = RecipeSetupHelpers.GetParam(parameters, "Slot", "0");
        if (!TryPickSlot(scan, slotSel, out int pickedIdx, out var picked, out string? pickErr) || picked == null)
            return new ModRecipePreview { IsApplicable = false, Summary = $"Boot logo slot error: {pickErr}" };

        string slotsSummary = $"{scan.Tagged.Count} tagged boot logo(s) / {scan.All.Count} total image slot(s)";
        string pickedSummary = $"slot [{pickedIdx}] {picked.Format} {picked.Width}x{picked.Height} budget {picked.ByteBudget:N0} B" +
                               (picked.CompressedStreamBudget > 0 ? $", stream budget {picked.CompressedStreamBudget:N0} B" : "") +
                               $" @0x{picked.Offset:X} ({picked.Model})";
        if (!string.IsNullOrWhiteSpace(picked.Description)) pickedSummary += $" — {picked.Description}";

        if (!NextModsHelpers.TryResolveBytesPayload(parameters, "ReplaceLogo", null, out byte[]? bytes, out string? err))
            return new ModRecipePreview { IsApplicable = false, RiskLevel = SecuritySeverity.Warning, Summary = $"Refused: {err}" };

        if (bytes == null)
        {
            var p0 = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Info,
                Summary = $"Found {slotsSummary}; selected {pickedSummary}. Supply ReplaceLogo=<png|bmp|jpg path> to swap " +
                          "(preview only — no image supplied).",
            };
            AddSlotSteps(p0, scan);
            p0.Warnings.Add("The replacement image must fit the slot byte budget; oversize images are refused (no rasterizer to re-encode as JPEG in this path).");
            return p0;
        }

        if (bytes.Length > picked.ByteBudget)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"Slot {pickedIdx}: image ({bytes.Length:N0} B) exceeds budget ({picked.ByteBudget:N0} B) and no IImageRasterizer is configured to re-encode as JPEG.",
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Info,
            Summary = $"Found {slotsSummary}; will swap {pickedSummary} with the supplied image ({bytes.Length:N0} B <= budget " +
                      $"{picked.ByteBudget:N0} B, {picked.ByteBudget - bytes.Length:N0} B pad).",
        };
        preview.PlannedSteps.Add($"PrepareSwap slot [{pickedIdx}] via UefiImageSlotEngine ({picked.Model}; pinned to {picked.ByteBudget:N0} B budget, engine self-verifies).");
        preview.PlannedSteps.Add($"Replace slot image and rebuild image ({picked.Format} slot, {picked.Width}x{picked.Height}).");
        if (picked.CompressedStreamBudget > 0)
            preview.Warnings.Add($"Slot payload is compressed (stream budget {picked.CompressedStreamBudget:N0} B): if the recompressed replacement " +
                                 "stream exceeds it the section grows and following FFS files shift (post-write intended-range coverage flags the " +
                                 "re-layout; FV pad-file invariance stays PASS while FV free space absorbs the growth).");
        if (picked.Format == ImageFormatKind.Dib)
            preview.Warnings.Add("DIB pixel slot requires an IImageRasterizer; the swap will be refused without one.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        SlotScan scan;
        try { scan = Scan(image); }
        catch (Exception ex) { return new ModRecipeResult { Success = false, Error = $"Boot logo scan failed: {ex.Message}" }; }

        if (scan.All.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No embedded boot logo / image slots found in this image." };

        string slotSel = RecipeSetupHelpers.GetParam(parameters, "Slot", "0");
        if (!TryPickSlot(scan, slotSel, out int pickedIdx, out var slot, out string? pickErr) || slot == null)
            return new ModRecipeResult { Success = false, Error = pickErr ?? "Invalid boot logo slot." };

        if (!NextModsHelpers.TryResolveBytesPayload(parameters, "ReplaceLogo", null, out byte[]? bytes, out string? err))
            return new ModRecipeResult { Success = false, Error = err ?? "ReplaceLogo could not be read." };
        if (bytes == null)
            return new ModRecipeResult
            {
                Success = false,
                Error = "ReplaceLogo must be provided before building plan (--param ReplaceLogo=<png|bmp|jpg path>).",
            };

        if (bytes.Length > slot.ByteBudget)
            return new ModRecipeResult
            {
                Success = false,
                Error = $"Slot {pickedIdx}: image ({bytes.Length:N0} B) exceeds budget ({slot.ByteBudget:N0} B) and no IImageRasterizer is configured to re-encode as JPEG.",
            };

        ImageSwapResult swap;
        try { swap = scan.Engine.PrepareSwap(slot, bytes, rasterizer: null); }
        catch (Exception ex) { return new ModRecipeResult { Success = false, Error = ex.Message }; }

        if (!swap.Success)
            return new ModRecipeResult { Success = false, Error = swap.Error ?? "Boot logo swap preparation failed." };

        var plan = new FirmwarePatchPlan();
        plan.Operations.AddRange(swap.Operations);
        plan.Notes.Add($"Boot logo swap [{pickedIdx}]: {swap.Summary}");

        var result = new ModRecipeResult
        {
            Success = true,
            Summary = $"Scheduled boot logo swap [{pickedIdx}] ({slot.Format} {slot.Width}x{slot.Height}): {swap.Summary}",
            Plan = plan,
        };
        result.Warnings.Add($"Replaced boot logo slot {slot.Description} (original {slot.OriginalImageBytes.Length:N0} B -> supplied {bytes.Length:N0} B).");
        return result;
    }
}
