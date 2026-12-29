using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// One Intel FSP_INFO_HEADER (<c>FSPH</c>) found in the unwrapped BIOS payload.
/// Field layout: FSP EAS section 5.1.1 / coreboot <c>fsp/info_header.h</c> (all little-endian).
/// The header sits at a fixed <see cref="FspHeaderOffsetFromImageBase"/> (0x94) bytes after the
/// FSP image base, so the UPD config template address resolves as
/// <c>(PayloadOffset - 0x94) + CfgRegionOffset</c> (verified on Gene/Apex/Z890 headers).
/// </summary>
public sealed class FspHeaderInfo
{
    public const int FspHeaderOffsetFromImageBase = 0x94;

    /// <summary>Offset of the 'FSPH' signature inside the unwrapped payload (BIOSAnything tree frame).</summary>
    public int PayloadOffset { get; init; }
    /// <summary>Offset of the 'FSPH' signature inside the original file (payload + capsule header).</summary>
    public int FileOffset { get; init; }
    /// <summary>FSP-T / FSP-M / FSP-S.</summary>
    public string Component { get; init; } = "FSP-?";
    /// <summary>"ComponentAttribute" or "EntryOffsets" - how <see cref="Component"/> was classified.</summary>
    public string ComponentSource { get; init; } = "";
    public uint HeaderLength { get; init; }
    public byte SpecVersionRaw { get; init; }
    public string SpecVersion => $"{SpecVersionRaw >> 4}.{SpecVersionRaw & 0xF}";
    public byte HeaderRevision { get; init; }
    public uint ImageRevision { get; init; }
    public string ImageId { get; init; } = "";
    public uint ImageSize { get; init; }
    public uint ImageBase { get; init; }
    public ushort ImageAttribute { get; init; }
    public ushort ComponentAttribute { get; init; }
    public uint CfgRegionOffset { get; init; }
    public uint CfgRegionSize { get; init; }
    public uint TempRamInitEntryOffset { get; init; }
    public uint NotifyPhaseEntryOffset { get; init; }
    public uint FspMemoryInitEntryOffset { get; init; }
    public uint TempRamExitEntryOffset { get; init; }
    public uint FspSiliconInitEntryOffset { get; init; }

    /// <summary>Number of non-zero API entry offsets (FSP-T 1, FSP-M 2, FSP-S 2).</summary>
    public int ApiEntryCount =>
        (TempRamInitEntryOffset != 0 ? 1 : 0)
        + (NotifyPhaseEntryOffset != 0 ? 1 : 0)
        + (FspMemoryInitEntryOffset != 0 ? 1 : 0)
        + (TempRamExitEntryOffset != 0 ? 1 : 0)
        + (FspSiliconInitEntryOffset != 0 ? 1 : 0);

    /// <summary>8-byte UPD template signature at CfgRegion (e.g. CFLUPD_S / CMLUPD_S / MTLUPD_S), or "".</summary>
    public string CfgTemplateSignature { get; init; } = "";
    /// <summary>Raw UPD default/config template bytes (CfgRegionSize); empty when not readable.</summary>
    public byte[] CfgTemplateBytes { get; init; } = Array.Empty<byte>();

    /// <summary>Payload offset of the FSP image base (FSPH - 0x94), or -1.</summary>
    public int ImagePayloadOffset => PayloadOffset >= FspHeaderOffsetFromImageBase
        ? PayloadOffset - FspHeaderOffsetFromImageBase
        : -1;

    /// <summary>FSP file length derived from the header: CfgRegionOffset + CfgRegionSize (report section 2.2).</summary>
    public long FileLength => (long)CfgRegionOffset + CfgRegionSize;

    /// <summary>"FspFv" when the image base carries a _FVH header, else "Embedded"/"Raw".</summary>
    public string Packaging { get; init; } = "Unknown";
    /// <summary>FvName GUID of the FSP firmware volume (when packaging is FspFv).</summary>
    public string? FvNameGuid { get; init; }
    /// <summary>True when the FSPE producer table immediately follows the FSPH header.</summary>
    public bool HasFspe { get; init; }

    /// <summary>Short family label from ImageId: $CFLFSP$ -> CFL, $CMLFSP$ -> CML, $MTLFSP$ -> MTL, ...</summary>
    public string FamilyLabel
    {
        get
        {
            string id = ImageId.Trim().Trim('$');
            if (id.EndsWith("FSP", StringComparison.OrdinalIgnoreCase)) id = id[..^3];
            return string.IsNullOrEmpty(id) ? "FSP" : id;
        }
    }

    public string SpecLabel => $"{SpecVersion}/hrev{HeaderRevision}";
}

/// <summary>Headerless FSP-class FFS module (A8499E65 SiInitPreMem / 299D6F8B SiInit). Version unknown.</summary>
public sealed class FspBareModule
{
    public string Guid { get; init; } = "";
    /// <summary>SiInitPreMem / SiInit.</summary>
    public string Name { get; init; } = "";
    /// <summary>"FSP-M class" or "FSP-S class".</summary>
    public string FspClass { get; init; } = "";
    public int PayloadOffset { get; init; }
    public int FileOffset { get; init; }
    public int Size { get; init; }
    /// <summary>"TE" / "PE32" / "raw".</summary>
    public string Format { get; init; } = "unknown";
    public string VersionNote => "version unknown";
}

