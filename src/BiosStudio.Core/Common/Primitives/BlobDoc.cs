namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// A single in-place byte edit recorded against a <see cref="BlobDoc"/>.
/// </summary>
public sealed class BlobEdit
{
    public int Offset { get; init; }
    public byte[] Previous { get; init; } = Array.Empty<byte>();
    public byte[] NewBytes { get; init; } = Array.Empty<byte>();
    public string Description { get; init; } = "";
}

/// <summary>
/// Copy-on-write, same-size patchable byte buffer with undo history (used for SetupData, AMITSE, NVRAM, Legacy modules).
/// Every <see cref="Apply"/> and <see cref="Undo"/> publishes a NEW array as <see cref="Work"/> instead of mutating the
/// previously published one, so a reference read from another thread (e.g. a snapshot clone or a concurrent reader) is
/// always a complete, single-point-in-time state — never a mix of pre- and post-edit bytes.
/// </summary>
public sealed class BlobDoc
{
    private readonly List<BlobEdit> _edits = new();

    public BlobDoc(byte[] original, string description, int sourceRomOffset = -1, int sourceBlobOffset = -1)
    {
        Original = original ?? throw new ArgumentNullException(nameof(original));
        Work = original;
        Description = description ?? "";
        SourceRomOffset = sourceRomOffset;
        SourceBlobOffset = sourceBlobOffset;
    }

    public byte[] Original { get; }
    public byte[] Work { get; private set; }
    public string Description { get; }
    public int SourceRomOffset { get; }
    public int SourceBlobOffset { get; }
    public IReadOnlyList<BlobEdit> Edits => _edits;
    public bool IsDirty => _edits.Count > 0;

    public bool Apply(int offset, ReadOnlySpan<byte> newBytes, string description)
    {
        // Subtract instead of adding so a large offset/length cannot wrap int and slip past the guard (QC E3).
        int len = newBytes.Length;
        var work = Work;
        if (offset < 0 || len == 0 || len > work.Length || offset > work.Length - len)
            return false;

        if (work.AsSpan(offset, len).SequenceEqual(newBytes))
            return false;

        var prev = new byte[len];
        Buffer.BlockCopy(work, offset, prev, 0, len);
        var next = newBytes.ToArray();

        // Copy-on-write: never mutate a published Work array; publish a fresh copy instead.
        var nextWork = (byte[])work.Clone();
        Buffer.BlockCopy(next, 0, nextWork, offset, next.Length);
        Work = nextWork;

        _edits.Add(new BlobEdit
        {
            Offset = offset,
            Previous = prev,
            NewBytes = next,
            Description = description,
        });
        return true;
    }

    public bool Undo()
    {
        if (_edits.Count == 0) return false;
        var last = _edits[^1];
        _edits.RemoveAt(_edits.Count - 1);

        var nextWork = (byte[])Work.Clone();
        Buffer.BlockCopy(last.Previous, 0, nextWork, last.Offset, last.Previous.Length);
        Work = nextWork;
        return true;
    }

    public void Reset()
    {
        _edits.Clear();
        Work = Original;
    }
}
