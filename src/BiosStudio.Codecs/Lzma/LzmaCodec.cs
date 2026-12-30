using System.Buffers.Binary;
using System.Numerics;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Lzma;

/// <summary>
/// Standard UEFI / 7-Zip LZMA1 codec (<see cref="CodecId.Lzma"/>) backed by the battle-tested
/// v1 <see cref="LzmaDecoder"/> and <see cref="Lzma7zEnc"/> (with optional native <c>lzma7zenc.dll</c>
/// acceleration and multi-threaded match-finding).
/// </summary>
public sealed class LzmaCodec : ICompressionCodec
{
    public CodecId Id => CodecId.Lzma;
    public string Name => "LZMA1";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;
        if (framed)
        {
            if (input.Length < 13)
                return CodecResult.Fail(Id, $"LZMA framed input too short ({input.Length} bytes, need >= 13).");

            byte[] buf = input.ToArray();
            byte[]? decoded = TryDecodeFramed(buf, 0, buf.Length, options?.ExpectedUncompressedSize, out int consumed, out string? error);
            if (decoded == null)
                return CodecResult.Fail(Id, error ?? "LZMA1 decode failed.");

            return CodecResult.Ok(decoded, Id, consumed);
        }
        else
        {
            if (options?.ExpectedUncompressedSize is not int expectedSize || expectedSize < 0)
                return CodecResult.Fail(Id, "Raw (unframed) LZMA1 decode requires ExpectedUncompressedSize.");

            if ((ulong)expectedSize > MaxUncompressedSize)
                return CodecResult.Fail(Id, $"Declared LZMA uncompressed size {expectedSize:N0} B exceeds the {MaxUncompressedSize >> 20} MB sanity limit (hostile or corrupt header).");

            if (expectedSize == 0)
                return CodecResult.Ok(Array.Empty<byte>(), Id, 0);

            try
            {
                return DecodeRaw(input, options, expectedSize);
            }
            catch (Exception ex) when (ex is OverflowException or OutOfMemoryException or ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                // Malformed/short inputs must surface as a decode failure, never as an exception escaping Decode().
                return CodecResult.Fail(Id, $"Raw LZMA1 decode aborted: {ex.Message}");
            }
        }
    }

    private CodecResult DecodeRaw(ReadOnlySpan<byte> input, CodecOptions options, int expectedSize)
    {
        byte props = options.LzmaProps ?? 0x5D; // lc=3, lp=0, pb=2
        if (props >= 225)
            return CodecResult.Fail(Id, $"Invalid LZMA props byte 0x{props:X2}.");

        uint dicSize = options.DictionarySize ?? 0x1000000u;
        if (dicSize < 4096) dicSize = 4096;

        int lc = props % 9;
        int lp = (props / 9) % 5;
        int pb = props / 45;

        byte[] padded = new byte[input.Length + 20];
        input.CopyTo(padded);

        var dec = new LzmaDecoder(lc, lp, pb, dicSize);
        dec.Init();
        byte[] dest = new byte[expectedSize];
        SRes res = dec.DecodeToBuf(dest, 0, expectedSize, padded, 0, input.Length,
            ELzmaFinishMode.Any, out ELzmaStatus status, out int destUsed, out int srcUsed);

        if (res != SRes.Ok)
            return CodecResult.Fail(Id, $"Raw LZMA1 decode failed ({res}, status {status}, out {destUsed}/{expectedSize}).");

        byte[] outBytes = destUsed == expectedSize ? dest : dest.AsSpan(0, destUsed).ToArray();
        var warnings = destUsed != expectedSize ? new[] { $"LZMA1 decoded {destUsed} of {expectedSize} bytes (status {status})." } : null;
        return CodecResult.Ok(outBytes, Id, srcUsed, warnings);
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        byte props = options?.LzmaProps ?? 0x5D; // lc=3, lp=0, pb=2
        if (props >= 225)
            return CodecResult.Fail(Id, $"Invalid LZMA props byte 0x{props:X2}.");

        int lc = props % 9;
        int lp = (props / 9) % 5;
        int pb = props / 45;

        uint dicSize;
        if (options?.DictionarySize is uint explicitDic)
        {
            dicSize = explicitDic < 4096u ? 4096u : explicitDic;
        }
        else
        {
            // Keep default dictionary tight for small buffers so unit tests and small modules
            // do not allocate a 16 MiB hash table unnecessarily, while capping at 16 MiB (7z L5).
            uint rounded = BitOperations.RoundUpToPowerOf2((uint)Math.Max(4096, input.Length));
            dicSize = Math.Clamp(rounded, 4096u, 1u << 24);
        }

        bool framed = options?.IncludeFramingHeader ?? true;
        bool writeEndMark = options?.WriteEndMark ?? false;
        int threads = Math.Max(1, options?.ThreadCount ?? 1);
        bool allowNative = options?.AllowNativeAccelerator ?? true;

        byte[] src = input.ToArray();

        // Empty input fast path: emit valid 13-byte header + 5-byte empty RC stream (or end-marked stream).
        if (src.Length == 0)
        {
            if (!framed)
            {
                byte[] emptyStream = writeEndMark
                    ? Lzma7zEnc.EncodeStream(src, lc, lp, pb, dicSize, threads, allowNative: false, writeEndMark: true)
                    : new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00 };
                return CodecResult.Ok(emptyStream, Id, 0);
            }

            byte[] emptyFramed = new byte[13 + 5];
            emptyFramed[0] = props;
            BinaryPrimitives.WriteUInt32LittleEndian(emptyFramed.AsSpan(1, 4), dicSize);
            BinaryPrimitives.WriteUInt64LittleEndian(emptyFramed.AsSpan(5, 8), 0UL);
            return CodecResult.Ok(emptyFramed, Id, 0);
        }

        try
        {
            byte[] encoded = framed
                ? Lzma7zEnc.Encode(src, 0, src.Length, lc, lp, pb, dicSize, writeEndMark, threads, allowNative,
                    options?.LzmaFastBytes ?? 32, options?.LzmaMatchCycles ?? 32)
                : Lzma7zEnc.EncodeStream(src, lc, lp, pb, dicSize, threads, allowNative, writeEndMark,
                    options?.LzmaFastBytes ?? 32, options?.LzmaMatchCycles ?? 32);
            return CodecResult.Ok(encoded, Id, src.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"LZMA1 encode failed: {ex.Message}");
        }
    }

    internal static byte[]? TryDecodeFramed(byte[] rom, int pay, int secEnd, int? expectedOverride, out int consumed, out string? error)
    {
        consumed = 0;
        error = null;
        if (pay + 13 > secEnd || pay + 13 > rom.Length)
        {
            error = "LZMA1 framed header truncated.";
            return null;
        }

        if (TryDecodeAt(rom, pay, secEnd, expectedOverride, out byte[]? decoded, out int used, out string? err1))
        {
            consumed = 13 + used;
            return decoded;
        }

        // Intel-legacy retry: some old compressors prepend a 4-byte prefix before the 13-byte LZMA header.
        // Do NOT retry when the primary header tripped a sanity limit (huge usz/dict): re-reading the
        // garbage 4 bytes further in could coincidentally parse as usz=0 and "succeed" with 0 bytes.
        bool sanityFailure = err1 != null &&
            (err1.Contains("sanity limit", StringComparison.Ordinal) ||
             err1.Contains("truncated", StringComparison.Ordinal) ||
             err1.Contains("aborted", StringComparison.Ordinal));
        int pay2 = pay + 4;
        if (!sanityFailure && pay2 + 13 <= Math.Min(secEnd, rom.Length) && rom[pay2] < 225)
        {
            if (TryDecodeAt(rom, pay2, secEnd, expectedOverride, out byte[]? decoded2, out int used2, out _))
            {
                consumed = 4 + 13 + used2;
                return decoded2;
            }
        }

        error = err1;
        return null;
    }

    /// <summary>Sanity cap for declared LZMA uncompressed sizes (a 13-byte header can claim 2^63 bytes).</summary>
    internal const ulong MaxUncompressedSize = 512UL * 1024 * 1024;

    private static bool TryDecodeAt(byte[] rom, int pay, int secEnd, int? expectedOverride, out byte[]? decoded, out int srcUsed, out string? error)
    {
        decoded = null;
        srcUsed = 0;
        error = null;

        try
        {
            return TryDecodeAtCore(rom, pay, secEnd, expectedOverride, out decoded, out srcUsed, out error);
        }
        catch (Exception ex) when (ex is OverflowException or OutOfMemoryException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // Malformed header sizes must surface as a decode failure, never as an exception escaping Decode().
            decoded = null;
            srcUsed = 0;
            error = $"LZMA1 decode aborted: {ex.Message}";
            return false;
        }
    }

    private static bool TryDecodeAtCore(byte[] rom, int pay, int secEnd, int? expectedOverride, out byte[]? decoded, out int srcUsed, out string? error)
    {
        decoded = null;
        srcUsed = 0;
        error = null;

        int props = rom[pay];
        if (props >= 225)
        {
            error = $"Invalid LZMA props byte 0x{props:X2}.";
            return false;
        }

        uint dicRaw = LzmaDecoder.ReadLE32(rom, pay + 1);
        ulong usz = LzmaDecoder.ReadLE64(rom, pay + 5);

        if (usz == ulong.MaxValue)
        {
            if (expectedOverride is int ov && ov >= 0)
                usz = (ulong)ov;
            else
            {
                // End-marked stream with unknown length: decode iteratively in chunks.
                return TryDecodeUnknownLength(rom, pay, secEnd, props, dicRaw, out decoded, out srcUsed, out error);
            }
        }

        if (usz == 0)
        {
            decoded = Array.Empty<byte>();
            return true;
        }
        if (usz > MaxUncompressedSize)
        {
            error = $"Declared LZMA uncompressed size {usz:N0} B exceeds the {MaxUncompressedSize / (1024 * 1024)} MB sanity limit (hostile or corrupt header).";
            return false;
        }

        int uszI = (int)usz;
        int lc = props % 9;
        int lp = (props / 9) % 5;
        int pb = props / 45;
        uint dicSize = dicRaw < 4096u ? 4096u : dicRaw;

        int streamEnd = Math.Min(secEnd, rom.Length);
        int streamLen = streamEnd - (pay + 13);
        if (streamLen < 0)
        {
            error = "LZMA stream truncated.";
            return false;
        }

        byte[] input = new byte[streamLen + 20];
        Array.Copy(rom, pay + 13, input, 0, streamLen);

        var dec = new LzmaDecoder(lc, lp, pb, dicSize);
        dec.Init();
        byte[] dest = new byte[uszI];
        SRes res = dec.DecodeToBuf(dest, 0, uszI, input, 0, streamLen,
            ELzmaFinishMode.Any, out ELzmaStatus status, out int destUsed, out srcUsed);

        if (res != SRes.Ok)
        {
            error = $"LZMA1 decode error {res} (status {status}) after out {destUsed}/{uszI}.";
            return false;
        }

        // Truncated / damaged streams used to be reported as clean decodes (status NeedsMoreInput /
        // NotFinished with fewer bytes than declared). Only accept a stream that produced the declared
        // size or genuinely ended (end-mark / maybe-finished-without-mark).
        bool endedProperly = status == ELzmaStatus.FinishedWithMark || status == ELzmaStatus.MaybeFinishedWithoutMark;
        if (destUsed < uszI && !endedProperly)
        {
            error = $"LZMA1 stream truncated: decoded {destUsed} of {uszI} declared bytes (status {status}).";
            return false;
        }

        // Never let a wild declared size drive a multi-hundred-MB allocation: the cap is enforced on usz
        // before decoding (see MaxUncompressedSize check above).
        decoded = destUsed == uszI ? dest : dest.AsSpan(0, destUsed).ToArray();
        return true;
    }

    private static bool TryDecodeUnknownLength(byte[] rom, int pay, int secEnd, int props, uint dicRaw,
        out byte[]? decoded, out int srcUsed, out string? error)
    {
        decoded = null;
        srcUsed = 0;
        error = null;

        int lc = props % 9;
        int lp = (props / 9) % 5;
        int pb = props / 45;
        uint dicSize = dicRaw < 4096u ? 4096u : dicRaw;

        int streamEnd = Math.Min(secEnd, rom.Length);
        int streamLen = streamEnd - (pay + 13);
        if (streamLen <= 0)
        {
            error = "LZMA unknown-length stream is empty.";
            return false;
        }

        byte[] input = new byte[streamLen + 20];
        Array.Copy(rom, pay + 13, input, 0, streamLen);

        var dec = new LzmaDecoder(lc, lp, pb, dicSize);
        dec.Init();

        using var ms = new MemoryStream();
        byte[] chunk = new byte[65536];
        int inPos = 0;

        while (true)
        {
            SRes res = dec.DecodeToBuf(chunk, 0, chunk.Length, input, inPos, streamLen - inPos,
                ELzmaFinishMode.Any, out ELzmaStatus status, out int outUsed, out int used);
            if (res != SRes.Ok)
            {
                error = $"LZMA1 unknown-length decode failed ({res}, status {status}).";
                return false;
            }
            if (outUsed > 0)
            {
                if (ms.Length + outUsed > (long)MaxUncompressedSize)
                {
                    error = $"LZMA1 unknown-length stream exceeds the {MaxUncompressedSize / (1024 * 1024)} MB sanity limit.";
                    return false;
                }
                ms.Write(chunk, 0, outUsed);
            }
            inPos += used;
            if (status == ELzmaStatus.FinishedWithMark || status == ELzmaStatus.MaybeFinishedWithoutMark)
                break;
            if (outUsed == 0 && used == 0)
                break;
        }

        srcUsed = inPos;
        decoded = ms.ToArray();
        return true;
    }
}
