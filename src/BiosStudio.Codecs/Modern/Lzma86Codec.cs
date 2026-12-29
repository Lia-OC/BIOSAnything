using System.Buffers.Binary;
using System.Numerics;
using BiosStudio.Codecs.Lzma;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Modern;

/// <summary>
/// UEFI LZMA86 / LZMAF86 codec (<see cref="CodecId.Lzma86"/>): exact 7-Zip / EDK2 x86 BCJ
/// (<c>x86_Convert</c> CALL/JMP <c>0xE8</c>/<c>0xE9</c>) branch filter combined with LZMA1.
/// Supports:
/// - 14-byte 7-Zip / UEFI <c>Lzma86</c> header: <c>[useFilter:1][props:1][dict:4 LE][usize:8 LE][stream]</c>
/// - 13-byte EDK2 <c>EFI_GUIDED_SECTION_LZMAF86</c> header: <c>[props:1][dict:4 LE][usize:8 LE][stream]</c> (implicit filter=1)
/// - 5-byte <c>ctype=0x86</c> raw header (<c>IncludeFramingHeader=false</c>): <c>[props:1][dict:4 LE][stream]</c> with <c>ExpectedUncompressedSize</c>.
/// </summary>
public sealed class Lzma86Codec : ICompressionCodec
{
    private readonly LzmaCodec _lzma = new();

    public CodecId Id => CodecId.Lzma86;
    public string Name => "LZMA86 (x86 BCJ + LZMA1)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    private static bool Test86MSByte(byte b) => (((b + 1) & 0xFE) == 0);

    /// <summary>
    /// Exact C# port of Igor Pavlov's 7-Zip / EDK2 <c>Bra86.c</c> (<c>x86_Convert</c>).
    /// Converts relative x86 <c>CALL</c> (<c>0xE8</c>) and <c>JMP</c> (<c>0xE9</c>) 32-bit
    /// displacements to absolute addresses when <paramref name="encoding"/> is true, and
    /// restores the exact original bytes when <paramref name="encoding"/> is false.
    /// </summary>
    public static int X86BcjConvert(Span<byte> data, uint ip, ref uint state, bool encoding)
    {
        int size = data.Length;
        uint mask = state & 7u;
        if (size < 5)
            return 0;

        int limit = size - 4;
        ip += 5;
        int pos = 0;

        while (true)
        {
            int p = pos;
            for (; p < limit; p++)
            {
                if ((data[p] & 0xFE) == 0xE8)
                    break;
            }

            int d = p - pos;
            pos = p;
            if (p >= limit)
                break;

            if (d > 2)
            {
                mask = 0;
            }
            else
            {
                mask >>= d;
                if (mask != 0 && (mask > 4 || mask == 3 || Test86MSByte(data[p + (int)(mask >> 1) + 1])))
                {
                    mask = (mask >> 1) | 4u;
                    pos++;
                    continue;
                }
            }

            if (Test86MSByte(data[p + 4]))
            {
                uint v = ((uint)data[p + 4] << 24)
                       | ((uint)data[p + 3] << 16)
                       | ((uint)data[p + 2] << 8)
                       | data[p + 1];
                uint cur = ip + (uint)pos;
                pos += 5;

                if (encoding)
                    v += cur;
                else
                    v -= cur;

                if (mask != 0)
                {
                    int sh = (int)((mask & 6u) << 2);
                    if (Test86MSByte((byte)(v >> sh)))
                    {
                        v ^= (0x100u << sh) - 1u;
                        if (encoding)
                            v += cur;
                        else
                            v -= cur;
                    }
                    mask = 0;
                }

                data[p + 1] = (byte)v;
                data[p + 2] = (byte)(v >> 8);
                data[p + 3] = (byte)(v >> 16);
                data[p + 4] = (byte)(0 - ((v >> 24) & 1u));
            }
            else
            {
                mask = (mask >> 1) | 4u;
                pos++;
            }
        }

        state = mask;
        return pos;
    }

    /// <summary>Applies the forward x86 BCJ filter to a copy of <paramref name="data"/>.</summary>
    public static byte[] X86BcjEncode(ReadOnlySpan<byte> data, uint ip = 0)
    {
        byte[] copy = data.ToArray();
        uint state = 0;
        X86BcjConvert(copy, ip, ref state, encoding: true);
        return copy;
    }

    /// <summary>Applies the inverse x86 BCJ filter in-place to <paramref name="data"/>.</summary>
    public static void X86BcjDecodeInPlace(Span<byte> data, uint ip = 0)
    {
        uint state = 0;
        X86BcjConvert(data, ip, ref state, encoding: false);
    }

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;

