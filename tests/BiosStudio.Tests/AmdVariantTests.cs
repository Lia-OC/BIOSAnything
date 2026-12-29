using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the AMD per-family variant model (ENGINE-FIX unit):
/// <list type="bullet">
/// <item>family detection from AMD variable names (AmdSetupRPL/PHX/STXKRK, AodSetupRpl/Stx/Phx), module names
/// (CbsSetupDxeZP/RN/RV/SSP/RPL/PHX/STX) and CPUID family/model constants in module code;</item>
/// <item>exact duplicate copies (ASUS 3x CBS/AOD, Gigabyte GbtCrbCbs*) are reported once and not treated as
/// separate processor variants;</item>
/// <item>active-variant choice (unknown/auto default, explicit id/alias/CPUID), per-question / per-form
/// variant tags, the filter API, and the per-model registry used by AmdHiiMerge as the UefiSetupModel
/// integration point;</item>
/// <item>the AMD PSB security messages: $PSP 0x05+0x07 only; 0x0A/0x0B boilerplate is not PSB evidence;
/// an unprovisioned image is reported as AMD_PSB_NOT_PROVISIONED (Info) and an ISH-only partial image as
/// AMD_PSB_UNDETERMINED (Info), never silently as clean.</item>
/// </list>
/// </summary>
public sealed class AmdVariantTests
{
    // ------------------------------------------------------------ family-code rules

    [Fact]
    public void StoreAndModuleNameFamilyCodes_MatchRealAm5Am4Names()
    {
        // AM5 variable names (research/am5-mods-deep-2026-12-27.md §1.2)
        Assert.Equal("RPL", AmdVariants.StoreFamilyCode("AmdSetupRPL"));
        Assert.Equal("PHX", AmdVariants.StoreFamilyCode("AmdSetupPHX"));
        Assert.Equal("STXKRK", AmdVariants.StoreFamilyCode("AmdSetupSTXKRK"));
        Assert.Equal("RPL", AmdVariants.StoreFamilyCode("AodSetupRpl"));
        Assert.Equal("STX", AmdVariants.StoreFamilyCode("AodSetupStx"));
        Assert.Equal("PHX", AmdVariants.StoreFamilyCode("AodSetupPhx"));
        // AM4 shared CBS store: matches the AmdSetup* pattern but carries no family suffix.
        Assert.Equal("", AmdVariants.StoreFamilyCode("AmdSetup"));
        // Shared (non per-family) stores are not variant stores.
        Assert.Null(AmdVariants.StoreFamilyCode("AMD_PBS_SETUP"));
        Assert.Null(AmdVariants.StoreFamilyCode("AOD_SETUP"));
        Assert.Null(AmdVariants.StoreFamilyCode(null));

        // Module-name family suffix (AM5 per-family CBS modules + AM4 CbsSetupDxeZP/RN/RV/SSP).
        Assert.Equal("RPL", AmdVariants.ModuleFamilyCode("CbsSetupDxeRPL"));
        Assert.Equal("PHX", AmdVariants.ModuleFamilyCode("CbsSetupDxePHX"));
        Assert.Equal("STX", AmdVariants.ModuleFamilyCode("CbsSetupDxeSTX"));
        Assert.Equal("SSP", AmdVariants.ModuleFamilyCode("CbsSetupDxeSSP"));
        Assert.Equal("ZP", AmdVariants.ModuleFamilyCode("CbsSetupDxeZP"));
        Assert.Equal("RN", AmdVariants.ModuleFamilyCode("CbsSetupDxeRN"));
        Assert.Equal("RV", AmdVariants.ModuleFamilyCode("CbsSetupDxeRV"));
        Assert.Equal("RPL", AmdVariants.ModuleFamilyCode("GbtCrbCbsRPL"));
        Assert.Null(AmdVariants.ModuleFamilyCode("AodDxe"));
        Assert.Null(AmdVariants.ModuleFamilyCode("AodSetupDxe"));
        Assert.Null(AmdVariants.ModuleFamilyCode("AmdPbsSetupDxe"));
        Assert.Null(AmdVariants.ModuleFamilyCode("2848A12F"));
    }

