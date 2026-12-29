using System.Text;
using System.Text.Json.Serialization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Core.Safety;

/// <summary>
/// Classification of a protection zone inside a full SPI/ROM image.
/// </summary>
public enum SafetyZoneKind
{
    /// <summary>Intel Flash Descriptor region / 4 KiB descriptor header.</summary>
    IntelFlashDescriptor = 0,
    /// <summary>Intel ME / CSME region.</summary>
    IntelMe = 1,
    /// <summary>Intel GbE (network firmware) region.</summary>
    IntelGbe = 2,
    /// <summary>Intel Platform Data region.</summary>
    IntelPlatformData = 3,
    /// <summary>Intel Embedded Controller region.</summary>
    IntelEmbeddedController = 4,
    /// <summary>AMD Embedded Firmware Structure header (0x55AA55AA).</summary>
    AmdEfsHeader = 5,
    /// <summary>AMD $PSP / $PL2 PSP directory table.</summary>
    AmdPspDirectory = 6,
    /// <summary>AMD $BHD / $BL2 BIOS directory table.</summary>
    AmdBiosDirectory = 7,
    /// <summary>UEFI firmware volume that holds the SEC / PEI core (the Boot Block).</summary>
    BootBlockFirmwareVolume = 8,
    /// <summary>UEFI NVRAM variable store / AMI NVAR / FTW data area.</summary>
    NvramData = 9,
    /// <summary>Fault-tolerant-write (FTW) working/spare block.</summary>
    FtwWorkingBlock = 10,
    /// <summary>Intel Boot Guard hashed IBB segment (__IBBS__).</summary>
    BootGuardHashedIbb = 11,
    /// <summary>Intel Boot Guard Key/Boot Policy Manifest or FIT table.</summary>
    BootGuardManifest = 12,
    /// <summary>AMD PSB-signed BIOS Reset Image ($BHD 0x62).</summary>
    PsbSignedImage = 13,
    /// <summary>Legacy BIOS BootBlock (reset vector / crisis recovery stub).</summary>
    LegacyBootBlock = 14,
    /// <summary>Other hardware-protected range from the security analyzer.</summary>
    FirmwareProtectedRange = 15,
    /// <summary>
    /// Non-core PEIM / module / defaults record living inside the Boot Block firmware volume (the FV also holds a
    /// SEC or PEI core file). Confirm-tier: it runs early, but it is not the immutable core — only the core files
    /// (and, on Boot Guard / AMD PSB images, the whole volume) are blocked.
    /// </summary>
    BootBlockModule = 16,
}

/// <summary>
/// Enforcement tier of a protection zone / hit.
/// </summary>
public enum SafetyEnforcement
{
    /// <summary>Edit allowed, noted only.</summary>
    Allow = 0,
    /// <summary>Edit requires explicit confirmation (--yes / GUI checkbox); flagged in the verdict.</summary>
    Confirm = 1,
    /// <summary>Edit is refused unless the explicit override (--allow-protected-regions) is supplied.</summary>
    Block = 2,
}

/// <summary>
/// Overall protected-region write-guard verdict.
/// </summary>
public enum SafetyGateVerdict
{
    Allow = 0,
    ConfirmRequired = 1,
    Blocked = 2,
}

/// <summary>
/// A byte range that must not be modified by an unsigned/ordinary edit.
/// </summary>
public sealed class SafetyZone
{
    public string Name { get; init; } = "";
    public SafetyZoneKind Kind { get; init; }
    public int Offset { get; init; }
    public int Length { get; init; }
    public SafetyEnforcement Enforcement { get; init; } = SafetyEnforcement.Block;
    public string Reason { get; init; } = "";
    /// <summary>Where the zone came from (IFD, AMD-EFS, SecurityReport, UEFI-FV, ...).</summary>
    public string Source { get; init; } = "";

    [JsonIgnore] public int EndOffset => Offset + Length;

    public bool Intersects(int offset, int length) =>
        length > 0 && offset < Offset + Length && offset + length > Offset;

    public int OverlapStart(int offset, int length) => Math.Max(Offset, offset);
    public int OverlapLength(int offset, int length) => Math.Min(Offset + Length, offset + length) - Math.Max(Offset, offset);
}

/// <summary>
/// Kind of a planned byte edit, used by the NVRAM/FTW tiering rule.
/// </summary>
public enum SafetyEditKind
{
    /// <summary>Plain raw byte overwrite.</summary>
    RawBytes = 0,
    /// <summary>Setup default / NVRAM default-record dual-sync write (UpdateSetupDefaults).</summary>
    SetupDefault = 1,
    /// <summary>FFS node insert/replace/delete (structural firmware volume edit).</summary>
    Structural = 2,
    /// <summary>Compressed/decoded section rebuild — the enclosing section / FFS file is rewritten.</summary>
    SectionRewrite = 3,
}

