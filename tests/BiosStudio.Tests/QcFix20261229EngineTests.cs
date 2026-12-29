using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-29 UEFI engine-core QC findings:
///  - F1: suppression splice point must follow the complete multi-op condition expression;
///  - F2: double-compressed inner-FV payload rebuild must recompute the inner FV Sum16 header;
///  - F3: FV body relayout must refuse to relocate fixed/XIP/aligned files and VerifyBasic must report it;
///  - F4: REF4 / HII_REF DevicePath parsed for the 22-byte layout;
///  - F5: AMI NVAR GUID-table indices resolve against the enclosing FFS store extent;
///  - F6: FFS header IntegrityCheck excludes the State byte at +23 for 24/28/32-byte headers;
///  - F7: lazy Setup/RootNode/section decode are single-published under concurrency.
/// </summary>
public sealed class QcFix20261229EngineTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly Guid AmiStdDefaultsGuid = new("4599D26F-1A11-49B8-B91F-858745CFF824");
    private static readonly Guid InnerSetupGuid = new("899407D7-99FE-43D8-9A21-79EC328CAC21");
    private static readonly Guid ContainerGuid = new("11111111-2222-3333-4444-555555555555");
    private const int FvHdrLen = 0x48;

    // ---------------------------------------------------------------- fixture builders

    private static byte[] BuildFv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), (ushort)FvHdrLen);
        Array.Clear(fv, 0x34, 4);
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Array.Clear(fv, 0x40, 8);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, FvHdrLen), 0x32);

        int p = FvHdrLen;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = UefiGuids.Align8(p + f.Length);
        }
        return fv;
    }

    private static byte[] BuildGuidedSectionFfs(Guid ffsGuid, byte[] sectionGuidBytes, byte[] payload, byte fileType = 0x0B)
    {
        int totalSec = 4 + 20 + payload.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02; // EFI_SECTION_GUID_DEFINED
        Buffer.BlockCopy(sectionGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01);
        Buffer.BlockCopy(payload, 0, sec, 24, payload.Length);

        int ffsLen = 24 + sec.Length;
        byte[] ffs = new byte[ffsLen];
        ffsGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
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

    private static byte[] LzmaEncode(byte[] plain)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain,
            new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        return enc.Data;
    }

    private static byte[] BuildGuidedLzmaFfs(Guid ffsGuid, byte[] plain, byte fileType = 0x0B) =>
        BuildGuidedSectionFfs(ffsGuid, UefiGuids.LzmaGuidBytes, LzmaEncode(plain), fileType);

    /// <summary>Minimal HII string package + form package blob that HiiScan recognises.</summary>
    private static byte[] BuildHiiPayload()
    {
        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var t in new[] { "Setup", "Main" })
        {
            sm.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(t + "\0");
            sm.Write(u, 0, u.Length);
        }
        sm.WriteByte(0x00); sm.WriteByte(0x00);
        byte[] strPkg = sm.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);

        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code); ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x01, 0x00 });
        Emit(0x02, false, new byte[] { 0x01, 0x00, 0x02, 0x00, 0x00 });
        Emit(0x29, false);
        Emit(0x29, false);
        byte[] body = ops.ToArray();
        byte[] frmPkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(body, 0, frmPkg, 4, body.Length);

        byte[] innerPayload = new byte[strPkg.Length + frmPkg.Length + 64];
        Buffer.BlockCopy(strPkg, 0, innerPayload, 32, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, innerPayload, 32 + strPkg.Length, frmPkg.Length);
        return innerPayload;
    }

    private static void EmitIfrOp(MemoryStream ms, byte code, bool scope, byte[]? data = null)
    {
        int len = 2 + (data?.Length ?? 0);
        ms.WriteByte(code);
        ms.WriteByte((byte)(len | (scope ? 0x80 : 0)));
        if (data != null) ms.Write(data, 0, data.Length);
    }

    // =============================================================================================
    // F1 — multi-op unscoped condition splice start (7-op field-ROM shape)
    // =============================================================================================

    [Fact]
    public void F1_DetermineSuppStart_FollowsWholeConditionExpression_AndSplicedBlobHasNoStrayOps()
    {
        using var ms = new MemoryStream();
        EmitIfrOp(ms, 0x0A, true);                                                     // 0 SuppressIf (scope)
        EmitIfrOp(ms, 0x12, false, new byte[] { 0x01, 0x00, 0x05, 0x00 });             // 1 EqIdVal
        EmitIfrOp(ms, 0x17, false);                                                    // 2 Not
        EmitIfrOp(ms, 0x14, true, new byte[] { 0x01, 0x00, 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x03, 0x00 }); // 3 EqIdValList (scope)
        EmitIfrOp(ms, 0x16, false);                                                    // 4 Or
        EmitIfrOp(ms, 0x12, false, new byte[] { 0x02, 0x00, 0x07, 0x00 });             // 5 EqIdVal
        EmitIfrOp(ms, 0x16, false);                                                    // 6 Or
        EmitIfrOp(ms, 0x29, false);                                                    // 7 End (closes EqIdValList)
        byte[] oneOfData = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(oneOfData.AsSpan(0, 2), 0x0001);      // psid
        BinaryPrimitives.WriteUInt16LittleEndian(oneOfData.AsSpan(2, 2), 0x0002);      // hsid
        BinaryPrimitives.WriteUInt16LittleEndian(oneOfData.AsSpan(4, 2), 0x048A);      // qid
        BinaryPrimitives.WriteUInt16LittleEndian(oneOfData.AsSpan(6, 2), 0x0001);      // vsid
        oneOfData[10] = 0x00; // qflags
        oneOfData[11] = 0x00; // flags
        oneOfData[13] = 0x01; // g1
        EmitIfrOp(ms, 0x05, true, oneOfData);                                          // 8 OneOf (scope)
        EmitIfrOp(ms, 0x29, false);                                                    // 9 End (closes OneOf)
        EmitIfrOp(ms, 0x29, false);                                                    // 10 End (closes SuppressIf)
        byte[] blob = ms.ToArray();

        var ops = IfrOps.ParseOperations(blob, 0, blob.Length);
        foreach (var op in ops) IfrParsers.TryParseFields(blob, op);
        Assert.Equal(11, ops.Count);

        int expectedStart = ops[8].Offset;  // first body op (OneOf)
        int expectedEnd = ops[10].Offset;   // SuppressIf scope-closing End
        Assert.Equal(expectedStart, BrowserModel.DetermineSuppStart(ops, 0),
            "splice start must be the first op after the whole 7-op condition expression");

        var pkg = new FormPackageRec { Offset = 0, Length = blob.Length, Ops = ops, ModuleName = "Synth" };
        var model = BrowserModel.Build(blob, new[] { pkg }, id => $"s{id}");
        Assert.Equal(1, model.Supps.Count);
        var supp = model.Supps[0];
        Assert.Equal(expectedStart, supp.Start);
        Assert.Equal(expectedEnd, supp.End);
        Assert.True(supp.CanSplice);

        supp.Suppressed = false; // simulates SetSuppressionActive(... / unlock)
        var splices = BrowserModel.DeriveSplices(model);
        Assert.Equal(2, splices.Count);
        Assert.Equal(expectedStart, splices[0].Off);
        Assert.SequenceEqual<byte>(new byte[] { 0x29, 0x02 }, splices[0].Next);
        Assert.Equal(expectedEnd, splices[1].Off);
        Assert.SequenceEqual<byte>(new byte[] { 0x29, 0x02 }, splices[1].Prev);

        var (spliced, _) = Splicer.Materialize(blob, splices);
        Assert.Equal(blob.Length, spliced.Length);
        var ops2 = IfrOps.ParseOperations(spliced, 0, spliced.Length);
        int depth = 0;
        foreach (var op in ops2)
        {
            if (op.Code == 0x29 && !op.ScopeStart)
            {
                depth--;
                Assert.True(depth >= 0, $"scope depth underflow at 0x{op.Offset:X}");
                continue;
            }
            if (CondEval.IsExpressionOpcode(op.Code))
                Assert.True(depth > 0, $"stray expression op 0x{op.Code:X2} at statement level (0x{op.Offset:X})");
            if (op.ScopeStart) depth++;
        }
        Assert.Equal(0, depth);
        // The SuppressIf End (inserted at the OneOf offset) must close right before the OneOf body question.
        int idxOneOf = ops2.FindIndex(o => o.Code == 0x05);
        Assert.True(idxOneOf > 0 && ops2[idxOneOf - 1].Code == 0x29 && !ops2[idxOneOf - 1].ScopeStart
                    && ops2[idxOneOf - 1].Offset == expectedStart,
            "SuppressIf must close right before the OneOf question");

        foreach (var op in ops2) IfrParsers.TryParseFields(spliced, op);
        var pkg2 = new FormPackageRec { Offset = 0, Length = spliced.Length, Ops = ops2, ModuleName = "Synth" };
        var model2 = BrowserModel.Build(spliced, new[] { pkg2 }, id => $"s{id}");
        Assert.False(model2.Notes.Any(n => n.Contains("never closed", StringComparison.OrdinalIgnoreCase)),
            "spliced IFR must re-walk with balanced scopes: " + string.Join(" | ", model2.Notes));
    }

    // =============================================================================================
    // F2 — RebuildPayload inner-FV header Sum16
    // =============================================================================================

    [Fact]
    public void F2_RebuildPayload_RecomputesInnerFvHeaderSum16()
    {
        byte[] payload = BuildHiiPayload();
        byte[] setupFf = BuildGuidedLzmaFfs(InnerSetupGuid, payload);
        byte[] innerFv = BuildFv(0x8000, setupFf);
        Assert.True(Checksums.VerifySum16LE(innerFv.AsSpan(0, FvHdrLen)), "fixture inner FV header must start valid");

        byte[] outerFf = BuildGuidedLzmaFfs(ContainerGuid, innerFv);
        byte[] outerFv = BuildFv(0x20000, outerFf);
        int outerSecOff = FvHdrLen + 24;

        var (ivol, _) = FfWalker.WalkInnerFv(innerFv, Codecs);
        Assert.NotNull(ivol);
        Assert.True(ivol!.Files.Count == 1);
        var setupFile = ivol.Files[0];
        var ctx = FfRebuilder.TrySubstitute(innerFv, setupFile, ivol, Codecs);
        Assert.NotNull(ctx);

        byte[] work = (byte[])ctx!.Payload.Clone();
        int sp = work.Length - 40;
        byte[] prev = work.Skip(sp).Take(8).ToArray();
        var evs = new List<SpliceEvent>
        {
            new()
            {
                Off = sp,
                Prev = prev,
                Next = prev.Concat(new byte[24]).ToArray(),
                Desc = "grow inner HII payload",
            },
        };

        var rep = FfRebuilder.RebuildPayload(outerFv, outerSecOff, work, evs, ctx, Codecs);
        var w1 = new FfWalker(rep.Rom, Codecs, eagerDecode: false);
        w1.ScanImage();
        var loc = w1.LocateSection(outerSecOff);
        Assert.NotNull(loc);
        byte[]? dec = w1.EnsureDecoded(loc!.Value.Sec);
        Assert.NotNull(dec);
        int hdrLen = BinaryPrimitives.ReadUInt16LittleEndian(dec!.AsSpan(0x30, 2));
        Assert.True(hdrLen >= 0x38);
        ulong fvLenNew = BinaryPrimitives.ReadUInt64LittleEndian(dec.AsSpan(0x20, 8));
        Assert.True(fvLenNew != 0x8000, "payload growth must change the inner FV length field");
        Assert.Equal((ulong)dec!.Length, fvLenNew);
        Assert.True(Checksums.VerifySum16LE(dec.AsSpan(0, hdrLen)),
            $"inner FV header Sum16 must be valid after RebuildPayload (len=0x{fvLenNew:X})");
        ushort stored = BinaryPrimitives.ReadUInt16LittleEndian(dec.AsSpan(0x32, 2));
        byte[] hdrCopy = dec.AsSpan(0, hdrLen).ToArray();
        ushort expected = Checksums.FixSum16LEInPlace(hdrCopy, 0x32);
        Assert.Equal(expected, stored);
    }

    // =============================================================================================
    // F3 — fixed/XIP relayout guard + VerifyBasic invariance check
    // =============================================================================================

    private static byte[] BuildGrowingFvWithFixedFile(out int secOff, out byte[] plain)
    {
        plain = new byte[256];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(i * 37);
        byte[] target = BuildGuidedLzmaFfs(new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"), plain);
        byte[] fixedBody = new byte[96];
        for (int i = 0; i < fixedBody.Length; i++) fixedBody[i] = (byte)(i ^ 0x5A);
        byte[] fixedB = FfRebuilder.BuildFfsFile(new Guid("12345678-1111-2222-3333-444444444444"), 0x07, fixedBody, 0x10, "FixedB");
        fixedB[19] |= 0x04; // FFS_ATTRIB_FIXED
        FfRebuilder.FileIcFix(fixedB, 24, rule: 2);
        byte[] fv = BuildFv(0x4000, target, fixedB);
        secOff = FvHdrLen + 24;
        return fv;
    }

    [Fact]
    public void F3_Rebuild_RefusesToRelocateFixedFile_WhenCompressedSectionGrows()
    {
        byte[] fv = BuildGrowingFvWithFixedFile(out int secOff, out byte[] plain);
        byte[] work = (byte[])plain.Clone();
        var evs = new List<SpliceEvent>
        {
            new()
            {
                Off = 100,
                Prev = work.Skip(100).Take(4).ToArray(),
                Next = work.Skip(100).Take(4).Concat(new byte[400]).ToArray(),
                Desc = "grow section",
            },
        };
        var ex = Assert.Throws<InvalidOperationException>(() =>
            FfRebuilder.Rebuild(fv, secOff, work, 0, evs, null, Codecs));
        Assert.Contains("relocate fixed/XIP", ex.Message);
        Assert.Contains("cannot grow in place", ex.Message);
    }

    [Fact]
    public void F3_Rebuild_PeimFileIsProtectedInPeiVolume_ButNotInMixedDxeVolume()
    {
        byte[] plain = new byte[256];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(i * 37);
        byte[] target = BuildGuidedLzmaFfs(new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"), plain);
        byte[] peimBody = new byte[96];
        for (int i = 0; i < peimBody.Length; i++) peimBody[i] = (byte)(i ^ 0x5A);
        byte[] peim = FfRebuilder.BuildFfsFile(new Guid("12345678-1111-2222-3333-444444444444"), 0x06, peimBody, 0x10, "Peim");
        int secOff = FvHdrLen + 24;

        byte[] work = (byte[])plain.Clone();
        var evs = new List<SpliceEvent>
        {
            new()
            {
                Off = 100,
                Prev = work.Skip(100).Take(4).ToArray(),
                Next = work.Skip(100).Take(4).Concat(new byte[400]).ToArray(),
                Desc = "grow section",
            },
        };

        // PEI-phase volume (no DXE driver/core present): a PEIM is XIP and must not be relocated.
        byte[] peiFv = BuildFv(0x4000, target, peim);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            FfRebuilder.Rebuild(peiFv, secOff, work, 0, evs, null, Codecs));
        Assert.Contains("relocate fixed/XIP", ex.Message);

        // Mixed DXE volume (contains a DXE driver): a PEIM-typed file is not XIP-dispatched; growth may shift it.
        byte[] driverBody = new byte[64];
        Array.Fill(driverBody, (byte)0x33);
        byte[] driver = FfRebuilder.BuildFfsFile(new Guid("87654321-1111-2222-3333-444444444444"), 0x07, driverBody, 0x10, "Driver");
        byte[] dxeFv = BuildFv(0x4000, target, peim, driver);
        var rep = FfRebuilder.Rebuild(dxeFv, secOff, work, 0, evs, null, Codecs);
        Assert.NotNull(rep.Rom);
        var verify = FfRebuilder.VerifyBasic(dxeFv, rep.Rom, Codecs);
        Assert.True(verify.Checks.All(c => c.Passed),
            "mixed-DXE PEIM shift must not fail verification: " +
            string.Join(" | ", verify.Checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
    }

    [Fact]
    public void F3_VerifyBasic_FlagsRelocatedFixedFile_AndPassesWhenUnchanged()
    {
        byte[] plain = new byte[64];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)i;
        byte[] target = BuildGuidedLzmaFfs(new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"), plain);
        byte[] fixedBody = new byte[64];
        for (int i = 0; i < fixedBody.Length; i++) fixedBody[i] = (byte)(i ^ 0x33);
        byte[] fixedB = FfRebuilder.BuildFfsFile(new Guid("12345678-1111-2222-3333-444444444444"), 0x07, fixedBody, 0x10, "FixedB");
        fixedB[19] |= 0x04;
        FfRebuilder.FileIcFix(fixedB, 24, rule: 2);

        byte[] baseline = BuildFv(0x4000, target, fixedB);
        var vSame = FfRebuilder.VerifyBasic(baseline, baseline, Codecs);
        var sameCheck = vSame.Checks.FirstOrDefault(c => c.Name.Contains("Fixed/XIP File Invariance", StringComparison.Ordinal));
        Assert.NotNull(sameCheck);
        Assert.True(sameCheck!.Passed, sameCheck.Detail);

        byte[] swapped = BuildFv(0x4000, fixedB, target);
        var vMoved = FfRebuilder.VerifyBasic(baseline, swapped, Codecs);
        var movedCheck = vMoved.Checks.FirstOrDefault(c => c.Name.Contains("Fixed/XIP File Invariance", StringComparison.Ordinal));
        Assert.NotNull(movedCheck);
        Assert.False(movedCheck!.Passed, "VerifyBasic must fail when a fixed/XIP file moved");
    }

    // =============================================================================================
    // F4 — REF4 / HII_REF DevicePath at 22-byte entry length
    // =============================================================================================

    [Fact]
    public void F4_Ref4_And_HiiRef_ParseDevicePath_At22ByteEntry()
    {
        // EFI_IFR_REF4: op header 2 + question header 11 + FormId 2 + QuestionId 2 + Guid 16 + DevicePath 2 = 35
        byte[] ref4 = new byte[35];
        ref4[0] = 0x0F; ref4[1] = 35;
        BinaryPrimitives.WriteUInt16LittleEndian(ref4.AsSpan(13, 2), 0x1234); // FormId
        BinaryPrimitives.WriteUInt16LittleEndian(ref4.AsSpan(15, 2), 0x5678); // QuestionId
        for (int k = 0; k < 16; k++) ref4[17 + k] = (byte)(0xA0 + k);
        BinaryPrimitives.WriteUInt16LittleEndian(ref4.AsSpan(33, 2), 0xABCD); // DevicePath
        var ops4 = IfrOps.ParseOperations(ref4, 0, ref4.Length);
        Assert.True(IfrParsers.TryParseFields(ref4, ops4[0]));
        var f4 = ops4[0].F;
        Assert.NotNull(f4);
        Assert.Equal((ushort?)0x1234, f4!.RefFid);
        Assert.Equal((ushort?)0x5678, f4.RefRQid);
        Assert.NotNull(f4.RefFsg);
        Assert.Equal((ushort?)0xABCD, f4.RefDpid);

        // OneOfOption type 0x0C (EFI_HII_REF): 2 op + OptionStringId 2 + flags 1 + type 1 + 22 = 28
        byte[] opt = new byte[28];
        opt[0] = 0x09; opt[1] = 28;
        BinaryPrimitives.WriteUInt16LittleEndian(opt.AsSpan(2, 2), 0x0021);
        opt[5] = 0x0C;
        BinaryPrimitives.WriteUInt16LittleEndian(opt.AsSpan(6, 2), 0x5678); // Qid
        BinaryPrimitives.WriteUInt16LittleEndian(opt.AsSpan(8, 2), 0x1234); // Fid
        for (int k = 0; k < 16; k++) opt[10 + k] = (byte)(0xB0 + k);
        BinaryPrimitives.WriteUInt16LittleEndian(opt.AsSpan(26, 2), 0xABCD); // Dpid
        var opsO = IfrOps.ParseOperations(opt, 0, opt.Length);
        Assert.True(IfrParsers.TryParseFields(opt, opsO[0]));
        var tv = opsO[0].F?.TvValue as HiiFields.HiiRefRec;
        Assert.NotNull(tv);
        Assert.Equal((ushort?)0x5678, tv!.Qid);
        Assert.Equal((ushort?)0x1234, tv.Fid);
        Assert.NotNull(tv.Fsg);
        Assert.Equal((ushort?)0xABCD, tv.Dpid);
    }

    // =============================================================================================
    // F5 — AMI NVAR GUID table resolved against the enclosing FFS file extent
    // =============================================================================================

    [Fact]
    public void F5_NvarGuidTable_ResolvesAgainstEnclosingFfsFileEnd_NotWholeBuffer()
    {
        byte[] name = Encoding.ASCII.GetBytes("StdDefaults\0");
        byte[] data = new byte[8];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(0x11 * (i + 1));
        int entrySize = 10 + 1 + name.Length + data.Length;
        byte[] body = new byte[entrySize + 16];
        Encoding.ASCII.GetBytes("NVAR").CopyTo(body, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), (ushort)entrySize);
        body[6] = 0xFF; body[7] = 0xFF; body[8] = 0xFF;
        body[9] = 0x83; // valid | asciiName | no inline GUID (table index follows)
        body[10] = 0;   // GUID table index 0 -> storeEnd - 16
        Buffer.BlockCopy(name, 0, body, 11, name.Length);
        Buffer.BlockCopy(data, 0, body, 11 + name.Length, data.Length);
        AmiStdDefaultsGuid.TryWriteBytes(body.AsSpan(entrySize, 16));

        byte[] ffs = FfRebuilder.BuildFfsFile(new Guid("77D3DC50-D42B-4916-AC80-8F469035D150"), 0x01, body);
        byte[] fv = BuildFv(0x4000, ffs);

        // Append garbage after the FV so "whole buffer end - 16" holds a different GUID.
        byte[] rom = new byte[fv.Length + 0x40];
        Buffer.BlockCopy(fv, 0, rom, 0, fv.Length);
        Array.Fill(rom, (byte)0x11, fv.Length, 0x40);

        var walker = new FfWalker(rom, Codecs, eagerDecode: false);
        walker.ScanImage();

        foreach (var w in new[] { walker, null })
        {
            var recs = NvramDefaultsStore.ScanRom(rom, w);
            var rec = recs.FirstOrDefault(r => r.StoreKind == "AMI-NVAR" && r.Name == "StdDefaults");
            Assert.NotNull(rec);
            Assert.Equal(AmiStdDefaultsGuid, rec!.VariableGuid);
            Assert.Equal(data.Length, rec.DataLength);
            Assert.SequenceEqual<byte>(data, rec.OriginalData);
        }
    }

    // =============================================================================================
    // F6 — FFS header IntegrityCheck State byte at fixed +23 for 24/28/32-byte headers
    // =============================================================================================

    private static byte[] BuildHeader(int hdrSize, byte state, byte attr = 0x01)
    {
        byte[] h = new byte[hdrSize];
        new Guid("12345678-1111-2222-3333-444444444444").TryWriteBytes(h.AsSpan(0, 16));
        h[17] = 0xAA; // Checksum.Data (not covered by the header checksum)
        h[18] = 0x07; // FREEFORM
        h[19] = attr;
        h[20] = 0x40; h[21] = 0x00; h[22] = 0x00;
        h[23] = state; // State at fixed +23 for every header shape
        if (hdrSize >= 28)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24, 4), 0x2000); // ExtendedSize low
            if (hdrSize == 32) BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28, 4), 0);
        }
        long sum = 0;
        for (int i = 0; i < hdrSize; i++)
        {
            if (i == 16 || i == 17 || i == 23) continue;
            sum += h[i];
        }
        h[16] = (byte)(-sum & 0xFF);
        return h;
    }

    [Fact]
    public void F6_FileIc_ExcludesStateAtOffset23_For24_28_And32ByteHeaders()
    {
        foreach (int hdrSize in new[] { 28, 32 })
        {
            byte[] h = BuildHeader(hdrSize, 0xF8);
            Assert.Equal(2, FfRebuilder.FileIcRule(h, hdrSize));
            byte ic = h[16];
            FfRebuilder.FileIcFix(h, hdrSize, 2);
            Assert.Equal(ic, h[16]);
            Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(h, 0, hdrSize), $"hdrSize {hdrSize} must verify");
            // Flipping any covered byte must invalidate the checksum (old rule skipped hdrSize-1, not 23).
            h[hdrSize - 1] ^= 0x01;
            Assert.False(UefiWriteGuard.VerifyFfsHeaderChecksum(h, 0, hdrSize));
        }

        // 32-byte spec-valid header must no longer be rejected by FileIcRule (old rule returned -1).
        byte[] h32 = BuildHeader(32, 0x07);
        Assert.Equal(2, FfRebuilder.FileIcRule(h32, 32));
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(h32, 0, 32));

        // Tolerant 24-byte convention that includes State still detected as rule 1.
        byte[] h24 = new byte[24];
        new Guid("12345678-1111-2222-3333-444444444444").TryWriteBytes(h24.AsSpan(0, 16));
        h24[17] = 0xAA; h24[18] = 0x07; h24[19] = 0x00; h24[20] = 0x40; h24[23] = 0xF8;
        long s = 0;
        for (int i = 0; i < 24; i++) { if (i == 16 || i == 17) continue; s += h24[i]; }
        h24[16] = (byte)(-s & 0xFF);
        Assert.Equal(1, FfRebuilder.FileIcRule(h24, 24));
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(h24, 0, 24));
    }

    [Fact]
    public void F6_ApplyPolarityAndChecksum_WritesSpecHeaderChecksum_ForLargeHeaders()
    {
        byte[] f32 = new byte[64];
        byte[] h32 = BuildHeader(32, 0xF8);
        Buffer.BlockCopy(h32, 0, f32, 0, 32);
        for (int i = 32; i < f32.Length; i++) f32[i] = (byte)(0x10 + i);

        byte[] out32 = DxeFfsInjector.ApplyPolarityAndChecksum(f32, 0x00);
        Assert.Equal((byte)0x07, out32[23]);
        Assert.Equal(2, FfRebuilder.FileIcRule(out32, 32));
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(out32, 0, 32));

        // 28-byte FFSv2 large header followed by section bytes (bytes 28..31 non-zero) must be treated as 28.
        byte[] f28 = new byte[64];
        byte[] h28 = BuildHeader(28, 0xF8);
        Buffer.BlockCopy(h28, 0, f28, 0, 28);
        f28[28] = 0x20; f28[29] = 0x00; f28[30] = 0x00; f28[31] = 0x02;
        for (int i = 32; i < f28.Length; i++) f28[i] = (byte)(0x20 + i);
        byte[] out28 = DxeFfsInjector.ApplyPolarityAndChecksum(f28, 0xFF);
        Assert.Equal((byte)0xF8, out28[23]);
        Assert.Equal(2, FfRebuilder.FileIcRule(out28, 28));
        Assert.True(UefiWriteGuard.VerifyFfsHeaderChecksum(out28, 0, 28));
    }

    // =============================================================================================
    // F7 — lazy init races: Lazy<T> for Setup / RootNode, lock for section decode
    // =============================================================================================

    [Fact]
    public void F7_UefiFirmwareImage_SetupAndRootNode_AreSinglePublishedUnderConcurrency()
    {
        byte[] hii = BuildHiiPayload();
        byte[] rom = new byte[0x2000];
        Array.Fill(rom, (byte)0xFF);
        Buffer.BlockCopy(hii, 0, rom, 0x100, hii.Length);
        var img = new UefiFirmwareImage(rom, "hii-synth.rom", FirmwareFamily.UefiGeneric,
            new ContainerInfo { PayloadOffset = 0, PayloadLength = rom.Length }, Codecs);

        const int workers = 8;
        using var gate = new ManualResetEventSlim(false);
        var setups = new UefiSetupModel?[workers];
        var trees = new FirmwareNode?[workers];
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(() =>
            {
                gate.Wait();
                setups[idx] = img.UefiSetup;
                trees[idx] = img.RootNode;
                _ = img.Setup;
            });
        }
        gate.Set();
        Task.WaitAll(tasks);

        Assert.NotNull(setups[0]);
        Assert.NotNull(trees[0]);
        for (int i = 1; i < workers; i++)
        {
            Assert.True(ReferenceEquals(setups[0], setups[i]), "concurrent UefiSetup callers must observe one instance");
            Assert.True(ReferenceEquals(trees[0], trees[i]), "concurrent RootNode callers must observe one tree");
        }
    }

    [Fact]
    public void F7_FfWalker_EnsureDecoded_SingleDecodeUnderConcurrency()
    {
        byte[] plain = new byte[512];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(i * 13);
        byte[] ffs = BuildGuidedLzmaFfs(new Guid("BBBBBBBB-CCCC-DDDD-EEEE-FFFFFFFFFFFF"), plain);
        byte[] fv = BuildFv(0x4000, ffs);
        var walker = new FfWalker(fv, Codecs, eagerDecode: false);
        walker.ScanImage();
        Assert.True(walker.Vols.Count == 1 && walker.Vols[0].Files.Count == 1);
        var sec = walker.Vols[0].Files[0].Sections[0];

        const int workers = 8;
        using var gate = new ManualResetEventSlim(false);
        var results = new byte[]?[workers];
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(() =>
            {
                gate.Wait();
                results[idx] = walker.EnsureDecoded(sec);
            });
        }
        gate.Set();
        Task.WaitAll(tasks);

        Assert.NotNull(results[0]);
        for (int i = 1; i < workers; i++)
            Assert.True(ReferenceEquals(results[0], results[i]), "concurrent EnsureDecoded callers must observe one decoded buffer");
        Assert.True(ReferenceEquals(results[0], sec.Decoded));
    }
}
