using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.Award;

/// <summary>
/// Award Modular BIOS 4.51PG / 4.60PG and Phoenix-Award BIOS 6.00PG engine (CBROM + MODBIN6 parity).
/// </summary>
public sealed class AwardEngine : IFirmwareEngine
{
    public string EngineName => "Award / Phoenix-Award Legacy BIOS Engine (CBROM / MODBIN6)";

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyPhoenixAward,
        FirmwareFamily.LegacyAward,
    };

    public int ProbeConfidence(ReadOnlySpan<byte> imageBytes, ContainerInfo container, out FirmwareFamily detectedFamily)
    {
        detectedFamily = FirmwareFamily.Unknown;
        if (imageBytes.Length < 0x10000) return 0;

        int payloadOff = container.PayloadLength > 0 ? container.PayloadOffset : 0;
        int payloadLen = container.PayloadLength > 0 ? container.PayloadLength : imageBytes.Length;
        if (payloadOff + payloadLen > imageBytes.Length || payloadLen < 0x10000) return 0;

        var rom = imageBytes.Slice(payloadOff, payloadLen);

        int firstLha = AwardLhaContainer.FindNextLhaOffset(rom, 0, Math.Min(rom.Length, 0x2000));
        if (firstLha < 0)
        {
            // Many Award images open with a 0xFF hole or a small loader, so the first LHA header can sit
            // far into the image (GA-X58A-UD3R F8a @0x80000, GA-990FXA-UD3 10e @0x340000). Widen the scan,
            // but only accept the hit when the Award boot block / Phoenix-Award signature is present.
            int wide = AwardLhaContainer.FindNextLhaOffset(rom, 0, rom.Length);
            if (wide >= 0)
            {
                int wbb = Math.Max(0, rom.Length - 0x20000);
                bool awardEvidence = LegacyBinaryHelpers.IndexOfAscii(rom, "Phoenix - Award", wbb) >= 0
                    || LegacyBinaryHelpers.IndexOfAscii(rom, "6.00PG", wbb) >= 0
                    || LegacyBinaryHelpers.IndexOfAscii(rom, "6.00P", wbb) >= 0
                    || LegacyBinaryHelpers.IndexOfAscii(rom, "Award BootBlock", wbb) >= 0
                    || LegacyBinaryHelpers.IndexOfAscii(rom, "Award Modular BIOS", wbb) >= 0
                    || LegacyBinaryHelpers.IndexOfAscii(rom, "*BBSS*", wbb) >= 0;
                if (awardEvidence) firstLha = wide;
            }
        }
        if (firstLha < 0) return 0;

        int bbStart = Math.Max(0, rom.Length - 0x20000);
        bool hasPhoenixAward = LegacyBinaryHelpers.IndexOfAscii(rom, "Phoenix - Award", bbStart) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "6.00PG", bbStart) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "6.00P", bbStart) >= 0;
        bool hasAwardBb = LegacyBinaryHelpers.IndexOfAscii(rom, "Award BootBlock", bbStart) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "Award Modular BIOS", bbStart) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "*BBSS*", bbStart) >= 0;

        bool parsedFirst = AwardLhaContainer.TryParseModuleAt(rom, firstLha, rom.Length, out var mod) && mod != null;
        if (!parsedFirst) return 0;

        bool is600 = hasPhoenixAward
            || mod!.Filename.Equals("original.tmp", StringComparison.OrdinalIgnoreCase)
            || mod.HasTrailing2ByteChecksum;

        detectedFamily = is600 ? FirmwareFamily.LegacyPhoenixAward : FirmwareFamily.LegacyAward;

        if (hasPhoenixAward || hasAwardBb) return 96;
        if (mod!.ModuleId == 0x5000 || mod.ModuleId == 0x4000 || mod.ModuleId == 0x4001) return 90;
        return 82;
    }

    public IFirmwareImage Load(byte[] rawBytes, string sourceName, ContainerInfo container, CodecRegistry codecs)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(codecs);

        ProbeConfidence(rawBytes, container, out var family);
        if (family == FirmwareFamily.Unknown)
            family = FirmwareFamily.LegacyPhoenixAward;

        int payloadOff = container.PayloadLength > 0 ? container.PayloadOffset : 0;
        int payloadLen = container.PayloadLength > 0 ? container.PayloadLength : rawBytes.Length;
        byte[] romBytes = payloadOff == 0 && payloadLen == rawBytes.Length
            ? (byte[])rawBytes.Clone()
            : rawBytes.AsSpan(payloadOff, payloadLen).ToArray();

        return new AwardImage(sourceName, family, rawBytes, romBytes, container, codecs, this);
    }
}

/// <summary>
/// Parsed Award / Phoenix-Award ROM image supporting CBROM module operations (Extract/Replace/Insert/Delete),
/// MODBIN6 Setup (`_ITEM.BIN` / `_EN_CODE.BIN` / BIOS Sign-On), EPA/AWBM logos, `NCPUCODE.BIN` microcode,
/// and 4-layer Award checksum verification &amp; rebuilding.
/// </summary>
public sealed class AwardImage : IFirmwareImage
{
    private readonly byte[] _romBytes;
    private readonly CodecRegistry _codecs;
    private readonly AwardEngine _engine;
    private readonly List<AwardModuleEntry> _modules;
    private readonly List<FlashRegion> _regions = new();
    private readonly List<string> _warnings = new();
    private readonly LegacyChecksumProfile _checksumProfile;
    private readonly AwardSetupModel? _setupModel;
    private readonly List<AwardNcpuCodeBlock> _ncpuCodeBlocks;
    private readonly List<LegacyByteRange> _unownedRegions;
    private readonly List<LegacyByteRange> _moduleFootprints;
    private readonly List<LegacyByteRange> _orphanChainBlocks;
    private readonly int _chainSpanStart;
    private readonly int _chainSpanEnd;
    private readonly int? _stockMainChecksumSlot;
    private readonly int? _stockGlobalChecksumSlot;

    private const int UnownedBlockHoleMinLength = 64;

    private readonly int _bootBlockOffset;
    private readonly int _bootBlockLength;
    private readonly bool _useTrailing2ByteChecksums;

