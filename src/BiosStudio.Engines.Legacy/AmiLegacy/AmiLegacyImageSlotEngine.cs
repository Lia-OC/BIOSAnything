using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Boot logo slot engine for AMIBIOS6 &amp; AMIBIOS8 OEM logo modules (`0x0E`, `0x0F`, `0x1A`, `0x3C`)
/// supporting GIF89a/GIF87a, BMP, JPEG, and PNG logos (uncompressed or AMI-LH5 compressed).
/// </summary>
public sealed class AmiLegacyImageSlotEngine : IImageSlotEngine
{
    public IReadOnlyList<ImageSlot> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not AmiLegacyImage ami)
            return Array.Empty<ImageSlot>();

        var slots = new List<ImageSlot>();
        int idx = 0;

        foreach (var mod in ami.Modules)
        {
            if (mod.ModuleId is not (0x0E or 0x0F or 0x1A or 0x3C))
                continue;

            byte[]? payload = ami.ReadModulePayload(mod, decompressed: true);
            if (payload == null || payload.Length < 10)
                continue;

            if (!TryInspectImage(payload, out var fmt, out int width, out int height))
                continue;

            var node = FindNodeById(ami.RootNode, mod.NodeId);
            if (node == null) continue;

            slots.Add(new ImageSlot
            {
                Index = idx++,
                Model = ImageSlotModelKind.LegacyAmiLogo,
                Format = fmt,
                Offset = mod.RomOffset,
                OwnerSectionOffset = mod.RomOffset,
                Width = width,
                Height = height,
                ByteBudget = payload.Length,
                CompressedStreamBudget = mod.AllocatedSlotLength > mod.HeaderLength
                    ? mod.AllocatedSlotLength - mod.HeaderLength
                    : mod.CompressedSize,
                Description = $"AMIBIOS8 Logo 0x{mod.ModuleId:X2} ({fmt}, {width}x{height}, {payload.Length}B)",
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
            return new ImageSwapResult { Success = false, Slot = slot, Error = "Image slot has no target AMIBIOS8 FirmwareNode." };

        if (replacementImage.Length < 10 || !TryInspectImage(replacementImage, out var outFmt, out int w, out int h))
            return new ImageSwapResult { Success = false, Slot = slot, Error = "Replacement logo is not a recognized GIF/BMP/JPEG/PNG image." };

        progress?.Invoke($"Prepared AMIBIOS8 logo replacement ({outFmt}, {w}x{h}, {replacementImage.Length}B) for {node.Name}.");

        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = outFmt,
            EncodeIterations = 1,
            Summary = $"Replace AMIBIOS8 logo '{node.Name}' ({slot.OriginalImageBytes.Length}B -> {replacementImage.Length}B, {outFmt} {w}x{h}).",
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

    private static bool TryInspectImage(ReadOnlySpan<byte> data, out ImageFormatKind format, out int width, out int height)
    {
        format = ImageFormatKind.Unknown;
        width = 0;
        height = 0;

        // GIF89a / GIF87a (standard ASUS AMIBIOS8 0x0E / 0x3C splash logos!)
        if (data.Length >= 10 &&
            (Encoding.ASCII.GetString(data.Slice(0, 6)) is "GIF89a" or "GIF87a"))
        {
            format = ImageFormatKind.Gif;
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
            return true;
        }

        // BMP
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            format = ImageFormatKind.Bmp;
            width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4)));
            return true;
        }

        // PNG
        if (data.Length >= 24 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            format = ImageFormatKind.Png;
            width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            return true;
        }

        // JPEG
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            format = ImageFormatKind.Jpeg;
            return true;
        }

        return false;
    }

    private static FirmwareNode? FindNodeById(FirmwareNode root, string id)
    {
        if (root.Id == id) return root;
        foreach (var c in root.Children)
        {
            var found = FindNodeById(c, id);
            if (found != null) return found;
        }
        return null;
    }
}
