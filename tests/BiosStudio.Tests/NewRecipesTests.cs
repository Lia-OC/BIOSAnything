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
/// Memory-OC recipe wave 1 (research/memory-oc-community-methods.md §4): applicability gating and
/// option-text resolution for uefi.intel-odt-rtt-ddr5, uefi.intel-sa-gv-fixed, uefi.intel-xmp-variant,
/// uefi.intel-ddr5-training-policy, uefi.amd-am5-training-policy and uefi.x299-w790-rebar-unhide.
/// Every ROM is synthetic: one AMI Setup form set, one OneOf per question, option value = option index,
/// option 0 = OptimalDefault.
/// </summary>
public sealed class NewRecipesTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string SaSetup = "SaSetup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";

    private sealed record TestQ(string VarStore, string Name, string Help, string[] Options, bool Hidden = false);

    private static TestQ Q(string varStore, string name, string[] options, string help = "", bool hidden = false) =>
        new(varStore, name, help, options, hidden);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "wave1.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "wave1_after.rom",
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

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params TestQ[] questions) => BuildRomCore(false, questions);

    /// <summary>DDR5 desktop fixture: also adds the LGA1700 SiInitPreMemFsp PEIM (D9117BD7) marker FFS that the
    /// tightened uefi.intel-ddr5-training-policy gate (DDR5 desktop only) requires.</summary>
    private static byte[] BuildRomDdr5(params TestQ[] questions) => BuildRomCore(true, questions);

    private static byte[] BuildRomCore(bool includeDdr5Fsp, TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Wave1 Setup", "Advanced" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            int hi = strs.Count; strs.Add(q.Help);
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

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            Guid g = vn.Equals("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase)
                ? UefiGuids.SocketMemoryConfigGuid
                : new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32");
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            g.TryWriteBytes(vs.AsSpan(0, 16));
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
            if (q.Hidden) Emit(0x0A, true, new byte[] { 0x46, 0x02 }); // SuppressIf TRUE
            Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), (ushort)(0x10 + i), VsId(q.VarStore), (ushort)(0x10 + i)));
            for (int j = 0; j < m.OptIdx.Length; j++)
                Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
            Emit(0x29, false);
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
        if (includeDdr5Fsp)
        {
            int fspOff = 0x48 + ((setupFfs.Length + 7) & ~7);
            byte[] fspFfs = FfRebuilder.BuildFfsFile(new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC"), 0x06,
                new byte[] { 0x00, 0x10, 0x00, 0x00 }, 0x10, "SiInitPreMemFsp");
            Buffer.BlockCopy(fspFfs, 0, fv, fspOff, fspFfs.Length);
        }
        return fv;
    }

    /// <summary>Same ROM wrapped in a minimal AMD EFS/$PSP container so IsAmdPlatform / IsAm5Platform fire.</summary>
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

    [Fact]
    public void Wave1_Recipes_AreRegisteredWithUniqueIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var id in new[]
                 {
                     "uefi.intel-odt-rtt-ddr5", "uefi.intel-sa-gv-fixed", "uefi.intel-xmp-variant",
                     "uefi.intel-ddr5-training-policy", "uefi.amd-am5-training-policy", "uefi.x299-w790-rebar-unhide",
                 })
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");

        foreach (var id in new[] { "uefi.intel-odt-rtt-ddr5", "uefi.intel-sa-gv-fixed", "uefi.intel-xmp-variant", "uefi.intel-ddr5-training-policy", "uefi.amd-am5-training-policy" })
        {
            var r = (IParameterizedModRecipe)recipes.First(x => x.Id == id);
            Assert.True(r.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            Assert.True(r.Parameters.Any(p => p.Key == "Preset"), $"{id} must expose a Preset parameter");
        }
    }

    // ---------------------------------------------------------------- 1. uefi.intel-odt-rtt-ddr5

    private static readonly string[] AsusOhm = ["Auto", "Disabled", "34 ohm", "40 ohm", "48 ohm", "60 ohm", "80 ohm", "120 ohm", "240 ohm"];
    private static readonly string[] AsusClock = ["Auto", "0 DRAM Clock", "34 DRAM Clock", "40 DRAM Clock", "48 DRAM Clock"];

    private static byte[] OdtRom() => BuildRom(
        Q(Ocmr, "RTT WR", AsusOhm),
        Q(Ocmr, "RTT NOM RD", AsusOhm),
        Q(Ocmr, "RTT NOM WR", AsusOhm),
        Q(Ocmr, "RTT PARK", AsusClock),
        Q(Ocmr, "RTT PARK DQS", AsusClock),
        Q(Ocmr, "Pull-up Output Driver Impedance", ["Auto", "34 ohm", "40 ohm", "48 ohm"]),
        Q(Ocmr, "Pull-down Output Driver Impedance", ["Auto", "34 ohm", "40 ohm", "48 ohm"]),
        Q(Ocmr, "GroupA CA ODT", ["Auto", "Disabled", "40 ohm", "60 ohm", "80 ohm"]),
        Q(Ocmr, "GroupB CA ODT", ["Auto", "Disabled", "40 ohm", "60 ohm", "80 ohm"]),
        Q(Ocmr, "Dimm0 RttWr", ["Auto", "Disabled", "40 ohm"]));   // per-DIMM view: must NOT match

    [Fact]
    public void IntelOdtRttDdr5_ResolvesOhmByText_AcrossCopies()
    {
        byte[] rom = OdtRom();
        var prev = PreviewOf(rom, "uefi.intel-odt-rtt-ddr5");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 9", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.RuntimeCommands.Count == 9, $"expected 9 runtime commands, got {prev.RuntimeCommands.Count}");
        Assert.Contains("setup_var_cv", prev.RuntimeCommands[0]);

        var after = ApplyAndReload(rom, "uefi.intel-odt-rtt-ddr5", ("Mode", "Apply")); // Preset default = Ocn8600
        Assert.Equal(3, Def(after, "RTT WR"));            // 40 ohm
        Assert.Equal(3, Def(after, "RTT NOM RD"));        // 40 ohm
        Assert.Equal(2, Def(after, "RTT NOM WR"));        // 34 ohm
        Assert.Equal(2, Def(after, "RTT PARK"));          // 34 DRAM Clock
        Assert.Equal(2, Def(after, "RTT PARK DQS"));      // 34 DRAM Clock
        Assert.Equal(3, Def(after, "Pull-up Output Driver Impedance"));   // 48 ohm
        Assert.Equal(2, Def(after, "Pull-down Output Driver Impedance")); // 40 ohm
        Assert.Equal(2, Def(after, "GroupA CA ODT"));     // 40 ohm
        Assert.Equal(3, Def(after, "GroupB CA ODT"));     // 60 ohm
        Assert.Equal(0, Def(after, "Dimm0 RttWr"));       // untouched
    }

    [Fact]
    public void IntelOdtRttDdr5_PaktPreset_LeavesRonAndCaOdtAlone_AndAutoResets()
    {
        byte[] rom = OdtRom();
        var after = ApplyAndReload(rom, "uefi.intel-odt-rtt-ddr5", ("Mode", "Apply"), ("Preset", "Pakt8000"));
        Assert.Equal(3, Def(after, "RTT WR"));
        Assert.Equal(2, Def(after, "RTT PARK"));
        Assert.Equal(0, Def(after, "Pull-up Output Driver Impedance")); // untouched
        Assert.Equal(0, Def(after, "GroupB CA ODT"));                   // untouched

        // Auto preset resets every matched item back to Auto (value 0 in this ROM).
        var reset = ApplyAndReload(rom, "uefi.intel-odt-rtt-ddr5", ("Mode", "Apply"), ("Preset", "Auto"));
        Assert.Equal(0, Def(reset, "RTT WR"));
        Assert.Equal(0, Def(reset, "GroupB CA ODT"));
    }

    [Fact]
    public void IntelOdtRttDdr5_RejectedOnAmdAndWithoutRttKnobs()
    {
        var amd = PreviewOf(WrapAmdEfs(OdtRom()), "uefi.intel-odt-rtt-ddr5");
        Assert.False(amd.IsApplicable, amd.Summary);

        var noRtt = PreviewOf(BuildRom(Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"])), "uefi.intel-odt-rtt-ddr5");
        Assert.False(noRtt.IsApplicable, noRtt.Summary);
    }

    [Fact]
    public void IntelOdtRttDdr5_AndTrainingPolicy_RejectedOnHedtDesyncedBoards()
    {
        // X299/W790/C621 carry SocketMemoryConfig and a string-desynced label table -> text-resolved presets
        // must stay away (uefi.hedt-purley-memory-oc owns those boards).
        byte[] hedt = BuildRom(
            Q(Ocmr, "RTT WR", AsusOhm),
            Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"]),
            Q("SocketMemoryConfig", "Command Timing", ["Auto", "1N", "2N"]));
        foreach (var id in new[] { "uefi.intel-odt-rtt-ddr5", "uefi.intel-ddr5-training-policy" })
        {
            var prev = PreviewOf(hedt, id);
            Assert.False(prev.IsApplicable, $"{id} must reject HEDT: {prev.Summary}");
        }
    }

    // ---------------------------------------------------------------- 2. uefi.intel-sa-gv-fixed

    private static byte[] SaGvRom() => BuildRom(
        Q(SaSetup, "SA GV", ["Enabled", "Disabled", "Fixed to 1st Point", "Fixed to 2nd Point", "Fixed to 3rd Point", "Fixed to 4th Point"]),
        Q(SaSetup, "SAGV", ["Enabled", "Disabled", "Auto"]));

    [Fact]
    public void IntelSaGvFixed_DisabledAndFixedPointPresets()
    {
        byte[] rom = SaGvRom();
        var prev = PreviewOf(rom, "uefi.intel-sa-gv-fixed");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2", prev.Summary);

        var after = ApplyAndReload(rom, "uefi.intel-sa-gv-fixed", ("Mode", "Apply")); // Preset default = Disabled
        Assert.Equal(1, Def(after, "SA GV", SaSetup));   // Disabled
        Assert.Equal(1, Def(after, "SAGV", SaSetup));    // Disabled

        var fixed2 = ApplyAndReload(rom, "uefi.intel-sa-gv-fixed", ("Mode", "Apply"), ("Preset", "Fixed2nd"));
        Assert.Equal(3, Def(fixed2, "SA GV", SaSetup));  // Fixed to 2nd Point
        Assert.Equal(1, Def(fixed2, "SAGV", SaSetup));   // no fixed points on this copy -> Disabled fallback

        var enabled = ApplyAndReload(rom, "uefi.intel-sa-gv-fixed", ("Mode", "Apply"), ("Preset", "Enabled"));
        Assert.Equal(0, Def(enabled, "SA GV", SaSetup));
    }

    [Fact]
    public void IntelSaGvFixed_RejectedOnAmdAndWithoutKnob()
    {
        var amd = PreviewOf(WrapAmdEfs(SaGvRom()), "uefi.intel-sa-gv-fixed");
        Assert.False(amd.IsApplicable, amd.Summary);

        var none = PreviewOf(BuildRom(Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"])), "uefi.intel-sa-gv-fixed");
        Assert.False(none.IsApplicable, none.Summary);
    }

    // ---------------------------------------------------------------- 3. uefi.intel-xmp-variant

    private static readonly string[] AsusTuner =
        ["Auto", "Manual", "XMP I", "XMP II", "XMP Tweaked", "D.O.C.P. I", "D.O.C.P. II", "D.O.C.P. Tweaked", "AEMP II", "ROG Certified", "ROG Mode"];

    private static byte[] XmpAsusRom() => BuildRom(
        Q(Ocmr, "Ai Overclock Tuner", AsusTuner),
        Q(Ocmr, "  XMP", ["Profile #1", "Profile #2", "Profile #3"]));

    private static byte[] XmpGbRom() => BuildRom(
        Q(Setup, "Extreme Memory Profile(XMP)", ["Disabled", "Profile 1", "Profile 2", "Profile 3", "User Profile 1", "User Profile 2"]));

    [Fact]
    public void IntelXmpVariant_SelectsAsusAndGbVariantsByText()
    {
        byte[] asus = XmpAsusRom();
        var prev = PreviewOf(asus, "uefi.intel-xmp-variant");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1", prev.Summary); // only Ai Overclock Tuner, never the '  XMP' sub-selector

        Assert.Equal(4, Def(ApplyAndReload(asus, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "XmpTweaked")), "Ai Overclock Tuner"));
        Assert.Equal(3, Def(ApplyAndReload(asus, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Xmp2")), "Ai Overclock Tuner"));
        // "XMP I" must resolve to the exact option, not to "XMP II" via a contains match.
        Assert.Equal(2, Def(ApplyAndReload(asus, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Xmp1")), "Ai Overclock Tuner"));
        Assert.Equal(9, Def(ApplyAndReload(asus, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "RogCertified")), "Ai Overclock Tuner"));
        Assert.Equal(8, Def(ApplyAndReload(asus, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Aemp2")), "Ai Overclock Tuner"));

        byte[] gb = XmpGbRom();
        Assert.Equal(2, Def(ApplyAndReload(gb, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Xmp2")), "Extreme Memory Profile(XMP)"));
        Assert.Equal(1, Def(ApplyAndReload(gb, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Xmp1")), "Extreme Memory Profile(XMP)"));
        Assert.Equal(0, Def(ApplyAndReload(gb, "uefi.intel-xmp-variant", ("Mode", "Apply"), ("Preset", "Auto")), "Extreme Memory Profile(XMP)"));
    }

    [Fact]
    public void IntelXmpVariant_RejectedOnAmd()
    {
        var amd = PreviewOf(WrapAmdEfs(XmpAsusRom()), "uefi.intel-xmp-variant");
        Assert.False(amd.IsApplicable, amd.Summary);
    }

    // ---------------------------------------------------------------- 4. uefi.intel-ddr5-training-policy

    private static byte[] TrainingPolicyRom() => BuildRomDdr5(
        // DDR5 desktop vocabulary marker required by the tightened gate (DDR5-only since the
        // applicability audit; the question itself does not match the training-knob pattern).
        Q(SaSetup, "DDR5 Refresh Rate", ["Auto", "1x", "2x"]),
        Q(Setup, "Fast Boot", ["Enabled", "Disabled"], "Enables or disables the Windows 10 Fast Boot feature."),
        Q(SaSetup, "Fast Boot", ["Enabled", "Disabled"], "Enable/Disable fast path thru the MRC"),
        Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"]),
        Q(SaSetup, "Early Command Training", ["Enabled", "Disabled"]),
        Q(SaSetup, "Late Command Training", ["Disabled", "Enabled"]),
        Q(SaSetup, "Command Voltage Centering", ["Enabled", "Disabled"]),
        Q(SaSetup, "Early Write Time Centering 2D", ["Enabled", "Disabled"]),
        Q(SaSetup, "Early Read Time Centering 2D", ["Enabled", "Disabled"]),
        Q(SaSetup, "Turn Around Timing Training", ["Enabled", "Disabled"]),
        Q(Ocmr, "Turn Around Timing Optimization", ["Auto", "Disabled", "Enabled"]),
        Q(SaSetup, "Rank Margin Tool", ["Enabled", "Disabled"]),
        Q(SaSetup, "Rank Margin Tool Per Bit", ["Enabled", "Disabled"]),
        Q(SaSetup, "Vddq Training", ["Enabled", "Disabled"]),
        Q(SaSetup, "Memory Test", ["Enabled", "Disabled"]),
        Q(SaSetup, "SenseAmp Offset Training", ["Auto", "Enabled", "Disabled"]),
        Q(SaSetup, "Margin Check Limit", ["Both", "L1", "L2", "Disabled"]));

    [Fact]
    public void IntelDdr5TrainingPolicy_MaxFrequency_SkipsBootFastBoot_AndKeepsUnlisted()
    {
        byte[] rom = TrainingPolicyRom();
        var prev = PreviewOf(rom, "uefi.intel-ddr5-training-policy");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 15", prev.Summary); // 16 questions minus the boot-menu Fast Boot
        Assert.False(prev.Summary.Contains("(Setup)"), prev.Summary);

        var after = ApplyAndReload(rom, "uefi.intel-ddr5-training-policy", ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "Fast Boot", SaSetup));            // MRC fast path Disabled
        Assert.Equal(0, Def(after, "Fast Boot", Setup));              // boot Fast Boot untouched
        Assert.Equal(1, Def(after, "MRC Fast Boot"));                 // Disabled
        Assert.Equal(1, Def(after, "Early Command Training"));        // Disabled
        Assert.Equal(1, Def(after, "Late Command Training"));         // Enabled
        Assert.Equal(1, Def(after, "Command Voltage Centering"));     // Disabled
        Assert.Equal(1, Def(after, "Early Write Time Centering 2D")); // Disabled
        Assert.Equal(1, Def(after, "Early Read Time Centering 2D"));  // Disabled
        Assert.Equal(1, Def(after, "Turn Around Timing Training"));   // Disabled
        Assert.Equal(1, Def(after, "Turn Around Timing Optimization")); // Disabled (Z890 rename)
        Assert.Equal(1, Def(after, "Rank Margin Tool"));              // Disabled
        Assert.Equal(1, Def(after, "Rank Margin Tool Per Bit"));      // Disabled
        Assert.Equal(1, Def(after, "Vddq Training"));                 // Disabled
        Assert.Equal(1, Def(after, "Memory Test"));                   // Disabled
        Assert.Equal(0, Def(after, "SenseAmp Offset Training"));      // kept (Auto)
        Assert.Equal(0, Def(after, "Margin Check Limit"));            // kept (Both)
    }

    [Fact]
    public void IntelDdr5TrainingPolicy_Daily_OnlyReEnablesFastBoot()
    {
        byte[] rom = TrainingPolicyRom();
        var after = ApplyAndReload(rom, "uefi.intel-ddr5-training-policy", ("Mode", "Apply"), ("Preset", "Daily"));
        Assert.Equal(0, Def(after, "Fast Boot", SaSetup));   // Enabled
        Assert.Equal(0, Def(after, "MRC Fast Boot"));        // Enabled
        Assert.Equal(0, Def(after, "Early Command Training")); // kept as shipped (Enabled)
        Assert.Equal(0, Def(after, "Late Command Training"));  // kept as shipped (Disabled)
    }

    [Fact]
    public void IntelDdr5TrainingPolicy_RejectedOnAmd()
    {
        var amd = PreviewOf(WrapAmdEfs(TrainingPolicyRom()), "uefi.intel-ddr5-training-policy");
        Assert.False(amd.IsApplicable, amd.Summary);
    }

    // ---------------------------------------------------------------- 5. uefi.amd-am5-training-policy

    private static byte[] Am5TrainingRom() => BuildRom(
        Q(Ocmr, "DDR5 Nitro Mode", ["Auto", "Enabled", "Disabled"]),
        Q(Ocmr, "  DDR5 Robust Training Mode", ["Auto", "Enabled", "Disabled"]),
        Q(Ocmr, "  Nitro RX Data", ["Auto", "1", "2", "Disabled"]),
        Q(Ocmr, "  Nitro TX Data", ["Auto", "0", "1", "2", "3", "Disabled"]),
        Q(Ocmr, "  Nitro Control Line", ["Auto", "1", "2", "Disabled"]),
        Q(Ocmr, "  Nitro Rx Burst Length", ["Auto", "1x", "2x", "4x", "8x"]),
        Q(Ocmr, "  Nitro Tx Burst Length", ["Auto", "1x", "2x", "4x", "8x"]),
        Q(Ocmr, "DFE Read Training", ["Auto", "Enabled", "Disabled"]),
        Q(Ocmr, "Power Down Enable", ["Disabled", "Enabled", "Auto"]),
        Q(Ocmr, "Gear Down Mode", ["Auto", "Disabled", "Enabled"]),
        Q(Ocmr, "Memory Context Restore", ["Auto", "Enabled", "Disabled"]),
        Q(Ocmr, "DDR Training Runtime Reduction", ["Disabled", "Enabled", "Auto"]),
        Q(Ocmr, "RX2D_DFE", ["Auto", "Disabled", "Enabled"]),
        Q(Ocmr, "TX2D_DFE", ["Auto", "Disabled", "Enabled"]),
        // AGESA AOD spelling (AodSetupStx / AodSetupRpl): "Enable"/"Disable", not "Enabled"/"Disabled".
        Q("AodSetupStx", "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"]),
        Q("AodSetupStx", "Memory Context Restore", ["Auto", "Enable", "Disable"]));

    [Fact]
    public void Am5TrainingPolicy_TrainingPreset_SetsNitroFamily()
    {
        byte[] rom = WrapAmdEfs(Am5TrainingRom());
        var prev = PreviewOf(rom, "uefi.amd-am5-training-policy");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 16", prev.Summary);

        var after = ApplyAndReload(rom, "uefi.amd-am5-training-policy", ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "DDR5 Nitro Mode"));             // Enabled
        Assert.Equal(1, Def(after, "DDR5 Nitro Mode", "AodSetupStx"));   // "Enable" spelling
        Assert.Equal(2, Def(after, "Memory Context Restore", "AodSetupStx")); // "Disable" spelling
        Assert.Equal(1, Def(after, "DDR5 Robust Training Mode"));   // Enabled (name has leading spaces)
        Assert.Equal(1, Def(after, "Nitro RX Data"));               // option "1"
        Assert.Equal(3, Def(after, "Nitro TX Data"));               // option "2"
        Assert.Equal(1, Def(after, "Nitro Control Line"));          // option "1"
        Assert.Equal(4, Def(after, "Nitro Rx Burst Length"));       // 8x
        Assert.Equal(4, Def(after, "Nitro Tx Burst Length"));       // 8x
        Assert.Equal(1, Def(after, "DFE Read Training"));           // Enabled
        Assert.Equal(0, Def(after, "Power Down Enable"));           // Disabled
        Assert.Equal(1, Def(after, "Gear Down Mode"));              // Disabled (ASUS numbers it 0x1)
        Assert.Equal(2, Def(after, "Memory Context Restore"));      // Disabled
        Assert.Equal(0, Def(after, "DDR Training Runtime Reduction")); // Disabled
        Assert.Equal(0, Def(after, "RX2D_DFE"));                    // kept (Auto)
        Assert.Equal(0, Def(after, "TX2D_DFE"));                    // kept (Auto)
    }

    [Fact]
    public void Am5TrainingPolicy_DailyPreset_EnablesMcrAndPowerDown()
    {
        byte[] rom = WrapAmdEfs(Am5TrainingRom());
        var after = ApplyAndReload(rom, "uefi.amd-am5-training-policy", ("Mode", "Apply"), ("Preset", "Daily"));
        Assert.Equal(1, Def(after, "Memory Context Restore")); // Enabled
        Assert.Equal(1, Def(after, "Power Down Enable"));      // Enabled
        Assert.Equal(0, Def(after, "DDR5 Nitro Mode"));        // kept (Auto)
        Assert.Equal(0, Def(after, "Gear Down Mode"));         // kept (Auto)
    }

    [Fact]
    public void Am5TrainingPolicy_RejectedOnIntelAndAm4()
    {
        var intel = PreviewOf(TrainingPolicyRom(), "uefi.amd-am5-training-policy");
        Assert.False(intel.IsApplicable, intel.Summary);

        byte[] am4 = WrapAmdEfs(BuildRom(
            Q(Setup, "CPU SOC Voltage", ["Auto", "Manual mode", "Offset mode"]),
            Q(Setup, "MRC Fast Boot", ["Enabled", "Disabled"])));
        var am4Prev = PreviewOf(am4, "uefi.amd-am5-training-policy");
        Assert.False(am4Prev.IsApplicable, am4Prev.Summary);
        // ...and the Intel-only recipes must reject the AMD boards.
        Assert.False(PreviewOf(am4, "uefi.intel-sa-gv-fixed").IsApplicable);
        Assert.False(PreviewOf(am4, "uefi.intel-xmp-variant").IsApplicable);
    }

    // ---------------------------------------------------------------- 6. uefi.x299-w790-rebar-unhide

    private static byte[] X299ReBarRom(bool hidden = true) => BuildRom(
        Q(Setup, "Hyper-Threading", ["Enabled", "Disabled"]),
        Q("PCI_COMMON", "Re-Size BAR Support", ["CD/DVD Drive", "PCMCIA Device"], hidden: hidden),
        Q("SocketMemoryConfig", "Command Timing", ["Auto", "1N", "2N"]));

    private static byte[] W790ReBarRom() => BuildRom(
        Q("IntelSetup", "PCIe Resizable BAR Support", ["CPU4_DIMM_H1_AssetTag", "CPU4_DIMM_G2_AssetTag"]),
        Q("SocketMemoryConfig", "Command Timing", ["Auto", "1N", "2N"]));

    private static byte[] ConsumerReBarRom() => BuildRom(
        Q(Setup, "Re-Size BAR Support", ["Disabled", "Enabled"]),
        Q(Setup, "Above 4G Decoding", ["Disabled", "Enabled"]));

    [Fact]
    public void HedtReBarUnhide_X299_UnhidesAndEnablesByValue()
    {
        byte[] rom = X299ReBarRom();
        var prev = PreviewOf(rom, "uefi.x299-w790-rebar-unhide");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("QID 0x0011", prev.Summary); // qid 0x10 + question index 1
        Assert.Contains("PCI_COMMON", prev.Summary);
        Assert.True(prev.RuntimeCommands.Count == 1, $"expected 1 runtime command, got {prev.RuntimeCommands.Count}");
        Assert.True(prev.Warnings.Any(w => w.Contains("CSM", StringComparison.OrdinalIgnoreCase)), "CSM warning missing");

        var img = Fresh(rom);
        var res = PlanOf(img, "uefi.x299-w790-rebar-unhide");
        Assert.True(res.Success, res.Error ?? "");
        var q = Find(img, "Re-Size BAR Support", "PCI_COMMON");
        Assert.Equal(SetupVisibility.Normal, q.Visibility); // SuppressIf TRUE spliced away
        Assert.Equal(1, q.OptimalDefault);                  // resolved by value: 0/1 OneOf -> non-zero option

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"rebuild failed: {built.Error}");
        var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "rebar_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Equal(1, Def(after, "Re-Size BAR Support", "PCI_COMMON"));
    }

    [Fact]
    public void HedtReBarUnhide_W790_AndUnlockOnlyMode()
    {
        byte[] w790 = W790ReBarRom();
        var prev = PreviewOf(w790, "uefi.x299-w790-rebar-unhide");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("resolved by value")), string.Join(" | ", prev.PlannedSteps));
        Assert.Equal(1, Def(ApplyAndReload(w790, "uefi.x299-w790-rebar-unhide"), "PCIe Resizable BAR Support"));

        // UnlockOnly leaves the default at 0 and only exports the runtime command.
        byte[] x299 = X299ReBarRom(hidden: false);
        var prevUnlock = PreviewOf(x299, "uefi.x299-w790-rebar-unhide", ("Mode", "UnlockOnly"));
        Assert.True(prevUnlock.IsApplicable, prevUnlock.Summary);
        Assert.Equal(0, Def(ApplyAndReload(x299, "uefi.x299-w790-rebar-unhide", ("Mode", "UnlockOnly")), "Re-Size BAR Support", "PCI_COMMON"));
    }

    [Fact]
    public void HedtReBarUnhide_RejectedOnConsumerBoard()
    {
        var consumer = PreviewOf(ConsumerReBarRom(), "uefi.x299-w790-rebar-unhide");
        Assert.False(consumer.IsApplicable, consumer.Summary);
    }

}
