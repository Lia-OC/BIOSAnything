using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Tiano;

/// <summary>
/// UEFI Tiano compression codec (<see cref="CodecId.Tiano"/>, 5-bit distance code / 512 KB window)
/// backed by the v1 byte-exact <see cref="Tiano"/> unpacker and packer.
/// </summary>
public sealed class TianoCodec : ICompressionCodec
{
    public CodecId Id => CodecId.Tiano;
    public string Name => "Tiano";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => TianoCodecHelper.DecodeShared(input, Id);

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => TianoCodecHelper.EncodeShared(input, Tiano.AlgorithmTiano, Id);
}

/// <summary>
/// UEFI EFI 1.1 Standard compression codec (<see cref="CodecId.Efi11"/>, 4-bit distance code / 8 KB window)
/// backed by the v1 byte-exact <see cref="Tiano"/> unpacker and packer.
/// </summary>
public sealed class Efi11Codec : ICompressionCodec
{
    public CodecId Id => CodecId.Efi11;
    public string Name => "EFI 1.1";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => TianoCodecHelper.DecodeShared(input, Id);

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
        => TianoCodecHelper.EncodeShared(input, Tiano.AlgorithmEfi11, Id);
}

internal static class TianoCodecHelper
{
    public static CodecResult DecodeShared(ReadOnlySpan<byte> input, CodecId requestedCodec)
    {
        if (input.Length < 8)
            return CodecResult.Fail(requestedCodec, $"Tiano/EFI1.1 stream shorter than 8-byte header ({input.Length} bytes).");

        byte[] buf = input.ToArray();
        uint packedSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));

        if (dataSize == 0)
        {
            long consumedEmpty = 8L + packedSize;
            if (consumedEmpty > buf.Length) consumedEmpty = buf.Length;
            return CodecResult.Ok(Array.Empty<byte>(), requestedCodec, (int)consumedEmpty);
        }

        int? preferred = requestedCodec == CodecId.Efi11 ? Tiano.AlgorithmEfi11
                       : requestedCodec == CodecId.Tiano ? Tiano.AlgorithmTiano
                       : null;
        byte[]? data = Tiano.Decompress(buf, 0, buf.Length, out int alg, out string? damage, out int outLen, preferred);
        CodecId resolved = alg == Tiano.AlgorithmEfi11 ? CodecId.Efi11 : CodecId.Tiano;

        if (data == null)
            return CodecResult.Fail(resolved, damage ?? "Tiano/EFI1.1 decompression failed.");

        if (damage != null)
            return CodecResult.Fail(resolved, $"Tiano/EFI1.1 stream damaged: {damage}");

        if (outLen != data.Length)
            data = data.AsSpan(0, outLen).ToArray();

        int consumed = (int)Math.Min((long)buf.Length, 8L + packedSize);
        return CodecResult.Ok(data, resolved, consumed);
    }

    public static CodecResult EncodeShared(ReadOnlySpan<byte> input, int algorithm, CodecId codecId)
    {
        try
        {
            byte[] src = input.ToArray();
            if (src.Length == 0)
            {
                // Valid 8-byte Tiano/EFI1.1 header with packedSize=0, unpackedSize=0.
                return CodecResult.Ok(new byte[8], codecId, 0);
            }

            byte[] packed = Tiano.Pack(src, algorithm);
            return CodecResult.Ok(packed, codecId, src.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(codecId, $"Tiano/EFI1.1 encode failed: {ex.Message}");
        }
    }
}
