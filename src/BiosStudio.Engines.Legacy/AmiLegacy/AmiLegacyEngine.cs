using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Legacy AMI BIOS engine supporting real AMIBIOS8 Core 8.00 (`AMIBIOSC0800`, 20B linked modules,
/// AMI-LH5 8-byte framing, `1B` SLAB, `21` GNAL strings, `06` `_AMIDMI_`, `11` microcode, `20` PCI OpROM,
/// `0E`/`3C` GIF logos, `55` PE32 Memory Init, `$BCS` 32-bit BootBlock checksum, and 4 MB dual-2MB mirrored ROMs)
/// as well as AMIBIOS6 (AMI95).
/// </summary>
public sealed class AmiLegacyEngine : IFirmwareEngine
{
    public string EngineName => "Legacy AMI BIOS Engine (AMIBIOS6 / AMIBIOS8)";

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyAmiBios8,
        FirmwareFamily.LegacyAmiBios6,
    };

    public int ProbeConfidence(ReadOnlySpan<byte> imageBytes, ContainerInfo container, out FirmwareFamily detectedFamily)
    {
        detectedFamily = FirmwareFamily.Unknown;
        if (imageBytes.Length < 0x10000) return 0;

        int payloadOff = container.PayloadLength > 0 ? container.PayloadOffset : 0;
        int payloadLen = container.PayloadLength > 0 ? container.PayloadLength : imageBytes.Length;
        if (payloadOff + payloadLen > imageBytes.Length || payloadLen < 0x10000) return 0;

        var rom = imageBytes.Slice(payloadOff, payloadLen);
        if (IsMirrored4MbAmiRom(rom))
            rom = rom.Slice(0x200000, 0x200000);

        int bbSearchStart = Math.Max(0, rom.Length - 0x20000);
        int amibiosc0800 = LegacyBinaryHelpers.IndexOfAscii(rom, "AMIBIOSC0800", 0);
        int amibioscOff = amibiosc0800 >= 0
            ? amibiosc0800
            : LegacyBinaryHelpers.IndexOfAscii(rom, "AMIBIOSC", bbSearchStart);
        if (amibioscOff < 0)
            amibioscOff = LegacyBinaryHelpers.IndexOfAscii(rom, "AMIBIOSC", 0);

        bool hasAmiboot = LegacyBinaryHelpers.IndexOfAscii(rom, "AMIBOOT.ROM", bbSearchStart) >= 0;
        bool hasBcs = LegacyBinaryHelpers.IndexOfAscii(rom, "$BCS", bbSearchStart) >= 0;
        bool hasAmiCopy = LegacyBinaryHelpers.IndexOfAscii(rom, "AMIBIOS", bbSearchStart) >= 0;

        if (amibioscOff >= 0)
        {
            if (amibioscOff + 12 <= rom.Length)
            {
                string ver = Encoding.ASCII.GetString(rom.Slice(amibioscOff + 8, 4));
                if (ver.StartsWith("08", StringComparison.Ordinal))
                {
                    detectedFamily = FirmwareFamily.LegacyAmiBios8;
                    return (hasAmiboot || hasBcs) ? 97 : 94;
                }
                if (ver.StartsWith("06", StringComparison.Ordinal) || ver.StartsWith("07", StringComparison.Ordinal))
                {
                    detectedFamily = FirmwareFamily.LegacyAmiBios6;
                    return hasAmiboot ? 95 : 91;
                }
            }

            detectedFamily = FirmwareFamily.LegacyAmiBios8;
            return hasAmiboot ? 90 : 84;
        }

        if (hasAmiboot && hasAmiCopy)
        {
            detectedFamily = FirmwareFamily.LegacyAmiBios8;
            return 78;
        }

        return 0;
    }

    public IFirmwareImage Load(byte[] rawBytes, string sourceName, ContainerInfo container, CodecRegistry codecs)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(codecs);

        ProbeConfidence(rawBytes, container, out var family);
        if (family == FirmwareFamily.Unknown)
            family = FirmwareFamily.LegacyAmiBios8;

        int payloadOff = container.PayloadLength > 0 ? container.PayloadOffset : 0;
        int payloadLen = container.PayloadLength > 0 ? container.PayloadLength : rawBytes.Length;
        byte[] romBytes = payloadOff == 0 && payloadLen == rawBytes.Length
            ? (byte[])rawBytes.Clone()
            : rawBytes.AsSpan(payloadOff, payloadLen).ToArray();

        return new AmiLegacyImage(sourceName, family, rawBytes, romBytes, container, codecs, this);
    }

    /// <summary>
    /// Detects 4 MB dual-2MB mirrored AMIBIOS8 SPI images (e.g., P5E3 Pro W25Q32BV 4 MB ROM where
    /// `[0..2MB)` and `[2MB..4MB)` hold identical copies or `$BCS` exists in both 2 MB halves).
    /// </summary>
    public static bool IsMirrored4MbAmiRom(ReadOnlySpan<byte> rom)
    {
        if (rom.Length != 0x400000) return false;
        if (rom.Slice(0, 0x200000).SequenceEqual(rom.Slice(0x200000, 0x200000)))
            return LegacyBinaryHelpers.IndexOfAscii(rom.Slice(0, 0x200000), "AMIBIOSC") >= 0;

        bool bcsLower = LegacyBinaryHelpers.IndexOfAscii(rom.Slice(0x1F0000, 0x10000), "$BCS") >= 0;
        bool bcsUpper = LegacyBinaryHelpers.IndexOfAscii(rom.Slice(0x3F0000, 0x10000), "$BCS") >= 0;
        bool rootLower = LegacyBinaryHelpers.IndexOfAscii(rom.Slice(0, 0x1F0000), "AMIBIOSC0800") >= 0;
        bool rootUpper = LegacyBinaryHelpers.IndexOfAscii(rom.Slice(0x200000, 0x1F0000), "AMIBIOSC0800") >= 0;
        return bcsLower && bcsUpper && rootLower && rootUpper;
    }

    /// <summary>
    /// Creates a 4 MB dual-2MB mirrored AMIBIOS8 SPI flash image from a 2 MB ROM (CPU fetches upper 2 MB
    /// `0x200000..0x3FFFFF`, lower 2 MB mirrors it verbatim for programmer/board compatibility).
    /// </summary>
    public static byte[] BuildMirrored4MbRom(ReadOnlySpan<byte> rom2Mb)
    {
        if (rom2Mb.Length != 0x200000)
            throw new ArgumentException($"Expected 2 MB (0x200000 byte) AMIBIOS8 ROM, got {rom2Mb.Length} bytes.", nameof(rom2Mb));

        var mirrored = new byte[0x400000];
        rom2Mb.CopyTo(mirrored.AsSpan(0, 0x200000));
        rom2Mb.CopyTo(mirrored.AsSpan(0x200000, 0x200000));
        return mirrored;
    }

    /// <summary>
    /// Recalculates the AMIBIOS8 `$BCS` 32-bit additive zero-sum checksum dword inside the top 64 KB BootBlock bank.
    /// Returns true if `$BCS` was found and updated.
    /// </summary>
    public static bool FixBootBlockBcsChecksum(Span<byte> rom, int bootBlockOffset, int bootBlockLength, out int bcsChecksumOffset)
    {
        bcsChecksumOffset = -1;
        if (bootBlockOffset < 0 || bootBlockLength < 0x10000 || bootBlockOffset + bootBlockLength > rom.Length)
            return false;

        int bankStart = rom.Length - 0x10000;
        var bank = rom.Slice(bankStart, 0x10000);
        int rel = LegacyBinaryHelpers.IndexOfAscii(bank, "$BCS");
        if (rel < 0 || rel + 8 > bank.Length || ((rel + 4) & 3) != 0)
            return false;

        BinaryPrimitives.WriteUInt32LittleEndian(bank.Slice(rel + 4, 4), 0u);
        uint sum = Checksums.Sum32LE(bank);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.Slice(rel + 4, 4), unchecked(0u - sum));
        bcsChecksumOffset = bankStart + rel + 4;
        return true;
    }
}

/// <summary>
/// Parsed AMIBIOS6 / AMIBIOS8 image supporting real Core 8.00 module operations (Extract/Replace/Insert/Delete),
/// AMI-LH5 8-byte framing, `GNAL` Setup strings, `_AMIDMI_` DMI, Intel microcode, GIF/BMP logos, `$BCS` checksum,
/// 4 MB dual-2MB mirrored ROMs, and 7-invariant anti-brick rebuilding.
/// </summary>
public sealed class AmiLegacyImage : IFirmwareImage
{
    private readonly byte[] _romBytes;          // Working 2 MB (or native size) ROM bytes
    private readonly bool _isMirrored4Mb;       // True when input was a 4 MB mirrored 2x2MB AMIBIOS8 image
    private readonly CodecRegistry _codecs;
    private readonly AmiLegacyEngine _engine;
    private readonly List<AmiModuleEntry> _modules = new();
    private readonly List<AmiModuleEntry> _ebblkModules = new();
    private readonly List<FlashRegion> _regions = new();
    private readonly List<string> _warnings = new();
    private readonly LegacyChecksumProfile _checksumProfile;
    private readonly AmiLegacySetupModel? _setupModel;
    private readonly List<LegacyByteRange> _moduleFootprints;
    private readonly List<LegacyByteRange> _unownedRegions;
    private readonly int? _stockMainChecksumSlot;
    private readonly int? _stockGlobalChecksumSlot;

    private int _amibioscOffset = -1;
    private int _firstModulePtrOffset = -1;
    private int _bootBlockOffset;
    private int _bootBlockLength;
    private int _bcsOffset = -1;
    private bool _bcsBankWasZeroSum;
    private bool _usesPhysicalPointers;
    private bool _isRealCore8;

