using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>
/// Located NVRAM default variable record (either AMI NVAR StdDefaults/MfgDefaults under 4599D26F
/// or EDK2/Insyde $VSS variable entry) used for Dual-Sync default write-back.
/// </summary>
public sealed class NvramDefaultRecord
{
    public string StoreKind { get; init; } = ""; // "AMI-NVAR" | "EDK2-VSS"
    public string Name { get; init; } = "";
    public Guid VariableGuid { get; init; }
    public int RomOffset { get; init; } = -1;       // physical ROM offset of Data payload (-1 if inside section)
    public int SectionOffset { get; init; } = -1;   // owning compressed section offset (-1 if raw ROM)
    public int DataOffset { get; init; }            // offset of Data payload inside target buffer
    public int DataLength { get; init; }
    public bool IsFailsafe { get; init; }
    public byte[] OriginalData { get; init; } = Array.Empty<byte>();
    /// <summary>Host FFS file GUID (empty for raw-ROM scans).</summary>
    public string HostFileGuid { get; set; } = "";
    /// <summary>0 = live NVRAM store (CEF5B9A3), 1 = defaults copy (9221315B), 2 = other/raw.</summary>
    public int Priority { get; set; } = 2;
    /// <summary>
    /// For AMI-NVAR StdDefaults/MfgDefaults records whose payload is itself an NVAR store: the inner variables
    /// (offsets are inside <see cref="OriginalData"/>). Empty when the payload is a flat blob (synthetic/legacy).
    /// </summary>
    public List<NvramDefaultVariable> DefaultVariables { get; init; } = new();
    public bool HasNestedStore => DefaultVariables.Count > 0;
}

/// <summary>
/// Scans AMI Aptio NVAR stores (CEF5B9A3 / "NVAR" entries with StdDefaults/MfgDefaults under GUID 4599D26F)
/// and EDK2/Insyde $VSS variable stores (0x55AA entries) so Setup default edits stay dual-synced!
/// </summary>
public static class NvramDefaultsStore
{
    private static readonly byte[] EfiVarStoreGuidBytes = UefiGuids.EfiVariableStoreGuid.ToByteArray();
    private static readonly byte[] EfiAuthVarStoreGuidBytes = UefiGuids.EfiAuthVariableStoreGuid.ToByteArray();

    public static List<NvramDefaultRecord> ScanRom(byte[] rom, FfWalker? walker = null)
    {
        var results = new List<NvramDefaultRecord>();
        // GUID-table indices resolve against the end of the store holding the entry (the enclosing FFS
        // file range), not the end of the whole ROM / decoded buffer.
        List<(int Start, int End)>? rawRanges;
        if (walker != null)
        {
            rawRanges = CollectFvFileRanges(walker.Vols);
        }
        else
        {
            try
            {
                var tmp = new FfWalker(rom, null, eagerDecode: false);
                tmp.ScanImage();
                rawRanges = CollectFvFileRanges(tmp.Vols);
            }
            catch
            {
                rawRanges = null;
            }
        }
        ScanAmiNvarStore(rom, romOffsetBase: 0, sectionOffset: -1, hostFileGuid: "", results, rawRanges);
        ScanEdk2VssStore(rom, romOffsetBase: 0, sectionOffset: -1, results);

        if (walker != null)
        {
            foreach (var v in walker.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        if (s.Decoded == null) continue;
                        string hostGuid = f.Guid;
                        var innerRanges = CollectInnerFileRanges(s.Decoded);
                        ScanAmiNvarStore(s.Decoded, romOffsetBase: -1, sectionOffset: s.Off, hostGuid, results, innerRanges);
                        ScanEdk2VssStore(s.Decoded, romOffsetBase: -1, sectionOffset: s.Off, results);
                    }
        }
        // Records found by the raw-ROM scan have no host GUID yet: attribute them to the FFS file whose range
        // holds the payload so live (CEF5B9A3) still ranks before the defaults copy (9221315B).
        if (walker != null)
        {
            foreach (var r in results)
            {
                if (r.Priority != 2 || r.SectionOffset >= 0 || r.RomOffset < 0) continue;
                foreach (var v in walker.Vols)
                {
                    foreach (var f in v.Files)
                    {
                        if (r.RomOffset < f.Off || r.RomOffset >= f.Off + f.Size) continue;
                        r.HostFileGuid = f.Guid;
                        if (f.Guid.Equals(AmiNvarStore.NvramStoreGuid, StringComparison.OrdinalIgnoreCase)) r.Priority = 0;
                        else if (f.Guid.Equals(AmiNvarStore.NvramDefaultsGuid, StringComparison.OrdinalIgnoreCase)) r.Priority = 1;
                        break;
                    }
                    if (r.Priority != 2) break;
                }
            }
        }
        // Live NVRAM store first, defaults copy second, any other host last.
        return results
            .Select((r, i) => (r, i))
            .OrderBy(x => x.r.Priority).ThenBy(x => x.i)
            .Select(x => x.r).ToList();
    }

