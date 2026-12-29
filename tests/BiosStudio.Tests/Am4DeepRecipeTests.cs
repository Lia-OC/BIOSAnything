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
/// AM4-deep recipe wave (research/am4-mods-deep-2026-12-27.md sec. 3.1-3.5): the five recipes registered from
/// <see cref="RecipeRegistryAm4Deep"/> - CBS ACS/DMA, the MSI-only AMD Overclocking menu unlock, PBS ASPM/L1SS,
/// per-core Curve Optimizer and Memory Try It! / Memory Presets - plus the pcie-aspm-mmio AMD-PBS hazard fix.
/// <para>
/// Every ROM is synthetic: one AMI Setup form set; OneOf (option value from <c>values</c> when given, otherwise the
/// option index; option 0 = OptimalDefault), Numeric, or SubmenuRef (EFI_IFR_REF 0x0F) questions at explicit
/// offsets, so duplicate (VarStore, offset) copies can be modelled exactly like the merged AMD HII model does.
/// Real-board behaviour (MSI B450T, C8DH/C8H, PRIME X570-PRO, X470-F, GB B550, ASRock B450M) is recorded separately
/// in the project research notes.
/// </para>
/// </summary>
public sealed class Am4DeepRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string AmdSetup = "AmdSetup";
    private const string Aod = "AOD_SETUP";
    private const string Pbs = "AMD_PBS_SETUP";

    private static readonly string[] DeepIds =
    [
        "uefi.amd-cbs-acs-dma",
        "uefi.amd-aod-menu-unlock",
        "uefi.amd-pbs-aspm-l1",
        "uefi.amd-am4-co-per-core",
        "uefi.amd-am4-memtryit",
    ];

    /// <summary>Reject text of the canonical AM4 gate (Am4Gates.RejectReason).</summary>
    private const string RejectText = "AMD AM4 only";

    private enum QKind { OneOf, Numeric, Ref }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long[]? Values,
        long Min, long Max, long Step, long Default, bool Hidden, int Offset, ushort RefFid);

    private static TestQ Q(string vs, string name, int off, string[] opts, bool hidden = false, long def = 0) =>
        new(vs, name, QKind.OneOf, opts, null, 0, 0, 0, def, hidden, off, 0x9000);

    /// <summary>OneOf whose option values differ from the option index (e.g. ACS Enable=1, DLFE Disabled=1).</summary>
    private static TestQ QV(string vs, string name, int off, string[] opts, long[] values, bool hidden = false, long def = 0) =>
        new(vs, name, QKind.OneOf, opts, values, 0, 0, 0, def, hidden, off, 0x9000);

    private static TestQ QN(string vs, string name, int off, long min, long max, long step = 1, long def = 0, bool hidden = false) =>
        new(vs, name, QKind.Numeric, [], null, min, max, step, def, hidden, off, 0x9000);

    /// <summary>SubmenuRef. <paramref name="refFid"/> 0x2710 = the form itself (borrows its VarStore), 0x9000 = unresolved.</summary>
    private static TestQ QR(string vs, string name, int off, bool hidden = false, ushort refFid = 0x9000) =>
        new(vs, name, QKind.Ref, [], null, 0, 0, 0, 0, hidden, off, refFid);

    // ---------------------------------------------------------------- fixtures

    /// <summary>AM4 gate marker (an AM4-only question name) so every fixture passes Am4Gates.IsAm4Platform.</summary>
    private static TestQ Marker() => Q(Ocmr, "FCLK Frequency", 0x40, ["Auto", "1800MHz", "1900MHz"], hidden: true);

    private static TestQ[] AcsQuestions() =>
    [
        Marker(),
        // 500-series AmdSetup trio + duplicate pair (all hidden).
        QV(AmdSetup, "ACS Enable", 0x14B, ["Enable", "Disabled", "Auto"], [1, 0, 0xF], hidden: true),
        QV(AmdSetup, "DMAr Support", 0x14A, ["Auto", "Enabled", "Disabled"], [0xF, 1, 0], hidden: true),
        QV(AmdSetup, "DMA Protection", 0x1CA, ["Auto", "Enabled", "Disabled"], [0xF, 1, 0], hidden: true),
        QV(AmdSetup, "DMAr Support", 0x237, ["Auto", "Enabled", "Disabled"], [0xF, 1, 0], hidden: true),
        QV(AmdSetup, "DMA Protection", 0x236, ["Auto", "Enabled", "Disabled"], [0xF, 1, 0], hidden: true),
        // MSI B450T Setup copies the MSI AMD CBS page reads (Auto=0xF, Disabled=0, Enabled=1 - opposite order) -
        // matched for DMAr / DMA Protection only.
        QV(Setup, "DMAr Support", 0x546, ["Auto", "Disabled", "Enabled"], [0xF, 0, 1], hidden: true),
        QV(Setup, "DMA Protection", 0x545, ["Auto", "Disabled", "Enabled"], [0xF, 0, 1], hidden: true),
        // Setup 'ACS Enable' is NOT a row this recipe owns (ACS is only ever an AmdSetup item).
        QV(Setup, "ACS Enable", 0x100, ["Enable", "Disabled", "Auto"], [1, 0, 0xF], hidden: true),
    ];

    private static TestQ[] AodQuestions() =>
    [
        // The Setup question first: a SubmenuRef borrows the VarStore of the form it targets (its first backed
        // question), which is how MSI's Q_00DA_440B41 resolves to 'Setup'.
        Q(Setup, "Advanced CPU Configuration", 0x00, ["Enabled", "Disabled"]),
        Marker(),
        // The real UI hook: SubmenuRef borrowing the Setup VarStore (MSI Q_00DA_440B41, Vis=Suppressed+GrayedOut).
        QR("", "AMD Overclocking", 0x00, hidden: true, refFid: 0x2710),
        // AOD ECO Mode: the 65W variant (value 2) and the 45W variant (value 1) share AOD_SETUP+0x153.
        QV(Aod, "ECO Mode", 0x153, ["Disable", "Eco-Mode (65W)"], [0, 2], hidden: true),
        QV(Aod, "ECO Mode", 0x153, ["Disable", "Eco-Mode (45W)"], [0, 1], hidden: true),
    ];

    private static TestQ[] AodQuestions45Only() =>
    [
        Q(Setup, "Advanced CPU Configuration", 0x00, ["Enabled", "Disabled"]),
        Marker(),
        QR("", "AMD Overclocking", 0x00, hidden: true, refFid: 0x2710),
        QV(Aod, "ECO Mode", 0x153, ["Disable", "Eco-Mode (45W)"], [0, 1], hidden: true),
    ];

    private static TestQ[] AodQuestionsUnresolvedRef() =>
    [
        Q(Setup, "Advanced CPU Configuration", 0x00, ["Enabled", "Disabled"]),
        Marker(),
        // A ref whose target form does not exist: no VarStore is borrowed, so it is NOT a Setup->AOD hook.
        QR("", "AMD Overclocking", 0x00, hidden: true, refFid: 0x9000),
    ];

    private static TestQ[] AsmpQuestions() =>
    [
        Marker(),
        Q(Pbs, "PM L1 SS", 0x25, ["Disabled", "L1.1", "L1.2", "L1.1_L1.2"], hidden: true),
        Q(Pbs, "Clock Power Management(CLKREQ#)", 0x04, ["Disabled", "Enabled"], hidden: true),
        QV(Pbs, "Data Link Feature Exchange", 0x3E, ["Disabled", "Enabled"], [1, 0], hidden: true),
        Q(Pbs, "Unused GPP Clocks Off", 0x03, ["Disabled", "Enabled"]),
        // Decoy: Intel-style ASPM in the Setup VarStore must never match (VarStore filter).
        Q(Setup, "ASPM Support", 0x172, ["Disabled", "Enabled"], hidden: true),
    ];

    private static TestQ[] CoQuestions() =>
    [
        Marker(),
        // ASUS 500-series OCMR: selector + Core 0/1 Sign (+0x6E+i) and Magnitude (+0xAE+2i).
        Q(Ocmr, "Curve Optimizer", 0x6A, ["Auto", "All Cores", "Per Core"], hidden: true),
        QV(Ocmr, "Core 0 Curve Optimizer Sign", 0x6E, ["Positive", "Negative"], [0, 1], hidden: true),
        QN(Ocmr, "Core 0 Curve Optimizer Magnitude", 0xAE, 0, 30, hidden: true),
        QV(Ocmr, "Core 1 Curve Optimizer Sign", 0x6F, ["Positive", "Negative"], [0, 1], hidden: true),
        QN(Ocmr, "Core 1 Curve Optimizer Magnitude", 0xB0, 0, 30, hidden: true),
        // AOD copies at the AOD offsets, duplicated twice at the same offsets (must de-duplicate to one each).
        QV(Aod, "Core 0 Curve Optimizer Sign", 0x174, ["Positive", "Negative"], [0, 1], hidden: true),
        QN(Aod, "Core 0 Curve Optimizer Magnitude", 0x1B4, 0, 30, hidden: true),
        QV(Aod, "Core 0 Curve Optimizer Sign", 0x174, ["Positive", "Negative"], [0, 1], hidden: true),
        QN(Aod, "Core 0 Curve Optimizer Magnitude", 0x1B4, 0, 30, hidden: true),
        // Not Curve Optimizer: the per-CCX ratio pair and the APU GFX curve must never match.
        Q(Ocmr, "CCX0 Ratio", 0x90, ["Auto", "4000MHz"]),
        Q(Ocmr, "GFX Curve Optimizer", 0x70, ["Auto", "All Cores"], hidden: true),
    ];

    private static TestQ[] CoQuestionsAodOnly() =>
    [
        Marker(),
        QV(Aod, "Core 0 Curve Optimizer Sign", 0x174, ["Positive", "Negative"], [0, 1], hidden: true),
        QN(Aod, "Core 0 Curve Optimizer Magnitude", 0x1B4, 0, 30, hidden: true),
    ];

    private static TestQ[] MemTryItQuestions() =>
    [
        Marker(),
        // MSI: Memory Try It！ with the full-width exclamation mark, five copies at Setup+0x3F8.. ; labels all N/A.
        Q(Setup, "Memory Try It\uff01", 0x3F8, ["Disabled", "N/A", "N/A"], hidden: true),
        Q(Setup, "Memory Try It\uff01", 0x477, ["Disabled", "N/A", "N/A"], hidden: true),
        // ASCII spelling (CLI-normalised) must match too.
        Q(Setup, "Memory Try It!", 0x53E, ["Disabled", "N/A"], hidden: true),
        // ASUS: Memory Presets container + Load ... profile children (no VarStore -> unresolved refs).
        QR("", "Memory Presets", 0x00, hidden: true),
        QR("", "Overclocking Presets", 0x00, hidden: true),
        QR("", "Load 3600MHz 1.4v 2xSamsung B-Die Single-Side profile", 0x00, hidden: true),
        QR("", "Load The Stilt's Safe 3200MHz 1.4v 2xSamsung B-Die Single Side profile", 0x00, hidden: true),
        QR("", "Load 5000MHz 1.65v 2x8GB Hynix DJR", 0x00, hidden: true),
        QR("", "Load LN2 profile", 0x00, hidden: true),
        QR("", "Load Raw MHz", 0x00, hidden: true),
        QR("", "Load Generic OC Preset", 0x00, hidden: true),
        QR("", "Load Water-cooled OC Preset", 0x00, hidden: true),
        // Not a preset name: must never match.
        QR("", "Load Some Other profile", 0x00, hidden: true),
    ];

    /// <summary>AM4 vocabulary plus an AM5-only marker and the AMD EFS/$PSP directory (AM5 must be rejected).</summary>
    private static byte[] Am5Rom() => WrapAmdEfs(BuildRom(
    [
        .. AcsQuestions(),
        Q(Ocmr, "Memory Context Restore", 0xF0, ["Auto", "Enabled", "Disabled"], hidden: true),
    ]));

    private static byte[] IntelRom() => BuildRom(
        Q(Setup, "Hyper-Threading", 0x10, ["Disable", "Enable"]),
        Q(Ocmr, "FCLK Frequency", 0x40, ["Auto", "1800MHz"]));

    private static byte[] HedtRom() => BuildRom(
        Q(Ocmr, "FCLK Frequency", 0x40, ["Auto", "1800MHz"]),
        Q(Ocmr, "DRAM Current Capability(CHA, CHB, CHC, CHD)", 0x50, ["Auto", "100%"]));

    private static byte[] EpycRom() => BuildRom(
        Q(Ocmr, "FCLK Frequency", 0x40, ["Auto", "1800MHz"]),
        Q(Setup, "SEV Control", 0x10, ["Disabled", "Enabled"]));

    private static byte[] NeutralRom() => BuildRom(Q(Setup, "Fast Boot", 0x10, ["Disabled", "Enabled"]));

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "am4deep.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) => UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "am4deep_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string varStore, int offset)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
            && (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)
            && x.VarRef?.ByteOffset == offset);
        Assert.True(q != null, $"question '{name}' @{varStore}+0x{offset:X} not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}+0x{x.VarRef?.ByteOffset:X}")));
        return q!;
    }

    private static long Def(UefiFirmwareImage img, string name, string varStore, int offset)
    {
        var q = Find(img, name, varStore, offset);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);

    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (q.VarStore.Length > 0 && !vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase)))
                vsOrder.Add(q.VarStore);
        ushort VsId(string n) => n.Length == 0 ? (ushort)0 : (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "AM4 Setup", "Advanced" };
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
        static void U16(List<byte> d, ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
        static byte[] Header(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>();
            U16(d, ps); U16(d, hs); U16(d, qid); U16(d, vsid); U16(d, off);
            d.Add(0); // QFlags
            return d.ToArray();
        }
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>(Header(ps, hs, qid, vsid, off)); // 11 bytes (5 u16 + QFlags)
            d.Add(0); d.Add(0); d.Add(5); d.Add(0);                  // Flags=0 -> cond group = 3 bytes (G0,G1,G2)
            return d.ToArray();
        }
        static byte[] NumericQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4
                     : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2)); // numeric size flags
            void N(long v, int n) { for (int k = 0; k < n; k++) d.Add((byte)(v >> (8 * k))); }
            N(min, size); N(max, size); N(step, size);
            return d.ToArray();
        }
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, ushort fid)
        {
            var d = new List<byte>(Header(ps, hs, qid, vsid, off));
            U16(d, fid);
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
            new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // form id 0x2710

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(0x10 + i);
            ushort off = (ushort)(q.Offset >= 0 ? q.Offset : 0x10 + i);
            // SuppressIf must be a bare 2-byte scope op followed by a separate TRUE expression op (0x46 0x02).
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }

            if (q.Kind == QKind.Numeric)
            {
                int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                         : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                Emit(0x5B, false, DefaultOp(0x0000, q.Default, size));
                Emit(0x5B, false, DefaultOp(0x0001, q.Default, size));
                Emit(0x29, false);
            }
            else if (q.Kind == QKind.Ref)
            {
                Emit(0x0F, false, RefQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.RefFid));
            }
            else
            {
                Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                for (int j = 0; j < m.OptIdx.Length; j++)
                {
                    long v = q.Values != null ? q.Values[j] : j;
                    byte flags = (byte)(v == q.Default ? 0x30 : 0x00);
                    Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, 0, (byte)v });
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

    /// <summary>Wrap a synthetic FV in a minimal AMD EFS/$PSP container so IsAmdPlatform / IsAm5Platform fire.</summary>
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

    // ---------------------------------------------------------------- registration

    [Fact]
    public void Am4DeepRecipes_AreRegisteredWithUniqueIds_AndUnlockOnlyDefault()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in DeepIds)
        {
            var found = recipes.Where(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(1, found.Count, $"recipe '{id}' must be registered exactly once (got {found.Count})");
            var r = found[0];
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            Assert.True(pr.Parameters.Count >= 2, $"{id} must expose Mode plus at least one recipe parameter");
            Assert.True(r.Name.Length <= 90, $"{id} Name is {r.Name.Length} chars (>90)");
            Assert.True(r.Description.Length > 40, $"{id} needs a real Description");
            Assert.Equal(ModRecipeCategory.Performance, r.Category);
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
        }
    }

    // ---------------------------------------------------------------- platform gate

    [Fact]
    public void Am4DeepRecipes_RejectedOnAm5IntelHedtEpycAndNeutral()
    {
        foreach (byte[] rom in new[] { Am5Rom(), IntelRom(), HedtRom(), EpycRom(), NeutralRom() })
        {
            foreach (string id in DeepIds)
            {
                var prev = PreviewOf(rom, id);
                Assert.False(prev.IsApplicable, $"{id} must reject this image: {prev.Summary}");
                Assert.Contains(RejectText, prev.Summary);
                Assert.Equal(0, prev.RuntimeCommands.Count);

                var plan = PlanOf(Fresh(rom), id);
                Assert.False(plan.Success, $"{id} must not build a plan: {plan.Error ?? plan.Summary}");
                Assert.Contains(RejectText, plan.Error ?? "");
            }
        }
    }

    // ---------------------------------------------------------------- 3.1 ACS / DMAr / DMA Protection

    [Fact]
    public void AcsDma_PreviewFindsAllCopies_AndApplyEnablesByLabel()
    {
        byte[] rom = BuildRom(AcsQuestions());

        var prev = PreviewOf(rom, "uefi.amd-cbs-acs-dma");
        Assert.True(prev.IsApplicable, prev.Summary);
        // 3 AmdSetup ACS/DMAr/DMA + 2 AmdSetup duplicates + 2 MSI Setup copies = 7; Setup 'ACS Enable' is excluded.
        Assert.Contains("Found 7 AM4 CBS ACS/DMA option(s) (7 hidden/locked; Mode=UnlockOnly, Acs=Enable", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Equal(7, prev.RuntimeCommands.Count);
        Assert.Contains("setup_var_cv AmdSetup:0x14B 0x1 0x0", Cmds(prev));
        Assert.DoesNotContain("Setup:0x100", Cmds(prev)); // the Setup ACS decoy is never matched

        // Apply: every target is resolved by option TEXT (ACS Enable=1, DMAr Enabled=1 on AmdSetup, Enabled=2 on the
        // MSI Setup copy) - never by option index (ACS 'Enable' is index 0!).
        var apply = PreviewOf(rom, "uefi.amd-cbs-acs-dma", ("Mode", "Apply"));
        string steps = Steps(apply);
        Assert.Contains("Set 'ACS Enable' Optimal & Failsafe default -> 1 (Enable)", steps);
        Assert.Contains("Set 'DMAr Support' Optimal & Failsafe default -> 1 (Enabled)", steps);
        Assert.Contains("Set 'DMA Protection' Optimal & Failsafe default -> 1 (Enabled)", steps);
        // The MSI Setup copies carry Disabled/Enabled in the opposite order -> still resolved to 1 (Enabled).

        var after = ApplyAndReload(rom, "uefi.amd-cbs-acs-dma", ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "ACS Enable", AmdSetup, 0x14B));
        Assert.Equal(1, Def(after, "DMAr Support", AmdSetup, 0x14A));
        Assert.Equal(1, Def(after, "DMA Protection", AmdSetup, 0x1CA));
        Assert.Equal(1, Def(after, "DMAr Support", AmdSetup, 0x237));
        Assert.Equal(1, Def(after, "DMA Protection", AmdSetup, 0x236));
        Assert.Equal(1, Def(after, "DMAr Support", Setup, 0x546));
        Assert.Equal(1, Def(after, "DMA Protection", Setup, 0x545));
        Assert.Equal(0, Def(after, "ACS Enable", Setup, 0x100)); // decoy untouched

        // Acs=Keep leaves that row's default alone (the row is still unlocked / command exported).
        var keep = ApplyAndReload(rom, "uefi.amd-cbs-acs-dma", ("Mode", "Apply"), ("Acs", "Keep"), ("Dmar", "Keep"), ("DmaProtection", "Keep"));
        Assert.Equal(0, Def(keep, "ACS Enable", AmdSetup, 0x14B));
        Assert.Equal(0, Def(keep, "DMAr Support", AmdSetup, 0x14A));
    }

    // ---------------------------------------------------------------- 3.2 MSI AOD menu unlock

    [Fact]
    public void AodMenuUnlock_OnlyMatchesASetupBackedSubmenuRef_AndAppliesEcoModeByLabel()
    {
        byte[] rom = BuildRom(AodQuestions());

        var prev = PreviewOf(rom, "uefi.amd-aod-menu-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1 AMD Overclocking (AOD) menu hook option(s) (1 hidden/locked", prev.Summary);
        Assert.Contains("Unhide submenu 'AMD Overclocking'", Steps(prev));
        // The companion AOD ECO Mode row is unlocked (65W variant carries the label).
        Assert.Contains("Unhide 'ECO Mode' (AOD ECO Mode", Steps(prev));
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);

        // Mode=Apply EcoMode=Eco65W: the 65W variant resolves to value 2 (not 1, not the option index).
        var apply = PreviewOf(rom, "uefi.amd-aod-menu-unlock", ("Mode", "Apply"), ("EcoMode", "Eco65W"));
        Assert.Contains("Set 'ECO Mode' (AOD ECO Mode) Optimal & Failsafe default -> 2 (Eco-Mode (65W))", Steps(apply));

        var after = ApplyAndReload(rom, "uefi.amd-aod-menu-unlock", ("Mode", "Apply"), ("EcoMode", "Eco65W"));
        Assert.Equal(2, Def(after, "ECO Mode", Aod, 0x153));

        // Default (Mode=UnlockOnly): ECO Mode is unlocked only, the default is untouched.
        var unlock = ApplyAndReload(rom, "uefi.amd-aod-menu-unlock");
        Assert.Equal(0, Def(unlock, "ECO Mode", Aod, 0x153));

        // A board whose only ECO Mode copy is the 45W variant: Eco65W must NOT write an index.
        byte[] only45 = BuildRom(AodQuestions45Only());
        var apply45 = PreviewOf(only45, "uefi.amd-aod-menu-unlock", ("Mode", "Apply"), ("EcoMode", "Eco65W"));
        Assert.True(apply45.IsApplicable, apply45.Summary);
        Assert.DoesNotContain("Set 'ECO Mode'", Steps(apply45));
        Assert.Equal(0, Def(ApplyAndReload(only45, "uefi.amd-aod-menu-unlock", ("Mode", "Apply"), ("EcoMode", "Eco65W")), "ECO Mode", Aod, 0x153));
    }

    [Fact]
    public void AodMenuUnlock_IsNotApplicable_WhenTheRefHasNoSetupVarStore()
    {
        // ASUS / Gigabyte / ASRock situation: the AOD formset exists but no Setup-backed 'AMD Overclocking' ref.
        var prev = PreviewOf(BuildRom(AodQuestionsUnresolvedRef()), "uefi.amd-aod-menu-unlock");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("No Setup->AOD hook", prev.Summary);
        Assert.Contains("ASUS/Gigabyte/ASRock", prev.Summary);

        // An image with no 'AMD Overclocking' ref at all.
        var none = PreviewOf(BuildRom(AsmpQuestions()), "uefi.amd-aod-menu-unlock");
        Assert.False(none.IsApplicable, none.Summary);
        Assert.Contains("No Setup->AOD hook", none.Summary);
    }

    // ---------------------------------------------------------------- 3.3 PBS ASPM / L1SS

    [Fact]
    public void PbsAspmL1_ResolvesInvertedLabels_AndOnlyMatchesThePbsVarStore()
    {
        byte[] rom = BuildRom(AsmpQuestions());

        var prev = PreviewOf(rom, "uefi.amd-pbs-aspm-l1");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 4 AM4 PBS PCIe power-management option(s) (3 hidden/locked", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        // Intel-style 'ASPM Support' in Setup never matches.
        Assert.DoesNotContain("ASPM Support", Steps(prev));
        Assert.DoesNotContain("Setup", Cmds(prev));

        var apply = PreviewOf(rom, "uefi.amd-pbs-aspm-l1",
            ("Mode", "Apply"), ("L1ss", "L1_1"), ("ClkReq", "Disabled"), ("Dlfe", "Enabled"));
        string steps = Steps(apply);
        Assert.Contains("Set 'PM L1 SS' Optimal & Failsafe default -> 1 (L1.1)", steps);
        Assert.Contains("Set 'Clock Power Management(CLKREQ#)' Optimal & Failsafe default -> 0 (Disabled)", steps);
        // Inverted encoding: Disabled=1, Enabled=0 -> Enabled must write 0, not the index of 'Enabled' (1).
        Assert.Contains("Set 'Data Link Feature Exchange' Optimal & Failsafe default -> 0 (Enabled)", steps);
        // GppClocksOff default target is Keep -> not rewritten.
        Assert.DoesNotContain("Set 'Unused GPP Clocks Off'", steps);

        var after = ApplyAndReload(rom, "uefi.amd-pbs-aspm-l1",
            ("Mode", "Apply"), ("L1ss", "L1_1"), ("ClkReq", "Disabled"), ("Dlfe", "Enabled"));
        Assert.Equal(1, Def(after, "PM L1 SS", Pbs, 0x25));
        Assert.Equal(0, Def(after, "Clock Power Management(CLKREQ#)", Pbs, 0x04));
        Assert.Equal(0, Def(after, "Data Link Feature Exchange", Pbs, 0x3E));
        Assert.Equal(0, Def(after, "Unused GPP Clocks Off", Pbs, 0x03));

        // Default L1ss target on Apply is Disabled (label), and L1_1_L1_2 resolves to its own value.
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-pbs-aspm-l1", ("Mode", "Apply")), "PM L1 SS", Pbs, 0x25));
        Assert.Equal(3, Def(ApplyAndReload(rom, "uefi.amd-pbs-aspm-l1", ("Mode", "Apply"), ("L1ss", "L1_1_L1_2")), "PM L1 SS", Pbs, 0x25));

        // A bogus L1ss value is refused with a note, never mapped to an index.
        var bogus = PreviewOf(rom, "uefi.amd-pbs-aspm-l1", ("Mode", "Apply"), ("L1ss", "Bogus"));
        Assert.Contains("L1ss 'Bogus' must be Keep, Disabled, L1_1, L1_2 or L1_1_L1_2", Steps(bogus));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-pbs-aspm-l1", ("Mode", "Apply"), ("L1ss", "Bogus")), "PM L1 SS", Pbs, 0x25));
    }

    // ---------------------------------------------------------------- 3.4 per-core Curve Optimizer

    [Fact]
    public void CoPerCore_RequiresOcmrOrSetupRows_AndAppliesCoresByLabel()
    {
        byte[] rom = BuildRom(CoQuestions());

        var prev = PreviewOf(rom, "uefi.amd-am4-co-per-core");
        Assert.True(prev.IsApplicable, prev.Summary);
        // OCMR Core 0/1 Sign+Mag (4) + AOD Core 0 Sign+Mag de-duplicated from two copies each (2) = 6.
        Assert.Contains("Found 6 AM4 per-core Curve Optimizer option(s) (6 hidden/locked", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.DoesNotContain("CCX0 Ratio", Steps(prev));
        Assert.DoesNotContain("GFX Curve Optimizer", Steps(prev));

        var apply = PreviewOf(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:20,1:15:pos"));
        string steps = Steps(apply);
        Assert.Contains("Set 'Curve Optimizer' (Curve Optimizer selector -> Per Core) Optimal & Failsafe default -> 2 (Per Core)", steps);
        Assert.Contains("Set 'Core 0 Curve Optimizer Sign' Optimal & Failsafe default -> 1 (Negative)", steps);
        Assert.Contains("Set 'Core 0 Curve Optimizer Magnitude' Optimal & Failsafe default -> 20", steps);
        Assert.Contains("Set 'Core 1 Curve Optimizer Sign' Optimal & Failsafe default -> 0 (Positive)", steps);
        Assert.Contains("Set 'Core 1 Curve Optimizer Magnitude' Optimal & Failsafe default -> 15", steps);

        var after = ApplyAndReload(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:20,1:15:pos"));
        Assert.Equal(2, Def(after, "Curve Optimizer", Ocmr, 0x6A));
        Assert.Equal(1, Def(after, "Core 0 Curve Optimizer Sign", Ocmr, 0x6E));
        Assert.Equal(20, Def(after, "Core 0 Curve Optimizer Magnitude", Ocmr, 0xAE));
        Assert.Equal(0, Def(after, "Core 1 Curve Optimizer Sign", Ocmr, 0x6F));
        Assert.Equal(15, Def(after, "Core 1 Curve Optimizer Magnitude", Ocmr, 0xB0));
        // AOD copies are unlock-only: never written.
        Assert.Equal(0, Def(after, "Core 0 Curve Optimizer Sign", Aod, 0x174));
        Assert.Equal(0, Def(after, "Core 0 Curve Optimizer Magnitude", Aod, 0x1B4));

        // AllOthers writes the preset sign + magnitude to unlisted cores (Core 1 here).
        var allOthers = ApplyAndReload(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:20"), ("AllOthers", "10"));
        Assert.Equal(1, Def(allOthers, "Core 1 Curve Optimizer Sign", Ocmr, 0x6F));
        Assert.Equal(10, Def(allOthers, "Core 1 Curve Optimizer Magnitude", Ocmr, 0xB0));

        // Preset=PerCorePos flips the implicit sign.
        var pos = ApplyAndReload(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Preset", "PerCorePos"), ("Cores", "0:12"));
        Assert.Equal(0, Def(pos, "Core 0 Curve Optimizer Sign", Ocmr, 0x6E));
        Assert.Equal(12, Def(pos, "Core 0 Curve Optimizer Magnitude", Ocmr, 0xAE));

        // Magnitude above 30 in the Cores list is skipped (reported as a warning), never clamped into a valid offset.
        var tooBig = PreviewOf(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:40"));
        Assert.Contains("Cores: token '0:40' ignored: magnitude must be 0..30", string.Join(" | ", tooBig.Warnings));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:40")), "Core 0 Curve Optimizer Magnitude", Ocmr, 0xAE));

        // A magnitude above the row's own IFR maximum is skipped with an explicit preview note.
        byte[] tight = BuildRom(
            Marker(),
            Q(Ocmr, "Curve Optimizer", 0x6A, ["Auto", "All Cores", "Per Core"], hidden: true),
            QV(Ocmr, "Core 0 Curve Optimizer Sign", 0x6E, ["Positive", "Negative"], [0, 1], hidden: true),
            QN(Ocmr, "Core 0 Curve Optimizer Magnitude", 0xAE, 0, 20, hidden: true));
        Assert.Contains("magnitude 25 is above the IFR maximum 20 - skipped",
            Steps(PreviewOf(tight, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:25"))));
        Assert.Equal(0, Def(ApplyAndReload(tight, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "0:25")), "Core 0 Curve Optimizer Magnitude", Ocmr, 0xAE));

        // Malformed Cores tokens are reported as warnings and ignored.
        var bad = PreviewOf(rom, "uefi.amd-am4-co-per-core", ("Mode", "Apply"), ("Cores", "garbage"));
        Assert.Contains("Cores: token 'garbage' ignored", string.Join(" | ", bad.Warnings));

        // Preset=UnlockOnly / default Mode never switch the selector or write a core row.
        var unlock = ApplyAndReload(rom, "uefi.amd-am4-co-per-core");
        Assert.Equal(0, Def(unlock, "Curve Optimizer", Ocmr, 0x6A));
        Assert.Equal(0, Def(unlock, "Core 0 Curve Optimizer Magnitude", Ocmr, 0xAE));
    }

    [Fact]
    public void CoPerCore_IsNotApplicable_WhenRowsExistOnlyInAodSetup()
    {
        // ASUS 400-series / X470-F / TUF / C7H: per-core rows exist but only in AOD_SETUP (Setup never references it).
        var prev = PreviewOf(BuildRom(CoQuestionsAodOnly()), "uefi.amd-am4-co-per-core");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("only in the AMD Overclocking (AOD) module", prev.Summary);

        var plan = PlanOf(Fresh(BuildRom(CoQuestionsAodOnly())), "uefi.amd-am4-co-per-core");
        Assert.False(plan.Success);
        Assert.Contains("only in the AMD Overclocking (AOD) module", plan.Error ?? "");

        // No per-core rows at all (Gigabyte / ASRock, or an older AGESA).
        var none = PreviewOf(BuildRom(Marker()), "uefi.amd-am4-co-per-core");
        Assert.False(none.IsApplicable, none.Summary);
        Assert.Contains("No AM4 per-core Curve Optimizer option found", none.Summary);
    }

    // ---------------------------------------------------------------- 3.5 Memory Try It! / Memory Presets

    [Fact]
    public void MemTryIt_UnlocksMsiAndAsusRows_UnlockOnly()
    {
        byte[] rom = BuildRom(MemTryItQuestions());

        var prev = PreviewOf(rom, "uefi.amd-am4-memtryit");
        Assert.True(prev.IsApplicable, prev.Summary);
        // 3 MSI 'Memory Try It!' rows (full-width + ASCII) + 2 ASUS containers + 7 'Load ...' children = 12.
        Assert.Contains("Found 12 AM4 memory preset option(s) (12 hidden/locked; Mode=UnlockOnly, AlsoUnlockParents=true", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.Contains("Unhide submenu 'Memory Presets'", Steps(prev));
        Assert.Contains("Unhide submenu 'Load LN2 profile'", Steps(prev));
        Assert.DoesNotContain("Load Some Other profile", Steps(prev));
        Assert.Contains("MSI fills the Memory Try It option labels at runtime", Steps(prev));

        // Mode is fixed to UnlockOnly: a Mode override is rejected outright.
        var apply = PreviewOf(rom, "uefi.amd-am4-memtryit", ("Mode", "Apply"));
        Assert.False(apply.IsApplicable, apply.Summary);
        Assert.Contains("invalid value 'Apply' for parameter 'Mode'", apply.Summary);

        // AlsoUnlockParents=false drops the two container submenus from the match set.
        var noParents = PreviewOf(rom, "uefi.amd-am4-memtryit", ("AlsoUnlockParents", "false"));
        Assert.True(noParents.IsApplicable, noParents.Summary);
        Assert.Contains("Found 10 AM4 memory preset option(s)", noParents.Summary);
        Assert.DoesNotContain("Unhide submenu 'Memory Presets'", Steps(noParents));

        // UnlockOnly never rewrites a default.
        var after = ApplyAndReload(rom, "uefi.amd-am4-memtryit");
        Assert.Equal(0, Def(after, "Memory Try It\uff01", Setup, 0x3F8));
    }

    // ---------------------------------------------------------------- unlock-only default

    [Fact]
    public void Am4DeepRecipes_DefaultModeIsUnlockOnly_AndLeavesEveryDefaultUntouched()
    {
        var fixtures = new (string Id, byte[] Rom)[]
        {
            ("uefi.amd-cbs-acs-dma", BuildRom(AcsQuestions())),
            ("uefi.amd-aod-menu-unlock", BuildRom(AodQuestions())),
            ("uefi.amd-pbs-aspm-l1", BuildRom(AsmpQuestions())),
            ("uefi.amd-am4-co-per-core", BuildRom(CoQuestions())),
            ("uefi.amd-am4-memtryit", BuildRom(MemTryItQuestions())),
        };

        foreach (var (id, rom) in fixtures)
        {
            var img = Fresh(rom);
            var plan = PlanOf(img, id); // no parameters -> Mode=UnlockOnly
            Assert.True(plan.Success, $"{id}: {plan.Error ?? plan.Summary}");
            Assert.Contains("(Mode=UnlockOnly)", plan.Summary);
            // ACS / PBS / per-core export setup_var_cv commands for the current default; the two pure-IFR unlocks
            // (AMD Overclocking ref, Memory Presets submenus) have no variable to write and must stay command-free.
            if (id is "uefi.amd-cbs-acs-dma" or "uefi.amd-pbs-aspm-l1" or "uefi.amd-am4-co-per-core")
                Assert.True(plan.RuntimeCommands.Count > 0, $"{id} must export runtime commands in UnlockOnly mode");
            else
                Assert.Equal(0, plan.RuntimeCommands.Count);

            var built = img.Rebuild(plan.Plan);
            Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
            var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "am4deep_after.rom",
                new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
            foreach (var q in after.Setup!.AllQuestions)
                if (q.OptimalDefault.HasValue)
                    Assert.Equal(0L, q.OptimalDefault.Value, $"{id}: unlock-only mode rewrote '{q.Name}' default");
        }
    }

    // ---------------------------------------------------------------- pcie-aspm-mmio hazard

    [Fact]
    public void PcieBifurcationAndAspm_SkipsAmdPbsRows_AndPlansEachVariableOnce()
    {
        // AMD PBS 'PCIe/GFX Lanes Configuration' pair (same varinfo, different option lists) + a vendor Setup row.
        byte[] rom = BuildRom(
        [
            Marker(),
            Q(Pbs, "PCIe Bifurcation", 0x11, ["x16", "x8x8", "x8x4x4", "x4x4x4x4"], hidden: true),
            Q(Pbs, "PCIe/GFX Lanes Configuration", 0x11, ["x16", "x8x8", "x8x4x4", "x4x4x4x4"], hidden: true),
            Q(Setup, "PCIe Bifurcation", 0x130, ["Auto", "x16", "x8x8", "x8x4x4", "x4x4x4x4"]),
            // Two Setup rows sharing one offset (different names): only the first may be planned.
            Q(Setup, "PCIe x16 Bifurcation", 0x130, ["Auto", "x16", "x8x8", "x8x4x4", "x4x4x4x4"]),
        ]);

        var setup = Fresh(rom).Setup!;
        var matched = PcieBifurcationAndAspmRecipe.FindMatchingQuestions(setup);
        Assert.Equal(1, matched.Count);
        Assert.True((matched[0].VarRef?.VarStoreName ?? "").Equals(Setup, StringComparison.OrdinalIgnoreCase),
            $"expected only the Setup row, got {matched[0].VarRef?.VarStoreName}");

        var preview = Recipe("uefi.pcie-aspm-mmio").Preview(Fresh(rom));
        Assert.True(preview.IsApplicable, preview.Summary);
        string cmds = Cmds(preview);
        Assert.DoesNotContain("AMD_PBS_SETUP", cmds);
        // One plan for the shared Setup+0x130 varinfo (x4x4x4x4 = option 4), not two different targets on one byte.
        Assert.Contains("setup_var_cv Setup:0x130 0x1 0x4", cmds);
        Assert.Equal(1, preview.PlannedSteps.Count(s => s.Contains("PCIe Bifurcation")));

        var img = Fresh(rom);
        var res = Recipe("uefi.pcie-aspm-mmio").BuildPlan(img);
        Assert.True(res.Success, res.Error ?? res.Summary);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "pcie_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Equal(4, Def(after, "PCIe Bifurcation", Setup, 0x130));
    }
}
