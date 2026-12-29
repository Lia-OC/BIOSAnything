using System.Text;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Common;

/// <summary>
/// Parsed SMBIOS 2.x (_SM_ / _DMI_) or SMBIOS 3.x (_SM3_) Entry Point Structure.
/// </summary>
public sealed class SmbiosEntryPoint
{
    public int Offset { get; init; }
    public bool IsSmbios3 { get; init; }
    public byte MajorVersion { get; init; }
    public byte MinorVersion { get; init; }
    public byte DocRev { get; init; }
    public int EntryPointLength { get; init; }
    public uint TableLength { get; init; }
    public ulong TableAddress { get; init; }
    public ushort StructureCount { get; init; }
    public bool ChecksumValid { get; init; }
    public bool IntermediateChecksumValid { get; init; }
}

/// <summary>
/// A single 1-indexed null-terminated string inside an SMBIOS structure's unformatted string pool.
/// </summary>
public sealed class SmbiosStringEntry
{
    public byte StructureType { get; init; }
    public ushort StructureHandle { get; init; }
    public int StringIndex { get; init; } // 1-based per SMBIOS spec
    public string FieldName { get; init; } = "";
    public int Offset { get; init; }
    public int ByteLength { get; init; }
    public string Value { get; init; } = "";
}

/// <summary>
/// A parsed SMBIOS structure (Type 0 BIOS Info, Type 1 System, Type 2 Baseboard, Type 3 Chassis, etc.).
/// </summary>
public sealed class SmbiosStructure
{
    public byte Type { get; init; }
    public string TypeName { get; init; } = "";
    public byte FormattedLength { get; init; }
    public ushort Handle { get; init; }
    public int Offset { get; init; }
    public int TotalLength { get; init; }
    public List<SmbiosStringEntry> Strings { get; } = new();
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A contiguous raw SMBIOS structure pool found inside a buffer without a standard _SM_/_SM3_ entry point
/// (e.g. the DMI data module inside a decompressed UEFI firmware section).
/// </summary>
public sealed class SmbiosStructurePool
{
    public int Offset { get; init; }
    public List<SmbiosStructure> Structures { get; init; } = new();
}

/// <summary>
/// Cross-vendor SMBIOS 2.x (_SM_/_DMI_), SMBIOS 3.x (_SM3_), and raw DMI structure pool parser
/// with safe length-preserving string editing.
/// </summary>
public static class SmbiosDmiParser
{
    /// <summary>
    /// Scans <paramref name="buffer"/> for embedded raw SMBIOS structure streams (no entry point header):
    /// a Type 0 BIOS Information structure with handle 0 followed by a well-formed stream that ends in the
    /// Type 127 End-of-Table marker, contains at least four distinct structure types and has printable ASCII
    /// strings only. Used for DMI data stored inside decompressed firmware sections/modules (UEFI Aptio/Insyde
    /// images ship no _SM_ entry point in the ROM — the runtime builds it from this pool).
    /// </summary>
    public static List<SmbiosStructurePool> ScanStructurePools(ReadOnlySpan<byte> buffer, int maxPools = 8)
    {
        var pools = new List<SmbiosStructurePool>();
        if (buffer.Length < 64) return pools;

        int pos = 0;
        int attempts = 0;
        while (pos + 8 <= buffer.Length && pools.Count < maxPools && attempts < 1_000_000)
        {
            int idx = buffer.Slice(pos).IndexOf((byte)0);
            if (idx < 0) break;
            int off = pos + idx;
            pos = off + 1;
            if (off + 8 > buffer.Length) break;

            byte fmtLen = buffer[off + 1];
            if (fmtLen < 0x12 || fmtLen > 0x1E) continue;
            if (buffer[off + 2] != 0 || buffer[off + 3] != 0) continue; // Type 0 handle is 0 in a canonical pool
            if (off + fmtLen + 1 >= buffer.Length) continue;
            // First string bytes must be printable ASCII (or an empty string's terminator) — rejects most code noise.
            byte s0 = buffer[off + fmtLen];
            byte s1 = buffer[off + fmtLen + 1];
            static bool StrByte(byte b) => b == 0 || (b >= 0x20 && b < 0x7F);
            if (!StrByte(s0) || !StrByte(s1)) continue;

            attempts++;
            var structures = ParseStructureStream(buffer, off, Math.Min(buffer.Length - off, 0x10000));
            int totalBytes = 0;
            bool printable = true;
            foreach (var s in structures)
            {
                totalBytes += s.TotalLength;
                foreach (var str in s.Strings)
                {
                    foreach (char ch in str.Value)
                    {
                        if (ch < 0x20 || ch >= 0x7F) { printable = false; break; }
                    }
                    if (!printable) break;
                }
                if (!printable) break;
            }

            bool valid = structures.Count >= 4 && structures[0].Type == 0 && structures[^1].Type == 127
                         && structures.Select(s => s.Type).Distinct().Count() >= 4
                         && printable && totalBytes >= 64 && off + totalBytes <= buffer.Length;
            if (!valid)
            {
                // Skip the rejected candidate's stream so code noise does not burn the attempt budget.
                if (structures.Count >= 4 && totalBytes > 0) pos = off + totalBytes;
                continue;
            }
            if (pools.Any(p => off < p.Offset + p.Structures.Sum(x => x.TotalLength))) { pos = off + totalBytes; continue; }

            pools.Add(new SmbiosStructurePool { Offset = off, Structures = structures });
            pos = off + totalBytes;
        }
        return pools;
    }
    /// <summary>
    /// Scans <paramref name="buffer"/> for SMBIOS 2.x (_SM_) and 3.x (_SM3_) entry points.
    /// </summary>
    public static List<SmbiosEntryPoint> ScanEntryPoints(ReadOnlySpan<byte> buffer)
    {
        var results = new List<SmbiosEntryPoint>();

        // 1. Scan SMBIOS 2.x ("_SM_" + "_DMI_" at +0x10)
        int pos = 0;
        while (pos + 31 <= buffer.Length)
        {
            int idx = buffer.Slice(pos).IndexOf("_SM_"u8);
            if (idx < 0) break;
            int off = pos + idx;
            if (off + 31 <= buffer.Length && buffer.Slice(off + 16, 5).SequenceEqual("_DMI_"u8))
            {
                byte epLen = buffer[off + 5];
                if (epLen >= 31 && off + epLen <= buffer.Length)
                {
                    bool epCsum = Checksums.VerifySum8(buffer.Slice(off, epLen));
                    bool dmiCsum = Checksums.VerifySum8(buffer.Slice(off + 16, 15));
                    // Reject false positives ("_SM_" inside compressed/random data): an entry point
                    // must checksum to zero and declare major version 2 (SMBIOS 2.x spec).
                    if (epCsum && buffer[off + 6] == 2)
                    {
                        results.Add(new SmbiosEntryPoint
                        {
                            Offset = off,
                            IsSmbios3 = false,
                            MajorVersion = buffer[off + 6],
                            MinorVersion = buffer[off + 7],
                            EntryPointLength = epLen,
                            TableLength = BinaryCursor.ReadU16LE(buffer, off + 22),
                            TableAddress = BinaryCursor.ReadU32LE(buffer, off + 24),
                            StructureCount = BinaryCursor.ReadU16LE(buffer, off + 28),
                            ChecksumValid = epCsum,
                            IntermediateChecksumValid = dmiCsum,
                        });
                    }
                }
            }
            pos = off + 4;
        }

        // 2. Scan SMBIOS 3.x ("_SM3_")
        pos = 0;
        while (pos + 24 <= buffer.Length)
        {
            int idx = buffer.Slice(pos).IndexOf("_SM3_"u8);
            if (idx < 0) break;
            int off = pos + idx;
            if (off + 24 <= buffer.Length)
            {
                byte epLen = buffer[off + 6];
                if (epLen >= 24 && off + epLen <= buffer.Length)
                {
                    bool epCsum = Checksums.VerifySum8(buffer.Slice(off, epLen));
                    // Same false-positive gate as SMBIOS 2.x: checksum + declared major version 3.
                    if (epCsum && buffer[off + 7] == 3)
                    {
                        results.Add(new SmbiosEntryPoint
                        {
                            Offset = off,
                            IsSmbios3 = true,
                            MajorVersion = buffer[off + 7],
                            MinorVersion = buffer[off + 8],
                            DocRev = buffer[off + 9],
                            EntryPointLength = epLen,
                            TableLength = BinaryCursor.ReadU32LE(buffer, off + 12),
                            TableAddress = BinaryCursor.ReadU64LE(buffer, off + 16),
                            ChecksumValid = epCsum,
                            IntermediateChecksumValid = true,
                        });
                    }
                }
            }
            pos = off + 5;
        }

        return results;
    }

