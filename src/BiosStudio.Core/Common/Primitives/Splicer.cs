namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// A byte-level splice operation expressed in original-buffer coordinates:
/// pure insert (<see cref="Prev"/> empty), pure delete (<see cref="Next"/> empty), or replace (both non-empty).
/// </summary>
public sealed class SpliceEvent
{
    public int Off { get; init; }
    public byte[] Prev { get; init; } = Array.Empty<byte>();
    public byte[] Next { get; init; } = Array.Empty<byte>();
    public string Desc { get; init; } = "";

    public int Delta => Next.Length - Prev.Length;
}

/// <summary>
/// Deterministic coordinate-ordered splice materializer preserving exact v1 BIOSAnything round-trip semantics.
/// </summary>
public static class Splicer
{
    public static (byte[] Bytes, List<string> Warnings) Materialize(byte[] work, IReadOnlyList<SpliceEvent> events)
        => Materialize(work, events, out _);

    /// <summary>
    /// Materializes <paramref name="events"/> over <paramref name="work"/> in ascending original-offset order.
    /// At equal offsets, a pure insert (empty <see cref="SpliceEvent.Prev"/>) is applied before a delete/replace
    /// event, so "insert at X + delete at X" is expressible: the insert lands at X in the output immediately
    /// before the deleted span. <paramref name="outOffs"/> records the output coordinate
    /// where each input event acted (-1 if skipped due to overlap, bounds, or <see cref="SpliceEvent.Prev"/> mismatch).
    /// </summary>
    public static (byte[] Bytes, List<string> Warnings) Materialize(
        byte[] work,
        IReadOnlyList<SpliceEvent> events,
        out int[] outOffs)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(events);

        outOffs = new int[events.Count];
        Array.Fill(outOffs, -1);
        var warnings = new List<string>();
        if (events.Count == 0) return (work, warnings);

        var sorted = events
            .Select((e, i) => (Event: e, Index: i))
            .OrderBy(x => x.Event.Off)
            // Pure inserts first at equal offsets: the insert writes at pos == Off without advancing pos,
            // so a same-offset delete/replace still sees e.Off >= pos and consumes its Prev span afterwards.
            .ThenBy(x => x.Event.Prev.Length > 0 ? 1 : 0)
            .ToList();

        using var ms = new MemoryStream(work.Length + 256);
        int pos = 0;
        foreach (var (e, i) in sorted)
        {
            if (e.Off < pos)
            {
                warnings.Add($"overlap at 0x{e.Off:X8}: {e.Desc}");
                continue;
            }
            if (e.Off > work.Length)
            {
                warnings.Add($"out of range at 0x{e.Off:X8}: {e.Desc}");
                continue;
            }
            if (e.Off > pos)
            {
                ms.Write(work, pos, e.Off - pos);
                pos = e.Off;
            }

            if (e.Prev.Length > 0)
            {
                if (e.Off + e.Prev.Length > work.Length)
                {
                    warnings.Add($"out of range at 0x{e.Off:X8}: {e.Desc}");
                    continue;
                }
                if (!work.AsSpan(e.Off, e.Prev.Length).SequenceEqual(e.Prev))
                {
                    warnings.Add($"prev mismatch at 0x{e.Off:X8}: {e.Desc}");
                    continue;
                }
                outOffs[i] = (int)ms.Length;
                pos = e.Off + e.Prev.Length;
            }
            else
            {
                outOffs[i] = (int)ms.Length;
            }

            if (e.Next.Length > 0)
                ms.Write(e.Next, 0, e.Next.Length);
        }

        if (pos < work.Length)
            ms.Write(work, pos, work.Length - pos);

        return (ms.ToArray(), warnings);
    }

    /// <summary>
    /// Translates an original-buffer coordinate into post-splice output coordinates given acted events sorted by offset.
    /// </summary>
    public static int TranslateOffset(int originalOffset, IReadOnlyList<(int Off, int Delta)> sortedActed)
    {
        long shift = 0;
        for (int i = 0; i < sortedActed.Count; i++)
        {
            if (sortedActed[i].Off <= originalOffset)
                shift += sortedActed[i].Delta;
            else
                break;
        }
        long result = (long)originalOffset + shift;
        if (result < 0 || result > int.MaxValue)
            throw new InvalidOperationException($"Translated offset for 0x{originalOffset:X8} out of range ({result}).");
        return (int)result;
    }
}
