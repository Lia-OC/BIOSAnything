using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.PhoenixLegacy;

/// <summary>
/// Legacy laptop Wi-Fi / WWAN whitelist removal mode for PhoenixBIOS 4.0 images (ThinkPad 1802/1804 &amp; HP 104).
/// </summary>
public enum PhoenixWhitelistPatchMode
{
    /// <summary>Replaces a conditional jump (`JZ`/`JNZ`/`JE`/`JNE`) leading to the 1802/1804/104 halt with unconditional JMP/NOP.</summary>
    BranchBypass = 0,
    /// <summary>Replaces an existing PCI VendorID:DeviceID entry in the whitelist table with the user's new wireless card IDs (zero code change).</summary>
    TableEntrySwap = 1,
}

/// <summary>
/// Forum-proven PhoenixBIOS 4.0 Wi-Fi/WWAN whitelist pattern scanner &amp; patch generator.
/// Targets Lenovo/IBM ThinkPad (`1802` / `1804`) and HP Compaq/Pavilion (`104`) checks inside `BIOSCOD*` / `ROMEXEC*`.
/// Implements <see cref="IParameterizedModRecipe"/> so `Mode`, `TargetVendorId`, `TargetDeviceId`,
/// `ReplacementVendorId` and `ReplacementDeviceId` can be set from the CLI (`--param Mode=TableEntrySwap …`) or a UI.
/// </summary>
public sealed class PhoenixWhitelistRecipe : IParameterizedModRecipe
{
    private static readonly ushort[] KnownWirelessVendorIds =
    {
        0x8086, // Intel PRO/Wireless / Centrino
        0x168C, // Atheros / Qualcomm
        0x14E4, // Broadcom
        0x10EC, // Realtek
        0x1814, // Ralink
        0x1199, // Sierra Wireless (WWAN)
        0x0BDB, // Ericsson (WWAN)
    };

