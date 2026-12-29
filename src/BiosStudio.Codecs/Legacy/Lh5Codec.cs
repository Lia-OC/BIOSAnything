using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Codecs.Legacy;

/// <summary>
/// Parsed LHA Level-0 or Level-1 header as used by Award 4.51PG / Phoenix-Award 6.00PG
/// and hybrid AMIBIOS6 containers.
/// </summary>
public sealed class LhaHeaderInfo
{
    public byte Level { get; init; }
    public string Method { get; init; } = "";
    public int BaseHeaderSize { get; init; }
    public int TotalHeaderSize { get; init; }
    public int SkipSize { get; init; }
    public int CompressedPayloadSize { get; init; }
    public int OriginalSize { get; init; }
    public ushort LoadOffset { get; init; }
    public ushort LoadSegment { get; init; }
    public byte Attributes { get; init; }
    public string Filename { get; init; } = "";
    public ushort FileCrc16 { get; init; }
    public byte OsId { get; init; }
    public byte HeaderChecksum { get; init; }
    public bool HeaderChecksumValid { get; init; }
    public List<(byte Type, byte[] Data)> ExtendedHeaders { get; } = new();
}

/// <summary>
/// Pure-managed LHA/LZH <c>-lh5-</c> codec (<see cref="CodecId.Lh5"/>):
/// 8 KB sliding window (<c>DICBIT=13</c>, <c>THRESHOLD=3</c>, <c>MAXMATCH=256</c>) with
/// block-based dynamic canonical Huffman coding (<c>NC=510</c>, <c>NP=14</c>, <c>NT=19</c>).
/// Supports both Award LHA Level-0/1 framed modules and AMI/Phoenix headerless raw <c>-lh5-</c> streams.
/// </summary>
public sealed class Lh5Codec : ICompressionCodec
{
    public const int DicBit = 13;
    public const int DicSize = 1 << DicBit;         // 8192
    public const int DicMask = DicSize - 1;
    public const int Threshold = 3;
    public const int MaxMatch = 256;
    public const int NC = 256 + MaxMatch + 2 - Threshold; // 510
    public const int CBit = 9;
    public const int NP = DicBit + 1;               // 14
    public const int PBit = 4;
    public const int NT = 19;
    public const int TBit = 5;
    public const int MaxCodeLen = 16;
    public const int DefaultBlockSymbols = 16384;
    /// <summary>Sanity cap for a declared -lh5- output size; protects against header-declared multi-gigabyte allocations.</summary>
    public const int MaxOutputSize = 64 * 1024 * 1024;

