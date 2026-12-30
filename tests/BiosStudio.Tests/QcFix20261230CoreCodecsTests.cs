using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Codecs.Legacy;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Security;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-30 Core + Codecs QC findings (F1-F6):
///  - F1: FIT Type 0x02 / 0x0B / 0x0C Size fields are 16-byte paragraphs, not bytes;
///  - F2: Phoenix LZINT / LZSS declared output size is capped and decode failures return CodecResult.Fail;
///  - F3: LegacyLogoCodec BMP biHeight = int.MinValue returns false instead of throwing OverflowException;
///  - F4: unframed LZMA1 decode caps ExpectedUncompressedSize and converts allocation errors to failure;
///  - F5: Splicer applies a pure insert sharing an offset with a delete/replace event;
///  - F6: CapsuleUnwrapper.Rewrap rewrites CapsuleImageSize (+0x18, and FMP UpdateImageSize) on length change.
/// </summary>
public sealed class QcFix20261230CoreCodecsTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // ---- F1: FIT Size field is in 16-byte paragraphs -------------------------------------------

    private static byte[] BuildParagraphUnitFitRom()
    {
        int romSize = 0x80000;
        byte[] rom = new byte[romSize];
        rom.AsSpan().Fill(0xFF);
        uint ToPhys(int fileOff) => (uint)(0x100000000UL - (ulong)(romSize - fileOff));

        int fitOff = 0x70000;
        int acmOff = 0x60000;      // size field 0x2000 => 0x20000 B
        int kmOff = 0x50000;       // size field 0x20   => 0x200 B
        int bpmOff = 0x48000;      // size field 0x40   => 0x400 B
        int ibbOff = 0x20000;      // size field 0x1000 => 0x10000 B

        BinaryCursor.WriteU32LE(rom, romSize - 0x40, ToPhys(fitOff));

        // __KEYM__ manifest at KM target
        Encoding.ASCII.GetBytes("__KEYM__").CopyTo(rom, kmOff);

        // __ACBP__ + __IBBS__ at BPM target (__IBBS__ at +0x40, inside the 0x400-byte span)
        Encoding.ASCII.GetBytes("__ACBP__").CopyTo(rom, bpmOff);
        int ibbsOff = bpmOff + 0x40;
        Encoding.ASCII.GetBytes("__IBBS__").CopyTo(rom, ibbsOff);
        rom[ibbsOff + 8] = 0x20; // CBnT v2
        // __IBBS__ element: header 0x24 + SegmentCount(1) + one 12-byte segment ends at 0x31;
        // ElementSize 0x34 leaves 3 bytes padding so the table aligns cleanly with the element end.
        BinaryCursor.WriteU16LE(rom, ibbsOff + 0x0A, 0x34);   // ElementSize
        BinaryCursor.WriteU32LE(rom, ibbsOff + 0x10, 0x3u);   // Flags
        int segCountPos = ibbsOff + 0x24;
        rom[segCountPos] = 1;                                  // one HASHED segment
        int s0 = segCountPos + 1;
        BinaryCursor.WriteU16LE(rom, s0 + 0, 0);
        BinaryCursor.WriteU16LE(rom, s0 + 2, 0);              // HASHED
        BinaryCursor.WriteU32LE(rom, s0 + 4, ToPhys(0x20000));
        BinaryCursor.WriteU32LE(rom, s0 + 8, 0x10000);

        // 5 spec-format FIT entries: header + ACM + IBB + KM + BPM
        Encoding.ASCII.GetBytes("_FIT_   ").CopyTo(rom, fitOff);
        BinaryCursor.WriteU24LE(rom, fitOff + 8, 5);
        BinaryCursor.WriteU16LE(rom, fitOff + 12, 0x0100);
        rom[fitOff + 14] = 0x80; // Type 0x00, C_V=1

        int e = fitOff + 16;
        BinaryCursor.WriteU64LE(rom, e, ToPhys(acmOff));
        BinaryCursor.WriteU24LE(rom, e + 8, 0x2000);
        rom[e + 14] = 0x02;
        e += 16;

        BinaryCursor.WriteU64LE(rom, e, ToPhys(ibbOff));
        BinaryCursor.WriteU24LE(rom, e + 8, 0x1000);
        rom[e + 14] = 0x07;
        e += 16;

        BinaryCursor.WriteU64LE(rom, e, ToPhys(kmOff));
        BinaryCursor.WriteU24LE(rom, e + 8, 0x20);
        rom[e + 14] = 0x0B;
        e += 16;

        BinaryCursor.WriteU64LE(rom, e, ToPhys(bpmOff));
        BinaryCursor.WriteU24LE(rom, e + 8, 0x40);
        rom[e + 14] = 0x0C;

        Checksums.FixSum8InPlace(rom.AsSpan(fitOff, 80), 15);
        return rom;
    }

    [Fact]
    public void F1_FitSizeField_IsSixteenByteParagraphs_ForAcmKmBpm()
    {
        byte[] rom = BuildParagraphUnitFitRom();
        var report = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = rom.Length });

        Assert.True(report.BootGuard.FitPresent);
        Assert.True(report.BootGuard.HasStartupAcm);
        Assert.True(report.BootGuard.HasKeyManifest);
        Assert.True(report.BootGuard.HasBootPolicyManifest);
        Assert.Equal(BootGuardProfile.Provisioned, report.BootGuard.Profile);
        Assert.Equal(1, report.BootGuard.HashedIbbSegments.Count);
        Assert.Equal(0x20000, report.BootGuard.HashedIbbSegments[0].Offset);
        Assert.Equal(0x10000, report.BootGuard.HashedIbbSegments[0].Length);

        ProtectedRange? Find(string name) => report.ProtectedRanges.FirstOrDefault(r => r.Name.Contains(name));
        var acm = Find("Startup ACM");
        Assert.NotNull(acm);
        Assert.Equal(0x20000, acm!.Length);
        Assert.Equal(0x60000, acm.Offset);

        var km = Find("Key Manifest");
        Assert.NotNull(km);
        Assert.Equal(0x200, km!.Length);
        Assert.Equal(0x50000, km.Offset);

        var bpm = Find("Boot Policy Manifest");
        Assert.NotNull(bpm);
        Assert.Equal(0x400, bpm!.Length);
        Assert.Equal(0x48000, bpm.Offset);

        var ibb = Find("Type 0x07");
        Assert.NotNull(ibb);
        Assert.Equal(0x10000, ibb!.Length);

        // The full 0x400-byte BPM span must have been handed to the IBBS parser: the hashed segment
        // at 0x20000..0x30000 is inside the protected ranges and triggers a modification hit.
        Assert.True(report.CheckModifiedRanges(new[] { (0x20500, 32) }).Count > 0);
    }

    // ---- F2: Phoenix LZINT / LZSS declared-size guards ----------------------------------------

    [Fact]
    public void F2_PhoenixLzintLzss_DeclaredOutputSizeBeyondCap_ReturnsFailWithoutException()
    {
        foreach (CodecId id in new[] { CodecId.PhoenixLzint, CodecId.PhoenixLzss })
        {
            var codec = Codecs.GetRequired(id);

            foreach (int bogus in new[] { -1, PhoenixLzintCodec.MaxOutputSize + 1, int.MaxValue })
            {
                CodecResult res = codec.Decode(new byte[16], new CodecOptions { ExpectedUncompressedSize = bogus });
                Assert.False(res.Success, $"{id} exp={bogus} must fail");
                Assert.NotNull(res.Error);
                Assert.Contains("sanity limit", res.Error!);
            }

            // Exactly at the cap: no giant pre-allocation, short input still returns a clean failure.
            CodecResult atCap = codec.Decode(new byte[16], new CodecOptions
            {
                ExpectedUncompressedSize = PhoenixLzintCodec.MaxOutputSize,
            });
            Assert.False(atCap.Success);

            // Normal round-trip with ExpectedUncompressedSize still works.
            byte[] payload = Encoding.ASCII.GetBytes("Phoenix LZ declared-size regression payload 0123456789");
            CodecResult enc = codec.Encode(payload);
            Assert.True(enc.Success, enc.Error);
            CodecResult dec = codec.Decode(enc.Data, new CodecOptions { ExpectedUncompressedSize = payload.Length });
            Assert.True(dec.Success, dec.Error);
            Assert.SequenceEqual<byte>(payload, dec.Data);
        }
    }

    // ---- F3: LegacyLogoCodec BMP biHeight int.MinValue ---------------------------------------

    private static byte[] BuildBmpHeader(int width, int rawHeight, ushort bpp = 24)
    {
        byte[] b = new byte[70];
        b[0] = (byte)'B';
        b[1] = (byte)'M';
        BinaryCursor.WriteU32LE(b, 10, 54);       // pixelOffset
        BinaryCursor.WriteU32LE(b, 14, 40);       // DIB size
        BinaryCursor.WriteU32LE(b, 18, unchecked((uint)width));
        BinaryCursor.WriteU32LE(b, 22, unchecked((uint)rawHeight));
        BinaryCursor.WriteU16LE(b, 26, 1);        // planes
        BinaryCursor.WriteU16LE(b, 28, bpp);
        BinaryCursor.WriteU32LE(b, 30, 0);        // BI_RGB
        return b;
    }

    [Fact]
    public void F3_LegacyLogoCodec_BmpHeightIntMinValue_ReturnsFalseWithoutThrowing()
    {
        byte[] crafted = BuildBmpHeader(4, int.MinValue);
        Assert.False(LegacyLogoCodec.TryDecodeBmp(crafted, out RawBitmap? bmp));
        Assert.Null(bmp);

        // TryDecode's "false for anything undecodable" contract holds too (it probes BMP after EPA/AWBM).
        Assert.False(LegacyLogoCodec.TryDecode(crafted, out RawBitmap? any, out _));
        Assert.Null(any);

        // Control: a well-formed 4x4 24-bit BMP still decodes.
        byte[] valid = new byte[54 + 4 * 12];
        Buffer.BlockCopy(BuildBmpHeader(4, 4), 0, valid, 0, 54);
        BinaryCursor.WriteU32LE(valid, 2, (uint)valid.Length);
        BinaryCursor.WriteU32LE(valid, 34, (uint)(4 * 12)); // biSizeImage
        Assert.True(LegacyLogoCodec.TryDecodeBmp(valid, out RawBitmap? ok));
        Assert.NotNull(ok);
        Assert.Equal(4, ok!.Width);
        Assert.Equal(4, ok.Height);
    }

    // ---- F4: unframed LZMA1 ExpectedUncompressedSize cap -------------------------------------

    [Fact]
    public void F4_LzmaCodec_Unframed_ExpectedSizeBeyondCap_FailsWithoutException()
    {
        var lzma = Codecs.GetRequired(CodecId.Lzma);

        // Unframed with an oversized expected size: rejected before allocation, same 512 MB cap as framed.
        CodecResult huge = lzma.Decode(new byte[32], new CodecOptions
        {
            IncludeFramingHeader = false,
            ExpectedUncompressedSize = 0x7FFFFFF0,
        });
        Assert.False(huge.Success);
        Assert.Contains("sanity limit", huge.Error ?? "");

        // Negative / missing expected size: clean failure.
        Assert.False(lzma.Decode(new byte[32], new CodecOptions
        {
            IncludeFramingHeader = false,
            ExpectedUncompressedSize = -1,
        }).Success);
        Assert.False(lzma.Decode(new byte[32], new CodecOptions { IncludeFramingHeader = false }).Success);

        // Garbage input with a plausible expected size: contract returns Fail, no exception escapes.
        CodecResult junk = lzma.Decode(new byte[] { 0xAA, 0x55, 0xAA, 0x55, 0x01, 0x02, 0x03, 0x04 },
            new CodecOptions { IncludeFramingHeader = false, ExpectedUncompressedSize = 0x1000 });
        Assert.False(junk.Success);

        // Control: raw unframed encode -> decode round-trips through DecodeRaw.
        byte[] payload = Encoding.ASCII.GetBytes("raw unframed LZMA1 round-trip payload payload payload 1234567890");
        CodecResult enc = lzma.Encode(payload, new CodecOptions { IncludeFramingHeader = false });
        Assert.True(enc.Success, enc.Error);
        CodecResult dec = lzma.Decode(enc.Data, new CodecOptions
        {
            IncludeFramingHeader = false,
            ExpectedUncompressedSize = payload.Length,
        });
        Assert.True(dec.Success, dec.Error);
        Assert.SequenceEqual<byte>(payload, dec.Data);
    }

    // ---- F5: Splicer insert sharing offset with delete/replace --------------------------------

    [Fact]
    public void F5_Splicer_PureInsertSharingOffsetWithDeleteOrReplace_IsApplied()
    {
        byte[] work = { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };

        // Delete [2,3) then insert AA at 2: insert lands at 2 in the output before the deleted span.
        var events = new[]
        {
            new SpliceEvent { Off = 2, Prev = new byte[] { 0x03 }, Desc = "delete 03 @2" },
            new SpliceEvent { Off = 2, Next = new byte[] { 0xAA }, Desc = "insert AA @2" },
        };
        var (bytes, warnings) = Splicer.Materialize(work, events, out int[] outOffs);
        Assert.Equal(0, warnings.Count, warnings.Count > 0 ? warnings[0] : null);
        Assert.SequenceEqual<byte>(new byte[] { 0x01, 0x02, 0xAA, 0x04, 0x05, 0x06, 0x07, 0x08 }, bytes);
        Assert.Equal(3, outOffs[0]); // delete acted at output offset 3
        Assert.Equal(2, outOffs[1]); // insert acted at output offset 2

        // Pure insert at same offset as a replace: insert precedes the replacement bytes.
        var repl = new[]
        {
            new SpliceEvent { Off = 2, Prev = new byte[] { 0x03, 0x04 }, Next = new byte[] { 0xBB, 0xCC } },
            new SpliceEvent { Off = 2, Next = new byte[] { 0xAA } },
        };
        var (bytes2, warnings2) = Splicer.Materialize(work, repl, out int[] outOffs2);
        Assert.Equal(0, warnings2.Count);
        Assert.SequenceEqual<byte>(new byte[] { 0x01, 0x02, 0xAA, 0xBB, 0xCC, 0x05, 0x06, 0x07, 0x08 }, bytes2);
        Assert.Equal(3, outOffs2[0]);
        Assert.Equal(2, outOffs2[1]);

        // DeriveSplices pair shape at a degenerate scope (insert 29 02 at X, delete 29 02 at X) round-trips.
        byte[] spf = { 0xAA, 0x29, 0x02, 0xBB };
        var pair = new[]
        {
            new SpliceEvent { Off = 1, Next = new byte[] { 0x29, 0x02 }, Desc = "ungray: insert 2902 @1" },
            new SpliceEvent { Off = 1, Prev = new byte[] { 0x29, 0x02 }, Desc = "ungray: delete 2902 @1" },
        };
        var (bytes3, warnings3) = Splicer.Materialize(spf, pair, out int[] outOffs3);
        Assert.Equal(0, warnings3.Count);
        Assert.SequenceEqual<byte>(spf, bytes3);
        Assert.True(outOffs3[0] >= 0 && outOffs3[1] >= 0);

        // Distinct-offset control remains unchanged.
        var distinct = new[]
        {
            new SpliceEvent { Off = 1, Next = new byte[] { 0xAA } },
            new SpliceEvent { Off = 4, Prev = new byte[] { 0x05 } },
        };
        var (bytes4, warnings4) = Splicer.Materialize(work, distinct);
        Assert.Equal(0, warnings4.Count);
        Assert.SequenceEqual<byte>(new byte[] { 0x01, 0xAA, 0x02, 0x03, 0x04, 0x06, 0x07, 0x08 }, bytes4);
    }

    // ---- F6: CapsuleUnwrapper.Rewrap updates CapsuleImageSize (+0x18) -------------------------

    private static byte[] BuildAmiCap(byte[] payload, int headerSize = 0x800)
    {
        byte[] cap = new byte[headerSize + payload.Length];
        CapsuleUnwrapper.AmiSignedCapsuleGuid.ToByteArray().CopyTo(cap, 0);
        BinaryCursor.WriteU32LE(cap, 16, (uint)headerSize); // HeaderSize
        BinaryCursor.WriteU32LE(cap, 20, 0x00010000);       // Flags
        BinaryCursor.WriteU32LE(cap, 24, (uint)cap.Length); // CapsuleImageSize
        BinaryCursor.WriteU16LE(cap, 28, (ushort)headerSize);// RomImageOffset
        Buffer.BlockCopy(payload, 0, cap, headerSize, payload.Length);
        return cap;
    }

    [Fact]
    public void F6_CapsuleUnwrapper_Rewrap_UpdatesCapsuleImageSize_OnLengthChange()
    {
        byte[] payload = new byte[0x2000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 7 + 3);
        byte[] cap = BuildAmiCap(payload, 0x1000);

        var unwrap = CapsuleUnwrapper.Unwrap(cap, "TEST.CAP");
        Assert.Equal(WrapperKind.AsusCap, unwrap.Container.WrapperKind);

        // Same-length rewrap stays byte-identical (size field unchanged).
        byte[] same = unwrap.Rewrap(unwrap.Payload);
        Assert.SequenceEqual<byte>(cap, same);

        // Larger payload: declared CapsuleImageSize must equal the new total length.
        byte[] bigger = new byte[payload.Length + 0x1000];
        Buffer.BlockCopy(payload, 0, bigger, 0, payload.Length);
        byte[] outBig = unwrap.Rewrap(bigger);
        Assert.Equal(0x1000 + bigger.Length, outBig.Length);
        Assert.Equal((uint)outBig.Length, BinaryCursor.ReadU32LE(outBig, 24));
        Assert.Equal(0x1000u, BinaryCursor.ReadU32LE(outBig, 16)); // HeaderSize preserved
        Assert.SequenceEqual<byte>(bigger, outBig.AsSpan(0x1000, bigger.Length));

        // Smaller payload: declared size must shrink to the new total length too.
        byte[] smaller = new byte[payload.Length - 0x400];
        Buffer.BlockCopy(payload, 0, smaller, 0, smaller.Length);
        byte[] outSmall = unwrap.Rewrap(smaller);
        Assert.Equal(0x1000 + smaller.Length, outSmall.Length);
        Assert.Equal((uint)outSmall.Length, BinaryCursor.ReadU32LE(outSmall, 24));

        // RewrapWithOriginalCapsule goes through the same path.
        byte[] outStatic = CapsuleUnwrapper.RewrapWithOriginalCapsule(cap, bigger, "TEST.CAP");
        Assert.Equal((uint)outStatic.Length, BinaryCursor.ReadU32LE(outStatic, 24));
    }

    [Fact]
    public void F6_CapsuleUnwrapper_Rewrap_UpdatesFmpUpdateImageSize_InHeader()
    {
        byte[] payload = new byte[0x1000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i ^ 0x5A);

        // EFI_CAPSULE_HEADER(0x30 incl. FMP hdr offset) + FMP hdr @0x30 + item list ->
        // image header @0x50 (v1, 28 B), payload @0x6C.
        const int hdrLen = 0x6C;
        byte[] cap = new byte[hdrLen + payload.Length];
        CapsuleUnwrapper.UefiFmpCapsuleGuid.ToByteArray().CopyTo(cap, 0);
        BinaryCursor.WriteU32LE(cap, 16, 0x30);           // EFI_CAPSULE_HEADER.HeaderSize (fmp hdr offset)
        BinaryCursor.WriteU32LE(cap, 24, (uint)cap.Length);
        BinaryCursor.WriteU32LE(cap, 0x30, 1);            // FMP Version
        BinaryCursor.WriteU16LE(cap, 0x34, 0);            // EmbeddedDriverCount
        BinaryCursor.WriteU16LE(cap, 0x36, 1);            // PayloadItemCount
        BinaryCursor.WriteU64LE(cap, 0x38, 0x20);         // ItemOffsetList[0] -> image header @0x50
        BinaryCursor.WriteU32LE(cap, 0x50, 1);            // Image header Version 1 (28 B)
        BinaryCursor.WriteU32LE(cap, 0x68, (uint)payload.Length); // UpdateImageSize @ imageHdr + 0x18
        Buffer.BlockCopy(payload, 0, cap, hdrLen, payload.Length);

        var unwrap = CapsuleUnwrapper.Unwrap(cap, "fmp.cap");
        Assert.Equal(WrapperKind.UefiFmpCapsule, unwrap.Container.WrapperKind);
        Assert.Equal(hdrLen, unwrap.Container.PayloadOffset);
        Assert.SequenceEqual<byte>(payload, unwrap.Payload);

        byte[] bigger = new byte[payload.Length + 0x800];
        Buffer.BlockCopy(payload, 0, bigger, 0, payload.Length);
        byte[] outCap = unwrap.Rewrap(bigger);
        Assert.Equal(hdrLen + bigger.Length, outCap.Length);
        Assert.Equal((uint)outCap.Length, BinaryCursor.ReadU32LE(outCap, 24));           // CapsuleImageSize
        Assert.Equal((uint)bigger.Length, BinaryCursor.ReadU32LE(outCap, 0x68));        // UpdateImageSize
        Assert.SequenceEqual<byte>(bigger, outCap.AsSpan(hdrLen, bigger.Length));

        // Round-trip with the same payload is byte-identical.
        Assert.SequenceEqual<byte>(cap, unwrap.Rewrap(unwrap.Payload));
    }
}