    [Fact]
    public void CpuIdsIn_ScansCmpAndMovImmediates_WithFamily0FPattern()
    {
        // cmp eax, 0x00A60F00 (3D 00 0F A6 00) · mov eax, 0x00B40F00 (B8 00 0F B4 00) ·
        // cmp eax, 0x00B60F00 (81 F8 00 0F B6 00) · noise that must be ignored.
        byte[] code =
        [
            0x90,                           // nop so the first immediate starts at index 2 (scan starts at o = 2)
            0x3D, 0x00, 0x0F, 0xA6, 0x00,
            0xB8, 0x00, 0x0F, 0xB4, 0x00,
            0x81, 0xF8, 0x00, 0x0F, 0xB6, 0x00,
            0x3D, 0x00, 0x0F, 0x00, 0x00,   // 0x000F0000 >> 8 = 0x0F00 → not in AMD_NAMES, filtered by KnownCpuIdsIn
            0x3D, 0x00, 0x0E, 0xA6, 0x00,   // not family 0Fh
            0x81, 0xFF, 0x00, 0x0F, 0xA7, 0x00, // cmp edi, 0x00A70F00 (Reg=7 → 0x81 /7)
        ];
        var ids = AmdVariants.CpuIdsIn(code);
        Assert.True(ids.Contains(0xA60F), "cmp eax imm32");
        Assert.True(ids.Contains(0xB40F), "mov eax imm32");
        Assert.True(ids.Contains(0xB60F), "cmp r/m32 imm32");
        Assert.True(ids.Contains(0xA70F), "cmp edi imm32");
        Assert.False(ids.Contains(0x0EA6), "bytes 00 0E xx 00 are not family 0Fh");

        var known = AmdVariants.KnownCpuIdsIn(code);
        Assert.True(known.SequenceEqual(new[] { 0xA60F, 0xA70F, 0xB40F, 0xB60F }), "only AMD_NAMES keys survive: " + string.Join(",", known.Select(k => k.ToString("X"))));

        Assert.Equal("Raphael (Zen 4)", AmdVariants.FamilyNameOf(0xA60F));
        Assert.Equal("Granite Ridge (Zen 5)", AmdVariants.FamilyNameOf(0xB40F));
        Assert.Equal("Krackan Point (Zen 5)", AmdVariants.FamilyNameOf(0xB60F));
        Assert.Null(AmdVariants.FamilyNameOf(0xA40F));

        // Raw CPUID EAX (family 19h model 61h stepping 1 → 0x00A60F10) normalises to the AMD_NAMES key.
        Assert.Equal(0xA60F, AmdVariants.NormalizeCpuId(0x00A60F10));
        Assert.Equal(0xA60F, AmdVariants.NormalizeCpuId(0xA60F));
    }

    // ------------------------------------------------------------ variant build + tagging + filter

