using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.PhoenixLegacy;

/// <summary>
/// PhoenixBIOS 4.0 / FirstBIOS legacy engine (Phoenix BIOS Editor / PhoenixTool / phnxdeco parity).
/// </summary>
public sealed class PhoenixLegacyEngine : IFirmwareEngine
{
    public string EngineName => "Phoenix Legacy BIOS Engine (PhoenixBIOS 4.0 / FirstBIOS)";

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyPhoenix,
    };

    public int ProbeConfidence(ReadOnlySpan<byte> imageBytes, ContainerInfo container, out FirmwareFamily detectedFamily)
    {
        detectedFamily = FirmwareFamily.Unknown;
        if (imageBytes.Length < 0x10000) return 0;

        SplitWphIfNeeded(imageBytes, container, out var rom, out _, out _);
        if (rom.Length < 0x10000) return 0;

        int bbSearch = Math.Max(0, rom.Length - 0x20000);
        bool hasBcpsys = LegacyBinaryHelpers.IndexOfAscii(rom, "BCPSYS", bbSearch) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "BCPSYS", 0) >= 0;
        bool hasBcpOther = LegacyBinaryHelpers.IndexOfAscii(rom, "BCPVPD", bbSearch) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "BCPNV", bbSearch) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "BCPSM", bbSearch) >= 0;
        bool hasPhoenixSig = LegacyBinaryHelpers.IndexOfAscii(rom, "$PHOENIX", bbSearch) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "PhoenixBIOS", bbSearch) >= 0
            || LegacyBinaryHelpers.IndexOfAscii(rom, "FirstBIOS", bbSearch) >= 0;

        // Avoid claiming Phoenix-Award 6.00PG images (those have LHA chain + Award BootBlock)
        if (LegacyBinaryHelpers.IndexOfAscii(rom, "Award BootBlock", bbSearch) >= 0)
            return 0;

        if (hasBcpsys && (hasBcpOther || hasPhoenixSig))
        {
            detectedFamily = FirmwareFamily.LegacyPhoenix;
            return 97;
        }
        if (hasBcpsys)
        {
            detectedFamily = FirmwareFamily.LegacyPhoenix;
            return 88;
        }
        if (hasPhoenixSig && hasBcpOther)
        {
            detectedFamily = FirmwareFamily.LegacyPhoenix;
            return 82;
        }
        return 0;
    }

    public IFirmwareImage Load(byte[] rawBytes, string sourceName, ContainerInfo container, CodecRegistry codecs)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(codecs);

        SplitWphIfNeeded(rawBytes, container, out var romSpan, out var effectiveContainer, out _);
        byte[] romBytes = romSpan.ToArray();

        return new PhoenixLegacyImage(sourceName, rawBytes, romBytes, effectiveContainer, codecs, this);
    }

    /// <summary>
    /// Detects and slices WinPhlash `.WPH` trailing platform/signature blocks when the caller passed a raw `.WPH` file.
    /// </summary>
    internal static void SplitWphIfNeeded(
        ReadOnlySpan<byte> raw,
        ContainerInfo inputContainer,
        out ReadOnlySpan<byte> romPayload,
        out ContainerInfo effectiveContainer,
        out bool detectedWph)
    {
        detectedWph = false;
        if (inputContainer.PayloadLength > 0 && inputContainer.PayloadOffset + inputContainer.PayloadLength <= raw.Length)
        {
            romPayload = raw.Slice(inputContainer.PayloadOffset, inputContainer.PayloadLength);
            effectiveContainer = inputContainer;
            detectedWph = inputContainer.WrapperKind == WrapperKind.PhoenixWph;
            return;
        }

        int lowerPow2 = LegacyBinaryHelpers.NearestLowerPowerOfTwo(raw.Length);
        if (raw.Length > lowerPow2 && raw.Length - lowerPow2 <= 0x20000)
        {
            var trailer = raw.Slice(lowerPow2);
            if (LegacyBinaryHelpers.IndexOfAscii(trailer, "$WPH") >= 0
                || LegacyBinaryHelpers.IndexOfAscii(trailer, "BCPSYS") >= 0
                || LegacyBinaryHelpers.IndexOfAscii(trailer, "Phoenix") >= 0
                || LegacyBinaryHelpers.IndexOfAscii(trailer, "PHE") >= 0)
            {
                detectedWph = true;
                romPayload = raw.Slice(0, lowerPow2);
                effectiveContainer = new ContainerInfo
                {
                    WrapperKind = WrapperKind.PhoenixWph,
                    Description = $"WinPhlash .WPH container ({lowerPow2 / 1024} KB ROM + {trailer.Length} B trailer)",
                    PayloadOffset = 0,
                    PayloadLength = lowerPow2,
                    TrailerOffset = lowerPow2,
                    TrailerLength = trailer.Length,
                    VendorHint = "Phoenix",
                };
                return;
            }
        }

        romPayload = raw;
        effectiveContainer = inputContainer.PayloadLength > 0
            ? inputContainer
            : new ContainerInfo { PayloadOffset = 0, PayloadLength = raw.Length };
    }
}

/// <summary>
/// Parsed PhoenixBIOS 4.0 / FirstBIOS firmware image supporting BCP block inspection, 27-byte linked module walking,
/// LZINT/LZSS/LH5/None codecs, TEMPLAT/STRINGS/BCPVPD editing, whitelist patching, and 16-bit/8-bit checksum rebuilding.
/// </summary>
public sealed class PhoenixLegacyImage : IFirmwareImage
{
    private readonly byte[] _romBytes;
    private readonly CodecRegistry _codecs;
    private readonly PhoenixLegacyEngine _engine;
    private readonly List<PhoenixBcpBlock> _bcpBlocks = new();
    private readonly List<PhoenixModuleEntry> _modules = new();
    private readonly List<FlashRegion> _regions = new();
    private readonly List<string> _warnings = new();
    private readonly LegacyChecksumProfile _checksumProfile;
    private readonly PhoenixSetupModel? _setupModel;
    private readonly List<LegacyByteRange> _moduleFootprints;
    private readonly List<LegacyByteRange> _unownedRegions;
    private readonly int? _stockMainChecksumSlot;
    private readonly int? _stockGlobalChecksumSlot;

