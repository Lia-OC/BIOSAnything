using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Images;

/// <summary>
/// Pure-managed UEFI implementation of <see cref="IImageSlotEngine"/> supporting all 6 v1 embedding models
/// (Section, ASUS StoreRecord, ASUS ContainerItem, Gigabyte PE RawRecord, Gigabyte FreeformRec, AMI GalleryRec)
/// with zero GDI+ dependency (optional <see cref="IImageRasterizer"/> for JPEG sweep / DIB conversion / open-verify).
/// </summary>
public sealed class UefiImageSlotEngine : IImageSlotEngine
{
    private readonly CodecRegistry _codecs;
    private static int _seq;

    public UefiImageSlotEngine(CodecRegistry? codecs = null)
    {
        _codecs = codecs ?? CodecRegistry.Default;
    }

    public IReadOnlyList<ImageSlot> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var metas = new List<UefiImageSlotMeta>();
        FfWalker walker;
        if (image is UefiFirmwareImage uefi)
        {
            walker = uefi.Walker;
        }
        else
        {
            walker = new FfWalker(image.RawBytes, _codecs);
            walker.ScanImage();
        }

        // 1. Scan uncompressed outer FVs directly for OemLogo (7BB28B99) / Gigabyte AORUS / RAW/FREEFORM boot logos!
        foreach (var v in walker.Vols)
        {
            ImageSlotScanner.ScanFvBootLogos(image.RawBytes, v, ownerSectionOffset: -1, _codecs, metas);
        }

        // 2. Scan every compressed/guided section (decoding on demand via EnsureDecoded!)
        foreach (var v in walker.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    byte[]? dec = walker.EnsureDecoded(s);
                    if (dec == null || dec.Length == 0) continue;
                    var secSlots = ImageSlotScanner.ScanBlob(dec, _codecs, s.Off);
                    if (secSlots.Count > 0)
                    {
                        metas.AddRange(secSlots);
                    }
                    else
                    {
                        var tgt = ImageSlotScanner.TryTargetSlot(image.RawBytes, s, dec, _codecs);
                        if (tgt != null) metas.Add(tgt);
                    }
                }