    /// <summary>
    /// Parses a contiguous stream of SMBIOS structures starting at <paramref name="startOffset"/>
    /// (works for both live tables pointed to by _SM_/_SM3_ and raw AMI/Award/Phoenix DMI structure pools).
    /// </summary>
    public static List<SmbiosStructure> ParseStructureStream(
        ReadOnlySpan<byte> buffer,
        int startOffset = 0,
        int? maxLength = null)
    {
        var structures = new List<SmbiosStructure>();
        int end = maxLength.HasValue ? Math.Min(buffer.Length, startOffset + maxLength.Value) : buffer.Length;
        int pos = startOffset;

        while (pos + 4 <= end)
        {
            byte type = buffer[pos];
            byte fmtLen = buffer[pos + 1];
            ushort handle = BinaryCursor.ReadU16LE(buffer, pos + 2);

            if (fmtLen < 4 || pos + fmtLen + 2 > end)
                break;

            int strPos = pos + fmtLen;
            var rawStrings = new List<(int Offset, int Len, string Value)>();

            if (buffer[strPos] == 0 && buffer[strPos + 1] == 0)
            {
                strPos += 2;
            }
            else
            {
                while (strPos < end)
                {
                    if (buffer[strPos] == 0)
                    {
                        strPos++;
                        break;
                    }
                    int sStart = strPos;
                    while (strPos < end && buffer[strPos] != 0) strPos++;
                    if (strPos >= end) break;
                    int sLen = strPos - sStart;
                    rawStrings.Add((sStart, sLen, Encoding.ASCII.GetString(buffer.Slice(sStart, sLen))));
                    strPos++; // consume NUL terminator
                }
            }

            int totalLen = strPos - pos;
            var s = new SmbiosStructure
            {
                Type = type,
                TypeName = GetTypeName(type),
                FormattedLength = fmtLen,
                Handle = handle,
                Offset = pos,
                TotalLength = totalLen,
            };

            var fieldMap = MapKnownStringIndices(type, buffer.Slice(pos, fmtLen));
            for (int i = 0; i < rawStrings.Count; i++)
            {
                int strIdx = i + 1;
                fieldMap.TryGetValue(strIdx, out string? fieldName);
                string name = fieldName ?? $"String[{strIdx}]";
                var entry = new SmbiosStringEntry
                {
                    StructureType = type,
                    StructureHandle = handle,
                    StringIndex = strIdx,
                    FieldName = name,
                    Offset = rawStrings[i].Offset,
                    ByteLength = rawStrings[i].Len,
                    Value = rawStrings[i].Value,
                };
                s.Strings.Add(entry);
                s.Fields[name] = entry.Value;
            }

            // Add formatted UUID on Type 1 System Info if present (bytes 0x08..0x17)
            if (type == 1 && fmtLen >= 0x18)
            {
                var uuid = new Guid(buffer.Slice(pos + 8, 16));
                s.Fields["UUID"] = uuid.ToString();
            }

            structures.Add(s);
            pos = strPos;

            if (type == 127) // End-of-Table
                break;
        }

        return structures;
    }

