using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Regressions for the 2026-12-30 recipes QC pass (research/full-qc-2026-12-30-recipes.md R1-R5):
///  - R1: Z490 AQUA 1.90/2.10 (and Taichi/Steel Legend/Extreme4) BCLK clamp is the
///    <c>41 81 B8 disp32 cmpImm32 ... 41 C7 80 disp32 storeImm32</c> form; both immediates must be raised
///    to 0x16E361 (compare) / 0x16E360 (store).
///  - R2: the gate requires a positive Z490 / Comet Lake identity (<c>$CMLFSP$</c> or Z490 board string);
///    ASRock Z390 / Z590 / Z97 shaped images are N/A.
///  - R3: partial-apply reporting - only changed template bytes are listed, no FspInitPreMem claim when
///    its patterns are absent, and a missing clamp emits a warning; post-apply previews report
///    "already applied" (with the missing-clamp note) instead of "no pattern found".
///  - R4: Supermicro M12SWA-TF (WRX80 / sWRX8, filename carries no "WRX80") is vetoed for the EPYC recipes.
/// </summary>
public sealed class QcFix20261230RecipesTests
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
            d[10] = 0x00;
            d[11] = sizeFlag;
            d[12 + size] = 0xFF;
            d[12 + 2 * size] = 0x01;
            Op(0x07, true, d);
        }

        public void OneOf(ushort qid, ushort psid, ushort hsid, ushort vsid, ushort off, params (ushort TextId, byte Value)[] opts)
        {
            var d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0), psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), off);
            Op(0x05, true, d);
            foreach (var (textId, value) in opts)
            {
                var od = new byte[5];
                BinaryPrimitives.WriteUInt16LittleEndian(od.AsSpan(0), textId);
                od[4] = value;
                Op(0x09, false, od);
            }
            Op(0x29, false);
        }

        public void Default()
        {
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

    /// <summary>Z490 BCLK IFR: hidden 8-bit helper 0x1105 (SystemAccess) + GrayOutIf around "BCLK Frequency".
    /// With <paramref name="dead"/> the EqIdVal operand is already 0xFFFF (applied image).</summary>
    private static byte[] BuildZ490Ifr(bool dead = false)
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
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18), 0x400);
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        b.Op(0x24, false, vs);

        b.Op(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });
        b.Numeric(0x1105, 0, 0, 1, 0x10, 0);
        b.Op(0x29, false);

        b.Op(0x19, true);
        b.EqIdVal(0x1105, (ushort)(dead ? 0xFFFF : 1));
        b.Numeric(0x2AB4, 1, 2, 1, 0x837, 2);
        b.Default();
        b.Op(0x29, false);
        b.Op(0x29, false);

        b.Op(0x29, false);
        b.Op(0x29, false);
        return b.ToPackage();
    }

    private static byte[] ClampFormA()
    {
        return new byte[]
        {
            0xB9, 0x94, 0x01, 0x00, 0x00, 0x0F, 0x32,
            0x48, 0x8B, 0x4D, 0xD7, 0x48, 0xC1, 0xE2, 0x20,
            0x48, 0x0B, 0xC2, 0x48, 0x8B, 0xF8,
            0xB8, 0xFF, 0xB4, 0x0F, 0x00,
            0x48, 0xC1, 0xEF, 0x11, 0x40, 0x80, 0xE7, 0x07, 0x40, 0x80, 0xFF, 0x07,
        };
    }

    private static byte[] ClampFormC(bool patched)
    {
        byte[] cmpImm = patched ? new byte[] { 0x61, 0xE3, 0x16, 0x00 } : new byte[] { 0x00, 0xB5, 0x0F, 0x00 };
        byte[] storeImm = patched ? new byte[] { 0x60, 0xE3, 0x16, 0x00 } : new byte[] { 0xFF, 0xB4, 0x0F, 0x00 };
        var seq = new List<byte>
        {
            0xB9, 0x94, 0x01, 0x00, 0x00, 0x0F, 0x32,
            0x4C, 0x8B, 0x45, 0xD7, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x0B, 0xC2, 0x48, 0x8B, 0xD8,
            0x48, 0xC1, 0xEB, 0x11, 0x80, 0xE3, 0x07, 0x45, 0x38, 0xB0, 0xAB, 0x08, 0x00, 0x00,
            0x75, 0x1D, 0x80, 0xFB, 0x07, 0x74, 0x18,
            0x41, 0x81, 0xB8, 0x10, 0x08, 0x00, 0x00,
        };
        seq.AddRange(cmpImm);
        seq.AddRange(new byte[] { 0x72, 0x0B, 0x41, 0xC7, 0x80, 0x10, 0x08, 0x00, 0x00 });
        seq.AddRange(storeImm);
        return seq.ToArray();
    }

    private static byte[] FspInitPat1 =>
        new byte[] { 0x0F, 0xB6, 0x87, 0xE2, 0x01, 0x00, 0x00, 0x03, 0xC0, 0x33, 0x43, 0x1C, 0x83, 0xE0, 0x02, 0x31, 0x43, 0x1C };

    private static byte[] FspInitPat2 =>
        new byte[] { 0x0F, 0xB6, 0x87, 0xF0, 0x01, 0x00, 0x00, 0xC1, 0xE0, 0x13, 0x33, 0x43, 0x1C, 0x25, 0x00, 0x00, 0x08, 0x00, 0x31, 0x43, 0x1C };

    private static UefiSetupModel BuildZ490Model(string clampForm = "C", bool clampPatched = false, bool dead = false)
    {
        byte[] pkg = BuildZ490Ifr(dead);
        byte[] blob = clampForm switch
        {
            "A" => pkg.Concat(ClampFormA()).ToArray(),
            "C" => pkg.Concat(ClampFormC(clampPatched)).ToArray(),
            _ => pkg,
        };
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
                [1] = "BCLK Frequency",
                [2] = "",
            },
        };

        return new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio, "synthetic z490 bclk",
            blob, -1, 0, null,
            new List<StringPackageRec> { sp },
            new List<FormPackageRec> { fr });
    }

    private static byte[] BuildZ490Raw(
        bool asrock = true,
        string? fspMarker = "$CMLFSP$",
        bool z490String = true,
        string? generationMarker = null,
        int template1E2 = 0,
        int template1F0 = 1,
        bool fspInit = false)
    {
        var raw = new byte[0x400];
        Array.Fill(raw, (byte)0xCC);
        if (asrock) Encoding.ASCII.GetBytes("ASRock").CopyTo(raw, 0);
        if (fspMarker != null) Encoding.ASCII.GetBytes(fspMarker).CopyTo(raw, 0x20);
        if (z490String) Encoding.ASCII.GetBytes("Z490").CopyTo(raw, 0x30);
        if (generationMarker != null) Encoding.ASCII.GetBytes(generationMarker).CopyTo(raw, 0x40);
        Encoding.ASCII.GetBytes("CMLUPD_M").CopyTo(raw, 0x200);
        raw[0x200 + 0x1E2] = (byte)template1E2;
        raw[0x200 + 0x1F0] = (byte)template1F0;
        if (fspInit)
        {
            FspInitPat1.CopyTo(raw, 0x100);
            FspInitPat2.CopyTo(raw, 0x140);
        }
        return raw;
    }

    /// <summary>EPYC server-shaped Setup model: AmdSetup CBS varstore + xGMI/SEV-SNP marker + cTDP/PPL and NPS knobs.</summary>
    private static UefiSetupModel BuildAmdServerModel()
    {
        var b = new IfrBuilder();

        var fs = new byte[20];
        FormSetGuid.TryWriteBytes(fs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(18), 1);
        b.Op(0x0E, true, fs);

        byte[] vsName = Encoding.ASCII.GetBytes("AmdSetup\0");
        var vs = new byte[20 + vsName.Length];
        UefiGuids.AmdCbsVarGuid.TryWriteBytes(vs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18), 0x400);
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        b.Op(0x24, false, vs);

        b.Op(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });
        b.OneOf(0x2001, 1, 0, 1, 0x390, (11, 0), (12, 1));       // SEV-SNP Support
        b.OneOf(0x2002, 3, 0, 1, 0x39F, (7, 0), (8, 1));         // TDP Control
        b.OneOf(0x2003, 4, 0, 1, 0x3A4, (7, 0), (8, 1));         // Package Power Limit Control
        b.OneOf(0x2004, 5, 0, 1, 0xE8, (9, 1), (10, 4));         // NUMA Nodes Per Socket
        b.OneOf(0x2005, 6, 0, 1, 0xEF, (11, 0), (12, 1));        // ACPI SRAT L3 Cache As NUMA Domain
        b.Op(0x29, false);
        b.Op(0x29, false);
        var pkg = b.ToPackage();

        var fr = new FormPackageRec
        {
            Offset = 0,
            Length = pkg.Length,
            Ops = IfrOps.ParseOperations(pkg, 4, pkg.Length),
        };
        foreach (var op in fr.Ops) IfrParsers.TryParseFields(pkg, op);

        var sp = new StringPackageRec
        {
            Offset = 0, Length = 0, Language = "en-US",
            Map = new Dictionary<ushort, string>
            {
                [1] = "SEV-SNP Support", [2] = "xGMI Link Configuration", [3] = "TDP Control",
                [4] = "Package Power Limit Control", [5] = "NUMA Nodes Per Socket",
                [6] = "ACPI SRAT L3 Cache As NUMA Domain",
                [7] = "Auto", [8] = "Manual", [9] = "NPS1", [10] = "NPS4",
                [11] = "Disabled", [12] = "Enabled",
            },
        };

        return new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio, "synthetic epyc server",
            pkg, -1, 0, null,
            new List<StringPackageRec> { sp },
            new List<FormPackageRec> { fr });
    }

    private sealed class StubImage : IFirmwareImage
    {
        public string SourceName { get; init; } = "synthetic.rom";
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

    private static StubImage MakeImage(UefiSetupModel model, byte[] raw, string name = "synthetic.rom") =>
        new() { RawBytes = raw, Setup = model, SourceName = name };

    private static int IndexOf(byte[] hay, byte[] needle) =>
        hay.AsSpan().IndexOf(needle);

    // ---- tests ----------------------------------------------------------------------------------

    [Fact]
    public void QcFix20261230Recipes_R1_ClampFormC_PatchesCompareAndStore_AndReportsPartialFsp()
    {
        // Z490 AQUA 1.90/2.10 shape: IFR GrayOutIf + cmp/mov clamp form, template 0x1E2 already 0 / 0x1F0 0->1,
        // no FspInitPreMem field-map patterns.
        var model = BuildZ490Model(clampForm: "C", clampPatched: false);
        var raw = BuildZ490Raw(template1E2: 0, template1F0: 0, fspInit: false);
        var img = MakeImage(model, raw);
        var recipe = new AsrockZ490BclkUnlockRecipe();

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Summary.Contains("clamp 102.9375 -> 150 MHz"), "summary: " + prev.Summary);
        Assert.True(prev.Summary.Contains("FSP-M UPD template 0x1F0 -> 1"), "template summary: " + prev.Summary);
        Assert.True(!prev.Summary.Contains("0x1E2 -> 0"), "0x1E2 is already 0 and must not be claimed: " + prev.Summary);
        Assert.True(!prev.Summary.Contains("FspInitPreMem"), "no FspInitPreMem claim when patterns are absent: " + prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("compare immediate FB500 -> 16E361") && s.Contains("store immediate FB4FF -> 16E360")),
            "clamp step names both compare and store immediates: " + string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("0x1F0 -> 1") && !s.Contains("0x1E2")),
            "template step must name only the byte that changes: " + string.Join(" | ", prev.PlannedSteps));
        Assert.True(!prev.PlannedSteps.Any(s => s.Contains("FspInitPreMem")), "no FspInitPreMem planned step");
        Assert.True(prev.Warnings.Any(w => w.Contains("FspInitPreMem") && w.Contains("template-only")),
            "template-only warning present: " + string.Join(" | ", prev.Warnings));

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.Operations.Count == 2,
            $"expected 2 ops (Setup blob + template byte 0x1F0), got {res.Plan.Operations.Count}: {res.Summary}");
        Assert.True(res.Summary.Contains("clamp: 2"), res.Summary);
        Assert.True(res.Summary.Contains("FSP-M UPD template: 1"), res.Summary);
        Assert.True(res.Summary.Contains("FspInitPreMem: 0"), res.Summary);

        byte[] blob = model.GetSetupBlobSnapshot();
        Assert.True(IndexOf(blob, new byte[] { 0x41, 0x81, 0xB8, 0x10, 0x08, 0x00, 0x00, 0x61, 0xE3, 0x16, 0x00 }) >= 0,
            "compare immediate rewritten to 0x0016E361");
        Assert.True(IndexOf(blob, new byte[] { 0x41, 0xC7, 0x80, 0x10, 0x08, 0x00, 0x00, 0x60, 0xE3, 0x16, 0x00 }) >= 0,
            "store immediate rewritten to 0x0016E360");
        Assert.True(IndexOf(blob, new byte[] { 0x41, 0x81, 0xB8, 0x10, 0x08, 0x00, 0x00, 0x00, 0xB5, 0x0F, 0x00 }) < 0,
            "old 0xFB500 compare immediate gone");
        Assert.True(IndexOf(blob, new byte[] { 0x41, 0xC7, 0x80, 0x10, 0x08, 0x00, 0x00, 0xFF, 0xB4, 0x0F, 0x00 }) < 0,
            "old 0xFB4FF store immediate gone");
    }

    [Fact]
    public void QcFix20261230Recipes_R3_AlreadyAppliedFormC_ReportsAppliedState()
    {
        var recipe = new AsrockZ490BclkUnlockRecipe();

        // Applied 1.90 image: IFR operand already 0xFFFF, cmp/mov clamp already at 150 MHz, template at target.
        var model = BuildZ490Model(clampForm: "C", clampPatched: true, dead: true);
        var raw = BuildZ490Raw(template1E2: 0, template1F0: 1, fspInit: false);
        var prev = recipe.Preview(MakeImage(model, raw));
        Assert.False(prev.IsApplicable, "already-applied image is N/A");
        Assert.True(prev.Summary.Contains("already applied"), prev.Summary);
        Assert.True(prev.Summary.Contains("1 IFR EqIdVal operand(s) already 0xFFFF"), prev.Summary);
        Assert.True(prev.Summary.Contains("clamp already at 150 MHz"), prev.Summary);
        Assert.True(!prev.Summary.Contains("No ASRock Z490 BCLK unlock pattern found"), prev.Summary);
        var res = recipe.BuildPlan(MakeImage(model, raw));
        Assert.False(res.Success);
        Assert.True((res.Error ?? "").Contains("already applied"), res.Error ?? "");

        // Applied IFR but no clamp pattern: must say so, never "no pattern found".
        var noClampModel = BuildZ490Model(clampForm: "none", dead: true);
        var noClampRaw = BuildZ490Raw(template1E2: 0, template1F0: 1, fspInit: false);
        var prev2 = recipe.Preview(MakeImage(noClampModel, noClampRaw));
        Assert.False(prev2.IsApplicable);
        Assert.True(prev2.Summary.Contains("already applied"), prev2.Summary);
        Assert.True(prev2.Summary.Contains("clamp pattern not found"), prev2.Summary);
        Assert.True(prev2.Summary.Contains("stock value"), prev2.Summary);
        Assert.True(!prev2.Summary.Contains("No ASRock Z490 BCLK unlock pattern found"), prev2.Summary);
    }

    [Fact]
    public void QcFix20261230Recipes_R1_R3_MissingClamp_WarnsAndDoesNotClaimClampEdit()
    {
        var model = BuildZ490Model(clampForm: "none", dead: false);
        var raw = BuildZ490Raw(template1E2: 1, template1F0: 0, fspInit: true);
        var img = MakeImage(model, raw);
        var recipe = new AsrockZ490BclkUnlockRecipe();

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(!prev.Summary.Contains("clamp"), "no clamp claim when the clamp pattern is absent: " + prev.Summary);
        Assert.True(!prev.PlannedSteps.Any(s => s.Contains("clamp", StringComparison.OrdinalIgnoreCase)),
            "no clamp planned step: " + string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.Warnings.Any(w => w.Contains("clamp pattern not found") && w.Contains("stock value")),
            "missing-clamp warning present: " + string.Join(" | ", prev.Warnings));
        Assert.True(prev.Summary.Contains("FSP-M UPD template 0x1E2 -> 0, 0x1F0 -> 1"), prev.Summary);
        Assert.True(prev.Summary.Contains("FspInitPreMem bit forcing (2 site(s))"), prev.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Summary.Contains("clamp: 0"), res.Summary);
        Assert.True(res.Warnings.Any(w => w.Contains("clamp pattern not found")),
            "BuildPlan carries the missing-clamp warning: " + string.Join(" | ", res.Warnings));
    }

    [Fact]
    public void QcFix20261230Recipes_R2_Gate_RequiresAsrockAndCometLakeIdentity()
    {
        var recipe = new AsrockZ490BclkUnlockRecipe();
        var model = BuildZ490Model(clampForm: "C", clampPatched: false);

        // Z390 / Z590 / Z97 shaped ASRock images: ASRock string + BCLK IFR layout but no Comet Lake identity.
        var negatives = new (string Label, byte[] Raw)[]
        {
            ("Z390", BuildZ490Raw(fspMarker: "$CFLFSP$", z490String: false, generationMarker: "Z390", template1E2: 0, template1F0: 0)),
            ("Z590", BuildZ490Raw(fspMarker: "$RKLFSP$", z490String: false, generationMarker: "Z590", template1E2: 0, template1F0: 0)),
            ("Z97", BuildZ490Raw(fspMarker: null, z490String: false, generationMarker: "Z97", template1E2: 0, template1F0: 0)),
        };
        foreach (var (label, raw) in negatives)
        {
            var prev = recipe.Preview(MakeImage(model, raw));
            Assert.False(prev.IsApplicable, $"{label} must be N/A: {prev.Summary}");
            Assert.True(prev.Summary.Contains("Comet Lake") && prev.Summary.Contains("Z490"),
                $"{label} reject text: {prev.Summary}");
            var res = recipe.BuildPlan(MakeImage(model, raw));
            Assert.False(res.Success, $"{label} BuildPlan must refuse");
        }

        // Either positive Comet Lake signal is enough (BCLK layout + ASRock vendor present).
        var viaFsp = recipe.Preview(MakeImage(model, BuildZ490Raw(fspMarker: "$CMLFSP$", z490String: false, template1E2: 0, template1F0: 0)));
        Assert.True(viaFsp.IsApplicable, viaFsp.Summary);
        var viaBoard = recipe.Preview(MakeImage(model, BuildZ490Raw(fspMarker: null, z490String: true, template1E2: 0, template1F0: 0)));
        Assert.True(viaBoard.IsApplicable, viaBoard.Summary);

        // Non-ASRock with the Comet Lake markers stays rejected.
        var nonAsrock = recipe.Preview(MakeImage(model, BuildZ490Raw(asrock: false)));
        Assert.False(nonAsrock.IsApplicable, nonAsrock.Summary);
        Assert.True(nonAsrock.Summary.Contains("ASRock"), nonAsrock.Summary);
    }

    [Fact]
    public void QcFix20261230Recipes_R4_SupermicroWrx80_EpycRecipesRejected()
    {
        var model = BuildAmdServerModel();
        var wrxRaw = new byte[0x200];
        Array.Fill(wrxRaw, (byte)0xCC);
        Encoding.ASCII.GetBytes("sWRX8").CopyTo(wrxRaw, 0x10);
        Encoding.ASCII.GetBytes("ChagallWS").CopyTo(wrxRaw, 0x30);

        // Supermicro WRX80 (M12SWA-TF): filename names no WRX80, raw carries sWRX8/ChagallWS.
        var sm = MakeImage(model, wrxRaw, "BIOS_M12SWA-TF-1C1C_20250717_2.4a_STDsp.bin");
        Assert.True(Am4Gates.IsHedtWorkstationPlatform(sm, model), "M12SWA filename must classify as HEDT");
        Assert.False(ServerGates.IsAmdServerPlatform(sm, model), "M12SWA must not be an EPYC server image");
        var ctdp = new EpycCtdpPplRecipe().Preview(sm);
        Assert.False(ctdp.IsApplicable, "epyc-ctdp-ppl must reject the Supermicro WRX80: " + ctdp.Summary);
        var nps = new EpycNpsTopologyRecipe().Preview(sm);
        Assert.False(nps.IsApplicable, "epyc-nps-topology must reject the Supermicro WRX80: " + nps.Summary);
        Assert.False(new EpycCtdpPplRecipe().BuildPlan(sm).Success);
        Assert.False(new EpycNpsTopologyRecipe().BuildPlan(sm).Success);

        // Raw WRX80 marker alone catches a renamed M12SWA image too.
        var renamed = MakeImage(model, wrxRaw, "download.rom");
        Assert.True(Am4Gates.IsHedtWorkstationPlatform(renamed, model), "raw sWRX8/ChagallWS marker must veto HEDT");
        Assert.False(ServerGates.IsAmdServerPlatform(renamed, model));

        // Positive control: same model on a normal EPYC server filename stays READY for both recipes.
        var srvRaw = new byte[0x200];
        Array.Fill(srvRaw, (byte)0xCC);
        var srv = MakeImage(model, srvRaw, "BIOS_H13SSL-1C7D_20260323_4.0_STDsp.bin");
        Assert.True(ServerGates.IsAmdServerPlatform(srv, model),
            "H13SSL-shaped model must stay an EPYC server; questions=" +
            string.Join(",", model.AllQuestions.Select(q => q.Name)) +
            $"; amd={RecipeSetupHelpers.IsAmdPlatform(srv, model)}, cbs={ServerGates.HasAmdCbsMarker(srv, model)}, " +
            $"epycMarker={model.AllQuestions.Any(q => Am5DeepGates.EpycMarker.IsMatch(q.Name))}, " +
            $"hedt={Am4Gates.IsHedtWorkstationPlatform(srv, model)}, am4={Am4Gates.IsAm4Platform(srv, model)}");
        Assert.True(new EpycCtdpPplRecipe().Preview(srv).IsApplicable);
        Assert.True(new EpycNpsTopologyRecipe().Preview(srv).IsApplicable);
    }
}