    private static List<(int Start, int End)> CollectFvFileRanges(IEnumerable<FfVolume> vols)
    {
        var ranges = new List<(int Start, int End)>();
        void Add(FfVolume? v)
        {
            if (v == null) return;
            foreach (var f in v.Files)
            {
                ranges.Add((f.Off, f.Off + (int)f.Size));
                if (f.EmbeddedVol != null) Add(f.EmbeddedVol);
            }
        }
        foreach (var v in vols) Add(v);
        return ranges;
    }

    /// <summary>FFS file ranges inside a decoded section payload (usually an inner FV).</summary>
    private static List<(int Start, int End)> CollectInnerFileRanges(byte[] buf)
    {
        try
        {
            var (ivol, _) = FfWalker.WalkInnerFv(buf);
            if (ivol != null) return CollectFvFileRanges(new[] { ivol });
        }
        catch
        {
            // Not an inner FV (bare section stream/raw store) - fall back to the buffer end.
        }
        return new List<(int Start, int End)>();
    }

    /// <summary>
    /// End offset of the innermost FFS file range holding <paramref name="entryOff"/>, or
    /// <paramref name="fallback"/> when the entry is not inside a known file range.
    /// </summary>
    private static int StoreEndFor(IReadOnlyList<(int Start, int End)>? ranges, int entryOff, int fallback)
    {
        if (ranges != null)
        {
            int best = -1;
            foreach (var (start, end) in ranges)
            {
                if (entryOff < start || entryOff >= end) continue;
                if (best < 0 || end < best) best = end;
            }
            if (best > 0) return best;
        }
        return fallback;
    }

    private static void ScanAmiNvarStore(byte[] buf, int romOffsetBase, int sectionOffset, string hostFileGuid,
        List<NvramDefaultRecord> results, IReadOnlyList<(int Start, int End)>? fileRanges = null)
    {
        int n = buf.Length;
        for (int i = 0; i + 10 <= n; i++)
        {
            if (buf[i] != (byte)'N' || buf[i + 1] != (byte)'V' || buf[i + 2] != (byte)'A' || buf[i + 3] != (byte)'R')
                continue;

            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 4, 2));
            if (size < 10 || i + size > n) continue;

            // Follows next chains to data-only entries (overwritten variables), trims extended headers and
            // resolves downward GUID-table indices against the entry's own store extent (enclosing FFS file).
            int storeEnd = StoreEndFor(fileRanges, i, n);
            var e = AmiNvarStore.ReadEntryAt(buf, i, storeEnd);
            if (e == null) continue;

