using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Patching;

namespace BiosStudio.Core.Common;

/// <summary>
/// Search interpretation mode for <see cref="GlobalRomSearcher"/>.
/// </summary>
public enum RomSearchMode
{
    /// <summary>
    /// Automatically chooses Hex when the query looks like a hex byte pattern (e.g. <c>0x4883EC</c> or <c>48 83 EC ..</c>),
    /// otherwise searches both ASCII and UTF-16LE (case-insensitive).
    /// </summary>
    Auto = 0,

    /// <summary>Case-insensitive ASCII substring search.</summary>
    Ascii = 1,

    /// <summary>Case-insensitive UTF-16LE substring search (common for UEFI DXE/HII strings).</summary>
    Utf16Le = 2,

    /// <summary>Byte pattern search with nibble wildcard support (<c>.</c> or <c>?</c>).</summary>
    Hex = 3,
}

/// <summary>
/// Single match returned by <see cref="GlobalRomSearcher.Search"/>.
/// </summary>
public sealed record RomSearchHit(
    string NodeId,
    string NodeName,
    string ContainerLabel,
    long SectionRomOffset,
    int PayloadOffset,
    string MatchKind,
    string Preview);

/// <summary>
/// Global cross-module ROM search engine that walks all firmware tree nodes (reading decompressed
/// payloads for UEFI FFS sections, Legacy modules/sub-modules, Option ROMs, ACPI, SMBIOS, and raw data)
/// and locates ASCII, UTF-16LE, or nibble-wildcard Hex matches with printable context snippets.
/// </summary>
public static class GlobalRomSearcher
{
    /// <summary>
    /// Searches <paramref name="image"/> across all tree nodes (decompressed where supported) for <paramref name="query"/>.
    /// </summary>
    public static List<RomSearchHit> Search(
        IFirmwareImage image,
        string query,
        RomSearchMode mode = RomSearchMode.Auto,
        int maxHits = 200)
    {
        var results = new List<RomSearchHit>();
        if (image == null || string.IsNullOrWhiteSpace(query) || maxHits <= 0)
            return results;

        string trimmed = query.Trim();
        RomSearchMode effectiveMode = mode;
        bool searchAscii = false;
        bool searchUtf16 = false;
        bool searchHex = false;

        byte[] hexBytes = Array.Empty<byte>();
        byte[] hexMask = Array.Empty<byte>();

        if (effectiveMode == RomSearchMode.Auto)
        {
            if (LooksLikeHexQuery(trimmed) && TryNormalizeAndParseHex(trimmed, out hexBytes, out hexMask))
            {
                searchHex = true;
            }
            else
            {
                searchAscii = true;
                searchUtf16 = true;
            }
        }
        else if (effectiveMode == RomSearchMode.Hex)
        {
            if (!TryNormalizeAndParseHex(trimmed, out hexBytes, out hexMask) || hexBytes.Length == 0)
                return results;
            searchHex = true;
        }
        else if (effectiveMode == RomSearchMode.Ascii)
        {
            searchAscii = true;
        }
        else if (effectiveMode == RomSearchMode.Utf16Le)
        {
            searchUtf16 = true;
        }

        byte[] asciiLower = searchAscii ? BuildLowerAsciiBytes(trimmed) : Array.Empty<byte>();
        byte[] utf16Lower = searchUtf16 ? BuildLowerUtf16LeBytes(trimmed) : Array.Empty<byte>();

        if (searchAscii && asciiLower.Length == 0) searchAscii = false;
        if (searchUtf16 && utf16Lower.Length == 0) searchUtf16 = false;
        if (!searchAscii && !searchUtf16 && !searchHex)
            return results;

        var seen = new HashSet<(string NodeId, int PayloadOffset)>();
        bool scannedAnyNode = false;

        WalkAndSearch(
            image,
            image.RootNode,
            containerPath: null,
            searchAscii,
            asciiLower,
            searchUtf16,
            utf16Lower,
            searchHex,
            hexBytes,
            hexMask,
            maxHits,
            seen,
            results,
            ref scannedAnyNode);

        // Raw fallback if the tree had no scannable leaf nodes at all
        if (!scannedAnyNode && results.Count < maxHits && image.RawBytes.Length > 0)
        {
            ScanBuffer(
                image.RawBytes,
                nodeId: image.RootNode.Id,
                nodeName: image.RootNode.Name,
                containerLabel: "Raw ROM",
                sectionRomOffset: 0,
                searchAscii,
                asciiLower,
                searchUtf16,
                utf16Lower,
                searchHex,
                hexBytes,
                hexMask,
                maxHits,
                seen,
                results);
        }

        return results;
    }

