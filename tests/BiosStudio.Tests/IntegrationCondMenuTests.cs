using System.Text.RegularExpressions;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Tests;

/// <summary>
/// Engine-integration tests: AMITSE/$SPF root menu wired into UefiSetupModel/SetupMenuEntry, evaluated
/// CondVisibility verdicts stored additively on SetupQuestion/SetupForm (static Visibility untouched),
/// the AMD variant model exposed on UefiSetupModel, the AMD recipe false-positive/message fixes, and the
/// nested StdDefaults dual-sync for AMD aux varstores (stale optimal-default fix).
/// Real-ROM assertions are guarded with File.Exists; synthetic ones run everywhere.
/// </summary>
public sealed class IntegrationCondMenuTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    static IntegrationCondMenuTests()
    {
        // UefiSetupModel decodes FFS-wrapped AMITSE payloads with CodecRegistry.Default (the CLI/GUI bootstrap
        // it on startup); populate the default registry in tests as well so model.RootMenu decodes the PE.
        if (CodecRegistry.Default.All.Count == 0) CodecsBootstrap.RegisterAll(CodecRegistry.Default);
    }

    private static readonly string Z790Hero = RealFixtures.P(@"mem-oc-intel\dl\z790hero.cap");
    private static readonly string TufB850M = RealFixtures.P(@"mem-oc-amd\dl\TUF-GAMING-B850M-PLUS-WIFI-ASUS-1816.CAP");

    private static UefiSetupModel? LoadReal(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, Path.GetFileName(path));
        byte[] payload = det.Unwrap.Payload;
        var img = new UefiFirmwareEngine().Load(payload, Path.GetFileName(path),
            new ContainerInfo { PayloadLength = payload.Length }, Codecs);
        return img.Setup as UefiSetupModel;
    }

    private static (UefiSetupModel Setup, UefiFirmwareImage Image) LoadSyntheticAptio()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var img = (UefiFirmwareImage)Engine.Load(rom, "synthetic_aptio.rom",
            new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return ((UefiSetupModel)img.Setup!, img);
    }

    private static SetupVisibility StaticFromActiveScopes(SetupQuestion q)
    {
        var vis = SetupVisibility.Normal;
        foreach (var s in q.Suppressions)
            if (s.Active) vis |= s.Effect;
        return vis;
    }

    // ---------------------------------------------------------------- 1. root menu wiring

    [Fact]
    public void RootMenu_RealZ790Hero_ExposesTabsInDisplayOrder_AndMenuEntriesMirrorThem()
    {
        var setup = LoadReal(Z790Hero);
        if (setup == null) return;

        Assert.Equal(AmitseRootMenuMethod.PageList, setup.RootMenu.Method);
        Assert.Equal("page-list", setup.RootMenu.MethodName);
        Assert.Equal(8, setup.RootMenu.Entries.Count);
        Assert.Equal("My Favorites|Main|Extreme Tweaker|Advanced|Monitor|Boot|Tool|Exit",
            string.Join("|", setup.RootMenu.Entries.Select(e => e.FormTitle)));
        Assert.Equal(setup.RootMenu.Entries.Count, setup.RootTabs.Count);
        Assert.True(setup.RootMenu.Runs.Count >= 2, "Aptio V image has page + order/other runs");
        Assert.True(setup.RootMenu.Excluded.Any(e => e.FormTitle == "Setup"), "Setup index page is in Excluded");

        // Contract menu entries mirror the root tabs, in display order, with provenance.
        Assert.Equal(setup.RootMenu.Entries.Count, setup.MenuEntries.Count);
        for (int i = 0; i < setup.RootMenu.Entries.Count; i++)
        {
            var r = setup.RootMenu.Entries[i];
            var m = setup.MenuEntries[i];
            Assert.Equal(r.FormTitle, m.Title);
            Assert.Equal(r.FormId, m.FormId);
            Assert.Equal(r.FormSetGuid, m.FormSetGuid);
            Assert.Equal("page-list", m.Source);
            Assert.Equal(AmitseMenuEditor.AmitseFileGuid, m.ModuleGuid);
            Assert.False(m.CanWriteFormId, "decoded PE payload offsets are not writable in the undecoded AMITSE blob");
        }
    }

    [Fact]
    public void RootMenu_SetMenuEntryFormId_RefusesDecodedRootEntry()
    {
        var setup = LoadReal(Z790Hero);
        if (setup == null) return;
        var entry = setup.MenuEntries[0];
        ushort before = entry.FormId;
        bool ok = setup.SetMenuEntryFormId(entry, (ushort)(before + 1), out string msg);
        Assert.False(ok, "root-menu entry from the decoded PE must not be patched in place");
        Assert.Contains("decoded", msg);
        Assert.Equal(before, entry.FormId);
        Assert.Equal(0, setup.PendingEdits.Count);
    }

    [Fact]
    public void RootMenu_SyntheticAptio_HasMenuEntriesAndRootMenuObject()
    {
        var (setup, _) = LoadSyntheticAptio();
        Assert.NotNull(setup.RootMenu);
        Assert.True(setup.MenuEntries.Count >= 1, "Expected AMITSE menu entries");
        foreach (var m in setup.MenuEntries)
        {
            Assert.NotNull(m.Source);
            Assert.True(m.Source.Length > 0, "every menu entry carries its derivation source");
        }
    }

    // ---------------------------------------------------------------- 2. evaluated visibility wiring

    [Fact]
    public void EvalVisibility_DoesNotChangeStaticVisibility_ContractInvariant()
    {
        var (setup, _) = LoadSyntheticAptio();
        foreach (var q in setup.AllQuestions)
        {
            // Static Visibility is exactly the old rule: OR of active suppression effects.
            Assert.Equal(StaticFromActiveScopes(q), q.Visibility,
                $"static Visibility changed for {q.Name} ({q.Id})");
            if (q.EvalSuppressedNow)
                Assert.True((q.Visibility & SetupVisibility.Suppressed) != 0,
                    $"EvalSuppressedNow without a SuppressIf scope on {q.Name}");
            if (q.EvalGrayedNow)
                Assert.True((q.Visibility & SetupVisibility.GrayedOut) != 0,
                    $"EvalGrayedNow without a GrayOutIf scope on {q.Name}");
            if (q.EvalDisabledAtBoot || q.EvalUncertain || q.EvalLinkHidden)
                Assert.True(q.Suppressions.Count > 0 || q.Kind == SetupQuestionKind.SubmenuRef,
                    $"evaluated flag on {q.Name} without any scope");
            if (q.Suppressions.Count == 0 && q.Kind != SetupQuestionKind.SubmenuRef && !q.EvalAccessHidden)
                Assert.Equal("", q.EvalSummary, $"no-scope question {q.Name} must not be evaluated");
        }
        foreach (var f in setup.Forms)
        {
            Assert.True(f.EvalSummary.Length == 0 || f.EvalSummary.Contains("hidden") || f.EvalSummary.Contains("visible") || f.EvalSummary.Contains("grayed"),
                $"unexpected form EvalSummary '{f.EvalSummary}'");
        }
    }

    [Fact]
    public void EvalVisibility_RealZ790Hero_MatchesDefaultsSnapshotCounts()
    {
        var setup = LoadReal(Z790Hero);
        if (setup == null) return;
        var qs = setup.AllQuestions;
        Assert.Equal(6675, qs.Count);
        Assert.Equal(2144, qs.Count(q => q.EvalSuppressedNow));
        Assert.Equal(154, qs.Count(q => q.EvalGrayedNow));
        Assert.Equal(478, qs.Count(q => q.EvalDisabledAtBoot));
        Assert.Equal(2, qs.Count(q => q.EvalLinkHidden));
        Assert.Equal(0, qs.Count(q => q.EvalAccessHidden));
        Assert.Equal(1684, qs.Count(q => q.EvalUncertain));
        // Static counts unchanged from the model before evaluated visibility was wired.
        Assert.Equal(4490, qs.Count(q => (q.Visibility & SetupVisibility.Suppressed) != 0));
        Assert.Equal(668, qs.Count(q => (q.Visibility & SetupVisibility.GrayedOut) != 0));
        Assert.Equal(705, qs.Count(q => (q.Visibility & SetupVisibility.Disabled) != 0));
        // Every suppressed-now question carries the evaluated reason text.
        Assert.True(qs.Where(q => q.EvalSuppressedNow).Take(50).All(q => q.EvalWhy.Contains("Hidden while:")));
    }

    [Fact]
    public void EvalVisibility_RealTufB850M_MatchesDefaultsSnapshotCounts_AndSurfacesWhy()
    {
        var setup = LoadReal(TufB850M);
        if (setup == null) return;
        var qs = setup.AllQuestions;
        Assert.Equal(6247, qs.Count);
        Assert.Equal(688, qs.Count(q => q.EvalSuppressedNow));
        Assert.Equal(92, qs.Count(q => q.EvalGrayedNow));
        Assert.Equal(367, qs.Count(q => q.EvalDisabledAtBoot));
        Assert.Equal(0, qs.Count(q => q.EvalLinkHidden));
        Assert.Equal(2763, qs.Count(q => q.EvalUncertain));
        var sample = qs.First(q => q.EvalSuppressedNow && q.EvalWhy.Length > 0);
        Assert.Contains("Hidden while:", sample.EvalWhy);
        Assert.True(sample.EvalSummary.Contains("hidden"));
    }

    // ---------------------------------------------------------------- 3. AMD variant model wiring

    [Fact]
    public void AmdVariants_RealTuf_ExposedOnModel_AndActiveFilterMatchesWrapper()
    {
        var setup = LoadReal(TufB850M);
        if (setup == null) return;
        var vm = setup.Variants;
        Assert.True(vm.HasVariants, "TUF B850M carries per-family CBS/AOD stores");
        Assert.Equal(3, vm.Variants.Count);
        Assert.Equal("cpu-rpl,cpu-phx,cpu-stxkrk", string.Join(",", vm.Variants.Select(v => v.Id)));
        Assert.Null(setup.ActiveVariantId);
        Assert.Equal(6247, setup.AllQuestions.Count);
        Assert.Equal(5, vm.Copies.Count);

        Assert.True(setup.SetActiveVariant("cpu-rpl"));
        Assert.Equal("cpu-rpl", setup.ActiveVariantId);
        Assert.Equal("cpu-rpl", AmdHiiMerge.ActiveVariantId(setup));
        var filtered = vm.FilterQuestions(setup.AllQuestions).ToList();
        Assert.Equal(3622, filtered.Count);
        Assert.Equal(filtered.Count, AmdHiiMerge.ActiveQuestions(setup).Count);
        Assert.True(filtered.Any(q => q.VarRef?.VarStoreName == "AmdSetupRPL"));
        Assert.False(filtered.Any(q => q.VarRef?.VarStoreName == "AmdSetupPHX"));

        // Alias by family code, then reset with auto; unknown id leaves the choice untouched.
        Assert.True(setup.SetActiveVariant("PHX"));
        Assert.Equal("cpu-phx", setup.ActiveVariantId);
        Assert.Equal(3595, vm.FilterQuestions(setup.AllQuestions).Count());
        Assert.False(setup.SetActiveVariant("does-not-exist"));
        Assert.Equal("cpu-phx", setup.ActiveVariantId);
        Assert.True(setup.SetActiveVariant("auto"));
        Assert.Null(setup.ActiveVariantId);
        Assert.Equal(6247, vm.FilterQuestions(setup.AllQuestions).Count());
    }

    [Fact]
    public void AmdVariants_SyntheticAptio_EmptyModelNoFiltering()
    {
        var (setup, _) = LoadSyntheticAptio();
        Assert.False(setup.Variants.HasVariants);
        Assert.Null(setup.ActiveVariantId);
        Assert.False(setup.SetActiveVariant("cpu-rpl"));
        Assert.Null(setup.ActiveVariantId);
        Assert.True(setup.SetActiveVariant("auto"));
        Assert.Equal(setup.AllQuestions.Count, setup.Variants.FilterQuestions(setup.AllQuestions).Count());
    }

    // ---------------------------------------------------------------- 4. small recipe fixes

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static UefiFirmwareImage LoadRealImage(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, Path.GetFileName(path));
        byte[] payload = det.Unwrap.Payload;
        return (UefiFirmwareImage)new UefiFirmwareEngine().Load(payload, Path.GetFileName(path),
            new ContainerInfo { PayloadLength = payload.Length }, Codecs);
    }

    private static int FoundCount(string summary)
    {
        var m = Regex.Match(summary, @"Found (\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    [Fact]
    public void AmdRecipeFixes_TdcEdcExcluded_CountsDeduped_AndMessagesCorrected()
    {
        if (!File.Exists(TufB850M)) return;
        var img = LoadRealImage(TufB850M);

        // (a) dram-voltage-unlock: TDC_VDDCR_SOC / EDC_VDDCR_SOC are not voltage controls.
        var dram = Recipe("uefi.dram-voltage-unlock").Preview(img);
        Assert.True(dram.IsApplicable, dram.Summary);
        Assert.DoesNotContain("TDC_VDDCR_SOC", dram.Summary);
        Assert.DoesNotContain("EDC_VDDCR_SOC", dram.Summary);
        Assert.True(FoundCount(dram.Summary) < 40, $"expected TDC/EDC candidates dropped, got: {dram.Summary}");

        // (b) amd-pbo-co-soc-unlock: DistinctControls + TDC/EDC exclusion (was 'Found 866').
        var pbo = Recipe("uefi.amd-pbo-co-soc-unlock").Preview(img);
        Assert.True(pbo.IsApplicable, pbo.Summary);
        Assert.DoesNotContain("TDC", pbo.Summary);
        Assert.DoesNotContain("EDC", pbo.Summary);
        Assert.True(FoundCount(pbo.Summary) > 0 && FoundCount(pbo.Summary) < 866, pbo.Summary);
        Assert.Equal(514, FoundCount(pbo.Summary));

        // (c) amd-pbs-graphics-mode: laptop-only reject text (AMD_PBS_SETUP is in the model on desktops too).
        var pbs = Recipe("uefi.amd-pbs-graphics-mode").Preview(img);
        Assert.False(pbs.IsApplicable);
        Assert.Contains("laptop-only", pbs.Summary);
        Assert.DoesNotContain("not in the Setup model", pbs.Summary);

        // (d) amd-cbs-smu-power: AM5 stays N/A but the reject text says the store WAS scanned / names differ.
        var smu = Recipe("uefi.amd-cbs-smu-power").Preview(img);
        Assert.False(smu.IsApplicable);
        Assert.Contains("No AMD CBS SMU power controls", smu.Summary);
        Assert.Contains("WERE scanned", smu.Summary);
        Assert.Contains("AM5", smu.Summary);
    }

    // ---------------------------------------------------------------- 5. stale optimal defaults (nested NVAR dual-sync)

    [Fact]
    public void NvarNestedDualSync_AuxVarStores_WriteInsideNestedVariableSlice()
    {
        var setup = LoadReal(TufB850M);
        if (setup == null) return;

        // AmdSetupRPL (AMD CBS varstore GUID) and VARSTORE_OCMR_SETTINGS_NAME are AMD aux varstores that
        // live inside the parsed NVAR StdDefaults nested store. The dual-sync write must land in the matching
        // inner variable slice (that is where MapQuestion's NVAR-priority read looks).
        var cbsQ = setup.AllQuestions.FirstOrDefault(q => q.Id == "Q_00E3_2552A4");
        Assert.NotNull(cbsQ);
        Assert.Equal("AmdSetupRPL", cbsQ!.VarRef?.VarStoreName);
        Assert.True(setup.SetOptimalDefault(cbsQ, 0, out string msg), msg);
        var plan = setup.BuildPatchPlan();
        var stdRecords = setup.NvramDefaults
            .Where(n => n.Name.Equals("StdDefaults", StringComparison.OrdinalIgnoreCase) && n.HasNestedStore).ToList();
        var cbsVars = stdRecords
            .Select(r => r.DefaultVariables.FirstOrDefault(v => v.Name.Equals("AmdSetupRPL", StringComparison.OrdinalIgnoreCase)))
            .Where(v => v != null).Select(v => v!).ToList();
        Assert.True(cbsVars.Count > 0, "expected nested StdDefaults AmdSetupRPL slices");
        var expectedOffsets = cbsVars.Select(v => v.Offset + 0x26C).ToHashSet();
        var nvramOps = plan.Operations.Where(o => o.Description.Contains("NVRAM Dual-Sync")).ToList();
        Assert.Equal(cbsVars.Count, nvramOps.Count);
        int changed = 0;
        foreach (var op in nvramOps)
        {
            Assert.NotNull(op.PreviousBytes);
            Assert.NotNull(op.NewBytes);
            var diffs = Enumerable.Range(0, op.PreviousBytes!.Length)
                .Where(i => i < op.NewBytes!.Length && op.PreviousBytes[i] != op.NewBytes[i]).ToList();
            Assert.True(diffs.Count >= 1, "dual-sync op must change a byte");
            foreach (int i in diffs)
            {
                Assert.True(expectedOffsets.Contains(i),
                    $"byte changed at 0x{i:X} is not inside the AmdSetupRPL nested slice (+0x26C) offsets: {string.Join(",", expectedOffsets.Select(x => $"0x{x:X}"))}");
                changed++;
            }
        }
        Assert.True(changed >= cbsVars.Count, "expected a nested write per StdDefaults record");

        var ocmrQ = setup.AllQuestions.FirstOrDefault(q => q.Id == "Q_302E_562999");
        Assert.NotNull(ocmrQ);
        Assert.Equal("VARSTORE_OCMR_SETTINGS_NAME", ocmrQ!.VarRef?.VarStoreName);
        Assert.True(setup.SetOptimalDefault(ocmrQ, 0, out msg), msg);
        var ocmrVars = stdRecords
            .Select(r => r.DefaultVariables.FirstOrDefault(v => v.Name.Equals("VARSTORE_OCMR_SETTINGS_NAME", StringComparison.OrdinalIgnoreCase)))
            .Where(v => v != null).Select(v => v!).ToList();
        Assert.True(ocmrVars.Count > 0);
        var ocmrOffsets = ocmrVars.Select(v => v.Offset + 0x32B).ToHashSet();
        var plan2 = setup.BuildPatchPlan();
        Assert.True(plan2.Operations.Any(o =>
        {
            if (!o.Description.Contains("NVRAM Dual-Sync") || o.PreviousBytes == null || o.NewBytes == null) return false;
            return Enumerable.Range(0, o.PreviousBytes.Length)
                .Any(i => i < o.NewBytes.Length && o.PreviousBytes[i] != o.NewBytes[i] && ocmrOffsets.Contains(i));
        }), "expected a nested NVRAM dual-sync write for VARSTORE_OCMR_SETTINGS_NAME+0x32B");
    }
}