/// <summary>Result of an FSP scan over one BIOS payload.</summary>
public sealed class FspScanResult
{
    public int PayloadSize { get; init; }
    public int FileOffsetDelta { get; init; }
    public List<FspHeaderInfo> Components { get; init; } = new();
    public List<FspBareModule> BareModules { get; init; } = new();

    public bool HasHeaders => Components.Count > 0;

    /// <summary>"FspFv" | "Mixed" | "Headerless" | "None".</summary>
    public string Packaging => Components.Count > 0
        ? (Components.All(c => c.Packaging == "FspFv") ? "FspFv" : "Mixed")
        : (BareModules.Count > 0 ? "Headerless" : "None");

    /// <summary>ROM-level FSP set label, e.g. "CFL 2.0/hrev3 ($CFLFSP$)" or "headerless".</summary>
    public string SetLabel
    {
        get
        {
            if (Components.Count == 0)
                return BareModules.Count > 0 ? "headerless" : "none";
            var groups = Components
                .Select(c => $"{c.FamilyLabel} {c.SpecVersion}/hrev{c.HeaderRevision} ({c.ImageId})")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return string.Join(" + ", groups);
        }
    }

    /// <summary>One-line ROM-level description including component letters / bare module sizes.</summary>
    public string Summary
    {
        get
        {
            if (Components.Count > 0)
            {
                string letters = string.Join(",", Components.Select(c => c.Component.Replace("FSP-", "", StringComparison.Ordinal)));
                return $"FSP set: {SetLabel} - {Components.Count} component(s) ({letters}); packaging {Packaging}";
            }
            if (BareModules.Count > 0)
            {
                string first = string.Join("; ", BareModules
                    .GroupBy(b => b.Guid, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .Select(b => $"BarePeim {b.Name} ({b.Guid}) {b.Size.ToString("N0", CultureInfo.InvariantCulture)} B @file 0x{b.FileOffset:X8} ({b.FspClass}, version unknown)"));
                return $"FSP: headerless - no FSPH headers; {first}";
            }
            return "FSP: none - no FSPH headers and no FSP-class modules (A8499E65/299D6F8B) found";
        }
    }
}

/// <summary>Per-component comparison between two FSP scans (compare / check-swap).</summary>
public sealed class FspComponentDiff
{
    public string Component { get; init; } = "";
    public FspHeaderInfo? A { get; init; }
    public FspHeaderInfo? B { get; init; }
    public bool BothPresent => A != null && B != null;
    public bool SpecChanged { get; init; }
    public bool HeaderRevisionChanged { get; init; }
    public bool ImageIdChanged { get; init; }
    public bool ImageRevisionChanged { get; init; }
    public bool ImageSizeChanged { get; init; }
    public bool ImageBaseChanged { get; init; }
    public bool ImageAttributeChanged { get; init; }
    public bool CfgRegionChanged { get; init; }
    public bool ApiEntriesChanged { get; init; }
    public bool CfgTemplateSignatureChanged { get; init; }
    public int CfgSizeDelta { get; init; }
    /// <summary>Common bytes of the UPD config body (after the fixed arch header) that differ.</summary>
    public int CfgDiffBytes { get; init; }
    /// <summary>Length of the compared UPD config body (min size - arch header).</summary>
    public int CfgDiffCommonBytes { get; init; }
    public long ImageSizeDelta { get; init; }
    public long FileLengthDelta { get; init; }
    /// <summary>Donor (B) file length fits target (A) FV ImageSize.</summary>
    public bool? DonorFileFitsTargetFv { get; init; }
    public bool? DonorFvFitsTargetFv { get; init; }

    public bool AnyDifference =>
        SpecChanged || HeaderRevisionChanged || ImageIdChanged || ImageRevisionChanged
        || ImageSizeChanged || ImageBaseChanged || ImageAttributeChanged
        || CfgRegionChanged || ApiEntriesChanged || CfgTemplateSignatureChanged;
}

/// <summary>Result of comparing two FSP scans (A = target/reference, B = donor/other).</summary>
public sealed class FspScanComparison
{
    public FspScanResult A { get; init; } = new();
    public FspScanResult B { get; init; } = new();
    public List<FspComponentDiff> Components { get; init; } = new();
    public List<string> Deltas { get; init; } = new();
    public string Summary { get; init; } = "";
}

public sealed class FspCheckLine
{
    /// <summary>PASS | WARN | BLOCKED | PROFILE | INFO.</summary>
    public string Severity { get; init; } = "INFO";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
}

/// <summary>Report-only swap feasibility result (target vs donor). No bytes are ever produced.</summary>
public sealed class FspSwapReport
{
    public FspScanResult TargetScan { get; init; } = new();
    public FspScanResult DonorScan { get; init; } = new();
    public List<FspComponentDiff> Components { get; init; } = new();
    public List<FspCheckLine> Checks { get; init; } = new();
    public List<string> Missing { get; init; } = new();
    public string? Profile { get; init; }
    /// <summary>PASS | REVIEW | BLOCKED.</summary>
    public string Verdict { get; init; } = "BLOCKED";
    public string Summary { get; init; } = "";
}

/// <summary>
/// Read-only Intel FSP scanner: finds FSP_INFO_HEADER ('FSPH') structures in a payload, resolves
/// component type (ComponentAttribute high nibble, falling back to API entry offsets), the UPD
/// config template, and (when no headers exist) the headerless FSP-class FFS modules
/// (A8499E65 SiInitPreMem / 299D6F8B SiInit). Never guesses a version it cannot read.
/// </summary>
public static class FspHeaderScanner
{
    public static readonly Guid SiInitPreMemGuid = new("A8499E65-A6F6-48B0-96DB-45C266030D83");
    public static readonly Guid SiInitGuid = new("299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9");

