using System.IO.Compression;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Containers;

/// <summary>
/// Metadata for an extracted section inside a Dell PFS container (PFS.HDR.).
/// </summary>
public sealed class PfsSectionInfo
{
    public Guid Guid { get; init; }
    public uint HeaderVersion { get; init; }
    public string VersionString { get; init; } = "";
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public byte[] DataSignature { get; init; } = Array.Empty<byte>();
    public byte[] Metadata { get; init; } = Array.Empty<byte>();
    public byte[] MetadataSignature { get; init; } = Array.Empty<byte>();
    public bool IsSigned => DataSignature.Length > 0 || MetadataSignature.Length > 0;
}

/// <summary>
/// Metadata for a tagged Insyde $_IFLASH_* chunk inside an Insyde update file.
/// </summary>
public sealed class IFlashChunkInfo
{
    public string Tag { get; init; } = "";
    public int Offset { get; init; }
    public uint FullSize { get; init; }
    public uint UsedSize { get; init; }
}

/// <summary>
/// Result of unwrapping an outer vendor capsule or update container.
/// Preserves header/trailer slices so raw-BIOS export or wrapper re-attachment works cleanly.
/// </summary>
public sealed class UnwrapResult
{
    public ContainerInfo Container { get; init; } = new();
    public byte[] Payload { get; init; } = Array.Empty<byte>();
    public byte[]? HeaderBytes { get; init; }
    public byte[]? TrailerBytes { get; init; }
    public List<PfsSectionInfo> PfsSections { get; } = new();
    public List<IFlashChunkInfo> IFlashChunks { get; } = new();

    /// <summary>
    /// Re-attaches the original prefix header and trailer bytes around <paramref name="modifiedPayload"/>.
    /// When the header starts with an EFI_CAPSULE_HEADER, <c>CapsuleImageSize</c> (+0x18) is rewritten to the
    /// new total length (and the FMP image header's <c>UpdateImageSize</c> when it sits in the header), so a
    /// length-changing payload cannot produce a capsule whose declared size disagrees with the file.
    /// Note: Cryptographic signatures inside the original wrapper will NOT be valid for modified payloads.
    /// </summary>
    public byte[] Rewrap(ReadOnlySpan<byte> modifiedPayload)
    {
        if (Container.WrapperKind == WrapperKind.DellPfs)
            throw new NotSupportedException("Dell PFS containers cannot be re-wrapped directly; export the raw BIOS image and splice into a full SPI dump.");

        int hLen = HeaderBytes?.Length ?? 0;
        int tLen = TrailerBytes?.Length ?? 0;
        long totalLen = (long)hLen + modifiedPayload.Length + tLen;
        if (totalLen > int.MaxValue)
            throw new InvalidOperationException($"Re-wrapped capsule would be {totalLen} bytes, exceeding the supported image size.");
        var output = new byte[(int)totalLen];
        if (hLen > 0) Buffer.BlockCopy(HeaderBytes!, 0, output, 0, hLen);
        modifiedPayload.CopyTo(output.AsSpan(hLen));
        if (tLen > 0) Buffer.BlockCopy(TrailerBytes!, 0, output, hLen + modifiedPayload.Length, tLen);

        if (Container.CapsuleGuid != null)
            PatchCapsuleSizes(output, hLen, modifiedPayload.Length);
        return output;
    }

    /// <summary>
    /// Keeps the size fields inside a re-attached capsule header consistent with the new payload length:
    /// <c>EFI_CAPSULE_HEADER.CapsuleImageSize</c> (+0x18) and, for FMP capsules whose image header is contiguous
    /// in the header, <c>EFI_FIRMWARE_MANAGEMENT_CAPSULE_IMAGE_HEADER.UpdateImageSize</c> (imageHdr + 0x18).
    /// </summary>
    private void PatchCapsuleSizes(byte[] output, int hLen, int payloadLength)
    {
        if (hLen < 0x1C) return;

        uint capsuleHdrSize = BinaryCursor.ReadU32LE(output, 16);
        if (capsuleHdrSize < 0x1C || capsuleHdrSize > (uint)hLen)
            return;

        BinaryCursor.WriteU32LE(output, 24, (uint)output.Length);

        if (Container.WrapperKind != WrapperKind.UefiFmpCapsule)
            return;

        // EFI_FIRMWARE_MANAGEMENT_CAPSULE_HEADER at capsuleHdrSize:
        // Version(4), EmbeddedDriverCount(2), PayloadItemCount(2), ItemOffsetList[u64...].
        int fmpOff = (int)capsuleHdrSize;
        if (fmpOff + 16 > hLen) return;
        uint fmpVer = BinaryCursor.ReadU32LE(output, fmpOff);
        ushort embeddedDrivers = BinaryCursor.ReadU16LE(output, fmpOff + 4);
        ushort payloadItems = BinaryCursor.ReadU16LE(output, fmpOff + 6);
        if (fmpVer != 1 || payloadItems == 0) return;

        int itemListIdx = fmpOff + 8 + embeddedDrivers * 8;
        if (itemListIdx + 8 > hLen) return;
        ulong relItemOff = BinaryCursor.ReadU64LE(output, itemListIdx);
        if (relItemOff > (ulong)(hLen - fmpOff)) return;
        long imgHdrOffL = fmpOff + (long)relItemOff;
        if (imgHdrOffL < fmpOff || imgHdrOffL > hLen - 28) return;

        int imgHdrOff = (int)imgHdrOffL;
        uint imgHdrVer = BinaryCursor.ReadU32LE(output, imgHdrOff);
        int imgHdrSize = imgHdrVer switch { 1 => 28, 2 => 36, 3 => 44, _ => 36 };
        // Only rewrite when the payload begins immediately after the image header (unsigned FMP); when an
        // EFI_FIRMWARE_IMAGE_AUTHENTICATION block sits in between the header still includes it and the
        // signed layout's UpdateImageSize semantics differ, so leave it alone (signature is invalid anyway).
        if (hLen != imgHdrOff + imgHdrSize)
            return;
        if (imgHdrOff + 0x1C > hLen)
            return;
        BinaryCursor.WriteU32LE(output, imgHdrOff + 0x18, (uint)payloadLength);
    }
}

