using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// Free-space and DXE-suitability summary for an outer or inner compressed Firmware Volume.
/// </summary>
public sealed class FvFreeSpaceInfo
{
    public int FvOffset { get; init; }
    public int SectionOffset { get; init; } = -1; // -1 if uncompressed outer FV
    public uint FvLength { get; init; }
    public byte EmptyByte { get; init; }
    public byte ExpectedStateByte => EmptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
    public int FreeSpaceOffset { get; init; } = -1;
    public int FreeSpaceLength { get; init; }
    public int FileCount { get; init; }
    public bool HasVtf { get; init; }
    public bool HasPciBus { get; init; }
    public bool HasCsmCore { get; init; }
    public bool IsReEncodable { get; init; }
    public bool IsDxeCandidate => !HasVtf && (HasPciBus || HasCsmCore) && (SectionOffset < 0 || IsReEncodable);
    public string Description { get; init; } = "";
}

/// <summary>
/// Result of multi-FV DXE/RAW FFS injection.
/// </summary>
public sealed class DxeInjectionResult
{
    public bool Success { get; init; }
    public byte[] OutputBytes { get; init; } = Array.Empty<byte>();
    public string Summary { get; init; } = "";
    public string? Error { get; init; }
    public List<FvFreeSpaceInfo> InjectedTargets { get; } = new();
    public List<string> SkippedTargets { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Production DXE driver &amp; RAW code-cave FFS builder and multi-FV injector:
///  - Automatically sets PE32/PE32+ <c>DllCharacteristics</c> bit 8 (<c>IMAGE_DLLCHARACTERISTICS_NX_COMPAT = 0x0100</c>)
///    so injected DXE drivers boot cleanly on strict NX/DEP firmware (e.g., ReBarDxe / S3 / X99).
///  - Automatically matches target FV <c>EFI_FVB2_ERASE_POLARITY</c> (<c>State = 0x07</c> for 0x00 fill vs <c>0xF8</c> for 0xFF fill).
///  - Supports multi-FV injection into every DXE FV containing <c>PciBus</c> or <c>CSMCORE</c> (dual-FV boards).
/// </summary>
public static class DxeFfsInjector
{
    public const ushort ImageDllCharacteristicsNxCompat = 0x0100;

    /// <summary>
    /// Ensures <c>IMAGE_DLLCHARACTERISTICS_NX_COMPAT</c> (bit 8 = 0x0100) is set on a PE32/PE32+ EFI driver image.
    /// Returns a cloned byte array with the bit set (and PE checksum cleared if non-zero so UEFI loader does not fail).
    /// </summary>
    public static byte[] EnsurePeNxCompat(byte[] pe32Bytes, out bool modified)
    {
        ArgumentNullException.ThrowIfNull(pe32Bytes);
        byte[] copy = (byte[])pe32Bytes.Clone();
        modified = false;

        if (copy.Length < 0x80 || copy[0] != (byte)'M' || copy[1] != (byte)'Z')
            return copy;

        int peOff = BinaryPrimitives.ReadInt32LittleEndian(copy.AsSpan(0x3C, 4));
        if (peOff < 0 || peOff + 0x60 > copy.Length)
            return copy;

        if (copy[peOff] != (byte)'P' || copy[peOff + 1] != (byte)'E' || copy[peOff + 2] != 0 || copy[peOff + 3] != 0)
            return copy;

        ushort optHdrSize = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(peOff + 20, 2));
        if (optHdrSize < 0x48)
            return copy;

        int optOff = peOff + 24;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(optOff, 2));
        if (magic != 0x010B && magic != 0x020B) // PE32 or PE32+
            return copy;

        // In both PE32 and PE32+, DllCharacteristics is at OptionalHeader + 0x46
        int dllCharOff = optOff + 0x46;
        ushort dllChars = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(dllCharOff, 2));
        if ((dllChars & ImageDllCharacteristicsNxCompat) == 0)
        {
            ushort next = (ushort)(dllChars | ImageDllCharacteristicsNxCompat);
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(dllCharOff, 2), next);
            // Clear optional PE header checksum at OptionalHeader + 0x40 when mutated
            BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(optOff + 0x40, 4), 0u);
            modified = true;
        }
        return copy;
    }

    /// <summary>
    /// Validates a caller-supplied payload as a COMPLETE FFS file before it is inserted into an FV:
    /// FFSv2 24-byte header, size field == buffer length, header checksum satisfies rule 1 or 2, a
    /// non-PAD file type, and (for non-RAW files) a first section header that fits the body.
    /// Raw PE32 images ("MZ…") are rejected with a message telling the caller to use ModuleIsRawPe32.
    /// </summary>
    public static bool TryValidateFfsFile(byte[] data, out string? error)
    {
        error = null;
        if (data.Length < 24) { error = "shorter than an FFS header (24 B)"; return false; }
        if (data[0] == (byte)'M' && data[1] == (byte)'Z')
        {
            error = "payload is a raw PE32/.efi image (starts with 'MZ'); enable ModuleIsRawPe32 so it is wrapped into an FFS driver";
            return false;
        }
        int size = data[20] | (data[21] << 8) | (data[22] << 16);
        if (size != data.Length) { error = $"FFS size field ({size}) does not match payload length ({data.Length})"; return false; }
        if (FfRebuilder.FileIcRule(data, 24) < 0) { error = "FFS header checksum matches neither rule 1 nor rule 2"; return false; }
        byte type = data[18];
        if (type is 0xF0 or 0xFF) { error = $"FFS type 0x{type:X2} is not an insertable driver/raw file"; return false; }
        if (type != 0x01)
        {
            int secSize = data[24] | (data[25] << 8) | (data[26] << 16);
            if (secSize == 0xFFFFFF)
            {
                if (data.Length < 32) { error = "extended section header truncated"; return false; }
                long ext = (uint)(data[28] | (data[29] << 8) | (data[30] << 16)) | ((long)data[31] << 24);
                if (ext < 8 || ext > data.Length - 24) { error = $"first section size {ext} exceeds the file body ({data.Length - 24} B)"; return false; }
            }
            else if (secSize < 4 || secSize > data.Length - 24)
            {
                error = $"first section size {secSize} is not within the file body ({data.Length - 24} B)";
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Builds a valid FFSv2 DXE driver (<c>EFI_FV_FILETYPE_DRIVER = 0x07</c>) from a raw <c>.efi</c> PE32/PE32+ image:
    /// sets <c>IMAGE_DLLCHARACTERISTICS_NX_COMPAT</c>, emits optional <c>DXE_DEPEX</c> (0x13) + <c>PE32</c> (0x10)
    /// + optional <c>USER_INTERFACE</c> (0x15), and matches <paramref name="emptyByte"/> erase polarity.
    /// </summary>
    public static byte[] BuildDxeFfsFromPe32(
        Guid fileGuid,
        byte[] pe32Bytes,
        string? uiName = null,
        byte[]? depex = null,
        byte emptyByte = 0xFF,
        bool ensureNxCompat = true,
        bool useDataChecksum = false)
    {
        ArgumentNullException.ThrowIfNull(pe32Bytes);
        byte[] payload = ensureNxCompat ? EnsurePeNxCompat(pe32Bytes, out _) : pe32Bytes;
        return FfRebuilder.BuildFfsFile(
            fileGuid: fileGuid,
            fileType: 0x07, // EFI_FV_FILETYPE_DRIVER
            payload: payload,
            payloadSectionType: 0x10, // EFI_SECTION_PE32
            uiName: uiName,
            depex: depex,
            useDataChecksum: useDataChecksum,
            emptyByte: emptyByte);
    }

    /// <summary>
    /// Builds an <c>EFI_FV_FILETYPE_RAW</c> (0x01) code-cave FFS file with explicit GUID and polarity-matched State byte
    /// (for e.g. static payload caves like <c>message.txt</c> on ASUS M11G or X99 0x00-polarity FVs).
    /// </summary>
    public static byte[] BuildRawCodeCaveFfs(
        Guid fileGuid,
        byte[] rawBytes,
        byte emptyByte = 0xFF,
        bool useDataChecksum = false)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        return FfRebuilder.BuildFfsFile(
            fileGuid: fileGuid,
            fileType: 0x01, // EFI_FV_FILETYPE_RAW
            payload: rawBytes,
            payloadSectionType: 0x19,
            uiName: null,
            depex: null,
            useDataChecksum: useDataChecksum,
            emptyByte: emptyByte);
    }

    /// <summary>
    /// Returns a summary of every outer and compressed-inner Firmware Volume, its erase polarity,
    /// free space, and whether it is a DXE target containing <c>PciBus</c> or <c>CSMCORE</c>.
    /// </summary>
    public static List<FvFreeSpaceInfo> GetFvFreeSpaceSummary(byte[] rom, FfWalker? walker = null, CodecRegistry? codecs = null)
    {
        ArgumentNullException.ThrowIfNull(rom);
        var reg = codecs ?? CodecRegistry.Default;
        FfWalker w;
        if (walker != null)
        {
            w = walker;
        }
        else
        {
            w = new FfWalker(rom, reg, eagerDecode: false);
            w.ScanImage();
        }

        var list = new List<FvFreeSpaceInfo>();
        foreach (var v in w.Vols)
        {
            list.Add(DescribeVolume(v, sectionOffset: -1, isReEncodable: true));

            foreach (var f in v.Files)
            {
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                    var (ivol, _) = w.GetOrWalkInnerFv(s);
                    if (ivol == null || ivol.Files.Count == 0) continue;
                    bool reEnc = FfRebuilder.ReEncodable(rom, s, reg);
                    list.Add(DescribeVolume(ivol, sectionOffset: s.Off, isReEncodable: reEnc));
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Inserts <paramref name="ffsBytes"/> (adjusting State byte polarity + header checksum per target FV) into
    /// EVERY DXE Firmware Volume containing <c>PciBus</c> or <c>CSMCORE</c> that has sufficient free space.
    /// Uncompressed outer FVs are patched in-place into their free tail without rebuilding; compressed inner FVs
    /// are rebuilt in descending section offset order via <see cref="FfRebuilder.ApplyPlan"/>.
    /// </summary>
    public static DxeInjectionResult InsertIntoAllDxeFvs(
        byte[] rom,
        byte[] ffsBytes,
        CodecRegistry? codecs = null,
        FfWalker? existingWalker = null,
        bool fallbackToLargestFreeFv = false)
    {
        ArgumentNullException.ThrowIfNull(rom);
        ArgumentNullException.ThrowIfNull(ffsBytes);
        if (ffsBytes.Length < 24)
            return new DxeInjectionResult { Success = false, Error = "FFS file must be at least 24 bytes." };

        var reg = codecs ?? CodecRegistry.Default;
        var summary = GetFvFreeSpaceSummary(rom, existingWalker, reg);
        var candidates = summary.Where(s => s.IsDxeCandidate).ToList();

        if (candidates.Count == 0 && fallbackToLargestFreeFv)
        {
            var largest = summary
                .Where(s => !s.HasVtf && s.FreeSpaceLength >= UefiGuids.Align8(ffsBytes.Length) && (s.SectionOffset < 0 || s.IsReEncodable))
                .OrderByDescending(s => s.FreeSpaceLength)
                .FirstOrDefault();
            if (largest != null) candidates.Add(largest);
        }

        if (candidates.Count == 0)
        {
            return new DxeInjectionResult
            {
                Success = false,
                Error = "No suitable DXE Firmware Volume containing PciBus or CSMCORE found.",
            };
        }

        var plan = new FirmwarePatchPlan();
        var injected = new List<FvFreeSpaceInfo>();
        var skipped = new List<string>();
        int seq = 0;

        foreach (var target in candidates)
        {
            int needed = UefiGuids.Align8(ffsBytes.Length);
            if (target.FreeSpaceOffset < 0 || target.FreeSpaceLength < needed)
            {
                skipped.Add($"{target.Description}: insufficient free space (need {needed:N0} B, free {target.FreeSpaceLength:N0} B)");
                continue;
            }

            byte[] polarityFixed = ApplyPolarityAndChecksum(ffsBytes, target.EmptyByte);
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.InsertNode,
                TargetSectionOffset = target.SectionOffset,
                Offset = target.FvOffset,
                NewBytes = polarityFixed,
                Description = $"Insert FFS ({polarityFixed.Length:N0} B, state=0x{target.ExpectedStateByte:X2}) into {target.Description}",
                Sequence = ++seq,
            });
            injected.Add(target);
        }

        if (plan.IsEmpty)
        {
            var fail = new DxeInjectionResult
            {
                Success = false,
                Error = $"All {candidates.Count} DXE FV candidate(s) lacked free space for {ffsBytes.Length:N0} B FFS.",
            };
            fail.SkippedTargets.AddRange(skipped);
            return fail;
        }

        var built = FfRebuilder.ApplyPlan(rom, plan, reg);
        if (!built.Success)
        {
            var fail = new DxeInjectionResult
            {
                Success = false,
                Error = built.Error ?? "Failed to apply multi-FV DXE injection plan.",
            };
            fail.SkippedTargets.AddRange(skipped);
            fail.Warnings.AddRange(built.Warnings);
            return fail;
        }

        var result = new DxeInjectionResult
        {
            Success = true,
            OutputBytes = built.OutputBytes,
            Summary = $"Injected {ffsBytes.Length:N0} B FFS into {injected.Count} DXE FV(s) ({string.Join(", ", injected.Select(t => t.Description))}).",
        };
        result.InjectedTargets.AddRange(injected);
        result.SkippedTargets.AddRange(skipped);
        result.Warnings.AddRange(built.Warnings);
        return result;
    }

    /// <summary>
    /// Clones <paramref name="ffsBytes"/> and adjusts its State byte (0xF8 for 0xFF polarity, 0x07 for 0x00 polarity)
    /// and header checksum so it is guaranteed valid inside a target FV with <paramref name="emptyByte"/>.
    /// </summary>
    public static byte[] ApplyPolarityAndChecksum(byte[] ffsBytes, byte emptyByte)
    {
        byte[] copy = (byte[])ffsBytes.Clone();
        if (copy.Length < 24) return copy;
        int hdrSize = 24;
        if ((copy[19] & 0x01) != 0)
        {
            // Attribute bit 0 selects the large-file header: 32 bytes (FFSv3) or 28 bytes (FFSv2 rev 2).
            // An FFSv3 ExtendedSize high dword (+28..31) is zero for in-memory files; a 28-byte header is
            // followed directly by section bytes, which are never four zero bytes.
            if (copy.Length >= 32 && (copy[28] | copy[29] | copy[30] | copy[31]) == 0) hdrSize = 32;
            else if (copy.Length >= 28) hdrSize = 28;
        }
        copy[23] = emptyByte == 0xFF ? (byte)0xF8 : (byte)0x07;
        FfRebuilder.FileIcFix(copy, hdrSize, rule: 2);
        return copy;
    }

    private static FvFreeSpaceInfo DescribeVolume(FfVolume vol, int sectionOffset, bool isReEncodable)
    {
        bool hasVtf = vol.Files.Count > 0 &&
                      vol.Files[^1].Guid.StartsWith(UefiGuids.VolumeTopFileGuidPrefix, StringComparison.OrdinalIgnoreCase);

        bool hasPciBus = false;
        bool hasCsmCore = false;
        foreach (var f in vol.Files)
        {
            if (f.ParsedGuid == UefiGuids.PciBusDxeGuid || f.ParsedGuid == UefiGuids.AmiPciBusDxeGuid
                || (!string.IsNullOrEmpty(f.UiName) && f.UiName.Contains("PciBus", StringComparison.OrdinalIgnoreCase)))
                hasPciBus = true;

            if (f.ParsedGuid == UefiGuids.CsmCoreGuid
                || (!string.IsNullOrEmpty(f.UiName) && f.UiName.Contains("CsmCore", StringComparison.OrdinalIgnoreCase)))
                hasCsmCore = true;
        }

        string loc = sectionOffset >= 0
            ? $"inner FV @0x{vol.Off:X} (sec 0x{sectionOffset:X8})"
            : $"outer FV @0x{vol.Off:X8}";
        string tags = (hasPciBus ? "+PciBus" : "") + (hasCsmCore ? "+CSMCORE" : "") + (hasVtf ? "+VTF" : "");

        return new FvFreeSpaceInfo
        {
            FvOffset = vol.Off,
            SectionOffset = sectionOffset,
            FvLength = vol.FvLen,
            EmptyByte = vol.EmptyByte,
            FreeSpaceOffset = vol.FreeSpaceOffset,
            FreeSpaceLength = vol.FreeSpaceLength,
            FileCount = vol.Files.Count,
            HasVtf = hasVtf,
            HasPciBus = hasPciBus,
            HasCsmCore = hasCsmCore,
            IsReEncodable = isReEncodable,
            Description = $"{loc} [fill=0x{vol.EmptyByte:X2}, free={vol.FreeSpaceLength:N0}B{(tags.Length > 0 ? ", " + tags.TrimStart('+') : "")}]",
        };
    }
}
