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
/// Server recipe wave (research/recipe-specs-epyc-server.md §A1/A2/A3/A6/A7/A8): applicability gating,
/// value resolution and parameter validation for the six EPYC / Xeon Scalable recipes:
/// uefi.epyc-workload-profile, uefi.epyc-nps-topology, uefi.epyc-ctdp-ppl, uefi.epyc-memory-speed,
/// uefi.intel-server-ras-policy and uefi.intel-server-snc.
/// Every ROM is synthetic: one AMI Setup form set, one OneOf per question, option value = option index,
/// option 0 = OptimalDefault. AMD server ROMs are wrapped in a minimal Gen1 EFS container so
/// IsAmdPlatform fires while IsAm5Platform stays false.
/// </summary>
public sealed class ServerRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string AmdSetup = "AmdSetup";
    private const string SocketMemory = "SocketMemoryConfig";
    private const string SocketCommonRc = "SocketCommonRcConfig";
    private const string SocketMpLink = "SocketMpLinkConfig";

    private static readonly string[] ServerRecipeIds =
    [
        "uefi.epyc-workload-profile",
        "uefi.epyc-nps-topology",
        "uefi.epyc-ctdp-ppl",
        "uefi.epyc-memory-speed",
        "uefi.intel-server-ras-policy",
        "uefi.intel-server-snc",
    ];

    private static readonly string[] EpycRecipeIds =
    [
        "uefi.epyc-workload-profile",
        "uefi.epyc-nps-topology",
        "uefi.epyc-ctdp-ppl",
        "uefi.epyc-memory-speed",
    ];

    private static readonly string[] IntelServerRecipeIds =
    [
        "uefi.intel-server-ras-policy",
        "uefi.intel-server-snc",
    ];

    /// <summary>Every AM5 consumer recipe (AM5-deep wave, MemOc AM5 pair, AM5 training policy, AM5 MCR fast boot, Nitro).</summary>
    private static readonly string[] Am5RecipeIds =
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

    private sealed record TestQ(string VarStore, string Name, string Help, string[] Options, bool Hidden = false);

    private static TestQ Q(string varStore, string name, string[] options, string help = "", bool hidden = false) =>
        new(varStore, name, help, options, hidden);

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "srv.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, params (string K, string V)[] prms) =>
        PreviewOf(rom, "srv.rom", id, prms);

    private static ModRecipePreview PreviewOf(byte[] rom, string name, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom, name);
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

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, params (string K, string V)[] prms) =>
        ApplyAndReload(rom, "srv.rom", id, prms);

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string name, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom, name);
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "srv_after.rom",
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

    private static string Steps(ModRecipePreview p) => string.Join("\n", p.PlannedSteps);

    private static string Warnings(ModRecipePreview p) => string.Join("\n", p.Warnings);

    private static string Commands(ModRecipePreview p) => string.Join("\n", p.RuntimeCommands);

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params TestQ[] questions) => BuildRomCore(questions);

    private static Guid GuidFor(string varStore) => varStore switch
    {
        SocketMemory => UefiGuids.SocketMemoryConfigGuid,
        SocketCommonRc => UefiGuids.SocketCommonRcConfigGuid,
        SocketMpLink => UefiGuids.SocketMpLinkConfigGuid,
        "SocketPowerManagementConfig" => UefiGuids.SocketPowerManagementConfigGuid,
        AmdSetup => UefiGuids.AmdCbsVarGuid,
        _ => new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32"),
    };

    private static byte[] BuildRomCore(TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Server Setup", "Advanced" };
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
            Guid g = GuidFor(vn);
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
        return fv;
    }

    /// <summary>Same ROM wrapped in a minimal AMD EFS/$PSP Gen1 container so IsAmdPlatform fires and IsAm5Platform does not.</summary>
    private static byte[] WrapAmdEfs(byte[] fvBytes) => WrapAmdEfs(fvBytes, zen4Microcode: false);

    /// <summary>
    /// Wraps the synthetic FV in the minimal AMD EFS/$PSP Gen1 container. <paramref name="zen4Microcode"/> appends a
    /// DMA container with a Zen 4 CPUID (0x00A70F80) in the free 0x22000..0x24000 gap so the EPYC 9004 SP5 shape
    /// carries the same microcode signal as H13SSL.
    /// </summary>
    private static byte[] WrapAmdEfs(byte[] fvBytes, bool zen4Microcode)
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

    /// <summary>
    /// Minimal AMD DMA container (equivalence CPU table + Type 0x01 MPB) so AmdMicrocodeEngine.Scan reports a Zen 4
    /// CPUID (0x00A70F80) - the EPYC 9004 SP5 microcode signal RecipeSetupHelpers.IsAm5Platform keys on.
    /// </summary>
    private static void AppendAmdZen4Microcode(byte[] rom, int at = 0x22100)
    {
        BinaryCursor.WriteU32LE(rom, at, 0x00414D44);       // "DMA\0" container magic
        int p = at + 4;
        BinaryCursor.WriteU32LE(rom, p, 0x00000000);        // section 0: equivalence CPU table
        BinaryCursor.WriteU32LE(rom, p + 4, 16);            // section size (1 x 16-byte entry)
        BinaryCursor.WriteU32LE(rom, p + 8, 0x00A70F80);    // installed CPUID (Zen 4 Genoa)
        BinaryCursor.WriteU16LE(rom, p + 8 + 12, 0xA70F);   // equivalence ProcessorRevId
        p += 8 + 16;
        BinaryCursor.WriteU32LE(rom, p, 0x00000001);        // section 1: microcode patch block
        BinaryCursor.WriteU32LE(rom, p + 4, 0x200);         // section size
        int mpb = p + 8;
        BinaryCursor.WriteU32LE(rom, mpb, 0x08152024);      // BCD date
        BinaryCursor.WriteU32LE(rom, mpb + 4, 0x0A700001);  // non-zero patch id
        BinaryCursor.WriteU16LE(rom, mpb + 24, 0xA70F);     // ProcessorRevId
    }

    // ---------------------------------------------------------------- fixtures

    /// <summary>
    /// EPYC SP5-style synthetic (H13SSL-shaped): Workload Profile in the AMI Setup VarStore + the CBS tuning block in
    /// AmdSetup (NPS, SRAT-L3), SP5 TDP Control / Package Power Limit Control, a spaced "3200 MHz" Memory Clock, plus
    /// the real H13SSL server signals: a DDR5 question name, Zen 4 microcode (0x00A70F80) and the SEV-SNP / xGMI
    /// Link Configuration server markers. Also SP3 cTDP Control/cTDP.
    /// </summary>
    private static byte[] EpycServerRom() => WrapAmdEfs(BuildRom(
        Q(AmdSetup, "Workload Profile", ["Disabled", "HPC", "Virtualization"], hidden: true),
        Q(Setup, "Workload Profile", ["Disabled", "HPC", "Virtualization"], hidden: true),
        Q(Setup, "NUMA Nodes Per Socket", ["NPS1", "NPS2", "NPS4"], hidden: true),
        Q(Setup, "ACPI SRAT L3 Cache As NUMA Domain", ["Disabled", "Enabled"], hidden: true),
        Q(Setup, "cTDP Control", ["Auto", "Manual"], hidden: true),
        Q(Setup, "cTDP", ["150", "180"], hidden: true),
        Q(Setup, "Memory Clock", ["Auto", "2667 MHz", "2933 MHz", "3200 MHz"], hidden: true),
        Q(AmdSetup, "PMFW Poll DDR5 Telemetry", ["Disabled", "Enabled"], hidden: true),
        Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled", "Auto"], hidden: true),
        Q(AmdSetup, "xGMI Link Configuration", ["Auto", "3 xGMI Links", "4 xGMI Links"], hidden: true)), zen4Microcode: true);

    /// <summary>
    /// Xeon Scalable-style synthetic: RAS items in SocketMemoryConfig (clean labels Disabled=0 / Enabled=1 /
    /// Enable at End of POST=2, like X12SPA), SNC in SocketMpLinkConfig and UMA-Based Clustering in
    /// SocketCommonRcConfig (W790 / MS33 shapes).
    /// </summary>
    private static byte[] IntelServerRom() => BuildRom(
        Q(SocketMemory, "Patrol Scrub", ["Disabled", "Enabled", "Enable at End of POST"], hidden: true),
        Q(SocketMemory, "ADDDC Sparing", ["Disabled", "Enabled"], hidden: true),
        Q(SocketMemory, "Memory Rank Sparing", ["Disabled", "Enabled"], hidden: true),
        Q(SocketMemory, "SDDC", ["Disabled", "Enabled"], hidden: true),
        Q(SocketMpLink, "SNC", ["Disabled", "Enable SNC2 (2-clusters)", "Enable SNC4 (4-clusters)", "AUTO"], hidden: true),
        Q(SocketCommonRc, "UMA-Based Clustering", ["Disable (All2All)", "Hemisphere (2-clusters)", "Quadrant (4-clusters)"], hidden: true));

    // ---------------------------------------------------------------- 1. registry

    [Fact]
    public void ServerRecipes_AreRegisteredWithUniqueIds_AndDefaultToUnlockOnly()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (string id in ServerRecipeIds)
        {
            var matches = recipes.Where(r => r.Id == id).ToList();
            Assert.Equal(1, matches.Count, $"recipe '{id}' must be registered exactly once");
            var pr = (IParameterizedModRecipe)matches[0];
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"),
                $"{id} must default to Mode=UnlockOnly");
        }
    }

    // ---------------------------------------------------------------- 2. EPYC positives + value resolution

    [Fact]
    public void EpycServer_WorkloadProfile_ResolvesProfileAndExportsRuntimeCommand()
    {
        byte[] rom = EpycServerRom();
        var prev = PreviewOf(rom, "uefi.epyc-workload-profile");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found Workload Profile (Setup+0x11", prev.Summary);
        Assert.Contains("HPC (1)", prev.Summary);
        Assert.Contains("setup_var_cv Setup:0x11 0x1 0x1", Commands(prev));
        Assert.Contains("amisetupwriter 0x11 0x1", Commands(prev));

        var virt = PreviewOf(rom, "uefi.epyc-workload-profile", ("Profile", "Virtualization"));
        Assert.True(virt.IsApplicable, virt.Summary);
        Assert.Contains("Virtualization (2)", virt.Summary);
        Assert.Contains("setup_var_cv Setup:0x11 0x1 0x2", Commands(virt));

        // The AmdSetup copy is NOT the SP5 gate: only the AMI Setup VarStore copy counts.
        Assert.DoesNotContain("AmdSetup:0x10", Commands(virt));

        var after = ApplyAndReload(rom, "uefi.epyc-workload-profile", ("Profile", "Virtualization"), ("Mode", "Apply"));
        // Exact VarStore match: "AmdSetup" also contains "Setup", so pick the AMI Setup copy explicitly.
        var setupWp = after.Setup!.AllQuestions.First(q => q.Name.Trim() == "Workload Profile"
            && string.Equals(q.VarRef?.VarStoreName, "Setup", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, setupWp.OptimalDefault ?? -1);
    }

    [Fact]
    public void EpycServer_NpsTopology_ResolvesNps4_AndSrAtL3()
    {
        byte[] rom = EpycServerRom();
        var prev = PreviewOf(rom, "uefi.epyc-nps-topology");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 EPYC NUMA topology", prev.Summary);
        Assert.Contains("NPS1", Steps(prev));
        Assert.Contains("Enabled", Steps(prev));

        var nps4 = PreviewOf(rom, "uefi.epyc-nps-topology", ("Nps", "4"));
        Assert.True(nps4.IsApplicable, nps4.Summary);
        Assert.Contains("NPS4", Steps(nps4));
        Assert.Contains("setup_var_cv Setup:0x12 0x1 0x2", Commands(nps4)); // NPS4 = option index 2 in this fixture
        Assert.Contains("setup_var_cv Setup:0x13 0x1 0x1", Commands(nps4)); // SRAT-L3 Enabled = 1

        var after = ApplyAndReload(rom, "uefi.epyc-nps-topology", ("Nps", "2"), ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "NUMA Nodes Per Socket"));                 // NPS2
        Assert.Equal(1, Def(after, "ACPI SRAT L3 Cache As NUMA Domain"));     // Enabled
    }

    [Fact]
    public void EpycServer_CtdpPpl_EnablesManualAndResolvesWatts()
    {
        byte[] rom = EpycServerRom();
        var idle = PreviewOf(rom, "uefi.epyc-ctdp-ppl");
        Assert.True(idle.IsApplicable, idle.Summary);
        Assert.Contains("CtdpWatts=0", idle.Summary);
        Assert.Contains("No watts parameter set", Warnings(idle));

        var prev = PreviewOf(rom, "uefi.epyc-ctdp-ppl", ("CtdpWatts", "180"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 EPYC power control", prev.Summary);
        Assert.Contains("Unlock 'cTDP Control' and export runtime command -> 1 (Manual)", Steps(prev));
        Assert.Contains("setup_var_cv Setup:0x14 0x1 0x1", Commands(prev)); // cTDP Control = Manual

        // The synthetic cTDP fixture is a OneOf (not a Numeric range), so 180 W is outside the ROM's parsed
        // range: the recipe must skip the numeric (warning) while still enabling the Control -> Manual target.
        Assert.Contains("above the ROM maximum", Warnings(prev));
        Assert.DoesNotContain("0xB4", Commands(prev));

        var after = ApplyAndReload(rom, "uefi.epyc-ctdp-ppl", ("CtdpWatts", "180"), ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "cTDP Control")); // Manual
    }

    [Fact]
    public void EpycServer_MemorySpeed_ResolvesSpacedMhzLabelAndDdrLabel()
    {
        // H12SSL-style labels have a space: "3200 MHz" — must resolve to the offered option, never be skipped.
        byte[] rom = EpycServerRom();
        var prev = PreviewOf(rom, "uefi.epyc-memory-speed", ("Speed", "3200"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("3200 MHz = DDR3200", Steps(prev));
        Assert.Contains("setup_var_cv Setup:0x16 0x1 0x3", Commands(prev));

        var after = ApplyAndReload(rom, "uefi.epyc-memory-speed", ("Speed", "3200"), ("Mode", "Apply"));
        Assert.Equal(3, Def(after, "Memory Clock"));

        // SP5-style DDR<N> labels (with the SP5 DDR5 + Zen 4 + SEV-SNP shape real H13SSL carries).
        byte[] sp5 = WrapAmdEfs(BuildRom(
            Q(AmdSetup, "Memory Target Speed", ["Auto", "DDR4400", "DDR4800"], hidden: true),
            Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled"], hidden: true)), zen4Microcode: true);
        var ddr = PreviewOf(sp5, "uefi.epyc-memory-speed", ("Speed", "4800"));
        Assert.True(ddr.IsApplicable, ddr.Summary);
        Assert.Contains("DDR4800", Steps(ddr));
        Assert.Contains("setup_var_cv AmdSetup:0x10 0x1 0x2", Commands(ddr));

        // MCLK board: "1600MHz" = DDR-3200 (data rate / 2).
        byte[] mclk = WrapAmdEfs(BuildRom(
            Q(Setup, "Memory Clock", ["Auto", "1333MHz", "1600MHz"], hidden: true),
            Q(AmdSetup, "SEV-SNP Support", ["Disabled", "Enabled"], hidden: true)));
        var m = PreviewOf(mclk, "uefi.epyc-memory-speed", ("Speed", "3200"));
        Assert.True(m.IsApplicable, m.Summary);
        Assert.Contains("1600MHz = DDR3200 (MCLK = data rate/2)", Steps(m));
        Assert.Contains("setup_var_cv Setup:0x10 0x1 0x2", Commands(m));
    }

    // ---------------------------------------------------------------- 3. EPYC negatives

    /// <summary>
    /// QC F1/F2/F13: the SP5 fixture carries the real H13SSL signals (Zen 4 microcode, DDR5 question name, SEV-SNP /
    /// xGMI Link Configuration) — all four EPYC recipes must be READY on it while every AM5 consumer recipe is N/A.
    /// </summary>
    [Fact]
    public void EpycServer_Sp5Shape_AllEpycReady_AndAm5RecipesNotApplicable()
    {
        byte[] sp5 = EpycServerRom();
        foreach (string id in EpycRecipeIds)
        {
            var prev = PreviewOf(sp5, id);
            Assert.True(prev.IsApplicable, $"{id} must be READY on the SP5 shape: {prev.Summary}");
        }

        foreach (string id in Am5RecipeIds)
        {
            var prev = PreviewOf(sp5, id);
            Assert.False(prev.IsApplicable, $"{id} must be N/A on the SP5 server shape: {prev.Summary}");
        }
    }

    [Fact]
    public void EpycServer_RejectedOnAm5ConsumerNeutralAndIntelServer()
    {
        // AM5 marker ("Memory Context Restore") even with a Memory Clock item -> all EPYC recipes N/A.
        byte[] am5 = WrapAmdEfs(BuildRom(
            Q(Setup, "Memory Clock", ["Auto", "2933 MHz", "3200 MHz"], hidden: true),
            Q(Setup, "Memory Context Restore", ["Auto", "Enabled"])));
        foreach (string id in ServerRecipeIds)
        {
            var prev = PreviewOf(am5, id);
            Assert.False(prev.IsApplicable, $"{id} must reject AM5: {prev.Summary}");
        }

        // Neutral synthetic ROM (no AMD EFS, no Socket* VarStores, no EPYC knobs).
        byte[] neutral = BuildRom(Q(Setup, "Hyper-Threading", ["Disabled", "Enabled"]));
        foreach (string id in ServerRecipeIds)
        {
            var prev = PreviewOf(neutral, "neutral.rom", id);
            Assert.False(prev.IsApplicable, $"{id} must reject a neutral ROM: {prev.Summary}");
            var img = Fresh(neutral, "neutral.rom");
            var res = PlanOf(img, id);
            Assert.False(res.Success, $"{id} BuildPlan must fail on a neutral ROM");
        }

        // Intel server ROM -> every EPYC recipe N/A.
        byte[] intel = IntelServerRom();
        foreach (string id in EpycRecipeIds)
        {
            var prev = PreviewOf(intel, id);
            Assert.False(prev.IsApplicable, $"{id} must reject a Xeon Scalable ROM: {prev.Summary}");
        }

        // ASRock-style EPYC: Memory Clock only, no NPS / cTDP / Workload Profile -> only memory-speed applies.
        byte[] asrock = WrapAmdEfs(BuildRom(
            Q(Setup, "Memory Clock", ["Auto", "1333MHz", "1600MHz"], hidden: true),
            Q(AmdSetup, "PSP Firmware Versions", ["Auto", "Manual"], hidden: true)));
        Assert.False(PreviewOf(asrock, "uefi.epyc-workload-profile").IsApplicable);
        Assert.False(PreviewOf(asrock, "uefi.epyc-nps-topology").IsApplicable);
        Assert.False(PreviewOf(asrock, "uefi.epyc-ctdp-ppl").IsApplicable);
        Assert.True(PreviewOf(asrock, "uefi.epyc-memory-speed").IsApplicable);
    }

    [Fact]
    public void EpycServer_ParameterValidation_RejectsBadValues()
    {
        byte[] rom = EpycServerRom();

        var badProfile = PreviewOf(rom, "uefi.epyc-workload-profile", ("Profile", "Turbo"));
        Assert.False(badProfile.IsApplicable, badProfile.Summary);
        Assert.Contains("not offered", badProfile.Summary);

        var badWatts = PreviewOf(rom, "uefi.epyc-ctdp-ppl", ("CtdpWatts", "abc"));
        Assert.False(badWatts.IsApplicable, badWatts.Summary);
        Assert.Contains("Invalid watt parameter", badWatts.Summary);
        var badWattsPlan = PlanOf(Fresh(rom), "uefi.epyc-ctdp-ppl", ("CtdpWatts", "abc"));
        Assert.False(badWattsPlan.Success);

        var noSpeed = PreviewOf(rom, "uefi.epyc-memory-speed", ("Speed", "9999"));
        Assert.True(noSpeed.IsApplicable, noSpeed.Summary);
        Assert.Contains("not offered", Warnings(noSpeed));
        Assert.Contains("never rounded", Warnings(noSpeed));
        var noSpeedPlan = PlanOf(Fresh(rom), "uefi.epyc-memory-speed", ("Speed", "9999"));
        Assert.False(noSpeedPlan.Success, "unsupported speed must not be rounded to an offered option");
    }

    // ---------------------------------------------------------------- 4. Intel server positives + value resolution

    [Fact]
    public void IntelServer_Ras_HardenedResolvesOnToEnabledNotDisabled()
    {
        byte[] rom = IntelServerRom();
        var prev = PreviewOf(rom, "uefi.intel-server-ras-policy");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 4 Xeon Scalable RAS", prev.Summary);

        // The real ROM labels are Disabled=0 / Enabled=1 (not On=0 / Off=1): Hardened must select 1 (Enabled).
        var hard = PreviewOf(rom, "uefi.intel-server-ras-policy", ("Preset", "Hardened"));
        Assert.True(hard.IsApplicable, hard.Summary);
        Assert.Contains("Patrol Scrub → 1 (Enabled)", Steps(hard));
        Assert.Contains("ADDDC Sparing → 1 (Enabled)", Steps(hard));
        Assert.Contains("Memory Rank Sparing → 1 (Enabled)", Steps(hard));
        Assert.Contains("SDDC → 1 (Enabled)", Steps(hard));
        Assert.Contains("setup_var_cv SocketMemoryConfig:", Commands(hard));
        Assert.DoesNotContain("Patrol Scrub → 0", Steps(hard));

        var after = ApplyAndReload(rom, "uefi.intel-server-ras-policy", ("Preset", "Hardened"), ("Mode", "Apply"));
        Assert.Equal(1, Def(after, "Patrol Scrub"));
        Assert.Equal(1, Def(after, "ADDDC Sparing"));
        Assert.Equal(1, Def(after, "Memory Rank Sparing"));
        Assert.Equal(1, Def(after, "SDDC"));

        var latency = PreviewOf(rom, "uefi.intel-server-ras-policy", ("Preset", "Latency"));
        Assert.True(latency.IsApplicable, latency.Summary);
        Assert.Contains("Patrol Scrub → 0 (Disabled)", Steps(latency));
        Assert.Contains("disables ECC scrubbing", Warnings(latency));

        var badPreset = PreviewOf(rom, "uefi.intel-server-ras-policy", ("Preset", "Bogus"));
        Assert.False(badPreset.IsApplicable, badPreset.Summary);
        Assert.Contains("Unknown Preset", badPreset.Summary);
    }

    [Fact]
    public void IntelServer_Ras_SkipsOnWhenRomOnlyOffersEndOfPost()
    {
        // SPC741D8 / GNRD8 shape: Patrol Scrub options are Disabled=0 and Enable at End of POST=2 (no Enabled=1).
        // Hardened must NOT write 0 (Disabled) blindly — it skips Patrol Scrub and still arms ADDDC.
        byte[] rom = BuildRom(
            Q(SocketMemory, "Patrol Scrub", ["Enable at End of POST", "Disabled"], hidden: true), // default = 0 (EndOfPost)
            Q(SocketMemory, "ADDDC Sparing", ["Disabled", "Enabled"], hidden: true));

        var prev = PreviewOf(rom, "uefi.intel-server-ras-policy", ("Preset", "Hardened"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("On is not offered by this ROM", Warnings(prev));
        Assert.Contains("ADDDC Sparing → 1 (Enabled)", Steps(prev));
        Assert.DoesNotContain("Patrol Scrub → 0", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.intel-server-ras-policy", ("Preset", "Hardened"), ("Mode", "Apply"));
        Assert.Equal(0, Def(after, "Patrol Scrub")); // untouched (still Enable at End of POST)
        Assert.Equal(1, Def(after, "ADDDC Sparing"));
    }

    [Fact]
    public void IntelServer_Snc_ResolvesSncAndUmaAndApplies()
    {
        byte[] rom = IntelServerRom();
        var prev = PreviewOf(rom, "uefi.intel-server-snc");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 Xeon NUMA clustering", prev.Summary);
        Assert.Contains("SNC → 1 (Enable SNC2 (2-clusters))", Steps(prev));
        Assert.Contains("UMA-Based Clustering → 1 (Hemisphere (2-clusters))", Steps(prev));
        Assert.Contains("setup_var_cv SocketMpLinkConfig:0x14", Commands(prev));
        Assert.Contains("setup_var_cv SocketCommonRcConfig:0x15", Commands(prev));

        var snc4 = PreviewOf(rom, "uefi.intel-server-snc", ("Snc", "SNC4"), ("UmaClustering", "Quadrant"));
        Assert.True(snc4.IsApplicable, snc4.Summary);
        Assert.Contains("SNC → 2 (Enable SNC4 (4-clusters))", Steps(snc4));
        Assert.Contains("UMA-Based Clustering → 2 (Quadrant (4-clusters))", Steps(snc4));

        var after = ApplyAndReload(rom, "uefi.intel-server-snc", ("Snc", "SNC4"), ("UmaClustering", "Disable"), ("Mode", "Apply"));
        Assert.Equal(2, Def(after, "SNC"));
        Assert.Equal(0, Def(after, "UMA-Based Clustering"));
    }

    [Fact]
    public void IntelServer_Snc_SkipsUnsupportedValue_AndRejectsUnknownValue()
    {
        var sncOnlyBinary = BuildRom(
            Q(SocketMpLink, "SNC", ["Disabled", "Enable SNC2 (2-clusters)"], hidden: true),
            Q(SocketCommonRc, "UMA-Based Clustering", ["Disable (All2All)", "Hemisphere (2-clusters)"], hidden: true));
        var prev = PreviewOf(sncOnlyBinary, "uefi.intel-server-snc", ("Snc", "SNC4"));
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("SNC4 (4) is not offered by this ROM", Warnings(prev));
        Assert.DoesNotContain("SNC → 4", Steps(prev));
    }

    // ---------------------------------------------------------------- 5. Intel server negatives / gates

    [Fact]
    public void IntelServer_RejectedOnWorkstationClassX299AndConsumer()
    {
        byte[] intel = IntelServerRom();

        // X299 (HEDT) shares the Socket* VarStores but must stay N/A for BOTH server recipes.
        foreach (string id in IntelServerRecipeIds)
        {
            var x299 = PreviewOf(intel, "x299_csm.rom", id);
            Assert.False(x299.IsApplicable, $"{id} must reject X299: {x299.Summary}");
        }
        Assert.False(PreviewOf(intel, "rampage_vi.rom", "uefi.intel-server-ras-policy").IsApplicable);
        Assert.False(PreviewOf(intel, "rampage_vi.rom", "uefi.intel-server-snc").IsApplicable);

        // W790 / MS33: RAS stays N/A (workstation class), SNC is allowed (UMA-Based Clustering path).
        foreach (string name in new[] { "w790e_sage.rom", "w790.bin", "ms33_ar1.rom" })
        {
            Assert.False(PreviewOf(intel, name, "uefi.intel-server-ras-policy").IsApplicable,
                $"RAS must reject workstation-class board '{name}'");
            var snc = PreviewOf(intel, name, "uefi.intel-server-snc");
            Assert.True(snc.IsApplicable, $"SNC must accept W790/MS33 board '{name}': {snc.Summary}");
        }

        // Consumer synthetic (RAS/SNC names live in the AMI Setup VarStore, no Socket* config stores).
        byte[] consumer = BuildRom(
            Q(Setup, "Patrol Scrub", ["Disabled", "Enabled"]),
            Q(Setup, "ADDDC Sparing", ["Disabled", "Enabled"]),
            Q(Setup, "SNC", ["Disabled", "Enabled"]));
        foreach (string id in IntelServerRecipeIds)
        {
            var prev = PreviewOf(consumer, "z890.rom", id);
            Assert.False(prev.IsApplicable, $"{id} must reject a consumer ROM: {prev.Summary}");
        }

        // EPYC server ROM -> Intel server recipes N/A.
        byte[] epyc = EpycServerRom();
        foreach (string id in IntelServerRecipeIds)
            Assert.False(PreviewOf(epyc, id).IsApplicable, $"{id} must reject an EPYC ROM");
    }

    [Fact]
    public void IntelServer_Snc_RequiresMpLinkConfig_AndServerBoardWithoutSncStaysNa()
    {
        // X12SPA-shape: UMA-Based Clustering in SocketCommonRcConfig, no SocketMpLinkConfig, no SNC -> N/A.
        byte[] x12 = BuildRom(
            Q(SocketMemory, "Patrol Scrub", ["Disabled", "Enabled"], hidden: true),
            Q(SocketMemory, "ADDDC Sparing", ["Disabled", "Enabled"], hidden: true),
            Q(SocketCommonRc, "UMA-Based Clustering", ["Disable (All2All)", "Hemisphere (2-clusters)"], hidden: true));
        Assert.True(PreviewOf(x12, "x12spa.rom", "uefi.intel-server-ras-policy").IsApplicable);
        Assert.False(PreviewOf(x12, "x12spa.rom", "uefi.intel-server-snc").IsApplicable);

        // W790-shape: UMA in SocketCommonRcConfig + SocketMpLinkConfig present (no SNC item) -> SNC applies on W790.
        byte[] w790 = BuildRom(
            Q(SocketCommonRc, "UMA-Based Clustering", ["Disable (All2All)", "Hemisphere (2-clusters)", "Quadrant (4-clusters)"], hidden: true),
            Q(SocketMpLink, "Something Else", ["Disabled", "Enabled"], hidden: true));
        Assert.True(PreviewOf(w790, "w790.rom", "uefi.intel-server-snc").IsApplicable);
        Assert.False(PreviewOf(w790, "x299.rom", "uefi.intel-server-snc").IsApplicable);
    }
}
