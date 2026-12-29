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
/// Older-platform AMD/X79 recipe wave (research/older-platforms-amd-x79.md §4 S1-S4): the four recipes
/// registered from <see cref="RecipeRegistryOldAmd"/> — uefi.amd-aptio4-targeted-unhide (S1),
/// uefi.amd-am3-fsb-bclk (S2), uefi.amd-am3-turbo-apm (S3) and uefi.amd-fm2-igpu-uma (S4) — plus the
/// old-generation gates in <c>OldAmdGates</c>.
/// <para>
/// Every ROM is synthetic: one AMI Setup form set with named varstores (Setup ec87d643, OCMR c05fba7d,
/// SR5690ASetup 7e7092f3, ...), OneOf (option value = option index unless Values given), Numeric, String and
/// SubmenuRef (EFI_IFR_REF 0x0F) questions at the real offsets. Real-board behaviour is recorded separately in
/// the project research notes.
/// </para>
/// </summary>
public sealed class OldAmdRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Sr5 = "SR5690ASetup";
    private const string SystemAccess = "SystemAccess";
    private const string AmdSetup = "AmdSetup";
    private const string AmdSetupRpl = "AmdSetupRPL";
    private const string SocketIio = "SocketIioConfig";
    private const string PchSetup = "PchSetup";

    private static readonly string[] OldAmdIds =
    [
        "uefi.amd-aptio4-targeted-unhide",
        "uefi.amd-am3-fsb-bclk",
        "uefi.amd-am3-turbo-apm",
        "uefi.amd-fm2-igpu-uma",
    ];

    private enum QKind { OneOf, Numeric, String, Ref }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long Min, long Max, long Step,
        long Default, bool Hidden, ushort Offset, string Help, long[]? Values);

    private static TestQ Q(string vs, string name, ushort off, string[] opts, bool hidden = false, long def = 0) =>
        new(vs, name, QKind.OneOf, opts, 0, 0, 0, def, hidden, off, "", null);

    /// <summary>OneOf whose option values differ from the option index (e.g. GPUOC Level 1 = 35 ... Level 10 = 26).</summary>
    private static TestQ QV(string vs, string name, ushort off, string[] opts, long[] values, bool hidden = false, long def = 0) =>
        new(vs, name, QKind.OneOf, opts, 0, 0, 0, def, hidden, off, "", values);

    private static TestQ QN(string vs, string name, ushort off, long min, long max, long step = 1, long def = 0, bool hidden = false) =>
        new(vs, name, QKind.Numeric, [], min, max, step, def, hidden, off, "", null);

    private static TestQ QS(string vs, string name, ushort off, string help = "", bool hidden = false) =>
        new(vs, name, QKind.String, [], 0, 0, 0, 0, hidden, off, help, null);

    private static TestQ QR(string vs, string name, ushort off, bool hidden = false) =>
        new(vs, name, QKind.Ref, [], 0, 0, 0, 0, hidden, off, "", null);

    // ---------------------------------------------------------------- synetic ROM fixtures

    /// <summary>AM3+ 990FX-like model (M5A99FX offsets): S1 submenu targets + S2 BCLK/PCIe + S3 Turbo/APM.</summary>
    private static TestQ[] Am3Questions() =>
    [
        // S1 targets (6 hidden, 2 visible) + an unrelated hidden submenu that must never be touched
        QR(Setup, "RD890 Configuration", 0, hidden: true),
        QR(Setup, "SB GEC Configuration", 0, hidden: true),
        QR(Setup, "SB GPP Port Configuration", 0, hidden: true),
        QR(Setup, "SB Debug Configuration", 0, hidden: true),
        QR(Setup, "North Bridge", 0),
        QR(Setup, "South Bridge", 0),
        QR(Setup, "PCI Subsystem Settings", 0, hidden: true),
        QR(Setup, "Trusted Computing", 0, hidden: true),
        QR(Setup, "Some Unrelated Menu", 0, hidden: true),

        // S2: Ai Overclock Tuner twice at one offset (different QIDs), CPU Bus Frequency + PCIE Frequency in OCMR,
        // and a decoy "PCIE Frequency" in the Setup varstore (Crosshair V "Go Button File" copy) that must be ignored
        Q(Ocmr, "Ai Overclock Tuner", 0x00, ["Auto", "Manual", "D.O.C.P.", "A.M.P."], hidden: true),
        Q(Ocmr, "Ai Overclock Tuner", 0x00, ["Auto", "Manual", "D.O.C.P."], hidden: true),
        QS(Ocmr, "CPU Bus Frequency", 0x58, "Valid input value:\r\n100.0Mhz - 600.0Mhz", hidden: true),
        QS(Ocmr, "PCIE Frequency", 0x84, "Valid input value:\r\n100 - 150", hidden: true),
        QS(Setup, "PCIE Frequency", 631, "Valid input value:\r\n100 - 150"),

        // S3: Turbo CORE x2 (primary + shadow), Turbo CORE Ratio String, APM Master Mode, Core C6 / CnQ (x2) / C1E
        Q(Ocmr, "AMD Turbo CORE technology", 0xBC, ["Auto", "Disabled", "Enabled"], hidden: true),
        Q(Ocmr, "AMD Turbo CORE technology", 0xBB, ["Auto", "Disabled", "Enabled"], hidden: true),
        QS(Ocmr, "Turbo CORE Ratio", 0x2E, "AMD Turbo CORE Ratio selection", hidden: true),
        Q(Setup, "Apm Master Mode", 0x3F, ["Auto", "Disabled", "Enabled"], hidden: true),
        Q(Setup, "Core C6 State", 0x3C, ["Disabled", "Enabled"], def: 1),
        Q(Setup, "Cool'n'Quiet", 0x37, ["Disabled", "Enabled"], def: 1),
        Q(Setup, "Cool'n'Quiet", 0x39, ["Disabled by CPU", "Always Enabled", "Always Disabled"]),
        Q(Setup, "C1E", 0x3B, ["Disabled", "Enabled"], def: 1),

        // S4 negative marker (AM3+ has HT controls; FM2+/AM1 do not)
        QS(Ocmr, "NB HT Voltage", 0x198, "Min = 1.200000V Max = 1.400000V"),

        // SR5690ASetup varstore (990FX northbridge) makes the AM3+ gate positive
        Q(Sr5, "Core configuration", 0xA5, ["Auto", "2x8", "1x16"]),
    ];

    /// <summary>FM2+ A88X-like model: UMA x3 copies at one offset, Integrated Graphics x2, GPU Boost / Engine / VDDNB / APU.</summary>
    private static TestQ[] Fm2Questions() =>
    [
        // S1 FM2+ targets; NB Configuration exists hidden (under Advanced) and visible (under North Bridge)
        QR(Setup, "NB Configuration", 0, hidden: true),
        QR(Setup, "NB Configuration", 0),
        QR(Setup, "GFX Configuration", 0, hidden: true),
        QR(Setup, "North Bridge", 0, hidden: true),
        QR(Setup, "South Bridge", 0, hidden: true),
        QR(Ocmr, "TDP Configuration", 0, hidden: true),
        QR(Setup, "PCI Subsystem Settings", 0, hidden: true),

        // UMA Frame Buffer Size x3 at Setup+0x4C (primary visible, 8 options; shadows suppressed with fewer options).
        // Values are the real ASUS ones: Auto=0, 32M=1, 64M=2, 128M=4, 256M=8, 512M=16, 1G=32, 2G=64.
        QV(Setup, "UMA Frame Buffer Size", 0x4C, ["Auto", "32M", "64M", "128M", "256M", "512M", "1G", "2G"], [0, 1, 2, 4, 8, 16, 32, 64]),
        QV(Setup, "UMA Frame Buffer Size", 0x4C, ["Auto ", "64M", "128M", "256M", "512M", "768M", "1G", "2G"], [0, 2, 4, 8, 16, 24, 32, 64], hidden: true),
        QV(Setup, "UMA Frame Buffer Size", 0x4C, ["Auto ", "64M", "128M", "256M", "512M"], [0, 2, 4, 8, 16], hidden: true),

        // Integrated Graphics x2 at Setup+0x4B (FM2+ has Auto=0/Force=2, no Disabled)
        QV(Setup, "Integrated Graphics", 0x4B, ["Auto", "Force"], [0, 2]),
        QV(Setup, "Integrated Graphics", 0x4B, ["Auto ", "Force"], [0, 2], hidden: true),

        // Hidden OCMR iGPU controls
        Q(Ocmr, "GPU Boost", 0x92, ["Auto", "Turbo Mode", "Extreme Mode", "Manual Mode"], hidden: true),
        QV(Ocmr, "GPU Engine Frequency", 0x93,
            ["Auto", "GPUOC Level 1", "GPUOC Level 2", "GPUOC Level 3", "GPUOC Level 4", "GPUOC Level 5",
             "GPUOC Level 6", "GPUOC Level 7", "GPUOC Level 8", "GPUOC Level 9", "GPUOC Level 10"],
            [0, 35, 34, 33, 32, 31, 30, 29, 28, 27, 26], hidden: true),
        QV(Ocmr, "GPU Engine Frequency", 0x94,
            ["Auto", "GPUOC Level 1", "GPUOC Level 2", "GPUOC Level 3", "GPUOC Level 4", "GPUOC Level 5",
             "GPUOC Level 6", "GPUOC Level 7", "GPUOC Level 8", "GPUOC Level 9", "GPUOC Level 10"],
            [0, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36], hidden: true),
        QS(Ocmr, "VDDNB Voltage", 0xEF, "VDDNB Voltage offset Mode\r\nMin = -0.3V\r\nMax = +0.5V\r\nIncrement = 0.00625V", hidden: true),
        QN(Ocmr, "APU Frequency", 0x02, 90, 300, def: 100, hidden: true),
    ];

    /// <summary>AM1-like model: UMA has NO Auto option (32M..2G), Integrated Graphics adds Disabled, VDDNB at OCMR+0xC3.</summary>
    private static TestQ[] Am1Questions() =>
    [
        // AM1 primary UMA copy has NO Auto option (32M..2G), default 8 = 256M (research §2.3).
        QV(Setup, "UMA Frame Buffer Size", 0x54, ["32M", "64M", "128M", "256M", "512M", "1G", "2G"], [1, 2, 4, 8, 16, 32, 64], def: 8),
        QV(Setup, "UMA Frame Buffer Size", 0x54, ["Auto ", "64M", "128M", "256M"], [0, 2, 4, 8], hidden: true),
        QV(Setup, "Integrated Graphics", 0x53, ["Auto", "Disabled", "Force"], [0, 1, 2]),
        Q(Ocmr, "GPU Boost", 0x92, ["Auto", "Turbo Mode", "Extreme Mode", "Manual Mode"], hidden: true),
        QS(Ocmr, "VDDNB Voltage", 0xC3, "Min = -0.3V", hidden: true),
        QN(Ocmr, "APU Frequency", 0x02, 90, 300, def: 100, hidden: true),
    ];

    /// <summary>X79-like model: IOU2 - PCIe Port (old-style IIO name) + the X79 submenu targets.</summary>
    private static TestQ[] X79Questions() =>
    [
        QR(Setup, "System Agent Configuration", 0, hidden: true),
        QR(Setup, "System Agent Configuration", 0),
        QR(Setup, "PCI Subsystem Settings", 0, hidden: true),
        QR(Setup, "Trusted Computing", 0, hidden: true),
        QR(Setup, "ME Subsystem", 0, hidden: true),
        QR(Setup, "PCI Express Ports Configuration", 0, hidden: true),
        Q(Setup, "IOU2 - PCIe Port", 0x9A, ["x4x4x4x4", "x4x4x8", "x8x4x4", "x8x8", "x16"], def: 4),
        Q(Setup, "Hyper-Threading", 0x3F, ["Disabled", "Enabled"], def: 1),
    ];

    private static byte[] Am3Rom(TestQ[]? extra = null, string? rawMarker = null, ushort qidBase = 0x10) =>
        BuildRom([.. Am3Questions(), .. (extra ?? [])], rawMarker, qidBase);

    private static byte[] Fm2Rom() => BuildRom(Fm2Questions());

    private static byte[] Am1Rom() => BuildRom(Am1Questions());

    private static byte[] X79Rom() => BuildRom(X79Questions());

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "oldamd.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "oldamd_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> FindAll(UefiFirmwareImage img, string name, string? varStore = null) =>
        img.Setup!.AllQuestions.Where(x =>
            x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase))).ToList();

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = FindAll(img, name, varStore).FirstOrDefault();
        Assert.True(q != null, $"question '{name}' ({varStore ?? "any varstore"}) not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}+0x{x.VarRef?.ByteOffset:X}")));
        return q!;
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = Find(img, name, varStore);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);

    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- synthetic ROM builder

    private static readonly Dictionary<string, Guid> StoreGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        [Setup] = new("ec87d643-eba4-4bb5-a1e5-3f3e36b20da9"),
        [Ocmr] = new("c05fba7d-7a92-49e0-bcee-233b14dca803"),
        ["VARSTORE_OCMR_TIMING_SETTINGS_NAME"] = new("93c483a1-d3fa-4e92-b437-733b2a346e23"),
        [Sr5] = new("7e7092f3-0103-4948-a14c-9c2526ce773b"),
        [SystemAccess] = new("e770bb69-bcb4-4d04-9e97-23ff9456feac"),
        [AmdSetup] = new("3a997502-647a-4c82-998e-52ef9486a247"),
        ["AOD_SETUP"] = new("5ed15dc0-edef-4161-9151-6014c4cc630c"),
        ["AMD_PBS_SETUP"] = new("a339d746-f678-49b3-9fc7-54ce0f9df226"),
        [SocketIio] = new("dd84017e-7f52-48f9-b16e-50ed9e0dbe27"),
        [PchSetup] = new("4570b7f1-ade8-4943-8dc3-406472842384"),
    };

    private static Guid GuidFor(string store) =>
        StoreGuids.TryGetValue(store, out var g) ? g : new Guid("11111111-2222-3333-4444-555555555555");

    private static byte[] BuildRom(TestQ[] questions, string? rawMarker = null, ushort qidBase = 0x10)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Old AMD Setup", "Advanced" };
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
        static byte[] QuestionHeader(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>();
            U16(d, ps); U16(d, hs); U16(d, qid); U16(d, vsid); U16(d, off);
            d.Add(0); // question flags
            return d.ToArray();
        }
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(QuestionHeader(ps, hs, qid, vsid, off));
            // ParseQuestion7 reads 5x u16 + QFlags + Flags; ParseCondGroup then reads 3 one-byte values.
            d.Add(0); d.Add(0); d.Add(0); d.Add(0);
            return d.ToArray();
        }
        static byte[] NumericQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4
                     : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
            var d = new List<byte>(QuestionHeader(ps, hs, qid, vsid, off));
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2)); // numeric size -> width of Min/Max/Step
            void N(long v, int n) { for (int k = 0; k < n; k++) d.Add((byte)(v >> (8 * k))); }
            N(min, size); N(max, size); N(step, size);
            return d.ToArray();
        }
        // EFI_IFR_STRING (0x1C): prompt/help/qid/vsid/varinfo, QFlags, MinSize, MaxSize, Flags
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(QuestionHeader(ps, hs, qid, vsid, off));
            d.Add(0); d.Add(32); d.Add(0); // min size, max size, flags
            return d.ToArray();
        }
        // EFI_IFR_REF (0x0F): prompt/help/qid/vsid/varinfo, QFlags, FormId
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, ushort refFid)
        {
            var d = new List<byte>(QuestionHeader(ps, hs, qid, vsid, off));
            U16(d, refFid);
            return d.ToArray();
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
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(qidBase + i), off = q.Offset;
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }

            switch (q.Kind)
            {
                case QKind.Numeric:
                {
                    int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                             : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                    Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                    Emit(0x5B, false, DefaultOp(0x0000, q.Default, size));
                    Emit(0x5B, false, DefaultOp(0x0001, q.Default, size));
                    Emit(0x29, false);
                    break;
                }
                case QKind.String:
                {
                    // IFR String fields carry no numeric default record (the ASUS OCMR case).
                    Emit(0x1C, true, StringQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off));
                    Emit(0x29, false);
                    break;
                }
                case QKind.Ref:
                {
                    Emit(0x0F, false, RefQ((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off, 0x9000));
                    break;
                }
                default:
                {
                    Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), qid, VsId(q.VarStore), off));
                    long maxVal = 0;
                    for (int j = 0; j < m.OptIdx.Length; j++)
                        maxVal = Math.Max(maxVal, q.Values?[j] ?? j);
                    bool wide = maxVal > 0xFF;
                    for (int j = 0; j < m.OptIdx.Length; j++)
                    {
                        long v = q.Values?[j] ?? j;
                        bool isDef = v == q.Default;
                        byte flags = (byte)(isDef ? 0x30 : 0x00);
                        var od = new List<byte> { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags };
                        od.Add((byte)(wide ? 0x01 : 0x00));
                        od.Add((byte)v);
                        if (wide) od.Add((byte)(v >> 8));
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

        int fvLen = 0x6000;
        byte[] fv = new byte[fvLen + (rawMarker != null ? rawMarker.Length : 0)];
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
        if (rawMarker != null) Encoding.ASCII.GetBytes(rawMarker).CopyTo(fv, fvLen);
        return fv;
    }

    // ---------------------------------------------------------------- registration

    [Fact]
    public void OldAmdRecipes_AreRegisteredWithUniqueIds_AndUnlockOnlyDefault()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in OldAmdIds)
        {
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var r = recipes.First(x => x.Id == id);
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            Assert.True(r.Name.Length <= 90, $"{id} Name is {r.Name.Length} chars (>90)");
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
            Assert.Equal(1, r.SupportedFamilies.Count, $"{id} must only declare the AMI Aptio family (old Aptio IV wave)");
        }

        Assert.Equal(ModRecipeCategory.Unlock, Recipe("uefi.amd-aptio4-targeted-unhide").Category);
        Assert.Equal(ModRecipeCategory.Performance, Recipe("uefi.amd-am3-fsb-bclk").Category);
        Assert.Equal(ModRecipeCategory.Performance, Recipe("uefi.amd-am3-turbo-apm").Category);
        Assert.Equal(ModRecipeCategory.HardwareSupport, Recipe("uefi.amd-fm2-igpu-uma").Category);
    }

    // ---------------------------------------------------------------- gate positives

    [Fact]
    public void OldAmdGates_Am3Board_FiresS1S2S3_NotS4()
    {
        byte[] rom = Am3Rom();

        var s1 = PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide");
        Assert.True(s1.IsApplicable, s1.Summary);
        Assert.Contains("Found 8 targeted Aptio IV chipset submenu(s) (6 hidden/locked; Mode=UnlockOnly).", s1.Summary);
        Assert.Equal(SecuritySeverity.Warning, s1.RiskLevel);

        var s2 = PreviewOf(rom, "uefi.amd-am3-fsb-bclk");
        Assert.True(s2.IsApplicable, s2.Summary);
        Assert.Contains("Found 3 AM3+ reference-clock/PCIe control(s) (3 hidden/locked; Mode=UnlockOnly).", s2.Summary);
        Assert.Equal(SecuritySeverity.Danger, s2.RiskLevel);
        // The Setup-varstore "PCIE Frequency" decoy (Crosshair V Go Button File) is never matched.
        Assert.DoesNotContain("PCIE Frequency' [String] at Setup+0x277", Steps(s2));
        Assert.Contains("PCIE Frequency", Steps(s2));
        Assert.Contains("VARSTORE_OCMR_SETTINGS_NAME+0x84", Steps(s2));

        var s3 = PreviewOf(rom, "uefi.amd-am3-turbo-apm");
        Assert.True(s3.IsApplicable, s3.Summary);
        Assert.Contains("Found 8 AM3+ Turbo CORE / APM control(s) (4 hidden/locked; Mode=UnlockOnly).", s3.Summary);
        Assert.Equal(SecuritySeverity.Info, s3.RiskLevel);
        Assert.Contains("AMD Turbo CORE technology", Steps(s3));
        Assert.Contains("VARSTORE_OCMR_SETTINGS_NAME+0xBC", Steps(s3));
        Assert.Contains("VARSTORE_OCMR_SETTINGS_NAME+0xBB", Steps(s3));
        Assert.Contains("Apm Master Mode", Steps(s3));

        var s4 = PreviewOf(rom, "uefi.amd-fm2-igpu-uma");
        Assert.False(s4.IsApplicable, s4.Summary);
        Assert.Contains("Not an FM2+/AM1", s4.Summary);
    }

    [Fact]
    public void OldAmdGates_Fm2Board_FiresS1S4_NotS2S3()
    {
        byte[] rom = Fm2Rom();

        var s1 = PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide");
        Assert.True(s1.IsApplicable, s1.Summary);
        Assert.Contains("Found 6 targeted Aptio IV chipset submenu(s) (6 hidden/locked; Mode=UnlockOnly).", s1.Summary);

        var s4 = PreviewOf(rom, "uefi.amd-fm2-igpu-uma");
        Assert.True(s4.IsApplicable, s4.Summary);
        Assert.Contains("Found 7 FM2+/AM1 iGPU UMA/GPU control(s) (5 hidden/locked; Mode=UnlockOnly).", s4.Summary);
        Assert.Equal(SecuritySeverity.Warning, s4.RiskLevel);

        foreach (string id in new[] { "uefi.amd-am3-fsb-bclk", "uefi.amd-am3-turbo-apm" })
        {
            var prev = PreviewOf(rom, id);
            Assert.False(prev.IsApplicable, $"{id} must reject an FM2+ image: {prev.Summary}");
            Assert.Contains("Not an AM3+", prev.Summary);
        }
    }

    [Fact]
    public void OldAmdGates_X79Board_FiresOnlyS1()
    {
        byte[] rom = X79Rom();
        var s1 = PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide");
        Assert.True(s1.IsApplicable, s1.Summary);
        Assert.Contains("Found 5 targeted Aptio IV chipset submenu(s) (5 hidden/locked; Mode=UnlockOnly).", s1.Summary);

        foreach (string id in new[] { "uefi.amd-am3-fsb-bclk", "uefi.amd-am3-turbo-apm", "uefi.amd-fm2-igpu-uma" })
        {
            var prev = PreviewOf(rom, id);
            Assert.False(prev.IsApplicable, $"{id} must reject an X79 image: {prev.Summary}");
        }
    }

    [Fact]
    public void OldAmdGates_MsiFm2ShareMemorySpelling_FiresS4()
    {
        // MSI A88X-G41 calls the UMA selector "Integrated Graphics Share Memory" (only Setup varstore + NB).
        byte[] rom = BuildRom(
        [
            QV(Setup, "Integrated Graphics Share Memory", 0x53, ["Auto", "32M", "64M", "128M", "256M", "512M", "1G", "2G"], [0, 1, 2, 4, 8, 16, 32, 64]),
            QV(Setup, "Integrated Graphics Share Memory", 0x53, ["Auto", "32M", "64M", "128M", "256M"], [0, 1, 2, 4, 8], hidden: true),
            Q(Setup, "AMD Turbo Core Technology", 0xD3, ["Auto", "Disabled", "Enabled"]),
        ]);
        var s4 = PreviewOf(rom, "uefi.amd-fm2-igpu-uma");
        Assert.True(s4.IsApplicable, s4.Summary);
        Assert.Contains("Found 1 FM2+/AM1 iGPU UMA/GPU control(s)", s4.Summary);
        Assert.Contains("Integrated Graphics Share Memory", Steps(s4));
        Assert.Equal(0, PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide").IsApplicable ? 1 : 0);
    }

    [Fact]
    public void OldAmdGates_OldAgesaMarkerAlone_IsEnoughForAm3AndS1()
    {
        // Same AM3+ model WITHOUT the SR5690ASetup varstore; the plain-ASCII "AGESA OrochiPIV1.5.0.2" identity
        // string in the image (research §1.3) is the only old-generation proof.
        var qs = Am3Questions().Where(q => q.VarStore != Sr5).ToArray();
        byte[] rom = BuildRom(qs, rawMarker: "AGESA OrochiPIV1.5.0.2");
        Assert.True(PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide").IsApplicable);
        Assert.True(PreviewOf(rom, "uefi.amd-am3-fsb-bclk").IsApplicable);
        Assert.True(PreviewOf(rom, "uefi.amd-am3-turbo-apm").IsApplicable);
        Assert.False(PreviewOf(rom, "uefi.amd-fm2-igpu-uma").IsApplicable);
    }

    // ---------------------------------------------------------------- gate negatives

    [Fact]
    public void OldAmdGates_AmdCbsEraBoards_AreRejectedByAllFour()
    {
        // AM4-shaped: Setup + AmdSetup (3a997502) / AOD_SETUP / AMD_PBS_SETUP varstores and the AM4 "UMA Frame
        // buffer Size" spelling in AmdSetup; also carries every target name as a trap.
        byte[] am4 = BuildRom(
        [
            Q(AmdSetup, "UMA Frame buffer Size", 0x20, ["Auto", "32M", "64M", "256M", "512M", "1G", "2G"]),
            Q(Setup, "UMA Frame Buffer Size", 0x4C, ["Auto", "32M", "64M", "256M"]),
            Q(Ocmr, "CPU Bus Frequency", 0x58, ["Auto", "Manual"], hidden: true),
            QS(Ocmr, "PCI Bus Frequency", 0x59, "100 - 600"),
            Q(Ocmr, "AMD Turbo CORE technology", 0xBC, ["Auto", "Disabled", "Enabled"], hidden: true),
            QR(Setup, "RD890 Configuration", 0, hidden: true),
            Q("AOD_SETUP", "Precision Boost Overdrive", 0x10, ["Auto", "Disabled", "Enabled"]),
            Q("AMD_PBS_SETUP", "PBO Limits", 0x11, ["Auto", "Manual"]),
        ]);
        // AM5-shaped: AmdSetupRPL varstore name + a DDR5 marker question.
        byte[] am5 = BuildRom(
        [
            Q(AmdSetupRpl, "UMA Frame buffer Size", 0x20, ["Auto", "32M", "64M", "256M"]),
            Q(Ocmr, "CPU Bus Frequency", 0x58, ["Auto", "Manual"], hidden: true),
            Q(AmdSetupRpl, "Memory Context Restore", 0x30, ["Auto", "Enabled", "Disabled"]),
            QR(Setup, "NB Configuration", 0, hidden: true),
        ]);

        foreach (byte[] rom in new[] { am4, am5 })
        {
            foreach (string id in OldAmdIds)
            {
                var prev = PreviewOf(rom, id);
                Assert.False(prev.IsApplicable, $"{id} must reject an AMD CBS/PBS/AOD-era image: {prev.Summary}");
                Assert.Equal(0, prev.RuntimeCommands.Count);
                var plan = PlanOf(Fresh(rom), id);
                Assert.False(plan.Success, $"{id} must not build a plan on an AMD CBS-era image");
            }
        }
    }

    [Fact]
    public void OldAmdGates_ModernIntelAndNeutralBoards_AreRejectedByAllFour()
    {
        // X299/Z890-shaped: Setup + SocketIioConfig + PchSetup varstores, but also every old target name as a trap.
        byte[] intel = BuildRom(
        [
            Q(Ocmr, "CPU Bus Frequency", 0x58, ["Auto", "Manual"], hidden: true),
            Q(Ocmr, "AMD Turbo CORE technology", 0xBC, ["Auto", "Disabled", "Enabled"], hidden: true),
            QS(Ocmr, "Turbo CORE Ratio", 0x2E),
            Q(Setup, "IOU1 - PCIe Port", 0x89, ["x4x4", "x8"]),
            Q(Setup, "UMA Frame Buffer Size", 0x4C, ["Auto", "32M", "64M", "256M"]),
            QR(Setup, "RD890 Configuration", 0, hidden: true),
            QR(Setup, "System Agent Configuration", 0, hidden: true),
            Q(SocketIio, "IOU2 (IIO PCIe Br3)", 52, ["x4x4x4x4", "x16"]),
            Q(PchSetup, "PCH Configuration", 0x10, ["Auto", "Enabled"]),
        ]);
        // Neutral: only the Setup varstore + a generic knob; no old-generation marker at all.
        byte[] neutral = BuildRom(
        [
            Q(Setup, "Fast Boot", 0x10, ["Disabled", "Enabled"]),
            Q(Ocmr, "CPU Bus Frequency", 0x58, ["Auto", "Manual"], hidden: true),
        ]);

        foreach (byte[] rom in new[] { intel, neutral })
        {
            foreach (string id in OldAmdIds)
            {
                var prev = PreviewOf(rom, id);
                Assert.False(prev.IsApplicable, $"{id} must reject this image: {prev.Summary}");
                Assert.Equal(0, prev.RuntimeCommands.Count);
            }
        }
    }

    [Fact]
    public void OldAmdGates_SystemAccessVisibilityGate_RejectsS1Only()
    {
        // EPYC/Supermicro/AM5 SystemAccess gate: unnamed Numeric at SystemAccess+0x0000. Old boards only carry
        // unnamed CheckBoxes there, so the S1 gate must reject a board that has the real gate byte.
        byte[] rom = Am3Rom(
        [
            QN(SystemAccess, "", 0x00, 0, 1, def: 1),
        ]);
        var s1 = PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide");
        Assert.False(s1.IsApplicable, s1.Summary);
        Assert.Contains("SystemAccess", s1.Summary);

        // ...while an unnamed CheckBox at SystemAccess+0 (the old MSI M-Flash shape) is not the gate.
        byte[] oldMsi = BuildRom(
        [
            .. Am3Questions(),
            Q(SystemAccess, "", 0x00, ["Disabled", "Enabled"]),
        ]);
        Assert.True(PreviewOf(oldMsi, "uefi.amd-aptio4-targeted-unhide").IsApplicable);
    }

    // ---------------------------------------------------------------- S1 targeted unhide

    [Fact]
    public void S1_UnhidesOnlyTargetedSubmenus_AndPrefersTheHiddenCopy()
    {
        byte[] rom = Am3Rom();
        var prev = PreviewOf(rom, "uefi.amd-aptio4-targeted-unhide");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Unhide submenu 'RD890 Configuration'", Steps(prev));
        Assert.Contains("Unhide submenu 'SB GEC Configuration'", Steps(prev));
        Assert.DoesNotContain("Some Unrelated Menu", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.amd-aptio4-targeted-unhide");
        foreach (string name in new[] { "RD890 Configuration", "SB GEC Configuration", "SB GPP Port Configuration", "SB Debug Configuration", "PCI Subsystem Settings", "Trusted Computing" })
        {
            var q = Find(after, name);
            Assert.Equal(SetupVisibility.Normal, q.Visibility, $"{name} must be Normal after S1 apply");
        }
        // Non-targeted suppressed items stay suppressed.
        Assert.True(Find(after, "Some Unrelated Menu").Visibility.HasFlag(SetupVisibility.Suppressed), "unrelated submenu must stay Suppressed");
        Assert.True(Find(after, "AMD Turbo CORE technology").Visibility.HasFlag(SetupVisibility.Suppressed), "S1 must not touch value questions");
        // Already-visible targets stay visible (no dupes).
        Assert.Equal(SetupVisibility.Normal, Find(after, "North Bridge").Visibility);

        // FM2+: the hidden NB Configuration copy is chosen over the visible one.
        var fm2 = ApplyAndReload(Fm2Rom(), "uefi.amd-aptio4-targeted-unhide");
        var nbConfigs = FindAll(fm2, "NB Configuration");
        Assert.Equal(2, nbConfigs.Count);
        Assert.True(nbConfigs.All(q => q.Visibility == SetupVisibility.Normal), "both NB Configuration refs must be Normal after S1");
        Assert.Equal(SetupVisibility.Normal, Find(fm2, "GFX Configuration").Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(fm2, "TDP Configuration").Visibility);

        // X79: System Agent Configuration (2 copies) + ME Subsystem etc.
        var x79 = ApplyAndReload(X79Rom(), "uefi.amd-aptio4-targeted-unhide");
        Assert.True(FindAll(x79, "System Agent Configuration").All(q => q.Visibility == SetupVisibility.Normal));
        Assert.Equal(SetupVisibility.Normal, Find(x79, "ME Subsystem").Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(x79, "PCI Express Ports Configuration").Visibility);
    }

    // ---------------------------------------------------------------- S2 BCLK / PCIe

    [Fact]
    public void S2_ResolvesBclkPcieStrings_ByOffset_WithAsciiRuntimeWrite()
    {
        byte[] rom = Am3Rom();
        var prev = PreviewOf(rom, "uefi.amd-am3-fsb-bclk", ("Bclk", "105"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        // Acceptance wording: Access=User, Vis=Normal + String write "105" at OCMR+0x58.
        Assert.Contains("String write \"105\" at VARSTORE_OCMR_SETTINGS_NAME+0x58", steps);
        Assert.Contains("Unlock semantics", steps);
        Assert.Contains("Access=User", steps);
        Assert.Contains("Vis=Normal", steps);
        // 0x31 0x30 0x35 little-endian -> value 0x353031, size 0x3.
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x58 0x3 0x353031", Cmds(prev));
        // Ai Overclock Tuner resolved by option TEXT to Manual (index 1), deduped to one copy.
        Assert.Contains("Manual", steps);
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x0", Cmds(prev));
        Assert.DoesNotContain("PCIE Frequency' [String] at Setup", steps); // Setup decoy ignored

        // PCIE Frequency value write ("100" -> 0x30 0x30 0x31 -> 0x303031).
        var pcie = PreviewOf(rom, "uefi.amd-am3-fsb-bclk", ("Pcie", "100"));
        Assert.Contains("String write \"100\" at VARSTORE_OCMR_SETTINGS_NAME+0x84", Steps(pcie));
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x84 0x3 0x303031", Cmds(pcie));

        // Range + non-numeric validation from the help text (100.0-600.0 / 100-150).
        var high = PreviewOf(rom, "uefi.amd-am3-fsb-bclk", ("Bclk", "700"));
        Assert.Contains("outside the help range 100-600 MHz", Steps(high));
        Assert.DoesNotContain("0x58 0x3", Cmds(high));
        Assert.Contains("is not a number", Steps(PreviewOf(rom, "uefi.amd-am3-fsb-bclk", ("Bclk", "abc"))));
        Assert.Contains("outside the help range 100-150 MHz", Steps(PreviewOf(rom, "uefi.amd-am3-fsb-bclk", ("Pcie", "200"))));
    }

    [Fact]
    public void S2_ApplySetsTunerManual_UnlocksStrings_AndIsQidIndependent()
    {
        byte[] rom = Am3Rom();
        var after = ApplyAndReload(rom, "uefi.amd-am3-fsb-bclk", ("Mode", "Apply"), ("Bclk", "105"), ("Pcie", "100"));
        Assert.Equal(1, Def(after, "Ai Overclock Tuner", Ocmr)); // Manual by option text
        var bclk = Find(after, "CPU Bus Frequency", Ocmr);
        Assert.Equal(SetupVisibility.Normal, bclk.Visibility);
        Assert.Equal(0x58, bclk.VarRef!.ByteOffset);
        Assert.Equal(SetupVisibility.Normal, Find(after, "PCIE Frequency", Ocmr).Visibility);
        // Setup-varstore decoy stays untouched.
        var decoy = Find(after, "PCIE Frequency", Setup);
        Assert.Equal(0, decoy.OptimalDefault ?? 0);

        // Default Mode=UnlockOnly leaves every ROM default unchanged.
        var unlockOnly = ApplyAndReload(rom, "uefi.amd-am3-fsb-bclk");
        Assert.Equal(0, Def(unlockOnly, "Ai Overclock Tuner", Ocmr));
        Assert.Equal(SetupVisibility.Normal, Find(unlockOnly, "CPU Bus Frequency", Ocmr).Visibility);

        // QID independence: the same board with all QIDs shifted still resolves by (store, offset) + name.
        byte[] shifted = Am3Rom(qidBase: 0x300);
        Assert.Contains("Found 3 AM3+ reference-clock/PCIe control(s)", ((IParameterizedModRecipe)Recipe("uefi.amd-am3-fsb-bclk")).Preview(Fresh(shifted)).Summary);
        var shiftedAfter = ApplyAndReload(shifted, "uefi.amd-am3-fsb-bclk", ("Mode", "Apply"));
        Assert.Equal(1, Def(shiftedAfter, "Ai Overclock Tuner", Ocmr));
        Assert.Equal(SetupVisibility.Normal, Find(shiftedAfter, "CPU Bus Frequency", Ocmr).Visibility);
    }

    // ---------------------------------------------------------------- S3 Turbo CORE / APM

    [Fact]
    public void S3_ApplyWritesBothTurboCopiesEnabled_KeepsApmAuto_AndHonoursPresets()
    {
        byte[] rom = Am3Rom();
        var prev = PreviewOf(rom, "uefi.amd-am3-turbo-apm", ("Mode", "Apply"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Set 'AMD Turbo CORE technology' Optimal & Failsafe default -> 2 (Enabled)", Steps(prev));
        Assert.Contains("Set 'Apm Master Mode' Optimal & Failsafe default -> 0 (Auto)", Steps(prev));
        Assert.DoesNotContain("Set 'Core C6 State'", Steps(prev)); // PowerSaving=Keep leaves them alone

        var after = ApplyAndReload(rom, "uefi.amd-am3-turbo-apm", ("Mode", "Apply"));
        var turbo = FindAll(after, "AMD Turbo CORE technology", Ocmr);
        Assert.Equal(2, turbo.Count);
        Assert.True(turbo.All(q => q.OptimalDefault == 2), "both OCMR copies (0xBC + shadow 0xBB) must read Enabled=2");
        Assert.True(turbo.All(q => q.Visibility == SetupVisibility.Normal));
        Assert.True(turbo.Any(q => q.VarRef!.ByteOffset == 0xBC), "primary Turbo CORE copy at OCMR+0xBC missing");
        Assert.True(turbo.Any(q => q.VarRef!.ByteOffset == 0xBB), "shadow Turbo CORE copy at OCMR+0xBB missing");
        Assert.Equal(0, Def(after, "Apm Master Mode", Setup)); // Auto kept by default
        Assert.Equal(SetupVisibility.Normal, Find(after, "Apm Master Mode", Setup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Turbo CORE Ratio", Ocmr).Visibility);
        // Already-visible power knobs untouched for PowerSaving=Keep.
        Assert.Equal(1, Def(after, "Core C6 State", Setup));
        Assert.Equal(1, Def(after, "Cool'n'Quiet", Setup));
        Assert.Equal(1, Def(after, "C1E", Setup));

        // Presets: Turbo=Disabled, Apm=Disabled, PowerSaving=Disabled.
        var preset = ApplyAndReload(rom, "uefi.amd-am3-turbo-apm", ("Mode", "Apply"),
            ("Turbo", "Disabled"), ("Apm", "Disabled"), ("PowerSaving", "Disabled"));
        Assert.True(FindAll(preset, "AMD Turbo CORE technology", Ocmr).All(q => q.OptimalDefault == 1));
        Assert.Equal(1, Def(preset, "Apm Master Mode", Setup));
        Assert.Equal(0, Def(preset, "Core C6 State", Setup));
        Assert.Equal(0, Def(preset, "C1E", Setup));
        foreach (var cnq in FindAll(preset, "Cool'n'Quiet", Setup))
            Assert.Equal(0, cnq.OptimalDefault ?? -1);

        // TurboRatio is a String field: ASCII runtime write only, no default rewrite.
        var ratio = PreviewOf(rom, "uefi.amd-am3-turbo-apm", ("TurboRatio", "42"));
        Assert.Contains("String write \"42\" at VARSTORE_OCMR_SETTINGS_NAME+0x2E", Steps(ratio));
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x2E 0x2 0x3234", Cmds(ratio));
        Assert.Contains("not an integer 1-255", Steps(PreviewOf(rom, "uefi.amd-am3-turbo-apm", ("TurboRatio", "999"))));

        // Default Mode=UnlockOnly: nothing rewritten.
        var unlockOnly = ApplyAndReload(rom, "uefi.amd-am3-turbo-apm");
        Assert.True(FindAll(unlockOnly, "AMD Turbo CORE technology", Ocmr).All(q => q.OptimalDefault == 0));
        Assert.Equal(SetupVisibility.Normal, Find(unlockOnly, "AMD Turbo CORE technology", Ocmr).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(unlockOnly, "Apm Master Mode", Setup).Visibility);
    }

    // ---------------------------------------------------------------- S4 FM2+ / AM1 UMA

    [Fact]
    public void S4_ResolvesUmaByLabel_SetsGpuPresets_LeavesShadowCopyAndStringsAlone()
    {
        byte[] rom = Fm2Rom();
        var prev = PreviewOf(rom, "uefi.amd-fm2-igpu-uma", ("Mode", "Apply"), ("Uma", "256M"), ("GpuBoost", "Turbo"), ("GpuLevel", "Level5"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set 'UMA Frame Buffer Size' Optimal & Failsafe default -> 8 (256M)", steps);
        Assert.Contains("Set 'GPU Boost' Optimal & Failsafe default -> 1 (Turbo Mode)", steps);
        // GPUOC Level 5 = value 31 on the primary OCMR+0x93 copy (values are not option indices).
        Assert.Contains("Set 'GPU Engine Frequency' Optimal & Failsafe default -> 31 (GPUOC Level 5)", steps);
        Assert.Contains("shadow 'GPU Engine Frequency' copy (VARSTORE_OCMR_SETTINGS_NAME+0x94", steps);
        Assert.Contains("APU Frequency", steps);

        var after = ApplyAndReload(rom, "uefi.amd-fm2-igpu-uma",
            ("Mode", "Apply"), ("Uma", "256M"), ("GpuBoost", "Turbo"), ("GpuLevel", "Level5"), ("IntegratedGraphics", "Force"));
        var umas = FindAll(after, "UMA Frame Buffer Size", Setup);
        Assert.Equal(3, umas.Count);
        var primaryUma = umas.First(q => q.Options.Count == 8);
        Assert.Equal(8, primaryUma.OptimalDefault); // 256M
        Assert.True(umas.Where(q => q.Options.Count < 8).All(q => q.OptimalDefault == 0), "shadow UMA copies stay untouched");
        Assert.Equal(2, Def(after, "Integrated Graphics", Setup)); // Force
        Assert.Equal(1, Def(after, "GPU Boost", Ocmr));
        Assert.Equal(SetupVisibility.Normal, Find(after, "GPU Boost", Ocmr).Visibility);
        var gpuEngine = FindAll(after, "GPU Engine Frequency", Ocmr);
        Assert.Equal(2, gpuEngine.Count);
        Assert.Equal(31, gpuEngine.First(q => q.VarRef!.ByteOffset == 0x93).OptimalDefault);
        Assert.Equal(0, gpuEngine.First(q => q.VarRef!.ByteOffset == 0x94).OptimalDefault); // shadow untouched
        Assert.Equal(100, Def(after, "APU Frequency", Ocmr)); // unlock only

        // Uma=Auto works on FM2+ (Auto=0) but is refused with a note on an AM1-like selector that has no Auto.
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-fm2-igpu-uma", ("Mode", "Apply"), ("Uma", "Auto")), "UMA Frame Buffer Size", Setup));
        byte[] am1 = Am1Rom();
        var am1Prev = PreviewOf(am1, "uefi.amd-fm2-igpu-uma", ("Uma", "Auto"));
        Assert.True(am1Prev.IsApplicable, am1Prev.Summary);
        Assert.Contains("no 'Auto' option on this board's selector", Steps(am1Prev));
        Assert.Equal(8, Def(ApplyAndReload(am1, "uefi.amd-fm2-igpu-uma", ("Mode", "Apply"), ("Uma", "Auto")), "UMA Frame Buffer Size", Setup)); // 256M default untouched
        Assert.Equal(16, Def(ApplyAndReload(am1, "uefi.amd-fm2-igpu-uma", ("Mode", "Apply"), ("Uma", "512M")), "UMA Frame Buffer Size", Setup)); // 512M = 16
        Assert.Equal(2, Def(ApplyAndReload(am1, "uefi.amd-fm2-igpu-uma", ("Mode", "Apply"), ("IntegratedGraphics", "Force")), "Integrated Graphics", Setup)); // AM1 Force=2
    }

    [Fact]
    public void S4_VddnbString_IsAsciiRuntimeOnly_AndInvalidValuesAreNoted()
    {
        byte[] rom = Fm2Rom();
        var prev = PreviewOf(rom, "uefi.amd-fm2-igpu-uma", ("Vddnb", "+0.05"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("String write \"+0.05\" at VARSTORE_OCMR_SETTINGS_NAME+0xEF", Steps(prev));
        Assert.Contains("ASCII bytes 2B302E3035", Steps(prev));
        // "+0.05" = 2B 30 2E 30 35 -> little-endian 0x35302E302B, size 0x5.
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0xEF 0x5 0x35302E302B", Cmds(prev));
        Assert.Contains("is not a decimal offset voltage", Steps(PreviewOf(rom, "uefi.amd-fm2-igpu-uma", ("Vddnb", "high"))));
        Assert.Contains("no '768M' option on this board's selector", Steps(PreviewOf(rom, "uefi.amd-fm2-igpu-uma", ("Uma", "768M"))));

        // AM1 VDDNB offset differs (OCMR+0xC3) and is read from the model, not hardcoded.
        var am1 = PreviewOf(Am1Rom(), "uefi.amd-fm2-igpu-uma", ("Vddnb", "-0.1"));
        Assert.True(am1.IsApplicable, am1.Summary);
        Assert.Contains("VARSTORE_OCMR_SETTINGS_NAME+0xC3", Steps(am1));
        Assert.Contains("ASCII bytes 2D302E31", Steps(am1));
    }

    // ---------------------------------------------------------------- unlock-only default across the wave

    [Fact]
    public void OldAmdRecipes_DefaultUnlockOnly_LeavesEveryDefaultUntouched()
    {
        var cases = new (byte[] Rom, string Id)[]
        {
            (Am3Rom(), "uefi.amd-aptio4-targeted-unhide"),
            (Am3Rom(), "uefi.amd-am3-fsb-bclk"),
            (Am3Rom(), "uefi.amd-am3-turbo-apm"),
            (Fm2Rom(), "uefi.amd-aptio4-targeted-unhide"),
            (Fm2Rom(), "uefi.amd-fm2-igpu-uma"),
        };
        foreach (var (rom, id) in cases)
        {
            var img = Fresh(rom);
            var before = img.Setup!.AllQuestions.Where(q => q.OptimalDefault.HasValue)
                .Select(q => $"{q.Name}|{q.VarRef?.VarStoreName}|{q.VarRef?.ByteOffset}|{q.OptimalDefault}").ToList();
            var plan = PlanOf(img, id); // no parameters -> Mode=UnlockOnly
            Assert.True(plan.Success, $"{id}: {plan.Error ?? plan.Summary}");
            Assert.Contains("Mode=UnlockOnly", plan.Summary);
            var built = img.Rebuild(plan.Plan);
            Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
            var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "oldamd_after.rom",
                new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
            var afterDefaults = after.Setup!.AllQuestions.Where(q => q.OptimalDefault.HasValue)
                .Select(q => $"{q.Name}|{q.VarRef?.VarStoreName}|{q.VarRef?.ByteOffset}|{q.OptimalDefault}").ToList();
            Assert.Equal(string.Join(";", before), string.Join(";", afterDefaults), $"{id} UnlockOnly must not change any default");
        }
    }
}