    public AmiLegacyImage(
        string sourceName,
        FirmwareFamily family,
        byte[] originalFullBytes,
        byte[] romBytes,
        ContainerInfo container,
        CodecRegistry codecs,
        AmiLegacyEngine engine)
    {
        SourceName = sourceName;
        Family = family;
        RawBytes = originalFullBytes;
        Container = container;
        _codecs = codecs;
        _engine = engine;

        if (AmiLegacyEngine.IsMirrored4MbAmiRom(romBytes))
        {
            _isMirrored4Mb = true;
            // Authoritative execution copy on 4 MB chip is upper 2 MB [0x200000..0x400000)
            _romBytes = romBytes.AsSpan(0x200000, 0x200000).ToArray();
        }
        else
        {
            _romBytes = romBytes;
        }

        DetectBootBlockAndHoles();
        ParseModuleChain();
        ParseExtendedBootBlock();

        _moduleFootprints = _modules
            .Select(m => new LegacyByteRange(m.RomOffset, m.RomOffset + Math.Max(0, m.HeaderLength + (m.IsRealCore8Format ? m.AllocCompSize : m.CompressedSize))))
            .ToList();
        int chainStart = _modules.Count > 0 ? _modules.Min(m => m.RomOffset) : 0;
        int chainEnd = _modules.Count > 0 ? _modules.Max(m => m.RomOffset + Math.Max(0, m.HeaderLength + (m.IsRealCore8Format ? m.AllocCompSize : m.CompressedSize))) : 0;
        _unownedRegions = LegacyRebuildInvariants.ComputeUnownedFirmwareRegions(
            _romBytes, _bootBlockOffset, _moduleFootprints, chainStart, chainEnd);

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

    /// <summary>
    /// Container-less working ROM bytes (for 4 MB mirrored AMI8 images: the authoritative upper 2 MB window).
    /// Offsets from analysis (BootBlockOffset, module offsets, patch hits) are relative to THIS buffer,
    /// not to <see cref="RawBytes"/> which may carry a capsule/header prefix.
    /// </summary>
    public byte[] ReadWorkingRom() => _romBytes;

    public ContainerInfo Container { get; }
    public FirmwareNode RootNode { get; }
    public IReadOnlyList<FlashRegion> Regions => _regions;
    public IReadOnlyList<string> Warnings => _warnings;
    public ISetupModel? Setup => _setupModel;
    public SecurityReport? Security { get; }
    public IReadOnlyList<AmiModuleEntry> Modules => _modules;

    /// <summary>
    /// Modules that live inside an <c>AMIEBBLK</c> (AMI Extended BootBlock) container rather than the main module
    /// chain — on X58 this is where the Memory Init PE32 (module 0x55) is enumerated (`MOD:55`).
    /// </summary>
    public IReadOnlyList<AmiModuleEntry> ExtendedBootBlockModules => _ebblkModules;
    public int BootBlockOffset => _bootBlockOffset;
    public int BootBlockLength => _bootBlockLength;
    public bool IsRealCore8 => _isRealCore8;
    public bool IsMirrored4Mb => _isMirrored4Mb;
    public int BcsOffset => _bcsOffset;

    public (FirmwarePatchPlan Plan, PatchApplySummary Summary) ApplyPatchRules(IReadOnlyList<PatchRule> rules) =>
        LegacyPatchExecutor.BuildPatchPlan(this, rules);

    public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.EngineTag is Ami1BSubModuleEntry sub && node.Parent?.EngineTag is AmiModuleEntry parentMod)
        {
            // Real Core 8.00 SLAB records describe destination memory segments (OffsetIn1B == -1): no in-buffer slice.
            if (sub.OffsetIn1B < 0) return null;
            byte[]? parent1B = ReadModulePayload(parentMod, decompressed: true);
            if (parent1B != null && sub.OffsetIn1B + sub.Size <= parent1B.Length)
                return parent1B.AsSpan(sub.OffsetIn1B, sub.Size).ToArray();
            return null;
        }

        if (node.EngineTag is AmiModuleEntry mod)
            return ReadModulePayload(mod, decompressed);