    [Fact]
    public void Build_TagsEveryFormAndQuestion_DetectsCopies_GroupsFamilies_AndFiltersByActiveVariant()
    {
        // Five HII form packages in one blob:
        //   A  CbsSetupDxeRPL   varstore AmdSetupRPL   (Raphael / Granite Ridge CPUIDs)
        //   B  CbsSetupDxePHX   varstore AmdSetupPHX   (Phoenix CPUID)
        //   C  duplicate copy of A in another module (identical bytes + strings, different module name)
        //   D  AodDxe           varstore AodSetupRpl
        //   E  AmdPbsSetupDxe   varstore AMD_PBS_SETUP (shared, untagged)
        byte[] strPkg = BuildStringPkg(["English", "AMD CBS", "Prompt", "Help", "Disabled", "Enabled"]);
        byte[] pkgA = BuildFormPkg(new Guid("C03209ED-5F4B-4631-BD03-8ED627CD9DAF"), 0x7000, "AmdSetupRPL", UefiGuids.AmdCbsVarGuid, 0x5000, 0x7E0, 0x0001, 0x10);
        byte[] pkgB = BuildFormPkg(new Guid("BFB68FED-210C-41FD-B7C9-9E41468C74F9"), 0x7000, "AmdSetupPHX", UefiGuids.AmdCbsVarGuid, 0x5000, 0x83F, 0x0002, 0x20);
        byte[] pkgD = BuildFormPkg(new Guid("E39AC631-48ED-445E-9042-55B34F405841"), 0x7000, "AodSetupRpl", UefiGuids.AmdAodSetupVarGuid, 1, 0x320, 0x0003, 0x30);
        byte[] pkgE = BuildFormPkg(new Guid("B863B959-0EC6-4033-99C1-8FD89F040222"), 0x7000, "AMD_PBS_SETUP", UefiGuids.AmdPbsVarGuid, 1, 0x100, 0x0004, 0x04);

        byte[] blob = Concat(strPkg, pkgA, pkgB, pkgA, pkgD, pkgE); // pkgA appears twice → exact copy
        var strings = HiiScan.ScanStrings(blob);
        var forms = HiiScan.ScanForms(blob);
        Assert.Equal(1, strings.Count);
        Assert.Equal(5, forms.Count);
        string[] mods = ["CbsSetupDxeRPL", "CbsSetupDxePHX", "B8B6F485", "AodDxe", "AmdPbsSetupDxe"];
        for (int i = 0; i < forms.Count; i++)
        {
            forms[i].ModuleName = mods[i];
            forms[i].BoundStrings = strings[0];
        }

        var setup = new UefiSetupModel(FirmwareFamily.UefiAmiAptio, "synthetic AM5", blob, -1, 0, null, strings, forms);
        Assert.Equal(5, setup.AllQuestions.Count);

        var slices = new List<AmdModuleSlice>
        {
            Slice(forms[0], "CbsSetupDxeRPL", 0xA60F, 0xB40F),
            Slice(forms[1], "CbsSetupDxePHX", 0xA70F),
            Slice(forms[2], "B8B6F485", 0xA60F, 0xB40F),
            Slice(forms[3], "AodDxe"),
            Slice(forms[4], "AmdPbsSetupDxe"),
        };

        // Exact copies: pkgA @ index 2 is a duplicate of pkgA @ index 0 (same IFR bytes + same strings).
        var copies = AmdVariants.FindAmdCopies(forms, blob);
        Assert.Equal(1, copies.Count);
        Assert.Equal(forms[0].Offset, copies[0].FirstPackage);
        Assert.True(copies[0].Copies.SequenceEqual(new[] { forms[2].Offset }));

        var vm = AmdVariants.Build(setup, slices);
        Assert.Equal(2, vm.Variants.Count);
        var rpl = vm.Variants.First(v => v.Id == "cpu-rpl");
        var phx = vm.Variants.First(v => v.Id == "cpu-phx");
        Assert.Equal("RPL", rpl.Code);
        Assert.Equal("PHX", phx.Code);
        Assert.Equal("Raphael (Zen 4), Granite Ridge (Zen 5)", rpl.Label);
        Assert.Equal("Phoenix (Zen 4)", phx.Label);
        Assert.True(rpl.CpuIds.SequenceEqual(new[] { 0xA60F, 0xB40F }));
        Assert.True(rpl.Packages.Contains(forms[0].Offset) && rpl.Packages.Contains(forms[3].Offset), "CBS + AOD of one family share a variant");
        Assert.True(rpl.VarStoreNames.Contains("AmdSetupRPL") && rpl.VarStoreNames.Contains("AodSetupRpl"));
        Assert.True(phx.Packages.SequenceEqual(new[] { forms[1].Offset }));
        Assert.Equal(1, vm.Copies.Count);
        Assert.True(vm.IsCopyPackage(forms[2].Offset));
        Assert.False(vm.IsCopyPackage(forms[0].Offset));

        // Every form + question is tagged; shared PBS stays untagged; a copy follows its first copy's tag.
        BForm FormOf(int i) => setup.Browser.Forms.First(f => f.PkgOff == forms[i].Offset);
        Assert.Equal("cpu-rpl", vm.VariantIdOfForm(FormOf(0)));
        Assert.Equal("cpu-phx", vm.VariantIdOfForm(FormOf(1)));
        Assert.Equal("cpu-rpl", vm.VariantIdOfForm(FormOf(2))); // duplicate copy follows its first copy
        Assert.Equal("cpu-rpl", vm.VariantIdOfPackage(forms[2].Offset));
        Assert.Equal("cpu-rpl", vm.VariantIdOfForm(FormOf(3)));
        Assert.Null(vm.VariantIdOfForm(FormOf(4)));
        Assert.Null(vm.VariantIdOfPackage(forms[4].Offset));
        // Contract-level tags: the SetupForm/SetupQuestion wrapper resolves through EngineTag.
        Assert.Equal("cpu-rpl", vm.VariantIdOfForm(setup.Forms.First(f => f.EngineTag is BForm bf && bf.PkgOff == forms[0].Offset)));
        Assert.Equal("cpu-rpl", vm.VariantIdOf(setup.AllQuestions.First(q => ((BQ)q.EngineTag!).Form!.PkgOff == forms[0].Offset)));
        foreach (var q in setup.AllQuestions)
        {
            var bq = (BQ)q.EngineTag!;
            Assert.Equal(vm.VariantIdOfQuestion(bq), vm.VariantIdOf(q));
            if (bq.Form!.PkgOff == forms[4].Offset) Assert.Null(vm.VariantIdOf(q));
            else Assert.NotNull(vm.VariantIdOf(q));
        }

        // Active-variant choice: default is unknown/auto → no family is hidden.
        Assert.True(vm.IsAuto);
        Assert.Null(vm.ActiveVariantId);
        Assert.False(vm.ActiveVariantDeterminedFromImage, "which family is bound depends on the installed CPU");
        Assert.Equal(4, vm.FilterQuestions(setup.AllQuestions).Count()); // copy (C) dropped, all families kept
        Assert.Equal(5, vm.FilterQuestions(setup.AllQuestions, includeOtherVariants: true, includeCopies: true).Count());
        Assert.Equal(5, vm.FilterForms(setup.Forms, includeOtherVariants: true, includeCopies: true).Count());

        Assert.True(vm.SetActiveVariant("cpu-phx"));
        Assert.Equal("cpu-phx", vm.ActiveVariantId);
        Assert.Equal("Phoenix (Zen 4)", vm.ActiveVariantLabel);
        // PHX question + shared PBS question; RPL forms/questions are inactive.
        Assert.Equal(2, vm.FilterQuestions(setup.AllQuestions).Count());
        Assert.Equal(4, vm.FilterQuestions(setup.AllQuestions, includeOtherVariants: true).Count());
        var qRpl = setup.AllQuestions.First(q => ((BQ)q.EngineTag!).Form!.PkgOff == forms[0].Offset);
        var qPhx = setup.AllQuestions.First(q => ((BQ)q.EngineTag!).Form!.PkgOff == forms[1].Offset);
        var qPbs = setup.AllQuestions.First(q => ((BQ)q.EngineTag!).Form!.PkgOff == forms[4].Offset);
        Assert.True(vm.IsInactive(qRpl));
        Assert.False(vm.IsInactive(qPhx));
        Assert.False(vm.IsInactive(qPbs)); // shared set is always shown

        // Group code alias + unknown id is refused without changing state.
        Assert.False(vm.SetActiveVariant("cpu-rv"));
        Assert.Equal("cpu-phx", vm.ActiveVariantId);
        Assert.True(vm.SetActiveVariant("RPL"));
        Assert.Equal("cpu-rpl", vm.ActiveVariantId);
        Assert.Equal(3, vm.FilterQuestions(setup.AllQuestions).Count()); // A (copies excluded) + D + shared PBS

        // "auto"/"unknown"/null clear the choice.
        Assert.True(vm.SetActiveVariant("auto"));
        Assert.True(vm.IsAuto);
        Assert.Equal(4, vm.FilterQuestions(setup.AllQuestions).Count());
        Assert.True(vm.SetActiveVariant("unknown"));
        Assert.Null(vm.ActiveVariantId);

        // CPU → variant lookup (raw CPUID EAX accepted) and CPU-driven selection.
        Assert.Null(vm.VariantForCpuId(0x00B60F00), "no synthetic module names Krackan");
        Assert.Equal("cpu-rpl", vm.VariantForCpuId(0x00A60F10));
        Assert.Equal("cpu-phx", vm.VariantForCpuId(0xA70F));
        Assert.True(vm.SetActiveVariantForCpuId(0x00A70F10));
        Assert.Equal("cpu-phx", vm.ActiveVariantId);
        Assert.False(vm.SetActiveVariantForCpuId(0x00B20F10));
        Assert.Equal("cpu-phx", vm.ActiveVariantId);
    }

