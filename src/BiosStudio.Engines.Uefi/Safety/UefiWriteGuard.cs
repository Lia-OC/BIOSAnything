using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Safety;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Safety;

/// <summary>
/// UEFI-specific half of the BIOS safety layer:
/// <list type="bullet">
/// <item>structural protection zones (BootBlock FV = volume holding SEC/PEI core, NVRAM stores, FTW blocks),</item>
/// <item>plan → ROM byte-range mapping (enclosing FFS file for compressed/decoded section rebuilds, exact diff runs for raw writes),</item>
/// <item>post-write checksum self-checks (FFS header/data checksums, FV header checksum, pad-file invariance, inner-FV checks).</item>
/// </list>
/// </summary>
public static class UefiWriteGuard
{
    public static readonly Guid AmiNvramStoreGuid = new("CEF5B9A3-476D-497F-9FDC-E98143E0422C");
    public static readonly Guid AmiNvramBackupGuid = new("00504624-8A59-4EEB-BD0F-6B36E96128E0");
    public static readonly Guid EfiVarStoreGuid = new("DDCF3616-3275-4164-98B6-FE85707FFE7D");
    public static readonly Guid EfiAuthVarStoreGuid = new("AAF32C78-947B-439A-A180-2E144EC37792");
    public static readonly Guid NvDataFvGuid = new("FFF12B8D-7696-4C8B-A985-2747075B4F50");

    private static readonly HashSet<Guid> NvramStoreGuids = new()
    {
        AmiNvramStoreGuid, AmiNvramBackupGuid, EfiVarStoreGuid, EfiAuthVarStoreGuid,
    };

    // ---------------------------------------------------------------------------------------------
    // Protection zones
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// True when the image carries a hardware root of trust that verifies the boot block at power-on: Intel Boot
    /// Guard with real (non-placeholder) key/boot-policy manifests, or AMD PSB signing ($PSP 0x05+0x07). On those
    /// images the WHOLE Boot Block firmware volume is hashed/verified, so every byte of it is a hard block.
    /// Without one (Boot Guard NotPresent / Disabled / MeasuredOnly, no PSB) only the SEC/PEI core files are
    /// immutable; other PEIMs and defaults records inside the same volume are confirm-tier (QC2-002).
    /// </summary>
    public static bool HasHardwareRootOfTrust(SecurityReport? security)
    {
        if (security == null) return false;
        bool bootGuardProvisioned = security.BootGuard.Profile is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured
            or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured
            or BootGuardProfile.UnknownConfigured or BootGuardProfile.Provisioned;
        if (bootGuardProvisioned && !security.BootGuard.KeyManifestPlaceholder && !security.BootGuard.BootPolicyManifestPlaceholder)
            return true;
        return security.AmdPsbSigned;
    }

