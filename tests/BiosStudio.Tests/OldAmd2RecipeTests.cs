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
/// Old-AMD / X79 wave 2 (research/older-platforms-amd-x79.md §4 S6-S10): the recipes registered from
/// <see cref="RecipeRegistryOldAmd2"/> -
///   S6 <c>uefi.amd-aptio4-timing-records</c> (41-byte DDR3 timing records in VARSTORE_OCMR_TIMING_SETTINGS_NAME),
///   S7 <c>uefi.x79-bclk-strap</c> (BCLK Frequency String + CPU Strap OneOf),
///   S8 <c>uefi.x79-ratio-limits</c> (1..12-Core Ratio Limit, Max Freq Ratio, Turbo Mode, CPU Core Ratio),
///   S9 <c>uefi.x79-iio-bifurcation</c> (IOU1/2/3, MMIOH Size, IOH Resource, port link speeds),
///   S10 <c>uefi.x79-me-altdisable</c> (ME 8 MeAltDisable = PCHSTRP10[7] @0x128 in an IFD v1 + $FPT v0x20 image).
/// <para>
/// Every ROM is synthetic: one AMI Setup form set with per-question varstore GUIDs (the real Aptio IV GUIDs
/// 93c483a1 = timing, c05fba7d = OCMR, ec87d643 = Setup), explicit option values, and 41-byte timing records built
/// from their real offsets (record index = byteOffset / 41). The S10 fixture is a minimal IFD v1 descriptor plus a
/// $FPT v0x20 ME region at 0x1000. Real-board behaviour (P9X79 / X79-DELUXE / M5A99FX / A88X-PRO and the
/// AM4/AM5/Z890/X299 negatives) is recorded separately in the project research notes.
/// </para>
/// </summary>
public sealed class OldAmd2RecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Tmr = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";

    private static readonly Guid SetupGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");
    private static readonly Guid OcmrGuid = new("C05FBA7D-7A92-49E0-BCEE-233B14DCA803");
    private static readonly Guid TmrGuid = new("93C483A1-D3FA-4E92-B437-733B2A346E23");

    private const string TimingId = "uefi.amd-aptio4-timing-records";
    private const string StrapId = "uefi.x79-bclk-strap";
    private const string RatioId = "uefi.x79-ratio-limits";
    private const string IioId = "uefi.x79-iio-bifurcation";
    private const string MeId = "uefi.x79-me-altdisable";

    private static readonly string[] OldAmd2Ids = [TimingId, StrapId, RatioId, IioId, MeId];
    private static readonly string[] SetupDrivenIds = [TimingId, StrapId, RatioId, IioId];

    private static readonly (string, long)[] Iou23Opts =
        [("x4x4x4x4", 0), ("x4x4x8", 1), ("x8x4x4", 2), ("x8x8", 3), ("x16", 4)];
    private static readonly (string, long)[] MmiohOpts =
        [("1G", 1), ("2G", 2), ("4G", 4), ("8G", 8), ("16G", 16), ("32G", 32), ("64G", 64), ("128G", 128)];

    // ---------------------------------------------------------------- synthetic ROM builder

    private enum QKind { OneOf, Numeric, String }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, (string Text, long Value)[] Options,
        long Min, long Max, long Step, long DefaultValue, bool Hidden, ushort? Offset, int DefaultIndex);

    private static TestQ Opt(string varStore, string name, (string, long)[] options, bool hidden = false,
        ushort? offset = null, int defaultIndex = 0) =>
        new(varStore, name, QKind.OneOf, options, 0, 0, 0, 0, hidden, offset, defaultIndex);

    private static TestQ NumD(string varStore, string name, long min, long max, long def = 0, long step = 1,
        bool hidden = false, ushort? offset = null) =>
        new(varStore, name, QKind.Numeric, [], min, max, step, def, hidden, offset, 0);

    private static TestQ Str(string varStore, string name, ushort offset, bool hidden = false) =>
        new(varStore, name, QKind.String, [], 0, 0, 0, 0, hidden, offset, 0);

    // ---------------------------------------------------------------- fixtures

    /// <summary>M5A99FX-shaped timing table: five String+Numeric records at their real 41-byte offsets, two OneOf
    /// records (tWR @0xCD twice, tRFC @0x148) and non-timing records that must never match (MCH Duty Sense, CKE drive).</summary>
    private static TestQ[] TimingQuestions(bool ddr4Names = false) =>
    [
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x00),
        Str(Tmr, "DRAM CAS# Latency", 0x01),
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x29),
        Str(Tmr, "DRAM RAS# to CAS# Delay", 0x2A),
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x52),
        Str(Tmr, "DRAM RAS# PRE Time", 0x53),
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x7B),
        Str(Tmr, "DRAM RAS# ACT Time", 0x7C),
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x171),
        Str(Tmr, "DRAM Row Cycle Time", 0x172),
        Opt(Tmr, "DRAM WRITE Recovery Time", [("Auto", 0), ("60ns", 1), ("110ns", 2)], hidden: true, offset: 0xCD),
        Opt(Tmr, "DRAM WRITE Recovery Time", [("Auto", 0), ("60ns", 1), ("110ns", 2)], hidden: true, offset: 0xCD),
        Opt(Tmr, "DRAM REF Cycle Time", [("Auto", 0), ("90ns", 1), ("110ns", 2), ("160ns", 3)], hidden: true, offset: 0x148),
        NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x428),
        Str(Tmr, "MCH Duty Sense(CHA)", 0x429, hidden: true),
        Opt(Tmr, "CKE drive strength", [("Auto", 0), ("1.0x", 1)], hidden: true, offset: 0x454),
    ];

    /// <summary>X79-DELUXE-shaped strap surface: BCLK Frequency String at OCMR+0x04 and CPU Strap OneOf at OCMR+0x2C.</summary>
    private static TestQ[] StrapQuestions() =>
    [
        Str(Ocmr, "BCLK Frequency", 0x04, hidden: true),
        Opt(Ocmr, "CPU Strap", [("Auto", 0), ("100MHz", 1), ("125MHz", 2), ("166MHz", 3), ("250MHz", 4)], hidden: true, offset: 0x2C),
        Opt(Setup, "IOU2 - PCIe Port", Iou23Opts, offset: 0x9A, defaultIndex: 4),
    ];

    /// <summary>X79-DELUXE-shaped ratio surface: 1..8 Numeric (7-Core capped at 60 to exercise the IFR clamp),
    /// 9..12 hidden String, one hidden companion String, Max Freq Ratio (+ hidden duplicate), Set Boot Freq Ratio,
    /// Turbo Mode, two CPU Core Ratio variants at the same offset and Enhanced Intel SpeedStep.</summary>
    private static TestQ[] RatioQuestions()
    {
        var list = new List<TestQ>
        {
            NumD(Setup, "1-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5A),
            NumD(Setup, "2-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5B),
            NumD(Setup, "3-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5C),
            NumD(Setup, "4-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5D),
            NumD(Setup, "5-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5E),
            NumD(Setup, "6-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x5F),
            NumD(Setup, "7-Core Ratio Limit", 0, 60, 0, 0, hidden: false, offset: 0x60),
            NumD(Setup, "8-Core Ratio Limit", 0, 255, 0, 0, hidden: false, offset: 0x61),
            Str(Setup, "9-Core Ratio Limit", 0x5E6, hidden: true),
            Str(Setup, "10-Core Ratio Limit", 0x60E, hidden: true),
            Str(Setup, "11-Core Ratio Limit", 0x636, hidden: true),
            Str(Setup, "12-Core Ratio Limit", 0x65E, hidden: true),
            Str(Setup, "1-Core Ratio Limit", 0x4A5, hidden: true),
            NumD(Setup, "Max Freq Ratio", 0, 255, 255, 1, hidden: false, offset: 0x55),
            NumD(Setup, "Max Freq Ratio", 0, 255, 255, 1, hidden: true, offset: 0x55),
            NumD(Setup, "Set Boot Freq Ratio", 0, 255, 255, 1, hidden: false, offset: 0x56),
            Opt(Setup, "Turbo Mode", [("Disabled", 0), ("Enabled", 1)], offset: 0x57, defaultIndex: 1),
            Opt(Setup, "CPU Core Ratio", [("Auto", 0), ("Sync All Cores", 1), ("Per Core", 2)], hidden: true, offset: 0x4A5),
            Opt(Setup, "CPU Core Ratio", [("Auto", 0), ("Sync All Cores", 1)], hidden: true, offset: 0x4A5),
            Opt(Setup, "Enhanced Intel SpeedStep Technology", [("Auto", 2), ("Disabled", 0), ("Enabled", 1)], offset: 0x6F, defaultIndex: 0),
            Opt(Setup, "IOU2 - PCIe Port", Iou23Opts, offset: 0x9A, defaultIndex: 4),
        };
        return list.ToArray();
    }

    /// <summary>X79-DELUXE-shaped IIO surface: IOU1/2/3, MMIOH Size, IOH Resource Selection, PCIEX16_1 Link Speed with
    /// the PORT 2A copy at the same offset and three per-port link-speed selectors at distinct offsets.</summary>
    private static TestQ[] IioQuestions() =>
    [
        Opt(Setup, "IOU1 - PCIe Port", [("x4x4", 0), ("x8", 1)], offset: 0x89),
        Opt(Setup, "IOU2 - PCIe Port", Iou23Opts, offset: 0x9A, defaultIndex: 4),
        Opt(Setup, "IOU3 - PCIe Port", Iou23Opts, offset: 0xBB, defaultIndex: 4),
        Opt(Setup, "MMIOH Size", MmiohOpts, offset: 0xEA, defaultIndex: 6),
        Opt(Setup, "IOH Resource Selection Type", [("Auto", 0), ("Manual", 1)], offset: 0xF3),
        Opt(Setup, "PCIEX16_1 Link Speed", [("GEN1", 0), ("GEN2", 1), ("GEN3", 2)], offset: 0x9B, defaultIndex: 2),
        Opt(Setup, "PORT 2A Link Speed", [("GEN1", 0), ("GEN2", 1), ("GEN3", 2)], offset: 0x9B, defaultIndex: 2),
        Opt(Setup, "PORT 1B Link Speed", [("GEN1", 0), ("GEN2", 1), ("GEN3", 2)], hidden: true, offset: 0x8E, defaultIndex: 2),
        Opt(Setup, "PORT 2B Link Speed", [("GEN1", 0), ("GEN2", 1), ("GEN3", 2)], hidden: true, offset: 0x9F, defaultIndex: 1),
        Opt(Setup, "PORT 2B Link Speed", [("GEN1", 0), ("GEN2", 1), ("GEN3", 2)], hidden: true, offset: 0x9F, defaultIndex: 1),
    ];

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "oldamd2.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "oldamd2_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            (x.Name ?? "").Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Contains(varStore, StringComparison.OrdinalIgnoreCase)));
        Assert.True(q != null, $"question '{name}' ({varStore ?? "any varstore"}) not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}+0x{x.VarRef?.ByteOffset:X}")));
        return q!;
    }

    private static SetupQuestion FindAt(UefiFirmwareImage img, string varStore, int offset, SetupQuestionKind? kind = null)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)
            && x.VarRef?.ByteOffset == offset
            && (kind == null || x.Kind == kind));
        Assert.True(q != null, $"no question at {varStore}+0x{offset:X} ({kind})");
        return q!;
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = Find(img, name, varStore);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    private static long DefAt(UefiFirmwareImage img, string varStore, int offset, SetupQuestionKind? kind = null)
    {
        var q = FindAt(img, varStore, offset, kind);
        Assert.True(q.OptimalDefault.HasValue, $"{varStore}+0x{offset:X} has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    private static void AssertStringUntouched(UefiFirmwareImage img, string varStore, int offset)
    {
        var q = FindAt(img, varStore, offset, SetupQuestionKind.String);
        Assert.True(q.OptimalDefault == null, $"String field at {varStore}+0x{offset:X} must not get a default rewrite");
    }

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);
    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- synthetic ROM assembly

    private static Guid GuidFor(string varStore) => varStore switch
    {
        Tmr => TmrGuid,
        Ocmr => OcmrGuid,
        Setup => SetupGuid,
        _ => new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32"),
    };

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "OldAmd2 Setup", "Advanced" };
        var meta = new List<(int NameIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            strs.Add("help");
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o.Text); }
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
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            // d[10]=question flags, d[11]=flags (0 -> 8-bit G0/G1/G2), d[12..14]=G0/G1/G2
            return d;
        }
        static byte[] NumericQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4
                     : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
            var d = new List<byte>();
            void U16(ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
            void N(long v, int n) { for (int k = 0; k < n; k++) d.Add((byte)(v >> (8 * k))); }
            U16(ps); U16(hs); U16(qid); U16(vsid); U16(off);
            d.Add(0);                                           // question flags
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2));   // numeric size -> width of Min/Max/Step
            N(min, size); N(max, size); N(step, size);
            return d.ToArray();
        }
        // EFI_IFR_STRING (0x1C): prompt/help/qid/vsid/varinfo, QFlags, StrMinSize, StrMaxSize, Flags
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[14];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[10] = 0; d[11] = 0x14; d[12] = 0x14; d[13] = 0;
            return d;
        }
        static byte[] DefaultOp(ushort defaultId, long value, int size)
        {
            var d = new List<byte> { (byte)defaultId, (byte)(defaultId >> 8) };
            d.Add(size == 1 ? (byte)0x00 : size == 2 ? (byte)0x01 : (byte)0x02);
            for (int k = 0; k < size; k++) d.Add((byte)(value >> (8 * k)));
            return d.ToArray();
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            GuidFor(vn).TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x800);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(0x10 + i);
            ushort off = q.Offset ?? (ushort)(0x60 + i);
            // SuppressIf must be a bare 2-byte scope op followed by a separate TRUE expression op (0x46 0x02);
            // FormBrowser only treats 0x0A as a conditional scope when op.Length == 2.
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }

            if (q.Kind == QKind.Numeric)
            {
                int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                         : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                Emit(0x5B, false, DefaultOp(0x0000, q.DefaultValue, size)); // Standard -> OptimalDefault
                Emit(0x5B, false, DefaultOp(0x0001, q.DefaultValue, size)); // Manufacturing -> FailsafeDefault
                Emit(0x29, false);
            }
            else if (q.Kind == QKind.String)
            {
                Emit(0x1C, true, StringQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                Emit(0x29, false);
            }
            else
            {
                Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                for (int j = 0; j < m.OptIdx.Length; j++)
                {
                    byte flags = (byte)(j == q.DefaultIndex ? 0x30 : 0x00);
                    Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, 0, (byte)q.Options[j].Value });
                }
                Emit(0x29, false);
            }
            if (q.Hidden) Emit(0x29, false);
        }
        Emit(0x29, false); Emit(0x29, false);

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
        return fv;
    }

    // ---------------------------------------------------------------- S10 fixture: IFD v1 + ME 8 $FPT

    /// <summary>
    /// Minimal X79-shaped flash image: IFD v1 at 0x10 (FRBA=0x40, FMBA=0x60, FPSBA=0x100, PSL=11 → MeAltDisable =
    /// PCHSTRP10[7] @0x128), FLMSTR1=0xFFFF0000, FD 0..0xFFF / ME 0x1000..0x1FFFF / BIOS 0x20000..0x3FFFF, and an ME
    /// region whose $FPT (header at ME+0x10) has header version 0x20 and two partitions.
    /// </summary>
    private static byte[] IfdMeRom(byte fptHeaderVersion = 0x20, bool meAltDisable = false, int psl = 11, bool includeIfd = true)
    {
        byte[] rom = new byte[0x40000];
        Array.Fill(rom, (byte)0xFF);
        if (!includeIfd) return rom;

        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x10), 0x0FF0A55Au);                       // IFD signature
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x14), 0x03u | (0x04u << 16) | (1u << 24)); // Fcba=0x30, Frba=0x40, NR=1
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x18), 0x06u | (0x10u << 16) | ((uint)psl << 24)); // Fmba=0x60, Fpsba=0x100, PSL
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x1C), 0x12u | (5u << 8));                 // Fmsba=0x120, MSL=5

        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x40), 0x00000000u);  // FREG0 FD 0x0000..0x0FFF
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x44), 0x003F0020u);  // FREG1 BIOS 0x20000..0x3FFFF
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x48), 0x001F0001u);  // FREG2 ME 0x1000..0x1FFFF
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x60), 0xFFFF0000u);  // FLMSTR1 (host unlocked)

        for (int i = 0; i < psl; i++) BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x100 + i * 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(0x128), meAltDisable ? 0x000100C4u : 0x00010044u);

        const int meBase = 0x1000;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(meBase + 0x10), 0x54504624u); // "$FPT"
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(meBase + 0x14), 2u);
        rom[meBase + 0x18] = fptHeaderVersion;
        rom[meBase + 0x19] = 0x10;
        rom[meBase + 0x1A] = 0x20;
        rom[meBase + 0x1B] = 0x00;

        void Entry(int rel, string name, string owner, uint offset, uint length)
        {
            byte[] e = new byte[32];
            Encoding.ASCII.GetBytes(name).CopyTo(e, 0);
            Encoding.ASCII.GetBytes(owner).CopyTo(e, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(8, 4), offset);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(12, 4), length);
            Buffer.BlockCopy(e, 0, rom, meBase + rel, 32);
        }
        Entry(0x30, "FTPR", "FTMR", 0x1000, 0x10000);
        Entry(0x50, "NFTP", "FTMR", 0x12000, 0x8000);

        int sum = 0;
        for (int k = 0; k < 0x20; k++) sum += rom[meBase + 0x10 + k];
        rom[meBase + 0x10 + 0x1B] = (byte)((0x100 - (sum & 0xFF)) & 0xFF);
        return rom;
    }

    // ================================================================ registration

    [Fact]
    public void OldAmd2Recipes_AreRegistered_WithExpectedIdsParamsAndRisks()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in OldAmd2Ids)
        {
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered");
            var r = recipes.First(x => x.Id == id);
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Count >= 1, $"{id} must expose at least one parameter");
            Assert.True(r.Name.Length <= 90, $"{id} name is {r.Name.Length} chars");
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
        }

        foreach (string id in SetupDrivenIds)
        {
            var pr = (IParameterizedModRecipe)recipes.First(x => x.Id == id);
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
        }

        // Risk vocabulary per research/older-platforms-amd-x79.md §4: Warning / Danger / Info / Danger / Warning.
        var timing = Recipe(TimingId).Preview(Fresh(BuildRom(TimingQuestions()))).RiskLevel;
        var strap = Recipe(StrapId).Preview(Fresh(BuildRom(StrapQuestions()))).RiskLevel;
        var ratio = Recipe(RatioId).Preview(Fresh(BuildRom(RatioQuestions()))).RiskLevel;
        var iio = Recipe(IioId).Preview(Fresh(BuildRom(IioQuestions()))).RiskLevel;
        Assert.Equal(SecuritySeverity.Warning, timing, "S6 risk must be Warning");
        Assert.Equal(SecuritySeverity.Danger, strap, "S7 risk must be Danger");
        Assert.Equal(SecuritySeverity.Info, ratio, "S8 risk must be Info");
        Assert.Equal(SecuritySeverity.Danger, iio, "S9 risk must be Danger");

        var me = Recipe(MeId) as IParameterizedModRecipe;
        Assert.NotNull(me);
        Assert.True(me!.Parameters.Any(p => p.Key == "State" && p.DefaultValue == "Disabled"), "S10 must default to State=Disabled");
        Assert.Equal(SecuritySeverity.Warning, me.Preview(Fresh(IfdMeRom())).RiskLevel, "S10 risk must be Warning");
    }

    // ================================================================ S6 timing records

    [Fact]
    public void TimingRecords_UnlocksRecordPairs_AndNeverMatchesNonTimingRecords()
    {
        byte[] rom = BuildRom(TimingQuestions());
        var prev = PreviewOf(rom, TimingId);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 12 Aptio IV DRAM timing record option(s) (7 hidden/locked; Mode=UnlockOnly).", prev.Summary);
        Assert.DoesNotContain("AM4 DDR4", prev.Summary);        // the old amd-dram-timing-clamps misfire wording is gone
        Assert.DoesNotContain("tFAW", prev.Summary);

        string steps = Steps(prev);
        // String half: unlock only, paired with the hidden Numeric value byte of the same 41-byte record.
        Assert.Contains("Unhide 'DRAM CAS# Latency' (unlock only; ASCII String field of record 0 (value byte at +0x00)).", steps);
        Assert.Contains("Unhide 'DRAM RAS# to CAS# Delay' (unlock only; ASCII String field of record 1 (value byte at +0x29)).", steps);
        Assert.Contains("Unhide 'DRAM Row Cycle Time' (unlock only; ASCII String field of record 9 (value byte at +0x171)).", steps);
        // OneOf records are option indices, not nanoseconds -> unlock only with an explicit note.
        Assert.Contains("Unhide 'DRAM WRITE Recovery Time' (unlock only; OneOf record - stores an option index, not nanoseconds; unlocked only).", steps);
        Assert.Contains("Unhide 'DRAM REF Cycle Time' (unlock only; OneOf record - stores an option index, not nanoseconds; unlocked only).", steps);
        // Non-timing records in the same store never match.
        Assert.DoesNotContain("MCH Duty Sense", steps);
        Assert.DoesNotContain("CKE drive strength", steps);

        // Hidden Numeric twins are exposed with a runtime command for their current default.
        Assert.True(prev.RuntimeCommands.Count == 5, $"expected 5 runtime commands (one per value byte), got {prev.RuntimeCommands.Count}");
        Assert.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0x0 0x1 0x0", Cmds(prev));
        Assert.Contains("setup_var_cv VARSTORE_OCMR_TIMING_SETTINGS_NAME:0x29 0x1 0x0", Cmds(prev));
    }

    [Fact]
    public void TimingRecords_ApplyWritesOnlyTheNamedRecordsHiddenNumericByte()
    {
        byte[] rom = BuildRom(TimingQuestions());
        var prev = PreviewOf(rom, TimingId, ("Mode", "Apply"), ("Tcl", "9"), ("Trcd", "10"), ("Trfc", "6"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Mode=Apply, Tcl=9, Trcd=10, Trfc=6", prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set '(unnamed Numeric VARSTORE_OCMR_TIMING_SETTINGS_NAME+0x0)' Optimal & Failsafe default -> 9 (0x9) and unlock visibility.", steps);
        Assert.Contains("Set '(unnamed Numeric VARSTORE_OCMR_TIMING_SETTINGS_NAME+0x29)' Optimal & Failsafe default -> 10 (0xA) and unlock visibility.", steps);
        // Trfc: the AM3+/FM2+ 'DRAM REF Cycle Time' OneOf record holds an option index -> untouched, no note breakage.
        Assert.DoesNotContain("(unnamed Numeric VARSTORE_OCMR_TIMING_SETTINGS_NAME+0x148)", steps);

        var after = ApplyAndReload(rom, TimingId, ("Mode", "Apply"), ("Tcl", "9"), ("Trcd", "10"));
        Assert.Equal(9, DefAt(after, Tmr, 0x00, SetupQuestionKind.Numeric));
        Assert.Equal(10, DefAt(after, Tmr, 0x29, SetupQuestionKind.Numeric));
        Assert.Equal(0, DefAt(after, Tmr, 0x52, SetupQuestionKind.Numeric));   // Trp not requested
        Assert.Equal(0, DefAt(after, Tmr, 0x171, SetupQuestionKind.Numeric));  // Trc not requested
        // The ASCII String half is a text field: it is never default-rewritten.
        var strHalf = Find(after, "DRAM CAS# Latency", Tmr);
        Assert.True(strHalf.Kind == SetupQuestionKind.String, "the ASCII String record must stay a String");
        Assert.True(strHalf.OptimalDefault == null, "the ASCII String half must not get a default rewrite");

        // Out-of-range value is refused with a note and leaves the default alone.
        var bad = PreviewOf(rom, TimingId, ("Mode", "Apply"), ("Tcl", "300"));
        Assert.Contains("Tcl=300 is outside the 0..255 IFR range - not applied", Steps(bad));
        Assert.Equal(0, DefAt(ApplyAndReload(rom, TimingId, ("Mode", "Apply"), ("Tcl", "300")), Tmr, 0x00, SetupQuestionKind.Numeric));
    }

    [Fact]
    public void TimingRecords_RejectsImagesWithoutTheTimingStore_OrWithDdr4Names()
    {
        // No 93c483a1 store at all (AM4 / AM5 / Intel consumer shape: timings live in OCMR / CpuSetup).
        byte[] noStore = BuildRom(
            Str(Ocmr, "DRAM CAS# Latency", 0x96D),
            Opt(Setup, "DRAM Timing Control", [("Auto", 0)], offset: 0x30));
        var p1 = PreviewOf(noStore, TimingId);
        Assert.False(p1.IsApplicable, p1.Summary);
        Assert.Contains("No ASUS Aptio IV DRAM timing varstore", p1.Summary);
        Assert.Contains("93C483A1-D3FA-4E92-B437-733B2A346E23", p1.Summary);

        // Timing store present but the DDR3 anchor record is missing.
        byte[] noAnchor = BuildRom(
            Str(Tmr, "DRAM RAS# to CAS# Delay", 0x2A),
            NumD(Tmr, "", 0, 255, 0, hidden: true, offset: 0x29));
        var p2 = PreviewOf(noAnchor, TimingId);
        Assert.False(p2.IsApplicable, p2.Summary);
        Assert.Contains("No 'DRAM CAS# Latency' String record", p2.Summary);

        // DDR4-only timing names present -> rejected (this is what the AM4 clamps recipe must never do on DDR3, inverted).
        byte[] ddr4 = BuildRom([.. TimingQuestions(), NumD(Tmr, "tFAW", 0, 54, 0, hidden: true, offset: 0x600)]);
        var p3 = PreviewOf(ddr4, TimingId);
        Assert.False(p3.IsApplicable, p3.Summary);
        Assert.Contains("DDR4-only timing names (tFAW / tRFC2 / tRFC4)", p3.Summary);

        var plan = PlanOf(Fresh(ddr4), TimingId);
        Assert.False(plan.Success, "BuildPlan must refuse the DDR4 image too");
        Assert.Contains("DDR4-only timing names", plan.Error ?? "");
    }

    // ================================================================ S7 BCLK + strap

    [Fact]
    public void X79BclkStrap_ResolvesStrapByOptionText_AndKeepsBclkStringUnlockOnly()
    {
        byte[] rom = BuildRom(StrapQuestions());
        var prev = PreviewOf(rom, StrapId);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 X79 BCLK strap option(s) (2 hidden/locked; Mode=UnlockOnly, Strap=Leave).", prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Unhide 'CPU Strap' (default unchanged; runtime command exported for current default 0/Auto; strap x BCLK = real clock; default is Auto).", steps);
        Assert.Contains("Unhide 'BCLK Frequency' (unlock only; String field at VARSTORE_OCMR_SETTINGS_NAME+0x04: ASCII text, unlocked only (String defaults are never rewritten)).", steps);
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x2C 0x1 0x0", Cmds(prev));
        // The String field never gets a numeric setup_var command.
        Assert.DoesNotContain("VARSTORE_OCMR_SETTINGS_NAME:0x4 ", Cmds(prev));

        // Strap is resolved by option TEXT (125MHz = value 2), never by index.
        var apply = PreviewOf(rom, StrapId, ("Mode", "Apply"), ("Strap", "125MHz"));
        Assert.Contains("Set 'CPU Strap' Optimal & Failsafe default -> 2 (125MHz) and unlock visibility; option '125MHz' resolved by text.", Steps(apply));
        var after = ApplyAndReload(rom, StrapId, ("Mode", "Apply"), ("Strap", "125MHz"));
        Assert.Equal(2, Def(after, "CPU Strap", Ocmr));
        AssertStringUntouched(after, Ocmr, 0x04); // BCLK String untouched

        Assert.Equal(4, Def(ApplyAndReload(rom, StrapId, ("Mode", "Apply"), ("Strap", "250MHz")), "CPU Strap", Ocmr));
        Assert.Equal(0, Def(ApplyAndReload(rom, StrapId, ("Mode", "Apply"), ("Strap", "Auto")), "CPU Strap", Ocmr));

        // Bclk=105 is only a hint: the preview names the ASCII value to type, the String default stays untouched.
        var hint = PreviewOf(rom, StrapId, ("Mode", "Apply"), ("Strap", "100MHz"), ("Bclk", "105"));
        Assert.Contains("write ASCII '105' in BIOS Setup / RU.efi - String defaults are not rewritten", Steps(hint));
        Assert.Contains("Strap=100MHz, Bclk=105", hint.Summary);
        var hinted = ApplyAndReload(rom, StrapId, ("Mode", "Apply"), ("Strap", "100MHz"), ("Bclk", "105"));
        Assert.Equal(1, Def(hinted, "CPU Strap", Ocmr));
        AssertStringUntouched(hinted, Ocmr, 0x04);

        // Unknown strap label and non-numeric Bclk are reported, not applied.
        Assert.Contains("Strap '133MHz' is not an option on this board", Steps(PreviewOf(rom, StrapId, ("Strap", "133MHz"))));
        Assert.Contains("Bclk 'abc' is not an integer 100..250 MHz", Steps(PreviewOf(rom, StrapId, ("Bclk", "abc"))));
        Assert.Equal(0, Def(ApplyAndReload(rom, StrapId, ("Mode", "Apply"), ("Strap", "133MHz")), "CPU Strap", Ocmr));
    }

    // ================================================================ gates

    [Fact]
    public void X79Gates_RejectImagesWithoutTheX79Signature()
    {
        // CPU Strap but no IOU2 (X299 shape: 'CPU Strap' exists at OCMR+0xEE, no 'IOU2 - PCIe Port').
        byte[] x299Like = BuildRom(
            Opt(Ocmr, "CPU Strap", [("Auto", 0), ("100MHz", 1)], hidden: true, offset: 0xEE),
            Opt(Ocmr, "IOU1 (IIO PCIe Br2)", [("x4x4", 0), ("x8", 1)], offset: 0x100));
        var strap = PreviewOf(x299Like, StrapId);
        Assert.False(strap.IsApplicable, strap.Summary);
        Assert.Contains("No 'IOU2 - PCIe Port' control found", strap.Summary);

        // 1-Core Ratio Limit but no IOU2 (Z890 consumer shape).
        byte[] z890Like = BuildRom(
            NumD(Setup, "1-Core Ratio Limit", 0, 255, 0, offset: 0x36),
            Str(Ocmr, "1-Core Ratio Limit", 0xE4E, hidden: true));
        foreach (string id in new[] { StrapId, RatioId })
        {
            var p = PreviewOf(z890Like, id);
            Assert.False(p.IsApplicable, $"{id}: {p.Summary}");
        }
        Assert.Contains("No 'CPU Strap' control found", PreviewOf(z890Like, StrapId).Summary);
        Assert.Contains("No 'IOU2 - PCIe Port' control found", PreviewOf(z890Like, RatioId).Summary);

        // No IIO controls at all (AM4/AM5 shape).
        byte[] noIio = BuildRom(Opt(Ocmr, "Ai Overclock Tuner", [("Auto", 0), ("Manual", 1)], offset: 0x0));
        Assert.Contains("No 'IOU1 - PCIe Port' control found", PreviewOf(noIio, IioId).Summary);
        foreach (string id in SetupDrivenIds)
        {
            var p = PreviewOf(noIio, id);
            Assert.False(p.IsApplicable, $"{id} must reject an image without the Aptio IV / X79 markers: {p.Summary}");
            Assert.False(PlanOf(Fresh(noIio), id).Success, $"{id} must not build a plan on a neutral image");
        }

        // IOU1 present but IOU2 missing -> S9 rejects on IOU2 specifically.
        byte[] noIou2 = BuildRom(Opt(Setup, "IOU1 - PCIe Port", [("x4x4", 0), ("x8", 1)], offset: 0x89));
        Assert.Contains("No 'IOU2 - PCIe Port' control found", PreviewOf(noIou2, IioId).Summary);
    }

    // ================================================================ S8 ratio limits

    [Fact]
    public void X79RatioLimits_AllCorePreset_WritesEveryPerCoreNumeric_AndCoresNLimitsIt()
    {
        byte[] rom = BuildRom(RatioQuestions());
        var prev = PreviewOf(rom, RatioId);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 19 X79 ratio limit option(s) (7 hidden/locked; Mode=UnlockOnly).", prev.Summary);
        string steps = Steps(prev);
        // Duplicate HII copies collapse: Max Freq Ratio (+0x55) appears once, Turbo Mode (+0x57) once.
        Assert.True(steps.Split("Max Freq Ratio").Length - 1 == 1, $"Max Freq Ratio should appear once, steps: {steps}");
        Assert.True(steps.Split("'Turbo Mode'").Length - 1 == 1, $"Turbo Mode should appear once, steps: {steps}");
        Assert.Contains("default 255 = no limit (already the maximum)", steps);
        // 9..12-Core limits are String fields on these boards -> unlock only; the hidden 1-Core companion too.
        Assert.Contains("Unhide '9-Core Ratio Limit' (unlock only; 9-core (Xeon) limit is a String field on this board - unlock only).", steps);
        Assert.Contains("Unhide '1-Core Ratio Limit' (unlock only; hidden companion String of the ratio limit - unlock only).", steps);
        Assert.Contains("Unhide 'Enhanced Intel SpeedStep Technology' (unlock only; Auto / Disabled / Enabled - unlock only).", steps);
        // Both CPU Core Ratio variants at the same offset stay separate (different option lists).
        Assert.True(steps.Split("'CPU Core Ratio'").Length - 1 == 2, $"CPU Core Ratio variants should both appear, steps: {steps}");

        // Preset=AllCore + Ratio=45 writes every 1..8-Core Numeric.
        var all = PreviewOf(rom, RatioId, ("Mode", "Apply"), ("Preset", "AllCore"), ("Ratio", "45"));
        Assert.Contains("Mode=Apply, Preset=AllCore, Ratio=45", all.Summary);
        Assert.Contains("Set '1-Core Ratio Limit' Optimal & Failsafe default -> 45 (0x2D) and unlock visibility.", Steps(all));
        Assert.Contains("Set '8-Core Ratio Limit' Optimal & Failsafe default -> 45 (0x2D) and unlock visibility.", Steps(all));
        var after = ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Preset", "AllCore"), ("Ratio", "45"));
        Assert.Equal(45, DefAt(after, Setup, 0x5A, SetupQuestionKind.Numeric));
        Assert.Equal(45, DefAt(after, Setup, 0x60, SetupQuestionKind.Numeric));
        Assert.Equal(45, DefAt(after, Setup, 0x61, SetupQuestionKind.Numeric));
        Assert.Equal(255, Def(after, "Max Freq Ratio", Setup));            // ceiling left alone
        Assert.Equal(1, Def(after, "Turbo Mode", Setup));                  // ROM default (Enabled) untouched
        Assert.Equal(0, DefAt(after, Setup, 0x4A5, SetupQuestionKind.OneOf)); // CPU Core Ratio stays Auto

        // Cores=4 limits the write to that core's knob only.
        var after4 = ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Ratio", "40"), ("Cores", "4"));
        Assert.Equal(40, Def(after4, "4-Core Ratio Limit", Setup));
        Assert.Equal(0, Def(after4, "1-Core Ratio Limit", Setup));
        Assert.Equal(0, Def(after4, "8-Core Ratio Limit", Setup));
    }

    [Fact]
    public void X79RatioLimits_SyncAllCores_Turbo_AndIfrClamp()
    {
        byte[] rom = BuildRom(RatioQuestions());

        var sync = PreviewOf(rom, RatioId, ("Mode", "Apply"), ("Preset", "SyncAllCores"), ("Ratio", "42"), ("Turbo", "Enabled"));
        Assert.True(sync.IsApplicable, sync.Summary);
        string steps = Steps(sync);
        Assert.Contains("Set 'CPU Core Ratio' Optimal & Failsafe default -> 1 (Sync All Cores) and unlock visibility.", steps);
        Assert.Contains("Set 'Turbo Mode' Optimal & Failsafe default -> 1 (Enabled) and unlock visibility.", steps);
        Assert.Contains("Set '2-Core Ratio Limit' Optimal & Failsafe default -> 42 (0x2A) and unlock visibility.", steps);

        var after = ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Preset", "SyncAllCores"), ("Ratio", "42"), ("Turbo", "Enabled"));
        Assert.Equal(1, DefAt(after, Setup, 0x4A5, SetupQuestionKind.OneOf));  // both variants at +0x4A5
        Assert.Equal(42, DefAt(after, Setup, 0x5B, SetupQuestionKind.Numeric));
        Assert.Equal(42, DefAt(after, Setup, 0x61, SetupQuestionKind.Numeric));
        Assert.Equal(1, Def(after, "Turbo Mode", Setup));

        // 7-Core Ratio Limit is declared 0..60 on this fixture: Ratio=90 is capped to the IFR maximum on that knob only.
        var clamp = PreviewOf(rom, RatioId, ("Mode", "Apply"), ("Preset", "AllCore"), ("Ratio", "90"));
        Assert.Contains("Set '7-Core Ratio Limit' Optimal & Failsafe default -> 60 (0x3C) and unlock visibility; Ratio=90 capped to the IFR maximum 60.", Steps(clamp));
        var clamped = ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Preset", "AllCore"), ("Ratio", "90"));
        Assert.Equal(60, Def(clamped, "7-Core Ratio Limit", Setup));
        Assert.Equal(90, Def(clamped, "1-Core Ratio Limit", Setup));

        // Ratio out of the 0..255 range is refused with a note (no default touched); Turbo=Disabled selects 0.
        Assert.Contains("Ratio=300 is outside the 0..255 ratio range - not applied", Steps(PreviewOf(rom, RatioId, ("Mode", "Apply"), ("Ratio", "300"))));
        Assert.Equal(0, DefAt(ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Ratio", "300")), Setup, 0x5A, SetupQuestionKind.Numeric));
        Assert.Equal(0, Def(ApplyAndReload(rom, RatioId, ("Mode", "Apply"), ("Turbo", "Disabled")), "Turbo Mode", Setup));
        Assert.Contains("Turbo 'Boost' is not an option on this board (Disabled / Enabled)", Steps(PreviewOf(rom, RatioId, ("Turbo", "Boost"))));

        // PerCore variant that lacks the 'Per Core' option is only unlocked, with an explicit note.
        Assert.Contains("this 'CPU Core Ratio' variant has no 'Per Core' option (Auto / Sync All Cores) - unlocked only",
            Steps(PreviewOf(rom, RatioId, ("Mode", "Apply"), ("Preset", "PerCore"))));
    }

    // ================================================================ S9 IIO bifurcation

    [Fact]
    public void X79Iio_ResolvesIouAndMmiohByText_AndUnlocksPortSelectors()
    {
        byte[] rom = BuildRom(IioQuestions());
        var prev = PreviewOf(rom, IioId);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 8 X79 IIO bifurcation option(s) (2 hidden/locked; Mode=UnlockOnly).", prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("'IOU1 - PCIe Port'", steps);
        Assert.DoesNotContain("'PORT 2A Link Speed'", steps);   // same byte as PCIEX16_1 Link Speed -> collapsed
        Assert.True(steps.Split("'PORT 2B Link Speed'").Length - 1 == 1, $"PORT 2B duplicate should collapse, steps: {steps}");
        Assert.Contains("Unhide 'IOH Resource Selection Type' (unlock only; Auto / Manual - unlock only (Manual is required to override MMIOH Size)).", steps);
        Assert.Contains("Unhide 'PCIEX16_1 Link Speed' (unlock only; IIO port link-speed selector (GEN1 / GEN2 / GEN3) - unlock only).", steps);
        Assert.Contains("Unhide 'PORT 1B Link Speed' (unlock only; IIO port link-speed selector (GEN1 / GEN2 / GEN3) - unlock only).", steps);

        // Iou2 / Iou3 / Mmioh resolve by option text (x8x8 = 3, 128G = 128), never by index.
        var apply = PreviewOf(rom, IioId, ("Mode", "Apply"), ("Iou2", "x8x8"), ("Iou3", "x4x4x4x4"), ("Mmioh", "128G"), ("Iou1", "x8"));
        Assert.Contains("Mode=Apply, Iou1=x8, Iou2=x8x8, Iou3=x4x4x4x4, Mmioh=128G", apply.Summary);
        string asteps = Steps(apply);
        Assert.Contains("Set 'IOU1 - PCIe Port' Optimal & Failsafe default -> 1 (x8) and unlock visibility.", asteps);
        Assert.Contains("Set 'IOU2 - PCIe Port' Optimal & Failsafe default -> 3 (x8x8) and unlock visibility.", asteps);
        Assert.Contains("Set 'IOU3 - PCIe Port' Optimal & Failsafe default -> 0 (x4x4x4x4) and unlock visibility.", asteps);
        Assert.Contains("Set 'MMIOH Size' Optimal & Failsafe default -> 128 (128G) and unlock visibility.", asteps);

        var after = ApplyAndReload(rom, IioId, ("Mode", "Apply"), ("Iou1", "x8"), ("Iou2", "x8x8"), ("Iou3", "x4x4x4x4"), ("Mmioh", "128G"));
        Assert.Equal(1, Def(after, "IOU1 - PCIe Port", Setup));
        Assert.Equal(3, Def(after, "IOU2 - PCIe Port", Setup));
        Assert.Equal(0, Def(after, "IOU3 - PCIe Port", Setup));
        Assert.Equal(128, Def(after, "MMIOH Size", Setup));
        Assert.Equal(0, Def(after, "IOH Resource Selection Type", Setup));   // companion is unlock only

        // Unknown split / size is reported, never clamped into a neighbouring option.
        var bad = PreviewOf(rom, IioId, ("Mode", "Apply"), ("Iou2", "x2x2"), ("Mmioh", "512G"));
        Assert.Contains("Iou2='x2x2' is not an option on this board (x4x4x4x4 / x4x4x8 / x8x4x4 / x8x8 / x16)", Steps(bad));
        Assert.Contains("Mmioh='512G' is not an option on this board (1G / 2G / 4G / 8G / 16G / 32G / 64G / 128G)", Steps(bad));
        var untouched = ApplyAndReload(rom, IioId, ("Mode", "Apply"), ("Iou2", "x2x2"), ("Mmioh", "512G"));
        Assert.Equal(4, Def(untouched, "IOU2 - PCIe Port", Setup));   // stock x16
        Assert.Equal(64, Def(untouched, "MMIOH Size", Setup));        // stock 64G
    }

    // ================================================================ unlock-only default

    [Fact]
    public void OldAmd2SetupRecipes_DefaultModeIsUnlockOnly_AndLeavesEveryDefaultUntouched()
    {
        byte[][] roms = [BuildRom(TimingQuestions()), BuildRom(StrapQuestions()), BuildRom(RatioQuestions()), BuildRom(IioQuestions())];
        string[] ids = [TimingId, StrapId, RatioId, IioId];

        for (int r = 0; r < roms.Length; r++)
        {
            string id = ids[r];
            var img = Fresh(roms[r]);
            static List<string> Snapshot(UefiFirmwareImage i) =>
                i.Setup!.AllQuestions.Where(q => q.OptimalDefault.HasValue)
                    .Select(q => $"{q.VarRef?.VarStoreName}+0x{q.VarRef?.ByteOffset:X}:{q.Kind}={q.OptimalDefault!.Value}")
                    .OrderBy(s => s, StringComparer.Ordinal).ToList();
            var before = Snapshot(img);
            var plan = PlanOf(img, id); // no parameters -> Mode=UnlockOnly
            Assert.True(plan.Success, $"{id}: {plan.Error ?? plan.Summary}");
            Assert.True(plan.RuntimeCommands.Count > 0, $"{id} must export runtime commands in UnlockOnly mode");
            Assert.Contains("Mode=UnlockOnly", PreviewOf(roms[r], id).Summary);
            var built = img.Rebuild(plan.Plan);
            Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
            var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "oldamd2_after.rom",
                new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
            var afterSnap = Snapshot(after);
            Assert.Equal(before.Count, afterSnap.Count, $"{id}: the question set changed in UnlockOnly mode");
            for (int k = 0; k < before.Count; k++)
                Assert.Equal(before[k], afterSnap[k], $"{id}: a default changed in UnlockOnly mode");
        }
    }

    // ================================================================ S10 ME AltDisable

    [Fact]
    public void MeAltDisable_PreviewNamesTheStrap_AndRejectsNonMe8OrNonIfdImages()
    {
        byte[] rom = IfdMeRom();
        var prev = PreviewOf(rom, MeId);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("MeAltDisable strap (PCHSTRP10[7] @0x128 = 0x00010044, currently clear (ME enabled); State=Disabled, IFD v1, $FPT v0x20 @0x1010).", prev.Summary);
        Assert.Contains("Set MeAltDisable (PCHSTRP10[7]) = True: 0x00010044 -> 0x000100C4 - 1 byte at 0x128 (bit 7).", Steps(prev));
        Assert.True(prev.Warnings.Any(w => w.Contains("block-tier protected zone")), "must warn about the descriptor protection");
        Assert.True(prev.Warnings.Any(w => w.Contains("ME 6-10 / TXE 1-2")), "must warn MeAltDisable != HAP");

        // Already-disabled image: applicable, but the plan is a no-op and BuildPlan refuses.
        byte[] already = IfdMeRom(meAltDisable: true);
        var prev2 = PreviewOf(already, MeId);
        Assert.True(prev2.IsApplicable, prev2.Summary);
        Assert.Contains("currently set (ME disabled)", prev2.Summary);
        Assert.Contains("No change: MeAltDisable is already set (0x000100C4)", Steps(prev2));
        var noop = PlanOf(Fresh(already), MeId);
        Assert.False(noop.Success, "BuildPlan must refuse an already-disabled image");
        Assert.Contains("already set", noop.Error ?? "");

        // No IFD at all (plain UEFI image).
        byte[] noIfd = IfdMeRom(includeIfd: false);
        var p3 = PreviewOf(noIfd, MeId);
        Assert.False(p3.IsApplicable, p3.Summary);
        Assert.Contains("No Intel Flash Descriptor (IFD) in this image", p3.Summary);

        // IFD v1 with PSL < 11: the resolver refuses the strap, so the recipe must not guess PCHSTRP10[7].
        byte[] shortPsl = IfdMeRom(psl: 8);
        var p4 = PreviewOf(shortPsl, MeId);
        Assert.False(p4.IsApplicable, p4.Summary);
        Assert.Contains("HAP/MeAltDisable strap unresolved", p4.Summary);

        // $FPT header version other than the ME 8 0x20 layout.
        byte[] notMe8 = IfdMeRom(fptHeaderVersion: 0x10);
        var p5 = PreviewOf(notMe8, MeId);
        Assert.False(p5.IsApplicable, p5.Summary);
        Assert.Contains("$FPT header version is 0x10, not the ME 8 0x20 layout", p5.Summary);
        Assert.False(PlanOf(Fresh(notMe8), MeId).Success);
    }

    [Fact]
    public void MeAltDisable_SetsBit7_OneByteDiff_AndRoundTripsBackToEnabled()
    {
        byte[] rom = IfdMeRom();
        var img = Fresh(rom);
        var res = PlanOf(img, MeId);
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.True(res.Plan.Operations.Count == 1, $"expected one raw overwrite, got {res.Plan.Operations.Count}");
        var op = res.Plan.Operations[0];
        Assert.Equal(PatchOperationKind.OverwriteBytes, op.Kind);
        Assert.Equal(0x128, op.Offset);
        Assert.Equal(0x00010044u, BinaryPrimitives.ReadUInt32LittleEndian(op.PreviousBytes));
        Assert.Equal(0x000100C4u, BinaryPrimitives.ReadUInt32LittleEndian(op.NewBytes));

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error ?? "rebuild failed");
        Assert.Equal(rom.Length, built.OutputBytes.Length);
        // Exactly one byte changed, at 0x128: 0x44 -> 0xC4 (same diff as `me --set-hap on`).
        int diff = 0;
        for (int i = 0; i < rom.Length; i++)
            if (rom[i] != built.OutputBytes[i]) { diff++; Assert.Equal(0x128, i, "only the MeAltDisable byte may change"); }
        Assert.Equal(1, diff);
        Assert.Equal((byte)0xC4, built.OutputBytes[0x128]);
        Assert.Equal((byte)0x00, built.OutputBytes[0x129]);
        Assert.Equal((byte)0x01, built.OutputBytes[0x12A]);
        Assert.Equal((byte)0x00, built.OutputBytes[0x12B]);

        // Reload: the recipe now reports "set", and State=Enabled clears bit 7 back to 0x00010044.
        var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "oldamd2_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Contains("currently set (ME disabled)", PreviewOf(built.OutputBytes, MeId).Summary);
        var back = PlanOf(after, MeId, ("State", "Enabled"));
        Assert.True(back.Success, back.Error ?? back.Summary);
        var builtBack = after.Rebuild(back.Plan);
        Assert.True(builtBack.Success, builtBack.Error ?? "rebuild failed");
        Assert.Equal((byte)0x44, builtBack.OutputBytes[0x128]);
        Assert.SequenceEqual<byte>(rom.AsSpan(), builtBack.OutputBytes.AsSpan());
    }
}
