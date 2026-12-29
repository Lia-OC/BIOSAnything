using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Engines.Legacy.Shared;

/// <summary>
/// Snapshot of checksum invariants observed on an unmodified stock legacy ROM.
/// Enforces the anti-brick rule: every checksum invariant that passed on stock must pass after rebuild.
/// </summary>
public sealed class LegacyChecksumProfile
{
    public int RomLength { get; init; }
    public int BootBlockOffset { get; init; }
    public int BootBlockLength { get; init; }
    public byte[] BootBlockSha256 { get; init; } = Array.Empty<byte>();
    public bool GlobalSum8Zero { get; init; }
    public bool GlobalSum16LEZero { get; init; }
    public bool BootBlockSum8Zero { get; init; }
    public bool BootBlockSum16LEZero { get; init; }
    public bool MainAreaSum8Zero { get; init; }
    public bool MainAreaSum16LEZero { get; init; }
    public List<int> ZeroSum64KBanks { get; } = new();
    public int? GlobalChecksum8Offset { get; init; }
    public int? GlobalChecksum16Offset { get; init; }
    public int? MainChecksum8Offset { get; init; }
}

/// <summary>
/// Contiguous movable interval between BootBlock and fixed ROM holes where relocatable modules may be packed.
/// </summary>
public readonly record struct MovableInterval(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>Half-open [Start, End) byte range inside a legacy ROM image.</summary>
public readonly record struct LegacyByteRange(int Start, int End)
{
    public int Length => End - Start;
    public bool Overlaps(int start, int end) => Start < end && End > start;
    public bool Overlaps(LegacyByteRange other) => Overlaps(other.Start, other.End);
    public bool IsEmpty => End <= Start;
}

/// <summary>
/// Implements the 7 anti-brick rebuild invariants for legacy BIOSes (512 KB – 8 MB, plus 128/256 KB retro ROMs):
/// 1. Immutable BootBlock &amp; x86 Reset Vector guard
/// 2. Fixed ROM Hole &amp; NVRAM/ESCD/DMI preservation
/// 3. Tier-1 In-Place patching preference before Tier-2 Compacting rebuild
/// 4. Uncompressed size lock for core executable/template modules (1B, original.tmp, BIOSCOD, TEMPLAT, SETUP)
/// 5. Stock-ROM checksum profiling &amp; balanced restoration
/// 6. Mandatory codec round-trip verification
/// 7. Full post-rebuild structural &amp; byte-diff verification
/// </summary>
public static class LegacyRebuildInvariants
{
    public const int ResetVectorSize = 16;

    /// <summary>
    /// Profiles all passing checksum invariants on the stock unmodified ROM so rebuild never silently breaks
    /// vendor-specific checksums.
    /// </summary>
    public static LegacyChecksumProfile ProfileStockRom(
        ReadOnlySpan<byte> stockRom,
        int bootBlockOffset,
        int bootBlockLength,
        int? globalSum8Offset = null,
        int? globalSum16Offset = null,
        int? mainSum8Offset = null)
    {
        bootBlockOffset = Math.Clamp(bootBlockOffset, 0, stockRom.Length);
        bootBlockLength = Math.Clamp(bootBlockLength, 0, stockRom.Length - bootBlockOffset);

        var bbSpan = stockRom.Slice(bootBlockOffset, bootBlockLength);
        var mainSpan = stockRom.Slice(0, bootBlockOffset);

        var profile = new LegacyChecksumProfile
        {
            RomLength = stockRom.Length,
            BootBlockOffset = bootBlockOffset,
            BootBlockLength = bootBlockLength,
            BootBlockSha256 = SHA256.HashData(bbSpan),
            GlobalSum8Zero = Checksums.VerifySum8(stockRom),
            GlobalSum16LEZero = (stockRom.Length & 1) == 0 && Checksums.VerifySum16LE(stockRom),
            BootBlockSum8Zero = bbSpan.Length > 0 && Checksums.VerifySum8(bbSpan),
            BootBlockSum16LEZero = bbSpan.Length > 0 && (bbSpan.Length & 1) == 0 && Checksums.VerifySum16LE(bbSpan),
            MainAreaSum8Zero = mainSpan.Length > 0 && Checksums.VerifySum8(mainSpan),
            MainAreaSum16LEZero = mainSpan.Length > 0 && (mainSpan.Length & 1) == 0 && Checksums.VerifySum16LE(mainSpan),
            GlobalChecksum8Offset = globalSum8Offset,
            GlobalChecksum16Offset = globalSum16Offset,
            MainChecksum8Offset = mainSum8Offset,
        };

        for (int bankStart = 0; bankStart + 0x10000 <= stockRom.Length; bankStart += 0x10000)
        {
            if (Checksums.VerifySum8(stockRom.Slice(bankStart, 0x10000)))
                profile.ZeroSum64KBanks.Add(bankStart);
        }

        return profile;
    }

    /// <summary>
    /// Computes movable free intervals within [0, bootBlockOffset) excluding all protected fixed-address holes.
    /// </summary>
    public static List<MovableInterval> ComputeMovableIntervals(
        int bootBlockOffset,
        IReadOnlyList<FlashRegion> protectedHoles)
    {
        var holes = protectedHoles
            .Where(h => h.IsFixedAddress && h.Offset < bootBlockOffset && h.Length > 0)
            .OrderBy(h => h.Offset)
            .ToList();

        var intervals = new List<MovableInterval>();
        int cursor = 0;

        foreach (var hole in holes)
        {
            int holeStart = Math.Max(0, hole.Offset);
            int holeEnd = Math.Min(bootBlockOffset, hole.EndOffset);
            if (holeStart > cursor)
                intervals.Add(new MovableInterval(cursor, holeStart));
            cursor = Math.Max(cursor, holeEnd);
        }

        if (cursor < bootBlockOffset)
            intervals.Add(new MovableInterval(cursor, bootBlockOffset));

        return intervals;
    }

    /// <summary>
    /// Computes free intervals inside [0, <paramref name="limit"/>) after removing every protected range
    /// (fixed ROM holes, fixed-address modules, unmatched firmware blocks the module chain does not own).
    /// </summary>
    public static List<MovableInterval> ComputeMovableIntervals(int limit, IEnumerable<LegacyByteRange> protectedRanges)
    {
        var merged = MergeRanges(protectedRanges, 0, limit);
        var intervals = new List<MovableInterval>();
        int cursor = 0;

        foreach (var range in merged)
        {
            if (range.Start > cursor)
                intervals.Add(new MovableInterval(cursor, range.Start));
            cursor = Math.Max(cursor, range.End);
        }

        if (cursor < limit)
            intervals.Add(new MovableInterval(cursor, limit));

        return intervals;
    }

    /// <summary>Clamps, drops empty ranges and merges overlapping / near-adjacent ranges into a sorted disjoint list.</summary>
    public static List<LegacyByteRange> MergeRanges(IEnumerable<LegacyByteRange> ranges, int gapTolerance = 0, int limit = int.MaxValue)
    {
        var merged = new List<LegacyByteRange>();
        if (ranges == null) return merged;

        var sorted = ranges
            .Select(r => new LegacyByteRange(Math.Max(0, r.Start), Math.Min(limit, r.End)))
            .Where(r => r.End > r.Start)
            .OrderBy(r => r.Start)
            .ThenBy(r => r.End);

        foreach (var range in sorted)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End + (long)gapTolerance)
                merged[^1] = new LegacyByteRange(merged[^1].Start, Math.Max(merged[^1].End, range.End));
            else
                merged.Add(range);
        }

        return merged;
    }

    /// <summary>
    /// Returns every non-0xFF stock byte inside [0, <paramref name="bootBlockOffset"/>) that is NOT covered by a parsed
    /// module footprint and NOT part of the module chain's own span (inter-module alignment padding). On real boards
    /// these are the firmware blocks the module chain packer does not own: AMD AGESA (`$AMD…`) blocks, fixed-address
    /// NCPUCODE (`*ALIN16*`) blocks, vendor OEM blobs. They must never be blanket-erased or packed over.
    /// Runs separated by at most <paramref name="mergeGapBytes"/> erased bytes are merged.
    /// </summary>
    public static List<LegacyByteRange> ComputeUnownedFirmwareRegions(
        ReadOnlySpan<byte> stockRom,
        int bootBlockOffset,
        IReadOnlyList<LegacyByteRange> moduleFootprints,
        int chainSpanStart,
        int chainSpanEnd,
        int mergeGapBytes = 32)
    {
        var runs = new List<LegacyByteRange>();
        int limit = Math.Clamp(bootBlockOffset, 0, stockRom.Length);
        if (limit <= 0) return runs;

        var footprints = MergeRanges(moduleFootprints, 0, limit);
        int fi = 0;
        int pos = 0;

        while (pos < limit)
        {
            while (fi < footprints.Count && footprints[fi].End <= pos) fi++;
            if (fi < footprints.Count && footprints[fi].Start <= pos)
            {
                pos = footprints[fi].End;
                continue;
            }

            int segEnd = fi < footprints.Count ? Math.Min(footprints[fi].Start, limit) : limit;
            int p = pos;
            while (p < segEnd)
            {
                bool owned = stockRom[p] == 0xFF || (p >= chainSpanStart && p < chainSpanEnd);
                if (owned) { p++; continue; }

                int start = p;
                while (p < segEnd && stockRom[p] != 0xFF && !(p >= chainSpanStart && p < chainSpanEnd)) p++;
                runs.Add(new LegacyByteRange(start, p));
            }
            pos = segEnd;
        }

        return MergeRanges(runs, mergeGapBytes, limit);
    }

    /// <summary>Byte runs that differ between two buffers (stops at the shorter length).</summary>
    public static List<LegacyByteRange> DiffChangedRanges(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        var ranges = new List<LegacyByteRange>();
        int n = Math.Min(before.Length, after.Length);
        int i = 0;
        while (i < n)
        {
            if (before[i] == after[i]) { i++; continue; }
            int start = i;
            while (i < n && before[i] != after[i]) i++;
            ranges.Add(new LegacyByteRange(start, i));
        }
        return ranges;
    }

    /// <summary>
    /// Invariant #7 extension (rebuild region integrity): every stock byte inside [0, bootBlockOffset) that lies
    /// outside the allowed ranges (parsed/packed module footprints, explicit byte patch ranges and checksum-balancing
    /// fix-ups) must be byte-identical after the rebuild. This is what proves a rebuild did not erase the AGESA /
    /// NCPUCODE / vendor blocks that live outside the module chain.
    /// </summary>
    public static VerificationCheck VerifyStockBytesPreserved(
        ReadOnlySpan<byte> stockRom,
        ReadOnlySpan<byte> rebuiltRom,
        int bootBlockOffset,
        IReadOnlyList<LegacyByteRange> allowedRanges,
        string checkName = "StockBytesPreserved")
    {
        int limit = Math.Min(Math.Min(bootBlockOffset, stockRom.Length), rebuiltRom.Length);
        var allowed = MergeRanges(allowedRanges, 0, limit);
        int changed = 0;
        int firstStart = -1, firstEnd = -1;
        int ai = 0;
        int i = 0;

        while (i < limit)
        {
            while (ai < allowed.Count && allowed[ai].End <= i) ai++;
            if (ai < allowed.Count && allowed[ai].Start <= i) { i++; continue; }
            if (stockRom[i] == rebuiltRom[i]) { i++; continue; }

            int runStart = i;
            while (i < limit && stockRom[i] != rebuiltRom[i])
            {
                while (ai < allowed.Count && allowed[ai].End <= i) ai++;
                if (ai < allowed.Count && allowed[ai].Start <= i) break;
                changed++;
                i++;
            }
            if (firstStart < 0) { firstStart = runStart; firstEnd = i; }
        }

        bool passed = changed == 0;
        return new VerificationCheck
        {
            Name = checkName,
            Passed = passed,
            Detail = passed
                ? $"All stock bytes outside modules and explicit edits in [0x0..0x{limit:X}) are unchanged."
                : $"{changed} stock byte(s) outside modules/explicit edits were changed (first at 0x{firstStart:X}, run [0x{firstStart:X}..0x{firstEnd:X})).",
        };
    }

    /// <summary>
    /// Enforces Invariant #4: core executable / setup template modules contain hardcoded 16-bit internal offsets
    /// and MUST preserve their exact uncompressed length.
    /// </summary>
    public static bool ValidateCoreUncompressedSize(
        string moduleName,
        int originalUncompressedLength,
        int newUncompressedLength,
        bool isCoreModule,
        out string? error)
    {
        if (isCoreModule && originalUncompressedLength > 0 && newUncompressedLength != originalUncompressedLength)
        {
            error = $"Invariant #4 violation: core module '{moduleName}' must preserve exact uncompressed size " +
                    $"({originalUncompressedLength} bytes), got {newUncompressedLength} bytes.";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>
    /// Re-balances MainArea / Global 8-bit or 16-bit checksums using designated free padding slots outside
    /// the reset vector and protected holes.
    /// </summary>
    public static void BalanceChecksums(
        Span<byte> rebuiltRom,
        LegacyChecksumProfile profile,
        int? preferredMainChecksum8Offset = null,
        int? preferredGlobalChecksum8Offset = null,
        int? preferredGlobalChecksum16Offset = null)
    {
        // 1. Main area 8-bit zero-sum (preferred for AMIBIOS8 / Award main module area)
        if (profile.MainAreaSum8Zero && profile.BootBlockOffset > 0)
        {
            int slot = preferredMainChecksum8Offset
                ?? profile.MainChecksum8Offset
                ?? FindLastPaddingByte(rebuiltRom.Slice(0, profile.BootBlockOffset));
            if (slot >= 0 && slot < profile.BootBlockOffset)
            {
                Checksums.FixSum8InPlace(rebuiltRom.Slice(0, profile.BootBlockOffset), slot);
            }
        }

        // 2. Global 16-bit LE zero-sum (Phoenix 4.0 / some Award)
        if (profile.GlobalSum16LEZero && (rebuiltRom.Length & 1) == 0)
        {
            int slot = preferredGlobalChecksum16Offset
                ?? profile.GlobalChecksum16Offset
                ?? FindLastEvenPaddingWord(rebuiltRom, profile.BootBlockOffset);
            if (slot >= 0 && slot + 2 <= rebuiltRom.Length && (slot & 1) == 0 && !IntersectsResetVector(slot, 2, rebuiltRom.Length))
            {
                Checksums.FixSum16LEInPlace(rebuiltRom, slot);
            }
        }
        // 3. Global 8-bit zero-sum (Award / AMIBIOS8 / older Phoenix)
        else if (profile.GlobalSum8Zero)
        {
            int slot = preferredGlobalChecksum8Offset
                ?? profile.GlobalChecksum8Offset
                ?? FindLastPaddingByte(rebuiltRom.Slice(0, profile.BootBlockOffset));
            if (slot >= 0 && slot < rebuiltRom.Length && !IntersectsResetVector(slot, 1, rebuiltRom.Length))
            {
                Checksums.FixSum8InPlace(rebuiltRom, slot);
            }
        }
    }

    /// <summary>
    /// Runs full post-rebuild verification: ROM size preservation, x86 reset vector lock, BootBlock immutability,
    /// fixed ROM hole integrity, stock checksum invariants, and optional full re-parse verification.
    /// </summary>
    public static VerificationResult VerifyRebuiltRom(
        ReadOnlySpan<byte> stockRom,
        ReadOnlySpan<byte> rebuiltRom,
        LegacyChecksumProfile profile,
        IReadOnlyList<FlashRegion> protectedHoles,
        IReadOnlyCollection<int>? allowedBootBlockChecksumOffsets,
        bool allowProtectedOverride,
        Func<byte[], VerificationCheck?>? reparseVerifier = null)
    {
        var result = new VerificationResult();

        // Check 1: Exact ROM size preserved
        bool sizeOk = stockRom.Length == rebuiltRom.Length;
        result.Checks.Add(new VerificationCheck
        {
            Name = "RomSizePreserved",
            Passed = sizeOk,
            Detail = sizeOk
                ? $"ROM size preserved ({rebuiltRom.Length} bytes / {rebuiltRom.Length / 1024} KB)."
                : $"ROM size changed from {stockRom.Length} to {rebuiltRom.Length} bytes.",
        });
        if (!sizeOk)
        {
            result.Errors.Add($"ROM size mismatch: expected {stockRom.Length}, got {rebuiltRom.Length}.");
            return result;
        }

        // Check 2: x86 Reset Vector (last 16 bytes) strictly immutable
        int rvStart = Math.Max(0, rebuiltRom.Length - ResetVectorSize);
        bool rvOk = stockRom.Slice(rvStart).SequenceEqual(rebuiltRom.Slice(rvStart));
        result.Checks.Add(new VerificationCheck
        {
            Name = "ResetVectorImmutable",
            Passed = rvOk,
            Detail = rvOk
                ? $"x86 reset vector [0x{rvStart:X}..0x{rebuiltRom.Length:X}) untouched."
                : $"CRITICAL: x86 reset vector [0x{rvStart:X}..0x{rebuiltRom.Length:X}) was modified!",
        });
        if (!rvOk)
            result.Errors.Add("x86 reset vector was modified; refusing to emit bricked image.");

        // Check 3: BootBlock immutability (except explicitly whitelisted checksum slots or override)
        var diff = ByteDiff.Compare(stockRom, rebuiltRom);
        bool bbViolated = false;
        int bbStart = profile.BootBlockOffset;
        int bbEnd = profile.BootBlockOffset + profile.BootBlockLength;
        foreach (var range in diff.Ranges)
        {
            if (range.Start < bbEnd && range.End > bbStart)
            {
                int overlapStart = Math.Max(range.Start, bbStart);
                int overlapEnd = Math.Min(range.End, bbEnd);
                for (int pos = overlapStart; pos < overlapEnd; pos++)
                {
                    if (allowedBootBlockChecksumOffsets == null || !allowedBootBlockChecksumOffsets.Contains(pos))
                    {
                        bbViolated = true;
                        break;
                    }
                }
            }
            if (bbViolated) break;
        }

        bool bbPassed = !bbViolated || allowProtectedOverride;
        result.Checks.Add(new VerificationCheck
        {
            Name = "BootBlockImmutable",
            Passed = bbPassed,
            Detail = !bbViolated
                ? $"BootBlock [0x{bbStart:X}..0x{bbEnd:X}) preserved."
                : allowProtectedOverride
                    ? $"BootBlock modified under explicit AllowProtectedRangeOverride."
                    : $"BootBlock [0x{bbStart:X}..0x{bbEnd:X}) was unexpectedly modified!",
        });
        if (bbViolated && !allowProtectedOverride)
            result.Errors.Add($"BootBlock region [0x{bbStart:X}..0x{bbEnd:X}) was modified without override.");
        else if (bbViolated)
            result.Warnings.Add("BootBlock was modified under explicit override; verify recovery path before flashing.");

        // Check 4: Protected ROM holes untouched
        bool holeViolated = false;
        string holeDetail = "All fixed ROM holes preserved.";
        foreach (var hole in protectedHoles)
        {
            if (!hole.IsFixedAddress || hole.Length <= 0) continue;
            int hs = Math.Clamp(hole.Offset, 0, rebuiltRom.Length);
            int hl = Math.Clamp(hole.Length, 0, rebuiltRom.Length - hs);
            if (!stockRom.Slice(hs, hl).SequenceEqual(rebuiltRom.Slice(hs, hl)))
            {
                holeViolated = true;
                holeDetail = $"Fixed hole '{hole.Name}' [0x{hs:X}..0x{hs + hl:X}) was modified.";
                break;
            }
        }
        bool holePassed = !holeViolated || allowProtectedOverride;
        result.Checks.Add(new VerificationCheck
        {
            Name = "ProtectedHolesPreserved",
            Passed = holePassed,
            Detail = holeDetail,
        });
        if (holeViolated && !allowProtectedOverride)
            result.Errors.Add(holeDetail);

        // Check 5: Stock checksum invariants
        if (profile.MainAreaSum8Zero && profile.BootBlockOffset > 0)
        {
            bool ok = Checksums.VerifySum8(rebuiltRom.Slice(0, profile.BootBlockOffset));
            result.Checks.Add(new VerificationCheck
            {
                Name = "MainAreaSum8",
                Passed = ok,
                Detail = ok ? "Main BIOS 8-bit sum == 0x00." : $"Main BIOS 8-bit sum == 0x{Checksums.Sum8(rebuiltRom.Slice(0, profile.BootBlockOffset)):X2} (expected 0x00).",
            });
            if (!ok) result.Errors.Add("Main BIOS 8-bit checksum invariant failed.");
        }

        if (profile.GlobalSum16LEZero)
        {
            bool ok = Checksums.VerifySum16LE(rebuiltRom);
            result.Checks.Add(new VerificationCheck
            {
                Name = "GlobalSum16LE",
                Passed = ok,
                Detail = ok ? "Global 16-bit LE sum == 0x0000." : $"Global 16-bit LE sum == 0x{Checksums.Sum16LE(rebuiltRom):X4} (expected 0x0000).",
            });
            if (!ok) result.Errors.Add("Global 16-bit LE checksum invariant failed.");
        }
        else if (profile.GlobalSum8Zero)
        {
            bool ok = Checksums.VerifySum8(rebuiltRom);
            result.Checks.Add(new VerificationCheck
            {
                Name = "GlobalSum8",
                Passed = ok,
                Detail = ok ? "Global 8-bit sum == 0x00." : $"Global 8-bit sum == 0x{Checksums.Sum8(rebuiltRom):X2} (expected 0x00).",
            });
            if (!ok) result.Errors.Add("Global 8-bit checksum invariant failed.");
        }

        // Check 6: Optional full re-parse round-trip verification
        if (reparseVerifier != null)
        {
            var reparse = reparseVerifier(rebuiltRom.ToArray());
            if (reparse != null)
            {
                result.Checks.Add(reparse);
                if (!reparse.Passed)
                    result.Errors.Add($"Post-rebuild re-parse failed: {reparse.Detail}");
            }
        }

        return result;
    }

    public static bool IntersectsResetVector(int offset, int length, int romLength) =>
        offset + length > romLength - ResetVectorSize;

    /// <summary>Finds a trailing 0xFF padding byte inside the region for balancing 8-bit checksums.</summary>
    public static int FindLastPaddingByte(ReadOnlySpan<byte> region)
    {
        for (int i = region.Length - 1; i >= 0; i--)
        {
            if (region[i] == 0xFF)
                return i;
        }
        return region.Length - 1;
    }

    /// <summary>Finds an even-aligned 0xFFFF padding word before bootBlockOffset for balancing 16-bit checksums.</summary>
    public static int FindLastEvenPaddingWord(ReadOnlySpan<byte> rom, int searchLimit)
    {
        int limit = Math.Min(searchLimit, rom.Length - ResetVectorSize);
        for (int i = (limit & ~1) - 2; i >= 0; i -= 2)
        {
            if (rom[i] == 0xFF && rom[i + 1] == 0xFF)
                return i;
        }
        return -1;
    }
}

/// <summary>
/// Shared binary, codec, and wrapper utilities for all legacy BIOS engines.
/// </summary>
public static class LegacyBinaryHelpers
{
    public static int IndexOfAscii(ReadOnlySpan<byte> haystack, string asciiNeedle, int startIndex = 0)
    {
        if (string.IsNullOrEmpty(asciiNeedle) || startIndex >= haystack.Length) return -1;
        byte[] needle = Encoding.ASCII.GetBytes(asciiNeedle);
        int rel = haystack.Slice(startIndex).IndexOf(needle);
        return rel < 0 ? -1 : startIndex + rel;
    }

    public static bool IsStandardRomSize(int length) =>
        length >= 0x10000 && length <= 0x1000000 && (length & (length - 1)) == 0;

    public static int NearestLowerPowerOfTwo(int length)
    {
        if (length < 0x10000) return length;
        int p = 0x10000;
        while ((p << 1) > 0 && (p << 1) <= length) p <<= 1;
        return p;
    }

    /// <summary>
    /// Converts a legacy 32-bit top-of-4GB physical address (e.g., 0xFFF00000 for 1 MB ROM) into a ROM file offset.
    /// Also accepts direct ROM offsets (&lt; romLength).
    /// </summary>
    public static bool TryPhysicalToRomOffset(uint addr, int romLength, out int romOffset)
    {
        if (addr == 0xFFFFFFFFu || addr == 0u)
        {
            romOffset = -1;
            return false;
        }

        ulong romBase = 0x100000000UL - (ulong)romLength;
        if ((ulong)addr >= romBase)
        {
            romOffset = (int)((ulong)addr - romBase);
            return romOffset >= 0 && romOffset < romLength;
        }

        if (addr < (uint)romLength)
        {
            romOffset = (int)addr;
            return true;
        }

        romOffset = -1;
        return false;
    }

    public static uint RomOffsetToPhysical(int romOffset, int romLength)
    {
        ulong romBase = 0x100000000UL - (ulong)romLength;
        return unchecked((uint)(romBase + (ulong)romOffset));
    }

    /// <summary>
    /// Decodes compressed bytes using the registered <see cref="CodecRegistry"/>, handling None/Lh0 directly
    /// even if no codecs are registered.
    /// </summary>
    public static CodecResult DecodeModule(
        CodecRegistry codecs,
        CodecId codecId,
        ReadOnlySpan<byte> compressed,
        int expectedUncompressedSize,
        bool includeFramingHeader = false)
    {
        if (codecId == CodecId.None || codecId == CodecId.Lh0)
            return CodecResult.Ok(compressed.ToArray(), codecId, compressed.Length);

        if (!codecs.TryGet(codecId, out var codec) || codec == null || !codec.CanDecode)
            return CodecResult.Fail(codecId, $"Codec '{codecId}' is not registered or does not support decoding.");

        return codec.Decode(compressed, new CodecOptions
        {
            ExpectedUncompressedSize = expectedUncompressedSize > 0 ? expectedUncompressedSize : null,
            IncludeFramingHeader = includeFramingHeader,
        });
    }

    /// <summary>
    /// Encodes uncompressed bytes using the registered <see cref="CodecRegistry"/> and performs mandatory
    /// round-trip verification (Invariant #6).
    /// </summary>
    public static CodecResult EncodeAndVerifyModule(
        CodecRegistry codecs,
        CodecId codecId,
        ReadOnlySpan<byte> uncompressed,
        bool includeFramingHeader = false)
    {
        if (codecId == CodecId.None || codecId == CodecId.Lh0)
            return CodecResult.Ok(uncompressed.ToArray(), codecId, uncompressed.Length);

        if (!codecs.TryGet(codecId, out var codec) || codec == null || !codec.CanEncode)
            return CodecResult.Fail(codecId, $"Codec '{codecId}' is not registered or does not support encoding.");

        var encoded = codec.Encode(uncompressed, new CodecOptions
        {
            ExpectedUncompressedSize = uncompressed.Length,
            IncludeFramingHeader = includeFramingHeader,
        });
        if (!encoded.Success)
            return encoded;

        // Mandatory Invariant #6: round-trip decode check
        if (codec.CanDecode)
        {
            var verify = codec.Decode(encoded.Data, new CodecOptions
            {
                ExpectedUncompressedSize = uncompressed.Length,
                IncludeFramingHeader = includeFramingHeader,
            });
            if (!verify.Success || !verify.Data.AsSpan().SequenceEqual(uncompressed))
            {
                return CodecResult.Fail(codecId,
                    $"Codec '{codecId}' round-trip verification failed (encoded {encoded.Data.Length}B, " +
                    $"decoded {(verify.Success ? verify.Data.Length : -1)}B vs expected {uncompressed.Length}B).");
            }
        }

        return encoded;
    }

    public static string ReadNullTerminatedAsciiSafe(ReadOnlySpan<byte> buffer, int offset, int maxLen = 256)
    {
        if (offset < 0 || offset >= buffer.Length) return "";
        int end = offset;
        int limit = Math.Min(buffer.Length, offset + maxLen);
        while (end < limit && buffer[end] != 0) end++;
        return Encoding.ASCII.GetString(buffer.Slice(offset, end - offset));
    }

    public static bool WriteAsciiInPlace(Span<byte> buffer, int offset, int maxSlotLength, string newText, byte padByte = 0x00)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(newText);
        if (bytes.Length > maxSlotLength || offset < 0 || offset + maxSlotLength > buffer.Length)
            return false;
        bytes.CopyTo(buffer.Slice(offset, bytes.Length));
        for (int i = bytes.Length; i < maxSlotLength; i++)
            buffer[offset + i] = padByte;
        return true;
    }

    /// <summary>Checks whether a buffer contains a contiguous run of printable ASCII bytes.</summary>
    public static bool IsPrintableAscii(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return false;
        foreach (byte b in bytes)
        {
            if (b < 0x20 || b > 0x7E) return false;
        }
        return true;
    }

    /// <summary>Builds a standard 16-byte legacy x86 reset vector stub for synthetic test ROMs or validation.</summary>
    public static bool LooksLikeX86ResetVector(ReadOnlySpan<byte> tail16) =>
        tail16.Length >= 16 && (tail16[0] == 0xEA || tail16[0] == 0xE9 || tail16[0] == 0xEB || tail16[0] == 0x90);

    public static void RewrapIfNeeded(ContainerInfo container, ReadOnlySpan<byte> originalFullBytes, ref byte[] rebuiltPayload, bool rewrap)
    {
        if (!rewrap) return;
        int prefixLen = container.PayloadOffset > 0 && container.PayloadOffset <= originalFullBytes.Length
            ? container.PayloadOffset
            : 0;
        int trailerLen = container.TrailerLength > 0
            && container.TrailerOffset >= 0
            && container.TrailerOffset + container.TrailerLength <= originalFullBytes.Length
            ? container.TrailerLength
            : 0;
        if (prefixLen == 0 && trailerLen == 0) return;

        var full = new byte[prefixLen + rebuiltPayload.Length + trailerLen];
        if (prefixLen > 0)
            originalFullBytes.Slice(0, prefixLen).CopyTo(full.AsSpan(0, prefixLen));
        rebuiltPayload.CopyTo(full.AsSpan(prefixLen));
        if (trailerLen > 0)
            originalFullBytes.Slice(container.TrailerOffset, trailerLen).CopyTo(full.AsSpan(prefixLen + rebuiltPayload.Length, trailerLen));
        rebuiltPayload = full;
    }
}
