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
/// Memory-OC recipe pack wave 1 (research/memory-oc-recipe-pack-2026-12-28.md §3 R1–R4, R6, R7), registered from
/// <c>Recipes\RecipeRegistryMemOc.cs</c>:
///   * R1 uefi.intel-ddr5-refresh-preset — tREFI / tRFC1 / tRFCpb / MC Refresh Rate / Fine Granularity Refresh mode /
///     Per Bank Refresh, ASUS String+Numeric twins, 32-bit tREFI (G5), tRFC2/4/tRFCsb + tREFIx9 never written;
///   * R2 uefi.amd-am5-refresh-preset — Tref / Trfc1-2-Sb + paired Ctrl=Manual gates (G3), decorated ASRock/MSI names
///     (G1), Trfc1 floor 300;
///   * R3 uefi.amd-am5-odt-rtt — ProcODT + DRAM RTT by RZQ label text, per-P-state copies excluded;
///   * R4 uefi.intel-dram-voltage-preset — DRAM VDD/VDDQ/VPP mV, High DRAM Voltage Mode gate, AllowHighVoltage,
///     step alignment, XMP form exclusion (G7), DDR4 volt-label OneOf;
///   * R6 uefi.intel-odt-rtt-ddr4 — ODT RTT (CHA/CHB) preset + per-knob ohms, Max RTT_WR unlock-only;
///   * R7 uefi.amd-am4-odt-rtt — ProcODT + RttNom/Wr/Park across the OCMR "NN ohms" and AOD "RZQ/n" alphabets.
/// Synthetic ROMs: one AMI Setup form set, OneOf (explicit option values), Numeric (min/max/step/default, w8/w16/w32),
/// String, an optional second form titled "XMP User Profile DIMMA1", the LGA1700 SiInitPreMemFsp PEIM marker FFS for
/// the Intel DDR5 gate and an AMD EFS/$PSP container for the AMD gates.
/// </summary>
public sealed class MemoryOcPackTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string SaSetup = "SaSetup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string AodStx = "AodSetupStx";
    private const string AodRpl = "AodSetupRpl";
    private const string AmdRpl = "AmdSetupRPL";
    private const string AmdSetup = "AmdSetup";
    private const string AodSetup = "AOD_SETUP";

    private const string R1 = "uefi.intel-ddr5-refresh-preset";
    private const string R2 = "uefi.amd-am5-refresh-preset";
    private const string R3 = "uefi.amd-am5-odt-rtt";
    private const string R4 = "uefi.intel-dram-voltage-preset";
    private const string R6 = "uefi.intel-odt-rtt-ddr4";
    private const string R7 = "uefi.amd-am4-odt-rtt";

    private static readonly string[] MemOcIds = [R1, R2, R3, R4, R6, R7];

    // ---------------------------------------------------------------- helpers

    private enum QKind { OneOf, Numeric, String }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long[]? Values,
        long Min, long Max, long Step, long Default, bool Hidden, int Offset, int Form);

    private static TestQ Q(string vs, string name, string[] opts, long[]? values = null, long def = 0, int off = -1,
        bool hidden = false, int form = 0) =>
        new(vs, name, QKind.OneOf, opts, values, 0, 0, 0, def, hidden, off, form);

    private static TestQ N(string vs, string name, long min, long max, long def = 0, long step = 1, int off = -1,
        bool hidden = false, int form = 0) =>
        new(vs, name, QKind.Numeric, [], null, min, max, step, def, hidden, off, form);

    private static TestQ S(string vs, string name, int off = -1, bool hidden = false, int form = 0) =>
        new(vs, name, QKind.String, [], null, 0, 0, 0, 0, hidden, off, form);

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "memoc.rom")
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
        Assert.True(built.Verification.Passed,
            $"{id} rebuild verification failed: " + string.Join(" | ", built.Verification.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "memoc_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static SetupQuestion FindQ(UefiFirmwareImage img, string name, string? varStore = null, SetupQuestionKind? kind = null)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            x.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase))
            && (kind == null || x.Kind == kind));
        Assert.True(q != null, $"question '{name}' ({varStore ?? "any"}, {kind?.ToString() ?? "any kind"}) not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}:{x.Kind}").Distinct()));
        return q!;
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null, SetupQuestionKind kind = SetupQuestionKind.Numeric) =>
        FindQ(img, name, varStore, kind).OptimalDefault ?? -999;

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);

    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- synthetic ROM builder

    private const string XmpTitle = "XMP User Profile DIMMA1";

    /// <summary>FV with an AMI Setup form set. <paramref name="fsp"/> adds the LGA1700 SiInitPreMemFsp PEIM marker FFS.</summary>
    private static byte[] BuildRom(bool fsp, params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Memory OC Setup", "Advanced", XmpTitle };
        var meta = new List<(int NameIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, ois.ToArray()));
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
        static void W16(byte[] d, int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), (ushort)v);
        static int NumSize(long min, long max, long step) =>
            (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4 : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }
        static byte[] Numeric(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = NumSize(min, max, step);
            int gSize = size == 1 ? 1 : size == 2 ? 2 : 4;
            byte[] d = new byte[12 + gSize * 3];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[10] = 0;
            d[11] = (byte)(size == 1 ? 0 : size == 2 ? 1 : 2); // flags & 3 select the min/max/step width -> BitWidth
            void W(int at, long v)
            {
                if (gSize == 1) d[at] = (byte)v;
                else if (gSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), (ushort)v);
                else BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at, 4), (uint)v);
            }
            W(12, min); W(12 + gSize, max); W(12 + gSize * 2, step);
            return d;
        }
        static byte[] Default(ushort defaultId, long value, int size)
        {
            int gSize = size == 1 ? 1 : size == 2 ? 2 : 4;
            byte[] d = new byte[3 + gSize];
            W16(d, 0, defaultId);
            d[2] = size == 1 ? (byte)0x00 : size == 2 ? (byte)0x01 : (byte)0x02; // EFI_IFR_TYPE_NUM_SIZE_8/16/32
            if (gSize == 4) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(3, 4), (uint)value);
            else if (gSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(3, 2), (ushort)value);
            else d[3] = (byte)value;
            return d;
        }
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[14];
            W16(d, 0, ps); W16(d, 2, hs); W16(d, 4, qid); W16(d, 6, vsid); W16(d, 8, off);
            d[10] = 0; d[11] = 1; d[12] = 16; d[13] = 0;
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }

        void EmitQuestion(int i)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(0x10 + i);
            ushort off = (ushort)(q.Offset >= 0 ? q.Offset : 0x10 + i);
            ushort psid = (ushort)(m.NameIdx + 1);

            if (q.Hidden) { Emit(0x0A, true); ops.WriteByte(0x46); ops.WriteByte(0x02); } // SuppressIf TRUE

            if (q.Kind == QKind.Numeric)
            {
                int size = NumSize(q.Min, q.Max, q.Step);
                Emit(0x07, true, Numeric(psid, 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                Emit(0x5B, false, Default(0x0000, q.Default, size));
                Emit(0x29, false);
            }
            else if (q.Kind == QKind.String)
            {
                Emit(0x1C, true, StringQ(psid, 2, qid, VsId(q.VarStore), off));
                Emit(0x29, false);
            }
            else
            {
                Emit(0x05, true, OneOf(psid, 2, qid, VsId(q.VarStore), off));
                for (int j = 0; j < m.OptIdx.Length; j++)
                {
                    long v = q.Values != null ? q.Values[j] : j;
                    // EFI_IFR_ONE_OF_OPTION: StringId(u16), Flags(u8, 0x30 = optimal default), EFI_IFR_TYPE_VALUE:
                    // tag byte 0x00 = u8, 0x01 = u16, 0x02 = u32, then the value. Volt-label OneOfs carry real mV
                    // values (e.g. 1450 = u16).
                    byte type = v > 0xFFFF ? (byte)0x02 : v > 0xFF ? (byte)0x01 : (byte)0x00;
                    byte flags = (byte)(v == q.Default ? 0x30 : 0x00);
                    var opt = new List<byte> { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, type };
                    if (type == 0x02) { opt.Add((byte)v); opt.Add((byte)(v >> 8)); opt.Add((byte)(v >> 16)); opt.Add((byte)(v >> 24)); }
                    else if (type == 0x01) { opt.Add((byte)v); opt.Add((byte)(v >> 8)); }
                    else opt.Add((byte)v);
                    Emit(0x09, false, opt.ToArray());
                }
                Emit(0x29, false);
            }
            if (q.Hidden) Emit(0x29, false);
        }

        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // form 0x2710, title string 2 = "Advanced"
        for (int i = 0; i < questions.Length; i++) if (questions[i].Form == 0) EmitQuestion(i);
        Emit(0x29, false);

        if (questions.Any(q => q.Form == 1))
        {
            Emit(0x01, true, new byte[] { 0x11, 0x27, 0x03, 0x00 }); // form 0x2711, title string 3 = XMP User Profile
            for (int i = 0; i < questions.Length; i++) if (questions[i].Form == 1) EmitQuestion(i);
            Emit(0x29, false);
        }
        Emit(0x29, false); // end formset

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");

        int fvLen = 0x6000;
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
        Buffer.BlockCopy(setupFfs, 0, fv, 0x48, setupFfs.Length);
        if (fsp)
        {
            int fspOff = 0x48 + ((setupFfs.Length + 7) & ~7);
            byte[] fspFfs = FfRebuilder.BuildFfsFile(new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC"), 0x06,
                new byte[] { 0x00, 0x10, 0x00, 0x00 }, 0x10, "SiInitPreMemFsp");
            Buffer.BlockCopy(fspFfs, 0, fv, fspOff, fspFfs.Length);
        }
        return fv;
    }

    /// <summary>Wrap a synthetic FV in a minimal AMD EFS/$PSP container so IsAmdPlatform fires.</summary>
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

    private static byte[] AmdRom(params TestQ[] questions) => WrapAmdEfs(BuildRom(false, questions));

    /// <summary>AM5 marker: the word-boundary "DDR5" question name IsAm5Platform keys on (never a standalone gate).</summary>
    private static TestQ Am5Marker() => Q(AodRpl, "DDR5 Nitro Mode", ["Auto", "Enabled", "Disabled"], off: 0x1B2);

    // ---------------------------------------------------------------- fixtures

    /// <summary>Z790-HERO-shaped Intel DDR5 refresh set: 22 anchors, String+Numeric twins, w32 tREFI, XMP copies, tREFIx9.</summary>
    private static byte[] IntelDdr5RefreshRom() => BuildRom(true,
        Q(SaSetup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], off: 0x520),                       // DDR5 vocabulary, not matched
        S(Ocmr, "DRAM Refresh Interval", 0x2380),
        N(Ocmr, "DRAM Refresh Interval", 0, 262143, off: 0x2B2, hidden: true),                            // w32
        S(Ocmr, "DRAM REF Cycle Time", 0x22A4),
        N(Ocmr, "DRAM REF Cycle Time", 0, 8191, off: 0x29C, hidden: true),
        S(Ocmr, "DRAM REF Cycle Time 2", 0x22B8),
        N(Ocmr, "DRAM REF Cycle Time 2", 0, 8191, off: 0x29E, hidden: true),
        S(Ocmr, "DRAM REF Cycle Time 4", 0x22CC),
        N(Ocmr, "DRAM REF Cycle Time 4", 0, 8191, off: 0x2A0, hidden: true),
        S(Ocmr, "DRAM REF Cycle Time Same Bank", 0x2420),
        N(Ocmr, "DRAM REF Cycle Time Same Bank", 0, 54, off: 0x332, hidden: true),
        Q(Ocmr, "Fine Granularity Refresh mode", ["Auto", "Disabled", "Enabled"], values: [2, 0, 1], def: 2, off: 0x49B),
        Q(SaSetup, "MC Refresh Rate", ["NORMAL Refresh", "1x Refresh", "2x Refresh", "4x Refresh"], values: [0, 1, 2, 3], off: 0x44E),
        Q(SaSetup, "Per Bank Refresh", ["Disabled", "Enabled"], values: [0, 1], def: 1, off: 0x199),
        N(SaSetup, "tREFI", 0, 65535, off: 0x10, hidden: true),
        N(SaSetup, "tRFC", 0, 65535, off: 0x12, hidden: true),
        N(SaSetup, "tRFC2", 0, 15000, off: 0x458, hidden: true),
        N(SaSetup, "tRFC4", 0, 15000, off: 0x45A, hidden: true),
        N(SaSetup, "tRFCpb", 0, 15000, off: 0x456, hidden: true),
        N(Setup, "tREFI", 0, 262143, off: 0xE1B, hidden: true),                                           // MSI w32 copy
        N(Setup, "tRFC1", 0, 8191, off: 0xE25, hidden: true),
        N(Setup, "tRFCPB", 0, 2047, off: 0xE3B, hidden: true),
        N(Ocmr, "tREFIx9", 0, 255, off: 0xD9F, hidden: true),                                             // never matched
        N(Ocmr, "tREFI", 0, 65535, off: 0x102E, form: 1),                                                 // XMP table -> excluded
        N(Ocmr, "DRAM Refresh Interval", 0, 65535, off: 0x1014, form: 1));

    /// <summary>AM5 refresh set: 22 anchors across AmdSetupRPL, AodSetupStx, OCMR twins, decorated Setup names, Bank Refresh Mode.</summary>
    private static byte[] Am5RefreshRom() => AmdRom(
        Am5Marker(),
        Q(AmdRpl, "Trfc1 Ctrl", ["Auto", "Manual"], values: [0, 1], off: 0x12B, hidden: true),
        N(AmdRpl, "Trfc1", 50, 4095, off: 0x12C, hidden: true),
        Q(AmdRpl, "Trfc2 Ctrl", ["Auto", "Manual"], values: [0, 1], off: 0x12E, hidden: true),
        N(AmdRpl, "Trfc2", 50, 4095, off: 0x12F, hidden: true),
        Q(AmdRpl, "TrfcSb Ctrl", ["Auto", "Manual"], values: [0, 1], off: 0x131, hidden: true),
        N(AmdRpl, "TrfcSb", 50, 2047, off: 0x132, hidden: true),
        Q(AodStx, "Tref Ctrl", ["Auto", "Manual"], values: [255, 1], def: 255, off: 0x208, hidden: true),
        N(AodStx, "Tref", 0, 65535, off: 0x209, hidden: true),
        Q(AodRpl, "Bank Refresh Mode", ["Normal", "Fine Granularity", "Mixed Mode", "Auto"], values: [0, 1, 2, 255], def: 255, off: 0x23D, hidden: true),
        S(Ocmr, "Refresh Interval", 0x19A5),
        N(Ocmr, "Refresh Interval", 0, 65535, off: 0x2E0, hidden: true),
        S(Ocmr, "Trfc1", 0x19CD),
        N(Ocmr, "Trfc1", 0, 4095, off: 0x2E2, hidden: true),
        S(Ocmr, "Trfc2", 0x19F5),
        N(Ocmr, "Trfc2", 0, 4095, off: 0x2E4, hidden: true),
        S(Ocmr, "Trfcsb", 0x1A1D),
        N(Ocmr, "Trfcsb", 0, 2047, off: 0x2E6, hidden: true),
        Q(Ocmr, "Bank Refresh Mode", ["Auto", "Normal Mode", "Fine Granularity Refresh Mode", "Mixed(REFab/REFsb) Mode"], values: [255, 0, 1, 2], def: 255, off: 0x335, hidden: true),
        N(Setup, "\u001b{a1#Refresh Interval (tREFI)\u001b{p200#\u001b[1;37;m%d\u001b[;;m", 0, 65535, off: 0x1BF),
        N(Setup, "\u001b{a1#Refresh Cycle Time (tRFC1)\u001b{p200#\u001b[1;37;m%d\u001b[;;m", 0, 2047, off: 0x1C1),
        N(Setup, "\u001b{a1#Refresh Cycle Time (tRFC2)\u001b{p200#\u001b[1;37;m%d\u001b[;;m", 0, 2047, off: 0x1C3),
        N(Setup, "\u001b{a1#Refresh Cycle Time (tRFCSb)\u001b{p200#\u001b[1;37;m%d\u001b[;;m", 0, 2047, off: 0x1C5));

    /// <summary>AM5 ODT/RTT set: 6 anchors + the excluded per-P-state / per-group / pull-up copies.</summary>
    private static byte[] Am5OdtRttRom() => AmdRom(
        Am5Marker(),
        Q(AmdRpl, "Dram ODT impedance RTT_NOM_RD", RzqLabels, values: RzqValues, def: 255, off: 0x8F, hidden: true),
        Q(AmdRpl, "Dram ODT impedance RTT_WR", RzqLabels, values: RzqValues, def: 255, off: 0x90, hidden: true),
        Q(AmdRpl, "CA ODT GroupA", ["Auto", "RTT_OFF (Disable)", "RZQ/0.5 (480)", "RZQ/1 (240)", "RZQ/2 (120)", "RZQ/3 (80)", "RZQ/4 (60)", "RFU", "RZQ/6 (40)"],
            values: [255, 0, 1, 2, 3, 4, 5, 6, 7], def: 255, off: 0x3A7),
        Q(AodRpl, "Processor ODT impedance", ProcOdtLabels, values: ProcOdtValues, def: 255, off: 0x8C, hidden: true),
        Q(Ocmr, "Rtt Nom Rd", RzqLabels, values: RzqValues, def: 255, off: 0x314),
        Q(Ocmr, "Rtt Wr", RzqLabels, values: RzqValues, def: 255, off: 0x315),
        // deliberately not matched (per-P-state / per-rank / per-group copies)
        Q(AmdRpl, "Dram ODT impedance RTT_NOM_RD P0", RzqLabels, values: RzqValues, def: 255, off: 0x200, hidden: true),
        Q(AodRpl, "Processor ODT impedance pull up p0", ProcOdtLabels, values: ProcOdtValues, def: 255, off: 0x1CA, hidden: true),
        Q(AmdRpl, "Processor CA ODT impedance", ["Auto", "120.0 Ohm", "60.0 Ohm"], values: [255, 1, 2], def: 255, off: 0xB0));

    private static readonly string[] RzqLabels = ["Auto", "RTT_OFF", "RZQ (240)", "RZQ/2 (120)", "RZQ/3 (80)", "RZQ/4 (60)", "RZQ/5 (48)", "RZQ/6 (40)", "RZQ/7 (34)"];
    private static readonly long[] RzqValues = [255, 0, 1, 2, 3, 4, 5, 6, 7];
    private static readonly string[] ProcOdtLabels = ["Auto", "High Impedance", "480 ohm", "240 ohm", "160 ohm", "120 ohm", "96 ohm", "80 ohm", "68.6 ohm", "60 ohm", "53.3 ohm", "48 ohm", "43.6 ohm", "40 ohm"];
    private static readonly long[] ProcOdtValues = [255, 0, 1, 2, 3, 8, 9, 10, 11, 24, 25, 26, 27, 56];

    /// <summary>Z790-HERO-shaped Intel DRAM rail set: 14 anchors + XMP table / PMIC0 / boost / read-back items.</summary>
    private static byte[] IntelDramVoltageRom() => BuildRom(false,
        Q(SaSetup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], off: 0x520),                       // DDR5 generation signal (QC F9)
        S(Ocmr, "DRAM VDD Voltage", 0x18E0),
        N(Ocmr, "DRAM VDD Voltage", 0, 65535, off: 0x1BE, hidden: true),
        S(Ocmr, "DRAM VDDQ Voltage", 0x1908),
        N(Ocmr, "DRAM VDDQ Voltage", 0, 65535, off: 0x1C0, hidden: true),
        S(Ocmr, "DRAM VPP Voltage", 0x1C50, hidden: true),
        N(Ocmr, "DRAM VPP Voltage", 0, 65535, off: 0x1CB, hidden: true),
        Q(Ocmr, "High DRAM Voltage Mode", ["Auto", "Disabled", "Enabled"], values: [0, 1, 2], def: 0, off: 0x1BD),
        N(SaSetup, "Memory Voltage", 0, 2000, step: 5, off: 0x4, hidden: true),
        N(SaSetup, "Memory Voltage VDDQ", 0, 2000, step: 5, off: 0x417, hidden: true),
        N(SaSetup, "Memory Voltage VPP", 0, 2300, step: 5, off: 0x419, hidden: true),
        Q(Setup, "DRAM Voltage Mode", ["Link", "Unlink"], values: [1, 2], def: 1, off: 0xF8E, hidden: true),
        N(Setup, "DRAM Voltage", 0, 2500, step: 5, off: 0xF8F, hidden: true),
        N(Setup, "DRAM VDDQ Voltage", 0, 2500, step: 5, off: 0xF99, hidden: true),
        N(Setup, "DRAM VPP Voltage", 0, 2135, step: 5, off: 0xFA3, hidden: true),
        // never matched
        N(Ocmr, "PMIC0 DRAM VDD Voltage", 0, 65535, off: 0x300, hidden: true),
        Q(Ocmr, "DRAM Voltage Boost", ["Auto", "+50 mV"], values: [1, 2], def: 1, off: 0x30A),
        N(Setup, "Eventual DRAM Voltage", 0, 2770, step: 10, off: 0xFBF),
        N(Setup, "DRAM Voltage", 0, 1500, off: 0x1014, form: 1));                                             // XMP table -> excluded

    /// <summary>Z590-shaped Intel DDR4 rail set: SaSetup volt-label OneOf + DRAM Voltage String + monitor OneOf.</summary>
    private static byte[] IntelDdr4VoltageRom() => BuildRom(false,
        Q(Setup, "DDR4 Command Rate", ["Auto", "1N", "2N"], off: 0xE5C),                              // DDR4 generation signal (QC F9)
        Q(SaSetup, "Memory Voltage", ["Default", "0.60 Volts", "1.10 Volts", "1.20 Volts", "1.45 Volts", "1.50 Volts"],
            values: [0, 600, 1100, 1200, 1450, 1500], def: 0, off: 0x4, hidden: true),
        S(Ocmr, "DRAM Voltage", 0xAD8),
        Q(SaSetup, "DRAM Voltage", ["Ignore", "Monitor", "N/A"], values: [0, 1, 2], def: 1, off: 0x29, hidden: true));

    /// <summary>DDR4 Skew Control set: six ODT RTT (CHA/CHB) selectors + Max RTT_WR.</summary>
    private static byte[] IntelDdr4OdtRom() => BuildRom(false,
        Q(Ocmr, "ODT RTT WR (CHA)", ["Auto", "0 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock", "255 DRAM Clock"], values: [0, 1, 2, 3, 4, 5], off: 0x197),
        Q(Ocmr, "ODT RTT PARK (CHA)", ["Auto", "0 DRAM Clock", "34 DRAM Clock", "40 DRAM Clock", "48 DRAM Clock", "60 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock"], values: [0, 1, 2, 3, 4, 5, 6, 7, 8], off: 0x199),
        Q(Ocmr, "ODT RTT NOM (CHA)", ["Auto", "0 DRAM Clock", "34 DRAM Clock", "40 DRAM Clock", "48 DRAM Clock", "60 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock"], values: [0, 1, 2, 3, 4, 5, 6, 7, 8], off: 0x198),
        Q(Ocmr, "ODT RTT WR (CHB)", ["Auto", "0 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock", "255 DRAM Clock"], values: [0, 1, 2, 3, 4, 5], off: 0x19A),
        Q(Ocmr, "ODT RTT PARK (CHB)", ["Auto", "0 DRAM Clock", "34 DRAM Clock", "40 DRAM Clock", "48 DRAM Clock", "60 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock"], values: [0, 1, 2, 3, 4, 5, 6, 7, 8], off: 0x19C),
        Q(Ocmr, "ODT RTT NOM (CHB)", ["Auto", "0 DRAM Clock", "34 DRAM Clock", "40 DRAM Clock", "48 DRAM Clock", "60 DRAM Clock", "80 DRAM Clock", "120 DRAM Clock", "240 DRAM Clock"], values: [0, 1, 2, 3, 4, 5, 6, 7, 8], off: 0x19B),
        Q(SaSetup, "Max RTT_WR", ["ODT Off", "120 Ohms"], values: [0, 1], def: 0, off: 0x23A, hidden: true),
        // not part of the preset / not matched
        Q(SaSetup, "Dimm ODT Training", ["Auto", "Enabled", "Disabled"], values: [0, 1, 2], off: 0x240),
        Q(Ocmr, "ODT RTT WR (CHA) P0", ["Auto", "80 DRAM Clock"], values: [0, 2], off: 0x300, hidden: true));

    /// <summary>B450-PLUS-shaped AM4 set: ProcODT + RttNom/Wr/Park in AmdSetup + AOD_SETUP and the OCMR ODT RTT selectors.</summary>
    private static byte[] Am4OdtRttRom() => AmdRom(
        Q(Ocmr, "FCLK Frequency", ["Auto", "1800MHz"], off: 0x40, hidden: true),                              // AM4 marker
        Q(AmdSetup, "ProcODT", ProcOdtLabels, values: ProcOdtValues, def: 255, off: 0x74, hidden: true),
        Q(AmdSetup, "RttNom", ["Rtt_Nom Disable", "RZQ/4", "RZQ/2", "RZQ/6", "RZQ/1", "RZQ/5", "RZQ/3", "RZQ/7", "Auto"], values: [0, 1, 2, 3, 4, 5, 6, 7, 255], def: 255, off: 0xEC, hidden: true),
        Q(AmdSetup, "RttWr", ["Dynamic ODT Off", "RZQ/2", "RZQ/1", "Hi-Z", "RZQ/3", "Auto"], values: [0, 1, 2, 3, 4, 255], def: 255, off: 0xED, hidden: true),
        Q(AmdSetup, "RttPark", ["Rtt_PARK Disable", "RZQ/4", "RZQ/2", "RZQ/6", "RZQ/1", "RZQ/5", "RZQ/3", "RZQ/7", "Auto"], values: [0, 1, 2, 3, 4, 5, 6, 7, 255], def: 255, off: 0xEE, hidden: true),
        Q(AodSetup, "ProcODT", ProcOdtLabels, values: ProcOdtValues, def: 255, off: 0x6E, hidden: true),
        Q(AodSetup, "RttNom", ["Rtt_Nom Disable", "RZQ/4", "RZQ/2", "RZQ/6", "RZQ/1", "RZQ/5", "RZQ/3", "RZQ/7", "Auto"], values: [0, 1, 2, 3, 4, 5, 6, 7, 255], def: 255, off: 0x88, hidden: true),
        Q(AodSetup, "RttWr", ["Dynamic ODT Off", "RZQ/2", "RZQ/1", "Hi-Z", "RZQ/3", "Auto"], values: [0, 1, 2, 3, 4, 255], def: 255, off: 0x89, hidden: true),
        Q(AodSetup, "RttPark", ["Rtt_PARK Disable", "RZQ/4", "RZQ/2", "RZQ/6", "RZQ/1", "RZQ/5", "RZQ/3", "RZQ/7", "Auto"], values: [0, 1, 2, 3, 4, 5, 6, 7, 255], def: 255, off: 0x8A, hidden: true),
        Q(Ocmr, "ODT RTT WR", ["Auto", "Disabled", "80 ohms", "120 ohms", "240 ohms", "HI-Z"], values: [0, 1, 5, 2, 3, 4], def: 0, off: 0x8F, hidden: true),
        Q(Ocmr, "ODT RTT NOM", ["Auto", "Disabled", "34.3 ohms", "40 ohms", "48 ohms", "60 ohms", "80 ohms", "120 ohms", "240 ohms"], values: [0, 1, 8, 4, 6, 2, 7, 3, 5], def: 0, off: 0x90, hidden: true),
        Q(Ocmr, "ODT RTT PARK", ["Auto", "Disabled", "34.3 ohms", "40 ohms", "48 ohms", "60 ohms", "80 ohms", "120 ohms", "240 ohms"], values: [0, 1, 8, 4, 6, 2, 7, 3, 5], def: 0, off: 0x91, hidden: true),
        // not matched
        Q(Ocmr, "MemCadBusClkDrvStren", ["Auto", "24 ohm", "30 ohm"], values: [0, 1, 2], off: 0x70, hidden: true),
        N(Ocmr, "Tvrefdq", 0, 127, off: 0x71, hidden: true));

    // ================================================================ registration + parameters

    [Fact]
    public void MemOcRecipes_AreRegisteredOnce_WithGuardParameters_AndUnlockOnlyDefault()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in MemOcIds)
        {
            var found = recipes.Where(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(1, found.Count, $"recipe '{id}' must be registered exactly once (got {found.Count})");
            var r = found[0];
            Assert.True(r.Id.Length <= 64, $"{id} is longer than 64 chars");
            Assert.True(r.Name.Length <= 90, $"{id} Name is {r.Name.Length} chars (> 90)");
            Assert.True(r.Description.Length > 60, $"{id} needs a real Description");
            Assert.Equal(ModRecipeCategory.Performance, r.Category);
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");

            var pr = (IParameterizedModRecipe)r;
            var mode = pr.Parameters.FirstOrDefault(p => p.Key == "Mode");
            Assert.True(mode != null && mode.DefaultValue == "UnlockOnly", $"{id} must default to Mode=UnlockOnly");
            Assert.True(pr.Parameters.Count >= 2, $"{id} must expose Mode plus at least one recipe parameter");
            foreach (var p in pr.Parameters)
            {
                if (p.AllowedValues is { Count: > 0 })
                    Assert.True(p.AllowedValues.Contains(p.DefaultValue, StringComparer.OrdinalIgnoreCase),
                        $"{id}/{p.Key}: default '{p.DefaultValue}' is not one of the allowed values");
            }
        }
    }

    // ================================================================ R1 Intel DDR5 refresh

    [Fact]
    public void R1_IntelDdr5Refresh_MatchesTwins_SkipsXmpAndTrefiX9()
    {
        var rom = IntelDdr5RefreshRom();
        var p = PreviewOf(rom, R1);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 21 Intel DDR5 refresh (tREFI/tRFC) option(s)", p.Summary);
        Assert.Contains("copies: tREFI x3", p.Summary);

        string steps = Steps(p);
        Assert.Contains("Unlock String field 'DRAM Refresh Interval' [VARSTORE_OCMR_SETTINGS_NAME+0x2380] (menu: Advanced)", steps);
        Assert.Contains("Unhide 'DRAM Refresh Interval' [VARSTORE_OCMR_SETTINGS_NAME+0x2B2] (unlock only; no tREFI requested (Preset=Keep, Trefi=Keep)).", steps);
        Assert.Contains("Unhide 'Fine Granularity Refresh mode' [VARSTORE_OCMR_SETTINGS_NAME+0x49B] and export runtime command for 2 (Auto)", steps);
        Assert.Contains("Unhide 'Per Bank Refresh' [SaSetup+0x199] and export runtime command for 1 (Enabled)", steps);
        Assert.DoesNotContain("tREFIx9", steps, "tREFIx9 must never be matched");
        Assert.DoesNotContain("XMP", steps, "the XMP User Profile table must be excluded");
        Assert.Equal(21, p.PlannedSteps.Count(s => s.StartsWith("Set ", StringComparison.Ordinal) || s.StartsWith("Unhide ", StringComparison.Ordinal) || s.StartsWith("Unlock String field ", StringComparison.Ordinal)));
    }

    [Fact]
    public void R1_IntelDdr5Refresh_PresetExtreme_UsesW32Range_ClampsSaSetup_AndIsDangerOnApply()
    {
        var rom = IntelDdr5RefreshRom();
        var p = PreviewOf(rom, R1, ("Preset", "Extreme"), ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Danger, p.RiskLevel);

        string steps = Steps(p);
        Assert.Contains("Set 'DRAM Refresh Interval' [VARSTORE_OCMR_SETTINGS_NAME+0x2B2] Optimal & Failsafe default -> 131071 (range 0..262143, step 1)", steps);
        Assert.Contains("Set 'tREFI' [SaSetup+0x10] Optimal & Failsafe default -> 65535 (range 0..65535, step 1) (131071 capped to the IFR maximum 65535)", steps);
        Assert.Contains("Set 'tREFI' [Setup+0xE1B] Optimal & Failsafe default -> 131071 (range 0..262143, step 1)", steps);
        Assert.DoesNotContain("Set 'DRAM REF Cycle Time 2'", steps);
        Assert.DoesNotContain("Set 'DRAM REF Cycle Time 4'", steps);
        Assert.DoesNotContain("Set 'DRAM REF Cycle Time Same Bank'", steps);
        Assert.DoesNotContain("Set 'tRFC2'", steps);
        Assert.DoesNotContain("Set 'tRFC4'", steps);
        Assert.DoesNotContain("Set 'tRFCsb'", steps);
        Assert.DoesNotContain("tREFIx9", steps);

        string cmds = Cmds(p);
        Assert.Contains("w32: 4-byte field - amisetupwriter writes ONE byte, use setup_var_cv for the full value", cmds);
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x2B2 0x4 0x1FFFF", cmds);

        // UnlockOnly with the same preset must stay Warning (Apply-only danger).
        Assert.Equal(SecuritySeverity.Warning, PreviewOf(rom, R1, ("Preset", "Extreme")).RiskLevel);

        var after = ApplyAndReload(rom, R1, ("Preset", "Extreme"), ("Mode", "Apply"));
        Assert.Equal(131071L, Def(after, "DRAM Refresh Interval", Ocmr));
        Assert.Equal(131071L, Def(after, "tREFI", Setup));
        Assert.Equal(65535L, Def(after, "tREFI", SaSetup));
        Assert.Equal(0L, Def(after, "DRAM REF Cycle Time 2", Ocmr), "fine-granularity refresh must stay at its default");
        Assert.Equal(0L, Def(after, "DRAM REF Cycle Time Same Bank", Ocmr));
        Assert.Equal(0L, Def(after, "tREFIx9", Ocmr), "tREFIx9 must never be touched");
        Assert.Equal(0L, Def(after, "tREFI", Ocmr, SetupQuestionKind.Numeric), "the XMP copy must never be touched");
    }

    [Fact]
    public void R1_IntelDdr5Refresh_Trfc_Trfcpb_AndPolicyLabels_ResolveByText()
    {
        var rom = IntelDdr5RefreshRom();
        var p = PreviewOf(rom, R1, ("Trfc", "885"), ("Trfcpb", "3000"), ("RefreshRate", "4x"), ("Fgr", "Disabled"), ("PerBank", "Disabled"), ("Mode", "Apply"));
        string steps = Steps(p);
        Assert.Contains("Set 'DRAM REF Cycle Time' [VARSTORE_OCMR_SETTINGS_NAME+0x29C] Optimal & Failsafe default -> 885", steps);
        Assert.Contains("Set 'tRFC' [SaSetup+0x12] Optimal & Failsafe default -> 885", steps);
        Assert.Contains("Set 'tRFC1' [Setup+0xE25] Optimal & Failsafe default -> 885", steps);
        Assert.Contains("Set 'tRFCpb' [SaSetup+0x456] Optimal & Failsafe default -> 3000 (range 0..15000, step 1)", steps);
        Assert.Contains("Set 'tRFCPB' [Setup+0xE3B] Optimal & Failsafe default -> 2047 (range 0..2047, step 1) (3000 capped to the IFR maximum 2047)", steps);
        Assert.Contains("Set 'MC Refresh Rate' [SaSetup+0x44E] Optimal & Failsafe default -> 3 (4x Refresh)", steps);
        Assert.Contains("Set 'Fine Granularity Refresh mode' [VARSTORE_OCMR_SETTINGS_NAME+0x49B] Optimal & Failsafe default -> 0 (Disabled)", steps);
        Assert.Contains("Set 'Per Bank Refresh' [SaSetup+0x199] Optimal & Failsafe default -> 0 (Disabled)", steps);

        var after = ApplyAndReload(rom, R1, ("Trfc", "885"), ("Trfcpb", "3000"), ("RefreshRate", "4x"), ("Fgr", "Disabled"), ("PerBank", "Disabled"), ("Mode", "Apply"));
        Assert.Equal(885L, Def(after, "DRAM REF Cycle Time", Ocmr));
        Assert.Equal(885L, Def(after, "tRFC", SaSetup));
        Assert.Equal(885L, Def(after, "tRFC1", Setup));
        Assert.Equal(3000L, Def(after, "tRFCpb", SaSetup));
        Assert.Equal(2047L, Def(after, "tRFCPB", Setup));
        Assert.Equal(3L, Def(after, "MC Refresh Rate", SaSetup, SetupQuestionKind.OneOf));
        Assert.Equal(0L, Def(after, "Fine Granularity Refresh mode", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(0L, Def(after, "Per Bank Refresh", SaSetup, SetupQuestionKind.OneOf));
    }

    [Fact]
    public void R1_IntelDdr5Refresh_ThermalPreset_SetsTwoXRefresh()
    {
        var rom = IntelDdr5RefreshRom();
        var p = PreviewOf(rom, R1, ("Preset", "Thermal"));
        Assert.Contains("Preset=Thermal", p.Summary);
        Assert.Contains("Unhide 'MC Refresh Rate' [SaSetup+0x44E] and export runtime command for 2 (2x Refresh)", Steps(p));
        Assert.Contains("Unhide 'DRAM Refresh Interval' [VARSTORE_OCMR_SETTINGS_NAME+0x2B2] and export runtime command for 16383", Steps(p));
    }

    [Fact]
    public void R1_IntelDdr5Refresh_GateRejects_AmdAm4AndIntelWithoutDdr5Fsp()
    {
        Assert.False(PreviewOf(Am5RefreshRom(), R1).IsApplicable, "R1 must not apply to an AM5 image");
        Assert.False(PreviewOf(Am4OdtRttRom(), R1).IsApplicable, "R1 must not apply to an AM4 image");
        // Same refresh anchors on an Intel board without the SiInitPreMemFsp PEIM = DDR4-era board -> rejected.
        var noFsp = BuildRom(false,
            S(Ocmr, "DRAM Refresh Interval", 0x2380),
            N(Ocmr, "DRAM Refresh Interval", 0, 262143, off: 0x2B2, hidden: true),
            N(SaSetup, "tREFI", 0, 65535, off: 0x10, hidden: true));
        var p = PreviewOf(noFsp, R1);
        Assert.False(p.IsApplicable, "R1 requires the LGA1700/LGA1851 SiInitPreMemFsp PEIM");
        Assert.Contains("Intel DDR5 desktop only", p.Summary);
    }

    // ================================================================ R2 AM5 refresh

    [Fact]
    public void R2_Am5Refresh_MatchesDecoratedNames_AndWritesPairedCtrlGates()
    {
        var rom = Am5RefreshRom();
        var p = PreviewOf(rom, R2);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 22 AM5 refresh (Tref/Trfc) option(s)", p.Summary);

        string steps = Steps(p);
        Assert.Contains("Unhide 'Refresh Interval (tREFI)' [Setup+0x1BF]", steps);   // G1: HII markup stripped
        Assert.Contains("Unhide 'Refresh Cycle Time (tRFC1)' [Setup+0x1C1]", steps);
        Assert.DoesNotContain("\u001b", steps, "HII markup must be normalised out of the names");

        var q = PreviewOf(rom, R2, ("Trefi", "32767"), ("Trfc1", "885"));
        string qs = Steps(q);
        Assert.Contains("(gate: Tref Ctrl -> Manual)", qs);
        Assert.Contains("(gate: Trfc1 Ctrl -> Manual)", qs);
        Assert.Contains("'Tref' [AodSetupStx+0x209] and export runtime command for 32767 (range 0..65535, step 1) (gate: Tref Ctrl -> Manual)", qs);
        Assert.Contains("'Trfc1' [AmdSetupRPL+0x12C] and export runtime command for 885 (range 50..4095, step 1) (gate: Trfc1 Ctrl -> Manual)", qs);

        // G3: the gate's runtime command is emitted before the value command it enables.
        var cmds = q.RuntimeCommands;
        int gateIdx = cmds.FindIndex(c => c.StartsWith("Tref Ctrl: ", StringComparison.Ordinal));
        int valueIdx = cmds.FindIndex(c => c.StartsWith("Tref: ", StringComparison.Ordinal));
        Assert.True(gateIdx >= 0 && valueIdx >= 0 && gateIdx < valueIdx, "Tref Ctrl gate command must come before the Tref value command");
        // The ASUS OCMR Refresh Interval twin has no gate in its store: it must be written without a Ctrl command.
        Assert.True(cmds.Any(c => c.StartsWith("Refresh Interval: setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x2E0 0x2 0x7FFF", StringComparison.Ordinal)),
            "the OCMR Refresh Interval twin must get its own runtime command: " + string.Join(" | ", cmds.Take(3)));
    }

    [Fact]
    public void R2_Am5Refresh_Apply_WritesNumberAndManualGate()
    {
        var rom = Am5RefreshRom();
        var after = ApplyAndReload(rom, R2, ("Trefi", "32767"), ("Trfc1", "885"), ("Trfc2", "600"), ("TrfcSb", "400"), ("BankRefresh", "Fine Granularity"), ("Mode", "Apply"));
        Assert.Equal(32767L, Def(after, "Tref", AodStx));
        Assert.Equal(1L, Def(after, "Tref Ctrl", AodStx, SetupQuestionKind.OneOf));
        Assert.Equal(885L, Def(after, "Trfc1", AmdRpl));
        Assert.Equal(1L, Def(after, "Trfc1 Ctrl", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(600L, Def(after, "Trfc2", AmdRpl));
        Assert.Equal(1L, Def(after, "Trfc2 Ctrl", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(400L, Def(after, "TrfcSb", AmdRpl));
        Assert.Equal(1L, Def(after, "TrfcSb Ctrl", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(32767L, Def(after, "Refresh Interval", Ocmr));
        Assert.Equal(885L, Def(after, "Trfc1", Ocmr));
        Assert.Equal(1L, Def(after, "Bank Refresh Mode", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(1L, Def(after, "Bank Refresh Mode", AodRpl, SetupQuestionKind.OneOf));
        Assert.Equal(0, after.Setup!.AllQuestions.Count(x => x.Name.Trim() == "Tref Ctrl" && x.VarRef?.VarStoreName == Ocmr));
    }

    [Fact]
    public void R2_Am5Refresh_RefusesTrfc1BelowFloor_AndRiskIsDangerOnApply()
    {
        var rom = Am5RefreshRom();
        var p = PreviewOf(rom, R2, ("Trfc1", "120"), ("Mode", "Apply"));
        string steps = Steps(p);
        Assert.Contains("120 is below the community floor ~300", steps);
        Assert.DoesNotContain("default -> 120", steps);

        Assert.Equal(SecuritySeverity.Danger, PreviewOf(rom, R2, ("Trfc1", "885"), ("Mode", "Apply")).RiskLevel);
        Assert.Equal(SecuritySeverity.Danger, PreviewOf(rom, R2, ("Preset", "Oc"), ("Mode", "Apply")).RiskLevel);
        Assert.Equal(SecuritySeverity.Warning, PreviewOf(rom, R2, ("Preset", "Oc")).RiskLevel);

        var after = ApplyAndReload(rom, R2, ("Trfc1", "120"), ("Trefi", "32767"), ("Mode", "Apply"));
        Assert.Equal(0L, Def(after, "Trfc1", AmdRpl), "a refused Trfc1 must leave the default alone");
        Assert.Equal(32767L, Def(after, "Tref", AodStx));
    }

    [Fact]
    public void R2_Am5Refresh_PresetOc_SetsTref65535_AndGateRejectsIntelAndAm4()
    {
        var after = ApplyAndReload(Am5RefreshRom(), R2, ("Preset", "Oc"), ("Mode", "Apply"));
        Assert.Equal(65535L, Def(after, "Tref", AodStx));
        Assert.Equal(1L, Def(after, "Tref Ctrl", AodStx, SetupQuestionKind.OneOf));

        Assert.False(PreviewOf(IntelDdr5RefreshRom(), R2).IsApplicable, "R2 must not apply to an Intel DDR5 image");
        Assert.False(PreviewOf(Am4OdtRttRom(), R2).IsApplicable, "R2 must not apply to an AM4 image");
    }

    // ================================================================ R3 AM5 ODT/RTT

    [Fact]
    public void R3_Am5OdtRtt_ResolvesRzqLabels_AndSkipsPerPstateCopies()
    {
        var rom = Am5OdtRttRom();
        var p = PreviewOf(rom, R3);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 6 AM5 ODT/RTT impedance option(s)", p.Summary);

        var q = PreviewOf(rom, R3, ("RttNomRd", "40"), ("RttWr", "48"), ("ProcOdt", "43.6"), ("CaOdtGroupA", "480"));
        string steps = Steps(q);
        Assert.Contains("'Dram ODT impedance RTT_NOM_RD' [AmdSetupRPL+0x8F] and export runtime command for 6 (40 ohm)", steps);
        Assert.Contains("'Dram ODT impedance RTT_WR' [AmdSetupRPL+0x90] and export runtime command for 5 (48 ohm)", steps);
        Assert.Contains("'Processor ODT impedance' [AodSetupRpl+0x8C] and export runtime command for 27 (43.6 ohm)", steps);
        Assert.Contains("'CA ODT GroupA' [AmdSetupRPL+0x3A7] and export runtime command for 1 (480 ohm)", steps);
        Assert.Contains("'Rtt Nom Rd' [VARSTORE_OCMR_SETTINGS_NAME+0x314] and export runtime command for 6 (40 ohm)", steps);
        Assert.DoesNotContain("RTT_NOM_RD P0", steps, "per-P-state copies must not be matched");
        Assert.DoesNotContain("pull up p0", steps, "Processor ODT pull-up copies must not be matched");
        Assert.DoesNotContain("Processor CA ODT impedance", steps, "per-group Processor ODT knobs must not be matched");

        var after = ApplyAndReload(rom, R3, ("RttNomRd", "40"), ("RttWr", "48"), ("ProcOdt", "43.6"), ("CaOdtGroupA", "480"), ("Mode", "Apply"));
        Assert.Equal(6L, Def(after, "Dram ODT impedance RTT_NOM_RD", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(5L, Def(after, "Dram ODT impedance RTT_WR", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(27L, Def(after, "Processor ODT impedance", AodRpl, SetupQuestionKind.OneOf));
        Assert.Equal(1L, Def(after, "CA ODT GroupA", AmdRpl, SetupQuestionKind.OneOf));
        Assert.Equal(6L, Def(after, "Rtt Nom Rd", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(255L, Def(after, "Dram ODT impedance RTT_NOM_RD P0", AmdRpl, SetupQuestionKind.OneOf), "excluded copies must be untouched");
    }

    [Fact]
    public void R3_Am5OdtRtt_PresetAuto_ResetsEveryKnob_AndRejectsOtherVendors()
    {
        var p = PreviewOf(Am5OdtRttRom(), R3, ("Preset", "Auto"));
        string steps = Steps(p);
        Assert.Contains("'Dram ODT impedance RTT_NOM_RD' [AmdSetupRPL+0x8F] and export runtime command for 255 (Auto)", steps);
        Assert.Contains("'Processor ODT impedance' [AodSetupRpl+0x8C] and export runtime command for 255 (Auto)", steps);

        var after = ApplyAndReload(Am5OdtRttRom(), R3, ("Preset", "Auto"), ("Mode", "Apply"));
        Assert.Equal(255L, Def(after, "Rtt Wr", Ocmr, SetupQuestionKind.OneOf));

        Assert.False(PreviewOf(IntelDdr5RefreshRom(), R3).IsApplicable, "R3 must not apply to an Intel image");
        Assert.False(PreviewOf(Am4OdtRttRom(), R3).IsApplicable, "R3 must not apply to an AM4 image");
    }

    // ================================================================ R4 Intel DRAM voltage

    [Fact]
    public void R4_IntelDramVoltage_MatchesTwins_AndSkipsXmpPmicBoostReadback()
    {
        var rom = IntelDramVoltageRom();
        var p = PreviewOf(rom, R4);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 14 Intel DRAM voltage rail option(s)", p.Summary);

        string steps = Steps(p);
        Assert.Contains("Unlock String field 'DRAM VDD Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x18E0] (menu: Advanced)", steps);
        Assert.Contains("Unhide 'DRAM Voltage Mode' [Setup+0xF8E] (unlock only; Link/Unlink mode selector - left unchanged (VDD/VDDQ coupling is the user's own profile)).", steps);
        Assert.DoesNotContain("PMIC0", steps);
        Assert.DoesNotContain("DRAM Voltage Boost", steps);
        Assert.DoesNotContain("Eventual DRAM Voltage", steps);
        Assert.DoesNotContain("XMP", steps);
    }

    [Fact]
    public void R4_IntelDramVoltage_PresetDaily_AppliesMvDangerOnApply()
    {
        var rom = IntelDramVoltageRom();
        var p = PreviewOf(rom, R4, ("Preset", "Daily"), ("Mode", "Apply"));
        Assert.Equal(SecuritySeverity.Danger, p.RiskLevel);
        string steps = Steps(p);
        Assert.Contains("Set 'DRAM VDD Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x1BE] Optimal & Failsafe default -> 1350 (range 0..65535, step 1)", steps);
        Assert.Contains("Set 'DRAM VDDQ Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x1C0] Optimal & Failsafe default -> 1350", steps);
        Assert.Contains("Set 'DRAM VPP Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x1CB] Optimal & Failsafe default -> 1800", steps);
        Assert.Contains("Set 'Memory Voltage' [SaSetup+0x4] Optimal & Failsafe default -> 1350 (range 0..2000, step 5)", steps);
        Assert.Contains("Set 'Memory Voltage VDDQ' [SaSetup+0x417] Optimal & Failsafe default -> 1350", steps);
        Assert.Contains("Set 'Memory Voltage VPP' [SaSetup+0x419] Optimal & Failsafe default -> 1800 (range 0..2300, step 5)", steps);
        Assert.Contains("Set 'DRAM Voltage' [Setup+0xF8F] Optimal & Failsafe default -> 1350 (range 0..2500, step 5)", steps);
        Assert.Contains("Set 'DRAM VDDQ Voltage' [Setup+0xF99] Optimal & Failsafe default -> 1350", steps);
        Assert.Contains("Set 'DRAM VPP Voltage' [Setup+0xFA3] Optimal & Failsafe default -> 1800 (range 0..2135, step 5)", steps);
        Assert.Contains("Unhide 'High DRAM Voltage Mode' [VARSTORE_OCMR_SETTINGS_NAME+0x1BD]", steps);

        var after = ApplyAndReload(rom, R4, ("Preset", "Daily"), ("Mode", "Apply"));
        Assert.Equal(1350L, Def(after, "DRAM VDD Voltage", Ocmr));
        Assert.Equal(1350L, Def(after, "DRAM VDDQ Voltage", Setup));
        Assert.Equal(1800L, Def(after, "DRAM VPP Voltage", Ocmr));
        Assert.Equal(1350L, Def(after, "Memory Voltage", SaSetup));
        Assert.Equal(1800L, Def(after, "Memory Voltage VPP", SaSetup));
        Assert.Equal(1L, Def(after, "DRAM Voltage Mode", Setup, SetupQuestionKind.OneOf), "Link/Unlink must be left alone");
        Assert.Equal(0L, Def(after, "High DRAM Voltage Mode", Ocmr, SetupQuestionKind.OneOf), "the gate stays Auto for a 1350 mV request");
        Assert.Equal(0L, Def(after, "PMIC0 DRAM VDD Voltage", Ocmr));
        var xmpCopy = after.Setup!.AllQuestions.FirstOrDefault(x =>
            x.Name.Trim() == "DRAM Voltage" && x.ParentForm?.Title.StartsWith("XMP User Profile", StringComparison.OrdinalIgnoreCase) == true);
        Assert.True(xmpCopy != null, "the fixture must carry the XMP profile table copy");
        Assert.Equal(0L, xmpCopy!.OptimalDefault ?? -1, "the XMP User Profile table must never be rewritten");
    }

    [Fact]
    public void R4_IntelDramVoltage_Above1435NeedsAllowHighVoltage_AndWritesGateFirst()
    {
        var rom = IntelDramVoltageRom();
        var refused = PreviewOf(rom, R4, ("VddMv", "1450"), ("Mode", "Apply"));
        Assert.Contains("1450 mV needs AllowHighVoltage=true", Steps(refused));
        var afterRefused = ApplyAndReload(rom, R4, ("VddMv", "1450"), ("Mode", "Apply"));
        Assert.Equal(0L, Def(afterRefused, "DRAM VDD Voltage", Ocmr), "a >1435 mV request without AllowHighVoltage must not be written");

        var ok = PreviewOf(rom, R4, ("VddMv", "1450"), ("AllowHighVoltage", "true"), ("Mode", "Apply"));
        string steps = Steps(ok);
        Assert.Contains("Set 'High DRAM Voltage Mode' [VARSTORE_OCMR_SETTINGS_NAME+0x1BD] Optimal & Failsafe default -> 2 (Enabled) and unlock visibility (paired mode gate for 'DRAM VDD Voltage')", steps);
        Assert.Contains("Set 'DRAM VDD Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x1BE] Optimal & Failsafe default -> 1450 (range 0..65535, step 1) and unlock visibility (gate: High DRAM Voltage Mode -> Enabled)", steps);
        var cmds = ok.RuntimeCommands;
        int gateIdx = cmds.FindIndex(c => c.StartsWith("High DRAM Voltage Mode: ", StringComparison.Ordinal));
        int valueIdx = cmds.FindIndex(c => c.StartsWith("DRAM VDD Voltage: ", StringComparison.Ordinal));
        Assert.True(gateIdx >= 0 && valueIdx >= 0 && gateIdx < valueIdx, "the High DRAM Voltage Mode gate command must precede the rail write");

        var after = ApplyAndReload(rom, R4, ("VddMv", "1450"), ("AllowHighVoltage", "true"), ("Mode", "Apply"));
        Assert.Equal(1450L, Def(after, "DRAM VDD Voltage", Ocmr));
        Assert.Equal(1450L, Def(after, "Memory Voltage", SaSetup));
        Assert.Equal(2L, Def(after, "High DRAM Voltage Mode", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(0L, Def(after, "DRAM VPP Voltage", Ocmr), "VPP was not requested in this run");
        Assert.Equal(0L, Def(after, "DRAM VDDQ Voltage", Ocmr), "VDDQ was not requested");
    }

    [Fact]
    public void R4_IntelDramVoltage_RefusesBelow1100_AndAlignsToStep()
    {
        var rom = IntelDramVoltageRom();
        var low = PreviewOf(rom, R4, ("VddMv", "1000"));
        Assert.Contains("1000 mV refused - below 1100 mV", Steps(low));
        Assert.DoesNotContain("export runtime command for 1000", Steps(low));

        var align = PreviewOf(rom, R4, ("VddMv", "1446"), ("AllowHighVoltage", "true"), ("Mode", "Apply"));
        string steps = Steps(align);
        Assert.Contains("Set 'Memory Voltage' [SaSetup+0x4] Optimal & Failsafe default -> 1445 (range 0..2000, step 5) (1446 aligned to the IFR step 5 -> 1445)", steps);
        Assert.Contains("Set 'DRAM Voltage' [Setup+0xF8F] Optimal & Failsafe default -> 1445 (range 0..2500, step 5) (1446 aligned to the IFR step 5 -> 1445)", steps);
        Assert.Contains("Set 'DRAM VDD Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0x1BE] Optimal & Failsafe default -> 1446 (range 0..65535, step 1)", steps);
    }

    [Fact]
    public void R4_IntelDramVoltage_Ddr4Board_ResolvesVoltLabelOneOf_AndSkipsMonitorItem()
    {
        var rom = IntelDdr4VoltageRom();
        var p = PreviewOf(rom, R4, ("VddMv", "1450"), ("AllowHighVoltage", "true"), ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Found 3 Intel DRAM voltage rail option(s)", p.Summary);
        string steps = Steps(p);
        Assert.Contains("Set 'Memory Voltage' [SaSetup+0x4] Optimal & Failsafe default -> 1450 (1450 mV)", steps);
        Assert.Contains("Unlock String field 'DRAM Voltage' [VARSTORE_OCMR_SETTINGS_NAME+0xAD8]", steps);
        Assert.Contains("Unhide 'DRAM Voltage' [SaSetup+0x29] (unlock only; not a voltage selector (enable / display switch)).", steps);

        var after = ApplyAndReload(rom, R4, ("VddMv", "1450"), ("AllowHighVoltage", "true"), ("Mode", "Apply"));
        Assert.Equal(1450L, Def(after, "Memory Voltage", SaSetup, SetupQuestionKind.OneOf));
        Assert.Equal(1L, Def(after, "DRAM Voltage", SaSetup, SetupQuestionKind.OneOf), "the hardware-monitor OneOf must stay on Monitor");
    }

    [Fact]
    public void R4_IntelDramVoltage_RequiresARailAnchor_AndRejectsAmd()
    {
        var bare = BuildRom(false,
            Q(SaSetup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], off: 0x520),                      // pass the DDR4/DDR5 generation gate
            S(Ocmr, "DRAM Voltage", 0xAD8),
            Q(SaSetup, "DRAM Voltage", ["Ignore", "Monitor", "N/A"], values: [0, 1, 2], def: 1, off: 0x29, hidden: true));
        var p = PreviewOf(bare, R4);
        Assert.False(p.IsApplicable, "a bare DRAM Voltage String + monitor item must not make the recipe READY");
        Assert.Contains("No editable DRAM rail anchor", p.Summary);

        Assert.False(PreviewOf(Am5RefreshRom(), R4).IsApplicable, "R4 must not apply to AM5 (AMD rails belong to the AM5 rail recipe)");
        Assert.False(PreviewOf(Am4OdtRttRom(), R4).IsApplicable, "R4 must not apply to AM4");
    }

    // ================================================================ R6 Intel DDR4 ODT/RTT

    [Fact]
    public void R6_IntelDdr4OdtRtt_ResolvesDramClockLabels_PresetsAndPerKnobOhms()
    {
        var rom = IntelDdr4OdtRom();
        var p = PreviewOf(rom, R6);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 7 Intel DDR4 ODT/RTT selector option(s)", p.Summary);

        var t = PreviewOf(rom, R6, ("Preset", "Wr80Nom34Park48"));
        string ts = Steps(t);
        Assert.Contains("'ODT RTT WR (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x197] and export runtime command for 2 (80 DRAM Clock)", ts);
        Assert.Contains("'ODT RTT NOM (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x198] and export runtime command for 2 (34 DRAM Clock)", ts);
        Assert.Contains("'ODT RTT PARK (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x199] and export runtime command for 4 (48 DRAM Clock)", ts);
        Assert.Contains("'ODT RTT WR (CHB)' [VARSTORE_OCMR_SETTINGS_NAME+0x19A] and export runtime command for 2 (80 DRAM Clock)", ts);
        Assert.Contains("Unhide 'Max RTT_WR' [SaSetup+0x23A] (unlock only; 2-option max RTT_WR cap (ODT Off / 120 Ohms) - unlocked only, never written by a preset).", ts);
        Assert.DoesNotContain("ODT RTT WR (CHA) P0", ts, "only the exact (CHA)/(CHB) names are matched");

        var p40 = PreviewOf(rom, R6, ("Preset", "Wr80Nom40Park48"));
        Assert.Contains("'ODT RTT NOM (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x198] and export runtime command for 3 (40 DRAM Clock)", Steps(p40));

        var single = PreviewOf(rom, R6, ("RttWr", "255"), ("RttNom", "240"));
        string ss = Steps(single);
        Assert.Contains("'ODT RTT WR (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x197] and export runtime command for 5 (255 DRAM Clock)", ss);
        Assert.Contains("'ODT RTT NOM (CHB)' [VARSTORE_OCMR_SETTINGS_NAME+0x19B] and export runtime command for 8 (240 DRAM Clock)", ss);

        var after = ApplyAndReload(rom, R6, ("Preset", "Wr80Nom34Park48"), ("Mode", "Apply"));
        Assert.Equal(2L, Def(after, "ODT RTT WR (CHA)", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(2L, Def(after, "ODT RTT NOM (CHA)", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(4L, Def(after, "ODT RTT PARK (CHA)", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(0L, Def(after, "Max RTT_WR", SaSetup, SetupQuestionKind.OneOf), "Max RTT_WR is never written");
    }

    [Fact]
    public void R6_IntelDdr4OdtRtt_SkipsUnavailableOhm_AndAutoResets()
    {
        var rom = IntelDdr4OdtRom();
        var skip = PreviewOf(rom, R6, ("RttWr", "40"));
        Assert.Contains("RttWr=40: this selector offers no 40 DRAM Clock option - skipped, not clamped", Steps(skip));

        var auto = PreviewOf(rom, R6, ("Preset", "Auto"));
        Assert.Contains("'ODT RTT WR (CHA)' [VARSTORE_OCMR_SETTINGS_NAME+0x197] and export runtime command for 0 (Auto)", Steps(auto));

        var after = ApplyAndReload(rom, R6, ("Preset", "Wr80Nom40Park48"), ("Mode", "Apply"));
        Assert.Equal(3L, Def(after, "ODT RTT NOM (CHA)", Ocmr, SetupQuestionKind.OneOf));
        var autoAfter = ApplyAndReload(rom, R6, ("Preset", "Auto"), ("Mode", "Apply"));
        Assert.Equal(0L, Def(autoAfter, "ODT RTT WR (CHA)", Ocmr, SetupQuestionKind.OneOf));
    }

    [Fact]
    public void R6_IntelDdr4OdtRtt_RejectsDdr5AmdAndSingleMaxRttWrBoards()
    {
        Assert.False(PreviewOf(IntelDdr5RefreshRom(), R6).IsApplicable, "DDR5 boards have no (CHA)/(CHB) ODT RTT selectors");
        Assert.False(PreviewOf(Am5RefreshRom(), R6).IsApplicable, "R6 must not apply to an AM5 image");
        Assert.False(PreviewOf(Am4OdtRttRom(), R6).IsApplicable, "R6 must not apply to an AM4 image");

        var stray = BuildRom(false, Q(SaSetup, "Max RTT_WR", ["ODT Off", "120 Ohms"], values: [0, 1], off: 0x23A, hidden: true));
        var p = PreviewOf(stray, R6);
        Assert.False(p.IsApplicable, "a stray Max RTT_WR alone must not make R6 READY");
        Assert.Contains("at least two of the six ODT RTT", p.Summary);
    }

    // ================================================================ R7 AM4 ODT/RTT

    [Fact]
    public void R7_Am4OdtRtt_ResolvesBothAlphabets_AndPresetAuto()
    {
        var rom = Am4OdtRttRom();
        var p = PreviewOf(rom, R7);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 11 AM4 ODT/RTT impedance option(s)", p.Summary);

        var q = PreviewOf(rom, R7, ("ProcOdt", "40"), ("RttNom", "34"), ("RttWr", "80"), ("RttPark", "48"));
        string qs = Steps(q);
        // AOD / AmdSetup RZQ tokens
        Assert.Contains("'ProcODT' [AmdSetup+0x74] and export runtime command for 56 (40 ohm)", qs);
        Assert.Contains("'RttNom' [AmdSetup+0xEC] and export runtime command for 7 (34 ohm)", qs);
        Assert.Contains("'RttWr' [AmdSetup+0xED] and export runtime command for 4 (80 ohm)", qs);
        Assert.Contains("'RttPark' [AmdSetup+0xEE] and export runtime command for 5 (48 ohm)", qs);
        Assert.Contains("'ProcODT' [AOD_SETUP+0x6E] and export runtime command for 56 (40 ohm)", qs);
        // OCMR "NN ohms" / "34.3 ohms" labels
        Assert.Contains("'ODT RTT WR' [VARSTORE_OCMR_SETTINGS_NAME+0x8F] and export runtime command for 5 (80 ohm)", qs);
        Assert.Contains("'ODT RTT NOM' [VARSTORE_OCMR_SETTINGS_NAME+0x90] and export runtime command for 8 (34 ohm)", qs);
        Assert.Contains("'ODT RTT PARK' [VARSTORE_OCMR_SETTINGS_NAME+0x91] and export runtime command for 6 (48 ohm)", qs);
        Assert.DoesNotContain("MemCadBus", qs);
        Assert.DoesNotContain("Tvrefdq", qs);

        var after = ApplyAndReload(rom, R7, ("ProcOdt", "40"), ("RttNom", "34"), ("RttWr", "80"), ("RttPark", "48"), ("Mode", "Apply"));
        Assert.Equal(56L, Def(after, "ProcODT", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(7L, Def(after, "RttNom", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(4L, Def(after, "RttWr", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(5L, Def(after, "RttPark", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(8L, Def(after, "ODT RTT NOM", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(5L, Def(after, "ODT RTT WR", Ocmr, SetupQuestionKind.OneOf));
        Assert.Equal(6L, Def(after, "ODT RTT PARK", Ocmr, SetupQuestionKind.OneOf));

        var autoAfter = ApplyAndReload(rom, R7, ("Preset", "Auto"), ("Mode", "Apply"));
        Assert.Equal(255L, Def(autoAfter, "ProcODT", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(255L, Def(autoAfter, "RttNom", AmdSetup, SetupQuestionKind.OneOf));
        Assert.Equal(0L, Def(autoAfter, "ODT RTT NOM", Ocmr, SetupQuestionKind.OneOf));
        Assert.Contains("'ProcODT' [AmdSetup+0x74] and export runtime command for 255 (Auto)", Steps(PreviewOf(rom, R7, ("Preset", "Auto"))));
    }

    [Fact]
    public void R7_Am4OdtRtt_SkipsUnavailableOhm_AndRejectsAm5AndIntel()
    {
        var rom = Am4OdtRttRom();
        var skip = PreviewOf(rom, R7, ("RttWr", "40"));
        Assert.Contains("this selector offers no 40 ohm label", Steps(skip));
        Assert.Contains("RttWr=40", Steps(skip));

        Assert.False(PreviewOf(Am5RefreshRom(), R7).IsApplicable, "R7 must not apply to AM5 (AM5 uses uefi.amd-am5-odt-rtt)");
        Assert.False(PreviewOf(IntelDdr5RefreshRom(), R7).IsApplicable, "R7 must not apply to Intel");
        Assert.False(PreviewOf(IntelDdr4OdtRom(), R7).IsApplicable, "R7 must not apply to Intel DDR4 ODT boards");
    }
}