/// <summary>
/// One planned byte edit: a file offset, a length and a human label.
/// </summary>
public sealed class SafetyEdit
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public string Label { get; init; } = "";
    public SafetyEditKind Kind { get; init; } = SafetyEditKind.RawBytes;

    public SafetyEdit() { }

    public SafetyEdit(int offset, int length, string? label = null, SafetyEditKind kind = SafetyEditKind.RawBytes)
    {
        Offset = offset;
        Length = length;
        Label = label ?? "";
        Kind = kind;
    }

    [JsonIgnore] public int EndOffset => Offset + Length;
}

/// <summary>
/// A planned edit intersecting a protection zone.
/// </summary>
public sealed class SafetyGateHit
{
    public SafetyEdit Edit { get; init; } = new();
    public SafetyZone Zone { get; init; } = new();
    public int OverlapOffset { get; init; }
    public int OverlapLength { get; init; }
    public SafetyEnforcement EffectiveEnforcement { get; init; }

    public string Describe() =>
        $"{Zone.Name} @ 0x{Zone.Offset:X8}..0x{Zone.EndOffset:X8} hit by edit '{Edit.Label}' " +
        $"(edit 0x{Edit.Offset:X8}..0x{Edit.EndOffset:X8}, overlap 0x{OverlapOffset:X8}+0x{OverlapLength:X})";
}

/// <summary>
/// Result of evaluating a planned edit set against the protection zones of an image.
/// </summary>
public sealed class SafetyGateResult
{
    public IReadOnlyList<SafetyZone> Zones { get; init; } = Array.Empty<SafetyZone>();
    public IReadOnlyList<SafetyGateHit> Hits { get; init; } = Array.Empty<SafetyGateHit>();
    public int EditsEvaluated { get; init; }

    public IReadOnlyList<SafetyGateHit> BlockedHits => Hits.Where(h => h.EffectiveEnforcement == SafetyEnforcement.Block).ToList();
    public IReadOnlyList<SafetyGateHit> ConfirmHits => Hits.Where(h => h.EffectiveEnforcement == SafetyEnforcement.Confirm).ToList();

    public SafetyGateVerdict Verdict =>
        BlockedHits.Count > 0 ? SafetyGateVerdict.Blocked :
        ConfirmHits.Count > 0 ? SafetyGateVerdict.ConfirmRequired : SafetyGateVerdict.Allow;

    public bool IsBlocked => Verdict == SafetyGateVerdict.Blocked;
    [JsonIgnore] public bool IsClean => Verdict == SafetyGateVerdict.Allow;

    /// <summary>True when the edit set may be applied with the given override state.</summary>
    public bool IsAllowed(bool allowProtectedRegions) => Verdict != SafetyGateVerdict.Blocked || allowProtectedRegions;

    /// <summary>One-line verdict for check rows / logs.</summary>
    public string Summary
    {
        get
        {
            var v = Verdict;
            if (v == SafetyGateVerdict.Allow)
                return $"ALLOW — {EditsEvaluated} edit(s) evaluated against {Zones.Count} protection zone(s); no protected-region hits.";
            string names = string.Join("; ", Hits.Select(h => h.Zone.Name).Distinct().Take(4));
            string tail = Hits.Select(h => h.Zone.Name).Distinct().Count() > 4 ? " …" : "";
            return v == SafetyGateVerdict.Blocked
                ? $"BLOCKED — {BlockedHits.Count} edit hit(s) land in {BlockedHits.Select(h => h.Zone.Name).Distinct().Count()} protected zone(s): {names}{tail}. Pass --allow-protected-regions to override."
                : $"CONFIRM — {ConfirmHits.Count} edit hit(s) land in confirm-tier zone(s): {names}{tail}. Pass --yes to confirm.";
        }
    }

