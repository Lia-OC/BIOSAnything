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
/// Laptop recipe wave (research/recipe-specs-laptops.md): the IsOemLaptop gate helper and the five
/// top recipes — uefi.amd-pbs-graphics-mode, uefi.amd-laptop-max-voltage-offset,
/// uefi.intel-laptop-thermal-trip-points, uefi.intel-laptop-oc-feature, uefi.amd-laptop-svm-unlock.
/// Every ROM is synthetic: one AMI Setup form set, option value = explicit encoded value, option 0 (or the
/// chosen default index) = OptimalDefault. Laptop class is simulated with the measured markers
/// (BoardIdHint $NH50Ax/$NH5xVx, wrapper kinds, EC region, Insyde/Phoenix family); desktop AMI images use
/// the default container (None wrapper, no EC region, no board hint).
/// </summary>
public sealed class LaptopRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private static readonly string[] LaptopRecipeIds =
    [
        "uefi.amd-pbs-graphics-mode",
        "uefi.amd-laptop-max-voltage-offset",
        "uefi.intel-laptop-thermal-trip-points",
        "uefi.intel-laptop-oc-feature",
        "uefi.amd-laptop-svm-unlock",
    ];

    // ---------------------------------------------------------------- synthetic IFR builder

    private sealed record Opt(string Text, long Value);
    private sealed record Tq(
        string VarStore, string Name, bool Numeric, Opt[] Options,
        bool Hidden = false, int DefaultIndex = 0, int Min = 0, int Max = 0, int Step = 0, int DefaultValue = 0, string Help = "");

    private static Tq OneOf(string varStore, string name, (string Text, long Value)[] options,
        bool hidden = false, int defaultIndex = 0, string help = "") =>
        new(varStore, name, false, options.Select(o => new Opt(o.Text, o.Value)).ToArray(), hidden, defaultIndex, 0, 0, 0, 0, help);

    private static Tq Num(string varStore, string name, int min, int max, int step = 0, bool hidden = false, int defaultValue = 0) =>
        new(varStore, name, true, [], hidden, -1, min, max, step, defaultValue);

    private static byte[] BuildRom(params Tq[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Laptop Setup", "Advanced" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            int hi = strs.Count; strs.Add(string.IsNullOrEmpty(q.Help) ? "help" : q.Help);
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o.Text); }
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
        static byte[] Header(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, byte a, byte b, byte c)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[10] = 0; d[11] = 0; d[12] = a; d[13] = b; d[14] = c;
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
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort off = (ushort)(0x10 + i);
            ushort ps = (ushort)(m.NameIdx + 1);
            ushort hs = (ushort)(m.HelpIdx + 1);
            ushort qid = (ushort)(0x10 + i);
            if (q.Hidden) Emit(0x0A, true, new byte[] { 0x46, 0x02 }); // SuppressIf TRUE
            if (q.Numeric)
            {
                Emit(0x07, true, Header(ps, hs, qid, VsId(q.VarStore), off, (byte)q.Min, (byte)q.Max, (byte)q.Step));
                // EFI_IFR_DEFAULT(0x5B) defaultId=0x0000 (Optimal), UINT8 value, so SetOptimalDefault has a target.
                Emit(0x5B, false, new byte[] { 0x00, 0x00, 0x00, (byte)q.DefaultValue });
            }
            else
            {
                Emit(0x05, true, Header(ps, hs, qid, VsId(q.VarStore), off, 0, 0, 0));
                for (int j = 0; j < m.OptIdx.Length; j++)
                {
                    long val = q.Options[j].Value;
                    byte flags = (byte)(j == q.DefaultIndex ? 0x30 : 0x00);
                    byte[] od = val >= 0 && val <= 0xFF
                        ? new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, 0x00, (byte)val }
                        : new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), flags, 0x01, (byte)val, (byte)(val >> 8) };
                    Emit(0x09, false, od);
                }
            }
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

    // ---------------------------------------------------------------- helpers

    private static readonly byte[] DummyRom = BuildRom(OneOf("Setup", "Dummy Option", [("Auto", 0), ("Enabled", 1)]));

    private static ContainerInfo Cont(int length, WrapperKind wrapper = WrapperKind.None, string? boardId = null, bool ec = false)
    {
        var c = new ContainerInfo
        {
            WrapperKind = wrapper,
            PayloadOffset = 0,
            PayloadLength = length,
            BoardIdHint = boardId,
        };
        if (ec)
            c.Regions.Add(new FlashRegion { Kind = FlashRegionKind.EmbeddedController, Name = "Embedded Controller (EC)", Offset = 0x1000, Length = 0x40000 });
        return c;
    }

    private static IFirmwareImage MakeImage(FirmwareFamily family, ContainerInfo container) =>
        new UefiFirmwareImage(DummyRom, "synthetic.rom", family, container, Codecs);

    private static UefiFirmwareImage Fresh(byte[] rom, ContainerInfo? container = null)
    {
        container ??= Cont(rom.Length);
        var img = (UefiFirmwareImage)Engine.Load(rom, "laptop.rom", container, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, ContainerInfo? container = null, params (string K, string V)[] prms)
    {
        var img = Fresh(rom, container);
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

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, ContainerInfo? container = null, params (string K, string V)[] prms)
    {
        var img = Fresh(rom, container ?? Cont(rom.Length));
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "laptop_after.rom",
            Cont(built.OutputBytes.Length), Codecs);
    }

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = img.Setup!.AllQuestions.FirstOrDefault(x =>
            x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
            && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)));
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

    // ---------------------------------------------------------------- IsOemLaptop unit tests

    [Fact]
    public void IsOemLaptop_WrapperKinds_LaptopTrue_DesktopWrappersFalse()
    {
        foreach (var wk in new[] { WrapperKind.InsydeIFlash, WrapperKind.LenovoFl1, WrapperKind.HpSignedUpdate })
            Assert.True(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, wrapper: wk))),
                $"{wk} wrapper must classify as OEM laptop");

        // Desktop wrappers (ASUS .CAP = AsusCap, AMI capsule, raw) must NOT classify as laptop.
        foreach (var wk in new[] { WrapperKind.None, WrapperKind.UefiCapsule, WrapperKind.AmiAptioCapsule, WrapperKind.AsusCap })
            Assert.False(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, wrapper: wk))),
                $"{wk} wrapper must NOT classify as OEM laptop");
    }

    [Fact]
    public void IsOemLaptop_BoardIdHint_ClevoAcerTrue_DesktopBoardFalse()
    {
        foreach (string bid in new[] { "$NH50Ax", "$NH5xVx", "$HH514", "IH51A", "PC50", "P7xx", "W6xx", "N9xx", "$PB50" })
            Assert.True(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, boardId: bid))),
                $"boardIdHint {bid} must classify as OEM laptop");

        foreach (string? bid in new string?[] { null, "", "$Z790", "$Z790HERO", "B850M", "X870E" })
            Assert.False(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, boardId: bid))),
                $"boardIdHint {bid ?? "<null>"} must NOT classify as OEM laptop");
    }

    [Fact]
    public void IsOemLaptop_EcRegion_Families_AndDesktopNegative()
    {
        // Acer IFD exposes an explicit EmbeddedController region even without a wrapper/board hint.
        Assert.True(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, ec: true))));

        // InsydeH2O / Phoenix SCT are OEM-laptop-first families (no desktop Insyde/Phoenix in the corpus).
        Assert.True(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiInsydeH2O, Cont(DummyRom.Length))));
        Assert.True(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiPhoenixSct, Cont(DummyRom.Length))));
        Assert.False(OemLaptopGates.IsOemLaptop(MakeImage(FirmwareFamily.UefiGeneric, Cont(DummyRom.Length))));

        // Desktop ASUS Z790 control: AsusCap wrapper, AMI Aptio, no EC region, no Clevo/Acer board id.
        var desktop = MakeImage(FirmwareFamily.UefiAmiAptio, Cont(DummyRom.Length, wrapper: WrapperKind.AsusCap));
        Assert.False(OemLaptopGates.IsOemLaptop(desktop));
        Assert.False(OemLaptopGates.IsIntelLaptop(desktop));
        Assert.False(OemLaptopGates.IsAmdLaptop(desktop));
    }

    // ---------------------------------------------------------------- registry

    [Fact]
    public void LaptopRecipes_AreRegisteredWithUniqueIds_AndDefaultUnlockOnly()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (string id in LaptopRecipeIds)
        {
            var r = recipes.FirstOrDefault(x => x.Id == id);
            Assert.True(r != null, $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var pr = r as IParameterizedModRecipe;
            Assert.True(pr != null, $"{id} must expose parameters (IParameterizedModRecipe)");
            Assert.True(pr!.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"),
                $"{id} must default to Mode=UnlockOnly");
            Assert.False(pr.Parameters.Any(p => (p.AllowedValues ?? []).Contains("Apply", StringComparer.OrdinalIgnoreCase)),
                $"{id} must not offer a generic Mode=Apply");
        }
    }

    // ---------------------------------------------------------------- 1. uefi.amd-pbs-graphics-mode

    private static byte[] PvaRom() => BuildRom(
        OneOf("AMD_PBS_SETUP", "Primary Video Adaptor",
            [("Ext Graphics (PEG)", 0x2), ("Int Graphics (IGD)", 0x1)], defaultIndex: 0));

    private static byte[] PvaDgpuRom() => BuildRom(
        OneOf("AMD_PBS_SETUP", "Primary Video Adaptor",
            [("Int Graphics (IGD)", 0x1), ("Ext Graphics (PEG)", 0x2)], defaultIndex: 0),
        OneOf("AMD_PBS_SETUP", "NVIDIA DGPU Power Enable",
            [("Disabled", 0x0), ("Enabled", 0x1)], defaultIndex: 0));

    [Fact]
    public void AmdPbsGraphicsMode_UnlockOnlyDefault_AndIgdPegResolvedByText()
    {
        byte[] rom = WrapAmdEfs(PvaRom());
        var cont = Cont(rom.Length, boardId: "$NH50Ax");

        var prev = PreviewOf(rom, "uefi.amd-pbs-graphics-mode", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 1 AMD PBS graphics option(s): Primary Video Adaptor (Mode=UnlockOnly).", prev.Summary);
        Assert.Contains("Unhide 'Primary Video Adaptor'", prev.PlannedSteps[0]);
        Assert.Contains("setup_var_cv AMD_PBS_SETUP:0x10", prev.RuntimeCommands[0]);

        // Text-resolved target: "Int Graphics (IGD)" is option 1 with value 0x1 (option 0 is PEG=0x2).
        var afterIgd = ApplyAndReload(rom, "uefi.amd-pbs-graphics-mode", cont, ("Mode", "IntGraphics"));
        Assert.Equal(0x1, Def(afterIgd, "Primary Video Adaptor", "AMD_PBS_SETUP"));

        var afterPeg = ApplyAndReload(rom, "uefi.amd-pbs-graphics-mode", cont, ("Mode", "ExtGraphics"));
        Assert.Equal(0x2, Def(afterPeg, "Primary Video Adaptor", "AMD_PBS_SETUP"));

        // Desktop control with the same AMD PBS questions but no laptop marker: rejected by the gate.
        var desktop = PreviewOf(rom, "uefi.amd-pbs-graphics-mode", Cont(rom.Length));
        Assert.False(desktop.IsApplicable, desktop.Summary);
    }

    [Fact]
    public void AmdPbsGraphicsMode_DgpuPower_AndSecondOption()
    {
        byte[] rom = WrapAmdEfs(PvaDgpuRom());
        var cont = Cont(rom.Length, boardId: "$NH5xVx");

        var prev = PreviewOf(rom, "uefi.amd-pbs-graphics-mode", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 AMD PBS graphics option(s): Primary Video Adaptor, NVIDIA DGPU Power Enable", prev.Summary);

        // Default IGD=1 / DGPU Disabled=0; ExtGraphics + DgpuPower=Enabled -> PEG=2 / Enabled=1.
        var after = ApplyAndReload(rom, "uefi.amd-pbs-graphics-mode", cont, ("Mode", "ExtGraphics"), ("DgpuPower", "Enabled"));
        Assert.Equal(0x2, Def(after, "Primary Video Adaptor", "AMD_PBS_SETUP"));
        Assert.Equal(0x1, Def(after, "NVIDIA DGPU Power Enable", "AMD_PBS_SETUP"));

        // Keep leaves the DGPU default untouched while still unlocking it.
        var keep = ApplyAndReload(rom, "uefi.amd-pbs-graphics-mode", cont, ("Mode", "ExtGraphics"));
        Assert.Equal(0x0, Def(keep, "NVIDIA DGPU Power Enable", "AMD_PBS_SETUP"));
    }

    // ---------------------------------------------------------------- 2. uefi.amd-laptop-max-voltage-offset

    private static byte[] MaxVoltageRom() => BuildRom(
        OneOf("AmdSetup", "Max Voltage Offset",
            [("Auto", 0x0), ("25", 0x19), ("50", 0x32), ("75", 0x4B), ("100", 0x64)],
            hidden: true, defaultIndex: 0));

    [Fact]
    public void AmdLaptopMaxVoltageOffset_CapResolvedByText_UnlockOnlyDefault()
    {
        byte[] rom = MaxVoltageRom();
        var cont = Cont(rom.Length, boardId: "$NH5xVx");

        var prev = PreviewOf(rom, "uefi.amd-laptop-max-voltage-offset", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 1 AMD laptop Max Voltage Offset option(s): Max Voltage Offset (Mode=UnlockOnly).", prev.Summary);
        Assert.Contains("Unhide 'Max Voltage Offset'", prev.PlannedSteps[0]);

        // UnlockOnly leaves the default at Auto (0) and only unhides.
        var unlock = ApplyAndReload(rom, "uefi.amd-laptop-max-voltage-offset", cont);
        Assert.Equal(0x0, Def(unlock, "Max Voltage Offset", "AmdSetup"));
        Assert.Equal(SetupVisibility.Normal, Find(unlock, "Max Voltage Offset", "AmdSetup").Visibility);

        // CapNN resolves the option whose TEXT is 25/50/75/100 (values 0x19/0x32/0x4B/0x64, not indexes).
        Assert.Equal(0x19, Def(ApplyAndReload(rom, "uefi.amd-laptop-max-voltage-offset", cont, ("Mode", "Cap25")), "Max Voltage Offset", "AmdSetup"));
        Assert.Equal(0x4B, Def(ApplyAndReload(rom, "uefi.amd-laptop-max-voltage-offset", cont, ("Mode", "Cap75")), "Max Voltage Offset", "AmdSetup"));
        Assert.Equal(0x64, Def(ApplyAndReload(rom, "uefi.amd-laptop-max-voltage-offset", cont, ("Mode", "Cap100")), "Max Voltage Offset", "AmdSetup"));

        var afterAuto = ApplyAndReload(rom, "uefi.amd-laptop-max-voltage-offset", cont, ("Mode", "Cap50"));
        Assert.Equal(0x32, Def(afterAuto, "Max Voltage Offset", "AmdSetup"));

        // Desktop AMI image with the same question: rejected.
        Assert.False(PreviewOf(rom, "uefi.amd-laptop-max-voltage-offset", Cont(rom.Length)).IsApplicable);
    }

    // ---------------------------------------------------------------- 3. uefi.intel-laptop-thermal-trip-points

    private static byte[] ThermalRom() => BuildRom(
        OneOf("Setup", "Active Trip Point 0", [("71 C", 71), ("55 C", 55), ("47 C", 47), ("75 C", 75)], defaultIndex: 0),
        Num("Setup", "Active Trip Point 0 Fan Speed", 0, 100),
        OneOf("Setup", "Active Trip Point 1", [("55 C", 55), ("71 C", 71), ("47 C", 47), ("75 C", 75)], defaultIndex: 0),
        Num("Setup", "Active Trip Point 1 Fan Speed", 0, 100),
        OneOf("Setup", "Active Trip Points",
            [("Press F10 ", 0), ("A configuration change was requested to allow the Operating System to %s ... TPM ...", 1)],
            defaultIndex: 1),
        Num("Setup", "CPU Fan Speed", 1, 100));

    [Fact]
    public void IntelLaptopThermalTripPoints_Presets_AggressiveQuiet_AndClamps()
    {
        byte[] rom = ThermalRom();
        var cont = Cont(rom.Length, boardId: "$NH50Ax");

        var prev = PreviewOf(rom, "uefi.intel-laptop-thermal-trip-points", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 6 Intel laptop thermal trip-point option(s)", prev.Summary);
        Assert.Contains("Active Trip Point 0", prev.Summary);
        Assert.Contains("Active Trip Point 1 Fan Speed", prev.Summary);
        Assert.Contains("CPU Fan Speed", prev.Summary);

        // Aggressive: AP1 47 C / 100 %, AP0 71 C / 100 %, CPU fan 100 %; TPM-misbound enable resolved by value 1.
        var agg = ApplyAndReload(rom, "uefi.intel-laptop-thermal-trip-points", cont, ("Mode", "Aggressive"));
        Assert.Equal(47, Def(agg, "Active Trip Point 1"));
        Assert.Equal(71, Def(agg, "Active Trip Point 0"));
        Assert.Equal(100, Def(agg, "Active Trip Point 1 Fan Speed"));
        Assert.Equal(100, Def(agg, "Active Trip Point 0 Fan Speed"));
        Assert.Equal(100, Def(agg, "CPU Fan Speed"));
        Assert.Equal(1, Def(agg, "Active Trip Points"));

        // Quiet: AP1 55 C / 30 %, AP0 75 C / 50 %, CPU fan 40 %.
        var quiet = ApplyAndReload(rom, "uefi.intel-laptop-thermal-trip-points", cont, ("Mode", "Quiet"));
        Assert.Equal(55, Def(quiet, "Active Trip Point 1"));
        Assert.Equal(75, Def(quiet, "Active Trip Point 0"));
        Assert.Equal(30, Def(quiet, "Active Trip Point 1 Fan Speed"));
        Assert.Equal(50, Def(quiet, "Active Trip Point 0 Fan Speed"));
        Assert.Equal(40, Def(quiet, "CPU Fan Speed"));

        // Custom: speeds clamp to 0..100 (CPU 1..100); a trip point not in the ROM's option list is refused.
        var custom = ApplyAndReload(rom, "uefi.intel-laptop-thermal-trip-points", cont,
            ("Mode", "Custom"), ("TripPoint1_C", "47"), ("TripPoint0_C", "75"),
            ("FanSpeed1_Pct", "150"), ("FanSpeed0_Pct", "-5"), ("CpuFanSpeed_Pct", "0"));
        Assert.Equal(47, Def(custom, "Active Trip Point 1"));
        Assert.Equal(75, Def(custom, "Active Trip Point 0"));
        Assert.Equal(100, Def(custom, "Active Trip Point 1 Fan Speed"));
        Assert.Equal(0, Def(custom, "Active Trip Point 0 Fan Speed"));
        Assert.Equal(1, Def(custom, "CPU Fan Speed"));

        var refused = ApplyAndReload(rom, "uefi.intel-laptop-thermal-trip-points", cont,
            ("Mode", "Custom"), ("TripPoint1_C", "99"), ("TripPoint0_C", "71"));
        Assert.Equal(55, Def(refused, "Active Trip Point 1")); // 99 C not in option list -> left untouched
        Assert.Equal(71, Def(refused, "Active Trip Point 0"));
    }

    [Fact]
    public void IntelLaptopThermalTripPoints_RejectedOnDesktopAndAmdLaptop()
    {
        byte[] rom = ThermalRom();
        // Desktop control (no laptop marker) — the same Active Trip Point names exist on Z790.
        var desktop = PreviewOf(rom, "uefi.intel-laptop-thermal-trip-points", Cont(rom.Length));
        Assert.False(desktop.IsApplicable, desktop.Summary);

        // AMD laptop: Intel-only gate.
        byte[] amd = WrapAmdEfs(rom);
        Assert.False(PreviewOf(amd, "uefi.intel-laptop-thermal-trip-points", Cont(amd.Length, boardId: "$NH50Ax")).IsApplicable);
    }

    // ---------------------------------------------------------------- 4. uefi.intel-laptop-oc-feature

    private static byte[] OcFeatureRom() => BuildRom(
        OneOf("CpuSetup", "OverClocking Feature",
            [("Press F10 ", 0), ("A configuration change was requested to allow the Operating System to %s ... TPM ...", 1)],
            defaultIndex: -1));

    [Fact]
    public void IntelLaptopOcFeature_TargetByValue1_DesktopRejected()
    {
        byte[] rom = OcFeatureRom();
        var cont = Cont(rom.Length, boardId: "$NH50Ax");

        var prev = PreviewOf(rom, "uefi.intel-laptop-oc-feature", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Found 1 Intel OverClocking Feature option(s): OverClocking Feature (Mode=UnlockOnly).", prev.Summary);
        Assert.Contains("Unhide 'OverClocking Feature'", prev.PlannedSteps[0]);
        Assert.Contains("setup_var_cv CpuSetup:0x10 0x1 0x1", prev.RuntimeCommands[0]);

        // Enable: target is numeric value 1 (never the TPM-misbound label).
        var after = ApplyAndReload(rom, "uefi.intel-laptop-oc-feature", cont, ("Mode", "Enable"));
        Assert.Equal(1, Def(after, "OverClocking Feature", "CpuSetup"));

        // Desktop control (Z790 has the same 'OverClocking Feature'): rejected by the gate.
        Assert.False(PreviewOf(rom, "uefi.intel-laptop-oc-feature", Cont(rom.Length)).IsApplicable);
        // AMD laptop: Intel-only.
        byte[] amd = WrapAmdEfs(rom);
        Assert.False(PreviewOf(amd, "uefi.intel-laptop-oc-feature", Cont(amd.Length, boardId: "$NH50Ax")).IsApplicable);
    }

    // ---------------------------------------------------------------- 5. uefi.amd-laptop-svm-unlock

    private static byte[] SvmRom() => BuildRom(
        OneOf("SystemConfig", "SVM support", [("Disabled", 0x0), ("Enabled", 0x1)], defaultIndex: 1),
        OneOf("SystemConfig", "SVM Lock", [("Disabled", 0x0), ("Enabled", 0x1)], defaultIndex: 1));

    [Fact]
    public void AmdLaptopSvmUnlock_SetsSupportEnabled_LockDisabled()
    {
        byte[] rom = WrapAmdEfs(SvmRom());
        var cont = Cont(rom.Length, boardId: "$NH5xVx");

        var prev = PreviewOf(rom, "uefi.amd-laptop-svm-unlock", cont);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.Contains("Found 2 AMD laptop SVM option(s): SVM support, SVM Lock (Mode=UnlockOnly).", prev.Summary);
        Assert.Contains("setup_var_cv SystemConfig:0x10", prev.RuntimeCommands[0]);

        // Enable: SVM support -> Enabled (1), SVM Lock -> Disabled (0) resolved by option text.
        var after = ApplyAndReload(rom, "uefi.amd-laptop-svm-unlock", cont, ("Mode", "Enable"));
        Assert.Equal(0x1, Def(after, "SVM support", "SystemConfig"));
        Assert.Equal(0x0, Def(after, "SVM Lock", "SystemConfig"));

        // Desktop AMI control: rejected.
        Assert.False(PreviewOf(rom, "uefi.amd-laptop-svm-unlock", Cont(rom.Length)).IsApplicable);

        // Intel laptop (no AMD markers, SystemConfig questions only): rejected.
        byte[] intelLaptop = SvmRom();
        Assert.False(PreviewOf(intelLaptop, "uefi.amd-laptop-svm-unlock", Cont(intelLaptop.Length, boardId: "$HH514")).IsApplicable);
    }
}
