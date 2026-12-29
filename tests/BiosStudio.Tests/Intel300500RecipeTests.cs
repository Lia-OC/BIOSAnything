using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Intel 100–500-series recipe wave (research/recipe-specs-intel-300-500.md §4 C1–C6):
/// uefi.intel-avx-ratio-offset, uefi.intel-core-ratio-limits, uefi.intel-vr-loadline,
/// uefi.intel-tvb-unlock, uefi.intel-overclocking-menu, uefi.intel-vrm-digi.
/// Synthetic ROMs carry a real Intel classic microcode FFS so the CPUID allow-list gate
/// (0x506E0/0x906E0/0xA0650/0xA0670) is exercised end-to-end; negatives cover AMD/AM5 (EFS wrap),
/// HEDT (SocketIioConfig varstore) and Z790 (0xB0670 CPUID).
/// </summary>
public sealed class Intel300500RecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string CpuSetup = "CpuSetup";
    private const string PchSetup = "PchSetup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const uint CpuRkl = 0x000A0670; // Rocket Lake (Z590/B560/H570)
    private const uint CpuCfl = 0x000906E0; // Coffee Lake (Z390)
    private const uint CpuSkl = 0x000506E0; // Skylake (Z170/Z270)
    private const uint CpuZ790 = 0x000B0670; // Raptor Lake — must be rejected

    private static readonly string[] AllRecipeIds =
    [
        "uefi.intel-avx-ratio-offset",
        "uefi.intel-core-ratio-limits",
        "uefi.intel-vr-loadline",
        "uefi.intel-tvb-unlock",
        "uefi.intel-overclocking-menu",
        "uefi.intel-vrm-digi",
    ];

    private enum QKind { OneOf, Numeric, Submenu }

    private sealed record TestQ(
        string VarStore, string Name, string[] Options, int Min = 0, int Max = 0, int Step = 1, int Def = 0,
        bool Hidden = false, QKind Kind = QKind.OneOf, string Form = "Advanced");

    private static TestQ OneOf(string vs, string name, string[] options, bool hidden = false, string form = "Advanced", string? vsOverride = null, int def = 0) =>
        new(vsOverride ?? vs, name, options, Def: def, Hidden: hidden, Kind: QKind.OneOf, Form: form);

    private static TestQ Num(string vs, string name, int max, int min = 0, int def = 0, bool hidden = false, string form = "Advanced") =>
        new(vs, name, [], Min: min, Max: max, Def: def, Hidden: hidden, Kind: QKind.Numeric, Form: form);

    private static TestQ Sub(string name, bool hidden = false, string form = "Advanced") =>
        new(Setup, name, [], Hidden: hidden, Kind: QKind.Submenu, Form: form);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "intel300500.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var r = Recipe(id);
        return r is IParameterizedModRecipe pr && prms.Length > 0
            ? pr.Preview(img, prms.ToDictionary(p => p.K, p => p.V))
            : r.Preview(img);
    }

    private static ModRecipeResult PlanOf(UefiFirmwareImage img, string id, params (string K, string V)[] prms)
    {
        var r = Recipe(id);
        var pd = prms.Length > 0 ? prms.ToDictionary(p => p.K, p => p.V) : null;
        return r is IParameterizedModRecipe pr ? pr.BuildPlan(img, pd) : r.BuildPlan(img);
    }

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "intel300500_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> FindAll(UefiFirmwareImage img, string name) =>
        img.Setup!.AllQuestions
            .Where(x => x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.VarRef?.ByteOffset ?? 0)
            .ToList();

    private static SetupQuestion Find(UefiFirmwareImage img, string name, int occurrence = 0)
    {
        var qs = FindAll(img, name);
        Assert.True(qs.Count > occurrence, $"question '{name}' #{occurrence} not found. Available: "
            + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}+0x{x.VarRef?.ByteOffset:X}")));
        return qs[occurrence];
    }

    private static long Def(UefiFirmwareImage img, string name, int occurrence = 0)
    {
        var q = Find(img, name, occurrence);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    // ---------------------------------------------------------------- synthetic ROM builder (OneOf + Numeric + Submenu + microcode)

    private static byte[] MicrocodeBlob(uint cpuId, int size = 0x400)
    {
        byte[] mc = new byte[size];
        mc[0] = 0x01;            // HeaderVersion
        mc[1] = 0x20;            // UpdateRevision
        mc[2] = 0x25; mc[3] = 0x20; // Date
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(4, 4), cpuId);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), 1); // LoaderRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), 0x01); // PlatformFlags
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 0x30); // DataStart (classic)
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), (uint)(size - 0x30));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), (uint)size);
        for (int i = 0x30; i < size; i++) mc[i] = (byte)((i + 0x20) & 0xFF);
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(8, 4), unchecked(0u - sum));
        return mc;
    }

    private static byte[] BuildRom(params TestQ[] questions) => BuildRom(questions, CpuRkl, withMicrocode: true);

    private static byte[] BuildRom(TestQ[] questions, uint cpuId, bool withMicrocode)
    {
        var vsOrder = new List<string>();
        var formOrder = new List<string>();
        foreach (var q in questions)
        {
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
            if (!formOrder.Any(f => f.Equals(q.Form, StringComparison.OrdinalIgnoreCase))) formOrder.Add(q.Form);
        }
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);
        ushort FormId(string f) => (ushort)(0x2710 + formOrder.FindIndex(x => x.Equals(f, StringComparison.OrdinalIgnoreCase)));

        var strs = new List<string> { "Intel300500 Setup" };
        var formTitleIds = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in formOrder) { formTitleIds[f] = (ushort)(strs.Count + 1); strs.Add(f); }

        var qMeta = new List<(ushort NameId, ushort HelpId, ushort[] OptIds, int[] OptVals)>();
        foreach (var q in questions)
        {
            ushort ni = (ushort)(strs.Count + 1); strs.Add(q.Name);
            ushort hi = (ushort)(strs.Count + 1); strs.Add("help");
            var ids = new List<ushort>();
            var vals = new List<int>();
            for (int j = 0; j < q.Options.Length; j++)
            {
                ids.Add((ushort)(strs.Count + 1)); strs.Add(q.Options[j]);
                vals.Add(j);
            }
            qMeta.Add((ni, hi, ids.ToArray(), vals.ToArray()));
        }

        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var s in strs)
        {
            sm.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            sm.Write(u, 0, u.Length);
        }
        sm.WriteByte(0x00); sm.WriteByte(0x00);
        byte[] strPkg = sm.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);

        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            ops.WriteByte(code);
            ops.WriteByte((byte)((2 + (data?.Length ?? 0)) | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            Guid g = vn.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase) ? UefiGuids.SocketMemoryConfigGuid
                : vn.Equals("SocketIioConfig", StringComparison.OrdinalIgnoreCase) ? UefiGuids.SocketIioConfigGuid
                : vn.Equals(Ocmr, StringComparison.OrdinalIgnoreCase) ? UefiGuids.OcmrSettingsVarGuid
                : vn.Equals(Setup, StringComparison.OrdinalIgnoreCase) ? UefiGuids.AmiSetupVarGuid
                : new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32");
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            g.TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }

        ushort qid = 0x10;
        for (int fi = 0; fi < formOrder.Count; fi++)
        {
            string form = formOrder[fi];
            byte[] formData = new byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(0, 2), FormId(form));
            BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(2, 2), formTitleIds[form]);
            Emit(0x01, true, formData);

            for (int i = 0; i < questions.Length; i++)
            {
                var q = questions[i];
                if (!q.Form.Equals(form, StringComparison.OrdinalIgnoreCase)) continue;
                var m = qMeta[i];
                ushort qidCur = qid++;
                ushort varOff = (ushort)(0x10 + i);

                if (q.Hidden) Emit(0x0A, true, new byte[] { 0x46, 0x02 }); // SuppressIf TRUE

                if (q.Kind == QKind.Submenu)
                {
                    byte[] refData = new byte[13];
                    BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(refData.AsSpan(11, 2), FormId(form));
                    Emit(0x0F, false, refData);
                }
                else if (q.Kind == QKind.Numeric)
                {
                    bool word = q.Max > 255 || q.Min > 255 || q.Min < 0;
                    byte flags = (byte)(word ? 1 : 0);
                    int g = word ? 2 : 1;
                    byte[] d = new byte[12 + 3 * g];
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), VsId(q.VarStore));
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
                    d[10] = 0x00; // QFlags
                    d[11] = flags;
                    if (word)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12, 2), (ushort)q.Min);
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14, 2), (ushort)q.Max);
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16, 2), (ushort)q.Step);
                    }
                    else
                    {
                        d[12] = (byte)q.Min; d[13] = (byte)q.Max; d[14] = (byte)q.Step;
                    }
                    Emit(0x07, true, d);

                    byte[] def = new byte[word ? 5 : 4];
                    BinaryPrimitives.WriteUInt16LittleEndian(def.AsSpan(0, 2), 0x0000); // Optimal default id
                    def[2] = (byte)(word ? 0x01 : 0x00); // type tag: U16 / U8
                    if (word) BinaryPrimitives.WriteUInt16LittleEndian(def.AsSpan(3, 2), (ushort)q.Def);
                    else def[3] = (byte)q.Def;
                    Emit(0x5B, false, def);
                    Emit(0x29, false);
                }
                else
                {
                    byte[] d = new byte[15];
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), VsId(q.VarStore));
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
                    d[10] = 0x00; d[11] = 0x00;      // QFlags, Flags (byte group)
                    d[12] = 0x00; d[13] = 0xFF; d[14] = 0x00; // min 0, max 255, step 0
                    Emit(0x05, true, d);
                    for (int j = 0; j < m.OptIds.Length; j++)
                        Emit(0x09, false, new byte[] { (byte)(m.OptIds[j] & 0xFF), (byte)(m.OptIds[j] >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0x00, (byte)j });
                    Emit(0x29, false);
                }

                if (q.Hidden) Emit(0x29, false);
            }
            Emit(0x29, false); // End Form
        }
        Emit(0x29, false); // End FormSet

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");

        var files = new List<byte[]> { setupFfs };
        if (withMicrocode)
        {
            byte[] mcFfs = FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, MicrocodeBlob(cpuId), useDataChecksum: true);
            files.Add(mcFfs);
        }

        int fvLen = 0x8000;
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

    private static byte[] WrapAmdEfs(byte[] fvBytes)
    {
        byte[] rom = new byte[0x24000 + fvBytes.Length];
        Array.Fill(rom, (byte)0xFF);
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000);
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, 0x21000);
        BinaryCursor.WriteU32LE(rom, 0x21008, 1);
        rom[0x21010] = 0x00;
        BinaryCursor.WriteU32LE(rom, 0x21014, 0x100);
        BinaryCursor.WriteU64LE(rom, 0x21018, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x21000, 32));
        Buffer.BlockCopy(fvBytes, 0, rom, 0x24000, fvBytes.Length);
        return rom;
    }

    // ---------------------------------------------------------------- fixtures

    private static TestQ[] AvxQuestions() =>
    [
        OneOf(Ocmr, "AVX Instruction Core Ratio Negative Offset", ["Auto", "User Specify"], hidden: true),
        Num(Ocmr, "AVX Instruction Core Ratio Negative Offset Value", 31, hidden: true),
        Num(CpuSetup, "AVX2 Ratio Offset to per-core Ratio Limit", 31),
        Num(CpuSetup, "AVX2 Voltage Guardband Scale Factor", 200),
        OneOf(Ocmr, "AVX2 Voltage Guardband Scale Factor", ["Auto", "User Specify"], hidden: true),
        Num(Ocmr, "AVX2 Voltage Guardband Scale Factor Value", 199, hidden: true),
    ];

    private static TestQ[] RatioQuestions() =>
    [
        OneOf(Ocmr, "CPU Core Ratio", ["Auto", "Sync All Cores", "By Core Usage", "AI Optimized"], hidden: true),
        OneOf(CpuSetup, "Per Core Ratio Override", ["Disabled", "Enabled"]),
        Num(CpuSetup, "  Core 0 Max Ratio", 120),
        Num(CpuSetup, "  Core 1 Max Ratio", 120),
        Num(CpuSetup, "Turbo Ratio Limit Core0", 255),
        Num(CpuSetup, "Turbo Ratio Limit Ratio0 (TRLR)", 83),
        OneOf(CpuSetup, "Core Ratio Extension Mode", ["Disabled", "Enabled"], hidden: true),
    ];

    private static TestQ[] VrQuestions() =>
    [
        OneOf(CpuSetup, "VR Config Enable", ["Disabled", "Enabled"]),
        Num(CpuSetup, "AC Loadline", 62500, hidden: true),
        Num(CpuSetup, "AC Loadline", 6249, hidden: true),
        Num(CpuSetup, "DC Loadline", 62500, hidden: true),
        Num(CpuSetup, "VR Voltage Limit", 7999, hidden: true),
    ];

    private static TestQ[] TvbQuestions() =>
    [
        Sub("Thermal Velocity Boost", hidden: true),
        OneOf(Ocmr, "Overclocking TVB", ["Auto", "Disabled", "Enabled", "+1Boost Profile", "+2Boost Profile"], form: "Thermal Velocity Boost"),
        OneOf(Ocmr, "TVB Voltage Optimizations", ["Auto", "Disabled", "Enabled"], form: "Thermal Velocity Boost"),
        OneOf(CpuSetup, "TVB Voltage Optimizations", ["Disabled", "Enabled"], form: "Processor"),
        OneOf(Ocmr, "V-Max Stress", ["Auto", "Disabled", "Enabled"], form: "Thermal Velocity Boost"),
        OneOf(Ocmr, "TVB Ratio Clipping", ["Auto", "Disabled", "Enabled"], hidden: true, form: "Internal CPU Power Management"),
        Num(CpuSetup, "TVB Temperature Threshold 0 (degrees C)", 100, def: 70, hidden: true, form: "Processor"),
        Num(CpuSetup, "TVB Temperature Threshold 1 (degrees C)", 100, def: 100, hidden: true, form: "Processor"),
        OneOf(Ocmr, "1-Core Active", ["Auto", "Disabled", "Enabled"], hidden: true, form: "Thermal Velocity Boost"),
        Num(Ocmr, "Ratio Offset", 31, form: "Thermal Velocity Boost"),
    ];

    private static TestQ[] OcmQuestions() =>
    [
        Sub("OverClocking Performance Menu", hidden: true),
        OneOf(CpuSetup, "OverClocking Feature", ["Disabled", "Enabled"]),
        OneOf(CpuSetup, "Unlimited ICCMAX", ["Disabled", "Enabled"], hidden: true),
        Num(CpuSetup, "Per-core HT Disable", 511, hidden: true),
        OneOf(CpuSetup, "BCLK Aware Adaptive Voltage", ["Disabled", "Enabled"], hidden: true),
        OneOf(PchSetup, "WDT Enable", ["Enabled", "Disabled"]),
    ];

    private static TestQ[] VrmQuestions() =>
    [
        OneOf(Ocmr, "CPU Current Capability", ["Auto", "100%", "110%", "120%", "130%", "140%"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Power Duty Control", ["T.Probe", "Extreme"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU VRM Switching Frequency", ["Auto", "Manual"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "Fixed CPU VRM Switching Frequency(KHz)", ["300KHz", "400KHz", "500KHz", "600KHz", "700KHz", "800KHz"], def: 2, hidden: true, form: "DIGI+ VRM"),
        Num(Ocmr, "CPU Power Thermal Control", 145, min: 125, def: 125, hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU VRM Thermal Control", ["Auto", "Disabled", "Enabled"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Graphics Load-line Calibration", ["Auto", "Level 1", "Level 2", "Level 3", "Level 4:Recommended for OC", "Level 5"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Graphics Current Capability", ["Auto", "100%", "140%"], hidden: true, form: "DIGI+ VRM"),
    ];

    private static TestQ[] AllQuestions() =>
        [.. AvxQuestions(), .. RatioQuestions(), .. VrQuestions(), .. TvbQuestions(), .. OcmQuestions(), .. VrmQuestions()];

    // ---------------------------------------------------------------- registration + gate

    [Fact]
    public void Intel300500_Recipes_AreRegisteredWithUniqueIds_AndDefaultUnlockOnly()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var id in AllRecipeIds)
        {
            var r = recipes.FirstOrDefault(x => x.Id == id);
            Assert.True(r != null, $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var pr = (IParameterizedModRecipe)r!;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"),
                $"{id} must default to Mode=UnlockOnly");
        }
    }

    [Fact]
    public void Intel300500_Gate_AcceptsAllNineFamilies_RejectsAmdAm5HedtAndZ790()
    {
        byte[] positive = BuildRom(AllQuestions(), CpuRkl, withMicrocode: true);
        foreach (var id in AllRecipeIds)
        {
            var prev = PreviewOf(positive, id);
            Assert.True(prev.IsApplicable, $"{id} should apply on the Rocket Lake synthetic ROM: {prev.Summary}");
        }

        // Coffee Lake / Skylake CPUID masks are also accepted.
        Assert.True(PreviewOf(BuildRom(AvxQuestions(), CpuCfl, true), "uefi.intel-avx-ratio-offset").IsApplicable);
        Assert.True(PreviewOf(BuildRom(AvxQuestions(), CpuSkl, true), "uefi.intel-avx-ratio-offset").IsApplicable);

        // AMD / AM5 (EFS $PSP container): every recipe must reject.
        byte[] amd = WrapAmdEfs(positive);
        foreach (var id in AllRecipeIds)
        {
            var prev = PreviewOf(amd, id);
            Assert.False(prev.IsApplicable, $"{id} must reject AMD/AM5: {prev.Summary}");
        }

        // HEDT / server fingerprint: SocketIioConfig varstore present.
        byte[] hedt = BuildRom([.. AllQuestions(), OneOf(Setup, "Hyper-Threading", ["Enabled", "Disabled"]),
            new TestQ("SocketIioConfig", "VT-d", ["Disabled", "Enabled"], Kind: QKind.OneOf)], CpuRkl, true);
        foreach (var id in AllRecipeIds)
        {
            var prev = PreviewOf(hedt, id);
            Assert.False(prev.IsApplicable, $"{id} must reject SocketIioConfig HEDT: {prev.Summary}");
        }

        // Z790 / Raptor Lake CPUID (0xB0670) is outside the allow-list.
        byte[] z790 = BuildRom(AllQuestions(), CpuZ790, withMicrocode: true);
        foreach (var id in AllRecipeIds)
        {
            var prev = PreviewOf(z790, id);
            Assert.False(prev.IsApplicable, $"{id} must reject Z790 CPUID 0xB0670: {prev.Summary}");
        }

        // No microcode at all -> gate fails closed.
        byte[] noUcode = BuildRom(AvxQuestions(), CpuRkl, withMicrocode: false);
        Assert.False(PreviewOf(noUcode, "uefi.intel-avx-ratio-offset").IsApplicable);
    }

    // ---------------------------------------------------------------- AVX

    [Fact]
    public void IntelAvxRatioOffset_PreviewIsPureUnhide_AndApplyWritesTextResolvedDefaults()
    {
        byte[] rom = BuildRom(AvxQuestions());

        var prev = PreviewOf(rom, "uefi.intel-avx-ratio-offset");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 6", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.RuntimeCommands.Count == 6, $"expected 6 runtime commands, got {prev.RuntimeCommands.Count}");
        Assert.Contains("setup_var_cv", prev.RuntimeCommands[0]);
        // QC 2026-12-29 (F7): the selector lives in VARSTORE_OCMR_SETTINGS_NAME, not the AMI Setup store -> no amisetupwriter.
        Assert.DoesNotContain("amisetupwriter", prev.RuntimeCommands[0]);

        // UnlockOnly with params supplied: defaults stay untouched.
        var unlock = ApplyAndReload(rom, "uefi.intel-avx-ratio-offset", ("Avx2Offset", "3"), ("Mode", "UnlockOnly"));
        Assert.Equal(0, Def(unlock, "AVX Instruction Core Ratio Negative Offset"));
        Assert.Equal(0, Def(unlock, "AVX Instruction Core Ratio Negative Offset Value"));

        // Apply: selector -> User Specify (resolved by text), value numerics -> 3, guardband untouched.
        var after = ApplyAndReload(rom, "uefi.intel-avx-ratio-offset",
            ("Mode", "Apply"), ("Avx2Offset", "3"), ("Avx2Guardband", "150"));
        Assert.Equal(1, Def(after, "AVX Instruction Core Ratio Negative Offset"));        // User Specify
        Assert.Equal(3, Def(after, "AVX Instruction Core Ratio Negative Offset Value")); // OCMR numeric
        Assert.Equal(3, Def(after, "AVX2 Ratio Offset to per-core Ratio Limit"));        // CpuSetup numeric
        var gbQs = FindAll(after, "AVX2 Voltage Guardband Scale Factor");
        Assert.True(gbQs.Count == 2, $"expected CpuSetup numeric + OCMR selector, got {gbQs.Count}");
        Assert.Equal(150, gbQs.First(q => q.Kind == SetupQuestionKind.Numeric).OptimalDefault);
        Assert.Equal(1, gbQs.First(q => q.Kind == SetupQuestionKind.OneOf).OptimalDefault); // User Specify

        // Clamp to each question's declared maxValue (OCMR value 0..199, CpuSetup 0..200).
        var clamped = ApplyAndReload(rom, "uefi.intel-avx-ratio-offset",
            ("Mode", "Apply"), ("Avx2Guardband", "999"));
        Assert.Equal(199, Def(clamped, "AVX2 Voltage Guardband Scale Factor Value"));
        var guardQs = FindAll(clamped, "AVX2 Voltage Guardband Scale Factor");
        Assert.Equal(200, guardQs.First(q => q.Kind == SetupQuestionKind.Numeric).OptimalDefault);
    }

    [Fact]
    public void IntelAvxRatioOffset_Z390OptionList_ResolvesByOptionTextNotValueArithmetic()
    {
        byte[] rom = BuildRom(
            OneOf(Ocmr, "AVX Instruction Core Ratio Negative Offset", ["Auto", "0", "1", "2", "3"], hidden: true),
            Num(CpuSetup, "AVX2 Ratio Offset", 31));

        var prev = PreviewOf(rom, "uefi.intel-avx-ratio-offset", ("Avx2Offset", "3"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2", prev.Summary);

        var after = ApplyAndReload(rom, "uefi.intel-avx-ratio-offset", ("Mode", "Apply"), ("Avx2Offset", "3"));
        Assert.Equal(4, Def(after, "AVX Instruction Core Ratio Negative Offset")); // option with TEXT "3" (raw value 4 = N+1)
        Assert.Equal(3, Def(after, "AVX2 Ratio Offset"));
    }

    // ---------------------------------------------------------------- core ratio limits

    [Fact]
    public void IntelCoreRatioLimits_SetsRatioAcrossNumerics_WithPerCoreAndSyncFlags()
    {
        byte[] rom = BuildRom(RatioQuestions());

        var prev = PreviewOf(rom, "uefi.intel-core-ratio-limits", ("Ratio", "50"), ("Cores", "All"), ("PerCore", "true"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 7", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("exported for 50/0x32", string.Join("|", prev.PlannedSteps));

        var after = ApplyAndReload(rom, "uefi.intel-core-ratio-limits",
            ("Mode", "Apply"), ("Ratio", "50"), ("Cores", "All"), ("PerCore", "true"), ("Sync", "SyncAll"), ("ExtensionMode", "true"));
        Assert.Equal(1, Def(after, "CPU Core Ratio"));                     // Sync All Cores
        Assert.Equal(1, Def(after, "Per Core Ratio Override"));            // Enabled
        Assert.Equal(1, Def(after, "Core Ratio Extension Mode"));          // Enabled
        Assert.Equal(50, Def(after, "Core 0 Max Ratio"));
        Assert.Equal(50, Def(after, "Core 1 Max Ratio"));
        Assert.Equal(50, Def(after, "Turbo Ratio Limit Core0"));           // TRLC (0..255)
        Assert.Equal(50, Def(after, "Turbo Ratio Limit Ratio0 (TRLR)"));   // TRLR (0..83)

        // Clamp per question: Core N Max Ratio max 120, TRLC max 255, TRLR max 83.
        var clamped = ApplyAndReload(rom, "uefi.intel-core-ratio-limits", ("Mode", "Apply"), ("Ratio", "200"));
        Assert.Equal(120, Def(clamped, "Core 0 Max Ratio"));
        Assert.Equal(200, Def(clamped, "Turbo Ratio Limit Core0"));
        Assert.Equal(83, Def(clamped, "Turbo Ratio Limit Ratio0 (TRLR)"));
    }

    [Fact]
    public void IntelCoreRatioLimits_CoresFilter_LimitsWriteToSelectedKnob()
    {
        byte[] rom = BuildRom(RatioQuestions());
        var after = ApplyAndReload(rom, "uefi.intel-core-ratio-limits", ("Mode", "Apply"), ("Ratio", "45"), ("Cores", "1"));
        Assert.Equal(0, Def(after, "Core 0 Max Ratio"));
        Assert.Equal(45, Def(after, "Core 1 Max Ratio"));
        Assert.Equal(0, Def(after, "Turbo Ratio Limit Core0"));
        Assert.Equal(0, Def(after, "Turbo Ratio Limit Ratio0 (TRLR)"));
    }

    // ---------------------------------------------------------------- VR loadline

    [Fact]
    public void IntelVrLoadline_UnhidesAndClampsPerBlockMax()
    {
        byte[] rom = BuildRom(VrQuestions());
        var prev = PreviewOf(rom, "uefi.intel-vr-loadline", ("AcLoadline", "1000"), ("DcLoadline", "1000"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 5", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);

        // 70000 exceeds both AC Loadline maxima: Core/IA block 62500, SA block 6249 -> clamped per question.
        var after = ApplyAndReload(rom, "uefi.intel-vr-loadline",
            ("Mode", "Apply"), ("AcLoadline", "70000"), ("DcLoadline", "1000"), ("VrVoltageLimit", "1500"));
        Assert.Equal(1, Def(after, "VR Config Enable"));                   // Enabled
        Assert.Equal(62500, Def(after, "AC Loadline", 0));                // lower offset = Core/IA-style block (max 62500)
        Assert.Equal(6249, Def(after, "AC Loadline", 1));                 // higher offset = SA-style block (max 6249)
        Assert.Equal(1000, Def(after, "DC Loadline"));
        Assert.Equal(1500, Def(after, "VR Voltage Limit"));
    }

    [Fact]
    public void IntelVrLoadline_RequiresVrConfigEnable()
    {
        byte[] rom = BuildRom(Num(CpuSetup, "AC Loadline", 62500, hidden: true), Num(CpuSetup, "DC Loadline", 62500, hidden: true));
        var prev = PreviewOf(rom, "uefi.intel-vr-loadline");
        Assert.False(prev.IsApplicable, prev.Summary);
    }

    // ---------------------------------------------------------------- TVB

    [Fact]
    public void IntelTvbUnlock_UnhidesFormAndSubmenu_AndMapsBoostProfileByText()
    {
        byte[] rom = BuildRom(TvbQuestions());
        var prev = PreviewOf(rom, "uefi.intel-tvb-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 10", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Unhide submenu 'Thermal Velocity Boost'")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.RuntimeCommands.Any(c => c.StartsWith("Thermal Velocity Boost:", StringComparison.Ordinal)),
            "submenu reference must not emit a runtime write to offset 0");

        var after = ApplyAndReload(rom, "uefi.intel-tvb-unlock",
            ("Mode", "Apply"), ("OverclockingTvb", "+1"), ("TvbVoltageOpt", "Enabled"),
            ("VmaxStress", "Disabled"), ("TvbTemp0", "80"), ("TvbTemp1", "90"));
        Assert.Equal(3, Def(after, "Overclocking TVB"));                    // "+1Boost Profile"
        Assert.Equal(2, Def(after, "TVB Voltage Optimizations", 0));        // OCMR 3-way copy -> Enabled
        Assert.Equal(1, Def(after, "TVB Voltage Optimizations", 1));        // CpuSetup 2-way copy -> Enabled
        Assert.Equal(1, Def(after, "V-Max Stress"));                        // Disabled
        Assert.Equal(0, Def(after, "TVB Ratio Clipping"));                  // untouched
        Assert.Equal(80, Def(after, "TVB Temperature Threshold 0 (degrees C)"));
        Assert.Equal(90, Def(after, "TVB Temperature Threshold 1 (degrees C)"));
        Assert.Equal(0, Def(after, "1-Core Active"));                       // per-core row: unhide only
        Assert.Equal(0, Def(after, "Ratio Offset"));                        // per-core row: unhide only
        Assert.Equal(SetupVisibility.Normal, Find(after, "1-Core Active").Visibility);

        // +2 maps to '+2Boost Profile'; omitted form rows collapse the match count.
        var boost2 = ApplyAndReload(rom, "uefi.intel-tvb-unlock", ("Mode", "Apply"), ("OverclockingTvb", "+2"));
        Assert.Equal(4, Def(boost2, "Overclocking TVB"));
        var skipForm = PreviewOf(rom, "uefi.intel-tvb-unlock", ("UnhideTvbForm", "false"));
        Assert.True(skipForm.IsApplicable, skipForm.Summary);
        Assert.Contains("Found 8", skipForm.Summary);
    }

    [Fact]
    public void IntelTvbUnlock_RejectedOnBoardsWithoutTvbItems()
    {
        byte[] rom = BuildRom(OcmQuestions());
        var prev = PreviewOf(rom, "uefi.intel-tvb-unlock");
        Assert.False(prev.IsApplicable, prev.Summary);
    }

    // ---------------------------------------------------------------- overclocking menu

    [Fact]
    public void IntelOverclockingMenu_UnhidesSubmenu_AndSetsMasterSwitchesOnApply()
    {
        byte[] rom = BuildRom(OcmQuestions());

        var prev = PreviewOf(rom, "uefi.intel-overclocking-menu");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 6", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Unhide submenu 'OverClocking Performance Menu'")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains(":0x0 0x1 0x0")), "submenu must not write offset 0");

        // UnlockOnly: defaults untouched.
        var unlock = ApplyAndReload(rom, "uefi.intel-overclocking-menu", ("Mode", "UnlockOnly"));
        Assert.Equal(0, Def(unlock, "OverClocking Feature"));
        Assert.Equal(0, Def(unlock, "Unlimited ICCMAX"));

        // Apply defaults: master switch + Unlimited ICCMAX only; BCLK/WDT/HT untouched.
        var after = ApplyAndReload(rom, "uefi.intel-overclocking-menu", ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "OverClocking Feature"));
        Assert.Equal(1, Def(after, "Unlimited ICCMAX"));
        Assert.Equal(0, Def(after, "BCLK Aware Adaptive Voltage"));
        Assert.Equal(0, Def(after, "WDT Enable")); // option 0 = Enabled on this ROM
        Assert.Equal(0, Def(after, "Per-core HT Disable"));

        // Explicit knobs, resolved by option text.
        var tuned = ApplyAndReload(rom, "uefi.intel-overclocking-menu",
            ("Mode", "Apply"), ("PerCoreHtDisable", "3"), ("BclkAwareAdaptiveVoltage", "Enabled"), ("Wdt", "Disabled"));
        Assert.Equal(3, Def(tuned, "Per-core HT Disable"));
        Assert.Equal(1, Def(tuned, "BCLK Aware Adaptive Voltage"));
        Assert.Equal(1, Def(tuned, "WDT Enable")); // Disabled = option 1 (text-resolved, not index 0)
    }

    // ---------------------------------------------------------------- VRM DIGI+

    [Fact]
    public void IntelVrmDigi_ResolvesOptionText_AndClampsNumeric()
    {
        byte[] rom = BuildRom(VrmQuestions());
        var prev = PreviewOf(rom, "uefi.intel-vrm-digi", ("DutyControl", "Extreme"), ("VrmSwitchingKhz", "600KHz"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 8", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);

        var after = ApplyAndReload(rom, "uefi.intel-vrm-digi",
            ("Mode", "Apply"), ("CpuCurrentCapability", "140%"), ("DutyControl", "Extreme"),
            ("VrmSwitchingFreq", "Manual"), ("VrmSwitchingKhz", "600KHz"),
            ("VrmThermalControl", "Enabled"), ("PowerThermalControl", "140"), ("GraphicsLoadline", "Level 4"));
        Assert.Equal(5, Def(after, "CPU Current Capability"));               // 140%
        Assert.Equal(1, Def(after, "CPU Power Duty Control"));               // Extreme
        Assert.Equal(1, Def(after, "CPU VRM Switching Frequency"));          // Manual
        Assert.Equal(3, Def(after, "Fixed CPU VRM Switching Frequency(KHz)")); // 600KHz
        Assert.Equal(140, Def(after, "CPU Power Thermal Control"));          // numeric 125..145
        Assert.Equal(2, Def(after, "CPU VRM Thermal Control"));              // Enabled
        Assert.Equal(4, Def(after, "CPU Graphics Load-line Calibration"));   // "Level 4:Recommended for OC" by text
        Assert.Equal(0, Def(after, "CPU Graphics Current Capability"));      // untouched

        // Numeric Fixed CPU VRM Switching Frequency(KHz) (Z170/Z270/B560 style): leading number, clamped to range.
        byte[] numRom = BuildRom(
            Num(Ocmr, "Fixed CPU VRM Switching Frequency(KHz)", 500, min: 250, def: 300, hidden: true, form: "DIGI+ VRM"));
        var num = ApplyAndReload(numRom, "uefi.intel-vrm-digi", ("Mode", "Apply"), ("VrmSwitchingKhz", "400KHz"));
        Assert.Equal(400, Def(num, "Fixed CPU VRM Switching Frequency(KHz)"));
        var clampedHigh = ApplyAndReload(numRom, "uefi.intel-vrm-digi", ("Mode", "Apply"), ("VrmSwitchingKhz", "900KHz"));
        Assert.Equal(500, Def(clampedHigh, "Fixed CPU VRM Switching Frequency(KHz)"));
        var clampedLow = ApplyAndReload(numRom, "uefi.intel-vrm-digi", ("Mode", "Apply"), ("VrmSwitchingKhz", "100KHz"));
        Assert.Equal(250, Def(clampedLow, "Fixed CPU VRM Switching Frequency(KHz)"));
    }
}