    private static void WalkAndSearch(
        IFirmwareImage image,
        FirmwareNode node,
        string? containerPath,
        bool searchAscii,
        byte[] asciiLower,
        bool searchUtf16,
        byte[] utf16Lower,
        bool searchHex,
        byte[] hexBytes,
        byte[] hexMask,
        int maxHits,
        HashSet<(string NodeId, int PayloadOffset)> seen,
        List<RomSearchHit> results,
        ref bool scannedAnyNode)
    {
        if (results.Count >= maxHits)
            return;

        if (node.Kind == FirmwareNodeKind.FreeSpace)
            return;

        string? nextContainer = BuildContainerSegment(node, containerPath);

        if (node.Children.Count > 0)
        {
            int scannedBefore = results.Count;
            bool childScanned = false;
            foreach (var child in node.Children)
            {
                if (results.Count >= maxHits)
                    break;
                WalkAndSearch(
                    image,
                    child,
                    nextContainer,
                    searchAscii,
                    asciiLower,
                    searchUtf16,
                    utf16Lower,
                    searchHex,
                    hexBytes,
                    hexMask,
                    maxHits,
                    seen,
                    results,
                    ref childScanned);
            }

            if (childScanned)
            {
                scannedAnyNode = true;
                return;
            }

            // If this node is a payload-bearing container whose children yielded no scannable payloads,
            // fall through and scan its own payload directly.
            if (!IsPayloadNodeKind(node.Kind) || results.Count > scannedBefore)
                return;
        }

        if (!IsScannableLeaf(node))
            return;

        byte[]? payload = TryReadPayload(image, node);
        if (payload == null || payload.Length == 0)
            return;

        scannedAnyNode = true;
        string nodeName = FormatNodeDisplayName(node);
        string containerLabel = string.IsNullOrEmpty(containerPath) ? image.Family.ToString() : containerPath;

        ScanBuffer(
            payload,
            node.Id,
            nodeName,
            containerLabel,
            node.Offset,
            searchAscii,
            asciiLower,
            searchUtf16,
            utf16Lower,
            searchHex,
            hexBytes,
            hexMask,
            maxHits,
            seen,
            results);
    }

    private static bool IsPayloadNodeKind(FirmwareNodeKind kind) => kind is
        FirmwareNodeKind.FfsSection or
        FirmwareNodeKind.LegacyModule or
        FirmwareNodeKind.LegacySubModule or
        FirmwareNodeKind.OptionRom or
        FirmwareNodeKind.AcpiTable or
        FirmwareNodeKind.SmbiosTable or
        FirmwareNodeKind.MicrocodeBank or
        FirmwareNodeKind.NvramStore or
        FirmwareNodeKind.RawData;

    private static bool IsScannableLeaf(FirmwareNode node) =>
        IsPayloadNodeKind(node.Kind) ||
        (node.Children.Count == 0 && node.Kind is not FirmwareNodeKind.FreeSpace and not FirmwareNodeKind.Root);

    private static byte[]? TryReadPayload(IFirmwareImage image, FirmwareNode node)
    {
        if (node.DecodedPayload != null && node.DecodedPayload.Length > 0)
            return node.DecodedPayload;

        // If this node sits inside a decompressed ancestor container (e.g., an inner FV inside an LZMA/Tiano section),
        // its Offset/Length are coordinates inside that ancestor's DecodedPayload buffer rather than image.RawBytes.
        byte[]? ancestorDecoded = FindNearestAncestorDecodedPayload(node);
        if (ancestorDecoded != null)
        {
            int hdr = Math.Max(0, node.HeaderLength);
            int bodyOff = node.Offset + hdr;
            int bodyLen = node.Length - hdr;
            if (bodyOff >= 0 && bodyLen > 0 && bodyOff + bodyLen <= ancestorDecoded.Length)
                return ancestorDecoded.AsSpan(bodyOff, bodyLen).ToArray();

            if (node.Offset >= 0 && node.Length > 0 && node.Offset + node.Length <= ancestorDecoded.Length)
                return ancestorDecoded.AsSpan(node.Offset, node.Length).ToArray();
        }

        try
        {
            byte[]? decoded = image.ReadNodePayload(node, decompressed: true);
            if (decoded != null && decoded.Length > 0)
                return decoded;
        }
        catch
        {
            // Fall back to raw slice below
        }

        try
        {
            byte[]? raw = image.ReadNodePayload(node, decompressed: false);
            if (raw != null && raw.Length > 0)
                return raw;
        }
        catch
        {
            // Fall back to direct ROM slice below
        }

        if (node.Offset >= 0 && node.Length > 0 && (long)node.Offset + node.Length <= image.RawBytes.Length)
            return image.RawBytes.AsSpan(node.Offset, node.Length).ToArray();

        return null;
    }