    /// <summary>
    /// Structural zones derived from the walked UEFI volumes:
    /// <list type="bullet">
    /// <item>Boot Block firmware volume (holds an FFS file of type SECURITY_CORE 0x03 or PEI_CORE 0x04):
    ///   <list type="bullet">
    ///   <item>with Boot Guard / AMD PSB provisioned → the WHOLE volume is Block (hashed/verified at power-on);</item>
    ///   <item>otherwise → only the SEC/PEI **core files** are Block; every other PEIM / module / defaults record
    ///         in that volume is a Confirm-tier <see cref="SafetyZoneKind.BootBlockModule"/> zone (editing a PEIM in
    ///         the PEI FV is an ordinary, intended edit — e.g. FSP and Setup-default records live there — it is not
    ///         a boot-block brick) (QC2-002).</item>
    ///   </list>
    /// </item>
    /// <item>NVRAM stores / NV-data FV, and FTW working/spare files.</item>
    /// </list>
    /// </summary>
    public static List<SafetyZone> BuildStructuralZones(UefiFirmwareImage image)
    {
        var zones = new List<SafetyZone>();
        if (image == null) return zones;

        var vols = image.Walker?.Vols;
        if (vols == null) return zones;

        bool hardwareRootOfTrust = HasHardwareRootOfTrust(image.Security);

        foreach (var vol in vols)
        {
            if (vol.Off < 0 || vol.Off >= image.RawBytes.Length) continue;
            int volLen = (int)Math.Min(vol.FvLen == 0 ? (uint)(image.RawBytes.Length - vol.Off) : vol.FvLen, (long)(image.RawBytes.Length - vol.Off));
            if (volLen <= 0) continue;

            var coreFiles = vol.Files.Where(f => f.FileType is 0x03 or 0x04).ToList();
            if (coreFiles.Count > 0)
            {
                if (hardwareRootOfTrust)
                {
                    zones.Add(new SafetyZone
                    {
                        Name = $"BootBlock FV @0x{vol.Off:X8}",
                        Kind = SafetyZoneKind.BootBlockFirmwareVolume,
                        Offset = vol.Off,
                        Length = volLen,
                        Enforcement = SafetyEnforcement.Block,
                        Source = "UEFI-FV",
                        Reason = "Firmware volume contains an SEC/PEI core file (FFS type 0x03/0x04) AND this image has a hardware root of trust (Boot Guard / AMD PSB) — the whole volume is verified at power-on: an edit here bricks the board or halts verified boot with no software recovery.",
                    });
                }
                else
                {
                    foreach (var cf in coreFiles)
                    {
                        if (cf.Off < 0 || cf.Size == 0 || cf.Off + (long)cf.Size > image.RawBytes.Length) continue;
                        zones.Add(new SafetyZone
                        {
                            Name = $"BootBlock FV @0x{vol.Off:X8} {UefiGuids.FileTypeName(cf.FileType)} core file @0x{cf.Off:X8}",
                            Kind = SafetyZoneKind.BootBlockFirmwareVolume,
                            Offset = cf.Off,
                            Length = (int)cf.Size,
                            Enforcement = SafetyEnforcement.Block,
                            Source = "UEFI-FV",
                            Reason = "SEC/PEI core file (FFS type 0x03/0x04) of the Boot Block volume — it runs before any recovery or verification and an edit here bricks the board with no software recovery.",
                        });
                    }

                    foreach (var f in vol.Files)
                    {
                        if (f.FileType is 0x03 or 0x04 or 0xF0 or 0xFE) continue; // cores are Block above; pads checked by the pad guard
                        if (f.Off < 0 || f.Size == 0 || f.Off + (long)f.Size > image.RawBytes.Length) continue;
                        string uiName = f.UiName ?? "";
                        string label = string.IsNullOrEmpty(uiName) ? f.Guid[..8] : uiName;
                        zones.Add(new SafetyZone
                        {
                            Name = $"BootBlock FV @0x{vol.Off:X8} non-core module '{label}' @0x{f.Off:X8}",
                            Kind = SafetyZoneKind.BootBlockModule,
                            Offset = f.Off,
                            Length = (int)f.Size,
                            Enforcement = SafetyEnforcement.Confirm,
                            Source = "UEFI-FV",
                            Reason = "Non-core PEIM/module inside the Boot Block firmware volume (no Boot Guard / PSB on this image) — it runs early (PEI) so an edit needs confirmation, but only the SEC/PEI core files are refused; FSP PEIMs and Setup-default records in the PEI volume are ordinary edit targets.",
                        });
                    }
                }
            }

            bool isNvDataFv = vol.ParsedFsGuid == NvDataFvGuid;
            if (isNvDataFv && vol.Vend > vol.BodyOff)
            {
                zones.Add(new SafetyZone
                {
                    Name = $"NVRAM data FV @0x{vol.Off:X8}",
                    Kind = SafetyZoneKind.NvramData,
                    Offset = vol.BodyOff,
                    Length = vol.Vend - vol.BodyOff,
                    Enforcement = SafetyEnforcement.Block,
                    Source = "UEFI-FV",
                    Reason = "NVRAM data volume (FS GUID FFF12B8D) holds the live variable store and FTW blocks; only Setup-default dual-sync record writes are tolerated (confirm-tier).",
                });
            }

            foreach (var f in vol.Files)
            {
                if (f.FileType is 0xF0 or 0xFE) continue; // pad files checked by the pad-invariance guard
                if (f.Off < 0 || f.Size == 0 || f.Off + (long)f.Size > image.RawBytes.Length) continue;

                string uiName = f.UiName ?? "";
                bool looksFtw = uiName.Contains("FTW", StringComparison.OrdinalIgnoreCase)
                    || uiName.Contains("FaultTolerant", StringComparison.OrdinalIgnoreCase);

                if (looksFtw)
                {
                    zones.Add(new SafetyZone
                    {
                        Name = $"FTW block '{uiName}' @0x{f.Off:X8}",
                        Kind = SafetyZoneKind.FtwWorkingBlock,
                        Offset = f.Off,
                        Length = (int)f.Size,
                        Enforcement = SafetyEnforcement.Block,
                        Source = "UEFI-FFS",
                        Reason = "Fault-tolerant-write working/spare block — a raw write breaks variable-store write replay and can leave NVRAM unrecoverable.",
                    });
                }
                else if (NvramStoreGuids.Contains(f.ParsedGuid))
                {
                    zones.Add(new SafetyZone
                    {
                        Name = $"NVRAM store {f.Guid[..8]} @0x{f.Off:X8}",
                        Kind = SafetyZoneKind.NvramData,
                        Offset = f.Off,
                        Length = (int)f.Size,
                        Enforcement = SafetyEnforcement.Block,
                        Source = "UEFI-FFS",
                        Reason = "NVRAM variable store / AMI NVAR FFS file — raw writes into the live store break authenticated variable state; Setup-default dual-sync record writes are confirm-tier.",
                    });
                }
            }
        }

        return zones;
    }

    /// <summary>All protection zones for a UEFI image: IFD/EFS/security ranges plus structural BootBlock/NVRAM/FTW zones.</summary>
    public static List<SafetyZone> BuildZones(UefiFirmwareImage image) =>
        BiosSafetyGate.BuildZones(image.RawBytes, image.Container, image.Security, BuildStructuralZones(image), image.Family);