        if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= _romBytes.Length)
            return _romBytes.AsSpan(node.Offset, node.Length).ToArray();

        return null;
    }

    public byte[]? ReadModulePayload(AmiModuleEntry mod, bool decompressed = true)
    {
        if (!decompressed || mod.Codec == CodecId.None || mod.Codec == CodecId.Lh0)
            return (byte[])mod.CompressedData.Clone();

        if (mod.DecompressedData != null)
            return (byte[])mod.DecompressedData.Clone();

        var dec = LegacyBinaryHelpers.DecodeModule(_codecs, mod.Codec, mod.CompressedData, mod.UncompressedSize, includeFramingHeader: false);
        if (!dec.Success)
        {
            _warnings.Add($"Failed to decode AMIBIOS module 0x{mod.ModuleId:X2} at 0x{mod.RomOffset:X}: {dec.Error}");
            return null;
        }

        mod.DecompressedData = dec.Data;
        return (byte[])dec.Data.Clone();
    }

    public BuildResult Rebuild(FirmwarePatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var workingMods = _modules.Select(CloneModule).ToList();
        var rawBytePatches = new List<PatchOperation>();
        bool hasEdits = !plan.IsEmpty || (_setupModel != null && (_setupModel.Has1BEdits || _setupModel.Has21Edits));

        // 1. Apply pending AMIBCP Setup edits into Module 0x1B and Module 0x21 (preferred US language pack)
        if (_setupModel != null)
        {
            if (_setupModel.Has1BEdits)
            {
                var mod1B = workingMods.FirstOrDefault(m => m.ModuleId == 0x1B);
                if (mod1B != null)
                {
                    byte[] updated1B = _setupModel.GetUpdated1B();
                    if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize("Module 0x1B (SLAB)", mod1B.UncompressedSize, updated1B.Length, isCoreModule: true, out string? err))
                        return BuildResult.Fail(err!);

                    if (!ReencodeModulePayload(mod1B, updated1B, out string? encErr))
                        return BuildResult.Fail(encErr!);
                }
            }

            if (_setupModel.Has21Edits)
            {
                var mod21 = FindPreferredLanguageModule(workingMods);
                if (mod21 != null)
                {
                    byte[]? updated21 = _setupModel.GetUpdated21();
                    if (updated21 != null && !ReencodeModulePayload(mod21, updated21, out string? encErr))
                        return BuildResult.Fail(encErr!);
                }
            }
        }

        // 2. Apply explicit PatchOperations from FirmwarePatchPlan
        var ebblkEdits = new List<(AmiModuleEntry Mod, byte[] Payload)>();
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
                        // AMIEBBLK (extended bootblock) module: fixed-size payload overwrite in place.
                        var ebTarget = _ebblkModules.FirstOrDefault(m =>
                            string.Equals(m.NodeId, op.TargetNodeId, StringComparison.OrdinalIgnoreCase));
                        if (ebTarget != null)
                        {
                            if (op.NewBytes.Length != ebTarget.UncompressedSize)
                                return BuildResult.Fail(
                                    $"AMIEBBLK module '{ebTarget.NodeId}' (0x{ebTarget.ModuleId:X2}) is fixed-size " +
                                    $"({ebTarget.UncompressedSize} bytes); got {op.NewBytes.Length} bytes.");
                            ebblkEdits.Add((ebTarget, op.NewBytes));
                            break;
                        }
                        return BuildResult.Fail($"AMIBIOS module '{op.TargetNodeId}' not found for {op.Kind}.");
                    }

                    var desc = AmiLegacyModuleCatalog.Describe(target.ModuleId);
                    if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize(
                            desc.Name, target.UncompressedSize, op.NewBytes.Length, desc.IsCoreSizeLocked, out string? sizeErr))
                        return BuildResult.Fail(sizeErr!);

                    if (!ReencodeModulePayload(target, op.NewBytes, out string? encErr))
                        return BuildResult.Fail(encErr!);
                    break;
                }

                case PatchOperationKind.InsertNode:
                {
                    (byte modId, uint subId, bool forceUncompressed) = op.EnginePayload switch
                    {
                        ValueTuple<byte, uint, bool> t3 => t3,
                        ValueTuple<byte, uint> t2 => (t2.Item1, t2.Item2, false),
                        byte b => (b, 0u, false),
                        _ => ((byte)0x20, 0u, false),
                    };

                    bool useLh5 = !forceUncompressed && _codecs.TryGet(CodecId.Lh5, out _);
                    CodecId codec = useLh5 ? CodecId.Lh5 : CodecId.None;
                    var encoded = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, codec, op.NewBytes, includeFramingHeader: false);
                    if (!encoded.Success)
                        return BuildResult.Fail($"Failed to encode inserted AMIBIOS module 0x{modId:X2}: {encoded.Error}");

                    int exactComp = _isRealCore8 && codec == CodecId.Lh5 ? 8 + encoded.Data.Length : encoded.Data.Length;
                    int allocComp = _isRealCore8 ? BinaryCursor.AlignUp(exactComp, 4) : encoded.Data.Length;

                    workingMods.Add(new AmiModuleEntry
                    {
                        Index = workingMods.Count,
                        NodeId = $"AMI_{modId:X2}_{workingMods.Count}",
                        ModuleId = modId,
                        SubId = subId,
                        Flags = codec == CodecId.None ? (byte)0x80 : (byte)0x00,
                        HeaderLength = Family == FirmwareFamily.LegacyAmiBios6 ? 12 : 20,
                        CompressedSize = encoded.Data.Length,
                        ExactCompressedSize = exactComp,
                        AllocCompSize = allocComp,
                        UncompressedSize = op.NewBytes.Length,
                        Codec = codec,
                        CompressedData = encoded.Data,
                        DecompressedData = op.NewBytes,
                        IsAmi6Format = Family == FirmwareFamily.LegacyAmiBios6,
                        IsRealCore8Format = _isRealCore8,
                        IsModified = true,
                    });
                    break;
                }

                case PatchOperationKind.DeleteNode:
                {
                    var target = workingMods.FirstOrDefault(m =>
                        string.Equals(m.NodeId, op.TargetNodeId, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        return BuildResult.Fail($"AMIBIOS module '{op.TargetNodeId}' not found for deletion.");
                    if (AmiLegacyModuleCatalog.Describe(target.ModuleId).IsCoreSizeLocked && !plan.AllowProtectedRangeOverride)
                        return BuildResult.Fail($"Refusing to delete core AMIBIOS module '{target.NodeId}' (0x{target.ModuleId:X2}) without override.");
                    // QC F1: [FIXED] (flags 0x10/0x40) modules are addressed by absolute offset; deleting one is only
                    // possible with an explicit protected-range override.
                    if (target.IsFixedAddress && !plan.AllowProtectedRangeOverride)
                        return BuildResult.Fail($"Refusing to delete fixed-address AMIBIOS module '{target.NodeId}' (0x{target.ModuleId:X2}) without override.");
                    workingMods.Remove(target);
                    break;
                }

                case PatchOperationKind.OverwriteBytes:
                    rawBytePatches.Add(op);
                    break;

                case PatchOperationKind.UpdateSetupDefaults:
                    break;

                default:
                    return BuildResult.Fail($"Unsupported patch operation kind '{op.Kind}' for AMIBIOS engine.");
            }
        }

        // Tier-0 verbatim no-edit fast path
        if (!hasEdits && rawBytePatches.Count == 0)
        {
            byte[] exact = (byte[])RawBytes.Clone();
            return new BuildResult
            {
                Success = true,
                OutputBytes = exact,
                SizePreserved = true,
                ZeroShiftGapMode = true,
                Summary = "No edits pending; emitted byte-identical AMIBIOS ROM.",
                Verification = LegacyRebuildInvariants.VerifyRebuiltRom(_romBytes, _romBytes, _checksumProfile, GetProtectedHoles(), null, false),
            };
        }

        // 3. Decide Tier-1 In-Place vs Tier-2 Compacting Rebuild
        var rebuilt = (byte[])_romBytes.Clone();
        bool sameCountAndIds = workingMods.Count == _modules.Count
            && workingMods.Zip(_modules).All(p => p.First.NodeId == p.Second.NodeId && p.First.RomOffset == p.Second.RomOffset);
        bool allFitInPlace = sameCountAndIds && workingMods.All(m =>
            !m.IsModified || (m.HeaderLength + GetOnDiskPayloadLength(m) <= m.AllocatedSlotLength));

        bool usedInPlace = false;
        var allowedBbOffsets = new HashSet<int>();

        if (allFitInPlace)
        {
            usedInPlace = true;
            foreach (var mod in workingMods)
            {
                if (!mod.IsModified) continue;
                // QC F4: clear only the module's own stock footprint (Header + original alloc payload), never the whole
                // AllocatedSlotLength — that slot is the distance to the NEXT module/boundary and can span erased gaps or
                // unowned firmware blocks (e.g. P5Q module 0x80's 51,748-byte block at 0x1C0000) that must stay stock.
                int clearLen = Math.Min(GetStockFootprint(mod), _bootBlockOffset - mod.RomOffset);
                if (clearLen > 0)
                    rebuilt.AsSpan(mod.RomOffset, clearLen).Fill(0xFF);
                WriteAmiModuleAt(rebuilt, mod, mod.RomOffset, mod.NextModuleAddr);
            }
        }
        else if (_isRealCore8)
        {
            // Real Core 8.00 selective relink: keep untouched modules at their exact physical addresses,
            // erase deleted/grown module slots to 0xFF, and allocate grown/inserted modules in 0xFF free space!
            var occupied = new List<(int Start, int End)>();
            if (_amibioscOffset >= 0)
                occupied.Add((_amibioscOffset, _amibioscOffset + 22));
            foreach (var hole in GetProtectedHoles())
                occupied.Add((hole.Offset, hole.EndOffset));

            // Keep unmodified & still-fitting modules in place
            var relocated = new List<AmiModuleEntry>();
            var keptIds = workingMods.Select(m => m.NodeId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Clear removed modules' disk footprints
            foreach (var orig in _modules)
            {
                if (!keptIds.Contains(orig.NodeId))
                {
                    int len = orig.HeaderLength + orig.AllocCompSize;
                    if (orig.RomOffset >= 0 && orig.RomOffset + len <= _bootBlockOffset)
                        rebuilt.AsSpan(orig.RomOffset, len).Fill(0xFF);
                }
            }

            foreach (var mod in workingMods)
            {
                int needed = mod.HeaderLength + GetOnDiskPayloadLength(mod);
                bool fitsOriginalSlot = mod.RomOffset >= 0 && mod.AllocatedSlotLength >= needed;

                if (mod.IsFixedAddress)
                {
                    // QC F1: [FIXED] (flags 0x10/0x40) modules are absolute-address code/blobs — never relocate one and
                    // reserve its whole slot so nothing can be placed over it. If an edit makes a fixed module outgrow
                    // its slot, refuse loudly instead of silently moving it to an arbitrary 0xFF gap (P5Q 0x11 case).
                    if (mod.RomOffset < 0 || !fitsOriginalSlot)
                        return BuildResult.Fail(
                            $"AMIBIOS module 0x{mod.ModuleId:X2} ('{mod.NodeId}') is fixed-address at 0x{mod.RomOffset:X} " +
                            $"and needs {needed} byte(s) (slot {mod.AllocatedSlotLength}); refusing to relocate a fixed-address module.");
                    int slotLen = Math.Max(needed, Math.Min(mod.AllocatedSlotLength, _bootBlockOffset - mod.RomOffset));
                    occupied.Add((mod.RomOffset, mod.RomOffset + slotLen));
                    if (mod.IsModified)
                    {
                        // QC F4: clear only the module's own stock footprint (never its whole slot).
                        int oldLen = GetStockFootprint(mod);
                        if (oldLen > 0)
                            rebuilt.AsSpan(mod.RomOffset, Math.Min(oldLen, _bootBlockOffset - mod.RomOffset)).Fill(0xFF);
                    }
                    continue;
                }

                if (fitsOriginalSlot)
                {
                    occupied.Add((mod.RomOffset, mod.RomOffset + needed));
                    if (mod.IsModified)
                    {
                        // QC F4: clear only the module's own stock footprint, not the whole allocated slot.
                        int oldLen = GetStockFootprint(mod);
                        if (oldLen > 0)
                            rebuilt.AsSpan(mod.RomOffset, Math.Min(oldLen, _bootBlockOffset - mod.RomOffset)).Fill(0xFF);
                    }
                }
                else
                {
                    // Erase old footprint using OriginalAllocCompSize (NEVER new grown AllocCompSize, which would clobber next physical module!)
                    if (mod.RomOffset >= 0 && mod.OriginalAllocCompSize > 0 && mod.RomOffset + mod.HeaderLength + mod.OriginalAllocCompSize <= _bootBlockOffset)
                        rebuilt.AsSpan(mod.RomOffset, mod.HeaderLength + mod.OriginalAllocCompSize).Fill(0xFF);
                    relocated.Add(mod);
                }
            }

            // Place relocated / inserted modules into free 0xFF gaps before BootBlock
            foreach (var mod in relocated)
            {
                int needed = mod.HeaderLength + GetOnDiskPayloadLength(mod);
                int freeOff = FindFreeGap(rebuilt, occupied, _bootBlockOffset, needed, alignment: 16);
                if (freeOff < 0)
                    return BuildResult.Fail($"Insufficient free ROM space in AMIBIOS8 image to place module 0x{mod.ModuleId:X2} ({needed} bytes).");
                mod.RomOffset = freeOff;
                occupied.Add((freeOff, freeOff + needed));
            }

            // Relink NextLinkPos chain across workingMods
            for (int i = 0; i < workingMods.Count; i++)
            {
                var mod = workingMods[i];
                uint nextLink = i + 1 < workingMods.Count
                    ? (uint)(workingMods[i + 1].RomOffset + 8)
                    : 0xFFFFFFFFu;
                bool linkChanged = nextLink != mod.NextModuleAddr;
                mod.NextModuleAddr = nextLink;
                if (mod.IsModified)
                {
                    WriteAmiModuleAt(rebuilt, mod, mod.RomOffset, nextLink);
                }
                else if (linkChanged)
                {
                    // Update ONLY NextLinkPos + Checksum32 in-place, leaving untouched payload bytes verbatim
                    BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(mod.RomOffset + 0x08, 4), nextLink);
                    BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(mod.RomOffset + 0x04, 4), 0u);
                    uint sum = Checksums.Sum32LE(rebuilt.AsSpan(mod.RomOffset, 20 + mod.OriginalAllocCompSize));
                    BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(mod.RomOffset + 0x04, 4), unchecked(0u - sum));
                }
            }

            // Update AMIBIOSC0800 root firstLinkPos if head moved
            if (workingMods.Count > 0 && _firstModulePtrOffset >= 0 && _firstModulePtrOffset + 4 <= rebuilt.Length)
            {
                uint newFirst = (uint)(workingMods[0].RomOffset + 8);
                BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(_firstModulePtrOffset, 4), newFirst);
            }
        }
        else
        {
            // Legacy AMIBIOS6 / synthetic compacting chain rebuild.
            // QC F1: never blanket-fill the module area. Erase ONLY the stock footprints of the modules being packed
            // and pack into protected-free intervals, so firmware blocks outside the module chain stay byte-identical.
            var holes = GetProtectedHoles();
            var packProtected = new List<LegacyByteRange>();
            packProtected.AddRange(holes.Select(h => new LegacyByteRange(h.Offset, h.EndOffset)));
            packProtected.AddRange(_unownedRegions);
            foreach (var fm in workingMods.Where(m => m.IsFixedAddress))
                packProtected.Add(new LegacyByteRange(fm.RomOffset, fm.RomOffset + fm.HeaderLength + GetOnDiskPayloadLength(fm)));

            var intervals = LegacyRebuildInvariants.ComputeMovableIntervals(_bootBlockOffset, packProtected);

            foreach (var orig in _modules.Where(m => !m.IsFixedAddress))
            {
                int len = Math.Min(orig.HeaderLength + orig.AllocCompSize, Math.Max(0, _bootBlockOffset - orig.RomOffset));
                if (orig.RomOffset >= 0 && len > 0)
                    rebuilt.AsSpan(orig.RomOffset, len).Fill(0xFF);
            }

            var movableMods = workingMods.Where(m => !m.IsFixedAddress).ToList();
            var fixedMods = workingMods.Where(m => m.IsFixedAddress).ToList();

            int ivIdx = 0;
            int cursor = intervals.Count > 0 ? intervals[0].Start : 0;
            var placedOffsets = new List<(AmiModuleEntry Mod, int Offset)>();

            foreach (var mod in movableMods)
            {
                int needed = mod.HeaderLength + GetOnDiskPayloadLength(mod);
                bool placed = false;
                while (ivIdx < intervals.Count)
                {
                    int aligned = BinaryCursor.AlignUp(cursor, 16);
                    if (aligned + needed <= intervals[ivIdx].End)
                    {
                        placedOffsets.Add((mod, aligned));
                        cursor = aligned + needed;
                        placed = true;
                        break;
                    }
                    ivIdx++;
                    if (ivIdx < intervals.Count)
                        cursor = intervals[ivIdx].Start;
                }

                if (!placed)
                    return BuildResult.Fail($"Insufficient movable ROM space to pack AMIBIOS module 0x{mod.ModuleId:X2} ({needed} bytes).");
            }

            foreach (var fm in fixedMods)
                placedOffsets.Add((fm, fm.RomOffset));

            placedOffsets = placedOffsets.OrderBy(p => p.Offset).ToList();

            for (int i = 0; i < placedOffsets.Count; i++)
            {
                var (mod, off) = placedOffsets[i];
                mod.RomOffset = off;
                uint nextAddr = i + 1 < placedOffsets.Count
                    ? EncodePointer(placedOffsets[i + 1].Offset)
                    : 0xFFFFFFFFu;
                WriteAmiModuleAt(rebuilt, mod, off, nextAddr);
            }

            if (placedOffsets.Count > 0 && _firstModulePtrOffset >= 0 && _firstModulePtrOffset + 4 <= rebuilt.Length)
            {
                uint newFirst = EncodePointer(placedOffsets[0].Offset);
                uint oldFirst = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(_firstModulePtrOffset, 4));
                if (newFirst != oldFirst)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(_firstModulePtrOffset, 4), newFirst);
                    for (int b = 0; b < 4; b++) allowedBbOffsets.Add(_firstModulePtrOffset + b);
                }
            }
        }

        // 4. Apply any raw OverwriteBytes patches (e.g., BootBlock SPI driver patch under override, or DMI/Tag edits)
        bool bootBlockTouchedByRawPatch = false;
        foreach (var rawOp in rawBytePatches)
        {
            if (rawOp.Offset < 0 || rawOp.Offset + rawOp.NewBytes.Length > rebuilt.Length)
                return BuildResult.Fail($"Raw byte patch at 0x{rawOp.Offset:X} exceeds ROM bounds.");
            rawOp.NewBytes.CopyTo(rebuilt.AsSpan(rawOp.Offset));
            if (rawOp.Offset + rawOp.NewBytes.Length > _bootBlockOffset)
                bootBlockTouchedByRawPatch = true;
        }

        // 4b. Apply patches to AMIEBBLK (extended bootblock) modules: fixed-size payload overwrite in place plus the
        //     same 32-bit dword header checksum invariant the main chain uses.
        foreach (var (ebMod, payload) in ebblkEdits)
        {
            int payloadOff = ebMod.RomOffset + ebMod.HeaderLength;
            if (ebMod.RomOffset < 0 || payloadOff + payload.Length > rebuilt.Length)
                return BuildResult.Fail($"AMIEBBLK module '{ebMod.NodeId}' payload does not fit in the ROM image.");
            payload.CopyTo(rebuilt.AsSpan(payloadOff));
            // Zero the header checksum dword first, then store the additive inverse of the 32-bit dword sum
            // (same invariant the module-chain writer enforces).
            BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(ebMod.RomOffset + 0x04, 4), 0u);
            uint ebSum = Checksums.Sum32LE(rebuilt.AsSpan(ebMod.RomOffset, ebMod.HeaderLength + payload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(ebMod.RomOffset + 0x04, 4), unchecked(0u - ebSum));
        }

        // 5. Recompute $BCS 32-bit BootBlock checksum if BootBlock was explicitly modified under override
        if (bootBlockTouchedByRawPatch && plan.AllowProtectedRangeOverride && _bcsOffset >= 0)
        {
            if (AmiLegacyEngine.FixBootBlockBcsChecksum(rebuilt, _bootBlockOffset, _bootBlockLength, out int bcsCsumOff))
            {
                for (int b = 0; b < 4; b++) allowedBbOffsets.Add(bcsCsumOff + b);
            }
        }

        // 6. Re-balance stock checksum invariants (MainArea/Global 8-bit/16-bit if stock was zero-sum)
        var beforeBalance = (byte[])rebuilt.Clone();
        LegacyRebuildInvariants.BalanceChecksums(rebuilt, _checksumProfile, preferredMainChecksum8Offset: _stockMainChecksumSlot, preferredGlobalChecksum8Offset: _stockGlobalChecksumSlot);
        var balanceRanges = LegacyRebuildInvariants.DiffChangedRanges(beforeBalance, rebuilt);

        // 7. Full 7-invariant verification + complete re-parse + $BCS verification
        var verification = LegacyRebuildInvariants.VerifyRebuiltRom(
            _romBytes,
            rebuilt,
            _checksumProfile,
            GetProtectedHoles(),
            allowedBbOffsets,
            plan.AllowProtectedRangeOverride,
            reparseVerifier: bytes =>
            {
                try
                {
                    var reparsed = (AmiLegacyImage)_engine.Load(bytes, SourceName, new ContainerInfo { PayloadOffset = 0, PayloadLength = bytes.Length }, _codecs);
                    bool countOk = reparsed.Modules.Count == workingMods.Count;
                    bool csumOk = !_isRealCore8 || reparsed.Modules.All(m => m.Checksum32Valid);
                    bool ok = countOk && csumOk;
                    return new VerificationCheck
                    {
                        Name = "FullReparse",
                        Passed = ok,
                        Detail = ok
                            ? $"Re-parsed {reparsed.Modules.Count} AMIBIOS module(s) cleanly (all checksums valid)."
                            : $"Reparse failed: modules {reparsed.Modules.Count}/{workingMods.Count}, checksum32Valid={csumOk}.",
                    };
                }
                catch (Exception ex)
                {
                    return new VerificationCheck { Name = "FullReparse", Passed = false, Detail = ex.Message };
                }
            });

        if (_bcsBankWasZeroSum)
        {
            int bankStart = rebuilt.Length - 0x10000;
            bool bcsOk = Checksums.VerifySum32LE(rebuilt.AsSpan(bankStart, 0x10000));
            verification.Checks.Add(new VerificationCheck
            {
                Name = "BootBlockBcsChecksum32",
                Passed = bcsOk,
                Detail = bcsOk
                    ? $"$BCS BootBlock 64 KB dword-sum == 0x00000000 (@0x{_bcsOffset:X})."
                    : $"$BCS BootBlock 64 KB dword-sum failed (0x{Checksums.Sum32LE(rebuilt.AsSpan(bankStart, 0x10000)):X8}).",
            });
            if (!bcsOk) verification.Errors.Add("$BCS BootBlock 32-bit checksum invariant failed.");
        }

        // 8. Rebuild-region invariant (QC F1): every stock byte outside the module footprints, explicit patches and
        //    checksum-balancing fix-ups is byte-identical. This proves the AMI rebuild did not erase firmware blocks
        //    that live outside the module chain (vendor blobs, AMIEBBLK containers, OEM tables).
        var allowed = new List<LegacyByteRange>();
        allowed.AddRange(_moduleFootprints);
        foreach (var m in workingMods)
        {
            int len = m.HeaderLength + (m.IsRealCore8Format ? GetOnDiskPayloadLength(m) : m.CompressedData.Length);
            allowed.Add(new LegacyByteRange(m.RomOffset, m.RomOffset + len));
        }
        foreach (var (ebMod, payload) in ebblkEdits)
            allowed.Add(new LegacyByteRange(ebMod.RomOffset, ebMod.RomOffset + ebMod.HeaderLength + payload.Length));
        if (_amibioscOffset >= 0 && _amibioscOffset + 0x16 <= rebuilt.Length)
            allowed.Add(new LegacyByteRange(_amibioscOffset, _amibioscOffset + 0x16));
        foreach (var rawOp in rawBytePatches)
            allowed.Add(new LegacyByteRange(rawOp.Offset, rawOp.Offset + rawOp.NewBytes.Length));
        allowed.AddRange(balanceRanges);

        var stockPreserved = LegacyRebuildInvariants.VerifyStockBytesPreserved(_romBytes, rebuilt, _bootBlockOffset, allowed);
        verification.Checks.Add(stockPreserved);
        if (!stockPreserved.Passed)
            verification.Errors.Add($"Rebuild region invariant failed: {stockPreserved.Detail}");

        // QC F1: [FIXED] (flags 0x10/0x40) modules must stay at their stock ROM offset — a relink must never move one.
        var movedFixed = new List<string>();
        foreach (var orig in _modules.Where(m => m.IsFixedAddress))
        {
            var now = workingMods.FirstOrDefault(m => string.Equals(m.NodeId, orig.NodeId, StringComparison.OrdinalIgnoreCase));
            if (now != null && now.RomOffset != orig.RomOffset)
                movedFixed.Add($"0x{orig.ModuleId:X2} (0x{orig.RomOffset:X} -> 0x{now.RomOffset:X})");
        }
        bool fixedOk = movedFixed.Count == 0;
        verification.Checks.Add(new VerificationCheck
        {
            Name = "FixedModulesImmovable",
            Passed = fixedOk,
            Detail = fixedOk
                ? $"All {_modules.Count(m => m.IsFixedAddress)} fixed-address module(s) kept their stock ROM offset."
                : $"Fixed-address module(s) moved: {string.Join(", ", movedFixed)}.",
        });
        if (!fixedOk)
            verification.Errors.Add($"Fixed-address module(s) moved: {string.Join(", ", movedFixed)}.");

        if (!verification.Passed)
            return new BuildResult
            {
                Success = false,
                Error = string.Join("; ", verification.Errors),
                Verification = verification,
                SizePreserved = rebuilt.Length == _romBytes.Length,
                ZeroShiftGapMode = usedInPlace,
            };

        byte[] finalOut = _isMirrored4Mb ? AmiLegacyEngine.BuildMirrored4MbRom(rebuilt) : rebuilt;
        LegacyBinaryHelpers.RewrapIfNeeded(Container, RawBytes, ref finalOut, plan.RewrapOuterContainer);

        // Intended-range declarations for the CLI post-write verifier (QC F5). The AMIBIOS rebuild rewrites module
        // slots, clears shrunk tails to 0xFF, relinks neighbour header dwords and re-balances checksums without a plan
        // operation, so declare the exact byte ranges the rebuild itself verified with StockBytesPreserved:
        //  - a layout change (Core 8.00 selective relink) covers the stock + new module span;
        //  - model-owned Setup edits (0x1B / 0x21) or any in-place module rewrite declare that module's allocated slot;
        //  - the checksum balance fix-up;
        //  - for 4 MB mirrored images the same ranges also exist in the other 2 MB half.
        // UpdateSetupDefaults operations are declarative only — the AMIBIOS rebuild ignores them.
        bool modelEdits = _setupModel != null && (_setupModel.Has1BEdits || _setupModel.Has21Edits);
        bool layoutChanged = !usedInPlace && _isRealCore8 && _moduleFootprints.Count > 0;
        bool slotRewritten = workingMods.Any(m => m.IsModified);
        var declaredRanges = new List<LegacyByteRange>();
        if (modelEdits || layoutChanged || slotRewritten)
        {
            if (layoutChanged)
            {
                // The Core 8.00 selective relink moved at least one module and so rewrote the NextLink/Checksum32
                // header dwords of its neighbours in place: cover the stock and the new module span.
                int stockStart = _moduleFootprints.Min(r => r.Start);
                int stockEnd = _moduleFootprints.Max(r => r.End);
                int newStart = workingMods.Min(m => m.RomOffset);
                int newEnd = workingMods.Max(m => m.RomOffset + m.HeaderLength + GetOnDiskPayloadLength(m));
                declaredRanges.Add(new LegacyByteRange(Math.Min(stockStart, newStart), Math.Max(stockEnd, newEnd)));
            }
            else
            {
                foreach (var m in workingMods)
                {
                    bool touched = m.IsModified
                        || (m.ModuleId == 0x1B && _setupModel != null && _setupModel.Has1BEdits)
                        || (m.ModuleId == 0x21 && _setupModel != null && _setupModel.Has21Edits);
                    if (!touched) continue;
                    int len = m.HeaderLength + (m.IsRealCore8Format ? GetOnDiskPayloadLength(m) : m.CompressedData.Length);
                    int slot = Math.Max(len, m.AllocatedSlotLength);
                    declaredRanges.Add(new LegacyByteRange(m.RomOffset, m.RomOffset + slot));
                    var orig = _modules.FirstOrDefault(o => string.Equals(o.NodeId, m.NodeId, StringComparison.OrdinalIgnoreCase));
                    if (orig != null)
                        declaredRanges.Add(new LegacyByteRange(orig.RomOffset,
                            orig.RomOffset + Math.Max(orig.HeaderLength + (orig.IsRealCore8Format ? orig.AllocCompSize : orig.CompressedSize), orig.AllocatedSlotLength)));
                }
            }
            declaredRanges.AddRange(balanceRanges);
        }

        // QC F3: raw OverwriteBytes patches (BootBlock SPI driver / recalculated $BCS dword) are applied to the 2 MB
        // working window and then duplicated into BOTH halves of a 4 MB mirrored image. Declare those working-window
        // bytes (plus the engine-internal BootBlock dwords and checksum balancing) even when no module edit ran; the
        // mirror pass below then covers the synced copy in the other 2 MB half.
        if (_isMirrored4Mb)
        {
            foreach (var rawOp in rawBytePatches)
            {
                if (rawOp.Offset < 0 || rawOp.NewBytes.Length <= 0) continue;
                declaredRanges.Add(new LegacyByteRange(rawOp.Offset, rawOp.Offset + rawOp.NewBytes.Length));
            }
            foreach (int bbOff in allowedBbOffsets)
                if (bbOff >= 0) declaredRanges.Add(new LegacyByteRange(bbOff, bbOff + 1));
            declaredRanges.AddRange(balanceRanges);
        }

        if (declaredRanges.Count > 0)
        {
            // A 4 MB mirrored AMI8 image is edited in its upper 2 MB working window and then mirrored into both halves:
            // declare the same ranges in the other half too so the post-write verifier covers the synced copy.
            if (_isMirrored4Mb)
            {
                const int mirrorShift = 0x200000;
                foreach (var r in declaredRanges.ToList())
                {
                    if (r.Start >= mirrorShift && r.End <= mirrorShift + 0x200000)
                    {
                        declaredRanges.Add(new LegacyByteRange(r.Start - mirrorShift, r.End - mirrorShift));
                    }
                    else
                    {
                        if (r.End + mirrorShift <= RawBytes.Length)
                            declaredRanges.Add(new LegacyByteRange(r.Start + mirrorShift, r.End + mirrorShift));
                        if (r.Start - mirrorShift >= 0)
                            declaredRanges.Add(new LegacyByteRange(r.Start - mirrorShift, r.End - mirrorShift));
                    }
                }
            }

            // QC F3: for 4 MB mirrored images the declared ranges legitimately span BOTH halves (including the upper
            // BootBlock 0x3E0000..0x400000); the old +0x200000-clipped limit silently dropped the mirrored ranges.
            int declLimit = _isMirrored4Mb ? RawBytes.Length : _bootBlockOffset;
            foreach (var range in LegacyRebuildInvariants.MergeRanges(declaredRanges, 0, declLimit))
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateSetupDefaults,
                    TargetSectionOffset = range.Start,
                    NewBytes = new byte[Math.Max(1, range.Length)],
                    Description = $"AMIBIOS rebuild edit range @0x{range.Start:X}..0x{range.End:X}.",
                });
            }
        }

        return new BuildResult
        {
            Success = true,
            OutputBytes = finalOut,
            SizePreserved = finalOut.Length == RawBytes.Length,
            ZeroShiftGapMode = usedInPlace,
            Summary = _isMirrored4Mb
                ? $"Rebuilt 4 MB mirrored AMIBIOS8 ROM ({workingMods.Count} modules, both 2 MB halves synchronized)."
                : usedInPlace
                    ? $"Rebuilt AMIBIOS ROM in-place (zero module shift, {workingMods.Count} modules)."
                    : $"Rebuilt AMIBIOS ROM ({workingMods.Count} modules, checksums verified).",
            Verification = verification,
        };
    }

    private void DetectBootBlockAndHoles()
    {
        int bbSize = _romBytes.Length >= 0x40000 && LegacyBinaryHelpers.IndexOfAscii(_romBytes, "AMIEBBLK", Math.Max(0, _romBytes.Length - 0x20000)) >= 0
            ? 0x20000
            : Math.Min(0x10000, _romBytes.Length / 4);
        if (bbSize < 0x4000 && _romBytes.Length >= 0x10000)
            bbSize = 0x4000;

        _bootBlockLength = bbSize;
        _bootBlockOffset = _romBytes.Length - bbSize;

        // Detect $BCS 32-bit BootBlock checksum marker in top 64 KB bank
        if (_romBytes.Length >= 0x10000)
        {
            int bankStart = _romBytes.Length - 0x10000;
            int relBcs = LegacyBinaryHelpers.IndexOfAscii(_romBytes.AsSpan(bankStart, 0x10000), "$BCS");
            if (relBcs >= 0 && relBcs + 8 <= 0x10000)
            {
                _bcsOffset = bankStart + relBcs;
                _bcsBankWasZeroSum = Checksums.VerifySum32LE(_romBytes.AsSpan(bankStart, 0x10000));
            }
        }

        // 1. First search for REAL Core 8.00 "AMIBIOSC0800" root header OUTSIDE the BootBlock
        //    (avoids matching x86 BootBlock search literal "AMIBIOSC" at e.g. 0x1F036C!).
        int searchPos = 0;
        while ((searchPos = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "AMIBIOSC0800", searchPos)) >= 0
               && searchPos + 0x16 <= _bootBlockOffset)
        {
            uint candLink = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(searchPos + 0x12, 4));
            if (IsValidCore8ModuleLink(_romBytes, candLink, _bootBlockOffset))
            {
                _isRealCore8 = true;
                _amibioscOffset = searchPos;
                _firstModulePtrOffset = searchPos + 0x12;
                break;
            }
            searchPos += 12;
        }

        // 2. Fallback to AMIBIOS6 / synthetic BootBlock AMIBIOSC header if no real Core 8.00 root found
        if (!_isRealCore8)
        {
            _amibioscOffset = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "AMIBIOSC", _bootBlockOffset);
            if (_amibioscOffset < 0)
                _amibioscOffset = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "AMIBIOSC", 0);
        }

        if (_isMirrored4Mb)
        {
            _regions.Add(new FlashRegion
            {
                Kind = FlashRegionKind.Bios,
                Name = "AMIBIOS8 4 MB Dual-2MB Mirror (Lower 2 MB = Upper 2 MB)",
                Offset = 0,
                Length = 0x400000,
                IsReadOnly = false,
                IsFixedAddress = false,
                Notes = "CPU executes upper 2 MB [0x200000..0x400000); rebuild mirrors both halves.",
            });
        }

        _regions.Add(new FlashRegion
        {
            Kind = FlashRegionKind.Bios,
            Name = _isRealCore8 ? "AMIBIOS8 Core 8.00 Main Module Area" : "AMIBIOS Main Module Area",
            Offset = 0,
            Length = _bootBlockOffset,
            IsReadOnly = false,
            IsFixedAddress = false,
        });

        _regions.Add(new FlashRegion
        {
            Kind = FlashRegionKind.BootBlock,
            Name = bbSize >= 0x20000 ? "AMIBIOS8 Extended BootBlock (128 KB)" : "AMIBIOS BootBlock (Immutable)",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            IsReadOnly = true,
            IsFixedAddress = true,
            Notes = _bcsOffset >= 0
                ? $"Contains $BCS 32-bit checksum (@0x{_bcsOffset:X}), AMIBOOT.ROM recovery, and x86 Reset Vector."
                : "Contains AMIBIOSC header, AMIBOOT.ROM recovery code, and x86 Reset Vector.",
        });

        // Detect explicit $ROMHOLE markers outside BootBlock
        int holePos = 0;
        int holeIndex = 0;
        while ((holePos = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "$ROMHOLE", holePos)) >= 0 && holePos < _bootBlockOffset)
        {
            int holeLen = holePos + 12 <= _bootBlockOffset
                ? (int)BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(holePos + 8, 4))
                : 0x1000;
            if (holeLen <= 0 || holePos + holeLen > _bootBlockOffset)
                holeLen = Math.Min(0x1000, _bootBlockOffset - holePos);

            _regions.Add(new FlashRegion
            {
                Kind = FlashRegionKind.RomHole,
                Name = $"AMI ROM Hole #{holeIndex++}",
                Offset = holePos,
                Length = holeLen,
                IsReadOnly = true,
                IsFixedAddress = true,
                Notes = "Fixed-address OEM/NVRAM ROM hole; preserved verbatim during rebuild.",
            });
            holePos += Math.Max(8, holeLen);
        }
    }

    /// <summary>
    /// Validates an AMIBIOS8 Core 8.00 <c>NextLinkPos</c> chain pointer: must point inside the main area with at
    /// least 12 bytes of headroom (checked in 64-bit so a wrapped pointer such as 0xFFFFFFF8 can never pass) and the
    /// 20-byte module header + declared payload must carry a valid 32-bit zero-sum.
    /// </summary>
    public static bool IsValidCore8ModuleLink(ReadOnlySpan<byte> rom, uint linkPos, int bootBlockOffset)
    {
        // QC F11: `linkPos + 12` used to wrap for linkPos in 0xFFFFFFF5..0xFFFFFFFE, so the guard passed and
        // `(int)linkPos - 8` went negative -> ArgumentOutOfRangeException during Load. Compare in 64-bit.
        if (bootBlockOffset < 12 || linkPos < 8 || linkPos > int.MaxValue) return false;
        if ((long)linkPos + 12 > bootBlockOffset) return false;
        int hdr = (int)linkPos - 8;
        uint alloc = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(hdr, 4));
        if (alloc == 0 || (alloc & 3) != 0 || hdr + 20L + alloc > rom.Length) return false;
        return Checksums.VerifySum32LE(rom.Slice(hdr, 20 + (int)alloc));
    }

    private void ParseModuleChain()
    {
        if (_isRealCore8)
        {
            ParseRealCore8Chain();
            return;
        }

        if (_amibioscOffset < 0 || _amibioscOffset + 20 > _romBytes.Length)
        {
            _warnings.Add("AMIBIOSC root header not found; skipping linked module walk.");
            return;
        }

        _firstModulePtrOffset = _amibioscOffset + 0x10;
        uint firstAddr = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(_firstModulePtrOffset, 4));
        _usesPhysicalPointers = firstAddr >= (0x100000000UL - (ulong)_romBytes.Length);

        if (!LegacyBinaryHelpers.TryPhysicalToRomOffset(firstAddr, _romBytes.Length, out int curOff) || curOff >= _bootBlockOffset)
        {
            _warnings.Add($"AMIBIOSC first-module pointer 0x{firstAddr:X8} does not map inside main BIOS region.");
            return;
        }

        bool isAmi6 = Family == FirmwareFamily.LegacyAmiBios6;
        int hdrLen = isAmi6 ? 12 : 20;
        var visited = new HashSet<int>();
        int idx = 0;

        while (curOff >= 0 && curOff + hdrLen <= _bootBlockOffset && visited.Add(curOff) && idx < 256)
        {
            AmiModuleEntry mod;
            int nextOff;

            if (isAmi6)
            {
                ushort nextRel = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x00, 2));
                ushort nextSeg = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x02, 2));
                ushort loadOff = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x04, 2));
                ushort loadSeg = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x06, 2));
                byte flags = _romBytes[curOff + 0x08];
                byte modId = _romBytes[curOff + 0x09];
                ushort compSize = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x0A, 2));

                if (curOff + hdrLen + compSize > _bootBlockOffset) break;

                bool uncompressed = (flags & 0x80) != 0;
                uint nextPtr = nextSeg == 0xFFFF ? 0xFFFFFFFFu : ((uint)nextSeg << 16) | nextRel;
                nextOff = nextSeg == 0xFFFF ? -1 : nextRel;

                mod = new AmiModuleEntry
                {
                    Index = idx,
                    NodeId = $"AMI_{modId:X2}_{idx}",
                    ModuleId = modId,
                    Flags = flags,
                    RomOffset = curOff,
                    HeaderLength = hdrLen,
                    NextModuleAddr = nextPtr,
                    LoadAddress = ((uint)loadSeg << 16) | loadOff,
                    CompressedSize = compSize,
                    AllocCompSize = compSize,
                    ExactCompressedSize = compSize,
                    UncompressedSize = compSize,
                    Codec = uncompressed ? CodecId.None : CodecId.Lh5,
                    IsFixedAddress = (flags & 0x40) != 0,
                    IsAmi6Format = true,
                    RawHeader = _romBytes.AsSpan(curOff, hdrLen).ToArray(),
                    CompressedData = _romBytes.AsSpan(curOff + hdrLen, compSize).ToArray(),
                };
            }
            else
            {
                uint nextAddr = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x00, 4));
                uint loadAddr = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x04, 4));
                uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x08, 4));
                uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x0C, 4));
                byte modId = _romBytes[curOff + 0x10];
                byte flags = _romBytes[curOff + 0x11];
                byte hdrCksum = _romBytes[curOff + 0x12];
                byte instance = _romBytes[curOff + 0x13];

                if (compSize == 0 || curOff + hdrLen + (long)compSize > _bootBlockOffset) break;

                bool uncompressed = (flags & 0x80) != 0 || (uncompSize == 0 && (flags & 0x01) == 0);
                int effUncomp = uncompSize == 0 ? (int)compSize : (int)uncompSize;

                LegacyBinaryHelpers.TryPhysicalToRomOffset(nextAddr, _romBytes.Length, out nextOff);

                mod = new AmiModuleEntry
                {
                    Index = idx,
                    NodeId = $"AMI_{modId:X2}_{idx}",
                    ModuleId = modId,
                    Flags = flags,
                    HeaderChecksum = hdrCksum,
                    Instance = instance,
                    RomOffset = curOff,
                    HeaderLength = hdrLen,
                    NextModuleAddr = nextAddr,
                    LoadAddress = loadAddr,
                    UncompressedSize = effUncomp,
                    CompressedSize = (int)compSize,
                    AllocCompSize = (int)compSize,
                    ExactCompressedSize = (int)compSize,
                    Codec = uncompressed ? CodecId.None : CodecId.Lh5,
                    IsFixedAddress = (flags & 0x40) != 0,
                    IsAmi6Format = false,
                    RawHeader = _romBytes.AsSpan(curOff, hdrLen).ToArray(),
                    CompressedData = _romBytes.AsSpan(curOff + hdrLen, (int)compSize).ToArray(),
                };
            }

            mod.AllocatedSlotLength = nextOff > curOff
                ? nextOff - curOff
                : Math.Min(_bootBlockOffset - curOff, mod.HeaderLength + mod.CompressedSize);

            if (mod.IsFixedAddress)
            {
                _regions.Add(new FlashRegion
                {
                    Kind = FlashRegionKind.RomHole,
                    Name = $"Fixed AMI Module 0x{mod.ModuleId:X2}",
                    Offset = mod.RomOffset,
                    Length = mod.HeaderLength + mod.CompressedSize,
                    IsReadOnly = false,
                    IsFixedAddress = true,
                });
            }

            if (mod.ModuleId == 0x1B)
            {
                byte[]? data1B = ReadModulePayload(mod, decompressed: true);
                if (data1B != null)
                    mod.SubModules.AddRange(Ami1BSlabParser.ParseSubModules(data1B));
            }

            _modules.Add(mod);
            idx++;

            if (nextOff < 0 || nextOff >= _bootBlockOffset)
                break;
            curOff = nextOff;
        }
    }

    private void ParseRealCore8Chain()
    {
        uint linkPos = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(_firstModulePtrOffset, 4));
        var visited = new HashSet<uint>();
        int idx = 0;

        while (linkPos != 0xFFFFFFFFu && linkPos >= 8 && linkPos <= int.MaxValue && (long)linkPos + 12 <= _bootBlockOffset && visited.Add(linkPos) && idx < 256)
        {
            int hdr = (int)linkPos - 8;
            uint allocCompSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x00, 4));
            uint csum32 = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x04, 4));
            uint nextLinkPos = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x08, 4));
            ushort sizeLow16 = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(hdr + 0x0C, 2));
            byte modId = _romBytes[hdr + 0x0E];
            byte flags = _romBytes[hdr + 0x0F];
            uint subId = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x10, 4));

            if (allocCompSize == 0 || hdr + 20L + allocCompSize > _romBytes.Length)
                break;

            bool csumOk = ((allocCompSize & 3) == 0) && Checksums.VerifySum32LE(_romBytes.AsSpan(hdr, 20 + (int)allocCompSize));
            if (!csumOk)
                _warnings.Add($"AMIBIOS8 module 0x{modId:X2} at 0x{hdr:X} failed 32-bit dword checksum.");

            bool uncompressed = (flags & 0x80) != 0;
            int payloadStart = hdr + 20;
            byte[] compData;
            int exactComp;
            int uncompSize;
            CodecId codec;

            if (!uncompressed && allocCompSize >= 8)
            {
                // Real AMIBIOS8 AMI-LH5 8-byte payload prefix: [u32 exactCompLen (incl. 8B header)][u32 uncompLen][raw LH5]
                uint rawExact = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(payloadStart + 0, 4));
                uint rawUncomp = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(payloadStart + 4, 4));
                exactComp = rawExact >= 8 && rawExact <= allocCompSize ? (int)rawExact : (int)allocCompSize;
                uncompSize = (int)rawUncomp;
                int lh5Len = Math.Max(0, exactComp - 8);
                compData = _romBytes.AsSpan(payloadStart + 8, lh5Len).ToArray();
                codec = CodecId.Lh5;
            }
            else
            {
                exactComp = (int)allocCompSize;
                uncompSize = (int)allocCompSize;
                compData = _romBytes.AsSpan(payloadStart, (int)allocCompSize).ToArray();
                codec = CodecId.None;
            }

            var mod = new AmiModuleEntry
            {
                Index = idx,
                NodeId = $"AMI_{modId:X2}_{idx}",
                ModuleId = modId,
                Flags = flags,
                Checksum32 = csum32,
                Checksum32Valid = csumOk,
                SizeLow16 = sizeLow16,
                SubId = subId,
                RomOffset = hdr,
                HeaderLength = 20,
                OriginalAllocCompSize = (int)allocCompSize,
                AllocCompSize = (int)allocCompSize,
                ExactCompressedSize = exactComp,
                CompressedSize = compData.Length,
                UncompressedSize = uncompSize,
                NextModuleAddr = nextLinkPos,
                Codec = codec,
                IsFixedAddress = (flags & 0x10) != 0 || (flags & 0x40) != 0,
                IsRealCore8Format = true,
                RawHeader = _romBytes.AsSpan(hdr, 20).ToArray(),
                CompressedData = compData,
            };

            if (mod.ModuleId == 0x1B)
            {
                byte[]? data1B = ReadModulePayload(mod, decompressed: true);
                if (data1B != null)
                    mod.SubModules.AddRange(Ami1BSlabParser.ParseSubModules(data1B));
            }

            _modules.Add(mod);
            idx++;
            linkPos = nextLinkPos;
        }

        // Compute exact physical AllocatedSlotLength by sorting physical offsets ascending (chain order is non-monotonic!)
        var byPhysicalOffset = _modules.OrderBy(m => m.RomOffset).ToList();
        for (int i = 0; i < byPhysicalOffset.Count; i++)
        {
            var cur = byPhysicalOffset[i];
            int minNext = _bootBlockOffset;
            if (i + 1 < byPhysicalOffset.Count)
                minNext = Math.Min(minNext, byPhysicalOffset[i + 1].RomOffset);
            if (_amibioscOffset > cur.RomOffset)
                minNext = Math.Min(minNext, _amibioscOffset);

            int ownLen = cur.HeaderLength + cur.AllocCompSize;
            cur.AllocatedSlotLength = Math.Max(ownLen, minNext - cur.RomOffset);
        }
    }

    /// <summary>
    /// Parses every <c>AMIEBBLK</c> (AMI Extended BootBlock) container:
    /// <c>"AMIEBBLK" | u32 firstModuleOffset (0x18) | u16 0 | u16 count | model string | 20-byte AMIBIOS8 module header(s)</c>.
    /// <para>
    /// On X58 the Memory Init PE32 (module 0x55, 0x2E914 B, flag 0x80) exists ONLY here: R3E/R3BE @0x1C0018, R2E @0x1E0018
    /// (P5E3/X38 carry a 0x15 PE32 in the same slot). Rampage III Extreme, P6T and Sabertooth additionally hold an
    /// identical, never-executed earlier copy of the block (@0x20018 / 0x10018) that community mods leave stock.
    /// </para>
    /// </summary>
    private void ParseExtendedBootBlock()
    {
        int search = 0;
        while ((search = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "AMIEBBLK", search)) >= 0)
        {
            int blockOff = search;
            search += 8;
            if (blockOff + 0x18 + 20 > _romBytes.Length) continue;

            uint firstRel = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(blockOff + 0x08, 4));
            ushort declared = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(blockOff + 0x0E, 2));
            if (firstRel < 0x10 || firstRel > 0x200 || declared == 0 || declared > 16) continue;

            int hdr = blockOff + (int)firstRel;
            var visited = new HashSet<int>();
            for (int i = 0; i < 32; i++)
            {
                if (hdr < blockOff + 0x10 || (long)hdr + 20 > _romBytes.Length || !visited.Add(hdr)) break;

                uint allocCompSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x00, 4));
                uint csum32 = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x04, 4));
                uint nextLinkPos = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x08, 4));
                ushort sizeLow16 = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(hdr + 0x0C, 2));
                byte modId = _romBytes[hdr + 0x0E];
                byte flags = _romBytes[hdr + 0x0F];
                uint subId = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(hdr + 0x10, 4));

                if (allocCompSize == 0 || allocCompSize > 0x400000 || (allocCompSize & 3) != 0) break;
                if (hdr + 20L + allocCompSize > _romBytes.Length) break;
                if (modId == 0xFF) break;
                bool csumOk = Checksums.VerifySum32LE(_romBytes.AsSpan(hdr, 20 + (int)allocCompSize));
                if (!csumOk) break;

                bool uncompressed = (flags & 0x80) != 0;
                int payloadStart = hdr + 20;
                byte[] payload;
                int exactComp;
                int uncompSize;
                CodecId codec;

                if (!uncompressed && allocCompSize >= 8)
                {
                    uint rawExact = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(payloadStart + 0, 4));
                    uint rawUncomp = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(payloadStart + 4, 4));
                    exactComp = rawExact >= 8 && rawExact <= allocCompSize ? (int)rawExact : (int)allocCompSize;
                    uncompSize = (int)rawUncomp;
                    int lh5Len = Math.Max(0, exactComp - 8);
                    payload = _romBytes.AsSpan(payloadStart + 8, lh5Len).ToArray();
                    codec = CodecId.Lh5;
                }
                else
                {
                    exactComp = (int)allocCompSize;
                    uncompSize = (int)allocCompSize;
                    payload = _romBytes.AsSpan(payloadStart, (int)allocCompSize).ToArray();
                    codec = CodecId.None;
                }

                _ebblkModules.Add(new AmiModuleEntry
                {
                    Index = _ebblkModules.Count,
                    NodeId = $"AMIEBBLK_{modId:X2}_{_ebblkModules.Count}",
                    ModuleId = modId,
                    Flags = flags,
                    Checksum32 = csum32,
                    Checksum32Valid = csumOk,
                    SizeLow16 = sizeLow16,
                    SubId = subId,
                    RomOffset = hdr,
                    HeaderLength = 20,
                    OriginalAllocCompSize = (int)allocCompSize,
                    AllocCompSize = (int)allocCompSize,
                    ExactCompressedSize = exactComp,
                    CompressedSize = payload.Length,
                    UncompressedSize = uncompSize,
                    NextModuleAddr = nextLinkPos,
                    Codec = codec,
                    IsFixedAddress = true,
                    IsRealCore8Format = true,
                    IsExtendedBootBlock = true,
                    RawHeader = _romBytes.AsSpan(hdr, 20).ToArray(),
                    CompressedData = payload,
                });

                // The block's own chain is normally a single module terminated by 0xFFFFFFFF; a next link that
                // stays inside the block is followed, anything else ends this block.
                // QC F5: int arithmetic overflowed for nextLinkPos 0x7FFFFFED..0x7FFFFFFF (nextHdr + 20 wrapped
                // negative, passed the bounds check and later threw in AsSpan(hdr + 0, 4)) — do 64-bit bounds first.
                if (nextLinkPos == 0xFFFFFFFFu || nextLinkPos < 8 || nextLinkPos > (uint)Math.Max(0, _romBytes.Length - 20)) break;
                long nextHdrLong = (long)nextLinkPos - 8;
                if (nextHdrLong <= hdr || nextHdrLong + 20 > _romBytes.Length) break;
                hdr = (int)nextHdrLong;
            }
        }

        if (_ebblkModules.Count > 0)
            _warnings.Add($"Enumerated {_ebblkModules.Count} AMIEBBLK extended-bootblock module(s): " +
                          string.Join(", ", _ebblkModules.Select(m => $"0x{m.ModuleId:X2} @0x{m.RomOffset:X}")));
    }

    private FirmwareNode BuildFirmwareTree()
    {
        var root = new FirmwareNode
        {
            Id = "ROOT",
            Kind = FirmwareNodeKind.Root,
            Name = $"{SourceName} ({Family}{(_isMirrored4Mb ? " 4MB-Mirrored" : "")})",
            Offset = 0,
            Length = RawBytes.Length,
        };
        root.Metadata["Family"] = Family.ToString();
        root.Metadata["Format"] = _isRealCore8 ? "AMIBIOSC0800 Core 8.00" : Family.ToString();
        root.Metadata["RomSize"] = $"{RawBytes.Length} bytes ({RawBytes.Length / 1024} KB)";
        if (_isMirrored4Mb)
            root.Metadata["Mirrored4MB"] = "True (2 x 2 MB)";
        if (_amibioscOffset >= 0)
            root.Metadata["AMIBIOSC_Offset"] = $"0x{_amibioscOffset:X}";
        if (_bcsOffset >= 0)
            root.Metadata["BCS_Checksum"] = $"0x{_bcsOffset:X} ({(_bcsBankWasZeroSum ? "VALID" : "INVALID")})";

        var modsGroup = new FirmwareNode
        {
            Id = "AMI_MODULES",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"AMIBIOS Module Chain ({_modules.Count} modules)",
            Offset = 0,
            Length = _bootBlockOffset,
        };
        root.AddChild(modsGroup);

        foreach (var mod in _modules)
        {
            var desc = AmiLegacyModuleCatalog.Describe(mod.ModuleId);
            string? subLabel = AmiLegacyModuleCatalog.FormatSubId(mod.ModuleId, mod.SubId);
            string displayName = subLabel != null
                ? $"0x{mod.ModuleId:X2} — {desc.Name} [{subLabel}]"
                : $"0x{mod.ModuleId:X2} — {desc.Name}";

            var node = new FirmwareNode
            {
                Id = mod.NodeId,
                Kind = desc.NodeKind,
                Name = displayName,
                Subtype = desc.Category,
                Offset = mod.RomOffset,
                HeaderLength = mod.HeaderLength,
                Length = mod.IsRealCore8Format ? mod.AllocCompSize : mod.CompressedSize,
                UncompressedLength = mod.UncompressedSize,
                Codec = mod.Codec,
                ModuleId = $"0x{mod.ModuleId:X2}",
                IsFixedAddress = mod.IsFixedAddress,
                IsProtected = desc.IsCoreSizeLocked,
                EngineTag = mod,
            };
            node.Metadata["Flags"] = $"0x{mod.Flags:X2}";
            if (mod.IsRealCore8Format)
            {
                node.Metadata["AllocCompSize"] = $"0x{mod.AllocCompSize:X}";
                node.Metadata["Checksum32"] = mod.Checksum32Valid ? $"0x{mod.Checksum32:X8} (OK)" : $"0x{mod.Checksum32:X8} (BAD)";
                node.Metadata["NextLinkPos"] = $"0x{mod.NextModuleAddr:X8}";
                if (subLabel != null) node.Metadata["SubId"] = subLabel;
            }
            else
            {
                node.Metadata["LoadAddress"] = $"0x{mod.LoadAddress:X8}";
                node.Metadata["NextModuleAddr"] = $"0x{mod.NextModuleAddr:X8}";
            }

            if (mod.ModuleId == 0x06)
            {
                byte[]? dmiData = ReadModulePayload(mod, decompressed: true);
                if (dmiData != null && LegacyBinaryHelpers.IndexOfAscii(dmiData, "_AMIDMI_") >= 0)
                    node.Metadata["DmiFormat"] = "_AMIDMI_ SMBIOS Table";
            }

            foreach (var sub in mod.SubModules)
            {
                node.AddChild(new FirmwareNode
                {
                    Id = $"{mod.NodeId}_SUB_{sub.Index}",
                    Kind = FirmwareNodeKind.LegacySubModule,
                    Name = sub.OffsetIn1B >= 0
                        ? $"SLAB[{sub.Index}] {sub.Name}"
                        : $"SLAB[{sub.Index}] {sub.Name} (dest 0x{sub.DestAddress:X8})",
                    Subtype = $"0x{sub.SubModuleType:X2}",
                    Offset = Math.Max(0, sub.OffsetIn1B),
                    Length = sub.Size,
                    UncompressedLength = sub.Size,
                    IsProtected = true,
                    EngineTag = sub,
                });
            }

            modsGroup.AddChild(node);
        }

        if (_ebblkModules.Count > 0)
        {
            int ebMin = _ebblkModules.Min(m => m.RomOffset);
            int ebMax = _ebblkModules.Max(m => m.RomOffset + m.HeaderLength + m.AllocCompSize);
            var ebGroup = new FirmwareNode
            {
                Id = "AMI_EBBLK",
                Kind = FirmwareNodeKind.FlashRegion,
                Name = $"AMIBIOS Extended BootBlock (AMIEBBLK, {_ebblkModules.Count} module(s))",
                Offset = ebMin,
                Length = ebMax - ebMin,
            };
            root.AddChild(ebGroup);

            foreach (var mod in _ebblkModules)
            {
                var desc = AmiLegacyModuleCatalog.Describe(mod.ModuleId);
                var node = new FirmwareNode
                {
                    Id = mod.NodeId,
                    Kind = desc.NodeKind,
                    Name = $"0x{mod.ModuleId:X2} — {desc.Name} [AMIEBBLK]",
                    Subtype = desc.Category,
                    Offset = mod.RomOffset,
                    HeaderLength = mod.HeaderLength,
                    Length = mod.AllocCompSize,
                    UncompressedLength = mod.UncompressedSize,
                    Codec = mod.Codec,
                    ModuleId = $"0x{mod.ModuleId:X2}",
                    IsFixedAddress = true,
                    IsProtected = desc.IsCoreSizeLocked,
                    EngineTag = mod,
                };
                node.Metadata["Container"] = "AMIEBBLK";
                node.Metadata["Flags"] = $"0x{mod.Flags:X2}";
                node.Metadata["Checksum32"] = mod.Checksum32Valid ? $"0x{mod.Checksum32:X8} (OK)" : $"0x{mod.Checksum32:X8} (BAD)";
                node.Metadata["NextLinkPos"] = $"0x{mod.NextModuleAddr:X8}";
                ebGroup.AddChild(node);
            }
        }

        root.AddChild(new FirmwareNode
        {
            Id = "AMI_BOOTBLOCK",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"AMIBIOS BootBlock ({_bootBlockLength / 1024} KB)",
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
            Name = "AMIBIOS BootBlock & Reset Vector",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            Severity = SecuritySeverity.CriticalBrickRisk,
            Reason = "Contains BootBlock recovery routine, $BCS checksum, and x86 Reset Vector.",
        });

        foreach (var hole in GetProtectedHoles())
        {
            report.ProtectedRanges.Add(new ProtectedRange
            {
                Name = hole.Name,
                Offset = hole.Offset,
                Length = hole.Length,
                Severity = SecuritySeverity.Danger,
                Reason = hole.Notes ?? "Fixed-address ROM hole / NVRAM region.",
            });
        }

        report.Findings.Add(new SecurityFinding
        {
            Code = "LEGACY_AMI_BOOTBLOCK",
            Severity = SecuritySeverity.Info,
            Title = _isMirrored4Mb
                ? "AMIBIOS8 4 MB Dual-2MB Mirrored ROM & BootBlock Protection Active"
                : "AMIBIOS BootBlock Recovery Protection Active",
            Details = $"BootBlock [0x{_bootBlockOffset:X}..0x{_bootBlockOffset + _bootBlockLength:X}) is locked read-only during normal rebuild" +
                      (_bcsOffset >= 0 ? $" ($BCS @0x{_bcsOffset:X}, valid={_bcsBankWasZeroSum})." : "."),
            Recommendation = "Clear CMOS after flashing Setup default or visibility modifications.",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
        });

        return report;
    }

    private AmiLegacySetupModel? TryLoadSetupModel()
    {
        var mod1B = _modules.FirstOrDefault(m => m.ModuleId == 0x1B);
        if (mod1B == null) return null;

        byte[]? data1B = ReadModulePayload(mod1B, decompressed: true);
        if (data1B == null) return null;

        var mod21 = FindPreferredLanguageModule(_modules);
        byte[]? data21 = mod21 != null ? ReadModulePayload(mod21, decompressed: true) : null;

        var model = new AmiLegacySetupModel(Family, data1B, data21, $"{SourceName} [1B/21]");
        return model.AllQuestions.Count > 0 || model.Forms.Count > 0 || model.CanRenameStrings ? model : null;
    }

    private static AmiModuleEntry? FindPreferredLanguageModule(IReadOnlyList<AmiModuleEntry> modules)
    {
        // Prefer US English ("US" = 0x5553 in low 16 bits of SubId) when multiple 0x21 language packs exist
        return modules.FirstOrDefault(m => m.ModuleId == 0x21 && (m.SubId & 0xFFFF) == 0x5553)
            ?? modules.FirstOrDefault(m => m.ModuleId == 0x21);
    }

    private bool ReencodeModulePayload(AmiModuleEntry mod, byte[] newUncompressed, out string? error)
    {
        var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, mod.Codec, newUncompressed, includeFramingHeader: false);
        if (!enc.Success)
        {
            error = $"Failed to re-encode AMIBIOS module 0x{mod.ModuleId:X2} ({mod.Codec}): {enc.Error}";
            return false;
        }

        mod.UncompressedSize = newUncompressed.Length;
        mod.CompressedSize = enc.Data.Length;
        mod.ExactCompressedSize = mod.IsRealCore8Format && mod.Codec == CodecId.Lh5
            ? 8 + enc.Data.Length
            : enc.Data.Length;
        mod.AllocCompSize = mod.IsRealCore8Format
            ? BinaryCursor.AlignUp(mod.ExactCompressedSize, 4)
            : enc.Data.Length;
        mod.CompressedData = enc.Data;
        mod.DecompressedData = newUncompressed;
        mod.IsModified = true;
        error = null;
        return true;
    }

    private static int GetStockFootprint(AmiModuleEntry mod) =>
        mod.HeaderLength + (mod.OriginalAllocCompSize > 0 ? mod.OriginalAllocCompSize : mod.CompressedSize);

    private static int GetOnDiskPayloadLength(AmiModuleEntry mod)
    {
        if (!mod.IsRealCore8Format)
            return mod.CompressedData.Length;
        int exact = mod.Codec == CodecId.Lh5 ? 8 + mod.CompressedData.Length : mod.CompressedData.Length;
        return BinaryCursor.AlignUp(exact, 4);
    }

    private void WriteAmiModuleAt(Span<byte> rom, AmiModuleEntry mod, int offset, uint nextAddr)
    {
        if (mod.IsRealCore8Format)
        {
            int exactLen = mod.Codec == CodecId.Lh5 ? 8 + mod.CompressedData.Length : mod.CompressedData.Length;
            int allocLen = BinaryCursor.AlignUp(exactLen, 4);
            ushort szLo = allocLen >= 0xFFFF ? (ushort)0xFFFF : (ushort)allocLen;

            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x00, 4), (uint)allocLen);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x04, 4), 0u); // Checksum32 filled below
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x08, 4), nextAddr);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x0C, 2), szLo);
            rom[offset + 0x0E] = mod.ModuleId;
            rom[offset + 0x0F] = mod.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x10, 4), mod.SubId);

            int payOff = offset + 20;
            if (mod.Codec == CodecId.Lh5)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(payOff + 0, 4), (uint)exactLen);
                BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(payOff + 4, 4), (uint)mod.UncompressedSize);
                mod.CompressedData.CopyTo(rom.Slice(payOff + 8));
            }
            else
            {
                mod.CompressedData.CopyTo(rom.Slice(payOff));
            }

            // Pad alignment bytes to 4-byte AllocCompSize with 0xFF
            for (int p = exactLen; p < allocLen; p++)
                rom[payOff + p] = 0xFF;

            // Compute 32-bit additive zero-sum checksum at hdr + 0x04 over [hdr .. hdr + 20 + allocLen)
            uint sum = Checksums.Sum32LE(rom.Slice(offset, 20 + allocLen));
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x04, 4), unchecked(0u - sum));
            return;
        }

        if (mod.IsAmi6Format)
        {
            ushort nextRel = nextAddr == 0xFFFFFFFFu ? (ushort)0xFFFF : (ushort)(nextAddr & 0xFFFF);
            ushort nextSeg = nextAddr == 0xFFFFFFFFu ? (ushort)0xFFFF : (ushort)(nextAddr >> 16);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x00, 2), nextRel);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x02, 2), nextSeg);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x04, 2), (ushort)(mod.LoadAddress & 0xFFFF));
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x06, 2), (ushort)(mod.LoadAddress >> 16));
            rom[offset + 0x08] = mod.Flags;
            rom[offset + 0x09] = mod.ModuleId;
            BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x0A, 2), (ushort)mod.CompressedData.Length);
            mod.CompressedData.CopyTo(rom.Slice(offset + mod.HeaderLength));
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x00, 4), nextAddr);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x04, 4), mod.LoadAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x08, 4), (uint)mod.UncompressedSize);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x0C, 4), (uint)mod.CompressedData.Length);
            rom[offset + 0x10] = mod.ModuleId;
            rom[offset + 0x11] = mod.Flags;
            rom[offset + 0x12] = 0;
            rom[offset + 0x13] = mod.Instance;
            mod.CompressedData.CopyTo(rom.Slice(offset + mod.HeaderLength));
            Checksums.FixSum8InPlace(rom.Slice(offset, mod.HeaderLength + mod.CompressedData.Length), 0x12);
        }
    }

    private static int FindFreeGap(ReadOnlySpan<byte> rom, List<(int Start, int End)> occupied, int limit, int needed, int alignment)
    {
        var sorted = occupied.OrderBy(r => r.Start).ToList();
        int cursor = 0x10;
        foreach (var (s, e) in sorted)
        {
            int aligned = BinaryCursor.AlignUp(cursor, alignment);
            if (aligned + needed <= s && IsAllErased(rom.Slice(aligned, needed)))
                return aligned;
            cursor = Math.Max(cursor, e);
        }

        int tailAligned = BinaryCursor.AlignUp(cursor, alignment);
        if (tailAligned + needed <= limit && IsAllErased(rom.Slice(tailAligned, needed)))
            return tailAligned;

        // Secondary scan for any contiguous 0xFF run outside occupied regions
        int runStart = -1;
        for (int pos = 0x10; pos < limit; pos++)
        {
            if (rom[pos] == 0xFF && !IntersectsAny(occupied, pos, 1))
            {
                if (runStart < 0) runStart = BinaryCursor.AlignUp(pos, alignment);
                if (pos >= runStart && pos - runStart + 1 >= needed)
                    return runStart;
            }
            else
            {
                runStart = -1;
            }
        }
        return -1;
    }

    private static bool IsAllErased(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
            if (b != 0xFF) return false;
        return true;
    }

    private static bool IntersectsAny(List<(int Start, int End)> ranges, int off, int len)
    {
        foreach (var (s, e) in ranges)
            if (off < e && off + len > s) return true;
        return false;
    }

    private uint EncodePointer(int romOffset) =>
        _usesPhysicalPointers ? LegacyBinaryHelpers.RomOffsetToPhysical(romOffset, _romBytes.Length) : (uint)romOffset;

    private List<FlashRegion> GetProtectedHoles() =>
        _regions.Where(r => r.Kind == FlashRegionKind.RomHole).ToList();

    private static AmiModuleEntry CloneModule(AmiModuleEntry src) => new()
    {
        Index = src.Index,
        NodeId = src.NodeId,
        ModuleId = src.ModuleId,
        Flags = src.Flags,
        Instance = src.Instance,
        HeaderChecksum = src.HeaderChecksum,
        Checksum32 = src.Checksum32,
        Checksum32Valid = src.Checksum32Valid,
        SizeLow16 = src.SizeLow16,
        SubId = src.SubId,
        RomOffset = src.RomOffset,
        HeaderLength = src.HeaderLength,
        AllocatedSlotLength = src.AllocatedSlotLength,
        OriginalAllocCompSize = src.OriginalAllocCompSize,
        AllocCompSize = src.AllocCompSize,
        ExactCompressedSize = src.ExactCompressedSize,
        NextModuleAddr = src.NextModuleAddr,
        LoadAddress = src.LoadAddress,
        UncompressedSize = src.UncompressedSize,
        CompressedSize = src.CompressedSize,
        Codec = src.Codec,
        IsFixedAddress = src.IsFixedAddress,
        IsAmi6Format = src.IsAmi6Format,
        IsRealCore8Format = src.IsRealCore8Format,
        RawHeader = (byte[])src.RawHeader.Clone(),
        CompressedData = (byte[])src.CompressedData.Clone(),
        DecompressedData = src.DecompressedData != null ? (byte[])src.DecompressedData.Clone() : null,
        IsModified = src.IsModified,
    };
}
