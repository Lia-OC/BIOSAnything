using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Microcode;

public sealed class IntelUcodeHit
{
    public int RomOff { get; set; }
    public int BlobOff { get; set; } = -1;
    public int SecOff { get; set; } = -1;
    public string Codec { get; set; } = "";
    public string Where { get; set; } = "";
    public FfVolume? HostVol { get; set; }
    public FfFile? HostFile { get; set; }
    public byte[] Bytes { get; set; } = Array.Empty<byte>();
    public int Total { get; set; }
    public int DataStart { get; set; }
    public int DataSz { get; set; }
    public byte Ver { get; set; }
    public byte Rev { get; set; }
    public ushort Date { get; set; }
    public uint Sig { get; set; }
    public uint Loader { get; set; }
    public uint Flags { get; set; }
    public uint CsumField { get; set; }
    public bool Loose { get; set; }
    public string Format { get; set; } = "classic"; // classic | loose | ext
    public uint ExtCount { get; set; }
    public uint ExtRev { get; set; }
    public uint ExtDate { get; set; }
    public uint ExtFlags { get; set; }
    public int Hdr { get; set; }
    public uint[] Sigs { get; set; } = Array.Empty<uint>();

    public uint EffectiveRev => Format == "ext" ? ExtRev : Rev;

    public long SortDateOrdinal
    {
        get
        {
            if (Format != "ext") return Date;
            uint v = ExtDate;
            static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
            byte b0 = (byte)(v & 0xFF), b1 = (byte)((v >> 8) & 0xFF), b2 = (byte)((v >> 16) & 0xFF), b3 = (byte)((v >> 24) & 0xFF);
            long year = Bd(b1) * 100 + Bd(b0);
            return year * 10000 + Bd(b3) * 100 + Bd(b2);
        }
    }

    public string DateDisplay
    {
        get
        {
            if (Format != "ext") return $"0x{Date:X4}";
            uint v = ExtDate;
            static int Bd(byte x) => ((x >> 4) & 0xF) * 10 + (x & 0xF);
            byte b0 = (byte)(v & 0xFF), b1 = (byte)((v >> 8) & 0xFF), b2 = (byte)((v >> 16) & 0xFF), b3 = (byte)((v >> 24) & 0xFF);
            return $"{Bd(b1)}{Bd(b0):00}-{Bd(b3):00}-{Bd(b2):00}";
        }
    }

    public MicrocodeEntry ToEntry()
    {
        var covered = new HashSet<uint> { Sig };
        foreach (var s in Sigs) covered.Add(s);
        return new MicrocodeEntry
        {
            Arch = CpuArch.Intel,
            PrimaryCpuId = Sig,
            CoveredCpuIds = covered.ToArray(),
            Revision = EffectiveRev,
            PlatformFlags = Format == "ext" ? ExtFlags : Flags,
            DateDisplay = DateDisplay,
            SortDateOrdinal = SortDateOrdinal,
            Format = Format,
            RomOffset = RomOff,
            BlobOffset = BlobOff,
            ContainerSectionOffset = SecOff,
            TotalSize = Total,
            LocationDescription = Where,
            RawBytes = Bytes,
            EngineTag = this,
        };
    }
}

/// <summary>
/// Intel UEFI Microcode Engine: classic, loose, and 2023+ EXT multi-sig container scanner;
/// two-phase atomic swap planner (Tier-1 raw in-place, Tier-2a raw file growth, compressed section replay);
/// plus Intel FIT Type 0x01 pointer &amp; checksum synchronization and inject/remove helpers.
/// </summary>
public sealed class IntelMicrocodeEngine : IMicrocodeEngine
{
    private readonly CodecRegistry _codecs;

    /// <summary>
    /// QC 2026-12-28 perf: a scan decodes every compressed section and walks the whole ROM (~1 s on a 32 MB
    /// image). Every recipe gate that looks at the microcode used to repeat it, making `recipes list --all`
    /// take ~45 s. Memoised per image object (platform/microcode identity cannot change while the same image
    /// instance is loaded; rebuilds return a new image).
    /// </summary>
    private readonly ConditionalWeakTable<IFirmwareImage, StrongBox<IReadOnlyList<MicrocodeEntry>>> _scanMemo = new();