    // ---------------------------------------------------------------------------------------------
    // Plan → intended ROM byte ranges
    // ---------------------------------------------------------------------------------------------

    /// <summary>Resolution of a <see cref="PatchOperation.TargetSectionOffset"/> to the ROM range the rebuild can touch.</summary>
    private sealed class TargetEnvelope
    {
        public int Offset { get; init; }
        public int Length { get; init; }
        public bool Nested { get; init; }
        public bool Unresolved { get; init; }
        public string Detail { get; init; } = "";
    }

    /// <summary>
    /// Maps a <see cref="FirmwarePatchPlan"/> to intended ROM byte ranges. Raw writes use the exact diff runs between
    /// PreviousBytes/NewBytes; decoded-section writes resolve <see cref="PatchOperation.TargetSectionOffset"/> to the
    /// enclosing FFS file of the section that is really rebuilt (compression re-encodes the whole section, so the FFS
    /// file is the honest envelope); structural node ops map to their target range.
    /// </summary>
    public static List<SafetyEdit> EditsFromPlan(UefiFirmwareImage image, FirmwarePatchPlan plan) =>
        EditsFromPlan(image, plan, out _);

    /// <summary>
    /// Same as <see cref="EditsFromPlan(UefiFirmwareImage, FirmwarePatchPlan)"/> and reports the section targets that
    /// could not be mapped to any ROM range (<paramref name="unresolved"/>). An unresolved target gets a conservative
    /// whole-image envelope (so the guard blocks on any protection zone) and a failing post-write check.
    /// </summary>
    public static List<SafetyEdit> EditsFromPlan(UefiFirmwareImage image, FirmwarePatchPlan plan, out List<string> unresolved) =>
        EditsFromPlan(image, plan, ResolveSectionTargets(image, plan), out unresolved);

    private static List<SafetyEdit> EditsFromPlan(UefiFirmwareImage image, FirmwarePatchPlan plan,
        IReadOnlyDictionary<int, TargetEnvelope> envs, out List<string> unresolved)
    {
        unresolved = new List<string>();
        var edits = new List<SafetyEdit>();
        if (plan == null) return edits;

        var rawSplices = new List<PatchOperation>();

        foreach (var op in plan.Operations)
        {
            bool setupDefault = op.Kind == PatchOperationKind.UpdateSetupDefaults;

            if (op.TargetSectionOffset >= 0)
            {
                var kind = op.Kind switch
                {
                    PatchOperationKind.UpdateSetupDefaults => SafetyEditKind.SetupDefault,
                    PatchOperationKind.OverwriteBytes => SafetyEditKind.SectionRewrite,
                    PatchOperationKind.SpliceRegion => SafetyEditKind.SectionRewrite,
                    PatchOperationKind.ReplaceSectionContent => SafetyEditKind.SectionRewrite,
                    _ => SafetyEditKind.Structural,
                };
                if (!envs.TryGetValue(op.TargetSectionOffset, out var env) || env.Unresolved || env.Length <= 0)
                {
                    // QC2-003: never fall back to (TargetSectionOffset, NewBytes.Length) — that range is detached
                    // from the real target. An unmapped target gets a conservative whole-image envelope (the guard
                    // blocks on any zone) and is reported as unresolved (the post-write check fails).
                    unresolved.Add($"section target 0x{op.TargetSectionOffset:X8} matches no ROM section, nested section or FFS file");
                    edits.Add(new SafetyEdit(0, Math.Max(1, image.RawBytes.Length), DescribeOp(op, "UNRESOLVED section target"), kind));
                    continue;
                }
                string what = env.Nested ? "FFS file rewrite, nested target" : "FFS file rewrite";
                edits.Add(new SafetyEdit(env.Offset, env.Length, DescribeOp(op, what), kind));
                continue;
            }

            switch (op.Kind)
            {
                case PatchOperationKind.UpdateSetupDefaults:
                    BiosSafetyGate.AddDiffEdits(edits, op.Offset, op.PreviousBytes, op.NewBytes, op.Description, SafetyEditKind.SetupDefault);
                    break;

                case PatchOperationKind.OverwriteBytes:
                    BiosSafetyGate.AddDiffEdits(edits, op.Offset, op.PreviousBytes, op.NewBytes, op.Description, SafetyEditKind.RawBytes);
                    break;

                case PatchOperationKind.SpliceRegion:
                    rawSplices.Add(op);
                    break;

                case PatchOperationKind.ReplaceSectionContent:
                    edits.Add(new SafetyEdit(op.Offset, Math.Max(1, op.NewBytes.Length), op.Description, SafetyEditKind.SectionRewrite));
                    break;

                default: // ReplaceNode / InsertNode / DeleteNode / UpdateMicrocode
                    edits.Add(new SafetyEdit(op.Offset, Math.Max(1, Math.Max(op.NewBytes.Length, op.PreviousBytes.Length)), op.Description, SafetyEditKind.Structural));
                    break;
            }
        }

        // Raw length-neutral splices (e.g. SuppressIf byte flips) can shift bytes between their members; cover the span.
        if (rawSplices.Count > 0)
        {
            int lo = rawSplices.Min(o => o.Offset);
            int hi = rawSplices.Max(o => o.Offset + Math.Max(1, Math.Max(o.NewBytes.Length, o.PreviousBytes.Length)));
            edits.Add(new SafetyEdit(lo, Math.Max(1, hi - lo), $"Raw splice cluster ({rawSplices.Count} op(s))", SafetyEditKind.RawBytes));
        }

        return edits;
    }