    public AwardImage(
        string sourceName,
        FirmwareFamily family,
        byte[] originalFullBytes,
        byte[] romBytes,
        ContainerInfo container,
        CodecRegistry codecs,
        AwardEngine engine)
    {
        SourceName = sourceName;
        Family = family;
        RawBytes = originalFullBytes;
        _romBytes = romBytes;
        Container = container;
        _codecs = codecs;
        _engine = engine;

        _bootBlockLength = romBytes.Length >= 0x40000 ? 0x10000 : Math.Min(0x8000, romBytes.Length / 4);
        _bootBlockOffset = romBytes.Length - _bootBlockLength;

        _regions.Add(new FlashRegion
        {
            Kind = FlashRegionKind.Bios,
            Name = "Award LHA Module Chain Area",
            Offset = 0,
            Length = _bootBlockOffset,
            IsReadOnly = false,
            IsFixedAddress = false,
        });
        _regions.Add(new FlashRegion
        {
            Kind = FlashRegionKind.BootBlock,
            Name = $"Award BootBlock ({_bootBlockLength / 1024} KB, Immutable)",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            IsReadOnly = true,
            IsFixedAddress = true,
            Notes = "Contains Award BootBlock recovery code, LZH decompressor, and x86 Reset Vector.",
        });

        _modules = AwardLhaContainer.ScanChain(_romBytes, _bootBlockOffset);
        _useTrailing2ByteChecksums = _modules.Any(m => m.HasTrailing2ByteChecksum)
            || family == FirmwareFamily.LegacyPhoenixAward;

        _moduleFootprints = _modules
            .Select(m => new LegacyByteRange(m.RomOffset, m.RomOffset + Math.Max(0, m.TotalDiskFootprint)))
            .ToList();
        _chainSpanStart = _modules.Count > 0 ? _modules.Min(m => m.RomOffset) : 0;
        _chainSpanEnd = _modules.Count > 0 ? _modules.Max(m => m.RomOffset + Math.Max(0, m.TotalDiskFootprint)) : 0;
        _unownedRegions = LegacyRebuildInvariants.ComputeUnownedFirmwareRegions(
            _romBytes, _bootBlockOffset, _moduleFootprints, _chainSpanStart, _chainSpanEnd);
        _ncpuCodeBlocks = AwardLhaContainer.FindAlin16Blocks(_romBytes, _bootBlockOffset);
        // Safety net: LHA headers inside the chain span that the chain walk did not consume (unusual extended-header
        // shape, bad CRC, …) must never be overwritten by a relocating rebuild — protect them as fixed blocks.
        _orphanChainBlocks = AwardLhaContainer.FindOrphanLhaBlocks(
            _romBytes, _chainSpanStart, _chainSpanEnd, _moduleFootprints, _bootBlockOffset);
        _unownedRegions = LegacyRebuildInvariants.MergeRanges(_unownedRegions.Concat(_orphanChainBlocks), 0, _bootBlockOffset);
        if (_orphanChainBlocks.Count > 0)
            _warnings.Add($"Award chain span holds {_orphanChainBlocks.Count} LHA block(s) the chain walk did not parse " +
                          $"({string.Join(", ", _orphanChainBlocks.Take(4).Select(r => $"0x{r.Start:X}..0x{r.End:X}"))}); they are preserved verbatim and never overlapped.");

        foreach (var mod in _modules)
        {
            if (!mod.HeaderChecksumValid)
                _warnings.Add($"Award LHA header checksum mismatch on module '{mod.Filename}' (0x{mod.ModuleId:X4}) at 0x{mod.RomOffset:X}.");

            bool isOffsetSensitive = mod.IsFixedAddress
                || IsOffsetSensitiveAwardModule(mod.Filename);
            if (isOffsetSensitive)
            {
                _regions.Add(new FlashRegion
                {
                    Kind = FlashRegionKind.RomHole,
                    Name = mod.IsFixedAddress
                        ? $"Award Fixed Hole '{mod.Filename}' (0x{mod.ModuleId:X4})"
                        : $"Award Offset-Sensitive '{mod.Filename}' (MEMINIT/HT)",
                    Offset = mod.RomOffset,
                    Length = mod.TotalDiskFootprint,
                    IsReadOnly = mod.IsFixedAddress,
                    IsFixedAddress = true,
                    Notes = mod.IsFixedAddress ? null : "Preserves MEMINITENTRYPOINT / HT offset invariant.",
                });
            }
        }

        // Award 6.00PG boards keep firmware blocks OUTSIDE the LHA chain that no CBROM module declares: the AMD
        // AGESA block (`$AMD…`, e.g. 99FXAUD3.10e @0x200000..0x3302D4), the fixed-address NCPUCODE microcode block
        // (`*ALIN16*` footer, e.g. GA-X58A-UD3R @0x1D37DF..0x1E3FE0) and vendor OEM blobs. They are not module
        // footprints, so the rebuild must preserve them verbatim and never pack a relocated module over them.
        // The large ones are declared as fixed ROM holes so the verification step proves they stayed intact.
        var protectedBlockRanges = LegacyRebuildInvariants.MergeRanges(
            _unownedRegions.Where(r => r.Length >= UnownedBlockHoleMinLength)
                .Concat(_ncpuCodeBlocks.Select(b => new LegacyByteRange(b.Offset, b.EndOffset)))
                .Concat(_orphanChainBlocks),
            0, _bootBlockOffset);
        foreach (var range in protectedBlockRanges)
        {
            var alin = _ncpuCodeBlocks.FirstOrDefault(b => b.Offset >= range.Start && b.EndOffset <= range.End);
            _regions.Add(new FlashRegion
            {
                Kind = FlashRegionKind.RomHole,
                Name = alin != null
                    ? $"Award Fixed NCPUCODE Block (*ALIN16*, @0x{range.Start:X}, {range.Length:N0} B)"
                    : $"Award Unmatched Firmware Block (@0x{range.Start:X}, {range.Length:N0} B)",
                Offset = range.Start,
                Length = range.Length,
                IsReadOnly = true,
                IsFixedAddress = true,
                Notes = alin != null
                    ? $"Fixed-address NCPUCODE block: footer 0x{alin.FooterOffset:X}, {alin.FooterName}. Never relocated; same-size microcode swaps only."
                    : "Firmware block outside the LHA module chain (AGESA / vendor). Preserved verbatim during rebuild.",
            });
        }

        if (protectedBlockRanges.Count > 0)
            _warnings.Add($"Award image holds {protectedBlockRanges.Count} firmware block(s) outside the LHA module chain " +
                          $"({string.Join(", ", protectedBlockRanges.Take(4).Select(r => $"0x{r.Start:X}..0x{r.End:X}"))}); they are preserved verbatim by rebuild.");

        _checksumProfile = LegacyRebuildInvariants.ProfileStockRom(_romBytes, _bootBlockOffset, _bootBlockLength);
        // Prefer the stock checksum slots for the balance fix-ups: a zero-sum stock ROM usually carries its 8-bit
        // checksum in the last main-area byte (non-0xFF). Re-using that slot keeps the padding bytes around it erased.
        _stockMainChecksumSlot = _checksumProfile.MainAreaSum8Zero && _bootBlockOffset > 0 && _romBytes[_bootBlockOffset - 1] != 0xFF
            ? _bootBlockOffset - 1
            : null;
        _stockGlobalChecksumSlot = !_checksumProfile.MainAreaSum8Zero && !_checksumProfile.GlobalSum16LEZero
            && _checksumProfile.GlobalSum8Zero && _bootBlockOffset > 0 && _romBytes[_bootBlockOffset - 1] != 0xFF
            ? _bootBlockOffset - 1
            : null;
        RootNode = BuildFirmwareTree();
        Security = BuildSecurityReport();
        _setupModel = TryLoadSetupModel();
    }

