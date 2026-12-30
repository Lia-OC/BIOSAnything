using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the QC D3 / D6 / D13 fixes (code-qc-report.md rows D3, D6, D13):
///  - PE32 modules wrapped in GUID_DEFINED [AMI-LZMA] sections are reachable for patch rules and rebuild;
///  - the FE612B72 SetupData records stored as a 0x18 FREEFORM_SUBTYPE_GUID section inside the AMITSE
///    AMI-LZMA payload (WS X299 SAGE class) are discovered, fingerprinted and writable (two-layer rebuild);
///  - an uncompressed DXE FV with individually compressed HII modules merges its sibling HII FFS files so
///    the Setup model carries the whole menu tree (WS C621E SAGE class);
///  - an AMD EFS image whose "Bios" regions are only tiny $BL2 slots is classified from the AMI markers in
///    the real BIOS volume (MSI B850 class).
/// </summary>
public sealed class QcFixATests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // ---- synthetic builders ---------------------------------------------------------------------

    private static byte[] LeBytes(long v, int n)
    {
        var r = new byte[n];
        for (int i = 0; i < n; i++) { r[i] = (byte)(v & 0xFF); v >>= 8; }
        return r;
    }

    /// <summary>UEFI section: 24-bit size + type + payload (extended header when >= 0xFFFFFF).</summary>
    private static byte[] Sec(byte type, byte[] payload)
    {
        int total = 4 + payload.Length;
        byte[] sec;
        if (total < 0xFFFFFF)
        {
            sec = new byte[total];
            sec[0] = (byte)(total & 0xFF); sec[1] = (byte)((total >> 8) & 0xFF); sec[2] = (byte)((total >> 16) & 0xFF);
            sec[3] = type;
            Buffer.BlockCopy(payload, 0, sec, 4, payload.Length);
        }
        else
        {
            total = 8 + payload.Length;
            sec = new byte[total];
            sec[0] = 0xFF; sec[1] = 0xFF; sec[2] = 0xFF; sec[3] = type;
            Buffer.BlockCopy(LeBytes(total, 4), 0, sec, 4, 4);
            Buffer.BlockCopy(payload, 0, sec, 8, payload.Length);
        }
        return sec;
    }

    /// <summary>EFI_SECTION_FREEFORM_SUBTYPE_GUID (0x18): 4-byte header + 16-byte sub-type GUID + body.</summary>
    private static byte[] FreeformSection(Guid subType, byte[] body)
    {
        byte[] payload = new byte[16 + body.Length];
        subType.TryWriteBytes(payload.AsSpan(0, 16));
        Buffer.BlockCopy(body, 0, payload, 16, body.Length);
        return Sec(0x18, payload);
    }

    private static byte[] LzmaFramed(byte[] plain, byte props = 0x5D, uint dict = 0x10000)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain, new CodecOptions { LzmaProps = props, DictionarySize = dict, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        return enc.Data;
    }

    /// <summary>GUID_DEFINED (0x02) AMI-LZMA section wrapping <paramref name="plain"/>.</summary>
    private static byte[] GuidedLzmaSection(byte[] plain)
    {
        byte[] framed = LzmaFramed(plain);
        byte[] payload = new byte[20 + framed.Length];
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, payload, 0, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16, 2), 24); // DataOffset = 4 + 20
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(18, 2), 0x01); // ProcessingRequired
        Buffer.BlockCopy(framed, 0, payload, 20, framed.Length);
        return Sec(0x02, payload);
    }

    private static byte[] Ffs(Guid guid, byte fileType, byte[] sectionStream, byte attr = 0x00)
    {
        int len = 24 + sectionStream.Length;
        byte[] ffs = new byte[len];
        guid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
        ffs[19] = attr;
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
        Checksums.FixSum16LEInPlace(fv.AsSpan(0x48), 0x32);
        int p = 0x48;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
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

    /// <summary>Form package: FormSet → Form <paramref name="formId"/> → one SuppressIf(True) OneOf.</summary>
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

    /// <summary>SetupData record: 54-byte prefix {qid@0, pageId@12, access@16, hsid@20, psid@48} + padding.</summary>
    private static byte[] SetupDataBody(ushort qid, ushort pageId, byte access, ushort psid, ushort hsid)
    {
        byte[] rec = new byte[128];
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(12, 2), pageId);
        rec[16] = access;
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(20, 2), hsid);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(48, 2), psid);
        rec[52] = 0x01;
        rec[53] = 0x01;
        return rec;
    }

    private static byte[] SetupPayload(Guid formSetGuid, ushort formId, ushort psid, ushort hsid, ushort qid)
    {
        byte[] strPkg = StrPkg("en-US", new[]
        {
            "Main FormSet", "Advanced", "Demo Option", "Demo help", "Disabled", "Enabled",
        });
        byte[] frmPkg = FormPkg(formSetGuid, formId, 2, psid, hsid, qid, 0x3E);
        byte[] pe = new byte[4 + strPkg.Length + frmPkg.Length + 32];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(strPkg, 0, pe, 16, strPkg.Length);          // HII packages inside the PE32 overlay
        Buffer.BlockCopy(frmPkg, 0, pe, 16 + strPkg.Length, frmPkg.Length);
        pe[0] = 0x4D; pe[1] = 0x5A;                                 // MZ
        return Sec(0x10, pe);
    }

    private static UefiFirmwareImage Load(byte[] rom)
    {
        var img = new UefiFirmwareEngine().Load(rom, "synthetic.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        return (UefiFirmwareImage)img;
    }

    // ---- D6: PE32 inside GUID_DEFINED [AMI-LZMA] -------------------------------------------------

    [Fact]
    public void UefiPatchExecutor_ReachesPe32InsideGuidedLzmaSection_DryRunAndApply()
    {
        var modGuid = new Guid("ABBCE13D-E25A-4D9F-A1F9-2F7710786892");
        byte[] peBody = new byte[0x600];
        Array.Fill(peBody, (byte)0xCC);
        byte[] oldBytes = Convert.FromHexString("07948D068E0641040100170110110000D0070100");
        byte[] newBytes = Convert.FromHexString("07948D068E0641040100170110110000C4090100");
        Buffer.BlockCopy(oldBytes, 0, peBody, 0x120, oldBytes.Length);

        // module FFS = GUID_DEFINED [AMI-LZMA] → decoded payload is a section stream [PE32 section]
        byte[] ffs = Ffs(modGuid, 0x07, GuidedLzmaSection(Sec(0x10, peBody)));
        byte[] rom = Fv(0x8000, ffs);

        var img = Load(rom);
        string rule = $"{modGuid.ToString().ToUpperInvariant()} 10 P:{Convert.ToHexString(oldBytes)}:{Convert.ToHexString(newBytes)}";

        var dry = UefiPatchExecutor.ApplyPatchesText(img, rule, dryRun: true);
        Assert.True(dry.Success, dry.Error);
        Assert.Equal(1, dry.Summary.TotalHits);
        Assert.Equal(1, dry.Summary.MatchedRules);

        var applied = UefiPatchExecutor.ApplyPatchesText(img, rule, dryRun: false);
        Assert.True(applied.Success, applied.Error);
        Assert.Equal(1, applied.Summary.TotalHits);
        Assert.NotNull(applied.Build);
        Assert.True(applied.Build!.Success, applied.Build.Error);

        // the replacement survives in the recompressed section payload
        var img2 = Load(applied.Build!.OutputBytes);
        var sec = img2.Walker.Vols[0].Files[0].Sections.First(s => s.Type == 0x02);
        byte[]? dec = img2.Walker.EnsureDecoded(sec);
        Assert.NotNull(dec);
        Assert.True(dec!.AsSpan().IndexOf(newBytes) >= 0, "patched bytes not found in the decoded section payload");
        Assert.True(dec.AsSpan().IndexOf(oldBytes) < 0, "old bytes still present in the decoded section payload");
    }

    // ---- D3: SetupData 0x18 section inside the AMITSE AMI-LZMA payload ---------------------------

    private static byte[] BuildAptioWithAmitseSetupDataRom(out Guid formSetGuid, out ushort qid)
    {
        formSetGuid = new Guid("7B59104A-C00D-4158-87FF-F04D6396A915");
        qid = 0x0010;
        const ushort psid = 3, hsid = 4, formId = 0x2710;

        byte[] setupFfs = Ffs(UefiGuids.AmiSetupFfsGuid, 0x07, Sec(0x10, SetupPayload(formSetGuid, formId, psid, hsid, qid)[4..]), 0x00);
        // ^ plain PE32 section (Setup HII in the PE overlay), like the MSI B850 / Dominus layout

        // AMITSE: GUID_DEFINED [AMI-LZMA] → section stream [PE32 section, 0x18 FE612B72 SetupData]
        byte[] amitsePe = new byte[0x200];
        Array.Fill(amitsePe, (byte)0x90);
        formSetGuid.TryWriteBytes(amitsePe.AsSpan(0x40, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(amitsePe.AsSpan(0x50, 2), formId);
        byte[] amitseStream = Concat(Sec(0x10, amitsePe), FreeformSection(UefiGuids.AmiSetupDataFfsGuid, SetupDataBody(qid, formId, 0x00, psid, hsid)));
        byte[] amitseFfs = Ffs(UefiGuids.AmiTseFfsGuid, 0x07, GuidedLzmaSection(amitseStream));

        byte[] innerFv = Fv(0x4000, setupFfs, amitseFfs);
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)(innerBlob.Length & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17; // section header prefix used by Aptio V containers
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);

        byte[] containerFfs = Ffs(new Guid("9E21FD93-9C72-4C15-8C4B-E77F1DB2D792"), 0x0B, GuidedLzmaSection(innerBlob));
        return Fv(0x10000, containerFfs);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int n = parts.Sum(p => p.Length);
        byte[] r = new byte[n];
        int p0 = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, p0, p.Length); p0 += p.Length; }
        return r;
    }

    [Fact]
    public void AmiAptioAdapter_FindsSetupDataFreeformInsideAmitseLzma_AndSetAccessRebuilds()
    {
        byte[] rom = BuildAptioWithAmitseSetupDataRom(out _, out ushort qid);
        var img = Load(rom);
        var model = img.UefiSetup;
        Assert.NotNull(model);
        Assert.True(model!.SetupDataSectionOffset >= 0, "SetupData section not discovered");
        Assert.True(model.SetupDataSectionOffset != (int)img.Walker.Vols[0].Off, "SetupData should point at the nested AMITSE section");

        var q = model.AllQuestions.FirstOrDefault(x => x.EngineTag is BQ b && b.Qid == qid);
        Assert.NotNull(q);
        var bq = (BQ)q!.EngineTag!;
        Assert.True(bq.FpMatch >= 0, "question was not fingerprinted against the nested SetupData records");

        Assert.True(model.SetAccessLevel(q, SetupAccessLevel.User, out string msg), msg);
        var built = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(built.Success, built.Error);

        // the rebuilt image must still parse and the access byte must have changed to User
        var img2 = Load(built.OutputBytes);
        var q2 = img2.UefiSetup!.AllQuestions.FirstOrDefault(x => x.EngineTag is BQ b && b.Qid == qid);
        Assert.NotNull(q2);
        Assert.Equal(SetupAccessLevel.User, q2!.AccessLevel);
    }

    // ---- D6: sibling HII FFS merge in an uncompressed DXE FV -------------------------------------

    [Fact]
    public void AmiAptioAdapter_MergesSiblingHiiModules_OfUncompressedDxeFv()
    {
        var formSetA = new Guid("7B59104A-C00D-4158-87FF-F04D6396A915");
        var formSetB = new Guid("11112222-3333-4444-5555-666677778888");

        // Setup module: its own AMI-LZMA payload = section stream [PE32 with form set A]
        byte[] setupFfs = Ffs(UefiGuids.AmiSetupFfsGuid, 0x07, GuidedLzmaSection(SetupPayload(formSetA, 0x2710, 3, 4, 0x0010)));

        // Sibling HII module (SocketSetup GUID): AMI-LZMA payload = section stream [PE32 with form set B]
        byte[] strPkgB = StrPkg("en-US", new[] { "Sibling FormSet", "Sibling Form", "Sibling Option", "Sibling help", "Off", "On" });
        byte[] frmPkgB = FormPkg(formSetB, 0x2720, 2, 3, 4, 0x0020, 0x40);
        byte[] peB = new byte[4 + strPkgB.Length + frmPkgB.Length + 32];
        Array.Fill(peB, (byte)0x90);
        peB[0] = 0x4D; peB[1] = 0x5A;
        Buffer.BlockCopy(strPkgB, 0, peB, 16, strPkgB.Length);
        Buffer.BlockCopy(frmPkgB, 0, peB, 16 + strPkgB.Length, frmPkgB.Length);
        byte[] siblingFfs = Ffs(new Guid("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666"), 0x07, GuidedLzmaSection(Sec(0x10, peB)));

        byte[] rom = Fv(0x8000, setupFfs, siblingFfs);
        var img = Load(rom);
        var model = img.UefiSetup;
        Assert.NotNull(model);
        Assert.Contains("sibling HII module(s) merged", model!.SourceDescription);

        var names = model.AllQuestions.Select(x => x.Name).ToList();
        Assert.True(names.Any(n => n.Contains("Demo Option", StringComparison.Ordinal)), "primary module question missing");
        Assert.True(names.Any(n => n.Contains("Sibling Option", StringComparison.Ordinal)), "sibling module question missing");
        Assert.True(model.Forms.Count >= 2, $"expected both form sets, got {model.Forms.Count} form(s)");

        // QC 2026-12-30 E2: the merged sibling payloads behind the Setup module are read-only. A raw edit in the
        // sibling region must be rejected outright (it used to be accepted, planned, applied and clipped to a
        // byte-identical no-op build), and a writable-region edit must produce a plan op carrying only the
        // writable Setup payload prefix (no overflow / clip warning).
        int writable = model.GetSetupBlobWritableLength();
        var blob = model.GetSetupBlobSnapshot();
        Assert.Equal(model.SetupBlobWritableLength, writable);
        Assert.True(blob.Length > writable, $"expected merged blob ({blob.Length}) longer than writable payload ({writable})");

        int siblingOff = writable + 8;
        Assert.False(model.ApplySetupBlobRawEdit(siblingOff, new[] { (byte)(blob[siblingOff] ^ 0xFF) }, "sibling raw edit"),
            "raw edit inside a read-only merged sibling module must be rejected");
        Assert.Equal(0, model.PendingEdits.Count);
        Assert.True(model.BuildPatchPlan().IsEmpty, "rejected sibling edit must not produce a plan op");

        // crossing the writable boundary is rejected as well; a fully writable edit is accepted
        Assert.False(model.ApplySetupBlobRawEdit(writable - 1, new byte[2], "boundary crossing"));
        int primaryOff = 10; // PE prefix (0x90 filler before the HII packages), inside the writable Setup payload
        byte oldPrimary = blob[primaryOff];
        Assert.True(model.ApplySetupBlobRawEdit(primaryOff, new[] { (byte)(oldPrimary ^ 0xFF) }, "primary raw edit"));

        var plan = model.BuildPatchPlan();
        var op = plan.Operations.Single(o => o.Kind == PatchOperationKind.OverwriteBytes);
        Assert.Equal(writable, op.NewBytes.Length, "plan op must carry only the writable Setup payload prefix");
        Assert.Equal(writable, op.PreviousBytes.Length);
        Assert.True(op.PreviousBytes.AsSpan().SequenceEqual(blob.AsSpan(0, writable)), "PreviousBytes must be the unedited writable prefix");

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.OutputBytes.Length == rom.Length, "image size must be preserved");
        Assert.False(built.Warnings.Any(w => w.Contains("merged sibling HII modules are read-only", StringComparison.Ordinal)),
            "no overflow/clip warning expected: " + string.Join(" | ", built.Warnings));

        var img2 = Load(built.OutputBytes);
        var model2 = img2.UefiSetup!;
        var blob2 = model2.GetSetupBlobSnapshot();
        Assert.Equal((byte)(oldPrimary ^ 0xFF), blob2[primaryOff], "writable raw edit did not persist");
        Assert.True(model2.AllQuestions.Any(x => x.Name.Contains("Sibling Option", StringComparison.Ordinal)), "sibling questions still readable");
    }

    // ---- D13: AMD EFS image with AMI markers outside the tiny $BL2 Bios slots ---------------------

    [Fact]
    public void FirmwareDetector_AmdEfsImage_WithAmiNvramMarkers_DetectsAmiAptio()
    {
        // one uncompressed UEFI FV carrying AMI markers (NVRAM FFS GUID + NVAR + AMITSE text) at the end
        byte[] nvram = new byte[64];
        UefiGuids.AmiNvramFfsGuid.TryWriteBytes(nvram.AsSpan(0, 16));
        Encoding.ASCII.GetBytes("NVAR").CopyTo(nvram, 24);
        Encoding.ASCII.GetBytes("AMITSE").CopyTo(nvram, 32);
        byte[] fv = Fv(0x8000, Ffs(new Guid("12345678-1234-1234-1234-123456789ABC"), 0x01, Sec(0x19, nvram)));

        // AMD EFS with a $BHD directory: a tiny 0x62 "BIOS Reset Image" slot first, the real BIOS volume later
        byte[] rom = new byte[0x24000 + fv.Length];
        Array.Fill(rom, (byte)0xFF);
        Array.Clear(rom, 0, 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x20000, 4), AmdEfsParser.EfsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x20020, 4), 0x21000); // $PSP
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x20028, 4), 0x22000); // $BHD
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, 0x21000);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x21008, 4), 1);
        rom[0x21010] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x21014, 4), 0x100);
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(0x21018, 8), 0x23000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x21000, 32));

        Encoding.ASCII.GetBytes("$BHD").CopyTo(rom, 0x22000);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x22008, 4), 2);
        // entry 0: 0x62 BIOS reset image — tiny slot BEFORE the real volume
        rom[0x22010] = 0x62; rom[0x22012] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x22014, 4), 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(0x22018, 8), 0x23000UL | (1UL << 62));
        // entry 1: 0x62 BIOS reset image — the real volume
        rom[0x22010 + 24] = 0x62; rom[0x22010 + 26] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x22014 + 24, 4), (uint)fv.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(0x22018 + 24, 8), 0x24000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x22000, 16 + 2 * 24));
        Buffer.BlockCopy(fv, 0, rom, 0x24000, fv.Length);

        var det = FirmwareDetector.Detect(rom, "msi_amd_efs.rom");
        Assert.True(det.AmdEfs != null, "synthetic AMD EFS not recognised");
        Assert.Equal(FirmwareFamily.UefiAmiAptio, det.Family);
        Assert.True(det.Evidence.Any(e => e.Contains("AMI NVRAM GUID", StringComparison.Ordinal)), "AMI marker evidence missing");
    }
}
