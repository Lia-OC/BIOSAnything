using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>
/// Parsed ACPI Root System Description Pointer ("RSD PTR ").
/// </summary>
public sealed class AcpiRsdpEntry
{
    public int Offset { get; init; }
    public byte Revision { get; init; }
    public string OemId { get; init; } = "";
    public uint RsdtAddress { get; init; }
    public ulong XsdtAddress { get; init; }
    public int Length { get; init; }
    public bool ChecksumValid { get; init; }
    public bool ExtendedChecksumValid { get; init; }
}

/// <summary>
/// Parsed SLIC 2.1 payload details (374-byte ACPI SLIC table: 36B header + 156B PubKey + 182B Marker).
/// </summary>
public sealed class AcpiSlicInfo
{
    public uint PubKeyType { get; init; }
    public uint PubKeyLength { get; init; }
    public string PubKeyMagic { get; init; } = "";
    public uint KeyBitLength { get; init; }
    public uint MarkerType { get; init; }
    public uint MarkerLength { get; init; }
    public uint MarkerVersion { get; init; }
    public string MarkerOemId { get; init; } = "";
    public string MarkerOemTableId { get; init; } = "";
    public string WindowsFlag { get; init; } = "";
    public uint SlicVersion { get; init; }
}

/// <summary>
/// Parsed MSDM (Windows OA 3.0 OEM product key) table details (85 bytes).
/// </summary>
public sealed class AcpiMsdmInfo
{
    public uint SlsVersion { get; init; }
    public uint DataType { get; init; }
    public uint DataLength { get; init; }
    public string ProductKey { get; init; } = "";
}

/// <summary>
/// Decoded summary for Optane DC Persistent Memory / heterogeneous memory ACPI tables
/// (<c>NFIT</c>, <c>PCAT</c>, <c>PMTT</c>, <c>HMAT</c>).
/// </summary>
public sealed class AcpiPmemTableInfo
{
    public string TableKind { get; init; } = "";
    public int SubStructureCount { get; init; }
    public string Summary { get; init; } = "";
    public List<string> Details { get; } = new();
}

/// <summary>
/// Parsed 36-byte ACPI System Description Table (SLIC, MSDM, DSDT, SSDT, FACP, MCFG, BGRT, NFIT, PCAT, PMTT, HMAT, etc.).
/// </summary>
public sealed class AcpiTableEntry
{
    public int Offset { get; init; }
    public string Signature { get; init; } = "";
    public int Length { get; init; }
    public byte Revision { get; init; }
    public byte Checksum { get; init; }
    public string OemId { get; init; } = "";
    public string OemTableId { get; init; } = "";
    public uint OemRevision { get; init; }
    public string CreatorId { get; init; } = "";
    public uint CreatorRevision { get; init; }
    public bool ChecksumValid { get; init; }
    public AcpiSlicInfo? Slic { get; init; }
    public AcpiMsdmInfo? Msdm { get; init; }
    public AcpiPmemTableInfo? Pmem { get; init; }
}

/// <summary>
/// Cross-vendor ACPI table scanner, validator, SLIC/MSDM inspector, checksum repairer, and safe in-place replacer.
/// </summary>
public static class AcpiTableParser
{
    public const int SdtHeaderSize = 36;
    public const int SlicTableSize = 374;
    public const int MsdmTableSize = 85;

    private static readonly HashSet<string> KnownSdtSignatures = new(StringComparer.Ordinal)
    {
        "DSDT", "SSDT", "FACP", "APIC", "MCFG", "HPET", "BGRT", "RSDT", "XSDT",
        "SLIC", "MSDM", "DMAR", "TPM2", "WAET", "WSMT", "VFCT", "BERT", "HEST",
        "ERST", "EINJ", "SRAT", "SLIT", "FPDT", "LPIT", "NHLT", "SPCR", "ASF!",
        "ECDT", "BOOT", "DBGP", "DBG2", "TCPA", "PCCT", "PPTT", "IORT", "GTDT",
        "NFIT", "PCAT", "PMTT", "HMAT",
    };