    private static readonly byte[] FsphSig = "FSPH"u8.ToArray();
    private static readonly byte[] FspeSig = "FSPE"u8.ToArray();

    /// <summary>
    /// Scans an unwrapped BIOS payload for FSP headers and (only when none exist) headerless
    /// FSP-class FFS modules. <paramref name="fileOffsetDelta"/> is the capsule header size so
    /// <see cref="FspHeaderInfo.FileOffset"/> = payload offset + delta.
    /// </summary>
    public static FspScanResult Scan(byte[] payload, int fileOffsetDelta = 0, FfWalker? walker = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var components = new List<FspHeaderInfo>();

        int start = 0;
        while (start + 0x48 <= payload.Length)
        {
            int idx = payload.AsSpan(start).IndexOf(FsphSig);
            if (idx < 0) break;
            int off = start + idx;
            start = off + 4;
            if (TryParseHeader(payload, off, fileOffsetDelta, out var info) && info != null)
                components.Add(info);
        }
        components.Sort((a, b) => a.PayloadOffset.CompareTo(b.PayloadOffset));

        var bare = components.Count == 0
            ? CollectBareModules(payload, walker, fileOffsetDelta)
            : new List<FspBareModule>();

        return new FspScanResult
        {
            PayloadSize = payload.Length,
            FileOffsetDelta = fileOffsetDelta,
            Components = components,
            BareModules = bare,
        };
    }

    /// <summary>
    /// Parses one FSP_INFO_HEADER at <paramref name="offset"/> in the payload. Validation is strict
    /// enough to reject accidental 'FSPH' strings (header length / spec / component / size / base).
    /// Accepts FSP 2.x headers of any length 0x40..0x100 (CFL/CML use 0x48, MTL/Z890 uses 0x58).
    /// </summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> payload, int offset, int fileOffsetDelta, out FspHeaderInfo? info)
    {
        info = null;
        if (offset < 0 || offset + 0x48 > payload.Length) return false;
        if (!payload.Slice(offset, 4).SequenceEqual(FsphSig)) return false;

        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x04, 4));
        if (headerLength < 0x40 || headerLength > 0x100 || (headerLength & 3) != 0) return false;
        if ((long)offset + headerLength > payload.Length) return false;

        byte spec = payload[offset + 0x0A];
        int specMajor = spec >> 4, specMinor = spec & 0xF;
        if (specMajor < 1 || specMajor > 4 || specMinor > 9) return false;