    [Fact]
    public void Build_WithoutCpuIdSlices_StillTagsByStoreAndModuleName_AndFallsBackToGroupLabel()
    {
        byte[] strPkg = BuildStringPkg(["English", "AMD CBS", "Prompt", "Help", "Disabled", "Enabled"]);
        byte[] pkgSsp = BuildFormPkg(new Guid("B04535E3-3004-4946-9EB7-149428983053"), 0x7000, "AmdSetup", UefiGuids.AmdCbsVarGuid, 0x5000, 0x7E0, 0x10, 0x08);
        byte[] pkgZp = BuildFormPkg(new Guid("B04535E3-3004-4946-9EB7-149428983053"), 0x7001, "AmdSetup", UefiGuids.AmdCbsVarGuid, 0x5000, 0x7E0, 0x11, 0x09);
        byte[] blob = Concat(strPkg, pkgSsp, pkgZp);
        var strings = HiiScan.ScanStrings(blob);
        var forms = HiiScan.ScanForms(blob);
        Assert.Equal(2, forms.Count);
        // AM4 shared "AmdSetup" store: family comes from the module name (SSP / ZP); same store name, different content.
        forms[0].ModuleName = "CbsSetupDxeSSP";
        forms[1].ModuleName = "CbsSetupDxeZP";
        foreach (var f in forms) f.BoundStrings = strings[0];
        var setup = new UefiSetupModel(FirmwareFamily.UefiAmiAptio, "synthetic AM4", blob, -1, 0, null, strings, forms);

        var vm = AmdVariants.Build(setup); // no slices → no CPUID evidence
        Assert.Equal(2, vm.Variants.Count);
        var ssp = vm.Variants.First(v => v.Id == "cpu-ssp");
        Assert.Equal("Processor group SSP", ssp.Label);
        Assert.True(ssp.CpuIds.Count == 0);
        Assert.Equal("cpu-ssp", vm.VariantIdOfPackage(forms[0].Offset));
        Assert.Equal("cpu-zp", vm.VariantIdOfPackage(forms[1].Offset));
        Assert.Equal(0, vm.Copies.Count);
    }

