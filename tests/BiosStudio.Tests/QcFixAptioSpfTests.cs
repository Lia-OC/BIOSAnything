using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Images;

namespace BiosStudio.Tests;

/// <summary>
/// aptio-sim review-core adoptions 1-3:
///  1. real <c>$SPF</c> Setupdata parse + pairing by (form-set GUID, IFR opcode offset) with width-aware
///     failsafe/optimal/declared defaults, 64-bit lower-32 rule and failsafe-0 filler rule;
///  2. access flags at control+0x1C: bit0 shown, bit3 reset-required, bit5 callback, bit6 default-in-condition;
///     access level bits 1/2/4 written read-modify-write;
///  3. NVAR StdDefaults/MfgDefaults parsed as a store-within-store (downward GUID table, next chains), ranked
///     before setupdata for defaults, dual-sync written inside the inner variable slice.
/// </summary>
public sealed class QcFixAptioSpfTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    private static readonly string Z790 = RealFixtures.P(@"mem-oc-intel\dl\z790hero.cap");
    private static readonly string Z890 = RealFixtures.P(@"qc\out_z890_preset.cap");
    private static readonly string X299 = RealFixtures.P(@"cml-fsp-z390-viability\dl\PRIME-X299-A-ASUS-4401.CAP");

    private static readonly string[] RealRoms =
    {
        Z790, Z890, X299,
        RealFixtures.P(@"older-lga1150\roms\Z97-A-ASUS-2205.cap"),
        RealFixtures.P(@"older-lga1150\roms\MAXIMUS-VII-HERO-ASUS-3503.CAP"),
        RealFixtures.P(@"older-lga1150\roms\B85M-G-ASUS-3602.CAP"),
        RealFixtures.P(@"older-lga1150\roms\Z87-A-ASUS-2103.CAP"),
        RealFixtures.P(@"mem-oc-amd\b850_limit6400.rom"),
        RealFixtures.P(@"mem-oc-amd\asus_mclk3000.cap"),
        RealFixtures.P(@"mem-oc-amd\gb_nitro_full.rom"),
    };

    // ---- synthetic IFR + $SPF builders ----------------------------------------------------------

    private sealed class SynthQ
    {
        public ushort Qid, Psid, Hsid;
        public ushort VsId = 1, VarOff;
        public byte Code = 0x05;           // 0x05 OneOf, 0x06 CheckBox, 0x07 Numeric
        public byte Flags;                 // numeric size (bits 0..1) / checkbox flags
        public byte[][]? OneOfOptions;     // 0x09 payloads for OneOf
        public (ushort Id, byte Tag, ulong Value)? Default; // 0x5B default
    }

    private static byte[] BuildFormPkg(Guid fsGuid, SynthQ[] questions, out Dictionary<ushort, int> opOffsets, out int pkgLength)
    {
        using var ops = new MemoryStream();
        var offs = new Dictionary<ushort, int>();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        void EmitQ(byte code, byte[] data, ushort qid)
        {
            offs[qid] = (int)ops.Position + 4; // package-relative (4-byte package header)
            Emit(code, true, data);
        }

        var fsData = new byte[20];
        fsGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 1);
        Emit(0x0E, true, fsData);

        byte[] vsName = Encoding.ASCII.GetBytes("Setup\0");
        byte[] vsData = new byte[20 + vsName.Length];
        UefiGuids.AmiSetupVarGuid.TryWriteBytes(vsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), 0x200);
        Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
        Emit(0x24, false, vsData);

        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // Form 0x2710

        foreach (var q in questions)
        {
            int size = q.Code == 0x07 ? ((q.Flags & 3) switch { 0 => 1, 1 => 2, 2 => 4, _ => 8 }) : 1;
            int tail = size * 3;
            var d = new byte[12 + tail];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), q.Psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), q.Hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), q.Qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), q.VsId);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), q.VarOff);
            d[10] = 0x00;
            d[11] = q.Flags;
            if (q.Code == 0x07)
            {
                int at = 12;
                for (int k = 0; k < 3; k++)
                {
                    ulong stepVal = k == 1 ? (ulong)(size == 8 ? 0x1000 : 0xFF) : (size == 8 ? 0x100000UL : 0UL);
                    for (int b = 0; b < size; b++) d[at + b] = (byte)(stepVal >> (8 * b));
                    at += size;
                }
            }
            EmitQ(q.Code, d, q.Qid);
            if (q.Code == 0x05 && q.OneOfOptions != null)
                foreach (var opt in q.OneOfOptions)
                    Emit(0x09, false, opt);
            if (q.Default is { } def)
            {
                int valueSize = def.Tag switch { 0x00 => 1, 0x01 => 2, 0x02 => 4, 0x03 => 8, _ => 1 };
                var dd = new byte[2 + 1 + valueSize];
                BinaryPrimitives.WriteUInt16LittleEndian(dd.AsSpan(0, 2), def.Id);
                dd[2] = def.Tag;
                for (int b = 0; b < valueSize; b++) dd[3 + b] = (byte)(def.Value >> (8 * b));
                Emit(0x5B, false, dd);
            }
            Emit(0x29, false); // End question
        }
        Emit(0x29, false); // End Form
        Emit(0x29, false); // End FormSet

        byte[] body = ops.ToArray();
        byte[] pkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
        Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
        opOffsets = offs;
        pkgLength = pkg.Length;
        return pkg;
    }

    private sealed class SpfCtl
    {
        public ushort Qid, Psid, Hsid;
        public ushort Type = 6;
        public uint Flags = 0x01;
        public uint VarIndex;
        public int IfrOffset;
        public int FsWidth = 1, OptWidth = 1;
        public ulong Failsafe, Optimal;
        public (ushort Id, ulong Value)[]? Declared;
        public uint RawDeclaredCount = 0; // override to simulate corrupt counts
    }

    /// <summary>Builds a $SPF v0x200 section with one real form set (index 1; index 0 is the layout dummy).</summary>
    private static byte[] BuildSpf(Guid fsGuid, int pkgLength, SpfCtl[] controls, string variableName = "Setup", Guid? layoutGuid = null)
    {
        int n = controls.Length;
        int pagesTableOff = 0x48;
        int pageRecOff = Align4(pagesTableOff + 4 + 4);
        int pageRecSize = 0x20 + 4 * n;
        int controlsBase = Align4(pageRecOff + pageRecSize);

        int[] ctlRel = new int[n];
        int cur = 0;
        for (int i = 0; i < n; i++)
        {
            var c = controls[i];
            ctlRel[i] = cur;
            int declCount = c.Declared?.Length ?? 0;
            int recSize = 0x40 + c.FsWidth + c.OptWidth + declCount * (2 + c.OptWidth);
            cur += Align4(recSize);
        }
        int controlsSize = cur;

        int varTableOff = Align4(controlsBase + controlsSize);
        int varRecOff = varTableOff + 4 + 4;
        int varRecSize = 0x7c;
        int sizesOff = Align4(varRecOff + varRecSize);
        int sizesSize = 8;
        int fsTableOff = Align4(sizesOff + sizesSize);
        int fsEntry0 = 4 + 4 * 2;
        int fsEntrySize = 0x14;
        int fsRecordsOff = fsTableOff + fsEntry0;

        var d = new byte[Align4(fsRecordsOff + fsEntrySize * 2)];
        "$SPF"u8.CopyTo(d);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), 0x200);
        (layoutGuid ?? new Guid("846BF389-3D34-43FA-9700-6A4B4A90A28F")).TryWriteBytes(d.AsSpan(0x14, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x2c, 4), (uint)pagesTableOff);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x30, 4), (uint)controlsBase);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x34, 4), (uint)varTableOff);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x38, 4), (uint)sizesOff);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x40, 4), (uint)fsTableOff);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x44, 4), (uint)d.Length);

        // pages: count 1, page offset is absolute from the section start (docs/ami-data-format: page offsets count from the section)
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(pagesTableOff, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(pagesTableOff + 4, 4), (uint)pageRecOff);
        int po = pageRecOff;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(po + 8, 2), 1);      // form set index 1
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(po + 10, 2), 0x2710); // form id
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(po + 14, 2), 2);     // title
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(po + 16, 2), 1);     // own index
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(po + 18, 2), 0);     // parent
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(po + 0x1c, 4), (uint)n);
        for (int i = 0; i < n; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(po + 0x20 + 4 * i, 4), (uint)ctlRel[i]);

        for (int i = 0; i < n; i++)
        {
            var c = controls[i];
            int p = controlsBase + ctlRel[i];
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p + 0x08, 4), c.VarIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x0c, 2), c.Qid);
            int dc = c.Declared?.Length ?? 0;
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p + 0x10, 4), c.RawDeclaredCount != 0 ? c.RawDeclaredCount : (uint)dc);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x14, 2), c.Type);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x16, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x18, 2), 0xffff);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p + 0x1c, 4), c.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x20, 2), c.Hsid);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p + 0x28, 4), (uint)c.IfrOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x38, 2), (ushort)c.FsWidth);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x3a, 2), (ushort)c.OptWidth);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(p + 0x3c, 2), c.Psid);
            int at = p + 0x40;
            WriteWidth(d, at, c.FsWidth, c.Failsafe); at += c.FsWidth;
            WriteWidth(d, at, c.OptWidth, c.Optimal); at += c.OptWidth;
            if (c.Declared != null)
            {
                foreach (var (id, val) in c.Declared)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), id); at += 2;
                    WriteWidth(d, at, c.OptWidth, val); at += c.OptWidth;
                }
            }
        }

        // variables table: 1 variable
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(varTableOff, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(varTableOff + 4, 4), 8);
        UefiGuids.AmiSetupVarGuid.TryWriteBytes(d.AsSpan(varRecOff, 16));
        byte[] vn = Encoding.Unicode.GetBytes(variableName);
        Buffer.BlockCopy(vn, 0, d, varRecOff + 0x10, Math.Min(vn.Length, 0x50));
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(varRecOff + 0x60, 4), 0x07);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(varRecOff + 0x64, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(varRecOff + 0x78, 4), 0x200);

        // size list: (package length, class) for form set 1
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(sizesOff, 4), (uint)pkgLength);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(sizesOff + 4, 4), 1);

        // form set table: entry 0 layout/dummy, entry 1 real form set
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(fsTableOff, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(fsTableOff + 4, 4), (uint)fsEntry0);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(fsTableOff + 8, 4), (uint)(fsEntry0 + fsEntrySize));
        new Guid("11111111-2222-3333-4444-555555555555").TryWriteBytes(d.AsSpan(fsRecordsOff, 16));
        fsGuid.TryWriteBytes(d.AsSpan(fsRecordsOff + fsEntrySize, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(fsRecordsOff + fsEntrySize + 16, 4), 1);
        return d;
    }

    private static void WriteWidth(byte[] d, int at, int width, ulong value)
    {
        for (int i = 0; i < width && at + i < d.Length; i++) d[at + i] = (byte)(value >> (8 * i));
    }

    private static int Align4(int v) => (v + 3) & ~3;

    private static UefiSetupModel BuildSyntheticModel(byte[] pkg, byte[] spfBytes, NvramDefaultRecord[]? nvram = null)
    {
        var fr = new FormPackageRec
        {
            Offset = 0,
            Length = pkg.Length,
            Ops = IfrOps.ParseOperations(pkg, 4, pkg.Length),
        };
        foreach (var op in fr.Ops) IfrParsers.TryParseFields(pkg, op);
        return new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio, "synthetic $SPF",
            pkg, -1, 0, null,
            new List<StringPackageRec>(),
            new List<FormPackageRec> { fr },
            setupDataBytes: spfBytes,
            setupDataSectionOffset: -1,
            setupDataBlobOffset: 0,
            nvramDefaults: nvram?.ToList());
    }

    private static readonly Guid FsGuid = new("7B59104A-C00D-4158-87FF-F04D6396A915");
    private static readonly byte[] OptDisabled = { 0x05, 0x00, 0x00, 0x00, 0x00 };
    private static readonly byte[] OptEnabledOptimal = { 0x06, 0x00, 0x10, 0x00, 0x01 };
    private static readonly byte[] OptEnabledFailsafe = { 0x06, 0x00, 0x20, 0x00, 0x01 };

    private static BQ BqOf(UefiSetupModel model, ushort qid)
    {
        var q = model.AllQuestions.First(x => x.EngineTag is BQ b && b.Qid == qid);
        return (BQ)q.EngineTag!;
    }

    private static SetupQuestion QOf(UefiSetupModel model, ushort qid) =>
        model.AllQuestions.First(x => x.EngineTag is BQ b && b.Qid == qid);

    private static PatchOperation? SetupDataOp(UefiSetupModel model, out FirmwarePatchPlan plan)
    {
        plan = model.BuildPatchPlan();
        return plan.Operations.FirstOrDefault(o =>
            o.Kind == PatchOperationKind.UpdateSetupDefaults && o.Description.StartsWith("AMI SetupData", StringComparison.Ordinal));
    }

    private static List<int> ChangedOffsets(PatchOperation op)
    {
        var list = new List<int>();
        int n = Math.Min(op.PreviousBytes.Length, op.NewBytes.Length);
        for (int i = 0; i < n; i++)
            if (op.PreviousBytes[i] != op.NewBytes[i]) list.Add(i);
        return list;
    }

    // ---- synthetic tests: $SPF parser + width-aware defaults -------------------------------------

    [Fact]
    public void Spf_ParsesTables_WidthAwareDefaults_Declared_64BitRule_AndFailsafeZeroFiller()
    {
        var qs = new[]
        {
            new SynthQ { Qid = 0x10, Psid = 3, Hsid = 4, VarOff = 0x10, Code = 0x05,
                OneOfOptions = new[] { OptDisabled, OptEnabledOptimal } },
            new SynthQ { Qid = 0x20, Psid = 5, Hsid = 6, VarOff = 0x12, Code = 0x07, Flags = 0x01 }, // u16
            new SynthQ { Qid = 0x30, Psid = 7, Hsid = 8, VarOff = 0x14, Code = 0x07, Flags = 0x02 }, // u32
            new SynthQ { Qid = 0x40, Psid = 9, Hsid = 10, VarOff = 0x18, Code = 0x07, Flags = 0x03, // u64
                Default = (0, 0x03, 0x0000000BADF00DUL) },
            new SynthQ { Qid = 0x50, Psid = 11, Hsid = 12, VarOff = 0x20, Code = 0x07, Flags = 0x00 }, // u8, failsafe 0
        };
        byte[] pkg = BuildFormPkg(FsGuid, qs, out var opOff, out int pkgLen);
        var controls = new[]
        {
            new SpfCtl { Qid = 0x10, Psid = 3, Hsid = 4, Type = 6, Flags = 0x49, VarIndex = 0, IfrOffset = opOff[0x10],
                FsWidth = 1, OptWidth = 1, Failsafe = 0, Optimal = 1, Declared = new[] { ((ushort)0, 1UL) } },
            new SpfCtl { Qid = 0x20, Psid = 5, Hsid = 6, Type = 0xB, Flags = 0x29, VarIndex = 0, IfrOffset = opOff[0x20],
                FsWidth = 2, OptWidth = 2, Failsafe = 0x1234, Optimal = 0x5678,
                Declared = new[] { ((ushort)0, 0x5678UL), ((ushort)1, 0x1234UL) } },
            new SpfCtl { Qid = 0x30, Psid = 7, Hsid = 8, Type = 0xB, Flags = 0x01, VarIndex = 0, IfrOffset = opOff[0x30],
                FsWidth = 4, OptWidth = 4, Failsafe = 0x11223344, Optimal = 0x55667788 },
            new SpfCtl { Qid = 0x40, Psid = 9, Hsid = 10, Type = 0xB, Flags = 0x01, VarIndex = 0, IfrOffset = opOff[0x40],
                FsWidth = 8, OptWidth = 8, Failsafe = 0x1111222233334444UL, Optimal = 0x5555666677778888UL },
            new SpfCtl { Qid = 0x50, Psid = 11, Hsid = 12, Type = 0xB, Flags = 0x01, VarIndex = 0, IfrOffset = opOff[0x50],
                FsWidth = 1, OptWidth = 1, Failsafe = 0, Optimal = 5 },
        };
        byte[] spf = BuildSpf(FsGuid, pkgLen, controls);

        var sd = SpfSetupData.TryParse(spf);
        Assert.NotNull(sd);
        Assert.Equal((ushort)0x200, sd!.Version);
        Assert.Equal(2, sd.FormSets.Count);
        Assert.Equal(FsGuid, sd.FormSets[1].Guid);
        Assert.Equal(pkgLen, sd.FormSets[1].PackageLength);
        Assert.Equal(1, sd.Variables.Count);
        Assert.Equal("Setup", sd.Variables[0].Name);
        Assert.Equal((uint?)1, sd.Variables[0].VarStoreId);
        Assert.Equal(1, sd.Pages.Count);
        Assert.Equal(5, sd.Pages[0].Controls.Count);
        Assert.Equal(0x1234UL, sd.Pages[0].Controls[1].Failsafe);
        Assert.Equal(0x5678UL, sd.Pages[0].Controls[1].Optimal);
        Assert.Equal(2, sd.Pages[0].Controls[1].Declared.Count);
        Assert.Equal(0x55667788UL, sd.Pages[0].Controls[2].Optimal);
        Assert.Equal(0x5555666677778888UL, sd.Pages[0].Controls[3].Optimal);
        Assert.Equal(0, sd.Problems.Count);

        var model = BuildSyntheticModel(pkg, spf);
        Assert.NotNull(model.SpfData);
        Assert.Equal(5, model.Browser.SpfMatched);
        Assert.Equal(0, model.Browser.SpfFitRejected);
        Assert.Equal(0, model.Browser.SpfTypeMismatch);

        var q10 = QOf(model, 0x10); var b10 = BqOf(model, 0x10);
        Assert.Equal(1L, q10.OptimalDefault);
        Assert.Equal(0x1234L, QOf(model, 0x20).FailsafeDefault);
        Assert.Equal(0x5678L, QOf(model, 0x20).OptimalDefault);
        Assert.Equal(2, BqOf(model, 0x20).OptimalWidth);
        Assert.Equal(0x55667788L, QOf(model, 0x30).OptimalDefault);
        Assert.Equal(0x11223344L, QOf(model, 0x30).FailsafeDefault);
        // 64-bit: the form's own default wins over setupdata (which only keeps the lower 32 bits)
        Assert.Equal(0x0BADF00DL, QOf(model, 0x40).OptimalDefault);
        // failsafe 0 without a declared failsafe is filler → null, not 0
        Assert.Null(QOf(model, 0x50).FailsafeDefault);
        Assert.Equal(5L, QOf(model, 0x50).OptimalDefault);
    }

    [Fact]
    public void Spf_SetOptimalDefault_Width2And4_DoesNotCorruptFailsafe()
    {
        var qs = new[]
        {
            new SynthQ { Qid = 0x20, Psid = 5, Hsid = 6, VarOff = 0x12, Code = 0x07, Flags = 0x01 },
            new SynthQ { Qid = 0x30, Psid = 7, Hsid = 8, VarOff = 0x14, Code = 0x07, Flags = 0x02 },
        };
        byte[] pkg = BuildFormPkg(FsGuid, qs, out var opOff, out int pkgLen);
        var controls = new[]
        {
            new SpfCtl { Qid = 0x20, Type = 0xB, Flags = 0x29, IfrOffset = opOff[0x20], FsWidth = 2, OptWidth = 2,
                Failsafe = 0x1234, Optimal = 0x5678, Declared = new[] { ((ushort)0, 0x5678UL) } },
            new SpfCtl { Qid = 0x30, Type = 0xB, Flags = 0x01, IfrOffset = opOff[0x30], FsWidth = 4, OptWidth = 4,
                Failsafe = 0x11223344, Optimal = 0x55667788 },
        };
        byte[] spf = BuildSpf(FsGuid, pkgLen, controls);
        var model = BuildSyntheticModel(pkg, spf);
        var b20 = BqOf(model, 0x20);
        var b30 = BqOf(model, 0x30);

        // 16-bit question: old 54-byte code wrote optimal at +53 (= failsafe high byte) and refused >255.
        Assert.True(model.SetOptimalDefault(QOf(model, 0x20), 0xABCD, out string msg), msg);
        var op = SetupDataOp(model, out _);
        Assert.NotNull(op);
        var changed = ChangedOffsets(op!);
        Assert.True(changed.Count > 0, "expected setupdata edits");
        Assert.True(changed.All(off => (off >= b20.Spf!.OptimalOffset && off < b20.Spf.OptimalOffset + 2)
                                    || (off >= b20.Spf.Declared[0].ValueOffset && off < b20.Spf.Declared[0].ValueOffset + 2)),
            "unexpected setupdata offset changed: " + string.Join(",", changed.Select(x => "0x" + x.ToString("X"))));
        Assert.False(changed.Any(off => off >= b20.Spf!.FailsafeOffset && off < b20.Spf.FailsafeOffset + 2),
            "optimal edit touched failsafe bytes");
        var sd2 = SpfSetupData.TryParse(op!.NewBytes);
        Assert.NotNull(sd2);
        var c2 = sd2!.Pages[0].Controls[0];
        Assert.Equal(0x1234UL, c2.Failsafe);
        Assert.Equal(0xABCDUL, c2.Optimal);

        // 32-bit question: value > 255 must now be accepted and the full 4 bytes written.
        Assert.True(model.SetOptimalDefault(QOf(model, 0x30), 0xA1B2C3D4, out string msg30), msg30);
        var op30 = SetupDataOp(model, out _);
        Assert.NotNull(op30);
        var sd30 = SpfSetupData.TryParse(op30!.NewBytes);
        Assert.NotNull(sd30);
        var c30 = sd30!.Pages[0].Controls[1];
        Assert.Equal(0x11223344UL, c30.Failsafe);
        Assert.Equal(0xA1B2C3D4UL, c30.Optimal);
        Assert.Equal(0xA1B2C3D4L, QOf(model, 0x30).OptimalDefault);
        Assert.Equal(0x11223344L, QOf(model, 0x30).FailsafeDefault);

        // Undo restores the record and the model.
        Assert.True(model.UndoLastEdit());
        Assert.Equal(0x55667788L, QOf(model, 0x30).OptimalDefault);
        Assert.Equal(0x11223344L, QOf(model, 0x30).FailsafeDefault);
    }

    [Fact]
    public void Spf_FitTest_RejectsForeignTable_AndFillerRecordsDoNotBind()
    {
        var qs = new[]
        {
            new SynthQ { Qid = 0x10, Psid = 3, Hsid = 4, VarOff = 0x10, Code = 0x05,
                OneOfOptions = new[] { OptDisabled, OptEnabledOptimal } },
            new SynthQ { Qid = 0x20, Psid = 5, Hsid = 6, VarOff = 0x12, Code = 0x07, Flags = 0x01 },
        };
        byte[] pkg = BuildFormPkg(FsGuid, qs, out var opOff, out int pkgLen);

        // All controls replaced with the wrong question id → fit < 90% → whole table rejected, no qid-only bind.
        var badControls = new[]
        {
            new SpfCtl { Qid = 0x7777, Psid = 3, Hsid = 4, Type = 6, IfrOffset = opOff[0x10] },
            new SpfCtl { Qid = 0x8888, Psid = 5, Hsid = 6, Type = 0xB, IfrOffset = opOff[0x20] },
        };
        byte[] badSpf = BuildSpf(FsGuid, pkgLen, badControls);
        var badModel = BuildSyntheticModel(pkg, badSpf);
        Assert.Equal(0, badModel.Browser.SpfMatched);
        Assert.True(badModel.Browser.SpfFitRejected >= 1);
        Assert.True(BqOf(badModel, 0x10).FpMatch < 0);
        Assert.True(BqOf(badModel, 0x20).FpMatch < 0);

        // Filler (type 0) record at the right offset/qid is skipped from pairing. Use 10 questions so the
        // 90 % fit test still passes with 9/10 real records and the filler record left unbound.
        var many = Enumerable.Range(0, 10)
            .Select(i => new SynthQ { Qid = (ushort)(0x20 + i), Psid = (ushort)(5 + i), Hsid = (ushort)(6 + i), VarOff = (ushort)(0x10 + i), Code = 0x07, Flags = 0x01 })
            .ToArray();
        byte[] manyPkg = BuildFormPkg(FsGuid, many, out var manyOff, out int manyLen);
        var fillerControls = new SpfCtl[10];
        for (int i = 0; i < 10; i++)
        {
            fillerControls[i] = new SpfCtl
            {
                Qid = many[i].Qid, Psid = many[i].Psid, Hsid = many[i].Hsid,
                Type = i == 0 ? (ushort)0 : (ushort)0xB,
                IfrOffset = manyOff[many[i].Qid], FsWidth = 2, OptWidth = 2, Failsafe = 0x22, Optimal = (ulong)(0x33 + i),
            };
        }
        byte[] fillerSpf = BuildSpf(FsGuid, manyLen, fillerControls);
        var fillerModel = BuildSyntheticModel(manyPkg, fillerSpf);
        Assert.Equal(9, fillerModel.Browser.SpfMatched);
        Assert.Equal(0, fillerModel.Browser.SpfFitRejected);
        Assert.True(BqOf(fillerModel, 0x20).FpMatch < 0); // filler never binds
        Assert.True(BqOf(fillerModel, 0x21).FpMatch >= 0);
        Assert.Equal(0x34L, QOf(fillerModel, 0x21).OptimalDefault);
    }

    // ---- synthetic tests: access flags RMW ------------------------------------------------------

    [Fact]
    public void AccessFlags_RmwPreservesShownResetCallbackConditional_AndMapsStock01ToDefault()
    {
        var qs = new[]
        {
            new SynthQ { Qid = 0x10, Psid = 3, Hsid = 4, VarOff = 0x10, Code = 0x05,
                OneOfOptions = new[] { OptDisabled, OptEnabledOptimal } },
            new SynthQ { Qid = 0x20, Psid = 5, Hsid = 6, VarOff = 0x12, Code = 0x07, Flags = 0x01 },
            new SynthQ { Qid = 0x30, Psid = 7, Hsid = 8, VarOff = 0x14, Code = 0x07, Flags = 0x01 },
            new SynthQ { Qid = 0x40, Psid = 9, Hsid = 10, VarOff = 0x16, Code = 0x07, Flags = 0x01 },
        };
        byte[] pkg = BuildFormPkg(FsGuid, qs, out var opOff, out int pkgLen);
        var controls = new[]
        {
            new SpfCtl { Qid = 0x10, Type = 6, Flags = 0x01, IfrOffset = opOff[0x10] }, // stock default
            new SpfCtl { Qid = 0x20, Type = 0xB, Flags = 0x49, IfrOffset = opOff[0x20] }, // shown|reset(8)|cond-default(40)
            new SpfCtl { Qid = 0x30, Type = 0xB, Flags = 0x29, IfrOffset = opOff[0x30] }, // shown|reset(8)|callback(20)
            new SpfCtl { Qid = 0x40, Type = 0xB, Flags = 0x05, IfrOffset = opOff[0x40] }, // shown|bit2 = User
        };
        byte[] spf = BuildSpf(FsGuid, pkgLen, controls);
        var model = BuildSyntheticModel(pkg, spf);

        var q10 = QOf(model, 0x10); var b10 = BqOf(model, 0x10);
        Assert.Equal(SetupAccessLevel.Default, q10.AccessLevel); // 0x01 is stock default, not User
        Assert.True(b10.Shown);
        var q40 = QOf(model, 0x40); var b40 = BqOf(model, 0x40);
        Assert.Equal(SetupAccessLevel.User, q40.AccessLevel); // 0x05 = bit0 + bit2
        Assert.False(model.SetAccessLevel(q40, SetupAccessLevel.User, out _)); // already User

        var q20 = QOf(model, 0x20); var b20 = BqOf(model, 0x20);
        Assert.Equal(0x49, (int)b20.AccessRaw);
        Assert.True(b20.ResetRequired && b20.DefaultInCondition && b20.Shown);
        Assert.True(model.SetAccessLevel(q20, SetupAccessLevel.User, out string m20), m20);
        var op = SetupDataOp(model, out _);
        Assert.NotNull(op);
        var changed = ChangedOffsets(op!);
        Assert.Equal(1, changed.Count);
        Assert.Equal(b20.AccessOffset, changed[0]);
        Assert.Equal(0x4D, op!.NewBytes[b20.AccessOffset]); // 0x49 | 0x04: bit0, bit3, bit6 preserved
        Assert.Equal(0x49, (int)(op.NewBytes[b20.AccessOffset] & 0x49));
        Assert.Equal(SetupAccessLevel.User, q20.AccessLevel);

        var q30 = QOf(model, 0x30); var b30 = BqOf(model, 0x30);
        Assert.True(b30.Callback && b30.ResetRequired);
        Assert.True(model.SetAccessLevel(q30, SetupAccessLevel.Supervisor, out string m30), m30);
        var op30 = SetupDataOp(model, out _);
        Assert.Equal(0x2B, op30!.NewBytes[b30.AccessOffset]); // 0x29 | 0x02: showed/reset/callback kept
        Assert.Equal(0x29, (int)(op30.NewBytes[b30.AccessOffset] & 0x29));

        // Back to Default removes only the access bits and keeps bit0/3/5/6.
        Assert.True(model.SetAccessLevel(q30, SetupAccessLevel.Default, out string m30b), m30b);
        var op30b = SetupDataOp(model, out _);
        Assert.Equal(0x29, op30b!.NewBytes[b30.AccessOffset]);
        Assert.Equal(SetupAccessLevel.Default, q30.AccessLevel);

        // Undo restores raw byte and level.
        Assert.True(model.UndoLastEdit());
        Assert.Equal(SetupAccessLevel.Supervisor, q30.AccessLevel);
    }

    // ---- synthetic tests: NVAR nested store + priority + inner-slice dual-sync -------------------

    private static byte[] BuildNvarStore(Guid guid, params (string Name, byte Attr, int GuidIndex, uint Next, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        var entryOffsets = new List<int>();
        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            entryOffsets.Add((int)ms.Position);
            byte[] name = (e.Attr & 0x02) != 0 ? Encoding.ASCII.GetBytes(e.Name + "\0") : Encoding.Unicode.GetBytes(e.Name + "\0");
            int size = 10 + 16 + name.Length + e.Data.Length;
            var buf = new byte[size];
            "NVAR"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)size);
            buf[6] = (byte)(e.Next & 0xFF); buf[7] = (byte)((e.Next >> 8) & 0xFF); buf[8] = (byte)((e.Next >> 16) & 0xFF);
            buf[9] = e.Attr;
            guid.TryWriteBytes(buf.AsSpan(10, 16));
            Buffer.BlockCopy(name, 0, buf, 26, name.Length);
            Buffer.BlockCopy(e.Data, 0, buf, 26 + name.Length, e.Data.Length);
            ms.Write(buf);
        }
        // GUID table grows DOWN from the store end: index 0 = last 16 bytes, index 1 = previous 16 bytes.
        // (One GUID is enough for index 0; index 1 uses the same GUID slot pattern when present.)
        byte[] tbl = guid.ToByteArray();
        ms.Write(tbl);
        ms.Write(tbl); // index 1 (first of the two at the tail)
        return ms.ToArray();
    }

    [Fact]
    public void NvarNestedStore_ParsesDownwardGuidTable_NextChain_ExtHeader_AndDualSyncWritesInnerSlice()
    {
        var varGuid = UefiGuids.AmiSetupVarGuid;
        byte[] data1 = { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22 };
        // Store 1: direct entry + chained entry whose payload lives in a data-only entry.
        byte[] direct = BuildNvarStore(varGuid,
            ("Setup", 0x80 | 0x04 | 0x02, 0, 0xFFFFFF, data1));
        var parsed = AmiNvarStore.ParseNestedVariables(direct);
        Assert.Equal(1, parsed.Count);
        Assert.Equal("Setup", parsed[0].Name);
        Assert.Equal(varGuid, parsed[0].Guid);
        Assert.SequenceEqual<byte>(data1, parsed[0].Data);

        // GUID-index entry: attr without inline GUID (0x80|0x02), followed by 1-byte index.
        byte[] idxStore = BuildIndexedNvar(varGuid, "CpuSetup", data1);
        var parsedIdx = AmiNvarStore.ParseNestedVariables(idxStore);
        Assert.Equal(1, parsedIdx.Count);
        Assert.Equal("CpuSetup", parsedIdx[0].Name);
        Assert.Equal(varGuid, parsedIdx[0].Guid);

        // Chain + ext header: entry "SaSetup" points forward to a data-only entry; ext header trims the last 2 bytes.
        byte[] chain = BuildChainedNvar(varGuid, "SaSetup", new byte[] { 1, 2, 3, 4, 5, 6 }, extHeader: true);
        var parsedChain = AmiNvarStore.ParseNestedVariables(chain);
        Assert.Equal(1, parsedChain.Count);
        Assert.Equal("SaSetup", parsedChain[0].Name);
        Assert.SequenceEqual<byte>(new byte[] { 1, 2, 3, 4, 5, 6 }, parsedChain[0].Data); // 2-byte ext-header trailer trimmed
        Assert.Equal(45, parsedChain[0].Offset);                     // payload is inside the data-only hop

        // End-to-end: nested StdDefaults variable wins over setupdata, and dual-sync writes INSIDE its slice.
        var qs = new[]
        {
            new SynthQ { Qid = 0x20, Psid = 5, Hsid = 6, VarOff = 0x12, Code = 0x07, Flags = 0x01 },
        };
        byte[] pkg = BuildFormPkg(FsGuid, qs, out var opOff, out int pkgLen);
        byte[] spf = BuildSpf(FsGuid, pkgLen, new[]
        {
            new SpfCtl { Qid = 0x20, Type = 0xB, Flags = 0x29, IfrOffset = opOff[0x20], FsWidth = 2, OptWidth = 2,
                Failsafe = 0x0000, Optimal = 0x0001 },
        });

        // Inner payload: Setup variable data 0x40 bytes; varOff 0x12 = 7.
        byte[] innerData = new byte[0x40];
        BinaryPrimitives.WriteUInt16LittleEndian(innerData.AsSpan(0x12, 2), 7);
        byte[] innerStore = BuildNvarStore(varGuid, ("Setup", 0x80 | 0x04 | 0x02, 0, 0xFFFFFF, innerData));
        var innerVars = AmiNvarStore.ParseNestedVariables(innerStore);
        Assert.Equal(1, innerVars.Count);
        Assert.True(innerVars[0].Offset >= 0x20, "inner variable data must sit past the outer NVAR header/name");

        var rec = new NvramDefaultRecord
        {
            StoreKind = "AMI-NVAR",
            Name = "StdDefaults",
            VariableGuid = UefiGuids.AmiStdDefaultsGuid,
            RomOffset = 0,
            SectionOffset = -1,
            DataOffset = 0,
            DataLength = innerStore.Length,
            IsFailsafe = false,
            OriginalData = innerStore,
            DefaultVariables = innerVars,
        };
        var model = BuildSyntheticModel(pkg, spf, new[] { rec });
        Assert.Equal(7L, QOf(model, 0x20).OptimalDefault); // NVAR ranked BEFORE setupdata (which says 1)

        Assert.True(model.SetOptimalDefault(QOf(model, 0x20), 0x0102, out string msg), msg);
        var plan = model.BuildPatchPlan();
        var nvOp = plan.Operations.First(o => o.Description.StartsWith("NVRAM Dual-Sync", StringComparison.Ordinal));
        var changed = ChangedOffsets(nvOp);
        int expectedStart = innerVars[0].Offset + 0x12;
        Assert.Equal(2, changed.Count);
        Assert.Equal(expectedStart, changed[0]);
        Assert.Equal(expectedStart + 1, changed[1]);
        Assert.True(changed.All(off => off >= innerVars[0].Offset && off < innerVars[0].Offset + innerVars[0].Length),
            "dual-sync wrote outside the inner variable slice");
        Assert.False(changed.Contains(0x12), "dual-sync wrote at the raw varstore offset in the outer NVAR blob (Z490 corruption)");
        Assert.Equal(0x0102, BinaryPrimitives.ReadUInt16LittleEndian(nvOp.NewBytes.AsSpan(expectedStart, 2)));

        // Setupdata optimal also updated with width 2 (still at its own control field).
        var sdOp = SetupDataOp(model, out _);
        Assert.NotNull(sdOp);
        var sdAfter = SpfSetupData.TryParse(sdOp!.NewBytes);
        Assert.Equal(0x0102UL, sdAfter!.Pages[0].Controls[0].Optimal);
        Assert.Equal(0UL, sdAfter.Pages[0].Controls[0].Failsafe);
    }

    private static byte[] BuildIndexedNvar(Guid guid, string name, byte[] data)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        int size = 10 + 1 + nameBytes.Length + data.Length;
        var buf = new byte[size + 16];
        "NVAR"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)size);
        buf[6] = 0xFF; buf[7] = 0xFF; buf[8] = 0xFF;
        buf[9] = 0x80 | 0x02; // valid | ascii name, GUID via table index 0
        buf[10] = 0; // GUID table index 0 → last 16 bytes
        Buffer.BlockCopy(nameBytes, 0, buf, 11, nameBytes.Length);
        Buffer.BlockCopy(data, 0, buf, 11 + nameBytes.Length, data.Length);
        guid.TryWriteBytes(buf.AsSpan(size, 16));
        return buf;
    }

    private static byte[] BuildChainedNvar(Guid guid, string name, byte[] payload, bool extHeader)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        int firstSize = 10 + 16 + nameBytes.Length + 1; // 1 dummy byte payload
        byte[] payloadBytes = payload;
        if (extHeader)
        {
            payloadBytes = new byte[payload.Length + 2];
            Buffer.BlockCopy(payload, 0, payloadBytes, 0, payload.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(payloadBytes.AsSpan(payload.Length, 2), 2); // ext header size 2
        }
        int dataOnlySize = 10 + payloadBytes.Length;
        int next = firstSize; // next counts from the entry itself
        var buf = new byte[firstSize + dataOnlySize + 16];
        "NVAR"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)firstSize);
        buf[6] = (byte)(next & 0xFF); buf[7] = (byte)((next >> 8) & 0xFF); buf[8] = (byte)((next >> 16) & 0xFF);
        buf[9] = 0x80 | 0x04 | 0x02;
        guid.TryWriteBytes(buf.AsSpan(10, 16));
        Buffer.BlockCopy(nameBytes, 0, buf, 26, nameBytes.Length);
        buf[26 + nameBytes.Length] = 0xEE; // stale stub byte that must be ignored

        int at = firstSize;
        "NVAR"u8.CopyTo(buf.AsSpan(at, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(at + 4, 2), (ushort)dataOnlySize);
        buf[at + 6] = 0xFF; buf[at + 7] = 0xFF; buf[at + 8] = 0xFF;
        buf[at + 9] = (byte)(0x80 | 0x08 | (extHeader ? 0x10 : 0x00)); // valid | data-only [| ext header]
        Buffer.BlockCopy(payloadBytes, 0, buf, at + 10, payloadBytes.Length);
        guid.TryWriteBytes(buf.AsSpan(at + dataOnlySize, 16));
        return buf;
    }

    // ---- real-ROM tests (skipped gracefully when the local corpus is absent) --------------------

    private static UefiSetupModel? LoadReal(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, Path.GetFileName(path));
        byte[] payload = det.Unwrap.Payload;
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(payload, Path.GetFileName(path),
            new ContainerInfo { PayloadLength = payload.Length }, Codecs);
        return img.UefiSetup as UefiSetupModel;
    }

    /// <summary>
    /// One load per corpus ROM: parse/pairing assertions, width-aware SetOptimalDefault (failsafe bytes
    /// untouched, >255 accepted on w2/w4), access-flag RMW, nested StdDefaults parse + inner-slice dual-sync.
    /// Each edit is undone before the next check so the model returns to its original state.
    /// </summary>
    [Fact]
    public void RealRoms_Spf_WidthDefaults_AccessRmw_NestedStdDefaults_EndToEnd()
    {
        foreach (string path in RealRoms)
        {
            var model = LoadReal(path);
            if (model == null) continue;
            CheckSpfParsed(model, path);
            CheckWidthAwareOptimal(model, path);
            CheckAccessRmw(model, path);
            CheckNestedStdDefaults(model, path);
        }
    }

    private static void CheckSpfParsed(UefiSetupModel model, string path)
    {
        var spf = model.SpfData;
        Assert.NotNull(spf);
        Assert.Equal((ushort)0x200, spf!.Version);
        Assert.True(spf.FormSets.Count > 0 && spf.Pages.Count > 0 && spf.Variables.Count > 0, $"{path}: empty $SPF tables");
        Assert.True(spf.Pages.Sum(p => p.Controls.Count) > 100, $"{path}: too few controls");
        Assert.Equal(0, spf.Problems.Count);
        Assert.True(model.Browser.SpfMatched > 100, $"{path}: only {model.Browser.SpfMatched} matched controls");
        Assert.Equal(0, model.Browser.SpfFitRejected);
        Assert.Equal(0, model.Browser.SpfTypeMismatch);
        int wide = 0;
        foreach (var q in model.AllQuestions)
        {
            if (q.EngineTag is not BQ { Spf: not null } b || !b.FpFromSpf) continue;
            Assert.Equal(q.QuestionId, b.Spf!.QuestionId);
            Assert.Equal(b.Spf.FailsafeWidth, b.FailsafeWidth);
            Assert.Equal(b.Spf.OptimalWidth, b.OptimalWidth);
            Assert.Equal(b.Spf.Failsafe, b.FailsafeValue);
            Assert.Equal(b.Spf.Optimal, b.OptimalValue);
            if (b.Spf.OptimalWidth > 1 && b.Spf.OptimalWidth == b.Spf.FailsafeWidth) wide++;
        }
        Assert.True(wide > 0, $"{path}: no width>1 controls paired");
    }

    private static void CheckWidthAwareOptimal(UefiSetupModel model, string path)
    {
        var bq = model.AllQuestions
            .Select(q => (q, b: q.EngineTag as BQ))
            .Where(x => x.b is { Spf: not null } b && b.FpFromSpf
                        && b.FailsafeWidth == b.OptimalWidth && b.OptimalWidth is 2 or 4
                        && x.q.Kind is SetupQuestionKind.Numeric or SetupQuestionKind.OneOf
                        && x.q.VarRef != null && !x.q.VarRef.IsLegacyCmos)
            .Select(x => x.b!)
            .FirstOrDefault();
        if (bq == null) return;
        var q = model.AllQuestions.First(x => ReferenceEquals(x.EngineTag, bq));
        ulong oldOpt = bq.Spf!.Optimal ?? 0;
        ulong oldFail = bq.Spf.Failsafe ?? 0;
        long? oldOptDefault = q.OptimalDefault;
        long newVal = bq.OptimalWidth == 2 ? 0x2A2A : 0x002A2A2A;
        if ((ulong)newVal == oldOpt) newVal += 1;
        Assert.True(model.SetOptimalDefault(q, newVal, out string msg), $"{path}: {msg}");
        var op = SetupDataOp(model, out _);
        Assert.NotNull(op);
        var spfAfter = SpfSetupData.TryFind(op!.NewBytes);
        Assert.NotNull(spfAfter);
        var ctlAfter = spfAfter!.Pages.SelectMany(p => p.Controls).First(c => c.Offset == bq.Spf.Offset);
        Assert.Equal(oldFail, ctlAfter.Failsafe);                 // failsafe bytes survived
        Assert.Equal((ulong)newVal, ctlAfter.Optimal);            // width-aware optimal written
        Assert.Equal(oldFail, bq.Spf.Failsafe ?? 0);
        var changed = ChangedOffsets(op);
        Assert.True(changed.Count > 0);
        Assert.False(changed.Any(off => off >= bq.Spf.FailsafeOffset && off < bq.Spf.FailsafeOffset + bq.Spf.FailsafeWidth),
            $"{path}: SetOptimalDefault({newVal}) modified failsafe bytes at 0x{bq.Spf.FailsafeOffset:X}");
        Assert.True(changed.All(off => (off >= bq.Spf.OptimalOffset && off < bq.Spf.OptimalOffset + bq.Spf.OptimalWidth)
                                    || bq.Spf.Declared.Any(d => d.DefaultId == 0 && off >= d.ValueOffset && off < d.ValueOffset + d.ValueWidth)),
            $"{path}: unexpected setupdata offsets changed: " + string.Join(",", changed.Select(x => "0x" + x.ToString("X"))));
        Assert.True(model.UndoLastEdit(), $"{path}: undo failed");
        Assert.Equal(oldOptDefault, q.OptimalDefault);
    }

    private static void CheckAccessRmw(UefiSetupModel model, string path)
    {
        var cand = model.AllQuestions
            .Select(q => (q, b: q.EngineTag as BQ))
            .FirstOrDefault(x => x.b is { Spf: not null } b && b.FpFromSpf
                                 && (b.AccessRaw & (0x08 | 0x20 | 0x40)) != 0
                                 && (b.AccessRaw & 0x16) != 0x04);
        if (cand.b == null) return;
        var (q, bq) = cand;
        byte oldRaw = bq.AccessRaw;
        var oldLevel = q.AccessLevel;
        Assert.True(model.SetAccessLevel(q, SetupAccessLevel.User, out string msg), $"{path}: {msg}");
        var op = SetupDataOp(model, out _);
        Assert.NotNull(op);
        var changed = ChangedOffsets(op!);
        Assert.Equal(1, changed.Count);
        Assert.Equal(bq.AccessOffset, changed[0]);
        byte newRaw = op!.NewBytes[bq.AccessOffset];
        Assert.Equal((byte)((oldRaw & ~0x16) | 0x04), newRaw);
        Assert.Equal(oldRaw & 0x69, newRaw & 0x69); // bit0 shown + bit3 reset + bit5 callback + bit6 cond-default
        Assert.Equal(SetupAccessLevel.User, q.AccessLevel);
        Assert.True(model.UndoLastEdit());
        Assert.Equal(oldRaw, bq.AccessRaw);
        Assert.Equal(oldLevel, q.AccessLevel);
    }

    private static void CheckNestedStdDefaults(UefiSetupModel model, string path)
    {
        var nested = model.NvramDefaults.Where(n => n.Name == "StdDefaults" && n.HasNestedStore).ToList();
        if (nested.Count == 0) return;
        Assert.True(nested[0].DefaultVariables.Count >= 5, $"{path}: StdDefaults inner store has too few variables");
        Assert.True(nested[0].DefaultVariables.Any(v => v.Name.Equals("Setup", StringComparison.OrdinalIgnoreCase)
                                                    || v.Name.Equals("CpuSetup", StringComparison.OrdinalIgnoreCase)
                                                    || v.Name.Equals("SaSetup", StringComparison.OrdinalIgnoreCase)),
            $"{path}: StdDefaults inner store missing Setup/CpuSetup/SaSetup");
        Assert.True(nested[0].DefaultVariables.All(v => v.Offset > 0 && v.Length > 0));
        Assert.True(nested[0].DefaultVariables.All(v => v.Offset + v.Length <= nested[0].OriginalData.Length));

        var auxGuids = new[] { UefiGuids.AmdAodSetupVarGuid, UefiGuids.AmdCbsVarGuid, UefiGuids.AmdPbsVarGuid, UefiGuids.OcmrSettingsVarGuid };
        var pick = model.AllQuestions
            .Select(q => (q, b: q.EngineTag as BQ))
            .Where(x => x.b is { FpFromSpf: true } && x.q.VarRef is { IsLegacyCmos: false } vr
                        && !string.IsNullOrEmpty(vr.VarStoreName)
                        && !(vr.VarStoreGuid is Guid g && auxGuids.Contains(g))
                        && nested[0].DefaultVariables.Any(v => v.Name.Equals(vr.VarStoreName, StringComparison.OrdinalIgnoreCase))
                        && x.q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.Numeric or SetupQuestionKind.CheckBox
                        && x.q.VarRef!.ByteOffset >= 0
                        && x.q.VarRef.BitWidth <= 32
                        && (vr.VarStoreName.Equals("Setup", StringComparison.OrdinalIgnoreCase)
                            || vr.VarStoreName.Equals("CpuSetup", StringComparison.OrdinalIgnoreCase)
                            || vr.VarStoreName.Equals("SaSetup", StringComparison.OrdinalIgnoreCase)
                            || vr.VarStoreName.Equals("PchSetup", StringComparison.OrdinalIgnoreCase)))
            .Select(x => x.b!)
            .FirstOrDefault();
        if (pick == null) return;
        var pq = model.AllQuestions.First(x => ReferenceEquals(x.EngineTag, pick));
        var vr = pq.VarRef!;
        var innerVar = nested[0].DefaultVariables.First(v => v.Name.Equals(vr.VarStoreName, StringComparison.OrdinalIgnoreCase)
            && (v.Guid == null || vr.VarStoreGuid == null || v.Guid == vr.VarStoreGuid));
        int width = Math.Max(1, Math.Min(4, (vr.BitWidth + 7) / 8));
        if (vr.ByteOffset + width > innerVar.Length) return;
        uint mask = width == 1 ? 0xFFu : width == 2 ? 0xFFFFu : 0xFFFFFFFFu;
        uint oldVal = 0;
        for (int b = 0; b < width; b++) oldVal |= (uint)innerVar.Data[vr.ByteOffset + b] << (8 * b);
        uint val = (oldVal ^ 0x5A5A5A5Au) & mask;
        if (val == oldVal) val = (val + 1) & mask;
        Assert.True(model.SetOptimalDefault(pq, val, out string msg), $"{path}: {msg}");
        var plan = model.BuildPatchPlan();
        var nvOps = plan.Operations.Where(o => o.Description.StartsWith("NVRAM Dual-Sync", StringComparison.Ordinal)
                                             && o.Description.Contains("StdDefaults")).ToList();
        Assert.True(nvOps.Count > 0, $"{path}: no StdDefaults dual-sync op");
        bool matchedSlice = false;
        foreach (var op in nvOps)
        {
            var rec = model.NvramDefaults.FirstOrDefault(r => r.OriginalData.AsSpan().SequenceEqual(op.PreviousBytes));
            if (rec == null || !rec.HasNestedStore) continue;
            var iv = rec.DefaultVariables.FirstOrDefault(v => v.Name.Equals(vr.VarStoreName, StringComparison.OrdinalIgnoreCase)
                && (v.Guid == null || vr.VarStoreGuid == null || v.Guid == vr.VarStoreGuid));
            if (iv == null) continue;
            matchedSlice = true;
            var changed = ChangedOffsets(op);
            Assert.True(changed.Count > 0, $"{path}: NVRAM op has no diff");
            int start = iv.Offset + vr.ByteOffset;
            Assert.True(changed.All(off => off >= iv.Offset && off < iv.Offset + iv.Length),
                $"{path}: dual-sync wrote outside inner '{iv.Name}' slice: " + string.Join(",", changed.Select(x => "0x" + x.ToString("X"))));
            Assert.True(changed.All(off => off >= start && off < start + width),
                $"{path}: dual-sync did not land at inner slice offset 0x{start:X}");
            if (iv.Offset > vr.ByteOffset)
                Assert.False(changed.Contains(vr.ByteOffset), $"{path}: dual-sync wrote at raw varstore offset (Z490 corruption)");
        }
        Assert.True(matchedSlice, $"{path}: no dual-sync op matched the inner StdDefaults variable");
        Assert.True(model.UndoLastEdit(), $"{path}: undo failed");
    }
}
