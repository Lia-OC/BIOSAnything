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
        if (offset < 0 || newBytes.Length == 0 || offset + newBytes.Length > Work.Length)
            return false;

        if (Work.AsSpan(offset, newBytes.Length).SequenceEqual(newBytes))
            return false;

        if (ReferenceEquals(Work, Original))
            Work = (byte[])Original.Clone();

        var prev = new byte[newBytes.Length];
        Buffer.BlockCopy(Work, offset, prev, 0, newBytes.Length);
        var next = newBytes.ToArray();
        Buffer.BlockCopy(next, 0, Work, offset, next.Length);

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
        Buffer.BlockCopy(last.Previous, 0, Work, last.Offset, last.Previous.Length);
        return true;
    }

    public void Reset()
    {
        _edits.Clear();
        Work = Original;
    }
}