        byte headerRevision = payload[offset + 0x0B];
        uint imageRevision = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x0C, 4));
        string imageId = DecodeImageId(payload.Slice(offset + 0x10, 8));
        if (imageId.Length != 8) return false;

        uint imageSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x18, 4));
        uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x1C, 4));
        if (imageSize == 0 || imageSize > (uint)payload.Length) return false;
        if (imageBase < 0xFF000000u) return false;

        ushort imageAttribute = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + 0x20, 2));
        ushort componentAttribute = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + 0x22, 2));
        uint cfgRegionOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x24, 4));
        uint cfgRegionSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x28, 4));

        uint tempRamInit = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x30, 4));
        uint notifyPhase = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x38, 4));
        uint memoryInit = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x3C, 4));
        uint tempRamExit = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x40, 4));
        uint siliconInit = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 0x44, 4));

        // Component classification: ComponentAttribute bits 15:12 (1=T, 2=M, 3=S), else API entry offsets.
        string? component = null;
        string source = "";
        int compType = (componentAttribute >> 12) & 0xF;
        if (compType is 1 or 2 or 3)
        {
            component = compType switch { 1 => "FSP-T", 2 => "FSP-M", _ => "FSP-S" };
            source = "ComponentAttribute";
        }
        else if (tempRamInit != 0)
        {
            component = "FSP-T";
            source = "EntryOffsets";
        }
        else if (memoryInit != 0 || tempRamExit != 0)
        {
            component = "FSP-M";
            source = "EntryOffsets";
        }
        else if (siliconInit != 0 || notifyPhase != 0)
        {
            component = "FSP-S";
            source = "EntryOffsets";
        }
        if (component == null) return false;

        int imagePayloadOffset = offset - FspHeaderInfo.FspHeaderOffsetFromImageBase;

        // UPD config template: ImageBase + CfgRegionOffset resolves to the RAW FFS body inside the FSP FV.
        string cfgSignature = "";
        byte[] cfgBytes = Array.Empty<byte>();
        if (cfgRegionSize > 0 && cfgRegionOffset < (uint)payload.Length && imagePayloadOffset >= 0
            && (long)imagePayloadOffset + cfgRegionOffset + cfgRegionSize <= payload.Length)
        {
            int cfgStart = imagePayloadOffset + (int)cfgRegionOffset;
            cfgBytes = payload.Slice(cfgStart, (int)cfgRegionSize).ToArray();
            cfgSignature = DecodeTemplateSignature(cfgBytes);
        }

        // Packaging: FSP image base normally starts with a UEFI _FVH volume (FV-per-component style).
        string packaging = "Raw";
        string? fvNameGuid = null;
        if (imagePayloadOffset >= 0 && imagePayloadOffset + 0x38 <= payload.Length
            && payload.Slice(imagePayloadOffset + 0x28, 4).SequenceEqual("_FVH"u8))
        {
            packaging = "FspFv";
            int extOff = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(imagePayloadOffset + 0x34, 2));
            if (extOff != 0 && imagePayloadOffset + extOff + 16 <= payload.Length)
                fvNameGuid = UefiGuids.FormatGuid(payload, imagePayloadOffset + extOff);
        }

        bool hasFspe = offset + (int)headerLength + 4 <= payload.Length
                       && payload.Slice(offset + (int)headerLength, 4).SequenceEqual(FspeSig);

        info = new FspHeaderInfo
        {
            PayloadOffset = offset,
            FileOffset = fileOffsetDelta + offset,
            Component = component,
            ComponentSource = source,
            HeaderLength = headerLength,
            SpecVersionRaw = spec,
            HeaderRevision = headerRevision,
            ImageRevision = imageRevision,
            ImageId = imageId,
            ImageSize = imageSize,
            ImageBase = imageBase,
            ImageAttribute = imageAttribute,
            ComponentAttribute = componentAttribute,
            CfgRegionOffset = cfgRegionOffset,
            CfgRegionSize = cfgRegionSize,
            TempRamInitEntryOffset = tempRamInit,
            NotifyPhaseEntryOffset = notifyPhase,
            FspMemoryInitEntryOffset = memoryInit,
            TempRamExitEntryOffset = tempRamExit,
            FspSiliconInitEntryOffset = siliconInit,
            CfgTemplateSignature = cfgSignature,
            CfgTemplateBytes = cfgBytes,
            Packaging = packaging,
            FvNameGuid = fvNameGuid,
            HasFspe = hasFspe,
        };
        return true;
    }

    private static string DecodeImageId(ReadOnlySpan<byte> b)
    {
        var sb = new StringBuilder(8);
        foreach (byte c in b)
        {
            if (c == 0) break;
            if (c < 0x20 || c > 0x7E) return "";
            sb.Append((char)c);
        }
        return sb.ToString().TrimEnd();
    }

    private static string DecodeTemplateSignature(byte[] bytes)
    {
        int len = Math.Min(8, bytes.Length);
        var sb = new StringBuilder(len);
        for (int i = 0; i < len; i++)
        {
            byte c = bytes[i];
            if (c == 0) break;
            if (c < 0x20 || c > 0x7E) return "";
            sb.Append((char)c);
        }
        return sb.ToString().Trim();
    }

    // ================================================================ headerless fallback

    private static List<FspBareModule> CollectBareModules(byte[] payload, FfWalker? walker, int delta)
    {
        var found = new List<FspBareModule>();
        var seen = new HashSet<int>();

        void Add(FspBareModule m)
        {
            if (!seen.Add(m.PayloadOffset)) return;
            found.Add(m);
        }

        if (walker != null)
        {
            foreach (var vol in walker.Vols)
            {
                foreach (var f in vol.Files)
                {
                    if (f.ParsedGuid == SiInitPreMemGuid)
                        Add(MakeBare(SiInitPreMemGuid, "SiInitPreMem", "FSP-M class", f.Off, (int)Math.Min(f.Size, (uint)int.MaxValue), f, payload, delta));
                    else if (f.ParsedGuid == SiInitGuid)
                        Add(MakeBare(SiInitGuid, "SiInit", "FSP-S class", f.Off, (int)Math.Min(f.Size, (uint)int.MaxValue), f, payload, delta));
                }
            }
        }

        if (found.Count == 0)
        {
            // No walker (or no outer FV hit): raw GUID scan with FFS-header validation.
            foreach (var (guid, name, cls) in new[]
                     {
                         (SiInitPreMemGuid, "SiInitPreMem", "FSP-M class"),
                         (SiInitGuid, "SiInit", "FSP-S class"),
                     })
            {
                byte[] pattern = guid.ToByteArray();
                int start = 0;
                while (start < payload.Length)
                {
                    int idx = payload.AsSpan(start).IndexOf(pattern);
                    if (idx < 0) break;
                    int off = start + idx;
                    start = off + 1;
                    if (off + 24 > payload.Length) continue;
                    byte fileType = payload[off + 0x12];
                    uint size = (uint)(payload[off + 0x14] | (payload[off + 0x15] << 8) | (payload[off + 0x16] << 16));
                    if (fileType == 0 || fileType > 0x0F) continue;
                    if (size < 24 || (long)off + size > payload.Length) continue;
                    Add(new FspBareModule
                    {
                        Guid = guid.ToString("D").ToUpperInvariant(),
                        Name = name,
                        FspClass = cls,
                        PayloadOffset = off,
                        FileOffset = delta + off,
                        Size = (int)size,
                        Format = DetectPeFormatRaw(payload, off + 24, (int)Math.Min(size, 0x200)),
                    });
                }
            }
        }

        found.Sort((a, b) => a.PayloadOffset.CompareTo(b.PayloadOffset));
        return found;
    }

    private static FspBareModule MakeBare(Guid guid, string name, string cls, int off, int size,
        FfFile file, byte[] payload, int delta)
    {
        return new FspBareModule
        {
            Guid = guid.ToString("D").ToUpperInvariant(),
            Name = name,
            FspClass = cls,
            PayloadOffset = off,
            FileOffset = delta + off,
            Size = size,
            Format = DetectPeFormat(payload, file),
        };
    }

    private static string DetectPeFormat(byte[] payload, FfFile file)
    {
        var sec = file.Sections.FirstOrDefault(s => s.Type == 0x10);
        if (sec != null)
        {
            int start = sec.Off + Math.Max(sec.HdrSize, 4);
            string fmt = DetectPeFormatRaw(payload, start, (int)Math.Min(sec.Size, 0x200));
            if (fmt != "raw") return fmt;
        }
        return DetectPeFormatRaw(payload, file.Off + file.HdrSize, (int)Math.Min(file.Size, 0x200));
    }

    private static string DetectPeFormatRaw(byte[] payload, int off, int size)
    {
        if (off < 0 || off >= payload.Length) return "raw";
        int len = Math.Min(size, payload.Length - off);
        if (len >= 2 && payload[off] == (byte)'M' && payload[off + 1] == (byte)'Z') return "PE32";
        if (len >= 2 && payload[off] == (byte)'V' && payload[off + 1] == (byte)'Z') return "TE";
        int lim = Math.Min(len - 1, 0x80);
        for (int i = 0; i < lim; i++)
        {
            if (payload[off + i] == (byte)'M' && payload[off + i + 1] == (byte)'Z') return "PE32";
            if (payload[off + i] == (byte)'V' && payload[off + i + 1] == (byte)'Z') return "TE";
        }
        return "raw";
    }
}

