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
/// Applicability-gate regressions from the recipe x board matrix (research/recipe-applicability-matrix.md):
///  - uefi.dram-voltage-unlock: a bare AMD AOD "SoC Voltage" (VDD_SOC) knob must NOT make it READY, a real
///    DRAM/DIMM/VDDQ/VPP rail must, and duplicate HII copies of the same control are collapsed;
///  - SetupToggleRecipeBase: "Enable/Disable" option spelling (Intel reference/Socket* forms) resolves as a
///    toggle, a OneOf with no option list (suppressed SubmenuRef stub) never matches;
///  - uefi.memory-training-unlock: a generic hidden "Fast Boot" or a hidden zero-option stub is not a memory
///    tuning knob; MRC Fast Boot still is.
/// Every ROM is synthetic (one AMI Setup form set, option value = option index, option 0 = OptimalDefault).
/// </summary>
public sealed class ApplicabilityGateTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private const string Setup = "Setup";
    private const string Aod = "AOD_SETUP";

    private sealed record Tq(string VarStore, string Name, string[] Options, bool Hidden = false, ushort? Offset = null);

    private static Tq Q(string varStore, string name, string[] options, bool hidden = false, ushort? offset = null) =>
        new(varStore, name, options, hidden, offset);

    private static UefiFirmwareImage Fresh(byte[] rom)
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, "gate.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);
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

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params Tq[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Gate Setup", "Advanced" };
        var meta = new List<(int NameIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            strs.Add("help");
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
            ushort off = q.Offset ?? (ushort)(0x10 + i);
            if (q.Hidden) { ops.WriteByte(0x0A); ops.WriteByte(0x82); ops.WriteByte(0x46); ops.WriteByte(0x02); } // SuppressIf TRUE
            Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.NameIdx + 2), (ushort)(0x10 + i), VsId(q.VarStore), off));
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
        return fv;
    }

    // ---------------------------------------------------------------- uefi.dram-voltage-unlock

    private static byte[] AodSocOnlyRom() => BuildRom(
        Q(Aod, "SoC Voltage", ["Auto", "1550 mV"]),
        Q(Aod, "SoC Voltage", ["Auto", "1550 mV"]));

    [Fact]
    public void DramVoltage_RejectsBareAodSocVoltage_NoDramRail()
    {
        var prev = PreviewOf(AodSocOnlyRom(), "uefi.dram-voltage-unlock");
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("VDD_SOC", prev.Summary);
        Assert.Equal(0, prev.RuntimeCommands.Count);

        var plan = Recipe("uefi.dram-voltage-unlock").BuildPlan(Fresh(AodSocOnlyRom()));
        Assert.False(plan.Success);
    }

    [Fact]
    public void DramVoltage_AcceptsRealDramRail_AndUnlocksSocKnobAlongside()
    {
        byte[] rom = BuildRom(
            Q(Aod, "SoC Voltage", ["Auto", "1550 mV"]),
            Q(Setup, "DRAM Voltage", ["Auto", "1.350 V", "1.500 V"]));
        var prev = PreviewOf(rom, "uefi.dram-voltage-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("DRAM Voltage", prev.Summary);
        Assert.Contains("SoC Voltage", prev.Summary);
    }

    [Fact]
    public void DramVoltage_CollapsesDuplicateHiiCopiesOfSameControl()
    {
        // Two HII copies of the same control: same VarStore + byte offset (Clevo AMD laptops ship AOD_SETUP twice).
        byte[] rom = BuildRom(
            Q(Aod, "DRAM Voltage", ["Auto", "1.350 V"], offset: 0x14F),
            Q(Aod, "DRAM Voltage", ["Auto", "1.350 V"], offset: 0x14F),
            Q(Aod, "SoC Voltage", ["Auto", "1550 mV"], offset: 0x150));
        var prev = PreviewOf(rom, "uefi.dram-voltage-unlock");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 DRAM", prev.Summary);
        Assert.Equal(2, prev.PlannedSteps.Count);
        Assert.Equal(2, prev.RuntimeCommands.Count);
    }

    [Fact]
    public void DramVoltage_IgnoresOptaneNvdimmManagementCommands()
    {
        byte[] rom = BuildRom(
            Q(Setup, "Erase-Arm NVDIMMs", ["No", "Yes"]),
            Q(Setup, "Disable NVDIMM-N Feature", ["No", "Yes"]));
        var prev = PreviewOf(rom, "uefi.dram-voltage-unlock");
        Assert.False(prev.IsApplicable, prev.Summary);
    }

    // ---------------------------------------------------------------- SetupToggleRecipeBase gates

    [Fact]
    public void ToggleBase_AcceptsEnableDisableOptionSpelling()
    {
        // Intel reference / Socket* forms spell the toggle "Disable"/"Enable" (e.g. "Hyper-Threading [ALL]").
        byte[] rom = BuildRom(Q(Setup, "Hyper-Threading", ["Disable", "Enable"]));
        var prev = PreviewOf(rom, "uefi.hyperthreading-cores");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Hyper-Threading", prev.Summary);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("0x1")), "expected the Enable value (0x1) to be resolved");
    }

    [Fact]
    public void ToggleBase_IgnoresOneOfWithNoOptionList()
    {
        // A OneOf with zero options is a suppressed SubmenuRef / container stub: nothing can be resolved.
        byte[] rom = BuildRom(Q(Setup, "Fast Boot", []));
        var prev = PreviewOf(rom, "uefi.fast-boot-disable");
        Assert.False(prev.IsApplicable, prev.Summary);
    }

    [Fact]
    public void FastBootDisable_MatchesOnlyTheBootPolicyToggle_NotMemoryFastBootKnobs()
    {
        byte[] rom = BuildRom(
            Q(Setup, "Attempt Fast Boot", ["Disable", "Enable"]),
            Q(Setup, "MemTest On Fast Boot", ["Disable", "Enable"]),
            Q(Setup, "RMT On Cold Fast Boot", ["Disable", "Enable"]));
        var prev = PreviewOf(rom, "uefi.fast-boot-disable");
        Assert.False(prev.IsApplicable, prev.Summary);

        byte[] rom2 = BuildRom(
            Q(Setup, "Attempt Fast Boot", ["Disable", "Enable"]),
            Q(Setup, "Fast Boot", ["Disable", "Enable"]));
        var prev2 = PreviewOf(rom2, "uefi.fast-boot-disable");
        Assert.True(prev2.IsApplicable, prev2.Summary);
        Assert.Contains("Found 1 Fast Boot", prev2.Summary);
        Assert.DoesNotContain("Attempt Fast Boot", string.Join(" | ", prev2.PlannedSteps));
    }

    [Fact]
    public void ToggleBase_DedupesDuplicateFormCopies()
    {
        // Same control twice (same VarStore + offset): AMI SocketPowerManagementConfig+0x3 appears in two forms.
        byte[] rom = BuildRom(
            Q(Setup, "Fast Boot", ["Disabled", "Enabled"], offset: 0xF28),
            Q(Setup, "Fast Boot", ["Disabled", "Enabled"], offset: 0xF28));
        var prev = PreviewOf(rom, "uefi.fast-boot-disable");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 1 Fast Boot", prev.Summary);
        Assert.Equal(1, prev.PlannedSteps.Count);
        Assert.Equal(1, prev.RuntimeCommands.Count);
    }

    // ---------------------------------------------------------------- uefi.memory-training-unlock

    [Fact]
    public void MemoryTrainingUnlock_IgnoresGenericFastBoot_AcceptsMrcFastBoot()
    {
        var generic = PreviewOf(BuildRom(Q(Setup, "Fast Boot", ["Disabled", "Enabled"], hidden: true)), "uefi.memory-training-unlock");
        Assert.False(generic.IsApplicable, generic.Summary);

        var dbgImg = Fresh(BuildRom(Q(Setup, "MRC Fast Boot", ["Disabled", "Enabled"], hidden: true)));
        var dbgQ = dbgImg.Setup!.AllQuestions.First(x => x.Name.Contains("MRC"));
        Assert.True(dbgQ.QuestionId != 0, "synthetic MRC Fast Boot question not parsed");
        Assert.True(dbgQ.Kind == SetupQuestionKind.OneOf && dbgQ.Options.Count == 2, "synthetic MRC Fast Boot options not parsed");

        var mrc = PreviewOf(BuildRom(Q(Setup, "MRC Fast Boot", ["Disabled", "Enabled"], hidden: true)), "uefi.memory-training-unlock");
        Assert.True(mrc.IsApplicable, mrc.Summary);
        Assert.Contains("Found 1 hidden/locked", mrc.Summary);
        Assert.Contains("MRC Fast Boot", string.Join(" | ", mrc.PlannedSteps));
    }

    [Fact]
    public void MemoryTrainingUnlock_IgnoresHiddenSubmenuStubWithNoOptions()
    {
        byte[] rom = BuildRom(Q(Setup, "Memory Configuration", [], hidden: true));
        var prev = PreviewOf(rom, "uefi.memory-training-unlock");
        Assert.False(prev.IsApplicable, prev.Summary);
    }
}
