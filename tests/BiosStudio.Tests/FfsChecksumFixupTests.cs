using System.Buffers.Binary;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.Tests;

/// <summary>
/// FFS / inner-FV checksum fix-up for <b>in-place</b> payload edits (no splice, no size change): a FREEFORM FFS
/// carrying <c>EFI_FFS_ATTRIB_CHECKSUM</c> whose payload is rewritten by a raw default write, and an inner-FV
/// PE32 file inside a GUID-defined LZMA section whose payload is rewritten by a section-blob write. Both must
/// leave the post-write checksum audit passing; the splice-driven and trailer-excluded conventions must keep
/// working, and a file without the attribute must keep its 0xAA data-valid byte.
/// </summary>
public sealed class FfsChecksumFixupTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly Guid FreeformGuid = new("AF516361-B4C5-436E-A7E3-A149A31B1461");
    private static readonly Guid InnerSetupGuid = new("899407D7-99FE-43D8-9A21-79EC328CAC21");
    private static readonly Guid InnerOtherGuid = new("11112222-3333-4444-5555-666677778888");
    private static readonly Guid ContainerGuid = new("22222222-3333-4444-5555-666666666666");
    private const int FvHdrLen = 0x48;
    private const int InnerFvPrefix = 0x10;

    // ---------------------------------------------------------------- fixture builders

    private static byte[] BuildFv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu); // ERASE_POLARITY
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), (ushort)FvHdrLen);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0);
        fv[0x37] = 0x02; // Revision 2
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x40, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x44, 4), 0);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, FvHdrLen), 0x32);

        int p = FvHdrLen;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = FvHdrLen + UefiGuids.Align8((p + f.Length) - FvHdrLen);
        }
        return fv;
    }

    /// <summary>Bare FV with one FREEFORM FFS file (optional attributed data checksum) holding a 0x19 RAW section.</summary>
    private static byte[] BuildFreeformRom(int payloadLen, bool useDataChecksum, out int fileOff, out int bodyOff, out int fileSize)
    {
        byte[] payload = new byte[payloadLen];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0x11 + (i * 7));
        byte[] ffs = FfRebuilder.BuildFfsFile(FreeformGuid, 0x02, payload, 0x19, uiName: null, depex: null,
            useDataChecksum: useDataChecksum);
        fileOff = FvHdrLen;
        bodyOff = fileOff + 24;
        fileSize = ffs.Length;
        return BuildFv(0x4000, ffs);
    }

    /// <summary>GUID-defined section (20-byte guided header, DataOffset 24) inside an FV_IMAGE FFS file.</summary>
    private static byte[] BuildGuidedSectionFfs(Guid ffsGuid, byte[] sectionGuidBytes, byte[] payload)
    {
        int totalSec = 4 + 20 + payload.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02; // EFI_SECTION_GUID_DEFINED
        Buffer.BlockCopy(sectionGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);   // DataOffset
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01); // ProcessingRequired
        Buffer.BlockCopy(payload, 0, sec, 24, payload.Length);

        int ffsLen = 24 + sec.Length;
        byte[] ffs = new byte[ffsLen];
        ffsGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = 0x0B; // FV_IMAGE
        ffs[19] = 0x00;
        ffs[20] = (byte)(ffsLen & 0xFF);
        ffs[21] = (byte)((ffsLen >> 8) & 0xFF);
        ffs[22] = (byte)((ffsLen >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, ffs, 24, sec.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    /// <summary>
    /// Outer FV -> FV_IMAGE FFS -> GUID-defined LZMA section -> 0x10-prefixed inner FV holding the two given
    /// files (first at <paramref name="innerFileOff"/> inside the decoded blob).
    /// </summary>
    private static byte[] BuildCompressedInnerFvRom(byte[] innerFv, out int secOff, out byte[] decodedBlob, out int innerFileOff)
    {
        byte[] blob = new byte[InnerFvPrefix + innerFv.Length];
        blob[0] = (byte)(blob.Length & 0xFF);
        blob[1] = (byte)((blob.Length >> 8) & 0xFF);
        blob[2] = (byte)((blob.Length >> 16) & 0xFF);
        blob[3] = 0x17; // section header prefix used by inner firmware volumes
        Buffer.BlockCopy(innerFv, 0, blob, InnerFvPrefix, innerFv.Length);

        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(blob,
            new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        byte[] ffs = BuildGuidedSectionFfs(ContainerGuid, UefiGuids.LzmaGuidBytes, enc.Data);
        byte[] rom = BuildFv(0x6000, ffs);
        secOff = FvHdrLen + 24;
        decodedBlob = blob;
        innerFileOff = InnerFvPrefix + FvHdrLen;
        return rom;
    }

    private static UefiFirmwareImage LoadUefi(byte[] rom)
    {
        var container = FirmwareDetector.Detect(rom).Container;
        return (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "ffsck_test.rom", container, Codecs);
    }

    private static void AssertAllChecksPassed(List<BiosStudio.Core.Safety.WriteCheck> checks, string context)
    {
        Assert.True(checks.All(c => c.Passed), context + ": " +
            string.Join(" | ", checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
    }

    // ---------------------------------------------------------------- top-level FREEFORM (raw write path)

    [Fact]
    public void RawWrite_FreeformFfsWithAttribChecksum_RecomputesDataChecksum_AndAuditPasses()
    {
        byte[] rom = BuildFreeformRom(256, useDataChecksum: true, out int fileOff, out int bodyOff, out int fileSize);
        int bodyLen = fileSize - 24;
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(rom, fileOff, 24, fileSize, 0x40, out _));

        int editOff = bodyOff + 4 + 40; // inside the 0x19 RAW section payload
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.UpdateSetupDefaults,
            TargetSectionOffset = -1,
            Offset = editOff,
            PreviousBytes = new[] { rom[editOff] },
            NewBytes = new[] { (byte)(rom[editOff] ^ 0x5A) },
            Description = "NVRAM default record write",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;
        Assert.Equal(rom.Length, output.Length);
        Assert.Equal((byte)(rom[editOff] ^ 0x5A), output[editOff]);

        // The attributed data checksum byte was recomputed on the final body (rule 0 = whole body).
        Assert.NotEqual(rom[fileOff + 0x11], output[fileOff + 0x11]);
        Assert.Equal(FfRebuilder.Cksum8(output, bodyOff, bodyLen), output[fileOff + 0x11]);
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(output, fileOff, 24, fileSize, 0x40, out string detail), detail);

        AssertAllChecksPassed(UefiWriteGuard.ChecksumChecks(rom, output, Codecs), "post-write checksum audit");

        // The derived byte is recorded in the plan so the intended-range map covers it (no stray change).
        Assert.True(plan.Operations.Any(o => o.Offset == fileOff + 0x11 && o.NewBytes.Length == 1 && o.NewBytes[0] == output[fileOff + 0x11]),
            "derived data-checksum byte must be recorded in the plan");
        var img = LoadUefi(rom);
        var report = UefiWriteGuard.VerifyWrite(img, plan, output);
        Assert.True(report.Success, report.RenderText());
        Assert.Equal(0, report.StrayChanges.Count);
    }

    [Fact]
    public void RawWrite_FreeformFfsTrailerExcludedRule_KeepsFactoryRule()
    {
        byte[] rom = BuildFreeformRom(256, useDataChecksum: true, out int fileOff, out int bodyOff, out int fileSize);
        int bodyLen = fileSize - 24;
        var probe = new FfWalker(rom, Codecs, eagerDecode: false);
        Assert.True(probe.ValidateFv(0), $"validate: hdr={Convert.ToHexString(rom, 0x20, 0x30)}");
        var probeExtra = probe.ScanImage();
        Assert.True(probe.Vols.Count > 0, $"probeExtra={probeExtra.Count} vols={probe.Vols.Count}");

        // Factory convention: data checksum over the body minus its trailing 2-byte trailer (rule 1).
        rom[fileOff + 0x11] = FfRebuilder.Cksum8(rom, bodyOff, bodyLen - 2);
        Assert.NotEqual(FfRebuilder.Cksum8(rom, bodyOff, bodyLen), rom[fileOff + 0x11]);
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(rom, fileOff, 24, fileSize, 0x40, out _));

        int editOff = bodyOff + 4 + 64;
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = -1,
            Offset = editOff,
            PreviousBytes = new[] { rom[editOff] },
            NewBytes = new[] { (byte)(rom[editOff] ^ 0x33) },
            Description = "raw default write",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;

        Assert.Equal(FfRebuilder.Cksum8(output, bodyOff, bodyLen - 2), output[fileOff + 0x11]);
        Assert.NotEqual(FfRebuilder.Cksum8(output, bodyOff, bodyLen), output[fileOff + 0x11]);
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(output, fileOff, 24, fileSize, 0x40, out string detail), detail);
        AssertAllChecksPassed(UefiWriteGuard.ChecksumChecks(rom, output, Codecs), "post-write checksum audit");
    }

    [Fact]
    public void RawWrite_FreeformFfsWithoutChecksumAttribute_LeavesDataValidByte()
    {
        byte[] rom = BuildFreeformRom(256, useDataChecksum: false, out int fileOff, out int bodyOff, out int fileSize);
        Assert.Equal((byte)0xAA, rom[fileOff + 0x11]);

        int editOff = bodyOff + 4 + 24;
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.UpdateSetupDefaults,
            TargetSectionOffset = -1,
            Offset = editOff,
            PreviousBytes = new[] { rom[editOff] },
            NewBytes = new[] { (byte)(rom[editOff] ^ 0x11) },
            Description = "NVRAM default record write (no checksum attribute)",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;

        Assert.Equal((byte)0xAA, output[fileOff + 0x11]);
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(output, fileOff, 24, fileSize, 0x00, out string detail), detail);
        AssertAllChecksPassed(UefiWriteGuard.ChecksumChecks(rom, output, Codecs), "post-write checksum audit");
    }

    [Fact]
    public void RawWrite_HeaderByteEdit_RecomputesHeaderIntegrityCheck()
    {
        byte[] rom = BuildFreeformRom(128, useDataChecksum: true, out int fileOff, out int bodyOff, out int fileSize);
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(rom, fileOff, 24));

        int hdrByte = fileOff + 0x03; // GUID byte: covered by the header IntegrityCheck, not by the data checksum
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = -1,
            Offset = hdrByte,
            PreviousBytes = new[] { rom[hdrByte] },
            NewBytes = new[] { (byte)(rom[hdrByte] ^ 0x44) },
            Description = "FFS header byte edit",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;

        Assert.NotEqual(rom[fileOff + 0x10], output[fileOff + 0x10]);
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(output, fileOff, 24));
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(output, fileOff, 24, fileSize, 0x40, out string detail), detail);
        AssertAllChecksPassed(UefiWriteGuard.ChecksumChecks(rom, output, Codecs), "post-write checksum audit");
        Assert.True(plan.Operations.Any(o => o.Offset == fileOff + 0x10), "derived header-checksum byte must be recorded in the plan");
    }

    // ---------------------------------------------------------------- inner FV inside a compressed section

    [Fact]
    public void SectionBlobEdit_InnerFvFfsWithAttribChecksum_RecomputesDataChecksum_AndAuditPasses()
    {
        byte[] payload = new byte[512];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 3 + 1);
        byte[] setup = FfRebuilder.BuildFfsFile(InnerSetupGuid, 0x07, payload, 0x10, uiName: null, depex: null, useDataChecksum: true);
        byte[] other = FfRebuilder.BuildFfsFile(InnerOtherGuid, 0x07, new byte[128], 0x10);
        byte[] innerFv = BuildFv(0x4000, setup, other);
        byte[] rom = BuildCompressedInnerFvRom(innerFv, out int secOff, out byte[] blob, out int innerFileOff);

        int bodyLen = setup.Length - 24;
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(blob, innerFileOff, 24, setup.Length, 0x40, out _));

        int editOff = innerFileOff + 24 + 4 + 0x40; // in-place default byte inside the inner PE32 section
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = secOff,
            Offset = editOff,
            PreviousBytes = new[] { blob[editOff] },
            NewBytes = new[] { (byte)(blob[editOff] ^ 0x7F) },
            Description = "Setup IFR default edit",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;
        Assert.Equal(rom.Length, output.Length);

        var w = new FfWalker(output, Codecs);
        w.ScanImage();
        var loc = w.LocateSection(secOff);
        Assert.NotNull(loc);
        byte[]? dec = w.EnsureDecoded(loc!.Value.Sec);
        Assert.NotNull(dec);
        Assert.Equal((byte)(blob[editOff] ^ 0x7F), dec![editOff]);

        // Same-size inner edit: the file kept its size, so the attributed data checksum must have been recomputed.
        Assert.NotEqual(blob[innerFileOff + 0x11], dec[innerFileOff + 0x11]);
        Assert.Equal(FfRebuilder.Cksum8(dec, innerFileOff + 24, bodyLen), dec[innerFileOff + 0x11]);
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(dec, innerFileOff, 24, setup.Length, 0x40, out string detail), detail);

        var checks = UefiWriteGuard.ChecksumChecks(rom, output, Codecs);
        AssertAllChecksPassed(checks, "post-write checksum audit");
        Assert.True(checks.Any(c => c.Name.StartsWith("Inner-FV FFS checksums", StringComparison.Ordinal) && c.Passed),
            "the inner-FV checksum check must have run and passed");
    }

    [Fact]
    public void SpliceEdit_InnerFvFfs_RecomputesDataChecksum_AndInnerFvHeaderSum16()
    {
        byte[] payload = new byte[512];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 5 + 3);
        byte[] setup = FfRebuilder.BuildFfsFile(InnerSetupGuid, 0x07, payload, 0x10, uiName: null, depex: null, useDataChecksum: true);
        byte[] other = FfRebuilder.BuildFfsFile(InnerOtherGuid, 0x07, new byte[128], 0x10);
        byte[] innerFv = BuildFv(0x4000, setup, other);
        byte[] rom = BuildCompressedInnerFvRom(innerFv, out int secOff, out byte[] blob, out int innerFileOff);

        int spOff = innerFileOff + 24 + 4 + 0x80;
        byte[] prev = blob.AsSpan(spOff, 4).ToArray();
        byte[] next = { prev[0], prev[1], 0xAA, 0xBB, prev[2], prev[3] }; // +2 bytes, size-changing splice
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.SpliceRegion,
            TargetSectionOffset = secOff,
            Offset = spOff,
            PreviousBytes = prev,
            NewBytes = next,
            Description = "inner Setup IFR splice",
            Sequence = 1,
        });

        var build = FfRebuilder.ApplyPlan(rom, plan, Codecs);
        Assert.True(build.Success, build.Error ?? "");
        byte[] output = build.OutputBytes;

        var w = new FfWalker(output, Codecs);
        w.ScanImage();
        var loc = w.LocateSection(secOff);
        Assert.NotNull(loc);
        byte[]? dec = w.EnsureDecoded(loc!.Value.Sec);
        Assert.NotNull(dec);

        var (ivol, ivOff) = FfWalker.WalkInnerFv(dec!, Codecs);
        Assert.NotNull(ivol);
        Assert.Equal((ulong)(innerFv.Length + 2), (ulong)ivol!.FvLen);

        // Inner FV base header: FvLen was patched, so its Sum16 checksum must have been recomputed too.
        Assert.True(Checksums.VerifySum16LE(dec!.AsSpan(ivOff, FvHdrLen)), "inner FV header Sum16 must stay zero after the FvLen edit");

        var sf = ivol.Files.FirstOrDefault(f => f.ParsedGuid == InnerSetupGuid);
        Assert.NotNull(sf);
        Assert.Equal((uint)(setup.Length + 2), sf!.Size);
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(dec!, sf.Off, 24), "header IntegrityCheck after the inner file size edit");
        Assert.True(UefiWriteGuard.VerifyFfsDataChecksum(dec!, sf.Off, 24, (int)sf.Size, 0x40, out string detail), detail);

        AssertAllChecksPassed(UefiWriteGuard.ChecksumChecks(rom, output, Codecs), "post-write checksum audit");
    }
}