    private readonly int _bootBlockOffset;
    private readonly int _bootBlockLength;
    private int _bcpsysLastModPtrOffset = -1;
    private bool _usesPhysicalPointers;

    public PhoenixLegacyImage(
        string sourceName,
        byte[] originalFullBytes,
        byte[] romBytes,
        ContainerInfo container,
        CodecRegistry codecs,
        PhoenixLegacyEngine engine)
    {
        SourceName = sourceName;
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
            Name = "Phoenix 4.0 Module Area",
            Offset = 0,
            Length = _bootBlockOffset,
            IsReadOnly = false,
            IsFixedAddress = false,
        });
        _regions.Add(new FlashRegion
        {
            Kind = FlashRegionKind.BootBlock,
            Name = $"Phoenix F000 BootBlock & BCP Area ({_bootBlockLength / 1024} KB, Immutable)",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            IsReadOnly = true,
            IsFixedAddress = true,
            Notes = "Contains BCP chain (BCPSYS/BCPVPD/BCPNV/BCPSM), $PHOENIX anchor, and x86 Reset Vector.",
        });

        ParseBcpChain();
        ParseModuleChain();

        _moduleFootprints = _modules
            .Select(m => new LegacyByteRange(m.RomOffset, m.RomOffset + Math.Max(0, m.HeaderLength + m.CompressedSize)))
            .ToList();
        int chainStart = _modules.Count > 0 ? _modules.Min(m => m.RomOffset) : 0;
        int chainEnd = _modules.Count > 0 ? _modules.Max(m => m.RomOffset + Math.Max(0, m.HeaderLength + m.CompressedSize)) : 0;
        _unownedRegions = LegacyRebuildInvariants.ComputeUnownedFirmwareRegions(
            _romBytes, _bootBlockOffset, _moduleFootprints, chainStart, chainEnd);
        if (_unownedRegions.Any(r => r.Length >= 64))
            _warnings.Add($"Phoenix image holds {_unownedRegions.Count(r => r.Length >= 64)} firmware block(s) outside the 27-byte module chain " +
                          $"({string.Join(", ", _unownedRegions.Where(r => r.Length >= 64).Take(4).Select(r => $"0x{r.Start:X}..0x{r.End:X}"))}); they are preserved verbatim by rebuild.");
        if (_modules.Any(m => m.ClassChar == 'C'))
            _warnings.Add("Phoenix 4.0 microcode is stored in Class C modules (UPDATE*.ROM): PhoenixLegacyMicrocodeEngine scans and swaps it. " +
                          "The CLI `ucode` command only lists it once the CLI resolves that engine for LegacyPhoenix images.");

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
    public FirmwareFamily Family => FirmwareFamily.LegacyPhoenix;
    public byte[] RawBytes { get; }
    public ContainerInfo Container { get; }
    public FirmwareNode RootNode { get; }
    public IReadOnlyList<FlashRegion> Regions => _regions;
    public IReadOnlyList<string> Warnings => _warnings;
    public ISetupModel? Setup => _setupModel;
    public SecurityReport? Security { get; }
    public IReadOnlyList<PhoenixBcpBlock> BcpBlocks => _bcpBlocks;
    public IReadOnlyList<PhoenixModuleEntry> Modules => _modules;
    public int BootBlockOffset => _bootBlockOffset;
    public int BootBlockLength => _bootBlockLength;

    public (FirmwarePatchPlan Plan, PatchApplySummary Summary) ApplyPatchRules(IReadOnlyList<PatchRule> rules) =>
        LegacyPatchExecutor.BuildPatchPlan(this, rules);

    public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.EngineTag is PhoenixModuleEntry mod)
            return ReadModulePayload(mod, decompressed);
        if (node.EngineTag is PhoenixBcpBlock bcp)
            return (byte[])bcp.RawBytes.Clone();
        if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= _romBytes.Length)
            return _romBytes.AsSpan(node.Offset, node.Length).ToArray();
        return null;
    }

    public byte[]? ReadModulePayload(PhoenixModuleEntry mod, bool decompressed = true)
    {
        if (!decompressed || mod.Codec == CodecId.None || mod.Codec == CodecId.Lh0)
            return (byte[])mod.CompressedData.Clone();

        if (mod.DecompressedData != null)
            return (byte[])mod.DecompressedData.Clone();

        var dec = LegacyBinaryHelpers.DecodeModule(_codecs, mod.Codec, mod.CompressedData, mod.ExpandedSize, includeFramingHeader: false);
        if (!dec.Success)
        {
            _warnings.Add($"Failed to decompress Phoenix module '{mod.FileName}' ({mod.Codec}) at 0x{mod.RomOffset:X}: {dec.Error}");
            return null;
        }

        mod.DecompressedData = dec.Data;
        return (byte[])dec.Data.Clone();
    }

    public BuildResult Rebuild(FirmwarePatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var workingMods = _modules.Select(CloneModule).ToList();
        var rawPatches = new List<PatchOperation>();
        var allowedBbOffsets = new HashSet<int>();
        bool modelHasEdits = _setupModel != null && (_setupModel.HasTemplatEdits || _setupModel.HasStringsEdits || _setupModel.HasVpdEdits);
        bool hasEdits = !plan.IsEmpty || modelHasEdits;

        // 1. Apply pending PhoenixSetupModel edits (TEMPLAT0, STRINGS0, BCPVPD)
        if (_setupModel != null)
        {
            if (_setupModel.HasTemplatEdits)
            {
                var tmpl = workingMods.FirstOrDefault(m => m.ClassChar == 'T');
                if (tmpl != null)
                {
                    byte[] updated = _setupModel.GetUpdatedTemplat();
                    if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize("TEMPLAT0.ROM", tmpl.ExpandedSize, updated.Length, isCoreModule: true, out string? err))
                        return BuildResult.Fail(err!);
                    if (!ReencodePhoenixModule(tmpl, updated, out string? encErr))
                        return BuildResult.Fail(encErr!);
                }
            }

            if (_setupModel.HasStringsEdits)
            {
                var strMod = workingMods.FirstOrDefault(m => m.ClassChar == 'S');
                byte[]? updatedStr = _setupModel.GetUpdatedStrings();
                if (strMod != null && updatedStr != null)
                {
                    if (!ReencodePhoenixModule(strMod, updatedStr, out string? encErr))
                        return BuildResult.Fail(encErr!);
                }
            }

            if (_setupModel.HasVpdEdits && _setupModel.BcpVpdRomOffset >= 0)
            {
                byte[]? updatedVpd = _setupModel.GetUpdatedBcpVpd();
                if (updatedVpd != null)
                {
                    rawPatches.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.OverwriteBytes,
                        Offset = _setupModel.BcpVpdRomOffset,
                        NewBytes = updatedVpd,
                        Description = "Write updated Phoenix BCPVPD DMI strings.",
                    });
                    for (int i = 0; i < updatedVpd.Length; i++)
                        allowedBbOffsets.Add(_setupModel.BcpVpdRomOffset + i);
                }
            }
        }

        // 2. Apply explicit PatchOperations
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
                        return BuildResult.Fail($"Phoenix module '{op.TargetNodeId}' not found.");

                    var desc = PhoenixLegacyCatalog.Describe(target.ClassChar);
                    if (!LegacyRebuildInvariants.ValidateCoreUncompressedSize(
                            target.FileName, target.ExpandedSize, op.NewBytes.Length, desc.IsCoreSizeLocked, out string? sizeErr))
                        return BuildResult.Fail(sizeErr!);

                    if (!ReencodePhoenixModule(target, op.NewBytes, out string? encErr))
                        return BuildResult.Fail(encErr!);
                    break;
                }

                case PatchOperationKind.InsertNode:
                {
                    (char cls, byte inst, CodecId prefCodec) = op.EnginePayload switch
                    {
                        ValueTuple<char, byte, CodecId> t => t,
                        ValueTuple<char, byte> t2 => (t2.Item1, t2.Item2, PickDefaultCodec()),
                        char c => (c, (byte)workingMods.Count(m => m.ClassChar == c), PickDefaultCodec()),
                        _ => ('U', (byte)workingMods.Count(m => m.ClassChar == 'U'), PickDefaultCodec()),
                    };

                    var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, prefCodec, op.NewBytes, includeFramingHeader: false);
                    if (!enc.Success)
                        return BuildResult.Fail($"Failed to encode inserted Phoenix module '{cls}{inst}': {enc.Error}");

                    workingMods.Add(new PhoenixModuleEntry
                    {
                        Index = workingMods.Count,
                        NodeId = $"PHX_{cls}{inst}_{workingMods.Count}",
                        ClassChar = cls,
                        Instance = inst,
                        CompressionByte = PhoenixLegacyCatalog.CodecToCompressionByte(prefCodec, 0x02),
                        Codec = prefCodec,
                        HeaderLength = PhoenixModuleEntry.HeaderSize27,
                        CompressedSize = enc.Data.Length,
                        ExpandedSize = op.NewBytes.Length,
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
                        return BuildResult.Fail($"Phoenix module '{op.TargetNodeId}' not found for deletion.");

                    var desc = PhoenixLegacyCatalog.Describe(target.ClassChar);
                    if (desc.IsCoreSizeLocked && !plan.AllowProtectedRangeOverride)
                        return BuildResult.Fail($"Refusing to delete core Phoenix module '{target.FileName}' without override.");

                    workingMods.Remove(target);
                    break;
                }

                case PatchOperationKind.OverwriteBytes:
                    rawPatches.Add(op);
                    break;

                case PatchOperationKind.UpdateSetupDefaults:
                    break;

                default:
                    return BuildResult.Fail($"Unsupported patch operation kind '{op.Kind}' for Phoenix engine.");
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
                Summary = "No edits pending; emitted byte-identical Phoenix BIOS image.",
                Verification = LegacyRebuildInvariants.VerifyRebuiltRom(_romBytes, _romBytes, _checksumProfile, GetProtectedHoles(), null, false),
            };
        }

        // 3. Decide Tier-1 In-Place vs Tier-2 Compacting Rebuild
        var rebuilt = (byte[])_romBytes.Clone();
        bool sameLayout = workingMods.Count == _modules.Count
            && workingMods.Zip(_modules).All(p => p.First.NodeId == p.Second.NodeId && p.First.RomOffset == p.Second.RomOffset);
        bool allFitInPlace = sameLayout && workingMods.All(m =>
            !m.IsModified || (m.HeaderLength + m.CompressedData.Length <= m.AllocatedSlotLength));

        bool usedInPlace = false;
        var holes = GetProtectedHoles();
        var writtenModules = new List<(PhoenixModuleEntry Mod, int Offset, int Length)>();

        if (allFitInPlace)
        {
            usedInPlace = true;
            foreach (var mod in workingMods)
            {
                if (!mod.IsModified) continue;
                // QC F4: clear only the module's own stock footprint (HeaderLength + stock CompressedSize), never the
                // whole AllocatedSlotLength — that slot is the distance to the NEXT module/boundary and can span erased
                // gaps or unowned firmware blocks that must stay byte-identical.
                var orig = _modules.FirstOrDefault(o => string.Equals(o.NodeId, mod.NodeId, StringComparison.OrdinalIgnoreCase));
                int oldFootprint = orig != null ? orig.HeaderLength + orig.CompressedSize : mod.HeaderLength + mod.CompressedData.Length;
                int slot = Math.Min(oldFootprint, _bootBlockOffset - mod.RomOffset);
                if (slot <= 0)
                    return BuildResult.Fail($"Phoenix module '{mod.FileName}' at 0x{mod.RomOffset:X} has no editable slot inside the module area.");
                rebuilt.AsSpan(mod.RomOffset, slot).Fill(0xFF);
                WritePhoenixModule27(rebuilt, mod, mod.RomOffset, mod.PrevAddr);
                writtenModules.Add((mod, mod.RomOffset, PhoenixModuleEntry.HeaderSize27 + mod.CompressedData.Length));
            }
        }
        else
        {
            // Tier-2 compacting rebuild. QC F1: never blanket-fill the module area — erase ONLY the stock footprints
            // of the parsed 27-byte modules and pack into protected-free intervals, so firmware blocks that live
            // outside the module chain (vendor OEM/OEM-logo blobs, update blocks) stay byte-identical.
            var packProtected = new List<LegacyByteRange>();
            packProtected.AddRange(holes.Select(h => new LegacyByteRange(h.Offset, h.EndOffset)));
            packProtected.AddRange(_unownedRegions);
            foreach (var fixedMod in workingMods.Where(m => m.IsFixedAddress))
                packProtected.Add(new LegacyByteRange(fixedMod.RomOffset, fixedMod.RomOffset + fixedMod.HeaderLength + fixedMod.CompressedData.Length));

            var intervals = LegacyRebuildInvariants.ComputeMovableIntervals(_bootBlockOffset, packProtected);

            foreach (var orig in _modules)
            {
                int len = Math.Min(orig.HeaderLength + orig.CompressedSize, Math.Max(0, _bootBlockOffset - orig.RomOffset));
                if (orig.RomOffset >= 0 && len > 0)
                    rebuilt.AsSpan(orig.RomOffset, len).Fill(0xFF);
            }

            var movable = workingMods.Where(m => !m.IsFixedAddress).ToList();
            var fixedMods = workingMods.Where(m => m.IsFixedAddress).ToList();

            int ivIdx = 0;
            int cursor = intervals.Count > 0 ? intervals[0].Start : 0;
            var placed = new List<(PhoenixModuleEntry Mod, int Offset)>();

            foreach (var mod in movable)
            {
                int needed = PhoenixModuleEntry.HeaderSize27 + mod.CompressedData.Length;
                bool ok = false;
                while (ivIdx < intervals.Count)
                {
                    int aligned = BinaryCursor.AlignUp(cursor, 16);
                    if (aligned + needed <= intervals[ivIdx].End)
                    {
                        placed.Add((mod, aligned));
                        cursor = aligned + needed;
                        ok = true;
                        break;
                    }
                    ivIdx++;
                    if (ivIdx < intervals.Count) cursor = intervals[ivIdx].Start;
                }
                if (!ok)
                    return BuildResult.Fail($"Insufficient ROM space to pack Phoenix module '{mod.FileName}' ({needed} bytes).");
            }

            foreach (var fm in fixedMods)
                placed.Add((fm, fm.RomOffset));

            placed = placed.OrderBy(p => p.Offset).ToList();

            // Write chain with backward PrevAddr pointers (head has PrevAddr = 0xFFFFFFFF; tail is referenced by BCPSYS)
            for (int i = 0; i < placed.Count; i++)
            {
                uint prevAddr = i == 0 ? 0xFFFFFFFFu : EncodePointer(placed[i - 1].Offset);
                WritePhoenixModule27(rebuilt, placed[i].Mod, placed[i].Offset, prevAddr);
                writtenModules.Add((placed[i].Mod, placed[i].Offset, PhoenixModuleEntry.HeaderSize27 + placed[i].Mod.CompressedData.Length));
            }

            // Update BCPSYS tail module pointer inside BootBlock
            if (placed.Count > 0 && _bcpsysLastModPtrOffset >= 0 && _bcpsysLastModPtrOffset + 4 <= rebuilt.Length)
            {
                uint newTail = EncodePointer(placed[^1].Offset);
                uint oldTail = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(_bcpsysLastModPtrOffset, 4));
                if (newTail != oldTail)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(rebuilt.AsSpan(_bcpsysLastModPtrOffset, 4), newTail);
                    for (int b = 0; b < 4; b++) allowedBbOffsets.Add(_bcpsysLastModPtrOffset + b);
                }
            }
        }

        // Apply raw byte patches (including BCPVPD DMI updates)
        foreach (var op in rawPatches)
        {
            if (op.Offset < 0 || op.Offset + op.NewBytes.Length > rebuilt.Length)
                return BuildResult.Fail($"Raw patch at 0x{op.Offset:X} exceeds ROM bounds.");
            op.NewBytes.CopyTo(rebuilt.AsSpan(op.Offset));
        }

        // 4. Balance Phoenix global 16-bit LE / 8-bit checksums (recording exactly which bytes the fix-ups changed)
        var beforeBalance = (byte[])rebuilt.Clone();
        LegacyRebuildInvariants.BalanceChecksums(rebuilt, _checksumProfile, preferredMainChecksum8Offset: _stockMainChecksumSlot, preferredGlobalChecksum8Offset: _stockGlobalChecksumSlot);
        var balanceRanges = LegacyRebuildInvariants.DiffChangedRanges(beforeBalance, rebuilt);

        // 5. Full verification + complete re-parse
        var verification = LegacyRebuildInvariants.VerifyRebuiltRom(
            _romBytes,
            rebuilt,
            _checksumProfile,
            holes,
            allowedBbOffsets,
            plan.AllowProtectedRangeOverride,
            reparseVerifier: bytes =>
            {
                try
                {
                    var reparsed = (PhoenixLegacyImage)_engine.Load(bytes, SourceName, new ContainerInfo { PayloadOffset = 0, PayloadLength = bytes.Length }, _codecs);
                    bool ok = reparsed.Modules.Count == workingMods.Count && reparsed.BcpBlocks.Count > 0;
                    return new VerificationCheck
                    {
                        Name = "PhoenixFullReparse",
                        Passed = ok,
                        Detail = ok
                            ? $"Re-parsed {reparsed.Modules.Count} Phoenix 27-byte module(s) and {reparsed.BcpBlocks.Count} BCP block(s)."
                            : $"Reparse mismatch: modules {reparsed.Modules.Count}/{workingMods.Count}, BCP blocks {reparsed.BcpBlocks.Count}.",
                    };
                }
                catch (Exception ex)
                {
                    return new VerificationCheck { Name = "PhoenixFullReparse", Passed = false, Detail = ex.Message };
                }
            });

        // 6. Rebuild-region invariant (QC F1): every stock byte the 27-byte module chain does not own is preserved,
        //    and every rewritten module really landed on disk at its target offset.
        var allowed = new List<LegacyByteRange>();
        allowed.AddRange(_moduleFootprints);
        foreach (var (_, offset, length) in writtenModules) allowed.Add(new LegacyByteRange(offset, offset + length));
        foreach (var op in rawPatches) allowed.Add(new LegacyByteRange(op.Offset, op.Offset + op.NewBytes.Length));
        allowed.AddRange(balanceRanges);

        var stockPreserved = LegacyRebuildInvariants.VerifyStockBytesPreserved(_romBytes, rebuilt, _bootBlockOffset, allowed);
        verification.Checks.Add(stockPreserved);
        if (!stockPreserved.Passed)
            verification.Errors.Add($"Rebuild region invariant failed: {stockPreserved.Detail}");

        var notWritten = new List<string>();
        foreach (var (mod, offset, length) in writtenModules)
        {
            bool inBounds = offset >= 0 && offset + length <= rebuilt.Length;
            bool headerOk = inBounds
                && rebuilt[offset + 0x04] == (byte)mod.ClassChar
                && rebuilt[offset + 0x05] == mod.Instance
                && BinaryPrimitives.ReadUInt32LittleEndian(rebuilt.AsSpan(offset + 0x0B, 4)) == (uint)mod.CompressedData.Length;
            bool payloadOk = inBounds
                && rebuilt.AsSpan(offset + PhoenixModuleEntry.HeaderSize27, mod.CompressedData.Length).SequenceEqual(mod.CompressedData);
            if (!headerOk || !payloadOk)
                notWritten.Add($"'{mod.FileName}' @0x{offset:X}");
        }
        bool targetsOk = notWritten.Count == 0;
        verification.Checks.Add(new VerificationCheck
        {
            Name = "ModifiedTargetsWritten",
            Passed = targetsOk,
            Detail = targetsOk
                ? $"{writtenModules.Count} rewritten Phoenix module(s) verified on disk at their target offset(s)."
                : $"Edited Phoenix target(s) were not written as intended: {string.Join(", ", notWritten.Take(4))}.",
        });
        if (!targetsOk)
            verification.Errors.Add("One or more edited Phoenix modules were silently dropped (the payload at its target offset did not change).");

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

        // Intended-range declarations for the CLI post-write verifier (QC F5): PhoenixSetupModel edits mutate TEMPLAT0 /
        // STRINGS0 (and BCPVPD via a raw patch) without plan operations, and the checksum balance touches a padding
        // word; declare those ranges so `setup ... set-access` / recipe applies verify cleanly. UpdateSetupDefaults
        // operations are declarative only — the Phoenix rebuild ignores them.
        if (modelHasEdits)
        {
            var declaredRanges = new List<LegacyByteRange>();
            if (!usedInPlace && writtenModules.Count > 0)
            {
                // Compacting rebuild: cover the stock and the new module-chain span (layout shift the rebuild validated).
                int stockStart = _moduleFootprints.Count > 0 ? _moduleFootprints.Min(r => r.Start) : 0;
                int stockEnd = _moduleFootprints.Count > 0 ? _moduleFootprints.Max(r => r.End) : 0;
                int newStart = writtenModules.Min(w => w.Offset);
                int newEnd = writtenModules.Max(w => w.Offset + w.Length);
                declaredRanges.Add(new LegacyByteRange(Math.Min(stockStart, newStart), Math.Max(stockEnd, newEnd)));
            }
            else
            {
                foreach (var (mod, offset, length) in writtenModules)
                {
                    declaredRanges.Add(new LegacyByteRange(offset, offset + length));
                    var orig = _modules.FirstOrDefault(o => string.Equals(o.NodeId, mod.NodeId, StringComparison.OrdinalIgnoreCase));
                    if (orig != null) declaredRanges.Add(new LegacyByteRange(orig.RomOffset, orig.RomOffset + orig.HeaderLength + orig.CompressedSize));
                }
            }
            foreach (var op in rawPatches) declaredRanges.Add(new LegacyByteRange(op.Offset, op.Offset + op.NewBytes.Length));
            declaredRanges.AddRange(balanceRanges);

            foreach (var range in LegacyRebuildInvariants.MergeRanges(declaredRanges, 0, _bootBlockOffset))
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateSetupDefaults,
                    TargetSectionOffset = range.Start,
                    NewBytes = new byte[Math.Max(1, range.Length)],
                    Description = $"Phoenix setup edit range @0x{range.Start:X}..0x{range.End:X}.",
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
                ? $"Rebuilt Phoenix 4.0 ROM in-place ({workingMods.Count} modules, checksums verified)."
                : $"Rebuilt Phoenix 4.0 ROM via compacting rebuild ({workingMods.Count} modules, checksums verified).",
            Verification = verification,
        };
    }

    private void ParseBcpChain()
    {
        int bcpsysOff = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "BCPSYS", _bootBlockOffset);
        if (bcpsysOff < 0)
            bcpsysOff = LegacyBinaryHelpers.IndexOfAscii(_romBytes, "BCPSYS", 0);
        if (bcpsysOff < 0)
        {
            _warnings.Add("BCPSYS block signature was not found.");
            return;
        }

        int cursor = bcpsysOff;
        int guard = 0;
        while (cursor >= 0 && cursor + 8 <= _romBytes.Length && guard++ < 64)
        {
            string tag = Encoding.ASCII.GetString(_romBytes, cursor, 6).TrimEnd('\0');
            if (!tag.StartsWith("BCP", StringComparison.Ordinal))
                break;

            byte ver = _romBytes[cursor + 6];
            byte len = _romBytes[cursor + 7];
            if (len < 8 || cursor + len > _romBytes.Length)
                break;

            var block = new PhoenixBcpBlock
            {
                Signature = tag,
                Version = ver,
                Length = len,
                RomOffset = cursor,
                RawBytes = _romBytes.AsSpan(cursor, len).ToArray(),
            };
            _bcpBlocks.Add(block);

            // Extract module tail pointer from BCPSYS (offset +8, 4-byte LE physical addr or ROM offset)
            if (tag == "BCPSYS" && len >= 12)
                _bcpsysLastModPtrOffset = cursor + 8;

            cursor += len;
        }
    }

    private void ParseModuleChain()
    {
        if (_bcpsysLastModPtrOffset < 0 || _bcpsysLastModPtrOffset + 4 > _romBytes.Length)
        {
            _warnings.Add("BCPSYS module tail pointer unavailable.");
            return;
        }

        uint tailAddr = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(_bcpsysLastModPtrOffset, 4));
        _usesPhysicalPointers = tailAddr >= (0x100000000UL - (ulong)_romBytes.Length);

        if (!LegacyBinaryHelpers.TryPhysicalToRomOffset(tailAddr, _romBytes.Length, out int curOff) || curOff >= _bootBlockOffset)
        {
            _warnings.Add($"BCPSYS module pointer 0x{tailAddr:X8} does not map into module area.");
            return;
        }

        var walked = new List<PhoenixModuleEntry>();
        var visited = new HashSet<int>();
        int guard = 0;

        while (curOff >= 0 && curOff + PhoenixModuleEntry.HeaderSize27 <= _bootBlockOffset && visited.Add(curOff) && guard++ < 256)
        {
            uint prevAddr = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x00, 4));
            byte clsByte = _romBytes[curOff + 0x04];
            byte instance = _romBytes[curOff + 0x05];
            byte compByte = _romBytes[curOff + 0x06];
            ushort destOff = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x07, 2));
            ushort destSeg = BinaryPrimitives.ReadUInt16LittleEndian(_romBytes.AsSpan(curOff + 0x09, 2));
            uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x0B, 4));
            uint expSize = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x0F, 4));
            uint nextFrag = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x13, 4));
            uint fragFlags = BinaryPrimitives.ReadUInt32LittleEndian(_romBytes.AsSpan(curOff + 0x17, 4));

            if (!PhoenixLegacyCatalog.IsKnownClassByte(clsByte)) break;
            if (curOff + PhoenixModuleEntry.HeaderSize27 + (long)compSize > _bootBlockOffset) break;

            var mod = new PhoenixModuleEntry
            {
                RomOffset = curOff,
                HeaderLength = PhoenixModuleEntry.HeaderSize27,
                PrevAddr = prevAddr,
                ClassChar = (char)clsByte,
                Instance = instance,
                CompressionByte = compByte,
                Codec = PhoenixLegacyCatalog.CompressionByteToCodec(compByte),
                DestOffset = destOff,
                DestSegment = destSeg,
                CompressedSize = (int)compSize,
                ExpandedSize = (int)(expSize == 0 ? compSize : expSize),
                NextFragAddr = nextFrag,
                FragLengthOrFlags = fragFlags,
                RawHeader = _romBytes.AsSpan(curOff, PhoenixModuleEntry.HeaderSize27).ToArray(),
                CompressedData = _romBytes.AsSpan(curOff + PhoenixModuleEntry.HeaderSize27, (int)compSize).ToArray(),
            };
            walked.Add(mod);

            if (!LegacyBinaryHelpers.TryPhysicalToRomOffset(prevAddr, _romBytes.Length, out int prevOff))
                break;
            curOff = prevOff;
        }

        // Order ascending by ROM offset for clean display & slot sizing
        walked.Reverse();
        for (int i = 0; i < walked.Count; i++)
        {
            var m = walked[i];
            m.Index = i;
            m.NodeId = $"PHX_{m.ClassChar}{m.Instance}_{i}";
            int nextBoundary = i + 1 < walked.Count ? walked[i + 1].RomOffset : _bootBlockOffset;
            m.AllocatedSlotLength = Math.Max(m.HeaderLength + m.CompressedSize, nextBoundary - m.RomOffset);

            if (m.IsFixedAddress)
            {
                _regions.Add(new FlashRegion
                {
                    Kind = FlashRegionKind.RomHole,
                    Name = $"Phoenix Fixed Hole ({m.FileName})",
                    Offset = m.RomOffset,
                    Length = m.HeaderLength + m.CompressedSize,
                    IsReadOnly = true,
                    IsFixedAddress = true,
                });
            }

            _modules.Add(m);
        }
    }

    private FirmwareNode BuildFirmwareTree()
    {
        var root = new FirmwareNode
        {
            Id = "ROOT",
            Kind = FirmwareNodeKind.Root,
            Name = $"{SourceName} (PhoenixBIOS 4.0 / FirstBIOS)",
            Offset = 0,
            Length = _romBytes.Length,
        };
        root.Metadata["Family"] = Family.ToString();
        root.Metadata["Wrapper"] = Container.WrapperKind.ToString();
        root.Metadata["RomSize"] = $"{_romBytes.Length} bytes ({_romBytes.Length / 1024} KB)";

        var modGroup = new FirmwareNode
        {
            Id = "PHX_MODULES",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"Phoenix 27-Byte Module Chain ({_modules.Count} modules)",
            Offset = 0,
            Length = _bootBlockOffset,
        };
        root.AddChild(modGroup);

        foreach (var mod in _modules)
        {
            var desc = PhoenixLegacyCatalog.Describe(mod.ClassChar);
            var node = new FirmwareNode
            {
                Id = mod.NodeId,
                Kind = desc.NodeKind,
                Name = $"{mod.FileName} — {desc.Description}",
                Subtype = $"Class '{mod.ClassChar}' Instance {mod.Instance}",
                Offset = mod.RomOffset,
                HeaderLength = mod.HeaderLength,
                Length = mod.CompressedSize,
                UncompressedLength = mod.ExpandedSize,
                Codec = mod.Codec,
                ModuleId = $"{mod.ClassChar}{mod.Instance}",
                IsFixedAddress = mod.IsFixedAddress,
                IsProtected = desc.IsCoreSizeLocked,
                EngineTag = mod,
            };
            node.Metadata["PrevAddr"] = $"0x{mod.PrevAddr:X8}";
            node.Metadata["LoadSegOff"] = $"0x{mod.DestSegment:X4}:0x{mod.DestOffset:X4}";
            node.Metadata["Compression"] = $"0x{mod.CompressionByte:X2} ({mod.Codec})";
            modGroup.AddChild(node);
        }

        var bbNode = new FirmwareNode
        {
            Id = "PHX_BOOTBLOCK",
            Kind = FirmwareNodeKind.FlashRegion,
            Name = $"Phoenix F000 BootBlock ({_bootBlockLength / 1024} KB)",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            IsFixedAddress = true,
            IsProtected = true,
        };

        foreach (var bcp in _bcpBlocks)
        {
            bbNode.AddChild(new FirmwareNode
            {
                Id = $"BCP_{bcp.Signature}",
                Kind = FirmwareNodeKind.DirectoryTable,
                Name = $"{bcp.Signature} (v{bcp.Version}, {bcp.Length}B)",
                Offset = bcp.RomOffset,
                Length = bcp.Length,
                IsFixedAddress = true,
                IsProtected = bcp.Signature == "BCPSYS",
                EngineTag = bcp,
            });
        }
        root.AddChild(bbNode);

        return root;
    }

    private SecurityReport BuildSecurityReport()
    {
        var report = new SecurityReport
        {
            HasCapsuleSignature = Container.WrapperKind == WrapperKind.PhoenixWph,
            CapsuleSignatureKind = Container.WrapperKind == WrapperKind.PhoenixWph ? "WinPhlash .WPH Trailer" : null,
        };

        report.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "Phoenix F000 BootBlock & BCPSYS",
            Offset = _bootBlockOffset,
            Length = _bootBlockLength,
            Severity = SecuritySeverity.CriticalBrickRisk,
            Reason = "Contains BCPSYS anchor, decompressor, and x86 Reset Vector.",
        });

        foreach (var h in GetProtectedHoles())
        {
            report.ProtectedRanges.Add(new ProtectedRange
            {
                Name = h.Name,
                Offset = h.Offset,
                Length = h.Length,
                Severity = SecuritySeverity.Danger,
                Reason = "Phoenix fixed-address HOLE module.",
            });
        }

        return report;
    }

    private PhoenixSetupModel? TryLoadSetupModel()
    {
        var tmpl = _modules.FirstOrDefault(m => m.ClassChar == 'T');
        if (tmpl == null) return null;

        byte[]? tmplData = ReadModulePayload(tmpl, decompressed: true);
        if (tmplData == null) return null;

        var strMod = _modules.FirstOrDefault(m => m.ClassChar == 'S');
        byte[]? strData = strMod != null ? ReadModulePayload(strMod, decompressed: true) : null;
        var bcpVpd = _bcpBlocks.FirstOrDefault(b => b.Signature == "BCPVPD");

        var model = new PhoenixSetupModel(tmplData, strData, bcpVpd, $"{SourceName} [TEMPLAT0/STRINGS0]");
        return model.AllQuestions.Count > 0 || model.DmiStrings.Count > 0 ? model : null;
    }

    private bool ReencodePhoenixModule(PhoenixModuleEntry mod, byte[] newUncompressed, out string? error)
    {
        // Unknown compression methods (0x03, 0x04, ...): never swap in LZINT bytes and keep the original
        // method byte — the BIOS would decompress them with the real algorithm and see garbage.
        if (!PhoenixLegacyCatalog.IsKnownCompressionByte(mod.CompressionByte))
        {
            error = $"Phoenix module '{mod.FileName}' uses unsupported compression method 0x{mod.CompressionByte:X2}; refusing to re-encode it.";
            return false;
        }
        var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(_codecs, mod.Codec, newUncompressed, includeFramingHeader: false);
        if (!enc.Success)
        {
            error = $"Failed to encode Phoenix module '{mod.FileName}' ({mod.Codec}): {enc.Error}";
            return false;
        }

        mod.ExpandedSize = newUncompressed.Length;
        mod.CompressedSize = enc.Data.Length;
        mod.CompressedData = enc.Data;
        mod.DecompressedData = newUncompressed;
        mod.IsModified = true;
        error = null;
        return true;
    }

    private static void WritePhoenixModule27(Span<byte> rom, PhoenixModuleEntry mod, int offset, uint prevAddr)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x00, 4), prevAddr);
        rom[offset + 0x04] = (byte)mod.ClassChar;
        rom[offset + 0x05] = mod.Instance;
        rom[offset + 0x06] = mod.CompressionByte;
        BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x07, 2), mod.DestOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.Slice(offset + 0x09, 2), mod.DestSegment);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x0B, 4), (uint)mod.CompressedData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x0F, 4), (uint)mod.ExpandedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x13, 4), mod.NextFragAddr);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.Slice(offset + 0x17, 4), mod.FragLengthOrFlags);

        mod.CompressedData.CopyTo(rom.Slice(offset + PhoenixModuleEntry.HeaderSize27));
    }

    private CodecId PickDefaultCodec()
    {
        if (_codecs.TryGet(CodecId.PhoenixLzint, out _)) return CodecId.PhoenixLzint;
        if (_codecs.TryGet(CodecId.PhoenixLzss, out _)) return CodecId.PhoenixLzss;
        if (_codecs.TryGet(CodecId.Lh5, out _)) return CodecId.Lh5;
        return CodecId.None;
    }

    private uint EncodePointer(int romOffset) =>
        _usesPhysicalPointers ? LegacyBinaryHelpers.RomOffsetToPhysical(romOffset, _romBytes.Length) : (uint)romOffset;

    private List<FlashRegion> GetProtectedHoles() =>
        _regions.Where(r => r.Kind == FlashRegionKind.RomHole).ToList();

    private static PhoenixModuleEntry CloneModule(PhoenixModuleEntry src) => new()
    {
        Index = src.Index,
        NodeId = src.NodeId,
        RomOffset = src.RomOffset,
        HeaderLength = src.HeaderLength,
        AllocatedSlotLength = src.AllocatedSlotLength,
        PrevAddr = src.PrevAddr,
        ClassChar = src.ClassChar,
        Instance = src.Instance,
        CompressionByte = src.CompressionByte,
        Codec = src.Codec,
        DestOffset = src.DestOffset,
        DestSegment = src.DestSegment,
        CompressedSize = src.CompressedSize,
        ExpandedSize = src.ExpandedSize,
        NextFragAddr = src.NextFragAddr,
        FragLengthOrFlags = src.FragLengthOrFlags,
        RawHeader = (byte[])src.RawHeader.Clone(),
        CompressedData = (byte[])src.CompressedData.Clone(),
        DecompressedData = src.DecompressedData != null ? (byte[])src.DecompressedData.Clone() : null,
        IsModified = src.IsModified,
    };
}