/// <summary>
/// Auto-detects and unwraps vendor BIOS update wrappers &amp; UEFI capsules across desktop &amp; laptop OEMs:
/// AMI Aptio / ASUS .CAP, Standard UEFI / FMP capsules, Dell PFS.HDR. / .HDR, Insyde $_IFLASH / $BVDT$,
/// HP signed updates, Lenovo .FL1/.FL2, and Phoenix .WPH trailing signature blocks.
/// </summary>
public static class CapsuleUnwrapper
{
    public static readonly Guid AmiSignedCapsuleGuid = new("4A3CA68B-7723-48FB-803D-578CC1FEC44D");
    public static readonly Guid AmiUnsignedCapsuleGuid = new("3B6686BD-0D76-4030-B70E-B5519E2FC5A0");
    public static readonly Guid UefiFmpCapsuleGuid = new("6DCBD5ED-E82D-4C44-BDA1-7194199AD92A");
    public static readonly Guid IntelCapsuleGuid = new("539182B9-ABB5-4391-B69A-E3A943F72FCC");
    public static readonly Guid DellNestedPfsGuid = new("FD041960-0DC8-4B9F-8225-BBA9E37C71E0");
    public static readonly Guid LenovoThinkPadCapsuleGuid = new("E20BAFD3-9914-4F4F-9537-3129E090EB3C");

    private static ReadOnlySpan<byte> PfsHdrTag => "PFS.HDR."u8;
    private static ReadOnlySpan<byte> PfsFtrTag => "PFS.FTR."u8;
    private static ReadOnlySpan<byte> IFlashPrefix => "$_IFLASH_"u8;
    private static ReadOnlySpan<byte> IFlashBiosImg => "$_IFLASH_BIOSIMG"u8;
    private static ReadOnlySpan<byte> IFlashBiosCer => "$_IFLASH_BIOSCER"u8;
    private static ReadOnlySpan<byte> BvdtTag => "$BVDT$"u8;
    private static ReadOnlySpan<byte> DellZlibChunkSig => new byte[] { 0xAA, 0xEE, 0xAA, 0x76, 0x1B, 0xEC, 0xBB, 0x20, 0xF1, 0xE6, 0x51, 0x00 };

    public static UnwrapResult Unwrap(ReadOnlySpan<byte> rawBytes, string? sourceNameHint = null)
    {
        string ext = string.IsNullOrEmpty(sourceNameHint)
            ? ""
            : Path.GetExtension(sourceNameHint).ToLowerInvariant();

        // 1. AMI Aptio / ASUS .CAP Capsule
        if (TryUnwrapAmiCapsule(rawBytes, ext, out var amiResult))
            return amiResult!;

        // 2. Insyde $_IFLASH container
        if (TryUnwrapInsydeIFlash(rawBytes, out var insydeResult))
            return insydeResult!;

        // 3. Dell PFS.HDR. (raw or zlib-wrapped) & Dell .HDR ($RBU)
        if (TryUnwrapDellPfsOrHdr(rawBytes, out var dellResult))
            return dellResult!;

        // 4. Standard UEFI FMP Capsule or Lenovo .FL1/.FL2 or Generic EFI_CAPSULE_HEADER
        if (TryUnwrapUefiOrLenovoCapsule(rawBytes, ext, out var uefiCapResult))
            return uefiCapResult!;

        // 5. HP signed update header / trailer
        if (TryUnwrapHpSigned(rawBytes, ext, out var hpResult))
            return hpResult!;

        // 6. Phoenix .WPH trailing WinPhlash signature block
        if (TryUnwrapPhoenixWph(rawBytes, ext, out var wphResult))
            return wphResult!;

        // 7. Raw flash image (still probe for $BVDT$ hints)
        var (bvdtVer, bvdtBoard) = TryExtractBvdtHints(rawBytes);
        bool hasBvdt = bvdtVer != null || bvdtBoard != null;
        return new UnwrapResult
        {
            Container = new ContainerInfo
            {
                WrapperKind = WrapperKind.None,
                Description = hasBvdt ? "Raw Insyde .FD / SPI flash image" : "Raw flash image",
                PayloadOffset = 0,
                PayloadLength = rawBytes.Length,
                TrailerOffset = rawBytes.Length,
                TrailerLength = 0,
                VendorHint = hasBvdt ? "Insyde" : null,
                VersionHint = bvdtVer,
                BoardIdHint = bvdtBoard,
            },
            Payload = rawBytes.ToArray(),
        };
    }

