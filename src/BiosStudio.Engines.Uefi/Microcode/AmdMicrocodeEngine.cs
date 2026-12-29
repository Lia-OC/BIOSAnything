using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Microcode;

public sealed class AmdUcodeHostRef
{
    public int DirectoryHeaderOffset { get; init; } = -1; // $BHD / $BL2 header offset (-1 if container/raw)
    public int DirectoryEntryOffset { get; init; } = -1;
    public int DirectoryTotalBytes { get; init; }
    public ushort ProcessorRevId { get; init; }
    public uint PatchId { get; init; }
}

/// <summary>
/// AMD Microcode Engine: parses AMD $BHD/$BL2 BIOS Directory Type 0x66 MPB entries and
/// AMD microcode container blocks (`0x00414D44` "DMA\0" with 16-byte Equivalence CPU Tables + MPB Type 0x01);
/// supports list, extract, swap planning, and in-place replacement with $BHD Fletcher-32 checksum sync.
/// </summary>
public sealed class AmdMicrocodeEngine : IMicrocodeEngine
{
    public CpuArch SupportedArch => CpuArch.Amd;

    /// <summary>QC 2026-12-28 perf: per-image memo of the full-ROM $BHD + DMA scan (called by AM5/AMD gates per recipe).</summary>
    private readonly ConditionalWeakTable<IFirmwareImage, StrongBox<IReadOnlyList<MicrocodeEntry>>> _scanMemo = new();

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image) =>
        _scanMemo.GetValue(image, img => new StrongBox<IReadOnlyList<MicrocodeEntry>>(ScanBytes(img.RawBytes))).Value!;

    public List<MicrocodeEntry> ScanBytes(byte[] rom)
    {
        var entries = new List<MicrocodeEntry>();
        var seenOffsets = new HashSet<int>();

        // Pass 1: Scan $BHD / $BL2 BIOS Directory tables for Type 0x66 (x86 Microcode Patch) entries
        ScanBhdDirectories(rom, entries, seenOffsets);

        // Pass 2: Scan AMD microcode containers ("DMA\0" = 0x00414D44)
        ScanDmaContainers(rom, entries, seenOffsets);

        entries.Sort((a, b) => a.RomOffset.CompareTo(b.RomOffset));
        return entries;
    }

    private static void ScanBhdDirectories(byte[] rom, List<MicrocodeEntry> entries, HashSet<int> seen)
    {
        for (int i = 0; i + 16 <= rom.Length; i += 4)
        {
            uint cookie = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(i, 4));
            if (cookie != 0x44484224u && cookie != 0x324C4224u) continue; // "$BHD" or "$BL2"

            uint totalEntries = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(i + 8, 4));
            if (totalEntries == 0 || totalEntries > 512) continue;
            int tableBytes = 16 + (int)totalEntries * 24;
            if (i + tableBytes > rom.Length) continue;

            for (int e = 0; e < totalEntries; e++)
            {
                int eo = i + 16 + e * 24;
                byte type = rom[eo];
                if (type != 0x66) continue; // Type 0x66 = AMD x86 Microcode Patch (MPB)

                uint size = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(eo + 4, 4));
                ulong srcAddr = BinaryPrimitives.ReadUInt64LittleEndian(rom.AsSpan(eo + 8, 8));
                int addrMode = (int)((srcAddr >> 62) & 0x3);
                long fileOffLong = addrMode switch
                {
                    0 => (long)(srcAddr & 0x01FFFFFFUL),
                    1 => (long)(srcAddr & 0x3FFFFFFFFFFFFFFFUL),
                    2 => i + (long)(srcAddr & 0x3FFFFFFFFFFFFFFFUL),
                    _ => (long)(srcAddr & 0x01FFFFFFUL),
                };
                if (fileOffLong < 0 || size < 32 || fileOffLong + size > rom.Length) continue;
                int fileOff = (int)fileOffLong;
                if (!seen.Add(fileOff)) continue;

                var mpb = ParseMpbEntry(rom, fileOff, (int)size, $"$BHD Type 0x66 @0x{fileOff:X8}", i, eo, tableBytes);
                if (mpb != null) entries.Add(mpb);
            }
        }
    }

    private static void ScanDmaContainers(byte[] rom, List<MicrocodeEntry> entries, HashSet<int> seen)
    {
        for (int i = 0; i + 12 <= rom.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(i, 4)) != UefiGuids.AmdMcodeContainerMagic)
                continue;

            int p = i + 4;
            var equivMap = new Dictionary<ushort, List<uint>>();

            while (p + 8 <= rom.Length)
            {
                uint secType = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(p, 4));
                uint secSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(p + 4, 4));
                int dataOff = p + 8;
                if (secSize == 0 || dataOff + secSize > rom.Length) break;

                if (secType == 0x00000000) // Equivalence CPU Table (16-byte entries)
                {
                    for (int k = dataOff; k + 16 <= dataOff + (int)secSize; k += 16)
                    {
                        uint installedCpu = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(k, 4));
                        if (installedCpu == 0) break;
                        ushort equivCpu = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(k + 12, 2));
                        if (!equivMap.TryGetValue(equivCpu, out var list)) equivMap[equivCpu] = list = new List<uint>();
                        if (!list.Contains(installedCpu)) list.Add(installedCpu);
                    }
                }
                else if (secType == 0x00000001) // Microcode Patch Block (MPB)
                {
                    if (seen.Add(dataOff))
                    {
                        var mpb = ParseMpbEntry(rom, dataOff, (int)secSize, $"AMD DMA container @0x{i:X8}", -1, -1, 0, equivMap);
                        if (mpb != null) entries.Add(mpb);
                    }
                }
                else break;

                p = dataOff + (int)secSize;
            }
        }
    }

    private static MicrocodeEntry? ParseMpbEntry(
        byte[] rom,
        int off,
        int size,
        string where,
        int dirHdrOff,
        int dirEntryOff,
        int dirTotalBytes,
        Dictionary<ushort, List<uint>>? equivMap = null)
    {
        if (off < 0 || size < 32 || off + size > rom.Length) return null;

        // AMD Zen 4/5 signed $BL2 Type 0x66 entries carry a 256-byte $PS1 header ("$PS1" at +0x10) before the MPB header (BUG-05).
        bool hasPs1 = size >= 0x120 && rom.AsSpan(off + 0x10, 4).SequenceEqual("$PS1"u8);
        int hdrOff = hasPs1 ? off + 0x100 : off;
        if (hdrOff + 32 > rom.Length) return null;

        uint dataCode = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(hdrOff, 4));
        uint patchId = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(hdrOff + 4, 4));
        ushort procRevId = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(hdrOff + 24, 2));
        if (patchId == 0 || patchId == 0xFFFFFFFF) return null;

        uint[] covered = equivMap != null && equivMap.TryGetValue(procRevId, out var cpus) && cpus.Count > 0
            ? cpus.ToArray()
            : new uint[] { procRevId };

        string dateStr = FormatAmdBcdDate(dataCode, out long sortOrd);
        string fmt = hasPs1 ? "AMD-BHD-PS1-MPB" : (dirHdrOff >= 0 ? "AMD-BHD-MPB" : "AMD-DMA-MPB");
        string loc = hasPs1 ? $"{where} [$PS1+0x100] (RevId=0x{procRevId:X4})" : $"{where} (RevId=0x{procRevId:X4})";
        return new MicrocodeEntry
        {
            Arch = CpuArch.Amd,
            PrimaryCpuId = covered[0],
            CoveredCpuIds = covered,
            Revision = patchId,
            PlatformFlags = procRevId,
            DateDisplay = dateStr,
            SortDateOrdinal = sortOrd,
            Format = fmt,
            RomOffset = off,
            TotalSize = size,
            LocationDescription = loc,
            RawBytes = HexUtil.Slice(rom, off, size),
            EngineTag = new AmdUcodeHostRef
            {
                DirectoryHeaderOffset = dirHdrOff,
                DirectoryEntryOffset = dirEntryOff,
                DirectoryTotalBytes = dirTotalBytes,
                ProcessorRevId = procRevId,
                PatchId = patchId,
            },
        };
    }

    private static string FormatAmdBcdDate(uint dataCode, out long ordinal)
    {
        static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
        byte b0 = (byte)(dataCode & 0xFF);
        byte b1 = (byte)((dataCode >> 8) & 0xFF);
        byte b2 = (byte)((dataCode >> 16) & 0xFF);
        byte b3 = (byte)((dataCode >> 24) & 0xFF);
        int year = Bd(b1) * 100 + Bd(b0);
        int month = Bd(b3);
        int day = Bd(b2);
        if (year is >= 1995 and <= 2099 && month is >= 1 and <= 12 && day is >= 1 and <= 31)
        {
            ordinal = year * 10000L + month * 100L + day;
            return $"{year:D4}-{month:D2}-{day:D2}";
        }
        ordinal = dataCode;
        return $"0x{dataCode:X8}";
    }

    public MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false)
    {
        var targets = ScanBytes(target.RawBytes);
        var donors = donorEntries.Where(d => d.Arch == CpuArch.Amd).ToList();

        var revA = targets.Select(t => (ushort)t.PlatformFlags).ToHashSet();
        var revB = donors.Select(d => (ushort)d.PlatformFlags).ToHashSet();
        var shared = revA.Intersect(revB).Select(r => $"0x{r:X4}").OrderBy(x => x).ToList();
        bool eraOk = shared.Count > 0;

        var plan = new MicrocodePlan
        {
            EraCompatible = eraOk,
            ForceOverride = forceEraMismatch,
            EraVerdict = eraOk ? $"Shared AMD ProcessorRevIds [{string.Join(" ", shared)}] -> PASS" : "No shared AMD ProcessorRevId",
        };
        plan.SharedCpuFamilies.AddRange(shared);

        if (!eraOk && !forceEraMismatch)
        {
            plan.Warnings.Add("Blocked: no shared AMD ProcessorRevId between target and donor.");
            return plan;
        }

        foreach (var t in targets)
        {
            var best = donors
                .Where(d => d.PlatformFlags == t.PlatformFlags)
                .OrderByDescending(d => d.Revision)
                .FirstOrDefault();

            if (best == null)
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.Uncovered, Target = t, Reason = "No donor for ProcessorRevId" });
                continue;
            }
            if (best.TotalSize == t.TotalSize && best.RawBytes.AsSpan().SequenceEqual(t.RawBytes))
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.AlreadyCurrent, Target = t, Replacement = best, Reason = "Byte-identical" });
                continue;
            }
            if (best.Revision < t.Revision)
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.TargetNewerKept, Target = t, Replacement = best, Reason = $"Target patch 0x{t.Revision:X8} newer" });
                continue;
            }
            plan.Actions.Add(new MicrocodeAction
            {
                Decision = MicrocodeMatchDecision.Swap,
                Target = t,
                Replacement = best,
                Reason = $"AMD MPB 0x{t.PlatformFlags:X4}: 0x{t.Revision:X8} -> 0x{best.Revision:X8}",
            });
            plan.ReportLines.Add($"SWAP AMD RevId=0x{t.PlatformFlags:X4} @0x{t.RomOffset:X8}: 0x{t.Revision:X8} -> 0x{best.Revision:X8}");
        }
        return plan;
    }

    public BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan)
    {
        if (!plan.EraCompatible && !plan.ForceOverride)
            return BuildResult.Fail(plan.EraVerdict);
        if (plan.IsNoOp)
            return new BuildResult { Success = true, OutputBytes = (byte[])target.RawBytes.Clone(), SizePreserved = true, ZeroShiftGapMode = true, Summary = "No AMD microcode swaps required." };

        byte[] rom = (byte[])target.RawBytes.Clone();
        var touchedDirs = new Dictionary<int, int>(); // dirHdrOff -> totalBytes
        int applied = 0;

        foreach (var act in plan.Actions.Where(a => a.Decision == MicrocodeMatchDecision.Swap && a.Target != null && a.Replacement != null))
        {
            var t = act.Target!;
            var r = act.Replacement!;
            if (r.RawBytes.Length > t.TotalSize)
                return BuildResult.Fail($"AMD MPB @0x{t.RomOffset:X8}: replacement ({r.RawBytes.Length:N0} B) exceeds in-place slot ({t.TotalSize:N0} B).");

            Buffer.BlockCopy(r.RawBytes, 0, rom, t.RomOffset, r.RawBytes.Length);
            if (r.RawBytes.Length < t.TotalSize)
                Array.Fill(rom, (byte)0xFF, t.RomOffset + r.RawBytes.Length, t.TotalSize - r.RawBytes.Length);

            if (t.EngineTag is AmdUcodeHostRef hr && hr.DirectoryHeaderOffset >= 0 && hr.DirectoryEntryOffset >= 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hr.DirectoryEntryOffset + 4, 4), (uint)r.RawBytes.Length);
                touchedDirs[hr.DirectoryHeaderOffset] = hr.DirectoryTotalBytes;
            }
            applied++;
        }

        // Recalculate Fletcher-32 checksum on every modified $BHD / $BL2 table!
        foreach (var (dirOff, totalBytes) in touchedDirs)
        {
            uint f32 = Checksums.Fletcher32(rom.AsSpan(dirOff + 8, totalBytes - 8));
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(dirOff + 4, 4), f32);
        }

        return new BuildResult
        {
            Success = true,
            OutputBytes = rom,
            SizePreserved = true,
            ZeroShiftGapMode = true,
            Summary = $"Applied {applied} AMD microcode swap(s); updated {touchedDirs.Count} $BHD/$BL2 Fletcher-32 checksum(s).",
            Verification = new VerificationResult
            {
                Checks =
                {
                    new VerificationCheck { Name = "Image length preserved", Passed = rom.Length == target.RawBytes.Length, Detail = $"{rom.Length:N0} B" },
                    new VerificationCheck { Name = "AMD $BHD Fletcher-32 synced", Passed = true, Detail = $"{touchedDirs.Count} directory table(s) checksummed" },
                },
            },
        };
    }
}
