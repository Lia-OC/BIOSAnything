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
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6/7-series) recipe wave — research/older-platforms-lga1155-x58-lga775.md §4 S1–S10:
/// new uefi.lga1155-turbo-ratio / -bclk / -vcore-offset / -power-limits / -voltage-rails / -pcie-link-speed recipes and the
/// widened/fixed existing recipes (lga1150-dram-timings S2, intel-vrm-digi S5, igpu-dvmt-aperture S7, sata-ahci-vmd S9).
/// Synthetic ROMs mirror the real ASUS LGA1155 varstore GUIDs (Setup EC87D643, OCMR C05FBA7D, TIMING 93C483A1) and carry an
/// Ivy Bridge 0x306A9 / Sandy Bridge 0x206A7 microcode FFS so the CPUID gate is exercised end-to-end; negatives cover
/// Haswell 0x306C3 (LGA1150), Skylake and microcode-less images.
/// </summary>
public sealed class Lga1155RecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Timing = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";
    private const string Hwm = "SetupHWMOneof";
    private const uint CpuIvy = 0x000306A9;
    private const uint CpuSandy = 0x000206A7;
    private const uint CpuIvyEs = 0x000306A2;
    private const uint CpuSandyEs = 0x000206A2;
    private const uint CpuHaswell = 0x000306C3;   // LGA1150 — must be rejected
    private const uint CpuBroadwellC = 0x00040671;
    private const uint CpuSkylake = 0x000506E0;

    private static readonly string[] NewRecipeIds =
    [
        "uefi.lga1155-turbo-ratio",
        "uefi.lga1155-bclk",
        "uefi.lga1155-vcore-offset",
        "uefi.lga1155-power-limits",
        "uefi.lga1155-voltage-rails",
        "uefi.lga1155-pcie-link-speed",
    ];

    private enum QKind { OneOf, Numeric, CheckBox, String }

    private sealed record TestQ(
        string Name, string VarStore, QKind Kind, string[] Options, int Offset,
        int Min = 0, int Max = 0, int Def = 0, bool Hidden = false, string Form = "Ai Tweaker", string Help = "help");

    private static TestQ OneOf(string vs, string name, int offset, string[] options, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.OneOf, options, offset, Def: 0, Hidden: hidden, Form: form);

    private static TestQ Num(string vs, string name, int offset, int max, int min = 0, int def = 0, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.Numeric, [], offset, Min: min, Max: max, Def: def, Hidden: hidden, Form: form);

    private static TestQ Str(string vs, string name, int offset, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.String, [], offset, Hidden: hidden, Form: form);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "lga1155.rom")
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
        var pd = prms.Length > 0 ? prms.ToDictionary(p => p.K, p => p.V) : null;
        return r is IParameterizedModRecipe pr ? pr.Preview(img, pd) : r.Preview(img);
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "lga1155_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> FindAll(UefiFirmwareImage img, string name) =>
        img.Setup!.AllQuestions
            .Where(x => Lga1155Gates.CleanName(x.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.VarRef?.ByteOffset ?? 0)
            .ToList();

    private static SetupQuestion Find(UefiFirmwareImage img, string name, int occurrence = 0)
    {
        var qs = FindAll(img, name);
        Assert.True(qs.Count > occurrence, $"question '{name}' #{occurrence} not found. Available: "
            + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{Lga1155Gates.CleanName(x.Name)}@{x.VarRef?.VarStoreName}+0x{x.VarRef?.ByteOffset:X}")));
        return qs[occurrence];
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] MicrocodeBlob(uint cpuId, byte rev, int size = 0x400)
    {
        byte[] mc = new byte[size];
        mc[0] = 0x01;
        mc[1] = rev;
        mc[2] = 0x25; mc[3] = 0x20;
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(4, 4), cpuId);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), 0x01);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), (uint)(size - 0x30));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), (uint)size);
        for (int i = 0x30; i < size; i++) mc[i] = (byte)((i + 0x20) & 0xFF);
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(8, 4), unchecked(0u - sum));
        return mc;
    }

    private static byte[] BuildRom(params TestQ[] questions) => BuildRom(questions, CpuIvy, 0x19, withMicrocode: true);

    private static byte[] BuildRom(TestQ[] questions, uint cpuId, byte rev, bool withMicrocode)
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

        Guid GuidOf(string vn) =>
            vn.Equals(Setup, StringComparison.OrdinalIgnoreCase) ? UefiGuids.AmiSetupVarGuid
            : vn.Equals(Ocmr, StringComparison.OrdinalIgnoreCase) ? Lga1155Gates.OcmrVarStoreGuid
            : vn.Equals(Timing, StringComparison.OrdinalIgnoreCase) ? Lga1155Gates.OcmrTimingVarStoreGuid
            : new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32");

        var strs = new List<string> { "LGA1155 Setup" };
        var formTitleIds = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in formOrder) { formTitleIds[f] = (ushort)(strs.Count + 1); strs.Add(f); }

        var qMeta = new List<(ushort NameId, ushort HelpId, ushort[] OptIds, int[] OptVals)>();
        foreach (var q in questions)
        {
            ushort ni = (ushort)(strs.Count + 1); strs.Add(q.Name.Length == 0 ? " " : q.Name);
            ushort hi = (ushort)(strs.Count + 1); strs.Add(q.Help);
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
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            GuidOf(vn).TryWriteBytes(vs.AsSpan(0, 16));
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
                ushort varOff = (ushort)q.Offset;

                if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); } // EFI_IFR_SUPPRESS_IF + EFI_IFR_TRUE

                if (q.Kind == QKind.String)
                {
                    byte[] d = new byte[14];
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), VsId(q.VarStore));
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
                    d[10] = 0x00; d[11] = 0x01; d[12] = 0x10; d[13] = 0x00;
                    Emit(0x1C, true, d);
                    Emit(0x29, false);
                }
                else if (q.Kind == QKind.CheckBox)
                {
                    byte[] d = new byte[12];
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), VsId(q.VarStore));
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
                    d[10] = 0x00;
                    d[11] = (byte)(q.Def != 0 ? 0x01 : 0x00);
                    Emit(0x06, true, d);
                    Emit(0x29, false);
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
                    d[10] = 0x00; d[11] = flags;
                    if (word)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12, 2), (ushort)q.Min);
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14, 2), (ushort)q.Max);
                        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16, 2), 1);
                    }
                    else
                    {
                        d[12] = (byte)q.Min; d[13] = (byte)q.Max; d[14] = 1;
                    }
                    Emit(0x07, true, d);

                    byte[] def = new byte[word ? 5 : 4];
                    BinaryPrimitives.WriteUInt16LittleEndian(def.AsSpan(0, 2), 0x0000);
                    def[2] = (byte)(word ? 0x01 : 0x00);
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
                    d[10] = 0x00; d[11] = 0x00;
                    d[12] = 0x00; d[13] = 0xFF; d[14] = 0x00;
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
            byte[] mcFfs = FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, MicrocodeBlob(cpuId, rev), useDataChecksum: true);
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

    // ---------------------------------------------------------------- fixtures (real-ROM shapes)

    /// <summary>Z77-V DELUXE ratio block: 4 String + Numeric pairs, 5..8-Core numerics, two Turbo Ratio twins, sync.</summary>
    private static TestQ[] TurboQuestions() =>
    [
        OneOf(Setup, "Turbo Mode", 0x4A, ["Disabled", "Enabled"], form: "Main"),
        Num(Setup, "1-Core Ratio Limit", 0x72, 255, form: "Main"),
        Num(Setup, "2-Core Ratio Limit", 0x73, 255, form: "Main"),
        Num(Setup, "3-Core Ratio Limit", 0x74, 255, form: "Main"),
        Num(Setup, "4-Core Ratio Limit", 0x75, 255, form: "Main"),
        OneOf(Setup, "Turbo Ratio", 0x6A3, ["Auto", "By All Cores (Can Adjust in OS)", "By Per Core (Cannot Adjust in OS)"], hidden: true),
        OneOf(Setup, "Turbo Ratio", 0x6A3, ["Auto", "Manual"], hidden: true),
        OneOf(Setup, "Ratio Synchronizing Control", 0x6A4, ["Disabled", "Enabled"], hidden: true),
        Str(Setup, "1-Core Ratio Limit", 0x603, hidden: true),
        Str(Setup, "2-Core Ratio Limit", 0x62B, hidden: true),
        Str(Setup, "3-Core Ratio Limit", 0x653, hidden: true),
        Str(Setup, "4-Core Ratio Limit", 0x67B, hidden: true),
        Num(Setup, "5-Core Ratio Limit", 0x51, 255, hidden: true),
        Num(Setup, "6-Core Ratio Limit", 0x52, 255, hidden: true),
        Num(Setup, "7-Core Ratio Limit", 0x53, 255, hidden: true),
        Num(Setup, "8-Core Ratio Limit", 0x54, 255, hidden: true),
    ];

    /// <summary>MSI Z77A-GD65 shape: 8 numeric limits (+ legacy 4-core copy), no Turbo Ratio OneOf.</summary>
    private static TestQ[] TurboQuestionsMsi() =>
    [
        .. Enumerable.Range(0, 8).Select(i => Num(Setup, $"{i + 1}-Core Ratio Limit", 0x444 + i, 255, form: "CPU Features")),
        .. Enumerable.Range(0, 4).Select(i => Num(Setup, $"{i + 1}-Core Ratio Limit", 0x45 + i, 255, hidden: true, form: "CPU Features")),
        OneOf(Setup, "CPU Ratio", 0x5C, ["Auto", "16", "17", "18"], hidden: true, form: "Overclocking"),
    ];

    /// <summary>ASRock Z77 Extreme4 ratio block: 1..4-Core numeric + 'CPU Ratio' OneOf.</summary>
    private static TestQ[] TurboQuestionsAsrock() =>
    [
        .. Enumerable.Range(0, 4).Select(i => Num(Setup, $"{i + 1}-Core Ratio Limit", 0x3C + i, 63, min: 1, def: 16, form: "Main")),
        OneOf(Setup, "CPU Ratio", 0x47, ["Auto", "All Core", "Per Core"], form: "Main"),
    ];

    private static TestQ[] BclkQuestions() =>
    [
        Str(Ocmr, "BCLK/PEG Frequency", 0x04, hidden: true),
        OneOf(Ocmr, "CPU bus speed : DRAM speed ratio mode", 0x3A, ["Auto", "100:133", "100:100"], hidden: true),
        OneOf(Ocmr, "BCLK Recovery", 0x32, ["Auto", "Disabled", "Enabled"], hidden: true),
        OneOf(Setup, "Internal PLL Overvoltage", 0x835, ["Auto", "Enabled", "Disabled"], hidden: true),
    ];

    private static TestQ[] BclkQuestionsAsrock() =>
    [
        Num(Setup, "Host Clock Override (BCLK)", 0x2C1, 1500, min: 950, def: 1000, form: "Main"),
        OneOf(Setup, "Internal PLL Overvoltage", 0x234, ["Auto", "Enabled", "Disabled"], form: "Main"),
    ];

    private static TestQ[] VcoreQuestions() =>
    [
        OneOf(Ocmr, "CPU Voltage", 0x42, ["Manual Mode", "Offset Mode"], hidden: true),
        OneOf(Ocmr, "Offset Mode Sign", 0x43, ["+", "-"], hidden: true),
        Str(Ocmr, "CPU % MODE % Voltage", 0x44, hidden: true),
        OneOf(Ocmr, "iGPU Voltage", 0x24A, ["Manual Mode", "Offset Mode"], hidden: true),
        OneOf(Ocmr, "iGPU Offset Mode Sign", 0x24B, ["+", "-"], hidden: true),
        Str(Ocmr, "iGPU % MODE % Voltage", 0x24C, hidden: true),
        OneOf(Hwm, "CPU Voltage", 0x0A, ["Ignore", "Monitor", "N/A"], hidden: true, form: "Monitor"),
    ];

    private static TestQ[] VcoreQuestionsAsrock() =>
    [
        OneOf(Setup, "CPU Voltage", 0x2A, ["Auto", "Offset Mode", "Fixed Mode"], form: "Main"),
        OneOf(Setup, "IGPU Voltage", 0x2F, ["Auto", "Offset Mode", "Fixed Mode"], form: "Main"),
    ];

    private static TestQ[] PowerQuestions() =>
    [
        OneOf(Setup, "Turbo Mode", 0x4A, ["Disabled", "Enabled"], form: "Main"),
        OneOf(Setup, "Turbo Mode", 0x8EA, ["Disabled", "Enabled"], form: "Main"),
        Str(Setup, "Long Duration Power Limit", 0x6F5, hidden: true, form: "CPU Power Management"),
        Str(Setup, "Short Duration Power Limit", 0x745, hidden: true, form: "CPU Power Management"),
        Str(Setup, "Long Duration Maintained", 0x71D, hidden: true, form: "CPU Power Management"),
        Num(Setup, "Long duration power limit", 0x8F6, 255, form: "Main"),
        Num(Setup, "Short duration power limit", 0x8F7, 255, form: "Main"),
        Num(Setup, "Long duration maintained", 0x8F8, 120, form: "Main"),
    ];

    private static TestQ[] PowerQuestionsMsi() =>
    [
        OneOf(Setup, "Intel Turbo Boost", 0x443, ["Disabled", "Enabled"], form: "Overclocking"),
        Num(Setup, "Long Duration Power Limit(W)", 0x453, 4096, form: "CPU Features"),
        Num(Setup, "Short Duration Power Limit(W)", 0x455, 4096, form: "CPU Features"),
        Num(Setup, "Long Duration Maintained(s)", 0x457, 128, min: 1, def: 1, form: "CPU Features"),
    ];

    private static TestQ[] RailsQuestions() =>
    [
        Str(Ocmr, "VCCSA Voltage", 0xC2, hidden: true),
        Str(Ocmr, "VCCIO Voltage", 0xEC, hidden: true),
        Str(Ocmr, "CPU PLL Voltage", 0x116, hidden: true),
        Str(Ocmr, "PCH Voltage", 0x140, hidden: true),
        Str(Ocmr, "DRAM DATA REF Voltage on CHA", 0x194, hidden: true),
        Str(Ocmr, "DRAM CTRL REF Voltage on CHA", 0x1BE, hidden: true),
        Str(Ocmr, "DRAM DATA REF Voltage on CHB", 0x1E8, hidden: true),
        Str(Ocmr, "DRAM CTRL REF Voltage on CHB", 0x212, hidden: true),
        Str(Ocmr, "DRAM Voltage", 0x6E, hidden: true),
        OneOf(Hwm, "VCCSA", 0x16, ["Ignore", "Monitor", "N/A"], hidden: true, form: "Monitor"),
    ];

    private static TestQ[] RailsQuestionsAsrock() =>
    [
        OneOf(Setup, "PCH Voltage                    \x1b[1;37;m%s\x1b[;;m", 0x265, ["Auto", "0.780V", "0.789V"], form: "Main"),
        OneOf(Setup, "CPU PLL Voltage                \x1b[1;37;m%s\x1b[;;m", 0x266, ["Auto", "1.586V", "1.594V"], form: "Main"),
        OneOf(Setup, "VCCSA Voltage                  \x1b[1;37;m%s\x1b[;;m", 0x2E5, ["Auto", "0.925V", "1.016V"], form: "Main"),
    ];

    private static TestQ[] PcieQuestions() =>
    [
        OneOf(Setup, "PCIEX16_1 Link Speed", 0x24D, ["Auto", "Gen1", "Gen2", "Gen3"], form: "Main"),
        OneOf(Setup, "PCIEX16_1 Link Speed", 0x24D, ["Auto", "Gen1", "Gen2"], hidden: true, form: "NB PCIe Configuration"),
        OneOf(Setup, "PCIEX16_2 Link Speed", 0x24E, ["Auto", "Gen1", "Gen2", "Gen3"], form: "Main"),
        OneOf(Setup, "PCIEX16_3 Link Speed", 0x24F, ["Auto", "Gen1", "Gen2", "Gen3"], form: "Main"),
        OneOf(Setup, "PEG3 - Gen X", 0x250, ["Auto", "Gen1", "Gen2"], form: "Main"),
        OneOf(Setup, "Gen3 Equalization", 0x1D8, ["Enabled", "Disabled"], form: "Main"),
    ];

    private static TestQ[] PcieQuestionsPegOnly() =>
    [
        OneOf(Setup, "PEG3 - Gen X", 0x239, ["Auto", "Gen1", "Gen2"], form: "Main"),
        OneOf(Setup, "Gen3 Equalization", 0x1CD, ["Enabled", "Disabled"], form: "Main"),
    ];

    private static TestQ[] PcieQuestionsAsrock() =>
    [
        OneOf(Setup, "PCIE2 Link Speed", 0x217, ["Auto", "Gen1", "Gen2", "Gen3"], form: "Main"),
        OneOf(Setup, "PCIE3 Link Speed", 0x218, ["Auto", "Gen1", "Gen2", "Gen3"], form: "Main"),
        OneOf(Setup, "PEG3 - Gen X", 0x21A, ["Auto", "Gen1", "Gen2"], form: "Main"),
        OneOf(Setup, "Gen3 Equalization", 0x1A9, ["Enabled", "Disabled"], form: "Main"),
    ];

    private static TestQ[] TimingQuestions() =>
    [
        Str(Timing, "DRAM CAS# Latency", 0x01, form: "DRAM Timing Control"),
        Num(Timing, "", 0x00, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# to CAS# Delay", 0x53, form: "DRAM Timing Control"),
        Num(Timing, "", 0x52, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# PRE Time", 0x7C, form: "DRAM Timing Control"),
        Num(Timing, "", 0x7B, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# ACT Time", 0xA5, form: "DRAM Timing Control"),
        Num(Timing, "", 0xA4, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM REF Cycle Time", 0xF8, form: "DRAM Timing Control"),
        Num(Timing, "", 0xF6, 1023, hidden: true, form: "DRAM Timing Control"),
        Num(Timing, "", 0xF6, 1023, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM COMMAND Mode", 0x218, form: "DRAM Timing Control"),
        Num(Timing, "", 0x217, 255, hidden: true, form: "DRAM Timing Control"),
    ];

    private static TestQ[] DigiQuestions1155() =>
    [
        OneOf(Ocmr, "CPU Load-line Calibration", 0x23C, ["Auto", "Regular", "Medium", "High", "Ultra High", "Extreme"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "CPU Voltage Frequency", 0x23D, ["Auto", "Manual"], form: "DIGI+ Power Control"),
        Num(Ocmr, "CPU Fixed Frequency", 0x23E, 500, min: 300, def: 300, form: "DIGI+ Power Control"),
        new TestQ("VRM Spread Spectrum", Ocmr, QKind.CheckBox, [], 0x240, Form: "DIGI+ Power Control"),
        OneOf(Ocmr, "CPU Power Phase Control", 0x241, ["Auto", "Standard", "Optimized", "Extreme", "Manual Adjustment"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "Manual Adjustment", 0x242, ["Ultra Fast", "Fast", "Medium", "Regular"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "CPU Power Duty Control", 0x243, ["T.Probe", "Extreme"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "CPU Current Capability", 0x244, ["100%%", "110%%", "120%%", "130%%", "\x1b[1;31;m140%%"], form: "DIGI+ Power Control"),
        Num(Ocmr, "CPU Power Thermal Control", 0x245, 151, min: 130, def: 130, form: "DIGI+ Power Control"),
        OneOf(Ocmr, "CPU Power Response Control", 0x247, ["Auto", "Regular", "Medium", "Fast", "Ultra Fast"], form: "DIGI+ Power Control"),
        Num(Ocmr, "DRAM Power Thermal Control", 0x248, 131, min: 110, def: 110, form: "DIGI+ Power Control"),
        OneOf(Ocmr, "iGPU Load-line Calibration", 0x276, ["Auto", "Regular", "High", "Extreme"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "iGPU Current Capability", 0x277, ["100%%", "110%%", "120%%", "130%%", "\x1b[1;31;m140%%"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "DRAM Current Capability", 0x278, ["100%%", "110%%", "120%%", "130%%"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "DRAM Power Phase Control", 0x279, ["Auto", "Optimized", "Extreme"], form: "DIGI+ Power Control"),
        OneOf(Ocmr, "DRAM Voltage Frequency", 0x27A, ["Auto", "Manual"], form: "DIGI+ Power Control"),
        Num(Ocmr, "DRAM Fixed Frequency Mode", 0x27B, 500, min: 300, def: 300, form: "DIGI+ Power Control"),
    ];

    private static TestQ[] IgpuQuestions1155() =>
    [
        OneOf(Setup, "iGPU Memory", 0x21F, ["Auto", "32M", "64M", "96M", "128M"], form: "Main"),
        OneOf(Setup, "iGPU Memory", 0x21F, ["Auto", "32M", "64M", "96M", "128M"], hidden: true, form: "Graphics Configuration"),
        OneOf(Setup, "GTT Size", 0x1C9, ["1MB", "2MB"], form: "Main"),
        OneOf(Setup, "Aperture Size", 0x1CA, ["128MB", "256MB", "512MB"], form: "Main"),
        OneOf(Setup, "DVMT Total Gfx Mem", 0x220, ["128M", "256M", "MAX"], form: "Main"),
    ];

    private static TestQ[] IgpuQuestionsNoIgpuMemory() =>
    [
        OneOf(Setup, "GTT Size", 0x1BE, ["1MB", "2MB"], form: "Main"),
        OneOf(Setup, "Aperture Size", 0x1BF, ["128MB", "256MB", "512MB"], form: "Main"),
        OneOf(Setup, "DVMT Total Gfx Mem", 0x209, ["128M", "256M", "MAX"], form: "Main"),
    ];

    private static TestQ[] SataQuestions1155() =>
    [
        OneOf(Setup, "SATA Mode", 0x152, ["Enabled", "Disabled"], form: "Main"),
        OneOf(Setup, "SATA Mode Selection", 0x153, ["Disabled", "IDE", "AHCI", "RAID"], form: "Main"),
    ];

    private static TestQ[] SataQuestionsMsi() =>
    [
        OneOf(Setup, "SATA Mode", 0x1D2, ["Disable", "IDE Mode", "AHCI Mode", "RAID Mode"], form: "Integrated Peripherals"),
    ];

    // ---------------------------------------------------------------- registration + gate

    [Fact]
    public void Lga1155_Recipes_AreRegisteredWithUniqueIds_AndExpectedModeDefaults()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (string id in NewRecipeIds)
        {
            var r = recipes.FirstOrDefault(x => x.Id == id);
            Assert.True(r != null, $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var pr = (IParameterizedModRecipe)r!;
            string expected = id == "uefi.lga1155-pcie-link-speed" ? "Apply" : "UnlockOnly";
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == expected),
                $"{id} must default to Mode={expected}");
        }
    }

    [Fact]
    public void Lga1155Gates_CleanName_StripsAnsiPlaceholders_AndNormalizeLabel_StripsDoubledPercent()
    {
        Assert.Equal("140%", Lga1155Gates.NormalizeLabel("\x1b[1;31;m140%%"));
        Assert.Equal("CPU Load-Line Calibration", Lga1155Gates.CleanName("CPU Load-Line Calibration      \x1b[1;37;m%s\x1b[;;m"));
        Assert.Equal("RAS# to CAS# Delay (tRCD)", Lga1155Gates.CleanName("RAS# to CAS# Delay (tRCD)      %d"));
        Assert.Equal("CPU % MODE % Voltage", Lga1155Gates.CleanName("  CPU % MODE % Voltage "));
    }

    [Fact]
    public void Lga1155_NewRecipes_AreNotApplicable_OnNonSandyIvyAndNeutralImages()
    {
        // Neutral (Ivy microcode but no relevant controls).
        byte[] neutral = BuildRom(OneOf(Setup, "Some Option", 0x10, ["Auto", "Enabled"]));
        // Haswell 0x306C3 / Broadwell-C 0x40671 are LGA1150 — the gate must veto them even with LGA1155 controls present.
        byte[] haswell = BuildRom(TurboQuestions(), CpuHaswell, 0x19, true);
        byte[] broadwell = BuildRom(TurboQuestions(), CpuBroadwellC, 0x19, true);
        byte[] skylake = BuildRom(TurboQuestions(), CpuSkylake, 0x19, true);
        byte[] noMc = BuildRom(TurboQuestions(), CpuIvy, 0x19, withMicrocode: false);

        foreach (string id in NewRecipeIds)
        {
            Assert.False(PreviewOf(neutral, id).IsApplicable, $"{id} must be N/A on a neutral image");
            Assert.False(PreviewOf(haswell, id).IsApplicable, $"{id} must be N/A on Haswell 0x306C3");
            Assert.False(PreviewOf(broadwell, id).IsApplicable, $"{id} must be N/A on Broadwell-C 0x40671");
            Assert.False(PreviewOf(skylake, id).IsApplicable, $"{id} must be N/A on Skylake 0x506E0");
            Assert.False(PreviewOf(noMc, id).IsApplicable, $"{id} must be N/A without microcode");
        }

        // Sandy Bridge 0x206A7 and the ES siblings 0x206A2 / 0x306A2 are accepted.
        Assert.True(Fresh(BuildRom(TurboQuestions(), CpuSandy, 0x29, true)).Setup != null);
        Assert.True(PreviewOf(BuildRom(TurboQuestions(), CpuSandy, 0x29, true), "uefi.lga1155-turbo-ratio").IsApplicable);
        Assert.True(PreviewOf(BuildRom(TurboQuestions(), CpuSandyEs, 0x29, true), "uefi.lga1155-turbo-ratio").IsApplicable);
        Assert.True(PreviewOf(BuildRom(TurboQuestions(), CpuIvyEs, 0x19, true), "uefi.lga1155-turbo-ratio").IsApplicable);
    }

    // ---------------------------------------------------------------- S1 turbo ratio

    [Fact]
    public void TurboRatio_Z77_ResolvesPairsAndMode_AndWritesRatioToNumericLimits()
    {
        byte[] rom = BuildRom(TurboQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-turbo-ratio");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("4 ratio-limit pair(s) + Turbo Ratio OneOf", prev.Summary);
        Assert.Contains("Setup+0x6A3", prev.Summary);
        Assert.Contains("Ratio Synchronizing Control", prev.Summary);
        // Turbo Ratio twin: only the copy offering the requested mode label is written (value 1 = By All Cores).
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Turbo Ratio: ") && c.Contains("Setup:0x6A3 0x1 0x1")),
            string.Join(" || ", prev.RuntimeCommands));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("Setup:0x6A3 0x1 0x2")), "the thinner Auto/Manual twin must not be written");
        // Strings are unlock-only: no numeric write at +0x603 / +0x62B.
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("Setup:0x603") || c.Contains("Setup:0x62B")),
            "String ratio limits must not get a numeric setup_var_cv write");

        var p39 = PreviewOf(rom, "uefi.lga1155-turbo-ratio", ("Ratio", "39"));
        Assert.True(p39.IsApplicable, p39.Summary);
        Assert.True(p39.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x72 0x1 0x27")), string.Join(" || ", p39.RuntimeCommands));
        Assert.True(p39.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x75 0x1 0x27")), string.Join(" || ", p39.RuntimeCommands));
        Assert.True(p39.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x54 0x1 0x27")), string.Join(" || ", p39.RuntimeCommands));
        Assert.Contains("String-typed", string.Join(" | ", p39.PlannedSteps));

        // Mode=Apply rewrites the Setup-varstore numeric/OneOf defaults; the String defaults stay untouched.
        var after = ApplyAndReload(rom, "uefi.lga1155-turbo-ratio", ("Mode", "Apply"), ("Ratio", "42"), ("Sync", "Enabled"));
        Assert.Equal(42, Find(after, "1-Core Ratio Limit", 0).OptimalDefault);
        Assert.Equal(42, Find(after, "8-Core Ratio Limit").OptimalDefault);
        Assert.True(FindAll(after, "Turbo Ratio").Any(q => q.OptimalDefault == 1), "the rich Turbo Ratio copy must be set to By All Cores (1)");
        Assert.True(FindAll(after, "Turbo Ratio").All(q => q.Visibility == SetupVisibility.Normal), "both Turbo Ratio HII copies must be unlocked");
        Assert.Equal(1, Find(after, "Ratio Synchronizing Control").OptimalDefault);
        Assert.True(FindAll(after, "1-Core Ratio Limit").All(q => q.Visibility == SetupVisibility.Normal));
        Assert.True(FindAll(after, "1-Core Ratio Limit").Where(q => q.Kind == SetupQuestionKind.String).All(q => q.OptimalDefault is null or 0),
            "String ratio limits must never have defaults written");

        // RatioMode=By Per Core picks the By Per Core option (value 2) on the rich copy.
        var pPer = PreviewOf(rom, "uefi.lga1155-turbo-ratio", ("RatioMode", "By Per Core"));
        Assert.True(pPer.RuntimeCommands.Any(c => c.Contains("Setup:0x6A3 0x1 0x2")), string.Join(" || ", pPer.RuntimeCommands));
    }

    [Fact]
    public void TurboRatio_Msi_NumericOnlyPath_UsesPrimary8CoreBlock_AndAsrockUsesCpuRatioOneOf()
    {
        byte[] msi = BuildRom(TurboQuestionsMsi());
        var prevMsi = PreviewOf(msi, "uefi.lga1155-turbo-ratio");
        Assert.True(prevMsi.IsApplicable, prevMsi.Summary);
        Assert.Contains("numeric-only path", prevMsi.Summary);
        Assert.Contains("8 ratio limit(s) Setup+0x444..+0x44B", prevMsi.Summary);
        // The legacy 4-core copy at +0x45..+0x48 must not be targeted (it is only unlocked via the plan).
        Assert.False(prevMsi.RuntimeCommands.Any(c => c.Contains("Setup:0x45 ") || c.Contains("Setup:0x48 ")),
            string.Join(" || ", prevMsi.RuntimeCommands));
        var pMsi = PreviewOf(msi, "uefi.lga1155-turbo-ratio", ("Ratio", "40"));
        Assert.True(pMsi.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x444 0x1 0x28")), string.Join(" || ", pMsi.RuntimeCommands));
        Assert.True(pMsi.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x44B 0x1 0x28")), string.Join(" || ", pMsi.RuntimeCommands));

        byte[] asrock = BuildRom(TurboQuestionsAsrock());
        var prevA = PreviewOf(asrock, "uefi.lga1155-turbo-ratio");
        Assert.True(prevA.IsApplicable, prevA.Summary);
        Assert.Contains("CPU Ratio OneOf (Setup+0x47)", prevA.Summary);
        Assert.True(prevA.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x47 0x1 0x1")), string.Join(" || ", prevA.RuntimeCommands));
        var pA = PreviewOf(asrock, "uefi.lga1155-turbo-ratio", ("RatioMode", "By Per Core"));
        Assert.True(pA.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x47 0x1 0x2")), string.Join(" || ", pA.RuntimeCommands));
    }

    // ---------------------------------------------------------------- S3 BCLK

    [Fact]
    public void Bclk_Asus_FindsStringAndSelectors_EmitsRuEfiHint_AndWarnsOnCeiling()
    {
        byte[] rom = BuildRom(BclkQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-bclk");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("BCLK/PEG Frequency (OCMR+0x004", prev.Summary);
        Assert.Contains("CPU bus speed : DRAM speed ratio mode (OCMR+0x03A)", prev.Summary);
        Assert.True(prev.Warnings.Any(w => w.Contains("BCLK >105 MHz is board/CPU dependent")), string.Join(" | ", prev.Warnings));
        // String BCLK: unlock only, never a numeric write.
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("BCLK/PEG Frequency") && s.Contains("String-typed")), string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x4 0x1")), "String BCLK must not get a numeric setup_var_cv write");

        var pBclk = PreviewOf(rom, "uefi.lga1155-bclk", ("Bclk", "105.0"), ("DramRatio", "100:100"), ("BclkRecovery", "Enabled"), ("PllOvervoltage", "Disabled"));
        Assert.True(pBclk.IsApplicable, pBclk.Summary);
        Assert.True(pBclk.RuntimeCommands.Any(c => c.Contains("RU.efi text") && c.Contains("105.0")), string.Join(" || ", pBclk.RuntimeCommands));
        Assert.True(pBclk.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x3A 0x1 0x2")), string.Join(" || ", pBclk.RuntimeCommands));
        Assert.True(pBclk.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x32 0x1 0x2")), string.Join(" || ", pBclk.RuntimeCommands));
        Assert.True(pBclk.RuntimeCommands.Any(c => c.Contains("Setup:0x835 0x1 0x2")), string.Join(" || ", pBclk.RuntimeCommands));
    }

    [Fact]
    public void Bclk_Asrock_NumericHostClockOverride_ConvertsToTenthsOfMHz_AndClamps()
    {
        byte[] rom = BuildRom(BclkQuestionsAsrock());
        var prev = PreviewOf(rom, "uefi.lga1155-bclk");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Host Clock Override (BCLK) (Setup+0x2C1, Numeric 0.1 MHz units)", prev.Summary);

        var p = PreviewOf(rom, "uefi.lga1155-bclk", ("Bclk", "105.0"));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x2C1 0x2 0x41A")), string.Join(" || ", p.RuntimeCommands)); // 1050

        var pClamp = PreviewOf(rom, "uefi.lga1155-bclk", ("Bclk", "200"));
        Assert.True(pClamp.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x2C1 0x2 0x5DC")), string.Join(" || ", pClamp.RuntimeCommands)); // 1500 clamp

        var after = ApplyAndReload(rom, "uefi.lga1155-bclk", ("Mode", "Apply"), ("Bclk", "103.0"));
        Assert.Equal(1030, Find(after, "Host Clock Override (BCLK)").OptimalDefault);
    }

    [Fact]
    public void Bclk_MsiWithoutBclkControl_IsNotApplicable()
    {
        // MSI shape: only 'Internal PLL Overvoltage' exists — no BCLK control -> N/A.
        byte[] msi = BuildRom(OneOf(Setup, "Internal PLL Overvoltage", 0xC4, ["Auto", "Disabled", "Enabled"], form: "Overclocking"));
        Assert.False(PreviewOf(msi, "uefi.lga1155-bclk").IsApplicable);
    }

    // ---------------------------------------------------------------- S4 Vcore offset

    [Fact]
    public void VcoreOffset_Z77_DefaultsToOffsetMode_ExportsModeAndSign_AndNeverWritesStrings()
    {
        byte[] rom = BuildRom(VcoreQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-vcore-offset");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("CPU Voltage (OCMR+0x42) -> Offset Mode=1", prev.Summary);
        Assert.Contains("CPU Offset Voltage String (OCMR+0x44, 0.0025 V step)", prev.Summary);
        Assert.Contains("iGPU Voltage (OCMR+0x24A)", prev.Summary);
        Assert.False(prev.Summary.Contains("Monitor"), "SetupHWMOneof CPU Voltage rows must be ignored");
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x42 0x1 0x1")), string.Join(" || ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x43 0x1 0x0")), string.Join(" || ", prev.RuntimeCommands));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x44 0x1")), "String offset field must not get a numeric write");

        var pMinus = PreviewOf(rom, "uefi.lga1155-vcore-offset", ("Sign", "-"), ("IgpuSign", "-"), ("IgpuMode", "Manual"));
        Assert.True(pMinus.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x43 0x1 0x1")), string.Join(" || ", pMinus.RuntimeCommands));
        Assert.True(pMinus.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x24B 0x1 0x1")), string.Join(" || ", pMinus.RuntimeCommands));
        Assert.True(pMinus.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x24A 0x1 0x0")), string.Join(" || ", pMinus.RuntimeCommands));
    }

    [Fact]
    public void VcoreOffset_AsrockAndMsi_Shapes()
    {
        byte[] asrock = BuildRom(VcoreQuestionsAsrock());
        var prevA = PreviewOf(asrock, "uefi.lga1155-vcore-offset");
        Assert.True(prevA.IsApplicable, prevA.Summary);
        Assert.Contains("CPU Voltage (Setup+0x2A) -> Offset Mode=1", prevA.Summary);
        Assert.True(prevA.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x2A 0x1 0x1")), string.Join(" || ", prevA.RuntimeCommands));

        // MSI names the control 'CPU Core Voltage' -> 0 by name -> N/A.
        byte[] msi = BuildRom([
            OneOf(Setup, "CPU Core Voltage", 0x319, ["Auto", "1.000V", "1.050V"], form: "Overclocking"),
            OneOf(Setup, "CPU Core Voltage", 0x319, ["Auto", "Offset"], hidden: true, form: "Overclocking"),
        ]);
        Assert.False(PreviewOf(msi, "uefi.lga1155-vcore-offset").IsApplicable);

        // A 'CPU Voltage' HWM one-of alone is not a Vcore mode selector.
        byte[] hwmOnly = BuildRom(OneOf(Hwm, "CPU Voltage", 0x0A, ["Ignore", "Monitor", "N/A"], form: "Monitor"));
        Assert.False(PreviewOf(hwmOnly, "uefi.lga1155-vcore-offset").IsApplicable);
    }

    // ---------------------------------------------------------------- S6 power limits

    [Fact]
    public void PowerLimits_Z77_FindsStringsNumericsAndTurbo_AndWritesNumericTwins()
    {
        byte[] rom = BuildRom(PowerQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-power-limits");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Long Duration Power Limit (Setup+0x6F5 + twin 0x8F6)", prev.Summary);
        Assert.Contains("Short Duration Power Limit (Setup+0x745 + twin 0x8F7)", prev.Summary);
        Assert.Contains("Long Duration Maintained (Setup+0x71D + twin 0x8F8)", prev.Summary);
        Assert.Contains("Turbo Mode (Setup+0x4A, Setup+0x8EA)", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x4A 0x1 0x1")), string.Join(" || ", prev.RuntimeCommands));
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("Setup:0x6F5") || c.Contains("Setup:0x745")), "String power limits must not get a numeric write");

        var p = PreviewOf(rom, "uefi.lga1155-power-limits", ("Pl1", "125"), ("Pl2", "150"), ("Tau", "28"), ("Turbo", "Disabled"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x8F6 0x1 0x7D")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x8F7 0x1 0x96")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x8F8 0x1 0x1C")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("Setup:0x4A 0x1 0x0")), string.Join(" || ", p.RuntimeCommands));

        // Clamp to the IFR range (8-bit numeric twin max 255 on this fixture).
        var clamp = PreviewOf(rom, "uefi.lga1155-power-limits", ("Pl1", "400"));
        Assert.True(clamp.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x8F6 0x1 0xFF")), string.Join(" || ", clamp.RuntimeCommands));

        var after = ApplyAndReload(rom, "uefi.lga1155-power-limits", ("Mode", "Apply"), ("Pl1", "125"), ("Turbo", "Disabled"));
        Assert.Equal(125, FindAll(after, "Long duration power limit").First(q => q.Kind == SetupQuestionKind.Numeric).OptimalDefault);
        Assert.Equal(0, Find(after, "Turbo Mode", 0).OptimalDefault);
    }

    [Fact]
    public void PowerLimits_MsiSuffixedNames_AreMatched()
    {
        byte[] msi = BuildRom(PowerQuestionsMsi());
        var prev = PreviewOf(msi, "uefi.lga1155-power-limits");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Long Duration Power Limit(W) (Setup+0x453)", prev.Summary);
        Assert.Contains("Short Duration Power Limit(W) (Setup+0x455)", prev.Summary);
        Assert.Contains("Long Duration Maintained(s) (Setup+0x457)", prev.Summary);
        Assert.Contains("Intel Turbo Boost (Setup+0x443)", prev.Summary);
        var p = PreviewOf(msi, "uefi.lga1155-power-limits", ("Pl1", "95"));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x453 0x2 0x5F")), string.Join(" || ", p.RuntimeCommands)); // w16
    }

    // ---------------------------------------------------------------- S8 voltage rails

    [Fact]
    public void VoltageRails_Asus_FindsEightStrings_UnlockOnly_AndExcludesDramVoltageAndHwm()
    {
        byte[] rom = BuildRom(RailsQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-voltage-rails");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("8 String rail(s)", prev.Summary);
        Assert.Contains("VCCSA Voltage (OCMR+0xC2)", prev.Summary);
        Assert.Contains("VCCIO Voltage (OCMR+0xEC)", prev.Summary);
        Assert.Contains("CPU PLL Voltage (OCMR+0x116)", prev.Summary);
        Assert.Contains("PCH Voltage (OCMR+0x140)", prev.Summary);
        Assert.Contains("DRAM DATA REF Voltage on CHA (OCMR+0x194)", prev.Summary);
        Assert.Contains("DRAM CTRL REF Voltage on CHB (OCMR+0x212)", prev.Summary);
        Assert.False(prev.Summary.Contains("DRAM Voltage (OCMR"), "DRAM Voltage stays in uefi.dram-voltage-unlock");
        Assert.False(prev.Summary.Contains("Monitor"), "HWM rows are ignored");
        Assert.Equal(0, prev.RuntimeCommands.Count);

        var after = ApplyAndReload(rom, "uefi.lga1155-voltage-rails");
        Assert.Equal(SetupVisibility.Normal, Find(after, "VCCSA Voltage").Visibility);
        Assert.Equal(SetupQuestionKind.String, Find(after, "VCCSA Voltage").Kind);
        Assert.True(Find(after, "VCCSA Voltage").OptimalDefault is null or 0);
    }

    [Fact]
    public void VoltageRails_AsrockCleanNames_AndDramUnlockNotMatched()
    {
        byte[] asrock = BuildRom(RailsQuestionsAsrock());
        var prev = PreviewOf(asrock, "uefi.lga1155-voltage-rails");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("3 OneOf rail(s)", prev.Summary);
        Assert.Contains("PCH Voltage (Setup+0x265)", prev.Summary);
        Assert.Contains("CPU PLL Voltage (Setup+0x266)", prev.Summary);
        Assert.Contains("VCCSA Voltage (Setup+0x2E5)", prev.Summary);
        Assert.False(prev.Summary.Contains("%s") || prev.Summary.Contains("\x1b"), "ASRock placeholders/ANSI must be cleaned");
    }

    // ---------------------------------------------------------------- S10 PCIe link speed

    [Fact]
    public void PcieLinkSpeed_Z77_ApplyMode_SetsSlotsAndSkipsConflictingTwin()
    {
        byte[] rom = BuildRom(PcieQuestions());

        var prev = PreviewOf(rom, "uefi.lga1155-pcie-link-speed");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.Contains("3 link-speed slot(s) (Setup+0x24D..+0x24F)", prev.Summary);
        Assert.Contains("PEG3 - Gen X (Setup+0x250)", prev.Summary);
        Assert.Contains("Gen3 Equalization (Setup+0x1D8)", prev.Summary);
        Assert.Equal("Apply", ((IParameterizedModRecipe)Recipe("uefi.lga1155-pcie-link-speed")).Parameters.First(p => p.Key == "Mode").DefaultValue);

        var p = PreviewOf(rom, "uefi.lga1155-pcie-link-speed", ("Slot1", "Gen3"), ("Slot2", "Gen2"), ("Peg3", "Gen2"), ("Gen3Eq", "Disabled"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x24D 0x1 0x3")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x24E 0x1 0x2")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x250 0x1 0x2")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x1D8 0x1 0x1")), string.Join(" || ", p.RuntimeCommands));
        // Exactly one write per slot offset (the thinner Auto/Gen1/Gen2 twin must not emit a conflicting write).
        Assert.Equal(1, p.RuntimeCommands.Count(c => c.Contains("Setup:0x24D 0x1")));
        // PEG3 - Gen X has no Gen3 option -> kept at current with a note.
        var pPeg3 = PreviewOf(rom, "uefi.lga1155-pcie-link-speed", ("Peg3", "Gen3"));
        Assert.True(pPeg3.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x250 0x1 0x0")), string.Join(" || ", pPeg3.RuntimeCommands));

        var after = ApplyAndReload(rom, "uefi.lga1155-pcie-link-speed", ("Slot1", "Gen3"), ("Slot2", "Gen2"));
        Assert.Equal(3, Find(after, "PCIEX16_1 Link Speed", 0).OptimalDefault);
        Assert.Equal(2, Find(after, "PCIEX16_2 Link Speed").OptimalDefault);
        Assert.Equal(0, Find(after, "PCIEX16_3 Link Speed").OptimalDefault);
        Assert.True(FindAll(after, "PCIEX16_1 Link Speed").All(q => q.Visibility == SetupVisibility.Normal),
            "both PCIEX16_1 HII copies must be unlocked (the NB PCIe Configuration twin included)");
    }

    [Fact]
    public void PcieLinkSpeed_GateRejectsPegOnlyBoards_AndAcceptsAsrockSlots()
    {
        // Z68/P67/MSI shape: only PEG3 - Gen X -> N/A.
        byte[] pegOnly = BuildRom(PcieQuestionsPegOnly());
        Assert.False(PreviewOf(pegOnly, "uefi.lga1155-pcie-link-speed").IsApplicable);

        byte[] asrock = BuildRom(PcieQuestionsAsrock());
        var prev = PreviewOf(asrock, "uefi.lga1155-pcie-link-speed");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("2 link-speed slot(s) (Setup+0x217..+0x218)", prev.Summary);
        var p = PreviewOf(asrock, "uefi.lga1155-pcie-link-speed", ("Slot2", "Gen3"), ("Slot3", "Gen2"));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x217 0x1 0x3")), string.Join(" || ", p.RuntimeCommands));
        Assert.True(p.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x218 0x1 0x2")), string.Join(" || ", p.RuntimeCommands));
    }

    // ---------------------------------------------------------------- S2 widened dram timings

    [Fact]
    public void DramTimings_WidenedToLga1155_FindsPairsAndTinyTwinAtOffset2_AndStillWorksOnHaswell()
    {
        byte[] ivy = BuildRom(TimingQuestions());
        var prev = PreviewOf(ivy, "uefi.lga1150-dram-timings");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("DRAM Timing Control:", prev.Summary);
        Assert.Contains("tCL 0 @+0x00 (string +0x01)", prev.Summary);
        Assert.Contains("tRFC 0 @+0xF6 (string +0xF8)", prev.Summary);
        Assert.Contains("tCMD 0 @+0x217 (string +0x218)", prev.Summary);

        var p9 = PreviewOf(ivy, "uefi.lga1150-dram-timings", ("Cas", "9"), ("Rcd", "9"), ("Rp", "9"), ("Ras", "24"), ("Trfc", "208"), ("Cmd", "1"));
        Assert.True(p9.IsApplicable, p9.Summary);
        Assert.Contains("tCL 9 @+0x00", p9.Summary);
        Assert.Contains("tRFC 208 @+0xF6", p9.Summary);
        Assert.Contains("tCMD 1 @+0x217", p9.Summary);
        Assert.True(p9.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0x0 0x1 0x9")), string.Join(" || ", p9.RuntimeCommands));
        Assert.True(p9.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0xF6 0x2 0xD0")), string.Join(" || ", p9.RuntimeCommands));
        Assert.True(p9.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0x217 0x1 0x1")), string.Join(" || ", p9.RuntimeCommands));
        Assert.False(p9.RuntimeCommands.Any(c => c.Contains("TIMING_SETTINGS_NAME:0x1 0x1")), "String twin must not be written numerically");
        Assert.False(p9.RuntimeCommands.Any(c => c.Contains("TIMING_SETTINGS_NAME:0xF8 0x")), "String tRFC twin must not be written numerically");

        // LGA1150 (Haswell 0x306C3) keeps working (widened gate accepts both generations).
        byte[] haswell = BuildRom(TimingQuestions(), CpuHaswell, 0x19, true);
        Assert.True(PreviewOf(haswell, "uefi.lga1150-dram-timings").IsApplicable);

        // A board without the TIMING store (e.g. MSI LGA1155) stays N/A; a non-Sandy/Haswell CPUID is rejected.
        byte[] noStore = BuildRom(TurboQuestions());
        Assert.False(PreviewOf(noStore, "uefi.lga1150-dram-timings").IsApplicable);
        byte[] skylake = BuildRom(TimingQuestions(), CpuSkylake, 0x19, true);
        Assert.False(PreviewOf(skylake, "uefi.lga1150-dram-timings").IsApplicable);
    }

    // ---------------------------------------------------------------- S5 widened intel-vrm-digi

    [Fact]
    public void IntelVrmDigi_Lga1155Form_IsReadyWith16Items_CleansAsrockNames_AndRefusesApply()
    {
        byte[] rom = BuildRom(DigiQuestions1155());

        var prev = PreviewOf(rom, "uefi.intel-vrm-digi");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 16 DIGI+ Power Control option(s)", prev.Summary);
        Assert.Contains("CPU Load-line Calibration", prev.Summary);
        Assert.Contains("CPU Current Capability", prev.Summary);
        Assert.False(prev.Summary.Contains("VRM Spread Spectrum"), "the CheckBox is not part of the 16-control set");
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x244 0x1")),
            string.Join(" || ", prev.RuntimeCommands));

        // ANSI + doubled-percent option text resolves ("\x1b[1;31;m140%%" == 140% = value 4).
        var p140 = PreviewOf(rom, "uefi.intel-vrm-digi", ("CpuCurrentCapability", "140%"), ("CpuLoadline", "Extreme"), ("DutyControl", "Extreme"), ("CpuPhaseControl", "Extreme"));
        Assert.True(p140.IsApplicable, p140.Summary);
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x244 0x1 0x4")), string.Join(" || ", p140.RuntimeCommands));
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x23C 0x1 0x5")), string.Join(" || ", p140.RuntimeCommands));
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x243 0x1 0x1")), string.Join(" || ", p140.RuntimeCommands));

        // UnlockOnly apply-plan works; the OCMR default is not rewritten.
        var after = ApplyAndReload(rom, "uefi.intel-vrm-digi");
        Assert.Equal(SetupVisibility.Normal, Find(after, "CPU Load-line Calibration").Visibility);
        Assert.Equal(0, Find(after, "CPU Current Capability").OptimalDefault);

        // Mode=Apply is refused on LGA1155 as well (OCMR not StdDefaults-safe).
        var refused = PreviewOf(rom, "uefi.intel-vrm-digi", ("Mode", "Apply"));
        Assert.False(refused.IsApplicable, refused.Summary);
        Assert.Contains("Mode=Apply is not available", refused.Summary);

        // ASRock: ANSI/%s names resolve and the summary is cleaned.
        byte[] asrock = BuildRom([
            OneOf(Setup, "CPU Load-Line Calibration      \x1b[1;37;m%s\x1b[;;m", 0x2E, ["Auto", "Level 1", "Level 2"], form: "Main"),
            OneOf(Setup, "IGPU Load-Line Calibration     \x1b[1;37;m%s\x1b[;;m", 0x33, ["Auto", "Level 1", "Level 2"], form: "Main"),
        ]);
        var prevA = PreviewOf(asrock, "uefi.intel-vrm-digi");
        Assert.True(prevA.IsApplicable, prevA.Summary);
        Assert.Contains("Found 2 DIGI+ Power Control option(s)", prevA.Summary);
        Assert.Contains("CPU Load-Line Calibration", prevA.Summary);
        Assert.False(prevA.Summary.Contains("%s") || prevA.Summary.Contains("\x1b"), prevA.Summary);

        // MSI names are absent -> N/A.
        byte[] msi = BuildRom(OneOf(Setup, "CPU Phase Control", 0x2A, ["Auto", "Disabled"], form: "Green Power"));
        Assert.False(PreviewOf(msi, "uefi.intel-vrm-digi").IsApplicable);
    }

    [Fact]
    public void IntelVrmDigi_Lga1150Path_IsUnchanged_StillHaswell11Items()
    {
        // Haswell 0x306C3 with the ASUS LGA1150 'DIGI+ VRM' form must still take the LGA1150 branch (11 items).
        byte[] haswell = BuildRom([
            OneOf(Ocmr, "CPU Load-line Calibration", 0x51D, ["Auto", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5", "Level 6", "Level 7", "Level 8", "Level 9"], form: "DIGI+ VRM"),
            OneOf(Ocmr, "CPU VRM Switching Frequency", 0x51E, ["Auto", "Manual"], form: "DIGI+ VRM"),
            Num(Ocmr, "  Fixed CPU VRM Switching Frequency(KHz)", 0x51F, 500, min: 250, hidden: true, form: "DIGI+ VRM"),
            OneOf(Ocmr, "VRM Spread Spectrum", 0x521, ["Disabled", "Enabled"], hidden: true, form: "DIGI+ VRM"),
            OneOf(Ocmr, "Active Frequency Mode", 0x522, ["Disabled", "Enabled"], hidden: true, form: "DIGI+ VRM"),
            OneOf(Ocmr, "CPU Power Phase Control", 0x523, ["Auto", "Standard", "Optimized", "Extreme"], form: "DIGI+ VRM"),
            OneOf(Ocmr, "  Power Phase Response", 0x524, ["Ultra Fast", "Fast", "Medium", "Regular"], hidden: true, form: "DIGI+ VRM"),
            OneOf(Ocmr, "CPU Power Duty Control", 0x525, ["T.Probe", "Extreme"], form: "DIGI+ VRM"),
            OneOf(Ocmr, "CPU Current Capability", 0x526, ["Auto", "100%", "110%", "120%", "130%", "140%"], form: "DIGI+ VRM"),
            OneOf(Ocmr, "iGPU Load-line Calibration", 0x52B, ["Auto", "Regular", "High", "Extreme"], hidden: true, form: "DIGI+ VRM"),
            OneOf(Ocmr, "iGPU Current Capability", 0x52C, ["100%", "110%", "120%", "130%", "140%"], hidden: true, form: "DIGI+ VRM"),
        ], CpuHaswell, 0x19, true);
        var prev = PreviewOf(haswell, "uefi.intel-vrm-digi");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 11 LGA1150 DIGI+ VRM option(s)", prev.Summary);
    }

    // ---------------------------------------------------------------- S7 igpu DVMT fix

    [Fact]
    public void IgpuDvmt_Z77_TargetsIgpuMemory_AndNeverStepsGttSize()
    {
        byte[] rom = BuildRom(IgpuQuestions1155());

        var prev = PreviewOf(rom, "uefi.igpu-dvmt-aperture");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 5 iGPU DVMT/Aperture option(s)", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'iGPU Memory' [Setup+0x21F] -> 2 (64M)")), string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.PlannedSteps.Any(s => s.Contains("GTT Size")), "GTT Size must not be stepped when iGPU Memory exists");
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'Aperture Size' [Setup+0x1CA] -> 2 (512MB)")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'DVMT Total Gfx Mem' [Setup+0x220] -> 2 (MAX)")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x21F 0x1 0x2")), string.Join(" || ", prev.RuntimeCommands));

        var after = ApplyAndReload(rom, "uefi.igpu-dvmt-aperture");
        Assert.Equal(2, Find(after, "iGPU Memory", 0).OptimalDefault); // 64M
        Assert.Equal(0, Find(after, "GTT Size").OptimalDefault);       // untouched (GTT is skipped when iGPU Memory exists)
        Assert.Equal(2, Find(after, "Aperture Size").OptimalDefault);  // 512MB
    }

    [Fact]
    public void IgpuDvmt_WithoutIgpuMemory_KeepsGttFallback()
    {
        byte[] rom = BuildRom(IgpuQuestionsNoIgpuMemory());
        var prev = PreviewOf(rom, "uefi.igpu-dvmt-aperture");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 3 iGPU DVMT/Aperture option(s)", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'GTT Size'")), string.Join(" | ", prev.PlannedSteps));
    }

    // ---------------------------------------------------------------- S9 sata fix

    [Fact]
    public void SataAhciVmd_Z77_NeverTargetsBareSataMode_OnlySataModeSelection()
    {
        byte[] rom = BuildRom(SataQuestions1155());

        var prev = PreviewOf(rom, "uefi.sata-ahci-vmd");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1 SATA mode / VMD / RST option(s): SATA Mode Selection", prev.Summary);
        Assert.DoesNotContain("SATA Mode,", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'SATA Mode Selection'") && s.Contains("-> 2 (AHCI)")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.PlannedSteps.Any(s => s.Contains("'SATA Mode'")), "the SATA enable toggle must never be planned");
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("Setup:0x152")),
            "no runtime write to the SATA enable toggle: " + string.Join(" || ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x153 0x1 0x2")), string.Join(" || ", prev.RuntimeCommands));

        var after = ApplyAndReload(rom, "uefi.sata-ahci-vmd");
        Assert.Equal(2, Find(after, "SATA Mode Selection").OptimalDefault);
        Assert.Equal(0, Find(after, "SATA Mode").OptimalDefault); // Enabled(0) untouched — never flipped to Disabled(1)
    }

    [Fact]
    public void SataAhciVmd_MsiSataModeWithAhciOption_IsStillTargeted()
    {
        byte[] msi = BuildRom(SataQuestionsMsi());
        var prev = PreviewOf(msi, "uefi.sata-ahci-vmd");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("SATA Mode", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("'SATA Mode'") && s.Contains("(AHCI Mode)")), string.Join(" | ", prev.PlannedSteps));
    }
}
