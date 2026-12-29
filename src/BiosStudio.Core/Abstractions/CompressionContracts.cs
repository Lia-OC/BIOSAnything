namespace BiosStudio.Core.Abstractions;

/// <summary>
/// Compression algorithms encountered across modern UEFI and legacy BIOS firmware images.
/// </summary>
public enum CodecId
{
    None = 0,
    Lzma = 1,
    Lzma86 = 2,
    Tiano = 3,
    Efi11 = 4,
    Zlib = 5,
    AmdZlib = 6,
    Gzip = 7,
    Brotli = 8,
    Lh5 = 9,
    Lh0 = 10,
    PhoenixLzint = 11,
    PhoenixLzss = 12,
    Zstd = 13,
    Lz4 = 14,
}

/// <summary>
/// Optional algorithm-specific parameters for encoding or decoding firmware streams.
/// </summary>
public sealed class CodecOptions
{
    public int? ExpectedUncompressedSize { get; init; }
    public byte? LzmaProps { get; init; }
    public uint? DictionarySize { get; init; }
    public bool WriteEndMark { get; init; }
    public int ThreadCount { get; init; } = 1;
    public bool AllowNativeAccelerator { get; init; } = true;
    public bool IncludeFramingHeader { get; init; } = true;
    public int CompressionLevel { get; init; } = 5;
    /// <summary>LZMA1 fast-bytes effort (7-Zip fb). 32 = level-5 factory default; 64/128/273 = higher effort.</summary>
    public int LzmaFastBytes { get; init; } = 32;
    /// <summary>LZMA1 match cycles (7-Zip mc). 32 = level-5 default; 0 = derive from fast bytes.</summary>
    public int LzmaMatchCycles { get; init; } = 32;
}

/// <summary>
/// Result of a compression or decompression operation, including diagnostics and resolved codec.
/// </summary>
public sealed class CodecResult
{
    public bool Success { get; init; }
    public CodecId ResolvedCodec { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public int ConsumedBytes { get; init; }
    public string? Error { get; init; }
    public List<string> Warnings { get; } = new();

    public static CodecResult Ok(byte[] data, CodecId resolvedCodec, int consumedBytes = 0, IEnumerable<string>? warnings = null)
    {
        var r = new CodecResult
        {
            Success = true,
            ResolvedCodec = resolvedCodec,
            Data = data,
            ConsumedBytes = consumedBytes,
        };
        if (warnings != null) r.Warnings.AddRange(warnings);
        return r;
    }

    public static CodecResult Fail(CodecId codec, string error) => new()
    {
        Success = false,
        ResolvedCodec = codec,
        Error = error,
    };
}

/// <summary>
/// Pluggable firmware compression codec contract (UEFI and Legacy).
/// </summary>
public interface ICompressionCodec
{
    CodecId Id { get; }
    string Name { get; }
    bool CanEncode { get; }
    bool CanDecode { get; }

    CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null);
    CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null);
}

/// <summary>
/// Thread-safe registry mapping <see cref="CodecId"/> values to <see cref="ICompressionCodec"/> implementations.
/// </summary>
public sealed class CodecRegistry
{
    private readonly Dictionary<CodecId, ICompressionCodec> _codecs = new();

    public static CodecRegistry Default { get; } = new();

    public void Register(ICompressionCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        lock (_codecs)
        {
            _codecs[codec.Id] = codec;
        }
    }

    public bool TryGet(CodecId id, out ICompressionCodec? codec)
    {
        lock (_codecs)
        {
            return _codecs.TryGetValue(id, out codec);
        }
    }

    public ICompressionCodec GetRequired(CodecId id)
    {
        if (TryGet(id, out var codec) && codec != null) return codec;
        throw new NotSupportedException($"Compression codec '{id}' is not registered.");
    }

    public IReadOnlyCollection<ICompressionCodec> All
    {
        get
        {
            lock (_codecs)
            {
                return _codecs.Values.ToArray();
            }
        }
    }
}
