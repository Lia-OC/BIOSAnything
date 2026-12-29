using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Regressions for the 2026-12-29 recipes QC pass (research/full-qc-2026-12-29-recipes.md F1–F13):
///  - F1/F2/F13: AM5 consumer recipes on EPYC 9004 SP5 (Zen 4 + DDR5 names + SEV-SNP/xGMI markers) and the EPYC
///    recipes on the real H13SSL shape (server identity = positive EPYC marker, not !IsAm5Platform);
///  - F3: AM4 vendor SoC-override recipes on sWRX8/WRX80 (canonical Am4Gates.IsAm4Platform);
///  - F4: old-AMD FM2/AM1 + Aptio IV targeted-unhide on the MSI H61 E7751 shape (positive AMD identity + Intel
///    microcode veto);
///  - F5: uefi.epyc-memory-speed on an AM4 board that carries a valid EFS header;
///  - F6/F7: amisetupwriter only for the AMI Setup varstore, no recipe-local AppendRuntimeCommand copies, HII
///    duplicate dedupe;
///  - F8: Mode validation in UndervoltProtectionUnlock / IgpuDvmtAperture / HedtReBarUnhide;
///  - F9: intel-dram-voltage-preset needs a DDR4/DDR5 generation signal (DDR3 H61 rejected);
///  - F10: uefi.x79-me-altdisable label covers 6-/7-series;
///  - F11: cTDP/PPL no longer requires an NPS question; NPS recipe matches the lower-case AmdSetup name;
///  - F12: TrainingRecipeBase Mode default, Am5DeepBase.TrySignedParam doc, AmdCbsSmuPower offset docs.
/// Every ROM is synthetic (one AMI Setup form set, optional AMD EFS wrapper / DMA microcode / Intel microcode FFS).
/// </summary>
public sealed class QcFix20261229RecipesTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string AmdSetup = "AmdSetup";
    private const string AmdSetupRpl = "AmdSetupRPL";
    private const string AodSetupRpl = "AodSetupRpl";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string SaSetup = "SaSetup";
    private const string PchSetup = "PchSetup";
    private const string SocketMemory = "SocketMemoryConfig";
    private const string PciCommon = "PCI_COMMON";

    private static readonly string[] Am5Ids =
    [
        "uefi.am5-curve-optimizer",
        "uefi.am5-fclk-uclk",
        "uefi.am5-mbist",
        "uefi.am5-mcr-fast-boot",
        "uefi.am5-pbo-limits",
        "uefi.am5-pbs-bifurcation",
        "uefi.am5-prom21-chipsets",
        "uefi.amd-am5-odt-rtt",
        "uefi.amd-am5-refresh-preset",
        "uefi.amd-am5-training-policy",
        "uefi.amd-training-nitro-extended",
    ];

    private static readonly string[] EpycIds =
    [
        "uefi.epyc-workload-profile",
        "uefi.epyc-nps-topology",
        "uefi.epyc-ctdp-ppl",
        "uefi.epyc-memory-speed",
    ];

    private static readonly string[] Am4SocVendorIds =
    [
        "uefi.asus-am4-soc-override",
        "uefi.msi-am4-soc-override",
        "uefi.gb-am4-soc-voltage",
        "uefi.asrock-am4-soc-fixed",
    ];

    // ---------------------------------------------------------------- synthetic ROM builder

    private enum QKind { OneOf, Numeric, String, Ref }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long[]? Values, long Min, long Max, long Step,
        long Default, bool Hidden, int Offset, string Help);

    private static TestQ Q(string vs, string name, string[] opts, bool hidden = false, long def = 0, int off = -1, string help = "") =>
        new(vs, name, QKind.OneOf, opts, null, 0, 0, 0, def, hidden, off, help);

    private static TestQ QV(string vs, string name, string[] opts, long[] values, bool hidden = false, long def = 0, int off = -1) =>
        new(vs, name, QKind.OneOf, opts, values, 0, 0, 0, def, hidden, off, "");

    private static TestQ N(string vs, string name, long min, long max, long step = 1, long def = 0, bool hidden = true, int off = -1) =>
        new(vs, name, QKind.Numeric, [], null, min, max, step, def, hidden, off, "");

    private static TestQ S(string vs, string name, int off = -1, bool hidden = true) =>
        new(vs, name, QKind.String, [], null, 0, 0, 0, 0, hidden, off, "");

    private static TestQ R(string vs, string name, bool hidden = true) =>
        new(vs, name, QKind.Ref, [], null, 0, 0, 0, 0, hidden, -1, "");

    private static Guid VarStoreGuid(string name) => name switch
    {
        Setup => UefiGuids.AmiSetupVarGuid,
        AmdSetup or AmdSetupRpl => UefiGuids.AmdCbsVarGuid,
        AodSetupRpl => UefiGuids.AmdAodSetupVarGuid,
        "AMD_PBS_SETUP" => UefiGuids.AmdPbsVarGuid,
        SocketMemory => UefiGuids.SocketMemoryConfigGuid,
        _ => new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32"),
    };

    private static byte[] BuildRom(TestQ[] questions, bool intelSandyIvy = false, ushort qidBase = 0x10)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "QC Setup", "Advanced" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            int hi = strs.Count; strs.Add(string.IsNullOrEmpty(q.Help) ? "help" : q.Help);
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, hi, ois.ToArray()));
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
        static void U16(List<byte> d, ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
        static byte[] Header(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>();
            U16(d, ps); U16(d, hs); U16(d, qid); U16(d, vsid); U16(d, off);
            d.Add(0);
            return d.ToArray();
        }
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            d.Add(0); d.Add(0); d.Add(0); d.Add(0);
            return d.ToArray();
        }
        static int NumSize(long min, long max, long step) =>
            (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4
            : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
        static byte[] NumericQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = NumSize(min, max, step);
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2));
            void Nn(long v, int n) { for (int k = 0; k < n; k++) d.Add((byte)(v >> (8 * k))); }
            Nn(min, size); Nn(max, size); Nn(step, size);
            return d.ToArray();
        }
        static byte[] DefaultOp(ushort defaultId, long value, int size)
        {
            var d = new List<byte> { (byte)defaultId, (byte)(defaultId >> 8) };
            d.Add(size == 1 ? (byte)0x00 : size == 2 ? (byte)0x01 : (byte)0x02);
            for (int k = 0; k < size; k++) d.Add((byte)(value >> (8 * k)));
            return d.ToArray();
        }
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            d.Add(0); d.Add(32); d.Add(0);
            return d.ToArray();
        }
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            U16(d, 0x9000);
            return d.ToArray();
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            byte[] vnBytes = Encoding.ASCII.GetBytes(vsOrder[i] + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            VarStoreGuid(vsOrder[i]).TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(qidBase + i);
            ushort off = (ushort)(q.Offset >= 0 ? q.Offset : 0x10 + i);
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }

            switch (q.Kind)
            {
                case QKind.Numeric:
                {
                    int size = NumSize(q.Min, q.Max, q.Step);
                    Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                    Emit(0x5B, false, DefaultOp(0x0000, q.Default, size));
                    Emit(0x5B, false, DefaultOp(0x0001, q.Default, size));
                    Emit(0x29, false);
                    break;
                }
                case QKind.String:
                    Emit(0x1C, true, StringQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off));
                    Emit(0x29, false);
                    break;
                case QKind.Ref:
                    Emit(0x0F, false, RefQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off));
                    break;
                default:
                {
                    Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off));
                    for (int j = 0; j < m.OptIdx.Length; j++)
                    {
                        long v = q.Values?[j] ?? j;
                        byte flags = (byte)(v == q.Default ? 0x30 : 0x00);
                        var od = new List<byte> { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, 0x00, (byte)v };
                        Emit(0x09, false, od.ToArray());
                    }
                    Emit(0x29, false);
                    break;
                }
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

        var extras = new List<byte[]>();
        if (intelSandyIvy) extras.Add(MakeIntelMicrocode(0x000306A9u, 0x00000021u));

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
        Buffer.BlockCopy(setupFfs, 0, fv, 0x48, setupFfs.Length);
        int next = 0x48 + ((setupFfs.Length + 7) & ~7);
        foreach (byte[] extra in extras)
        {
            Buffer.BlockCopy(extra, 0, fv, next, extra.Length);
            next += (extra.Length + 7) & ~7;
        }
        return fv;
    }

    private static byte[] MakeIntelMicrocode(uint cpuid, uint rev)
    {
        const int size = 2048;
        byte[] mc = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x00, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x04, 4), rev);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x08, 4), 0x05202025u);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), cpuid);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), 0x01u);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), 2000u);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x20, 4), 2048u);
        for (int i = 0x30; i < size; i++) mc[i] = (byte)((i * 3 + rev) & 0xFF);
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), unchecked(0u - sum));
        return FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, mc, useDataChecksum: true);
    }

    /// <summary>Minimal AMD EFS/$PSP Gen1 wrap (same shape as the server tests) + optional Zen 4 DMA microcode.</summary>
    private static byte[] WrapAmdEfs(byte[] fvBytes, bool zen4Microcode = false)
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
        if (zen4Microcode) AppendAmdZen4Microcode(rom);
        return rom;
    }

    private static void AppendAmdZen4Microcode(byte[] rom, int at = 0x22100)
    {
        BinaryCursor.WriteU32LE(rom, at, 0x00414D44);
        int p = at + 4;
        BinaryCursor.WriteU32LE(rom, p, 0x00000000);
        BinaryCursor.WriteU32LE(rom, p + 4, 16);
        BinaryCursor.WriteU32LE(rom, p + 8, 0x00A70F80);
        BinaryCursor.WriteU16LE(rom, p + 8 + 12, 0xA70F);
        p += 8 + 16;
        BinaryCursor.WriteU32LE(rom, p, 0x00000001);
        BinaryCursor.WriteU32LE(rom, p + 4, 0x200);
        int mpb = p + 8;
        BinaryCursor.WriteU32LE(rom, mpb, 0x08152024);
        BinaryCursor.WriteU32LE(rom, mpb + 4, 0x0A700001);
        BinaryCursor.WriteU16LE(rom, mpb + 24, 0xA70F);
    }

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "qcfix.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, string name = "qcfix.rom", params (string K, string V)[] prms)
    {
        var img = Fresh(rom, name);
        var r = Recipe(id);
        return r is IParameterizedModRecipe pr && prms.Length > 0
            ? pr.Preview(img, prms.ToDictionary(p => p.K, p => p.V))
            : r.Preview(img);
    }

    private static ModRecipeResult PlanOf(byte[] rom, string id, string name = "qcfix.rom", params (string K, string V)[] prms)
    {
        var img = Fresh(rom, name);
        var r = Recipe(id);
        var pd = prms.Length > 0 ? prms.ToDictionary(p => p.K, p => p.V) : null;
        return r is IParameterizedModRecipe pr ? pr.BuildPlan(img, pd) : r.BuildPlan(img);
    }

    private static string Steps(ModRecipePreview p) => string.Join("\n", p.PlannedSteps);
    private static string Cmds(ModRecipePreview p) => string.Join("\n", p.RuntimeCommands);

    // ---------------------------------------------------------------- fixtures

    /// <summary>
    /// H13SSL-shaped SP5 server: Zen 4 microcode + DDR5 question name + SEV-SNP / xGMI Link Configuration, the SP5
    /// server controls AND AM5 consumer knobs (Nitro / MCR / ProcODT / Trfc) as content traps.
    /// </summary>
    private static byte[] Sp5ServerRom() => WrapAmdEfs(BuildRom(
    [
        Q(Setup, "Workload Profile", ["Disabled", "HPC", "Virtualization"], hidden: true),
        Q(Setup, "PMFW Poll DDR5 Telemetry", ["Disabled", "Enabled"], hidden: true),
        Q(AmdSetup, "NUMA nodes per socket", ["NPS0", "NPS1", "NPS2", "NPS4", "Auto"], off: 0xE8),
        Q(AmdSetup, "ACPI SRAT L3 Cache As NUMA Domain", ["Disabled", "Enabled"], off: 0xEF),
        Q(AmdSetup, "TDP Control", ["Auto", "Manual"], hidden: true, off: 0x39F),
        Q(AmdSetup, "Package Power Limit Control", ["Auto", "Manual"], off: 0x3A4),
        N(AmdSetup, "Package Power Limit", 0, 0xFFFFFFFF, off: 0x3A5),
        Q(AmdSetup, "Memory Target Speed", ["Auto", "DDR4400", "DDR4800"], off: 0x319),
        Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled", "Auto"], off: 0x390),
        Q(AmdSetup, "xGMI Link Configuration", ["Auto", "3 xGMI Links", "4 xGMI Links"], hidden: true),
        // AM5 content traps (the gate must reject before matching):
        Q(AodSetupRpl, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], off: 0x300),
        Q(AmdSetup, "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], hidden: true),
        Q(AmdSetup, "ProcODT", ["Auto", "40 ohm", "48 ohm"], hidden: true, off: 0x74),
        Q(AmdSetup, "Trfc1 Ctrl", ["Auto", "Manual"], hidden: true, off: 0x12B),
        N(AmdSetup, "Trfc1", 60, 990, off: 0x12C),
    ]), zen4Microcode: true);

    /// <summary>Consumer AM5 shape (B850M-like): AOD/CBS stores, DDR5 Nitro + MCR, SEV Control but no EPYC markers.</summary>
    private static byte[] Am5ConsumerRom() => WrapAmdEfs(BuildRom(
    [
        Q(AmdSetupRpl, "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], off: 0x37C),
        Q(AodSetupRpl, "Memory Context Restore", ["Auto", "Enable", "Disable"], off: 0x300),
        Q(AmdSetupRpl, "SEV Control", ["Disable", "Enable", "Auto"], off: 0x36B),
        Q(AmdSetup, "FCLK Frequency", ["Auto", "1800MHz", "2000MHz"], hidden: true),
    ]));

    /// <summary>AM4 full shape (B450-like): EFS + AM4-only markers + the ASUS/MSI/ASRock SoC selectors.</summary>
    private static byte[] Am4SocShapeRom() => WrapAmdEfs(BuildRom(
    [
        Q(Ocmr, "FCLK Frequency", ["Auto", "1800MHz"], hidden: true),
        Q(Setup, "Precision Boost Overdrive", ["Auto", "Enabled"], hidden: true),
        Q(Ocmr, "CPU SOC Voltage", ["Auto", "Manual", "Offset mode"]),
        S(Ocmr, "VDDSOC Voltage Override", 0x13C),
        Q(Ocmr, "CPU NB/SoC Voltage", ["Auto", "Override Mode", "Offset Mode"]),
        Q(Ocmr, "CPU VDDCR_SOC Voltage", ["Auto", "Offset Mode", "Fixed Mode"]),
        Q(Ocmr, "Fixed Voltage(V)", ["0.700", "1.000", "1.700"], hidden: true),
    ]));

    private static TestQ[] Fm2ShapeQuestions() =>
    [
        R(Setup, "NB Configuration", hidden: true),
        QV(Setup, "UMA Frame Buffer Size", ["Auto", "32M", "64M", "128M", "256M"], [0, 1, 2, 4, 8], off: 0x4C),
        Q(Setup, "Integrated Graphics", ["Auto", "Force"]),
    ];

    // ---------------------------------------------------------------- F1 / F2 / F11 / F13

    [Fact]
    public void F1_F2_Sp5ServerShape_EpycRecipesReady_Am5RecipesRejected()
    {
        byte[] sp5 = Sp5ServerRom();

        foreach (string id in Am5Ids)
        {
            var prev = PreviewOf(sp5, id);
            Assert.False(prev.IsApplicable, $"{id} must be N/A on the EPYC 9004 SP5 shape: {prev.Summary}");
            Assert.True(prev.Summary.Length > 0);
        }

        foreach (string id in EpycIds)
        {
            var prev = PreviewOf(sp5, id);
            Assert.True(prev.IsApplicable, $"{id} must be READY on the SP5 shape: {prev.Summary}");
        }

        // The SP5 fixture carries the lower-case AmdSetup NPS name from H13SSL - the NPS recipe must match it.
        var nps = PreviewOf(sp5, "uefi.epyc-nps-topology", "qcfix.rom", ("Nps", "4"));
        Assert.Contains("NUMA nodes per socket", Steps(nps));
        Assert.Contains("NPS4", Steps(nps));

        var wp = PreviewOf(sp5, "uefi.epyc-workload-profile");
        Assert.Contains("HPC (1)", wp.Summary);

        var ctdp = PreviewOf(sp5, "uefi.epyc-ctdp-ppl");
        Assert.Contains("Package Power Limit Control", ctdp.Summary);

        var speed = PreviewOf(sp5, "uefi.epyc-memory-speed", "qcfix.rom", ("Speed", "4800"));
        Assert.Contains("DDR4800", Steps(speed));
    }

    [Fact]
    public void F1_ConsumerAm5Shape_StillAcceptsAm5Recipes_AndRejectsEpyc()
    {
        byte[] am5 = Am5ConsumerRom();
        Assert.True(PreviewOf(am5, "uefi.amd-am5-training-policy").IsApplicable);
        Assert.True(PreviewOf(am5, "uefi.am5-mcr-fast-boot").IsApplicable);

        foreach (string id in EpycIds)
            Assert.False(PreviewOf(am5, id).IsApplicable, $"{id} must reject the AM5 consumer shape");
    }

    [Fact]
    public void F2_AmdServerIdentity_IsPositiveServerMarker_NotNotAm5()
    {
        var sp5 = Fresh(Sp5ServerRom());
        var am5 = Fresh(Am5ConsumerRom());
        var b450 = Fresh(Am4SocShapeRom(), "TUF_1804_TUF-B450-PLUS-GAMING-ASUS-1804.CAP");

        Assert.True(ServerGates.IsAmdServerPlatform(sp5, (UefiSetupModel)sp5.Setup!));
        Assert.False(ServerGates.IsAmdServerPlatform(am5, (UefiSetupModel)am5.Setup!));
        Assert.False(ServerGates.IsAmdServerPlatform(b450, (UefiSetupModel)b450.Setup!));
    }

    // ---------------------------------------------------------------- F3

    [Fact]
    public void F3_Am4SocVendorRecipes_RejectWrx80AndAm5_AcceptAm4()
    {
        byte[] rom = Am4SocShapeRom();

        foreach (string id in Am4SocVendorIds)
        {
            var wrx80 = PreviewOf(rom, id, "Pro-WS-WRX80E-SAGE-SE-WIFI-ASUS-1901.CAP");
            Assert.False(wrx80.IsApplicable, $"{id} must reject the WRX80 sWRX8 board: {wrx80.Summary}");
            Assert.Contains("AM4", wrx80.Summary);
            Assert.False(PlanOf(rom, id, "Pro-WS-WRX80E-SAGE-SE-WIFI-ASUS-1901.CAP").Success);
        }

        var am5 = PreviewOf(Am5ConsumerRom(), "uefi.asus-am4-soc-override");
        Assert.False(am5.IsApplicable, am5.Summary);
        Assert.Contains("AM5", am5.Summary);

        var asus = PreviewOf(rom, "uefi.asus-am4-soc-override", "TUF_1804_TUF-B450-PLUS-GAMING-ASUS-1804.CAP");
        Assert.True(asus.IsApplicable, asus.Summary);
        Assert.Contains("VDDSOC Voltage Override", Steps(asus));
    }

    // ---------------------------------------------------------------- F4

    [Fact]
    public void F4_OldAmdRecipes_RejectIntelH61ShareMemoryShape()
    {
        // MSI H61 (E7751) shape: Aptio IV Setup store with 'Integrated Graphics Share Memory' + Intel-only names but
        // no AMD identity of any kind.
        byte[] h61 = BuildRom(
        [
            Q(Setup, "Integrated Graphics Share Memory", ["32M", "64M", "128M", "256M"], hidden: true, off: 0x2A1),
            Q(Setup, "DVMT Memory", ["128MB", "256MB", "Maximum"], hidden: true, off: 0x2A2),
            Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"], off: 0x3F),
            Q(Setup, "VT-d", ["Disabled", "Enabled"], off: 0x40),
        ]);

        var uma = PreviewOf(h61, "uefi.amd-fm2-igpu-uma");
        Assert.False(uma.IsApplicable, $"amd-fm2-igpu-uma must reject an Intel H61 board: {uma.Summary}");
        Assert.Contains("Not an FM2+/AM1", uma.Summary);
        Assert.False(PlanOf(h61, "uefi.amd-fm2-igpu-uma").Success);

        var s1 = PreviewOf(h61, "uefi.amd-aptio4-targeted-unhide");
        Assert.False(s1.IsApplicable, $"amd-aptio4-targeted-unhide must reject an Intel H61 board: {s1.Summary}");
        Assert.Contains("Not an old-generation", s1.Summary);
        Assert.False(PlanOf(h61, "uefi.amd-aptio4-targeted-unhide").Success);
    }

    [Fact]
    public void F4_OldAmdRecipes_AcceptFm2UmapromptAndMsiSpelling_RejectWithSandyIvyMicrocode()
    {
        byte[] fm2 = BuildRom(Fm2ShapeQuestions());
        var s4 = PreviewOf(fm2, "uefi.amd-fm2-igpu-uma");
        Assert.True(s4.IsApplicable, s4.Summary);
        var s1 = PreviewOf(fm2, "uefi.amd-aptio4-targeted-unhide");
        Assert.True(s1.IsApplicable, s1.Summary);
        Assert.Contains("NB Configuration", Steps(s1));

        // MSI FM2+ A88X-G41 spelling with an AMD-only question name as the identity marker.
        byte[] msi = BuildRom(
        [
            Q(Setup, "Integrated Graphics Share Memory", ["Auto", "32M", "64M", "128M", "256M"], off: 0x53),
            Q(Setup, "AMD Turbo Core Technology", ["Auto", "Disabled", "Enabled"], off: 0xD3),
        ]);
        Assert.True(PreviewOf(msi, "uefi.amd-fm2-igpu-uma").IsApplicable);

        // Same FM2 shape + Intel Sandy Bridge microcode -> both gates must fail closed.
        byte[] fm2IntelMc = BuildRom(Fm2ShapeQuestions(), intelSandyIvy: true);
        Assert.False(PreviewOf(fm2IntelMc, "uefi.amd-fm2-igpu-uma").IsApplicable);
        Assert.False(PreviewOf(fm2IntelMc, "uefi.amd-aptio4-targeted-unhide").IsApplicable);
    }

    // ---------------------------------------------------------------- F5

    [Fact]
    public void F5_EpycMemorySpeed_RejectsAm4BoardWithServerEfs()
    {
        byte[] b450 = Am4SocShapeRom();
        var prev = PreviewOf(b450, "uefi.epyc-memory-speed", "TUF_1804_TUF-B450-PLUS-GAMING-ASUS-1804.CAP", ("Speed", "3200"));
        Assert.False(prev.IsApplicable, prev.Summary);
        foreach (string id in EpycIds)
            Assert.False(PreviewOf(b450, id, "TUF_1804_TUF-B450-PLUS-GAMING-ASUS-1804.CAP").IsApplicable, $"{id} must reject AM4");
    }

    // ---------------------------------------------------------------- F6 / F7

    [Fact]
    public void F6_F7_MobileGpuAndPcieRecipes_EmitAmiSetupWriterOnlyForSetup_AndDedupe()
    {
        byte[] rom = BuildRom(
        [
            // Duplicate HII copies of the same Setup control (same varstore + offset + kind + options) -> one step.
            Q(Setup, "PCI Express Native Power Management", ["Disabled", "Enabled"], hidden: true, off: 0x31),
            Q(Setup, "PCI Express Native Power Management", ["Disabled", "Enabled"], hidden: true, off: 0x31),
            Q(SaSetup, "Above 4G Decoding", ["Disabled", "Enabled"], hidden: true, off: 0xA9),
            Q(PchSetup, "DMI Link ASPM Control", ["Disabled", "Enabled"], hidden: true, off: 0x13CE),
            Q(PchSetup, "L1 Substates", ["Disabled", "Enabled"], hidden: true, off: 0x2EF),
            Q(PchSetup, "PCI-PM L1 Substates", ["Disabled", "Enabled"], hidden: true, off: 0x0),
        ]);

        var mobile = PreviewOf(rom, "uefi.mobile-gpu-4070m-fix");
        Assert.True(mobile.IsApplicable, mobile.Summary);
        Assert.Contains("Found 5 target Setup option(s)", mobile.Summary);
        var mm = mobile.RuntimeCommands;
        string mmText = string.Join(" | ", mm);
        Assert.Equal(1, mm.Count(c => c.StartsWith("PCI Express Native Power Management:", StringComparison.Ordinal)));
        Assert.True(mm.Any(c => c.StartsWith("PCI Express Native Power Management: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv Setup:0x31") && c.Contains("amisetupwriter 0x31")), mmText);
        Assert.True(mm.Any(c => c.StartsWith("Above 4G Decoding: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv SaSetup:0xA9") && !c.Contains("amisetupwriter")), mmText);
        Assert.False(mm.Any(c => c.Contains("amisetupwriter 0x0")), mmText);
        foreach (var c in mm.Where(c => c.Contains("PchSetup:")))
            Assert.DoesNotContain("amisetupwriter", c);

        var pcie = PreviewOf(rom, "uefi.pcie-aspm-mmio");
        Assert.True(pcie.IsApplicable, pcie.Summary);
        // PcieBifurcationAndAspmRecipe's narrower ASPM pattern does not claim 'DMI Link ASPM Control' (mobile-gpu only).
        Assert.Contains("Found 4 PCIe/MMIO/ASPM option(s) (Bifurcation=0, Above4G/MMIOH=1, ASPM=3)", pcie.Summary);
        var pc = pcie.RuntimeCommands;
        string pcText = string.Join(" | ", pc);
        Assert.Equal(1, pc.Count(c => c.StartsWith("PCI Express Native Power Management:", StringComparison.Ordinal)));
        Assert.True(pc.Any(c => c.StartsWith("PCI Express Native Power Management: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv Setup:0x31") && c.Contains("amisetupwriter 0x31")), pcText);
        Assert.True(pc.Any(c => c.StartsWith("L1 Substates: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv PchSetup:0x2EF") && !c.Contains("amisetupwriter")), pcText);
        Assert.True(pc.Any(c => c.StartsWith("PCI-PM L1 Substates: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv PchSetup:0x0") && !c.Contains("amisetupwriter")), pcText);
        Assert.True(pc.Any(c => c.StartsWith("Above 4G Decoding: ", StringComparison.Ordinal)
                                && c.Contains("setup_var_cv SaSetup:0xA9") && !c.Contains("amisetupwriter")), pcText);
        Assert.False(pc.Any(c => c.Contains("amisetupwriter 0x0")), pcText);
        foreach (var c in pc.Where(c => c.Contains("PchSetup:")))
            Assert.DoesNotContain("amisetupwriter", c);
    }

    [Fact]
    public void F7_FormatAmiSetupWriterCommand_OnlySetupVarStore()
    {
        SetupQuestion Qn(string store, int off) => new()
        {
            Id = "QC_" + store, QuestionId = 2, Kind = SetupQuestionKind.Numeric, Name = "X",
            VarRef = new SetupVarRef { VarStoreName = store, ByteOffset = off, BitWidth = 8 },
        };

        Assert.Equal("amisetupwriter 0x72 0x27", RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("Setup", 0x72), 0x27));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("PchSetup", 0x13CE), 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("SaSetup", 0xA9), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("AmdSetupRPL", 0x37A), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("AMD_PBS_SETUP", 0x4), 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("SocketMemoryConfig", 0x10), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Qn("Setup", 0), 1));
    }

    // ---------------------------------------------------------------- F8

    [Fact]
    public void F8_StandaloneRecipes_RejectBogusMode()
    {
        // UndervoltProtectionUnlock: Intel UV/CEP controls, no AMD EFS.
        byte[] uv = BuildRom(
        [
            Q(Setup, "Overclocking Lock", ["Disabled", "Enabled"], hidden: true),
            Q(Setup, "IA CEP Enable", ["Disabled", "Enabled"], hidden: true),
        ]);
        var uvBad = PreviewOf(uv, "uefi.undervolt-protection-unlock", "qcfix.rom", ("Mode", "Applyy"));
        Assert.False(uvBad.IsApplicable, uvBad.Summary);
        Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", uvBad.Summary);
        var uvBadPlan = PlanOf(uv, "uefi.undervolt-protection-unlock", "qcfix.rom", ("Mode", "Applyy"));
        Assert.False(uvBadPlan.Success);
        Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", uvBadPlan.Error ?? "");
        Assert.True(PreviewOf(uv, "uefi.undervolt-protection-unlock").IsApplicable);

        // IgpuDvmtAperture: DVMT + aperture controls.
        byte[] igpu = BuildRom(
        [
            Q(Setup, "Aperture Size", ["256MB", "512MB", "1024MB"], hidden: true),
            Q(Setup, "DVMT Pre-Allocated", ["32M", "64M", "128M"], hidden: true),
        ]);
        var igBad = PreviewOf(igpu, "uefi.igpu-dvmt-aperture", "qcfix.rom", ("Mode", "Bogus"));
        Assert.False(igBad.IsApplicable, igBad.Summary);
        Assert.Contains("invalid value 'Bogus' for parameter 'Mode'", igBad.Summary);
        Assert.False(PlanOf(igpu, "uefi.igpu-dvmt-aperture", "qcfix.rom", ("Mode", "Bogus")).Success);
        Assert.True(PreviewOf(igpu, "uefi.igpu-dvmt-aperture").IsApplicable);

        // HedtReBarUnhide: X299-shaped PCI_COMMON item + SocketMemoryConfig HEDT store.
        byte[] rebar = BuildRom(
        [
            Q(SocketMemory, "Command Timing", ["Auto", "1N", "2N"], off: 0x40),
            Q(PciCommon, "Re-Size BAR Support", ["CD/DVD Drive", "PCMCIA Device"], hidden: true, off: 0x4),
        ]);
        var rbBad = PreviewOf(rebar, "uefi.x299-w790-rebar-unhide", "qcfix.rom", ("Mode", "Bogus"));
        Assert.False(rbBad.IsApplicable, rbBad.Summary);
        Assert.Contains("invalid value 'Bogus' for parameter 'Mode'", rbBad.Summary);
        Assert.False(PlanOf(rebar, "uefi.x299-w790-rebar-unhide", "qcfix.rom", ("Mode", "Bogus")).Success);
        Assert.True(PreviewOf(rebar, "uefi.x299-w790-rebar-unhide").IsApplicable);
    }

    // ---------------------------------------------------------------- F9

    [Fact]
    public void F9_IntelDramVoltage_RejectsDdr3H61Shape_AcceptsDdr4Signal()
    {
        // DDR3 H61 (E7751) shape: numeric DRAM Voltage rails, no DDR4/DDR5 vocabulary, no 100-500-series CPUID, no FSP.
        byte[] ddr3 = BuildRom(
        [
            N(Setup, "DRAM Voltage", 0, 2500, step: 5, off: 0x325),
            N(Setup, "DRAM Voltage", 0, 2500, step: 5, off: 0x327),
        ]);
        var prev = PreviewOf(ddr3, "uefi.intel-dram-voltage-preset", "E7751IMS.1A0");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("DDR4/DDR5", prev.Summary);
        Assert.False(PlanOf(ddr3, "uefi.intel-dram-voltage-preset", "E7751IMS.1A0").Success);

        // Same DDR3 shape with Sandy Bridge microcode -> still rejected.
        byte[] ddr3Mc = BuildRom(
        [
            N(Setup, "DRAM Voltage", 0, 2500, step: 5, off: 0x325),
        ], intelSandyIvy: true);
        Assert.False(PreviewOf(ddr3Mc, "uefi.intel-dram-voltage-preset", "E7751IMS.1A0").IsApplicable);

        // DDR4 vocabulary on the same rail shape -> READY.
        byte[] ddr4 = BuildRom(
        [
            Q(Setup, "DDR4 Command Rate", ["Auto", "1N", "2N"], off: 0xE5C),
            N(Setup, "DRAM Voltage", 0, 2500, step: 5, off: 0x325),
        ]);
        var ok = PreviewOf(ddr4, "uefi.intel-dram-voltage-preset", "PRIME-Z590-A.rom");
        Assert.True(ok.IsApplicable, ok.Summary);
    }

    // ---------------------------------------------------------------- F10

    [Fact]
    public void F10_X79MeAltDisable_LabelCovers67Series()
    {
        var r = Recipe("uefi.x79-me-altdisable");
        Assert.Contains("X79", r.Name);
        Assert.Contains("6-7-series", r.Name);
        Assert.Contains("6-/7-series", r.Description);
        Assert.True(r.Name.Length <= 90);
    }

    // ---------------------------------------------------------------- F11

    [Fact]
    public void F11_EpycCtdpPpl_ReadyWithoutNpsQuestion_AndNpsMatchesLowercaseName()
    {
        // SP5 server with TDP / Package Power Limit controls but NO NUMA Nodes Per Socket question.
        byte[] noNps = WrapAmdEfs(BuildRom(
        [
            Q(AmdSetup, "TDP Control", ["Auto", "Manual"], hidden: true),
            Q(AmdSetup, "Package Power Limit Control", ["Auto", "Manual"], hidden: true),
            Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled"], hidden: true),
        ]));
        var ctdp = PreviewOf(noNps, "uefi.epyc-ctdp-ppl", "qcfix.rom", ("TdpWatts", "180"));
        Assert.True(ctdp.IsApplicable, ctdp.Summary);
        Assert.Contains("TDP Control", ctdp.Summary);
        Assert.False(PreviewOf(noNps, "uefi.epyc-nps-topology").IsApplicable);

        // Lower-case AmdSetup NPS name (H13SSL: 'NUMA nodes per socket') resolves like the title-case copy.
        byte[] lower = WrapAmdEfs(BuildRom(
        [
            Q(AmdSetup, "NUMA nodes per socket", ["NPS0", "NPS1", "NPS2", "NPS4", "Auto"], off: 0xE8),
            Q(AmdSetup, "ACPI SRAT L3 Cache As NUMA Domain", ["Disabled", "Enabled"], off: 0xEF),
            Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled"], hidden: true),
        ]));
        var nps = PreviewOf(lower, "uefi.epyc-nps-topology");
        Assert.True(nps.IsApplicable, nps.Summary);
        Assert.Contains("Found 2 EPYC NUMA topology", nps.Summary);
    }

    // ---------------------------------------------------------------- F12

    private sealed class TestTrainingRecipe : TrainingRecipeBase
    {
        public override string Id => "uefi.qcfix-test-training";
        public override string Name => "QC test training recipe";
        public override string Description => "Test-only TrainingRecipeBase subclass (not registered).";
        public override ModRecipeCategory Category => ModRecipeCategory.Performance;
        protected override Regex TargetPattern => new(@"^Qc Training Knob$", RegexOptions.Compiled);
        protected override string TargetLabel => "QC training knob";
        protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
        {
            value = q.OptimalDefault ?? 0;
            return true;
        }
    }

    private sealed class TestAm5DeepRecipe : Am5DeepBase
    {
        public override string Id => "uefi.qcfix-test-am5-deep";
        public override string Name => "QC test AM5-deep recipe";
        public override string Description => "Test-only Am5DeepBase subclass (not registered).";
        protected override Regex TargetPattern => new(@"^Qc Never Matches$", RegexOptions.Compiled);
        protected override string TargetLabel => "QC AM5 knob";
        protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
        {
            target = default;
            note = null;
            return false;
        }
        public static bool Parse(string? raw, out long v) => TrySignedParam(raw, out v);
    }

    [Fact]
    public void F12_TrainingRecipeBase_DefaultsToUnlockOnly_AndAm5DeepSignedParamDoc()
    {
        var baseRecipe = new TestTrainingRecipe();
        var mode = baseRecipe.Parameters.First(p => p.Key == "Mode");
        Assert.Equal("UnlockOnly", mode.DefaultValue);

        Assert.True(TestAm5DeepRecipe.Parse("+10", out long plus));
        Assert.Equal(10, plus);
        Assert.True(TestAm5DeepRecipe.Parse("-20", out long minus));
        Assert.Equal(-20, minus);
        Assert.True(TestAm5DeepRecipe.Parse("20", out long bare));
        Assert.Equal(20, bare);
        Assert.False(TestAm5DeepRecipe.Parse("abc", out _));

        var smu = Recipe("uefi.amd-cbs-smu-power");
        Assert.DoesNotContain("(AmdSetup+0x", smu.Description);
        Assert.Contains("question name", smu.Description);
    }
}
