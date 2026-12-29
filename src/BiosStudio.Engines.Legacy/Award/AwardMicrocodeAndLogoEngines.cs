using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.Award;

/// <summary>
/// Intel CPU microcode engine for Award / Phoenix-Award Module 0x4001 (`NCPUCODE.BIN`).
/// </summary>
public sealed class AwardMicrocodeEngine : IMicrocodeEngine
{
    public CpuArch SupportedArch => CpuArch.Intel;

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not AwardImage)
            return Array.Empty<MicrocodeEntry>();
        var entries = new List<MicrocodeEntry>();

        foreach (var node in Flatten(image.RootNode))
        {
            bool isModuleBank = node.Kind == FirmwareNodeKind.MicrocodeBank
                || string.Equals(node.ModuleId, "0x4001", StringComparison.OrdinalIgnoreCase);
            if (!isModuleBank)
                continue;

            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null || payload.Length < LegacyIntelMicrocodeHelper.HeaderSize)
                continue;

            // Uncompressed banks are addressed by their ROM offset: 0x4001 NCPUCODE.BIN payload starts after the LHA
            // header, the fixed-address `*ALIN16*` block starts at the node offset itself (no header).
            int baseRomOff = node.EngineTag is AwardNcpuCodeBlock
                ? node.Offset
                : (node.Codec == CodecId.Lh0 || node.Codec == CodecId.None ? node.Offset + node.HeaderLength : -1);
            string prefix = node.EngineTag is AwardNcpuCodeBlock
                ? $"Award[*ALIN16*:{node.Id}]"
                : $"Award[0x4001:{node.Id}]";
            entries.AddRange(LegacyIntelMicrocodeHelper.ScanBank(payload, baseRomOff, prefix, node));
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
                Summary = "No Award NCPUCODE.BIN microcode changes required.",
            };

        var current = Scan(target);
        var patchPlan = new FirmwarePatchPlan();

        foreach (var group in current.Where(e => e.EngineTag is FirmwareNode).GroupBy(e => (FirmwareNode)e.EngineTag!))
        {
            var node = group.Key;
            byte[]? bank = target.ReadNodePayload(node, decompressed: true);
            if (bank == null) continue;

            byte[] updated = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bank, group.ToList(), plan);
            if (!updated.AsSpan().SequenceEqual(bank))
            {
                patchPlan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = node.Id,
                    Description = $"Update Award NCPUCODE.BIN microcode bank ({plan.SwapCount} swap(s)).",
                    PreviousBytes = bank,
                    NewBytes = updated,
                });
            }
        }

        return patchPlan.IsEmpty
            ? BuildResult.Fail("No modified Award microcode module produced.")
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

/// <summary>
/// Award EPA (`AWBM` / EPA v1, Module 0x4000) and Full-Screen Boot Logo (`BMP`, Module 0x400F) slot engine.
/// </summary>
public sealed class AwardImageSlotEngine : IImageSlotEngine
{
    public IReadOnlyList<ImageSlot> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var slots = new List<ImageSlot>();
        int idx = 0;

        foreach (var node in Flatten(image.RootNode))
        {
            if (node.EngineTag is not AwardModuleEntry mod) continue;

            bool isEpa = mod.ModuleId == 0x4000 || (mod.ModuleId is >= 0x4008 and <= 0x400E);
            bool isFullLogo = mod.ModuleId is 0x400F or 0x4010;
            if (!isEpa && !isFullLogo) continue;

            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null || payload.Length < 8) continue;

            ImageFormatKind fmt = ImageFormatKind.Unknown;
            int w = 0, h = 0;

            if (payload.Length >= 8 && Encoding.ASCII.GetString(payload, 0, 4) == "AWBM")
            {
                fmt = ImageFormatKind.AwardAwbm;
                w = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
                h = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
            }
            else if (payload.Length >= 26 && payload[0] == (byte)'B' && payload[1] == (byte)'M')
            {
                fmt = ImageFormatKind.Bmp;
                w = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(18, 4));
                h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(22, 4)));
            }
            else if (isEpa && payload.Length >= 18)
            {
                fmt = ImageFormatKind.AwardEpa;
                w = payload[0] * 8;
                h = payload[1] * 14;
            }

            slots.Add(new ImageSlot
            {
                Index = idx++,
                Model = isEpa ? ImageSlotModelKind.LegacyAwardEpa : ImageSlotModelKind.LegacyAwardLogo,
                Format = fmt,
                Offset = node.Offset,
                OwnerSectionOffset = node.Offset,
                Width = w,
                Height = h,
                ByteBudget = payload.Length,
                CompressedStreamBudget = mod.CompressedSize,
                Description = $"Award {mod.Filename} (0x{mod.ModuleId:X4}, {fmt}, {w}x{h})",
                OriginalImageBytes = payload,
                EngineTag = node,
            });
        }

        return slots;
    }

    public ImageSwapResult PrepareSwap(
        ImageSlot slot,
        ReadOnlySpan<byte> replacementImage,
        IImageRasterizer? rasterizer = null,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (slot.EngineTag is not FirmwareNode node)
            return new ImageSwapResult { Success = false, Slot = slot, Error = "Image slot is missing target Award FirmwareNode." };

        if (replacementImage.Length < 8)
            return new ImageSwapResult { Success = false, Slot = slot, Error = "Replacement logo image is empty or truncated." };

        ImageFormatKind outFmt = ImageFormatKind.Unknown;
        if (Encoding.ASCII.GetString(replacementImage.Slice(0, 4)) == "AWBM")
            outFmt = ImageFormatKind.AwardAwbm;
        else if (replacementImage[0] == (byte)'B' && replacementImage[1] == (byte)'M')
            outFmt = ImageFormatKind.Bmp;
        else
            outFmt = slot.Format;

        progress?.Invoke($"Prepared Award logo replacement ({outFmt}, {replacementImage.Length} bytes) for {node.Name}.");

        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = outFmt,
            EncodeIterations = 1,
            Summary = $"Replace Award logo '{node.Name}' ({slot.OriginalImageBytes.Length}B -> {replacementImage.Length}B, {outFmt}).",
        };
        res.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = node.Id,
            Description = res.Summary,
            PreviousBytes = slot.OriginalImageBytes,
            NewBytes = replacementImage.ToArray(),
        });
        return res;
    }

    private static IEnumerable<FirmwareNode> Flatten(FirmwareNode root)
    {
        yield return root;
        foreach (var c in root.Children)
            foreach (var s in Flatten(c))
                yield return s;
    }
}
