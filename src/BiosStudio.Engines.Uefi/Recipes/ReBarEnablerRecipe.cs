using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Enables &amp; unhides Above 4G Decoding and Resizable BAR (ReBAR) options in Setup IFR,
/// and optionally injects a user-supplied `ReBarDxe.ffs` (or wraps `ReBarDxe.efi`) into DXE FV free space.
/// </summary>
public sealed class ReBarEnablerRecipe : IModRecipe
{
    // G2 (research/older-platforms-lga1150.md §3.2): NAME-only matching. The old pattern also matched HELP text, and on
    // Z87-A / H81M-E / B85M-G / Gigabyte F10 the only hit was `Memory Remap` (QID 729, Setup+0x327) whose help reads
    // "Enable or disable memory remap above 4G" — that is the 32-bit-era PCI-hole remap, NOT Above 4G Decoding (which
    // does not exist on those boards at all). Anchored to the real option names: `Above 4G Decoding`, `Re-Size BAR
    // Support`, `Prefetchable Memory above 4G` (Z97 root-port checkboxes) and the laptop `Above 4GB MMIO *` selectors.
    private static readonly Regex Above4GPattern = new(
        @"(^Above\s*4G(B)?(\s+Decoding)?$|Re-?Size\s*BAR|Resizable\s*BAR|^Prefetchable\s+Memory\s+above\s+4G$|^Above\s*4GB\s+MMIO.*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MemoryRemapPattern = new(@"Memory\s*Remap", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when the question is a real Above 4G / ReBAR option (never `Memory Remap`, which only mentions 4G in help).</summary>
    internal static bool IsAbove4GQuestion(SetupQuestion q) =>
        !MemoryRemapPattern.IsMatch(q.Name) && Above4GPattern.IsMatch(q.Name);

    public byte[]? ReBarDxeModuleBytes { get; set; }
    public bool ModuleIsRawPe32 { get; set; }

    public string Id => "uefi.rebar-enabler";
    public string Name => "Above 4G Decoding & Resizable BAR (ReBarDxe) Enabler";
    public string Description =>
        "Unhides and enables Above 4G Decoding / Re-Size BAR Support in UEFI Setup, checks PciBusDxe compatibility, and optionally injects a user-supplied ReBarDxe DXE driver.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        var matches = image.Setup != null
            ? image.Setup.AllQuestions.Where(IsAbove4GQuestion).ToList()
            : new List<SetupQuestion>();

        var targetFv = FindBestDxeFv(image);
        bool hasDriver = ReBarDxeModuleBytes is { Length: >= 24 };
        bool applicable = matches.Count > 0 || (hasDriver && targetFv.HasValue);

        string noMatchSummary = image.Setup?.AllQuestions.Any(q => MemoryRemapPattern.IsMatch(q.Name)) == true
            ? "No Above 4G Decoding / Re-Size BAR Support in Setup IFR (Memory Remap is not 4G decoding; this LGA1150 board exposes no 4G decoding option — it would need a DSDT patch plus ReBarDxe)."
            : "No Above 4G Decoding / Re-Size BAR Support in Setup IFR.";

        var preview = new ModRecipePreview
        {
            IsApplicable = applicable,
            RiskLevel = SecuritySeverity.Warning,
            Summary = matches.Count > 0
                ? $"Found {matches.Count} Above 4G / ReBAR setup option(s)" +
                  (hasDriver ? $"; ReBarDxe payload ({ReBarDxeModuleBytes!.Length:N0} B) ready for FV injection." : ".")
                : (hasDriver && targetFv.HasValue
                    ? $"No Above 4G Decoding / Re-Size BAR Support in Setup IFR; ReBarDxe payload ({ReBarDxeModuleBytes!.Length:N0} B) ready for FV injection."
                    : noMatchSummary),
        };

        foreach (var q in matches)
        {
            if (!SetupOptionGuards.TryResolveEnableValue(q, out long enableVal))
            {
                // Bit-count selector ("Above 4GB MMIO Limit" = 35bit..48bit on NH50Ax / 38bit..43bit on NH5xVR)
                // or another list selector: the boolean "1" is not an option in this ROM, so unlock only and
                // keep the current (valid) default instead of writing it (recipe-specs-laptops.md §5 F1).
                preview.PlannedSteps.Add($"Unlock '{q.Name}' only — selector ({SetupOptionGuards.DescribeBitRange(q)}); default left unchanged (never written as a boolean 1).");
                if (q.OptimalDefault.HasValue)
                {
                    string? keepCmd = image.Setup?.ExportRuntimeCommand(q, q.OptimalDefault.Value);
                    if (!string.IsNullOrEmpty(keepCmd)) preview.RuntimeCommands.Add($"{q.Name}: {keepCmd}");
                }
                if (SetupOptionGuards.IsBitCountSelector(q))
                    preview.Warnings.Add($"'{q.Name}' is a bit-count selector ({SetupOptionGuards.DescribeBitRange(q)}), not an Enable/Disable toggle: it is unhidden but its value stays at the current option. Set it explicitly when a larger 64-bit MMIO window is needed (uefi.mmio-4g-allocation --param MmioLimitBits=47).");
                continue;
            }
            preview.PlannedSteps.Add($"Unlock & set '{q.Name}' default -> {enableVal} (Enabled).");
            string? cmd = image.Setup?.ExportRuntimeCommand(q, enableVal);
            if (!string.IsNullOrEmpty(cmd)) preview.RuntimeCommands.Add($"{q.Name}: {cmd}");
        }
        if (hasDriver && targetFv.HasValue)
            preview.PlannedSteps.Add($"Inject ReBarDxe FFS into DXE FV @0x{targetFv.Value.FvOff:X8} (sec {(targetFv.Value.SecOff >= 0 ? $"0x{targetFv.Value.SecOff:X8}" : "raw")}).");
        else if (!hasDriver)
            preview.Warnings.Add("No ReBarDxe.ffs supplied — recipe will only enable Setup IFR options (supply ReBarDxeModuleBytes to inject ReBarDxe).");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        var plan = new FirmwarePatchPlan();
        var runtimeCmds = new List<string>();
        int setupUpdated = 0;

        if (image.Setup is UefiSetupModel setup)
        {
            var matches = setup.AllQuestions.Where(IsAbove4GQuestion).ToList();
            foreach (var q in matches)
            {
                foreach (var s in q.Suppressions)
                    if (s.Active && s.CanToggle) setup.SetSuppressionActive(s, false, out _);
                setup.SetAccessLevel(q, SetupAccessLevel.User, out _);

                if (!SetupOptionGuards.TryResolveEnableValue(q, out long enableVal))
                {
                    // Bit-count selector / list selector: unlock only, keep the current (valid) default.
                    string? keepCmd = q.OptimalDefault.HasValue ? setup.ExportRuntimeCommand(q, q.OptimalDefault.Value) : null;
                    if (!string.IsNullOrEmpty(keepCmd)) runtimeCmds.Add($"{q.Name}: {keepCmd}");
                    continue;
                }
                if (setup.SetOptimalDefault(q, enableVal, out _)) setupUpdated++;
                setup.SetFailsafeDefault(q, enableVal, out _);
                string? cmd = setup.ExportRuntimeCommand(q, enableVal);
                if (!string.IsNullOrEmpty(cmd)) runtimeCmds.Add($"{q.Name}: {cmd}");
            }
            var setupPlan = setup.BuildPatchPlan();
            plan.Operations.AddRange(setupPlan.Operations);
        }

        bool injected = false;
        if (ReBarDxeModuleBytes is { Length: >= 24 })
        {
            var targetFv = FindBestDxeFv(image);
            if (!targetFv.HasValue)
                return new ModRecipeResult { Success = false, Error = "No suitable DXE Firmware Volume with free space found for ReBarDxe." };

            byte[] ffsBytes;
            if (ModuleIsRawPe32)
            {
                // ReBarDxe FFS module GUID from xCuri0/ReBarUEFI (buildffs.py) — using the ReBarState
                // VARIABLE GUID here made the module un-addressable by the driver/varstore tools.
                ffsBytes = DxeFfsInjector.BuildDxeFfsFromPe32(UefiGuids.ReBarDxeModuleGuid, ReBarDxeModuleBytes, "ReBarDxe");
            }
            else
            {
                if (!DxeFfsInjector.TryValidateFfsFile(ReBarDxeModuleBytes, out string? ffsErr))
                    return new ModRecipeResult
                    {
                        Success = false,
                        Error = $"ReBarDxeModuleBytes is not a valid complete FFSv2 file ({ffsErr}). Supply the ReBarDxe .ffs module, or enable ModuleIsRawPe32 to wrap a raw PE32 .efi.",
                    };
                ffsBytes = ReBarDxeModuleBytes;
            }

            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.InsertNode,
                TargetSectionOffset = targetFv.Value.SecOff,
                Offset = targetFv.Value.FvOff,
                NewBytes = ffsBytes,
                Description = $"Inject ReBarDxe ({ffsBytes.Length:N0} B)",
                Sequence = plan.Operations.Count + 1,
            });
            injected = true;
        }

        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Summary = $"ReBAR recipe: updated {setupUpdated} Setup option(s)" + (injected ? " + scheduled ReBarDxe FFS injection." : "."),
            Error = plan.IsEmpty ? "No Above 4G/ReBAR options found and no ReBarDxe module supplied." : null,
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    internal static (int SecOff, int FvOff, int FreeBytes)? FindBestDxeFv(IFirmwareImage image)
    {
        var uefi = image as UefiFirmwareImage;
        var codecs = uefi?.Codecs ?? CodecRegistry.Default;
        FfWalker w;
        if (uefi != null)
        {
            w = uefi.Walker;
        }
        else
        {
            w = new FfWalker(image.RawBytes, codecs, eagerDecode: false);
            w.ScanImage();
        }

        (int SecOff, int FvOff, int FreeBytes)? best = null;

        // Prefer compressed DXE inner FV first (contains PciBusDxe or Setup)
        foreach (var v in w.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                    var (ivol, ivOff) = w.GetOrWalkInnerFv(s);
                    if (s.Decoded == null || !FfRebuilder.ReEncodable(image.RawBytes, s, codecs)) continue;
                    if (ivol != null && ivol.FreeSpaceLength > 0)
                    {
                        if (best == null || ivol.FreeSpaceLength > best.Value.FreeBytes)
                            best = (s.Off, ivOff, ivol.FreeSpaceLength);
                    }
                }

        // Also consider uncompressed outer FVs with free space and no trailing VTF
        foreach (var v in w.Vols)
        {
            bool hasVtf = v.Files.Count > 0 && v.Files[^1].Guid.StartsWith(UefiGuids.VolumeTopFileGuidPrefix, StringComparison.OrdinalIgnoreCase);
            if (!hasVtf && v.FreeSpaceLength > 0 && (best == null || v.FreeSpaceLength > best.Value.FreeBytes))
                best = (-1, v.Off, v.FreeSpaceLength);
        }

        return best;
    }
}