/// <summary>Struct comparison + report-only swap feasibility helpers over <see cref="FspScanResult"/>.</summary>
public static class FspSwapAnalyzer
{
    private static readonly (string Name, string Letter)[] Order =
    [
        ("FSP-S", "S"),
        ("FSP-M", "M"),
        ("FSP-T", "T"),
    ];

    private static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Length of the fixed UPD header before the config body: FSP-S 0x20, FSP-M/FSP-T 0x40.</summary>
    public static int ConfigBodyStart(string component) => component switch
    {
        "FSP-S" => 0x20,
        "FSP-M" => 0x40,
        "FSP-T" => 0x40,
        _ => 0,
    };

    public static FspComponentDiff CompareComponent(string component, FspHeaderInfo? a, FspHeaderInfo? b)
    {
        bool both = a != null && b != null;
        int cfgDelta = both ? (int)b!.CfgRegionSize - (int)a!.CfgRegionSize : 0;
        int cfgDiff = 0, cfgCommon = 0;
        if (both)
        {
            int skip = Math.Min(ConfigBodyStart(component), Math.Min(a!.CfgTemplateBytes.Length, b!.CfgTemplateBytes.Length));
            cfgCommon = Math.Max(0, Math.Min(a.CfgTemplateBytes.Length, b.CfgTemplateBytes.Length) - skip);
            for (int i = 0; i < cfgCommon; i++)
                if (a.CfgTemplateBytes[skip + i] != b.CfgTemplateBytes[skip + i]) cfgDiff++;
        }

        bool? donorFileFits = both ? b!.FileLength <= a!.ImageSize : null;
        bool? donorFvFits = both ? b!.ImageSize <= a!.ImageSize : null;

        return new FspComponentDiff
        {
            Component = component,
            A = a,
            B = b,
            SpecChanged = both && a!.SpecVersionRaw != b!.SpecVersionRaw,
            HeaderRevisionChanged = both && a!.HeaderRevision != b!.HeaderRevision,
            ImageIdChanged = both && !string.Equals(a!.ImageId, b!.ImageId, StringComparison.Ordinal),
            ImageRevisionChanged = both && a!.ImageRevision != b!.ImageRevision,
            ImageSizeChanged = both && a!.ImageSize != b!.ImageSize,
            ImageBaseChanged = both && a!.ImageBase != b!.ImageBase,
            ImageAttributeChanged = both && a!.ImageAttribute != b!.ImageAttribute,
            CfgRegionChanged = both && (a!.CfgRegionOffset != b!.CfgRegionOffset || a.CfgRegionSize != b.CfgRegionSize),
            ApiEntriesChanged = both && (
                a!.TempRamInitEntryOffset != b!.TempRamInitEntryOffset
                || a.NotifyPhaseEntryOffset != b.NotifyPhaseEntryOffset
                || a.FspMemoryInitEntryOffset != b.FspMemoryInitEntryOffset
                || a.TempRamExitEntryOffset != b.TempRamExitEntryOffset
                || a.FspSiliconInitEntryOffset != b.FspSiliconInitEntryOffset),
            CfgTemplateSignatureChanged = both && !string.Equals(a!.CfgTemplateSignature, b!.CfgTemplateSignature, StringComparison.Ordinal),
            CfgSizeDelta = cfgDelta,
            CfgDiffBytes = cfgDiff,
            CfgDiffCommonBytes = cfgCommon,
            ImageSizeDelta = both ? (long)b!.ImageSize - a!.ImageSize : 0,
            FileLengthDelta = both ? b!.FileLength - a!.FileLength : 0,
            DonorFileFitsTargetFv = donorFileFits,
            DonorFvFitsTargetFv = donorFvFits,
        };
    }

