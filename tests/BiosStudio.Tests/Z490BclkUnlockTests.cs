using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Tests for uefi.asrock-z490-bclk-unlock: synthetic Aptio V Setup package with the exact IFR idiom the
/// ASRock Z490 AQUA uses around "BCLK Frequency" / "BCLK PCIE/DMI Frequency" (SuppressIf over hidden
/// 8-bit helpers + GrayOutIf over SystemAccess), plus the Setup PE32 MSR 0x194 clamp sequence, the
/// "CMLUPD_M" FSP-M UPD template and the FspInitPreMem flag-bit reads.
/// </summary>
public sealed class Z490BclkUnlockTests
{
    private static readonly Guid SetupVarGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");
    private static readonly Guid FormSetGuid = new("7B59104A-C00D-4158-87FF-F04D6396A915");

    // ---- synthetic builders ---------------------------------------------------------------------

    private sealed class IfrBuilder
    {
        private readonly MemoryStream _ms = new();

        public void Op(byte code, bool scope, params byte[] data)
        {
            int len = 2 + data.Length;
            _ms.WriteByte(code);
            _ms.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            _ms.Write(data, 0, data.Length);
        }

        public void EqIdVal(ushort qid, ushort val, bool scope = false)
        {
            var d = new byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), val);
            Op(0x12, scope, d);
        }

        public void Numeric(ushort qid, ushort psid, ushort hsid, ushort vsid, ushort off, byte sizeFlag = 0)
        {
            int size = sizeFlag switch { 0 => 1, 1 => 2, 2 => 4, _ => 8 };
            var d = new byte[12 + 3 * size];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0), psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), off);
            d[10] = 0x00;               // flags
            d[11] = sizeFlag;
            d[12 + size] = 0xFF;        // max low byte
            d[12 + 2 * size] = 0x01;    // step low byte
            Op(0x07, true, d);
        }

        public void Default()
        {
            // DefaultId 0, 4-byte value 0 — same encoding as the vendor IFR.
            Op(0x5B, false, new byte[] { 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00 });
        }

        public byte[] ToPackage()
        {
            byte[] body = _ms.ToArray();
            var pkg = new byte[4 + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0), (0x02u << 24) | (uint)pkg.Length);
            body.CopyTo(pkg, 4);
            return pkg;
        }
    }

    /// <summary>IFR form set mirroring the Z490 AQUA BCLK region: hidden helpers, SuppressIf(EqIdVal 10B3/10B8/10BA
    /// -> Or -> And), GrayOutIf(EqIdVal 0FE7=1) around the two BCLK frequency numerics.</summary>
    private static byte[] BuildBclkIfr(bool withNot = false)
    {
        var b = new IfrBuilder();

        var fs = new byte[20];
        FormSetGuid.TryWriteBytes(fs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(18), 1);
        b.Op(0x0E, true, fs);

        byte[] vsName = Encoding.ASCII.GetBytes("Setup\0");
        var vs = new byte[20 + vsName.Length];
        SetupVarGuid.TryWriteBytes(vs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16), 1);      // varstore id
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18), 0x200);  // size
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        b.Op(0x24, false, vs);

        b.Op(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // Form 0x2710

        // hidden 8-bit helper questions (Disabled at runtime, read only by conditions)
        foreach (ushort hq in new ushort[] { 0x10B3, 0x10B8, 0x10BA, 0x0FE7 })
        {
            b.Numeric(hq, 0, 0, 1, 0x10, 0);
            b.Op(0x29, false);
        }

        // SuppressIf( And( EqIdVal(10B3,0), Or( EqIdVal(10B8,0), EqIdVal(10BA,0) ) ) )  [scoped first operand]
        b.Op(0x0A, true);
        b.EqIdVal(0x10B3, 0, scope: true);
        b.EqIdVal(0x10B8, 0);
        b.EqIdVal(0x10BA, 0);
        if (withNot) b.Op(0x17, false); // Not — makes the expression non-pure and must be skipped
        b.Op(0x16, false); // Or
        b.Op(0x15, false); // And
        b.Op(0x29, false); // End condition sub-scope

        // GrayOutIf( EqIdVal(0FE7,1) ) { BCLK Frequency; BCLK PCIE/DMI Frequency }
        b.Op(0x19, true);
        b.EqIdVal(0x0FE7, 1);
        b.Numeric(0x2AB4, 0x1D5E, 0x1D5F, 1, 0x837, 2);
        b.Default();
        b.Op(0x29, false);
        b.Numeric(0x2AB5, 0x1D60, 0x1D61, 1, 0x83B, 2);
        b.Default();
        b.Op(0x29, false);
        b.Op(0x29, false); // End GrayOutIf
        b.Op(0x29, false); // End SuppressIf

        b.Op(0x29, false); // End Form
        b.Op(0x29, false); // End FormSet
        return b.ToPackage();
    }

    private static readonly byte[] ClampSeq =
    {
        0xB9, 0x94, 0x01, 0x00, 0x00, 0x0F, 0x32,             // mov ecx,0x194; rdmsr
        0x48, 0x8B, 0x4D, 0xD7, 0x48, 0xC1, 0xE2, 0x20,
        0x48, 0x0B, 0xC2, 0x48, 0x8B, 0xF8,
        0xB8, 0xFF, 0xB4, 0x0F, 0x00,                         // mov eax, 0x0FB4FF (102.9375 MHz)
        0x48, 0xC1, 0xEF, 0x11, 0x40, 0x80, 0xE7, 0x07, 0x40, 0x80, 0xFF, 0x07,
    };

    private static readonly byte[] FspInitPat1 =
        { 0x0F, 0xB6, 0x87, 0xE2, 0x01, 0x00, 0x00, 0x03, 0xC0, 0x33, 0x43, 0x1C, 0x83, 0xE0, 0x02, 0x31, 0x43, 0x1C };
    private static readonly byte[] FspInitPat2 =
        { 0x0F, 0xB6, 0x87, 0xF0, 0x01, 0x00, 0x00, 0xC1, 0xE0, 0x13, 0x33, 0x43, 0x1C, 0x25, 0x00, 0x00, 0x08, 0x00, 0x31, 0x43, 0x1C };

    private static byte[] BuildRaw(bool asrock = true, bool includeFsp = true)
    {
        var raw = new byte[0x400];
        for (int i = 0; i < raw.Length; i++) raw[i] = 0xCC;
        if (asrock) Encoding.ASCII.GetBytes("ASRock").CopyTo(raw, 0);
        // Positive Z490 / Comet Lake identity gate (the recipe rejects ASRock Z390/Z590/Z97 images).
        Encoding.ASCII.GetBytes("$CMLFSP$").CopyTo(raw, 0x20);
        Encoding.ASCII.GetBytes("Z490").CopyTo(raw, 0x30);
        if (includeFsp)
        {
            FspInitPat1.CopyTo(raw, 0x100);
            FspInitPat2.CopyTo(raw, 0x140);
            Encoding.ASCII.GetBytes("CMLUPD_M").CopyTo(raw, 0x200);
            raw[0x200 + 0x1E2] = 0x01; // template 0x1E2 = 1 (stock) -> 0
            raw[0x200 + 0x1F0] = 0x00; // template 0x1F0 = 0 (stock) -> 1
        }
        return raw;
    }

    private static UefiSetupModel BuildModel(bool withClamp = true, bool withNot = false)
    {
        byte[] pkg = BuildBclkIfr(withNot);
        byte[] blob = withClamp ? pkg.Concat(ClampSeq).ToArray() : pkg;
        var fr = new FormPackageRec
        {
            Offset = 0,
            Length = pkg.Length,
            Ops = IfrOps.ParseOperations(blob, 4, pkg.Length),
        };
        foreach (var op in fr.Ops) IfrParsers.TryParseFields(blob, op);

        var sp = new StringPackageRec
        {
            Offset = 0, Length = 0, Language = "en-US",
            Map = new Dictionary<ushort, string>
            {
                [0x1D5E] = "BCLK Frequency",
                [0x1D5F] = "",
                [0x1D60] = "BCLK PCIE/DMI Frequency",
                [0x1D61] = "",
            },
        };

        return new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio, "synthetic z490 bclk",
            blob, -1, 0, null,
            new List<StringPackageRec> { sp },
            new List<FormPackageRec> { fr });
    }

    private sealed class StubImage : IFirmwareImage
    {
        public string SourceName => "synthetic.rom";
        public FirmwareFamily Family => FirmwareFamily.UefiAmiAptio;
        public byte[] RawBytes { get; init; } = Array.Empty<byte>();
        public ContainerInfo Container { get; init; } = new();
        public FirmwareNode RootNode => null!;
        public IReadOnlyList<FlashRegion> Regions => Array.Empty<FlashRegion>();
        public IReadOnlyList<string> Warnings => Array.Empty<string>();
        public ISetupModel? Setup { get; init; }
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => null;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => throw new NotSupportedException();
    }

    private static StubImage MakeImage(UefiSetupModel model, bool asrock = true, bool includeFsp = true) =>
        new() { RawBytes = BuildRaw(asrock, includeFsp), Setup = model };

    // ---- tests ----------------------------------------------------------------------------------

    [Fact]
    public void Preview_SyntheticZ490BclkLayout_IsApplicable_AndCountsScope()
    {
        var model = BuildModel();
        var img = MakeImage(model);
        var recipe = new AsrockZ490BclkUnlockRecipe();

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.RiskLevel == SecuritySeverity.Warning, "risk is Warning");
        Assert.True(prev.Summary.Contains("2 IFR scope(s)"), "summary: " + prev.Summary);
        Assert.True(prev.Summary.Contains("1 SuppressIf") && prev.Summary.Contains("1 GrayOutIf"), "summary: " + prev.Summary);
        Assert.True(prev.Summary.Contains("2 EqIdVal operand(s)"), "summary: " + prev.Summary);
        Assert.True(prev.Summary.Contains("clamp 102.9375 -> 150 MHz"), "summary: " + prev.Summary);
        Assert.True(prev.PlannedSteps.Any(x => x.Contains("FspInitPreMem")), "FspInitPreMem step present");
        Assert.True(prev.Warnings.Any(w => w.Contains("SMBus")), "SMBus warning present");
    }

    [Fact]
    public void BuildPlan_AppliesExpectedIfrClampAndFspEdits()
    {
        var model = BuildModel();
        var img = MakeImage(model);
        var recipe = new AsrockZ490BclkUnlockRecipe();

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");

        // 1 Setup-blob op + 4 raw ops (FspInitPreMem x2 + CMLUPD_M template x2)
        Assert.True(res.Plan.Operations.Count == 5, $"expected 5 ops, got {res.Plan.Operations.Count}");
        var rawOps = res.Plan.Operations
            .Where(o => o.Description.StartsWith("FspInitPreMem") || o.Description.StartsWith("CMLUPD_M"))
            .ToList();
        Assert.True(rawOps.Count == 4, $"expected 4 raw ops, got {rawOps.Count}");
        Assert.True(rawOps.Any(o => o.Offset == 0x100 && o.NewBytes.SequenceEqual(new byte[] { 0xB8, 0x00, 0x00, 0x00, 0x00, 0x90, 0x90 })), "FspInitPreMem bit1 patch");
        Assert.True(rawOps.Any(o => o.Offset == 0x140 && o.NewBytes.SequenceEqual(new byte[] { 0xB8, 0x01, 0x00, 0x00, 0x00, 0x90, 0x90 })), "FspInitPreMem bit19 patch");
        Assert.True(rawOps.Any(o => o.Offset == 0x200 + 0x1E2 && o.NewBytes.SequenceEqual(new byte[] { 0 })), "template 0x1E2 -> 0");
        Assert.True(rawOps.Any(o => o.Offset == 0x200 + 0x1F0 && o.NewBytes.SequenceEqual(new byte[] { 1 })), "template 0x1F0 -> 1");

        // Setup blob edits: EqIdVal -> FFFF leaves + clamp imm -> 0x16E360
        byte[] blob = model.GetSetupBlobSnapshot();
        Assert.True(blob.AsSpan(0, blob.Length).IndexOf(new byte[] { 0x12, 0x86, 0xB3, 0x10, 0xFF, 0xFF }) >= 0,
            "EqIdVal(10B3) operand rewritten to 0xFFFF");
        Assert.True(blob.AsSpan(0, blob.Length).IndexOf(new byte[] { 0x12, 0x06, 0xE7, 0x0F, 0xFF, 0xFF }) >= 0,
            "EqIdVal(0FE7) operand rewritten to 0xFFFF");
        Assert.True(blob.AsSpan(0, blob.Length).IndexOf(new byte[] { 0x12, 0x06, 0xB8, 0x10, 0x00, 0x00 }) >= 0,
            "EqIdVal(10B8) left untouched (the And was already falsified via 10B3)");
        Assert.True(blob.AsSpan(0, blob.Length).IndexOf(new byte[] { 0xB8, 0x60, 0xE3, 0x16, 0x00 }) >= 0,
            "clamp immediate rewritten to 150 MHz (0x0016E360)");
        Assert.True(blob.AsSpan(0, blob.Length).IndexOf(new byte[] { 0xB8, 0xFF, 0xB4, 0x0F, 0x00 }) < 0,
            "old 102.9375 MHz clamp immediate gone");

        // the model's own plan op carries the edited Setup blob
        var blobOp = res.Plan.Operations.First(o => o.Description.StartsWith("Setup IFR/String edits"));
        Assert.True(blobOp.NewBytes.SequenceEqual(blob), "model plan op carries the edited Setup blob");

    }

    [Fact]
    public void Preview_NotApplicable_WithoutAsrockOrClampOrWithNonPureCondition()
    {
        var recipe = new AsrockZ490BclkUnlockRecipe();

        var notAsrock = recipe.Preview(MakeImage(BuildModel(), asrock: false));
        Assert.False(notAsrock.IsApplicable, "non-ASRock image must be N/A");
        Assert.True(notAsrock.Summary.Contains("ASRock"), notAsrock.Summary);

        var noClamp = recipe.Preview(MakeImage(BuildModel(withClamp: false)));
        Assert.True(noClamp.IsApplicable, "IFR + FSP pattern alone still applies (clamp step skipped)");
        Assert.True(!noClamp.Summary.Contains("clamp"), "no clamp claim when the clamp pattern is absent: " + noClamp.Summary);
        Assert.True(!noClamp.PlannedSteps.Any(x => x.Contains("clamp", StringComparison.OrdinalIgnoreCase)), "no clamp step");

        // Not(..) inside the SuppressIf condition -> impure expression -> that scope is skipped; the clean
        // GrayOutIf scope still applies (1 scope, 1 operand) and the 10B3 term must stay untouched.
        var notModel = BuildModel(withNot: true);
        var withNot = recipe.Preview(MakeImage(notModel));
        Assert.True(withNot.IsApplicable, withNot.Summary);
        Assert.True(withNot.Summary.Contains("1 IFR scope(s)"), withNot.Summary);
        Assert.True(withNot.Summary.Contains("0 SuppressIf") && withNot.Summary.Contains("1 GrayOutIf"), withNot.Summary);
        var notPlan = recipe.BuildPlan(MakeImage(notModel));
        Assert.True(notPlan.Success, notPlan.Error ?? "plan with Not scope");
        byte[] notBlob = notModel.GetSetupBlobSnapshot();
        Assert.True(notBlob.AsSpan(0, notBlob.Length).IndexOf(new byte[] { 0x12, 0x86, 0xB3, 0x10, 0x00, 0x00 }) >= 0,
            "Not-guarded 10B3 comparison must remain untouched");

        var res = recipe.BuildPlan(MakeImage(BuildModel(), asrock: false));
        Assert.False(res.Success, "BuildPlan must refuse non-ASRock images");
    }
}
