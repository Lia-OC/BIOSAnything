using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Engines.Legacy.Shared;

/// <summary>
/// Shared Intel P6 / NetBurst / Core / Xeon legacy microcode parser, verifier, and planner
/// used by AMIBIOS8 (Module 0x11), Award (0x4001 NCPUCODE.BIN), and Phoenix (UPDATE0.ROM).
/// </summary>
public static class LegacyIntelMicrocodeHelper
{
    public const int HeaderSize = 48;
    public const int DefaultDataSize = 2000;
    public const int DefaultTotalSize = 2048;

    /// <summary>
    /// Scans a microcode bank (raw or decompressed module payload) for valid Intel Version 1 microcode containers.
    /// </summary>
    public static List<MicrocodeEntry> ScanBank(
        ReadOnlySpan<byte> bank,
        int baseRomOffset,
        string locationPrefix,
        object? containerTag = null)
    {
        var results = new List<MicrocodeEntry>();
        int pos = 0;

        while (pos + HeaderSize <= bank.Length)
        {
            if (TryParseEntryAt(bank, pos, baseRomOffset, locationPrefix, containerTag, out var entry) && entry != null)
            {
                results.Add(entry);
                pos += entry.TotalSize;
            }
            else
            {
                pos += 16; // Intel microcode entries are at least 16-byte aligned (typically 1024/2048B)
            }
        }

        return results;
    }