    private static byte[]? FindNearestAncestorDecodedPayload(FirmwareNode node)
    {
        var cur = node.Parent;
        while (cur != null)
        {
            if (cur.DecodedPayload != null && cur.DecodedPayload.Length > 0)
                return cur.DecodedPayload;
            cur = cur.Parent;
        }
        return null;
    }

    private static string? BuildContainerSegment(FirmwareNode node, string? currentPath)
    {
        string? seg = node.Kind switch
        {
            FirmwareNodeKind.FlashRegion => node.Name,
            FirmwareNodeKind.FirmwareVolume => node.Name,
            FirmwareNodeKind.FfsSection when node.Codec != CodecId.None => $"{node.Codec}",
            FirmwareNodeKind.LegacyModule => node.Name,
            _ => null,
        };

        if (string.IsNullOrEmpty(seg))
            return currentPath;

        return string.IsNullOrEmpty(currentPath) ? seg : $"{currentPath} > {seg}";
    }

    private static string FormatNodeDisplayName(FirmwareNode node)
    {
        if (node.Kind == FirmwareNodeKind.FfsSection && node.Parent is { Kind: FirmwareNodeKind.FfsFile } parent)
            return $"{parent.Name} / {node.Name}";
        return node.Name;
    }

    private static void ScanBuffer(
        ReadOnlySpan<byte> buffer,
        string nodeId,
        string nodeName,
        string containerLabel,
        long sectionRomOffset,
        bool searchAscii,
        byte[] asciiLower,
        bool searchUtf16,
        byte[] utf16Lower,
        bool searchHex,
        byte[] hexBytes,
        byte[] hexMask,
        int maxHits,
        HashSet<(string NodeId, int PayloadOffset)> seen,
        List<RomSearchHit> results)
    {
        if (searchHex && hexBytes.Length > 0 && hexBytes.Length <= buffer.Length)
        {
            int limit = buffer.Length - hexBytes.Length;
            byte firstByte = hexBytes[0];
            byte firstMask = hexMask[0];

            for (int i = 0; i <= limit && results.Count < maxHits; i++)
            {
                if ((buffer[i] & firstMask) != firstByte)
                    continue;

                bool match = true;
                for (int j = 1; j < hexBytes.Length; j++)
                {
                    if ((buffer[i + j] & hexMask[j]) != hexBytes[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match && seen.Add((nodeId, i)))
                {
                    results.Add(new RomSearchHit(
                        nodeId,
                        nodeName,
                        containerLabel,
                        sectionRomOffset,
                        i,
                        "HEX",
                        FormatHexPreview(buffer, i, hexBytes.Length)));
                }
            }
        }

        if (searchAscii && asciiLower.Length > 0 && asciiLower.Length <= buffer.Length)
        {
            int limit = buffer.Length - asciiLower.Length;
            byte first = asciiLower[0];

            for (int i = 0; i <= limit && results.Count < maxHits; i++)
            {
                if (ToLowerAscii(buffer[i]) != first)
                    continue;

                bool match = true;
                for (int j = 1; j < asciiLower.Length; j++)
                {
                    if (ToLowerAscii(buffer[i + j]) != asciiLower[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match && seen.Add((nodeId, i)))
                {
                    results.Add(new RomSearchHit(
                        nodeId,
                        nodeName,
                        containerLabel,
                        sectionRomOffset,
                        i,
                        "ASCII",
                        FormatAsciiPreview(buffer, i, asciiLower.Length)));
                }
            }
        }

        if (searchUtf16 && utf16Lower.Length >= 2 && utf16Lower.Length <= buffer.Length)
        {
            int limit = buffer.Length - utf16Lower.Length;
            byte firstLo = utf16Lower[0];
            byte firstHi = utf16Lower[1];

            for (int i = 0; i <= limit && results.Count < maxHits; i++)
            {
                if (buffer[i + 1] != firstHi || ToLowerAscii(buffer[i]) != firstLo)
                    continue;

                bool match = true;
                for (int j = 2; j < utf16Lower.Length; j += 2)
                {
                    if (buffer[i + j + 1] != utf16Lower[j + 1] || ToLowerAscii(buffer[i + j]) != utf16Lower[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match && seen.Add((nodeId, i)))
                {
                    results.Add(new RomSearchHit(
                        nodeId,
                        nodeName,
                        containerLabel,
                        sectionRomOffset,
                        i,
                        "UTF-16LE",
                        FormatUtf16LePreview(buffer, i, utf16Lower.Length)));
                }
            }
        }
    }

    /// <summary>
    /// Heuristic used by <see cref="RomSearchMode.Auto"/> to detect hex byte queries such as
    /// <c>0x4883EC</c>, <c>0x48 0x83 0xEC</c>, or <c>48 83 EC .. 48 8B</c>.
    /// </summary>
    public static bool LooksLikeHexQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;

        string trimmed = query.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return true;

        string[] tokens = trimmed.Split(new[] { ' ', '\t', '-', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
            return false;

        foreach (string rawTok in tokens)
        {
            string tok = rawTok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawTok[2..] : rawTok;
            if (tok.Length != 2)
                return false;
            if (!IsHexOrWildcard(tok[0]) || !IsHexOrWildcard(tok[1]))
                return false;
        }

        return true;
    }

    private static bool TryNormalizeAndParseHex(string query, out byte[] bytes, out byte[] mask)
    {
        bytes = Array.Empty<byte>();
        mask = Array.Empty<byte>();

        string[] tokens = query.Split(new[] { ' ', '\t', '-', ',' }, StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(query.Length);
        foreach (string rawTok in tokens)
        {
            string tok = rawTok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawTok[2..] : rawTok;
            foreach (char c in tok)
            {
                sb.Append(c == '?' ? '.' : c);
            }
        }

        string normalized = sb.ToString();
        if (normalized.Length == 0)
            return false;

        return UniversalPatchEngine.TryParseNibblePattern(normalized, out bytes, out mask, out _);
    }

    private static bool IsHexOrWildcard(char c) =>
        (c >= '0' && c <= '9') ||
        (c >= 'a' && c <= 'f') ||
        (c >= 'A' && c <= 'F') ||
        c == '.' || c == '?';

    private static byte ToLowerAscii(byte b) => (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;

    private static byte[] BuildLowerAsciiBytes(string s)
    {
        byte[] arr = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            arr[i] = c <= 0x7F ? ToLowerAscii((byte)c) : (byte)'?';
        }
        return arr;
    }

    private static byte[] BuildLowerUtf16LeBytes(string s)
    {
        byte[] raw = Encoding.Unicode.GetBytes(s);
        for (int i = 0; i + 1 < raw.Length; i += 2)
        {
            if (raw[i + 1] == 0)
                raw[i] = ToLowerAscii(raw[i]);
        }
        return raw;
    }

    private static string FormatAsciiPreview(ReadOnlySpan<byte> buf, int matchOffset, int matchLen)
    {
        int start = Math.Max(0, matchOffset - 16);
        int end = Math.Min(buf.Length, matchOffset + matchLen + 24);
        var sb = new StringBuilder(end - start + 6);
        if (start > 0) sb.Append("...");
        for (int i = start; i < end; i++)
        {
            byte b = buf[i];
            if (b >= 0x20 && b <= 0x7E)
                sb.Append((char)b);
            else if (b == 0)
                sb.Append(' ');
            else
                sb.Append('.');
        }
        if (end < buf.Length) sb.Append("...");
        return sb.ToString().Trim();
    }

    private static string FormatUtf16LePreview(ReadOnlySpan<byte> buf, int matchOffset, int matchByteLen)
    {
        int start = Math.Max(0, matchOffset - 32);
        // Align start parity with matchOffset
        if (((matchOffset - start) & 1) != 0) start++;
        int end = Math.Min(buf.Length, matchOffset + matchByteLen + 48);
        var sb = new StringBuilder((end - start) / 2 + 6);
        if (start > 0) sb.Append("...");
        for (int i = start; i + 1 < end; i += 2)
        {
            ushort ch = (ushort)(buf[i] | (buf[i + 1] << 8));
            if (ch >= 0x20 && ch <= 0x7E)
                sb.Append((char)ch);
            else if (ch == 0)
                sb.Append(' ');
            else
                sb.Append('.');
        }
        if (end < buf.Length) sb.Append("...");
        return sb.ToString().Trim();
    }

    private static string FormatHexPreview(ReadOnlySpan<byte> buf, int matchOffset, int matchLen)
    {
        int start = Math.Max(0, matchOffset - 4);
        int end = Math.Min(buf.Length, matchOffset + Math.Min(matchLen, 16) + 4);
        var sb = new StringBuilder((end - start) * 3 + 4);
        for (int i = start; i < end; i++)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (i == matchOffset) sb.Append('[');
            sb.Append($"{buf[i]:X2}");
            if (i == matchOffset + matchLen - 1) sb.Append(']');
        }
        return sb.ToString();
    }
}
