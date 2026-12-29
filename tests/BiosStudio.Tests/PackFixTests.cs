using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// 2026-12-27 packs/fixes regression guards:
///  - the two new AM5 packs am5-aod-suppress1-clear / am5-pbs-suppress1-clear (metadata + rule shape, PBS gated on AodDxe);
///  - the X299/C422 packs that now also require the client-PCH PowerMgmtDxe F7731B4C marker;
///  - HedtReBarUnhideRecipe gate: READY on X299/C422 + W790 shapes, rejected on the C621/C621A Purley "Setup varstore" layout;
///  - ReBarEnablerRecipe / MmioResourceConfigRecipe: a bit-count "Above 4GB MMIO Limit" OneOf is never written as boolean 1.
/// Every ROM is synthetic (one AMI Setup form set, option value = option index, option 0 = OptimalDefault).
/// </summary>
public sealed class PackFixTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private const string Setup = "Setup";
    private const string PciCommon = "PCI_COMMON";
    private const string SocketMem = "SocketMemoryConfig";
    private const string IntelSetup = "IntelSetup";
    private const string HedtMarkerQ = "Mesh Ratio";

    private static readonly Guid AodDxeGuid = new("442BA91E-B0A8-499F-94F7-2E922C9AAE0D");
    private static readonly Guid AmdPbsGuid = new("BBB77CB9-762D-436C-AC40-8EE4901C3446");
    private static readonly Guid ClientPchPmGuid = new("F7731B4C-58A2-4DF4-8980-5645D39ECE58");

    // ---------------------------------------------------------------- new AM5 packs

    [Fact]
    public void Am5Suppress1ClearPacks_ExistWithValidMetadataAndWellFormedRules()
    {
        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        Assert.True(map.ContainsKey("am5-aod-suppress1-clear"), "am5-aod-suppress1-clear pack missing");
        Assert.True(map.ContainsKey("am5-pbs-suppress1-clear"), "am5-pbs-suppress1-clear pack missing");

        // SuppressIf { Uint64 1 } (0A 82 45 0A 01 00 00 00 00 00 00 00) -> SuppressIf { 0 }: length-preserving, 01 -> 00 only.
        const string find = "0A82450A0100000000000000";
        const string repl = "0A82450A0000000000000000";

        var aod = map["am5-aod-suppress1-clear"];
        Assert.Equal(SecuritySeverity.Warning, aod.RiskLevel);
        Assert.Equal(CpuArch.Amd, aod.TargetArch);
        Assert.Null(aod.VendorKeyword); // multi-vendor AM5 (ASRock / Gigabyte); ASUS carries 0 hits by design
        Assert.Equal(1, aod.TargetFamilies.Count);
        Assert.Equal(FirmwareFamily.UefiAmiAptio, aod.TargetFamilies[0]);
        Assert.Equal(1, aod.RequiredGuids.Count);
        Assert.Equal(AodDxeGuid, aod.RequiredGuids[0]);
        Assert.Equal(0, aod.AlsoRequiredGuids.Count);
        Assert.Null(aod.ExpectedHits); // differs per vendor/build (ASRock 10, GB 9-12) — must stay unset
        Assert.Equal(1, aod.Rules.Count);
        AssertRule(aod.Rules[0], AodDxeGuid, find, repl);

        var pbs = map["am5-pbs-suppress1-clear"];
        Assert.Equal(SecuritySeverity.Warning, pbs.RiskLevel);
        Assert.Equal(CpuArch.Amd, pbs.TargetArch);
        Assert.Null(pbs.VendorKeyword);
        Assert.Equal(1, pbs.RequiredGuids.Count);
        Assert.Equal(AmdPbsGuid, pbs.RequiredGuids[0]);
        // BBB77CB9 alone is also on AM4/X570/WRX80/EPYC PBS: the pack must AND-gate on the AM5 AodDxe marker.
        Assert.Equal(1, pbs.AlsoRequiredGuids.Count);
        Assert.Equal(AodDxeGuid, pbs.AlsoRequiredGuids[0]);
        Assert.Null(pbs.ExpectedHits); // 6 on ASRock AM5, 0 on GB/ASUS AM5
        Assert.Equal(1, pbs.Rules.Count);
        AssertRule(pbs.Rules[0], AmdPbsGuid, find, repl);
    }

    private static void AssertRule(PatchRule r, Guid moduleGuid, string findHex, string replHex)
    {
        Assert.Equal(PatchTargetKind.UefiSection, r.TargetKind);
        Assert.Equal(PatchRuleKind.Pattern, r.Kind);
        Assert.Equal(moduleGuid, r.FileGuid);
        Assert.Equal((byte)0x10, r.SectionType); // PE32
        Assert.Equal(findHex, r.FindPatternHex);
        Assert.Equal(replHex, r.ReplacePatternHex);
        Assert.Equal(findHex, Convert.ToHexString(r.FindBytes));
        Assert.Equal(replHex, Convert.ToHexString(r.ReplaceBytes));
        Assert.Equal(12, r.FindBytes.Length);
        Assert.Equal(r.FindBytes.Length, r.ReplaceBytes.Length); // length-preserving: the HII package size must not move
        Assert.Equal(0, r.FindMask.Count(b => b != 0xFF));     // no wildcards in the suppress idiom
    }

    // ---------------------------------------------------------------- X299/C422 client-PCH gate

    [Fact]
    public void X299Packs_AlsoRequireClientPchPowerMgmt_AndC621PacksVetoIt()
    {
        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        string[] x299 =
        [
            "hedt-x299-dram-2200", "hedt-rampagevi-dram-2200",
            "asus-x299-vccio-2000", "asus-x299-vccsa-2000", "asus-x299-vccin-2900",
            "asus-x299-core-override-2100", "asus-x299-vttddr-1400",
        ];
        foreach (string id in x299)
        {
            Assert.True(map.ContainsKey(id), $"{id} missing");
            Assert.True(map[id].AlsoRequiredGuids.Contains(ClientPchPmGuid), $"{id}: must AND-gate on PowerMgmtDxe F7731B4C (X299/C422 client PCH)");
        }

        // Server PCH boards (W790/C621) have no client PowerMgmtDxe: the C621 rules veto the marker instead.
        foreach (string id in new[] { "c621-intelsetup-volt-limits", "c621-socketsetup-mem-power", "intel-server-pl12-ifr-cap" })
            Assert.True(map[id].ExcludeGuids.Contains(ClientPchPmGuid), $"{id}: must veto the X299 client-PCH marker");
    }

    // ---------------------------------------------------------------- HedtReBarUnhideRecipe gate

    private static UefiFirmwareImage Fresh(byte[] rom)
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, "packfix.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static HedtReBarUnhideRecipe HedtRecipe() => new();

    [Fact]
    public void HedtReBarGate_X299Shape_IsReadyAndWritesPciCommon()
    {
        // ASUS X299/C422: "Re-Size BAR Support" lives in the PCI_COMMON varstore (QID 0x2779, PCI_COMMON+0x4),
        // with the desynced string table ("CD/DVD Drive"=0 / "PCMCIA Device"=1).
        byte[] rom = BuildRom(
            Q(SocketMem, HedtMarkerQ, ["Auto", "x34"]),
            Q(PciCommon, "Re-Size BAR Support", ["CD/DVD Drive", "PCMCIA Device"], hidden: true, offset: 0x4));
        var img = Fresh(rom);
        var setup = (UefiSetupModel)img.Setup!;

        Assert.True(HedtReBarUnhideRecipe.IsX299C422OrW790(img, setup), "X299 shape must pass the gate");
        var prev = HedtRecipe().Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("PCI_COMMON+0x4", prev.Summary);
        Assert.DoesNotContain("Purley", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Re-Size BAR Support") && s.Contains("-> 1")),
            "X299 enable value must resolve to the non-zero option (1): " + string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv PCI_COMMON:0x4 0x1 0x1")),
            "expected setup_var_cv PCI_COMMON:0x4 0x1 0x1: " + string.Join(" | ", prev.RuntimeCommands));

        var plan = HedtRecipe().BuildPlan(img);
        Assert.True(plan.Success, plan.Error);
        Assert.True(plan.Plan.Operations.Count > 0, "X299 plan must edit the Setup/PCI_COMMON defaults");
    }

    [Fact]
    public void HedtReBarGate_W790Shape_IsReadyOnBothCopies()
    {
        byte[] rom = BuildRom(
            Q(SocketMem, HedtMarkerQ, ["Auto", "x34"]),
            Q(IntelSetup, "PCIe Resizable BAR Support", ["Disabled", "Enabled"], offset: 0x451),
            Q(Setup, "Resize BAR Support", ["Disabled", "Enabled"], hidden: true, offset: 0x11E));
        var img = Fresh(rom);

        Assert.True(HedtReBarUnhideRecipe.IsX299C422OrW790(img, (UefiSetupModel)img.Setup!));
        var prev = HedtRecipe().Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("IntelSetup+0x451", prev.Summary);
        Assert.Contains("Setup+0x11E", prev.Summary);
        Assert.Equal(2, prev.RuntimeCommands.Count);
    }

    [Fact]
    public void HedtReBarGate_C621PurleySetupLayout_IsRejected()
    {
        // ASUS C621 SAGE / C621A X12SPA: same "Re-Size BAR Support" label, but in the generic Setup varstore
        // (Setup+0x146 / Setup+0xF8) — a Purley/Whitley server layout. HEDT memory controls are still present
        // (SocketMemoryConfig), so only the Re-Size BAR shape distinguishes it from X299.
        byte[] rom = BuildRom(
            Q(SocketMem, HedtMarkerQ, ["Auto", "x34"]),
            Q(Setup, "Re-Size BAR Support", ["Disabled", "Enabled"], offset: 0x146));
        var img = Fresh(rom);
        var setup = (UefiSetupModel)img.Setup!;

        Assert.False(HedtReBarUnhideRecipe.IsX299C422OrW790(img, setup), "C621 Setup-varstore layout must be rejected");
        var prev = HedtRecipe().Preview(img);
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("Purley / Whitley", prev.Summary);
        Assert.Contains("Setup+0x146", prev.Summary);
        Assert.Equal(0, prev.RuntimeCommands.Count);

        var plan = HedtRecipe().BuildPlan(img);
        Assert.False(plan.Success, "C621 must not produce a plan");
        Assert.Contains("Purley / Whitley", plan.Error ?? "");
    }

    [Fact]
    public void HedtReBarGate_ConsumerBoardWithoutHedtMarkers_IsRejected()
    {
        // A consumer Z-series board can carry the same PCI_COMMON copy; without SocketMemoryConfig / HEDT knobs
        // the recipe must stay off (consumer boards use uefi.rebar-enabler).
        byte[] rom = BuildRom(Q(Setup, "Re-Size BAR Support", ["Disabled", "Enabled"], offset: 0x40));
        var img = Fresh(rom);

        Assert.False(HedtReBarUnhideRecipe.IsX299C422OrW790(img, (UefiSetupModel)img.Setup!));
        var prev = HedtRecipe().Preview(img);
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("HEDT only", prev.Summary);
    }

    // ---------------------------------------------------------------- bit-count selector guard

    private static byte[] BitCountMmioRom(string limitVarStore, ushort limitOffset, string enableVarStore, ushort enableOffset) =>
        BuildRom(
            Q(enableVarStore, "Above 4GB MMIO Enable", ["Disabled", "Enabled"], offset: enableOffset),
            Q(limitVarStore, "Above 4GB MMIO Limit", ["35bit (512GB)", "40bit (1TB)", "48bit (256TB)", "52bit (4PB)"], offset: limitOffset));

    [Fact]
    public void ReBarEnabler_BitCountMmioLimit_IsUnlockedOnlyNeverWrittenAsBooleanOne()
    {
        byte[] rom = BitCountMmioRom("AMD_PBS_SETUP", 0x6C, "AMD_PBS_SETUP", 0x6B);
        var img = Fresh(rom);
        var limitQ = img.Setup!.AllQuestions.First(q => q.Name == "Above 4GB MMIO Limit");
        // The trap the guard closes: this ROM enumerates the bit-count options 0..3, so a plain "0/1 OneOf"
        // fallback would hand back 1 ("35bit (512GB)"'s neighbour) and write it as a boolean.
        Assert.True(limitQ.Kind == SetupQuestionKind.OneOf, "synthetic limit question must parse as OneOf");
        Assert.True(limitQ.Options.Count == 4 && limitQ.Options.Any(o => o.Value == 0) && limitQ.Options.Any(o => o.Value == 1),
            "synthetic limit options must be enumerated 0..N to arm the 0/1 fallback");
        long kept = limitQ.OptimalDefault ?? 0;

        var recipe = new ReBarEnablerRecipe();
        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        var limitSteps = prev.PlannedSteps.Where(s => s.Contains("Above 4GB MMIO Limit")).ToList();
        Assert.Equal(1, limitSteps.Count);
        Assert.Contains("only", limitSteps[0]); // "Unlock '…' only — selector (…)" (em dash in the recipe text)
        Assert.Contains("selector (35bit..52bit (4 options))", limitSteps[0]);
        Assert.Contains("default left unchanged", limitSteps[0]);
        Assert.DoesNotContain("-> 1", limitSteps[0]);
        Assert.True(prev.Warnings.Any(w => w.Contains("bit-count selector") && w.Contains("Above 4GB MMIO Limit")),
            "expected the bit-count warning: " + string.Join(" | ", prev.Warnings));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Above 4GB MMIO Enable") && s.Contains("-> 1")),
            "the real Enable toggle must still be written: " + string.Join(" | ", prev.PlannedSteps));

        var limitCmds = prev.RuntimeCommands.Where(c => c.StartsWith("Above 4GB MMIO Limit", StringComparison.Ordinal)).ToList();
        Assert.Equal(1, limitCmds.Count);
        Assert.Contains($"setup_var_cv AMD_PBS_SETUP:0x6C 0x1 0x{kept:X}", limitCmds[0]);
        Assert.DoesNotContain("0x1 0x1", limitCmds[0]);
        Assert.True(prev.RuntimeCommands.Any(c => c.StartsWith("Above 4GB MMIO Enable", StringComparison.Ordinal) && c.Contains("0x1 0x1")),
            "Enable toggle command missing: " + string.Join(" | ", prev.RuntimeCommands));

        var plan = recipe.BuildPlan(img);
        Assert.True(plan.Success, plan.Error);
        var planLimit = plan.RuntimeCommands.Where(c => c.StartsWith("Above 4GB MMIO Limit", StringComparison.Ordinal)).ToList();
        Assert.Equal(1, planLimit.Count);
        Assert.Contains($"setup_var_cv AMD_PBS_SETUP:0x6C 0x1 0x{kept:X}", planLimit[0]);
        Assert.DoesNotContain("0x1 0x1", planLimit[0]);
        Assert.True(plan.RuntimeCommands.Any(c => c.StartsWith("Above 4GB MMIO Enable", StringComparison.Ordinal) && c.Contains("0x1 0x1")),
            "Enable toggle plan command missing: " + string.Join(" | ", plan.RuntimeCommands));
    }

    [Fact]
    public void ReBarEnabler_DesyncedStringTableToggle_StillResolvesOneByValue()
    {
        // Regression for the guard change: a 0/1 OneOf that is NOT a bit-count selector ("Re-Size BAR Support"
        // with CD/DVD Drive / PCMCIA Device labels on X299) must keep resolving to 1 by value.
        byte[] rom = BuildRom(Q(PciCommon, "Re-Size BAR Support", ["CD/DVD Drive", "PCMCIA Device"], offset: 0x4));
        var img = Fresh(rom);

        var prev = new ReBarEnablerRecipe().Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Re-Size BAR Support") && s.Contains("default -> 1")),
            "desynced 0/1 toggle must still resolve to 1: " + string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("setup_var_cv PCI_COMMON:0x4 0x1 0x1")),
            "expected setup_var_cv PCI_COMMON:0x4 0x1 0x1: " + string.Join(" | ", prev.RuntimeCommands));
    }

    [Fact]
    public void MmioResourceConfig_BitCountLimit_KeepNeverWritesOne_AndExplicitBitsUsesTheRomsOwnOptionValue()
    {
        byte[] rom = BitCountMmioRom("SystemConfig", 0xEA, "SystemConfig", 0xE9);
        var img = Fresh(rom);
        var limitQ = img.Setup!.AllQuestions.First(q => q.Name == "Above 4GB MMIO Limit");
        long kept = limitQ.OptimalDefault ?? 0;
        long v48 = limitQ.Options.First(o => o.Text.StartsWith("48bit", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.NotEqual(1L, v48); // proves the write below is the ROM's own option value, not a boolean

        // Default (MmioLimitBits=Keep): unlock only, current option kept.
        var keepPrev = new MmioResourceConfigRecipe().Preview(img);
        Assert.True(keepPrev.IsApplicable, keepPrev.Summary);
        var keepStep = keepPrev.PlannedSteps.Single(s => s.Contains("Above 4GB MMIO Limit"));
        Assert.Contains("never written as a boolean 1", keepStep);
        Assert.Contains("default kept at 35bit (512GB)", keepStep);
        var keepCmd = keepPrev.RuntimeCommands.Single(c => c.StartsWith("Above 4GB MMIO Limit", StringComparison.Ordinal));
        Assert.Contains($"setup_var_cv SystemConfig:0xEA 0x1 0x{kept:X}", keepCmd);
        Assert.DoesNotContain("0x1 0x1", keepCmd);

        // Explicit bit count the ROM offers: writes that option's value (48bit), not 1.
        var p48 = new Dictionary<string, string> { ["MmioLimitBits"] = "48" };
        var prev48 = new MmioResourceConfigRecipe().Preview(img, p48);
        var step48 = prev48.PlannedSteps.Single(s => s.Contains("Above 4GB MMIO Limit"));
        Assert.Contains($"-> {v48} (48bit (256TB))", step48);
        var cmd48 = prev48.RuntimeCommands.Single(c => c.StartsWith("Above 4GB MMIO Limit", StringComparison.Ordinal));
        Assert.Contains($"setup_var_cv SystemConfig:0xEA 0x1 0x{v48:X}", cmd48);
        if (v48 != 1) Assert.DoesNotContain("0x1 0x1", cmd48);

        // Bit count this ROM does not offer (47bit): warning, limit left at the current option.
        var prev47 = new MmioResourceConfigRecipe().Preview(img, new Dictionary<string, string> { ["MmioLimitBits"] = "47" });
        Assert.True(prev47.Warnings.Any(w => w.Contains("MMIO Limit 47bit is not offered")), string.Join(" | ", prev47.Warnings));
        var step47 = prev47.PlannedSteps.Single(s => s.Contains("Above 4GB MMIO Limit"));
        Assert.Contains("never written as a boolean 1", step47);

        // BuildPlan with Keep: the runtime command keeps the current option (never 1).
        var plan = new MmioResourceConfigRecipe().BuildPlan(img, p48);
        Assert.True(plan.Success, plan.Error);
        var planLimit = plan.RuntimeCommands.Single(c => c.StartsWith("Above 4GB MMIO Limit", StringComparison.Ordinal));
        Assert.Contains($"setup_var_cv SystemConfig:0xEA 0x1 0x{v48:X}", planLimit);
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    private sealed record Tq(string VarStore, string Name, string[] Options, bool Hidden = false, ushort? Offset = null);

    private static Tq Q(string varStore, string name, string[] options, bool hidden = false, ushort? offset = null) =>
        new(varStore, name, options, hidden, offset);

    /// <summary>
    /// One AMI Setup FFS holding a single form set: one varstore per distinct name, OneOf questions with
    /// option value = option index, option 0 flagged as OptimalDefault, optional SuppressIf TRUE block.
    /// </summary>
    private static byte[] BuildRom(params Tq[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "PackFix Setup", "Advanced" };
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
}