    /// <summary>
    /// Scans <paramref name="buffer"/> for ACPI RSDP ("RSD PTR ") structures.
    /// </summary>
    public static List<AcpiRsdpEntry> ScanRsdp(ReadOnlySpan<byte> buffer)
    {
        var results = new List<AcpiRsdpEntry>();
        int pos = 0;
        while (pos + 20 <= buffer.Length)
        {
            int idx = buffer.Slice(pos).IndexOf("RSD PTR "u8);
            if (idx < 0) break;
            int off = pos + idx;
            if (off + 20 > buffer.Length) break;

            byte rev = buffer[off + 15];
            string oemId = ReadCleanAscii(buffer.Slice(off + 9, 6));
            uint rsdtAddr = BinaryCursor.ReadU32LE(buffer, off + 16);
            bool csum1 = Checksums.VerifySum8(buffer.Slice(off, 20));

            int len = 20;
            ulong xsdtAddr = 0;
            bool csum2 = true;
            if (rev >= 2 && off + 36 <= buffer.Length)
            {
                long declLen = BinaryCursor.ReadU32LE(buffer, off + 20);
                len = declLen >= 36 && declLen <= buffer.Length - off ? (int)declLen : 36;
                xsdtAddr = BinaryCursor.ReadU64LE(buffer, off + 24);
                csum2 = Checksums.VerifySum8(buffer.Slice(off, len));
            }

            // Plausibility gate: a real RSDP zero-sums over its first 20 bytes (plus the extended
            // length/checksum for rev >= 2), declares revision 0..2, and carries a printable OEM ID.
            // Without this, random "RSD PTR " bytes inside compressed sections are reported as RSDPs.
            bool plausible = rev <= 2
                && csum1
                && (rev < 2 || csum2)
                && IsPrintableHeaderField(buffer.Slice(off + 9, 6));
            if (!plausible)
            {
                pos = off + 8;
                continue;
            }

            results.Add(new AcpiRsdpEntry
            {
                Offset = off,
                Revision = rev,
                OemId = oemId,
                RsdtAddress = rsdtAddr,
                XsdtAddress = xsdtAddr,
                Length = len,
                ChecksumValid = csum1,
                ExtendedChecksumValid = csum2,
            });
            pos = off + 8;
        }
        return results;
    }

    /// <summary>
    /// Scans <paramref name="buffer"/> for valid 36-byte ACPI System Description Tables (SLIC, MSDM, DSDT, SSDT, FACP, MCFG, BGRT, etc.).
    /// </summary>
    public static List<AcpiTableEntry> ScanTables(ReadOnlySpan<byte> buffer, bool requireValidChecksum = false)
    {
        var results = new List<AcpiTableEntry>();
        int pos = 0;
        while (pos + SdtHeaderSize <= buffer.Length)
        {
            // Fast filter: first 4 bytes must be uppercase ASCII letters/digits/'!'
            byte b0 = buffer[pos];
            if (b0 >= (byte)'A' && b0 <= (byte)'Z' &&
                TryParseTableAt(buffer, pos, out var entry) && entry != null &&
                (!requireValidChecksum || entry.ChecksumValid))
            {
                results.Add(entry);
                pos += entry.Length;
                continue;
            }
            pos++;
        }
        return results;
    }

