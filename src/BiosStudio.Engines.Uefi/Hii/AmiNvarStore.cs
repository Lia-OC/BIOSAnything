using System.Buffers.Binary;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>One NVAR entry (variable) of an AMI NVAR store.</summary>
public sealed class NvarEntry
{
    public int Offset { get; init; }
    public string Name { get; init; } = "";
    /// <summary>Null when an inline/table GUID was absent or the all-FF placeholder.</summary>
    public Guid? Guid { get; init; }
    /// <summary>Offset of the payload inside the buffer handed to the parser.</summary>
    public int DataOffset { get; init; }
    public int DataEnd { get; init; }
    public int DataLength => DataEnd - DataOffset;
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

/// <summary>One variable of a default store (<c>StdDefaults</c>/<c>MfgDefaults</c> payload); offsets are inside that payload.</summary>
public sealed class NvramDefaultVariable
{
    public string Name { get; init; } = "";
    public Guid? Guid { get; init; }
    public int Offset { get; init; }
    public int Length { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// AMI NVAR store parser (docs/ami-data-format.md section 4, aptio-sim ami/nvar.ts).
/// Entry: "NVAR", u16 size, u24 next, u8 attributes (0x02 ASCII name, 0x04 GUID inline, 0x08 data-only,
/// 0x10 extended header, 0x80 valid), then a 1-byte GUID table index or a 16-byte GUID, name, data.
/// The GUID table grows downward from the END of the store holding the entry: entry i is at end - 16*(i+1).
/// Overwritten entries point via <c>next</c> (counted from the entry itself) to a data-only entry.
/// </summary>
public static class AmiNvarStore
{
    public const string NvramStoreGuid = "CEF5B9A3-476D-497F-9FDC-E98143E0422C";
    public const string NvramDefaultsGuid = "9221315B-30BB-46B5-813E-1B1BF4712BD3";
    public const uint Signature = 0x5241564e; // "NVAR"
    public const int NoNext = 0xffffff;
    public const int AttrAsciiName = 0x02;
    public const int AttrGuid = 0x04;
    public const int AttrDataOnly = 0x08;
    public const int AttrExtHeader = 0x10;
    public const int AttrValid = 0x80;
    public const int MaxEntries = 20_000;
    public const int MaxLeadIn = 0x100;

    /// <summary>Offset of the first "NVAR" within the first 0x100 bytes of a section, or -1.</summary>
    public static int FirstEntry(byte[] d, int start = 0, int end = -1)
    {
        if (d == null) return -1;
        if (end < 0 || end > d.Length) end = d.Length;
        int limit = Math.Min(end - 10, start + MaxLeadIn);
        for (int o = start; o <= limit; o++)
            if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4)) == Signature) return o;
        return -1;
    }

