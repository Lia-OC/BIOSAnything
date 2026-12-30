using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs.Legacy;

/// <summary>
/// Bit-exact PhoenixBIOS 4.0 <c>LZINT</c> (<c>phnxdeco</c>-compatible 16-bit LE control-word /
/// 13-bit 8 KB sliding window) decoder and encoder (<see cref="CodecId.PhoenixLzint"/>).
/// </summary>
public sealed class PhoenixLzintCodec : ICompressionCodec
{
    public const int WindowSize = 8192;
    public const int ShortMatchMaxDist = 256;
    public const int ShortMatchMinLen = 2;
    public const int ShortMatchMaxLen = 5;
    public const int LongMatchMinLen = 3;
    public const int LongMatchMaxLen = 256;
    /// <summary>Sanity cap for a declared LZINT output size; protects against header-declared multi-gigabyte allocations.</summary>
    public const int MaxOutputSize = 64 * 1024 * 1024;

    public CodecId Id => CodecId.PhoenixLzint;
    public string Name => "Phoenix LZINT (phnxdeco)";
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
        if (input.Length < 2)
            return CodecResult.Fail(Id, "Phoenix LZINT input too short.");

        int? expected = options?.ExpectedUncompressedSize;
        if (expected is int expSize && (expSize < 0 || expSize > MaxOutputSize))
            return CodecResult.Fail(Id, $"{Name}: declared output size {expSize} B exceeds the {MaxOutputSize >> 20} MB sanity limit.");

        // Cap pre-allocation: never reserve the full ROM-declared size up front (the loops bound output anyway).
        var output = expected.HasValue
            ? new List<byte>(Math.Min(expected.Value, 1 << 20))
            : new List<byte>(Math.Max(256, Math.Min(input.Length, 512 * 1024) * 2));

        int srcPos = 0;
        uint bitBuf = 0;
        int bitCount = 0;

        static int GetBit(ReadOnlySpan<byte> src, ref int posRef, ref uint bufRef, ref int cntRef)
        {
            if (cntRef == 0)
            {
                if (posRef + 2 > src.Length)
                    return -1;
                bufRef = (uint)(src[posRef] | (src[posRef + 1] << 8));
                posRef += 2;
                cntRef = 16;
            }
            int bit = (int)(bufRef & 1u);
            bufRef >>= 1;
            cntRef--;
            return bit;
        }

        bool sawEos = false;
        while (true)
        {
            if (expected.HasValue && output.Count >= expected.Value)
                break;

            int flag = GetBit(input, ref srcPos, ref bitBuf, ref bitCount);
            if (flag < 0)
            {
                if (!expected.HasValue)
                    break;
                return CodecResult.Fail(Id, $"Phoenix LZINT truncated before expected size {expected.Value} (got {output.Count}).");
            }

            if (flag == 1)
            {
                // Literal byte
                if (srcPos >= input.Length)
                    return CodecResult.Fail(Id, "Phoenix LZINT truncated on literal byte.");
                output.Add(input[srcPos++]);
                continue;
            }

            // Back-reference match
            int subFlag = GetBit(input, ref srcPos, ref bitBuf, ref bitCount);
            if (subFlag < 0)
                return CodecResult.Fail(Id, "Phoenix LZINT truncated on match type bit.");

            int distance;
            int length;

            if (subFlag == 0)
            {
                // Short match: 2 bits length (2..5) + 1 byte distance (256 - b => 1..256)
                int b1 = GetBit(input, ref srcPos, ref bitBuf, ref bitCount);
                int b0 = GetBit(input, ref srcPos, ref bitBuf, ref bitCount);
                if (b1 < 0 || b0 < 0 || srcPos >= input.Length)
                    return CodecResult.Fail(Id, "Phoenix LZINT truncated on short match.");

                length = ((b1 << 1) | b0) + 2;
                byte distByte = input[srcPos++];
                distance = 256 - distByte;
            }
            else
            {
                // Long match: 16-bit LE word (bits [15:3] = 8192 - dist, bits [2:0] = len - 2 or 0 for ext)
                if (srcPos + 2 > input.Length)
                    return CodecResult.Fail(Id, "Phoenix LZINT truncated on long match word.");

                ushort w = (ushort)(input[srcPos] | (input[srcPos + 1] << 8));
                srcPos += 2;
                distance = WindowSize - (w >> 3);
                int lenBits = w & 0x07;

                if (lenBits != 0)
                {
                    length = lenBits + 2;
                }
                else
                {
                    if (srcPos >= input.Length)
                        return CodecResult.Fail(Id, "Phoenix LZINT truncated on extended length byte.");

                    byte extLen = input[srcPos++];
                    if (extLen == 0)
                    {
                        sawEos = true;
                        break;
                    }
                    if (extLen == 1)
                    {
                        // 64 KB segment flush NOP
                        continue;
                    }
                    length = extLen + 1;
                }
            }

            if (distance <= 0 || distance > output.Count)
                return CodecResult.Fail(Id, $"Phoenix LZINT invalid back-reference distance {distance} at output offset {output.Count}.");

            int copyStart = output.Count - distance;
            for (int k = 0; k < length; k++)
            {
                if (expected.HasValue && output.Count >= expected.Value)
                    break;
                output.Add(output[copyStart + k]);
            }
        }