    public CodecId Id => CodecId.Lh5;
    public string Name => "LZH -lh5- (Award / AMIBIOS / Phoenix)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            return DecodeCore(input, options);
        }
        catch (Exception ex) when (ex is OutOfMemoryException or OverflowException or ArgumentOutOfRangeException)
        {
            return CodecResult.Fail(Id, $"LZH -lh5- decode failed: {ex.Message}");
        }
    }

    private CodecResult DecodeCore(ReadOnlySpan<byte> input, CodecOptions? options)
    {
        bool allowFraming = options?.IncludeFramingHeader ?? true;

        if (allowFraming && TryParseLhaHeader(input, out LhaHeaderInfo? hdr, out _) && hdr != null)
        {
            if (hdr.Method == "-lh0-")
            {
                if (hdr.TotalHeaderSize + hdr.CompressedPayloadSize > input.Length)
                    return CodecResult.Fail(CodecId.Lh0, "LHA -lh0- payload truncated.");

                byte[] stored = input.Slice(hdr.TotalHeaderSize, hdr.CompressedPayloadSize).ToArray();
                ushort crc = Checksums.Crc16Arc(stored);
                var warns = new List<string>();
                if (!hdr.HeaderChecksumValid)
                    warns.Add("LHA header checksum mismatch.");
                if (crc != hdr.FileCrc16)
                    return CodecResult.Fail(CodecId.Lh0, $"LHA -lh0- CRC-16 mismatch (computed 0x{crc:X4}, header 0x{hdr.FileCrc16:X4}).");

                return CodecResult.Ok(stored, CodecId.Lh0, hdr.TotalHeaderSize + hdr.CompressedPayloadSize, warns.Count > 0 ? warns : null);
            }

            if (hdr.Method == "-lh5-")
            {
                if (hdr.TotalHeaderSize + hdr.CompressedPayloadSize > input.Length)
                    return CodecResult.Fail(Id, "LHA -lh5- payload truncated.");

                ReadOnlySpan<byte> payload = input.Slice(hdr.TotalHeaderSize, hdr.CompressedPayloadSize);
                byte[]? decoded = DecodeRawLh5(payload, hdr.OriginalSize, out _, out string? err);
                if (decoded == null)
                    return CodecResult.Fail(Id, err ?? "LHA -lh5- decode failed.");

                ushort crc = Checksums.Crc16Arc(decoded);
                if (crc != hdr.FileCrc16)
                    return CodecResult.Fail(Id, $"LHA -lh5- CRC-16 mismatch (computed 0x{crc:X4}, header 0x{hdr.FileCrc16:X4}).");

                var warns = hdr.HeaderChecksumValid ? null : new[] { "LHA header checksum mismatch." };
                return CodecResult.Ok(decoded, Id, hdr.TotalHeaderSize + hdr.CompressedPayloadSize, warns);
            }

            return CodecResult.Fail(Id, $"Unsupported LHA method '{hdr.Method}'.");
        }

        // Headerless raw -lh5- stream (AMIBIOS8 / Phoenix)
        byte[]? rawDecoded = DecodeRawLh5(input, options?.ExpectedUncompressedSize, out int consumed, out string? rawErr);
        if (rawDecoded == null)
            return CodecResult.Fail(Id, rawErr ?? "Raw -lh5- decode failed.");

        return CodecResult.Ok(rawDecoded, Id, consumed);
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        try
        {
            byte[] compressed = EncodeRawLh5(input);
            bool framed = options?.IncludeFramingHeader ?? true;
            if (!framed)
                return CodecResult.Ok(compressed, Id, input.Length);

            ushort crc = Checksums.Crc16Arc(input);
            byte[] header = BuildLhaHeader("-lh5-", compressed.Length, input.Length, crc);
            byte[] output = new byte[header.Length + compressed.Length];
            Buffer.BlockCopy(header, 0, output, 0, header.Length);
            Buffer.BlockCopy(compressed, 0, output, header.Length, compressed.Length);
            return CodecResult.Ok(output, Id, input.Length);
        }
        catch (Exception ex)
        {
            return CodecResult.Fail(Id, $"LZH -lh5- encode failed: {ex.Message}");
        }
    }

    // =========================================================================
    //  Award / Standard LHA Level-0 & Level-1 Header Parser and Builder
    // =========================================================================

    public static bool TryParseLhaHeader(ReadOnlySpan<byte> data, out LhaHeaderInfo? header, out string? error)
    {
        header = null;
        error = null;

        if (data.Length < 22)
        {
            error = "Data too short for LHA header.";
            return false;
        }

        int hdrSize = data[0];
        if (hdrSize < 20 || hdrSize + 2 > data.Length)
        {
            error = "Invalid LHA base header size.";
            return false;
        }

        // Check "-lh" ... "-"
        if (data[2] != (byte)'-' || data[3] != (byte)'l' || data[4] != (byte)'h' || data[6] != (byte)'-')
        {
            error = "Missing -lhX- method signature.";
            return false;
        }

        string method = Encoding.ASCII.GetString(data.Slice(2, 5));
        byte storedChecksum = data[1];
        byte computedChecksum = Checksums.Sum8(data.Slice(2, hdrSize));
        bool checksumValid = storedChecksum == computedChecksum;

        uint skipSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(7, 4));
        uint origSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(11, 4));
        ushort loadOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(15, 2));
        ushort loadSegment = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(17, 2));
        byte attr = data[19];
        byte level = data[20];

        if (level != 0 && level != 1)
        {
            error = $"Unsupported LHA header level {level}.";
            return false;
        }

        int nameLen = data[21];
        int afterName = 22 + nameLen;
        if (afterName + 2 > hdrSize + 2)
        {
            error = "LHA filename extends past base header.";
            return false;
        }

        string filename = nameLen > 0 ? Encoding.ASCII.GetString(data.Slice(22, nameLen)) : "";
        ushort fileCrc = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(afterName, 2));
        byte osId = 0;

        int totalHeaderSize = hdrSize + 2;
        int extBytesTotal = 0;
        var extList = new List<(byte Type, byte[] Data)>();

        if (level == 1)
        {
            if (afterName + 5 > totalHeaderSize)
            {
                error = "LHA Level-1 header truncated before OsId/NextExtSize.";
                return false;
            }
            osId = data[afterName + 2];
            ushort nextExtSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(totalHeaderSize - 2, 2));
            int pos = totalHeaderSize;

            while (nextExtSize != 0)
            {
                if (nextExtSize < 3 || pos + nextExtSize > data.Length)
                {
                    error = "LHA Level-1 extended header truncated.";
                    return false;
                }
                byte extType = data[pos];
                byte[] extPayload = data.Slice(pos + 1, nextExtSize - 3).ToArray();
                extList.Add((extType, extPayload));
                extBytesTotal += nextExtSize;
                nextExtSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + nextExtSize - 2, 2));
                pos += extPayload.Length + 3;
            }

            totalHeaderSize = pos;
        }
        else if (afterName + 3 <= totalHeaderSize)
        {
            osId = data[afterName + 2];
        }

        long payloadLen = (long)skipSize - extBytesTotal;
        if (payloadLen < 0 || payloadLen > int.MaxValue || origSize > int.MaxValue)
        {
            error = $"Invalid LHA sizes (skip={skipSize}, ext={extBytesTotal}, orig={origSize}).";
            return false;
        }

        var info = new LhaHeaderInfo
        {
            Level = level,
            Method = method,
            BaseHeaderSize = hdrSize,
            TotalHeaderSize = totalHeaderSize,
            SkipSize = (int)skipSize,
            CompressedPayloadSize = (int)payloadLen,
            OriginalSize = (int)origSize,
            LoadOffset = loadOffset,
            LoadSegment = loadSegment,
            Attributes = attr,
            Filename = filename,
            FileCrc16 = fileCrc,
            OsId = osId,
            HeaderChecksum = storedChecksum,
            HeaderChecksumValid = checksumValid,
        };
        info.ExtendedHeaders.AddRange(extList);
        header = info;
        return true;
    }

    /// <summary>
    /// Serializes an Award-compatible LHA Level-0 or Level-1 header.
    /// </summary>
    public static byte[] BuildLhaHeader(
        string method,
        int compressedPayloadSize,
        int originalSize,
        ushort fileCrc16,
        string filename = "module.bin",
        ushort loadOffset = 0x0000,
        ushort loadSegment = 0x5000,
        byte osId = 0x20,
        byte level = 1,
        IReadOnlyList<(byte Type, byte[] Data)>? extendedHeaders = null)
    {
        if (method.Length != 5)
            throw new ArgumentException("LHA method must be 5 ASCII characters (e.g. '-lh5-' or '-lh0-').", nameof(method));

        byte[] nameBytes = Encoding.ASCII.GetBytes(filename);
        if (nameBytes.Length > 200)
            throw new ArgumentException("LHA filename too long.", nameof(filename));

        int extTotalBytes = 0;
        if (level == 1 && extendedHeaders != null)
        {
            foreach (var ext in extendedHeaders)
                extTotalBytes += ext.Data.Length + 3;
        }

        // Base header length excludes bytes 0 and 1:
        // Level 0: 5(method) + 4(comp) + 4(orig) + 2(off) + 2(seg) + 1(attr) + 1(level) + 1(namelen) + N + 2(crc) = 22 + N
        // Level 1: + 1(osId) + 2(nextExtSize) = 25 + N
        int baseHdrSize = (level == 1 ? 25 : 22) + nameBytes.Length;
        byte[] result = new byte[2 + baseHdrSize + extTotalBytes];

        result[0] = (byte)baseHdrSize;
        Encoding.ASCII.GetBytes(method, result.AsSpan(2, 5));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(7, 4), (uint)(compressedPayloadSize + extTotalBytes));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(11, 4), (uint)originalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(15, 2), loadOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(17, 2), loadSegment);
        result[19] = 0x20; // Archive attribute
        result[20] = level;
        result[21] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, result, 22, nameBytes.Length);
        int crcPos = 22 + nameBytes.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(crcPos, 2), fileCrc16);

        if (level == 1)
        {
            result[crcPos + 2] = osId;
            ushort firstExtLen = (extendedHeaders != null && extendedHeaders.Count > 0)
                ? (ushort)(extendedHeaders[0].Data.Length + 3)
                : (ushort)0;
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(crcPos + 3, 2), firstExtLen);

            int pos = 2 + baseHdrSize;
            if (extendedHeaders != null)
            {
                for (int i = 0; i < extendedHeaders.Count; i++)
                {
                    var ext = extendedHeaders[i];
                    result[pos] = ext.Type;
                    Buffer.BlockCopy(ext.Data, 0, result, pos + 1, ext.Data.Length);
                    ushort nextLen = (i + 1 < extendedHeaders.Count)
                        ? (ushort)(extendedHeaders[i + 1].Data.Length + 3)
                        : (ushort)0;
                    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos + 1 + ext.Data.Length, 2), nextLen);
                    pos += ext.Data.Length + 3;
                }
            }
        }

        result[1] = Checksums.Sum8(result.AsSpan(2, baseHdrSize));
        return result;
    }

    // =========================================================================
    //  Raw -lh5- Decoder
    // =========================================================================

    public static byte[]? DecodeRawLh5(ReadOnlySpan<byte> compressed, int? expectedUncompressedSize, out int consumedBytes, out string? error)
    {
        consumedBytes = 0;
        error = null;

        if (expectedUncompressedSize == 0 || (compressed.Length == 0 && expectedUncompressedSize == null))
            return Array.Empty<byte>();

        if (expectedUncompressedSize is int declared && (declared < 0 || declared > MaxOutputSize))
        {
            error = $"LHA -lh5- declared output size {declared} B exceeds the {MaxOutputSize >> 20} MB sanity limit.";
            return null;
        }

        if (compressed.Length < 2)
        {
            error = "Raw -lh5- stream too short.";
            return null;
        }

        var bits = new MsbBitReader(compressed);
        var ptTree = new CanonicalHuffmanDecoder();
        var cTree = new CanonicalHuffmanDecoder();
        var pTree = new CanonicalHuffmanDecoder();

        byte[] ring = new byte[DicSize];
        int ringPos = 0;

        byte[]? fixedOut = expectedUncompressedSize.HasValue ? new byte[expectedUncompressedSize.Value] : null;
        int outPos = 0;
        MemoryStream? dynOut = expectedUncompressedSize.HasValue ? null : new MemoryStream(Math.Max(256, compressed.Length * 2));

        while (true)
        {
            if (expectedUncompressedSize.HasValue && outPos >= expectedUncompressedSize.Value)
                break;

            if (!expectedUncompressedSize.HasValue && bits.BitsRemaining < 16)
                break;

            int blockSize = bits.ReadBits(16);
            if (blockSize == 0)
                break;

            if (!ReadPtLen(bits, ptTree, NT, TBit, 3, out error))
                return null;
            if (!ReadCLen(bits, ptTree, cTree, out error))
                return null;
            if (!ReadPtLen(bits, pTree, NP, PBit, -1, out error))
                return null;

            for (int symIdx = 0; symIdx < blockSize; symIdx++)
            {
                if (expectedUncompressedSize.HasValue && outPos >= expectedUncompressedSize.Value)
                    break;

                int sym = cTree.Decode(bits, out error);
                if (sym < 0)
                    return null;

                if (sym < 256)
                {
                    byte b = (byte)sym;
                    ring[ringPos] = b;
                    ringPos = (ringPos + 1) & DicMask;
                    if (fixedOut != null) fixedOut[outPos++] = b;
                    else { dynOut!.WriteByte(b); outPos++; }
                }
                else
                {
                    int matchLen = sym - 256 + Threshold;
                    int distCode = pTree.Decode(bits, out error);
                    if (distCode < 0 || distCode >= NP)
                    {
                        error ??= $"Invalid -lh5- distance code {distCode}.";
                        return null;
                    }

                    int dist = distCode;
                    if (distCode > 1)
                        dist = (1 << (distCode - 1)) | bits.ReadBits(distCode - 1);

                    int srcRingPos = (ringPos - dist - 1) & DicMask;
                    for (int k = 0; k < matchLen; k++)
                    {
                        if (expectedUncompressedSize.HasValue && outPos >= expectedUncompressedSize.Value)
                            break;
                        byte b = ring[srcRingPos];
                        srcRingPos = (srcRingPos + 1) & DicMask;
                        ring[ringPos] = b;
                        ringPos = (ringPos + 1) & DicMask;
                        if (fixedOut != null) fixedOut[outPos++] = b;
                        else { dynOut!.WriteByte(b); outPos++; }
                    }
                }

                if (bits.PastEnd)
                {
                    error = "Unexpected end of -lh5- bitstream.";
                    return null;
                }
            }
        }

        consumedBytes = Math.Min(compressed.Length, (bits.BitPosition + 7) >> 3);

        if (fixedOut != null)
        {
            if (outPos != fixedOut.Length)
            {
                error = $"LZH -lh5- decoded {outPos} bytes, expected {fixedOut.Length}.";
                return null;
            }
            return fixedOut;
        }

        return dynOut!.ToArray();
    }

    private static bool ReadPtLen(MsbBitReader bits, CanonicalHuffmanDecoder tree, int nn, int nbit, int iSpecial, out string? error)
    {
        error = null;
        int n = bits.ReadBits(nbit);
        if (n == 0)
        {
            int c = bits.ReadBits(nbit);
            if (c >= nn)
            {
                error = $"-lh5- single symbol {c} out of range [0..{nn - 1}].";
                return false;
            }
            tree.SetSingleSymbol(c);
            return true;
        }

        if (n > nn)
        {
            error = $"-lh5- code length count {n} exceeds max {nn}.";
            return false;
        }

        int[] lengths = new int[nn];
        int i = 0;
        while (i < n)
        {
            int len = bits.ReadBits(3);
            if (len == 7)
            {
                while (bits.ReadBits(1) != 0)
                {
                    len++;
                    if (len > MaxCodeLen)
                    {
                        error = "-lh5- Huffman code length exceeds 16.";
                        return false;
                    }
                }
            }
            lengths[i++] = len;
            if (i == iSpecial)
            {
                int skip = bits.ReadBits(2);
                while (skip-- > 0 && i < nn)
                    lengths[i++] = 0;
            }
            if (bits.PastEnd)
            {
                error = "Truncated -lh5- pt_len table.";
                return false;
            }
        }

        if (!tree.Build(lengths))
        {
            error = "Incomplete or invalid -lh5- pt_len Huffman tree.";
            return false;
        }
        return true;
    }

    private static bool ReadCLen(MsbBitReader bits, CanonicalHuffmanDecoder ptTree, CanonicalHuffmanDecoder cTree, out string? error)
    {
        error = null;
        int n = bits.ReadBits(CBit);
        if (n == 0)
        {
            int c = bits.ReadBits(CBit);
            if (c >= NC)
            {
                error = $"-lh5- single char symbol {c} out of range.";
                return false;
            }
            cTree.SetSingleSymbol(c);
            return true;
        }

        if (n > NC)
        {
            error = $"-lh5- c_len count {n} exceeds {NC}.";
            return false;
        }

        int[] lengths = new int[NC];
        int i = 0;
        while (i < n)
        {
            int c = ptTree.Decode(bits, out error);
            if (c < 0)
                return false;

            if (c <= 2)
            {
                int run = c switch
                {
                    0 => 1,
                    1 => bits.ReadBits(4) + 3,
                    _ => bits.ReadBits(CBit) + 20,
                };
                while (run-- > 0 && i < n)
                    lengths[i++] = 0;
            }
            else
            {
                lengths[i++] = c - 2;
            }

            if (bits.PastEnd)
            {
                error = "Truncated -lh5- c_len table.";
                return false;
            }
        }

        if (!cTree.Build(lengths))
        {
            error = "Incomplete or invalid -lh5- c_len Huffman tree.";
            return false;
        }
        return true;
    }

    // =========================================================================
    //  Raw -lh5- Encoder (8 KB Hash-Chain LZ77 + Block Canonical Huffman)
    // =========================================================================

    public static byte[] EncodeRawLh5(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0)
            return Array.Empty<byte>();

        const int hashBits = 14;
        const int hashSize = 1 << hashBits;
        const int hashMask = hashSize - 1;
        const int maxChain = 64;

        int[] head = new int[hashSize];
        Array.Fill(head, -1);
        int[] prev = new int[DicSize];
        Array.Fill(prev, -1);

        var writer = new MsbBitWriter();
        var blockSyms = new List<(ushort Sym, ushort Dist)>(DefaultBlockSymbols);
        uint[] cFreq = new uint[NC];
        uint[] pFreq = new uint[NP];

        int pos = 0;
        int len = input.Length;

        static int Hash3(ReadOnlySpan<byte> s, int p)
            => ((s[p] << 6) ^ (s[p + 1] << 3) ^ s[p + 2]) & hashMask;

        static void InsertHash(ReadOnlySpan<byte> s, int p, int length, int[] headArr, int[] prevArr)
        {
            if (p + 2 >= length) return;
            int h = Hash3(s, p);
            prevArr[p & DicMask] = headArr[h];
            headArr[h] = p;
        }

        void FlushBlock()
        {
            if (blockSyms.Count == 0) return;
            WriteBlock(writer, blockSyms, cFreq, pFreq);
            blockSyms.Clear();
            Array.Clear(cFreq);
            Array.Clear(pFreq);
        }

        while (pos < len)
        {
            int bestLen = 0;
            int bestDist = 0;

            if (pos + Threshold <= len)
            {
                int h = Hash3(input, pos);
                int candidate = head[h];
                int minPos = Math.Max(0, pos - DicSize);
                int maxLenHere = Math.Min(MaxMatch, len - pos);
                int steps = 0;

                while (candidate >= minPos && steps++ < maxChain)
                {
                    if (input[candidate] == input[pos]
                        && input[candidate + 1] == input[pos + 1]
                        && input[candidate + 2] == input[pos + 2])
                    {
                        int mLen = 3;
                        while (mLen < maxLenHere && input[candidate + mLen] == input[pos + mLen])
                            mLen++;

                        if (mLen > bestLen)
                        {
                            bestLen = mLen;
                            bestDist = pos - candidate - 1; // 0..8191
                            if (bestLen == maxLenHere)
                                break;
                        }
                    }

                    int nextCand = prev[candidate & DicMask];
                    if (nextCand >= candidate)
                        break;
                    candidate = nextCand;
                }
            }

            if (bestLen >= Threshold)
            {
                ushort sym = (ushort)(256 + bestLen - Threshold);
                blockSyms.Add((sym, (ushort)bestDist));
                cFreq[sym]++;
                int pSym = DistToCode(bestDist);
                pFreq[pSym]++;

                for (int k = 0; k < bestLen; k++)
                    InsertHash(input, pos + k, len, head, prev);
                pos += bestLen;
            }
            else
            {
                byte lit = input[pos];
                blockSyms.Add((lit, 0));
                cFreq[lit]++;
                InsertHash(input, pos, len, head, prev);
                pos++;
            }

            if (blockSyms.Count >= DefaultBlockSymbols)
                FlushBlock();
        }

        FlushBlock();
        return writer.ToArray();
    }

    private static int DistToCode(int dist)
        => dist == 0 ? 0 : (32 - BitOperations.LeadingZeroCount((uint)dist));

    private static void WriteBlock(MsbBitWriter bits, List<(ushort Sym, ushort Dist)> syms, uint[] cFreq, uint[] pFreq)
    {
        bits.WriteBits((uint)syms.Count, 16);

        var cCode = CanonicalHuffmanEncoder.Build(cFreq, MaxCodeLen);
        var pCode = CanonicalHuffmanEncoder.Build(pFreq, MaxCodeLen);

        WriteCLen(bits, cCode);
        WritePtLen(bits, pCode, PBit, -1);

        foreach (var (sym, dist) in syms)
        {
            cCode.Write(bits, sym);
            if (sym >= 256)
            {
                int pSym = DistToCode(dist);
                pCode.Write(bits, pSym);
                if (pSym > 1)
                {
                    int extraBits = pSym - 1;
                    bits.WriteBits((uint)(dist & ((1 << extraBits) - 1)), extraBits);
                }
            }
        }
    }

    private static void WritePtLen(MsbBitWriter bits, CanonicalHuffmanEncoder code, int nbit, int iSpecial)
    {
        if (code.IsSingleSymbol)
        {
            bits.WriteBits(0, nbit);
            bits.WriteBits((uint)code.SingleSymbol, nbit);
            return;
        }

        int n = code.UsedLengthCount();
        bits.WriteBits((uint)n, nbit);
        int i = 0;
        while (i < n)
        {
            int len = code.Lengths[i];
            if (len < 7)
            {
                bits.WriteBits((uint)len, 3);
            }
            else
            {
                bits.WriteBits(7, 3);
                for (int k = 7; k < len; k++)
                    bits.WriteBits(1, 1);
                bits.WriteBits(0, 1);
            }
            i++;
            if (i == iSpecial)
            {
                int skip = 0;
                while (skip < 3 && i < n && code.Lengths[i] == 0)
                {
                    skip++;
                    i++;
                }
                bits.WriteBits((uint)skip, 2);
            }
        }
    }

    private static void WriteCLen(MsbBitWriter bits, CanonicalHuffmanEncoder cCode)
    {
        if (cCode.IsSingleSymbol)
        {
            // pt_len single symbol 0
            bits.WriteBits(0, TBit);
            bits.WriteBits(0, TBit);
            // c_len single symbol
            bits.WriteBits(0, CBit);
            bits.WriteBits((uint)cCode.SingleSymbol, CBit);
            return;
        }

        int n = cCode.UsedLengthCount();
        var tokens = new List<(byte Tok, uint Extra, int ExtraBits)>(n);
        uint[] ptFreq = new uint[NT];

        int i = 0;
        while (i < n)
        {
            int len = cCode.Lengths[i];
            if (len != 0)
            {
                byte tok = (byte)(len + 2);
                tokens.Add((tok, 0, 0));
                ptFreq[tok]++;
                i++;
            }
            else
            {
                int run = 0;
                while (i < n && cCode.Lengths[i] == 0)
                {
                    run++;
                    i++;
                }

                while (run >= 20)
                {
                    int chunk = Math.Min(run, 511 + 20);
                    tokens.Add((2, (uint)(chunk - 20), CBit));
                    ptFreq[2]++;
                    run -= chunk;
                }
                if (run == 19)
                {
                    tokens.Add((0, 0, 0));
                    ptFreq[0]++;
                    run = 18;
                }
                if (run >= 3)
                {
                    tokens.Add((1, (uint)(run - 3), 4));
                    ptFreq[1]++;
                    run = 0;
                }
                while (run > 0)
                {
                    tokens.Add((0, 0, 0));
                    ptFreq[0]++;
                    run--;
                }
            }
        }

        var ptCode = CanonicalHuffmanEncoder.Build(ptFreq, MaxCodeLen);
        WritePtLen(bits, ptCode, TBit, 3);
        bits.WriteBits((uint)n, CBit);

        foreach (var (tok, extra, extraBits) in tokens)
        {
            ptCode.Write(bits, tok);
            if (extraBits > 0)
                bits.WriteBits(extra, extraBits);
        }
    }

    // =========================================================================
    //  Bit I/O & Canonical Huffman Helpers (MSB-first)
    // =========================================================================

    private sealed class MsbBitReader
    {
        private readonly byte[] _data;
        private readonly int _totalBits;
        private int _bitPos;

        public MsbBitReader(ReadOnlySpan<byte> data)
        {
            _data = data.ToArray();
            _totalBits = _data.Length * 8;
        }

        public int BitPosition => _bitPos;
        public int BitsRemaining => Math.Max(0, _totalBits - _bitPos);
        public bool PastEnd => _bitPos > _totalBits;

        public int PeekBits(int count)
        {
            int byteIdx = _bitPos >> 3;
            uint val = 0;
            for (int i = 0; i < 3; i++)
            {
                int idx = byteIdx + i;
                byte b = idx < _data.Length ? _data[idx] : (byte)0;
                val = (val << 8) | b;
            }
            return (int)((val >> (24 - (_bitPos & 7) - count)) & ((1u << count) - 1u));
        }

        public int ReadBits(int count)
        {
            if (count == 0) return 0;
            int v = PeekBits(count);
            _bitPos += count;
            return v;
        }

        public void SkipBits(int count) => _bitPos += count;
    }

    private sealed class MsbBitWriter
    {
        private readonly List<byte> _bytes = new();
        private ulong _buf;
        private int _bits;

        public void WriteBits(uint value, int count)
        {
            if (count == 0) return;
            _buf = (_buf << count) | (value & ((1UL << count) - 1UL));
            _bits += count;
            while (_bits >= 8)
            {
                _bits -= 8;
                _bytes.Add((byte)((_buf >> _bits) & 0xFF));
            }
        }

        public byte[] ToArray()
        {
            if (_bits > 0)
            {
                _bytes.Add((byte)((_buf << (8 - _bits)) & 0xFF));
                _bits = 0;
                _buf = 0;
            }
            return _bytes.ToArray();
        }
    }

    private sealed class CanonicalHuffmanDecoder
    {
        private int _only = -1;
        private readonly int[] _firstCode = new int[MaxCodeLen + 1];
        private readonly int[] _firstIndex = new int[MaxCodeLen + 1];
        private readonly int[] _codesEnd = new int[MaxCodeLen + 1];
        private int[] _ordered = Array.Empty<int>();

        public void SetSingleSymbol(int sym) => _only = sym;

        public bool Build(int[] lengths)
        {
            _only = -1;
            int[] counts = new int[MaxCodeLen + 1];
            for (int i = 0; i < lengths.Length; i++)
            {
                int l = lengths[i];
                if (l < 0 || l > MaxCodeLen) return false;
                if (l > 0) counts[l]++;
            }

            int code = 0;
            int index = 0;
            for (int l = 1; l <= MaxCodeLen; l++)
            {
                code <<= 1;
                _firstCode[l] = code;
                _firstIndex[l] = index;
                code += counts[l];
                index += counts[l];
                _codesEnd[l] = code << (MaxCodeLen - l);
            }

            if (code != (1 << MaxCodeLen))
                return false;

            _ordered = new int[index];
            int[] next = (int[])_firstIndex.Clone();
            for (int sym = 0; sym < lengths.Length; sym++)
            {
                int l = lengths[sym];
                if (l > 0)
                    _ordered[next[l]++] = sym;
            }
            return true;
        }

        public int Decode(MsbBitReader bits, out string? error)
        {
            error = null;
            if (_only >= 0) return _only;

            int ahead = bits.PeekBits(MaxCodeLen);
            int l = 1;
            while (l <= MaxCodeLen && ahead >= _codesEnd[l])
                l++;

            if (l > MaxCodeLen)
            {
                error = "Invalid -lh5- Huffman code (exceeds 16 bits).";
                return -1;
            }

            int sym = _ordered[_firstIndex[l] + (ahead >> (MaxCodeLen - l)) - _firstCode[l]];
            bits.SkipBits(l);
            return sym;
        }
    }

    private sealed class CanonicalHuffmanEncoder
    {
        public bool IsSingleSymbol { get; private init; }
        public int SingleSymbol { get; private init; }
        public byte[] Lengths { get; private init; } = Array.Empty<byte>();
        public ushort[] Codes { get; private init; } = Array.Empty<ushort>();

        public int UsedLengthCount()
        {
            int n = Lengths.Length;
            while (n > 0 && Lengths[n - 1] == 0) n--;
            return n;
        }

        public void Write(MsbBitWriter bits, int symbol)
        {
            if (IsSingleSymbol) return;
            bits.WriteBits(Codes[symbol], Lengths[symbol]);
        }

        public static CanonicalHuffmanEncoder Build(uint[] frequencies, int maxBits)
        {
            int n = frequencies.Length;
            var active = new List<int>();
            for (int i = 0; i < n; i++)
                if (frequencies[i] > 0) active.Add(i);

            if (active.Count <= 1)
            {
                return new CanonicalHuffmanEncoder
                {
                    IsSingleSymbol = true,
                    SingleSymbol = active.Count == 1 ? active[0] : 0,
                    Lengths = new byte[n],
                    Codes = new ushort[n],
                };
            }

            // Build Huffman tree using min-heap
            var weights = new List<ulong>(n * 2);
            for (int i = 0; i < n; i++) weights.Add(frequencies[i]);

            var left = new List<int>();
            var right = new List<int>();
            var pq = new PriorityQueue<int, (ulong Weight, int Node)>();
            foreach (int sym in active)
                pq.Enqueue(sym, (frequencies[sym], sym));

            var leafOrder = new List<int>(active.Count);
            while (pq.Count > 1)
            {
                int a = pq.Dequeue();
                int b = pq.Dequeue();
                if (a < n) leafOrder.Add(a);
                if (b < n) leafOrder.Add(b);
                int parent = weights.Count;
                ulong w = weights[a] + weights[b];
                weights.Add(w);
                left.Add(a);
                right.Add(b);
                pq.Enqueue(parent, (w, parent));
            }

            // Compute depths from root down
            int[] depths = new int[weights.Count];
            for (int node = weights.Count - 1; node >= n; node--)
            {
                int idx = node - n;
                depths[left[idx]] = depths[node] + 1;
                depths[right[idx]] = depths[node] + 1;
            }

            // Clamp depths to maxBits and rebalance Kraft sum to exactly 1 << maxBits
            uint complete = 1u << maxBits;
            int[] lenCounts = new int[maxBits + 1];
            uint kraft = 0;
            foreach (int leaf in leafOrder)
            {
                int d = Math.Min(depths[leaf], maxBits);
                lenCounts[d]++;
                kraft += complete >> d;
            }

            while (kraft > complete)
            {
                kraft--;
                int l = maxBits - 1;
                while (lenCounts[l] == 0) l--;
                lenCounts[maxBits]--;
                lenCounts[l]--;
                lenCounts[l + 1] += 2;
            }

            // Assign lengths from longest (lightest leaves) to shortest (heaviest leaves)
            byte[] lengths = new byte[n];
            int leafIdx = 0;
            for (int l = maxBits; l >= 1; l--)
            {
                for (int c = 0; c < lenCounts[l]; c++)
                    lengths[leafOrder[leafIdx++]] = (byte)l;
            }

            // Assign canonical codes
            uint[] nextCode = new uint[maxBits + 1];
            for (int l = 1; l < maxBits; l++)
                nextCode[l + 1] = (nextCode[l] + (uint)lenCounts[l]) << 1;

            ushort[] codes = new ushort[n];
            for (int sym = 0; sym < n; sym++)
            {
                int l = lengths[sym];
                if (l > 0)
                    codes[sym] = (ushort)nextCode[l]++;
            }

            return new CanonicalHuffmanEncoder
            {
                IsSingleSymbol = false,
                Lengths = lengths,
                Codes = codes,
            };
        }
    }
}