    private static string DescribeOp(PatchOperation op, string what)
    {
        string desc = string.IsNullOrWhiteSpace(op.Description) ? op.Kind.ToString() : op.Description;
        return desc.Length > 80 ? desc[..77] + "…" : $"{desc} [{what}]";
    }

    /// <summary>
    /// Resolves every <see cref="PatchOperation.TargetSectionOffset"/> in <paramref name="plan"/> to the ROM range the
    /// rebuild can touch (QC2-003). The producers use three coordinate spaces for the target:
    /// <list type="bullet">
    /// <item>a ROM offset of a top-level section (Aptio adapter, UEFIPatch on a decoded inner FV, recipe section
    ///   edits) — resolved with the walker's <c>LocateSection</c> and mapped to the section's enclosing FFS file. A
    ///   candidate section only counts when its decoded payload really holds the op's PreviousBytes (mirrors
    ///   FfRebuilder's SectionMatchesOps), so an offset coincidence cannot win;</item>
    /// <item>an offset inside a decoded container buffer (Aptio V depth-2 SetupData: the AMI-LZMA section of the
    ///   AMITSE container) — resolved through <see cref="FfWalker.EnumerateNestedSections"/> to the OUTER ROM section
    ///   and mapped to that section's enclosing FFS file;</item>
    /// <item>a plain offset that only lands inside some FFS file (file-addressed targets) — mapped to the innermost
    ///   (smallest) enclosing FFS file; the old lookup returned the first match, often a multi-megabyte container.</item>
    /// </list>
    /// Anything else stays unresolved.
    /// </summary>
    private static Dictionary<int, TargetEnvelope> ResolveSectionTargets(UefiFirmwareImage image, FirmwarePatchPlan plan)
    {
        var result = new Dictionary<int, TargetEnvelope>();
        if (image == null || plan == null) return result;
        var groups = plan.Operations.Where(o => o.TargetSectionOffset >= 0).GroupBy(o => o.TargetSectionOffset).ToList();
        if (groups.Count == 0) return result;

        var walker = image.Walker;
        int rawLen = image.RawBytes.Length;
        List<FfNestedSection>? nested = null;

        foreach (var grp in groups)
        {
            int t = grp.Key;
            var ops = grp.ToList();

            // 1. Top-level ROM section (same first step as FfRebuilder.ApplyPlan phase 3).
            if (walker != null && walker.LocateSection(t) is { } loc && IsPlausibleTopLevelTarget(loc.Sec, t, ops))
            {
                if (FileRange(image, loc.File) is { } r)
                {
                    result[t] = new TargetEnvelope { Offset = r.Offset, Length = r.Length, Detail = $"top-level section 0x{t:X8}" };
                    continue;
                }
            }

            // 2. Nested / decoded target (offset inside a decoded container buffer).
            //    Two shapes, both reported by FfWalker.EnumerateNestedSections:
            //      (a) a leaf section whose own offset in its host buffer equals the target;
            //      (b) the *compressed* section that produced a host buffer (the walker does not emit an entry for
            //          it, only for its children — a depth-2 target such as the Aptio V AMI-LZMA SetupData section
            //          is matched through the children's HostSectionOffset + HostBuffer).
            nested ??= SafeEnumerateNestedSections(walker);
            TargetEnvelope? nestedEnv = null;
            if (walker != null)
            {
                foreach (var ns in nested)
                {
                    if (ns.Depth < 1 || ns.OuterSectionOffset < 0) continue;

                    bool selfMatch = ns.Section.Off == t && SectionMatchesOps(ns.Section.Decoded ?? ns.DecodedPayload, ops);
                    bool hostMatch = !selfMatch && ns.Depth >= 2 && ns.HostSectionOffset == t && SectionMatchesOps(ns.HostBuffer, ops);
                    if (!selfMatch && !hostMatch) continue;

                    var outerLoc = walker.LocateSection(ns.OuterSectionOffset);
                    if (outerLoc is not { } ol) continue;
                    if (FileRange(image, ol.File) is not { } r) continue;
                    nestedEnv = new TargetEnvelope
                    {
                        Offset = r.Offset,
                        Length = r.Length,
                        Nested = true,
                        Detail = hostMatch
                            ? $"nested host section 0x{t:X8} (depth {ns.Depth}) -> outer section 0x{ns.OuterSectionOffset:X8}"
                            : $"nested section 0x{t:X8} (depth {ns.Depth}) -> outer section 0x{ns.OuterSectionOffset:X8}",
                    };
                    break;
                }
            }
            if (nestedEnv != null) { result[t] = nestedEnv; continue; }

            // 3. File-level fallback: innermost FFS file that contains the offset.
            if (InnermostFileRange(image, t) is { } f)
            {
                result[t] = new TargetEnvelope { Offset = f.Offset, Length = f.Length, Detail = $"enclosing FFS file @0x{f.Offset:X8}" };
                continue;
            }

            // 4. Unresolved.
            result[t] = new TargetEnvelope { Unresolved = true, Offset = 0, Length = Math.Max(1, rawLen) };
        }
        return result;
    }