    public static List<FspComponentDiff> CompareComponents(FspScanResult a, FspScanResult b)
    {
        var list = new List<FspComponentDiff>();
        foreach (var (name, _) in Order)
        {
            var ca = a.Components.FirstOrDefault(c => c.Component == name);
            var cb = b.Components.FirstOrDefault(c => c.Component == name);
            if (ca == null && cb == null) continue;
            list.Add(CompareComponent(name, ca, cb));
        }
        return list;
    }

    /// <summary>Compares two FSP scans (A = reference/target, B = other/donor) and builds delta lines.</summary>
    public static FspScanComparison Compare(FspScanResult a, FspScanResult b)
    {
        var comps = CompareComponents(a, b);
        var deltas = new List<string>();

        foreach (var d in comps)
        {
            if (!d.BothPresent)
            {
                deltas.Add(d.A != null
                    ? $"{d.Component}: only in A ({d.A.ImageId} {d.A.SpecLabel}, size 0x{d.A.ImageSize:X})"
                    : $"{d.Component}: only in B ({d.B!.ImageId} {d.B.SpecLabel}, size 0x{d.B.ImageSize:X})");
                continue;
            }
            if (!d.AnyDifference)
            {
                deltas.Add($"{d.Component}: identical header ({d.A!.ImageId} {d.A.SpecLabel}, size 0x{d.A.ImageSize:X}, base 0x{d.A.ImageBase:X8}, cfg +0x{d.A.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X})");
                continue;
            }

            var parts = new List<string>();
            if (d.SpecChanged) parts.Add($"spec {d.A!.SpecVersion}->{d.B!.SpecVersion}");
            if (d.HeaderRevisionChanged) parts.Add($"hrev {d.A!.HeaderRevision}->{d.B!.HeaderRevision}");
            if (d.ImageIdChanged) parts.Add($"id {d.A!.ImageId}->{d.B!.ImageId}");
            if (d.ImageRevisionChanged) parts.Add($"irev 0x{d.A!.ImageRevision:X8}->0x{d.B!.ImageRevision:X8}");
            if (d.ImageSizeChanged) parts.Add($"size 0x{d.A!.ImageSize:X}->0x{d.B!.ImageSize:X} ({N(d.A.ImageSize)}->{N(d.B!.ImageSize)} B)");
            if (d.ImageBaseChanged) parts.Add($"base 0x{d.A!.ImageBase:X8}->0x{d.B!.ImageBase:X8}");
            if (d.ImageAttributeChanged) parts.Add($"iattr 0x{d.A!.ImageAttribute:X4}->0x{d.B!.ImageAttribute:X4}");
            if (d.CfgRegionChanged || d.CfgSizeDelta != 0)
                parts.Add($"cfg +0x{d.A!.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X}->+0x{d.B!.CfgRegionOffset:X}/0x{d.B.CfgRegionSize:X} ({(d.CfgSizeDelta >= 0 ? "+" : "")}{d.CfgSizeDelta} B)");
            if (d.CfgTemplateSignatureChanged || d.CfgDiffBytes > 0)
                parts.Add($"UPD {Show(d.A!.CfgTemplateSignature)}->{Show(d.B!.CfgTemplateSignature)}: {d.CfgDiffBytes}/{d.CfgDiffCommonBytes} config bytes differ");
            if (d.ApiEntriesChanged) parts.Add($"API {d.A!.ApiEntryCount}->{d.B!.ApiEntryCount}");
            deltas.Add($"{d.Component}: " + string.Join("; ", parts));
        }

        int compared = comps.Count(c => c.BothPresent);
        int specChanged = comps.Count(c => c.BothPresent && (c.SpecChanged || c.HeaderRevisionChanged));
        int cfgChanged = comps.Count(c => c.BothPresent && (c.CfgTemplateSignatureChanged || c.CfgDiffBytes > 0 || c.CfgRegionChanged));
        var missingA = comps.Where(c => c.A == null && c.B != null).Select(c => c.Component).ToList();
        var missingB = comps.Where(c => c.A != null && c.B == null).Select(c => c.Component).ToList();

        string summary = $"FSP compare: {compared} component(s) compared; {specChanged} spec/header change(s); {cfgChanged} UPD/cfg change(s)"
                         + (missingB.Count > 0 ? $"; missing in B: {string.Join(",", missingB)}" : "")
                         + (missingA.Count > 0 ? $"; missing in A: {string.Join(",", missingA)}" : "");

        return new FspScanComparison
        {
            A = a,
            B = b,
            Components = comps,
            Deltas = deltas,
            Summary = summary,
        };
    }

    private static string Show(string s) => string.IsNullOrEmpty(s) ? "(none)" : s;

    // ================================================================ check-swap

