using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Legacy;

/// <summary>
/// Classic PhoenixBIOS 4.0 <c>LZSS</c> codec (<see cref="CodecId.PhoenixLzss"/>):
/// 4 KB (<c>4096</c>-byte) ring buffer initialized at <c>r = 4078 (0xFEE)</c> filled with <c>0x20</c>,
/// 8-bit LSB-first flag byte (<c>1</c>=literal, <c>0</c>=12-bit ring offset + 4-bit length+3).
/// </summary>
public sealed class PhoenixLzssCodec : ICompressionCodec
{
    public const int RingSize = 4096;
    public const int RingMask = RingSize - 1;
    public const int MaxMatchLen = 18;
    public const int MinMatchLen = 3;
    public const int InitialRingPos = RingSize - MaxMatchLen; // 4078 (0xFEE)
    public const byte DefaultRingFill = 0x20;
    /// <summary>Sanity cap for a declared LZSS output size; protects against header-declared multi-gigabyte allocations.</summary>
    public const int MaxOutputSize = 64 * 1024 * 1024;

    public CodecId Id => CodecId.PhoenixLzss;
    public string Name => "Phoenix LZSS (4KB Ring)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            return DecodeCore(input, options);
        }
        catch (Exception ex) when (ex is OutOfMemoryException or OverflowException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return CodecResult.Fail(Id, $"{Name}: decode failed: {ex.Message}");
        }
    }

    private CodecResult DecodeCore(ReadOnlySpan<byte> input, CodecOptions? options)
    {
        int? expected = options?.ExpectedUncompressedSize;
        if (expected == 0 || (input.Length == 0 && !expected.HasValue))
            return CodecResult.Ok(Array.Empty<byte>(), Id, 0);

        if (expected is int expSize && (expSize < 0 || expSize > MaxOutputSize))
            return CodecResult.Fail(Id, $"{Name}: declared output size {expSize} B exceeds the {MaxOutputSize >> 20} MB sanity limit.");

        byte[] ring = new byte[RingSize];
        Array.Fill(ring, DefaultRingFill);
        int r = InitialRingPos;

        // Cap pre-allocation: never reserve the full ROM-declared size up front (the loops bound output anyway).
        var output = expected.HasValue
            ? new List<byte>(Math.Min(expected.Value, 1 << 20))
            : new List<byte>(Math.Max(256, Math.Min(input.Length, 512 * 1024) * 2));
        int srcPos = 0;
        uint flags = 0;

        while (true)
        {
            if (expected.HasValue && output.Count >= expected.Value)
                break;

            flags >>= 1;
            if ((flags & 0x100u) == 0)
            {
                if (srcPos >= input.Length)
                    break;
                flags = (uint)input[srcPos++] | 0xFF00u;
            }

            if ((flags & 1u) != 0)
            {
                if (srcPos >= input.Length)
                    break;
                byte lit = input[srcPos++];
                output.Add(lit);
                ring[r] = lit;
                r = (r + 1) & RingMask;
            }
            else
            {
                if (srcPos + 2 > input.Length)
                    break;
                int lo = input[srcPos++];
                int hi = input[srcPos++];
                int idx = lo | ((hi & 0xF0) << 4);
                int matchLen = (hi & 0x0F) + MinMatchLen;

                for (int k = 0; k < matchLen; k++)
                {
                    if (expected.HasValue && output.Count >= expected.Value)
                        break;
                    byte c = ring[(idx + k) & RingMask];
                    output.Add(c);
                    ring[r] = c;
                    r = (r + 1) & RingMask;
                }
            }
        }

        if (expected.HasValue && output.Count != expected.Value)
            return CodecResult.Fail(Id, $"Phoenix LZSS decoded {output.Count} bytes, expected {expected.Value}.");

        return CodecResult.Ok(output.ToArray(), Id, srcPos);
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        if (input.Length == 0)
            return CodecResult.Ok(Array.Empty<byte>(), Id, 0);

        const int hashBits = 13;
        const int hashSize = 1 << hashBits;
        const int hashMask = hashSize - 1;
        const int maxChain = 64;
        const int maxDist = RingSize - MaxMatchLen; // 4078: never collides with live write window

        int[] head = new int[hashSize];
        Array.Fill(head, -1);
        int[] prev = new int[RingSize];
        Array.Fill(prev, -1);

        var output = new List<byte>(Math.Max(16, input.Length));
        Span<byte> groupBuf = stackalloc byte[1 + 16]; // 1 flag byte + up to 8 x 2-byte tokens
        int groupLen = 1;
        byte flagByte = 0;
        byte flagMask = 1;

        void FlushGroup(List<byte> dst, Span<byte> buf, ref int lenRef, ref byte fByte, ref byte fMask)
        {
            if (lenRef <= 1) return;
            buf[0] = fByte;
            for (int i = 0; i < lenRef; i++)
                dst.Add(buf[i]);
            lenRef = 1;
            fByte = 0;
            fMask = 1;
        }

        static int Hash3(ReadOnlySpan<byte> s, int p)
            => ((s[p] << 5) ^ (s[p + 1] << 2) ^ s[p + 2]) & hashMask;

        int srcLen = input.Length;
        int pos = 0;

        static void InsertHash(ReadOnlySpan<byte> s, int p, int length, int[] headArr, int[] prevArr)
        {
            if (p + 2 >= length) return;
            int h = Hash3(s, p);
            prevArr[p & RingMask] = headArr[h];
            headArr[h] = p;
        }

        while (pos < srcLen)
        {
            int bestLen = 0;
            int bestSrcPos = 0;

            if (pos + MinMatchLen <= srcLen)
            {
                int h = Hash3(input, pos);
                int cand = head[h];
                int minPos = Math.Max(0, pos - maxDist);
                int maxLenHere = Math.Min(MaxMatchLen, srcLen - pos);
                int steps = 0;

                while (cand >= minPos && steps++ < maxChain)
                {
                    if (input[cand] == input[pos]
                        && input[cand + 1] == input[pos + 1]
                        && input[cand + 2] == input[pos + 2])
                    {
                        int mLen = 3;
                        while (mLen < maxLenHere && input[cand + mLen] == input[pos + mLen])
                            mLen++;

                        if (mLen > bestLen)
                        {
                            bestLen = mLen;
                            bestSrcPos = cand;
                            if (bestLen == maxLenHere)
                                break;
                        }
                    }

                    int nextCand = prev[cand & RingMask];
                    if (nextCand >= cand)
                        break;
                    cand = nextCand;
                }
            }

            if (bestLen >= MinMatchLen)
            {
                int ringIdx = (InitialRingPos + bestSrcPos) & RingMask;
                groupBuf[groupLen++] = (byte)(ringIdx & 0xFF);
                groupBuf[groupLen++] = (byte)(((ringIdx >> 4) & 0xF0) | ((bestLen - MinMatchLen) & 0x0F));
                // flag bit stays 0 for match

                for (int k = 0; k < bestLen; k++)
                    InsertHash(input, pos + k, srcLen, head, prev);
                pos += bestLen;
            }
            else
            {
                flagByte |= flagMask;
                groupBuf[groupLen++] = input[pos];
                InsertHash(input, pos, srcLen, head, prev);
                pos++;
            }

            if (flagMask == 0x80)
                FlushGroup(output, groupBuf, ref groupLen, ref flagByte, ref flagMask);
            else
                flagMask <<= 1;
        }

        FlushGroup(output, groupBuf, ref groupLen, ref flagByte, ref flagMask);
        return CodecResult.Ok(output.ToArray(), Id, input.Length);
    }
}