        // Prioritize Boot Logo slots at the top so they are immediately visible in GUI & CLI
        metas = metas.OrderByDescending(m => m.IsBootLogo).ToList();
        for (int i = 0; i < metas.Count; i++) metas[i].Idx = i;
        return metas.Select(m => m.ToContract()).ToList();
    }

    public ImageSwapResult PrepareSwap(
        ImageSlot slot,
        ReadOnlySpan<byte> replacementImage,
        IImageRasterizer? rasterizer = null,
        Action<string>? progress = null)
    {
        if (slot.EngineTag is not UefiImageSlotMeta meta)
            return new ImageSwapResult { Success = false, Slot = slot, Error = "Slot lacks UEFI image metadata." };

        try
        {
            byte[] img = replacementImage.ToArray();
            return meta.Model switch
            {
                ImageSlotModelKind.AsusStoreRecord => StoreSwap(slot, meta, img, rasterizer, progress),
                ImageSlotModelKind.AsusContainerItem => ContainerSwap(slot, meta, img, rasterizer, progress),
                ImageSlotModelKind.GigabytePeRawRecord => RawRecordSwap(slot, meta, img, progress),
                ImageSlotModelKind.GigabyteFreeformRec => FreeformSwap(slot, meta, img, rasterizer, progress),
                ImageSlotModelKind.AmiGalleryRec => GallerySwap(slot, meta, img, rasterizer, progress),
                _ => SectionSwap(slot, meta, img, rasterizer, progress),
            };
        }
        catch (Exception ex)
        {
            return new ImageSwapResult { Success = false, Slot = slot, Error = ex.Message };
        }
    }

    private ImageSwapResult SectionSwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, IImageRasterizer? rasterizer, Action<string>? progress)
    {
        int budget = m.ContentLen - 4;
        if (budget < 8) throw new InvalidOperationException($"Slot {m.Idx}: content budget {budget} too small.");
        var ikind = ImageStructureHelpers.DetectKind(img, 0);
        var lzma = _codecs.GetRequired(CodecId.Lzma);
        int target = m.StreamLen;

        byte[] BuildContent(byte[] im, ImageFormatKind k, byte[] padBytes)
        {
            var content = new byte[m.ContentLen];
            Buffer.BlockCopy(m.Content, 0, content, 0, 4);
            ImageStructureHelpers.PlaceImage(im, k, padBytes, content, 4, m.ContentLen - 4);
            return content;
        }

        byte[] Enc(byte[] content)
        {
            var r = lzma.Encode(content, new CodecOptions { LzmaProps = m.Props, DictionarySize = m.Dict, WriteEndMark = false });
            if (!r.Success) throw new InvalidOperationException($"LZMA encode failed: {r.Error}");
            return r.Data;
        }
        int EncLen(byte[] content) => Enc(content).Length - 13;

        byte[] imgUse; ImageFormatKind useKind; string fitNote; int seedBase = 7;
        if (img.Length <= budget)
        {
            int pad0 = budget - img.Length;
            if (EncLen(BuildContent(img, ikind, EntropyTuner.MakePad(pad0, 0, 7))) <= target)
            { imgUse = img; useKind = ikind; fitNote = "as-is"; }
            else
            {
                int okSeed = -1;
                for (int seed = 1; seed <= 60; seed++)
                    if (EncLen(BuildContent(img, ikind, EntropyTuner.MakePad(pad0, 0, seed))) <= target) { okSeed = seed; break; }
                if (okSeed >= 0) { imgUse = img; useKind = ikind; fitNote = "as-is"; seedBase = okSeed; }
                else (imgUse, useKind, fitNote) = EntropyTuner.JpegSweepWithStreamFloor(
                    m.Idx, img, ikind, budget, target, rasterizer, EncLen, BuildContent, progress);
            }
        }
        else
        {
            (imgUse, useKind, fitNote) = EntropyTuner.JpegSweepWithStreamFloor(
                m.Idx, img, ikind, budget, target, rasterizer, EncLen, BuildContent, progress);
        }

        int pad = budget - imgUse.Length;
        var (framed, finalContent, mVal, encodes) = EntropyTuner.TuneExactStreamLength(
            m.Idx, pad, target, seedBase,
            p => BuildContent(imgUse, useKind, p),
            Enc, progress);

        int stream = framed.Length - 13;
        if (stream > target)
            throw new InvalidOperationException($"Slot {m.Idx}: stream {stream - target:N0} B over target.");
        VerifyOpenOptional(finalContent, 4, finalContent.Length - 4, rasterizer, m.Idx);

        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = useKind,
            EncodeIterations = encodes,
            UsedGapFallback = stream < target,
            Summary = $"{fitNote}; pad {pad:N0} B (M={mVal}, {encodes} encodes); {(stream == target ? "stream EXACT" : $"gap {target - stream:N0} B")}",
        };
        res.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetSectionOffset = m.OwnSec,
            Offset = m.PayOff,
            NewBytes = framed,
            Description = $"Section image swap slot {m.Idx}",
            Sequence = Interlocked.Increment(ref _seq),
        });
        return res;
    }

    private ImageSwapResult StoreSwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, IImageRasterizer? rasterizer, Action<string>? progress)
    {
        int budget = m.PngSize;
        var ikind = ImageStructureHelpers.DetectKind(img, 0);
        var lzma = _codecs.GetRequired(CodecId.Lzma);
        int target = m.StreamLen;

        byte[] Build(byte[] im, ImageFormatKind k, byte[] padBytes)
        {
            var content = (byte[])m.Content.Clone();
            ImageStructureHelpers.PlaceImage(im, k, padBytes, content, m.RecOff + 32, budget);
            return content;
        }
        byte[] Enc(byte[] content, bool mark)
        {
            var r = lzma.Encode(content, new CodecOptions { LzmaProps = m.Props, DictionarySize = m.Dict, WriteEndMark = mark });
            if (!r.Success) throw new InvalidOperationException($"Store LZMA encode failed: {r.Error}");
            return r.Data;
        }

        var (imgUse, useKind, fitNote) = img.Length <= budget && Enc(Build(img, ikind, EntropyTuner.MakePad(budget - img.Length, 0, 7)), false).Length - 13 <= target
            ? (img, ikind, "as-is")
            : EntropyTuner.JpegSweepWithStreamFloor(m.Idx, img, ikind, budget, target, rasterizer, c => Enc(c, false).Length - 13, Build, progress);

        int pad = budget - imgUse.Length;
        byte[] finalContent = Build(imgUse, useKind, EntropyTuner.MakePad(pad, 0, 7));
        byte[] framedM = Enc(finalContent, true);
        byte[] framed = framedM.Length - 13 <= target ? framedM : Enc(finalContent, false);
        int stream = framed.Length - 13;
        if (stream > target)
            throw new InvalidOperationException($"Slot {m.Idx}: store stream +{stream - target:N0} B over pin.");

        var data = new byte[m.FramedLen];
        Buffer.BlockCopy(framed, 0, data, 0, framed.Length);
        Array.Fill(data, (byte)0xFF, framed.Length, data.Length - framed.Length);
        Buffer.BlockCopy(finalContent, 0, m.Content, 0, finalContent.Length);
        VerifyOpenOptional(finalContent, m.ImgOff, m.ImgLen, rasterizer, m.Idx);

        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = useKind,
            EncodeIterations = 2,
            UsedGapFallback = stream < target,
            Summary = $"{fitNote}; store re-encode stream {stream:N0}/{target:N0} B",
        };
        res.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetSectionOffset = m.OwnSec,
            Offset = m.PayOff,
            NewBytes = data,
            Description = $"ASUS Store image swap slot {m.Idx} (id {m.ImgId})",
            Sequence = Interlocked.Increment(ref _seq),
        });
        return res;
    }

    private ImageSwapResult ContainerSwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, IImageRasterizer? rasterizer, Action<string>? progress)
    {
        int budget = m.ImgLen;
        var ikind = ImageStructureHelpers.DetectKind(img, 0);
        var (imgUse, useKind, fitNote) = EntropyTuner.FitByteBudget(m.Idx, img, ikind, budget, rasterizer, progress);
        int pad = budget - imgUse.Length;
        byte[] data = new byte[budget];
        ImageStructureHelpers.PlaceImage(imgUse, useKind, EntropyTuner.MakePad(pad, 0, 7), data, 0, budget);
        VerifyOpenOptional(data, 0, data.Length, rasterizer, m.Idx);
        Buffer.BlockCopy(data, 0, m.Content, m.BlobOff, budget);

        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = useKind,
            Summary = $"{fitNote}; container data pinned to {budget:N0} B",
        };
        res.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetSectionOffset = m.OwnSec,
            Offset = m.BlobOff,
            NewBytes = data,
            Description = $"ASUS Container image swap slot {m.Idx}",
            Sequence = Interlocked.Increment(ref _seq),
        });
        return res;
    }

    private ImageSwapResult RawRecordSwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, Action<string>? progress)
    {
        if (m.Raw == null || m.Rec == null)
            throw new InvalidOperationException($"Slot {m.Idx}: RawRecord missing PE bank state.");

        var instances = new List<UefiImageSlotMeta> { m };
        instances.AddRange(m.TwinSlots);
        var res = new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = ImageStructureHelpers.DetectKind(img, 0),
        };
        long totalDelta = 0;
        foreach (var inst in instances)
        {
            var (newContent, deltaRec, _) = PeResourcePatcher.ApplyRecordReplacement(inst.Raw!, inst.Rec!, img);
            totalDelta += deltaRec;
            res.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.SpliceRegion,
                TargetSectionOffset = inst.OwnSec,
                Offset = inst.Raw!.BlobOff,
                PreviousBytes = inst.Raw.Pristine,
                NewBytes = newContent,
                Description = $"Gigabyte PE bank swap slot {inst.Idx} (sec 0x{inst.Raw.Sec10Off:X8})",
                Sequence = Interlocked.Increment(ref _seq),
            });
        }
        progress?.Invoke($"PE bank swap across {instances.Count} instance(s), delta {totalDelta:+#;-#;0} B");
        return new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = res.OutputFormat,
            Summary = $"Gigabyte PE raw swap: {instances.Count} instance(s), total delta {totalDelta:+#;-#;0} B",
        }.WithOperations(res.Operations);
    }

    private ImageSwapResult FreeformSwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, IImageRasterizer? rasterizer, Action<string>? progress)
    {
        var instances = new List<UefiImageSlotMeta> { m };
        instances.AddRange(m.TwinSlots);
        var ops = new List<PatchOperation>();
        var ikind = ImageStructureHelpers.DetectKind(img, 0);
        var lzma = _codecs.GetRequired(CodecId.Lzma);

        foreach (var s in instances)
        {
            int budget = s.ImgLen;
            int pad = img.Length <= budget ? budget - img.Length : 0;
            int imgRegion = img.Length + pad;
            int trailer = s.ContentLen - s.ImgOff - budget;
            if (trailer < 0) throw new InvalidOperationException($"Slot {s.Idx}: negative trailer.");

            var content = new byte[s.ImgOff + imgRegion + trailer];
            Buffer.BlockCopy(s.Content, 0, content, 0, s.ImgOff);
            ImageStructureHelpers.PlaceImage(img, ikind, EntropyTuner.MakePad(pad, 0, 7), content, s.ImgOff, imgRegion);
            Buffer.BlockCopy(s.Content, s.ImgOff + budget, content, s.ImgOff + imgRegion, trailer);

            long clenOld = s.Content[0] | ((long)s.Content[1] << 8) | ((long)s.Content[2] << 16);
            long clenNew = clenOld + (imgRegion - budget);
            content[0] = (byte)(clenNew & 0xFF);
            content[1] = (byte)((clenNew >> 8) & 0xFF);
            content[2] = (byte)((clenNew >> 16) & 0xFF);

            VerifyOpenOptional(content, s.ImgOff, imgRegion, rasterizer, s.Idx);

            if (s.IsTargetContent)
            {
                ops.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceSectionContent,
                    TargetSectionOffset = s.OwnSec,
                    Offset = 0,
                    NewBytes = content,
                    Description = $"Freeform logo content replacement slot {s.Idx}",
                    Sequence = Interlocked.Increment(ref _seq),
                });
            }
            else
            {
                var enc = lzma.Encode(content, new CodecOptions { LzmaProps = s.Props, DictionarySize = s.Dict, WriteEndMark = false });
                if (!enc.Success) throw new InvalidOperationException($"Freeform LZMA encode failed: {enc.Error}");
                int doff = s.PayOff - s.BlobOff;
                long rszNew = doff + enc.Data.Length;
                byte[] curRec = new byte[rszNew];
                Buffer.BlockCopy(s.Blob!, s.BlobOff, curRec, 0, doff);
                Buffer.BlockCopy(enc.Data, 0, curRec, doff, enc.Data.Length);
                curRec[0] = (byte)(rszNew & 0xFF);
                curRec[1] = (byte)((rszNew >> 8) & 0xFF);
                curRec[2] = (byte)((rszNew >> 16) & 0xFF);

                ops.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.SpliceRegion,
                    TargetSectionOffset = s.OwnSec,
                    Offset = s.BlobOff,
                    PreviousBytes = s.Blob![s.BlobOff..s.SecEnd],
                    NewBytes = curRec,
                    Description = $"Gigabyte Freeform swap slot {s.Idx}",
                    Sequence = Interlocked.Increment(ref _seq),
                });
            }
        }

        progress?.Invoke($"freeform swap complete ({instances.Count} instance(s))");
        return new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = ikind,
            EncodeIterations = instances.Count,
            Summary = $"Freeform swap across {instances.Count} instance(s)",
        }.WithOperations(ops);
    }

    private ImageSwapResult GallerySwap(ImageSlot slot, UefiImageSlotMeta m, byte[] img, IImageRasterizer? rasterizer, Action<string>? progress)
    {
        int hdr = m.HdrSize;
        int budget = m.ImgLen;
        byte[] region = new byte[hdr + budget];
        Buffer.BlockCopy(m.Content, m.BlobOff, region, 0, hdr);

        if (m.Kind == ImageFormatKind.Dib)
        {
            if (rasterizer == null || !rasterizer.TryDecode(img, out var rawBmp) || rawBmp == null)
                throw new InvalidOperationException($"Slot {m.Idx}: DIB pixel swap requires an IImageRasterizer.");
            int biSize = BinaryPrimitives.ReadInt32LittleEndian(m.Content.AsSpan(m.BlobOff + hdr + 22, 4));
            int origW = BinaryPrimitives.ReadInt32LittleEndian(m.Content.AsSpan(m.BlobOff + hdr + 26, 4));
            if (rawBmp.Width != origW)
                throw new InvalidOperationException($"Slot {m.Idx}: DIB swap requires width {origW}px (got {rawBmp.Width}px).");
            Buffer.BlockCopy(m.Content, m.BlobOff + hdr, region, hdr, budget);
            byte[] bmp = ImageStructureHelpers.EncodeRawBitmapTo32BppBmp(rawBmp);
            int pixLen = bmp.Length - 54;
            int pixBudget = budget - 22 - biSize;
            if (pixLen > pixBudget)
                throw new InvalidOperationException($"Slot {m.Idx}: DIB pixels ({pixLen:N0} B) exceed pixel budget ({pixBudget:N0} B).");
            Buffer.BlockCopy(bmp, 54, region, hdr + 22 + biSize, pixLen);
            Buffer.BlockCopy(region, 0, m.Content, m.BlobOff, region.Length);
            return new ImageSwapResult
            {
                Success = true,
                Slot = slot,
                OutputFormat = ImageFormatKind.Dib,
                Summary = $"DIB pixel swap {rawBmp.Width}x{rawBmp.Height} ({pixLen:N0}/{pixBudget:N0} B)",
            }.WithOperations(new[]
            {
                new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetSectionOffset = m.OwnSec,
                    Offset = m.BlobOff,
                    NewBytes = region,
                    Description = $"AMI Gallery DIB swap slot {m.Idx}",
                    Sequence = Interlocked.Increment(ref _seq),
                },
            });
        }

        var ikind = ImageStructureHelpers.DetectKind(img, 0);
        var (imgUse, useKind, fitNote) = EntropyTuner.FitByteBudget(m.Idx, img, ikind, budget, rasterizer, progress);
        int pad = budget - imgUse.Length;
        ImageStructureHelpers.PlaceImage(imgUse, useKind, EntropyTuner.MakePad(pad, 0, 7), region, hdr, budget);
        if (useKind == ImageFormatKind.Bmp)
            BinaryPrimitives.WriteInt32LittleEndian(region.AsSpan(hdr + 2, 4), budget);
        if (hdr == 8)
            region[3] = useKind switch { ImageFormatKind.Jpeg => (byte)0x04, ImageFormatKind.Png => (byte)0x07, _ => region[3] };
        else if (hdr == 5)
            region[0] = useKind switch { ImageFormatKind.Jpeg => (byte)0x18, ImageFormatKind.Png => (byte)0x19, _ => region[0] };

        VerifyOpenOptional(region, hdr, budget, rasterizer, m.Idx);
        Buffer.BlockCopy(region, 0, m.Content, m.BlobOff, region.Length);

        var opKind = m.OwnSec >= 0 ? PatchOperationKind.ReplaceNode : PatchOperationKind.OverwriteBytes;
        string opLabel = m.IsBootLogo ? $"Boot Logo swap slot {m.Idx}" : $"AMI Gallery swap slot {m.Idx}";
        return new ImageSwapResult
        {
            Success = true,
            Slot = slot,
            OutputFormat = useKind,
            Summary = $"{fitNote}; {(m.IsBootLogo ? "boot logo" : "gallery rec")} pinned to {region.Length:N0} B (hdr {hdr} B)",
        }.WithOperations(new[]
        {
            new PatchOperation
            {
                Kind = opKind,
                TargetSectionOffset = m.OwnSec,
                Offset = m.BlobOff,
                NewBytes = region,
                Description = opLabel,
                Sequence = Interlocked.Increment(ref _seq),
            },
        });
    }

    private static void VerifyOpenOptional(byte[] buf, int off, int len, IImageRasterizer? rasterizer, int slotIdx)
    {
        if (rasterizer == null) return;
        if (!rasterizer.VerifyCanOpen(buf.AsSpan(off, len), out int w, out int h) || w <= 0 || h <= 0)
            throw new InvalidOperationException($"Slot {slotIdx}: rasterizer failed to verify patched image.");
    }
}

internal static class ImageSwapResultExtensions
{
    public static ImageSwapResult WithOperations(this ImageSwapResult result, IEnumerable<PatchOperation> ops)
    {
        result.Operations.AddRange(ops);
        return result;
    }
}