    private static bool TryUnwrapAmiCapsule(ReadOnlySpan<byte> raw, string ext, out UnwrapResult? result)
    {
        result = null;
        if (raw.Length < 0x20) return false;

        var guid = new Guid(raw.Slice(0, 16));
        bool isSigned = guid == AmiSignedCapsuleGuid;
        bool isUnsigned = guid == AmiUnsignedCapsuleGuid;
        if (!isSigned && !isUnsigned) return false;

        uint headerSize = BinaryCursor.ReadU32LE(raw, 16);
        uint capsuleImageSize = BinaryCursor.ReadU32LE(raw, 24);
        ushort romImageOffset = BinaryCursor.ReadU16LE(raw, 28);

        // Variable AMI .CAP header support (0x50, 0x800, 0x1000, 0x2000):
        // Check both RomImageOffset (+0x1C) and HeaderSize (+0x10), preferring whichever lands directly on
        // an Intel IFD, AMD EFS, or UEFI _FVH signature.
        int payloadOffset = -1;
        bool romOffValid = romImageOffset >= 0x20 && romImageOffset < raw.Length;
        bool hdrOffValid = headerSize >= 0x20 && headerSize < (uint)raw.Length;

        if (hdrOffValid && (!romOffValid || romImageOffset != headerSize))
        {
            if (LooksLikeFirmwarePayload(raw.Slice((int)headerSize, Math.Min(raw.Length - (int)headerSize, 0x40000))))
                payloadOffset = (int)headerSize;
        }
        if (payloadOffset < 0 && romOffValid)
        {
            if (LooksLikeFirmwarePayload(raw.Slice(romImageOffset, Math.Min(raw.Length - romImageOffset, 0x40000))))
                payloadOffset = romImageOffset;
        }
        if (payloadOffset < 0)
        {
            payloadOffset = romOffValid ? romImageOffset : (hdrOffValid ? (int)headerSize : 0x800);
        }

        if (payloadOffset >= raw.Length)
            return false;

        int payloadEnd = capsuleImageSize > payloadOffset && capsuleImageSize <= (uint)raw.Length
            ? (int)capsuleImageSize
            : raw.Length;
        int payloadLen = payloadEnd - payloadOffset;
        int trailerLen = raw.Length - payloadEnd;

        bool looksAsus = ext == ".cap" ||
                         (isSigned && (payloadOffset is 0x50 or 0x800 or 0x1000 or 0x2000));

        var payload = raw.Slice(payloadOffset, payloadLen).ToArray();
        var (bvdtVer, bvdtBoard) = TryExtractBvdtHints(payload);

        var info = new ContainerInfo
        {
            WrapperKind = looksAsus ? WrapperKind.AsusCap : WrapperKind.AmiAptioCapsule,
            Description = looksAsus
                ? $"ASUS / AMI Aptio Signed Capsule (.CAP, {payloadOffset}-byte header)"
                : (isSigned ? $"AMI Aptio Signed Capsule ({payloadOffset}-byte header)" : $"AMI Aptio Unsigned Capsule ({payloadOffset}-byte header)"),
            PayloadOffset = payloadOffset,
            PayloadLength = payloadLen,
            TrailerOffset = payloadEnd,
            TrailerLength = trailerLen,
            IsSigned = isSigned,
            VendorHint = looksAsus ? "ASUS/AMI" : "AMI",
            VersionHint = bvdtVer,
            BoardIdHint = bvdtBoard,
            CapsuleGuid = guid,
        };

        if (isSigned)
            info.Warnings.Add("AMI Aptio signed capsule detected (PKCS#7/RSA). Modifying the image invalidates the capsule signature for built-in flashers (EZ-Flash/AFU); flash via SPI programmer or FlashBack if supported.");

        result = new UnwrapResult
        {
            Container = info,
            Payload = payload,
            HeaderBytes = raw.Slice(0, payloadOffset).ToArray(),
            TrailerBytes = trailerLen > 0 ? raw.Slice(payloadEnd, trailerLen).ToArray() : null,
        };
        return true;
    }

    private static bool TryUnwrapInsydeIFlash(ReadOnlySpan<byte> raw, out UnwrapResult? result)
    {
        result = null;
        int biosImgOff = IndexOfBytes(raw, IFlashBiosImg, 0);
        if (biosImgOff < 0 || biosImgOff + 24 > raw.Length)
            return false;

        uint fullSize = BinaryCursor.ReadU32LE(raw, biosImgOff + 16);
        uint usedSize = BinaryCursor.ReadU32LE(raw, biosImgOff + 20);
        int payloadOff = biosImgOff + 24;
        int declaredSize = usedSize > 0 && payloadOff + usedSize <= (uint)raw.Length
            ? (int)usedSize
            : (fullSize > 0 && payloadOff + fullSize <= (uint)raw.Length
                ? (int)fullSize
                : raw.Length - payloadOff);

        if (declaredSize <= 0 || payloadOff + declaredSize > raw.Length)
            return false;

        var chunks = new List<IFlashChunkInfo>();
        int scanPos = 0;
        bool hasBiosCer = false;
        while (scanPos + 24 <= raw.Length)
        {
            int tagOff = IndexOfBytes(raw, IFlashPrefix, scanPos);
            if (tagOff < 0 || tagOff + 24 > raw.Length) break;
            string tag = Encoding.ASCII.GetString(raw.Slice(tagOff, 16)).TrimEnd('\0');
            uint cFull = BinaryCursor.ReadU32LE(raw, tagOff + 16);
            uint cUsed = BinaryCursor.ReadU32LE(raw, tagOff + 20);
            chunks.Add(new IFlashChunkInfo
            {
                Tag = tag,
                Offset = tagOff,
                FullSize = cFull,
                UsedSize = cUsed,
            });
            if (tag.StartsWith("$_IFLASH_BIOSCER", StringComparison.Ordinal))
                hasBiosCer = true;
            scanPos = tagOff + 24;
            if (cFull > 0 && scanPos + cFull <= (uint)raw.Length)
                scanPos += (int)cFull;
        }

        if (!hasBiosCer)
            hasBiosCer = IndexOfBytes(raw, IFlashBiosCer, 0) >= 0;

        byte[] payload = raw.Slice(payloadOff, declaredSize).ToArray();
        var (bvdtVer, bvdtBoard) = TryExtractBvdtHints(payload);
        int trailerOff = payloadOff + declaredSize;
        int trailerLen = raw.Length - trailerOff;

        var info = new ContainerInfo
        {
            WrapperKind = WrapperKind.InsydeIFlash,
            Description = $"Insyde $_IFLASH container ({chunks.Count} chunk(s), payload {declaredSize} bytes)",
            PayloadOffset = payloadOff,
            PayloadLength = declaredSize,
            TrailerOffset = trailerOff,
            TrailerLength = trailerLen,
            IsSigned = hasBiosCer,
            IsPartialUpdate = !IntelFlashDescriptor.TryParse(payload, out _) && !AmdEfsParser.TryParse(payload, out _),
            VendorHint = "Insyde",
            VersionHint = bvdtVer,
            BoardIdHint = bvdtBoard,
        };

        if (hasBiosCer)
            info.Warnings.Add("Insyde $_IFLASH_BIOSCER signature block present; InsydeFlash/H2OFFT will reject modified payloads.");

        var unwrap = new UnwrapResult
        {
            Container = info,
            Payload = payload,
            HeaderBytes = raw.Slice(0, payloadOff).ToArray(),
            TrailerBytes = trailerLen > 0 ? raw.Slice(trailerOff, trailerLen).ToArray() : null,
        };
        unwrap.IFlashChunks.AddRange(chunks);
        result = unwrap;
        return true;
    }

