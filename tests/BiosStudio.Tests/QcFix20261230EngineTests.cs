using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-30 UEFI engine-core QC findings:
///  - E1: UefiSetupModel blob state is safe under concurrency — snapshots and BuildPatchPlan never see a torn blob;
///  - E2: raw/typed edits and splices beyond the writable Setup section payload (merged read-only sibling HII
///        modules) are rejected instead of accepted, planned, clipped and applied as a byte-identical no-op;
///  - E3: ApplySetupBlobRawEdit and BlobDoc.Apply bounds checks cannot overflow int (return false, never throw).
/// </summary>
public sealed class QcFix20261230EngineTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly Guid FormSetA = new("7B59104A-C00D-4158-87FF-F04D6396A915");
    private static readonly Guid FormSetB = new("11112222-3333-4444-5555-666677778888");
    private static readonly Guid SiblingSetupGuid = new("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666");

    // ---- synthetic builders ---------------------------------------------------------------------

    private static byte[] Sec(byte type, byte[] payload)
    {
        int total = 4 + payload.Length;
        byte[] sec = new byte[total];
        sec[0] = (byte)(total & 0xFF); sec[1] = (byte)((total >> 8) & 0xFF); sec[2] = (byte)((total >> 16) & 0xFF);
        sec[3] = type;
        Buffer.BlockCopy(payload, 0, sec, 4, payload.Length);
        return sec;
    }

    private static byte[] StrPkg(string lang, string[] strings)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]);
        foreach (var s in strings)
        {
            ms.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            ms.Write(u, 0, u.Length);
        }
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        byte[] pkg = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x04u << 24) | (uint)pkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(8, 4), 0x34);
        Buffer.BlockCopy(Encoding.ASCII.GetBytes(lang.PadRight(5)[..5]), 0, pkg, 46, 5);
        return pkg;
    }

    /// <summary>Form package: FormSet -> Form -> SuppressIf(True) OneOf with two options + ends.</summary>
    private static byte[] FormPkg(Guid formSetGuid, ushort formId, ushort titleId, ushort psid, ushort hsid, ushort qid, ushort varOff)
    {
        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            ops.WriteByte(code);
            ops.WriteByte((byte)((2 + (data?.Length ?? 0)) | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        var fsData = new byte[20];
        formSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 1);
        Emit(0x0E, true, fsData);

        byte[] vsName = Encoding.ASCII.GetBytes("CpuSetup\0");
        byte[] vsData = new byte[20 + vsName.Length];
        new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), 0x0080);
        Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
        Emit(0x24, false, vsData);

        Emit(0x01, true, new byte[] { (byte)(formId & 0xFF), (byte)(formId >> 8), (byte)(titleId & 0xFF), (byte)(titleId >> 8) });
        Emit(0x0A, true);
        Emit(0x46, false);

        var one = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(0, 2), psid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(2, 2), hsid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(4, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(8, 2), varOff);
        one[13] = 0x01;
        Emit(0x05, true, one);
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x01 });
        Emit(0x29, false);
        Emit(0x29, false);
        Emit(0x29, false);
        Emit(0x29, false);

        byte[] body = ops.ToArray();
        byte[] pkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
        Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
        return pkg;
    }

    private static readonly string[] MainStrings =
        { "Main FormSet", "Advanced", "Demo Option", "Demo help", "Disabled", "Enabled" };

    private static readonly string[] SiblingStrings =
        { "Sibling FormSet", "Sibling Form", "Sibling Option", "Sibling help", "Off", "On" };

    /// <summary>PE32-like blob (MZ + HII string/form packages + 0x90 padding).</summary>
    private static byte[] HiiPe(Guid formSetGuid, string[] strings, ushort formId, ushort psid, ushort hsid, ushort qid, int pad)
    {
        byte[] strPkg = StrPkg("en-US", strings);
        byte[] frmPkg = FormPkg(formSetGuid, formId, 2, psid, hsid, qid, 0x3E);
        byte[] pe = new byte[16 + strPkg.Length + frmPkg.Length + pad];
        Array.Fill(pe, (byte)0x90);
        pe[0] = 0x4D; pe[1] = 0x5A;
        Buffer.BlockCopy(strPkg, 0, pe, 16, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, pe, 16 + strPkg.Length, frmPkg.Length);
        return pe;
    }

    private static byte[] SetupBlob(int pad) => Sec(0x10, HiiPe(FormSetA, MainStrings, 0x2710, 3, 4, 0x0010, pad));

    private static UefiSetupModel BuildSmallModel(int pad = 64)
    {
        byte[] blob = SetupBlob(pad);
        var spkgs = HiiScan.ScanStrings(blob);
        var fpkgs = HiiScan.ScanForms(blob);
        Assert.True(spkgs.Count > 0 && fpkgs.Count > 0, "synthetic blob must carry a string + form package");
        return new UefiSetupModel(FirmwareFamily.UefiAmiAptio, "synthetic qcfix", blob, -1, 0, null, spkgs, fpkgs);
    }

    private static byte[] LzmaFramed(byte[] plain)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        return enc.Data;
    }

    private static byte[] GuidedLzmaSection(byte[] plain)
    {
        byte[] framed = LzmaFramed(plain);
        byte[] payload = new byte[20 + framed.Length];
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, payload, 0, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(18, 2), 0x01);
        Buffer.BlockCopy(framed, 0, payload, 20, framed.Length);
        return Sec(0x02, payload);
    }

    private static byte[] Ffs(Guid guid, byte fileType, byte[] sectionStream)
    {
        int len = 24 + sectionStream.Length;
        byte[] ffs = new byte[len];
        guid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
        ffs[19] = 0x00;
        ffs[20] = (byte)(len & 0xFF); ffs[21] = (byte)((len >> 8) & 0xFF); ffs[22] = (byte)((len >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sectionStream, 0, ffs, 24, sectionStream.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    private static byte[] Fv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        int p = 0x48;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static UefiFirmwareImage Load(byte[] rom)
    {
        var img = new UefiFirmwareEngine().Load(rom, "synthetic.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        return (UefiFirmwareImage)img;
    }

    // ---- E3: bounds / overflow guards -----------------------------------------------------------

    [Fact]
    public void QcFix20261230EngineBlobDocApply_IntOverflowAndBounds_ReturnFalse()
    {
        var bd = new BlobDoc(new byte[64], "t", -1, -1);
        // These all wrap int when written as (offset + len) > length; they must return false, never throw.
        Assert.False(bd.Apply(int.MaxValue, new byte[1], "ovf-max"));
        Assert.False(bd.Apply(int.MaxValue - 1, new byte[4], "ovf-max-1"));
        Assert.False(bd.Apply(int.MaxValue, new byte[64], "ovf-max-len"));
        Assert.False(bd.Apply(64, new byte[1], "at-len"));
        Assert.False(bd.Apply(-1, new byte[1], "neg"));
        Assert.False(bd.Apply(60, new byte[8], "tail-overflow"));
        Assert.False(bd.Apply(0, new byte[65], "len-over"));
        Assert.False(bd.Apply(0, Array.Empty<byte>(), "empty"));
        Assert.False(bd.IsDirty);
        Assert.Equal(0, bd.Edits.Count);

        // valid edit still applies and undoes
        Assert.True(bd.Apply(63, new byte[] { 0xAB }, "ok"));
        Assert.Equal((byte)0xAB, bd.Work[63]);
        Assert.True(bd.Undo());
        Assert.Equal((byte)0x00, bd.Work[63]);
        Assert.False(bd.IsDirty);
    }

    [Fact]
    public void QcFix20261230EngineRawEdit_BoundsAndIntOverflow_ReturnFalse()
    {
        var m = BuildSmallModel();
        int len = m.GetSetupBlobSnapshot().Length;
        Assert.Equal(len, m.GetSetupBlobWritableLength());
        Assert.Equal(len, m.SetupBlobWritableLength);

        // invalid shapes return false without throwing
        Assert.False(m.ApplySetupBlobRawEdit(-1, new byte[1], "neg"));
        Assert.False(m.ApplySetupBlobRawEdit(len, new byte[1], "at-len"));
        Assert.False(m.ApplySetupBlobRawEdit(0, new byte[len + 1], "len+1"));
        Assert.False(m.ApplySetupBlobRawEdit(len - 1, new byte[2], "tail-cross"));
        Assert.False(m.ApplySetupBlobRawEdit(0, Array.Empty<byte>(), "empty"));
        Assert.False(m.ApplySetupBlobRawEdit(0, null!, "null"));
        // int-overflow shapes (used to throw ArgumentOutOfRangeException)
        Assert.False(m.ApplySetupBlobRawEdit(int.MaxValue - 1, new byte[4], "ovf-max-1"));
        Assert.False(m.ApplySetupBlobRawEdit(int.MaxValue, new byte[1], "ovf-max"));
        Assert.Equal(0, m.PendingEdits.Count);
        Assert.True(m.BuildPatchPlan().IsEmpty, "no rejected edit may produce a plan op");
    }

    [Fact]
    public void QcFix20261230EngineRawEdit_Contract_IdempotenceUndoSnapshot()
    {
        var m = BuildSmallModel();
        byte[] orig = m.GetSetupBlobSnapshot();

        Assert.True(m.ApplySetupBlobRawEdit(6, new byte[] { 0xAA }, "edit1"));
        Assert.False(m.ApplySetupBlobRawEdit(6, new byte[] { 0xAA }, "edit-same"), "identical bytes must be a no-op");
        Assert.Equal(1, m.PendingEdits.Count);

        byte[] snap = m.GetSetupBlobSnapshot();
        snap[6] = 0x55;
        Assert.Equal((byte)0xAA, m.GetSetupBlobSnapshot()[6], "snapshot must be an independent clone");

        var plan = m.BuildPatchPlan();
        var op = plan.Operations.Single(o => o.Kind == PatchOperationKind.OverwriteBytes);
        Assert.Equal(orig.Length, op.NewBytes.Length);
        Assert.Equal((byte)0xAA, op.NewBytes[6]);
        Assert.Equal(orig[6], op.PreviousBytes[6]); // PreviousBytes is the unedited original

        Assert.True(m.UndoLastEdit());
        Assert.True(m.GetSetupBlobSnapshot().AsSpan().SequenceEqual(orig));
        Assert.Equal(0, m.PendingEdits.Count);
        Assert.True(m.BuildPatchPlan().IsEmpty);

        Assert.True(m.ApplySetupBlobRawEdit(6, new byte[] { 0x11 }, "c1"));
        Assert.True(m.ApplySetupBlobRawEdit(7, new byte[] { 0x22 }, "c2"));
        m.ClearPendingEdits();
        Assert.True(m.GetSetupBlobSnapshot().AsSpan().SequenceEqual(orig));
        Assert.Equal(0, m.PendingEdits.Count);
    }

    // ---- E1: concurrency ------------------------------------------------------------------------

    [Fact]
    public void QcFix20261230EngineBlobDoc_PublishesNewWorkArray_OldReferenceStaysUniform()
    {
        const int regionLen = 4096;
        byte[] orig = new byte[regionLen * 2];
        var doc = new BlobDoc(orig, "cow");
        var a = new byte[regionLen]; Array.Fill(a, (byte)0xAA);
        var b = new byte[regionLen]; Array.Fill(b, (byte)0x55);

        Assert.True(doc.Apply(0, a, "init"));
        byte[] published = doc.Work;
        Assert.False(ReferenceEquals(published, orig), "first Apply must publish a clone");

        byte cur = 0xAA;
        for (int i = 0; i < 20; i++)
        {
            byte nextByte = cur == 0xAA ? (byte)0x55 : (byte)0xAA;
            byte[] next = nextByte == 0x55 ? b : a;
            Assert.True(doc.Apply(0, next, "bulk" + i), $"Apply #{i}");
            // the previously published array must never be mutated in place (no torn readers)
            for (int k = 0; k < regionLen; k++)
                Assert.Equal((byte)0xAA, published[k], $"old Work array mutated at {k} after Apply #{i}");
            Assert.False(ReferenceEquals(published, doc.Work));
            Assert.True(Uniform(doc.Work, 0, regionLen, nextByte), $"Work torn after Apply #{i}");
            cur = nextByte;

            if (i % 5 == 4)
            {
                Assert.True(doc.Undo());
                Assert.False(ReferenceEquals(published, doc.Work));
                for (int k = 0; k < regionLen; k++)
                    Assert.Equal((byte)0xAA, published[k], $"old Work array mutated at {k} after Undo #{i}");
                cur = cur == 0xAA ? (byte)0x55 : (byte)0xAA; // Undo restores the previous state
                Assert.True(Uniform(doc.Work, 0, regionLen, cur), $"Work torn after Undo #{i}");
            }
        }

        static bool Uniform(byte[] buf, int off, int len, byte value)
        {
            for (int i = 0; i < len; i++)
                if (buf[off + i] != value) return false;
            return true;
        }
    }

    [Fact]
    public void QcFix20261230EngineConcurrency_SnapshotAndPlanNeverTorn()
    {
        const int regionLen = 16384;
        var m = BuildSmallModel(pad: regionLen + 1024);
        int blobLen = m.GetSetupBlobSnapshot().Length;
        int regionOff = blobLen - regionLen;
        Assert.True(regionOff > 0);

        var a = new byte[regionLen]; Array.Fill(a, (byte)0xAA);
        var b = new byte[regionLen]; Array.Fill(b, (byte)0x55);
        Assert.True(m.ApplySetupBlobRawEdit(regionOff, a, "init"));

        long reads = 0, torn = 0, other = 0, plans = 0, planBad = 0;
        int stop = 0;

        var reader = new Thread(() =>
        {
            while (true)
            {
                byte[] s = m.GetSetupBlobSnapshot();
                byte first = s[regionOff];
                bool uni = true;
                for (int i = 1; i < regionLen; i++)
                    if (s[regionOff + i] != first) { uni = false; break; }
                long r = Interlocked.Increment(ref reads);
                if (!uni) Interlocked.Increment(ref torn);
                else if (first != 0xAA && first != 0x55) Interlocked.Increment(ref other);
                _ = m.PendingEdits.Count;
                if (Volatile.Read(ref stop) != 0 && r >= 20) break;
                if (r >= 2000) break;
            }
        });

        var planner = new Thread(() =>
        {
            while (true)
            {
                var plan = m.BuildPatchPlan();
                var op = plan.Operations.FirstOrDefault(o => o.Kind == PatchOperationKind.OverwriteBytes);
                long p = Interlocked.Increment(ref plans);
                if (op != null && op.NewBytes.Length == blobLen)
                {
                    byte first = op.NewBytes[regionOff];
                    bool uni = true;
                    for (int i = 1; i < regionLen; i++)
                        if (op.NewBytes[regionOff + i] != first) { uni = false; break; }
                    if (!uni || (first != 0xAA && first != 0x55)) Interlocked.Increment(ref planBad);
                }
                if (Volatile.Read(ref stop) != 0 && p >= 10) break;
                if (p >= 500) break;
            }
        });

        var writer = new Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((Interlocked.Read(ref reads) < 2 || Interlocked.Read(ref plans) < 2) && sw.ElapsedMilliseconds < 5000)
                Thread.Yield();
            for (int i = 0; i < 150; i++)
                m.ApplySetupBlobRawEdit(regionOff, (i & 1) == 0 ? a : b, "bulk" + i);
            Volatile.Write(ref stop, 1);
        });

        reader.Start();
        planner.Start();
        writer.Start();
        Assert.True(reader.Join(20000), "reader thread did not finish");
        Assert.True(planner.Join(20000), "planner thread did not finish");
        Assert.True(writer.Join(20000), "writer thread did not finish");

        Assert.True(Interlocked.Read(ref reads) > 0, "reader performed no iterations");
        Assert.True(Interlocked.Read(ref plans) > 0, "planner performed no iterations");
        Assert.Equal(0L, Interlocked.Read(ref torn));    // no torn snapshots
        Assert.Equal(0L, Interlocked.Read(ref other));   // only 0xAA / 0x55 ever observed
        Assert.Equal(0L, Interlocked.Read(ref planBad)); // no torn BuildPatchPlan NewBytes
    }

    // ---- E2: read-only merged sibling HII extent ------------------------------------------------

    private static byte[] BuildMergedRom()
    {
        byte[] setupFfs = Ffs(UefiGuids.AmiSetupFfsGuid, 0x07,
            GuidedLzmaSection(Sec(0x10, HiiPe(FormSetA, MainStrings, 0x2710, 3, 4, 0x0010, 32))));
        byte[] siblingFfs = Ffs(SiblingSetupGuid, 0x07,
            GuidedLzmaSection(Sec(0x10, HiiPe(FormSetB, SiblingStrings, 0x2720, 3, 4, 0x0020, 32))));
        return Fv(0x8000, setupFfs, siblingFfs);
    }

    [Fact]
    public void QcFix20261230EngineMergedSibling_RawEditInReadOnlyRegion_Rejected_NoOpPlan()
    {
        byte[] rom = BuildMergedRom();
        var img = Load(rom);
        var model = img.UefiSetup;
        Assert.NotNull(model);
        Assert.Contains("sibling HII module(s) merged", model!.SourceDescription);

        int writable = model.GetSetupBlobWritableLength();
        var blob = model.GetSetupBlobSnapshot();
        Assert.Equal(model.SetupBlobWritableLength, writable);
        Assert.True(blob.Length > writable, $"expected merged blob ({blob.Length}) longer than writable Setup payload ({writable})");

        // raw edit anywhere in the read-only sibling region (or crossing into it) is rejected
        int siblingOff = writable + 8;
        Assert.False(model.ApplySetupBlobRawEdit(siblingOff, new[] { (byte)(blob[siblingOff] ^ 0xFF) }, "sibling raw edit"),
            "raw edit inside a read-only merged sibling module must be rejected");
        Assert.False(model.ApplySetupBlobRawEdit(writable, new byte[1], "first sibling byte"));
        Assert.False(model.ApplySetupBlobRawEdit(writable - 1, new byte[2], "boundary crossing"));
        Assert.Equal(0, model.PendingEdits.Count);
        Assert.True(model.BuildPatchPlan().IsEmpty, "a rejected sibling edit must not produce an OverwriteBytes op");

        // typed suppression toggle in the sibling region is rejected too
        SetupSuppression? sibSupp = null;
        foreach (var s in model.Suppressions)
            if (s.EngineTag is BSupp bs && bs.Start >= writable) { sibSupp = s; break; }
        Assert.NotNull(sibSupp);
        Assert.False(model.SetSuppressionActive(sibSupp!, false, out string smsg), "sibling suppression toggle must be rejected");
        Assert.Contains("read-only", smsg);

        // a fully writable raw edit is accepted and the plan carries ONLY the writable Setup payload prefix
        int primaryOff = 10; // inside the PE prefix (0x90 filler before the HII packages)
        byte oldPrimary = blob[primaryOff];
        Assert.True(model.ApplySetupBlobRawEdit(primaryOff, new[] { (byte)(oldPrimary ^ 0xFF) }, "primary raw edit"));

        var plan = model.BuildPatchPlan();
        var op = plan.Operations.Single(o => o.Kind == PatchOperationKind.OverwriteBytes);
        Assert.Equal(writable, op.NewBytes.Length, "plan op must carry only the writable Setup payload prefix");
        Assert.Equal(writable, op.PreviousBytes.Length);
        Assert.True(op.PreviousBytes.AsSpan().SequenceEqual(blob.AsSpan(0, writable)), "PreviousBytes must equal the unedited writable prefix");
        Assert.Equal((byte)(oldPrimary ^ 0xFF), op.NewBytes[primaryOff]);

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.OutputBytes.Length == rom.Length, "image size must be preserved");
        Assert.False(built.OutputBytes.AsSpan().SequenceEqual(rom), "a writable edit must actually change the image");
        Assert.False(built.Warnings.Any(w => w.Contains("merged sibling HII modules are read-only", StringComparison.Ordinal)),
            "no overflow/clip warning expected: " + string.Join(" | ", built.Warnings));

        var img2 = Load(built.OutputBytes);
        var model2 = img2.UefiSetup;
        Assert.NotNull(model2);
        Assert.Equal((byte)(oldPrimary ^ 0xFF), model2!.GetSetupBlobSnapshot()[primaryOff], "writable raw edit did not persist");
        Assert.True(model2.AllQuestions.Any(q => q.Name.Contains("Sibling Option", StringComparison.Ordinal)),
            "merged sibling forms must still be readable after rebuild");
    }

    [Fact]
    public void QcFix20261230EngineMergedSibling_WritableTypedEditStillWorks()
    {
        byte[] rom = BuildMergedRom();
        var img = Load(rom);
        var model = img.UefiSetup!;
        int writable = model.GetSetupBlobWritableLength();
        var blob = model.GetSetupBlobSnapshot();

        // primary-module question string + primary suppression remain fully editable
        Assert.True(model.RenameString(3, "Demo Opt X", out string rmsg), rmsg);
        SetupSuppression? primarySupp = null;
        foreach (var s in model.Suppressions)
            if (s.EngineTag is BSupp bs && bs.Start >= 0 && bs.End + 2 <= writable && s.CanToggle) { primarySupp = s; break; }
        Assert.NotNull(primarySupp);
        Assert.True(model.SetSuppressionActive(primarySupp!, false, out string smsg), smsg);

        var plan = model.BuildPatchPlan();
        Assert.True(plan.Operations.Any(o => o.Kind == PatchOperationKind.OverwriteBytes && o.NewBytes.Length == writable),
            "writable Setup overwrite op missing/padded");
        Assert.True(plan.Operations.Any(o => o.Kind == PatchOperationKind.SpliceRegion), "primary suppression splice missing");

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.OutputBytes.Length == rom.Length);
        var reloaded = Load(built.OutputBytes).UefiSetup!;
        var q2 = reloaded.AllQuestions.FirstOrDefault(x => x.Name.Contains("Demo Opt X", StringComparison.Ordinal));
        Assert.NotNull(q2);
        Assert.True((q2!.Visibility & SetupVisibility.Suppressed) == 0, "primary suppression unlocked");
    }
}