    /// <summary>Multi-line human verdict for dry-run / apply output.</summary>
    public string RenderText(string indent = "  ")
    {
        var sb = new StringBuilder();
        var v = Verdict;
        string badge = v switch
        {
            SafetyGateVerdict.Blocked => "BLOCKED",
            SafetyGateVerdict.ConfirmRequired => "CONFIRM REQUIRED",
            _ => "ALLOW",
        };
        sb.AppendLine($"{indent}Protected-region guard: {badge} ({EditsEvaluated} edit(s), {Zones.Count} zone(s), {Hits.Count} hit(s))");
        foreach (var h in Hits.OrderBy(h => h.OverlapOffset).ThenBy(h => h.Zone.Kind))
        {
            string tier = h.EffectiveEnforcement == SafetyEnforcement.Block ? "BLOCK  " : "CONFIRM";
            long zlo = h.Zone.Offset, zhi = h.Zone.EndOffset;
            sb.AppendLine($"{indent}  [{tier}] {h.Zone.Name} 0x{zlo:X8}..0x{zhi:X8} ({h.Zone.Length:N0} B)");
            sb.AppendLine($"{indent}          edit '{h.Edit.Label}' overlaps 0x{h.OverlapOffset:X8}..0x{h.OverlapOffset + h.OverlapLength:X8} ({h.OverlapLength} B) — {h.Zone.Reason}");
        }
        if (v == SafetyGateVerdict.Blocked)
            sb.AppendLine($"{indent}  Refused: these regions brick the board or break verified boot when edited without an override. Override with --allow-protected-regions.");
        else if (v == SafetyGateVerdict.ConfirmRequired)
            sb.AppendLine($"{indent}  Confirmation required: pass --yes after reviewing the checklist.");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Central protected-region write guard: builds the list of "do not touch" zones for an image
/// (Intel FD/ME/GbE/PDR/EC regions, AMD EFS/$PSP/$BHD directories, Boot Guard hashed IBB / manifests,
/// AMD PSB reset image, legacy boot block, plus engine-supplied BootBlock-FV / NVRAM / FTW zones)
/// and evaluates a planned set of byte edits against them (deny-by-default, explicit override).
/// </summary>
public static class BiosSafetyGate
{
    private static readonly Guid NvDataFvGuid = new("FFF12B8D-7696-4C8B-A985-2747075B4F50");

    /// <summary>
    /// True for the pre-UEFI (AMIBIOS6/8, Award, Phoenix) families. These images have no Intel Flash Descriptor:
    /// the descriptor signature scan false-positives on AMIBIOS8 code (QC2-004), so IFD zones are never built for
    /// a legacy-family image — even when <see cref="IntelFlashDescriptor.TryParse"/> claims a match.
    /// </summary>
    public static bool IsLegacyFamily(FirmwareFamily family) => family is FirmwareFamily.LegacyAmiBios6
        or FirmwareFamily.LegacyAmiBios8 or FirmwareFamily.LegacyAward
        or FirmwareFamily.LegacyPhoenixAward or FirmwareFamily.LegacyPhoenix;

    /// <summary>
    /// Builds the protection zones for an image payload. Parses the Intel Flash Descriptor and AMD EFS
    /// directly from <paramref name="payload"/> so callers only need the raw image, container and security report.
    /// Pass <paramref name="family"/> when it is known: legacy (AMIBIOS/Award/Phoenix) families never get IFD zones.
    /// </summary>
    public static List<SafetyZone> BuildZones(
        byte[] payload,
        ContainerInfo? container,
        SecurityReport? security,
        IEnumerable<SafetyZone>? extraZones = null,
        FirmwareFamily family = FirmwareFamily.Unknown)
    {
        var zones = new List<SafetyZone>();
        var seen = new HashSet<(int Offset, int Length, SafetyZoneKind Kind)>();
        int imageLen = payload?.Length ?? 0;
        bool legacyFamily = IsLegacyFamily(family);

        void Add(SafetyZone z)
        {
            if (z == null || z.Length <= 0 || z.Offset < 0) return;
            int off = z.Offset;
            int len = z.Length;
            if (imageLen > 0)
            {
                if (off >= imageLen) return;
                len = Math.Min(len, imageLen - off);
            }
            if (len <= 0) return;
            if (!seen.Add((off, len, z.Kind))) return;
            zones.Add(new SafetyZone
            {
                Name = z.Name,
                Kind = z.Kind,
                Offset = off,
                Length = len,
                Enforcement = z.Enforcement,
                Reason = z.Reason,
                Source = z.Source,
            });
        }

        // ---- Intel Flash Descriptor regions (FD / ME / GbE / PDR / EC) ----
        // Legacy-family images (AMIBIOS6/8, Award, Phoenix) have no descriptor: never build IFD zones for them
        // (QC2-004: the signature scan false-positives on AMIBIOS8 and blocked every legacy pack).
        if (!legacyFamily && payload != null && payload.Length >= 0x40 && IntelFlashDescriptor.TryParse(payload, out var ifd) && ifd != null)
        {
            int fdBase = Math.Max(0, ifd.SignatureOffset - 0x10);
            Add(new SafetyZone
            {
                Name = "Intel Flash Descriptor header (4 KiB)",
                Kind = SafetyZoneKind.IntelFlashDescriptor,
                Offset = fdBase,
                Length = 0x1000,
                Enforcement = SafetyEnforcement.Block,
                Source = "IFD",
                Reason = "A malformed descriptor is a no-POST brick (the PCH cannot locate the BIOS region) and is not covered by a checksum.",
            });

            foreach (var r in ifd.ToFlashRegions())
            {
                SafetyZoneKind? kind = r.Kind switch
                {
                    FlashRegionKind.FlashDescriptor => SafetyZoneKind.IntelFlashDescriptor,
                    FlashRegionKind.IntelMe => SafetyZoneKind.IntelMe,
                    FlashRegionKind.Gbe => SafetyZoneKind.IntelGbe,
                    FlashRegionKind.PlatformData => SafetyZoneKind.IntelPlatformData,
                    FlashRegionKind.EmbeddedController => SafetyZoneKind.IntelEmbeddedController,
                    _ => null,
                };
                if (kind == null) continue;
                Add(new SafetyZone
                {
                    Name = r.Name,
                    Kind = kind.Value,
                    Offset = r.Offset,
                    Length = r.Length,
                    Enforcement = SafetyEnforcement.Block,
                    Source = "IFD",
                    Reason = kind switch
                    {
                        SafetyZoneKind.IntelFlashDescriptor => "Intel Flash Descriptor region — descriptor edits only take effect via an external programmer or HDA_SDO pinmod and a bad FLREG map bricks POST.",
                        SafetyZoneKind.IntelMe => "Intel ME/CSME region — never write a B0/update image over a region; ME re-configuration changes hashes stored elsewhere and fails verified boot.",
                        SafetyZoneKind.IntelGbe => "Intel GbE region — holds MAC/VPD; corruption loses LAN configuration and can break vendor flash tools.",
                        SafetyZoneKind.IntelPlatformData => "Intel Platform Data region — platform-specific VPD/PTT; corruption breaks platform configuration.",
                        _ => "Intel Embedded Controller region — EC firmware corruption prevents the board from powering up.",
                    },
                });
            }
        }

        // ---- AMD EFS / $PSP / $BHD directories ----
        if (payload != null && payload.Length >= 0x40 && AmdEfsParser.TryParse(payload, out var efs) && efs != null)
        {
            foreach (var r in efs.ToFlashRegions(payload.Length))
            {
                SafetyZoneKind? kind = r.Kind switch
                {
                    FlashRegionKind.AmdEfs => SafetyZoneKind.AmdEfsHeader,
                    FlashRegionKind.AmdPspDirectory => SafetyZoneKind.AmdPspDirectory,
                    FlashRegionKind.AmdBiosDirectory => SafetyZoneKind.AmdBiosDirectory,
                    _ => null,
                };
                if (kind == null) continue;
                Add(new SafetyZone
                {
                    Name = r.Name,
                    Kind = kind.Value,
                    Offset = r.Offset,
                    Length = r.Length,
                    Enforcement = SafetyEnforcement.Block,
                    Source = "AMD-EFS",
                    Reason = kind switch
                    {
                        SafetyZoneKind.AmdEfsHeader => "AMD Embedded Firmware Structure header — the PSP reads this at power-on to locate every directory; corruption stops the board before x86 starts.",
                        SafetyZoneKind.AmdPspDirectory => "AMD $PSP / $PL2 PSP directory — Fletcher-32 protected; PSP bootloader/keys/signature directory; a bad entry or checksum halts the PSP boot path.",
                        _ => "AMD $BHD / $BL2 BIOS directory — enumerates the BIOS Reset Image (0x62), APCB and microcode; corruption breaks the reset-image handoff on PSB-fused CPUs.",
                    },
                });
            }
        }

        // ---- Security analyzer protected ranges (Boot Guard IBB/manifests, AMD PSB reset image, legacy boot block, FIT, ACM) ----
        if (security != null)
        {
            foreach (var pr in security.ProtectedRanges)
            {
                if (pr == null || pr.Length <= 0 || pr.Offset < 0) continue;
                var enforcement = pr.Severity switch
                {
                    SecuritySeverity.CriticalBrickRisk => SafetyEnforcement.Block,
                    SecuritySeverity.Danger => SafetyEnforcement.Block,
                    SecuritySeverity.Warning => SafetyEnforcement.Confirm,
                    _ => SafetyEnforcement.Allow,
                };
                if (enforcement == SafetyEnforcement.Allow) continue;

                int prOffset = pr.Offset;
                int prLength = pr.Length;
                string prName = pr.Name ?? "";
                // Align the legacy boot-block guard zone with the legacy engine's own boot-block extent: the
                // AMIBIOS8 engine treats the top 128 KB as the boot block when an AMIEBBLK container is present
                // (LegacyRebuildInvariants rejects any change there without AllowProtectedRangeOverride), while the
                // detector's region annotation is only the top 64 KB. A guard zone smaller than the engine's range
                // let `--force` alone open a boot-block write that `--allow-protected-regions` could not.
                if (legacyFamily && payload != null && payload.Length >= 0x20000 &&
                    ClassifyProtectedRange(pr) == SafetyZoneKind.LegacyBootBlock)
                {
                    var range = LegacyBootBlockRange(payload);
                    prOffset = range.Offset;
                    prLength = range.Length;
                    prName = $"Legacy BootBlock ({range.Length / 1024} KB)";
                }

                Add(new SafetyZone
                {
                    Name = prName,
                    Kind = ClassifyProtectedRange(pr),
                    Offset = prOffset,
                    Length = prLength,
                    Enforcement = enforcement,
                    Source = "SecurityReport",
                    Reason = string.IsNullOrWhiteSpace(pr.Reason) ? "Hardware-verified / immutable range reported by the security analyzer." : pr.Reason,
                });
            }
        }

        // ---- Engine-supplied structural zones (BootBlock FV, NVRAM, FTW) ----
        if (extraZones != null)
        {
            foreach (var z in extraZones) Add(z);
        }

        return zones.OrderBy(z => z.Offset).ThenBy(z => z.Kind).ToList();
    }

    /// <summary>
    /// Legacy (AMIBIOS8/Award/Phoenix) boot-block extent: the top 128 KB when an AMIEBBLK container is present in
    /// that window, otherwise the top 64 KB (mirrors the legacy engine's DetectBootBlockAndHoles rule).
    /// </summary>
    public static (int Offset, int Length) LegacyBootBlockRange(byte[] payload)
    {
        int len = payload.Length;
        int bbSize = len >= 0x40000 && payload.AsSpan(len - 0x20000, 0x20000).IndexOf("AMIEBBLK"u8) >= 0
            ? 0x20000
            : Math.Min(0x10000, len / 4);
        if (bbSize < 0x4000 && len >= 0x10000) bbSize = 0x4000;
        return (len - bbSize, bbSize);
    }

    private static SafetyZoneKind ClassifyProtectedRange(ProtectedRange pr)
    {
        string n = pr.Name ?? "";
        if (n.Contains("IBB", StringComparison.OrdinalIgnoreCase) || n.Contains("Hashed", StringComparison.OrdinalIgnoreCase))
            return SafetyZoneKind.BootGuardHashedIbb;
        if (n.Contains("Boot Guard", StringComparison.OrdinalIgnoreCase) || n.Contains("FIT", StringComparison.OrdinalIgnoreCase)
            || n.Contains("ACM", StringComparison.OrdinalIgnoreCase) || n.Contains("Manifest", StringComparison.OrdinalIgnoreCase))
            return SafetyZoneKind.BootGuardManifest;
        if (n.Contains("PSB", StringComparison.OrdinalIgnoreCase) || n.Contains("Reset Image", StringComparison.OrdinalIgnoreCase))
            return SafetyZoneKind.PsbSignedImage;
        if (n.Contains("BootBlock", StringComparison.OrdinalIgnoreCase) || n.Contains("Boot Block", StringComparison.OrdinalIgnoreCase))
            return SafetyZoneKind.LegacyBootBlock;
        return SafetyZoneKind.FirmwareProtectedRange;
    }

    /// <summary>
    /// Evaluates a planned edit set against an image, building the zones on the fly.
    /// </summary>
    public static SafetyGateResult Evaluate(
        byte[] payload,
        ContainerInfo? container,
        SecurityReport? security,
        IReadOnlyList<SafetyEdit> edits,
        IEnumerable<SafetyZone>? extraZones = null,
        FirmwareFamily family = FirmwareFamily.Unknown) =>
        EvaluateZones(BuildZones(payload, container, security, extraZones, family), edits);

    /// <summary>
    /// Evaluates a planned edit set against pre-built zones. Deny-by-default:
    /// any Block zone hit makes the verdict Blocked; Confirm zones / confirm-tier edits make it ConfirmRequired.
    /// </summary>
    public static SafetyGateResult EvaluateZones(IReadOnlyList<SafetyZone> zones, IReadOnlyList<SafetyEdit> edits)
    {
        var hits = new List<SafetyGateHit>();
        if (edits != null && zones != null)
        {
            foreach (var e in edits)
            {
                if (e == null || e.Length <= 0 || e.Offset < 0) continue;
                foreach (var z in zones)
                {
                    if (!z.Intersects(e.Offset, e.Length)) continue;
                    var eff = EffectiveEnforcement(z, e);
                    if (eff == SafetyEnforcement.Allow) continue;
                    hits.Add(new SafetyGateHit
                    {
                        Edit = e,
                        Zone = z,
                        OverlapOffset = z.OverlapStart(e.Offset, e.Length),
                        OverlapLength = z.OverlapLength(e.Offset, e.Length),
                        EffectiveEnforcement = eff,
                    });
                }
            }
        }

        return new SafetyGateResult
        {
            Zones = zones ?? Array.Empty<SafetyZone>(),
            Hits = hits.OrderBy(h => h.OverlapOffset).ThenBy(h => h.Zone.Kind).ToList(),
            EditsEvaluated = edits?.Count ?? 0,
        };
    }

    /// <summary>
    /// NVRAM/FTW tiering: a Setup-default dual-sync write (UpdateSetupDefaults) is confirm-tier (it is how every
    /// recipe persists defaults); any other write into the NVRAM/FTW area is a hard block.
    /// </summary>
    public static SafetyEnforcement EffectiveEnforcement(SafetyZone zone, SafetyEdit edit)
    {
        if (zone.Kind is SafetyZoneKind.NvramData or SafetyZoneKind.FtwWorkingBlock)
            return edit.Kind == SafetyEditKind.SetupDefault ? SafetyEnforcement.Confirm : SafetyEnforcement.Block;
        return zone.Enforcement;
    }

    /// <summary>
    /// Maps a <see cref="FirmwarePatchPlan"/> to the ROM byte ranges it intends to change, without engine-specific
    /// structure knowledge (used for legacy engines; the UEFI engine provides a section/file-aware mapper).
    /// </summary>
    public static List<SafetyEdit> EditsFromPlan(FirmwarePatchPlan plan) => EditsFromPlan(plan, null);

    /// <summary>
    /// Maps a <see cref="FirmwarePatchPlan"/> to the ROM byte ranges it intends to change. When <paramref name="image"/>
    /// is supplied, a legacy-engine pattern patch (<see cref="PatchOperationKind.ReplaceNode"/> carrying a
    /// <see cref="PatchOperation.TargetNodeId"/> and the before/after module payload) is anchored on the module's
    /// ROM slot from the image tree and classified as a byte-level edit — it is a 1–4 byte pattern rewrite, not a
    /// firmware-volume structure change (QC2-004 / QC2-014). Without an image, the exact changed runs of the module
    /// payload are reported instead of the whole blob.
    /// </summary>
    public static List<SafetyEdit> EditsFromPlan(FirmwarePatchPlan plan, IFirmwareImage? image)
    {
        var edits = new List<SafetyEdit>();
        if (plan == null) return edits;
        foreach (var op in plan.Operations)
        {
            bool setupDefault = op.Kind == PatchOperationKind.UpdateSetupDefaults;
            if (op.TargetSectionOffset >= 0)
            {
                int len = Math.Max(1, Math.Max(op.NewBytes.Length, op.PreviousBytes.Length));
                edits.Add(new SafetyEdit(op.TargetSectionOffset, len, op.Description,
                    setupDefault ? SafetyEditKind.SetupDefault : SafetyEditKind.SectionRewrite));
                continue;
            }
            switch (op.Kind)
            {
                case PatchOperationKind.OverwriteBytes:
                case PatchOperationKind.UpdateSetupDefaults:
                    AddDiffEdits(edits, op.Offset, op.PreviousBytes, op.NewBytes, op.Description,
                        setupDefault ? SafetyEditKind.SetupDefault : SafetyEditKind.RawBytes);
                    break;
                case PatchOperationKind.SpliceRegion:
                    edits.Add(new SafetyEdit(op.Offset, Math.Max(1, Math.Max(op.NewBytes.Length, op.PreviousBytes.Length)), op.Description, SafetyEditKind.RawBytes));
                    break;
                case PatchOperationKind.ReplaceSectionContent:
                    edits.Add(new SafetyEdit(op.Offset, Math.Max(1, op.NewBytes.Length), op.Description, SafetyEditKind.SectionRewrite));
                    break;
                case PatchOperationKind.ReplaceNode when !string.IsNullOrEmpty(op.TargetNodeId):
                {
                    // Legacy module pattern patch (AMIBIOS/Award/Phoenix): payload rewrite inside one module, no
                    // FFS node insert/replace/delete. Anchor on the module's ROM slot when it resolves; otherwise
                    // report the exact diff runs of the module buffer (module-relative, small) — never the blob.
                    var node = image != null ? FindNode(image.RootNode, op.TargetNodeId!) : null;
                    if (node != null && node.Offset >= 0 && node.Length > 0)
                        edits.Add(new SafetyEdit(node.Offset, node.Length, op.Description, SafetyEditKind.RawBytes));
                    else
                        AddDiffEdits(edits, op.Offset, op.PreviousBytes, op.NewBytes, op.Description, SafetyEditKind.RawBytes);
                    break;
                }
                default:
                    edits.Add(new SafetyEdit(op.Offset, Math.Max(1, Math.Max(op.NewBytes.Length, op.PreviousBytes.Length)), op.Description, SafetyEditKind.Structural));
                    break;
            }
        }
        return edits;
    }

    private static FirmwareNode? FindNode(FirmwareNode? node, string id)
    {
        if (node == null) return null;
        if (string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase)) return node;
        foreach (var c in node.Children)
        {
            var hit = FindNode(c, id);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>
    /// Emits one <see cref="SafetyEdit"/> per changed run between <paramref name="prev"/> and <paramref name="next"/>
    /// (exact byte precision) or one range covering the whole write when the byte lengths differ / previous bytes are absent.
    /// </summary>
    public static void AddDiffEdits(List<SafetyEdit> edits, int offset, byte[]? prev, byte[]? next, string? label, SafetyEditKind kind)
    {
        if (edits == null || next == null || next.Length == 0) return;
        if (prev != null && prev.Length == next.Length && prev.Length > 0)
        {
            int i = 0;
            while (i < next.Length)
            {
                if (prev[i] == next[i]) { i++; continue; }
                int start = i;
                while (i < next.Length && prev[i] != next[i]) i++;
                edits.Add(new SafetyEdit(offset + start, i - start, label, kind));
            }
            return;
        }
        edits.Add(new SafetyEdit(offset, Math.Max(next.Length, prev?.Length ?? 0), label, kind));
    }

    /// <summary>Truncates a hex preview of <paramref name="data"/> for stray-change reports.</summary>
    internal static string HexPreview(byte[] data, int offset, int length, int max = 16)
    {
        if (data == null || offset < 0 || offset >= data.Length || length <= 0) return "";
        int n = Math.Min(Math.Min(length, max), data.Length - offset);
        return Convert.ToHexString(data.AsSpan(offset, n));
    }
}

/// <summary>
/// Risk-confirmation gate: maps declared recipe/pack risk, board security state (Boot Guard / PSB / BIOS Guard),
/// default-rewrite plans, structural edits and confirm-tier guard hits to a "requires --yes" decision plus a
/// pre-flash checklist.
/// </summary>
public sealed class RiskConfirmation
{
    public bool Required => Reasons.Count > 0;
    public List<string> Reasons { get; } = new();
    public List<string> Checklist { get; } = new();

    public string RenderText(string indent = "  ")
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{indent}Risk confirmation: REQUIRED (pass --yes to confirm)");
        foreach (var r in Reasons) sb.AppendLine($"{indent}  - {r}");
        if (Checklist.Count > 0)
        {
            sb.AppendLine($"{indent}Checklist before flashing:");
            foreach (var c in Checklist) sb.AppendLine($"{indent}  [ ] {c}");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Pure policy evaluation for the risk-confirmation gate.
/// </summary>
public static class BiosRiskPolicy
{
    /// <summary>
    /// True when an operation changes firmware-volume structure: FFS file insert/delete, an FFS file replace
    /// (no <see cref="PatchOperation.TargetNodeId"/>), a section content rebuild or a microcode swap.
    /// A legacy-engine pattern patch is a <see cref="PatchOperationKind.ReplaceNode"/> that carries a
    /// <see cref="PatchOperation.TargetNodeId"/> plus the before/after module payload — that is a byte-level
    /// pattern rewrite inside one module, not a structural FV edit, so it must not trigger the structural
    /// confirmation reason (QC2-014).
    /// </summary>
    public static bool IsStructuralOperation(PatchOperation op) => op.Kind switch
    {
        PatchOperationKind.InsertNode or PatchOperationKind.DeleteNode or PatchOperationKind.UpdateMicrocode => true,
        PatchOperationKind.ReplaceNode => string.IsNullOrEmpty(op.TargetNodeId),
        PatchOperationKind.ReplaceSectionContent => true,
        _ => false,
    };

    public static RiskConfirmation Evaluate(
        SecurityReport? security,
        SecuritySeverity declaredRisk,
        FirmwarePatchPlan? plan,
        SafetyGateResult? guard,
        WrapperKind wrapperKind = WrapperKind.None,
        bool isPack = false)
    {
        var rc = new RiskConfirmation();

        // 1. Declared risk level (packs: Danger/CriticalBrickRisk are high-risk; recipes use Info/Warning unless they
        //    declare higher). "High" in this codebase's 4-level scale is Danger.
        if (declaredRisk >= SecuritySeverity.Danger)
            rc.Reasons.Add($"declared risk is {declaredRisk} ({(isPack ? "patch pack" : "recipe")} marks this as a high-risk modification)");

        // 2. Board security state: Boot Guard / BIOS Guard / AMD PSB.
        if (security != null)
        {
            bool bg = security.BootGuard.Profile is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured
                or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured
                or BootGuardProfile.UnknownConfigured or BootGuardProfile.Provisioned;
            if (bg && !security.BootGuard.KeyManifestPlaceholder && !security.BootGuard.BootPolicyManifestPlaceholder)
                rc.Reasons.Add($"Intel Boot Guard is provisioned on this image ({security.BootGuard.Profile}) — a hashed-IBB mismatch halts boot in hardware");
            if (security.AmdPsbSigned)
                rc.Reasons.Add("AMD PSB signing present ($PSP 0x05+0x07) — a PSB-fused CPU verifies the BIOS Reset Image");
            if (security.IntelBiosGuardPresent)
                rc.Reasons.Add("Intel BIOS Guard markers present — unsigned SPI writes are blocked on this platform");
            if (security.HasBrickRisk && rc.Reasons.Count == 0)
                rc.Reasons.Add($"security report flags brick risk ({security.HighestSeverity})");
        }

        // 3. Plan shape: default-rewrite or structural FV edits.
        if (plan != null && plan.Operations.Count > 0)
        {
            bool setupDefaults = plan.Operations.Any(o => o.Kind == PatchOperationKind.UpdateSetupDefaults);
            if (setupDefaults)
                rc.Reasons.Add("default-rewrite: rewrites Setup defaults (Setup varstore / AMI SetupData / NVRAM default records)");

            bool structural = plan.Operations.Any(IsStructuralOperation);
            if (structural)
                rc.Reasons.Add("touches firmware-volume structures outside Setup varstore data (module/section insert, replace, delete or microcode swap)");
        }

        // 4. Confirm-tier guard hits (NVRAM/FTW dual-sync, non-critical protected ranges).
        if (guard != null && guard.ConfirmHits.Count > 0 && !rc.Reasons.Any(r => r.StartsWith("confirm-tier", StringComparison.OrdinalIgnoreCase)))
        {
            string names = string.Join("; ", guard.ConfirmHits.Select(h => h.Zone.Name).Distinct().Take(3));
            rc.Reasons.Add($"confirm-tier protected-region hits: {names}{(guard.ConfirmHits.Count > 3 ? " …" : "")}");
        }

        // Checklist (always populated so callers can show guidance when confirmation is required).
        rc.Checklist.Add("A full SPI dump of the current flash is saved and its SHA-256 recorded (see backup path printed before write).");
        rc.Checklist.Add("The ROM is the exact board model + BIOS version this mod was verified on (fingerprint/ExpectedHits gate passed).");
        rc.Checklist.Add("A recovery path is confirmed: USB FlashBack / Q-Flash Plus / external SPI programmer (CH341A clip) or dual-BIOS.");

        if (security != null)
        {
            if (security.BootGuard.Profile is BootGuardProfile.Provisioned or BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured
                or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured or BootGuardProfile.UnknownConfigured)
                rc.Checklist.Add("Do NOT modify Boot Guard hashed IBB segments, manifests or ACM — hardware hash fail halts even with an external programmer.");
            if (security.AmdPsbSigned)
                rc.Checklist.Add("Check PSB_STATUS (SMN 0x10994 bit 24 / rdmsr 0xC00110A2) before flashing a PSB-fused CPU.");
            if (security.IntelBiosGuardPresent)
                rc.Checklist.Add("BIOS Guard blocks unsigned flash updates — external programmer only (and only if Boot Guard is absent).");
        }

        if (wrapperKind == WrapperKind.AsusCap)
            rc.Checklist.Add("ASUS .CAP: flash with USB BIOS FlashBack (FAT32 USB, <MODEL>.CAP); EZ Flash rejects unsigned capsules — the capsule signature is invalid after modification.");

        return rc;
    }
}