    private static bool TryUnwrapDellPfsOrHdr(ReadOnlySpan<byte> raw, out UnwrapResult? result)
    {
        result = null;

        // Case A: Direct PFS.HDR. in buffer
        int pfsOff = IndexOfBytes(raw, PfsHdrTag, 0);
        if (pfsOff >= 0 && TryParsePfsPackage(raw.Slice(pfsOff), out var sections, out bool crcOk, out string? versionHint))
        {
            result = BuildDellPfsResult(raw.Length, pfsOff, sections, crcOk, versionHint, wasCompressed: false);
            return true;
        }

        // Case B: Dell Zlib chunk header (AA EE AA 76 1B EC BB 20 F1 E6 51 00) followed by Zlib stream
        int chunkSig = IndexOfBytes(raw, DellZlibChunkSig, 0);
        if (chunkSig >= 4 && chunkSig + DellZlibChunkSig.Length + 2 < raw.Length)
        {
            int zlibOff = chunkSig + DellZlibChunkSig.Length;
            uint compSize = BinaryCursor.ReadU32LE(raw, chunkSig - 4);
            int maxLen = compSize > 0 && zlibOff + compSize <= (uint)raw.Length ? (int)compSize : raw.Length - zlibOff;
            if (TryDecompressZlib(raw.Slice(zlibOff, maxLen), out byte[]? decompressed) && decompressed != null)
            {
                if (TryParsePfsPackage(decompressed, out var zSections, out bool zCrcOk, out string? zVer))
                {
                    result = BuildDellPfsResult(raw.Length, zlibOff, zSections, zCrcOk, zVer, wasCompressed: true);
                    return true;
                }
                if (TryParseDellRbuHdr(decompressed, out var hdrRes))
                {
                    result = hdrRes;
                    return true;
                }
            }
        }

        // Case C: Raw Dell $RBU .HDR
        if (TryParseDellRbuHdr(raw, out var rawHdrRes))
        {
            result = rawHdrRes;
            return true;
        }

        // Case D: Direct zlib stream at offset 0 wrapping PFS.HDR. or $RBU
        if (raw.Length >= 8 && raw[0] == 0x78 && (raw[1] == 0x9C || raw[1] == 0xDA || raw[1] == 0x01))
        {
            if (TryDecompressZlib(raw, out byte[]? decompressed) && decompressed != null)
            {
                if (TryParsePfsPackage(decompressed, out var zSections, out bool zCrcOk, out string? zVer))
                {
                    result = BuildDellPfsResult(raw.Length, 0, zSections, zCrcOk, zVer, wasCompressed: true);
                    return true;
                }
                if (TryParseDellRbuHdr(decompressed, out var hdrRes))
                {
                    result = hdrRes;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParsePfsPackage(
        ReadOnlySpan<byte> pfs,
        out List<PfsSectionInfo> sections,
        out bool crcValid,
        out string? versionHint,
        int depth = 0)
    {
        sections = new List<PfsSectionInfo>();
        crcValid = false;
        versionHint = null;

        if (depth > 8) return false; // nested-PFS recursion cap (hostile/corrupt container)

        if (pfs.Length < 32 || !pfs.Slice(0, 8).SequenceEqual(PfsHdrTag))
            return false;

        uint hdrVer = BinaryCursor.ReadU32LE(pfs, 8);
        uint payloadSize = BinaryCursor.ReadU32LE(pfs, 12);
        if (hdrVer > 4 || 16L + payloadSize + 16L > pfs.Length)
            return false;

        int footerOff = 16 + (int)payloadSize;
        if (!pfs.Slice(footerOff + 8, 8).SequenceEqual(PfsFtrTag))
            return false;

        uint footerPayloadSize = BinaryCursor.ReadU32LE(pfs, footerOff);
        uint footerCrc = BinaryCursor.ReadU32LE(pfs, footerOff + 4);
        uint computedCrc = Checksums.Crc32(pfs.Slice(0, footerOff));
        crcValid = footerPayloadSize == payloadSize && footerCrc == computedCrc;

        int pos = 16;
        int end = footerOff;
        while (pos + 0x38 <= end)
        {
            var secGuid = new Guid(pfs.Slice(pos, 16));
            uint secVer = BinaryCursor.ReadU32LE(pfs, pos + 16);
            // VersionType[4] at +20, Version[4] (u16 x4) at +24, Reserved (u64) at +32
            ushort v0 = BinaryCursor.ReadU16LE(pfs, pos + 24);
            ushort v1 = BinaryCursor.ReadU16LE(pfs, pos + 26);
            ushort v2 = BinaryCursor.ReadU16LE(pfs, pos + 28);
            ushort v3 = BinaryCursor.ReadU16LE(pfs, pos + 30);
            uint dataSize = BinaryCursor.ReadU32LE(pfs, pos + 40);
            uint dataSigSize = BinaryCursor.ReadU32LE(pfs, pos + 44);
            uint dataMetSize = BinaryCursor.ReadU32LE(pfs, pos + 48);
            uint dataMetSigSize = BinaryCursor.ReadU32LE(pfs, pos + 52);

            int secHeaderLen = secVer == 2 ? 0x48 : 0x38;
            long nextPos = (long)pos + secHeaderLen + dataSize + dataSigSize + dataMetSize + dataMetSigSize;
            if (nextPos > end) break;

            int dOff = pos + secHeaderLen;
            byte[] data = pfs.Slice(dOff, (int)dataSize).ToArray();
            byte[] dataSig = pfs.Slice(dOff + (int)dataSize, (int)dataSigSize).ToArray();
            byte[] meta = pfs.Slice(dOff + (int)dataSize + (int)dataSigSize, (int)dataMetSize).ToArray();
            byte[] metaSig = pfs.Slice(dOff + (int)dataSize + (int)dataSigSize + (int)dataMetSize, (int)dataMetSigSize).ToArray();

            string verStr = $"{v0}.{v1}.{v2}.{v3}";
            if (versionHint == null && (v0 != 0 || v1 != 0 || v2 != 0))
                versionHint = verStr;

            // Expand nested PFS automatically if encountered
            if ((secGuid == DellNestedPfsGuid || (data.Length >= 32 && data.AsSpan(0, 8).SequenceEqual(PfsHdrTag))) &&
                TryParsePfsPackage(data, out var nestedSections, out _, out string? nestedVer, depth + 1))
            {
                sections.AddRange(nestedSections);
                versionHint ??= nestedVer;
            }
            else
            {
                sections.Add(new PfsSectionInfo
                {
                    Guid = secGuid,
                    HeaderVersion = secVer,
                    VersionString = verStr,
                    Data = data,
                    DataSignature = dataSig,
                    Metadata = meta,
                    MetadataSignature = metaSig,
                });
            }

            pos = (int)nextPos;
        }

        return sections.Count > 0;
    }

    private static UnwrapResult BuildDellPfsResult(
        int originalLength,
        int offset,
        List<PfsSectionInfo> sections,
        bool crcValid,
        string? versionHint,
        bool wasCompressed)
    {
        // Choose the BIOS payload section: prefer section containing "_FVH" or Intel IFD, else largest data section
        PfsSectionInfo? primary = null;
        foreach (var s in sections)
        {
            if (ContainsSignature(s.Data, "_FVH"u8) || IntelFlashDescriptor.TryParse(s.Data, out _))
            {
                if (primary == null || s.Data.Length > primary.Data.Length)
                    primary = s;
            }
        }
        primary ??= sections.OrderByDescending(s => s.Data.Length).First();

        bool anySigned = sections.Any(s => s.IsSigned);
        bool isPartial = !IntelFlashDescriptor.TryParse(primary.Data, out _) && !AmdEfsParser.TryParse(primary.Data, out _);

        var info = new ContainerInfo
        {
            WrapperKind = WrapperKind.DellPfs,
            Description = $"Dell PFS{(wasCompressed ? " (Zlib-compressed)" : "")} package ({sections.Count} section(s), CRC32 {(crcValid ? "OK" : "BAD")})",
            PayloadOffset = offset,
            PayloadLength = primary.Data.Length,
            TrailerOffset = originalLength,
            TrailerLength = 0,
            IsSigned = anySigned,
            IsPartialUpdate = isPartial,
            VendorHint = "Dell",
            VersionHint = versionHint,
            CapsuleGuid = primary.Guid,
        };

        if (!crcValid)
            info.Warnings.Add("Dell PFS footer CRC-32 mismatch.");
        if (anySigned)
            info.Warnings.Add("Dell PFS contains RSA section signatures; Dell flash utilities reject modified PFS packages.");
        if (isPartial)
            info.Warnings.Add("Extracted Dell PFS BIOS payload is a partial BIOS region (no Flash Descriptor); splice into a full SPI dump before hardware flashing.");

        var res = new UnwrapResult
        {
            Container = info,
            Payload = primary.Data,
        };
        res.PfsSections.AddRange(sections);
        return res;
    }

    private static bool TryParseDellRbuHdr(ReadOnlySpan<byte> raw, out UnwrapResult? result)
    {
        result = null;
        if (raw.Length < 0x100) return false;
        int rbuOff = IndexOfBytes(raw.Slice(0, Math.Min(raw.Length, 0x200)), "$RBU"u8, 0);
        if (rbuOff < 0) return false;

        // Legacy Dell .HDR ($RBU) typically has a 0x54 or 0x80..0x200 header followed by BIOS region
        int payloadOff = FindFirstFirmwareBoundary(raw, rbuOff + 4);
        if (payloadOff <= 0 || payloadOff >= raw.Length)
            payloadOff = Math.Min(0x54, raw.Length);

        var payload = raw.Slice(payloadOff).ToArray();
        var info = new ContainerInfo
        {
            WrapperKind = WrapperKind.DellHdr,
            Description = $"Dell Legacy .HDR ($RBU, header {payloadOff} bytes)",
            PayloadOffset = payloadOff,
            PayloadLength = payload.Length,
            TrailerOffset = raw.Length,
            TrailerLength = 0,
            VendorHint = "Dell",
            IsPartialUpdate = !IntelFlashDescriptor.TryParse(payload, out _),
        };

        result = new UnwrapResult
        {
            Container = info,
            Payload = payload,
            HeaderBytes = raw.Slice(0, payloadOff).ToArray(),
        };
        return true;
    }

    private static bool TryUnwrapUefiOrLenovoCapsule(ReadOnlySpan<byte> raw, string ext, out UnwrapResult? result)
    {
        result = null;
        if (raw.Length < 28) return false;

        var guid = new Guid(raw.Slice(0, 16));
        uint headerSize = BinaryCursor.ReadU32LE(raw, 16);
        uint capsuleImageSize = BinaryCursor.ReadU32LE(raw, 24);

        bool isFmp = guid == UefiFmpCapsuleGuid;
        bool isIntel = guid == IntelCapsuleGuid;
        bool isLenovoGuid = guid == LenovoThinkPadCapsuleGuid || ext == ".fl1" || ext == ".fl2";

        // Validate EFI_CAPSULE_HEADER bounds
        bool validHeader = headerSize >= 28 && headerSize < (uint)raw.Length &&
                           capsuleImageSize >= headerSize && capsuleImageSize <= (uint)raw.Length;

        if (isFmp && validHeader)
        {
            int fmpPayloadOff = TryUnwrapFmpPayloadOffset(raw, (int)headerSize, out bool hasAuthCert);
            int payloadLen = (int)capsuleImageSize - fmpPayloadOff;
            if (payloadLen > 0)
            {
                byte[] payload = raw.Slice(fmpPayloadOff, payloadLen).ToArray();
                int trailerLen = raw.Length - (int)capsuleImageSize;
                var info = new ContainerInfo
                {
                    WrapperKind = WrapperKind.UefiFmpCapsule,
                    Description = $"UEFI FMP Capsule (payload offset 0x{fmpPayloadOff:X})",
                    PayloadOffset = fmpPayloadOff,
                    PayloadLength = payloadLen,
                    TrailerOffset = (int)capsuleImageSize,
                    TrailerLength = trailerLen,
                    IsSigned = hasAuthCert,
                    IsPartialUpdate = !IntelFlashDescriptor.TryParse(payload, out _) && !AmdEfsParser.TryParse(payload, out _),
                    CapsuleGuid = guid,
                };
                if (hasAuthCert)
                    info.Warnings.Add("UEFI FMP capsule carries EFI_FIRMWARE_IMAGE_AUTHENTICATION (PKCS#7 signature).");

                result = new UnwrapResult
                {
                    Container = info,
                    Payload = payload,
                    HeaderBytes = raw.Slice(0, fmpPayloadOff).ToArray(),
                    TrailerBytes = trailerLen > 0 ? raw.Slice((int)capsuleImageSize, trailerLen).ToArray() : null,
                };
                return true;
            }
        }

        // Lenovo .FL1 / .FL2 or Phoenix SCT Capsule
        bool hasLenovoTag = raw.Length >= 0x40 &&
                            (IndexOfBytes(raw.Slice(0, Math.Min(raw.Length, 0x400)), "TP_CAPSULE"u8, 0) >= 0 ||
                             IndexOfBytes(raw.Slice(0, Math.Min(raw.Length, 0x400)), "_IFLASH"u8, 0) >= 0);

        if ((isLenovoGuid || hasLenovoTag) && (validHeader || hasLenovoTag))
        {
            int payloadOff = validHeader ? (int)headerSize : FindFirstFirmwareBoundary(raw, 0x20);
            if (payloadOff > 0 && payloadOff < raw.Length)
            {
                int payloadEnd = validHeader ? (int)capsuleImageSize : raw.Length;
                int payloadLen = payloadEnd - payloadOff;
                byte[] payload = raw.Slice(payloadOff, payloadLen).ToArray();
                int trailerLen = raw.Length - payloadEnd;
                bool isFl2 = ext == ".fl2";
                bool isPartial = !IntelFlashDescriptor.TryParse(payload, out _) && !AmdEfsParser.TryParse(payload, out _);

                var info = new ContainerInfo
                {
                    WrapperKind = isFl2 ? WrapperKind.LenovoFl2 : WrapperKind.LenovoFl1,
                    Description = isFl2 ? $"Lenovo .FL2 EC update capsule (header 0x{payloadOff:X})" : $"Lenovo .FL1 / Phoenix SCT BIOS capsule (header 0x{payloadOff:X})",
                    PayloadOffset = payloadOff,
                    PayloadLength = payloadLen,
                    TrailerOffset = payloadEnd,
                    TrailerLength = trailerLen,
                    IsSigned = true,
                    IsPartialUpdate = isPartial,
                    VendorHint = "Lenovo/Phoenix",
                    CapsuleGuid = validHeader ? guid : null,
                };
                if (isPartial)
                    info.Warnings.Add("Lenovo .FL1/.FL2 is a partial update image (no IFD/ME/GbE/VPD). NEVER flash directly onto an erased SPI chip; splice into an original SPI backup dump.");

                result = new UnwrapResult
                {
                    Container = info,
                    Payload = payload,
                    HeaderBytes = raw.Slice(0, payloadOff).ToArray(),
                    TrailerBytes = trailerLen > 0 ? raw.Slice(payloadEnd, trailerLen).ToArray() : null,
                };
                return true;
            }
        }

        // Standard Intel / Generic EFI_CAPSULE_HEADER (verify inner payload looks like firmware to avoid false positives)
        if (validHeader && (isIntel || LooksLikeFirmwarePayload(raw.Slice((int)headerSize, (int)capsuleImageSize - (int)headerSize))))
        {
            int payloadOff = (int)headerSize;
            int payloadLen = (int)capsuleImageSize - payloadOff;
            int trailerLen = raw.Length - (int)capsuleImageSize;
            byte[] payload = raw.Slice(payloadOff, payloadLen).ToArray();

            var info = new ContainerInfo
            {
                WrapperKind = WrapperKind.UefiCapsule,
                Description = $"Standard UEFI Capsule (header 0x{payloadOff:X})",
                PayloadOffset = payloadOff,
                PayloadLength = payloadLen,
                TrailerOffset = (int)capsuleImageSize,
                TrailerLength = trailerLen,
                IsPartialUpdate = !IntelFlashDescriptor.TryParse(payload, out _) && !AmdEfsParser.TryParse(payload, out _),
                CapsuleGuid = guid,
            };

            result = new UnwrapResult
            {
                Container = info,
                Payload = payload,
                HeaderBytes = raw.Slice(0, payloadOff).ToArray(),
                TrailerBytes = trailerLen > 0 ? raw.Slice((int)capsuleImageSize, trailerLen).ToArray() : null,
            };
            return true;
        }

        return false;
    }

    private static int TryUnwrapFmpPayloadOffset(ReadOnlySpan<byte> raw, int fmpHdrOff, out bool hasAuthCert)
    {
        hasAuthCert = false;
        // EFI_FIRMWARE_MANAGEMENT_CAPSULE_HEADER: Version(4), EmbeddedDriverCount(2), PayloadItemCount(2), ItemOffsetList[u64...]
        if (fmpHdrOff + 16 > raw.Length)
            return fmpHdrOff;

        uint ver = BinaryCursor.ReadU32LE(raw, fmpHdrOff);
        ushort embeddedDrivers = BinaryCursor.ReadU16LE(raw, fmpHdrOff + 4);
        ushort payloadItems = BinaryCursor.ReadU16LE(raw, fmpHdrOff + 6);
        if (ver != 1 || payloadItems == 0)
            return fmpHdrOff;

        int itemListIdx = fmpHdrOff + 8 + embeddedDrivers * 8;
        if (itemListIdx + 8 > raw.Length)
            return fmpHdrOff;

        ulong relItemOff = BinaryCursor.ReadU64LE(raw, itemListIdx);
        // Unsigned bounds check first: a 64-bit item offset near ulong.MaxValue must not wrap the
        // signed offset computation below into a negative index.
        if (relItemOff > (ulong)(raw.Length - fmpHdrOff))
            return fmpHdrOff;
        long imgHdrOffL = fmpHdrOff + (long)relItemOff;
        if (imgHdrOffL < fmpHdrOff || imgHdrOffL > raw.Length - 40)
            return fmpHdrOff;

        int imgHdrOff = (int)imgHdrOffL;
        uint imgHdrVer = BinaryCursor.ReadU32LE(raw, imgHdrOff);
        // Version 1=28B, Version 2=36B, Version 3=44B (UpdateImageSize at +28)
        int imgHdrSize = imgHdrVer switch
        {
            1 => 28,
            2 => 36,
            3 => 44,
            _ => 36,
        };

        int dataOff = imgHdrOff + imgHdrSize;
        if (dataOff >= raw.Length)
            return fmpHdrOff;

        // Check for EFI_FIRMWARE_IMAGE_AUTHENTICATION: MonotonicCount(8) + WIN_CERTIFICATE_UEFI_GUID (dwLength u32 at +8, wCertType 0x0EF1 at +14)
        if (dataOff + 32 < raw.Length)
        {
            uint certLen = BinaryCursor.ReadU32LE(raw, dataOff + 8);
            ushort certType = BinaryCursor.ReadU16LE(raw, dataOff + 14);
            if (certType == 0x0EF1 && certLen >= 24 && dataOff + 8 + certLen < (uint)raw.Length)
            {
                hasAuthCert = true;
                return dataOff + 8 + (int)certLen;
            }
        }

        return dataOff;
    }

    private static bool TryUnwrapHpSigned(ReadOnlySpan<byte> raw, string ext, out UnwrapResult? result)
    {
        result = null;
        if (raw.Length < 0x400) return false;

        // Check for HP header markers ("--HP", "HP_BIOS", "HPBIOS") or trailing 256/384-byte RSA signature on a power-of-2 ROM
        bool hasHpHeader = IndexOfBytes(raw.Slice(0, Math.Min(raw.Length, 0x200)), "--HP"u8, 0) >= 0 ||
                           IndexOfBytes(raw.Slice(0, Math.Min(raw.Length, 0x200)), "HP_BIOS"u8, 0) >= 0;

        if (hasHpHeader)
        {
            int payloadOff = FindFirstFirmwareBoundary(raw, 0x10);
            if (payloadOff > 0 && payloadOff < raw.Length)
            {
                byte[] payload = raw.Slice(payloadOff).ToArray();
                var info = new ContainerInfo
                {
                    WrapperKind = WrapperKind.HpSignedUpdate,
                    Description = $"HP Signed BIOS Update (header 0x{payloadOff:X})",
                    PayloadOffset = payloadOff,
                    PayloadLength = payload.Length,
                    TrailerOffset = raw.Length,
                    TrailerLength = 0,
                    IsSigned = true,
                    VendorHint = "HP",
                };
                info.Warnings.Add("HP signed BIOS update wrapper detected; HP Sure Start / flasher validates RSA signature.");
                result = new UnwrapResult
                {
                    Container = info,
                    Payload = payload,
                    HeaderBytes = raw.Slice(0, payloadOff).ToArray(),
                };
                return true;
            }
        }

        // Power-of-2 ROM + 256B or 384B trailing .SIG RSA signature block (when hinted by .sig or HP marker)
        int pow2 = LargestPowerOfTwoBelow(raw.Length);
        int rem = raw.Length - pow2;
        if (pow2 >= 0x40000 && (rem == 256 || rem == 384) &&
            (ext == ".sig" || ext == ".s12" || ext == ".s14" ||
             IndexOfBytes(raw.Slice(0, Math.Min(pow2, 0x4000)), "Hewlett-Packard"u8, 0) >= 0))
        {
            byte[] payload = raw.Slice(0, pow2).ToArray();
            var info = new ContainerInfo
            {
                WrapperKind = WrapperKind.HpSignedUpdate,
                Description = $"HP BIOS image with {rem}-byte trailing RSA signature",
                PayloadOffset = 0,
                PayloadLength = pow2,
                TrailerOffset = pow2,
                TrailerLength = rem,
                IsSigned = true,
                VendorHint = "HP",
            };
            info.Warnings.Add($"HP {rem}-byte trailing RSA signature detected; software flashing rejects modified ROMs.");
            result = new UnwrapResult
            {
                Container = info,
                Payload = payload,
                TrailerBytes = raw.Slice(pow2, rem).ToArray(),
            };
            return true;
        }

        return false;
    }

    private static bool TryUnwrapPhoenixWph(ReadOnlySpan<byte> raw, string ext, out UnwrapResult? result)
    {
        result = null;
        if (raw.Length < 0x20000) return false;

        int pow2 = LargestPowerOfTwoBelow(raw.Length);
        int trailerLen = raw.Length - pow2;
        if (pow2 < 0x20000 || trailerLen <= 0 || trailerLen > 0x10000)
            return false;

        var trailer = raw.Slice(pow2, trailerLen);
        bool hasWphMarker = IndexOfBytes(trailer, "$WPH"u8, 0) >= 0 ||
                            IndexOfBytes(trailer, "BCPSYS"u8, 0) >= 0 ||
                            IndexOfBytes(trailer, "PFLASH"u8, 0) >= 0 ||
                            ext == ".wph";

        if (!hasWphMarker) return false;

        // Confirm the ROM body has Phoenix or firmware markers (not arbitrary trailing garbage)
        var body = raw.Slice(0, pow2);
        bool looksPhoenix = IndexOfBytes(body, "BCPSYS"u8, 0) >= 0 ||
                            IndexOfBytes(body, "$PHOENIX"u8, 0) >= 0 ||
                            ContainsSignature(body, "_FVH"u8) ||
                            ext == ".wph";
        if (!looksPhoenix) return false;

        var info = new ContainerInfo
        {
            WrapperKind = WrapperKind.PhoenixWph,
            Description = $"Phoenix WinPhlash .WPH ({pow2 / 1024} KB ROM + {trailerLen}-byte trailer)",
            PayloadOffset = 0,
            PayloadLength = pow2,
            TrailerOffset = pow2,
            TrailerLength = trailerLen,
            IsSigned = IndexOfBytes(trailer, "RSA"u8, 0) >= 0 || trailerLen >= 512,
            VendorHint = "Phoenix",
        };
        info.Warnings.Add($"Stripped {trailerLen}-byte Phoenix WinPhlash trailer (not flashed to SPI chip).");

        result = new UnwrapResult
        {
            Container = info,
            Payload = body.ToArray(),
            TrailerBytes = trailer.ToArray(),
        };
        return true;
    }

    /// <summary>
    /// Re-wraps a modified raw flash payload using the exact outer header and trailer of <paramref name="originalWrappedBytes"/>
    /// (e.g., preserving a 0x50/0x800/0x1000/0x2000-byte ASUS .CAP header for USB BIOS Flashback).
    /// </summary>
    public static byte[] RewrapWithOriginalCapsule(
        ReadOnlySpan<byte> originalWrappedBytes,
        ReadOnlySpan<byte> modifiedPayload,
        string? sourceNameHint = null)
    {
        var orig = Unwrap(originalWrappedBytes, sourceNameHint);
        return orig.Rewrap(modifiedPayload);
    }

    /// <summary>
    /// Extracts board ID and BIOS version hints from an Insyde $BVDT$ block if present.
    /// </summary>
    public static (string? Version, string? BoardId) TryExtractBvdtHints(ReadOnlySpan<byte> data)
    {
        int off = IndexOfBytes(data, BvdtTag, 0);
        if (off < 0 || off + 32 > data.Length)
            return (null, null);

        // Scan up to 512 bytes after $BVDT$ for printable UTF-16LE or ASCII strings
        int scanLen = Math.Min(512, data.Length - (off + 6));
        var slice = data.Slice(off + 6, scanLen);

        var strings = new List<string>();
        // Try UTF-16LE strings first (InsydeH2O Rev 3.x-5.x stores $BVDT$ strings in UTF-16LE or ASCII)
        int i = 0;
        while (i + 3 < slice.Length && strings.Count < 8)
        {
            if (slice[i] >= 0x20 && slice[i] <= 0x7E && slice[i + 1] == 0)
            {
                int start = i;
                while (i + 1 < slice.Length && slice[i] >= 0x20 && slice[i] <= 0x7E && slice[i + 1] == 0)
                    i += 2;
                int charCount = (i - start) / 2;
                if (charCount >= 3)
                    strings.Add(Encoding.Unicode.GetString(slice.Slice(start, i - start)).Trim());
            }
            else
            {
                i++;
            }
        }

        if (strings.Count == 0)
        {
            i = 0;
            while (i < slice.Length && strings.Count < 8)
            {
                if (slice[i] >= 0x20 && slice[i] <= 0x7E)
                {
                    int start = i;
                    while (i < slice.Length && slice[i] >= 0x20 && slice[i] <= 0x7E) i++;
                    if (i - start >= 3)
                        strings.Add(Encoding.ASCII.GetString(slice.Slice(start, i - start)).Trim());
                }
                else i++;
            }
        }

        string? version = strings.Count > 0 ? strings[0] : null;
        string? board = strings.Count > 1 ? strings[1] : null;
        return (version, board);
    }

    private static bool TryDecompressZlib(ReadOnlySpan<byte> compressed, out byte[]? decompressed)
    {
        decompressed = null;
        if (compressed.Length < 6) return false;
        try
        {
            using var ms = new MemoryStream(compressed.ToArray());
            using var zs = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            // Bounded copy: never let a malformed PFS/zlib stream expand without limit (decompression bomb).
            const int MaxOut = 512 * 1024 * 1024;
            byte[] buf = new byte[81920];
            int n;
            while ((n = zs.Read(buf, 0, buf.Length)) > 0)
            {
                if (outMs.Length + n > MaxOut) return false;
                outMs.Write(buf, 0, n);
            }
            decompressed = outMs.ToArray();
            return decompressed.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static int FindFirstFirmwareBoundary(ReadOnlySpan<byte> raw, int start)
    {
        int limit = Math.Min(raw.Length, start + 0x10000);
        // Check IFD magic
        for (int i = start; i + 0x14 <= limit; i += 4)
        {
            if (BinaryCursor.ReadU32LE(raw, i) == IntelFlashDescriptor.Magic)
                return i >= 0x10 ? i - 0x10 : i;
        }
        // Check _FVH signature (at offset +0x28 of FV header)
        int fvh = IndexOfBytes(raw.Slice(start, limit - start), "_FVH"u8, 0);
        if (fvh >= 0x28)
            return start + fvh - 0x28;
        return -1;
    }

    private static bool LooksLikeFirmwarePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 0x100) return false;
        if (IntelFlashDescriptor.TryParse(payload, out _)) return true;
        if (ContainsSignature(payload, "_FVH"u8)) return true;
        if (AmdEfsParser.TryParse(payload, out _)) return true;
        return false;
    }

    private static bool ContainsSignature(ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig) =>
        data.IndexOf(sig) >= 0;

    private static int IndexOfBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, int start)
    {
        if (start < 0 || start >= haystack.Length) return -1;
        int idx = haystack.Slice(start).IndexOf(needle);
        return idx < 0 ? -1 : start + idx;
    }

    private static int LargestPowerOfTwoBelow(int value)
    {
        int p = 1;
        while ((p << 1) > 0 && (p << 1) < value)
            p <<= 1;
        return p;
    }
}