    public static FspSwapReport AnalyzeSwap(FspScanResult target, FspScanResult donor)
    {
        var comps = CompareComponents(target, donor);
        var checks = new List<FspCheckLine>();
        var missing = new List<string>();

        void Check(string sev, string name, string detail) =>
            checks.Add(new FspCheckLine { Severity = sev, Name = name, Detail = detail });

        // 1. Header availability (a headerless target has no version handle at all).
        if (!target.HasHeaders)
        {
            string detail = target.BareModules.Count > 0
                ? $"target is headerless (no FSPH; {target.BareModules[0].Name} {target.BareModules[0].Size:N0} B present - version unknown)"
                : "target has no FSPH headers and no FSP-class modules";
            Check("BLOCKED", "target FSP headers", detail + " - swap not plannable without a version handle");
            missing.Add("target FSPH headers: headerless FSP (version/spec/base/UPD unknown)");
        }
        if (!donor.HasHeaders)
        {
            string detail = donor.BareModules.Count > 0
                ? $"donor is headerless (no FSPH; {donor.BareModules[0].Name} {donor.BareModules[0].Size:N0} B present - version unknown)"
                : "donor has no FSPH headers and no FSP-class modules";
            Check("BLOCKED", "donor FSP headers", detail + " - cannot verify donor version/spec/base/UPD");
            missing.Add("donor FSPH headers: headerless FSP (version/spec/base/UPD unknown)");
        }
        if (!target.HasHeaders || !donor.HasHeaders)
        {
            string verdict0 = "BLOCKED";
            string summary0 = $"FSP swap feasibility (report-only): {verdict0} - target {target.SetLabel}, donor {donor.SetLabel}; headerless side cannot be version-checked; no bytes written.";
            return new FspSwapReport
            {
                TargetScan = target,
                DonorScan = donor,
                Components = comps,
                Checks = checks,
                Missing = missing,
                Verdict = verdict0,
                Summary = summary0,
            };
        }

        // 2. Component presence.
        foreach (var (name, _) in Order)
        {
            var t = target.Components.FirstOrDefault(c => c.Component == name);
            var d = donor.Components.FirstOrDefault(c => c.Component == name);
            if (t != null && d == null)
            {
                if (name == "FSP-T")
                {
                    Check("WARN", $"component {name}", "donor has no FSP-T - target FSP-T stays (the demonstrated cml-on-300s14 swap does not replace FSP-T)");
                    missing.Add("donor FSP-T (target FSP-T may be kept; no FSP-T translation needed)");
                }
                else
                {
                    Check("BLOCKED", $"component {name}", $"donor has no {name} component (target has {t.ImageId} {t.SpecLabel})");
                    missing.Add($"donor {name} component");
                }
            }
            else if (t == null && d != null)
            {
                Check("WARN", $"component {name}", $"target has no {name} component (donor provides {d.ImageId} {d.SpecLabel}) - donor component unused");
            }
        }

        // 3. Per-component spec / UPD / ImageBase / fit checks.
        foreach (var diff in comps)
        {
            if (!diff.BothPresent) continue;
            var t = diff.A!;
            var d = diff.B!;
            string name = diff.Component;

            // spec + header revision
            if (!diff.SpecChanged && !diff.HeaderRevisionChanged)
            {
                Check("PASS", $"spec/header {name}", $"both {t.SpecVersion}/hrev{t.HeaderRevision} ({t.ImageId})");
            }
            else
            {
                double delta = (d.SpecVersionRaw >> 4) * 10 + (d.SpecVersionRaw & 0xF)
                               - ((t.SpecVersionRaw >> 4) * 10 + (t.SpecVersionRaw & 0xF));
                if (delta < 0)
                    Check("WARN", $"spec/header {name}", $"spec {t.SpecVersion}->{d.SpecVersion}, hrev {t.HeaderRevision}->{d.HeaderRevision}: donor is older (downgrade)");
                else if (delta <= 1)
                    Check("PASS", $"spec/header {name}", $"spec {t.SpecVersion}->{d.SpecVersion}, hrev {t.HeaderRevision}->{d.HeaderRevision}: bridgeable with proxy headers + UPD template");
                else
                    Check("WARN", $"spec/header {name}", $"spec {t.SpecVersion}->{d.SpecVersion}, hrev {t.HeaderRevision}->{d.HeaderRevision}: large spec step - not bridgeable by a UPD template alone");
            }

            // UPD / config template
            if (diff.CfgSizeDelta == 0 && diff.CfgDiffBytes == 0 && !diff.CfgTemplateSignatureChanged && !diff.CfgRegionChanged)
            {
                Check("PASS", $"UPD template {name}", $"identical ({Show(d.CfgTemplateSignature)}, {d.CfgRegionSize:N0} B)");
            }
            else
            {
                Check("WARN", $"UPD template {name}",
                    $"cfg {t.CfgRegionSize:N0} B -> {d.CfgRegionSize:N0} B ({(diff.CfgSizeDelta >= 0 ? "+" : "")}{diff.CfgSizeDelta} B); {diff.CfgDiffBytes}/{diff.CfgDiffCommonBytes} config bytes differ ({Show(t.CfgTemplateSignature)}->{Show(d.CfgTemplateSignature)}) - field-by-field UPD translator required");
                missing.Add($"{name} UPD translation table ({Show(t.CfgTemplateSignature)} -> {Show(d.CfgTemplateSignature)}, {diff.CfgDiffBytes} differing config bytes)");
            }

            // ImageBase
            if (!diff.ImageBaseChanged)
            {
                Check("PASS", $"ImageBase {name}", $"same 0x{t.ImageBase:X8}");
            }
            else
            {
                Check("WARN", $"ImageBase {name}", $"0x{t.ImageBase:X8} -> 0x{d.ImageBase:X8} - relocate FSP to its native ImageBase and patch hard-coded pointers");
                missing.Add($"{name} relocation handling for ImageBase 0x{t.ImageBase:X8} -> 0x{d.ImageBase:X8}");
            }

            // fit: donor file length vs target FSP FV (ImageSize)
            if (d.FileLength > t.ImageSize)
            {
                Check("BLOCKED", $"fit {name}", $"donor {name} file length {N(d.FileLength)} B > target FV {N(t.ImageSize)} B - does not fit");
                missing.Add($"space: donor {name} file {N(d.FileLength)} B > target FV {N(t.ImageSize)} B");
            }
            else if (d.ImageSize > t.ImageSize)
            {
                Check("WARN", $"fit {name}", $"donor {name} file {N(d.FileLength)} B fits target FV {N(t.ImageSize)} B, but donor FV ImageSize {N(d.ImageSize)} B > target FV - requires relocation/reclaim");
                missing.Add($"{name} relocation/reclaim: donor FV {N(d.ImageSize)} B > target FV {N(t.ImageSize)} B (file itself fits)");
            }
            else
            {
                Check("PASS", $"fit {name}", $"donor file {N(d.FileLength)} B <= target FV {N(t.ImageSize)} B (donor FV {N(d.ImageSize)} B <= target FV)");
            }
        }

        // 4. Profile match.
        string? profile = DetectProfile(target, donor, out string profileNote);
        if (profile != null)
            Check("PROFILE", "profile", $"{profile} - demonstrated pair (manual per-board mod; this tool is report-only and never synthesises FSP/shim bytes)");
        else
            Check("WARN", "profile", profileNote);

        // 5. Always-manual gaps + recovery note.
        missing.Add("FSP translation shim + proxy headers (vendor-specific RE; never synthesised by this tool)");
        missing.Add("ASUS rules block / HOB data-block conversion / boot-volume CPUID branches (per-board; not derivable from FSP headers)");
        missing.Add("PCH node, ME generation and target CPUID microcode must be confirmed separately (research/cml-fsp-swap-viability.md section 4)");
        if (profile == null) missing.Add("verified swap profile for this exact target/donor pair");
        Check("INFO", "recovery", "CAP signature invalid after edits: flash via USB Flashback or SPI programmer; FV/FFS checksums must be rebuilt");

        bool blocked = checks.Any(c => c.Severity == "BLOCKED");
        bool warned = checks.Any(c => c.Severity == "WARN");
        string verdict = blocked ? "BLOCKED" : warned ? "REVIEW" : "PASS";
        int nWarn = checks.Count(c => c.Severity == "WARN");
        int nBlock = checks.Count(c => c.Severity == "BLOCKED");
        string summary = $"FSP swap feasibility (report-only): {verdict} - target {target.SetLabel}, donor {donor.SetLabel}"
                         + (profile != null ? $", profile {profile}" : ", no verified profile")
                         + $"; {nWarn} warning(s), {nBlock} blocking; no bytes written.";

        return new FspSwapReport
        {
            TargetScan = target,
            DonorScan = donor,
            Components = comps,
            Checks = checks,
            Missing = missing,
            Profile = profile,
            Verdict = verdict,
            Summary = summary,
        };
    }

