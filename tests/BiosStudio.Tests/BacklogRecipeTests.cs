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
/// Backlog recipe wave (research/recipe-backlog-2026-12-26.md B01/B05/B06/B08/B09): registration,
/// platform gates, parameter metadata/validation and label resolution for the five recipes in
/// Recipes\RecipeRegistryBacklog.cs. Synthetic ROMs: one AMI Setup form set, OneOf questions
/// (option value = option index, option 0 = optimal default) and Numeric questions
/// (EFI_IFR_NUMERIC + EFI_IFR_DEFAULT 0x5B so defaults are rewritable).
/// </summary>
public sealed class BacklogRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string SaSetup = "SaSetup";
    private const string AmdSetup = "AmdSetup";
    private const string Pbs = "AMD_PBS_SETUP";
    private const string SystemAccess = "SystemAccess";

    private static readonly string[] BacklogIds =
    [
        "uefi.memory-training-preset",
        "uefi.amd-systemaccess-unlock",
        "uefi.amd-cbs-fan-curve",
        "uefi.amd-cbs-smu-power",
        "uefi.sriov-above4g",
    ];

    // ---------------------------------------------------------------- helpers

    private sealed record TestQ(
        string VarStore,
        string Name,
        string[] Options,
        bool Hidden = false,
        bool IsNumeric = false,
        long Min = 0,
        long Max = 0,
        long Default = 0,
        int? Offset = null);

    private static TestQ Q(string varStore, string name, string[] options, bool hidden = false) =>
        new(varStore, name, options, hidden);

    private static TestQ N(string varStore, string name, long min, long max, long def = 0, bool hidden = false, int? offset = null) =>
        new(varStore, name, [], hidden, true, min, max, def, offset);

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "backlog.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static IParameterizedModRecipe ParamRecipe(string id) => (IParameterizedModRecipe)Recipe(id);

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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "backlog_after.rom",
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

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Backlog Setup", "Advanced" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = q.Name.Length == 0 ? -1 : strs.Count;
            if (ni >= 0) strs.Add(q.Name);
            int hi = strs.Count; strs.Add("");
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
        static byte[] Numeric(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max)
        {
            // flags & 3 selects the min/max/step width: 0 = u8, 1 = u16, 2 = u32 (and therefore BitWidth).
            int mode = (max > 0xFFFF || min > 0xFFFF) ? 2 : (max <= 0xFF && min >= 0 ? 0 : 1);
            int gSize = mode switch { 0 => 1, 1 => 2, _ => 4 };
            byte[] d = new byte[12 + gSize * 3];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[10] = 0;              // question flags
            d[11] = (byte)mode;
            void W(int at, long v)
            {
                if (gSize == 1) d[at] = (byte)v;
                else if (gSize == 2) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at, 2), (ushort)v);
                else BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at, 4), (uint)v);
            }
            W(12, min); W(12 + gSize, max); W(12 + gSize * 2, 1);
            return d;
        }
        static byte[] Default(ushort defaultId, long value, long max)
        {
            byte tag = max > 0xFFFF || value > 0xFFFF ? (byte)0x02 : (max <= 0xFF && value <= 0xFF ? (byte)0x00 : (byte)0x01);
            int size = tag == 0x02 ? 4 : tag == 0x01 ? 2 : 1;
            byte[] d = new byte[3 + size];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), defaultId);
            d[2] = tag; // EFI_IFR_TYPE_NUM_SIZE_8 / _16 / _32
            if (tag == 0x02) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(3, 4), (uint)value);
            else if (tag == 0x01) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(3, 2), (ushort)value);
            else d[3] = (byte)value;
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
                : vn.Equals(SystemAccess, StringComparison.OrdinalIgnoreCase)
                    ? AmdSystemAccessUnlockRecipe.SystemAccessVarGuid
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
            ushort qid = (ushort)(0x10 + i);
            ushort off = (ushort)(q.Offset ?? (0x10 + i));
            ushort psid = (ushort)(m.NameIdx + 1);
            ushort hsid = (ushort)(m.HelpIdx + 1);
            if (q.Hidden)
            {
                // EFI_IFR_SUPPRESS_IF (scope, no payload) followed by EFI_IFR_TRUE (0x46 0x02).
                Emit(0x0A, true);
                ops.WriteByte(0x46);
                ops.WriteByte(0x02);
            }
            if (q.IsNumeric)
            {
                Emit(0x07, true, Numeric(psid, hsid, qid, VsId(q.VarStore), off, q.Min, q.Max));
                Emit(0x5B, false, Default(0x0000, q.Default, q.Max));
                Emit(0x29, false);
            }
            else
            {
                Emit(0x05, true, OneOf(psid, hsid, qid, VsId(q.VarStore), off));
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

    /// <summary>Same ROM wrapped in a minimal AMD EFS/$PSP container so IsAmdPlatform fires.</summary>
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

    // ---------------------------------------------------------------- 1. registry + parameter metadata

    [Fact]
    public void Backlog_Recipes_AreRegisteredWithUniqueIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var id in BacklogIds)
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
    }

    [Fact]
    public void Backlog_Recipes_DeclareParameterDefaultsAndAllowedValues()
    {
        var mt = ParamRecipe("uefi.memory-training-preset");
        var preset = mt.Parameters.First(p => p.Key == "PlatformPreset");
        Assert.Equal("SingleRankHighFreq", preset.DefaultValue);
        Assert.NotNull(preset.AllowedValues);
        Assert.True(preset.AllowedValues!.SequenceEqual(new[] { "SingleRankHighFreq", "DualRankStable", "DiagnosticMargin", "Stock" }),
            string.Join("|", preset.AllowedValues!));
        Assert.True(mt.Parameters.Any(p => p.Key == "IncludeHedt" && p.DefaultValue == "true"
            && p.AllowedValues != null && p.AllowedValues.SequenceEqual(new[] { "true", "false" })));

        var sa = ParamRecipe("uefi.amd-systemaccess-unlock");
        Assert.True(sa.Parameters.Any(p => p.Key == "GateQid" && p.DefaultValue == "Auto" && p.AllowedValues == null));

        var fan = ParamRecipe("uefi.amd-cbs-fan-curve");
        var fanPreset = fan.Parameters.First(p => p.Key == "Preset");
        Assert.Equal("Keep", fanPreset.DefaultValue);
        Assert.True(fanPreset.AllowedValues != null && fanPreset.AllowedValues.SequenceEqual(new[] { "Keep", "Balanced", "Silent", "Max" }));

        var smu = ParamRecipe("uefi.amd-cbs-smu-power");
        foreach (var key in new[] { "cTdp", "Ppl", "Ppt", "BoostFmax" })
            Assert.True(smu.Parameters.Any(p => p.Key == key && p.DefaultValue == "Keep"), $"smu-power parameter '{key}' missing or does not default to Keep");

        var sriov = ParamRecipe("uefi.sriov-above4g");
        Assert.Equal(1, sriov.Parameters.Count);

        foreach (var id in BacklogIds)
        {
            var r = ParamRecipe(id);
            var mode = r.Parameters.First(p => p.Key == "Mode");
            Assert.Equal("UnlockOnly", mode.DefaultValue, $"{id} Mode default");
            Assert.True(mode.AllowedValues != null && mode.AllowedValues.SequenceEqual(new[] { "UnlockOnly", "Apply" }), $"{id} Mode allowed values");
        }
    }

    // ---------------------------------------------------------------- 2. gates on a neutral synthetic ROM

    [Fact]
    public void Backlog_NeutralSyntheticRom_AllFiveRecipesNotApplicable()
    {
        byte[] rom = BuildRom(Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"]));
        foreach (var id in BacklogIds)
        {
            var prev = PreviewOf(rom, id);
            Assert.False(prev.IsApplicable, $"{id} must not apply to a neutral synthetic ROM: {prev.Summary}");
            var res = PlanOf(Fresh(rom), id);
            Assert.False(res.Success, $"{id} BuildPlan must fail on a neutral synthetic ROM: {res.Summary}");
        }
    }

    // ---------------------------------------------------------------- 3. uefi.memory-training-preset

    private static byte[] TrainingRom() => BuildRom(
        Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], hidden: true),
        Q(SaSetup, "SenseAmp Offset Training", ["Enabled", "Disabled", "Auto"], hidden: true),
        Q(SaSetup, "Late Command Training", ["Disabled", "Enabled"], hidden: true),
        Q(SaSetup, "Turn Around Timing Training", ["Enabled", "Disabled"], hidden: true),
        Q(SaSetup, "Read Timing Centering 1D", ["Disabled", "Enabled"], hidden: true),
        Q(SaSetup, "Rank Margin Tool", ["Auto", "Enabled", "Disabled"], hidden: true),
        Q(SaSetup, "Power Down Mode", ["Auto", "Enabled", "No Power Down"], hidden: true),
        Q(SaSetup, "ECC Support", ["Disabled", "Enabled"], hidden: true));

    [Fact]
    public void MemoryTrainingPreset_IntelConsumer_PresetsResolveByLabel()
    {
        byte[] rom = TrainingRom();
        var prev = PreviewOf(rom, "uefi.memory-training-preset", ("PlatformPreset", "SingleRankHighFreq"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Preset=SingleRankHighFreq", prev.Summary);
        Assert.Contains("IntelStage", prev.Summary);
        Assert.Contains("8 training-class question(s) (8 hidden)", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel); // UnlockOnly
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("SenseAmp Offset Training") && s.Contains("[IntelStage]")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Rank Margin Tool") && s.Contains("[IntelMargin]")),
            string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.RuntimeCommands.Count > 0);

        // SingleRankHighFreq: label resolution, never hardcoded numbers.
        var single = ApplyAndReload(rom, "uefi.memory-training-preset", ("PlatformPreset", "SingleRankHighFreq"), ("Mode", "Apply"));
        Assert.Equal(1, Def(single, "SenseAmp Offset Training"));      // Disabled
        Assert.Equal(1, Def(single, "Late Command Training"));        // Enabled
        Assert.Equal(1, Def(single, "Turn Around Timing Training"));  // Disabled
        Assert.Equal(1, Def(single, "Read Timing Centering 1D"));     // Enabled
        Assert.Equal(1, Def(single, "MRC Fast Boot"));                // Disabled
        Assert.Equal(2, Def(single, "Rank Margin Tool"));             // Disabled
        Assert.Equal(2, Def(single, "Power Down Mode"));              // No Power Down
        Assert.Equal(0, Def(single, "ECC Support"));                  // ECC never auto-disabled

        // DiagnosticMargin: only the RMT family moves; training stages keep their defaults.
        var diag = ApplyAndReload(rom, "uefi.memory-training-preset", ("PlatformPreset", "DiagnosticMargin"), ("Mode", "Apply"));
        Assert.Equal(1, Def(diag, "Rank Margin Tool"));               // Enabled
        Assert.Equal(0, Def(diag, "SenseAmp Offset Training"));       // kept (Enabled=0)
        Assert.Equal(0, Def(diag, "MRC Fast Boot"));                  // kept (Enabled=0)
        Assert.Equal(0, Def(diag, "Power Down Mode"));                // kept (Auto=0)

        // Stock: Auto wherever the firmware offers it, leave the rest untouched.
        var stock = ApplyAndReload(rom, "uefi.memory-training-preset", ("PlatformPreset", "Stock"), ("Mode", "Apply"));
        Assert.Equal(2, Def(stock, "SenseAmp Offset Training"));      // Auto
        Assert.Equal(0, Def(stock, "Rank Margin Tool"));              // Auto
        Assert.Equal(0, Def(stock, "Late Command Training"));         // no Auto option -> untouched
        Assert.Equal(0, Def(stock, "ECC Support"));                   // never blanket-Auto

        // DualRankStable: thorough training + RMT on.
        var dual = ApplyAndReload(rom, "uefi.memory-training-preset", ("PlatformPreset", "DualRankStable"), ("Mode", "Apply"));
        Assert.Equal(1, Def(dual, "Rank Margin Tool"));               // Enabled
        Assert.Equal(0, Def(dual, "MRC Fast Boot"));                  // Enabled
    }

    [Fact]
    public void MemoryTrainingPreset_RejectsAmdAndHedt_AndHonorsIncludeHedt()
    {
        byte[] knobs = BuildRom(
            Q(SaSetup, "MRC Fast Boot", ["Enabled", "Disabled"], hidden: true),
            Q(SaSetup, "SenseAmp Offset Training", ["Enabled", "Disabled", "Auto"], hidden: true),
            Q(SaSetup, "ECC Support", ["Disabled", "Enabled"], hidden: true));

        Assert.False(PreviewOf(WrapAmdEfs(knobs), "uefi.memory-training-preset").IsApplicable,
            "AMD AGESA boards must be refused by the Intel consumer gate");

        byte[] hedt = BuildRom(
            Q("SocketMemoryConfig", "MRC Fast Boot", ["Enabled", "Disabled"], hidden: true),
            Q("SocketMemoryConfig", "SenseAmp Offset Training", ["Enabled", "Disabled", "Auto"], hidden: true));
        Assert.False(PreviewOf(hedt, "uefi.memory-training-preset").IsApplicable,
            "HEDT/server (SocketMemoryConfig) boards must be refused");

        var withHedt = PreviewOf(knobs, "uefi.memory-training-preset", ("PlatformPreset", "SingleRankHighFreq"));
        var noHedt = PreviewOf(knobs, "uefi.memory-training-preset", ("PlatformPreset", "SingleRankHighFreq"), ("IncludeHedt", "false"));
        Assert.True(withHedt.IsApplicable, withHedt.Summary);
        Assert.True(noHedt.IsApplicable, noHedt.Summary);
        Assert.Contains("3 training-class question(s)", withHedt.Summary);
        Assert.Contains("2 training-class question(s)", noHedt.Summary);
    }

    // ---------------------------------------------------------------- 4. uefi.amd-systemaccess-unlock

    [Fact]
    public void AmdSystemAccessUnlock_GateResolution_Apply_AndGateQidValidation()
    {
        // ASUS Intel boards carry the same SystemAccess varstore (security gate) -> must be refused.
        byte[] intelWithStore = BuildRom(Q(SystemAccess, "TPM State", ["Disabled", "Enabled"]));
        var intelPrev = PreviewOf(intelWithStore, "uefi.amd-systemaccess-unlock");
        Assert.False(intelPrev.IsApplicable, intelPrev.Summary);
        Assert.Contains("Not an AMD platform", intelPrev.Summary);

        // AMD image without the SystemAccess varstore -> refused with the varstore message.
        byte[] amdNoStore = WrapAmdEfs(BuildRom(Q(AmdSetup, "Fan Table Control", ["Auto", "Manual"])));
        var noStore = PreviewOf(amdNoStore, "uefi.amd-systemaccess-unlock");
        Assert.False(noStore.IsApplicable, noStore.Summary);
        Assert.Contains("No SystemAccess varstore", noStore.Summary);

        // AMD EPYC-style image: unnamed Numeric at SystemAccess+0x0000, IFR optimal default 1 (gate closed).
        byte[] rom = WrapAmdEfs(BuildRom(N(SystemAccess, "", 0, 255, def: 1, offset: 0)));
        var prev = PreviewOf(rom, "uefi.amd-systemaccess-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Q 0x0010", prev.Summary);
        Assert.Contains("SystemAccess+0x0000", prev.Summary);
        Assert.Contains("default 0x1", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv SystemAccess:0x0 0x1 0x0")),
            string.Join(" | ", prev.RuntimeCommands));

        // GateQid parameter validation.
        var badHex = PreviewOf(rom, "uefi.amd-systemaccess-unlock", ("GateQid", "not-hex"));
        Assert.False(badHex.IsApplicable, badHex.Summary);
        Assert.Contains("is not a hex question id", badHex.Summary);

        var missing = PreviewOf(rom, "uefi.amd-systemaccess-unlock", ("GateQid", "0x9999"));
        Assert.False(missing.IsApplicable, missing.Summary);
        Assert.Contains("No unnamed SystemAccess+0x0000 Numeric with QID 0x9999", missing.Summary);

        var explicitGate = PreviewOf(rom, "uefi.amd-systemaccess-unlock", ("GateQid", "0x0010"));
        Assert.True(explicitGate.IsApplicable, explicitGate.Summary);

        // Apply rewrites the gate byte's optimal default to 0; UnlockOnly leaves it closed.
        var unlock = ApplyAndReload(rom, "uefi.amd-systemaccess-unlock");
        Assert.Equal(1, Def(unlock, ""));
        var applied = ApplyAndReload(rom, "uefi.amd-systemaccess-unlock", ("Mode", "Apply"));
        Assert.Equal(0, Def(applied, ""));
    }

    // ---------------------------------------------------------------- 5. uefi.amd-cbs-fan-curve

    private static byte[] FanCurveRom() => BuildRom(
        Q(AmdSetup, "Fan Table Control", ["Auto", "Manual"], hidden: true),
        N(AmdSetup, "Low Temperature", 0, 255, hidden: true),
        N(AmdSetup, "Medium Temperature", 0, 255, hidden: true),
        N(AmdSetup, "High Temperature", 0, 255, hidden: true),
        N(AmdSetup, "Critical Temperature", 0, 255, hidden: true),
        N(AmdSetup, "Low Pwm", 0, 100, hidden: true),
        N(AmdSetup, "Medium Pwm", 0, 100, hidden: true),
        N(AmdSetup, "High Pwm", 0, 100, hidden: true),
        N(AmdSetup, "Temperature Hysteresis", 0, 255, hidden: true),
        Q(AmdSetup, "Pwm Frequency", ["25kHz", "100Hz"], hidden: true),
        Q(AmdSetup, "Fan Polarity", ["Negative", "Positive"], hidden: true),
        Q(Pbs, "IMC Fan Control", ["Disabled", "Enabled"], hidden: true),
        Q(Pbs, "Thermal Solution", ["Auto", "Manual", "65W"], hidden: true),
        Q(Pbs, "AMD StartUp PWM Enable", ["Disabled", "Enabled"], hidden: true),
        N(Pbs, "StartUp PWM", 0, 100, hidden: true),
        Q(Pbs, "AMD Fan Policy", ["Air Cooling", "Water Cooling"], hidden: true));

    [Fact]
    public void AmdCbsFanCurve_RequiresBothHalves_AndPresetsWriteTheTable()
    {
        byte[] rom = WrapAmdEfs(FanCurveRom());
        var prev = PreviewOf(rom, "uefi.amd-cbs-fan-curve");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 16 fan control option(s) (16 hidden/locked)", prev.Summary);
        Assert.Contains("CBS Fan Control (AmdSetup) 11", prev.Summary);
        Assert.Contains("PBS IMC Fan Control (AMD_PBS_SETUP) 5", prev.Summary);
        Assert.Contains("Mode=UnlockOnly, Preset=Keep", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Equal(16, prev.RuntimeCommands.Count);

        // Intel board (same names in the Setup store, no AMD varstores/EFS) -> refused by the AMD-only gate;
        // AMD with only the CBS half -> refused.
        byte[] intelNames = BuildRom(
            Q(Setup, "Fan Table Control", ["Auto", "Manual"], hidden: true),
            Q(Setup, "IMC Fan Control", ["Disabled", "Enabled"], hidden: true));
        var intelPrev = PreviewOf(intelNames, "uefi.amd-cbs-fan-curve");
        Assert.False(intelPrev.IsApplicable, intelPrev.Summary);
        Assert.Contains("AMD-only recipe", intelPrev.Summary);
        byte[] cbsOnly = WrapAmdEfs(BuildRom(Q(AmdSetup, "Fan Table Control", ["Auto", "Manual"], hidden: true)));
        var cbsPrev = PreviewOf(cbsOnly, "uefi.amd-cbs-fan-curve");
        Assert.False(cbsPrev.IsApplicable, cbsPrev.Summary);

        // UnlockOnly ignores a preset and never writes a temperature.
        var unlockPrev = PreviewOf(rom, "uefi.amd-cbs-fan-curve", ("Preset", "Balanced"));
        Assert.True(unlockPrev.Warnings.Any(w => w.Contains("ignored")), string.Join(" | ", unlockPrev.Warnings));
        var unlock = ApplyAndReload(rom, "uefi.amd-cbs-fan-curve", ("Preset", "Balanced"));
        Assert.Equal(0, Def(unlock, "Low Temperature"));
        Assert.Equal(0, Def(unlock, "Fan Table Control"));

        // Apply + Keep only unhides (temperatures are never guessed).
        var keep = ApplyAndReload(rom, "uefi.amd-cbs-fan-curve", ("Mode", "Apply"), ("Preset", "Keep"));
        Assert.Equal(0, Def(keep, "Low Temperature"));
        Assert.Equal(0, Def(keep, "Fan Table Control"));
        Assert.Equal(0, Def(keep, "IMC Fan Control"));

        // Apply + Balanced: 45/55/70/95 C -> 25/45/70 % and the three switches.
        var bal = ApplyAndReload(rom, "uefi.amd-cbs-fan-curve", ("Mode", "Apply"), ("Preset", "Balanced"));
        Assert.Equal(45, Def(bal, "Low Temperature"));
        Assert.Equal(55, Def(bal, "Medium Temperature"));
        Assert.Equal(70, Def(bal, "High Temperature"));
        Assert.Equal(95, Def(bal, "Critical Temperature"));
        Assert.Equal(25, Def(bal, "Low Pwm"));
        Assert.Equal(45, Def(bal, "Medium Pwm"));
        Assert.Equal(70, Def(bal, "High Pwm"));
        Assert.Equal(1, Def(bal, "Fan Table Control"));       // Manual
        Assert.Equal(1, Def(bal, "IMC Fan Control"));         // Enabled
        Assert.Equal(1, Def(bal, "AMD StartUp PWM Enable"));  // Enabled
        Assert.Equal(0, Def(bal, "Temperature Hysteresis"));  // untouched

        // Apply + Max: 40/48/58/75 C -> 50/75/100 %.
        var max = ApplyAndReload(rom, "uefi.amd-cbs-fan-curve", ("Mode", "Apply"), ("Preset", "Max"));
        Assert.Equal(40, Def(max, "Low Temperature"));
        Assert.Equal(48, Def(max, "Medium Temperature"));
        Assert.Equal(75, Def(max, "Critical Temperature"));
        Assert.Equal(50, Def(max, "Low Pwm"));
        Assert.Equal(100, Def(max, "High Pwm"));
    }

    [Fact]
    public void AmdCbsFanCurve_OutOfRangePresetValue_IsSkippedWithWarning()
    {
        byte[] rom = WrapAmdEfs(BuildRom(
            Q(AmdSetup, "Fan Table Control", ["Auto", "Manual"], hidden: true),
            N(AmdSetup, "Low Temperature", 0, 30, hidden: true),
            N(AmdSetup, "Low Pwm", 0, 100, hidden: true),
            N(AmdSetup, "Medium Pwm", 0, 100, hidden: true),
            N(AmdSetup, "High Pwm", 0, 100, hidden: true),
            Q(Pbs, "IMC Fan Control", ["Disabled", "Enabled"], hidden: true)));

        var prev = PreviewOf(rom, "uefi.amd-cbs-fan-curve", ("Mode", "Apply"), ("Preset", "Balanced"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Warnings.Any(w => w.Contains("outside the IFR range 0..30")), string.Join(" | ", prev.Warnings));

        var after = ApplyAndReload(rom, "uefi.amd-cbs-fan-curve", ("Mode", "Apply"), ("Preset", "Balanced"));
        Assert.Equal(0, Def(after, "Low Temperature")); // 45 > max 30 -> skipped
        Assert.Equal(25, Def(after, "Low Pwm"));        // rest of the table still written
        Assert.Equal(45, Def(after, "Medium Pwm"));
    }

    // ---------------------------------------------------------------- 6. uefi.amd-cbs-smu-power

    private static byte[] SmuPowerRom() => BuildRom(
        Q(AmdSetup, "cTDP Control", ["Auto", "Manual"], hidden: true),
        N(AmdSetup, "cTDP", 0, 4294967295, hidden: true),
        Q(AmdSetup, "Package Power Limit Control", ["Auto", "Manual"], hidden: true),
        N(AmdSetup, "Package Power Limit", 0, 4294967295, hidden: true),
        Q(AmdSetup, "Precision Boost Overdrive", ["Auto", "Disable", "Enable", "Manual"], hidden: true),
        N(AmdSetup, "PPT Limit", 0, 65535, hidden: true),
        Q(AmdSetup, "BoostFmaxEn", ["Disabled", "Enabled"], hidden: true),
        N(AmdSetup, "BoostFmax", 0, 4294967295, hidden: true));

    [Fact]
    public void AmdCbsSmuPower_UnlockOnly_IgnoresValues_AndApplyWritesOnlyExplicit()
    {
        byte[] rom = WrapAmdEfs(SmuPowerRom());
        var prev = PreviewOf(rom, "uefi.amd-cbs-smu-power");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 8 AMD CBS SMU power control(s) (8 hidden/locked)", prev.Summary);
        Assert.Equal(8, prev.RuntimeCommands.Count);

        var ignored = PreviewOf(rom, "uefi.amd-cbs-smu-power", ("cTdp", "95000"));
        Assert.True(ignored.Warnings.Any(w => w.Contains("cTdp=95000 ignored")), string.Join(" | ", ignored.Warnings));
        var unlock = ApplyAndReload(rom, "uefi.amd-cbs-smu-power", ("cTdp", "95000"));
        Assert.Equal(0, Def(unlock, "cTDP"));
        Assert.Equal(0, Def(unlock, "cTDP Control"));

        // Apply: decimal + hex parsed, range checked, matching Control toggles flipped to Manual.
        var applied = ApplyAndReload(rom, "uefi.amd-cbs-smu-power",
            ("Mode", "Apply"), ("cTdp", "95000"), ("Ppt", "60000"), ("BoostFmax", "0x2000"));
        Assert.Equal(95000, Def(applied, "cTDP"));
        Assert.Equal(1, Def(applied, "cTDP Control"));              // Manual
        Assert.Equal(60000, Def(applied, "PPT Limit"));
        Assert.Equal(3, Def(applied, "Precision Boost Overdrive")); // Manual
        Assert.Equal(8192, Def(applied, "BoostFmax"));
        Assert.Equal(0, Def(applied, "BoostFmaxEn"));               // no Manual option -> untouched
        Assert.Equal(0, Def(applied, "Package Power Limit"));       // not requested
        Assert.Equal(0, Def(applied, "Package Power Limit Control"));

        // Apply with no numeric target: only unhides (values are never guessed).
        var noTarget = ApplyAndReload(rom, "uefi.amd-cbs-smu-power", ("Mode", "Apply"));
        Assert.Equal(0, Def(noTarget, "cTDP"));
        Assert.Equal(0, Def(noTarget, "cTDP Control"));
    }

    [Fact]
    public void AmdCbsSmuPower_InvalidOrOutOfRangeValues_RefusedWithWarnings()
    {
        byte[] rom = WrapAmdEfs(SmuPowerRom());
        var prev = PreviewOf(rom, "uefi.amd-cbs-smu-power", ("Mode", "Apply"), ("Ppt", "120000"), ("Ppl", "abc"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Warnings.Any(w => w.Contains("outside the IFR range 0..65535")), string.Join(" | ", prev.Warnings));
        Assert.True(prev.Warnings.Any(w => w.Contains("is not a decimal or 0x-hex number")), string.Join(" | ", prev.Warnings));
        Assert.True(prev.Warnings.Any(w => w.Contains("No numeric target supplied")), string.Join(" | ", prev.Warnings));

        var after = ApplyAndReload(rom, "uefi.amd-cbs-smu-power", ("Mode", "Apply"), ("Ppt", "120000"), ("Ppl", "abc"));
        Assert.Equal(0, Def(after, "PPT Limit"));
        Assert.Equal(0, Def(after, "Precision Boost Overdrive"));
        Assert.Equal(0, Def(after, "Package Power Limit"));

        // Unknown parameter names are simply ignored (GetParam lookup by key).
        var unknown = PreviewOf(rom, "uefi.amd-cbs-smu-power", ("Nope", "1"));
        Assert.True(unknown.IsApplicable, unknown.Summary);
    }

    [Fact]
    public void AmdCbsSmuPower_RejectsIntelAndImagesWithoutAnchors()
    {
        byte[] intelNames = BuildRom(
            Q(Setup, "cTDP Control", ["Auto", "Manual"], hidden: true),
            N(Setup, "cTDP", 0, 1000, hidden: true));
        var intelPrev = PreviewOf(intelNames, "uefi.amd-cbs-smu-power");
        Assert.False(intelPrev.IsApplicable, intelPrev.Summary);
        Assert.Contains("AMD-only recipe", intelPrev.Summary);

        byte[] amdNoAnchors = WrapAmdEfs(BuildRom(
            Q(AmdSetup, "Max Voltage Offset", ["Auto", "25", "50"], hidden: true),
            N(AmdSetup, "cTDP", 0, 100, hidden: true)));
        var prev = PreviewOf(amdNoAnchors, "uefi.amd-cbs-smu-power");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("No AMD CBS SMU power controls", prev.Summary);
    }

    // ---------------------------------------------------------------- 7. uefi.sriov-above4g

    private static byte[] SriovRom() => BuildRom(
        Q(Setup, "SR-IOV Support", ["Disabled", "Enabled"], hidden: true),
        Q(Setup, "Above 4G Decoding", ["Disabled", "Enabled"], hidden: true),
        Q(Setup, "Re-Size BAR Support", ["Disabled", "Auto"], hidden: true));

    [Fact]
    public void SriovAbove4g_ResolvesEnableByLabel_AndApplyUnhides()
    {
        byte[] rom = SriovRom();
        var prev = PreviewOf(rom, "uefi.sriov-above4g");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 3 option(s)", prev.Summary);
        Assert.Contains("SR-IOV Support", prev.Summary);
        Assert.Contains("Above 4G Decoding", prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Equal(3, prev.RuntimeCommands.Count);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("SR-IOV Support") && s.Contains("1/Enabled")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Re-Size BAR Support") && s.Contains("1/Auto")), string.Join(" | ", prev.PlannedSteps));

        var after = ApplyAndReload(rom, "uefi.sriov-above4g", ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "SR-IOV Support"));
        Assert.Equal(1, Def(after, "Above 4G Decoding"));
        Assert.Equal(1, Def(after, "Re-Size BAR Support")); // Disabled/Auto -> Auto

        // UnlockOnly keeps the defaults (Disabled = 0).
        var unlock = ApplyAndReload(rom, "uefi.sriov-above4g");
        Assert.Equal(0, Def(unlock, "SR-IOV Support"));
    }

    [Fact]
    public void SriovAbove4g_SkipsCandidatesWithoutDisabledOption_AndGatesOnNames()
    {
        byte[] noDisable = BuildRom(Q(Setup, "SR-IOV Support", ["Enabled", "Auto"]));
        var prev = PreviewOf(noDisable, "uefi.sriov-above4g");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("none offers a Disabled option", prev.Summary);

        // Mixed: one real toggle + one candidate without a Disabled choice -> only the toggle is used.
        byte[] mixed = BuildRom(
            Q(Setup, "SR-IOV Support", ["Disabled", "Enabled"], hidden: true),
            Q(Setup, "Above 4G Decoding", ["Enabled", "Auto"]));
        var mixedPrev = PreviewOf(mixed, "uefi.sriov-above4g");
        Assert.True(mixedPrev.IsApplicable, mixedPrev.Summary);
        Assert.Contains("Found 1 option(s)", mixedPrev.Summary);
        Assert.True(mixedPrev.Warnings.Any(w => w.Contains("Skipped 1 candidate")), string.Join(" | ", mixedPrev.Warnings));
    }
}
