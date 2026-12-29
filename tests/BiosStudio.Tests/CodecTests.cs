using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Codecs.Legacy;
using BiosStudio.Codecs.Lzma;
using BiosStudio.Codecs.Modern;
using BiosStudio.Codecs.Tiano;
using BiosStudio.Codecs.Zlib;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Tests;

public sealed class CodecTests
{
    private static byte[] BuildRealisticBiosBlob(int totalSize = 36_864)
    {
        var data = new byte[totalSize];
        int pos = 0;

        // 1. Repetitive ACPI / EFI / SMBIOS table-like structures
        byte[] headerPattern = Encoding.ASCII.GetBytes("_FVH\x00\x00\x02\x00FACP\x24\x00\x00\x00DSDT\x88\x13\x00\x00AMIBIOSC0800");
        while (pos + headerPattern.Length < totalSize / 4)
        {
            Buffer.BlockCopy(headerPattern, 0, data, pos, headerPattern.Length);
            pos += headerPattern.Length;
            // Aligned 16-byte table records with structured counters
            for (int r = 0; r < 4 && pos + 16 < totalSize / 4; r++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), (uint)(0x899407D7u + (uint)r));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4, 4), (uint)pos);
                data[pos + 8] = 0x55;
                data[pos + 9] = 0xAA;
                pos += 16;
            }
        }

        // 2. Realistic x86/x64 code with repeated CALL (0xE8) and JMP (0xE9) to common targets
        int codeStart = pos;
        int codeEnd = totalSize / 2;
        int targetA = codeStart + 0x100;
        int targetB = codeStart + 0x350;
        while (pos + 24 < codeEnd)
        {
            data[pos++] = 0x55; // push rbp
            data[pos++] = 0x48; data[pos++] = 0x89; data[pos++] = 0xE5; // mov rbp, rsp
            // call rel32 -> targetA
            data[pos] = 0xE8;
            int relA = targetA - (pos + 5);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos + 1, 4), relA);
            pos += 5;
            data[pos++] = 0x85; data[pos++] = 0xC0; // test eax, eax
            // jmp rel32 -> targetB
            data[pos] = 0xE9;
            int relB = targetB - (pos + 5);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos + 1, 4), relB);
            pos += 5;
            data[pos++] = 0x5D; // pop rbp
            data[pos++] = 0xC3; // ret
            // Adversarial 0xE8/0xE9 edge bytes
            data[pos++] = 0xE8; data[pos++] = 0xE8; data[pos++] = 0x00; data[pos++] = 0xFF;
            data[pos++] = 0xE9; data[pos++] = 0x00; data[pos++] = 0x00; data[pos++] = 0xFF;
        }

        // 3. BIOS Setup ASCII + UTF-16LE strings + flash erase 0xFF runs
        string[] strings =
        {
            "Advanced", "Chipset", "CPU Configuration", "CFG Lock", "Above 4G Decoding",
            "Re-Size BAR Support", "Award Modular BIOS v6.00PG", "PhoenixBIOS 4.0 Release 6.1",
            "AMIBIOS(C)2008 American Megatrends, Inc.", "Optimized Defaults", "Fail-Safe Defaults",
        };
        int strEnd = (totalSize * 3) / 4;
        int sIdx = 0;
        while (pos + 128 < strEnd)
        {
            string s = strings[sIdx++ % strings.Length];
            byte[] utf16 = Encoding.Unicode.GetBytes(s + "\0");
            Buffer.BlockCopy(utf16, 0, data, pos, utf16.Length);
            pos += utf16.Length;
            byte[] ascii = Encoding.ASCII.GetBytes(s + "\0");
            Buffer.BlockCopy(ascii, 0, data, pos, ascii.Length);
            pos += ascii.Length;
            // Insert short 0xFF and 0x00 runs to test RLE / overlapping LZ matches
            if ((sIdx & 3) == 0 && pos + 64 < strEnd)
            {
                data.AsSpan(pos, 32).Fill(0xFF);
                data.AsSpan(pos + 32, 32).Fill(0x00);
                pos += 64;
            }
        }

        // 4. Incompressible deterministic pseudo-random tail (xorshift32)
        uint state = 0xC0DEC501u;
        while (pos < totalSize)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[pos++] = (byte)(state & 0xFF);
        }

        return data;
    }

    private static byte[] BuildRandomBytes(int length, uint seed = 0x12345678u)
    {
        var buf = new byte[length];
        uint s = seed;
        for (int i = 0; i < length; i++)
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            buf[i] = (byte)s;
        }
        return buf;
    }

    [Fact]
    public void Bootstrap_RegistersAllExpectedCodecs()
    {
        CodecRegistry registry = CodecsBootstrap.CreateDefaultRegistry();
        CodecId[] expected =
        {
            CodecId.None, CodecId.Lzma, CodecId.Lzma86, CodecId.Tiano, CodecId.Efi11,
            CodecId.Zlib, CodecId.AmdZlib, CodecId.Gzip, CodecId.Brotli,
            CodecId.Lh5, CodecId.Lh0, CodecId.PhoenixLzint, CodecId.PhoenixLzss,
        };

        foreach (CodecId id in expected)
        {
            Assert.True(registry.TryGet(id, out ICompressionCodec? codec), $"Codec {id} should be registered.");
            Assert.NotNull(codec);
            Assert.Equal(id, codec!.Id);
            Assert.True(codec.CanEncode, $"Codec {id} CanEncode should be true.");
            Assert.True(codec.CanDecode, $"Codec {id} CanDecode should be true.");
        }
    }

    [Fact]
    public void None_RoundTrip()
    {
        var codec = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.None);
        byte[] sample = BuildRealisticBiosBlob(4096);
        var enc = codec.Encode(sample);
        Assert.True(enc.Success);
        Assert.SequenceEqual<byte>(sample, enc.Data);
        var dec = codec.Decode(enc.Data);
        Assert.True(dec.Success);
        Assert.SequenceEqual<byte>(sample, dec.Data);
    }

    [Fact]
    public void Lzma_ManagedSt_ManagedMt_And_Native_ByteIdentical_RoundTrip()
    {
        var codec = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.Lzma);
        byte[] sample = BuildRealisticBiosBlob(32_768);

        // Managed ST
        var stOpts = new CodecOptions { DictionarySize = 1u << 16, ThreadCount = 1, AllowNativeAccelerator = false };
        CodecResult encSt = codec.Encode(sample, stOpts);
        Assert.True(encSt.Success, encSt.Error);
        Assert.True(encSt.Data.Length < sample.Length, "LZMA should compress BIOS-like blob.");

        // Managed MT (2 threads) — must be byte-identical to ST
        var mtOpts = new CodecOptions { DictionarySize = 1u << 16, ThreadCount = 2, AllowNativeAccelerator = false };
        CodecResult encMt = codec.Encode(sample, mtOpts);
        Assert.True(encMt.Success, encMt.Error);
        Assert.SequenceEqual<byte>(encSt.Data, encMt.Data, "Managed MT LZMA output must match ST byte-for-byte.");

        // Native lzma7zenc.dll — on Windows x64 it must load and match managed ST/MT byte-for-byte
        if (OperatingSystem.IsWindows() && Environment.Is64BitProcess)
        {
            Assert.True(Lzma7zNative.Available, $"Native lzma7zenc.dll failed to load: {Lzma7zNative.LoadError}");
        }
        if (Lzma7zNative.Available)
        {
            var natOpts = new CodecOptions { DictionarySize = 1u << 16, ThreadCount = 2, AllowNativeAccelerator = true };
            CodecResult encNat = codec.Encode(sample, natOpts);
            Assert.True(encNat.Success, encNat.Error);
            Assert.SequenceEqual<byte>(encSt.Data, encNat.Data, "Native lzma7zenc.dll output must match managed ST/MT byte-for-byte.");
        }

        // Decode framed
        CodecResult dec = codec.Decode(encSt.Data);
        Assert.True(dec.Success, dec.Error);
        Assert.Equal(CodecId.Lzma, dec.ResolvedCodec);
        Assert.SequenceEqual<byte>(sample, dec.Data);

        // Direct v1 LzmaDecoder.TryDecode compatibility
        byte[]? v1Decoded = LzmaDecoder.TryDecode(encSt.Data, 0, encSt.Data.Length);
        Assert.NotNull(v1Decoded);
        Assert.SequenceEqual<byte>(sample, v1Decoded!);

        // Intel legacy +4-byte prefix retry
        byte[] legacyPrefixed = new byte[4 + encSt.Data.Length];
        legacyPrefixed[0] = 0xFF; // invalid props byte -> triggers +4 retry
        Buffer.BlockCopy(encSt.Data, 0, legacyPrefixed, 4, encSt.Data.Length);
        CodecResult decLegacy = codec.Decode(legacyPrefixed);
        Assert.True(decLegacy.Success, decLegacy.Error);
        Assert.SequenceEqual<byte>(sample, decLegacy.Data);

        // WriteEndMark = true + unknown length (0xFFFF_FFFF_FFFF_FFFF)
        var markOpts = new CodecOptions { DictionarySize = 1u << 16, WriteEndMark = true, AllowNativeAccelerator = false };
        CodecResult encMarked = codec.Encode(sample, markOpts);
        Assert.True(encMarked.Success, encMarked.Error);
        byte[] unknownLenCopy = encMarked.Data.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(unknownLenCopy.AsSpan(5, 8), ulong.MaxValue);
        CodecResult decMarked = codec.Decode(unknownLenCopy);
        Assert.True(decMarked.Success, decMarked.Error);
        Assert.SequenceEqual<byte>(sample, decMarked.Data);

        // Raw unframed LZMA1
        var rawEnc = codec.Encode(sample, new CodecOptions { IncludeFramingHeader = false, DictionarySize = 1u << 16, AllowNativeAccelerator = false });
        Assert.True(rawEnc.Success, rawEnc.Error);
        var rawDec = codec.Decode(rawEnc.Data, new CodecOptions
        {
            IncludeFramingHeader = false,
            LzmaProps = 0x5D,
            DictionarySize = 1u << 16,
            ExpectedUncompressedSize = sample.Length,
        });
        Assert.True(rawDec.Success, rawDec.Error);
        Assert.SequenceEqual<byte>(sample, rawDec.Data);

        // Empty input edge case
        var encEmpty = codec.Encode(ReadOnlySpan<byte>.Empty);
        Assert.True(encEmpty.Success);
        var decEmpty = codec.Decode(encEmpty.Data);
        Assert.True(decEmpty.Success);
        Assert.Equal(0, decEmpty.Data.Length);
    }

    [Fact]
    public void Lzma86_BcjBijection_And_FullCodec_RoundTrip()
    {
        byte[] sample = BuildRealisticBiosBlob(32_768);

        // Verify x86 BCJ filter actually transforms CALL/JMP operands and inverts byte-for-byte
        byte[] filtered = Lzma86Codec.X86BcjEncode(sample);
        Assert.False(sample.AsSpan().SequenceEqual(filtered), "x86 BCJ filter should transform CALL/JMP displacements.");
        byte[] restored = filtered.ToArray();
        Lzma86Codec.X86BcjDecodeInPlace(restored);
        Assert.SequenceEqual<byte>(sample, restored, "x86 BCJ decode must invert encode byte-for-byte.");

        // Adversarial 0xE8/0xE9/0x00/0xFF stress test
        byte[] adversarial = new byte[1024];
        for (int i = 0; i < adversarial.Length; i++)
            adversarial[i] = (i % 5) switch { 0 => 0xE8, 1 => 0xE9, 2 => 0x00, 3 => 0xFF, _ => (byte)(i * 37) };
        byte[] advFilt = Lzma86Codec.X86BcjEncode(adversarial);
        Lzma86Codec.X86BcjDecodeInPlace(advFilt);
        Assert.SequenceEqual<byte>(adversarial, advFilt);

        // Full framed Lzma86 round-trip (14-byte header)
        var codec = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.Lzma86);
        CodecResult enc = codec.Encode(sample, new CodecOptions { DictionarySize = 1u << 16 });
        Assert.True(enc.Success, enc.Error);
        Assert.Equal((byte)0x01, enc.Data[0]); // filter active byte
        CodecResult dec = codec.Decode(enc.Data);
        Assert.True(dec.Success, dec.Error);
        Assert.Equal(CodecId.Lzma86, dec.ResolvedCodec);
        Assert.SequenceEqual<byte>(sample, dec.Data);

        // EDK2 13-byte fallback (no leading filter byte)
        CodecResult decEdk2 = codec.Decode(enc.Data.AsSpan(1));
        Assert.True(decEdk2.Success, decEdk2.Error);
        Assert.SequenceEqual<byte>(sample, decEdk2.Data);

        // Unframed ctype=0x86 round-trip
        CodecResult encRaw = codec.Encode(sample, new CodecOptions { IncludeFramingHeader = false, DictionarySize = 1u << 16 });
        Assert.True(encRaw.Success, encRaw.Error);
        CodecResult decRaw = codec.Decode(encRaw.Data, new CodecOptions
        {
            IncludeFramingHeader = false,
            ExpectedUncompressedSize = sample.Length,
        });
        Assert.True(decRaw.Success, decRaw.Error);
        Assert.SequenceEqual<byte>(sample, decRaw.Data);
    }

    [Fact]
    public void Tiano_And_Efi11_RoundTrip_And_AutoDetect()
    {
        var reg = CodecsBootstrap.CreateDefaultRegistry();
        var tiano = reg.GetRequired(CodecId.Tiano);
        var efi11 = reg.GetRequired(CodecId.Efi11);

        byte[] sample = BuildRealisticBiosBlob(36_864);
        byte[] random = BuildRandomBytes(2048);

        foreach (byte[] blob in new[] { Array.Empty<byte>(), new byte[] { 0x42 }, new byte[4096], random, sample })
        {
            var encT = tiano.Encode(blob);
            Assert.True(encT.Success, encT.Error);
            var decT = tiano.Decode(encT.Data);
            Assert.True(decT.Success, decT.Error);
            Assert.SequenceEqual<byte>(blob, decT.Data);

            var encE = efi11.Encode(blob);
            Assert.True(encE.Success, encE.Error);
            var decE = efi11.Decode(encE.Data);
            Assert.True(decE.Success, decE.Error);
            Assert.SequenceEqual<byte>(blob, decE.Data);

            // Cross-check auto-detection on large realistic blob
            if (blob.Length == sample.Length)
            {
                var crossT = efi11.Decode(encT.Data);
                Assert.True(crossT.Success);
                Assert.Equal(CodecId.Tiano, crossT.ResolvedCodec);
                Assert.SequenceEqual<byte>(blob, crossT.Data);

                var crossE = tiano.Decode(encE.Data);
                Assert.True(crossE.Success);
                Assert.Equal(CodecId.Efi11, crossE.ResolvedCodec);
                Assert.SequenceEqual<byte>(blob, crossE.Data);
            }
        }
    }

    [Fact]
    public void Zlib_Gzip_And_AmdZlib_RoundTrip()
    {
        var reg = CodecsBootstrap.CreateDefaultRegistry();
        var zlib = reg.GetRequired(CodecId.Zlib);
        var gzip = reg.GetRequired(CodecId.Gzip);
        var amdZlib = reg.GetRequired(CodecId.AmdZlib);
        byte[] sample = BuildRealisticBiosBlob(24_576);

        // Zlib
        var zEnc = zlib.Encode(sample);
        Assert.True(zEnc.Success, zEnc.Error);
        Assert.Equal((byte)0x78, zEnc.Data[0]);
        var zDec = zlib.Decode(zEnc.Data);
        Assert.True(zDec.Success, zDec.Error);
        Assert.SequenceEqual<byte>(sample, zDec.Data);

        // GZip
        var gEnc = gzip.Encode(sample);
        Assert.True(gEnc.Success, gEnc.Error);
        Assert.Equal((byte)0x1F, gEnc.Data[0]);
        Assert.Equal((byte)0x8B, gEnc.Data[1]);
        var gDec = gzip.Decode(gEnc.Data);
        Assert.True(gDec.Success, gDec.Error);
        Assert.SequenceEqual<byte>(sample, gDec.Data);

        // AMD Zlib (0x100 header + LE32 CompressedSize @+0x14 + RFC 1950 Zlib @+0x100)
        var aEnc = amdZlib.Encode(sample);
        Assert.True(aEnc.Success, aEnc.Error);
        Assert.True(aEnc.Data.Length > AmdZlibCodec.HeaderSize);
        uint headerCSize = BinaryPrimitives.ReadUInt32LittleEndian(aEnc.Data.AsSpan(AmdZlibCodec.CompressedSizeOffset, 4));
        Assert.Equal((uint)(aEnc.Data.Length - AmdZlibCodec.HeaderSize), headerCSize);
        Assert.Equal((byte)0x78, aEnc.Data[AmdZlibCodec.HeaderSize]);
        var aDec = amdZlib.Decode(aEnc.Data);
        Assert.True(aDec.Success, aDec.Error);
        Assert.Equal(CodecId.AmdZlib, aDec.ResolvedCodec);
        Assert.SequenceEqual<byte>(sample, aDec.Data);
    }

    [Fact]
    public void Brotli_UefiFramed_And_Raw_RoundTrip()
    {
        var brotli = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.Brotli);
        byte[] sample = BuildRealisticBiosBlob(24_576);

        // UEFI 16-byte framed
        var encFramed = brotli.Encode(sample, new CodecOptions { IncludeFramingHeader = true });
        Assert.True(encFramed.Success, encFramed.Error);
        Assert.Equal((ulong)sample.Length, BinaryPrimitives.ReadUInt64LittleEndian(encFramed.Data.AsSpan(0, 8)));
        var decFramed = brotli.Decode(encFramed.Data, new CodecOptions { IncludeFramingHeader = true });
        Assert.True(decFramed.Success, decFramed.Error);
        Assert.SequenceEqual<byte>(sample, decFramed.Data);

        // Raw RFC 7932
        var encRaw = brotli.Encode(sample, new CodecOptions { IncludeFramingHeader = false });
        Assert.True(encRaw.Success, encRaw.Error);
        var decRaw = brotli.Decode(encRaw.Data, new CodecOptions { IncludeFramingHeader = false });
        Assert.True(decRaw.Success, decRaw.Error);
        Assert.SequenceEqual<byte>(sample, decRaw.Data);

        // Fallback raw decode even when IncludeFramingHeader=true
        var decFallback = brotli.Decode(encRaw.Data, new CodecOptions { IncludeFramingHeader = true });
        Assert.True(decFallback.Success, decFallback.Error);
        Assert.SequenceEqual<byte>(sample, decFallback.Data);
    }

    [Fact]
    public void Lh5_And_Lh0_AwardFramed_And_AmiHeaderless_RoundTrip()
    {
        var reg = CodecsBootstrap.CreateDefaultRegistry();
        var lh5 = reg.GetRequired(CodecId.Lh5);
        var lh0 = reg.GetRequired(CodecId.Lh0);

        byte[] sample = BuildRealisticBiosBlob(36_864);
        byte[] allZero = new byte[4096];
        byte[] allFf = new byte[4096];
        allFf.AsSpan().Fill(0xFF);
        byte[] random = BuildRandomBytes(2048);

        foreach (byte[] blob in new[] { Array.Empty<byte>(), new byte[] { 0xAB }, new byte[] { 1, 2, 3 }, allZero, allFf, random, sample })
        {
            // Award Level-1 LHA framed -lh5-
            var encFramed = lh5.Encode(blob, new CodecOptions { IncludeFramingHeader = true });
            Assert.True(encFramed.Success, encFramed.Error);
            Assert.True(Lh5Codec.TryParseLhaHeader(encFramed.Data, out LhaHeaderInfo? hdr, out string? hdrErr), hdrErr);
            Assert.NotNull(hdr);
            Assert.Equal("-lh5-", hdr!.Method);
            Assert.Equal((byte)1, hdr.Level);
            Assert.Equal((byte)0x20, hdr.OsId);
            Assert.True(hdr.HeaderChecksumValid);
            Assert.Equal(blob.Length, hdr.OriginalSize);
            Assert.Equal(Checksums.Crc16Arc(blob), hdr.FileCrc16);

            var decFramed = lh5.Decode(encFramed.Data, new CodecOptions { IncludeFramingHeader = true });
            Assert.True(decFramed.Success, decFramed.Error);
            Assert.Equal(CodecId.Lh5, decFramed.ResolvedCodec);
            Assert.SequenceEqual<byte>(blob, decFramed.Data);

            // AMI / Phoenix headerless raw -lh5-
            var encRaw = lh5.Encode(blob, new CodecOptions { IncludeFramingHeader = false });
            Assert.True(encRaw.Success, encRaw.Error);

            // Decode with ExpectedUncompressedSize + 2 trailing AMI checksum bytes
            byte[] withTrailingChecksum = new byte[encRaw.Data.Length + 2];
            Buffer.BlockCopy(encRaw.Data, 0, withTrailingChecksum, 0, encRaw.Data.Length);
            withTrailingChecksum[^2] = 0x5A;
            withTrailingChecksum[^1] = 0xA5;

            var decAmi = lh5.Decode(withTrailingChecksum, new CodecOptions
            {
                IncludeFramingHeader = false,
                ExpectedUncompressedSize = blob.Length,
            });
            Assert.True(decAmi.Success, decAmi.Error);
            Assert.SequenceEqual<byte>(blob, decAmi.Data);

            // Decode raw without ExpectedUncompressedSize
            var decRawAuto = lh5.Decode(encRaw.Data, new CodecOptions { IncludeFramingHeader = false });
            Assert.True(decRawAuto.Success, decRawAuto.Error);
            Assert.SequenceEqual<byte>(blob, decRawAuto.Data);
        }

        // Verify compression effectiveness on realistic BIOS blob
        var biosEnc = lh5.Encode(sample, new CodecOptions { IncludeFramingHeader = false });
        Assert.True(biosEnc.Data.Length < sample.Length * 7 / 10, $"Expected -lh5- to compress BIOS blob well (got {biosEnc.Data.Length}/{sample.Length}).");

        // Test Level-0 LHA header parsing + Level-1 extended header parsing
        byte[] rawPayload = Lh5Codec.EncodeRawLh5(sample);
        ushort crc = Checksums.Crc16Arc(sample);
        byte[] lvl0Hdr = Lh5Codec.BuildLhaHeader("-lh5-", rawPayload.Length, sample.Length, crc, "original.tmp", 0x0000, 0x5000, 0x20, level: 0);
        byte[] lvl0Blob = new byte[lvl0Hdr.Length + rawPayload.Length];
        Buffer.BlockCopy(lvl0Hdr, 0, lvl0Blob, 0, lvl0Hdr.Length);
        Buffer.BlockCopy(rawPayload, 0, lvl0Blob, lvl0Hdr.Length, rawPayload.Length);
        var decLvl0 = lh5.Decode(lvl0Blob);
        Assert.True(decLvl0.Success, decLvl0.Error);
        Assert.SequenceEqual<byte>(sample, decLvl0.Data);

        var extHeaders = new List<(byte Type, byte[] Data)> { (0x50, new byte[] { 0x00, 0x50 }) };
        byte[] lvl1ExtHdr = Lh5Codec.BuildLhaHeader("-lh5-", rawPayload.Length, sample.Length, crc, "awardext.rom", 0x0000, 0x4080, 0x20, level: 1, extHeaders);
        byte[] lvl1ExtBlob = new byte[lvl1ExtHdr.Length + rawPayload.Length];
        Buffer.BlockCopy(lvl1ExtHdr, 0, lvl1ExtBlob, 0, lvl1ExtHdr.Length);
        Buffer.BlockCopy(rawPayload, 0, lvl1ExtBlob, lvl1ExtHdr.Length, rawPayload.Length);
        Assert.True(Lh5Codec.TryParseLhaHeader(lvl1ExtBlob, out LhaHeaderInfo? extInfo, out _));
        Assert.Equal(1, extInfo!.ExtendedHeaders.Count);
        Assert.Equal((byte)0x50, extInfo.ExtendedHeaders[0].Type);
        var decLvl1Ext = lh5.Decode(lvl1ExtBlob);
        Assert.True(decLvl1Ext.Success, decLvl1Ext.Error);
        Assert.SequenceEqual<byte>(sample, decLvl1Ext.Data);

        // -lh0- stored framed & raw, plus auto-resolve through Lh5Codec.Decode
        var lh0Enc = lh0.Encode(sample, new CodecOptions { IncludeFramingHeader = true });
        Assert.True(lh0Enc.Success, lh0Enc.Error);
        var lh0Dec = lh0.Decode(lh0Enc.Data);
        Assert.True(lh0Dec.Success, lh0Dec.Error);
        Assert.SequenceEqual<byte>(sample, lh0Dec.Data);
        var lh0ViaLh5 = lh5.Decode(lh0Enc.Data);
        Assert.True(lh0ViaLh5.Success, lh0ViaLh5.Error);
        Assert.Equal(CodecId.Lh0, lh0ViaLh5.ResolvedCodec);
        Assert.SequenceEqual<byte>(sample, lh0ViaLh5.Data);
    }

    [Fact]
    public void PhoenixLzint_RoundTrip_And_NopFlush()
    {
        var codec = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.PhoenixLzint);
        byte[] sample = BuildRealisticBiosBlob(36_864);
        byte[] rle = new byte[4096];
        rle.AsSpan(0, 1024).Fill(0xAA);
        rle.AsSpan(1024, 1024).Fill(0x55);
        for (int i = 2048; i < 4096; i++) rle[i] = (byte)(i & 3); // overlapping period-4 pattern
        byte[] random = BuildRandomBytes(2048);

        foreach (byte[] blob in new[] { Array.Empty<byte>(), new byte[] { 0x7F }, new byte[] { 0x41, 0x41 }, rle, random, sample })
        {
            var enc = codec.Encode(blob);
            Assert.True(enc.Success, enc.Error);

            // Decode relying on EOS marker alone
            var decAuto = codec.Decode(enc.Data);
            Assert.True(decAuto.Success, decAuto.Error);
            Assert.Equal(CodecId.PhoenixLzint, decAuto.ResolvedCodec);
            Assert.SequenceEqual<byte>(blob, decAuto.Data);

            // Decode with ExpectedUncompressedSize
            var decExact = codec.Decode(enc.Data, new CodecOptions { ExpectedUncompressedSize = blob.Length });
            Assert.True(decExact.Success, decExact.Error);
            Assert.SequenceEqual<byte>(blob, decExact.Data);
        }

        // Verify compression ratio on BIOS blob
        var biosEnc = codec.Encode(sample);
        Assert.True(biosEnc.Data.Length < sample.Length * 75 / 100, $"Expected LZINT to compress BIOS blob (got {biosEnc.Data.Length}/{sample.Length}).");

        // Synthetic stream with 64KB Flush NOP (0, 1, word=0x0000, extLen=0x01) between two literals 'A' and 'B', then EOS
        // Control bits LSB-first:
        // bit0 = 1 (lit 'A')
        // bit1 = 0, bit2 = 1 (long match w=0x0000, extLen=0x01 -> NOP)
        // bit3 = 1 (lit 'B')
        // bit4 = 0, bit5 = 1 (long match w=0x0000, extLen=0x00 -> EOS)
        // flagWord = (1<<0) | (1<<2) | (1<<3) | (1<<5) = 0x002D
        byte[] syntheticNop = { 0x2D, 0x00, (byte)'A', 0x00, 0x00, 0x01, (byte)'B', 0x00, 0x00, 0x00 };
        var decNop = codec.Decode(syntheticNop);
        Assert.True(decNop.Success, decNop.Error);
        Assert.SequenceEqual<byte>(new[] { (byte)'A', (byte)'B' }, decNop.Data);
    }

    [Fact]
    public void PhoenixLzss_RoundTrip_And_RingWrap()
    {
        var codec = CodecsBootstrap.CreateDefaultRegistry().GetRequired(CodecId.PhoenixLzss);
        byte[] sample = BuildRealisticBiosBlob(24_576);
        byte[] rle = new byte[5000];
        rle.AsSpan().Fill(0x33);
        byte[] random = BuildRandomBytes(2048);

        foreach (byte[] blob in new[] { Array.Empty<byte>(), new byte[] { 0x12 }, new byte[] { 1, 2, 3, 4, 5 }, rle, random, sample })
        {
            var enc = codec.Encode(blob);
            Assert.True(enc.Success, enc.Error);

            var decAuto = codec.Decode(enc.Data);
            Assert.True(decAuto.Success, decAuto.Error);
            Assert.Equal(CodecId.PhoenixLzss, decAuto.ResolvedCodec);
            Assert.SequenceEqual<byte>(blob, decAuto.Data);

            var decExact = codec.Decode(enc.Data, new CodecOptions { ExpectedUncompressedSize = blob.Length });
            Assert.True(decExact.Success, decExact.Error);
            Assert.SequenceEqual<byte>(blob, decExact.Data);
        }

        var biosEnc = codec.Encode(sample);
        Assert.True(biosEnc.Data.Length < sample.Length * 80 / 100, $"Expected LZSS to compress BIOS blob (got {biosEnc.Data.Length}/{sample.Length}).");
    }

    [Fact]
    public void LegacyLogoCodec_EpaV1_Awbm16_Awbm256_Bmp24_Bmp8_RoundTrip()
    {
        // 1. Award EPA v1 (136x84, 2 VGA colors per 8x14 cell -> exact lossless round-trip)
        int w1 = 136, h1 = 84;
        var epaPixels = new int[w1 * h1];
        for (int cy = 0; cy < h1 / 14; cy++)
        {
            for (int cx = 0; cx < w1 / 8; cx++)
            {
                int bg = LegacyLogoCodec.VgaPalette16[(cx + cy) & 7];
                int fg = LegacyLogoCodec.VgaPalette16[8 + ((cx * 3 + cy) & 7)];
                for (int gy = 0; gy < 14; gy++)
                {
                    for (int gx = 0; gx < 8; gx++)
                    {
                        bool on = ((gx + gy) & 1) == 0;
                        epaPixels[(cy * 14 + gy) * w1 + cx * 8 + gx] = on ? fg : bg;
                    }
                }
            }
        }
        var epaBmp = new RawBitmap { Width = w1, Height = h1, PixelsArgb = epaPixels };
        byte[] epaBytes = LegacyLogoCodec.EncodeEpaV1(epaBmp);
        Assert.True(LegacyLogoCodec.TryDecode(epaBytes, out RawBitmap? epaDec, out ImageFormatKind epaFmt));
        Assert.Equal(ImageFormatKind.AwardEpa, epaFmt);
        Assert.Equal(w1, epaDec!.Width);
        Assert.Equal(h1, epaDec.Height);
        Assert.SequenceEqual<int>(epaPixels, epaDec.PixelsArgb);

        // 2. Award EPA v2 AWBM 16-color planar (136x126, with and without palette)
        int w2 = 136, h2 = 126;
        var awbm16Pixels = new int[w2 * h2];
        for (int y = 0; y < h2; y++)
            for (int x = 0; x < w2; x++)
                awbm16Pixels[y * w2 + x] = LegacyLogoCodec.VgaPalette16[(x / 9 + y / 8) & 15];
        var awbm16Bmp = new RawBitmap { Width = w2, Height = h2, PixelsArgb = awbm16Pixels };

        byte[] awbm16PalBytes = LegacyLogoCodec.EncodeAwbm16(awbm16Bmp, includePalette: true, LegacyLogoCodec.VgaPalette16);
        Assert.True(LegacyLogoCodec.TryDecode(awbm16PalBytes, out RawBitmap? awbm16Dec, out ImageFormatKind fmt16));
        Assert.Equal(ImageFormatKind.AwardAwbm, fmt16);
        Assert.Equal(w2, awbm16Dec!.Width);
        Assert.Equal(h2, awbm16Dec.Height);
        Assert.SequenceEqual<int>(awbm16Pixels, awbm16Dec.PixelsArgb);

        byte[] awbm16NoPalBytes = LegacyLogoCodec.EncodeAwbm16(awbm16Bmp, includePalette: false, LegacyLogoCodec.VgaPalette16);
        Assert.True(LegacyLogoCodec.TryDecodeAwbm(awbm16NoPalBytes, out RawBitmap? awbm16NoPalDec));
        Assert.SequenceEqual<int>(awbm16Pixels, awbm16NoPalDec!.PixelsArgb);

        // 3. Award EPA v2 AWBM 256-color paletted (64x48, using 6-bit-exact VGA DAC colors)
        int w3 = 64, h3 = 48;
        int[] pal256 = new int[256];
        for (int i = 0; i < 256; i++)
        {
            int r6 = (i * 3) & 0x3F;
            int g6 = (i * 5) & 0x3F;
            int b6 = (i * 7) & 0x3F;
            int r = (r6 << 2) | (r6 >> 4);
            int g = (g6 << 2) | (g6 >> 4);
            int b = (b6 << 2) | (b6 >> 4);
            pal256[i] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b));
        }
        var awbm256Pixels = new int[w3 * h3];
        for (int i = 0; i < awbm256Pixels.Length; i++)
            awbm256Pixels[i] = pal256[i & 255];
        var awbm256Bmp = new RawBitmap { Width = w3, Height = h3, PixelsArgb = awbm256Pixels };

        byte[] awbm256Bytes = LegacyLogoCodec.EncodeAwbm256(awbm256Bmp, pal256);
        Assert.True(LegacyLogoCodec.TryDecode(awbm256Bytes, out RawBitmap? awbm256Dec, out ImageFormatKind fmt256));
        Assert.Equal(ImageFormatKind.AwardAwbm, fmt256);
        Assert.SequenceEqual<int>(awbm256Pixels, awbm256Dec!.PixelsArgb);

        // 4. Uncompressed 24-bit and 8-bit Windows BMP helpers
        byte[] bmp24 = LegacyLogoCodec.EncodeBmp24(awbm256Bmp);
        Assert.True(LegacyLogoCodec.TryDecode(bmp24, out RawBitmap? bmp24Dec, out ImageFormatKind fmtBmp24));
        Assert.Equal(ImageFormatKind.Bmp, fmtBmp24);
        Assert.SequenceEqual<int>(awbm256Pixels, bmp24Dec!.PixelsArgb);

        byte[] bmp8 = LegacyLogoCodec.EncodeBmp8(awbm256Bmp, pal256);
        Assert.True(LegacyLogoCodec.TryDecode(bmp8, out RawBitmap? bmp8Dec, out ImageFormatKind fmtBmp8));
        Assert.Equal(ImageFormatKind.Bmp, fmtBmp8);
        Assert.SequenceEqual<int>(awbm256Pixels, bmp8Dec!.PixelsArgb);
    }
}
