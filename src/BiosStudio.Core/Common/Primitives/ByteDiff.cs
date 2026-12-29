namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// A contiguous range of differing bytes between two binary buffers.
/// </summary>
public readonly record struct DiffRange(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>
/// Summary of byte-level differences between a baseline ROM and a rebuilt ROM.
/// </summary>
public sealed class DiffSummary
{
    public int BaselineLength { get; init; }
    public int ModifiedLength { get; init; }
    public long TotalChangedBytes { get; init; }
    public List<DiffRange> Ranges { get; } = new();

    public bool IsIdentical => BaselineLength == ModifiedLength && TotalChangedBytes == 0;
}

/// <summary>
/// Binary diff and write-window containment checker used for anti-brick pre-flash verification.
/// </summary>
public static class ByteDiff
{
    public static DiffSummary Compare(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> modified)
    {
        var ranges = new List<DiffRange>();
        int common = Math.Min(baseline.Length, modified.Length);
        long changed = 0;
        int i = 0;
        while (i < common)
        {
            if (baseline[i] != modified[i])
            {
                int start = i;
                while (i < common && baseline[i] != modified[i]) i++;
                ranges.Add(new DiffRange(start, i));
                changed += i - start;
            }
            else
            {
                i++;
            }
        }

        if (baseline.Length != modified.Length)
        {
            int max = Math.Max(baseline.Length, modified.Length);
            ranges.Add(new DiffRange(common, max));
            changed += max - common;
        }

        var summary = new DiffSummary
        {
            BaselineLength = baseline.Length,
            ModifiedLength = modified.Length,
            TotalChangedBytes = changed,
        };
        summary.Ranges.AddRange(ranges);
        return summary;
    }

    public static bool AllWithinWindows(DiffSummary diff, IReadOnlyList<(int Start, int End)> allowedWindows)
    {
        foreach (var r in diff.Ranges)
        {
            bool covered = false;
            foreach (var (lo, hi) in allowedWindows)
            {
                if (r.Start >= lo && r.End <= hi)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) return false;
        }
        return true;
    }
}
