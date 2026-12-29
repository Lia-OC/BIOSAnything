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
/// LGA1150 (Haswell / Haswell Refresh / Devil's Canyon / Broadwell-C) recipe wave —
/// research/older-platforms-lga1150.md §4:
///   #5 uefi.rebar-enabler gate fix (Memory Remap is not 4G decoding),
///   #1 uefi.intel-vrm-digi widened to the ASUS LGA1150 DIGI+ VRM form,
///   #2 uefi.lga1150-bclk-strap, #3 uefi.lga1150-dram-timings, #12 uefi.lga1150-oc-lock,
///   #4 uefi.dram-voltage-unlock G1 fix (ASUS String-typed DRAM Voltage on OCMR C05FBA7D).
/// Synthetic ROMs mirror the real ASUS varstore GUIDs (Setup EC87D643, OCMR C05FBA7D, TIMING 93C483A1) and carry a
/// Haswell 0x306C3 microcode FFS so the CPUID gate is exercised end-to-end; negatives cover non-Haswell CPUIDs.
/// </summary>
public sealed class OldIntelRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Timing = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";
    private const string Hwm = "SetupHWMOneof";
    private const uint CpuHaswell = 0x000306C3;
    private const uint CpuBroadwellC = 0x00040671;
    private const uint CpuSkylake = 0x000506E0;   // must be rejected
    private const uint CpuCoffeelake = 0x000906E0;

    private static readonly string[] NewRecipeIds =
    [
        "uefi.lga1150-bclk-strap",
        "uefi.lga1150-dram-timings",
        "uefi.lga1150-oc-lock",
    ];

    private enum QKind { OneOf, Numeric, CheckBox, String }

    private sealed record TestQ(
        string Name, string VarStore, QKind Kind, string[] Options, int Offset,
        int Min = 0, int Max = 0, int Def = 0, bool Hidden = false, string Form = "Ai Tweaker", string Help = "help");

    private static TestQ OneOf(string vs, string name, int offset, string[] options, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.OneOf, options, offset, Def: 0, Hidden: hidden, Form: form);

    private static TestQ Num(string vs, string name, int offset, int max, int min = 0, int def = 0, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.Numeric, [], offset, Min: min, Max: max, Def: def, Hidden: hidden, Form: form);

    private static TestQ Check(string vs, string name, int offset, bool hidden = false, string form = "Ai Tweaker") =>
        new(name, vs, QKind.CheckBox, [], offset, Hidden: hidden, Form: form);

    private static TestQ Str(string vs, string name, int offset, bool hidden = false, string form = "DRAM Timing Control") =>
        new(name, vs, QKind.String, [], offset, Hidden: hidden, Form: form);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "lga1150.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "lga1150_after.rom",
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

    private static byte[] BuildRom(params TestQ[] questions) => BuildRom(questions, CpuHaswell, 0x19, withMicrocode: true);

    /// <summary>
    /// Appends an AMI NVAR <c>StdDefaults</c> record to a synthetic image (the real Z97-A / Z87-A / H81M-E / B85M-G
    /// ROMs all carry several). This is what arms the engine's StdDefaults dual-sync fallback for non-Setup varstores,
    /// so the "Ai Tweaker defaults are refused on Apply" guard can be exercised end to end.
    /// </summary>
    private static byte[] WithStdDefaults(byte[] rom, int dataLen = 64)
    {
        byte[] name = Encoding.ASCII.GetBytes("StdDefaults\0");
        int size = 10 + 16 + name.Length + dataLen;
        byte[] nvar = new byte[size];
        Encoding.ASCII.GetBytes("NVAR").CopyTo(nvar, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(nvar.AsSpan(4, 2), (ushort)size);
        nvar[6] = 0xFF; nvar[7] = 0xFF; nvar[8] = 0xFF;
        nvar[9] = 0x86; // valid | localGuid | asciiName
        new Guid("4599D26F-1A11-49B8-B91F-858745CFF824").TryWriteBytes(nvar.AsSpan(10, 16));
        Buffer.BlockCopy(name, 0, nvar, 26, name.Length);
        var result = new byte[rom.Length + nvar.Length];
        Buffer.BlockCopy(rom, 0, result, 0, rom.Length);
        Buffer.BlockCopy(nvar, 0, result, rom.Length, nvar.Length);
        return result;
    }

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
            : vn.Equals(Ocmr, StringComparison.OrdinalIgnoreCase) ? Lga1150Gates.OcmrVarStoreGuid
            : vn.Equals(Timing, StringComparison.OrdinalIgnoreCase) ? Lga1150Gates.OcmrTimingVarStoreGuid
            : new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32");

        var strs = new List<string> { "LGA1150 Setup" };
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

                if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); } // EFI_IFR_SUPPRESS_IF (len 2, scope) + EFI_IFR_TRUE (len 2)

                if (q.Kind == QKind.String)
                {
                    byte[] d = new byte[14];
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), m.NameId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), m.HelpId);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qidCur);
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), VsId(q.VarStore));
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
                    d[10] = 0x00; // QFlags
                    d[11] = 0x01; // MinSize
                    d[12] = 0x10; // MaxSize
                    d[13] = 0x00; // Flags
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
                    d[10] = 0x00; // QFlags
                    d[11] = (byte)(q.Def != 0 ? 0x01 : 0x00); // CheckBox flags: bit0 = default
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

    // ---------------------------------------------------------------- fixtures (Z97-A 3503 shape)

    private static TestQ[] BclkQuestions() =>
    [
        OneOf(Ocmr, "  CPU Strap", 0x06, ["Auto", "100MHz", "125MHz", "167MHz", "250MHz"], hidden: true),
        OneOf(Ocmr, "  CPU Strap", 0x07, ["100MHz", "125MHz", "167MHz", "250MHz"], hidden: true),
        OneOf(Ocmr, "  PLL Selection", 0x08, ["Auto", "LC PLL", "SB PLL"], hidden: true),
        OneOf(Ocmr, "  Filter PLL", 0x09, ["Auto", "Low BCLK Mode", "High BCLK Mode"], hidden: true),
        Str(Ocmr, "  BCLK Frequency", 0x0C, hidden: true, form: "Ai Tweaker"),
        OneOf(Ocmr, "BCLK Frequency : DRAM Frequency Ratio", 0x6E, ["Auto", "100:133", "100:100"], hidden: true),
    ];

    /// <summary>H81M-E 3602 places the BCLK cluster two bytes earlier (0x04/0x05/0x06/0x07/0x0A/0x6C).</summary>
    private static TestQ[] BclkQuestionsH81() =>
    [
        OneOf(Ocmr, "  CPU Strap", 0x04, ["Auto", "100MHz", "125MHz", "167MHz", "250MHz"], hidden: true),
        OneOf(Ocmr, "  CPU Strap", 0x05, ["100MHz", "125MHz", "167MHz", "250MHz"], hidden: true),
        OneOf(Ocmr, "  PLL Selection", 0x06, ["Auto", "LC PLL", "SB PLL"], hidden: true),
        OneOf(Ocmr, "  Filter PLL", 0x07, ["Auto", "Low BCLK Mode", "High BCLK Mode"], hidden: true),
        Str(Ocmr, "  BCLK Frequency", 0x0A, hidden: true, form: "Ai Tweaker"),
        OneOf(Ocmr, "BCLK Frequency : DRAM Frequency Ratio", 0x6C, ["Auto", "100:133", "100:100"], hidden: true),
    ];

    private static TestQ[] TimingQuestions() =>
    [
        // Strings (visible display fields) + hidden blank-named 8-bit numeric twins one byte earlier.
        Str(Timing, "DRAM CAS# Latency", 0x01, form: "DRAM Timing Control"),
        Num(Timing, "", 0x00, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# to CAS# Delay", 0x53, form: "DRAM Timing Control"),
        Num(Timing, "", 0x52, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# PRE Time", 0x7C, form: "DRAM Timing Control"),
        Num(Timing, "", 0x7B, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM RAS# ACT Time", 0xA5, form: "DRAM Timing Control"),
        Num(Timing, "", 0xA4, 255, hidden: true, form: "DRAM Timing Control"),
        Str(Timing, "DRAM Command Rate", 0x218, form: "DRAM Timing Control"),
        Num(Timing, "", 0x217, 255, hidden: true, form: "DRAM Timing Control"),
    ];

    private static TestQ[] OcLockQuestions() =>
    [
        OneOf(Setup, "Overclocking lock", 0x34, ["Disabled", "Enabled"], form: "Main"),
        OneOf(Setup, "Overclocking lock", 0x34, ["Disabled", "Enabled"], hidden: true, form: "CPU Configuration"),
        OneOf(Setup, "Package power limit lock", 0x3A, ["Disabled", "Enabled"], form: "Main"),
        OneOf(Setup, "Platform power limit lock", 0x77, ["Disabled", "Enabled"], form: "Main"),
        // RstHiiConfig text table rows that carry the same name but are RAID-volume placements, not the lock.
        OneOf("RstHiiConfig", "Platform power limit lock", 0x2D, ["    Cpu Power Limit1 Time", "X"], hidden: true, form: "Create RAID Volume"),
    ];

    private static TestQ[] VrmDigiQuestions() =>
    [
        OneOf(Ocmr, "CPU Load-line Calibration", 0x51D, ["Auto", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5", "Level 6", "Level 7", "Level 8", "Level 9"], form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU VRM Switching Frequency", 0x51E, ["Auto", "Manual"], form: "DIGI+ VRM"),
        Num(Ocmr, "  Fixed CPU VRM Switching Frequency(KHz)", 0x51F, 500, min: 250, hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "VRM Spread Spectrum", 0x521, ["Disabled", "Enabled"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "Active Frequency Mode", 0x522, ["Disabled", "Enabled"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Power Phase Control", 0x523, ["Auto", "Standard", "Optimized", "Extreme"], form: "DIGI+ VRM"),
        OneOf(Ocmr, "  Power Phase Response", 0x524, ["Ultra Fast", "Fast", "Medium", "Regular"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Power Duty Control", 0x525, ["T.Probe", "Extreme"], form: "DIGI+ VRM"),
        OneOf(Ocmr, "CPU Current Capability", 0x526, ["Auto", "100%", "110%", "120%", "130%", "\x1b[1;31;m140%"], form: "DIGI+ VRM"),
        OneOf(Ocmr, "iGPU Load-line Calibration", 0x52B, ["Auto", "Regular", "High", "Extreme"], hidden: true, form: "DIGI+ VRM"),
        OneOf(Ocmr, "iGPU Current Capability", 0x52C, ["100%", "110%", "120%", "130%", "\x1b[1;31;m140%"], hidden: true, form: "DIGI+ VRM"),
    ];

    // ---------------------------------------------------------------- registration + gates

    [Fact]
    public void OldIntel_Recipes_AreRegisteredWithUniqueIds_AndDefaultUnlockOnly()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (string id in NewRecipeIds)
        {
            var r = recipes.FirstOrDefault(x => x.Id == id);
            Assert.True(r != null, $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var pr = (IParameterizedModRecipe)r!;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"),
                $"{id} must default to Mode=UnlockOnly");
        }
    }

    [Fact]
    public void Lga1150Gates_NormalizeLabel_StripsAnsiAndDoubledPercent()
    {
        Assert.Equal("140%", Lga1150Gates.NormalizeLabel("\x1b[1;31;m140%"));
        Assert.Equal("140%", Lga1150Gates.NormalizeLabel("\x1b[1;31;m140%%"));
        Assert.Equal("Level 5", Lga1150Gates.NormalizeLabel("  Level 5 "));
    }

    [Fact]
    public void BclkStrap_NotApplicable_OnNeutralAndNonHaswellRoms()
    {
        // Neutral ROM: no CPU Strap 125MHz option / no ratio selector.
        byte[] neutral = BuildRom(OneOf(Ocmr, "Some Option", 0x06, ["Auto", "Enabled"]));
        Assert.False(PreviewOf(neutral, "uefi.lga1150-bclk-strap").IsApplicable);
        Assert.False(PreviewOf(neutral, "uefi.lga1150-dram-timings").IsApplicable);
        Assert.False(PreviewOf(neutral, "uefi.lga1150-oc-lock").IsApplicable);

        // Skylake / Coffee Lake CPUIDs are outside the Haswell/Broadwell-C allow-list.
        Assert.False(PreviewOf(BuildRom(BclkQuestions(), CpuSkylake, 0x19, true), "uefi.lga1150-bclk-strap").IsApplicable);
        Assert.False(PreviewOf(BuildRom(BclkQuestions(), CpuCoffeelake, 0x19, true), "uefi.lga1150-bclk-strap").IsApplicable);

        // No microcode at all -> gate fails closed.
        Assert.False(PreviewOf(BuildRom(BclkQuestions(), CpuHaswell, 0x19, withMicrocode: false), "uefi.lga1150-bclk-strap").IsApplicable);

        // CPU Strap without the 125MHz option (non-K-capable SKU list) -> gate rejects.
        byte[] noStrap = BuildRom([
            OneOf(Ocmr, "  CPU Strap", 0x06, ["Auto", "100MHz"]),
            OneOf(Ocmr, "BCLK Frequency : DRAM Frequency Ratio", 0x6E, ["Auto", "100:133", "100:100"]),
        ]);
        Assert.False(PreviewOf(noStrap, "uefi.lga1150-bclk-strap").IsApplicable);

        // Broadwell-C (0x40671) is accepted as well.
        Assert.True(PreviewOf(BuildRom(BclkQuestions(), CpuBroadwellC, 0x1D, true), "uefi.lga1150-bclk-strap").IsApplicable);
    }

    // ---------------------------------------------------------------- #2 BCLK strap

    [Fact]
    public void BclkStrap_Z97A_ResolvesBothStrapTwinsFromVarRef_AndExportsRuntimeWrites()
    {
        byte[] rom = BuildRom(BclkQuestions());

        var prev = PreviewOf(rom, "uefi.lga1150-bclk-strap");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("125MHz", prev.Summary);
        Assert.Contains("+0x6", prev.Summary);
        Assert.Contains("+0x7", prev.Summary);
        Assert.Contains("Filter PLL", prev.Summary);

        // Display twin (Auto/100/125/167/250) -> 125MHz = 2 at +0x06; numeric twin (100/125/167/250) -> 1 at +0x07.
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x6 0x1 0x2")),
            string.Join(" || ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x7 0x1 0x1")),
            string.Join(" || ", prev.RuntimeCommands));
        // Filter PLL High BCLK Mode = 2 at +0x09.
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x9 0x1 0x2")),
            string.Join(" || ", prev.RuntimeCommands));
        // BCLK Frequency is a String field: unlock-only, never a numeric write (the ratio selector still emits one).
        Assert.False(prev.RuntimeCommands.Any(c => c.StartsWith("BCLK Frequency: ", StringComparison.Ordinal)
                                                || c.StartsWith("  BCLK Frequency: ", StringComparison.Ordinal)),
            "String BCLK Frequency must not get a numeric setup_var_cv write");
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("BCLK Frequency") && s.Contains("String-typed")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.Warnings.Any(w => w.Contains("rev 0x24")), string.Join(" | ", prev.Warnings));

        // 167MHz strap -> display 3 @+0x06, numeric 2 @+0x07.
        var p167 = PreviewOf(rom, "uefi.lga1150-bclk-strap", ("Strap", "167MHz"));
        Assert.True(p167.IsApplicable, p167.Summary);
        Assert.True(p167.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x6 0x1 0x3")), string.Join(" || ", p167.RuntimeCommands));
        Assert.True(p167.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x7 0x1 0x2")), string.Join(" || ", p167.RuntimeCommands));

        // Strap=Leave -> no strap/Filter PLL writes (unlock only, current defaults).
        var pLeave = PreviewOf(rom, "uefi.lga1150-bclk-strap", ("Strap", "Leave"));
        Assert.True(pLeave.IsApplicable, pLeave.Summary);
        Assert.False(pLeave.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x9 0x1 0x2")), "Filter PLL must stay untouched when Strap=Leave");
    }

    [Fact]
    public void BclkStrap_H81Offsets_AreReadFromVarRef_NotHardCoded()
    {
        byte[] rom = BuildRom(BclkQuestionsH81());
        var prev = PreviewOf(rom, "uefi.lga1150-bclk-strap");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x4 0x1 0x2")), string.Join(" || ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x5 0x1 0x1")), string.Join(" || ", prev.RuntimeCommands));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x7 0x1 0x2")), string.Join(" || ", prev.RuntimeCommands));
        // 0x06 on H81 is PLL Selection (Auto = 0), not a CPU Strap write; the Z97 strap value 2 must never appear there.
        Assert.False(prev.RuntimeCommands.Any(c => c.Contains("SETTINGS_NAME:0x6 0x1 0x2")), "0x06 is PLL Selection on H81, not CPU Strap");
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("PLL Selection: setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x6 0x1 0x0")),
            string.Join(" || ", prev.RuntimeCommands));
    }

    [Fact]
    public void BclkStrap_Apply_WritesDefaultsOnlyWithoutStdDefaults_AndRefusesOnRealRomShape()
    {
        // 1) Synthetic image with no AMI StdDefaults record: Apply rewrites the IFR defaults (safe — nothing to dual-sync).
        byte[] plain = BuildRom(BclkQuestions());
        var written = ApplyAndReload(plain, "uefi.lga1150-bclk-strap", ("Mode", "Apply"));
        Assert.Equal(2, Find(written, "CPU Strap", 0).OptimalDefault);   // display twin: 125MHz
        Assert.Equal(1, Find(written, "CPU Strap", 1).OptimalDefault);   // numeric twin: 125MHz
        Assert.Equal(2, Find(written, "Filter PLL").OptimalDefault);     // High BCLK Mode
        Assert.True(FindAll(written, "CPU Strap").All(q => q.Visibility == SetupVisibility.Normal),
            "both CPU Strap selectors must be unhidden");

        // 2) Z97-A shape (AMI NVAR StdDefaults record present, as on every real ASUS LGA1150 ROM): Apply must REFUSE
        //    the OCMR default write — SetOptimalDefault would dual-sync OCMR offsets into the Setup-layout record.
        byte[] withStd = WithStdDefaults(BuildRom(BclkQuestions()));
        var img = Fresh(withStd);
        Assert.True(((BiosStudio.Engines.Uefi.Hii.UefiSetupModel)img.Setup!).NvramDefaults.Any(n => n.Name == "StdDefaults"),
            "the synthetic NVAR StdDefaults record must be discovered by NvramDefaultsStore");

        var res = PlanOf(img, "uefi.lga1150-bclk-strap", ("Mode", "Apply"));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.True(res.Warnings.Any(w => w.Contains("StdDefaults")), string.Join(" | ", res.Warnings));
        Assert.Contains("refused", res.Summary);
        Assert.Equal(0, res.Plan.Operations.Count(o => o.Description.Contains("StdDefaults", StringComparison.OrdinalIgnoreCase)));

        var after = ApplyAndReload(withStd, "uefi.lga1150-bclk-strap", ("Mode", "Apply"));
        var straps = FindAll(after, "CPU Strap");
        Assert.True(straps.Count == 2, $"expected both CPU Strap selectors, got {straps.Count}");
        Assert.True(straps.All(q => q.Visibility == SetupVisibility.Normal), "both CPU Strap selectors must be unhidden");
        Assert.True(straps.All(q => q.OptimalDefault == 0), "OCMR defaults must NOT be rewritten (StdDefaults would be corrupted)");
        Assert.Equal(SetupVisibility.Normal, Find(after, "Filter PLL").Visibility);
    }

    // ---------------------------------------------------------------- #3 DRAM timings

    [Fact]
    public void DramTimings_GateAndPreview_PairsStringWithNumericTwin()
    {
        byte[] rom = BuildRom(TimingQuestions());

        var prev = PreviewOf(rom, "uefi.lga1150-dram-timings");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("DRAM Timing Control: 10 q", prev.Summary);
        Assert.Contains("tCL 0 @+0x00 (string +0x01)", prev.Summary);
        Assert.Contains("tRCD 0 @+0x52 (string +0x53)", prev.Summary);

        var p9 = PreviewOf(rom, "uefi.lga1150-dram-timings", ("Cas", "9"), ("Rcd", "9"), ("Rp", "9"), ("Ras", "24"));
        Assert.True(p9.IsApplicable, p9.Summary);
        Assert.Contains("tCL 9 @+0x00 (string +0x01)", p9.Summary);
        Assert.Contains("tRAS 24 @+0xA4 (string +0xA5)", p9.Summary);
        Assert.True(p9.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0x0 0x1 0x9")),
            string.Join(" || ", p9.RuntimeCommands));
        Assert.True(p9.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0xA4 0x1 0x18")),
            string.Join(" || ", p9.RuntimeCommands));
        // The String display twin is unlock-only: no numeric write at +0x01 / +0x53 ...
        Assert.False(p9.RuntimeCommands.Any(c => c.Contains("TIMING_SETTINGS_NAME:0x1 0x1")), "String twin must not be written numerically");
        Assert.False(p9.RuntimeCommands.Any(c => c.Contains("TIMING_SETTINGS_NAME:0x53 0x1")), "String twin must not be written numerically");

        // Clamp to the IFR 0..255 range.
        var pClamp = PreviewOf(rom, "uefi.lga1150-dram-timings", ("Cas", "300"));
        Assert.True(pClamp.IsApplicable, pClamp.Summary);
        Assert.Contains("tCL 255 @+0x00", pClamp.Summary);
    }

    [Fact]
    public void DramTimings_NotApplicable_WithoutFormOrTwin()
    {
        // No DRAM Timing Control form.
        byte[] noForm = BuildRom(OneOf(Ocmr, "CPU Strap", 0x06, ["Auto", "125MHz"]));
        Assert.False(PreviewOf(noForm, "uefi.lga1150-dram-timings").IsApplicable);

        // CAS String without the numeric twin at offset-1.
        byte[] noTwin = BuildRom(Str(Timing, "DRAM CAS# Latency", 0x01, form: "DRAM Timing Control"));
        Assert.False(PreviewOf(noTwin, "uefi.lga1150-dram-timings").IsApplicable);

        // Non-Haswell CPUID rejected.
        byte[] skylake = BuildRom(TimingQuestions(), CpuSkylake, 0x19, true);
        Assert.False(PreviewOf(skylake, "uefi.lga1150-dram-timings").IsApplicable);
    }

    // ---------------------------------------------------------------- #12 OC lock

    [Fact]
    public void OcLock_FindsThreeLocksInSetupVarstore_AndIgnoresRstHiiRows()
    {
        byte[] rom = BuildRom(OcLockQuestions());

        var prev = PreviewOf(rom, "uefi.lga1150-oc-lock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.Contains("Found 3 LGA1150 OC-lock option(s)", prev.Summary);
        Assert.Contains("Overclocking lock (Setup+0x34)", prev.Summary);
        Assert.Contains("Package power limit lock (Setup+0x3A)", prev.Summary);
        Assert.Contains("Platform power limit lock (Setup+0x77)", prev.Summary);
        Assert.False(prev.Summary.Contains("RstHiiConfig"), "RAID-volume rows must not be matched as OC locks");
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0x34 0x1 0x0")), string.Join(" || ", prev.RuntimeCommands));

        // Apply writes Disabled (0) defaults for the Setup varstore (StdDefaults-safe) and unhides the twin.
        var after = ApplyAndReload(rom, "uefi.lga1150-oc-lock", ("Mode", "Apply"));
        Assert.Equal(0, Find(after, "Overclocking lock", 0).OptimalDefault);
        Assert.Equal(0, Find(after, "Package power limit lock").OptimalDefault);
        Assert.Equal(0, Find(after, "Platform power limit lock", 0).OptimalDefault);
        Assert.True(FindAll(after, "Overclocking lock").All(q => q.Visibility == SetupVisibility.Normal),
            "both Overclocking lock copies (Main + CPU Configuration) must be unhidden");
    }

    [Fact]
    public void OcLock_RejectsNonHaswellAndMissingLock()
    {
        Assert.False(PreviewOf(BuildRom(OcLockQuestions(), CpuSkylake, 0x19, true), "uefi.lga1150-oc-lock").IsApplicable);
        Assert.False(PreviewOf(BuildRom(OneOf(Setup, "Some Option", 0x10, ["Disabled", "Enabled"])), "uefi.lga1150-oc-lock").IsApplicable);
        // Lock outside the main Setup varstore is not matched (HWM / other varstores).
        Assert.False(PreviewOf(BuildRom(OneOf(Hwm, "Overclocking lock", 0x34, ["Disabled", "Enabled"])), "uefi.lga1150-oc-lock").IsApplicable);
    }



    // ---------------------------------------------------------------- #4 DRAM voltage String fix (G1)

    [Fact]
    public void DramVoltage_AsusStringRail_IsMatchedUnlocked_AndNeverWritten()
    {
        byte[] rom = BuildRom([
            Str(Ocmr, "DRAM Voltage", 0x3CC, hidden: true, form: "Ai Tweaker"),
            OneOf(Hwm, "VCCSA", 0x16, ["Ignore", "Monitor", "N/A"], hidden: true, form: "Voltage Monitor"),
        ]);

        var prev = PreviewOf(rom, "uefi.dram-voltage-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1 DRAM/VDIMM/SoC voltage option(s)", prev.Summary);
        Assert.Contains("DRAM Voltage [QID 0x", prev.Summary);
        Assert.Contains("String, OCMR+0x3CC]", prev.Summary);
        Assert.Equal(0, prev.RuntimeCommands.Count);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("DRAM Voltage") && s.Contains("String-typed")), string.Join(" | ", prev.PlannedSteps));
        Assert.False(prev.Summary.Contains("VCCSA"), "HWM one-of rows are monitor entries, not voltage rails");

        var after = ApplyAndReload(rom, "uefi.dram-voltage-unlock", ("Mode", "Apply"));
        var rail = Find(after, "DRAM Voltage");
        Assert.Equal(SetupQuestionKind.String, rail.Kind);
        Assert.Equal(0x3CC, rail.VarRef!.ByteOffset);
        Assert.True(rail.OptimalDefault is null or 0, "String rail default must never be written");
        Assert.Equal(SetupVisibility.Normal, rail.Visibility);

        // An option-list DRAM rail (H81M-E QID 49 style) still resolves and exports a runtime write.
        byte[] oneOf = BuildRom(OneOf(Ocmr, "DRAM Voltage", 0x375, ["Auto", "1.35V", "1.50V", "1.55V", "1.60V", "1.65V"]));
        var pOneOf = PreviewOf(oneOf, "uefi.dram-voltage-unlock");
        Assert.True(pOneOf.IsApplicable, pOneOf.Summary);
        Assert.Contains("Found 1 DRAM/VDIMM/SoC voltage option(s)", pOneOf.Summary);
        Assert.True(pOneOf.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x375 0x1 0x0")),
            string.Join(" || ", pOneOf.RuntimeCommands));
        var pMax = PreviewOf(oneOf, "uefi.dram-voltage-unlock", ("SetVoltage", "Max"));
        Assert.True(pMax.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x375 0x1 0x5")),
            string.Join(" || ", pMax.RuntimeCommands));
    }

    [Fact]
    public void DramVoltage_StringRailApply_RefusesOcmrDefaultWrite()
    {
        // The Z97-A shape also carries the Setup StdDefaults record on real ROMs; without one the Apply write is allowed
        // only for non-String rails. A String rail never sets SetDefault, so no write is attempted at all.
        byte[] rom = BuildRom(Str(Ocmr, "DRAM Voltage", 0x3CC, hidden: true, form: "Ai Tweaker"));
        var img = Fresh(rom);
        var res = PlanOf(img, "uefi.dram-voltage-unlock", ("Mode", "Apply"));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(0, res.Plan.Operations.Count(o => o.Description.Contains("StdDefaults", StringComparison.OrdinalIgnoreCase)));
    }

    // ---------------------------------------------------------------- #5 ReBAR gate fix (G2)

    [Fact]
    public void ReBarEnabler_MemoryRemapIsNotAbove4G_AndRealOptionsStillMatch()
    {
        // Z87-A / H81M-E / B85M-G shape: only `Memory Remap`, whose HELP text mentions "above 4G".
        byte[] remap = BuildRom(new TestQ("Memory Remap", Setup, QKind.OneOf, ["Disabled", "Enabled"], 0x327,
            Form: "Main", Help: "Enable or disable memory remap above 4G."));
        var prevRemap = PreviewOf(remap, "uefi.rebar-enabler");
        Assert.False(prevRemap.IsApplicable, prevRemap.Summary);
        Assert.Contains("Memory Remap is not 4G decoding", prevRemap.Summary);
        Assert.Equal(0, prevRemap.RuntimeCommands.Count);

        // Z97-A shape: Above 4G Decoding (x2: Main + Boot) + Prefetchable Memory above 4G checkboxes.
        byte[] z97 = BuildRom([
            OneOf(Setup, "Above 4G Decoding", 0x01, ["Disabled", "Enabled"], form: "Main"),
            OneOf(Setup, "Above 4G Decoding", 0x01, ["Disabled", "Enabled"], hidden: true, form: "Boot"),
            OneOf(Setup, "Prefetchable Memory above 4G", 0x18F, ["Disabled", "Enabled"], form: "Main"),
            OneOf(Setup, "Prefetchable Memory above 4G", 0x190, ["Disabled", "Enabled"], form: "Main"),
            new TestQ("Memory Remap", Setup, QKind.OneOf, ["Disabled", "Enabled"], 0x327, Form: "Main", Help: "Enable or disable memory remap above 4G."),
        ]);
        var prevZ97 = PreviewOf(z97, "uefi.rebar-enabler");
        Assert.True(prevZ97.IsApplicable, prevZ97.Summary);
        Assert.Contains("Found 4 Above 4G / ReBAR setup option(s)", prevZ97.Summary);
        Assert.False(prevZ97.PlannedSteps.Any(s => s.Contains("Memory Remap")), string.Join(" | ", prevZ97.PlannedSteps));
        Assert.False(prevZ97.RuntimeCommands.Any(c => c.Contains("Setup:0x327")), "Memory Remap @Setup+0x327 must never be planned");

        // Laptop bit-count MMIO selectors still match by name (unchanged behaviour).
        byte[] laptop = BuildRom([
            OneOf("SystemConfig", "Above 4GB MMIO Enable", 0xE0, ["Disabled", "Enabled"]),
            OneOf("SystemConfig", "Above 4GB MMIO Limit", 0xEA, ["35bit (512GB)", "40bit (1TB)", "48bit (256TB)"]),
        ]);
        var prevLaptop = PreviewOf(laptop, "uefi.rebar-enabler");
        Assert.True(prevLaptop.IsApplicable, prevLaptop.Summary);
        Assert.Contains("Found 2 Above 4G / ReBAR setup option(s)", prevLaptop.Summary);
        Assert.True(prevLaptop.Warnings.Any(w => w.Contains("bit-count selector")), string.Join(" | ", prevLaptop.Warnings));
    }

    // ---------------------------------------------------------------- #1 intel-vrm-digi widened to LGA1150

    [Fact]
    public void IntelVrmDigi_Lga1150Form_IsReadyWithElevenItems_AndStripsAnsiOptionText()
    {
        byte[] rom = BuildRom(VrmDigiQuestions());

        var prev = PreviewOf(rom, "uefi.intel-vrm-digi");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 11 LGA1150 DIGI+ VRM option(s)", prev.Summary);
        Assert.Contains("CPU Load-line Calibration", prev.Summary);
        Assert.Contains("CPU Current Capability", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x526 0x1")),
            string.Join(" || ", prev.RuntimeCommands));

        // Option text with ANSI colour escapes resolves ("\x1b[1;31;m140%" == 140% = value 5).
        var p140 = PreviewOf(rom, "uefi.intel-vrm-digi", ("CpuCurrentCapability", "140%"), ("CpuLoadline", "Level 5"), ("DutyControl", "Extreme"));
        Assert.True(p140.IsApplicable, p140.Summary);
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x526 0x1 0x5")),
            string.Join(" || ", p140.RuntimeCommands));
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x51D 0x1 0x5")),
            string.Join(" || ", p140.RuntimeCommands));
        Assert.True(p140.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x525 0x1 0x1")),
            string.Join(" || ", p140.RuntimeCommands));

        // UnlockOnly apply-plan succeeds without touching OCMR defaults.
        var after = ApplyAndReload(rom, "uefi.intel-vrm-digi");
        Assert.Equal(SetupVisibility.Normal, Find(after, "VRM Spread Spectrum").Visibility);
        Assert.Equal(0, Find(after, "CPU Current Capability").OptimalDefault);

        // Mode=Apply is refused on LGA1150: OCMR offsets would corrupt the Setup-layout StdDefaults record.
        var refused = PreviewOf(rom, "uefi.intel-vrm-digi", ("Mode", "Apply"));
        Assert.False(refused.IsApplicable, refused.Summary);
        Assert.Contains("Mode=Apply is not available", refused.Summary);
    }

    [Fact]
    public void IntelVrmDigi_Lga1150Form_Negatives()
    {
        // No DIGI+ VRM form (plain neutral ROM with Haswell microcode).
        Assert.False(PreviewOf(BuildRom(OneOf(Setup, "Some Option", 0x10, ["Disabled", "Enabled"])), "uefi.intel-vrm-digi").IsApplicable);

        // Form present but no 'CPU Load-line Calibration' (structural predicate of the LGA1150 gate).
        byte[] noLlc = BuildRom(OneOf(Ocmr, "CPU Current Capability", 0x526, ["Auto", "100%"], form: "DIGI+ VRM"));
        Assert.False(PreviewOf(noLlc, "uefi.intel-vrm-digi").IsApplicable);

        // Non-Haswell CPUID that is in NEITHER allow-list (Z790/Raptor Lake 0xB0670) with the DIGI+ form present.
        byte[] z790 = BuildRom(VrmDigiQuestions(), 0x000B0670, 0x19, true);
        Assert.False(PreviewOf(z790, "uefi.intel-vrm-digi").IsApplicable);
    }
}