    public static bool TryParseTableAt(ReadOnlySpan<byte> buffer, int offset, out AcpiTableEntry? entry)
    {
        entry = null;
        if (offset < 0 || offset + SdtHeaderSize > buffer.Length)
            return false;

        var sigSpan = buffer.Slice(offset, 4);
        for (int i = 0; i < 4; i++)
        {
            byte c = sigSpan[i];
            if (!((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'0' && c <= (byte)'9') || c == (byte)'!'))
                return false;
        }

        string sig = Encoding.ASCII.GetString(sigSpan);
        if (!KnownSdtSignatures.Contains(sig))
            return false;

        uint rawLen = BinaryCursor.ReadU32LE(buffer, offset + 4);
        if (rawLen < SdtHeaderSize || rawLen > 4 * 1024 * 1024 || offset + rawLen > (uint)buffer.Length)
            return false;

        // Validate OEM ID (6 bytes) and OEM Table ID (8 bytes) are printable ASCII / NUL / space
        if (!IsPrintableHeaderField(buffer.Slice(offset + 10, 6)) ||
            !IsPrintableHeaderField(buffer.Slice(offset + 16, 8)))
            return false;

        int len = (int)rawLen;
        byte rev = buffer[offset + 8];
        byte csum = buffer[offset + 9];
        string oemId = ReadCleanAscii(buffer.Slice(offset + 10, 6));
        string oemTableId = ReadCleanAscii(buffer.Slice(offset + 16, 8));
        uint oemRev = BinaryCursor.ReadU32LE(buffer, offset + 24);
        string creatorId = ReadCleanAscii(buffer.Slice(offset + 28, 4));
        uint creatorRev = BinaryCursor.ReadU32LE(buffer, offset + 32);
        bool csumOk = Checksums.VerifySum8(buffer.Slice(offset, len));

        AcpiSlicInfo? slic = null;
        AcpiMsdmInfo? msdm = null;
        AcpiPmemTableInfo? pmem = null;
        var tableSpan = buffer.Slice(offset, len);

        if (sig == "SLIC" && len == SlicTableSize)
            slic = ParseSlicPayload(tableSpan);
        else if (sig == "MSDM" && len >= MsdmTableSize)
            msdm = ParseMsdmPayload(tableSpan);
        else if (sig is "NFIT" or "PCAT" or "PMTT" or "HMAT")
            pmem = ParsePmemTablePayload(sig, tableSpan);

        entry = new AcpiTableEntry
        {
            Offset = offset,
            Signature = sig,
            Length = len,
            Revision = rev,
            Checksum = csum,
            OemId = oemId,
            OemTableId = oemTableId,
            OemRevision = oemRev,
            CreatorId = creatorId,
            CreatorRevision = creatorRev,
            ChecksumValid = csumOk,
            Slic = slic,
            Msdm = msdm,
            Pmem = pmem,
        };
        return true;
    }

    public static bool VerifyChecksum(ReadOnlySpan<byte> tableBytes) =>
        tableBytes.Length >= SdtHeaderSize && Checksums.VerifySum8(tableBytes);

    /// <summary>
    /// Recalculates and writes the ACPI 8-bit zero-sum checksum byte at offset 0x09.
    /// </summary>
    public static byte RepairChecksum(Span<byte> tableBytes)
    {
        if (tableBytes.Length < SdtHeaderSize)
            throw new ArgumentException("ACPI table must be at least 36 bytes.", nameof(tableBytes));
        return Checksums.FixSum8InPlace(tableBytes, 9);
    }

    /// <summary>
    /// Replaces <paramref name="target"/> in a copy of <paramref name="buffer"/> with <paramref name="newTable"/>.
    /// Enforces exact length match for safe in-place ROM patching (unless <paramref name="allowShorterWithPadding"/> is true)
    /// and repairs the 8-bit checksum at +0x09.
    /// </summary>
    public static byte[] ReplaceTableInCopy(
        ReadOnlySpan<byte> buffer,
        AcpiTableEntry target,
        ReadOnlySpan<byte> newTable,
        bool repairChecksum = true,
        bool allowShorterWithPadding = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (newTable.Length < SdtHeaderSize)
            throw new ArgumentException("Replacement ACPI table must be at least 36 bytes.", nameof(newTable));
        if (newTable.Length > target.Length || (!allowShorterWithPadding && newTable.Length != target.Length))
            throw new InvalidOperationException($"Replacement ACPI table length ({newTable.Length} B) does not fit target '{target.Signature}' ({target.Length} B).");

        byte[] copy = buffer.ToArray();
        newTable.CopyTo(copy.AsSpan(target.Offset, newTable.Length));
        BinaryCursor.WriteU32LE(copy, target.Offset + 4, (uint)newTable.Length);
        if (repairChecksum)
            RepairChecksum(copy.AsSpan(target.Offset, newTable.Length));

        if (newTable.Length < target.Length)
            copy.AsSpan(target.Offset + newTable.Length, target.Length - newTable.Length).Fill(0x00);

        return copy;
    }

    /// <summary>
    /// Patches OemId (6 bytes at +0x0A) and/or OemTableId (8 bytes at +0x10) in a copy of an ACPI table and repairs its checksum.
    /// </summary>
    public static byte[] PatchOemIdsInCopy(ReadOnlySpan<byte> tableBytes, string? newOemId, string? newOemTableId)
    {
        if (tableBytes.Length < SdtHeaderSize)
            throw new ArgumentException("ACPI table must be at least 36 bytes.", nameof(tableBytes));

        byte[] copy = tableBytes.ToArray();
        if (newOemId != null)
            WriteSpacePaddedAscii(copy.AsSpan(10, 6), newOemId);
        if (newOemTableId != null)
            WriteSpacePaddedAscii(copy.AsSpan(16, 8), newOemTableId);

        RepairChecksum(copy);
        return copy;
    }

