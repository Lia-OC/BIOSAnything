using System.Security.Cryptography;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// A decoded blob (DMI pool, ACPI table stream, ...) located inside the image, together with the
/// patch target coordinates needed to rewrite it:
/// <list type="bullet">
///   <item><see cref="SectionOffset"/> &gt;= 0 — the blob is the decoded payload of the compressed /
///   GUID_DEFINED section at this ROM offset; patch offsets are relative to <see cref="Blob"/> and the
///   enclosing section is rebuilt (recompressed) by <c>FfRebuilder</c> phase 3.</item>
///   <item><see cref="SectionOffset"/> &lt; 0 — the blob is raw ROM data at <see cref="BaseOffset"/>;
///   patch offsets are absolute ROM offsets (<c>BaseOffset + offsetInBlob</c>).</item>
/// </list>
/// </summary>
internal sealed class ImageBlobLocation
{
    public required byte[] Blob { get; init; }
    public int SectionOffset { get; init; } = -1;
    public int BaseOffset { get; init; }
    public bool IsCompressed { get; init; }
    public required string Description { get; init; }

    /// <summary>
    /// Translates an offset inside <see cref="Blob"/> into a <c>PatchOperation</c> offset: relative to the
    /// decoded section payload when the blob starts at 0 of that payload, or offset inside the host buffer
    /// for nested/raw layouts (<see cref="BaseOffset"/> carries the blob start inside the patch buffer).
    /// </summary>
    public int PatchOffsetFor(int offsetInBlob) => BaseOffset + offsetInBlob;
}

/// <summary>A scannable buffer (raw payload or decoded compressed section) with its patch coordinates.</summary>
internal sealed class ScannableBuffer
{
    public required string Source { get; init; }
    public required byte[] Buffer { get; init; }
    /// <summary>ROM offset of the compressed section whose decoded payload is <see cref="Buffer"/>, or -1 for the raw ROM.</summary>
    public int SectionOffset { get; init; } = -1;
    /// <summary>ROM offset of <see cref="Buffer"/> when <see cref="SectionOffset"/> &lt; 0 (0 for the raw ROM payload).</summary>
    public int BaseOffset { get; init; }
    public bool IsRaw => SectionOffset < 0;
    public int PatchOffsetFor(int offsetInBuffer) => SectionOffset >= 0 ? offsetInBuffer : BaseOffset + offsetInBuffer;
}

/// <summary>
/// Shared discovery helpers for the NextMods recipe wave (AMI DMI blob, ACPI table buffers, file-path
/// parameters, ASCII string counting). Kept in a new file so parallel waves never edit the same source.
/// </summary>
internal static class NextModsHelpers
{
    /// <summary>Sentinel default for free-text / file-path parameters that mean "not supplied".</summary>
    public const string NoneValue = "(none)";
    /// <summary>Sentinel default for string-edit parameters that mean "leave this field alone".</summary>
    public const string UnchangedValue = "(unchanged)";

    /// <summary>AMI Aptio IV/V DMI/SMBIOS pool FFS file GUID (GUID_DEFINED [AMI-LZMA] payload on Z170/Z87-A/Z97).</summary>
    public static readonly Guid AmiDmiBlobGuid = new("DAF4BF89-CE71-4917-B522-C89D32FBC59F");

    public static CodecRegistry CodecsOf(IFirmwareImage image) =>
        (image as UefiFirmwareImage)?.Codecs ?? CodecRegistry.Default;

    public static FfWalker WalkerOf(IFirmwareImage image)
    {
        if (image is UefiFirmwareImage uefi) return uefi.Walker;
        var w = new FfWalker(image.RawBytes, CodecsOf(image), eagerDecode: false);
        w.ScanImage();
        return w;
    }

    public static bool IsUnset(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || value.Trim().Equals(NoneValue, StringComparison.OrdinalIgnoreCase)
        || value.Trim().Equals(UnchangedValue, StringComparison.OrdinalIgnoreCase)
        || value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    public static bool IsAsciiPrintable(string s)
    {
        foreach (char c in s)
            if (c < 0x20 || c > 0x7E) return false;
        return true;
    }

    /// <summary>
    /// Resolves a file-based payload parameter (the contract has no File parameter kind yet — G1):
    /// <c>--param Key=&lt;path&gt;</c> reads the file, otherwise falls back to a byte[] property the caller
    /// may have set directly (tests / App). Returns true with bytes == null when nothing was supplied.
    /// </summary>
    public static bool TryResolveBytesPayload(
        IReadOnlyDictionary<string, string>? parameters,
        string key,
        byte[]? fallbackBytes,
        out byte[]? bytes,
        out string? error)
    {
        bytes = null;
        error = null;
        string raw = RecipeSetupHelpers.GetParam(parameters, key, NoneValue);
        if (!IsUnset(raw))
        {
            string path = raw.Trim().Trim('"');
            if (!File.Exists(path))
            {
                error = $"{key} file not found: '{path}' (supply a path to an existing file)";
                return false;
            }
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                error = $"cannot read {key} file '{path}': {ex.Message}";
                return false;
            }
            if (bytes.Length == 0)
            {
                error = $"{key} file '{path}' is empty";
                bytes = null;
                return false;
            }
            return true;
        }
        if (fallbackBytes is { Length: > 0 })
        {
            bytes = fallbackBytes;
            return true;
        }
        return true;
    }

