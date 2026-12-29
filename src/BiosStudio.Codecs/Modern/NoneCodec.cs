using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Modern;

/// <summary>
/// Pass-through uncompressed codec (<see cref="CodecId.None"/>).
/// </summary>
public sealed class NoneCodec : ICompressionCodec
{
    public CodecId Id => CodecId.None;
    public string Name => "None";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => CodecResult.Ok(input.ToArray(), Id, input.Length);

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => CodecResult.Ok(input.ToArray(), Id, input.Length);
}