    private static AcpiSlicInfo ParseSlicPayload(ReadOnlySpan<byte> table)
    {
        // PubKey at 0x24 (156B), Marker at 0xC0 (182B)
        return new AcpiSlicInfo
        {
            PubKeyType = BinaryCursor.ReadU32LE(table, 0x24),
            PubKeyLength = BinaryCursor.ReadU32LE(table, 0x28),
            PubKeyMagic = ReadCleanAscii(table.Slice(0x34, 4)),
            KeyBitLength = BinaryCursor.ReadU32LE(table, 0x38),
            MarkerType = BinaryCursor.ReadU32LE(table, 0xC0),
            MarkerLength = BinaryCursor.ReadU32LE(table, 0xC4),
            MarkerVersion = BinaryCursor.ReadU32LE(table, 0xC8),
            MarkerOemId = ReadCleanAscii(table.Slice(0xCC, 6)),
            MarkerOemTableId = ReadCleanAscii(table.Slice(0xD2, 8)),
            WindowsFlag = ReadCleanAscii(table.Slice(0xDA, 8)),
            SlicVersion = BinaryCursor.ReadU32LE(table, 0xE2),
        };
    }

    private static AcpiMsdmInfo ParseMsdmPayload(ReadOnlySpan<byte> table)
    {
        uint slsVer = BinaryCursor.ReadU32LE(table, 0x24);
        uint dataType = BinaryCursor.ReadU32LE(table, 0x2C);
        uint dataLen = BinaryCursor.ReadU32LE(table, 0x34);
        int keyLen = (int)Math.Min(dataLen, (uint)(table.Length - 0x38));
        string key = keyLen > 0 ? ReadCleanAscii(table.Slice(0x38, keyLen)) : "";
        return new AcpiMsdmInfo
        {
            SlsVersion = slsVer,
            DataType = dataType,
            DataLength = dataLen,
            ProductKey = key,
        };
    }