    public static string ContentKey(byte[] buffer)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer, hash);
        return $"{buffer.Length}:{Convert.ToHexString(hash)}";
    }

    // ---------------------------------------------------------------- DMI blob

    /// <summary>True when <paramref name="blob"/> contains a parseable SMBIOS structure stream (Type 0 first).</summary>
    public static bool LooksLikeDmiBlob(byte[] blob) => ParseDmiStructures(blob, out _).Count >= 3;

    /// <summary>
    /// Parses the SMBIOS structure stream inside an AMI DMI pool blob. The AMI DMI blob wraps the
    /// structure table in a proprietary header (Z170: <c>4D 18 00 18 …</c>, first Type 0 structure at
    /// offset 0x14), so the stream start is probed (0..64) instead of assuming offset 0 — the anchored
    /// SMBIOS parser (<c>tables dmi</c>) only looks for _SM_/_SM3_ entry points and returns 0 structures.
    /// </summary>
    public static List<SmbiosStructure> ParseDmiStructures(byte[] blob, out int streamStart)
    {
        streamStart = -1;
        if (blob.Length < 16) return [];
        int maxProbe = Math.Min(64, blob.Length - 4);
        for (int start = 0; start <= maxProbe; start++)
        {
            if (blob[start] != 0) continue; // Type 0 (BIOS Information) is always first
            int fmtLen = blob[start + 1];
            if (fmtLen < 0x12 || fmtLen > 0x40) continue;
            List<SmbiosStructure> parsed;
            try { parsed = SmbiosDmiParser.ParseStructureStream(blob, start, blob.Length - start); }
            catch { continue; }
            if (parsed.Count >= 3 && parsed[0].Type == 0 && parsed.Any(s => s.Strings.Count > 0))
            {
                streamStart = start;
                return parsed;
            }
        }
        return [];
    }

    /// <summary>
    /// Finds the AMI DMI/SMBIOS blob FFS file (GUID DAF4BF89-CE71-4917-B522-C89D32FBC59F) and returns its
    /// decoded payload plus the coordinates to patch it (compressed section rebuild or raw ROM overwrite).
    /// Supports the verified Aptio IV/V layout (outer FV FFS file → GUID_DEFINED/COMPRESSION section) and
    /// a raw/uncompressed FFS fallback; returns null when no DMI blob is present.
    /// </summary>
    public static ImageBlobLocation? FindAmiDmiBlob(IFirmwareImage image)
    {
        var walker = WalkerOf(image);

        // 1) Outer FFS files (depth 0): the normal Aptio IV/V layout.
        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                if (f.ParsedGuid != AmiDmiBlobGuid) continue;
                var loc = TryTakeDmiBlob(image, walker, f, host: image.RawBytes, hostIsRom: true, outerSec: -1);
                if (loc != null) return loc;
            }
        }

        // 2) Files inside a decoded inner FV (depth 1).
        foreach (var nf in walker.EnumerateNestedFiles(decodeOnly: f => f.ParsedGuid == AmiDmiBlobGuid, maxDepth: 2))
        {
            if (nf.File.ParsedGuid != AmiDmiBlobGuid || nf.Depth == 0 || nf.Depth > 1) continue;
            var loc = TryTakeDmiBlob(image, walker, nf.File, host: nf.HostBuffer, hostIsRom: false, outerSec: nf.OuterSectionOffset);
            if (loc != null) return loc;
        }
        return null;
    }

    private static ImageBlobLocation? TryTakeDmiBlob(
        IFirmwareImage image, FfWalker walker, FfFile file, byte[] host, bool hostIsRom, int outerSec)
    {
        foreach (var s in file.Sections)
        {
            bool compressed = s.Type is 0x01 or 0x02 && (s.Codec != null || s.CodecId != CodecId.None || s.UncompressedLen > 0);
            if (compressed)
            {
                if (!hostIsRom) continue; // 2-level recompress (nested compressed section) not supported
                byte[]? dec = walker.EnsureDecoded(s);
                if (dec is not { Length: >= 32 } || !LooksLikeDmiBlob(dec)) continue;
                return new ImageBlobLocation
                {
                    Blob = dec,
                    SectionOffset = s.Off,
                    BaseOffset = 0,
                    IsCompressed = true,
                    Description = $"FFS {file.Guid} @0x{file.Off:X8} sec 0x{s.Off:X8} ({UefiGuids.SectionTypeName(s.Type)} [{s.Codec ?? s.CodecId.ToString()}])",
                };
            }

            // Uncompressed section (RAW / FREEFORM) inside the host buffer.
            int bodyOff = s.Off + (s.HdrSize > 0 ? s.HdrSize : 4);
            int bodyLen = (int)s.Size - (s.HdrSize > 0 ? s.HdrSize : 4);
            if (bodyOff < 0 || bodyLen < 32 || bodyOff + bodyLen > host.Length) continue;
            byte[] body = host.AsSpan(bodyOff, bodyLen).ToArray();
            if (!LooksLikeDmiBlob(body)) continue;
            if (hostIsRom)
                return new ImageBlobLocation
                {
                    Blob = body,
                    SectionOffset = -1,
                    BaseOffset = bodyOff,
                    IsCompressed = false,
                    Description = $"FFS {file.Guid} @0x{file.Off:X8} raw sec 0x{s.Off:X8} ({UefiGuids.SectionTypeName(s.Type)})",
                };
            return new ImageBlobLocation
            {
                Blob = body,
                SectionOffset = outerSec,
                BaseOffset = bodyOff,
                IsCompressed = true,
                Description = $"nested FFS {file.Guid} in host sec 0x{outerSec:X8}",
            };
        }

        // Sectionless RAW/FREEFORM file payload.
        if (file.Sections.Count == 0 && file.FileType is 0x01 or 0x02)
        {
            int bodyOff = file.Off + file.HdrSize;
            int bodyLen = (int)file.Size - file.HdrSize;
            if (bodyOff < 0 || bodyLen < 32 || bodyOff + bodyLen > host.Length) return null;
            byte[] body = host.AsSpan(bodyOff, bodyLen).ToArray();
            if (!LooksLikeDmiBlob(body)) return null;
            return new ImageBlobLocation
            {
                Blob = body,
                SectionOffset = hostIsRom ? -1 : outerSec,
                BaseOffset = bodyOff,
                IsCompressed = !hostIsRom,
                Description = $"FFS {file.Guid} @0x{file.Off:X8} ({UefiGuids.FileTypeName(file.FileType)} file)",
            };
        }
        return null;
    }

    // ---------------------------------------------------------------- scannable buffers (ACPI / ROM)

    /// <summary>
    /// Collects candidate scan buffers in the same order as the CLI <c>tables</c> command: the raw ROM
    /// payload first, then the decoded payload of every compressed / GUID_DEFINED section in tree order
    /// (deduplicated by content hash). </summary>
    public static List<ScannableBuffer> CollectScannableBuffers(IFirmwareImage image)
    {
        var list = new List<ScannableBuffer>
        {
            new() { Source = "RAW", Buffer = image.RawBytes, SectionOffset = -1, BaseOffset = 0 },
        };
        var seen = new HashSet<string> { ContentKey(image.RawBytes) };
        var walker = WalkerOf(image);
        foreach (var v in walker.Vols)
        {
            foreach (var f in v.Files)
            {
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02)) continue;
                    if (s.Codec == null && s.CodecId == CodecId.None && s.UncompressedLen == 0) continue;
                    byte[]? dec = walker.EnsureDecoded(s);
                    if (dec is not { Length: >= 36 }) continue;
                    if (!seen.Add(ContentKey(dec))) continue;
                    list.Add(new ScannableBuffer
                    {
                        Source = $"{UefiGuids.SectionTypeName(s.Type)} [{s.Codec ?? s.CodecId.ToString()}] (sec 0x{s.Off:X8})",
                        Buffer = dec,
                        SectionOffset = s.Off,
                        BaseOffset = 0,
                    });
                }
            }
        }
        return list;
    }

    /// <summary>Counts non-overlapping ASCII occurrences of <paramref name="needle"/> in <paramref name="haystack"/>.</summary>
    public static int CountAscii(ReadOnlySpan<byte> haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        byte[] pat = Encoding.ASCII.GetBytes(needle);
        int count = 0, pos = 0;
        while (pos <= haystack.Length - pat.Length)
        {
            int idx = haystack.Slice(pos).IndexOf(pat);
            if (idx < 0) break;
            count++;
            pos += idx + pat.Length;
        }
        return count;
    }
}