        if (expected.HasValue && output.Count != expected.Value)
            return CodecResult.Fail(Id, $"Phoenix LZINT decoded {output.Count} bytes, expected {expected.Value} (eos={sawEos}).");

        return CodecResult.Ok(output.ToArray(), Id, srcPos);
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        const int hashBits = 14;
        const int hashSize = 1 << hashBits;
        const int hashMask = hashSize - 1;
        const int maxChain = 64;
        const int windowMask = WindowSize - 1;

        var output = new List<byte>(Math.Max(16, input.Length));
        int flagWordPos = -1;
        ushort flagWord = 0;
        int flagBits = 0;

        void PutBit(int bit)
        {
            if (flagBits == 0)
            {
                flagWordPos = output.Count;
                output.Add(0);
                output.Add(0);
                flagWord = 0;
            }
            if (bit != 0)
                flagWord |= (ushort)(1 << flagBits);
            flagBits++;
            if (flagBits == 16)
            {
                output[flagWordPos] = (byte)(flagWord & 0xFF);
                output[flagWordPos + 1] = (byte)(flagWord >> 8);
                flagBits = 0;
                flagWordPos = -1;
            }
        }

        void FlushFlags()
        {
            if (flagBits > 0 && flagWordPos >= 0)
            {
                output[flagWordPos] = (byte)(flagWord & 0xFF);
                output[flagWordPos + 1] = (byte)(flagWord >> 8);
                flagBits = 0;
                flagWordPos = -1;
            }
        }

        int[] head = new int[hashSize];
        Array.Fill(head, -1);
        int[] prev = new int[WindowSize];
        Array.Fill(prev, -1);

        int len = input.Length;
        int pos = 0;

        static int Hash2(ReadOnlySpan<byte> s, int p)
            => ((s[p] << 6) ^ s[p + 1]) & hashMask;

        static void InsertHash(ReadOnlySpan<byte> s, int p, int length, int[] headArr, int[] prevArr)
        {
            if (p + 1 >= length) return;
            int h = Hash2(s, p);
            prevArr[p & windowMask] = headArr[h];
            headArr[h] = p;
        }

        while (pos < len)
        {
            int bestLen = 0;
            int bestDist = 0;

            if (pos + 2 <= len)
            {
                int h = Hash2(input, pos);
                int cand = head[h];
                int minPos = Math.Max(0, pos - WindowSize);
                int maxLenHere = Math.Min(LongMatchMaxLen, len - pos);
                int steps = 0;

                while (cand >= minPos && steps++ < maxChain)
                {
                    if (input[cand] == input[pos] && input[cand + 1] == input[pos + 1])
                    {
                        int mLen = 2;
                        while (mLen < maxLenHere && input[cand + mLen] == input[pos + mLen])
                            mLen++;

                        int dist = pos - cand;
                        // Length-2 matches are only legal as short matches (dist <= 256).
                        if (mLen >= 3 || dist <= ShortMatchMaxDist)
                        {
                            if (mLen > bestLen || (mLen == bestLen && dist < bestDist))
                            {
                                bestLen = mLen;
                                bestDist = dist;
                                if (bestLen == maxLenHere)
                                    break;
                            }
                        }
                    }

                    int nextCand = prev[cand & windowMask];
                    if (nextCand >= cand)
                        break;
                    cand = nextCand;
                }
            }

            if (bestLen >= ShortMatchMinLen && bestLen <= ShortMatchMaxLen && bestDist <= ShortMatchMaxDist)
            {
                // Short match: 0, 0, lenBits(2), distByte(256 - dist)
                int lCode = bestLen - 2;
                PutBit(0);
                PutBit(0);
                PutBit((lCode >> 1) & 1);
                PutBit(lCode & 1);
                output.Add((byte)(256 - bestDist));

                for (int k = 0; k < bestLen; k++)
                    InsertHash(input, pos + k, len, head, prev);
                pos += bestLen;
            }
            else if (bestLen >= LongMatchMinLen)
            {
                // Long match: 0, 1, word16 LE [(8192 - dist) << 3 | lenBits], optional extLen
                PutBit(0);
                PutBit(1);
                int distCode = WindowSize - bestDist;
                if (bestLen <= 9)
                {
                    ushort w = (ushort)((distCode << 3) | (bestLen - 2));
                    output.Add((byte)(w & 0xFF));
                    output.Add((byte)(w >> 8));
                }
                else
                {
                    ushort w = (ushort)(distCode << 3);
                    output.Add((byte)(w & 0xFF));
                    output.Add((byte)(w >> 8));
                    output.Add((byte)(bestLen - 1));
                }

                for (int k = 0; k < bestLen; k++)
                    InsertHash(input, pos + k, len, head, prev);
                pos += bestLen;
            }
            else
            {
                // Literal: 1, raw byte
                PutBit(1);
                output.Add(input[pos]);
                InsertHash(input, pos, len, head, prev);
                pos++;
            }
        }

        // End-of-stream marker: 0, 1, 0x0000, extLen = 0x00
        PutBit(0);
        PutBit(1);
        output.Add(0);
        output.Add(0);
        output.Add(0);
        FlushFlags();

        return CodecResult.Ok(output.ToArray(), Id, input.Length);
    }
}