    private static string? DetectProfile(FspScanResult target, FspScanResult donor, out string note)
    {
        var tS = target.Components.FirstOrDefault(c => c.Component == "FSP-S");
        var tM = target.Components.FirstOrDefault(c => c.Component == "FSP-M");
        var dS = donor.Components.FirstOrDefault(c => c.Component == "FSP-S");
        var dM = donor.Components.FirstOrDefault(c => c.Component == "FSP-M");

        bool targetCfl = tS != null && string.Equals(tS.ImageId, "$CFLFSP$", StringComparison.Ordinal)
                         && tS.SpecVersionRaw == 0x20 && tM != null && string.Equals(tM.ImageId, "$CFLFSP$", StringComparison.Ordinal);
        bool donorCml = dS != null && string.Equals(dS.ImageId, "$CMLFSP$", StringComparison.Ordinal)
                        && dM != null && string.Equals(dM.ImageId, "$CMLFSP$", StringComparison.Ordinal);

        if (targetCfl && donorCml)
        {
            bool pinnedBuild = dS!.ImageRevision == 0x09033050u && dM!.ImageRevision == 0x09033050u;
            if (pinnedBuild)
            {
                note = "cml-on-300s14";
                return "cml-on-300s14";
            }
            note = $"Comet Lake FSP donor build irev 0x{dS.ImageRevision:X8} differs from the pinned cml-on-300s14 profile build 0x09033050 - donor build variance is as large as the generation delta; pin the donor build before attempting a swap";
            return null;
        }
        note = "no verified FSP-swap profile for this pair - manual modding only (see research/cml-fsp-swap-viability.md section 3)";
        return null;
    }
}