    public PhoenixWhitelistPatchMode Mode { get; set; } = PhoenixWhitelistPatchMode.BranchBypass;
    public ushort? TargetVendorId { get; set; }
    public ushort? TargetDeviceId { get; set; }
    public ushort ReplacementVendorId { get; set; } = 0x8086;
    public ushort ReplacementDeviceId { get; set; } = 0x4239; // Intel Centrino Advanced-N 6200 default example

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } = new[]
    {
        new ModRecipeParameter(
            "Mode",
            "Patch mode",
            nameof(PhoenixWhitelistPatchMode.BranchBypass),
            new[] { nameof(PhoenixWhitelistPatchMode.BranchBypass), nameof(PhoenixWhitelistPatchMode.TableEntrySwap) },
            "BranchBypass patches the whitelist conditional jump; TableEntrySwap replaces an existing PCI VEN:DEV whitelist entry (zero code change)."),
        new ModRecipeParameter(
            "TargetVendorId",
            "Whitelist PCI vendor ID to match (hex or decimal, e.g. 0x8086)",
            "",
            null,
            "Blank = any known wireless vendor ID."),
        new ModRecipeParameter(
            "TargetDeviceId",
            "Whitelist PCI device ID to match (hex or decimal, e.g. 0x4232)",
            "",
            null,
            "Blank = any device ID."),
        new ModRecipeParameter(
            "ReplacementVendorId",
            "PCI vendor ID written by TableEntrySwap",
            $"0x{0x8086:X4}",
            null,
            "Only used with Mode=TableEntrySwap."),
        new ModRecipeParameter(
            "ReplacementDeviceId",
            "PCI device ID written by TableEntrySwap",
            $"0x{0x4239:X4}",
            null,
            "Only used with Mode=TableEntrySwap."),
    };

    public string Id => "phoenix-legacy-wifi-whitelist";
    public string Name => "Phoenix 4.0 Wi-Fi / WWAN Whitelist Removal (ThinkPad 1802/1804 & HP 104)";
    public string Description =>
        "Scans decompressed Phoenix BIOSCOD/ROMEXEC modules for ThinkPad 1802/1804 or HP 104 wireless whitelist checks " +
        "and generates a safe branch-bypass or PCI VEN:DEV table-swap patch plan.";
    public ModRecipeCategory Category => ModRecipeCategory.LegacyPatch;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[] { FirmwareFamily.LegacyPhoenix };

    public sealed class WhitelistHit
    {
        public required FirmwareNode ModuleNode { get; init; }
        public required string VendorFlavor { get; init; }      // "ThinkPad 1802", "ThinkPad 1804", "HP 104"
        public int ErrorMarkerOffset { get; init; } = -1;
        public int BranchOpcodeOffset { get; init; } = -1;
        public byte[] OriginalBranchBytes { get; init; } = Array.Empty<byte>();
        public byte[] PatchedBranchBytes { get; init; } = Array.Empty<byte>();
        public int TableEntryOffset { get; init; } = -1;
        public ushort FoundVendorId { get; init; }
        public ushort FoundDeviceId { get; init; }
    }

    public List<WhitelistHit> ScanHits(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var hits = new List<WhitelistHit>();
        if (image is not PhoenixLegacyImage || image.Family != FirmwareFamily.LegacyPhoenix)
            return hits;

        foreach (var node in Flatten(image.RootNode))
        {
            if (node.EngineTag is not PhoenixModuleEntry mod) continue;
            if (mod.ClassChar != 'B' && mod.ClassChar != 'R' && mod.ClassChar != 'X') continue;

            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null || payload.Length < 16) continue;

            DetectFlavor(payload, out string? flavor, out int markerOff);
            if (flavor == null) continue;

            int branchOff = -1;
            byte[] origBranch = Array.Empty<byte>();
            byte[] patchBranch = Array.Empty<byte>();

            // Scan backward/around marker for x86 conditional jump (74 xx / 75 xx or 0F 84 / 0F 85)
            int scanStart = Math.Max(0, markerOff - 96);
            for (int p = markerOff - 2; p >= scanStart; p--)
            {
                if (p + 2 <= payload.Length && (payload[p] == 0x74 || payload[p] == 0x75))
                {
                    branchOff = p;
                    origBranch = payload.AsSpan(p, 2).ToArray();
                    // Convert conditional JZ/JNZ to NOP NOP (fall through / skip error) or JMP if jumping over error
                    patchBranch = payload[p] == 0x75 ? new byte[] { 0xEB, payload[p + 1] } : new byte[] { 0x90, 0x90 };
                    break;
                }
                if (p + 6 <= payload.Length && payload[p] == 0x0F && (payload[p + 1] == 0x84 || payload[p + 1] == 0x85))
                {
                    branchOff = p;
                    origBranch = payload.AsSpan(p, 6).ToArray();
                    patchBranch = new byte[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 };
                    break;
                }
            }

            // Scan module for PCI VEN:DEV whitelist table entries
            int tableOff = -1;
            ushort foundVid = 0, foundDid = 0;
            for (int p = 0; p + 4 <= payload.Length; p += 2)
            {
                ushort vid = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(p, 2));
                ushort did = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(p + 2, 2));
                if (did == 0 || did == 0xFFFF) continue;

                bool matchesTarget = TargetVendorId.HasValue
                    ? (vid == TargetVendorId.Value && (!TargetDeviceId.HasValue || did == TargetDeviceId.Value))
                    : Array.IndexOf(KnownWirelessVendorIds, vid) >= 0;

                if (matchesTarget)
                {
                    tableOff = p;
                    foundVid = vid;
                    foundDid = did;
                    break;
                }
            }

            if (branchOff >= 0 || tableOff >= 0)
            {
                hits.Add(new WhitelistHit
                {
                    ModuleNode = node,
                    VendorFlavor = flavor,
                    ErrorMarkerOffset = markerOff,
                    BranchOpcodeOffset = branchOff,
                    OriginalBranchBytes = origBranch,
                    PatchedBranchBytes = patchBranch,
                    TableEntryOffset = tableOff,
                    FoundVendorId = foundVid,
                    FoundDeviceId = foundDid,
                });
            }
        }

        return hits;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!TryResolveParameters(parameters, out var effective, out string? error))
            return new ModRecipePreview { IsApplicable = false, Summary = error!, RiskLevel = SecuritySeverity.Info };
        return effective.PreviewCore(image);
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!TryResolveParameters(parameters, out var effective, out string? error))
            return new ModRecipeResult { Success = false, Error = error! };
        return effective.BuildPlanCore(image);
    }

    private PhoenixWhitelistRecipe Clone() => new()
    {
        Mode = Mode,
        TargetVendorId = TargetVendorId,
        TargetDeviceId = TargetDeviceId,
        ReplacementVendorId = ReplacementVendorId,
        ReplacementDeviceId = ReplacementDeviceId,
    };

    /// <summary>
    /// Applies `--param` overrides (QC F8: these used to be unreachable from the CLI because the properties were plain
    /// CLR properties the reflection binder could not convert to the enum / nullable ushort types). Returns a copy so a
    /// preview never mutates the registered recipe instance.
    /// </summary>
    private bool TryResolveParameters(
        IReadOnlyDictionary<string, string>? parameters,
        out PhoenixWhitelistRecipe effective,
        out string? error)
    {
        effective = Clone();
        error = null;
        if (parameters == null || parameters.Count == 0) return true;

        foreach (var (key, raw) in parameters)
        {
            string val = (raw ?? "").Trim();
            if (val.Length == 0) continue;
            switch (key.ToLowerInvariant())
            {
                case "mode":
                    if (!Enum.TryParse<PhoenixWhitelistPatchMode>(val, ignoreCase: true, out var mode))
                    {
                        error = $"Mode '{val}' is not a valid whitelist patch mode (expected BranchBypass or TableEntrySwap).";
                        return false;
                    }
                    effective.Mode = mode;
                    break;
                case "targetvendorid":
                    if (!TryParsePciId(val, out ushort targetVendor))
                    {
                        error = $"TargetVendorId '{val}' is not a 16-bit PCI ID (use hex like 0x8086).";
                        return false;
                    }
                    effective.TargetVendorId = targetVendor;
                    break;
                case "targetdeviceid":
                    if (!TryParsePciId(val, out ushort targetDevice))
                    {
                        error = $"TargetDeviceId '{val}' is not a 16-bit PCI ID (use hex like 0x4232).";
                        return false;
                    }
                    effective.TargetDeviceId = targetDevice;
                    break;
                case "replacementvendorid":
                    if (!TryParsePciId(val, out ushort replVendor))
                    {
                        error = $"ReplacementVendorId '{val}' is not a 16-bit PCI ID (use hex like 0x8086).";
                        return false;
                    }
                    effective.ReplacementVendorId = replVendor;
                    break;
                case "replacementdeviceid":
                    if (!TryParsePciId(val, out ushort replDevice))
                    {
                        error = $"ReplacementDeviceId '{val}' is not a 16-bit PCI ID (use hex like 0x08B1).";
                        return false;
                    }
                    effective.ReplacementDeviceId = replDevice;
                    break;
                default:
                    error = $"Unknown parameter '{key}' (supported: Mode, TargetVendorId, TargetDeviceId, ReplacementVendorId, ReplacementDeviceId).";
                    return false;
            }
        }
        return true;
    }

    private static bool TryParsePciId(string text, out ushort value)
    {
        value = 0;
        string clean = text.Trim();
        bool ok;
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            ok = ushort.TryParse(clean[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
        else
            ok = ushort.TryParse(clean, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value)
                 || ushort.TryParse(clean, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
        return ok;
    }

    private ModRecipePreview PreviewCore(IFirmwareImage image)
    {
        if (image is not PhoenixLegacyImage || image.Family != FirmwareFamily.LegacyPhoenix)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Only applicable to Legacy PhoenixBIOS 4.0 laptop images (loaded image is {image.Family}).",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var hits = ScanHits(image);
        if (hits.Count == 0)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No ThinkPad (1802/1804) or HP (104) wireless whitelist patterns found in Phoenix BIOSCOD/ROMEXEC modules.",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            Summary = $"Detected {hits.Count} Phoenix wireless whitelist check(s) ({string.Join(", ", hits.Select(h => h.VendorFlavor).Distinct())}). Mode: {Mode}.",
            RiskLevel = SecuritySeverity.Warning,
        };

        var steps = new List<string>();
        int unpatchableInMode = 0;
        foreach (var h in hits)
        {
            if (Mode == PhoenixWhitelistPatchMode.TableEntrySwap)
            {
                if (h.TableEntryOffset >= 0)
                {
                    steps.Add(
                        $"[{h.ModuleNode.Name}] Swap PCI whitelist entry at +0x{h.TableEntryOffset:X}: " +
                        $"{h.FoundVendorId:X4}:{h.FoundDeviceId:X4} -> {ReplacementVendorId:X4}:{ReplacementDeviceId:X4}.");
                }
                else
                {
                    // QC F8: do not silently fall back to a branch patch in TableEntrySwap mode — report the hit.
                    unpatchableInMode++;
                }
            }
            else if (h.BranchOpcodeOffset >= 0)
            {
                steps.Add(
                    $"[{h.ModuleNode.Name}] Bypass {h.VendorFlavor} branch at +0x{h.BranchOpcodeOffset:X} " +
                    $"({BitConverter.ToString(h.OriginalBranchBytes)} -> {BitConverter.ToString(h.PatchedBranchBytes)}).");
            }
            else
            {
                unpatchableInMode++;
            }
        }

        bool nothingPatchable = steps.Count == 0;
        var final = new ModRecipePreview
        {
            IsApplicable = preview.IsApplicable && !nothingPatchable,
            Summary = nothingPatchable
                ? $"Detected {hits.Count} Phoenix wireless whitelist check(s) but none can be patched in mode {Mode} " +
                  $"(no {(Mode == PhoenixWhitelistPatchMode.TableEntrySwap ? "PCI VEN:DEV table entry" : "conditional branch")} found)."
                : preview.Summary,
            RiskLevel = preview.RiskLevel,
        };
        final.PlannedSteps.AddRange(steps);
        if (unpatchableInMode > 0)
        {
            final.Warnings.Add(
                $"{unpatchableInMode} whitelist hit(s) have no {(Mode == PhoenixWhitelistPatchMode.TableEntrySwap ? "PCI VEN:DEV whitelist table entry" : "patchable conditional branch")} " +
                $"for mode {Mode}; they are left untouched (use --param Mode={(Mode == PhoenixWhitelistPatchMode.TableEntrySwap ? nameof(PhoenixWhitelistPatchMode.BranchBypass) : nameof(PhoenixWhitelistPatchMode.TableEntrySwap))} to target them).");
        }

        final.Warnings.Add("Preserves exact uncompressed module size (Invariant #4). Always verify backup/SPI recovery path before flashing.");
        return final;
    }

    private ModRecipeResult BuildPlanCore(IFirmwareImage image)
    {
        if (image is not PhoenixLegacyImage || image.Family != FirmwareFamily.LegacyPhoenix)
            return new ModRecipeResult { Success = false, Error = $"Only applicable to Legacy PhoenixBIOS 4.0 laptop images (loaded image is {image.Family})." };

        var hits = ScanHits(image);
        if (hits.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No Phoenix wireless whitelist patterns found." };

        var plan = new FirmwarePatchPlan();
        int patchedCount = 0;
        int skippedNoTable = 0;

        foreach (var group in hits.GroupBy(h => h.ModuleNode))
        {
            var node = group.Key;
            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null) continue;

            byte[] modified = (byte[])payload.Clone();
            bool touched = false;

            foreach (var h in group)
            {
                if (Mode == PhoenixWhitelistPatchMode.TableEntrySwap)
                {
                    // QC F8: TableEntrySwap only swaps a real whitelist table entry; a hit without one is reported
                    // instead of silently falling back to a branch patch.
                    if (h.TableEntryOffset < 0)
                    {
                        skippedNoTable++;
                        continue;
                    }
                    BinaryPrimitives.WriteUInt16LittleEndian(modified.AsSpan(h.TableEntryOffset, 2), ReplacementVendorId);
                    BinaryPrimitives.WriteUInt16LittleEndian(modified.AsSpan(h.TableEntryOffset + 2, 2), ReplacementDeviceId);
                    touched = true;
                    patchedCount++;
                }
                else if (h.BranchOpcodeOffset >= 0 && h.PatchedBranchBytes.Length > 0)
                {
                    h.PatchedBranchBytes.CopyTo(modified.AsSpan(h.BranchOpcodeOffset));
                    touched = true;
                    patchedCount++;
                }
            }

            if (touched)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = node.Id,
                    Description = $"Patch Phoenix wireless whitelist in {node.Name} ({Mode}).",
                    PreviousBytes = payload,
                    NewBytes = modified,
                });
            }
        }

        if (patchedCount == 0)
        {
            string detail = skippedNoTable > 0
                ? $" ({skippedNoTable} hit(s) have no PCI VEN:DEV whitelist table entry for mode {Mode})"
                : "";
            return new ModRecipeResult { Success = false, Error = $"Whitelist hits found, but no patchable target matched mode '{Mode}'{detail}." };
        }

        var result = new ModRecipeResult
        {
            Success = true,
            Summary = $"Prepared Phoenix whitelist removal plan ({patchedCount} patch(es), mode={Mode}).",
            Plan = plan,
        };
        if (skippedNoTable > 0)
            result.Warnings.Add($"{skippedNoTable} whitelist hit(s) were left untouched: no PCI VEN:DEV whitelist table entry for mode {Mode}.");
        return result;
    }

    private static void DetectFlavor(ReadOnlySpan<byte> payload, out string? flavor, out int markerOffset)
    {
        int off = LegacyBinaryHelpers.IndexOfAscii(payload, "1802");
        if (off >= 0 && (LegacyBinaryHelpers.IndexOfAscii(payload, "Unauthorized") >= 0 || LegacyBinaryHelpers.IndexOfAscii(payload, "network") >= 0))
        {
            flavor = "ThinkPad 1802";
            markerOffset = off;
            return;
        }

        off = LegacyBinaryHelpers.IndexOfAscii(payload, "1804");
        if (off >= 0 && (LegacyBinaryHelpers.IndexOfAscii(payload, "Unauthorized") >= 0 || LegacyBinaryHelpers.IndexOfAscii(payload, "WAN") >= 0))
        {
            flavor = "ThinkPad 1804";
            markerOffset = off;
            return;
        }

        off = LegacyBinaryHelpers.IndexOfAscii(payload, "104-Unsupported");
        if (off < 0) off = LegacyBinaryHelpers.IndexOfAscii(payload, "Unsupported wireless");
        if (off >= 0)
        {
            flavor = "HP 104";
            markerOffset = off;
            return;
        }

        flavor = null;
        markerOffset = -1;
    }

    private static IEnumerable<FirmwareNode> Flatten(FirmwareNode root)
    {
        yield return root;
        foreach (var c in root.Children)
            foreach (var s in Flatten(c))
                yield return s;
    }
}
