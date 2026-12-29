using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Images;

/// <summary>
/// Internal mutable state attached to <see cref="ImageSlot.EngineTag"/> across all 6 UEFI image embedding models:
/// Section, StoreRecord, ContainerItem, RawRecord, FreeformRec, GalleryRec.
/// </summary>
public sealed class UefiImageSlotMeta
{
    public int Idx { get; set; }
    public ImageSlotModelKind Model { get; init; }
    public int BlobOff { get; set; }
    public int HdrSize { get; init; }
    public int PayOff { get; init; }
    public int SecEnd { get; init; }
    public byte Props { get; init; }
    public uint Dict { get; init; }
    public int ContentLen { get; init; }
    public int StreamLen { get; init; }
    public int FramedLen { get; init; }
    public ImageFormatKind Kind { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Content { get; set; } = Array.Empty<byte>();
    public int ImgOff { get; set; }
    public int ImgLen { get; set; }
    public int RecOff { get; init; }
    public int PngSize { get; init; }
    public int ImgId { get; init; }
    public int ItemOff { get; init; }
    public byte[]? Blob { get; init; }
    public int SecOff { get; init; }
    public int OwnSec { get; set; } = -1;
    public PeFile? Raw { get; init; }
    public PeRec? Rec { get; init; }
    public bool IsTargetContent { get; init; }
    public bool IsBootLogo { get; set; }
    public string? SourceFileLabel { get; set; }
    public FfFile? OwnerFile { get; init; }
    public List<UefiImageSlotMeta> TwinSlots { get; } = new();

    public int Budget => Model == ImageSlotModelKind.UefiSection ? ContentLen - 4 : ImgLen;

    public byte[] ExtractImageBytes()
    {
        byte[] img = ImageStructureHelpers.TrimImageAt(Content, ImgOff, ImgLen);
        return Kind == ImageFormatKind.Dib ? ImageStructureHelpers.WrapDib(img) : img;
    }

    public ImageSlot ToContract() => new()
    {
        Index = Idx,
        Model = Model,
        Format = Kind,
        Offset = BlobOff,
        OwnerSectionOffset = OwnSec,
        Width = Width,
        Height = Height,
        ByteBudget = Budget,
        CompressedStreamBudget = StreamLen,
        TwinCount = TwinSlots.Count,
        Description = BuildDescription(),
        OriginalImageBytes = ExtractImageBytes(),
        EngineTag = this,
    };

    private string BuildDescription()
    {
        string loc = OwnSec >= 0 ? $"sec 0x{OwnSec:X8}+0x{BlobOff:X}" : $"0x{BlobOff:X8}";
        string prefix = IsBootLogo ? "[Boot Logo] " : "";
        string fileTag = !string.IsNullOrEmpty(SourceFileLabel) ? $"{SourceFileLabel} " : "";
        return Model switch
        {
            ImageSlotModelKind.AsusStoreRecord => $"{prefix}store slot {Idx}: rec 0x{RecOff:X} id {ImgId} image {PngSize:N0} B ({loc})",
            ImageSlotModelKind.AsusContainerItem => $"{prefix}container slot {Idx}: item 0x{ItemOff:X} ({loc}) {Kind} {Width}x{Height} ({ImgLen:N0} B)",
            ImageSlotModelKind.GigabytePeRawRecord => $"{prefix}raw slot {Idx}: {loc} {Kind} {Width}x{Height} ({ImgLen:N0} B)" + (TwinSlots.Count > 0 ? $" (+{TwinSlots.Count} twins)" : ""),
            ImageSlotModelKind.GigabyteFreeformRec => $"{prefix}{fileTag}freeform slot {Idx}: {loc} {Kind} {Width}x{Height} ({ImgLen:N0} B)",
            ImageSlotModelKind.AmiGalleryRec => $"{prefix}{fileTag}gallery slot {Idx}: {loc} {Kind} {Width}x{Height} ({ImgLen:N0} B, hdr {HdrSize} B)",
            _ => $"{prefix}{fileTag}section slot {Idx}: {loc} {Kind} {Width}x{Height} content {ContentLen:N0} B stream {StreamLen:N0} B",
        };
    }
}

/// <summary>
/// Pure-managed 6-model UEFI image slot scanner (Section, ASUS StoreRecord, ASUS ContainerItem,
/// Gigabyte PE RawRecord, Gigabyte FreeformRec, AMI GalleryRec G-A/G-B/G-C).
/// </summary>
public static class ImageSlotScanner
{
    public static List<UefiImageSlotMeta> ScanBlob(byte[] d, CodecRegistry? codecs = null, int ownerSectionOffset = -1)
    {
        var reg = codecs ?? CodecRegistry.Default;
        var slots = new List<UefiImageSlotMeta>();
        int n = d.Length;

        for (int o = 0; o + 28 <= n; o++)
        {
            if (d[o + 3] != 0x02) continue;
            int hdr = 4;
            long ssz = d[o] | ((long)d[o + 1] << 8) | ((long)d[o + 2] << 16);
            int guidAt = o + 4;
            if (ssz == 0xFFFFFF)
            {
                if (o + 28 > n) continue;
                hdr = 8;
                ssz = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 4, 4));
                guidAt = o + 8;
            }
            if (!UefiGuids.GuidEquals(d, guidAt, UefiGuids.LzmaGuidBytes)) continue;
            int body = o + hdr;
            int doff = d[body + 16] | (d[body + 17] << 8);
            long secEnd = (long)o + ssz;
            if (secEnd > n || doff < hdr + 20) continue;
            int pay = o + doff;
            if (pay + 13 > secEnd) continue;
            byte props = d[pay];
            if (props / 45 > 4) continue;
            uint dic = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pay + 1, 4));
            if (dic < 0x1000 || dic > 512u * 1024 * 1024) continue;
            long usize = (long)BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(pay + 5, 8));
            if (usize < 8 || usize > 32L * 1024 * 1024) continue;

            if (!reg.TryGet(CodecId.Lzma, out var lzma) || lzma == null || !lzma.CanDecode) continue;
            var dec = lzma.Decode(d.AsSpan(pay, (int)secEnd - pay));
            if (!dec.Success || dec.Data.Length != usize) continue;
            byte[] content = dec.Data;

            long clen = content[0] | ((long)content[1] << 8) | ((long)content[2] << 16);
            var kind = ImageStructureHelpers.DetectKind(content, 4);
            if (kind == ImageFormatKind.Unknown)
            {
                var kind20 = ImageStructureHelpers.DetectKind(content, 20);
                if (kind20 != ImageFormatKind.Unknown && clen != content.Length)
                {
                    var ff = TryFreeformSlot(content, d, o, hdr, pay, (int)secEnd, props, dic, 20, ownerSectionOffset);
                    if (ff != null) slots.Add(ff);
                    continue;
                }
                var recs = WalkStore(content);
                if (recs != null) AddStoreSlots(slots, recs, o, hdr, pay, (int)secEnd, props, dic, content, ownerSectionOffset);
                continue;
            }
            if (clen != content.Length)
            {
                var ff = TryFreeformSlot(content, d, o, hdr, pay, (int)secEnd, props, dic, 4, ownerSectionOffset);
                if (ff != null) slots.Add(ff);
                continue;
            }
            var (w, h) = ImageStructureHelpers.Dims(kind, content, 4);
            slots.Add(new UefiImageSlotMeta
            {
                Model = ImageSlotModelKind.UefiSection,
                BlobOff = o, HdrSize = hdr, PayOff = pay, SecEnd = (int)secEnd,
                Props = props, Dict = dic,
                ContentLen = content.Length, StreamLen = (int)secEnd - pay - 13, FramedLen = (int)secEnd - pay,
                Kind = kind, Width = w, Height = h, Content = content,
                ImgOff = 4, ImgLen = content.Length - 4, OwnSec = ownerSectionOffset,
            });
        }

        AddContainerSlots(slots, d, ownerSectionOffset);
        AddRawRecordSlots(slots, d, reg, ownerSectionOffset);
        ScanGallery(slots, d, ownerSectionOffset);
        GroupTwins(slots);
        for (int i = 0; i < slots.Count; i++) slots[i].Idx = i;
        return slots;
    }

    private static bool IsLogoFileName(string? uiName)
    {
        if (string.IsNullOrEmpty(uiName)) return false;
        return uiName.Contains("Logo", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Splash", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Aorus", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Bgrt", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Oem", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Gbt", StringComparison.OrdinalIgnoreCase)
            || uiName.Contains("Boot", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Scans an outer or inner Firmware Volume for UEFI Boot Logo / Splash FFS files
    /// (<c>7BB28B99-61BB-11D5-9A5D-0090273FC14D</c> OemLogo, AMI Logo, Gigabyte AORUS splash,
    /// <c>*Logo*</c>/<c>*Splash*</c>/<c>*Aorus*</c>/<c>*Bgrt*</c>/<c>*Oem*</c>, and any <c>RAW</c> 0x19 /
    /// <c>FREEFORM_SUBTYPE_GUID</c> 0x18 / <c>RAW</c> FFS 0x01 containing a valid BMP/JPEG/PNG/GIF/DIB),
    /// supporting offset 0 as well as small vendor prefix headers (up to 128 B).
    /// </summary>
    public static void ScanFvBootLogos(
        byte[] buf,
        FfVolume vol,
        int ownerSectionOffset,
        CodecRegistry codecs,
        List<UefiImageSlotMeta> slots)
    {
        bool IsClaimed(int lo, int hi)
        {
            foreach (var s in slots)
            {
                if (s.OwnSec != ownerSectionOffset) continue;
                int sLo = s.ImgOff;
                int sHi = s.ImgOff + s.ImgLen;
                if (lo < sHi && sLo < hi) return true;
            }
            return false;
        }

        void TryInspectRegion(FfFile f, int bodyStart, int bodyLen, bool isKnownLogoFile, string fileLabel)
        {
            if (bodyStart < 0 || bodyLen < 24 || bodyStart + bodyLen > buf.Length) return;

            int probeMax = Math.Min(bodyLen - 8, isKnownLogoFile ? 128 : 32);
            for (int rel = 0; rel <= probeMax; rel++)
            {
                int at = bodyStart + rel;
                var kind = ImageStructureHelpers.DetectKind(buf, at);
                if (kind == ImageFormatKind.Unknown) continue;

                // Validate strict JPEG SOI+marker (`FF D8 FF`) so random `FF D8` pairs never false-positive
                if (kind == ImageFormatKind.Jpeg && (at + 3 > bodyStart + bodyLen || buf[at + 2] != 0xFF))
                    continue;

                var (w, h) = ImageStructureHelpers.Dims(kind, buf, at);
                if (w < 16 || w > 8192 || h < 16 || h > 8192) continue;

                int maxLen = bodyLen - rel;
                int imgLen = ValidateBootLogoExtent(buf, at, maxLen, kind);
                if (imgLen < 24) continue;

                if (IsClaimed(at, at + imgLen)) return;

                // Use full remaining section span as editable budget when image is at/near end of section
                int budget = maxLen;
                slots.Add(new UefiImageSlotMeta
                {
                    Model = ImageSlotModelKind.AmiGalleryRec,
                    BlobOff = at,
                    HdrSize = 0,
                    ImgOff = at,
                    ImgLen = budget,
                    ContentLen = budget,
                    Content = buf,
                    Kind = kind,
                    Width = w,
                    Height = h,
                    OwnSec = ownerSectionOffset,
                    IsBootLogo = isKnownLogoFile || (w >= 256 && h >= 128),
                    SourceFileLabel = fileLabel,
                    OwnerFile = f,
                });
                return;
            }
        }

        foreach (var f in vol.Files)
        {
            bool isKnownLogo = f.ParsedGuid == UefiGuids.OemLogoFfsGuid
                            || f.ParsedGuid == UefiGuids.AmiLogoFfsGuid
                            || IsLogoFileName(f.UiName);
            string fileLabel = !string.IsNullOrEmpty(f.UiName)
                ? $"{f.UiName} ({f.Guid[..8]})"
                : (f.ParsedGuid == UefiGuids.OemLogoFfsGuid ? $"OemLogo ({f.Guid[..8]})" : f.Guid[..8]);

            if (f.FileType == 0x01 && f.Sections.Count == 0)
            {
                int bodyStart = f.Off + f.HdrSize;
                int bodyLen = (int)f.Size - f.HdrSize;
                TryInspectRegion(f, bodyStart, bodyLen, isKnownLogo, fileLabel);
                continue;
            }

            foreach (var s in f.Sections)
            {
                if (s.Type == 0x19) // EFI_SECTION_RAW
                {
                    int bodyStart = s.Off + s.HdrSize;
                    int bodyLen = (int)s.Size - s.HdrSize;
                    TryInspectRegion(f, bodyStart, bodyLen, isKnownLogo, fileLabel);
                }
                else if (s.Type == 0x18) // EFI_SECTION_FREEFORM_SUBTYPE_GUID (4B/8B hdr + 16B SubTypeGuid)
                {
                    int bodyStart = s.Off + s.HdrSize + 16;
                    int bodyLen = (int)s.Size - (s.HdrSize + 16);
                    TryInspectRegion(f, bodyStart, bodyLen, isKnownLogo, fileLabel);
                }
                else if (s.Type == 0x10 && (isKnownLogo || (int)s.Size >= 0x4400))
                {
                    // Universal PE32 / .rsrc Large Splash Logo Fallback (catches vendor boot logos embedded in PE32 resources >= 16 KB)
                    int peStart = s.Off + s.HdrSize;
                    int peLen = (int)s.Size - s.HdrSize;
                    ScanPeLargeSplashLogos(buf, peStart, peLen, f, ownerSectionOffset, isKnownLogo, fileLabel, slots, IsClaimed);
                }
                else if (isKnownLogo && ownerSectionOffset >= 0 && (s.Type == 0x01 || s.Type == 0x02))
                {
                    // Nested compressed section inside a logo FFS within an inner FV (lazy inner walk)
                    byte[]? nested = s.Decoded ?? FfWalker.DecodeSectionAt(buf, s.Off, codecs, out _, out _, out _, out _);
                    if (nested != null && nested.Length >= 24)
                    {
                        var tgt = TryTargetSlot(buf, s, nested, codecs);
                        if (tgt != null)
                        {
                            tgt.IsBootLogo = true;
                            tgt.SourceFileLabel = fileLabel;
                            if (!IsClaimed(s.Off, s.Off + (int)s.Size))
                                slots.Add(tgt);
                        }
                    }
                }
            }
        }
    }

    private static void ScanPeLargeSplashLogos(
        byte[] buf,
        int peStart,
        int peLen,
        FfFile f,
        int ownerSectionOffset,
        bool isKnownLogo,
        string fileLabel,
        List<UefiImageSlotMeta> slots,
        Func<int, int, bool> isClaimed)
    {
        if (peStart < 0 || peLen < 0x200 || peStart + peLen > buf.Length) return;
        if (buf[peStart] != (byte)'M' || buf[peStart + 1] != (byte)'Z') return;

        int peEnd = peStart + peLen;
        int minBytes = isKnownLogo ? 1024 : 16 * 1024; // >= 16 KB for generic PE32 .rsrc, >= 1 KB for named logo PE32s

        // First locate .rsrc section if present; if named logo module without .rsrc, scan full PE32 image
        int scanLo = peStart;
        int scanHi = peEnd;
        int elf = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(peStart + 0x3C, 4));
        if (elf >= 0x40 && peStart + elf + 24 <= peEnd
            && buf[peStart + elf] == (byte)'P' && buf[peStart + elf + 1] == (byte)'E'
            && buf[peStart + elf + 2] == 0 && buf[peStart + elf + 3] == 0)
        {
            int nt = peStart + elf;
            int nsec = buf[nt + 6] | (buf[nt + 7] << 8);
            int optsz = buf[nt + 20] | (buf[nt + 21] << 8);
            int secDir = nt + 24 + optsz;
            bool foundRsrc = false;
            if (nsec >= 1 && nsec <= 64 && secDir + nsec * 40 <= peEnd)
            {
                for (int i = 0; i < nsec; i++)
                {
                    int e = secDir + i * 40;
                    if (buf[e] == (byte)'.' && buf[e + 1] == (byte)'r' && buf[e + 2] == (byte)'s'
                        && buf[e + 3] == (byte)'r' && buf[e + 4] == (byte)'c' && buf[e + 5] == 0)
                    {
                        uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(e + 16, 4));
                        uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(e + 20, 4));
                        if (rawSize >= (uint)minBytes && (long)peStart + rawPtr + rawSize <= peEnd)
                        {
                            scanLo = peStart + (int)rawPtr;
                            scanHi = scanLo + (int)rawSize;
                            foundRsrc = true;
                        }
                        break;
                    }
                }
            }
            if (!foundRsrc && !isKnownLogo) return;
        }
        else if (!isKnownLogo)
        {
            return;
        }

        // Scan target range for embedded BMP / JPEG / PNG / GIF images >= minBytes
        int p = scanLo;
        while (p + 24 <= scanHi)
        {
            byte b0 = buf[p];
            if (b0 != (byte)'B' && b0 != 0xFF && b0 != 0x89 && b0 != (byte)'G') { p++; continue; }

            var kind = ImageStructureHelpers.DetectKind(buf, p);
            if (kind == ImageFormatKind.Unknown) { p++; continue; }
            if (kind == ImageFormatKind.Jpeg && (p + 3 > scanHi || buf[p + 2] != 0xFF)) { p++; continue; }

            var (w, h) = ImageStructureHelpers.Dims(kind, buf, p);
            if (w < 64 || w > 8192 || h < 32 || h > 8192) { p++; continue; }

            int maxLen = scanHi - p;
            int imgLen = ValidateBootLogoExtent(buf, p, maxLen, kind);
            if (imgLen < minBytes) { p++; continue; }

            if (!isClaimed(p, p + imgLen))
            {
                slots.Add(new UefiImageSlotMeta
                {
                    Model = ImageSlotModelKind.AmiGalleryRec,
                    BlobOff = p,
                    HdrSize = 0,
                    ImgOff = p,
                    ImgLen = imgLen,
                    ContentLen = imgLen,
                    Content = buf,
                    Kind = kind,
                    Width = w,
                    Height = h,
                    OwnSec = ownerSectionOffset,
                    IsBootLogo = true,
                    SourceFileLabel = $"{fileLabel} [PE32]",
                    OwnerFile = f,
                });
            }
            p += imgLen;
        }
    }

    private static int ValidateBootLogoExtent(byte[] buf, int at, int maxLen, ImageFormatKind kind)
    {
        switch (kind)
        {
            case ImageFormatKind.Bmp:
            {
                if (maxLen < 54) return -1;
                int bfSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(at + 2, 4));
                int biSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(at + 14, 4));
                if (biSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return -1;
                if (bfSize < 54 || bfSize > maxLen) return -1;
                return bfSize;
            }
            case ImageFormatKind.Jpeg:
            {
                int eoi = ImageStructureHelpers.LastEoi(buf, at, maxLen);
                return eoi > at ? (eoi + 2 - at) : -1;
            }
            case ImageFormatKind.Png:
            {
                int iend = ImageStructureHelpers.LastIend(buf, at, maxLen);
                return iend > at ? (iend + 12 - at) : -1;
            }
            case ImageFormatKind.Gif:
            {
                if (maxLen < 14 || (buf[at + 4] != (byte)'7' && buf[at + 4] != (byte)'9') || buf[at + 5] != (byte)'a')
                    return -1;
                for (int i = at + maxLen - 1; i >= at + 13; i--)
                    if (buf[i] == 0x3B) return i + 1 - at;
                return -1;
            }
            default:
                return -1;
        }
    }

    public static UefiImageSlotMeta? TryTargetSlot(byte[] rom, FfSection sec, byte[] decoded, CodecRegistry? codecs = null)
    {
        if (sec.Type == 0x01)
        {
            if (sec.DataOffset < sec.HdrSize + 5 || !FfRebuilder.ReEncodable(rom, sec, codecs)) return null;
        }
        else if (!(sec.Type == 0x02 && sec.DataOffset >= sec.HdrSize + 20)) return null;

        int pay = sec.Off + sec.DataOffset;
        int secEnd = sec.Off + (int)sec.Size;
        if (pay + 13 > secEnd || decoded.Length < 8) return null;

        byte props = rom[pay];
        uint dic = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(pay + 1, 4));
        if (sec.Type == 0x01 && sec.Codec != "AMI-LZMA") { props = 48; dic = 1 << 23; }

        byte u8 = decoded[3];
        int imgoff = u8 == 0x18 ? 20 : u8 == 0x19 ? 4 : -1;
        if (imgoff < 0) return null;
        var k = ImageStructureHelpers.DetectKind(decoded, imgoff);
        if (k is not (ImageFormatKind.Jpeg or ImageFormatKind.Png or ImageFormatKind.Bmp)) return null;
        int imgend = ImageStructureHelpers.NaturalEnd(decoded, imgoff, k);
        if (imgend < 0) return null;
        long clen = decoded[0] | ((long)decoded[1] << 8) | ((long)decoded[2] << 16);
        if (clen < 4 || Math.Abs(clen - imgend) > 8) return null;
        int trailer = decoded.Length - (int)clen;
        if (trailer < 0 || trailer > 64) return null;

        var (w, h) = ImageStructureHelpers.Dims(k, decoded, imgoff);
        return new UefiImageSlotMeta
        {
            Model = ImageSlotModelKind.GigabyteFreeformRec,
            IsTargetContent = true,
            BlobOff = sec.Off, RecOff = sec.Off, HdrSize = sec.HdrSize, PayOff = pay, SecEnd = secEnd,
            Props = props, Dict = dic,
            ContentLen = decoded.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
            Kind = k, Width = w, Height = h, Content = decoded, Blob = null,
            ImgOff = imgoff, ImgLen = imgend - imgoff, OwnSec = sec.Off,
        };
    }

    private static UefiImageSlotMeta? TryFreeformSlot(byte[] content, byte[] d, int secOff, int hdr, int pay, int secEnd,
        byte props, uint dic, int imgoff, int ownSec)
    {
        long clen = content[0] | ((long)content[1] << 8) | ((long)content[2] << 16);
        if (clen < 4 || clen >= content.Length || content.Length - clen > 64) return null;
        byte u8 = content[3];
        if ((u8 != 0x18 && u8 != 0x19) || imgoff != (u8 == 0x18 ? 20 : 4)) return null;
        var k = ImageStructureHelpers.DetectKind(content, imgoff);
        if (k is not (ImageFormatKind.Jpeg or ImageFormatKind.Png or ImageFormatKind.Bmp or ImageFormatKind.Gif)) return null;
        int imgend = ImageStructureHelpers.NaturalEnd(content, imgoff, k);
        if (imgend < 0 || Math.Abs(clen - imgend) > 8) return null;
        var (w, h) = ImageStructureHelpers.Dims(k, content, imgoff);
        return new UefiImageSlotMeta
        {
            Model = ImageSlotModelKind.GigabyteFreeformRec,
            BlobOff = secOff, RecOff = secOff, HdrSize = hdr, PayOff = pay, SecEnd = secEnd,
            Props = props, Dict = dic,
            ContentLen = content.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
            Kind = k, Width = w, Height = h, Content = content, Blob = d,
            ImgOff = imgoff, ImgLen = imgend - imgoff, OwnSec = ownSec,
        };
    }

    private sealed class StoreRec { public int Off, Size, Id; }

    private static List<StoreRec>? WalkStore(byte[] c)
    {
        if (c.Length < 68) return null;
        for (int i = 4; i < 8; i++) if (c[i] != 0) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(c.AsSpan(8, 4)) != 0x20) return null;
        if (c[12] != 0xFF || c[13] != 0xFF || c[14] != 0 || c[15] != 0) return null;
        if (c[16] != 0xFF || c[17] != 0xFF || c[18] != 0 || c[19] != 0) return null;
        for (int i = 20; i < 36; i++) if (c[i] != 0) return null;
        var recs = new List<StoreRec>();
        int o = 36;
        while (o + 40 <= c.Length)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(c.AsSpan(o + 4, 4)) != 0x20) return null;
            int sz = BinaryPrimitives.ReadInt32LittleEndian(c.AsSpan(o, 4));
            if (sz < 8 || (long)o + 32 + sz > c.Length) break;
            if (ImageStructureHelpers.DetectKind(c, o + 32) != ImageFormatKind.Png) break;
            int nat = ImageStructureHelpers.PngChunkWalk(c, o + 32, sz);
            if (nat <= 0 || nat > sz) break;
            recs.Add(new StoreRec { Off = o, Size = sz, Id = c[o + 14] | (c[o + 15] << 8) });
            o = (o + 32 + sz + 3) & ~3;
        }
        return recs.Count >= 16 && o >= c.Length && o <= c.Length + 3 ? recs : null;
    }

    private static void AddStoreSlots(List<UefiImageSlotMeta> slots, List<StoreRec> recs, int secOff, int hdr, int pay,
        int secEnd, byte props, uint dic, byte[] content, int ownSec)
    {
        foreach (var r in recs)
        {
            var (w, h) = ImageStructureHelpers.Dims(ImageFormatKind.Png, content, r.Off + 32);
            slots.Add(new UefiImageSlotMeta
            {
                Model = ImageSlotModelKind.AsusStoreRecord,
                BlobOff = secOff, HdrSize = hdr, PayOff = pay, SecEnd = secEnd,
                Props = props, Dict = dic,
                ContentLen = content.Length, StreamLen = secEnd - pay - 13, FramedLen = secEnd - pay,
                Kind = ImageFormatKind.Png, Width = w, Height = h,
                Content = content, ImgOff = r.Off + 32, ImgLen = r.Size,
                RecOff = r.Off, PngSize = r.Size, ImgId = r.Id, OwnSec = ownSec,
            });
        }
    }

    private static bool ContItemOk(byte[] d, int o)
    {
        if (o + 28 > d.Length) return false;
        if (d[o + 17] != 0xAA || d[o + 18] != 0x02 || d[o + 19] != 0x00 || d[o + 23] != 0xF8) return false;
        int tot = d[o + 20] | (d[o + 21] << 8) | (d[o + 22] << 16);
        if (tot < 28 || (long)o + tot > d.Length) return false;
        uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 24, 4));
        if ((int)(w2 & 0xFFFFFF) != tot - 24) return false;
        byte t = (byte)(w2 >> 24);
        return t == 0x18 || t == 0x19;
    }

    private static void AddContainerSlots(List<UefiImageSlotMeta> slots, byte[] d, int ownSec)
    {
        int n = d.Length;
        var visited = new HashSet<int>();
        for (int head = 0; head + 28 <= n; head++)
        {
            if (!ContItemOk(d, head) || visited.Contains(head)) continue;
            var chain = new List<int>();
            int o = head;
            while (o + 28 <= n && ContItemOk(d, o) && !visited.Contains(o))
            {
                chain.Add(o);
                int tot = d[o + 20] | (d[o + 21] << 8) | (d[o + 22] << 16);
                o = (o + tot + 7) & ~7;
            }
            foreach (int h in chain) visited.Add(h);
            if (chain.Count < 3) continue;
            foreach (int io in chain)
            {
                var k = ImageStructureHelpers.DetectKind(d, io + 28);
                if (k == ImageFormatKind.Unknown) continue;
                int tot = d[io + 20] | (d[io + 21] << 8) | (d[io + 22] << 16);
                var (w, h) = ImageStructureHelpers.Dims(k, d, io + 28);
                slots.Add(new UefiImageSlotMeta
                {
                    Model = ImageSlotModelKind.AsusContainerItem,
                    BlobOff = io + 28, Kind = k, Width = w, Height = h,
                    Content = d, ImgOff = io + 28, ImgLen = tot - 28, ItemOff = io, OwnSec = ownSec,
                });
            }
        }
    }

    private static void AddRawRecordSlots(List<UefiImageSlotMeta> slots, byte[] d, CodecRegistry codecs, int ownSec)
    {
        int fv = -1;
        int lim = Math.Min(d.Length, 0x200);
        for (int i = 0; i + 4 <= lim; i++)
            if (d[i] == (byte)'_' && d[i + 1] == (byte)'F' && d[i + 2] == (byte)'V' && d[i + 3] == (byte)'H')
            { fv = i - 0x28; break; }
        if (fv < 0) return;

        FfVolume? vol;
        try { vol = new FfWalker(d, codecs, eagerDecode: false).WalkFv(fv); }
        catch { return; }
        if (vol == null) return;

        // First discover canonical UEFI Boot Logo / Splash FFS files (7BB28B99 OemLogo, Gigabyte AORUS, *Logo*, etc.)
        ScanFvBootLogos(d, vol, ownSec, codecs, slots);

        foreach (var f in vol.Files)
            foreach (var s in f.Sections)
            {
                if (s.Type != 0x10) continue;
                int contentOff = s.Off + s.HdrSize;
                int clen10 = (int)s.Size - s.HdrSize;
                if (clen10 < 0x200 || contentOff + clen10 > d.Length) continue;
                var P = PeResourcePatcher.TryParsePeBank(d, contentOff, s.Off, (int)s.Size, clen10);
                if (P == null) continue;
                foreach (var R in P.Recs)
                {
                    int imgOff = R.ContentOff + 5;
                    int dataLen = R.CurLen - 5;
                    var k = ImageStructureHelpers.DetectKind(d, imgOff);
                    var (w, h) = ImageStructureHelpers.Dims(k, d, imgOff);
                    var meta = new UefiImageSlotMeta
                    {
                        Model = ImageSlotModelKind.GigabytePeRawRecord,
                        BlobOff = R.ContentOff, SecOff = P.Sec10Off,
                        Kind = k, Width = w, Height = h,
                        Content = d, Blob = d, ImgOff = imgOff, ImgLen = dataLen,
                        Raw = P, Rec = R, OwnSec = ownSec,
                    };
                    R.Slot = meta;
                    slots.Add(meta);
                }
            }
    }

    private static void ScanGallery(List<UefiImageSlotMeta> slots, byte[] d, int ownSec)
    {
        int n = d.Length;
        var claimed = new List<(int Lo, int Hi)>();
        foreach (var s in slots)
        {
            switch (s.Model)
            {
                case ImageSlotModelKind.AsusContainerItem: claimed.Add((s.ItemOff, s.ItemOff + 28 + s.ImgLen)); break;
                case ImageSlotModelKind.GigabytePeRawRecord: claimed.Add((s.BlobOff, s.BlobOff + 5 + s.ImgLen)); break;
                case ImageSlotModelKind.AmiGalleryRec: claimed.Add((Math.Max(0, s.BlobOff - 4), s.ImgOff + s.ImgLen)); break;
                default:
                    if (s.SecEnd > s.BlobOff) claimed.Add((s.BlobOff, s.SecEnd));
                    break;
            }
        }
        bool Claimed(int lo, int hi) => claimed.Any(c => lo < c.Hi && c.Lo < hi);

        var cands = new List<UefiImageSlotMeta>();
        for (int i = 0; i + 8 < n; i++)
        {
            if (d[i] == 0xCC && d[i + 1] == 0x00)
            {
                byte codec = d[i + 3];
                if (codec is 0x02 or 0x04 or 0x07)
                {
                    int size = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i + 4, 4));
                    if (size >= 8 && size <= 0x1000000 && (long)i + 8 + size <= n)
                    {
                        int at = i + 8;
                        bool ok = codec == 0x02
                            ? ImageStructureHelpers.GalDibOk(d, at, size)
                            : ImageStructureHelpers.DetectKind(d, at) == (codec == 0x04 ? ImageFormatKind.Jpeg : ImageFormatKind.Png)
                              && ImageStructureHelpers.GalTail(d, at, size, codec == 0x04 ? ImageFormatKind.Jpeg : ImageFormatKind.Png);
                        if (ok && !Claimed(i, i + 8 + size))
                        {
                            var k = codec == 0x02 ? ImageFormatKind.Dib : codec == 0x04 ? ImageFormatKind.Jpeg : ImageFormatKind.Png;
                            var (w, h) = ImageStructureHelpers.Dims(k, d, at);
                            cands.Add(new UefiImageSlotMeta
                            {
                                Model = ImageSlotModelKind.AmiGalleryRec,
                                BlobOff = i, HdrSize = 8, ImgOff = at, ImgLen = size,
                                Content = d, Kind = k, Width = w, Height = h, OwnSec = ownSec,
                            });
                            continue;
                        }
                    }
                }
            }

            byte t = d[i];
            if (t is 0x18 or 0x19)
            {
                int len = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i + 1, 4));
                if (len >= 4 && len <= 0x1000000 && (long)i + 5 + len <= n)
                {
                    int at = i + 5;
                    var k = ImageStructureHelpers.DetectKind(d, at);
                    if (k != ImageFormatKind.Unknown && ImageStructureHelpers.GalTail(d, at, len, k) && !Claimed(i, i + 5 + len))
                    {
                        var (w, h) = ImageStructureHelpers.Dims(k, d, at);
                        cands.Add(new UefiImageSlotMeta
                        {
                            Model = ImageSlotModelKind.AmiGalleryRec,
                            BlobOff = i, HdrSize = 5, ImgOff = at, ImgLen = len,
                            Content = d, Kind = k, Width = w, Height = h, OwnSec = ownSec,
                        });
                        continue;
                    }
                }
            }

            if (d[i + 3] is 0x18 or 0x19)
            {
                int B = d[i] | (d[i + 1] << 8) | (d[i + 2] << 16);
                if (B >= 8 && B <= 0x1000000 && (long)i + B <= n)
                {
                    int at = i + 4;
                    int imgLen = B - 4;
                    var k = ImageStructureHelpers.DetectKind(d, at);
                    if (k != ImageFormatKind.Unknown && ImageStructureHelpers.GalTail(d, at, imgLen, k) && !Claimed(i, i + B))
                    {
                        var (w, h) = ImageStructureHelpers.Dims(k, d, at);
                        cands.Add(new UefiImageSlotMeta
                        {
                            Model = ImageSlotModelKind.AmiGalleryRec,
                            BlobOff = i, HdrSize = 4, ImgOff = at, ImgLen = imgLen,
                            Content = d, Kind = k, Width = w, Height = h, OwnSec = ownSec,
                        });
                    }
                }
            }
        }

        cands.Sort((a, b) => a.BlobOff != b.BlobOff
            ? a.BlobOff.CompareTo(b.BlobOff)
            : (b.BlobOff + b.HdrSize + b.ImgLen).CompareTo(a.BlobOff + a.HdrSize + a.ImgLen));

        int keptEnd = 0;
        bool have = false;
        foreach (var c in cands)
        {
            int end = c.BlobOff + c.HdrSize + c.ImgLen;
            if (have && c.BlobOff < keptEnd) continue;
            // AMI Aptio gallery records carry no name/GUID: large 16:9-ish bitmaps (e.g. 672x378 on
            // ASUS ROG boards) are the boot splash candidates, while icon strips / wide banners are not.
            if (!c.IsBootLogo && c.Width >= 320 && c.Height >= 160)
            {
                double ar = (double)c.Width / Math.Max(1, c.Height);
                if (ar >= 1.2 && ar <= 2.2) c.IsBootLogo = true;
            }
            slots.Add(c);
            keptEnd = end;
            have = true;
        }
    }

    private static void GroupTwins(List<UefiImageSlotMeta> slots)
    {
        var cand = slots.Where(s => s.Model is ImageSlotModelKind.GigabytePeRawRecord or ImageSlotModelKind.GigabyteFreeformRec).ToList();
        var byHash = new Dictionary<ulong, List<UefiImageSlotMeta>>();
        foreach (var s in cand)
        {
            ulong h = FnvHash(s.ExtractImageBytes());
            if (!byHash.TryGetValue(h, out var l)) byHash[h] = l = new List<UefiImageSlotMeta>();
            l.Add(s);
        }
        foreach (var l in byHash.Values)
        {
            if (l.Count < 2) continue;
            for (int i = 0; i < l.Count; i++)
                for (int j = i + 1; j < l.Count; j++)
                {
                    if (l[i].ImgLen != l[j].ImgLen) continue;
                    if (!l[i].ExtractImageBytes().AsSpan().SequenceEqual(l[j].ExtractImageBytes())) continue;
                    l[i].TwinSlots.Add(l[j]);
                    l[j].TwinSlots.Add(l[i]);
                }
        }
    }

    private static ulong FnvHash(byte[] b)
    {
        ulong h = 0xCBF29CE484222325UL;
        foreach (byte x in b) { h ^= x; h *= 0x100000001B3UL; }
        return h;
    }
}
