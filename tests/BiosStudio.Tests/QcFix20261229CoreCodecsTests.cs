using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Codecs.Legacy;
using BiosStudio.Codecs.Tiano;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the Core + Codecs QC findings (F1-F5):
///  - F1: malformed FMP capsule item offset must decline the wrapper instead of throwing;
///  - F2: $FPT header version 0x21 carries no 8-bit zero-sum checksum and must not warn / report BAD;
///  - F3: declared LHA / Tiano output sizes are capped and allocation failures surface as CodecResult.Fail;
///  - F4: EFI 1.1 encode -> decode round-trips even when the stream is also a valid Tiano stream;
///  - F5: Award EPA v1 encoder and decoder enforce the same character-cell dimension limits.
/// </summary>
public sealed class QcFix20261229CoreCodecsTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // ---- F1: CapsuleUnwrapper FMP item-offset overflow -----------------------------------------

    private static byte[] BuildFmpCapsule(ulong itemOffset)
    {
        byte[] cap = new byte[0x200];
        CapsuleUnwrapper.UefiFmpCapsuleGuid.ToByteArray().CopyTo(cap, 0);
        BinaryCursor.WriteU32LE(cap, 16, 0x30);              // EFI_CAPSULE_HEADER.HeaderSize
        BinaryCursor.WriteU32LE(cap, 24, (uint)cap.Length);  // CapsuleImageSize
        // EFI_FIRMWARE_MANAGEMENT_CAPSULE_HEADER at 0x30
        BinaryCursor.WriteU32LE(cap, 0x30, 1);               // Version
        BinaryCursor.WriteU16LE(cap, 0x34, 0);               // EmbeddedDriverCount
        BinaryCursor.WriteU16LE(cap, 0x36, 1);               // PayloadItemCount
        BinaryCursor.WriteU64LE(cap, 0x38, itemOffset);      // ItemOffsetList[0]
        return cap;
    }

    [Fact]
    public void F1_CapsuleUnwrapper_FmpItemOffsetOverflow_DeclinesWithoutThrowing()
    {
        // long.MaxValue - 0x30 - 10: the old signed check (imgHdrOffL + 40) wrapped negative and cast
        // to a negative int index, throwing ArgumentOutOfRangeException out of Unwrap/Detect.
        byte[] bad = BuildFmpCapsule(0x7FFFFFFFFFFFFFB9UL);

        // Malformed item offset: declination falls back to treating the FMP header as the payload
        // (no negative index, no exception).
        UnwrapResult unwrap = CapsuleUnwrapper.Unwrap(bad, "fmp_bad.cap");
        Assert.Equal(WrapperKind.UefiFmpCapsule, unwrap.Container.WrapperKind);
        Assert.Equal(0x30, unwrap.Container.PayloadOffset);
        Assert.Equal(bad.Length - 0x30, unwrap.Payload.Length);

        var det = FirmwareDetector.Detect(bad, "fmp_bad.cap");
        Assert.NotNull(det);

        // Control: a valid item offset resolves the nested image header (0x30 + 0x20 + 28 bytes).
        byte[] ok = BuildFmpCapsule(0x20UL);
        BinaryCursor.WriteU32LE(ok, 0x50, 1);
        UnwrapResult okUnwrap = CapsuleUnwrapper.Unwrap(ok, "fmp_ok.cap");
        Assert.Equal(WrapperKind.UefiFmpCapsule, okUnwrap.Container.WrapperKind);
        Assert.Equal(0x30 + 0x20 + 28, okUnwrap.Container.PayloadOffset);
    }

    // ---- F2: $FPT 0x21 header checksum applicability -------------------------------------------

    private static byte[] BuildMeRegion(byte hdrVer, bool fixChecksum, int fpt = 0x10)
    {
        byte[] me = new byte[0x10000];
        Array.Fill(me, (byte)0xFF);
        Encoding.ASCII.GetBytes("$FPT").CopyTo(me, fpt);
        BinaryCursor.WriteU32LE(me, fpt + 4, 1);   // numEntries
        me[fpt + 8] = hdrVer;
        me[fpt + 9] = 0x10;                        // entry version
        me[fpt + 10] = 0x20;                       // header length
        me[fpt + 0x0B] = 0x00;                     // version 0x21 stores 0x00, not a zero-sum byte
        int e0 = fpt + 0x20;
        Encoding.ASCII.GetBytes("FTPR").CopyTo(me, e0);
        BinaryCursor.WriteU32LE(me, e0 + 8, 0x1000);
        BinaryCursor.WriteU32LE(me, e0 + 12, 0x2000);
        if (fixChecksum)
            Checksums.FixSum8InPlace(me.AsSpan(fpt, 0x20), 11);
        return me;
    }

    [Fact]
    public void F2_IntelMeParser_FptV21_ChecksumNotApplicable_NoBadWarning()
    {
        // Version 0x21 (CSME 12+): stored byte is 0x00 and the header does not sum to zero.
        byte[] me21 = BuildMeRegion(0x21, fixChecksum: false);
        Assert.True(IntelMeParser.TryParse(me21, null, out var info21));
        Assert.NotNull(info21);
        Assert.Equal((byte)0x21, info21!.HeaderVersion);
        Assert.False(info21.FptChecksumApplicable);
        Assert.True(info21.FptChecksumValid);
        Assert.False(info21.Warnings.Any(w => w.Contains("checksum", StringComparison.OrdinalIgnoreCase)),
            "version 0x21 must not emit an 8-bit zero-sum checksum warning");

        // Version 0x20: checksum still applies; an invalid one warns and reports invalid.
        byte[] me20Bad = BuildMeRegion(0x20, fixChecksum: false);
        Assert.True(IntelMeParser.TryParse(me20Bad, null, out var info20Bad));
        Assert.True(info20Bad!.FptChecksumApplicable);
        Assert.False(info20Bad.FptChecksumValid);
        Assert.True(info20Bad.Warnings.Any(w => w.Contains("8-bit zero-sum checksum", StringComparison.Ordinal)));

        // Version 0x20 with a fixed checksum is clean; version 0x10 is checked too.
        byte[] me20Ok = BuildMeRegion(0x20, fixChecksum: true);
        Assert.True(IntelMeParser.TryParse(me20Ok, null, out var info20Ok));
        Assert.True(info20Ok!.FptChecksumApplicable);
        Assert.True(info20Ok.FptChecksumValid);
        Assert.Equal(0, info20Ok.Warnings.Count);

        byte[] me10Ok = BuildMeRegion(0x10, fixChecksum: true);
        Assert.True(IntelMeParser.TryParse(me10Ok, null, out var info10Ok));
        Assert.True(info10Ok!.FptChecksumApplicable);
        Assert.True(info10Ok.FptChecksumValid);
    }

    [Fact]
    public void F2_IntelMeParser_DeepScan_PrefersV21TableOverChecksumlessCandidate()
    {
        byte[] me = new byte[0x10000];
        Array.Fill(me, (byte)0xFF);

        // Earlier structurally plausible 0x20 candidate with an invalid checksum.
        int bogus = 0x200;
        Encoding.ASCII.GetBytes("$FPT").CopyTo(me, bogus);
        BinaryCursor.WriteU32LE(me, bogus + 4, 1);
        me[bogus + 8] = 0x20;
        me[bogus + 9] = 0x10;
        me[bogus + 10] = 0x20;
        Encoding.ASCII.GetBytes("FTPR").CopyTo(me, bogus + 0x20);

        // Real 0x21 table deeper in the region (not at 0x00/0x10).
        int real = 0x3000;
        Encoding.ASCII.GetBytes("$FPT").CopyTo(me, real);
        BinaryCursor.WriteU32LE(me, real + 4, 1);
        me[real + 8] = 0x21;
        me[real + 9] = 0x10;
        me[real + 10] = 0x20;
        Encoding.ASCII.GetBytes("FTPR").CopyTo(me, real + 0x20);
        BinaryCursor.WriteU32LE(me, real + 0x20 + 8, 0x1000);
        BinaryCursor.WriteU32LE(me, real + 0x20 + 12, 0x2000);

        Assert.True(IntelMeParser.TryParse(me, null, out var info));
        Assert.Equal(real, info!.FptOffset);
        Assert.Equal((byte)0x21, info.HeaderVersion);
        Assert.False(info.FptChecksumApplicable);
        Assert.False(info.Warnings.Any(w => w.Contains("checksum", StringComparison.OrdinalIgnoreCase)));
    }

    // ---- F3: Lh5 / Tiano declared-size guards --------------------------------------------------

    [Fact]
    public void F3_Lh5_DeclaredOutputSizeBeyondCap_ReturnsFailWithoutException()
    {
        var codec = Codecs.GetRequired(CodecId.Lh5);

        // Framed LHA -lh5- module whose header declares 0x7FFFFFF0 bytes.
        byte[] hdr = Lh5Codec.BuildLhaHeader("-lh5-", compressedPayloadSize: 40, originalSize: 0x7FFFFFF0, fileCrc16: 0, level: 0);
        byte[] framed = new byte[hdr.Length + 40];
        Buffer.BlockCopy(hdr, 0, framed, 0, hdr.Length);
        CodecResult res = codec.Decode(framed);
        Assert.False(res.Success);
        Assert.Contains("sanity limit", res.Error ?? "");

        // Headerless path with an explicit oversized ExpectedUncompressedSize.
        CodecResult rawRes = codec.Decode(new byte[40], new CodecOptions { ExpectedUncompressedSize = Lh5Codec.MaxOutputSize + 1 });
        Assert.False(rawRes.Success);

        // Direct raw decoder declines before allocating.
        byte[]? raw = Lh5Codec.DecodeRawLh5(new byte[40], 0x7FFFFFF0, out _, out string? err);
        Assert.Null(raw);
        Assert.NotNull(err);
    }

    [Fact]
    public void F3_Tiano_DeclaredOutputSizeBeyondCap_AndMalformedStream_ReturnFailWithoutException()
    {
        var efi11 = Codecs.GetRequired(CodecId.Efi11);
        var tiano = Codecs.GetRequired(CodecId.Tiano);

        // Declared output above Tiano.MaxDataSize: rejected before any allocation.
        byte[] huge = new byte[16];
        BinaryCursor.WriteU32LE(huge, 0, 8);
        BinaryCursor.WriteU32LE(huge, 4, 0x7FFFFFF0);
        Assert.False(efi11.Decode(huge).Success);
        Assert.False(tiano.Decode(huge).Success);

        // Declared output inside the cap but a garbage stream: contract returns Fail, no exception.
        byte[] junk = new byte[16];
        BinaryCursor.WriteU32LE(junk, 0, 8);
        BinaryCursor.WriteU32LE(junk, 4, 0x1000);
        junk[8] = 0xAA; junk[9] = 0x55;
        Assert.False(efi11.Decode(junk).Success);
        Assert.False(tiano.Decode(junk).Success);
    }

    // ---- F4: EFI 1.1 round-trip on streams that collide with Tiano -----------------------------

    [Fact]
    public void F4_Efi11_EncodeDecode_RoundTripsCollidingLiteralStreams()
    {
        var efi11 = Codecs.GetRequired(CodecId.Efi11);
        var tiano = Codecs.GetRequired(CodecId.Tiano);

        // The known 4-byte collision: EFI 1.1 pack of 30 31 32 33 is byte-identical to Tiano pack of 31 32 33 30.
        byte[] collision = { 0x30, 0x31, 0x32, 0x33 };
        foreach (var codec in new ICompressionCodec[] { efi11, tiano })
        {
            CodecResult enc = codec.Encode(collision);
            Assert.True(enc.Success, enc.Error);
            CodecResult dec = codec.Decode(enc.Data);
            Assert.True(dec.Success, dec.Error);
            Assert.Equal(codec.Id, dec.ResolvedCodec);
            Assert.SequenceEqual<byte>(collision, dec.Data);
        }

        // Literal-heavy short payloads: the requested codec must round-trip even when the bitstream is
        // also a clean (but different) Tiano stream.
        var rnd = new Random(1234);
        for (int i = 0; i < 400; i++)
        {
            int len = 1 + rnd.Next(80);
            byte[] payload = new byte[len];
            for (int j = 0; j < len; j++)
                payload[j] = (byte)(0x30 + rnd.Next(10));

            CodecResult encE = efi11.Encode(payload);
            Assert.True(encE.Success, encE.Error);
            CodecResult decE = efi11.Decode(encE.Data);
            Assert.True(decE.Success, $"EFI 1.1 decode failed on sample {i}: {decE.Error}");
            Assert.Equal(CodecId.Efi11, decE.ResolvedCodec);
            Assert.SequenceEqual<byte>(payload, decE.Data, $"EFI 1.1 round-trip mismatch on sample {i}");

            CodecResult encT = tiano.Encode(payload);
            Assert.True(encT.Success, encT.Error);
            CodecResult decT = tiano.Decode(encT.Data);
            Assert.True(decT.Success, $"Tiano decode failed on sample {i}: {decT.Error}");
            Assert.Equal(CodecId.Tiano, decT.ResolvedCodec);
            Assert.SequenceEqual<byte>(payload, decT.Data, $"Tiano round-trip mismatch on sample {i}");
        }
    }

    // ---- F5: EPA v1 encoder/decoder dimension limits -------------------------------------------

    private static RawBitmap MakeEpaBitmap(int width, int height)
    {
        var pixels = new int[width * height];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = LegacyLogoCodec.VgaPalette16[(i / 13) & 15];
        return new RawBitmap { Width = width, Height = height, PixelsArgb = pixels };
    }

    [Fact]
    public void F5_EpaV1_EncodeDecodeDimensionLimitsAgree()
    {
        // Boundary sizes: 100x4 cells (800x56) and 8x60 cells (64x840) encode and decode.
        foreach (var (cols, rows) in new[] { (100, 4), (8, 60) })
        {
            RawBitmap bmp = MakeEpaBitmap(cols * 8, rows * 14);
            byte[] epa = LegacyLogoCodec.EncodeEpaV1(bmp);
            Assert.Equal((byte)cols, epa[0]);
            Assert.Equal((byte)rows, epa[1]);
            Assert.True(LegacyLogoCodec.TryDecodeEpaV1(epa, out RawBitmap? decoded));
            Assert.Equal(cols * 8, decoded!.Width);
            Assert.Equal(rows * 14, decoded.Height);
        }

        // One cell beyond the shared limits: the encoder rejects with the same ArgumentException.
        Assert.Throws<ArgumentException>(() => LegacyLogoCodec.EncodeEpaV1(MakeEpaBitmap(101 * 8, 4 * 14)));
        Assert.Throws<ArgumentException>(() => LegacyLogoCodec.EncodeEpaV1(MakeEpaBitmap(8 * 8, 61 * 14)));

        // Decoder rejects the same out-of-range headers even when the buffer is long enough.
        byte[] wide = new byte[2 + 101 * 4 + 101 * 4 * 14];
        wide[0] = 101; wide[1] = 4;
        Assert.False(LegacyLogoCodec.TryDecodeEpaV1(wide, out _));

        byte[] tall = new byte[2 + 8 * 61 + 8 * 61 * 14];
        tall[0] = 8; tall[1] = 61;
        Assert.False(LegacyLogoCodec.TryDecodeEpaV1(tall, out _));

        Assert.Equal(100, LegacyLogoCodec.EpaV1MaxCols);
        Assert.Equal(60, LegacyLogoCodec.EpaV1MaxRows);
    }
}
