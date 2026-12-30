using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Replaces the Intel LAN PXE option ROM inside the AMI CSM module (<c>A062CF1F-8473-4AA3-8793-
/// 600BC4FFE9A8</c>, UI "CSMCORE") with a user-supplied legacy PCI option ROM (<c>rom=&lt;path&gt;</c>).
/// <para>
/// v1 covers the F1 layout (Aptio IV CSM boards): the module's compressed section decodes to a
/// section stream <c>PE32 | RAW (0x19 oprom table) | UI "CSMCORE"</c>; the RAW payload is a
/// 0x1000A-byte legacy CSM core prefix, then records <c>{u16 0x0020, u16 vid, u16 did, u32 size}</c>
/// each followed by the option ROM image, then a 16-bit code tail. The replacement ROM is written
/// into the selected Intel (8086) LAN record (same size or smaller): its record u32 size is updated,
/// the RAW payload and the inner section stream are rebuilt and the owning compressed section is
/// re-encoded through the already-proven <see cref="PatchOperationKind.ReplaceSectionContent"/>
/// path (LZMA/Tiano re-encode, FFS/FV checksums, post-write verification). There are no absolute
/// pointers to the oprom in the PE32/prefix/tail, so the table can shrink and everything after the
/// record shifts.
/// </para>
/// <para>
/// Aptio V boards store LAN oproms in the <c>A0327FE0</c> FREEFORM_SUBTYPE_GUID pack (F2 layout) -
/// those return not-applicable with "not supported yet (pack layout F2)". Boards whose CSM table has
/// no Intel LAN record are not applicable too.
/// </para>
/// <para>
/// Params: <c>rom</c> = path to the replacement ROM (required to build a plan; "(none)" previews the
/// records), <c>index</c> = 0-based index into the Intel LAN records (boards with two NIC records),
/// <c>label</c> = optional Setup prompt text (best-effort HII string rename; skipped with a warning
/// when the string pool has no free space). The ROM is validated: 0x55AA signature, PCIR structure,
/// size multiple of 512 matching the PCIR/init size, legacy x86 code type 0 only, checksum repaired
/// with a warning if needed, identity mismatch vs the record warned (not refused).
/// </para>
/// </summary>
public sealed class LanOpromReplaceRecipe : IParameterizedModRecipe
{
    public const string RomParamKey = "rom";
    public const string IndexParamKey = "index";
    public const string LabelParamKey = "label";

    /// <summary>Legacy in-memory payload (tests / App); the CLI uses <c>--param rom=&lt;path&gt;</c>.</summary>
    public byte[]? RomBytes { get; set; }

    public string Id => "uefi.lan-oprom-replace";
    public string Name => "Intel LAN PXE Option ROM Replace (CSM option ROM table)";
    public string Description =>
        "Replaces the Intel LAN PXE option ROM inside the AMI CSM module (A062CF1F, oprom record table) with a " +
        "user-supplied legacy PCI option ROM (rom=<path>). Same-size or smaller replacements only: the record size, " +
        "RAW payload and inner section stream are rebuilt and the owning compressed section is re-encoded with " +
        "FFS/FV checksum fix-up and verification. Legacy/CSM boot only. Aptio V A0327FE0 packs are not supported yet.";
    public ModRecipeCategory Category => ModRecipeCategory.LegacyPatch;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = [FirmwareFamily.UefiAmiAptio];

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new(RomParamKey, "Replacement option ROM file path", NextModsHelpers.NoneValue, null,
            "Path to a user-supplied legacy PCI option ROM (0x55AA + PCIR, code type 0x00, multiple of 512 B, not larger " +
            "than the LAN record slot). '(none)' = preview the CSM records only."),
        new(IndexParamKey, "Intel LAN record index", "0", null,
            "0-based index into the Intel (8086) LAN oprom records of the CSM table; boards with two NIC records " +
            "(e.g. MSI Z77A-GD55) can select the second one with index=1."),
        new(LabelParamKey, "Setup item label (optional)", NextModsHelpers.UnchangedValue, null,
            "Optional replacement prompt for the Setup 'Intel LAN ... Option ROM' item. Best-effort: skipped with a " +
            "warning when the HII string pool has no slack (e.g. Maximus VII Impact needs +14 B with 0 B budget)."),
    ];

    // ---------------------------------------------------------------- scan

    private sealed class CsmScan
    {
        public bool Applicable { get; init; }
        public string Message { get; init; } = "";
        public UefiFirmwareImage? Image { get; init; }
        public FfFile? File { get; init; }
        public FfSection? Section { get; init; }
        public CsmInnerStream? Stream { get; init; }
        public FirmwareNode? Node { get; init; }
        public string SectionCodec { get; init; } = "";
        public List<CsmOpromRecord> LanRecords { get; init; } = new();
    }

    private static CsmScan NotApplicable(string message) => new() { Applicable = false, Message = message };

    private static CsmScan Scan(IFirmwareImage image)
    {
        if (image is not UefiFirmwareImage uefi)
            return NotApplicable("Not a UEFI firmware image.");
        if (uefi.Family != FirmwareFamily.UefiAmiAptio)
            return NotApplicable($"Not applicable to {uefi.Family} firmware (requires AMI Aptio IV/V with the CSM module).");

        string? lastCsmProblem = null;
        bool csmModuleFound = false;
        foreach (var vol in uefi.Walker.Vols)
        {
            foreach (var f in vol.Files)
            {
                if (f.ParsedGuid != UefiGuids.CsmCoreGuid) continue;
                csmModuleFound = true;
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02)) continue;
                    byte[]? dec = uefi.Walker.EnsureDecoded(s);
                    if (dec == null)
                    {
                        lastCsmProblem ??= $"CSM section @0x{s.Off:X8} could not be decoded";
                        continue;
                    }
                    var stream = CsmInnerStream.TryParse(dec, out string? perr);
                    if (stream == null)
                    {
                        lastCsmProblem ??= $"CSM section @0x{s.Off:X8}: {perr}";
                        continue;
                    }
                    var lan = stream.Table.Records.Where(r => r.IsIntelLan).ToList();
                    if (lan.Count == 0)
                    {
                        lastCsmProblem = $"CSM option-ROM table @0x{s.Off:X8} has {stream.Table.Records.Count} record(s) " +
                                         $"({string.Join(", ", stream.Table.Records.Select(r => $"{r.Identity} {r.Size:N0} B"))}) but no Intel (8086) LAN record";
                        continue;
                    }
                    if (!FfRebuilder.ReEncodable(uefi.RawBytes, s, uefi.Codecs))
                    {
                        lastCsmProblem = $"CSM section @0x{s.Off:X8} ({s.Codec ?? s.CodecId.ToString()}) is not re-encodable by the rebuild engine";
                        continue;
                    }
                    var node = FindSectionNode(uefi.RootNode, s);
                    if (node == null)
                    {
                        lastCsmProblem = $"CSM section @0x{s.Off:X8} has no tree node";
                        continue;
                    }
                    return new CsmScan
                    {
                        Applicable = true,
                        Image = uefi,
                        File = f,
                        Section = s,
                        Stream = stream,
                        Node = node,
                        SectionCodec = s.Codec ?? s.CodecId.ToString(),
                        LanRecords = lan,
                    };
                }
            }
        }

        bool hasPack = HasGuidBytes(uefi, CsmOpromTable.OpromPackGuid);
        if (hasPack)
            return NotApplicable($"CSM option-ROM table (A062CF1F) with an Intel LAN record not found; LAN option ROMs are stored " +
                                 $"in the A0327FE0 FREEFORM_SUBTYPE_GUID pack layout - {CsmOpromTable.F2LayoutText}.");
        if (csmModuleFound && lastCsmProblem != null)
            return NotApplicable(lastCsmProblem.StartsWith("CSM option-ROM table", StringComparison.Ordinal)
                ? $"CSM module A062CF1F: {lastCsmProblem} (no Intel LAN option ROM to replace)."
                : $"CSM module A062CF1F found but no usable Intel LAN oprom table: {lastCsmProblem}.");
        if (csmModuleFound)
            return NotApplicable("CSM module A062CF1F found but no Intel LAN option ROM record in its oprom table.");
        return NotApplicable("No CSM option-ROM container (A062CF1F) with an Intel LAN record found in this image.");
    }

    private static bool HasGuidBytes(UefiFirmwareImage uefi, Guid guid)
    {
        foreach (var v in uefi.Walker.Vols)
            foreach (var f in v.Files)
                if (f.ParsedGuid == guid) return true;
        return uefi.RawBytes.AsSpan().IndexOf(guid.ToByteArray()) >= 0;
    }

    private static FirmwareNode? FindSectionNode(FirmwareNode? node, FfSection sec)
    {
        if (node == null) return null;
        if (node.Kind == FirmwareNodeKind.FfsSection && ReferenceEquals(node.EngineTag, sec)) return node;
        foreach (var c in node.Children)
        {
            var hit = FindSectionNode(c, sec);
            if (hit != null) return hit;
        }
        return null;
    }

    // ---------------------------------------------------------------- params

    private static bool TryPickLanRecord(List<CsmOpromRecord> lan, string indexText, out CsmOpromRecord? picked, out string? error)
    {
        picked = null;
        error = null;
        if (!int.TryParse((indexText ?? "").Trim(), out int idx) || idx < 0)
        {
            error = $"index '{indexText}' is not a non-negative integer.";
            return false;
        }
        if (idx >= lan.Count)
        {
            error = $"index {idx} is out of range: {lan.Count} Intel LAN record(s) available (0..{lan.Count - 1}).";
            return false;
        }
        picked = lan[idx];
        return true;
    }

    // ---------------------------------------------------------------- replacement ROM validation

    private sealed class ReplacementCheck
    {
        public required byte[] Rom { get; init; }
        public required OptionRomEntry Entry { get; init; }
        public required List<string> Warnings { get; init; }
        public bool ChecksumRepaired { get; init; }
        public string Banner { get; init; } = "";
    }

    private static bool TryValidateReplacement(byte[]? input, out ReplacementCheck? check, out string? error)
    {
        check = null;
        error = null;
        if (input == null || input.Length == 0)
        {
            error = "replacement ROM is empty";
            return false;
        }
        if (input.Length < 1024)
        {
            error = $"replacement ROM is too small ({input.Length:N0} B; minimum 1024 B)";
            return false;
        }
        if ((input.Length & 511) != 0)
        {
            error = $"replacement ROM size {input.Length:N0} B is not a multiple of 512";
            return false;
        }
        if (input[0] != 0x55 || input[1] != 0xAA)
        {
            error = "replacement ROM does not start with the 0x55AA PCI option ROM signature";
            return false;
        }
        if (!OptionRomParser.TryParseAt(input, 0, out var entry) || entry == null)
        {
            error = "replacement ROM has no valid PCIR structure (expected a PCIR within +0x1A..+0x1000 with structure length >= 24)";
            return false;
        }
        if (entry.TotalSize != input.Length)
        {
            error = $"replacement ROM is {input.Length:N0} B but its PCIR/init size declares {entry.TotalSize:N0} B";
            return false;
        }
        if (entry.CodeType != 0x00)
        {
            error = $"replacement ROM code type is 0x{entry.CodeType:X2} ({entry.CodeTypeName}); only legacy PC-AT x86 option ROMs " +
                    "(code type 0x00) can run from the CSM table";
            return false;
        }

        byte[] rom = (byte[])input.Clone();
        var warnings = new List<string>();
        bool repaired = false;
        if (!OptionRomParser.VerifyChecksum(rom))
        {
            int sum = 0;
            foreach (byte b in rom) sum += b;
            byte before = rom[^1];
            byte after = OptionRomParser.RepairChecksum(rom);
            repaired = true;
            warnings.Add($"Replacement ROM legacy checksum was invalid (sum8=0x{sum & 0xFF:X2}); repaired final byte 0x{before:X2} -> 0x{after:X2}.");
        }
        if (!CsmOpromTable.IsNetworkClass(entry.ClassCode))
            warnings.Add($"Replacement ROM PCIR class 0x{entry.ClassCode:X6} is not a network class (0x02); it will still be written to the LAN record slot.");
        check = new ReplacementCheck
        {
            Rom = rom,
            Entry = entry,
            Warnings = warnings,
            ChecksumRepaired = repaired,
            Banner = CsmOpromTable.ExtractBanner(rom),
        };
        return true;
    }

    // ---------------------------------------------------------------- shared preview text

    private static void AddTableSteps(ModRecipePreview preview, CsmInnerStream stream, List<CsmOpromRecord> lan, CsmOpromRecord selected)
    {
        foreach (var r in stream.Table.Records)
        {
            string tag = ReferenceEquals(r, selected) ? "  <-- target" : "";
            string lanTag = r.IsIntelLan ? " LAN" : "";
            string banner = string.IsNullOrEmpty(r.Banner) ? "" : $" \"{r.Banner}\"";
            preview.PlannedSteps.Add($"Record [{r.Index}] {r.Identity} {r.Size:N0} B @RAW+0x{r.HeaderOffset:X} ({r.Rom?.CodeTypeName ?? "PCIR?"}{lanTag}){banner}{tag}");
        }
        if (lan.Count > 1)
            preview.PlannedSteps.Add($"{lan.Count} Intel LAN records; use index=0..{lan.Count - 1} to pick a different target.");
    }

    private static void AddCommonWarnings(List<string> warnings, string codec)
    {
        warnings.Add("The replacement option ROM is user-supplied: you are responsible for its licensing and provenance - no third-party option ROM ships with this tool.");
        warnings.Add("The legacy option ROM only runs when CSM / Legacy boot is enabled; the replacement boot entry appears only in legacy/CSM boot (UEFI network boot is unaffected).");
        warnings.Add($"The compressed section is re-encoded ({codec}): it is gap-filled in place when the new stream fits, otherwise the FFS file grows and following files shift within the FV; post-write verification (--verify-output) checks stray diffs, FV/FFS checksums and pad invariance.");
        warnings.Add("Keep a backup of the original image; recovery path is the vendor USB Flashback / an SPI programmer.");
    }

    private static ModRecipePreview Refused(string reason) =>
        new() { IsApplicable = false, RiskLevel = SecuritySeverity.Warning, Summary = $"Refused: {reason}" };

    private static ModRecipeResult Fail(string error) => new() { Success = false, Error = error };

    // ---------------------------------------------------------------- preview

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        CsmScan scan;
        try { scan = Scan(image); }
        catch (Exception ex) { return NotApplicablePreview($"CSM option-ROM scan failed: {ex.Message}"); }
        if (!scan.Applicable || scan.Stream == null || scan.Section == null || scan.File == null || scan.Node == null)
            return NotApplicablePreview(scan.Message);

        CsmInnerStream stream = scan.Stream;
        List<CsmOpromRecord> lan = scan.LanRecords;
        string indexText = RecipeSetupHelpers.GetParam(parameters, IndexParamKey, "0");
        if (!TryPickLanRecord(lan, indexText, out var rec, out string? pickErr) || rec == null)
            return Refused(pickErr ?? "invalid index.");
        string label = RecipeSetupHelpers.GetParam(parameters, LabelParamKey, NextModsHelpers.UnchangedValue);

        if (!NextModsHelpers.TryResolveBytesPayload(parameters, RomParamKey, RomBytes, out byte[]? bytes, out string? resolveErr))
            return Refused(resolveErr ?? "rom could not be read.");

        if (bytes == null)
        {
            var p0 = new ModRecipePreview
            {
                IsApplicable = true,
                RiskLevel = SecuritySeverity.Warning,
                Summary = $"CSM module A062CF1F @0x{scan.File.Off:X8} ({scan.SectionCodec} section @0x{scan.Section.Off:X8}): " +
                          $"{stream.Table.Records.Count} option ROM record(s), {lan.Count} Intel LAN record(s); selected " +
                          $"[{rec.Index}] {rec.Identity} {rec.Size:N0} B. Supply rom=<path to legacy PCI option ROM> to replace " +
                          "(preview only - no ROM supplied).",
            };
            AddTableSteps(p0, stream, lan, rec);
            if (!NextModsHelpers.IsUnset(label))
                p0.PlannedSteps.Add($"Optional Setup label rename -> '{label}' (best-effort; skipped with a warning when the HII string pool has no slack).");
            AddCommonWarnings(p0.Warnings, scan.SectionCodec);
            return p0;
        }

        if (!TryValidateReplacement(bytes, out var rep, out string? verr) || rep == null)
            return Refused(verr ?? "invalid replacement ROM.");

        if (rep.Rom.Length > rec.Size)
            return Refused($"replacement ROM ({rep.Rom.Length:N0} B) is larger than the target record slot ({rec.Size:N0} B); " +
                           "v1 supports same-size or smaller replacements only.");

        if (!stream.Table.TryRebuildWithReplacement(rec.Index, rep.Rom, out byte[]? newRaw, out string? rerr) || newRaw == null)
            return Refused(rerr ?? "CSM oprom table rebuild failed.");

        byte[] newInner = stream.RebuildWithRawPayload(newRaw);
        if (CsmInnerStream.TryParse(newInner, out string? ierr) == null)
            return Refused($"rebuilt CSM payload failed validation: {ierr}");

        int delta = newInner.Length - stream.Inner.Length;
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"CSM module A062CF1F @0x{scan.File.Off:X8}: replace LAN record [{rec.Index}] {rec.Identity} ({rec.Size:N0} B) " +
                      $"with supplied ROM ({rep.Rom.Length:N0} B, PCIR {rep.Entry.VendorId:X4}:{rep.Entry.DeviceId:X4}, " +
                      $"{rep.Entry.CodeTypeName}, checksum {(rep.ChecksumRepaired ? "repaired" : "OK")}) in {scan.SectionCodec} " +
                      $"section @0x{scan.Section.Off:X8}; inner {stream.Inner.Length:N0} -> {newInner.Length:N0} B ({delta:+#;-#;0} B); " +
                      "section re-encoded in place (gap-filled, or re-laid out within the FV if the recompressed stream does not fit).",
        };
        AddTableSteps(preview, stream, lan, rec);
        preview.PlannedSteps.Add($"Rebuild CSM RAW oprom table: record [{rec.Index}] {rec.Identity} size 0x{rec.Size:X} -> 0x{rep.Rom.Length:X}; " +
                                 $"following records and the code tail shift by {delta:+#;-#;0} B; RAW + inner section headers updated.");
        preview.PlannedSteps.Add($"Re-encode {scan.SectionCodec} section @0x{scan.Section.Off:X8} via ReplaceSectionContent " +
                                 "(recompress + FFS/FV checksums recomputed; post-write verification runs).");
        if (!string.IsNullOrEmpty(rep.Banner))
            preview.PlannedSteps.Add($"Replacement ROM banner: {rep.Banner}");
        if (!NextModsHelpers.IsUnset(label))
            preview.PlannedSteps.Add($"Optional Setup label rename -> '{label}' (best-effort; skipped with a warning when the HII string pool has no slack).");

        AddCommonWarnings(preview.Warnings, scan.SectionCodec);
        if (lan.Count > 1)
            preview.Warnings.Add($"Multiple Intel LAN records present ({lan.Count}): replacing index {rec.Index} ({rec.Identity}); use index=<n> to select another.");
        foreach (string w in rep.Warnings) preview.Warnings.Add(w);
        if (rep.Entry.VendorId != rec.VendorId || rep.Entry.DeviceId != rec.DeviceId)
            preview.Warnings.Add($"Replacement PCIR identity {rep.Entry.VendorId:X4}:{rep.Entry.DeviceId:X4} differs from record {rec.Identity} " +
                                 "(allowed - the CSM maps the ROM through the record, not the PCIR identity; the replacement is not a genuine record-matching ROM).");
        return preview;
    }

    private static ModRecipePreview NotApplicablePreview(string summary) =>
        new() { IsApplicable = false, RiskLevel = SecuritySeverity.Info, Summary = summary };

    // ---------------------------------------------------------------- build plan

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        CsmScan scan;
        try { scan = Scan(image); }
        catch (Exception ex) { return Fail($"CSM option-ROM scan failed: {ex.Message}"); }
        if (!scan.Applicable || scan.Stream == null || scan.Section == null || scan.File == null || scan.Node == null)
            return Fail(scan.Message);

        CsmInnerStream stream = scan.Stream;
        List<CsmOpromRecord> lan = scan.LanRecords;
        string indexText = RecipeSetupHelpers.GetParam(parameters, IndexParamKey, "0");
        if (!TryPickLanRecord(lan, indexText, out var rec, out string? pickErr) || rec == null)
            return Fail(pickErr ?? "invalid index.");
        string label = RecipeSetupHelpers.GetParam(parameters, LabelParamKey, NextModsHelpers.UnchangedValue);

        if (!NextModsHelpers.TryResolveBytesPayload(parameters, RomParamKey, RomBytes, out byte[]? bytes, out string? resolveErr))
            return Fail(resolveErr ?? "rom could not be read.");
        if (bytes == null)
            return Fail("rom must be provided before building the plan (--param rom=<path to legacy PCI option ROM>).");

        if (!TryValidateReplacement(bytes, out var rep, out string? verr) || rep == null)
            return Fail(verr ?? "invalid replacement ROM.");
        if (rep.Rom.Length > rec.Size)
            return Fail($"replacement ROM ({rep.Rom.Length:N0} B) is larger than the target record slot ({rec.Size:N0} B); " +
                        "v1 supports same-size or smaller replacements only.");

        if (!stream.Table.TryRebuildWithReplacement(rec.Index, rep.Rom, out byte[]? newRaw, out string? rerr) || newRaw == null)
            return Fail(rerr ?? "CSM oprom table rebuild failed.");
        byte[] newInner = stream.RebuildWithRawPayload(newRaw);

        // Self-check the rebuilt inner stream before handing it to the rebuild engine.
        var recheck = CsmInnerStream.TryParse(newInner, out string? ierr);
        if (recheck == null)
            return Fail($"internal error: rebuilt CSM payload failed re-parse: {ierr}");
        var recheckRec = recheck.Table.Records.FirstOrDefault(r => r.Index == rec.Index);
        if (recheckRec == null || recheckRec.Size != rep.Rom.Length ||
            recheck.Table.Records.Count != stream.Table.Records.Count ||
            recheck.Table.TailLength != stream.Table.TailLength)
            return Fail("internal error: rebuilt CSM oprom table does not round-trip.");
        if (!newInner.AsSpan(recheck.RawPayloadOffset + recheckRec.RomOffset, rep.Rom.Length).SequenceEqual(rep.Rom))
            return Fail("internal error: rebuilt CSM RAW payload does not carry the replacement ROM.");

        var warnings = new List<string>();
        var steps = new List<string>();
        if (lan.Count > 1)
            warnings.Add($"Multiple Intel LAN records present ({lan.Count}): replacing index {rec.Index} ({rec.Identity}); use index=<n> to select another.");
        foreach (string w in rep.Warnings) warnings.Add(w);
        if (rep.Entry.VendorId != rec.VendorId || rep.Entry.DeviceId != rec.DeviceId)
            warnings.Add($"Replacement PCIR identity {rep.Entry.VendorId:X4}:{rep.Entry.DeviceId:X4} differs from record {rec.Identity} (allowed).");

        int delta = newInner.Length - stream.Inner.Length;
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceSectionContent,
            Description = $"Replace CSM LAN option ROM [{rec.Index}] {rec.Identity} ({rec.Size:N0} -> {rep.Rom.Length:N0} B) in section '{scan.Node.Name}' ({scan.Node.Id})",
            TargetNodeId = scan.Node.Id,
            TargetSectionOffset = scan.Section.Off,
            Offset = 0,
            NewBytes = newInner,
            EnginePayload = scan.Node,
            Sequence = 1,
        });
        plan.Notes.Add($"CSM A062CF1F @0x{scan.File.Off:X8}: LAN oprom record [{rec.Index}] {rec.Identity} {rec.Size:N0} -> {rep.Rom.Length:N0} B; " +
                       $"inner {stream.Inner.Length:N0} -> {newInner.Length:N0} B ({delta:+#;-#;0} B); section {scan.SectionCodec} @0x{scan.Section.Off:X8}.");

        if (!NextModsHelpers.IsUnset(label))
        {
            string? labelWarning = TryAppendLabelOps(image, label, plan, steps);
            if (labelWarning != null) warnings.Add(labelWarning);
            foreach (string st in steps) plan.Notes.Add(st);
        }

        var result = new ModRecipeResult
        {
            Success = true,
            Summary = $"Scheduled CSM LAN option ROM replace [{rec.Index}] {rec.Identity} ({rec.Size:N0} -> {rep.Rom.Length:N0} B) in " +
                      $"{scan.SectionCodec} section @0x{scan.Section.Off:X8}; inner {stream.Inner.Length:N0} -> {newInner.Length:N0} B ({delta:+#;-#;0} B).",
            Plan = plan,
        };
        result.Warnings.AddRange(rep.Warnings);
        result.Warnings.Add("Replacement ROM is user-supplied - you are responsible for its licensing and provenance.");
        result.Warnings.Add("Legacy option ROMs only run from CSM / Legacy boot; the boot entry appears only in legacy/CSM boot (UEFI network boot unaffected).");
        foreach (string w in warnings)
            if (!result.Warnings.Contains(w)) result.Warnings.Add(w);
        result.RuntimeCommands.Clear();
        return result;
    }

    // ---------------------------------------------------------------- optional Setup label (best-effort)

    private static bool IsLanPrompt(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim();
        return n.Contains("LAN", StringComparison.OrdinalIgnoreCase)
            && (n.Contains("PXE", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Option ROM", StringComparison.OrdinalIgnoreCase)
                || n.Contains("OpROM", StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryAppendLabelOps(IFirmwareImage image, string label, FirmwarePatchPlan plan, List<string> steps)
    {
        if (image.Setup is not UefiSetupModel setup)
            return $"Setup label '{label}' skipped: image has no editable Setup HII model.";
        var q = setup.AllQuestions.FirstOrDefault(x => x.PromptStringId > 0 && IsLanPrompt(x.Name));
        if (q == null)
            return $"Setup label '{label}' skipped: no Intel LAN option ROM Setup item found.";
        if (setup.PendingEdits.Count > 0)
            return $"Setup label '{label}' skipped: Setup model already has pending edits.";
        try
        {
            if (!setup.RenameString(q.PromptStringId, label, out string msg))
                return $"Setup label not changed (best-effort): {msg}";
            var sp = setup.BuildPatchPlan();
            foreach (var op in sp.Operations)
                plan.Operations.Add(op);
            steps.Add($"Rename Setup item '{q.Name.Trim()}' (string 0x{q.PromptStringId:X4}) -> '{label}'.");
            plan.Notes.Add($"Setup label rename: {msg}");
            return null;
        }
        catch (Exception ex)
        {
            return $"Setup label not changed (best-effort): {ex.Message}";
        }
    }
}