    /// <summary>
    /// A top-level candidate counts when its decoded payload holds the op's PreviousBytes, or — for a plain
    /// (uncompressed) section, where offsets are ROM offsets and nothing can be compared — when the target offset is
    /// exactly the section start.
    /// </summary>
    private static bool IsPlausibleTopLevelTarget(FfSection sec, int targetOffset, IReadOnlyList<PatchOperation> ops)
    {
        if (!SectionMatchesOps(sec.Decoded, ops)) return false;
        return sec.Off == targetOffset || sec.Decoded != null;
    }

    /// <summary>
    /// True when every blob-overwriting op in <paramref name="ops"/> describes bytes that are really present at its
    /// offset in the decoded section payload (mirrors FfRebuilder.SectionMatchesOps). A null payload is a plain
    /// section: offsets are ROM offsets and there is nothing to disprove.
    /// </summary>
    private static bool SectionMatchesOps(byte[]? decoded, IReadOnlyList<PatchOperation> ops)
    {
        if (decoded == null) return true;
        foreach (var op in ops)
        {
            if (op.Kind is not (PatchOperationKind.OverwriteBytes or PatchOperationKind.UpdateSetupDefaults or PatchOperationKind.SpliceRegion)) continue;
            if (op.PreviousBytes.Length == 0) continue;
            if (op.Offset < 0 || op.Offset >= decoded.Length) return false;
            int cmp = Math.Min(op.PreviousBytes.Length, decoded.Length - op.Offset);
            if (cmp <= 0 || !decoded.AsSpan(op.Offset, cmp).SequenceEqual(op.PreviousBytes.AsSpan(0, cmp))) return false;
        }
        return true;
    }

    private static List<FfNestedSection> SafeEnumerateNestedSections(FfWalker? walker)
    {
        if (walker == null) return new List<FfNestedSection>();
        try { return walker.EnumerateNestedSections(); }
        catch { return new List<FfNestedSection>(); }
    }

    private static (int Offset, int Length)? FileRange(UefiFirmwareImage image, FfFile f)
    {
        if (f.Off < 0 || f.Size == 0 || f.Size > int.MaxValue) return null;
        if (f.Off + (long)f.Size > image.RawBytes.Length) return null;
        return (f.Off, (int)f.Size);
    }

    /// <summary>Smallest FFS file (in any walked volume) that contains <paramref name="offset"/>.</summary>
    private static (int Offset, int Length)? InnermostFileRange(UefiFirmwareImage image, int offset)
    {
        var vols = image?.Walker?.Vols;
        if (vols == null) return null;
        (int Offset, int Length)? best = null;
        foreach (var vol in vols)
        {
            if (offset < vol.Off || offset >= vol.Vend) continue;
            foreach (var f in vol.Files)
            {
                if (f.Off < 0 || f.Size == 0 || offset < f.Off || offset >= f.Off + (long)f.Size) continue;
                if (f.Off + (long)f.Size > image!.RawBytes.Length) continue;
                if (best == null || f.Size < best.Value.Length) best = (f.Off, (int)f.Size);
            }
        }
        return best;
    }

    // ---------------------------------------------------------------------------------------------
    // Evaluation helpers
    // ---------------------------------------------------------------------------------------------

    /// <summary>Evaluates the protected-region guard for a recipe/patch plan on a UEFI image.</summary>
    public static SafetyGateResult EvaluatePlan(UefiFirmwareImage image, FirmwarePatchPlan plan) =>
        BiosSafetyGate.EvaluateZones(BuildZones(image), EditsFromPlan(image, plan));

    /// <summary>Evaluates the guard for a UEFI patch execution result (its plan already carries every rule hit).</summary>
    public static SafetyGateResult EvaluatePatchExecution(UefiFirmwareImage image, UefiPatchExecutionResult exec) =>
        EvaluatePlan(image, exec.Plan);