    public string SourceName { get; }
    public FirmwareFamily Family { get; }
    public byte[] RawBytes { get; }
    public ContainerInfo Container { get; }
    public FirmwareNode RootNode { get; }
    public IReadOnlyList<FlashRegion> Regions => _regions;
    public IReadOnlyList<string> Warnings => _warnings;
    public ISetupModel? Setup => _setupModel;
    public SecurityReport? Security { get; }
    public IReadOnlyList<AwardModuleEntry> Modules => _modules;
    public int BootBlockOffset => _bootBlockOffset;
    public int BootBlockLength => _bootBlockLength;

    public (FirmwarePatchPlan Plan, PatchApplySummary Summary) ApplyPatchRules(IReadOnlyList<PatchRule> rules) =>
        LegacyPatchExecutor.BuildPatchPlan(this, rules);

    public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.EngineTag is AwardModuleEntry mod)
            return ReadModulePayload(mod, decompressed);
        if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= _romBytes.Length)
            return _romBytes.AsSpan(node.Offset, node.Length).ToArray();
        return null;
    }

    public byte[]? ReadModulePayload(AwardModuleEntry mod, bool decompressed = true)
    {
        if (!decompressed || mod.Codec == CodecId.Lh0 || mod.Codec == CodecId.None)
            return (byte[])mod.CompressedData.Clone();

        if (mod.DecompressedData != null)
            return (byte[])mod.DecompressedData.Clone();

        var dec = LegacyBinaryHelpers.DecodeModule(_codecs, mod.Codec, mod.CompressedData, mod.UncompressedSize, includeFramingHeader: false);
        if (!dec.Success)
        {
            _warnings.Add($"Failed to decompress Award module '{mod.Filename}' (0x{mod.ModuleId:X4}): {dec.Error}");
            return null;
        }

        ushort crc = Checksums.Crc16Arc(dec.Data);
        if (crc != mod.FileCrc16)
            _warnings.Add($"CRC-16 mismatch on '{mod.Filename}': header=0x{mod.FileCrc16:X4}, computed=0x{crc:X4}.");

        mod.DecompressedData = dec.Data;
        return (byte[])dec.Data.Clone();
    }

    public BuildResult Rebuild(FirmwarePatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var workingMods = _modules.Select(CloneModule).ToList();
        var rawPatches = new List<PatchOperation>();
        var editedProtectedRanges = new List<LegacyByteRange>();
        bool modelHasEdits = _setupModel != null && _setupModel.HasEdits;
        bool hasEdits = !plan.IsEmpty || modelHasEdits;

        // 1. Apply pending MODBIN6 Setup & Sign-On edits into Module 0x5000 (original.tmp) and real `_ITEM.BIN` rows
        if (modelHasEdits)
        {
            if (_setupModel!.HasOriginalTmpEdits)
            {
                var mainMod = workingMods.FirstOrDefault(m => m.ModuleId == 0x5000)
                    ?? workingMods.FirstOrDefault(m => m.Filename.Equals("original.tmp", StringComparison.OrdinalIgnoreCase));
                if (mainMod == null)
                    return BuildResult.Fail("Award Setup/Sign-On edits are pending but the System BIOS module (0x5000 / original.tmp) was not found.");

                byte[] updatedMain = _setupModel.GetUpdatedOriginalTmp();
                if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize("System BIOS (0x5000)", mainMod.UncompressedSize, updatedMain.Length, isCoreModule: true, out string? err))
                    return BuildResult.Fail(err!);

                if (!ReencodeAwardModule(mainMod, updatedMain, out string? encErr))
                    return BuildResult.Fail(encErr!);
            }

            if (_setupModel.HasItemBinEdits)
            {
                var itemMod = workingMods.FirstOrDefault(m => m.Filename.Equals("_ITEM.BIN", StringComparison.OrdinalIgnoreCase))
                    ?? workingMods.FirstOrDefault(m => m.ModuleId == 0x40B5);
                if (itemMod == null)
                    return BuildResult.Fail("Award `_ITEM.BIN` visibility edits are pending but the `_ITEM.BIN` module was not found.");

                byte[] updatedItem = _setupModel.GetUpdatedItemBin()!;
                if (!ReencodeAwardModule(itemMod, updatedItem, out string? itemErr))
                    return BuildResult.Fail(itemErr!);
            }
        }

        // 2. Apply explicit CBROM / PatchPlan operations
        foreach (var op in plan.Operations)
        {
            switch (op.Kind)
            {
                case PatchOperationKind.ReplaceNode:
                case PatchOperationKind.UpdateMicrocode:
                {
                    var target = workingMods.FirstOrDefault(m =>
                        string.Equals(m.NodeId, op.TargetNodeId, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                    {
                        // Fixed-address NCPUCODE block (`*ALIN16*` footer, outside the LHA chain): in-place swap only.
                        var block = _ncpuCodeBlocks.FirstOrDefault(b =>
                            string.Equals(b.NodeId, op.TargetNodeId, StringComparison.OrdinalIgnoreCase));
                        if (block != null)
                        {
                            if (op.NewBytes.Length != block.Length)
                                return BuildResult.Fail(
                                    $"Award fixed NCPUCODE block '{block.NodeId}' is {block.Length} bytes; a replacement must keep the " +
                                    $"exact length (got {op.NewBytes.Length}) — it is addressed by a fixed ROM offset.");
                            rawPatches.Add(new PatchOperation
                            {
                                Kind = PatchOperationKind.OverwriteBytes,
                                Offset = block.Offset,
                                PreviousBytes = _romBytes.AsSpan(block.Offset, block.Length).ToArray(),
                                NewBytes = op.NewBytes,
                                Description = op.Description,
                            });
                            editedProtectedRanges.Add(new LegacyByteRange(block.Offset, block.EndOffset));
                            break;
                        }
                        return BuildResult.Fail($"Award module '{op.TargetNodeId}' not found.");
                    }

                    var desc = AwardModuleCatalog.Describe(target.ModuleId, target.Filename);
                    if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize(
                            target.Filename, target.UncompressedSize, op.NewBytes.Length, desc.IsCoreSizeLocked, out string? sizeErr))
                        return BuildResult.Fail(sizeErr!);

                    if (!ReencodeAwardModule(target, op.NewBytes, out string? encErr))
                        return BuildResult.Fail(encErr!);
                    break;
                }

                case PatchOperationKind.InsertNode:
                {
                    (ushort modId, string fileName, bool preferUncompressed) = op.EnginePayload switch
                    {
                        ValueTuple<ushort, string, bool> t => t,
                        ValueTuple<ushort, string> t2 => (t2.Item1, t2.Item2, false),
                        ushort id => (id, $"MOD_{id:X4}.BIN", false),
                        _ => ((ushort)0x4002, "OEM0.BIN", false),
                    };

                    bool useLh5 = !preferUncompressed && _codecs.TryGet(CodecId.Lh5, out _);
                    CodecId codec = useLh5 ? CodecId.Lh5 : CodecId.Lh0;
                    var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, codec, op.NewBytes, includeFramingHeader: false);
                    if (!enc.Success)
                        return BuildResult.Fail($"Failed to encode inserted Award module '{fileName}': {enc.Error}");

                    workingMods.Add(new AwardModuleEntry
                    {
                        Index = workingMods.Count,
                        NodeId = $"AWD_{modId:X4}_{workingMods.Count}",
                        Method = useLh5 ? "-lh5-" : "-lh0-",
                        ModuleId = modId,
                        LoadOffset = 0x0000,
                        Filename = fileName,
                        LevelId = 1,
                        OsId = 0x20,
                        HasTrailing2ByteChecksum = _useTrailing2ByteChecksums,
                        CompressedSize = enc.Data.Length,
                        UncompressedSize = op.NewBytes.Length,
                        FileCrc16 = Checksums.Crc16Arc(op.NewBytes),
                        CompressedData = enc.Data,
                        DecompressedData = op.NewBytes,
                        IsModified = true,
                    });
                    break;
                }

                case PatchOperationKind.DeleteNode:
                {
                    var target = workingMods.FirstOrDefault(m =>
                        string.Equals(m.NodeId, op.TargetNodeId, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        return BuildResult.Fail($"Award module '{op.TargetNodeId}' not found for deletion.");

                    if (IsFixedOrOffsetSensitive(target))
                        return BuildResult.Fail(
                            $"Award module '{target.Filename}' (0x{target.ModuleId:X4}) at 0x{target.RomOffset:X} is fixed-address / " +
                            "offset-sensitive; it cannot be deleted because its address is hard-coded in the BootBlock / init code.");

                    var desc = AwardModuleCatalog.Describe(target.ModuleId, target.Filename);
                    if (desc.IsCoreSizeLocked && !plan.AllowProtectedRangeOverride)
                        return BuildResult.Fail($"Refusing to delete core Award module '{target.Filename}' (0x{target.ModuleId:X4}) without override.");

                    workingMods.Remove(target);
                    break;
                }

                case PatchOperationKind.OverwriteBytes:
                    rawPatches.Add(op);
                    break;

                case PatchOperationKind.UpdateSetupDefaults:
                    break;

                default:
                    return BuildResult.Fail($"Unsupported patch operation kind '{op.Kind}' for Award engine.");
            }
        }

        if (!hasEdits && rawPatches.Count == 0)
        {
            return new BuildResult
            {
                Success = true,
                OutputBytes = (byte[])RawBytes.Clone(),
                SizePreserved = true,
                ZeroShiftGapMode = true,
                Summary = "No edits pending; emitted byte-identical Award BIOS ROM.",
                Verification = LegacyRebuildInvariants.VerifyRebuiltRom(_romBytes, _romBytes, _checksumProfile, GetProtectedHoles(), null, false),
            };
        }

        // 3. Write the edited modules back with the smallest possible disturbance.
        //    Tier-1 (QC F2) writes every edited module into its EXISTING slot at the same RomOffset and leaves every
        //    other byte of the ROM untouched. Tier-2 relocates the movable LHA chain only when an edited module no
        //    longer fits its slot, and even then erases ONLY the old module footprints: every byte the chain does not
        //    own (AGESA `$AMD…`, fixed-address NCPUCODE `*ALIN16*`, vendor OEM blocks) is preserved verbatim (QC F1).
        var rebuilt = (byte[])_romBytes.Clone();
        var holes = GetProtectedHoles();
        var written = new List<(AwardModuleEntry Mod, int Offset, byte[] Bytes)>();
        bool usedInPlace = false;

        byte[] Serialize(AwardModuleEntry m)
        {
            if (!m.IsModified && m.RomOffset >= 0 && m.RomOffset + m.TotalDiskFootprint <= _romBytes.Length)
                return _romBytes.AsSpan(m.RomOffset, m.TotalDiskFootprint).ToArray(); // untouched LHA bytes verbatim

            byte[] uncomp = m.DecompressedData ?? ReadModulePayload(m, decompressed: true) ?? m.CompressedData;
            return AwardLhaContainer.SerializeModule(
                m.Filename,
                m.ModuleId,
                m.LoadOffset,
                uncomp,
                m.CompressedData,
                isCompressedLh5: m.Method == "-lh5-",
                includeTrailing2ByteChecksum: m.HasTrailing2ByteChecksum,
                levelId: m.LevelId);
        }

        // 3a. Fixed-address / offset-sensitive modules (ModuleId >= 0x8000, MEMINIT / HT.DLL / HT32GATE): the address is
        //     hard-coded in the BootBlock / init code, so the edit is written IN PLACE at the fixed RomOffset when it
        //     fits the existing footprint and rejected with an explicit error when it would grow (QC F3: previously
        //     these edits were silently dropped while the build still reported PASS).
        foreach (var mod in workingMods.Where(m => m.IsModified && IsFixedOrOffsetSensitive(m)))
        {
            var orig = _modules.FirstOrDefault(m => string.Equals(m.NodeId, mod.NodeId, StringComparison.OrdinalIgnoreCase));
            if (orig == null)
                return BuildResult.Fail(
                    $"Award module '{mod.Filename}' (0x{mod.ModuleId:X4}) is fixed-address / offset-sensitive and cannot be newly inserted.");

            if (mod.IsFixedAddress && !plan.AllowProtectedRangeOverride)
                return BuildResult.Fail(
                    $"Award module '{mod.Filename}' (0x{mod.ModuleId:X4}) is a fixed-address ROM hole; writing it requires AllowProtectedRangeOverride.");

            byte[] serialized = Serialize(mod);
            if (serialized.Length > orig.TotalDiskFootprint)
                return BuildResult.Fail(
                    $"Award module '{mod.Filename}' (0x{mod.ModuleId:X4}) sits at a fixed offset 0x{orig.RomOffset:X} " +
                    $"({orig.TotalDiskFootprint} B slot); the edited payload needs {serialized.Length} B and growing it would move " +
                    "the module off its hard-coded address. Refusing this edit.");
            if (orig.RomOffset < 0 || orig.RomOffset + orig.TotalDiskFootprint > _bootBlockOffset)
                return BuildResult.Fail($"Award fixed module '{mod.Filename}' at 0x{orig.RomOffset:X} is outside the module area.");

            rebuilt.AsSpan(orig.RomOffset, orig.TotalDiskFootprint).Fill(0xFF);
            serialized.CopyTo(rebuilt.AsSpan(orig.RomOffset));
            written.Add((mod, orig.RomOffset, serialized));
            editedProtectedRanges.Add(new LegacyByteRange(orig.RomOffset, orig.RomOffset + orig.TotalDiskFootprint));
        }

        // 3b. Movable LHA chain.
        var movable = workingMods.Where(m => !IsFixedOrOffsetSensitive(m)).ToList();
        bool sameChain = workingMods.Count == _modules.Count
            && workingMods.Zip(_modules).All(p => p.First.NodeId == p.Second.NodeId && p.First.RomOffset == p.Second.RomOffset);

        if (sameChain)
        {
            // Tier-1: every edited module must serialize into its existing footprint.
            var pending = new List<(AwardModuleEntry Mod, byte[] Bytes, int Offset, int OldFootprint)>();
            bool allFit = true;
            for (int i = 0; i < workingMods.Count && allFit; i++)
            {
                var mod = workingMods[i];
                if (!mod.IsModified || IsFixedOrOffsetSensitive(mod)) continue;
                byte[] serialized = Serialize(mod);
                int oldFootprint = _modules[i].TotalDiskFootprint;
                if (serialized.Length > oldFootprint || mod.RomOffset < 0 || mod.RomOffset + oldFootprint > _bootBlockOffset)
                    allFit = false;
                else
                    pending.Add((mod, serialized, mod.RomOffset, oldFootprint));
            }

            if (allFit)
            {
                usedInPlace = true;
                foreach (var (mod, bytes, offset, oldFootprint) in pending)
                {
                    rebuilt.AsSpan(offset, oldFootprint).Fill(0xFF);
                    bytes.CopyTo(rebuilt.AsSpan(offset));
                    written.Add((mod, offset, bytes));
                }
            }
        }

        if (!usedInPlace)
        {
            // Tier-2: relayout of the movable chain. Erase ONLY the stock footprints of the relocated modules and place
            // them into protected-free intervals; anchored fixed/offset-sensitive modules stay at their stock offset
            // and firmware blocks outside the chain (AGESA / NCPUCODE / orphan LHA blocks) are never overlapped.
            var packProtected = new List<LegacyByteRange>();
            packProtected.AddRange(holes.Select(h => new LegacyByteRange(h.Offset, h.EndOffset)));
            packProtected.AddRange(_unownedRegions);
            foreach (var orig in _modules.Where(IsFixedOrOffsetSensitive))
                packProtected.Add(new LegacyByteRange(orig.RomOffset, orig.RomOffset + orig.TotalDiskFootprint));

            var intervals = LegacyRebuildInvariants.ComputeMovableIntervals(_bootBlockOffset, packProtected);
            if (intervals.Count == 0)
                return BuildResult.Fail("Award image has no free space outside the BootBlock, fixed holes and unmatched firmware blocks.");

            foreach (var orig in _modules.Where(m => !IsFixedOrOffsetSensitive(m)))
            {
                if (orig.RomOffset < 0) continue;
                int end = Math.Min(_bootBlockOffset, orig.RomOffset + orig.TotalDiskFootprint);
                if (end > orig.RomOffset)
                    rebuilt.AsSpan(orig.RomOffset, end - orig.RomOffset).Fill(0xFF);
            }

            // Chain order = physical module order. Anchored modules (fixed-address / MEMINIT / HT) keep their stock
            // offset; the others are placed sequentially into the protected-free intervals, keeping the stock
            // inter-module gap sizes so unaffected modules after an anchor stay at their stock offset.
            var orderedMods = new List<(AwardModuleEntry Mod, byte[] Bytes, int PrePad)>();
            for (int i = 0; i < workingMods.Count; i++)
            {
                var m = workingMods[i];
                int pad = 0;
                if (i > 0)
                {
                    var prev = workingMods[i - 1];
                    pad = m.RomOffset - (prev.RomOffset + prev.TotalDiskFootprint);
                    if (pad < 0 || pad > 4096) pad = 0;
                }
                orderedMods.Add((m, Serialize(m), IsFixedOrOffsetSensitive(m) ? 0 : pad));
            }
            long chainLength = orderedMods.Where(o => !IsFixedOrOffsetSensitive(o.Mod)).Sum(o => (long)o.Bytes.Length + o.PrePad);
            if (chainLength > _bootBlockOffset)
                return BuildResult.Fail($"Insufficient ROM space to pack the Award LHA chain ({chainLength} bytes).");

            // Walk the chain from `startCursor`. Running into an anchor reports the overflow so the caller can start
            // lower and absorb the growth before that anchor (keeps the anchor and everything after it at stock).
            bool TryPlace(int startCursor, out List<(AwardModuleEntry Mod, byte[] Bytes, int Offset)> placement, out int overflow)
            {
                placement = new List<(AwardModuleEntry, byte[], int)>();
                overflow = 0;
                int ivIdx = 0;
                int cursor = startCursor;
                for (int i = 0; i < orderedMods.Count; i++)
                {
                    var (mod, bytes, prePad) = orderedMods[i];
                    if (IsFixedOrOffsetSensitive(mod))
                    {
                        int anchor = mod.RomOffset;
                        if (cursor > anchor)
                        {
                            overflow = cursor - anchor;
                            return false;
                        }
                        placement.Add((mod, bytes, anchor));
                        cursor = anchor + bytes.Length;
                        while (ivIdx < intervals.Count && intervals[ivIdx].End <= cursor) ivIdx++;
                        continue;
                    }

                    // A movable module must never be placed past the next anchor: the chain order is the physical order.
                    int nextAnchor = int.MaxValue;
                    for (int j = i + 1; j < orderedMods.Count; j++)
                    {
                        if (IsFixedOrOffsetSensitive(orderedMods[j].Mod)) { nextAnchor = orderedMods[j].Mod.RomOffset; break; }
                    }

                    bool placed = false;
                    while (ivIdx < intervals.Count)
                    {
                        if (intervals[ivIdx].Start >= nextAnchor) break;
                        int pos = Math.Max(cursor + prePad, intervals[ivIdx].Start);
                        int limitEnd = Math.Min(intervals[ivIdx].End, nextAnchor);
                        if (pos + bytes.Length <= limitEnd)
                        {
                            placement.Add((mod, bytes, pos));
                            cursor = pos + bytes.Length;
                            placed = true;
                            break;
                        }
                        ivIdx++;
                    }
                    if (!placed)
                    {
                        // Report the exact deficit of the segment that precedes the next anchor so the caller can start
                        // that segment lower and absorb the growth before the anchor.
                        if (nextAnchor != int.MaxValue)
                            overflow = (int)Math.Max(1, (long)cursor + prePad + bytes.Length - nextAnchor);
                        return false;
                    }
                }
                return true;
            }

            List<(AwardModuleEntry Mod, byte[] Bytes, int Offset)>? chosen = null;
            int stockStart = _modules.Count > 0 ? _modules.Min(m => m.RomOffset) : 0;
            int candidate = stockStart;
            for (int attempt = 0; attempt < 6 && chosen == null; attempt++)
            {
                if (TryPlace(candidate, out var placement, out int overflow))
                {
                    chosen = placement;
                    break;
                }
                if (overflow <= 0) break;
                candidate -= overflow;
            }

            if (chosen == null)
            {
                // Fallback: try the top of each protected-free interval, highest first, so the chain stays as close
                // to its stock region as the fixed blocks allow.
                foreach (var iv in intervals.OrderByDescending(v => v.End))
                {
                    long top = (long)iv.End - chainLength;
                    if (top < iv.Start) continue;
                    if (TryPlace((int)top, out var placement, out _))
                    {
                        chosen = placement;
                        break;
                    }
                }
            }
            if (chosen == null)
            {
                foreach (var iv in intervals)
                {
                    if (TryPlace(iv.Start, out var placement, out _))
                    {
                        chosen = placement;
                        break;
                    }
                }
            }
            if (chosen == null)
                return BuildResult.Fail(
                    $"Insufficient ROM space to pack the Award LHA chain ({chainLength} bytes) outside the BootBlock, fixed holes " +
                    "and unmatched firmware blocks.");

            foreach (var (mod, bytes, offset) in chosen)
            {
                mod.RomOffset = offset;
                bytes.CopyTo(rebuilt.AsSpan(offset));
                written.Add((mod, offset, bytes));
            }
        }

        // Apply raw byte patches
        foreach (var op in rawPatches)
        {
            if (op.Offset < 0 || op.Offset + op.NewBytes.Length > rebuilt.Length)
                return BuildResult.Fail($"Raw byte patch at 0x{op.Offset:X} exceeds ROM bounds.");
            op.NewBytes.CopyTo(rebuilt.AsSpan(op.Offset));
            editedProtectedRanges.Add(new LegacyByteRange(op.Offset, op.Offset + op.NewBytes.Length));
        }

        // 4. Balance global / main Award checksums (recording exactly which bytes the balance fix-ups changed)
        var beforeBalance = (byte[])rebuilt.Clone();
        LegacyRebuildInvariants.BalanceChecksums(rebuilt, _checksumProfile, preferredMainChecksum8Offset: _stockMainChecksumSlot, preferredGlobalChecksum8Offset: _stockGlobalChecksumSlot);
        var balanceRanges = LegacyRebuildInvariants.DiffChangedRanges(beforeBalance, rebuilt);

        // 5. Full post-rebuild verification + re-parse round-trip. Holes that were edited on purpose (fixed-address
        //    module / NCPUCODE block edits) are validated by the ModifiedTargetsWritten check instead of equality.
        var verifyHoles = holes
            .Where(h => !editedProtectedRanges.Any(r => h.Offset < r.End && h.EndOffset > r.Start))
            .ToList();
        var verification = LegacyRebuildInvariants.VerifyRebuiltRom(
            _romBytes,
            rebuilt,
            _checksumProfile,
            verifyHoles,
            allowedBootBlockChecksumOffsets: null,
            plan.AllowProtectedRangeOverride,
            reparseVerifier: bytes =>
            {
                try
                {
                    var reparsed = (AwardImage)_engine.Load(bytes, SourceName, new ContainerInfo { PayloadOffset = 0, PayloadLength = bytes.Length }, _codecs);
                    bool countOk = reparsed.Modules.Count == workingMods.Count;
                    bool hdrsOk = reparsed.Modules.All(m => m.HeaderChecksumValid);
                    bool ok = countOk && hdrsOk;
                    return new VerificationCheck
                    {
                        Name = "AwardLhaFullReparse",
                        Passed = ok,
                        Detail = ok
                            ? $"Re-parsed {reparsed.Modules.Count} Award LHA module(s); all header checksums valid."
                            : $"Reparse failed (count {reparsed.Modules.Count}/{workingMods.Count}, hdrsOk={hdrsOk}).",
                    };
                }
                catch (Exception ex)
                {
                    return new VerificationCheck { Name = "AwardLhaFullReparse", Passed = false, Detail = ex.Message };
                }
            });

        // 6. Rebuild-region invariants (QC F1/F3): every stock byte the module chain does not own is preserved, and every
        //    rewritten module really landed on disk (no silent drop of fixed-address / offset-sensitive edits).
        var allowed = new List<LegacyByteRange>();
        allowed.AddRange(_moduleFootprints);
        foreach (var (_, offset, bytes) in written) allowed.Add(new LegacyByteRange(offset, offset + bytes.Length));
        foreach (var op in rawPatches) allowed.Add(new LegacyByteRange(op.Offset, op.Offset + op.NewBytes.Length));
        allowed.AddRange(balanceRanges);

        var stockPreserved = LegacyRebuildInvariants.VerifyStockBytesPreserved(_romBytes, rebuilt, _bootBlockOffset, allowed);
        verification.Checks.Add(stockPreserved);
        if (!stockPreserved.Passed)
            verification.Errors.Add($"Rebuild region invariant failed: {stockPreserved.Detail}");

        var notWritten = written
            .Where(w => !rebuilt.AsSpan(w.Offset, w.Bytes.Length).SequenceEqual(w.Bytes))
            .ToList();
        bool targetsOk = notWritten.Count == 0;
        verification.Checks.Add(new VerificationCheck
        {
            Name = "ModifiedTargetsWritten",
            Passed = targetsOk,
            Detail = targetsOk
                ? $"{written.Count} rewritten Award module(s) verified on disk at their target offset(s)."
                : $"Edited target(s) were not written as intended: {string.Join(", ", notWritten.Take(4).Select(w => $"'{w.Mod.ModuleId:X4} {w.Mod.Filename}' @0x{w.Offset:X}"))}.",
        });
        if (!targetsOk)
            verification.Errors.Add("One or more edited Award modules were silently dropped (the payload at its target offset did not change).");

        if (!verification.Passed)
            return new BuildResult
            {
                Success = false,
                Error = string.Join("; ", verification.Errors),
                Verification = verification,
                SizePreserved = rebuilt.Length == _romBytes.Length,
                ZeroShiftGapMode = usedInPlace,
            };

        byte[] finalOut = rebuilt;
        LegacyBinaryHelpers.RewrapIfNeeded(Container, RawBytes, ref finalOut, plan.RewrapOuterContainer);

        // Intended-range declarations for the CLI post-write verifier (QC F5): model-owned Setup / Sign-On edits mutate
        // module 0x5000 without a plan operation, and the checksum balance touches a padding byte; declare both so
        // `setup ...` edits are not reported as "0 intended edit range(s) + N stray change(s)". These
        // UpdateSetupDefaults operations are declarative only — the Award rebuild ignores them.
        if (modelHasEdits)
        {
            var declaredRanges = new List<LegacyByteRange>();
            if (!usedInPlace && written.Count > 0)
            {
                // The chain had to be relaid out because an edited module outgrew its slot: cover the stock and the
                // new chain span (the module layout shift the rebuild itself verified with StockBytesPreserved).
                int newStart = written.Min(w => w.Offset);
                int newEnd = written.Max(w => w.Offset + w.Bytes.Length);
                declaredRanges.Add(new LegacyByteRange(
                    Math.Min(_chainSpanStart, newStart),
                    Math.Max(_chainSpanEnd, newEnd)));
            }
            else
            {
                foreach (var (mod, offset, bytes) in written)
                {
                    declaredRanges.Add(new LegacyByteRange(offset, offset + bytes.Length));
                    var orig = _modules.FirstOrDefault(o => string.Equals(o.NodeId, mod.NodeId, StringComparison.OrdinalIgnoreCase));
                    if (orig != null) declaredRanges.Add(new LegacyByteRange(orig.RomOffset, orig.RomOffset + orig.TotalDiskFootprint));
                }
            }
            declaredRanges.AddRange(balanceRanges);

            foreach (var range in LegacyRebuildInvariants.MergeRanges(declaredRanges, 0, _bootBlockOffset))
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateSetupDefaults,
                    TargetSectionOffset = range.Start,
                    NewBytes = new byte[Math.Max(1, range.Length)],
                    Description = $"Award Setup/Sign-On edit range @0x{range.Start:X}..0x{range.End:X}.",
                });
            }
        }

        return new BuildResult
        {
            Success = true,
            OutputBytes = finalOut,
            SizePreserved = finalOut.Length == RawBytes.Length,
            ZeroShiftGapMode = usedInPlace,
            Summary = usedInPlace
                ? $"Rebuilt Award BIOS ROM in place ({workingMods.Count} LHA modules, {written.Count} rewritten, 4-layer checksums verified)."
                : $"Rebuilt Award BIOS ROM (relayout: {workingMods.Count} LHA modules, {written.Count} rewritten, chain @0x{written.DefaultIfEmpty().Min(w => w.Offset):X}, 4-layer checksums verified).",
            Verification = verification,
        };
    }

    private FirmwareNode BuildFirmwareTree()
    {
        var root = new FirmwareNode
        {
            Id = "ROOT",
            Kind = FirmwareNodeKind.Root,
            Name = $"{SourceName} ({Family})",
            Offset = 0,
            Length = _romBytes.Length,
        };
        root.Metadata["Family"] = Family.ToString();
        root.Metadata["RomSize"] = $"{_romBytes.Length} bytes ({_romBytes.Length / 1024} KB)";

        var chainNode = new FirmwareNode
        {
            Id = "AWARD_MODULES",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"Award LHA Module Chain ({_modules.Count} modules)",
            Offset = 0,
            Length = _bootBlockOffset,
        };
        root.AddChild(chainNode);

        foreach (var mod in _modules)
        {
            var desc = AwardModuleCatalog.Describe(mod.ModuleId, mod.Filename);
            var node = new FirmwareNode
            {
                Id = mod.NodeId,
                Kind = desc.NodeKind,
                Name = $"0x{mod.ModuleId:X4} ({desc.CbRomSwitch}) — {mod.Filename}",
                Subtype = desc.Description,
                Offset = mod.RomOffset,
                HeaderLength = mod.TotalHeaderLength,
                Length = mod.CompressedSize,
                UncompressedLength = mod.UncompressedSize,
                Codec = mod.Codec,
                ModuleId = $"0x{mod.ModuleId:X4}",
                IsFixedAddress = mod.IsFixedAddress,
                IsProtected = desc.IsCoreSizeLocked,
                EngineTag = mod,
            };
            node.Metadata["Method"] = mod.Method;
            node.Metadata["FileCRC16"] = $"0x{mod.FileCrc16:X4}";
            node.Metadata["HeaderChecksum"] = mod.HeaderChecksumValid ? $"0x{mod.HeaderChecksum:X2} (OK)" : $"0x{mod.HeaderChecksum:X2} (BAD)";
            node.Metadata["LoadSegOff"] = $"0x{mod.ModuleId:X4}:0x{mod.LoadOffset:X4}";
            chainNode.AddChild(node);
        }

        // Fixed-address NCPUCODE microcode blocks terminated by an `*ALIN16*` footer (outside the LHA chain, e.g.
        // GA-X58A-UD3R F8a @0x1D37DF with 8 Intel microcodes). Exposed as MicrocodeBank nodes so AwardMicrocodeEngine
        // scans/swaps them and so the rebuild treats them as protected fixed blocks.
        foreach (var block in _ncpuCodeBlocks)
        {
            var node = new FirmwareNode
            {
                Id = block.NodeId,
                Kind = FirmwareNodeKind.MicrocodeBank,
                Name = $"NCPUCODE (*ALIN16*) @0x{block.Offset:X} ({block.FooterName}, {block.Length:N0} B)",
                Subtype = "Fixed-address NCPUCODE block (outside LHA chain)",
                Offset = block.Offset,
                Length = block.Length,
                UncompressedLength = block.Length,
                Codec = CodecId.None,
                ModuleId = "0x4001",
                IsFixedAddress = true,
                IsProtected = true,
                EngineTag = block,
            };
            node.Metadata["Footer"] = $"0x{block.FooterOffset:X}";
            node.Metadata["FooterName"] = block.FooterName;
            chainNode.AddChild(node);
        }

        root.AddChild(new FirmwareNode
        {
            Id = "AWARD_BOOTBLOCK",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"Award BootBlock ({_bootBlockLength / 1024} KB)",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            IsFixedAddress = true,
            IsProtected = true,
        });

        return root;
    }

    private SecurityReport BuildSecurityReport()
    {
        var report = new SecurityReport();
        report.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "Award BootBlock & Reset Vector",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            Severity = SecuritySeverity.CriticalBrickRisk,
            Reason = "Contains Award BootBlock recovery & LZH decompressor; immutable during normal rebuild.",
        });

        foreach (var hole in GetProtectedHoles())
        {
            report.ProtectedRanges.Add(new ProtectedRange
            {
                Name = hole.Name,
                Offset = hole.Offset,
                Length = hole.Length,
                Severity = SecuritySeverity.Danger,
                Reason = "Award fixed-address ROM Hole.",
            });
        }

        return report;
    }

    private AwardSetupModel? TryLoadSetupModel()
    {
        var mainMod = _modules.FirstOrDefault(m => m.ModuleId == 0x5000)
            ?? _modules.FirstOrDefault(m => m.Filename.Equals("original.tmp", StringComparison.OrdinalIgnoreCase));
        if (mainMod == null) return null;

        byte[]? data = ReadModulePayload(mainMod, decompressed: true);
        if (data == null) return null;

        var extEn = _modules.FirstOrDefault(m => m.Filename.Equals("_EN_CODE.BIN", StringComparison.OrdinalIgnoreCase));
        var extItem = _modules.FirstOrDefault(m => m.Filename.Equals("_ITEM.BIN", StringComparison.OrdinalIgnoreCase));
        byte[]? extEnData = extEn != null ? ReadModulePayload(extEn, decompressed: true) : null;
        byte[]? extItemData = extItem != null ? ReadModulePayload(extItem, decompressed: true) : null;

        // Phoenix-Award 6.00PG keeps the setup tables in separate CBROM modules: `_ITEM.BIN` (0x40B5, 25-byte
        // MenuItem rows) and `_EN_CODE.BIN` (0x4029, string dictionary). The model decodes the real `_ITEM.BIN`
        // rows and writes visibility edits back into that module; the string dictionary's string base is not
        // calibrated, so item names fall back to their label UID. Builds without `_ITEM.BIN` (e.g. GA-X58A-UD3R
        // F8a, which only has `_EN_CODE.BIN`) expose no setup items — say so instead of pretending they are editable.
        if (extItem == null && extEn != null)
            _warnings.Add("Award build has no `_ITEM.BIN` module (only `_EN_CODE.BIN` strings): Setup item visibility/unlock is not available for this image.");

        var model = new AwardSetupModel(Family, data, $"{SourceName} [{mainMod.Filename}]", extEnData, extItemData);
        if (extItem != null && model.RealItemRecordCount == 0)
            _warnings.Add("Award `_ITEM.BIN` module found but no well-formed 25-byte MenuItem rows were decoded; Setup item unlock is unavailable.");
        return model.AllQuestions.Count > 0 || !string.IsNullOrEmpty(model.SignOnMessage) ? model : null;
    }

    private bool ReencodeAwardModule(AwardModuleEntry mod, byte[] newUncompressed, out string? error)
    {
        var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, mod.Codec, newUncompressed, includeFramingHeader: false);
        if (!enc.Success)
        {
            error = $"Failed to encode Award module '{mod.Filename}' ({mod.Codec}): {enc.Error}";
            return false;
        }

        mod.UncompressedSize = newUncompressed.Length;
        mod.CompressedSize = enc.Data.Length;
        mod.FileCrc16 = Checksums.Crc16Arc(newUncompressed);
        mod.CompressedData = enc.Data;
        mod.DecompressedData = newUncompressed;
        mod.IsModified = true;
        error = null;
        return true;
    }

    private List<FlashRegion> GetProtectedHoles() =>
        _regions.Where(r => r.Kind == FlashRegionKind.RomHole).ToList();

    internal static bool IsFixedOrOffsetSensitive(AwardModuleEntry mod) =>
        mod.IsFixedAddress || IsOffsetSensitiveAwardModule(mod.Filename);

    internal static bool IsOffsetSensitiveAwardModule(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename)) return false;
        return filename.Contains("MINIT", StringComparison.OrdinalIgnoreCase)
            || filename.Contains("MEMINIT", StringComparison.OrdinalIgnoreCase)
            || filename.Equals("HT.DLL", StringComparison.OrdinalIgnoreCase)
            || filename.Contains("HT32GATE", StringComparison.OrdinalIgnoreCase);
    }

    private static AwardModuleEntry CloneModule(AwardModuleEntry src) => new()
    {
        Index = src.Index,
        NodeId = src.NodeId,
        RomOffset = src.RomOffset,
        BaseHeaderSize = src.BaseHeaderSize,
        TotalHeaderLength = src.TotalHeaderLength,
        HeaderChecksum = src.HeaderChecksum,
        HeaderChecksumValid = src.HeaderChecksumValid,
        Method = src.Method,
        SkipSize = src.SkipSize,
        CompressedSize = src.CompressedSize,
        UncompressedSize = src.UncompressedSize,
        LoadOffset = src.LoadOffset,
        ModuleId = src.ModuleId,
        Attribute = src.Attribute,
        LevelId = src.LevelId,
        Filename = src.Filename,
        FileCrc16 = src.FileCrc16,
        OsId = src.OsId,
        HasTrailing2ByteChecksum = src.HasTrailing2ByteChecksum,
        TrailingChecksum = src.TrailingChecksum,
        RawHeader = (byte[])src.RawHeader.Clone(),
        CompressedData = (byte[])src.CompressedData.Clone(),
        DecompressedData = src.DecompressedData != null ? (byte[])src.DecompressedData.Clone() : null,
        IsModified = src.IsModified,
    };
}