    /// <summary>
    /// Reads all top-level (valid, non-data-only) entries from <paramref name="start"/> to <paramref name="end"/>.
    /// GUID table indices resolve against <paramref name="end"/> (the end of the store holding the entry).
    /// </summary>
    public static List<NvarEntry> ReadEntries(byte[] d, int start, int end)
    {
        var result = new List<NvarEntry>();
        if (d == null || start < 0 || end > d.Length || start >= end) return result;
        int o = start;
        for (int n = 0; n < MaxEntries && o + 10 <= end; n++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4)) != Signature) break;
            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 4, 2));
            if (size < 10 || o + size > end) break;
            byte attributes = d[o + 9];
            if ((attributes & AttrValid) != 0 && (attributes & AttrDataOnly) == 0)
            {
                var e = ReadEntry(d, o, o + size, attributes, end);
                if (e != null) result.Add(e);
            }
            o += size;
        }
        return result;
    }

    /// <summary>Reads one entry at <paramref name="o"/> (must be a valid, non-data-only NVAR header).</summary>
    public static NvarEntry? ReadEntryAt(byte[] d, int o, int storeEnd)
    {
        if (d == null || o < 0 || o + 10 > storeEnd || storeEnd > d.Length) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4)) != Signature) return null;
        ushort size = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 4, 2));
        if (size < 10 || o + size > storeEnd) return null;
        byte attributes = d[o + 9];
        if ((attributes & AttrValid) == 0 || (attributes & AttrDataOnly) != 0) return null;
        return ReadEntry(d, o, o + size, attributes, storeEnd);
    }

    private static NvarEntry? ReadEntry(byte[] d, int o, int entryEnd, byte attributes, int storeEnd)
    {
        int p = o + 10;
        Guid? guid = null;
        if ((attributes & AttrGuid) != 0)
        {
            if (p + 16 > entryEnd) return null;
            guid = new Guid(d.AsSpan(p, 16));
            p += 16;
        }
        else
        {
            if (p + 1 > entryEnd) return null;
            int idx = d[p];
            long at = storeEnd - 16L * (idx + 1);
            if (at >= entryEnd && at >= 0 && at + 16 <= storeEnd)
                guid = new Guid(d.AsSpan((int)at, 16));
            if (guid.HasValue && guid.Value == Guid.Empty) guid = null;
            // All-FF placeholder GUID means "no GUID".
            if (guid.HasValue && guid.Value == new Guid("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF")) guid = null;
            p += 1;
        }

        string name;
        if ((attributes & AttrAsciiName) != 0)
        {
            int ns = p;
            while (p < entryEnd && d[p] != 0) p++;
            if (p > entryEnd) return null;
            name = System.Text.Encoding.ASCII.GetString(d, ns, p - ns);
            p = Math.Min(p + 1, entryEnd);
        }
        else
        {
            int ns = p;
            while (p + 2 <= entryEnd)
            {
                ushort c = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p, 2));
                p += 2;
                if (c == 0) break;
            }
            name = System.Text.Encoding.Unicode.GetString(d, ns, Math.Max(0, p - ns - 2));
        }
        if (p > entryEnd) return null;

        int dataAt = p;
        int dataEnd = entryEnd;
        // An overwritten variable points to a data-only entry; `next` counts from the entry itself.
        int at2 = o;
        byte atAttr = attributes;
        for (int hops = 0; hops < 1000; hops++)
        {
            int next = d[at2 + 6] | (d[at2 + 7] << 8) | (d[at2 + 8] << 16);
            if (next == NoNext || next == 0) break;
            long toLong = at2 + (long)next;
            if (toLong < 0 || toLong + 10 > storeEnd) break;
            int to = (int)toLong;
            if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(to, 4)) != Signature) break;
            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(to + 4, 2));
            byte attr = d[to + 9];
            if (size < 10 || to + size > storeEnd || (attr & AttrValid) == 0 || (attr & AttrDataOnly) == 0) break;
            dataAt = to + 10;
            dataEnd = to + size;
            at2 = to;
            atAttr = attr;
        }
        if ((atAttr & AttrExtHeader) != 0 && dataEnd - dataAt >= 2)
        {
            ushort ext = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(dataEnd - 2, 2));
            if (ext >= 2 && ext <= dataEnd - dataAt) dataEnd -= ext;
        }
        if (dataEnd < dataAt) dataEnd = dataAt;
        return new NvarEntry
        {
            Offset = o,
            Name = name,
            Guid = guid,
            DataOffset = dataAt,
            DataEnd = dataEnd,
            Data = d.AsSpan(dataAt, dataEnd - dataAt).ToArray(),
        };
    }

    /// <summary>
    /// Parses a nested default store payload (the data of an NVAR variable named StdDefaults/MfgDefaults) into
    /// per-variable slices. Offsets are relative to <paramref name="payload"/> (the store's own GUID table sits
    /// at the payload end, so the downward base is the payload end).
    /// </summary>
    public static List<NvramDefaultVariable> ParseNestedVariables(byte[] payload)
    {
        var result = new List<NvramDefaultVariable>();
        if (payload == null || payload.Length < 10) return result;
        int start = FirstEntry(payload, 0, payload.Length);
        if (start < 0) return result;
        foreach (var e in ReadEntries(payload, start, payload.Length))
        {
            result.Add(new NvramDefaultVariable
            {
                Name = e.Name,
                Guid = e.Guid,
                Offset = e.DataOffset,
                Length = e.DataLength,
                Data = e.Data,
            });
        }
        return result;
    }
}