    private static AcpiPmemTableInfo ParsePmemTablePayload(string sig, ReadOnlySpan<byte> table)
    {
        var details = new List<string>();
        int subCount = 0;
        string summary;

        if (sig == "NFIT")
        {
            // ACPI 6.x NFIT: 36B SDT header + 4B Reserved = sub-structures start at +0x28 ([u16 Type, u16 Length])
            int spa = 0, regionMap = 0, interleave = 0, smbios = 0, ctrl = 0, bdw = 0, flush = 0, caps = 0;
            int pos = 0x28;
            while (pos + 4 <= table.Length && subCount < 512)
            {
                ushort type = BinaryCursor.ReadU16LE(table, pos);
                ushort subLen = BinaryCursor.ReadU16LE(table, pos + 2);
                if (subLen < 4 || pos + subLen > table.Length) break;
                subCount++;
                switch (type)
                {
                    case 0: spa++; break;
                    case 1: regionMap++; break;
                    case 2: interleave++; break;
                    case 3: smbios++; break;
                    case 4: ctrl++; break;
                    case 5: bdw++; break;
                    case 6: flush++; break;
                    case 7: caps++; break;
                }
                pos += subLen;
            }
            if (spa > 0) details.Add($"SPA Ranges: {spa}");
            if (regionMap > 0) details.Add($"NVDIMM Region Mappings: {regionMap}");
            if (ctrl > 0) details.Add($"NVDIMM Control Regions: {ctrl}");
            if (interleave > 0) details.Add($"Interleave Structs: {interleave}");
            if (caps > 0) details.Add($"Platform Capabilities: {caps}");
            summary = subCount > 0
                ? $"NVDIMM Firmware Interface Table ({subCount} struct(s): SPA={spa}, RegionMap={regionMap}, Ctrl={ctrl}, Caps={caps})"
                : "NVDIMM Firmware Interface Table (template / empty payload)";
        }
        else if (sig == "PCAT")
        {
            // Intel PCAT: 36B SDT header + 4B Reserved = sub-structures start at +0x28 ([u16 Type, u16 Length])
            int platCaps = 0, interleaveCaps = 0, rtVal = 0, cfgMgmt = 0, skuInfo = 0;
            int pos = 0x28;
            while (pos + 4 <= table.Length && subCount < 512)
            {
                ushort type = BinaryCursor.ReadU16LE(table, pos);
                ushort subLen = BinaryCursor.ReadU16LE(table, pos + 2);
                if (subLen < 4 || pos + subLen > table.Length) break;
                subCount++;
                switch (type)
                {
                    case 0:
                        platCaps++;
                        if (subLen >= 10)
                        {
                            byte memModes = table[pos + 9];
                            var modes = new List<string>();
                            if ((memModes & 0x01) != 0) modes.Add("1LM");
                            if ((memModes & 0x02) != 0) modes.Add("2LM");
                            if ((memModes & 0x08) != 0) modes.Add("AppDirect");
                            if (modes.Count > 0) details.Add($"Supported Memory Modes: {string.Join(", ", modes)}");
                        }
                        break;
                    case 1: interleaveCaps++; break;
                    case 2: rtVal++; break;
                    case 3: cfgMgmt++; break;
                    case 6: skuInfo++; break;
                }
                pos += subLen;
            }
            summary = subCount > 0
                ? $"Platform Capabilities Table ({subCount} struct(s): PlatCap={platCaps}, InterleaveCap={interleaveCaps}, SkuInfo={skuInfo})"
                : "Platform Capabilities Table (template / empty payload)";
        }
        else if (sig == "PMTT")
        {
            // PMTT: 36B SDT header + 4B Reserved/NumDevices; sub-structures at +0x28 ([u8 Type, u8 Rsv, u16 Length])
            int sockets = 0, imcs = 0, dimms = 0;
            int pos = 0x28;
            while (pos + 4 <= table.Length && subCount < 512)
            {
                byte type = table[pos];
                ushort subLen = BinaryCursor.ReadU16LE(table, pos + 2);
                if (subLen < 4 || pos + subLen > table.Length) break;
                subCount++;
                if (type == 0) sockets++;
                else if (type == 1) imcs++;
                else if (type == 2) dimms++;
                pos += subLen;
            }
            summary = subCount > 0
                ? $"Platform Memory Topology Table ({subCount} struct(s): Sockets={sockets}, IMCs={imcs}, DIMMs={dimms})"
                : "Platform Memory Topology Table (template / empty payload)";
        }
        else // HMAT
        {
            // HMAT: 36B SDT header + 4B Reserved; sub-structures at +0x28 ([u16 Type, u16 Rsv, u32 Length])
            int prox = 0, latBw = 0, sideCache = 0;
            int pos = 0x28;
            while (pos + 8 <= table.Length && subCount < 512)
            {
                ushort type = BinaryCursor.ReadU16LE(table, pos);
                uint subLen = BinaryCursor.ReadU32LE(table, pos + 4);
                if (subLen < 8 || pos + subLen > (uint)table.Length) break;
                subCount++;
                if (type == 0) prox++;
                else if (type == 1) latBw++;
                else if (type == 2) sideCache++;
                pos += (int)subLen;
            }
            summary = subCount > 0
                ? $"Heterogeneous Memory Attribute Table ({subCount} struct(s): Proximity={prox}, Lat/BW={latBw}, SideCache={sideCache})"
                : "Heterogeneous Memory Attribute Table (template / empty payload)";
        }

        var info = new AcpiPmemTableInfo
        {
            TableKind = sig,
            SubStructureCount = subCount,
            Summary = summary,
        };
        info.Details.AddRange(details);
        return info;
    }

    private static bool IsPrintableHeaderField(ReadOnlySpan<byte> span)
    {
        bool anyPrintable = false;
        for (int i = 0; i < span.Length; i++)
        {
            byte c = span[i];
            if (c == 0) continue;
            if (c < 0x20 || c > 0x7E) return false;
            if (c != 0x20) anyPrintable = true;
        }
        return anyPrintable;
    }

    private static string ReadCleanAscii(ReadOnlySpan<byte> span) =>
        Encoding.ASCII.GetString(span).TrimEnd('\0', ' ');

    private static void WriteSpacePaddedAscii(Span<byte> dest, string value)
    {
        dest.Fill((byte)' ');
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        int n = Math.Min(dest.Length, bytes.Length);
        bytes.AsSpan(0, n).CopyTo(dest);
    }
}