    [Fact]
    public void Registry_PersistsActiveVariantPerModel_AndAmdHiiMergeWrappersUseIt()
    {
        byte[] strPkg = BuildStringPkg(["English", "AMD CBS", "Prompt", "Help", "Disabled", "Enabled"]);
        byte[] pkgRpl = BuildFormPkg(new Guid("C03209ED-5F4B-4631-BD03-8ED627CD9DAF"), 0x7000, "AmdSetupRPL", UefiGuids.AmdCbsVarGuid, 0x5000, 0x7E0, 0x10, 0x08);
        byte[] pkgPhx = BuildFormPkg(new Guid("BFB68FED-210C-41FD-B7C9-9E41468C74F9"), 0x7000, "AmdSetupPHX", UefiGuids.AmdCbsVarGuid, 0x5000, 0x83F, 0x11, 0x08);
        byte[] blob = Concat(strPkg, pkgRpl, pkgPhx);
        var strings = HiiScan.ScanStrings(blob);
        var forms = HiiScan.ScanForms(blob);
        forms[0].ModuleName = "CbsSetupDxeRPL"; forms[1].ModuleName = "CbsSetupDxePHX";
        foreach (var f in forms) f.BoundStrings = strings[0];
        var setup = new UefiSetupModel(FirmwareFamily.UefiAmiAptio, "synthetic AM5", blob, -1, 0, null, strings, forms);

        var vm = AmdVariants.Build(setup);
        AmdVariants.Register(setup, vm);
        Assert.True(ReferenceEquals(vm, AmdVariants.For(setup)), "registered model is returned for the same instance");
        Assert.True(ReferenceEquals(vm, AmdHiiMerge.VariantsOf(setup)));

        Assert.True(AmdHiiMerge.SetActiveVariant(setup, "cpu-phx"));
        Assert.Equal("cpu-phx", AmdHiiMerge.ActiveVariantId(setup));
        Assert.Equal(1, AmdHiiMerge.ActiveQuestions(setup).Count);
        Assert.Equal(1, AmdHiiMerge.ActiveForms(setup).Count);

        // The choice sticks across lookups without adding state to UefiSetupModel.
        Assert.Equal("cpu-phx", AmdVariants.For(setup).ActiveVariantId);
        Assert.True(AmdVariants.For(setup).SetActiveVariant(null));
        Assert.Equal(2, AmdHiiMerge.ActiveQuestions(setup).Count);
        Assert.False(AmdHiiMerge.SetActiveVariant(setup, "cpu-nope"));
        Assert.False(AmdHiiMerge.SetActiveVariant(null, "cpu-rpl"));
        Assert.Null(AmdHiiMerge.ActiveVariantId(null));
        Assert.False(AmdHiiMerge.VariantsOf(null).HasVariants);
        Assert.Equal(0, AmdHiiMerge.ActiveQuestions(null!).Count);
    }