/// <summary>
/// Intel CPU microcode engine for PhoenixBIOS 4.0 / FirstBIOS Class 'C' modules (`UPDATE0.ROM`, `UPDATE1.ROM`, …).
/// The microcode bank is the (decompressed) module payload; swaps are written back through a
/// <see cref="PatchOperationKind.ReplaceNode"/> on the module node, which the Phoenix rebuild re-encodes in place.
/// </summary>
public sealed class PhoenixLegacyMicrocodeEngine : IMicrocodeEngine
{
    public CpuArch SupportedArch => CpuArch.Intel;

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not PhoenixLegacyImage)
            return Array.Empty<MicrocodeEntry>();

        var entries = new List<MicrocodeEntry>();
        foreach (var node in Flatten(image.RootNode))
        {
            if (node.EngineTag is not PhoenixModuleEntry mod || mod.ClassChar != 'C') continue;

            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null || payload.Length < LegacyIntelMicrocodeHelper.HeaderSize) continue;

            int baseRomOff = mod.Codec is CodecId.None or CodecId.Lh0 ? mod.RomOffset + mod.HeaderLength : -1;
            entries.AddRange(LegacyIntelMicrocodeHelper.ScanBank(payload, baseRomOff, $"Phoenix[C{mod.Instance}:{node.Id}]", node));
        }

        return entries;
    }

    public MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false)
    {
        var current = Scan(target);
        return LegacyIntelMicrocodeHelper.BuildSwapPlan(current, donorEntries, forceEraMismatch);
    }

    public BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.IsNoOp)
            return new BuildResult
            {
                Success = true,
                OutputBytes = (byte[])target.RawBytes.Clone(),
                SizePreserved = true,
                ZeroShiftGapMode = true,
                Summary = "No Phoenix UPDATE*.ROM microcode changes required.",
            };

        var current = Scan(target);
        var patchPlan = new FirmwarePatchPlan();
        foreach (var group in current.Where(e => e.EngineTag is FirmwareNode).GroupBy(e => (FirmwareNode)e.EngineTag!))
        {
            var node = group.Key;
            byte[]? bank = target.ReadNodePayload(node, decompressed: true);
            if (bank == null) continue;

            byte[] updatedBank = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bank, group.ToList(), plan);
            if (!updatedBank.AsSpan().SequenceEqual(bank))
            {
                patchPlan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = node.Id,
                    Description = $"Update Phoenix UPDATE*.ROM microcode bank ({plan.SwapCount} swap(s)).",
                    PreviousBytes = bank,
                    NewBytes = updatedBank,
                });
            }
        }

        return patchPlan.IsEmpty
            ? BuildResult.Fail("No modified Phoenix microcode module produced.")
            : target.Rebuild(patchPlan);
    }

    private static IEnumerable<FirmwareNode> Flatten(FirmwareNode root)
    {
        yield return root;
        foreach (var c in root.Children)
            foreach (var s in Flatten(c))
                yield return s;
    }
}
