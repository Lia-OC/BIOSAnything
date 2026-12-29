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
/// Arrow Lake / LGA1851 recipe wave (research/arrow-lake-lga1851-deep.md): the six recipes registered from
/// <see cref="RecipeRegistryArrowLake"/> - <c>uefi.intel-undervolt-protection-unhide</c>, <c>uefi.intel-cep-unhide</c>,
/// <c>uefi.intel-acdc-loadline-unhide</c>, <c>uefi.intel-mta-arl-defaults</c>, <c>uefi.intel-resizebar-unhide</c> and
/// <c>uefi.intel-200s-boost-enable</c> - plus name normalisation and the LGA1851 gate.
/// <para>
/// Every ROM is synthetic: one AMI Setup form set, one question per row (OneOf with option value = option index and
/// a selectable default, Numeric with IFR min/max/step + defaults, String, or EFI_IFR_REF SubmenuRef) at distinct
/// byte offsets, using the real per-vendor VarStore names (CpuSetup, SaSetup, Setup, PchSetup,
/// VARSTORE_OCMR_SETTINGS_NAME, AmiOcSetuop). The fixture deliberately reproduces the LGA1851 traps: the same toggle
/// encoded with a different value per store (<c>Disabled</c> is 1 in the OCMR store and 0 in CpuSetup), three
/// same-named <c>CEP Enable</c> copies at consecutive offsets, the vendor spellings (<c>Resize BAR Support</c> vs
/// <c>Re-Size BAR Support</c>, <c>Intel(R) 200S Boost</c>, <c>Read DQS ODT Training*</c>, <c>Write Equalizationq</c>,
/// <c>CMD/CTL Drive Stength</c>), the ASUS String + hidden Numeric load-line pair and the OCMR + SaSetup training
/// duplication. Real-board behaviour (ASUS Z890 preset, MSI MEG Z890 ACE, Z790 HERO, AM5 B850M, AM4 C8DH) is
/// recorded in the project research notes.
/// </para>
/// </summary>
public sealed class ArrowLakeRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private const string Setup = "Setup";
    private const string Cpu = "CpuSetup";
    private const string Sa = "SaSetup";
    private const string Ocmr = "VARSTORE_OCMR_SETTINGS_NAME";
    private const string OcmrVar = "AmiOcSetuop";
    private const string Pch = "PchSetup";

    private static readonly string[] ArrowLakeIds =
    [
        "uefi.intel-undervolt-protection-unhide",
        "uefi.intel-cep-unhide",
        "uefi.intel-acdc-loadline-unhide",
        "uefi.intel-mta-arl-defaults",
        "uefi.intel-resizebar-unhide",
        "uefi.intel-200s-boost-enable",
    ];

    private const string RejectText = "Intel LGA1851";

    private enum QKind { OneOf, Numeric, String, SubmenuRef }

    private sealed record TestQ(
        string VarStore, string Name, QKind Kind, string[] Options,
        long Min, long Max, long Step, long Default, bool Hidden, int DefIdx);

    private static TestQ Q(string varStore, string name, string[] options, bool hidden = true, int defIdx = 0) =>
        new(varStore, name, QKind.OneOf, options, 0, 0, 0, 0, hidden, defIdx);

    private static TestQ QN(string varStore, string name, long min, long max, long step = 0, long def = 0, bool hidden = true) =>
        new(varStore, name, QKind.Numeric, [], min, max, step, def, hidden, 0);

    private static TestQ QS(string varStore, string name, bool hidden = true) =>
        new(varStore, name, QKind.String, [], 0, 0, 0, 0, hidden, 0);

    private static TestQ QSub(string varStore, string name, bool hidden = true) =>
        new(varStore, name, QKind.SubmenuRef, [], 0, 0, 0, 0, hidden, 0);

    // ---------------------------------------------------------------- fixtures

    /// <summary>
    /// LGA1851 / Arrow Lake fixture: carries the two Arrow Lake-only gate names (<c>Intel 200S Boost</c>,
    /// <c>CPU D2D Ratio</c>) plus one row (or the realistic cluster) for every recipe of the wave.
    /// </summary>
    private static TestQ[] ArrowLakeQuestions() =>
    [
        // ---------- Arrow Lake-only gate vocabulary (absent from every Z790/Z690/Z590/Z490/Z390 image)
        Q(Cpu, "CPU D2D Ratio", ["Auto", "Enabled"], hidden: false),
        // ---------- UnderVolt Protection: CpuSetup Intel bit (default Enabled) + ASUS OCMR copy (Auto=first)
        Q(Cpu, "UnderVolt Protection", ["Disabled", "Enabled"], defIdx: 1),
        Q(Ocmr, "UnderVolt Protection", ["Auto", "Disabled", "Enabled"]),
        // ---------- CEP: ASUS OCMR trio (Normal), the three hidden CpuSetup twins, MSI Setup wording
        Q(Ocmr, "IA CEP Enable", ["Auto", "Disabled", "Enabled"], hidden: false),
        Q(Ocmr, "GT CEP Enable", ["Auto", "Disabled", "Enabled"], hidden: false),
        Q(Ocmr, "SA CEP Enable", ["Auto", "Disabled", "Enabled"], hidden: false),
        Q(Cpu, "CEP Enable", ["Enabled", "Disabled"]),
        Q(Cpu, "CEP Enable", ["Enabled", "Disabled"]),
        Q(Cpu, "CEP Enable", ["Enabled", "Disabled"]),
        Q(Setup, "IA CEP Support", ["Auto", "Disabled", "Enabled"], hidden: true),
        // ---------- AC / DC load line: ASUS String placeholder + hidden Numeric, MSI/ASRock numerics, CPU AC LOADLINE
        QS(Ocmr, "IA AC Load Line", hidden: false),
        QN(Ocmr, "IA AC Load Line", 0, 65535, 1, def: 0),
        QS(Ocmr, "IA DC Load Line", hidden: false),
        QN(Ocmr, "IA DC Load Line", 0, 65535, 1, def: 0),
        QN(Cpu, "AC Loadline", 0, 62500, 0, def: 0),
        QN(Cpu, "DC Loadline", 0, 62500, 0, def: 0),
        QN(Setup, "CPU AC LOADLINE", 0, 6250, 0, def: 0),
        // ---------- Memory Training Algorithms: ASUS ships it twice (OCMR Auto/Disabled/Enabled + SaSetup 0/1)
        Q(Ocmr, "Early Command Training", ["Auto", "Disabled", "Enabled"]),
        Q(Sa, "Early Command Training", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Late Command Training", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Write Timing Centering 1D", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "DIMM DFE Training", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Retrain Margin Check", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Rank Margin Tool", ["Disabled", "Enabled"], hidden: false, defIdx: 0),
        Q(Sa, "Rank Margin Tool Per Bit", ["Disabled", "Enabled"], hidden: false, defIdx: 0),
        Q(Sa, "Post Package Repair", ["Disabled", "Enabled"], hidden: false, defIdx: 0),
        Q(Sa, "Read DQS ODT Training*", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Write Equalizationq", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "CMD/CTL Drive Stength", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
        Q(Sa, "Margin Check Limit", ["Disabled", "L1", "L2", "Both"], hidden: false, defIdx: 1),
        QN(Sa, "Margin Limit Check L2", 0, 3, 1, def: 0),
        // ---------- Resize BAR / Above 4G
        Q(Setup, "Resize BAR Support", ["Disabled", "Enabled"], defIdx: 1),
        Q(Setup, "Above 4G Decoding", ["Disabled", "Enabled"], defIdx: 1),
        Q(Pch, "PCIE Resizable BAR Support", ["Enabled", "Disabled"], hidden: true),
        // ---------- Intel 200S Boost: IDS selector, dependent selector, ASUS boost item, hidden OC 200S form, GB wording
        Q(Ocmr, "Performance Preferences", ["Intel Default Settings", "ASUS Advanced OC Profile"], hidden: false),
        Q(Ocmr, "Intel Default Settings", ["Performance", "Extreme"]),
        Q(Ocmr, "Intel 200S Boost", ["Disabled", "Enabled"]),
        QSub(OcmrVar, "Intel OC 200S"),
        Q(OcmrVar, "200S Boost", ["Disabled", "Enabled"]),
        Q(Setup, "Intel\u00AE 200S Boost", ["Disabled", "Enabled"]),
    ];

    /// <summary>
    /// Z790 / LGA1700-like fixture: the very same knob names exist (UnderVolt Protection, CEP Enable, IA AC Load
    /// Line, Resize BAR Support, MTA rows) but no Arrow Lake microcode, no Arrow Lake-only name and no 800-series
    /// board string - the recipe must be N/A.
    /// </summary>
    private static TestQ[] Z790Questions() =>
    [
        Q(Setup, "DDR5 ODT Timing Config", ["Auto", "Enabled"], hidden: false),
        Q(Cpu, "UnderVolt Protection", ["Disabled", "Enabled"], defIdx: 1),
        Q(Cpu, "CEP Enable", ["Enabled", "Disabled"]),
        QN(Ocmr, "IA AC Load Line", 0, 63, 1, def: 0),
        Q(Setup, "Resize BAR Support", ["Disabled", "Enabled"], defIdx: 1),
        Q(Sa, "Early Command Training", ["Disabled", "Enabled"], hidden: false, defIdx: 1),
    ];

    /// <summary>AM5-like fixture: AMD AOD/CBS stores plus the AM5-only prompt vocabulary.</summary>
    private static TestQ[] Am5Questions() =>
    [
        Q("AodSetupRpl", "Precision Boost Overdrive", ["Auto", "Disabled", "Enabled", "Advanced"], hidden: false),
        Q("AodSetupRpl", "PBO Limits", ["Auto", "Disable", "Motherboard", "Manual"]),
        Q("AodSetupRpl", "Curve Optimizer", ["Disable", "All Cores", "Per Core"]),
        Q("AmdSetupRPL", "DDR5 Nitro Mode", ["Auto", "Enable", "Disable"], hidden: false),
    ];

    /// <summary>AM4-like fixture: AMD CBS/AOD stores, DDR4, no AOD/DDR5 surface.</summary>
    private static TestQ[] Am4Questions() =>
    [
        Q("AOD_SETUP", "Precision Boost Overdrive", ["Auto", "Disabled", "Enabled", "Manual"], hidden: false),
        Q("AmdSetup", "Core Performance Boost", ["Auto", "Disabled", "Enabled"], hidden: false),
        Q("AmdSetup", "DRAM Timing Configuration", ["Auto", "Manual"], hidden: false),
    ];

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "arrowlake.rom")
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
        return (UefiFirmwareImage)Engine.Load(built.OutputBytes, "arrowlake_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
    }

    private static List<SetupQuestion> All(UefiFirmwareImage img, string name, string? varStore = null, int index = -1)
    {
        var hits = img.Setup!.AllQuestions
            .Where(x => x.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
                        && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return index < 0 || hits.Count <= index ? hits : [hits[index]];
    }

    /// <summary>Question whose raw prompt name contains the fragment (for the asterisk / trademark spellings).</summary>
    private static SetupQuestion FindContaining(UefiFirmwareImage img, string fragment, string? varStore = null)
    {
        var hits = img.Setup!.AllQuestions
            .Where(x => x.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase)
                        && (varStore == null || (x.VarRef?.VarStoreName ?? "").Equals(varStore, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.True(hits.Count > 0, $"question containing '{fragment}' ({varStore ?? "any varstore"}) not found.");
        return hits[0];
    }

    private static SetupQuestion Find(UefiFirmwareImage img, string name, string? varStore = null, int index = 0)
    {
        var hits = All(img, name, varStore, index);
        Assert.True(hits.Count > 0, $"question '{name}' ({varStore ?? "any varstore"}) not found.");
        return hits[0];
    }

    private static long Def(UefiFirmwareImage img, string name, string? varStore = null, int index = 0)
    {
        var q = Find(img, name, varStore, index);
        Assert.True(q.OptimalDefault.HasValue, $"'{name}' has no OptimalDefault");
        return q.OptimalDefault!.Value;
    }

    /// <summary>Numeric value of the option whose TEXT is <paramref name="label"/> (values are resolved by text).</summary>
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
    public void ArrowLakeRecipes_AreRegisteredWithUniqueIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToList();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "recipe ids must be unique");

        foreach (string id in ArrowLakeIds)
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
    public void ArrowLakeGate_ApplicableOnArrowLakeFixture_AndRejectsZ790LikeRom()
    {
        byte[] arl = BuildRom(ArrowLakeQuestions());
        byte[] z790 = BuildRom(Z790Questions());

        foreach (string id in ArrowLakeIds)
        {
            var p = PreviewOf(arl, id);
            Assert.True(p.IsApplicable, $"{id} must be applicable on an LGA1851 fixture: {p.Summary}");
            Assert.DoesNotContain(RejectText, p.Summary);

            var q = PreviewOf(z790, id);
            Assert.False(q.IsApplicable, $"{id} must be N/A on a Z790-like image: {q.Summary}");
            Assert.Contains(RejectText, q.Summary);
        }
    }

    [Fact]
    public void ArrowLakeGate_RejectsAm5AndAm4Fixtures()
    {
        byte[] am5 = BuildRom(Am5Questions());
        byte[] am4 = BuildRom(Am4Questions());

        foreach (byte[] rom in new[] { am5, am4 })
        {
            foreach (string id in ArrowLakeIds)
            {
                var p = PreviewOf(rom, id);
                Assert.False(p.IsApplicable, $"{id} must be N/A on an AMD image: {p.Summary}");
                Assert.Contains(RejectText, p.Summary);
            }
        }
    }

    [Fact]
    public void Normalize_FoldsVendorSpellingDrift()
    {
        // Non-breaking hyphen (U+2011), en dash, registered trademark, trademark, runs of spaces, trailing space.
        Assert.Equal("Re-Size BAR Support", ArrowLakeBase.Normalize("Re\u2011Size BAR Support"));
        Assert.Equal("Re-Size BAR Support", ArrowLakeBase.Normalize("Re\u2013Size BAR Support"));
        Assert.Equal("Intel 200S Boost", ArrowLakeBase.Normalize("Intel\u00AE 200S Boost"));
        Assert.Equal("Intel 200S Boost", ArrowLakeBase.Normalize("Intel\u2122  200S   Boost "));
        Assert.Equal("Margin Limit Check L2", ArrowLakeBase.Normalize("Margin Limit Check L2 "));
        Assert.Equal("Write Equalizationq", ArrowLakeBase.Normalize(" Write Equalizationq"));
        Assert.Equal("", ArrowLakeBase.Normalize(null));
    }

    // ---------------------------------------------------------------- UnderVolt Protection

    [Fact]
    public void UndervoltProtection_UnlockOnly_IsInfoRisk_AndFindsBothStores()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p = PreviewOf(rom, "uefi.intel-undervolt-protection-unhide");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        Assert.Contains("Found 2 LGA1851 UnderVolt Protection option(s) (2 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'UnderVolt Protection' [CpuSetup+0x", Steps(p));
        Assert.Contains("Unhide 'UnderVolt Protection' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.DoesNotContain("Set 'UnderVolt Protection'", Steps(p));            // UnlockOnly never rewrites a default
        Assert.Contains("setup_var_cv CpuSetup:", Cmds(p));
        Assert.Contains("setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:", Cmds(p));
    }

    [Fact]
    public void UndervoltProtection_Apply_WritesStateByText_PerStoreEncoding()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var img = Fresh(rom);
        long cpuDisabled = OptValue(Find(img, "UnderVolt Protection", Cpu), "Disabled");      // 0
        long ocmrDisabled = OptValue(Find(img, "UnderVolt Protection", Ocmr), "Disabled");    // 1 - same label, other value

        Assert.NotEqual(cpuDisabled, ocmrDisabled);

        var p = PreviewOf(rom, "uefi.intel-undervolt-protection-unhide", ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains($"Set 'UnderVolt Protection' [CpuSetup+0x", Steps(p));
        Assert.Contains($"{cpuDisabled} (Disabled)", Steps(p));
        Assert.Contains($"{ocmrDisabled} (Disabled)", Steps(p));

        var after = ApplyAndReload(rom, "uefi.intel-undervolt-protection-unhide", ("Mode", "Apply"));
        var cpu = Find(after, "UnderVolt Protection", Cpu);
        var ocmr = Find(after, "UnderVolt Protection", Ocmr);
        Assert.Equal(cpuDisabled, cpu.OptimalDefault!.Value);
        Assert.Equal(ocmrDisabled, ocmr.OptimalDefault!.Value);
        Assert.Equal(SetupVisibility.Normal, cpu.Visibility);
        Assert.Equal(SetupVisibility.Normal, ocmr.Visibility);

        // 'Auto' exists only on the OCMR copy: the CpuSetup copy is left at its current value with a note.
        var auto = PreviewOf(rom, "uefi.intel-undervolt-protection-unhide", ("Mode", "Apply"), ("State", "Auto"));
        Assert.Contains("this store has no 'Auto' option", Steps(auto));
        Assert.Contains("Set 'UnderVolt Protection' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(auto));
    }

    // ---------------------------------------------------------------- CEP

    [Fact]
    public void Cep_UnlockOnly_FindsOcmrTrioCpuSetupTwinsAndSupportWording()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p = PreviewOf(rom, "uefi.intel-cep-unhide");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        Assert.Contains("Found 7 LGA1851 CEP option(s) (4 hidden/locked", p.Summary);
        Assert.Contains("Unhide 'IA CEP Enable' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("Unhide 'GT CEP Enable' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("Unhide 'SA CEP Enable' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("Unhide 'IA CEP Support' [Setup+0x", Steps(p));
        Assert.DoesNotContain("Set '", Steps(p));
    }

    [Fact]
    public void Cep_Apply_DisablesEachCopyByItsOwnOptionText()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var img = Fresh(rom);
        long ocmrDisabled = OptValue(Find(img, "IA CEP Enable", Ocmr), "Disabled");     // 1 (Auto=0, Disabled=1, Enabled=2)
        long twinDisabled = OptValue(Find(img, "CEP Enable", Cpu), "Disabled");         // 1 (Enabled=1 first, Disabled=0 after)
        long supportDisabled = OptValue(Find(img, "IA CEP Support", Setup), "Disabled"); // 1

        var p = PreviewOf(rom, "uefi.intel-cep-unhide", ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains($"Set 'IA CEP Enable' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains($"{ocmrDisabled} (Disabled)", Steps(p));

        var after = ApplyAndReload(rom, "uefi.intel-cep-unhide", ("Mode", "Apply"));
        Assert.Equal(ocmrDisabled, Def(after, "IA CEP Enable", Ocmr));
        Assert.Equal(ocmrDisabled, Def(after, "GT CEP Enable", Ocmr));
        Assert.Equal(ocmrDisabled, Def(after, "SA CEP Enable", Ocmr));
        Assert.Equal(supportDisabled, Def(after, "IA CEP Support", Setup));
        // All three same-named CpuSetup twins are distinct targets (name + store + offset) and all three are written.
        for (int i = 0; i < 3; i++) Assert.Equal(twinDisabled, Def(after, "CEP Enable", Cpu, i));
        Assert.Equal(SetupVisibility.Normal, Find(after, "IA CEP Support", Setup).Visibility);
    }

    // ---------------------------------------------------------------- AC / DC load line

    [Fact]
    public void AcDcLoadline_UnlockOnly_UnlocksStringPlaceholderAndNumerics()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p = PreviewOf(rom, "uefi.intel-acdc-loadline-unhide");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        Assert.Contains("Found 7 LGA1851 AC/DC load-line option(s)", p.Summary);
        Assert.Contains("Unhide 'IA AC Load Line' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("Unhide 'AC Loadline' [CpuSetup+0x", Steps(p));
        Assert.Contains("Unhide 'CPU AC LOADLINE' [Setup+0x", Steps(p));
        Assert.DoesNotContain("Set '", Steps(p));
        // The visible ASUS String placeholder is unlock-only: never written, and it gets no setup_var command.
        Assert.Contains("BIOS text field", Steps(p));
    }

    [Fact]
    public void AcDcLoadline_Apply_WritesAcAndDc_RefusesOutOfRange()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());

        var p = PreviewOf(rom, "uefi.intel-acdc-loadline-unhide", ("Mode", "Apply"), ("Ac", "200"), ("Dc", "150"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Set 'IA AC Load Line' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("-> 200 (0xC8)", Steps(p));
        Assert.Contains("-> 150 (0x96)", Steps(p));
        Assert.Contains("Set 'AC Loadline' [CpuSetup+0x", Steps(p));
        Assert.Contains("Set 'CPU AC LOADLINE' [Setup+0x", Steps(p));
        Assert.DoesNotContain("Set 'IA AC Load Line' [VARSTORE_OCMR_SETTINGS_NAME+0x4", Steps(p)); // String never written

        var after = ApplyAndReload(rom, "uefi.intel-acdc-loadline-unhide", ("Mode", "Apply"), ("Ac", "200"), ("Dc", "150"));
        var acOcmr = All(after, "IA AC Load Line", Ocmr).First(q => q.Kind == SetupQuestionKind.Numeric);
        var dcOcmr = All(after, "IA DC Load Line", Ocmr).First(q => q.Kind == SetupQuestionKind.Numeric);
        Assert.Equal(200, acOcmr.OptimalDefault!.Value);
        Assert.Equal(150, dcOcmr.OptimalDefault!.Value);
        Assert.Equal(200, Def(after, "AC Loadline", Cpu));
        Assert.Equal(150, Def(after, "DC Loadline", Cpu));
        Assert.Equal(200, Def(after, "CPU AC LOADLINE", Setup));
        Assert.Equal(SetupVisibility.Normal, acOcmr.Visibility);

        // 0 is below the 1..6249 field range and 6250 is above the OCMR record ceiling: both refused.
        var zero = PreviewOf(rom, "uefi.intel-acdc-loadline-unhide", ("Mode", "Apply"), ("Ac", "0"));
        Assert.Contains("below the 1..6249 range", Steps(zero));
        Assert.DoesNotContain("Set 'AC Loadline'", Steps(zero));

        var high = PreviewOf(rom, "uefi.intel-acdc-loadline-unhide", ("Mode", "Apply"), ("Dc", "6250"));
        Assert.Contains("above the 6249 ceiling", Steps(high));
        Assert.DoesNotContain("Set 'DC Loadline'", Steps(high));

        // 6250 on the 0..62500 MSI/ASRock field is capped by the same ceiling rule, not by the IFR maximum.
        var ok = PreviewOf(rom, "uefi.intel-acdc-loadline-unhide", ("Mode", "Apply"), ("Dc", "6249"));
        Assert.Contains("-> 6249", Steps(ok));
    }

    // ---------------------------------------------------------------- MTA preset

    [Fact]
    public void MtaDefaults_UnlockOnly_FindsBothAsusCopies_AndTheVendorSpellings()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p = PreviewOf(rom, "uefi.intel-mta-arl-defaults");

        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Info, p.RiskLevel);
        Assert.Contains("Found 14 LGA1851 memory-training option(s)", p.Summary);
        Assert.Contains("Unhide 'Early Command Training' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("Unhide 'Early Command Training' [SaSetup+0x", Steps(p));
        Assert.Contains("Read DQS ODT Training*", Steps(p));                  // asterisk part of the prompt
        Assert.Contains("Write Equalizationq", Steps(p));                     // vendor typo
        Assert.Contains("CMD/CTL Drive Stength", Steps(p));                   // vendor typo
        Assert.Contains("Margin Limit Check L2", Steps(p));                   // trailing space trimmed
        Assert.DoesNotContain("Set '", Steps(p));
    }

    [Fact]
    public void MtaDefaults_Apply_WritesSingleRankPreset_AndDisablesRmt()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var img = Fresh(rom);
        long ocmrEnabled = OptValue(Find(img, "Early Command Training", Ocmr), "Enabled");    // 2 (Auto=0, Disabled=1, Enabled=2)
        long saEnabled = OptValue(Find(img, "Early Command Training", Sa), "Enabled");       // 1 (Disabled=0, Enabled=1)
        long saDisabled = OptValue(Find(img, "Rank Margin Tool", Sa), "Disabled");           // 0
        Assert.NotEqual(ocmrEnabled, saEnabled);

        var p = PreviewOf(rom, "uefi.intel-mta-arl-defaults", ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains($"Set 'Early Command Training' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains($"Set 'Early Command Training' [SaSetup+0x", Steps(p));

        var after = ApplyAndReload(rom, "uefi.intel-mta-arl-defaults", ("Mode", "Apply"));
        Assert.Equal(ocmrEnabled, Def(after, "Early Command Training", Ocmr));
        Assert.Equal(saEnabled, Def(after, "Early Command Training", Sa));
        Assert.Equal(saEnabled, Def(after, "Late Command Training", Sa));
        Assert.Equal(saEnabled, Def(after, "Write Timing Centering 1D", Sa));
        Assert.Equal(saEnabled, Def(after, "DIMM DFE Training", Sa));
        Assert.Equal(saEnabled, Def(after, "Retrain Margin Check", Sa));
        Assert.Equal(saDisabled, Def(after, "Rank Margin Tool", Sa));
        Assert.Equal(saDisabled, Def(after, "Rank Margin Tool Per Bit", Sa));
        // Rows outside the preset keep their shipped default (Post Package Repair = Disabled on the fixture).
        Assert.Equal(saDisabled, Def(after, "Post Package Repair", Sa));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Margin Limit Check L2", Sa).Visibility);

        // Preset=Keep writes no algorithm state at all; Rmt=Enabled flips only the two RMT rows.
        var keep = ApplyAndReload(rom, "uefi.intel-mta-arl-defaults", ("Mode", "Apply"), ("Preset", "Keep"));
        Assert.Equal(0, Def(keep, "Early Command Training", Ocmr));           // still Auto (option 0)
        Assert.Equal(saDisabled, Def(keep, "Rank Margin Tool", Sa));

        var rmtOn = ApplyAndReload(rom, "uefi.intel-mta-arl-defaults", ("Mode", "Apply"), ("Preset", "Keep"), ("Rmt", "Enabled"));
        Assert.Equal(OptValue(Find(img, "Rank Margin Tool", Sa), "Enabled"), Def(rmtOn, "Rank Margin Tool", Sa));
        Assert.Equal(0, Def(rmtOn, "Early Command Training", Ocmr));
    }

    // ---------------------------------------------------------------- Resize BAR

    [Fact]
    public void ReBar_UnlockOnly_AndApply_EnableByOptionText()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p0 = PreviewOf(rom, "uefi.intel-resizebar-unhide");
        Assert.True(p0.IsApplicable, p0.Summary);
        Assert.Equal(SecuritySeverity.Info, p0.RiskLevel);
        Assert.Contains("Found 3 LGA1851 resize-BAR / above-4G option(s) (3 hidden/locked", p0.Summary);
        Assert.Contains("Unhide 'Resize BAR Support' [Setup+0x", Steps(p0));
        Assert.DoesNotContain("Set '", Steps(p0));

        var p = PreviewOf(rom, "uefi.intel-resizebar-unhide", ("Mode", "Apply"));
        Assert.Equal(SecuritySeverity.Warning, p.RiskLevel);
        Assert.Contains("Set 'Resize BAR Support' [Setup+0x", Steps(p));
        Assert.Contains("(Enabled)", Steps(p));

        var after = ApplyAndReload(rom, "uefi.intel-resizebar-unhide", ("Mode", "Apply"));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Resize BAR Support", Setup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "Above 4G Decoding", Setup).Visibility);
        Assert.Equal(SetupVisibility.Normal, Find(after, "PCIE Resizable BAR Support", Pch).Visibility);
        Assert.Equal(OptValue(Find(after, "PCIE Resizable BAR Support", Pch), "Enabled"), Def(after, "PCIE Resizable BAR Support", Pch));
    }

    // ---------------------------------------------------------------- Intel 200S Boost

    [Fact]
    public void Boost200s_UnlockOnly_LeavesDefaults_AndApplySetsPreferencesAndBoost()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        var p0 = PreviewOf(rom, "uefi.intel-200s-boost-enable");
        Assert.True(p0.IsApplicable, p0.Summary);
        Assert.Equal(SecuritySeverity.Warning, p0.RiskLevel);
        Assert.Contains("Found 6 LGA1851 Intel 200S Boost option(s)", p0.Summary);
        Assert.Contains("Unhide 'Performance Preferences' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p0));
        Assert.Contains("Unhide 'Intel Default Settings' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p0));
        Assert.Contains("Unhide 'Intel 200S Boost' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p0));
        Assert.Contains("Unhide 'Intel 200S Boost' [Setup+0x", Steps(p0));                // Intel(R) 200S Boost spelling
        Assert.Contains("Unhide submenu 'Intel OC 200S' [submenu]", Steps(p0));           // menu link, no value
        Assert.DoesNotContain("Set '", Steps(p0));

        var p = PreviewOf(rom, "uefi.intel-200s-boost-enable", ("Mode", "Apply"));
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("Set 'Performance Preferences' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("(Intel Default Settings)", Steps(p));
        Assert.Contains("Set 'Intel 200S Boost' [VARSTORE_OCMR_SETTINGS_NAME+0x", Steps(p));
        Assert.Contains("(Enabled)", Steps(p));

        var after = ApplyAndReload(rom, "uefi.intel-200s-boost-enable", ("Mode", "Apply"));
        Assert.Equal(OptValue(Find(after, "Performance Preferences", Ocmr), "Intel Default Settings"), Def(after, "Performance Preferences", Ocmr));
        Assert.Equal(OptValue(Find(after, "Intel 200S Boost", Ocmr), "Enabled"), Def(after, "Intel 200S Boost", Ocmr));
        var gbCopy = FindContaining(after, "200S Boost", Setup);          // the Intel(R) 200S Boost spelling
        Assert.Equal(OptValue(gbCopy, "Enabled"), gbCopy.OptimalDefault!.Value);
        Assert.Equal(OptValue(Find(after, "200S Boost", OcmrVar), "Enabled"), Def(after, "200S Boost", OcmrVar));
        Assert.Equal(SetupVisibility.Normal, Find(after, "Intel OC 200S").Visibility);
        // The dependent Performance/Extreme selector is left at its shipped default (Performance = first option).
        Assert.Equal(0, Def(after, "Intel Default Settings", Ocmr));
    }

    // ---------------------------------------------------------------- parameters

    [Fact]
    public void ArrowLakeRecipes_RejectUnknownMode()
    {
        byte[] rom = BuildRom(ArrowLakeQuestions());
        foreach (string id in ArrowLakeIds)
        {
            var p = PreviewOf(rom, id, ("Mode", "Applyy"));
            Assert.False(p.IsApplicable, $"{id}: an invalid Mode must reject the preview");
            Assert.Contains("invalid value 'Applyy'", p.Summary);
        }
    }

    // ---------------------------------------------------------------- synthetic ROM builder

    private static byte[] BuildRom(params TestQ[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "LGA1851 Setup", "Advanced" };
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
                        Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == q.DefIdx ? (byte)0x30 : (byte)0x00, 0, (byte)j });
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