/// <summary>
/// LHA/LZH <c>-lh0-</c> stored (uncompressed) codec (<see cref="CodecId.Lh0"/>).
/// Supports both Award Level-0/1 LHA headers and raw uncompressed payloads.
/// </summary>
public sealed class Lh0Codec : ICompressionCodec
{
    public CodecId Id => CodecId.Lh0;
    public string Name => "LZH -lh0- (Stored)";
    public bool CanEncode => true;
    public bool CanDecode => true;

    public CodecResult Decode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool allowFraming = options?.IncludeFramingHeader ?? true;
        if (allowFraming && Lh5Codec.TryParseLhaHeader(input, out LhaHeaderInfo? hdr, out _) && hdr != null)
        {
            if (hdr.Method != "-lh0-")
                return CodecResult.Fail(Id, $"Expected -lh0- header, found '{hdr.Method}'.");
            if (hdr.TotalHeaderSize + hdr.CompressedPayloadSize > input.Length)
                return CodecResult.Fail(Id, "LHA -lh0- payload truncated.");

            byte[] data = input.Slice(hdr.TotalHeaderSize, hdr.CompressedPayloadSize).ToArray();
            ushort crc = Checksums.Crc16Arc(data);
            if (crc != hdr.FileCrc16)
                return CodecResult.Fail(Id, $"LHA -lh0- CRC-16 mismatch (computed 0x{crc:X4}, header 0x{hdr.FileCrc16:X4}).");

            var warns = hdr.HeaderChecksumValid ? null : new[] { "LHA header checksum mismatch." };
            return CodecResult.Ok(data, Id, hdr.TotalHeaderSize + hdr.CompressedPayloadSize, warns);
        }

        int take = options?.ExpectedUncompressedSize is int exp && exp >= 0 && exp <= input.Length
            ? exp
            : input.Length;
        return CodecResult.Ok(input.Slice(0, take).ToArray(), Id, take);
    }

    public CodecResult Encode(ReadOnlySpan<byte> input, CodecOptions? options = null)
    {
        bool framed = options?.IncludeFramingHeader ?? true;
        if (!framed)
            return CodecResult.Ok(input.ToArray(), Id, input.Length);

        ushort crc = Checksums.Crc16Arc(input);
        byte[] hdr = Lh5Codec.BuildLhaHeader("-lh0-", input.Length, input.Length, crc);
        byte[] output = new byte[hdr.Length + input.Length];
        Buffer.BlockCopy(hdr, 0, output, 0, hdr.Length);
        input.CopyTo(output.AsSpan(hdr.Length));
        return CodecResult.Ok(output, Id, input.Length);
    }
}
