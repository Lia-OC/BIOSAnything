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
/// AM5-deep recipe wave (research/am5-mods-deep-2026-12-27.md §11): the six recipes registered from
/// <see cref="RecipeRegistryAm5Deep"/> — PBO limits (S1), Curve Optimizer / Curve Shaper (S2), FCLK/UCLK (S4),
/// Promontory 21 chipset menu (S6), AMD PBS lane bifurcation (S7), AGESA memory MBIST (S10) — plus the shared AM5
/// gate (<c>Am5DeepGates</c>).
/// <para>
/// Every ROM is synthetic: one AMI Setup form set, one OneOf (option value = option index, option 0 =
/// OptimalDefault) / Numeric (EFI_IFR_NUMERIC + 0x5B defaults) / String (0x1C) / SubmenuRef (EFI_IFR_REF pointing at
/// the form itself so the parser borrows its VarStore, exactly like the real CBS SubmenuRefs at offset 0) per
/// question. The AM5 VarStore names are the real per-family ones (AodSetupRpl, AmdSetupRPL, AMD_PBS_SETUP, ASUS
/// OCMR). Real-board behaviour (12 stock ROMs) is recorded in the project research notes.
/// </para>
/// </summary>
public sealed class Am5DeepRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Aod = "AodSetupRpl";
    private const string Cbs = "AmdSetupRPL";
    private const string Pbs = "AMD_PBS_SETUP";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string Setup = "Setup";

    private static readonly string[] Am5Ids =
    [
        "uefi.am5-pbo-limits",
        "uefi.am5-curve-optimizer",
        "uefi.am5-fclk-uclk",
        "uefi.am5-prom21-chipsets",
        "uefi.am5-pbs-bifurcation",
        "uefi.am5-mbist",
    ];

    private const string RejectText = "AMD AM5 only";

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

    // ---------------------------------------------------------------- fixture

    /// <summary>
    /// AM5-like Setup model. Carries the real per-family VarStores (AodSetupRpl / AmdSetupRPL / AMD_PBS_SETUP / ASUS
    /// OCMR) and the §11 S1/S2/S4/S6/S7/S10 question names. Three deliberate gate traps are included and must NOT
    /// reject the image (research §1.1 [VER 12 ROMs]): CBS <c>SEV Control</c> + <c>SEV-ES ASID Space Limit</c> (present
    /// on every stock AM5 ROM, would trip <c>Am4Gates.EpycMarker</c>) and the MSI AM5 names <c>AVX2 Control</c> /
    /// <c>Memory Controller Voltage</c> (would trip <c>Am4Gates.IntelMarker</c>).
    /// </summary>
    private static TestQ[] Am5Questions() =>
    [
        // ---------- AOD: PBO surface (S1), all Suppressed on every stock board
        Q(Aod, "PBO Limits", ["Auto", "Disable", "Motherboard", "Manual"]),
        QN(Aod, "PPT Limit [mW]", 0, 4294967295),
        QN(Aod, "TDC Limit [mA]", 0, 4294967295),
        QN(Aod, "EDC Limit [mA]", 0, 4294967295),
        Q(Aod, "Precision Boost Overdrive Scalar Ctrl", ["Auto", "Manual"]),
        Q(Aod, "Precision Boost Overdrive Scalar", ["1X", "2X", "3X", "4X", "5X", "6X", "7X", "8X", "9X", "10X"]),
        Q(Aod, "CPU Boost Clock Override", ["Disabled", "Enabled (Positive)", "Enabled (Negative)"]),
        QN(Aod, "Max CPU Boost Clock Override(+)", 25, 200, step: 25, def: 25),
        QN(Aod, "Max CPU Boost Clock Override(-)", 25, 1000, step: 25, def: 25),
        Q(Aod, "Platform Thermal Throttle Ctrl", ["Manual", "Auto"]),
        QN(Aod, "Platform Thermal Throttle Limit", 0, 255),
        Q(Aod, "Precision Boost Overdrive", ["Auto", "Disable", "Enabled", "Advanced"], hidden: false),
        // ---------- AOD: Curve Optimizer / Curve Shaper (S2)
        Q(Aod, "Curve Optimizer", ["Disable", "All Cores", "Per Core", "Per CCD"]),
        Q(Aod, "All Core Curve Optimizer Sign", ["Positive", "Negative"]),
        QN(Aod, "All Core Curve Optimizer Magnitude", 0, 30),
        QSub(Aod, "Curve Shaper"),
        Q(Aod, "Min Frequency - Low Temperature", ["Auto", "Enable", "Disable"], hidden: false),
        Q(Aod, "Min Frequency - Low Temperature Sign", ["Positive", "Negative"]),
        QN(Aod, "Min Frequency - Low Temperature Magnitude", 0, 30),
        Q(Aod, "Max Frequency - High Temperature", ["Auto", "Enable", "Disable"], hidden: false),
        Q(Aod, "Max Frequency - High Temperature Sign", ["Positive", "Negative"]),
        QN(Aod, "Max Frequency - High Temperature Magnitude", 0, 30),
        Q(Aod, "GFX Curve Optimizer", ["Disable", "GFX Curve Optimizer"], hidden: false),
        // ---------- AOD: FCLK / UCLK (S4)
        Q(Aod, "UCLK DIV1 MODE", ["Auto", "UCLK=MEMCLK", "UCLK=MEMCLK/2"], hidden: false),
        Q(Aod, "Infinity Fabric Frequency and Dividers", ["Auto", "1000 MHz", "1800 MHz", "2000 MHz", "2167 MHz"], hidden: false),
        Q(Aod, "Memory Target Speed", ["Auto", "2000 MTs", "4000 MTs", "6000 MTs", "6400 MTs"]),
        Q(Aod, "Active Memory Timing Settings", ["Auto", "Enabled"], hidden: false),
        Q(Aod, "Fclk VDCI Mode Pref", ["Auto", "Predictive"], hidden: false),
        // ---------- ASUS OCMR: per-core / per-CCD CO copies + a BIOS text field (S2/S1)
        Q(Ocmr, "Core 0 Curve Optimizer Sign", ["Positive", "Negative"]),
        QN(Ocmr, "Core 0 Curve Optimizer Magnitude", 0, 60),
        Q(Ocmr, "CCD 0 Curve Optimizer Sign", ["Positive", "Negative"]),
        QN(Ocmr, "CCD 0 Curve Optimizer Magnitude", 0, 60),
        Q(Ocmr, "CCD 1 Curve Optimizer Sign", ["Positive", "Negative"]),
        QN(Ocmr, "CCD 1 Curve Optimizer Magnitude", 0, 60),
        QS(Ocmr, "Max CPU Boost Clock Override(+)"),
        // ---------- CBS: gate traps + Decoy submenu at offset 0 + PROM21 (S6) + MBIST (S10) + DDR5 marker
        Q(Cbs, "SEV Control", ["Disable", "Enable", "Auto"], hidden: false),
        Q(Cbs, "AVX2 Control", ["Auto", "Enabled", "Disabled"], hidden: false),
        Q(Cbs, "Memory Controller Voltage", ["Auto", "Manual"], hidden: false),
        QSub(Cbs, "CPU Common Options", hidden: false),
        QSub(Cbs, "PROM21 Chipset Common Options"),
        QSub(Cbs, "PROM21 Chipset PCIe Port Configuration Options", hidden: false),
        QN(Cbs, "PROM21 Chipset Specific Features", 0, 255, def: 0, hidden: false),
        Q(Cbs, "PROM21 Chipset Revision", ["A1", "A2", "Auto"], hidden: false),
        Q(Cbs, "PCIe Port 0", ["Disable", "Enable", "Auto"], hidden: false),
        Q(Cbs, "PCIe Port 0 Target Speed", ["GEN1", "GEN2", "GEN3"]),
        Q(Cbs, "PCIe Port 0 Lane Reversal", ["Disable", "Enable", "Auto"]),
        Q(Cbs, "PCIe Port 4", ["Disable", "Enable", "Auto"], hidden: false),
        Q(Cbs, "PCIe Port 4 Target Speed", ["GEN1", "GEN2", "GEN3"]),
        Q(Cbs, "PCIe Port 4 Lane Reversal", ["Disable", "Enable", "Auto"]),
        QSub(Cbs, "DDR Memory MBIST", hidden: false),
        Q(Cbs, "MBIST Enable", ["Disabled", "Enabled", "Auto"], hidden: false),
        Q(Cbs, "MBIST Test Mode", ["Interface Mode", "Data Eye Mode", "Both", "Auto"]),
        Q(Cbs, "MBIST Aggressors", ["Disabled", "Enabled", "Auto"]),
        Q(Cbs, "MBIST Per Bit Slave Die Reporting", ["Disabled", "Enabled", "Auto"]),
        Q(Cbs, "Action on BIST Failure", ["Do nothing", "Down-CCD", "Auto"], hidden: false),
        Q(Cbs, "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], hidden: false),
        // ---------- AMD PBS: bifurcation (S7), all Suppressed
        Q(Pbs, "PCIe/GFX Lanes Configuration", ["x8", "x4x4"]),
        Q(Pbs, "PCIe/GFX Lanes Configuration", ["x16", "x8x8", "x8x4x4", "x4x4x4x4"]),
        Q(Pbs, "PCIe Slot Present Check", ["Disabled", "Enabled"]),
        Q(Pbs, "Primary Video Adaptor", ["Int Graphics (IGD)", "Ext Graphics (PEG)"]),
        Q(Pbs, "Unused GPP Clocks Off", ["Disabled", "Enabled"]),
        Q(Pbs, "Clock Power Management(CLKREQ#)", ["Disabled", "Enabled"]),
        Q(Pbs, "GPP0 SSC control", ["Enabled", "Disabled"]),
        Q(Pbs, "GPP1 SSC control", ["Enabled", "Disabled"]),
        Q(Pbs, "External CLK Control", ["Auto", "eCLK0, GPP0-PCIe, GPP0-CPU"]),
    ];

    /// <summary>Intel Z890-like: dozens of DDR5 names (IsAm5Platform is TRUE there) but no AMD AOD/CBS/PBS marker.</summary>
    private static TestQ[] IntelDdr5Questions(bool withIntelMarker) =>
    [
        Q(Setup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], hidden: false),
        Q(Setup, withIntelMarker ? "Speed Shift" : "Bootup NumLock State", ["Disabled", "Enabled"], hidden: false),
    ];

    /// <summary>AM4-like: AMD CBS/AOD stores (AMD_PBS_SETUP / AOD_SETUP) and the AM4 CO/PBO names, but DDR4 (no DDR5/EXPO/MCR).</summary>
    private static TestQ[] Am4Questions() =>
    [
        Q("AOD_SETUP", "Precision Boost Overdrive", ["Auto", "Disabled", "Enabled", "Manual"]),
        Q("AOD_SETUP", "Curve Optimizer", ["Auto", "All Cores", "Per Core"]),
        Q("AOD_SETUP", "UCLK DIV1 MODE", ["Auto", "UCLK=MEMCLK"], hidden: false),
        Q("AMD_PBS_SETUP", "PCIe/GFX Lanes Configuration", ["x16", "x8x8"]),
        Q("AmdSetup", "FCLK Frequency", ["Auto", "1800MHz", "2000MHz"], hidden: false),
    ];

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "am5.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "am5_after.rom",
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

    /// <summary>Numeric value encoded in the option whose TEXT is <paramref name="label"/> (values are resolved by text).</summary>
    private static long OptValue(SetupQuestion q, string label)
    {
        var o = q.Options.FirstOrDefault(x => x.Text.Trim().Equals(label, StringComparison.OrdinalIgnoreCase));
        Assert.True(o != null, $"option '{label}' not on '{q.Name}' (options: {string.Join(", ", q.Options.Select(x => x.Text))})");
        return o!.Value;
    }

    private static string Steps(ModRecipePreview p) => string.Join(" | ", p.PlannedSteps);

    private static string Cmds(ModRecipePreview p) => string.Join(" | ", p.RuntimeCommands);

    // ---------------------------------------------------------------- registration

    [Fact]
    public void Am5Recipes_AreRegisteredWithUniqueIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in Am5Ids)
        {
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered in UefiEngineBootstrap.CreateRecipes()");
            var r = recipes.First(x => x.Id == id);
            var pr = (IParameterizedModRecipe)r;
            Assert.True(pr.Parameters.Any(p => p.Key == "Mode" && p.DefaultValue == "UnlockOnly"), $"{id} must default to Mode=UnlockOnly");
            Assert.True(pr.Parameters.Count >= 2, $"{id} must expose Mode plus at least one recipe parameter");
            Assert.Equal(ModRecipeCategory.Performance, r.Category);
            Assert.True(r.Name.Length <= 90, $"{id} Name is {r.Name.Length} chars (> 90)");
            Assert.True(r.SupportedFamilies.Contains(FirmwareFamily.UefiAmiAptio), $"{id} must support the AMI Aptio UEFI family");
        }
    }

    // ---------------------------------------------------------------- gate

    [Fact]
    public void Am5Gate_ApplicableOnAm5LikeRom_DespiteAm5FalsePositiveNames()
    {
        byte[] rom = BuildRom(Am5Questions());
        var img = Fresh(rom);

        // The fixture really carries the three names that would break the AM4-wave vetoes.
        Assert.True(All(img, "SEV Control", Cbs).Count > 0, "fixture must carry CBS 'SEV Control' (every stock AM5 ROM does)");
        Assert.True(All(img, "AVX2 Control", Cbs).Count > 0, "fixture must carry MSI AM5 'AVX2 Control'");
        Assert.True(All(img, "Memory Controller Voltage", Cbs).Count > 0, "fixture must carry MSI AM5 'Memory Controller Voltage'");

        foreach (string id in Am5Ids)
        {
            var p = PreviewOf(rom, id);
            Assert.True(p.IsApplicable, $"{id} must be applicable on an AM5-like ROM: {p.Summary}");
            Assert.DoesNotContain(RejectText, p.Summary);
        }
    }

    [Fact]
    public void Am5Gate_RejectsIntelDdr5_WithoutAmdMarker_AndWithIntelMarkers()
    {
        byte[] noMarker = BuildRom(IntelDdr5Questions(withIntelMarker: false));
        byte[] withMarker = BuildRom(IntelDdr5Questions(withIntelMarker: true));

        foreach (byte[] rom in new[] { noMarker, withMarker })
        {
            foreach (string id in Am5Ids)
            {
                var p = PreviewOf(rom, id);
                Assert.False(p.IsApplicable, $"{id} must be N/A on an Intel DDR5 image: {p.Summary}");
                Assert.Contains("AMD AM5 only", p.Summary);
            }
        }
    }

    [Fact]
    public void Am5Gate_RejectsAm4LikeRom()
    {
        byte[] rom = BuildRom(Am4Questions());
        foreach (string id in Am5Ids)
        {
            var p = PreviewOf(rom, id);
            Assert.False(p.IsApplicable, $"{id} must be N/A on an AM4-like (DDR4) image: {p.Summary}");
            Assert.Contains(RejectText, p.Summary);
        }
    }

    // ---------------------------------------------------------------- S1 PBO limits

    [Fact]
    public void Am5PboLimits_UnlockOnly_IsInfoRisk_AndFindsEveryTarget()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-pbo-limits");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);                         // spec: Info for UnlockOnly
        Assert.Contains("Found 12 AM5 PBO limit option(s) (12 hidden/locked", p.Summary);
        Assert.Contains("PBO Limits", Steps(p));
        Assert.Contains("PPT Limit [mW]", Steps(p));
        Assert.Contains("Platform Thermal Throttle Limit", Steps(p));
        Assert.DoesNotContain("Set 'PBO Limits'", Steps(p));                      // UnlockOnly never rewrites
        Assert.DoesNotContain("Companion", Steps(p));                             // and never touches the menu selector
        Assert.Contains("setup_var_cv", Cmds(p));
    }

    [Fact]
    public void Am5PboLimits_Apply_WritesLimitsScalarBoostThermal_AndAdvancedSelector()
    {
        byte[] rom = BuildRom(Am5Questions());
        var img = Fresh(rom);
        var p = (IParameterizedModRecipe)Recipe("uefi.am5-pbo-limits");
        var prms = new Dictionary<string, string>
        {
            ["Mode"] = "Apply",
            ["PptMw"] = "162000",
            ["TdcA"] = "120",
            ["EdcA"] = "180",
            ["Scalar"] = "500",
            ["BoostPlus"] = "200",
            ["ThermalLimit"] = "85",
        };
        var prev = p.Preview(img, prms);
        long scalar5x = OptValue(Find(img, "Precision Boost Overdrive Scalar", Aod), "5X");

        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Warning, prev.RiskLevel);                   // spec: Warning for Apply
        Assert.Contains("Set 'PBO Limits' Optimal & Failsafe default -> 3 (Manual)", Steps(prev));
        Assert.Contains("Set 'Precision Boost Overdrive Scalar Ctrl' Optimal & Failsafe default -> 1 (Manual)", Steps(prev));
        Assert.Contains($"Set 'Precision Boost Overdrive Scalar' Optimal & Failsafe default -> {scalar5x} (5X)", Steps(prev));
        Assert.Contains("Set 'CPU Boost Clock Override' Optimal & Failsafe default -> 1 (Enabled (Positive))", Steps(prev));
        Assert.Contains("Set 'Max CPU Boost Clock Override(+)' Optimal & Failsafe default -> 200", Steps(prev));
        Assert.Contains("Set 'Platform Thermal Throttle Limit' Optimal & Failsafe default -> 85", Steps(prev));
        Assert.Contains("Companion: set 'Precision Boost Overdrive' Optimal & Failsafe default -> 3 (Advanced)", Steps(prev));
        // PPT/TDC/EDC are 0xFFFFFFFF-sentinel numerics: runtime command only, never a default rewrite.
        Assert.Contains("PPT Limit [mW]: setup_var_cv AodSetupRpl", Cmds(prev));
        Assert.Contains("0x278D0", Cmds(prev));                                   // 162000
        Assert.Contains("0x1D4C0", Cmds(prev));                                   // 120000
        Assert.Contains("0x2BF20", Cmds(prev));                                   // 180000
        Assert.DoesNotContain("Set 'PPT Limit [mW]'", Steps(prev));

        // Real rebuild + reload: the rewritten defaults survive and the sentinel numerics were not touched.
        var after = ApplyAndReload(rom, "uefi.am5-pbo-limits", prms.Select(kv => (kv.Key, kv.Value)).ToArray());
        var pboLimits = Find(after, "PBO Limits", Aod);
        Assert.Equal(OptValue(pboLimits, "Manual"), Def(after, "PBO Limits", Aod));
        Assert.Equal(OptValue(Find(after, "Precision Boost Overdrive", Aod), "Advanced"), Def(after, "Precision Boost Overdrive", Aod));
        Assert.Equal(1, Def(after, "Precision Boost Overdrive Scalar Ctrl", Aod));
        Assert.Equal(scalar5x, Def(after, "Precision Boost Overdrive Scalar", Aod));
        Assert.Equal(1, Def(after, "CPU Boost Clock Override", Aod));
        Assert.Equal(200, Def(after, "Max CPU Boost Clock Override(+)", Aod));
        Assert.Equal(85, Def(after, "Platform Thermal Throttle Limit", Aod));
        Assert.Equal(0, Def(after, "PPT Limit [mW]", Aod));                       // runtime-command only
        Assert.Equal(0, Def(after, "TDC Limit [mA]", Aod));
    }

    [Fact]
    public void Am5PboLimits_RefusesZeroLimit_AndLeavesLimitsModePinned_WhenNoNumberGiven()
    {
        byte[] rom = BuildRom(Am5Questions());

        // 0 is the Auto encoding on AM5: refused, never written as "unlimited".
        var zero = PreviewOf(rom, "uefi.am5-pbo-limits", ("Mode", "Apply"), ("PptMw", "0"));
        Assert.True(zero.IsApplicable, zero.Summary);
        Assert.Contains("0 is the Auto encoding on AM5", Steps(zero));
        Assert.DoesNotContain("Set 'PPT Limit [mW]'", Steps(zero));
        Assert.DoesNotContain("Set 'PBO Limits'", Steps(zero));                   // no number -> Limits stays Keep

        // Both boost directions at once cannot be expressed by the AOD selector.
        var both = PreviewOf(rom, "uefi.am5-pbo-limits", ("Mode", "Apply"), ("BoostPlus", "200"), ("BoostMinus", "100"));
        Assert.Contains("BoostPlus and BoostMinus cannot both be set", Steps(both));
        Assert.DoesNotContain("Set 'CPU Boost Clock Override'", Steps(both));      // selector not written ...

        // Explicit Motherboard mode writes the selector without any numeric.
        var mb = PreviewOf(rom, "uefi.am5-pbo-limits", ("Mode", "Apply"), ("Limits", "Motherboard"));
        Assert.Contains("Set 'PBO Limits' Optimal & Failsafe default -> 2 (Motherboard)", Steps(mb));

        // The OCMR 'Max CPU Boost Clock Override(+)' String copy is unlock-only (BIOS text field) when BoostPlus is set.
        Assert.Contains("BIOS text field", Steps(both));
    }

    // ---------------------------------------------------------------- S2 Curve Optimizer

    [Fact]
    public void Am5CurveOptimizer_UnlockOnly_FindsTrioShaperRegionsAndVendorCopies()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-curve-optimizer");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Found 17 AM5 Curve Optimizer option(s)", p.Summary);
        Assert.Contains("Unhide submenu 'Curve Shaper'", Steps(p));
        Assert.Contains("GFX Curve Optimizer", Steps(p));                          // APU iGPU copy is matched (unlock only)
        Assert.DoesNotContain("Set 'Curve Optimizer'", Steps(p));
        Assert.Contains("setup_var_cv", Cmds(p));
    }

    [Fact]
    public void Am5CurveOptimizer_AllCoreNeg_SetsSelectorSignAndMagnitude()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-curve-optimizer", ("Mode", "AllCoreNeg"), ("Magnitude", "25"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Set 'Curve Optimizer' Optimal & Failsafe default -> 1 (All Cores)", Steps(p));
        Assert.Contains("Set 'All Core Curve Optimizer Sign' Optimal & Failsafe default -> 1 (Negative)", Steps(p));
        Assert.Contains("Set 'All Core Curve Optimizer Magnitude' Optimal & Failsafe default -> 25", Steps(p));

        var after = ApplyAndReload(rom, "uefi.am5-curve-optimizer", ("Mode", "AllCoreNeg"), ("Magnitude", "25"));
        Assert.Equal(1, Def(after, "Curve Optimizer", Aod));
        Assert.Equal(1, Def(after, "All Core Curve Optimizer Sign", Aod));
        Assert.Equal(25, Def(after, "All Core Curve Optimizer Magnitude", Aod));
        Assert.Equal(0, Def(after, "CCD 0 Curve Optimizer Magnitude", Ocmr));     // per-CCD copies untouched
    }

    [Fact]
    public void Am5CurveOptimizer_PerCcdNeg_WritesPerCcdOptionAndCcd0Ccd1()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-curve-optimizer", ("Mode", "PerCcdNeg"), ("Ccd0", "-20"), ("Ccd1", "-15"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Set 'Curve Optimizer' Optimal & Failsafe default -> 3 (Per CCD)", Steps(p));
        Assert.Contains("Set 'CCD 0 Curve Optimizer Sign' Optimal & Failsafe default -> 1 (Negative)", Steps(p));
        Assert.Contains("Set 'CCD 0 Curve Optimizer Magnitude' Optimal & Failsafe default -> 20", Steps(p));
        Assert.Contains("Set 'CCD 1 Curve Optimizer Magnitude' Optimal & Failsafe default -> 15", Steps(p));
        Assert.DoesNotContain("Set 'Core 0 Curve Optimizer", Steps(p));            // per-core stays unlocked only

        var after = ApplyAndReload(rom, "uefi.am5-curve-optimizer", ("Mode", "PerCcdNeg"), ("Ccd0", "-20"), ("Ccd1", "-15"));
        Assert.Equal(3, Def(after, "Curve Optimizer", Aod));
        Assert.Equal(1, Def(after, "CCD 0 Curve Optimizer Sign", Ocmr));
        Assert.Equal(20, Def(after, "CCD 0 Curve Optimizer Magnitude", Ocmr));
        Assert.Equal(1, Def(after, "CCD 1 Curve Optimizer Sign", Ocmr));
        Assert.Equal(15, Def(after, "CCD 1 Curve Optimizer Magnitude", Ocmr));
        Assert.Equal(0, Def(after, "Core 0 Curve Optimizer Magnitude", Ocmr));
    }

    [Fact]
    public void Am5CurveOptimizer_ShaperBand_EnablesOneRegionTriplet_AndRejectsUnknownRegion()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-curve-optimizer",
            ("Mode", "ShaperBand"), ("ShaperRegion", "Max Frequency - High Temperature"), ("ShaperMagnitude", "-15"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Set 'Max Frequency - High Temperature' Optimal & Failsafe default -> 1 (Enable)", Steps(p));
        Assert.Contains("Set 'Max Frequency - High Temperature Sign' Optimal & Failsafe default -> 1 (Negative)", Steps(p));
        Assert.Contains("Set 'Max Frequency - High Temperature Magnitude' Optimal & Failsafe default -> 15", Steps(p));
        // The other region keeps its Auto default.
        Assert.DoesNotContain("Set 'Min Frequency - Low Temperature'", Steps(p));

        // Underscore spelling and the 'max high' shorthand resolve to the same region.
        var shorthand = PreviewOf(rom, "uefi.am5-curve-optimizer",
            ("Mode", "ShaperBand"), ("ShaperRegion", "max_high"), ("ShaperMagnitude", "-10"));
        Assert.True(shorthand.IsApplicable, shorthand.Summary);
        Assert.Contains("Set 'Max Frequency - High Temperature' Optimal & Failsafe default -> 1 (Enable)", Steps(shorthand));

        var after = ApplyAndReload(rom, "uefi.am5-curve-optimizer",
            ("Mode", "ShaperBand"), ("ShaperRegion", "Max Frequency - High Temperature"), ("ShaperMagnitude", "-15"));
        Assert.Equal(1, Def(after, "Max Frequency - High Temperature", Aod));
        Assert.Equal(1, Def(after, "Max Frequency - High Temperature Sign", Aod));
        Assert.Equal(15, Def(after, "Max Frequency - High Temperature Magnitude", Aod));
        Assert.Equal(0, Def(after, "Min Frequency - Low Temperature", Aod));

        // A region that does not exist on the image rejects the whole recipe instead of silently doing nothing.
        var bad = PreviewOf(rom, "uefi.am5-curve-optimizer",
            ("Mode", "ShaperBand"), ("ShaperRegion", "Min Frequency - High Temperature"), ("ShaperMagnitude", "-10"));
        Assert.False(bad.IsApplicable, bad.Summary);
        Assert.Contains("No Curve Shaper region matches", bad.Summary);
    }

    // ---------------------------------------------------------------- S4 FCLK / UCLK

    [Fact]
    public void Am5FclkUclk_Apply_WritesUclkFclkAndMemTargetByText()
    {
        byte[] rom = BuildRom(Am5Questions());

        var p = PreviewOf(rom, "uefi.am5-fclk-uclk");                              // default params: Keep
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Found 5 AM5 FCLK/UCLK option(s)", p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.DoesNotContain("Set '", Steps(p));

        var img = Fresh(rom);
        long fclk2000 = OptValue(Find(img, "Infinity Fabric Frequency and Dividers", Aod), "2000 MHz");
        long mem6000 = OptValue(Find(img, "Memory Target Speed", Aod), "6000 MTs");
        long uclk1to1 = OptValue(Find(img, "UCLK DIV1 MODE", Aod), "UCLK=MEMCLK");

        var a = PreviewOf(rom, "uefi.am5-fclk-uclk",
            ("Mode", "Apply"), ("UclkDiv1", "1to1"), ("FclkMhz", "2000"), ("MemTarget", "6000"));
        Assert.True(a.IsApplicable, a.Summary);
        Assert.Contains($"Set 'UCLK DIV1 MODE' Optimal & Failsafe default -> {uclk1to1} (UCLK=MEMCLK)", Steps(a));
        Assert.Contains($"Set 'Infinity Fabric Frequency and Dividers' Optimal & Failsafe default -> {fclk2000} (2000 MHz)", Steps(a));
        Assert.Contains($"Set 'Memory Target Speed' Optimal & Failsafe default -> {mem6000} (6000 MTs)", Steps(a));

        var after = ApplyAndReload(rom, "uefi.am5-fclk-uclk",
            ("Mode", "Apply"), ("UclkDiv1", "1to1"), ("FclkMhz", "2000"), ("MemTarget", "6000"));
        Assert.Equal(uclk1to1, Def(after, "UCLK DIV1 MODE", Aod));
        Assert.Equal(fclk2000, Def(after, "Infinity Fabric Frequency and Dividers", Aod));
        Assert.Equal(mem6000, Def(after, "Memory Target Speed", Aod));

        // 2to1 writes UCLK=MEMCLK/2 (value 0 in the fixture: option index 2), and an unoffered FCLK step is skipped.
        var b = PreviewOf(rom, "uefi.am5-fclk-uclk", ("Mode", "Apply"), ("UclkDiv1", "2to1"), ("FclkMhz", "1900"));
        Assert.Contains("Set 'UCLK DIV1 MODE' Optimal & Failsafe default -> 2 (UCLK=MEMCLK/2)", Steps(b));
        Assert.Contains("no option offers 1900", Steps(b));
        Assert.DoesNotContain("Set 'Infinity Fabric", Steps(b));
    }

    // ---------------------------------------------------------------- S6 PROM21

    [Fact]
    public void Am5Prom21_UnlocksTheCbsSubmenuGate_NextToDecoySubmenuAtOffsetZero()
    {
        byte[] rom = BuildRom(Am5Questions());
        var p = PreviewOf(rom, "uefi.am5-prom21-chipsets");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);                       // spec: Info/Warning for UnlockOnly
        Assert.Contains("Found 10 AM5 PROM21 chipset option(s)", p.Summary);
        // The whole point of the recipe: the CBS SubmenuRef q0x000D must survive the VarStore-offset-0 dedupe even
        // though 'CPU Common Options' sits at AmdSetupRPL+0x0 too.
        Assert.Contains("Unhide submenu 'PROM21 Chipset Common Options'", Steps(p));
        Assert.Contains("PCIe Port 4 Target Speed", Steps(p));
        Assert.DoesNotContain("CPU Common Options", Steps(p));
        Assert.DoesNotContain("Set '", Steps(p));
    }

    [Fact]
    public void Am5Prom21_ApplyPortSpeed_WritesOnlyTheSelectedPort_AndIsDangerRisk()
    {
        byte[] rom = BuildRom(Am5Questions());
        var img = Fresh(rom);
        var r = (IParameterizedModRecipe)Recipe("uefi.am5-prom21-chipsets");

        var keep = r.Preview(img, new Dictionary<string, string> { ["Mode"] = "Apply" });
        Assert.True(keep.IsApplicable, keep.Summary);
        Assert.Equal(SecuritySeverity.Warning, keep.RiskLevel);                    // Apply without PortSpeed writes nothing
        Assert.DoesNotContain("Set '", Steps(keep));

        var prms = new Dictionary<string, string> { ["Mode"] = "Apply", ["Port"] = "4", ["PortSpeed"] = "GEN3" };
        var p = r.Preview(img, prms);
        Assert.Equal(SecuritySeverity.Danger, p.RiskLevel);
        Assert.Contains("Set 'PCIe Port 4 Target Speed' Optimal & Failsafe default -> 2 (GEN3)", Steps(p));
        Assert.DoesNotContain("Set 'PCIe Port 0 Target Speed'", Steps(p));
        Assert.DoesNotContain("Set 'PCIe Port 4' ", Steps(p));                     // port enable/disable is never written

        var after = ApplyAndReload(rom, "uefi.am5-prom21-chipsets", ("Mode", "Apply"), ("Port", "4"), ("PortSpeed", "GEN3"));
        var port4 = All(after, "PCIe Port 4 Target Speed", Cbs);
        Assert.True(port4.Count > 0, "PCIe Port 4 Target Speed missing after reload");
        foreach (var q in port4) Assert.Equal(2, q.OptimalDefault ?? -1);          // GEN3 = option index 2
        foreach (var q in All(after, "PCIe Port 0 Target Speed", Cbs)) Assert.Equal(0, q.OptimalDefault ?? -1);
        Assert.Equal(SetupVisibility.Normal, Find(after, "PROM21 Chipset Common Options", null).Visibility);
    }

    // ---------------------------------------------------------------- S7 PBS bifurcation

    [Fact]
    public void Am5PbsBifurcation_ApplySplitsTheRightSelector_AndIsDangerRisk()
    {
        byte[] rom = BuildRom(Am5Questions());

        var u = PreviewOf(rom, "uefi.am5-pbs-bifurcation");
        Assert.True(u.IsApplicable, u.Summary);
        Assert.Equal(SecuritySeverity.Danger, u.RiskLevel);
        Assert.Contains("Found 9 AM5 PBS bifurcation option(s) (9 hidden/locked", u.Summary);
        Assert.DoesNotContain("Set '", Steps(u));

        var x8x8 = PreviewOf(rom, "uefi.am5-pbs-bifurcation", ("Mode", "Apply"), ("Lanes", "x8x8"));
        Assert.Equal(SecuritySeverity.Danger, x8x8.RiskLevel);
        // The 4-way selector (x16/x8x8/x8x4x4/x4x4x4x4) takes x8x8 = option index 1; the 2-way selector is skipped.
        Assert.Contains("Set 'PCIe/GFX Lanes Configuration' Optimal & Failsafe default -> 1 (x8x8)", Steps(x8x8));
        Assert.Contains("'x8x8' is not offered by this selector", Steps(x8x8));

        var x4x4 = PreviewOf(rom, "uefi.am5-pbs-bifurcation", ("Mode", "Apply"), ("Lanes", "x4x4"));
        Assert.Contains("Set 'PCIe/GFX Lanes Configuration' Optimal & Failsafe default -> 1 (x4x4)", Steps(x4x4));

        var after = ApplyAndReload(rom, "uefi.am5-pbs-bifurcation", ("Mode", "Apply"), ("Lanes", "x8x8"));
        var lanes = All(after, "PCIe/GFX Lanes Configuration", Pbs);
        Assert.Equal(2, lanes.Count);
        var four = lanes.First(q => q.Options.Count == 4);
        var two = lanes.First(q => q.Options.Count == 2);
        Assert.Equal(OptValue(four, "x8x8"), four.OptimalDefault ?? -1);
        Assert.Equal(OptValue(two, "x8"), two.OptimalDefault ?? -1);               // 2-way selector untouched (x8 = 0)
        Assert.Equal(SetupVisibility.Normal, Find(after, "Primary Video Adaptor", Pbs).Visibility);
    }

    // ---------------------------------------------------------------- S10 MBIST

    [Fact]
    public void Am5Mbist_UnlockOnly_IsInfoRisk_AndApplyWritesEnableAndTestMode()
    {
        byte[] rom = BuildRom(Am5Questions());

        var u = PreviewOf(rom, "uefi.am5-mbist");
        Assert.True(u.IsApplicable, u.Summary);
        Assert.Equal(SecuritySeverity.Info, u.RiskLevel);
        Assert.Contains("Found 6 AM5 MBIST option(s)", u.Summary);
        Assert.Contains("Unhide submenu 'DDR Memory MBIST'", Steps(u));
        Assert.DoesNotContain("Set '", Steps(u));

        var a = PreviewOf(rom, "uefi.am5-mbist", ("Mode", "Apply"), ("Mbist", "Enable"), ("TestMode", "DataEye"));
        Assert.True(a.IsApplicable, a.Summary);
        Assert.Equal(SecuritySeverity.Info, a.RiskLevel);
        Assert.Contains("Set 'MBIST Enable' Optimal & Failsafe default -> 1 (Enabled)", Steps(a));
        Assert.Contains("Set 'MBIST Test Mode' Optimal & Failsafe default -> 1 (Data Eye Mode)", Steps(a));

        var after = ApplyAndReload(rom, "uefi.am5-mbist", ("Mode", "Apply"), ("Mbist", "Enable"), ("TestMode", "DataEye"));
        Assert.Equal(1, Def(after, "MBIST Enable", Cbs));
        Assert.Equal(1, Def(after, "MBIST Test Mode", Cbs));
        Assert.Equal(SetupVisibility.Normal, Find(after, "MBIST Test Mode", Cbs).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "MBIST Aggressors", Cbs).Visibility);
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "AM5 Setup", "Advanced" };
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
            d.Add(0);                                           // question flags
            d.Add((byte)(size == 1 ? 0 : size == 2 ? 1 : 2));   // numeric size -> width of Min/Max/Step
            N(min, size); N(max, size); N(step, size);
            return d.ToArray();
        }
        static byte[] StringQ(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            var d = new List<byte>();
            void U16(ushort v) { d.Add((byte)v); d.Add((byte)(v >> 8)); }
            U16(ps); U16(hs); U16(qid); U16(vsid); U16(off);
            d.Add(0);        // question flags
            d.Add(0);        // min size
            d.Add(32);       // max size
            d.Add(0);        // flags
            return d.ToArray();
        }
        // EFI_IFR_REF: prompt/help/qid/vsid/vsin/qflags + RefFormId (self, 0x2710) -> parser borrows the form's VarStore.
        static byte[] RefQ(ushort ps, ushort hs, ushort qid, ushort fid)
        {
            byte[] d = new byte[13];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), 0);   // vsid
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), 0);   // vsin
            d[10] = 0;                                                      // question flags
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
            ushort qid = (ushort)(0x10 + i), off = (ushort)(0x10 + i);
            if (q.Hidden) { Emit(0x0A, true); Emit(0x46, false); }
            switch (q.Kind)
            {
                case QKind.Numeric:
                {
                    int size = (q.Min > 0xFFFF || q.Max > 0xFFFF || q.Step > 0xFFFF) ? 4
                             : (q.Min > 0xFF || q.Max > 0xFF || q.Step > 0xFF) ? 2 : 1;
                    Emit(0x07, true, NumericQ((ushort)(m.NameIdx + 1), 2, qid, VsId(q.VarStore), off, q.Min, q.Max, q.Step));
                    Emit(0x5B, false, DefaultOp(0x0000, q.Default, size)); // Standard -> OptimalDefault
                    Emit(0x5B, false, DefaultOp(0x0001, q.Default, size)); // Manufacturing -> FailsafeDefault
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
        return fv;
    }
}