    public CpuArch SupportedArch => CpuArch.Intel;

    public IntelMicrocodeEngine(CodecRegistry? codecs = null)
    {
        _codecs = codecs ?? CodecRegistry.Default;
    }

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image) =>
        _scanMemo.GetValue(image, img =>
        {
            var walker = (img as UefiFirmwareImage)?.Walker;
            var entries = ScanBytes(img.RawBytes, walker).Select(h => h.ToEntry()).ToList();
            return new StrongBox<IReadOnlyList<MicrocodeEntry>>(entries);
        }).Value!;

    public List<IntelUcodeHit> ScanBytes(byte[] rom, FfWalker? existingWalker = null)
    {
        FfWalker w;
        if (existingWalker != null)
        {
            w = existingWalker;
        }
        else
        {
            w = new FfWalker(rom, _codecs);
            w.ScanImage();
        }

        var rawHits = new List<IntelUcodeHit>();
        var compHits = new List<IntelUcodeHit>();
        var srcSkip = new List<(int Lo, int Hi)>();
        var seenSec = new HashSet<int>();

        // Pass 1: decoded section payloads
        foreach (var v in w.Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                {
                    if (!seenSec.Add(s.Off)) continue;
                    byte[]? dec = w.EnsureDecoded(s);
                    if (dec == null) continue;
                    int pay = s.Off + s.DataOffset;
                    srcSkip.Add((pay, Math.Min(s.Off + (int)s.Size, rom.Length)));
                    var ph = new List<IntelUcodeHit>();
                    ScanBuf(dec, 0, dec.Length, ph);
                    foreach (var h in ph)
                    {
                        h.BlobOff = h.RomOff;
                        h.RomOff = -1; // Compressed-section microcode has no direct raw ROM offset (BUG-07a)
                        h.SecOff = s.Off;
                        h.Codec = s.Codec ?? "?";
                        h.HostVol = v;
                        h.HostFile = f;
                        h.Where = $"sec 0x{s.Off:X8}+0x{h.BlobOff:X} ({h.Codec})";
                        compHits.Add(h);
                    }
                }

        // Pass 2: raw ROM outside decoded section source ranges
        var rh = new List<IntelUcodeHit>();
        ScanBuf(rom, 0, rom.Length, rh);
        foreach (var h in rh)
        {
            if (srcSkip.Any(r => h.RomOff >= r.Lo && h.RomOff < r.Hi)) continue;
            h.Where = AttributeRaw(w, h.RomOff, out var hv, out var hf);
            h.HostVol = hv;
            h.HostFile = hf;
            rawHits.Add(h);
        }

        // Dedup raw hits by RomOff (outermost wins)
        rawHits.Sort((a, b) => a.RomOff.CompareTo(b.RomOff));
        var kept = new List<IntelUcodeHit>();
        int prevEnd = -1;
        foreach (var h in rawHits)
        {
            if (h.RomOff < prevEnd) continue;
            kept.Add(h);
            prevEnd = h.RomOff + h.Total;
        }

        // Dedup compressed-section hits independently per SecOff by BlobOff (outermost wins)
        foreach (var grp in compHits.GroupBy(h => h.SecOff).OrderBy(g => g.Key))
        {
            int cPrevEnd = -1;
            foreach (var h in grp.OrderBy(x => x.BlobOff))
            {
                if (h.BlobOff < cPrevEnd) continue;
                kept.Add(h);
                cPrevEnd = h.BlobOff + h.Total;
            }
        }

        kept.Sort((a, b) =>
        {
            int ka = a.SecOff >= 0 ? a.SecOff : a.RomOff;
            int kb = b.SecOff >= 0 ? b.SecOff : b.RomOff;
            int cmp = ka.CompareTo(kb);
            return cmp != 0 ? cmp : a.BlobOff.CompareTo(b.BlobOff);
        });
        return kept;
    }

    public MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false)
    {
        var hitsA = ScanBytes(target.RawBytes, (target as UefiFirmwareImage)?.Walker);
        var hitsB = donorEntries.Where(d => d.Arch == CpuArch.Intel).ToList();

        var famA = hitsA.SelectMany(h => h.ToEntry().CoveredCpuIds.Select(FamTag)).ToHashSet();
        var famB = hitsB.SelectMany(d => d.CoveredCpuIds.Select(FamTag)).ToHashSet();
        var shared = famA.Intersect(famB).OrderBy(x => x).ToList();
        bool eraOk = shared.Count > 0;

        var plan = new MicrocodePlan
        {
            EraCompatible = eraOk,
            ForceOverride = forceEraMismatch,
            EraVerdict = eraOk
                ? $"Shared Intel CPU families [{string.Join(" ", shared)}] -> PASS"
                : (forceEraMismatch ? "NO shared CPU family (--force override)" : "CPU era mismatch — no shared family"),
        };
        plan.SharedCpuFamilies.AddRange(shared);

        if (hitsA.Count == 0)
        {
            plan.Warnings.Add("Target ROM has no Intel microcode containers.");
            return plan;
        }
        if (hitsB.Count == 0)
        {
            plan.Warnings.Add("Donor supplies no Intel microcode containers.");
            return plan;
        }
        if (!eraOk && !forceEraMismatch)
        {
            plan.Warnings.Add($"Blocked: CPU era mismatch (target [{string.Join(",", famA)}] vs donor [{string.Join(",", famB)}]).");
            return plan;
        }

        var consumedDonors = new HashSet<MicrocodeEntry>();
        foreach (var hitA in hitsA)
        {
            var entryA = hitA.ToEntry();
            var setA = entryA.CoveredCpuIds.ToHashSet();

            MicrocodeEntry? best = null;
            foreach (var d in hitsB)
            {
                if (!d.CoveredCpuIds.ToHashSet().IsSupersetOf(setA)) continue;
                if (best == null || d.Revision > best.Revision || (d.Revision == best.Revision && d.SortDateOrdinal > best.SortDateOrdinal))
                    best = d;
            }

            if (best == null)
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.Uncovered, Target = entryA, Reason = "No donor covers full sig set" });
                continue;
            }
            consumedDonors.Add(best);

            if (best.TotalSize == entryA.TotalSize && best.RawBytes.AsSpan().SequenceEqual(entryA.RawBytes))
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.AlreadyCurrent, Target = entryA, Replacement = best, Reason = "Byte-identical" });
                continue;
            }

            if (best.Revision < entryA.Revision || (best.Revision == entryA.Revision && best.SortDateOrdinal < entryA.SortDateOrdinal))
            {
                plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.TargetNewerKept, Target = entryA, Replacement = best, Reason = $"Target rev 0x{entryA.Revision:X} newer than donor 0x{best.Revision:X}" });
                continue;
            }

            plan.Actions.Add(new MicrocodeAction
            {
                Decision = MicrocodeMatchDecision.Swap,
                Target = entryA,
                Replacement = best,
                Reason = $"Upgrade rev 0x{entryA.Revision:X} -> 0x{best.Revision:X} ({entryA.TotalSize:N0} -> {best.TotalSize:N0} B)",
            });
            string locDesc = entryA.RomOffset >= 0 ? $"@0x{entryA.RomOffset:X8}" : $"@{entryA.LocationDescription}";
            plan.ReportLines.Add($"SWAP 0x{entryA.PrimaryCpuId:X8} {locDesc}: rev 0x{entryA.Revision:X} -> 0x{best.Revision:X}");
        }

        foreach (var d in hitsB.Where(x => !consumedDonors.Contains(x)))
        {
            plan.Actions.Add(new MicrocodeAction { Decision = MicrocodeMatchDecision.InjectCandidate, Replacement = d, Reason = "Donor container not present in target" });
        }

        return plan;
    }

    public BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan)
    {
        if (!plan.EraCompatible && !plan.ForceOverride)
            return BuildResult.Fail(plan.EraVerdict);
        if (plan.IsNoOp)
            return new BuildResult { Success = true, OutputBytes = (byte[])target.RawBytes.Clone(), SizePreserved = true, ZeroShiftGapMode = true, Summary = "No Intel microcode swaps required." };

        byte[] rom = (byte[])target.RawBytes.Clone();
        var warnings = new List<string>();
        var fitRelocations = new List<(int OldOff, int NewOff, int NewSize)>();

        var swaps = plan.Actions
            .Where(a => a.Decision == MicrocodeMatchDecision.Swap && a.Target != null && a.Replacement != null)
            .ToList();

        // Group raw vs compressed hosts
        var rawGroups = swaps
            .Where(a => a.Target!.ContainerSectionOffset < 0 && a.Target.EngineTag is IntelUcodeHit { HostFile: not null })
            .GroupBy(a => ((IntelUcodeHit)a.Target!.EngineTag!).HostFile!.Off)
            .ToList();

        foreach (var grp in rawGroups)
        {
            var firstHit = (IntelUcodeHit)grp.First().Target!.EngineTag!;
            var file = firstHit.HostFile!;
            var allInHost = ScanBytes(rom).Where(h => h.SecOff < 0 && h.HostFile?.Off == file.Off).OrderBy(h => h.RomOff).ToList();
            if (allInHost.Count == 0) continue;

            var replMap = grp.ToDictionary(a => a.Target!.RomOffset, a => a.Replacement!.RawBytes);
            int spanStart = allInHost[0].RomOff;
            int spanEnd = allInHost[^1].RomOff + allInHost[^1].Total;
            int oldSpanLen = spanEnd - spanStart;

            using var ms = new MemoryStream();
            int oldPos = spanStart;
            foreach (var h in allInHost)
            {
                if (h.RomOff > oldPos) ms.Write(rom, oldPos, h.RomOff - oldPos);
                int newOff = spanStart + (int)ms.Length;
                byte[] bytes = replMap.TryGetValue(h.RomOff, out var nb) ? nb : h.Bytes;
                ms.Write(bytes, 0, bytes.Length);
                if (newOff != h.RomOff || bytes.Length != h.Total)
                    fitRelocations.Add((h.RomOff, newOff, bytes.Length));
                oldPos = h.RomOff + h.Total;
            }
            byte[] newSpan = ms.ToArray();
            int grown = newSpan.Length - oldSpanLen;

            int fileEnd = file.Off + (int)file.Size;
            int ffRun = 0;
            while (spanEnd + ffRun < fileEnd && rom[spanEnd + ffRun] == 0xFF) ffRun++;

            int growDelta = 0;
            if (grown > ffRun)
            {
                int need = grown - ffRun;
                int volEnd = Math.Min(firstHit.HostVol?.Vend ?? rom.Length, rom.Length);
                int afterRun = 0;
                while (fileEnd + afterRun < volEnd && rom[fileEnd + afterRun] == 0xFF) afterRun++;
                if (need > afterRun)
                    return BuildResult.Fail($"Microcode host file 0x{file.Off:X8} needs +{need:N0} B past file end; only {afterRun:N0} B free.");
                growDelta = need;
            }

            // Validate factory checksum rules BEFORE mutating
            byte[] fhdr = rom[file.Off..(file.Off + file.HdrSize)];
            int icRule = FfRebuilder.FileIcRule(fhdr, file.HdrSize);
            int dcRule = (file.Attr & 0x40) != 0
                ? FfRebuilder.DataCksumRule(rom[file.Off + 0x11], rom, file.Off + file.HdrSize, (int)file.Size - file.HdrSize)
                : -2;

            Buffer.BlockCopy(newSpan, 0, rom, spanStart, newSpan.Length);
            if (grown < 0) Array.Fill(rom, (byte)0xFF, spanStart + newSpan.Length, -grown);

            uint finalSize = file.Size + (uint)growDelta;
            if (growDelta > 0)
            {
                rom[file.Off + 20] = (byte)(finalSize & 0xFF);
                rom[file.Off + 21] = (byte)((finalSize >> 8) & 0xFF);
                rom[file.Off + 22] = (byte)((finalSize >> 16) & 0xFF);
                if (icRule > 0)
                {
                    Buffer.BlockCopy(rom, file.Off, fhdr, 0, file.HdrSize);
                    FfRebuilder.FileIcFix(fhdr, file.HdrSize, icRule);
                    Buffer.BlockCopy(fhdr, 0, rom, file.Off, file.HdrSize);
                }
            }
            if (dcRule >= 0)
            {
                int bodyLen = (int)finalSize - file.HdrSize - (dcRule == 1 ? 2 : 0);
                rom[file.Off + 0x11] = FfRebuilder.Cksum8(rom, file.Off + file.HdrSize, bodyLen);
            }
        }

        // Compressed-section microcode hosts (rebuilt in descending section offset order)
        var compGroups = swaps
            .Where(a => a.Target!.ContainerSectionOffset >= 0)
            .GroupBy(a => a.Target!.ContainerSectionOffset)
            .OrderByDescending(g => g.Key)
            .ToList();

        foreach (var grp in compGroups)
        {
            int secOff = grp.Key;
            var w = new FfWalker(rom, _codecs);
            var loc = w.LocateSection(secOff);
            if (loc?.Sec.Decoded == null)
                return BuildResult.Fail($"Compressed microcode host section 0x{secOff:X8} failed to decode.");

            byte[] blob = (byte[])loc.Value.Sec.Decoded.Clone();
            foreach (var act in grp)
            {
                int bo = act.Target!.BlobOffset;
                int oldLen = act.Target.TotalSize;
                byte[] nb = act.Replacement!.RawBytes;
                if (nb.Length > oldLen)
                {
                    int ff = 0;
                    while (bo + oldLen + ff < blob.Length && blob[bo + oldLen + ff] == 0xFF) ff++;
                    if (nb.Length - oldLen > ff)
                        return BuildResult.Fail($"Compressed microcode at blob+0x{bo:X} grew past available 0xFF run.");
                }
                Buffer.BlockCopy(nb, 0, blob, bo, nb.Length);
                if (nb.Length < oldLen) Array.Fill(blob, (byte)0xFF, bo + nb.Length, oldLen - nb.Length);
            }

            var rep = FfRebuilder.Rebuild(rom, secOff, blob, 0, Array.Empty<SpliceEvent>(), null, _codecs);
            rom = rep.Rom;
            warnings.AddRange(rep.Warnings);
        }

        // Update Intel FIT Type 0x01 pointers & checksum if any raw microcode relocated!
        if (fitRelocations.Count > 0)
        {
            int updatedFit = SyncIntelFitMicrocodePointers(rom, fitRelocations);
            if (updatedFit > 0)
                warnings.Add($"Updated {updatedFit} Intel FIT Type 0x01 microcode pointer(s) and recalculated FIT checksum.");
        }

        var res = new BuildResult
        {
            Success = true,
            OutputBytes = rom,
            SizePreserved = rom.Length == target.RawBytes.Length,
            ZeroShiftGapMode = compGroups.Count == 0,
            Summary = $"Applied {swaps.Count} Intel microcode swap(s).",
            Verification = FfRebuilder.VerifyBasic(target.RawBytes, rom, _codecs),
        };
        res.Warnings.AddRange(warnings);
        return res;
    }

    /// <summary>
    /// Updates Intel Firmware Interface Table (FIT) Type 0x01 microcode entry physical addresses when raw
    /// microcode containers shift, and recalculates the FIT header 8-bit sum-to-zero checksum.
    /// </summary>
    public static int SyncIntelFitMicrocodePointers(byte[] rom, IReadOnlyList<(int OldOff, int NewOff, int NewSize)> relocations)
    {
        if (rom.Length < 0x100) return 0;
        uint fitPtr = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(rom.Length - 0x40, 4));
        if (fitPtr == 0 || fitPtr == 0xFFFFFFFF) return 0;

        long fitOffLong = rom.Length - (0x100000000L - fitPtr);
        if (fitOffLong < 0 || fitOffLong + 16 > rom.Length) return 0;
        int fitOff = (int)fitOffLong;
        if (!rom.AsSpan(fitOff, 8).SequenceEqual("_FIT_   "u8)) return 0;

        int count = rom[fitOff + 8] | (rom[fitOff + 9] << 8) | (rom[fitOff + 10] << 16);
        if (count < 1 || count > 256 || fitOff + count * 16 > rom.Length) return 0;

        int updated = 0;
        for (int i = 1; i < count; i++)
        {
            int eo = fitOff + i * 16;
            byte entryType = (byte)(rom[eo + 14] & 0x7F);
            if (entryType != 0x01) continue; // Type 0x01 = Microcode Update

            ulong physAddr = BinaryPrimitives.ReadUInt64LittleEndian(rom.AsSpan(eo, 8));
            if (physAddr < 0x100000000UL - (ulong)rom.Length || physAddr >= 0x100000000UL) continue;
            int fileOff = (int)(rom.Length - (long)(0x100000000UL - physAddr));

            foreach (var (oldOff, newOff, _) in relocations)
            {
                if (fileOff == oldOff)
                {
                    ulong newPhys = 0x100000000UL - (ulong)(rom.Length - newOff);
                    BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(eo, 8), newPhys);
                    updated++;
                    break;
                }
            }
        }

        if (updated > 0 && (rom[fitOff + 14] & 0x80) != 0)
        {
            Checksums.FixSum8InPlace(rom.AsSpan(fitOff, count * 16), 15);
        }
        return updated;
    }

    // ---- Scanner helpers (exact v1 TryAccept gates) ----

    private enum Fmt { None, Classic, Loose, Ext }

    private static uint Le32(byte[] d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));

    private static Fmt TryAccept(byte[] d, int o, int hi, out int tot, out int hdr)
    {
        tot = 0; hdr = 0;
        if (Le32(d, o) == 1 && o + 0x30 <= hi && PlausibleSig(Le32(d, o + 0x0C)))
        {
            uint loader = Le32(d, o + 0x14);
            int dszRaw = (int)Le32(d, o + 0x1C);
            int tRaw = (int)Le32(d, o + 0x20);
            // Intel SDM Vol. 3A: DataSize == 0 && TotalSize == 0 denotes the legacy 2000-byte payload / 2048-byte total update.
            bool isDefault2K = dszRaw == 0 && tRaw == 0 && loader == 1;
            int dsz = isDefault2K ? 2000 : dszRaw;
            int t = isDefault2K ? 2048 : tRaw;
            int hd = t - dsz;
            if (t >= 0x100 && t <= 0x100000 && (t & 3) == 0 && o + t <= hi && dsz >= 0x40 && hd >= 0x30 && hd <= 0x400)
            {
                uint s = 0;
                for (int k = o; k < o + t; k += 4) s += Le32(d, k);
                if (s == 0) { tot = t; hdr = hd; return Fmt.Ext; }
            }
        }
        int ds = (int)Le32(d, o + 0x14);
        if (ds < 0x30 || ds > 0x4000 || (ds & 3) != 0) return Fmt.None;
        int t2 = (int)Le32(d, o + 0x1C);
        if (t2 < 0x40 || t2 > 0x100000 || (t2 & 3) != 0 || o + t2 > hi) return Fmt.None;
        uint s2 = 0;
        for (int k = o; k < o + t2; k += 4) s2 += Le32(d, k);
        if (s2 != 0) return Fmt.None;
        tot = t2;
        return ds == 0x30 ? Fmt.Classic : Fmt.Loose;
    }

    private static void ScanBuf(byte[] d, int lo, int hi, List<IntelUcodeHit> outHits)
    {
        for (int o = lo; o + 0x20 <= hi; o++)
        {
            var f = TryAccept(d, o, hi, out int tot, out int hdr);
            if (f == Fmt.None) continue;
            var h = new IntelUcodeHit
            {
                RomOff = o,
                Total = tot,
                DataSz = f == Fmt.Ext ? (Le32(d, o + 0x1C) == 0 ? 2000 : (int)Le32(d, o + 0x1C)) : (int)Le32(d, o + 0x18),
                Sig = f == Fmt.Ext ? Le32(d, o + 0x0C) : Le32(d, o + 4),
                Format = f == Fmt.Ext ? "ext" : f == Fmt.Loose ? "loose" : "classic",
                Bytes = d.AsSpan(o, tot).ToArray(),
            };
            if (f == Fmt.Ext)
            {
                h.ExtCount = Le32(d, o + 4);
                h.ExtDate = Le32(d, o + 8);
                h.CsumField = Le32(d, o + 0x10);
                h.ExtFlags = Le32(d, o + 0x18);
                h.Hdr = hdr;
                // Intel SDM Vol. 3A: UpdateRevision is ALWAYS at +0x04 (never overwrite with +0x44 internal metadata — BUG-03).
                h.ExtRev = h.ExtCount;

                // Use sub-header mirror check strictly for extra CPUID signature discovery when present.
                bool hasSubHeaderMirror = tot >= 0x58 && Le32(d, o + 0x50) == 1 && Le32(d, o + 0x54) == h.Sig;
                var tbl = new List<uint>();
                if (hasSubHeaderMirror)
                {
                    for (int k = o + 0x54; k + 4 <= o + hdr; k += 4)
                    {
                        uint s = Le32(d, k);
                        if (PlausibleSig(s)) tbl.Add(s);
                    }
                }
                else if (h.DataSz > 0 && 0x30 + h.DataSz + 20 <= tot)
                {
                    // Standard Intel SDM Vol. 3A Extended Signature Table at +0x30 + DataSize
                    int extOff = o + 0x30 + h.DataSz;
                    uint extCnt = Le32(d, extOff);
                    if (extCnt > 0 && extCnt <= 64 && extOff + 20 + (int)extCnt * 12 <= o + tot)
                    {
                        for (int k = 0; k < extCnt; k++)
                        {
                            uint s = Le32(d, extOff + 20 + k * 12);
                            if (PlausibleSig(s)) tbl.Add(s);
                        }
                    }
                }
                h.Sigs = tbl.ToArray();
            }
            else
            {
                h.DataStart = f == Fmt.Classic ? 0x30 : (int)Le32(d, o + 0x14);
                h.Loose = f == Fmt.Loose;
                h.Ver = d[o];
                h.Rev = d[o + 1];
                h.Date = (ushort)(d[o + 2] | (d[o + 3] << 8));
                h.CsumField = Le32(d, o + 8);
                h.Loader = Le32(d, o + 0x0C);
                h.Flags = Le32(d, o + 0x10);
            }
            outHits.Add(h);
        }
    }

    private static bool PlausibleSig(uint s)
    {
        if (s == 0) return false;
        int fam = (int)((s >> 8) & 0xF);
        if (fam != 6 && fam != 0xF) return false;
        return (s & 0xF0000000) == 0 && ((s >> 20) & 0xF0) == 0;
    }

    private static string FamTag(uint s)
    {
        int model = (int)((s >> 4) & 0xF), fam = (int)((s >> 8) & 0xF);
        int extModel = (int)((s >> 16) & 0xF), extFam = (int)((s >> 20) & 0xFF);
        int dispFam = fam == 0xF ? fam + extFam : fam;
        int dispModel = (extModel << 4) | model;
        return $"{dispFam:X2}-{dispModel:X2}";
    }

    private static string AttributeRaw(FfWalker w, int off, out FfVolume? vol, out FfFile? file)
    {
        vol = null; file = null;
        foreach (var v in w.Vols)
        {
            if (off < v.Off || off >= v.Vend) continue;
            vol = v;
            foreach (var f in v.Files)
            {
                if (off < f.Off || off >= (long)f.Off + f.Size) continue;
                file = f;
                string label = !string.IsNullOrEmpty(f.UiName) ? f.UiName : f.Guid[..Math.Min(8, f.Guid.Length)];
                return $"FV 0x{v.Off:X8} / {label} (FFS 0x{f.Off:X8})";
            }
            return $"FV 0x{v.Off:X8}";
        }
        return $"RAW @0x{off:X8}";
    }
}
