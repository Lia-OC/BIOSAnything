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
/// AM4 recipe wave (research/recipe-specs-am4.md sec. 3.1-3.6): the six recipes registered from
/// <see cref="RecipeRegistryAm4"/>, the shared AM4-only gate (<c>Am4Gates</c>) and option-TEXT / label resolution
/// (never by index) for FCLK, Power Supply Idle Control, the PBO selector + numeric limits, the Curve Optimizer
/// preset, VDDG/VDDP millivolts and the DDR4 timing clamps.
/// <para>
/// Every ROM is synthetic: one AMI Setup form set, one OneOf (option value = option index, option 0 = OptimalDefault)
/// or one Numeric (EFI_IFR_NUMERIC + 0x5B defaults, width picked from the range) per question. Real-board behaviour
/// (ASUS/MSI/GB/ASRock ROMs) is recorded separately in the project research notes.
/// </para>
/// </summary>
public sealed class Am4RecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";

    private static readonly string[] Am4Ids =
    [
        "uefi.amd-pbo-limits",
        "uefi.amd-am4-fclk",
        "uefi.amd-vddg-vddp-unlock",
        "uefi.amd-am4-curve-optimizer",
        "uefi.amd-dram-timing-clamps",
        "uefi.amd-psi-low-current-idle",
    ];

    /// <summary>Reject text of the shared AM4 gate (Am4Gates.RejectReason).</summary>
    private const string RejectText = "AMD AM4 only";

    private static readonly string[] FclkList = ["Auto", "800MHz", "1800MHz", "1900MHz", "2000MHz"];
    private static readonly string[] PsiMsiOrder = ["Auto", "Low Current Idle", "Typical Current Idle"];   // Auto*, Low, Typical
    private static readonly string[] PsiGbOrder = ["Typical Current Idle", "Low Current Idle", "Auto"];    // Typical, Low, Auto*

    private enum QKind { OneOf, Numeric }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long Min, long Max, long Step, long Default, bool Hidden);

    private static TestQ Q(string varStore, string name, string[] options, bool hidden = false) =>
        new(varStore, name, QKind.OneOf, options, 0, 0, 0, 0, hidden);

    private static TestQ QN(string varStore, string name, long min, long max, long step = 1, long def = 0, bool hidden = false) =>
        new(varStore, name, QKind.Numeric, [], min, max, step, def, hidden);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "am4.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "am4_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Contains(varStore, StringComparison.OrdinalIgnoreCase)));
        Assert.True(q != null, $"question '{name}' ({varStore ?? "any varstore"}) not found. Available: "
                               + string.Join(" | ", img.Setup!.AllQuestions.Select(x => $"{x.Name.Trim()}@{x.VarRef?.VarStoreName}")));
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

    /// <summary>AM4-like Setup model: AM4-only question names, and NO AMD EFS/$PSP directory and NO AMD VarStore
    /// name (the ASUS X470-F 6254 trap: the gate has to accept it on question-name evidence alone). Also carries
    /// AM4-flavoured names that the recipes must NOT match (Intel Z790 'FCLK Frequency for Early Power On',
    /// 'VDDP Standby Voltage', APU 'GFX Curve Optimizer', 'Tvrefdq', 'Gear Down Mode').</summary>
    private static TestQ[] Am4Questions(string[] psiOptions) =>
    [
        Q(Ocmr, "FCLK Frequency", FclkList, hidden: true),
        Q(Ocmr, "FCLK Frequency for Early Power On", ["Disabled", "Enabled"], hidden: true),
        Q(Setup, "Precision Boost Overdrive", ["Auto", "Disabled", "Enabled", "Manual"], hidden: true),
        Q(Setup, "PBO Limits", ["Auto", "Disabled", "Motherboard", "Manual"], hidden: true),
        Q(Ocmr, "PBO Fmax Enhancer", ["Auto", "Disabled", "Enabled"], hidden: true),
        Q(Ocmr, "Platform Thermal Throttle Limit", ["Auto", "Manual"], hidden: true),
        QN(Ocmr, "PPT Limit [W]", 0, 10000, hidden: true),
        QN(Ocmr, "VDDG CCD Voltage", 0, 2000, hidden: true),
        QN(Ocmr, "VDDG IOD Voltage", 0, 2000, hidden: true),
        QN(Setup, "CLDO VDDP Voltage Control", 0, 1550, step: 10, hidden: true),
        QN(Ocmr, "VDDP Standby Voltage", 0, 2000, hidden: true),
        Q(Ocmr, "Curve Optimizer", ["Auto", "All Cores", "Per Core"], hidden: true),
        Q(Ocmr, "All Core Curve Optimizer Sign", ["Positive", "Negative"], hidden: true),
        QN(Ocmr, "All Core Curve Optimizer Magnitude", 0, 30, hidden: true),
        Q(Ocmr, "Core 0 Curve Optimizer Sign", ["Positive", "Negative"], hidden: true),
        Q(Ocmr, "GFX Curve Optimizer", ["Auto", "All Cores"], hidden: true),
        Q(Setup, "Power Supply Idle Control", psiOptions, hidden: true),
        QN(Setup, "tRFC", 0, 990, hidden: true),
        QN(Setup, "tRFC2", 0, 320, hidden: true),
        QN(Setup, "tFAW", 0, 54, hidden: true),
        Q(Ocmr, "Command Rate", ["Auto", "1T", "2T", "Gear Down Mode"], hidden: true),
        QN(Ocmr, "Tvrefdq", 0, 255, hidden: true),
        Q(Ocmr, "Gear Down Mode", ["Auto", "Disabled", "Enabled"], hidden: true),
        Q(Ocmr, "Memory Overclock", ["Disabled", "Enabled"], hidden: true),
    ];

    private static byte[] Am4Rom(string[] psiOptions) => BuildRom(Am4Questions(psiOptions));

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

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
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }
        // EFI_IFR_NUMERIC (0x07): prompt/help/qid/vsid/varinfo, QFlags, size flags (byte 11), then Min/Max/Step.
        // The parser reads exactly those three numbers; the trailing Default of a real IFR numeric is not needed
        // because the Optimal/Failsafe defaults come from 0x5B EFI_IFR_DEFAULT ops.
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
        static byte[] DefaultOp(ushort defaultId, long value, int size)
        {
            // EFI_IFR_DEFAULT: DefaultId u16, then a type-value whose width must match the numeric's width
            // (SetOptimalDefault patches exactly these value bytes).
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
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(0x10 + i), off = (ushort)(0x10 + i);
            // SuppressIf must be a bare 2-byte scope op followed by a separate TRUE expression op (0x46 0x02);
            // FormBrowser only treats 0x0A as a conditional scope when op.Length == 2.
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }
            if (q.Kind == QKind.Numeric)
            {
                int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                         : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                Emit(0x5B, false, DefaultOp(0x0000, q.Default, size)); // Standard -> OptimalDefault
                Emit(0x5B, false, DefaultOp(0x0001, q.Default, size)); // Manufacturing -> FailsafeDefault
                Emit(0x29, false);
            }
            else
            {
                Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                for (int j = 0; j < m.OptIdx.Length; j++)
                    Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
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

    /// <summary>Same ROM wrapped in a minimal AMD EFS/$PSP container so IsAmdPlatform fires (AM5 images look like this).</summary>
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
    public void Am4Recipes_AreRegisteredWithUniqueIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in Am4Ids)
        {
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var r = recipes.First(x => x.Id == id);
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            Assert.True(pr.Parameters.Count >= 2, $"{id} must expose Mode plus at least one recipe parameter");
            Assert.Equal(ModRecipeCategory.Performance, r.Category);
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
        }
    }

    // ---------------------------------------------------------------- gate: positives

    [Fact]
    public void Am4Recipes_ApplicableOnAm4LikeRom_WithTightMatches()
    {
        // Gate proof: this fixture carries NO AMD EFS/$PSP directory and NO AMD CBS/PBS/AOD/AmdSetup VarStore name,
        // yet all six recipes are applicable - the AM4 decision rests on the AM4-only question names alone (exactly
        // the ASUS X470-F 6254 situation, where the EFS/PSP/AMD-VarStore proof is missing).
        byte[] rom = Am4Rom(PsiMsiOrder);

        var pbo = PreviewOf(rom, "uefi.amd-pbo-limits");
        Assert.True(pbo.IsApplicable, pbo.Summary);
        Assert.Contains("Found 5 AM4 PBO limit option(s) (5 hidden/locked", pbo.Summary);
        Assert.Equal(SecuritySeverity.Warning, pbo.RiskLevel);
        Assert.True(pbo.RuntimeCommands.Count == 5, $"expected 5 runtime commands, got {pbo.RuntimeCommands.Count}");
        Assert.Contains("setup_var_cv", pbo.RuntimeCommands[0]);

        var fclk = PreviewOf(rom, "uefi.amd-am4-fclk");
        Assert.True(fclk.IsApplicable, fclk.Summary);
        Assert.Contains("Found 1 AM4 FCLK Frequency option(s) (1 hidden/locked", fclk.Summary);
        Assert.DoesNotContain("FCLK Frequency for Early Power On", Steps(fclk)); // Intel Z790 name never matches

        var vddg = PreviewOf(rom, "uefi.amd-vddg-vddp-unlock");
        Assert.True(vddg.IsApplicable, vddg.Summary);
        Assert.Contains("Found 3 AM4 VDDG/VDDP option(s) (3 hidden/locked", vddg.Summary);
        Assert.DoesNotContain("VDDP Standby Voltage", Steps(vddg)); // standby rail is deliberately excluded

        var co = PreviewOf(rom, "uefi.amd-am4-curve-optimizer");
        Assert.True(co.IsApplicable, co.Summary);
        Assert.Contains("Found 4 AM4 Curve Optimizer option(s) (4 hidden/locked", co.Summary);
        Assert.DoesNotContain("GFX Curve Optimizer", Steps(co)); // APU iGPU curve never matches

        var dram = PreviewOf(rom, "uefi.amd-dram-timing-clamps");
        Assert.True(dram.IsApplicable, dram.Summary);
        Assert.Contains("Found 5 AM4 DDR4 timing option(s) (5 hidden/locked", dram.Summary);
        Assert.DoesNotContain("Tvrefdq", Steps(dram));      // memory-training / agesa-memory-oc territory
        Assert.DoesNotContain("Gear Down Mode", Steps(dram));
        Assert.Contains("Memory Overclock", Steps(dram));   // companion is matched (unlock only)

        var psi = PreviewOf(rom, "uefi.amd-psi-low-current-idle");
        Assert.True(psi.IsApplicable, psi.Summary);
        Assert.Contains("Found 1 AM4 Power Supply Idle Control option(s) (1 hidden/locked", psi.Summary);
        Assert.Equal(SecuritySeverity.Info, psi.RiskLevel);
    }

    // ---------------------------------------------------------------- gate: negatives

    [Fact]
    public void Am4Recipes_RejectedOnAm5LikeRom_EvenWithAm4Names()
    {
        // Same AM4 vocabulary as the positive fixture plus an AM5-only marker (Memory Context Restore) and the AMD
        // EFS/$PSP directory. AM5 firmware ships FCLK Frequency, PPT Limit and Curve Optimizer too, so the gate must
        // reject by platform - not by absence of names.
        byte[] am5 = WrapAmdEfs(BuildRom(
        [
            .. Am4Questions(PsiMsiOrder),
            Q(Ocmr, "Memory Context Restore", ["Auto", "Enabled", "Disabled"], hidden: true),
        ]));

        foreach (string id in Am4Ids)
        {
            var prev = PreviewOf(am5, id);
            Assert.False(prev.IsApplicable, $"{id} must reject an AM5/DDR5 image: {prev.Summary}");
            Assert.Contains(RejectText, prev.Summary);

            var plan = PlanOf(Fresh(am5), id);
            Assert.False(plan.Success, $"{id} must not build a plan on an AM5/DDR5 image");
            Assert.Contains(RejectText, plan.Error ?? "");
        }
    }

    [Fact]
    public void Am4Recipes_RejectedOnIntelHedtEpycAndNeutralRoms()
    {
        // Intel: AM4 names next to Intel-only names (Hyper-Threading) - the Intel marker must win.
        byte[] intel = BuildRom(
            Q(Setup, "Hyper-Threading", ["Disable", "Enable"]),
            Q(Ocmr, "FCLK Frequency", FclkList),
            Q(Setup, "Power Supply Idle Control", PsiMsiOrder));
        // AMD HEDT (TRX40/WRX80): AM4 name + 4-channel DRAM vocabulary.
        byte[] hedt = BuildRom(
            Q(Ocmr, "FCLK Frequency", FclkList),
            Q(Ocmr, "DRAM Current Capability(CHA, CHB, CHC, CHD)", ["Auto", "100%"]));
        // AMD EPYC: AM4 name + server-only SEV control.
        byte[] epyc = BuildRom(
            Q(Ocmr, "FCLK Frequency", FclkList),
            Q(Setup, "SEV Control", ["Disabled", "Enabled"]));
        // No AMD vocabulary at all.
        byte[] neutral = BuildRom(Q(Setup, "Fast Boot", ["Disabled", "Enabled"]));

        foreach (byte[] rom in new[] { intel, hedt, epyc, neutral })
        {
            foreach (string id in Am4Ids)
            {
                var prev = PreviewOf(rom, id);
                Assert.False(prev.IsApplicable, $"{id} must reject this image: {prev.Summary}");
                Assert.Contains(RejectText, prev.Summary);
                Assert.Equal(0, prev.RuntimeCommands.Count);
            }
        }
    }

    // ---------------------------------------------------------------- FCLK

    [Fact]
    public void Am4Fclk_ResolvesByOptionText_NotByIndex()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var prev = PreviewOf(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "1800"));
        Assert.True(prev.IsApplicable, prev.Summary);
        // 1800MHz is option index 2 in this fixture (Auto, 800, 1800 ...), never index 19 / 0x13.
        Assert.Contains("Set 'FCLK Frequency' Optimal & Failsafe default -> 2 (1800MHz)", Steps(prev));
        Assert.Contains("0x1 0x2", Cmds(prev));

        Assert.Equal(2, Def(ApplyAndReload(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "1800")), "FCLK Frequency"));
        Assert.Equal(3, Def(ApplyAndReload(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "1900")), "FCLK Frequency"));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "Auto")), "FCLK Frequency"));

        // 2133 MHz is not an option on this selector -> unlock only, explicit note, default untouched.
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "2133")), "FCLK Frequency"));
        Assert.Contains("no 2133MHz option on this selector", Steps(PreviewOf(rom, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "2133"))));
        // Out-of-range and non-numeric values are refused, never clamped into an option.
        Assert.Contains("outside the 667..4000 MHz range", Steps(PreviewOf(rom, "uefi.amd-am4-fclk", ("Fclk", "9000"))));
        Assert.Contains("neither Auto nor an integer", Steps(PreviewOf(rom, "uefi.amd-am4-fclk", ("Fclk", "abc"))));

        // Boards that expose FCLK as a Numeric take the MHz value directly (no option list involved) and the value
        // is fitted to the IFR range.
        byte[] numeric = BuildRom(
            QN(Ocmr, "FCLK Frequency", 667, 1900, hidden: true),
            Q(Setup, "Power Supply Idle Control", PsiMsiOrder, hidden: true));
        Assert.Equal(1800, Def(ApplyAndReload(numeric, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "1800")), "FCLK Frequency"));
        Assert.Contains("Set 'FCLK Frequency' Optimal & Failsafe default -> 1900 (0x76C)",
            Steps(PreviewOf(numeric, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "2000")))); // 2000 capped to the IFR max 1900
        Assert.Equal(1900, Def(ApplyAndReload(numeric, "uefi.amd-am4-fclk", ("Mode", "Apply"), ("Fclk", "2000")), "FCLK Frequency"));
    }

    // ---------------------------------------------------------------- Power Supply Idle Control

    [Fact]
    public void Am4Psi_ResolvesByLabel_OnBothVendorOptionOrders()
    {
        byte[] msi = Am4Rom(PsiMsiOrder); // Auto*, Low Current Idle, Typical Current Idle
        byte[] gb = Am4Rom(PsiGbOrder);   // Typical Current Idle, Low Current Idle, Auto*

        var prev = PreviewOf(msi, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "TypicalCurrentIdle"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Set 'Power Supply Idle Control' Optimal & Failsafe default -> 2 (Typical Current Idle)", Steps(prev));

        // Same label, different index per vendor: 2 (MSI) vs 0 (GB).
        Assert.Equal(2, Def(ApplyAndReload(msi, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "TypicalCurrentIdle")), "Power Supply Idle Control"));
        Assert.Equal(0, Def(ApplyAndReload(gb, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "TypicalCurrentIdle")), "Power Supply Idle Control"));

        // Default Value = LowCurrentIdle; Auto resolves to the vendor's own Auto index (0 vs 2).
        Assert.Equal(1, Def(ApplyAndReload(msi, "uefi.amd-psi-low-current-idle", ("Mode", "Apply")), "Power Supply Idle Control"));
        Assert.Equal(1, Def(ApplyAndReload(gb, "uefi.amd-psi-low-current-idle", ("Mode", "Apply")), "Power Supply Idle Control"));
        Assert.Equal(0, Def(ApplyAndReload(msi, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "Auto")), "Power Supply Idle Control"));
        Assert.Equal(2, Def(ApplyAndReload(gb, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "Auto")), "Power Supply Idle Control"));
    }

    // ---------------------------------------------------------------- PBO limits

    [Fact]
    public void Am4PboLimits_ResolvesSelectorFmaxThermalAndNumericLimits()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var prev = PreviewOf(rom, "uefi.amd-pbo-limits",
            ("Mode", "Apply"), ("Ppt", "140"), ("ThermalLimit", "90"), ("FmaxEnhancer", "Enabled"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set 'Precision Boost Overdrive' Optimal & Failsafe default -> 3 (Manual)", steps); // selector, by label
        Assert.Contains("Set 'PBO Limits' Optimal & Failsafe default -> 3 (Manual)", steps);
        Assert.Contains("Set 'PBO Fmax Enhancer' Optimal & Failsafe default -> 2 (Enabled)", steps);
        Assert.Contains("Set 'Platform Thermal Throttle Limit' Optimal & Failsafe default -> 1 (Manual)", steps); // sibling flipped to Manual
        Assert.Contains("Set 'PPT Limit [W]' Optimal & Failsafe default -> 140 (0x8C)", steps);

        var after = ApplyAndReload(rom, "uefi.amd-pbo-limits",
            ("Mode", "Apply"), ("Ppt", "140"), ("ThermalLimit", "90"), ("FmaxEnhancer", "Enabled"));
        Assert.Equal(3, Def(after, "Precision Boost Overdrive"));
        Assert.Equal(3, Def(after, "PBO Limits"));
        Assert.Equal(2, Def(after, "PBO Fmax Enhancer"));
        Assert.Equal(1, Def(after, "Platform Thermal Throttle Limit"));
        Assert.Equal(140, Def(after, "PPT Limit [W]"));

        // Limits=Motherboard selects the 'Motherboard' option (index 2), not Manual.
        Assert.Equal(2, Def(ApplyAndReload(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Limits", "Motherboard")), "PBO Limits"));

        // Above the IFR maximum -> capped to it (the preview prints the fitted value), below the minimum -> refused.
        Assert.Contains("Set 'PPT Limit [W]' Optimal & Failsafe default -> 10000 (0x2710)",
            Steps(PreviewOf(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "20000"))));
        Assert.Equal(10000, Def(ApplyAndReload(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "20000")), "PPT Limit [W]"));
        Assert.Contains("below the IFR minimum", Steps(PreviewOf(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "-5"))));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "-5")), "PPT Limit [W]"));

        // A plain 'Precision Boost Overdrive' selector (Auto/Disabled/Enabled, no Manual/Advanced option) is not a
        // PBO-limit control and must not make the recipe applicable on its own.
        var plain = PreviewOf(BuildRom(Q(Setup, "Precision Boost Overdrive", ["Auto", "Disabled", "Enabled"])), "uefi.amd-pbo-limits");
        Assert.False(plain.IsApplicable, plain.Summary);
        Assert.Contains("No AM4 PBO limit option found", plain.Summary);

        // AMD AOD sentinel range (0..0xFFFFFFFF): runtime command only - the IFR default is never rewritten.
        byte[] sentinel = BuildRom(
            Q(Setup, "Power Supply Idle Control", PsiMsiOrder, hidden: true),
            QN(Setup, "PPT Limit", 0, 4294967295L, hidden: true));
        var sentPrev = PreviewOf(sentinel, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "140"));
        Assert.True(sentPrev.IsApplicable, sentPrev.Summary);
        Assert.Contains("Unhide 'PPT Limit' (default unchanged; runtime command exported for current default 140", Steps(sentPrev));
        Assert.Contains("0x8C", Cmds(sentPrev));
        Assert.Equal(0, Def(ApplyAndReload(sentinel, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "140")), "PPT Limit"));
    }

    // ---------------------------------------------------------------- Curve Optimizer

    [Fact]
    public void Am4CurveOptimizer_PresetSetsAllCoresNegativeMagnitude()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var prev = PreviewOf(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Magnitude", "15"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set 'Curve Optimizer' Optimal & Failsafe default -> 1 (All Cores)", steps);
        Assert.Contains("Set 'All Core Curve Optimizer Sign' Optimal & Failsafe default -> 1 (Negative)", steps);
        Assert.Contains("Set 'All Core Curve Optimizer Magnitude' Optimal & Failsafe default -> 15", steps);

        var after = ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Magnitude", "15"));
        Assert.Equal(1, Def(after, "Curve Optimizer"));
        Assert.Equal(1, Def(after, "All Core Curve Optimizer Sign"));
        Assert.Equal(15, Def(after, "All Core Curve Optimizer Magnitude"));
        Assert.Equal(0, Def(after, "Core 0 Curve Optimizer Sign")); // per-core stays unlock-only
        Assert.Equal(0, Def(after, "GFX Curve Optimizer"));         // APU iGPU never matched

        // Preset=AllCorePos flips the sign; Preset=UnlockOnly and Mode=UnlockOnly leave every default alone.
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Preset", "AllCorePos"), ("Magnitude", "10")), "All Core Curve Optimizer Sign"));
        Assert.Equal(10, Def(ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Preset", "AllCorePos"), ("Magnitude", "10")), "All Core Curve Optimizer Magnitude"));
        var unlockPreset = ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Preset", "UnlockOnly"));
        Assert.Equal(0, Def(unlockPreset, "Curve Optimizer"));
        Assert.Equal(0, Def(unlockPreset, "All Core Curve Optimizer Sign"));
        Assert.Equal(0, Def(unlockPreset, "All Core Curve Optimizer Magnitude"));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer"), "Curve Optimizer"));

        // Magnitude above the IFR maximum (30) is skipped with a note, never clamped into a valid offset.
        Assert.Contains("above the IFR maximum 30 - skipped",
            Steps(PreviewOf(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Magnitude", "40"))));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Magnitude", "40")), "All Core Curve Optimizer Magnitude"));
        Assert.Contains("Magnitude 'abc' is not an integer",
            Steps(PreviewOf(rom, "uefi.amd-am4-curve-optimizer", ("Mode", "Apply"), ("Magnitude", "abc"))));
    }

    // ---------------------------------------------------------------- VDDG / VDDP

    [Fact]
    public void Am4VddgVddp_AppliesMillivolts_AndAlignsToTheIfrStep()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var prev = PreviewOf(rom, "uefi.amd-vddg-vddp-unlock", ("Mode", "Apply"), ("VddgCcd", "1000"), ("Vddp", "1005"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set 'VDDG CCD Voltage' Optimal & Failsafe default -> 1000", steps);
        Assert.Contains("Set 'CLDO VDDP Voltage Control' Optimal & Failsafe default -> 1010 (0x3F2)", steps); // 1005 aligned to the 0..1550 step-10 rail

        var after = ApplyAndReload(rom, "uefi.amd-vddg-vddp-unlock", ("Mode", "Apply"), ("VddgCcd", "1000"), ("Vddp", "1005"));
        Assert.Equal(1000, Def(after, "VDDG CCD Voltage"));
        Assert.Equal(1010, Def(after, "CLDO VDDP Voltage Control"));
        Assert.Equal(0, Def(after, "VDDG IOD Voltage"));     // not requested -> unlock only
        Assert.Equal(0, Def(after, "VDDP Standby Voltage")); // excluded control stays untouched

        // VDDG IOD uses its own parameter; a value above the IFR maximum is capped to it.
        var after2 = ApplyAndReload(rom, "uefi.amd-vddg-vddp-unlock", ("Mode", "Apply"), ("VddgIod", "1100"), ("VddgCcd", "3000"));
        Assert.Equal(1100, Def(after2, "VDDG IOD Voltage"));
        Assert.Equal(2000, Def(after2, "VDDG CCD Voltage"));
    }

    // ---------------------------------------------------------------- DDR4 timing clamps

    [Fact]
    public void Am4DramTimingClamps_AppliesTrfcTfawAndCommandRate_LeavesTrfc2Alone()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var prev = PreviewOf(rom, "uefi.amd-dram-timing-clamps",
            ("Mode", "Apply"), ("Trfc", "560"), ("Tfaw", "16"), ("CommandRate", "2T"));
        Assert.True(prev.IsApplicable, prev.Summary);
        string steps = Steps(prev);
        Assert.Contains("Set 'tRFC' Optimal & Failsafe default -> 560", steps);
        Assert.Contains("Set 'tFAW' Optimal & Failsafe default -> 16", steps);
        Assert.Contains("Set 'Command Rate' Optimal & Failsafe default -> 2 (2T)", steps);
        Assert.DoesNotContain("Set 'tRFC2'", steps);             // tRFC2/tRFC4 are never derived from Trfc
        Assert.DoesNotContain("Set 'Memory Overclock'", steps);  // companion is unlock only

        var after = ApplyAndReload(rom, "uefi.amd-dram-timing-clamps",
            ("Mode", "Apply"), ("Trfc", "560"), ("Tfaw", "16"), ("CommandRate", "2T"));
        Assert.Equal(560, Def(after, "tRFC"));
        Assert.Equal(16, Def(after, "tFAW"));
        Assert.Equal(2, Def(after, "Command Rate"));
        Assert.Equal(0, Def(after, "tRFC2"));
        Assert.Equal(0, Def(after, "Memory Overclock"));

        // CommandRate resolves the option label: 'Gear Down Mode' = index 3, Auto = 0; Trfc is capped to the IFR max.
        Assert.Equal(3, Def(ApplyAndReload(rom, "uefi.amd-dram-timing-clamps", ("Mode", "Apply"), ("CommandRate", "GearDown")), "Command Rate"));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-dram-timing-clamps", ("Mode", "Apply"), ("CommandRate", "Auto")), "Command Rate"));
        Assert.Equal(990, Def(ApplyAndReload(rom, "uefi.amd-dram-timing-clamps", ("Mode", "Apply"), ("Trfc", "5000")), "tRFC"));
        Assert.Contains("CommandRate '4T' must be Keep, Auto, 1T, 2T or GearDown",
            Steps(PreviewOf(rom, "uefi.amd-dram-timing-clamps", ("CommandRate", "4T"))));
    }

    // ---------------------------------------------------------------- unlock-only default

    [Fact]
    public void Am4Recipes_DefaultModeIsUnlockOnly_AndLeavesEveryDefaultUntouched()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var fclk = PreviewOf(rom, "uefi.amd-am4-fclk");
        Assert.True(fclk.IsApplicable, fclk.Summary);
        Assert.Contains("Mode=UnlockOnly", fclk.Summary);
        Assert.True(fclk.RuntimeCommands.Count == 1, $"expected 1 runtime command, got {fclk.RuntimeCommands.Count}");
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x10", fclk.RuntimeCommands[0]);
        Assert.Contains("Unhide 'FCLK Frequency'", Steps(fclk));

        foreach (string id in Am4Ids)
        {
            var img = Fresh(rom);
            var plan = PlanOf(img, id); // no parameters -> Mode=UnlockOnly
            Assert.True(plan.Success, $"{id}: {plan.Error ?? plan.Summary}");
            Assert.True(plan.RuntimeCommands.Count > 0, $"{id} must export runtime commands in UnlockOnly mode");
            var built = img.Rebuild(plan.Plan);
            Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
            var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "am4_after.rom",
                new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
            foreach (var q in after.Setup!.AllQuestions)
            {
                if (q.OptimalDefault.HasValue)
                    Assert.Equal(0L, q.OptimalDefault.Value);
            }
        }
    }

    // ---------------------------------------------------------------- bad parameter values

    [Fact]
    public void Am4Recipes_RejectUnknownParameterValues_WithoutTouchingDefaults()
    {
        byte[] rom = Am4Rom(PsiMsiOrder);
        var psi = PreviewOf(rom, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "Bogus"));
        Assert.True(psi.IsApplicable, psi.Summary);
        Assert.Contains("must be LowCurrentIdle, TypicalCurrentIdle or Auto", Steps(psi));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-psi-low-current-idle", ("Mode", "Apply"), ("Value", "Bogus")), "Power Supply Idle Control"));

        var pbo = PreviewOf(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "lots"));
        Assert.Contains("Ppt 'lots' is not an integer", Steps(pbo));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-pbo-limits", ("Mode", "Apply"), ("Ppt", "lots")), "PPT Limit [W]"));

        var vddg = PreviewOf(rom, "uefi.amd-vddg-vddp-unlock", ("Mode", "Apply"), ("Vddp", "high"));
        Assert.Contains("Vddp 'high' is not an integer mV value", Steps(vddg));
        Assert.Equal(0, Def(ApplyAndReload(rom, "uefi.amd-vddg-vddp-unlock", ("Mode", "Apply"), ("Vddp", "high")), "CLDO VDDP Voltage Control"));
    }
}
