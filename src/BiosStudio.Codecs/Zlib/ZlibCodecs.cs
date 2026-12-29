using System.Buffers.Binary;
using System.IO.Compression;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Zlib;

/// <summary>
/// Standard RFC 1950 Zlib codec (<see cref="CodecId.Zlib"/>) using <see cref="ZLibStream"/>.
/// Used in Dell PFS/.HDR wrappers and standard UEFI/firmware Zlib payloads.
/// </summary>
public sealed class ZlibCodec : ICompressionCodec
{
    public CodecId Id => CodecId.Zlib;
    public string Name => "Zlib (RFC 1950)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        if (input.Length < 2)
            return CodecResult.Fail(Id, "Zlib input too short.");

        try
        {
            using var src = new MemoryStream(input.ToArray(), writable: false);
            using var zs = new ZLibStream(src, CompressionMode.Decompress, leaveOpen: true);
            using var dst = new MemoryStream();
            zs.CopyTo(dst);
            return CodecResult.Ok(dst.ToArray(), Id, (int)src.Position);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"Zlib decode failed: {ex.Message}");
        }
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            using var dst = new MemoryStream();
            using (var zs = new ZLibStream(dst, MapLevel(options?.CompressionLevel ?? 5), leaveOpen: true))
            {
                zs.Write(input);
            }
            return CodecResult.Ok(dst.ToArray(), Id, input.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"Zlib encode failed: {ex.Message}");
        }
    }

    internal static CompressionLevel MapLevel(int level) => level switch
    {
        <= 0 => CompressionLevel.NoCompression,
        <= 3 => CompressionLevel.Fastest,
        <= 7 => CompressionLevel.Optimal,
        _ => CompressionLevel.SmallestSize,
    };
}

/// <summary>
/// Standard RFC 1952 GZip codec (<see cref="CodecId.Gzip"/>) using <see cref="GZipStream"/>.
/// </summary>
public sealed class GzipCodec : ICompressionCodec
{
    public CodecId Id => CodecId.Gzip;
    public string Name => "GZip (RFC 1952)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        if (input.Length < 10 || input[0] != 0x1F || input[1] != 0x8B)
            return CodecResult.Fail(Id, "GZip magic (1F 8B) not found.");

        try
        {
            using var src = new MemoryStream(input.ToArray(), writable: false);
            using var gs = new GZipStream(src, CompressionMode.Decompress, leaveOpen: true);
            using var dst = new MemoryStream();
            gs.CopyTo(dst);
            return CodecResult.Ok(dst.ToArray(), Id, (int)src.Position);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"GZip decode failed: {ex.Message}");
        }
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            using var dst = new MemoryStream();
            using (var gs = new GZipStream(dst, ZlibCodec.MapLevel(options?.CompressionLevel ?? 5), leaveOpen: true))
            {
                gs.Write(input);
            }
            return CodecResult.Ok(dst.ToArray(), Id, input.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"GZip encode failed: {ex.Message}");
        }
    }
}

/// <summary>
/// AMD UEFI / PSP BIOS Directory (<c>$BHD</c> Type <c>0x62</c>, GUID <c>CE3233F5-2CD6-4D87-9152-4A238BB6D1C4</c>)
/// Zlib codec (<see cref="CodecId.AmdZlib"/>).
/// Frame layout: 0x100-byte header with <c>uint32 LE CompressedSize</c> at offset <c>+0x14</c>,
/// followed immediately at <c>+0x100</c> by a standard RFC 1950 Zlib stream (<c>78 DA</c> / <c>78 9C</c>).
/// </summary>
public sealed class AmdZlibCodec : ICompressionCodec
{
    public const int HeaderSize = 0x100;
    public const int CompressedSizeOffset = 0x14;

    public CodecId Id => CodecId.AmdZlib;
    public string Name => "AMD Zlib (0x100 Header + RFC 1950)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        if (input.Length < HeaderSize + 2)
            return CodecResult.Fail(Id, $"AMD Zlib input too short ({input.Length} bytes, need >= 0x102).");

        uint csize = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(CompressedSizeOffset, 4));
        int avail = input.Length - HeaderSize;
        List<string>? warnings = null;

        int payloadLen;
        if (csize > 0 && csize <= (uint)avail)
        {
            payloadLen = (int)csize;
            if (payloadLen != avail)
                warnings = new List<string> { $"AMD-Zlib body length 0x{avail:X} differs from header CompressedSize 0x{csize:X}." };
        }
        else if (csize == 0 && input[HeaderSize] == 0x78)
        {
            payloadLen = avail;
            warnings = new List<string> { "AMD-Zlib header CompressedSize was 0; decoded remaining bytes." };
        }
        else
        {
            return CodecResult.Fail(Id, $"AMD Zlib CompressedSize 0x{csize:X} out of bounds for available payload 0x{avail:X}.");
        }

        try
        {
            using var src = new MemoryStream(input.Slice(HeaderSize, payloadLen).ToArray(), writable: false);
            using var zs = new ZLibStream(src, CompressionMode.Decompress, leaveOpen: false);
            using var dst = new MemoryStream();
            zs.CopyTo(dst);
            return CodecResult.Ok(dst.ToArray(), Id, HeaderSize + payloadLen, warnings);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"AMD Zlib decode failed: {ex.Message}");
        }
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            // AMD BIOS Zlib streams traditionally use SmallestSize / BestCompression ("78 DA").
            CompressionLevel level = options == null
                ? CompressionLevel.SmallestSize
                : ZlibCodec.MapLevel(options.CompressionLevel);

            using var zms = new MemoryStream();
            using (var zs = new ZLibStream(zms, level, leaveOpen: true))
            {
                zs.Write(input);
            }
            byte[] zlibPayload = zms.ToArray();

            byte[] framed = new byte[HeaderSize + zlibPayload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(CompressedSizeOffset, 4), (uint)zlibPayload.Length);
            Buffer.BlockCopy(zlibPayload, 0, framed, HeaderSize, zlibPayload.Length);

            return CodecResult.Ok(framed, Id, input.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"AMD Zlib encode failed: {ex.Message}");
        }
    }
}
