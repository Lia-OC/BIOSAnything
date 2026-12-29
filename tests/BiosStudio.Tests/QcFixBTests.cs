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
/// QC fix-B regression tests (code-qc-report.md D2, D8, D14):
/// per-package string binding fallback, AMI per-form string binding, AMD HII module merge + SubmenuRef resolution.
/// </summary>
public sealed class QcFixBTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    [Fact]
    public void HiiScan_BindBestStringPackage_PrefersIdContainingPackageOverLanguage()
    {
        // en-US decoy package (ids 1..2) must NOT beat a later en-US package that actually owns the form ids (3..4).
        byte[] decoyPkg = BuildStringPkg(["English", "Shell"]);
        byte[] ownPkg = BuildStringPkg(["English", "Main", "Prompt", "Help"]);
        var strings = HiiScan.ScanStrings(Concat(decoyPkg, ownPkg));
        Assert.Equal(2, strings.Count);

        var form = new FormPackageRec
        {
            Offset = decoyPkg.Length + ownPkg.Length + 16,
            Length = 64,
            Ids = new List<ushort> { 3, 4 },
        };
        var bound = HiiScan.BindBestStringPackage(form, strings);
        Assert.NotNull(bound);
        Assert.Equal(decoyPkg.Length, bound!.Offset);
    }

    [Fact]
    public void BrowserModel_BoundPackageMissingOrEmptyId_FallsBackToGlobalResolver()
    {
        byte[] formBlob = BuildFormPkgRaw(UefiGuids.AmiSetupFormSetGuid, 0x2710, "Setup", 2, "Setup",
            UefiGuids.AmiSetupVarGuid, 1, 0x100, includeRef: false, refFid: 0, withQuestion: true,
            qPsid: 3, qHsid: 4, opt0: 5, opt1: 6);
        var forms = HiiScan.ScanForms(formBlob);
        Assert.Equal(1, forms.Count);

        // Bound package only has ids 1..2 -> prompt id 3 is missing -> global fallback must supply the name.
        byte[] shortPkg = BuildStringPkg(["English", "Unrelated"]);
        forms[0].BoundStrings = HiiScan.ScanStrings(shortPkg)[0];
        var model = BrowserModel.Build(formBlob, forms, id => id == 3 ? "Global Prompt" : id == 4 ? "Global Help" : "");
        Assert.Equal("Global Prompt", model.AllQuestions[0].Name);
        Assert.Equal("Global Help", model.AllQuestions[0].Help);

        // Bound package contains the id but maps it to an empty string -> still fall back (D2: never blank if the pool has it).
        byte[] emptyPkg = BuildStringPkg(["English", "Other", "", "OtherHelp", "A", "B"]);
        var forms2 = HiiScan.ScanForms(formBlob);
        forms2[0].BoundStrings = HiiScan.ScanStrings(emptyPkg)[0];
        var model2 = BrowserModel.Build(formBlob, forms2, id => id == 3 ? "Pool Prompt" : "");
        Assert.Equal("Pool Prompt", model2.AllQuestions[0].Name);
    }

    [Fact]
    public void UefiSetupModel_AmiPerFormStringPackages_DoNotCrossContaminate()
    {
        // Two AMI HII modules with identical low string ids (1..6) but different text; the old single global map
        // resolved every id from the first en-US package (X299 "Enable ADR" -> ATAPI/SCSI).
        byte[] modA = BuildAmiModule(UefiGuids.AmiSetupFormSetGuid, 0x2710, "Module A Setup", "Form A", "Prompt A", "Help A", "OptA0", "OptA1");
        byte[] modB = Concat(
            BuildStringPkg(["English", "Form B", "Prompt B", "Help B", "OptB0", "OptB1"]),
            BuildFormPkgRaw(UefiGuids.AmiSetupFormSetGuid, 2, "Module B Setup", 2, null, Guid.Empty, 0, 0, false, 0, true));
        byte[] blob = Concat(modA, modB);

        var strings = HiiScan.ScanStrings(blob);
        var forms = HiiScan.ScanForms(blob);
        Assert.Equal(2, forms.Count);

        var setup = new UefiSetupModel(FirmwareFamily.UefiAmiAptio, "synthetic AMI", blob, -1, 0, null, strings, forms);
        Assert.True(setup.AllQuestions.Any(q => q.Name == "Prompt A" && q.Options.Any(o => o.Text == "OptA0")),
            "Module A prompt/options must resolve from module A's string package");
        Assert.True(setup.AllQuestions.Any(q => q.Name == "Prompt B" && q.Options.Any(o => o.Text == "OptB0")),
            "Module B prompt/options must resolve from module B's string package");
        Assert.False(setup.AllQuestions.Any(q => q.Name == "Prompt A" && q.Options.Any(o => o.Text == "OptB0")),
            "Module A must not pick up module B's option strings");
        Assert.True(setup.Forms.Any(f => f.Title == "Form A"), "Form A title");
        Assert.True(setup.Forms.Any(f => f.Title == "Form B"), "Form B title");
    }

    [Fact]
    public void AmdHiiMerge_PromotesDecodedFv_MergesAodPbs_AndResolvesSubmenuRef()
    {
        // AMI Setup (899407D7) with a SubmenuRef "AMD Overclocking" -> FormId 0x0300, plus two AMD HII modules
        // (AodDxe 442BA91E and AmdPbsSetupDxe BBB77CB9) in the same LZMA-compressed DXE FV.
        byte[] setupStrs = BuildStringPkg(["English", "Setup", "Advanced", "AMD Overclocking", "Submenu help",
            "CSM Support", "CSM help", "Disabled", "Enabled"]);
        byte[] setupForm = BuildFormPkgRaw(UefiGuids.AmiSetupFormSetGuid, 0x2710, "Setup", 3, "Setup",
            UefiGuids.AmiSetupVarGuid, 1, 0x100,
            includeRef: true, refFid: 0x0300, withQuestion: true,
            refPsid: 4, refHsid: 5, qPsid: 6, qHsid: 7, opt0: 8, opt1: 9, qid: 0x21);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, Concat(setupStrs, setupForm), 0x10, "Setup");

        byte[] aodStrs = BuildStringPkg(["English", "AOD FormSet", "AMD Overclocking", "Curve Optimizer",
            "Curve optimizer help", "Auto", "Manual"]);
        byte[] aodForm = BuildFormPkgRaw(new Guid("A76BB45E-89FA-ECAA-ADEE-66AC922E6F7D"), 0x0300, "AOD FormSet", 3, "AOD_SETUP",
            UefiGuids.AmdAodSetupVarGuid, 1, 0x400, includeRef: false, refFid: 0, withQuestion: true,
            qPsid: 4, qHsid: 5, opt0: 6, opt1: 7, qid: 0x22, varOff: 0x20);
        byte[] aodFfs = FfRebuilder.BuildFfsFile(UefiGuids.Am5AodDxeGuid, 0x07, Concat(aodStrs, aodForm), 0x10, "AodDxe");

        byte[] pbsStrs = BuildStringPkg(["English", "PBS FormSet", "AMD PBS", "IMC Fan Control", "Fan help", "Disabled", "Enabled"]);
        byte[] pbsForm = BuildFormPkgRaw(new Guid("B863B959-0EC6-4033-99C1-8FD89F040222"), 0x0400, "PBS FormSet", 3, "AMD_PBS_SETUP",
            UefiGuids.AmdPbsVarGuid, 1, 0x40, includeRef: false, refFid: 0, withQuestion: true,
            qPsid: 4, qHsid: 5, opt0: 6, opt1: 7, qid: 0x23, varOff: 0x08);
        byte[] pbsFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmdPbsSetupDxeGuid, 0x07, Concat(pbsStrs, pbsForm), 0x10, "AmdPbsSetupDxe");

        byte[] innerFv = BuildCustomFv(0x10000, [setupFfs, aodFfs, pbsFfs], erasePolarityOne: true);
        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(innerFv, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);

        int totalSec = 4 + 20 + lzma.Data.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF); sec[1] = (byte)((totalSec >> 8) & 0xFF); sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02;
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01);
        Buffer.BlockCopy(lzma.Data, 0, sec, 24, lzma.Data.Length);
        int ffsLen = 24 + sec.Length;
        byte[] fvImgFfs = new byte[ffsLen];
        new Guid("20BC8AC9-94D1-4208-AB28-5D673FD73486").TryWriteBytes(fvImgFfs.AsSpan(0, 16));
        fvImgFfs[18] = 0x0B;
        fvImgFfs[20] = (byte)(ffsLen & 0xFF); fvImgFfs[21] = (byte)((ffsLen >> 8) & 0xFF); fvImgFfs[22] = (byte)((ffsLen >> 16) & 0xFF);
        fvImgFfs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, fvImgFfs, 24, sec.Length);
        FfRebuilder.FileIcFix(fvImgFfs, 24, rule: 2);
        fvImgFfs[17] = 0xAA;
        byte[] rom = BuildCustomFv(0x20000, [fvImgFfs], erasePolarityOne: true);

        var det = FirmwareDetector.Detect(rom);
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "amd_synth.rom", det.Container, Codecs);
        var setup = img.UefiSetup;
        Assert.NotNull(setup);
        Assert.Contains("+ AMD HII", setup!.SourceDescription);
        Assert.Contains("AodDxe", setup.SourceDescription);
        Assert.Contains("AmdPbsSetupDxe", setup.SourceDescription);

        var co = setup.AllQuestions.FirstOrDefault(q => q.Name == "Curve Optimizer");
        Assert.NotNull(co);
        Assert.Equal("AOD_SETUP", co!.VarRef?.VarStoreName);
        Assert.Equal((ushort)0x20, (ushort)co.VarRef!.ByteOffset);
        Assert.True(co.Options.Any(o => o.Text == "Auto") && co.Options.Any(o => o.Text == "Manual"), "AOD option strings");

        var fan = setup.AllQuestions.FirstOrDefault(q => q.Name == "IMC Fan Control");
        Assert.NotNull(fan);
        Assert.Equal("AMD_PBS_SETUP", fan!.VarRef!.VarStoreName);

        // SubmenuRef "AMD Overclocking" (no varstore in IFR) resolves to its target form's varstore instead of "-".
        var refQ = setup.AllQuestions.First(q => q.Kind == BiosStudio.Core.Abstractions.SetupQuestionKind.SubmenuRef
                                             && q.Name == "AMD Overclocking");
        Assert.NotNull(refQ.VarRef);
        Assert.Equal("AOD_SETUP", refQ.VarRef!.VarStoreName);
        Assert.Equal((ushort)0x0300, refQ.TargetFormId);
    }

    // ---------- synthetic HII helpers ----------

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        byte[] r = new byte[total];
        int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }

    private static byte[] BuildStringPkg(string[] strs)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]);
        foreach (var s in strs)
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
        Encoding.ASCII.GetBytes("en-US").CopyTo(pkg, 46);
        return pkg;
    }

    private static byte[] BuildAmiModule(Guid fsGuid, ushort formId, string formSetTitle, string formTitle,
        string prompt, string help, string opt0, string opt1)
    {
        byte[] strs = BuildStringPkg(["English", formTitle, prompt, help, opt0, opt1]);
        byte[] form = BuildFormPkgRaw(fsGuid, formId, formSetTitle, 2, "Setup", UefiGuids.AmiSetupVarGuid,
            1, 0x100, includeRef: false, refFid: 0, withQuestion: true, qPsid: 3, qHsid: 4, opt0: 5, opt1: 6);
        return Concat(strs, form);
    }

    private static byte[] BuildFormPkgRaw(Guid fsGuid, ushort formId, string formSetTitle, ushort formTitleId,
        string? varStoreName, Guid vsGuid, int vsId, int vsSize, bool includeRef, ushort refFid, bool withQuestion,
        ushort refPsid = 4, ushort refHsid = 5, ushort qPsid = 3, ushort qHsid = 4, ushort opt0 = 5, ushort opt1 = 6,
        ushort qid = 0x10, ushort varOff = 0x10)
    {
        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        var fsData = new byte[20];
        fsGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 2); // FsTitle
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 1); // FsHelp
        Emit(0x0E, true, fsData);

        if (!string.IsNullOrEmpty(varStoreName))
        {
            byte[] vsName = Encoding.ASCII.GetBytes(varStoreName + "\0");
            byte[] vsData = new byte[20 + vsName.Length];
            vsGuid.TryWriteBytes(vsData.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), (ushort)vsId);
            BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), (ushort)vsSize);
            Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
            Emit(0x24, false, vsData);
        }

        var formData = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(0, 2), formId);
        BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(2, 2), formTitleId);
        Emit(0x01, true, formData);

        if (includeRef)
        {
            var refData = new byte[13];
            BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(0, 2), refPsid);
            BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(2, 2), refHsid);
            BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(4, 2), 0x20);
            // vsid=0, vsin=0, qflags=0
            BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(11, 2), refFid);
            Emit(0x0F, false, refData);
        }

        if (withQuestion)
        {
            var q = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(0, 2), qPsid);
            BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(2, 2), qHsid);
            BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(6, 2), (ushort)Math.Max(1, vsId));
            BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(8, 2), varOff);
            Emit(0x05, true, q);
            Emit(0x09, false, new byte[] { (byte)opt0, 0, 0x30, 0x00, 0x00 });
            Emit(0x09, false, new byte[] { (byte)opt1, 0, 0x00, 0x00, 0x01 });
            Emit(0x29, false);
        }

        Emit(0x29, false); // end form
        Emit(0x29, false); // end formset
        byte[] pkg = ops.ToArray();
        // prepend 4-byte HII package header
        byte[] full = new byte[4 + pkg.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(0, 4), (0x02u << 24) | (uint)full.Length);
        Buffer.BlockCopy(pkg, 0, full, 4, pkg.Length);
        return full;
    }

    private static byte[] BuildCustomFv(int fvLen, byte[][] ffsFiles, bool erasePolarityOne)
    {
        byte empty = erasePolarityOne ? (byte)0xFF : (byte)0x00;
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, empty);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        uint attrs = erasePolarityOne ? 0x000108FFu : 0x000000FFu;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), attrs);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0);
        fv[0x36] = 0;
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Array.Clear(fv, 0x40, 8);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        int p = 0x48;
        foreach (var f in ffsFiles)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }
}