    public static bool TryParseEntryAt(
        ReadOnlySpan<byte> buffer,
        int offset,
        int baseRomOffset,
        string locationPrefix,
        object? containerTag,
        out MicrocodeEntry? entry)
    {
        entry = null;
        if (offset < 0 || (long)offset + HeaderSize > buffer.Length) return false;

        uint hdrVer = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x00, 4));
        if (hdrVer != 1u) return false;

        uint revision = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x04, 4));
        uint dateBcd = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x08, 4));
        uint procSig = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x0C, 4));
        uint loaderVer = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x14, 4));
        uint pfMask = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x18, 4));
        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x1C, 4));
        uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 0x20, 4));

        if (loaderVer != 1u) return false;
        if (procSig == 0 || procSig == 0xFFFFFFFFu) return false;
        if (!TryDecodeBcdDate(dateBcd, out int year, out int month, out int day)) return false;

        // QC F6: a corrupt 32-bit header size (e.g. 0x7FFFFC00) must be rejected before narrowing to int — the old
        // arithmetic overflowed (offset + effTotal / effData + HeaderSize) and then threw in buffer.Slice.
        if (dataSize > int.MaxValue || totalSize > int.MaxValue) return false;

        int effData = dataSize == 0 ? DefaultDataSize : (int)dataSize;
        int effTotal = totalSize == 0 ? DefaultTotalSize : (int)totalSize;

        if (effTotal < HeaderSize || effData < 0 || (long)effData + HeaderSize > effTotal) return false;
        if ((effTotal & 3) != 0 || (effTotal % 1024) != 0) return false;
        if ((long)offset + effTotal > buffer.Length) return false;

        var slice = buffer.Slice(offset, effTotal);
        if (!Checksums.VerifySum32LE(slice)) return false;

        // Parse optional Extended Signature Table
        var covered = new List<uint> { procSig };
        bool hasExt = false;
        long extStartLong = (long)HeaderSize + effData;
        if (effTotal - extStartLong >= 20)
        {
            int extStart = (int)extStartLong;
            uint extCount = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(extStart, 4));
            if (extCount > 0 && extCount <= 64 && extStartLong + 20 + (long)extCount * 12 <= effTotal)
            {
                hasExt = true;
                for (int i = 0; i < (int)extCount; i++)
                {
                    uint sig = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(extStart + 20 + i * 12, 4));
                    if (sig != 0 && !covered.Contains(sig))
                        covered.Add(sig);
                }
            }
        }

        entry = new MicrocodeEntry
        {
            Arch = CpuArch.Intel,
            PrimaryCpuId = procSig,
            CoveredCpuIds = covered.ToArray(),
            Revision = revision,
            PlatformFlags = pfMask,
            DateDisplay = $"{year:D4}-{month:D2}-{day:D2}",
            SortDateOrdinal = year * 10000L + month * 100L + day,
            Format = hasExt ? "Intel-v1-EXT" : "Intel-v1",
            RomOffset = baseRomOffset >= 0 ? baseRomOffset + offset : offset,
            BlobOffset = offset,
            TotalSize = effTotal,
            LocationDescription = $"{locationPrefix}+0x{offset:X}",
            RawBytes = slice.ToArray(),
            EngineTag = containerTag,
        };
        return true;
    }

    /// <summary>
    /// Builds a valid Intel Version 1 microcode blob with correct 32-bit DWORD zero-sum checksum (useful for tests &amp; validation).
    /// </summary>
    public static byte[] BuildSyntheticIntelMicrocode(
        uint cpuId,
        uint revision,
        uint dateMmDdYyyyBcd,
        uint platformFlags = 0x01,
        int totalSize = DefaultTotalSize)
    {
        if (totalSize < DefaultTotalSize || (totalSize % 1024) != 0)
            throw new ArgumentOutOfRangeException(nameof(totalSize));

        var buf = new byte[totalSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x00, 4), 1u); // HeaderVersion
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x04, 4), revision);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x08, 4), dateMmDdYyyyBcd);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C, 4), cpuId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x14, 4), 1u); // LoaderRevision
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x18, 4), platformFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x1C, 4), totalSize == DefaultTotalSize ? 0u : (uint)(totalSize - HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x20, 4), totalSize == DefaultTotalSize ? 0u : (uint)totalSize);

        // Deterministic payload bytes
        for (int i = HeaderSize; i < totalSize; i++)
            buf[i] = (byte)((i * 31 + cpuId + revision) & 0xFF);

        // Compute 32-bit additive zero-sum checksum at 0x10
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10, 4), 0u);
        uint sum = Checksums.Sum32LE(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10, 4), unchecked(0u - sum));
        return buf;
    }

    /// <summary>
    /// Plans Intel microcode replacements between target entries and candidate donor entries.
    /// </summary>
    public static MicrocodePlan BuildSwapPlan(
        IReadOnlyList<MicrocodeEntry> targetEntries,
        IReadOnlyList<MicrocodeEntry> donorEntries,
        bool forceEraMismatch)
    {
        // QC F15: an Intel microcode entry can cover several CPUIDs through its Extended Signature Table. Match on the
        // primary signature OR any EXT-covered CPUID of the donor (and use the covered set for the family/era check)
        // so a donor whose primary signature differs but whose EXT table covers the target CPUID is considered.
        static IEnumerable<uint> CoveredOrPrimary(MicrocodeEntry e) =>
            e.CoveredCpuIds.Length > 0 ? e.CoveredCpuIds : new[] { e.PrimaryCpuId };

        var targetFamilies = targetEntries.SelectMany(CoveredOrPrimary).Select(id => id & 0xFFFFFFF0u).Distinct().ToHashSet();
        var donorFamilies = donorEntries.SelectMany(CoveredOrPrimary).Select(id => id & 0xFFFFFFF0u).Distinct().ToHashSet();
        var shared = targetFamilies.Intersect(donorFamilies).ToList();

        bool eraOk = shared.Count > 0 || forceEraMismatch;
        var plan = new MicrocodePlan
        {
            EraCompatible = shared.Count > 0,
            ForceOverride = forceEraMismatch,
            EraVerdict = shared.Count > 0
                ? $"Compatible: {shared.Count} shared CPUID family/model group(s)."
                : forceEraMismatch
                    ? "Era mismatch overridden by user."
                    : "No shared CPUID family/model between target and donor.",
        };

        foreach (uint fam in shared)
            plan.SharedCpuFamilies.Add($"0x{fam:X}");

        foreach (var t in targetEntries)
        {
            var candidates = donorEntries
                .Where(d => d.Arch == CpuArch.Intel
                            && (d.PrimaryCpuId == t.PrimaryCpuId
                                || (d.CoveredCpuIds.Length > 0 && Array.IndexOf(d.CoveredCpuIds, t.PrimaryCpuId) >= 0))
                            && (d.PlatformFlags & t.PlatformFlags) != 0)
                .OrderByDescending(d => d.Revision)
                .ThenByDescending(d => d.SortDateOrdinal)
                .ToList();

            if (candidates.Count == 0)
            {
                plan.Actions.Add(new MicrocodeAction
                {
                    Decision = MicrocodeMatchDecision.Uncovered,
                    Target = t,
                    Reason = $"No matching donor microcode for CPUID 0x{t.PrimaryCpuId:X} (PF 0x{t.PlatformFlags:X2}).",
                });
                continue;
            }

            var best = candidates[0];
            if (best.Revision > t.Revision || best.SortDateOrdinal > t.SortDateOrdinal)
            {
                plan.Actions.Add(new MicrocodeAction
                {
                    Decision = MicrocodeMatchDecision.Swap,
                    Target = t,
                    Replacement = best,
                    Reason = $"Upgrade CPUID 0x{t.PrimaryCpuId:X}: rev 0x{t.Revision:X} ({t.DateDisplay}) -> 0x{best.Revision:X} ({best.DateDisplay}).",
                });
                plan.ReportLines.Add($"SWAP CPUID 0x{t.PrimaryCpuId:X} (PF 0x{t.PlatformFlags:X2}): 0x{t.Revision:X} -> 0x{best.Revision:X}");
            }
            else if (best.Revision == t.Revision)
            {
                plan.Actions.Add(new MicrocodeAction
                {
                    Decision = MicrocodeMatchDecision.AlreadyCurrent,
                    Target = t,
                    Replacement = best,
                    Reason = $"CPUID 0x{t.PrimaryCpuId:X} already at rev 0x{t.Revision:X}.",
                });
            }
            else
            {
                plan.Actions.Add(new MicrocodeAction
                {
                    Decision = MicrocodeMatchDecision.TargetNewerKept,
                    Target = t,
                    Replacement = best,
                    Reason = $"Target rev 0x{t.Revision:X} is newer than donor rev 0x{best.Revision:X}; kept.",
                });
            }
        }

        if (!eraOk)
            plan.Warnings.Add("Target and donor share no CPUID families; pass forceEraMismatch=true to inject/swap anyway.");

        return plan;
    }

    /// <summary>
    /// Applies a <see cref="MicrocodePlan"/> to a microcode bank buffer, returning the updated bank bytes.
    /// Supports both same-size in-place swap and resized bank rebuild (repacking all entries cleanly).
    /// </summary>
    public static byte[] ApplySwapsToBank(ReadOnlySpan<byte> originalBank, IReadOnlyList<MicrocodeEntry> targetEntries, MicrocodePlan plan)
    {
        // QC F2: BlobOffset is bank-relative, so a multi-bank plan (e.g. two Phoenix UPDATE*.ROM modules, or an Award
        // 0x4001 + *ALIN16* pair) carries several Swap actions at the same BlobOffset. Restrict the swap map to the
        // actions whose target belongs to THIS bank (same container tag + bank-relative offset); keying the whole plan
        // by BlobOffset threw "An item with the same key has already been added" and matched the wrong bank's entry.
        var bankTargetKeys = new HashSet<(object? Tag, int Offset)>();
        foreach (var t in targetEntries)
            bankTargetKeys.Add((t.EngineTag, t.BlobOffset));

        var swapByOffset = new Dictionary<int, MicrocodeEntry>();
        foreach (var a in plan.Actions)
        {
            if (a.Decision != MicrocodeMatchDecision.Swap || a.Target == null || a.Replacement == null) continue;
            if (!bankTargetKeys.Contains((a.Target.EngineTag, a.Target.BlobOffset))) continue;
            swapByOffset[a.Target.BlobOffset] = a.Replacement;
        }

        if (swapByOffset.Count == 0)
            return originalBank.ToArray();

        // Check if every swap fits in-place (exact same size)
        bool allSameSize = swapByOffset.All(kv =>
        {
            var t = targetEntries.FirstOrDefault(e => e.BlobOffset == kv.Key);
            return t != null && kv.Value.RawBytes.Length == t.TotalSize;
        });

        if (allSameSize)
        {
            var output = originalBank.ToArray();
            foreach (var (off, replacement) in swapByOffset)
            {
                if (off < 0 || off + replacement.RawBytes.Length > output.Length)
                    throw new InvalidOperationException(
                        $"Microcode swap at bank offset 0x{off:X} does not fit in the {output.Length}-byte microcode bank.");
                replacement.RawBytes.CopyTo(output.AsSpan(off));
            }
            return output;
        }

        // QC F10: rebuild the microcode bank while preserving EVERY byte between and around the parsed entries. Real
        // banks carry 1024-byte zero-filled slots between entries; the old rebuild wrote the entries back-to-back and
        // silently dropped all inter-entry gap bytes (shrinking Module 0x11 and masking relocation decisions).
        var ordered = targetEntries.OrderBy(e => e.BlobOffset).ToList();
        using var ms = new MemoryStream(originalBank.Length + 4096);
        int pos = 0;
        foreach (var t in ordered)
        {
            if (t.BlobOffset < pos) continue; // overlapping descriptor — keep the first
            if (t.BlobOffset > pos)
                ms.Write(originalBank.Slice(pos, t.BlobOffset - pos)); // prefix + inter-entry gap bytes verbatim
            if (swapByOffset.TryGetValue(t.BlobOffset, out var rep))
                ms.Write(rep.RawBytes);
            else
                ms.Write(t.RawBytes);
            pos = t.BlobOffset + t.TotalSize;
        }

        if (pos < originalBank.Length)
            ms.Write(originalBank.Slice(pos));

        return ms.ToArray();
    }

    private static bool TryDecodeBcdDate(uint bcd, out int year, out int month, out int day)
    {
        // Intel header Date format: MMDDYYYY in BCD (byte3=MM, byte2=DD, byte1..0=YYYY)
        int monthHi = (int)((bcd >> 28) & 0xF);
        int monthLo = (int)((bcd >> 24) & 0xF);
        int dayHi = (int)((bcd >> 20) & 0xF);
        int dayLo = (int)((bcd >> 16) & 0xF);
        int y3 = (int)((bcd >> 12) & 0xF);
        int y2 = (int)((bcd >> 8) & 0xF);
        int y1 = (int)((bcd >> 4) & 0xF);
        int y0 = (int)(bcd & 0xF);

        year = month = day = 0;
        if (monthHi > 9 || monthLo > 9 || dayHi > 9 || dayLo > 9 || y3 > 9 || y2 > 9 || y1 > 9 || y0 > 9)
            return false;

        month = monthHi * 10 + monthLo;
        day = dayHi * 10 + dayLo;
        year = y3 * 1000 + y2 * 100 + y1 * 10 + y0;
        return month is >= 1 and <= 12 && day is >= 1 and <= 31 && year is >= 1994 and <= 2035;
    }
}
