using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Tests;

/// <summary>
/// WRX80 / Threadripper PRO recipe wave (research/wrx80-modding.md): the six recipes registered from
/// <see cref="RecipeRegistryWrx80"/> — ASUS Ai Tweaker / AMD Overclocking menu expose, CBS DRAM ECC,
/// CBS/AOD Memory Clock Speed, CBS/AOD NUMA per socket, PBS / vendor MMIO above 4G limit and the blanket
/// AMD CBS / AOD / PBS unhide — plus the shared WRX80 gate (<c>Wrx80Gates</c>).
/// <para>
/// Every ROM is synthetic: one AMI Setup form set holding the real WRX80 VarStores (<c>AOD_SETUP</c>,
/// <c>AmdSetup</c>, <c>AMD_PBS_SETUP</c>, ASUS <c>VARSTORE_OCMR_SETTINGS_NAME</c>, <c>Setup</c>), one OneOf
/// (option value = option index, option 0 = OptimalDefault) / Numeric (0x5B defaults) / String (0x1C) /
/// SubmenuRef (0x0F, borrows the first question's VarStore = CBS, exactly like the real CBS submenu refs) per
/// question. The WRX80 fixtures also carry an AMD $PSP directory table (so <c>AmdEfsParser</c> recognises the AMD
/// EFS image) and an ASCII <c>WRX80</c> / <c>sWRX8</c> / <c>ChagallWS</c> marker in the image bytes, and are loaded
/// as <c>board.rom</c> so the platform is recognised from the image alone. Real-board behaviour (5 stock ROMs) is
/// recorded in the project research notes.
/// </para>
/// </summary>
public sealed class Wrx80RecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Aod = "AOD_SETUP";
    private const string Cbs = "AmdSetup";
    private const string Pbs = "AMD_PBS_SETUP";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Setup = "Setup";

    private static readonly string[] Wrx80Ids =
    [
        "uefi.wrx80-aod-menu-expose",
        "uefi.wrx80-cbs-ecc",
        "uefi.wrx80-cbs-memclk-2000",
        "uefi.wrx80-cbs-nps",
        "uefi.wrx80-pbs-mmio-43",
        "uefi.amd-cbs-aod-unhide",
    ];

    private const string RejectText = "AMD WRX80 / sWRX8";

    private enum QKind { OneOf, Numeric, String, SubmenuRef }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options, long Min, long Max, long Step, long Default, bool Hidden);

    private static TestQ Q(string varStore, string name, string[] options, bool hidden = true) =>
        new(varStore, name, QKind.OneOf, options, 0, 0, 0, 0, hidden);

    private static TestQ QN(string varStore, string name, long min, long max, long step = 0, long def = 0, bool hidden = true) =>
        new(varStore, name, QKind.Numeric, [], min, max, step, def, hidden);

    private static TestQ QS(string varStore, string name, bool hidden = true) =>
        new(varStore, name, QKind.String, [], 0, 0, 0, 0, hidden);

    private static TestQ QSub(string varStore, string name, bool hidden = true) =>
        new(varStore, name, QKind.SubmenuRef, [], 0, 0, 0, 0, hidden);

    /// <summary>Memory Clock Speed option table (the live table is Auto + 800..4000 MHz; abbreviated for the fixture).</summary>
    private static readonly string[] MemClockOptions =
        ["Auto", "800MHz", "933MHz", "1333MHz", "1600MHz", "1733MHz", "2000MHz", "2100MHZ", "4000MHZ"];

    // ---------------------------------------------------------------- fixtures

    /// <summary>
    /// WRX80-like Setup model carrying the shared AGESA HII surface of the five stock boards: CBS ECC / parity rows,
    /// the NPS + interleaving selectors (CBS order and the AOD copy with the options in the opposite order), both
    /// Memory Clock Speed selectors, the AMD PBS VRM-override numeric and the MMIO limit oneof, the ASUS OCMR
    /// (Ai Tweaker) overclocking rows (including a duplicate 'Ai Overclock Tuner' copy on the same byte) and the three
    /// gate-trap names every stock WRX80 ROM carries (SEV Control, xGMI, SR-IOV - must NOT veto the WRX80 gate). The
    /// first question is a CBS one so the synthetic SubmenuRefs borrow the CBS VarStore like the real ones.
    /// </summary>
    private static TestQ[] Wrx80Questions() =>
    [
        // ---------- AMD CBS (AmdSetup, varstore 0x5000) - ECC / parity (uefi.wrx80-cbs-ecc)
        Q(Cbs, "DRAM ECC Enable", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q(Cbs, "DRAM ECC Symbol Size", ["x4", "x8", "x16", "Auto"], hidden: false),
        Q(Cbs, "DRAM UECC Retry", ["Auto", "Enabled", "Disabled"], hidden: false),
        Q(Cbs, "RCD Parity", ["Auto", "Disabled", "Enabled"], hidden: false),
        Q(Cbs, "DRAM Address Command Parity Retry", ["Auto", "Disabled", "Enabled"], hidden: false),
        QN(Cbs, "Max Parity Error Replay", 0, 63, def: 8),
        Q(Cbs, "Platform First Error Handling", ["Enabled", "Disabled", "Auto"]),
        Q(Cbs, "Disable Memory Error Injection", ["False", "True"], hidden: false),
        QSub(Cbs, "ECC Configuration", hidden: false),
        // ---------- AMD CBS - NPS / interleaving (uefi.wrx80-cbs-nps)
        Q(Cbs, "NUMA nodes per socket", ["NPS0", "NPS1", "NPS2", "NPS4", "Auto"], hidden: false),
        Q(Cbs, "Memory interleaving", ["Disabled", "Auto"], hidden: false),
        Q(Cbs, "Memory interleaving size", ["256 Bytes", "512 Bytes", "1 KB", "2 KB", "Auto"], hidden: false),
        Q(Cbs, "ACPI SRAT L3 Cache As NUMA Domain", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q(Cbs, "ACPI SLIT Distance Control", ["Manual", "Auto"], hidden: false),
        Q(Cbs, "Chipselect Interleaving", ["Disabled", "Auto"], hidden: false),
        // ---------- AMD CBS - memory clock (uefi.wrx80-cbs-memclk-2000)
        Q(Cbs, "Memory Clock Speed", MemClockOptions),
        // ---------- gate traps present on every stock WRX80 ROM (must not veto)
        Q(Cbs, "SEV Control", ["Disable", "Enable", "Auto"], hidden: false),
        Q(Cbs, "xGMI encryption control", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q(Cbs, "SR-IOV Support", ["Disabled", "Enabled"], hidden: false),
        // ---------- AMD Overclocking (AOD_SETUP, varstore 0xF000) - witnesses for uefi.amd-cbs-aod-unhide
        QN(Aod, "SoC Voltage", 0, 1550, def: 0),
        Q(Aod, "Precision Boost Overdrive", ["Auto", "Disable", "Enabled", "Advanced"]),
        QSub(Aod, "NUMA nodes per socket"),
        Q(Aod, "NUMA nodes per socket", ["Auto", "NPS0", "NPS1", "NPS2", "NPS4"]),
        Q(Aod, "Memory Clock Speed", MemClockOptions),
        QN(Aod, " ", 0, 255),
        // ---------- AMD PBS (AMD_PBS_SETUP, varstore 0x0001)
        Q(Pbs, "Core Voltage VRM Override", ["Disabled", "Enabled"]),
        QN(Pbs, "CoreVoltageVRMOverride Value", 247, 271, def: 255),
        Q(Pbs, "Mmio Above 4G Limit", ["Auto", "38", "39", "40", "41", "42", "43"], hidden: false),
        Q(Pbs, "PCIe Slot1 Configuration", ["x16 Mode", "x4x4x4x4 Mode"]),
        // ---------- ASUS OCMR (Ai Tweaker) rows (uefi.wrx80-aod-menu-expose)
        Q(Ocmr, "Ai Overclock Tuner", ["Auto", "Manual"]),
        Q(Ocmr, "Ai Overclock Tuner", ["Auto", "Manual", "D.O.C.P."]),
        Q(Ocmr, "D.O.C.P.", ["Profile #1", "Profile #2"]),
        Q(Ocmr, "Memory Frequency", ["Auto", "DDR4-3200"]),
        Q(Ocmr, "Custom CPU Core Ratio", ["Auto", "Manual"]),
        QS(Ocmr, "CPU Core Ratio"),
        QS(Ocmr, "- CPU Core Voltage Override"),
        QS(Ocmr, "- VDDSOC Voltage Override"),
        QS(Ocmr, "CLDO VDDP voltage"),
        // ---------- AMI Setup store row (no WRX80 recipe may match it; unhide leaves it alone)
        Q(Setup, "Bootup NumLock State", ["On", "Off"], hidden: false),
    ];

    /// <summary>
    /// Supermicro / ASRock Rack / Gigabyte style fixture: the AMD PBS copy of the MMIO limit is absent and the
    /// vendor Setup carries 'Above 4GB MMIO Limit' (40bit..43bit labels), a 4-step 'Memory Clock Speed' copy the
    /// recipe must ignore and a 'NUMA nodes per socket' copy it must write; CBS carries one Memory Clock Speed row.
    /// </summary>
    private static TestQ[] Wrx80VendorQuestions() =>
    [
        Q(Cbs, "Memory Clock Speed", MemClockOptions),
        Q(Cbs, "NUMA nodes per socket", ["NPS0", "NPS1", "NPS2", "NPS4", "Auto"], hidden: false),
        Q(Pbs, "Core Voltage VRM Override", ["Disabled", "Enabled"], hidden: false),
        QN(Pbs, "CoreVoltageVRMOverride Value", 247, 271, def: 255, hidden: false),
        Q(Pbs, "PCIe Slot1 Configuration", ["x16 Mode", "x4x4x4x4 Mode"]),
        Q(Setup, "Above 4GB MMIO Limit", ["40bit (1TB)", "41bit (2TB)", "42bit (4TB)", "43bit (8TB)"]),
        Q(Setup, "Memory Clock Speed", ["Auto", "2666MHz", "2933MHz", "3200MHz"], hidden: false),
        Q(Setup, "NUMA nodes per socket", ["NPS0", "NPS1", "NPS2", "NPS4", "Auto"], hidden: false),
        Q(Setup, "Bootup NumLock State", ["On", "Off"], hidden: false),
    ];

    /// <summary>AM4-like: AMD EFS image with the same CBS/AOD/PBS vocabulary but no WRX80 marker (C8DH class).</summary>
    private static TestQ[] Am4Questions() =>
    [
        Q(Cbs, "DRAM ECC Enable", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q(Cbs, "Memory Clock Speed", MemClockOptions),
        Q(Cbs, "FCLK Frequency", ["Auto", "1800MHz", "2000MHz"], hidden: false),
        Q(Aod, "Precision Boost Overdrive", ["Auto", "Disable", "Enabled", "Advanced"]),
        Q(Aod, "Curve Optimizer", ["Auto", "All Cores", "Per Core"]),
        Q(Pbs, "Mmio Above 4G Limit", ["Auto", "38", "39", "40", "41", "42", "43"], hidden: false),
        Q(Ocmr, "Ai Overclock Tuner", ["Auto", "Manual"]),
    ];

    /// <summary>AM5-like: carries the WRX80 marker on purpose so the AM5 veto is what has to reject it.</summary>
    private static TestQ[] Am5Questions() =>
    [
        Q("AodSetupRpl", "PBO Limits", ["Auto", "Disable", "Motherboard", "Manual"]),
        Q("AodSetupRpl", "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], hidden: false),
        Q("AmdSetupRPL", "Memory Context Restore", ["Auto", "Enabled", "Disabled"], hidden: false),
        Q("AmdSetupRPL", "DRAM ECC Enable", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q("AMD_PBS_SETUP", "Mmio Above 4G Limit", ["Auto", "38", "43"], hidden: false),
    ];

    /// <summary>Intel-like: no AMD EFS, no WRX80 marker (Z890 class).</summary>
    private static TestQ[] IntelQuestions() =>
    [
        Q(Setup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], hidden: false),
        Q(Setup, "VT-d", ["Disabled", "Enabled"], hidden: false),
        Q(Setup, "Speed Shift", ["Disabled", "Enabled"], hidden: false),
        Q(Setup, "DRAM ECC Enable", ["Disabled", "Enabled"], hidden: false),
    ];

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "board.rom")
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, params (string K, string V)[] prms) =>
        PreviewNamed(rom, "board.rom", id, prms);

    private static ModRecipePreview PreviewNamed(byte[] rom, string name, string id, params (string K, string V)[] prms)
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

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "wrx80_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> All(UefiFirmwareImage img, string name, string? varStore = null) =>
        img.Setup!.AllQuestions.Where(x => x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
                                           && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var hits = All(img, name, varStore);
        Assert.True(hits.Count > 0, $"question '{name}' ({varStore ?? "any varstore"}) not found.");
        return hits[0];
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null)
    {
        var q = Find(img, name, varStore);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);

    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- registration

    [Fact]
    public void Wrx80Recipes_AreRegisteredWithUniqueIds_AndUnlockOnlyDefault()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in Wrx80Ids)
        {
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var r = recipes.First(x => x.Id == id);
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            if (id != "uefi.amd-cbs-aod-unhide")
                Assert.True(pr.Parameters.Count >= 2, $"{id} must expose Mode plus at least one recipe parameter");
            Assert.Equal(ModRecipeCategory.Performance, r.Category);
            Assert.True(r.Name.Length <= 90, $"{id} Name is {r.Name.Length} chars (> 90)");
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
        }
    }

    // ---------------------------------------------------------------- gate

    [Fact]
    public void Wrx80Gate_ApplicableOnWrx80LikeRom_DespiteServerLikeTrapNames()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var img = Fresh(rom);

        // The fixture really carries the three names that would break an EPYC marker veto.
        Assert.True(All(img, "SEV Control", Cbs).Count > 0, "fixture must carry CBS 'SEV Control' (every stock WRX80 ROM does)");
        Assert.True(All(img, "xGMI encryption control", Cbs).Count > 0, "fixture must carry CBS 'xGMI encryption control'");
        Assert.True(All(img, "SR-IOV Support", Cbs).Count > 0, "fixture must carry CBS 'SR-IOV Support'");

        foreach (string id in Wrx80Ids)
        {
            var p = PreviewOf(rom, id);
            Assert.True(p.IsApplicable, $"{id} must be applicable on a WRX80-like ROM: {p.Summary}");
            Assert.DoesNotContain(RejectText, p.Summary);
        }
    }

    [Fact]
    public void Wrx80Gate_ApplicableWithEachMarkerVariant()
    {
        foreach (string marker in new[] { "sWRX8", "ChagallWS" })
        {
            byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: marker);
            foreach (string id in Wrx80Ids)
            {
                var p = PreviewOf(rom, id);
                Assert.True(p.IsApplicable, $"{id} must accept the '{marker}' marker: {p.Summary}");
            }
        }
    }

    [Fact]
    public void Wrx80Gate_RejectsAm4Image_EvenThoughTheVocabularyIsIdentical()
    {
        byte[] rom = BuildRom(Am4Questions(), efs: true, marker: null);
        foreach (string id in Wrx80Ids)
        {
            var p = PreviewNamed(rom, "stock_C8DH_5601.CAP", id);
            Assert.False(p.IsApplicable, $"{id} must be N/A on an AM4 image: {p.Summary}");
            Assert.Contains(RejectText, p.Summary);
        }
    }

    [Fact]
    public void Wrx80Gate_RejectsAm5Image_EvenWithAWrx80Marker()
    {
        byte[] rom = BuildRom(Am5Questions(), efs: true, marker: "WRX80");
        Assert.True(Fresh(rom).Setup!.AllQuestions.Any(q => q.Name.Contains("DDR5", StringComparison.OrdinalIgnoreCase)),
            "fixture must carry an AM5/DDR5 marker name");

        foreach (string id in Wrx80Ids)
        {
            var p = PreviewOf(rom, id);
            Assert.False(p.IsApplicable, $"{id} must be N/A on an AM5 image: {p.Summary}");
            Assert.Contains(RejectText, p.Summary);
        }
    }

    [Fact]
    public void Wrx80Gate_RejectsIntelImage()
    {
        byte[] rom = BuildRom(IntelQuestions(), efs: false, marker: null);
        foreach (string id in Wrx80Ids)
        {
            var p = PreviewNamed(rom, "out_z890_preset.cap", id);
            Assert.False(p.IsApplicable, $"{id} must be N/A on an Intel image: {p.Summary}");
            Assert.Contains(RejectText, p.Summary);
        }

        // Even with a stray WRX80 string, an Intel (non-EFS) image is rejected by the AMD EFS half of the gate.
        byte[] intelWithMarker = BuildRom(IntelQuestions(), efs: false, marker: "WRX80");
        foreach (string id in Wrx80Ids)
        {
            var p = PreviewOf(intelWithMarker, id);
            Assert.False(p.IsApplicable, $"{id} must be N/A on an Intel image without AMD EFS: {p.Summary}");
            Assert.Contains(RejectText, p.Summary);
        }
    }

    [Fact]
    public void Wrx80Gate_RejectsOtherAmdHedtSockets()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        foreach (string fileName in new[] { "TRX40-AORUS-MASTER.rom", "WRX90E-SAGE.rom", "Zenith-II-EXTREME.rom" })
        {
            foreach (string id in Wrx80Ids)
            {
                var p = PreviewNamed(rom, fileName, id);
                Assert.False(p.IsApplicable, $"{id} must be N/A on '{fileName}': {p.Summary}");
                Assert.Contains(RejectText, p.Summary);
            }
        }
    }

    [Fact]
    public void Wrx80Gate_RequiresBothAmdEfs_And_Marker()
    {
        // marker but no AMD EFS table
        byte[] markerOnly = BuildRom(Wrx80Questions(), efs: false, marker: "WRX80");
        // AMD EFS but no WRX80 / sWRX8 / ChagallWS marker
        byte[] efsOnly = BuildRom(Wrx80Questions(), efs: true, marker: null);

        foreach (byte[] rom in new[] { markerOnly, efsOnly })
        {
            foreach (string id in Wrx80Ids)
            {
                var p = PreviewOf(rom, id);
                Assert.False(p.IsApplicable, $"{id} must be N/A when one half of the gate is missing: {p.Summary}");
                Assert.Contains(RejectText, p.Summary);
            }
        }
    }

    // ---------------------------------------------------------------- uefi.wrx80-aod-menu-expose

    [Fact]
    public void AodMenuExpose_UnlockOnly_IsInfo_FindsTheAsusOcmrRows_AndDedupesTheSameByte()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-aod-menu-expose");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        // 9 fixture rows, the duplicate 'Ai Overclock Tuner' copy shares name + store + offset -> one target.
        Assert.Contains("Found 8 ASUS WRX80 Ai Tweaker OC option(s) (8 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'Ai Overclock Tuner'", Steps(p));
        Assert.Contains("Unhide 'D.O.C.P.'", Steps(p));
        Assert.Contains("Unhide 'Memory Frequency'", Steps(p));
        Assert.Contains("Unhide '- VDDSOC Voltage Override'", Steps(p));
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x", Cmds(p));
        Assert.DoesNotContain("Set 'Ai Overclock Tuner'", Steps(p));   // UnlockOnly never rewrites
        Assert.DoesNotContain("setup_var_cv AmdSetup", Cmds(p));
    }

    [Fact]
    public void AodMenuExpose_Apply_WritesTunerAndDocpByLabelText_AndRebuilds()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-aod-menu-expose");
        var prms = new Dictionary<string, string> { ["Mode"] = "Apply", ["Tuner"] = "Manual", ["Docp"] = "Profile #2" };

        var prev = recipe.Preview(img, prms);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Set 'Ai Overclock Tuner' Optimal & Failsafe default -> 1 (Manual)", Steps(prev));
        Assert.Contains("Set 'D.O.C.P.' Optimal & Failsafe default -> 1 (Profile #2)", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-aod-menu-expose", ("Mode", "Apply"), ("Tuner", "Manual"), ("Docp", "Profile #2"));
        Assert.Equal(1, Def(after, "Ai Overclock Tuner", Ocmr));
        Assert.Equal(1, Def(after, "D.O.C.P.", Ocmr));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Ai Overclock Tuner", Ocmr).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "- VDDSOC Voltage Override", Ocmr).Visibility);
    }

    // ---------------------------------------------------------------- uefi.wrx80-cbs-ecc

    [Fact]
    public void CbsEcc_UnlockOnly_IsInfo_AndApplyWritesEccSymbolSizeAndUeccRetry()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-cbs-ecc");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        Assert.Contains("Found 9 WRX80 CBS ECC option(s) (2 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'DRAM ECC Enable'", Steps(p));
        Assert.Contains("Unhide submenu 'ECC Configuration'", Steps(p));
        Assert.DoesNotContain("Set 'DRAM ECC Enable'", Steps(p));
        Assert.Contains("setup_var_cv AmdSetup:0x", Cmds(p));

        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-cbs-ecc");
        var prms = new Dictionary<string, string>
        {
            ["Mode"] = "Apply",
            ["Ecc"] = "Enable",
            ["SymbolSize"] = "x8",
            ["UeccRetry"] = "Disable",
        };
        var prev = recipe.Preview(img, prms);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Set 'DRAM ECC Enable' Optimal & Failsafe default -> 1 (Enabled)", Steps(prev));
        Assert.Contains("Set 'DRAM ECC Symbol Size' Optimal & Failsafe default -> 1 (x8)", Steps(prev));
        Assert.Contains("Set 'DRAM UECC Retry' Optimal & Failsafe default -> 2 (Disabled)", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-cbs-ecc",
            ("Mode", "Apply"), ("Ecc", "Enable"), ("SymbolSize", "x8"), ("UeccRetry", "Disable"));
        Assert.Equal(1, Def(after, "DRAM ECC Enable", Cbs));
        Assert.Equal(1, Def(after, "DRAM ECC Symbol Size", Cbs));
        Assert.Equal(2, Def(after, "DRAM UECC Retry", Cbs));
        // Rows without a parameter stay at their firmware default.
        Assert.Equal(0, Def(after, "RCD Parity", Cbs));
    }

    // ---------------------------------------------------------------- uefi.wrx80-cbs-nps

    [Fact]
    public void CbsNps_Apply_ResolvesByLabelText_NotByValue_AodAndCbsOrderDiffer()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-cbs-nps");

        var p0 = PreviewOf(rom, "uefi.wrx80-cbs-nps");
        Assert.True(p0.IsApplicable, p0.Summary);
        Assert.Equal(SecuritySeverity.Info, p0.RiskLevel);
        Assert.Contains("Found 8 WRX80 NUMA/NPS option(s) (2 hidden/locked", p0.Summary);
        Assert.Contains("Unhide submenu 'NUMA nodes per socket'", Steps(p0));

        // CBS lists NPS0..NPS4 then Auto; AOD lists Auto first. NPS4 is option index 3 on CBS and 4 on AOD: the
        // recipe must pick 'NPS4' on both, never the same index.
        var prms = new Dictionary<string, string> { ["Mode"] = "Apply", ["Nps"] = "NPS4" };
        var prev = recipe.Preview(img, prms);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);
        Assert.Contains("Set 'NUMA nodes per socket' Optimal & Failsafe default -> 3 (NPS4)", Steps(prev));
        Assert.Contains("Set 'NUMA nodes per socket' Optimal & Failsafe default -> 4 (NPS4)", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-cbs-nps", ("Mode", "Apply"), ("Nps", "NPS4"));
        Assert.Equal(3, Def(after, "NUMA nodes per socket", Cbs));
        Assert.Equal(4, Def(after, "NUMA nodes per socket", Aod));
        Assert.Equal(SetupVisibility.Normal, Find(after, "NUMA nodes per socket", Aod).Visibility);
    }

    [Fact]
    public void CbsNps_Apply_InterleavingByLabelText_AndUnknownLabelIsNotGuessed()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-cbs-nps");

        var prev = recipe.Preview(img, new Dictionary<string, string>
        {
            ["Mode"] = "Apply",
            ["Interleaving"] = "Disabled",
            ["InterleaveSize"] = "2 KB",
        });
        Assert.Contains("Set 'Memory interleaving' Optimal & Failsafe default -> 0 (Disabled)", Steps(prev));
        Assert.Contains("Set 'Memory interleaving size' Optimal & Failsafe default -> 3 (2 KB)", Steps(prev));

        // NPS8 is not offered on WRX80: the recipe notes it and leaves the row unlock-only.
        var bad = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "Apply", ["Nps"] = "NPS8" });
        Assert.Contains("Unhide 'NUMA nodes per socket' (unlock only; 'NPS8' is not offered", Steps(bad));
        Assert.DoesNotContain("Set 'NUMA nodes per socket'", Steps(bad));
    }

    // ---------------------------------------------------------------- uefi.wrx80-cbs-memclk-2000

    [Fact]
    public void CbsMemclk_UnlockOnly_IsWarning_AndApplySelects2000MHzByLabel()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-cbs-memclk-2000");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 2 WRX80 Memory Clock Speed option(s) (2 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'Memory Clock Speed'", Steps(p));
        Assert.Contains("setup_var_cv AmdSetup:0x", Cmds(p));
        Assert.Contains("setup_var_cv AOD_SETUP:0x", Cmds(p));

        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-cbs-memclk-2000");
        var prev = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "Apply", ["ClockMhz"] = "2000" });
        Assert.Equal(SecuritySeverity.Danger, prev.RiskLevel);              // spec: high risk in Apply mode
        Assert.Contains("Set 'Memory Clock Speed' Optimal & Failsafe default -> 6 (2000MHz)", Steps(prev));
        Assert.Contains("setup_var_cv AmdSetup:0x", Cmds(prev));
        Assert.Contains("0x6", Cmds(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-cbs-memclk-2000", ("Mode", "Apply"), ("ClockMhz", "2000"));
        Assert.Equal(6, Def(after, "Memory Clock Speed", Cbs));
        Assert.Equal(6, Def(after, "Memory Clock Speed", Aod));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Memory Clock Speed", Cbs).Visibility);
    }

    [Fact]
    public void CbsMemclk_RefusesOutOfRange_AndNotesMissingLabel_WithoutGuessing()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-cbs-memclk-2000");

        var outOfRange = recipe.Preview(Fresh(rom), new Dictionary<string, string> { ["Mode"] = "Apply", ["ClockMhz"] = "5000" });
        Assert.Contains("outside the 800..4000 MHz", Steps(outOfRange));
        Assert.DoesNotContain("Set 'Memory Clock Speed'", Steps(outOfRange));

        var missing = recipe.Preview(Fresh(rom), new Dictionary<string, string> { ["Mode"] = "Apply", ["ClockMhz"] = "1867" });
        Assert.Contains("no option labelled 1867MHz", Steps(missing));
        Assert.DoesNotContain("Set 'Memory Clock Speed'", Steps(missing));
    }

    [Fact]
    public void CbsMemclk_IgnoresTheVendorSetupCopy_AndOnlyWritesTheCbsRow()
    {
        byte[] rom = BuildRom(Wrx80VendorQuestions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-cbs-memclk-2000");
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Found 1 WRX80 Memory Clock Speed option(s) (1 hidden/locked", p.Summary);

        var after = ApplyAndReload(rom, "uefi.wrx80-cbs-memclk-2000", ("Mode", "Apply"), ("ClockMhz", "2000"));
        Assert.Equal(6, Def(after, "Memory Clock Speed", Cbs));
        Assert.Equal(0, Def(after, "Memory Clock Speed", Setup));          // vendor 4-step copy untouched
    }

    // ---------------------------------------------------------------- uefi.wrx80-pbs-mmio-43

    [Fact]
    public void PbsMmio43_AsusPbsCopy_Selects43ByLabel()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-pbs-mmio-43");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 1 WRX80 MMIO above 4G limit option(s) (0 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'Mmio Above 4G Limit' (default unchanged; runtime command exported for current default 0/Auto)", Steps(p));

        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-pbs-mmio-43");
        var prev = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "Apply", ["Bits"] = "43" });
        Assert.Contains("Set 'Mmio Above 4G Limit' Optimal & Failsafe default -> 6 (43)", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-pbs-mmio-43", ("Mode", "Apply"), ("Bits", "43"));
        Assert.Equal(6, Def(after, "Mmio Above 4G Limit", Pbs));           // option '43' (index 6)
    }

    [Fact]
    public void PbsMmio43_VendorCopy_SelectsByBitCountLabel_40bitTo43bit()
    {
        byte[] rom = BuildRom(Wrx80VendorQuestions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.wrx80-pbs-mmio-43");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Found 1 WRX80 MMIO above 4G limit option(s) (1 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'Above 4GB MMIO Limit' (default unchanged; runtime command exported for current default 0/40bit (1TB))", Steps(p));

        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.wrx80-pbs-mmio-43");
        var prev = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "Apply", ["Bits"] = "42" });
        Assert.Contains("Set 'Above 4GB MMIO Limit' Optimal & Failsafe default -> 2 (42bit (4TB))", Steps(prev));

        var after = ApplyAndReload(rom, "uefi.wrx80-pbs-mmio-43", ("Mode", "Apply"), ("Bits", "43"));
        Assert.Equal(3, Def(after, "Above 4GB MMIO Limit", Setup));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Above 4GB MMIO Limit", Setup).Visibility);
    }

    // ---------------------------------------------------------------- uefi.amd-cbs-aod-unhide

    [Fact]
    public void AmdCbsAodUnhide_IsMenuVisibilityOnly_NoCommands_AndLeavesOcmrAndSetupAlone()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        var p = PreviewOf(rom, "uefi.amd-cbs-aod-unhide");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        // 19 CBS + 5 named AOD + 4 PBS rows = 28; the nameless AOD filler numeric is skipped, the ASUS OCMR rows
        // and the AMI Setup store are not part of this recipe.
        Assert.Contains("Found 28 WRX80 AMD HII (AOD/CBS/PBS) option(s)", p.Summary);
        Assert.Contains("Unhide submenu 'NUMA nodes per socket'", Steps(p));
        Assert.Contains("Unhide 'CoreVoltageVRMOverride Value' (unlock only)", Steps(p));
        Assert.Contains("Unhide 'SoC Voltage' (unlock only)", Steps(p));
        Assert.DoesNotContain("Ai Overclock Tuner", Steps(p));              // ASUS OCMR block is a separate recipe
        Assert.Equal("", Cmds(p));                                          // never exports a runtime command

        var img = Fresh(rom);
        var res = PlanOf(img, "uefi.amd-cbs-aod-unhide");
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(0, res.RuntimeCommands.Count);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        var after = (UefiFirmwareImage)Engine.Load(built.OutputBytes, "wrx80_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);

        Assert.Equal(SetupVisibility.Normal, Find(after, "CoreVoltageVRMOverride Value", Pbs).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "SoC Voltage", Aod).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "PCIe Slot1 Configuration", Pbs).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "NUMA nodes per socket", Aod).Visibility);
        // Not ours: the ASUS Ai Tweaker row and the AMI Setup store stay suppressed / untouched.
        Assert.Equal(SetupVisibility.Suppressed, Find(after, "Ai Overclock Tuner", Ocmr).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Bootup NumLock State", Setup).Visibility);
        // No default was rewritten (menu visibility only).
        Assert.Equal(255, Def(after, "CoreVoltageVRMOverride Value", Pbs));
    }

    // ---------------------------------------------------------------- parameter validation

    [Fact]
    public void Wrx80Recipes_InvalidMode_IsRejectedByValidateParameters()
    {
        byte[] rom = BuildRom(Wrx80Questions(), efs: true, marker: "WRX80");
        foreach (string id in Wrx80Ids)
        {
            var p = PreviewOf(rom, id, ("Mode", "Applyy"));
            Assert.False(p.IsApplicable, $"{id} must reject an invalid Mode value: {p.Summary}");
            Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", p.Summary);
        }
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    /// <summary>
    /// One AMI Setup form set with the fixture's questions. The VarStore byte offset is derived from
    /// (VarStore, name) so two copies of the same row in the same store share one byte - the same layout the real
    /// merged model has (ASUS ships two 'Ai Overclock Tuner' copies at OCMR+0x0), which is what the recipes' target
    /// key (name + store + offset) dedupes.
    /// <paramref name="efs"/> appends a "$PSP" directory table at 0x20000 (4 KB aligned) so
    /// <c>AmdEfsParser.TryParse</c> recognises an AMD EFS image; <paramref name="marker"/> writes an ASCII marker
    /// (WRX80 / sWRX8 / ChagallWS) at 0x21800 so the gate is satisfied from the image bytes alone.
    /// </summary>
    private static byte[] BuildRom(TestQ[] questions, bool efs = false, string? marker = null)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "WRX80 Setup", "Advanced" };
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
        static byte[] NumericQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off, long min, long max, long step)
        {
            int size = (min > 0xFFFF || max > 0xFFFF || step > 0xFFFF) ? 4
                     : (min > 0xFF || max > 0xFF || step > 0xFF) ? 2 : 1;
            var d = new List<byte>();
            void U16(ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
            void N(long v, int n) { for (int k = 0; k < n; k++) d.Add((byte)(v >> (8 * k))); }
            U16(ps); U16(hs); U16(qid); U16(vsid); U16(off);
            d.Add(0);
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2));
            N(min, size); N(max, size); N(step, size);
            return d.ToArray();
        }
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>();
            void U16(ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
            U16(ps); U16(hs); U16(qid); U16(vsid); U16(off);
            d.Add(0);
            d.Add(0);
            d.Add(32);
            d.Add(0);
            return d.ToArray();
        }
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort fid)
        {
            byte[] d = new byte[13];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), 0);
            d[10] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(11, 2), fid);
            return d;
        }
        static byte[] DefaultOp(ushort defaultId, long value, int size)
        {
            var d = new List<byte> { (byte)defaultId, (byte)(defaultId >> 8) };
            d.Add(size == 1 ? (byte)0x00 : size == 2 ? (byte)0x01 : (byte)0x02);
            for (int k = 0; k < size; k++) d.Add((byte)(value >> (8 * k)));
            return d.ToArray();
        }
        static ushort OffFor(string store, string name)
        {
            int h = 17;
            foreach (char c in (store + "|" + name).ToLowerInvariant())
                h = (int)(((long)h * 31 + c) & 0x7FFFFFF);
            return (ushort)(0x20 + (h % 0x180));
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
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });   // form 0x2710 "Advanced"

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort qid = (ushort)(0x10 + i);
            ushort off = OffFor(q.VarStore, q.Name);
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }
            switch (q.Kind)
            {
                case QKind.Numeric:
                {
                    int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                             : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                    Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                    Emit(0x5B, false, DefaultOp(0x0000, q.Default, size));
                    Emit(0x5B, false, DefaultOp(0x0001, q.Default, size));
                    Emit(0x29, false);
                    break;
                }
                case QKind.String:
                    Emit(0x1C, true, StringQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                    Emit(0x29, false);
                    break;
                case QKind.SubmenuRef:
                    Emit(0x0F, false, RefQ((ushort)(m.NameIdx + 1), 2, qid, 0x2710));
                    break;
                default:
                    Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off));
                    for (int j = 0; j < m.OptIdx.Length; j++)
                        Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
                    Emit(0x29, false);
                    break;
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

        if (!efs && marker == null) return fv;

        // 0x22000 byte image: FV at 0, optional AMD $PSP directory at 0x20000 and marker string at 0x21800.
        byte[] image = new byte[0x22000];
        Array.Fill(image, (byte)0xFF);
        Buffer.BlockCopy(fv, 0, image, 0, fv.Length);
        if (efs)
        {
            int d = 0x20000;
            Encoding.ASCII.GetBytes("$PSP").CopyTo(image, d);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(d + 4, 4), 0);   // stored checksum (not validated here)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(d + 8, 4), 1);   // one entry
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(d + 12, 4), 0);  // additional info
            image[d + 16] = 0x01;                                                   // entry: PSP bootloader
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(d + 20, 4), 0x40); // size
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(d + 24, 8), 0x1000);
        }
        if (marker != null)
            Encoding.ASCII.GetBytes(marker).CopyTo(image, 0x21800);
        return image;
    }
}