            string name = e.Name;
            bool isStd = name.Equals("StdDefaults", StringComparison.OrdinalIgnoreCase);
            bool isMfg = name.Equals("MfgDefaults", StringComparison.OrdinalIgnoreCase);
            bool isSetup = name.Equals("Setup", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("CpuSetup", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("SaSetup", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("PchSetup", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("AmdCbsSetup", StringComparison.OrdinalIgnoreCase);
            if (!isStd && !isMfg && !isSetup) continue;

            int dataLen = e.DataLength;
            if (dataLen <= 0) continue;

            int priority = 2;
            if (!string.IsNullOrEmpty(hostFileGuid))
            {
                if (hostFileGuid.Equals(AmiNvarStore.NvramStoreGuid, StringComparison.OrdinalIgnoreCase)) priority = 0;
                else if (hostFileGuid.Equals(AmiNvarStore.NvramDefaultsGuid, StringComparison.OrdinalIgnoreCase)) priority = 1;
            }
            var nested = isStd || isMfg ? AmiNvarStore.ParseNestedVariables(e.Data) : new List<NvramDefaultVariable>();

            results.Add(new NvramDefaultRecord
            {
                StoreKind = "AMI-NVAR",
                Name = name,
                VariableGuid = e.Guid ?? (isStd || isMfg ? UefiGuids.AmiStdDefaultsGuid : Guid.Empty),
                RomOffset = romOffsetBase >= 0 ? romOffsetBase + e.DataOffset : -1,
                SectionOffset = sectionOffset,
                DataOffset = e.DataOffset,
                DataLength = dataLen,
                IsFailsafe = isMfg,
                OriginalData = e.Data,
                HostFileGuid = hostFileGuid,
                Priority = priority,
                DefaultVariables = nested,
            });
            i += size - 1;
        }
    }

    private static void ScanEdk2VssStore(byte[] buf, int romOffsetBase, int sectionOffset, List<NvramDefaultRecord> results)
    {
        int n = buf.Length;
        for (int i = 0; i + 28 <= n; i++)
        {
            bool stdVss = UefiGuids.GuidEquals(buf, i, EfiVarStoreGuidBytes);
            bool authVss = !stdVss && UefiGuids.GuidEquals(buf, i, EfiAuthVarStoreGuidBytes);
            if (!stdVss && !authVss) continue;

            uint storeSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i + 16, 4));
            if (storeSize < 32 || i + storeSize > n) continue;

            int p = i + 28;
            int end = i + (int)storeSize;
            int hdrSize = authVss ? 60 : 32;

            while (p + hdrSize <= end)
            {
                ushort startId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(p, 2));
                if (startId != 0x55AA) break;

                byte state = buf[p + 2];
                int nameSizeOff = authVss ? p + 36 : p + 8;
                int dataSizeOff = authVss ? p + 40 : p + 12;
                int guidOff = authVss ? p + 44 : p + 16;

                uint nameSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(nameSizeOff, 4));
                uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(dataSizeOff, 4));
                if (nameSize < 2 || nameSize > 512 || dataSize > 0x100000) break;
                if (p + hdrSize + nameSize + dataSize > end) break;

                Guid vguid = new(buf.AsSpan(guidOff, 16));
                int nameOff = p + hdrSize;
                int dataOff = nameOff + (int)nameSize;
                string name = Encoding.Unicode.GetString(buf, nameOff, Math.Max(0, (int)nameSize - 2)).TrimEnd('\0');

                if (state == 0x3F && (name.Equals("Setup", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("SystemConfig", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Custom", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CpuSetup", StringComparison.OrdinalIgnoreCase)))
                {
                    results.Add(new NvramDefaultRecord
                    {
                        StoreKind = authVss ? "EDK2-AUTH-VSS" : "EDK2-VSS",
                        Name = name,
                        VariableGuid = vguid,
                        RomOffset = romOffsetBase >= 0 ? romOffsetBase + dataOff : -1,
                        SectionOffset = sectionOffset,
                        DataOffset = dataOff,
                        DataLength = (int)dataSize,
                        IsFailsafe = false,
                        OriginalData = HexUtil.Slice(buf, dataOff, (int)dataSize),
                    });
                }

                p = UefiGuids.Align4(dataOff + (int)dataSize);
            }
            i = end - 1;
        }
    }
}