    /// <summary>
    /// Safely edits a DMI/SMBIOS string in-place inside a copy of <paramref name="buffer"/> while strictly preserving
    /// total structure byte length (and every subsequent structure/string offset).
    /// Shorter replacement strings are right-padded with ASCII spaces (0x20) so no interior NUL breaks string indexing!
    /// </summary>
    public static byte[] EditStringInPlaceCopy(
        ReadOnlySpan<byte> buffer,
        SmbiosStringEntry target,
        string newValue)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(newValue);

        byte[] encoded = Encoding.ASCII.GetBytes(newValue);
        if (encoded.Length > target.ByteLength)
            throw new InvalidOperationException(
                $"New string '{newValue}' ({encoded.Length} B) exceeds in-place capacity of '{target.FieldName}' ({target.ByteLength} B).");
        if (target.Offset < 0 || target.Offset + target.ByteLength >= buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(target), "String offset is outside buffer bounds.");

        byte[] copy = buffer.ToArray();
        var dest = copy.AsSpan(target.Offset, target.ByteLength);
        dest.Fill((byte)' ');
        encoded.CopyTo(dest);
        // Preserve the existing NUL terminator byte at target.Offset + target.ByteLength
        copy[target.Offset + target.ByteLength] = 0;
        return copy;
    }