        if (!framed)
        {
            // UEFI type-0x01 ctype=0x86 format: [props:1][dict:4 LE][lzma_stream], usize from ExpectedUncompressedSize.
            if (options?.ExpectedUncompressedSize is not int expected || expected < 0)
                return CodecResult.Fail(Id, "Unframed LZMA86 (ctype=0x86) decode requires ExpectedUncompressedSize.");
            if (input.Length < 5)
                return CodecResult.Fail(Id, $"Unframed LZMA86 payload too short ({input.Length} bytes).");

            byte props = input[0];
            uint dicSize = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(1, 4));
            var rawOpts = new CodecOptions
            {
                IncludeFramingHeader = false,
                LzmaProps = props,
                DictionarySize = dicSize,
                ExpectedUncompressedSize = expected,
            };
            var dec = _lzma.Decode(input.Slice(5), rawOpts);
            if (!dec.Success)
                return CodecResult.Fail(Id, dec.Error ?? "LZMA86 inner LZMA1 decode failed.");

            byte[] outBytes = dec.Data;
            X86BcjDecodeInPlace(outBytes);
            return CodecResult.Ok(outBytes, Id, 5 + dec.ConsumedBytes, dec.Warnings);
        }

        // Standard 14-byte Lzma86 framing: [useFilter: 0 or 1][13-byte LZMA1 header + stream]
        if (input.Length >= 14 && (input[0] == 0 || input[0] == 1) && input[1] < 225)
        {
            bool useFilter = input[0] == 1;
            var lzmaRes = _lzma.Decode(input.Slice(1), new CodecOptions
            {
                IncludeFramingHeader = true,
                ExpectedUncompressedSize = options?.ExpectedUncompressedSize,
            });
            if (lzmaRes.Success)
            {
                byte[] outBytes = lzmaRes.Data;
                if (useFilter)
                    X86BcjDecodeInPlace(outBytes);
                return CodecResult.Ok(outBytes, Id, 1 + lzmaRes.ConsumedBytes, lzmaRes.Warnings);
            }
        }

        // Fallback: EDK2 13-byte LZMAF86 guided section payload (no leading filter byte; filter always applied)
        if (input.Length >= 13 && input[0] < 225)
        {
            var lzmaRes = _lzma.Decode(input, new CodecOptions
            {
                IncludeFramingHeader = true,
                ExpectedUncompressedSize = options?.ExpectedUncompressedSize,
            });
            if (lzmaRes.Success)
            {
                byte[] outBytes = lzmaRes.Data;
                X86BcjDecodeInPlace(outBytes);
                return CodecResult.Ok(outBytes, Id, lzmaRes.ConsumedBytes, lzmaRes.Warnings);
            }
            return CodecResult.Fail(Id, lzmaRes.Error ?? "LZMA86 decode failed.");
        }

        return CodecResult.Fail(Id, $"Invalid LZMA86 header (length={input.Length}).");
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;
        byte[] filtered = X86BcjEncode(input);

        if (!framed)
        {
            // ctype=0x86 format: [props:1][dict:4 LE][raw lzma stream]
            byte props = options?.LzmaProps ?? 0x5D;
            uint dicSize = options?.DictionarySize ?? Math.Clamp(BitOperations.RoundUpToPowerOf2((uint)Math.Max(4096, filtered.Length)), 4096u, 1u << 24);
            var rawOpts = new CodecOptions
            {
                IncludeFramingHeader = false,
                LzmaProps = props,
                DictionarySize = dicSize,
                WriteEndMark = options?.WriteEndMark ?? false,
                ThreadCount = options?.ThreadCount ?? 1,
                AllowNativeAccelerator = options?.AllowNativeAccelerator ?? true,
            };
            var enc = _lzma.Encode(filtered, rawOpts);
            if (!enc.Success)
                return CodecResult.Fail(Id, enc.Error ?? "LZMA86 encode failed.");

            byte[] outBuf = new byte[5 + enc.Data.Length];
            outBuf[0] = props;
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(1, 4), dicSize);
            Buffer.BlockCopy(enc.Data, 0, outBuf, 5, enc.Data.Length);
            return CodecResult.Ok(outBuf, Id, input.Length);
        }

        // Standard 14-byte Lzma86 header: [0x01][13-byte LZMA1 framed payload]
        var lzmaEnc = _lzma.Encode(filtered, new CodecOptions
        {
            IncludeFramingHeader = true,
            LzmaProps = options?.LzmaProps,
            DictionarySize = options?.DictionarySize,
            WriteEndMark = options?.WriteEndMark ?? false,
            ThreadCount = options?.ThreadCount ?? 1,
            AllowNativeAccelerator = options?.AllowNativeAccelerator ?? true,
        });
        if (!lzmaEnc.Success)
            return CodecResult.Fail(Id, lzmaEnc.Error ?? "LZMA86 encode failed.");

        byte[] result = new byte[1 + lzmaEnc.Data.Length];
        result[0] = 0x01; // x86 BCJ filter active
        Buffer.BlockCopy(lzmaEnc.Data, 0, result, 1, lzmaEnc.Data.Length);
        return CodecResult.Ok(result, Id, input.Length);
    }
}