    // ------------------------------------------------------------ AMD PSB security messages

    [Fact]
    public void Security_AmdPsb_NoRtmEntries_ReportsNotProvisionedInfo_InsteadOfSilence()
    {
        // 0x0A OEM key + 0x0B soft fuse chain are generic AMD boilerplate: PSB not provisioned, evidence kept.
        byte[] rom = BuildAmdEfsWithPsp([0x0A, 0x0B], includeBhdResetImage: false);
        var report = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = rom.Length });

        Assert.False(report.AmdPsbSigned);
        Assert.False(report.HasBrickRisk);
        Assert.False(report.Findings.Any(f => f.Code is "AMD_PSB_SIGNED" or "AMD_PSB_KEY_ONLY"));
        var f = report.Findings.FirstOrDefault(x => x.Code == "AMD_PSB_NOT_PROVISIONED");
        Assert.NotNull(f);
        Assert.Equal(SecuritySeverity.Info, f!.Severity);
        Assert.Contains("0x05", f.Details);
        Assert.Contains("0x07", f.Details);
        Assert.Contains("OEM public key (0x0A)=True", f.Details);
        Assert.Contains("soft fuse chain (0x0B)=True", f.Details);
        Assert.Contains("NOT PSB evidence", f.Details);
        Assert.Contains("PSB_STATUS", f.Recommendation ?? "");
    }

    [Fact]
    public void Security_AmdPsb_OnlyImageSlotHeaders_ReportsUndetermined_NotNotProvisioned()
    {
        // Partial / BIOS-only AM5-style image: $PSP carries only Image Slot Header stubs (0x48 / 0x4A).
        byte[] rom = BuildAmdEfsWithPsp([0x48, 0x4A], includeBhdResetImage: false);
        var report = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = rom.Length });

        Assert.False(report.AmdPsbSigned);
        var f = report.Findings.FirstOrDefault(x => x.Code == "AMD_PSB_UNDETERMINED");
        Assert.NotNull(f);
        Assert.Equal(SecuritySeverity.Info, f!.Severity);
        Assert.Contains("0x48", f.Details);
        Assert.Contains("0x4A", f.Details);
        Assert.Contains("NOT evidence", f.Details);
        Assert.False(report.Findings.Any(x => x.Code == "AMD_PSB_NOT_PROVISIONED"), "must not claim 'not provisioned' without a decoded PSP directory");
        Assert.False(report.HasBrickRisk);
    }

    [Fact]
    public void Security_AmdPsb_RequiresRtmSignature_RtmKeyOnlyIsDanger_RtmSignatureIsCritical()
    {
        // 0x05 alone: key without signature → Danger, not signed, and not reported as "not provisioned".
        byte[] keyOnly = BuildAmdEfsWithPsp([0x05, 0x0A], includeBhdResetImage: true);
        var rKey = new UniversalSecurityAnalyzer().AnalyzeFull(keyOnly, new ContainerInfo { PayloadLength = keyOnly.Length });
        Assert.False(rKey.AmdPsbSigned);
        Assert.True(rKey.Findings.Any(f => f.Code == "AMD_PSB_KEY_ONLY" && f.Severity == SecuritySeverity.Danger));
        Assert.False(rKey.Findings.Any(f => f.Code is "AMD_PSB_SIGNED" or "AMD_PSB_NOT_PROVISIONED"));

        // 0x05 + 0x07: PSB-ready → CriticalBrickRisk + protected $BHD 0x62 reset image; no "not provisioned".
        byte[] signed = BuildAmdEfsWithPsp([0x05, 0x07], includeBhdResetImage: true);
        var rSigned = new UniversalSecurityAnalyzer().AnalyzeFull(signed, new ContainerInfo { PayloadLength = signed.Length });
        Assert.True(rSigned.AmdPsbSigned);
        Assert.True(rSigned.HasBrickRisk);
        Assert.True(rSigned.Findings.Any(f => f.Code == "AMD_PSB_SIGNED" && f.Severity == SecuritySeverity.CriticalBrickRisk));
        Assert.True(rSigned.ProtectedRanges.Any(r => r.Name.Contains("PSB-Signed BIOS Reset Image")));
        Assert.False(rSigned.Findings.Any(f => f.Code == "AMD_PSB_NOT_PROVISIONED"));

        // 0x07 without 0x05: the BIOS RTM signature is still a PSB signing object → CriticalBrickRisk.
        byte[] sigOnly = BuildAmdEfsWithPsp([0x07], includeBhdResetImage: true);
        var rSig = new UniversalSecurityAnalyzer().AnalyzeFull(sigOnly, new ContainerInfo { PayloadLength = sigOnly.Length });
        Assert.True(rSig.AmdPsbSigned);
        Assert.True(rSig.Findings.Any(f => f.Code == "AMD_PSB_SIGNED" && f.Severity == SecuritySeverity.CriticalBrickRisk));
        Assert.Contains("0x05 key entry absent", rSig.Findings.First(f => f.Code == "AMD_PSB_SIGNED").Title);
    }

    // ------------------------------------------------------------ synthetic builders

    private static AmdModuleSlice Slice(FormPackageRec fp, string name, params int[] cpuIds) => new()
    {
        Start = fp.Offset,
        End = fp.Offset + Math.Max(1, fp.Length),
        Guid = Guid.NewGuid(),
        Name = name,
        CpuIds = cpuIds,
    };

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        byte[] r = new byte[total];
        int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }

    /// <summary>Minimal en-US string package matching QcFixBTests: id 1="English", 2=title, 3=prompt, 4=help, 5=Disabled, 6=Enabled.</summary>
    private static byte[] BuildStringPkg(string[] strs)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]);
        foreach (var s in strs)
        {
            ms.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            ms.Write(u, 0, u.Length);
        }
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        byte[] pkg = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x04u << 24) | (uint)pkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(pkg, 46);
        return pkg;
    }

    /// <summary>One form (0x7000/0x7001) with a single OneOf question in the given varstore.</summary>
    private static byte[] BuildFormPkg(Guid fsGuid, ushort formId, string varStoreName, Guid vsGuid, int vsId, int vsSize, ushort qid, ushort varOff)
    {
        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        var fsData = new byte[20];
        fsGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 2); // FsTitle = "AMD CBS"
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 4); // FsHelp
        Emit(0x0E, true, fsData);

        byte[] vsName = Encoding.ASCII.GetBytes(varStoreName + "\0");
        byte[] vsData = new byte[20 + vsName.Length];
        vsGuid.TryWriteBytes(vsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), (ushort)vsId);
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), (ushort)vsSize);
        Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
        Emit(0x24, false, vsData);

        var formData = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(0, 2), formId);
        BinaryPrimitives.WriteUInt16LittleEndian(formData.AsSpan(2, 2), 2); // form title
        Emit(0x01, true, formData);

        var q = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(0, 2), 3); // prompt
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(2, 2), 4); // help
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(4, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(6, 2), (ushort)Math.Max(1, vsId));
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(8, 2), varOff);
        Emit(0x05, true, q);
        Emit(0x09, false, [5, 0, 0x30, 0x00, 0x00]); // Disabled (optimal default)
        Emit(0x09, false, [6, 0, 0x00, 0x00, 0x01]); // Enabled
        Emit(0x29, false); // end OneOf
        Emit(0x29, false); // end form
        Emit(0x29, false); // end formset

        byte[] pkg = ops.ToArray();
        byte[] full = new byte[4 + pkg.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(0, 4), (0x02u << 24) | (uint)full.Length);
        Buffer.BlockCopy(pkg, 0, full, 4, pkg.Length);
        return full;
    }

    /// <summary>Synthetic AMD EFS at 0x20000 pointing at a $PSP directory at 0x21000 with the given entry types.</summary>
    private static byte[] BuildAmdEfsWithPsp(byte[] pspTypes, bool includeBhdResetImage)
    {
        byte[] rom = new byte[0x80000];
        rom.AsSpan().Fill(0xFF);

        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20014, 0x21000);

        int pspOff = 0x21000;
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, pspOff);
        BinaryCursor.WriteU32LE(rom, pspOff + 8, (uint)pspTypes.Length);
        for (int i = 0; i < pspTypes.Length; i++)
        {
            int e = pspOff + 16 + i * 16;
            rom[e] = pspTypes[i];
            BinaryCursor.WriteU32LE(rom, e + 4, 0x20);
            BinaryCursor.WriteU64LE(rom, e + 8, (0x23000UL + (ulong)i * 0x100) | (1UL << 62));
        }
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pspOff, 16 + pspTypes.Length * 16));

        if (includeBhdResetImage)
        {
            int bhdOff = 0x30000;
            Encoding.ASCII.GetBytes("$BHD").CopyTo(rom, bhdOff);
            BinaryCursor.WriteU32LE(rom, bhdOff + 8, 1);
            rom[bhdOff + 16] = 0x62;
            rom[bhdOff + 18] = 0x01;
            BinaryCursor.WriteU32LE(rom, bhdOff + 20, 0x4000);
            BinaryCursor.WriteU64LE(rom, bhdOff + 24, 0x40000UL | (1UL << 62));
            AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(bhdOff, 16 + 24));
            BinaryCursor.WriteU32LE(rom, 0x20018, 0x30000);
        }
        return rom;
    }
}