    // ---------------------------------------------------------------------------------------------
    // Post-write checksum self-checks
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Re-checks FV header checksums (16-bit sum), FFS header/data checksums for every file touched by the write,
    /// inner-FV FFS checksums inside touched compressed sections, and FV pad-file invariance (shift guard).
    /// Reports a failure only when the write breaks a checksum that was valid before (or touches it).
    /// </summary>
    public static List<WriteCheck> ChecksumChecks(byte[] baseline, byte[] output, CodecRegistry? codecs = null)
    {
        var checks = new List<WriteCheck>();
        if (baseline == null || output == null) return checks;

        var diff = ByteDiff.Compare(baseline, output);

        FfWalker? w0 = null, w1 = null;
        try { w0 = new FfWalker(baseline, codecs, eagerDecode: false); w0.ScanImage(); } catch { w0 = null; }
        try { w1 = new FfWalker(output, codecs, eagerDecode: false); w1.ScanImage(); } catch { w1 = null; }

        // ---- FV header checksums (Sum16 over the base header, length from HeaderLength @+0x30) ----
        int fvChecked = 0, fvValid = 0, fvBroken = 0, fvPreexisting = 0;
        var fvIssues = new List<string>();
        if (w1 != null)
        {
            foreach (var vol in w1.Vols)
            {
                if (vol.Off < 0 || vol.Off + 0x38 > output.Length) continue;
                int hdrLen = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(vol.Off + 0x30, 2));
                if (hdrLen < 0x38 || vol.Off + hdrLen > output.Length) continue;
                fvChecked++;
                bool valid = Checksums.VerifySum16LE(output.AsSpan(vol.Off, hdrLen));
                if (valid) { fvValid++; continue; }

                bool baselineValid = vol.Off + hdrLen <= baseline.Length && Checksums.VerifySum16LE(baseline.AsSpan(vol.Off, hdrLen));
                bool touched = IntersectsAny(diff.Ranges, vol.Off, hdrLen);
                if (baselineValid || touched)
                {
                    fvBroken++;
                    fvIssues.Add($"FV @0x{vol.Off:X8} header Sum16 != 0" + (baselineValid ? " (valid before write)" : " (header bytes changed)"));
                }
                else fvPreexisting++;
            }
        }
        checks.Add(new WriteCheck
        {
            Name = "FV header checksums (Sum16)",
            Passed = fvBroken == 0,
            IsChecksum = true,
            Detail = $"{fvValid}/{fvChecked} FV header(s) valid" +
                     (fvBroken > 0 ? $"; {fvBroken} broken: {string.Join("; ", fvIssues.Take(4))}" : "") +
                     (fvPreexisting > 0 ? $" ({fvPreexisting} pre-existing stock anomaly(ies) ignored)" : ""),
        });

        // ---- FFS header + data checksums for every file touched by the write ----
        int filesChecked = 0, filesOk = 0;
        var ffsIssues = new List<string>();
        if (w1 != null)
        {
            foreach (var vol in w1.Vols)
            {
                foreach (var f in vol.Files)
                {
                    if (f.FileType is 0xF0 or 0xFE) continue;
                    int off = f.Off, size = (int)f.Size;
                    if (off < 0 || size < 24 || off + size > output.Length || f.HdrSize < 24 || f.HdrSize > size) continue;
                    if (!IntersectsAny(diff.Ranges, off, size)) continue;
                    filesChecked++;

                    bool headerOk = VerifyFfsHeaderChecksum(output, off, f.HdrSize);
                    bool dataOk = VerifyFfsDataChecksum(output, off, f.HdrSize, size, f.Attr, out string dataDetail);
                    if (headerOk && dataOk) { filesOk++; continue; }

                    string label = string.IsNullOrEmpty(f.UiName) ? UefiGuids.FileTypeName(f.FileType) : f.UiName!;
                    ffsIssues.Add($"FFS 0x{off:X8} {f.Guid[..8]} [{label}]: " +
                                  (headerOk ? "" : $"header checksum byte 0x{output[off + 0x10]:X2} invalid; ") +
                                  (dataOk ? "" : dataDetail));
                }
            }
        }
        checks.Add(new WriteCheck
        {
            Name = "FFS file checksums (header + data)",
            Passed = ffsIssues.Count == 0,
            IsChecksum = true,
            Detail = filesChecked == 0
                ? "no FFS file was touched by this write"
                : $"{filesOk}/{filesChecked} touched FFS file(s) valid" +
                  (ffsIssues.Count > 0 ? $"; {ffsIssues.Count} broken: {string.Join("; ", ffsIssues.Take(4))}" : ""),
        });

