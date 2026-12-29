using System.Buffers.Binary;
using System.IO.Compression;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Modern;

/// <summary>
/// UEFI Brotli codec (<see cref="CodecId.Brotli"/>, GUID <c>3D532050-5CDA-4FD0-879E-0F7F630D5AFB</c>)
/// using built-in <see cref="BrotliStream"/> (RFC 7932) with optional 16-byte EDK2 Brotli section header:
/// <c>[uint64 LE UncompressedSize][uint64 LE ScratchSize][Brotli stream]</c>.
/// </summary>
public sealed class BrotliCodec : ICompressionCodec
{
    public const int UefiHeaderSize = 16;

    public CodecId Id => CodecId.Brotli;
    public string Name => "Brotli (UEFI / RFC 7932)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;

        if (framed && input.Length >= UefiHeaderSize)
        {
            ulong declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(0, 8));
            ulong scratchSize = BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(8, 8));

            if (declaredSize <= int.MaxValue && scratchSize <= (1UL << 32))
            {
                if (TryDecompressRaw(input.Slice(UefiHeaderSize), out byte[]? data, out string? err) && data != null)
                {
                    if ((ulong)data.Length == declaredSize)
                        return CodecResult.Ok(data, Id, input.Length);

                    // If stream decoded cleanly with slightly different length, only accept if raw fallback fails.
                    if (TryDecompressRaw(input, out byte[]? rawData, out _) && rawData != null)
                        return CodecResult.Ok(rawData, Id, input.Length, new[] { "Decoded as raw Brotli stream (no 16-byte UEFI header)." });

                    return CodecResult.Fail(Id, $"UEFI Brotli size mismatch: decoded {data.Length}, header declared {declaredSize}.");
                }
                else
                {
                    // Fallback: maybe caller passed a raw Brotli stream with default IncludeFramingHeader=true.
                    if (TryDecompressRaw(input, out byte[]? rawData, out _) && rawData != null)
                        return CodecResult.Ok(rawData, Id, input.Length, new[] { "Decoded as raw Brotli stream (no 16-byte UEFI header)." });

                    return CodecResult.Fail(Id, err ?? "UEFI Brotli decompression failed.");
                }
            }
        }

        if (TryDecompressRaw(input, out byte[]? rawOut, out string? rawErr) && rawOut != null)
            return CodecResult.Ok(rawOut, Id, input.Length);

        return CodecResult.Fail(Id, rawErr ?? "Brotli decompression failed.");
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;
        CompressionLevel level = MapLevel(options?.CompressionLevel ?? 5);

        try
        {
            using var ms = new MemoryStream();
            if (framed)
            {
                Span<byte> hdr = stackalloc byte[UefiHeaderSize];
                ulong usize = (ulong)input.Length;
                // EDK2 BrotliCustomDecompressLib scratch estimate: ring buffer + metadata headroom.
                ulong scratch = usize + 0x40000UL;
                BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(0, 8), usize);
                BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), scratch);
                ms.Write(hdr);
            }

            using (var bs = new BrotliStream(ms, level, leaveOpen: true))
            {
                bs.Write(input);
            }

            return CodecResult.Ok(ms.ToArray(), Id, input.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"Brotli encode failed: {ex.Message}");
        }
    }

    private static bool TryDecompressRaw(ReadOnlySpan<byte> payload, out byte[]? data, out string? error)
    {
        data = null;
        error = null;
        try
        {
            using var src = new MemoryStream(payload.ToArray(), writable: false);
            using var bs = new BrotliStream(src, CompressionMode.Decompress, leaveOpen: false);
            using var dst = new MemoryStream();
            bs.CopyTo(dst);
            data = dst.ToArray();
            return true;
        }
        catch (Exception ex)
        {
            error = $"Brotli decode failed: {ex.Message}";
            return false;
        }
    }

    private static CompressionLevel MapLevel(int level) => level switch
    {
        <= 0 => CompressionLevel.NoCompression,
        <= 3 => CompressionLevel.Fastest,
        <= 7 => CompressionLevel.Optimal,
        _ => CompressionLevel.SmallestSize,
    };
}