    /// <summary>
    /// Repairs the checksum(s) of an SMBIOS 2.x (_SM_ + _DMI_) or SMBIOS 3.x (_SM3_) entry point in-place.
    /// </summary>
    public static void RepairEntryPointChecksum(Span<byte> buffer, SmbiosEntryPoint entryPoint)
    {
        ArgumentNullException.ThrowIfNull(entryPoint);
        if (entryPoint.IsSmbios3)
        {
            Checksums.FixSum8InPlace(buffer.Slice(entryPoint.Offset, entryPoint.EntryPointLength), 5);
        }
        else
        {
            Checksums.FixSum8InPlace(buffer.Slice(entryPoint.Offset + 16, 15), 5);
            Checksums.FixSum8InPlace(buffer.Slice(entryPoint.Offset, entryPoint.EntryPointLength), 4);
        }
    }

    private static Dictionary<int, string> MapKnownStringIndices(byte type, ReadOnlySpan<byte> fmt)
    {
        var map = new Dictionary<int, string>();
        static void AddIfValid(Dictionary<int, string> m, ReadOnlySpan<byte> f, int fieldOff, string name)
        {
            if (fieldOff < f.Length && f[fieldOff] > 0)
                m[f[fieldOff]] = name;
        }

        switch (type)
        {
            case 0: // BIOS Information
                AddIfValid(map, fmt, 0x04, "Vendor");
                AddIfValid(map, fmt, 0x05, "BiosVersion");
                AddIfValid(map, fmt, 0x08, "ReleaseDate");
                break;
            case 1: // System Information
                AddIfValid(map, fmt, 0x04, "Manufacturer");
                AddIfValid(map, fmt, 0x05, "ProductName");
                AddIfValid(map, fmt, 0x06, "Version");
                AddIfValid(map, fmt, 0x07, "SerialNumber");
                AddIfValid(map, fmt, 0x19, "SkuNumber");
                AddIfValid(map, fmt, 0x1A, "Family");
                break;
            case 2: // Baseboard Information
                AddIfValid(map, fmt, 0x04, "Manufacturer");
                AddIfValid(map, fmt, 0x05, "Product");
                AddIfValid(map, fmt, 0x06, "Version");
                AddIfValid(map, fmt, 0x07, "SerialNumber");
                AddIfValid(map, fmt, 0x08, "AssetTag");
                AddIfValid(map, fmt, 0x0A, "LocationInChassis");
                break;
            case 3: // System Enclosure / Chassis
                AddIfValid(map, fmt, 0x04, "Manufacturer");
                AddIfValid(map, fmt, 0x06, "Version");
                AddIfValid(map, fmt, 0x07, "SerialNumber");
                AddIfValid(map, fmt, 0x08, "AssetTag");
                break;
        }

        return map;
    }

    private static string GetTypeName(byte type) => type switch
    {
        0 => "BIOS Information",
        1 => "System Information",
        2 => "Baseboard Information",
        3 => "System Enclosure / Chassis",
        4 => "Processor Information",
        7 => "Cache Information",
        11 => "OEM Strings",
        16 => "Physical Memory Array",
        17 => "Memory Device",
        127 => "End-of-Table",
        _ => $"Type {type}",
    };
}