        // ---- Inner-FV FFS checksums inside touched compressed/GUID-defined sections ----
        int innerChecked = 0, innerBroken = 0;
        var innerIssues = new List<string>();
        if (w1 != null)
        {
            foreach (var vol in w1.Vols)
            {
                foreach (var f in vol.Files)
                {
                    if (f.FileType is 0xF0 or 0xFE) continue;
                    foreach (var s in f.Sections)
                    {
                        if (s.Type != 0x01 && s.Type != 0x02 && s.CodecId == CodecId.None) continue;
                        if (!IntersectsAny(diff.Ranges, s.Off, (int)Math.Min(s.Size, int.MaxValue))) continue;

                        byte[]? dec;
                        try { dec = w1.EnsureDecoded(s); } catch { dec = null; }
                        if (dec == null) continue;
                        FfVolume? ivol;
                        try { (ivol, _) = w1.GetOrWalkInnerFv(s); } catch { ivol = null; }
                        if (ivol == null) continue;

                        // Baseline inner FV for pre-existing-invalid tolerance.
                        byte[]? decBase = null;
                        FfVolume? ivolBase = null;
                        if (w0 != null)
                        {
                            try
                            {
                                var loc0 = w0.LocateSection(s.Off);
                                if (loc0 != null)
                                {
                                    decBase = w0.EnsureDecoded(loc0.Value.Sec);
                                    (ivolBase, _) = w0.GetOrWalkInnerFv(loc0.Value.Sec);
                                }
                            }
                            catch { decBase = null; ivolBase = null; }
                        }

                        foreach (var iof in ivol.Files)
                        {
                            if (iof.FileType is 0xF0 or 0xFE) continue;
                            int ioff = iof.Off, isize = (int)iof.Size;
                            if (ioff < 0 || isize < 24 || ioff + isize > dec.Length || iof.HdrSize < 24 || iof.HdrSize > isize) continue;
                            innerChecked++;

                            bool okH = VerifyFfsHeaderChecksum(dec, ioff, iof.HdrSize);
                            bool okD = VerifyFfsDataChecksum(dec, ioff, iof.HdrSize, isize, iof.Attr, out _);
                            if (okH && okD) continue;

                            // Was this file already invalid in the stock image (same GUID, valid before)?
                            bool wasValid = false;
                            if (decBase != null && ivolBase != null)
                            {
                                var baseFile = ivolBase.Files.FirstOrDefault(x => x.ParsedGuid == iof.ParsedGuid && x.FileType == iof.FileType);
                                if (baseFile != null && baseFile.Off >= 0 && baseFile.Off + (int)baseFile.Size <= decBase.Length)
                                {
                                    wasValid = VerifyFfsHeaderChecksum(decBase, baseFile.Off, baseFile.HdrSize)
                                        && VerifyFfsDataChecksum(decBase, baseFile.Off, baseFile.HdrSize, (int)baseFile.Size, baseFile.Attr, out _);
                                }
                            }
                            if (!wasValid) continue;

                            innerBroken++;
                            innerIssues.Add($"inner FFS 0x{ioff:X8} {iof.Guid[..8]} in sec 0x{s.Off:X8}: " +
                                            (okH ? "" : "header checksum invalid; ") + (okD ? "" : "data checksum invalid"));
                        }
                    }
                }
            }
        }
        if (innerChecked > 0)
        {
            checks.Add(new WriteCheck
            {
                Name = "Inner-FV FFS checksums (decoded sections)",
                Passed = innerBroken == 0,
                IsChecksum = true,
                Detail = $"{innerChecked - innerBroken}/{innerChecked} inner FFS file(s) valid" +
                         (innerBroken > 0 ? $"; {innerBroken} broken: {string.Join("; ", innerIssues.Take(4))}" : ""),
            });
        }

        // ---- FV pad-file invariance guard ----
        try
        {
            var (padOk, padCount, padDetail) = UefiPatchExecutor.VerifyPadFilesUnchanged(baseline, output, codecs);
            checks.Add(new WriteCheck
            {
                Name = "FV pad files unchanged (pad-file invariance guard)",
                Passed = padOk,
                Detail = padDetail,
            });
        }
        catch (Exception ex)
        {
            checks.Add(new WriteCheck { Name = "FV pad files unchanged (pad-file invariance guard)", Passed = false, Detail = $"pad check threw: {ex.Message}" });
        }

        return checks;
    }

    /// <summary>Full post-write self-check for a UEFI apply: intended-range coverage + checksum/pad checks.</summary>
    public static WriteReport VerifyWrite(UefiFirmwareImage image, FirmwarePatchPlan plan, byte[] output)
    {
        var envs = ResolveSectionTargets(image, plan);
        var intended = EditsFromPlan(image, plan, envs, out var unresolved);
        var checks = ChecksumChecks(image.RawBytes, output, image.Codecs);
        var windows = ComputeLayoutShiftWindows(image, plan, output, envs);
        return PostWriteVerifier.Verify(image.RawBytes, output, intended, checks, "UEFI", windows, unresolved);
    }

    /// <summary>
    /// Finds firmware volumes whose FFS layout actually changed (compressed section grew/shrank, module
    /// inserted/replaced/deleted) relative to the input. Bytes that moved inside such a volume are
    /// "layout shift", not stray writes — the FFS/FV checksum and pad-invariance checks validate them.
    /// When the layout did not change, no window is returned and stray detection stays fully strict.
    /// </summary>
    private static List<(int Offset, int Length)> ComputeLayoutShiftWindows(UefiFirmwareImage image, FirmwarePatchPlan plan, byte[] output,
        IReadOnlyDictionary<int, TargetEnvelope> envs)
    {
        var windows = new List<(int Offset, int Length)>();
        if (plan == null || output == null) return windows;

        var ops = plan.Operations.Where(o =>
            (o.TargetSectionOffset >= 0 && o.Kind is PatchOperationKind.OverwriteBytes or PatchOperationKind.SpliceRegion
                or PatchOperationKind.UpdateSetupDefaults or PatchOperationKind.ReplaceSectionContent)
            || (o.TargetSectionOffset < 0 && o.Kind is PatchOperationKind.InsertNode or PatchOperationKind.ReplaceNode or PatchOperationKind.DeleteNode)).ToList();
        if (ops.Count == 0) return windows;

        FfWalker? w0 = null, w1 = null;
        try { w0 = new FfWalker(image.RawBytes, image.Codecs, eagerDecode: false); w0.ScanImage(); } catch { return windows; }
        try { w1 = new FfWalker(output, image.Codecs, eagerDecode: false); w1.ScanImage(); } catch { return windows; }

        foreach (var op in ops)
        {
            // Anchor on the resolved ROM envelope (a nested target offset is not a ROM coordinate).
            int anchor = op.TargetSectionOffset >= 0
                ? (envs.TryGetValue(op.TargetSectionOffset, out var env) && !env.Unresolved ? env.Offset : op.TargetSectionOffset)
                : op.Offset;
            var vol0 = w0.Vols.FirstOrDefault(v => anchor >= v.Off && anchor < v.Vend);
            if (vol0 == null) continue;
            var vol1 = w1.Vols.FirstOrDefault(v => v.Off == vol0.Off)
                       ?? w1.Vols.FirstOrDefault(v => anchor >= v.Off && anchor < v.Vend);
            if (vol1 == null) continue;

            bool relaid = vol1.Files.Count != vol0.Files.Count;
            if (!relaid)
            {
                for (int i = 0; i < vol0.Files.Count; i++)
                {
                    var a = vol0.Files[i];
                    var b = vol1.Files[i];
                    if (a.Off != b.Off || a.Size != b.Size || a.ParsedGuid != b.ParsedGuid) { relaid = true; break; }
                }
            }
            if (!relaid) continue;

            int lo = Math.Min(vol0.Off, vol1.Off);
            int hi = Math.Min(Math.Max(vol0.Vend, vol1.Vend), output.Length);
            if (hi > lo) windows.Add((lo, hi - lo));
        }

        return windows;
    }

    // ---------------------------------------------------------------------------------------------
    // FFS checksum primitives (mirror FfRebuilder's rule detection)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Header checksum: 8-bit zero-sum over header bytes excluding Checksum.File (+0x10) and Checksum.Data (+0x11);
    /// the State byte at +0x17 is excluded for every header size (spec rule, 24/28/32 bytes); the tolerant
    /// legacy rule that includes State is accepted for 24-byte headers only.</summary>
    public static bool VerifyFfsHeaderChecksum(byte[] data, int fileOff, int hdrSize)
    {
        if (fileOff < 0 || hdrSize < 24 || fileOff + hdrSize > data.Length) return false;
        byte stored = data[fileOff + 0x10];
        long sum1 = 0, sum2 = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i == 0x10 || i == 0x11) continue;
            byte b = data[fileOff + i];
            sum1 += b;
            if (i != 23) sum2 += b;
        }
        if (((sum2 + stored) & 0xFF) == 0) return true; // spec rule: State (+0x17) excluded
        return hdrSize == 24 && ((sum1 + stored) & 0xFF) == 0; // legacy 24-byte header convention
    }

    /// <summary>
    /// Data checksum: with EFI_FFS_ATTRIB_CHECKSUM (0x40) the byte at +0x11 must equal the 8-bit zero-sum corrector of the
    /// file body (or body minus its last 2 bytes); without it, +0x11 must be 0xAA (EFI_FILE_DATA_VALID).
    /// </summary>
    public static bool VerifyFfsDataChecksum(byte[] data, int fileOff, int hdrSize, int fileSize, byte attr, out string detail)
    {
        detail = "";
        if (fileOff < 0 || hdrSize < 24 || fileSize < hdrSize || fileOff + fileSize > data.Length)
        {
            detail = "file range invalid";
            return false;
        }
        byte stored = data[fileOff + 0x11];
        int bodyOff = fileOff + hdrSize;
        int bodyLen = fileSize - hdrSize;

        if ((attr & 0x40) == 0)
        {
            if (stored == 0xAA) return true;
            detail = $"data checksum byte 0x{stored:X2} != 0xAA (no EFI_FFS_ATTRIB_CHECKSUM on file)";
            return false;
        }

        byte expected = Checksums.FixSum8(data.AsSpan(bodyOff, bodyLen));
        if (stored == expected) return true;
        if (bodyLen >= 2 && stored == Checksums.FixSum8(data.AsSpan(bodyOff, bodyLen - 2))) return true;
        detail = $"data checksum 0x{stored:X2} != 0x{expected:X2} (EFI_FFS_ATTRIB_CHECKSUM set)";
        return false;
    }

    private static bool IntersectsAny(IReadOnlyList<DiffRange> ranges, int offset, int length)
    {
        int end = offset + length;
        for (int i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Start < end && r.End > offset) return true;
        }
        return false;
    }
}
