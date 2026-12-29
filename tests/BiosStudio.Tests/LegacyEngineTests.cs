using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Legacy.Recipes;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Tests;

public sealed class LegacyEngineTests
{
    private static CodecRegistry CreateCodecs()
    {
        var reg = new CodecRegistry();
        CodecsBootstrap.RegisterAll(reg);
        return reg;
    }

    // =========================================================================
    // 1. LegacyEngineBootstrap & Universal Dispatch
    // =========================================================================

    [Fact]
    public void LegacyEngineBootstrap_RegistersAllThreeEnginesAndDispatchesCorrectly()
    {
        var reg = new FirmwareEngineRegistry();
        LegacyEngineBootstrap.Register(reg);
        Assert.Equal(3, reg.All.Count);

        var codecs = CreateCodecs();
        byte[] amiRom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);
        byte[] awardRom = BuildSyntheticAward600Rom(codecs, useCompression: false);
        byte[] phoenixWph = BuildSyntheticPhoenix40Wph(codecs, CodecId.None);

        var (e1, f1, s1) = reg.DetectBest(amiRom, new ContainerInfo { PayloadLength = amiRom.Length });
        Assert.NotNull(e1);
        Assert.Equal(FirmwareFamily.LegacyAmiBios8, f1);
        Assert.True(s1 >= 90, $"AMI8 probe score too low: {s1}");

        var (e2, f2, s2) = reg.DetectBest(awardRom, new ContainerInfo { PayloadLength = awardRom.Length });
        Assert.NotNull(e2);
        Assert.Equal(FirmwareFamily.LegacyPhoenixAward, f2);
        Assert.True(s2 >= 90, $"Award probe score too low: {s2}");

        var (e3, f3, s3) = reg.DetectBest(phoenixWph, new ContainerInfo());
        Assert.NotNull(e3);
        Assert.Equal(FirmwareFamily.LegacyPhoenix, f3);
        Assert.True(s3 >= 90, $"Phoenix probe score too low: {s3}");

        Assert.Equal(5, LegacyEngineBootstrap.CreateDefaultRecipes().Count);
    }

    // =========================================================================
    // 2. AMIBIOS8 (AMIBCP 3.x / MMTool 3.x) Tests
    // =========================================================================

    [Fact]
    public void AmiBios8_DetectWalkAndSlabSubModules()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);

        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "test_ami8.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        Assert.Equal(FirmwareFamily.LegacyAmiBios8, img.Family);
        Assert.Equal(5, img.Modules.Count); // 1B, 21, 06, 11, 20
        Assert.NotNull(img.Security);
        Assert.True(img.Security!.ProtectedRanges.Count >= 2, "Expected BootBlock + $ROMHOLE protected ranges.");

        var mod1B = img.Modules.First(m => m.ModuleId == 0x1B);
        Assert.Equal(2, mod1B.SubModules.Count);
        Assert.Equal("POST Core", mod1B.SubModules[0].Name);
        Assert.Equal("Setup Control Data", mod1B.SubModules[1].Name);

        // Verify tree includes SLAB sub-module children
        var mod1BNode = FindNodeById(img.RootNode, mod1B.NodeId);
        Assert.NotNull(mod1BNode);
        Assert.Equal(2, mod1BNode!.Children.Count);

        // Tier-0 verbatim no-edit rebuild
        var noOp = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(noOp.Success, noOp.Error);
        Assert.True(noOp.ZeroShiftGapMode);
        Assert.SequenceEqual<byte>(rom, noOp.OutputBytes);
    }

    [Fact]
    public void AmiBios8_SetupBrowseUnhideDefaultsRenameAndRebuild()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);

        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "ami8_setup.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);
        Assert.NotNull(img.Setup);

        var setup = img.Setup!;
        Assert.Equal(2, setup.Forms.Count);
        Assert.Equal(2, setup.AllQuestions.Count);
        Assert.Equal(1, setup.Suppressions.Count);

        var hiddenQ = setup.AllQuestions.First(q => q.Name == "Intel VT-x");
        Assert.Equal(SetupAccessLevel.Hidden, hiddenQ.AccessLevel);
        Assert.Equal(0L, hiddenQ.OptimalDefault);

        // Unhide, change Optimal & Failsafe defaults, and rename string
        Assert.True(setup.SetAccessLevel(hiddenQ, SetupAccessLevel.User, out _));
        Assert.True(setup.SetOptimalDefault(hiddenQ, 1, out _));
        Assert.True(setup.SetFailsafeDefault(hiddenQ, 1, out _));
        Assert.True(setup.RenameString(hiddenQ.PromptStringId, "VT-x Mode", out _));
        Assert.Equal("VT-x Mode", hiddenQ.Name);

        var build = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(build.Success, build.Error);
        Assert.True(build.SizePreserved);
        Assert.True(build.ZeroShiftGapMode, "Same-size AMIBCP 1B/21 edit should use zero-shift in-place mode.");
        Assert.True(build.Verification.Passed);

        // Re-load rebuilt ROM and verify all edits persisted cleanly
        var reloaded = (AmiLegacyImage)engine.Load(build.OutputBytes, "rebuilt.rom", new ContainerInfo { PayloadLength = build.OutputBytes.Length }, codecs);
        Assert.NotNull(reloaded.Setup);
        var q2 = reloaded.Setup!.AllQuestions.First(q => q.QuestionId == hiddenQ.QuestionId);
        Assert.Equal("VT-x Mode", q2.Name);
        Assert.Equal(SetupAccessLevel.User, q2.AccessLevel);
        Assert.Equal(SetupVisibility.Normal, q2.Visibility);
        Assert.Equal(1L, q2.OptimalDefault);
        Assert.Equal(1L, q2.FailsafeDefault);
    }

    [Fact]
    public void AmiBios8_MicrocodeScanSwapAndRebuild()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);
        var engine = new AmiLegacyEngine();
        var img = engine.Load(rom, "ami8_ucode.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        var ucEngine = new AmiLegacyMicrocodeEngine();
        var entries = ucEngine.Scan(img);
        Assert.Equal(1, entries.Count);
        Assert.Equal(0x0001067Au, entries[0].PrimaryCpuId);
        Assert.Equal(0x00000A07u, entries[0].Revision);

        // Build newer donor microcode for same CPUID 0x0001067A (rev 0x0A0B)
        byte[] newerBlob = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000A0Bu, 0x09282010u, 0x11u);
        var donorEntries = LegacyIntelMicrocodeHelper.ScanBank(newerBlob, 0, "donor");
        Assert.Equal(1, donorEntries.Count);

        var plan = ucEngine.PlanSwap(img, donorEntries);
        Assert.True(plan.EraCompatible);
        Assert.Equal(1, plan.SwapCount);

        var res = ucEngine.ApplyPlan(img, plan);
        Assert.True(res.Success, res.Error);
        Assert.True(res.Verification.Passed);

        var reloaded = engine.Load(res.OutputBytes, "ami8_ucode_mod.rom", new ContainerInfo { PayloadLength = res.OutputBytes.Length }, codecs);
        var after = ucEngine.Scan(reloaded);
        Assert.Equal(1, after.Count);
        Assert.Equal(0x00000A0Bu, after[0].Revision);

        // Regression guard: AwardMicrocodeEngine must not match AMIBIOS8 images (no duplicate entries)
        Assert.Equal(0, new AwardMicrocodeEngine().Scan(reloaded).Count);
    }

    [Fact]
    public void AmiBios8_ModuleInsertDeleteAndHolePreservation()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);
        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "ami8_mmtool.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        var holeRegion = img.Regions.First(r => r.Kind == FlashRegionKind.RomHole);
        byte[] origHole = rom.AsSpan(holeRegion.Offset, holeRegion.Length).ToArray();

        // Insert a new OEM module 0x22 (forces Tier-2 compacting rebuild around $ROMHOLE)
        var plan = new FirmwarePatchPlan();
        byte[] newPayload = Encoding.ASCII.GetBytes("CUSTOM_AMI_OEM_PAYLOAD_DATA_1234567890");
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            NewBytes = newPayload,
            EnginePayload = (byte)0x22,
            Description = "Insert OEM 0x22 module",
        });

        var res = img.Rebuild(plan);
        Assert.True(res.Success, res.Error);
        Assert.True(res.Verification.Passed);

        // Verify $ROMHOLE remained byte-for-byte untouched
        Assert.SequenceEqual<byte>(origHole, res.OutputBytes.AsSpan(holeRegion.Offset, holeRegion.Length));

        // Re-load and verify new module exists, then delete it
        var reloaded = (AmiLegacyImage)engine.Load(res.OutputBytes, "ami8_inserted.rom", new ContainerInfo { PayloadLength = res.OutputBytes.Length }, codecs);
        Assert.Equal(6, reloaded.Modules.Count);
        var mod22 = reloaded.Modules.First(m => m.ModuleId == 0x22);
        Assert.SequenceEqual<byte>(newPayload, reloaded.ReadModulePayload(mod22, decompressed: true)!);

        var delPlan = new FirmwarePatchPlan();
        delPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            TargetNodeId = mod22.NodeId,
            Description = "Delete OEM 0x22 module",
        });
        var delRes = reloaded.Rebuild(delPlan);
        Assert.True(delRes.Success, delRes.Error);
        var afterDel = (AmiLegacyImage)engine.Load(delRes.OutputBytes, "ami8_deleted.rom", new ContainerInfo { PayloadLength = delRes.OutputBytes.Length }, codecs);
        Assert.Equal(5, afterDel.Modules.Count);
    }

    [Fact]
    public void AmiBios8_InvariantsRejectCoreSizeChangeAndBootBlockTamper()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAmiBios8Rom(codecs, useCompression: false);
        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "ami8_inv.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        // 1. Invariant #4: core module 0x1B must not change uncompressed length
        var mod1B = img.Modules.First(m => m.ModuleId == 0x1B);
        var badCorePlan = new FirmwarePatchPlan();
        badCorePlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = mod1B.NodeId,
            NewBytes = new byte[mod1B.UncompressedSize + 16],
        });
        var coreRes = img.Rebuild(badCorePlan);
        Assert.False(coreRes.Success);
        Assert.Contains("Invariant #4", coreRes.Error ?? "");

        // 2. Invariant #1: BootBlock overwrite rejected without override
        var bbPlan = new FirmwarePatchPlan();
        bbPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            Offset = img.BootBlockOffset + 0x200,
            NewBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
        });
        var bbRes = img.Rebuild(bbPlan);
        Assert.False(bbRes.Success);
        Assert.Contains("BootBlock", bbRes.Error ?? "");
    }

    // =========================================================================
    // 3. Award / Phoenix-Award 6.00PG (CBROM / MODBIN6) Tests
    // =========================================================================

    [Fact]
    public void Award600_DetectLhaChainAnd4LayerChecksums()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAward600Rom(codecs, useCompression: false);

        var engine = new AwardEngine();
        var img = (AwardImage)engine.Load(rom, "test_award600.bin", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        Assert.Equal(FirmwareFamily.LegacyPhoenixAward, img.Family);
        Assert.Equal(4, img.Modules.Count); // 0x5000 original.tmp, 0x4000 EPA, 0x4001 NCPUCODE, 0x4080 awardext.rom
        Assert.True(img.Modules.All(m => m.HeaderChecksumValid));
        Assert.True(Checksums.VerifySum8(rom), "Synthetic Award ROM global 8-bit checksum should be 0x00.");

        var mainMod = img.Modules.First(m => m.ModuleId == 0x5000);
        Assert.Equal("original.tmp", mainMod.Filename);
        byte[]? mainBytes = img.ReadModulePayload(mainMod, decompressed: true);
        Assert.NotNull(mainBytes);
        Assert.True(Checksums.VerifySum8(mainBytes!), "original.tmp internal 8-bit sum should be 0x00.");
    }

    [Fact]
    public void Award600_SetupModbinUnhideCmosDefaultsSignOnAndRebuild()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAward600Rom(codecs, useCompression: false);

        var engine = new AwardEngine();
        var img = (AwardImage)engine.Load(rom, "award_modbin.bin", new ContainerInfo { PayloadLength = rom.Length }, codecs);
        Assert.NotNull(img.Setup);

        var setup = (AwardSetupModel)img.Setup!;
        Assert.Contains("Phoenix - AwardBIOS v6.00PG", setup.SignOnMessage);
        Assert.Equal(2, setup.AllQuestions.Count);

        var hiddenItem = setup.AllQuestions.First(q => q.Name == "DRAM Command Rate");
        Assert.Equal(SetupAccessLevel.Hidden, hiddenItem.AccessLevel);
        Assert.NotNull(hiddenItem.VarRef);
        Assert.True(hiddenItem.VarRef!.IsLegacyCmos);
        Assert.Equal(0x42, hiddenItem.VarRef.ByteOffset);
        Assert.Equal((byte)0x30, hiddenItem.VarRef.CmosBitMask);

        Assert.True(setup.SetAccessLevel(hiddenItem, SetupAccessLevel.User, out _));
        Assert.True(setup.SetOptimalDefault(hiddenItem, 1, out _));
        Assert.True(setup.SetFailsafeDefault(hiddenItem, 0, out _));
        Assert.True(setup.SetSignOnMessage("Phoenix - AwardBIOS v6.00PG MOD", out _));

        var build = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(build.Success, build.Error);
        Assert.True(build.SizePreserved);
        Assert.True(build.Verification.Passed);
        Assert.True(Checksums.VerifySum8(build.OutputBytes), "Rebuilt Award ROM global 8-bit checksum must remain 0x00.");

        var reloaded = (AwardImage)engine.Load(build.OutputBytes, "rebuilt_award.bin", new ContainerInfo { PayloadLength = build.OutputBytes.Length }, codecs);
        var setup2 = (AwardSetupModel)reloaded.Setup!;
        Assert.Equal("Phoenix - AwardBIOS v6.00PG MOD", setup2.SignOnMessage);
        var item2 = setup2.AllQuestions.First(q => q.Name == "DRAM Command Rate");
        Assert.Equal(SetupAccessLevel.User, item2.AccessLevel);
        Assert.Equal(SetupVisibility.Normal, item2.Visibility);
        Assert.Equal(1L, item2.OptimalDefault);
        Assert.Equal(0L, item2.FailsafeDefault);
    }

    [Fact]
    public void Award600_EpaLogoSwapAndMicrocodeSwap()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAward600Rom(codecs, useCompression: false);
        var engine = new AwardEngine();
        var img = engine.Load(rom, "award_logo_ucode.bin", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        // 1. Scan & swap AWBM EPA logo
        var logoEngine = new AwardImageSlotEngine();
        var slots = logoEngine.Scan(img);
        Assert.Equal(1, slots.Count);
        Assert.Equal(ImageFormatKind.AwardAwbm, slots[0].Format);
        Assert.Equal(136, slots[0].Width);
        Assert.Equal(84, slots[0].Height);

        byte[] newAwbm = BuildSyntheticAwbm(136, 84, fillByte: 0x5A);
        var swap = logoEngine.PrepareSwap(slots[0], newAwbm);
        Assert.True(swap.Success, swap.Error);

        var logoPlan = new FirmwarePatchPlan();
        logoPlan.Operations.AddRange(swap.Operations);
        var logoBuild = img.Rebuild(logoPlan);
        Assert.True(logoBuild.Success, logoBuild.Error);

        var img2 = engine.Load(logoBuild.OutputBytes, "award_after_logo.bin", new ContainerInfo { PayloadLength = logoBuild.OutputBytes.Length }, codecs);
        var slots2 = logoEngine.Scan(img2);
        Assert.SequenceEqual<byte>(newAwbm, slots2[0].OriginalImageBytes);

        // 2. Scan & swap NCPUCODE.BIN Intel microcode
        var ucEngine = new AwardMicrocodeEngine();
        var ucList = ucEngine.Scan(img2);
        Assert.Equal(1, ucList.Count);
        Assert.Equal(0x00000F41u, ucList[0].PrimaryCpuId);

        byte[] newerUc = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x00000F41u, 0x00000017u, 0x04212006u, 0x1Du);
        var donor = LegacyIntelMicrocodeHelper.ScanBank(newerUc, 0, "donor");
        var ucPlan = ucEngine.PlanSwap(img2, donor);
        Assert.Equal(1, ucPlan.SwapCount);

        var ucBuild = ucEngine.ApplyPlan(img2, ucPlan);
        Assert.True(ucBuild.Success, ucBuild.Error);

        var img3 = engine.Load(ucBuild.OutputBytes, "award_after_uc.bin", new ContainerInfo { PayloadLength = ucBuild.OutputBytes.Length }, codecs);
        Assert.Equal(0x00000017u, ucEngine.Scan(img3)[0].Revision);
        Assert.Equal(0, new AmiLegacyMicrocodeEngine().Scan(img3).Count);
    }

    // =========================================================================
    // 4. PhoenixBIOS 4.0 / FirstBIOS (.WPH / BCP / 27B / Whitelist) Tests
    // =========================================================================

    [Fact]
    public void Phoenix40_WphDetectBcpAnd27ByteModuleWalk()
    {
        var codecs = CreateCodecs();
        byte[] wph = BuildSyntheticPhoenix40Wph(codecs, CodecId.None);

        var engine = new PhoenixLegacyEngine();
        var img = (PhoenixLegacyImage)engine.Load(wph, "thinkpad_t61.wph", new ContainerInfo(), codecs);

        Assert.Equal(FirmwareFamily.LegacyPhoenix, img.Family);
        Assert.Equal(WrapperKind.PhoenixWph, img.Container.WrapperKind);
        Assert.Equal(0x80000, img.Container.PayloadLength);
        Assert.True(img.Container.TrailerLength > 0);
        Assert.Equal(4, img.BcpBlocks.Count); // BCPSYS, BCPVPD, BCPNV, BCPSM
        Assert.Equal(6, img.Modules.Count);   // BIOSCOD0, TEMPLAT0, STRINGS0, SETUP0, ACPI0, UPDATE0
        Assert.Equal("BIOSCOD0.ROM", img.Modules[0].FileName);
        Assert.Equal("TEMPLAT0.ROM", img.Modules[1].FileName);
    }

    [Fact]
    public void Phoenix40_SetupUnlockHiddenMenuDmiEditAndRebuild()
    {
        var codecs = CreateCodecs();
        byte[] wph = BuildSyntheticPhoenix40Wph(codecs, CodecId.None);
        var engine = new PhoenixLegacyEngine();
        var img = (PhoenixLegacyImage)engine.Load(wph, "t61_setup.wph", new ContainerInfo(), codecs);

        Assert.NotNull(img.Setup);
        var setup = (PhoenixSetupModel)img.Setup!;
        Assert.Equal(2, setup.Forms.Count);
        Assert.Equal(2, setup.AllQuestions.Count);
        Assert.Equal(1, setup.Suppressions.Count);

        var hiddenMenu = setup.MenuEntries.First(m => !m.IsVisible);
        var hiddenQ = setup.AllQuestions.First(q => q.Name == "AHCI SATA Mode");
        Assert.Equal(SetupAccessLevel.Hidden, hiddenQ.AccessLevel);

        Assert.True(setup.SetAccessLevel(hiddenQ, SetupAccessLevel.User, out _));
        Assert.True(hiddenMenu.IsVisible, "Unlocking a question inside a hidden Phoenix menu should also unhide the menu in Jump Table.");
        Assert.True(setup.SetOptimalDefault(hiddenQ, 1, out _));
        Assert.True(setup.SetDmiString("Product", "ThinkPad T61 MOD", out _));

        var build = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(build.Success, build.Error);
        Assert.Equal(wph.Length, build.OutputBytes.Length); // Includes preserved .WPH trailer!
        Assert.True(build.Verification.Passed);

        // Verify .WPH trailer preserved verbatim and 16-bit ROM checksum is 0x0000
        Assert.SequenceEqual<byte>(
            wph.AsSpan(0x80000),
            build.OutputBytes.AsSpan(0x80000));
        Assert.True(Checksums.VerifySum16LE(build.OutputBytes.AsSpan(0, 0x80000)));

        var reloaded = (PhoenixLegacyImage)engine.Load(build.OutputBytes, "rebuilt.wph", new ContainerInfo(), codecs);
        var setup2 = (PhoenixSetupModel)reloaded.Setup!;
        Assert.Equal("ThinkPad T61 MOD", setup2.DmiStrings["Product"].Value);
        var q2 = setup2.AllQuestions.First(q => q.Name == "AHCI SATA Mode");
        Assert.Equal(SetupAccessLevel.User, q2.AccessLevel);
        Assert.Equal(1L, q2.OptimalDefault);
    }

    [Fact]
    public void Phoenix40_ThinkPadWhitelistRecipe_BranchBypassAndTableSwap()
    {
        var codecs = CreateCodecs();
        byte[] wph = BuildSyntheticPhoenix40Wph(codecs, CodecId.None);
        var engine = new PhoenixLegacyEngine();
        var img = engine.Load(wph, "t61_wl.wph", new ContainerInfo(), codecs);

        // Mode 1: Branch Bypass
        var bypassRecipe = new PhoenixWhitelistRecipe { Mode = PhoenixWhitelistPatchMode.BranchBypass };
        var preview = bypassRecipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.Contains("ThinkPad 1802", preview.Summary);

        var planRes = bypassRecipe.BuildPlan(img);
        Assert.True(planRes.Success, planRes.Error);
        var buildRes = img.Rebuild(planRes.Plan);
        Assert.True(buildRes.Success, buildRes.Error);

        // Mode 2: Table Entry Swap (8086:4232 -> 8086:08B1 Intel AC-7260)
        var imgFresh = engine.Load(wph, "t61_wl_swap.wph", new ContainerInfo(), codecs);
        var swapRecipe = new PhoenixWhitelistRecipe
        {
            Mode = PhoenixWhitelistPatchMode.TableEntrySwap,
            TargetVendorId = 0x8086,
            TargetDeviceId = 0x4232,
            ReplacementVendorId = 0x8086,
            ReplacementDeviceId = 0x08B1,
        };
        var swapPlan = swapRecipe.BuildPlan(imgFresh);
        Assert.True(swapPlan.Success, swapPlan.Error);
        var swapBuild = imgFresh.Rebuild(swapPlan.Plan);
        Assert.True(swapBuild.Success, swapBuild.Error);

        // Reload and verify new PCI ID 8086:08B1 is inside BIOSCOD0
        var reloaded = (PhoenixLegacyImage)engine.Load(swapBuild.OutputBytes, "swapped.wph", new ContainerInfo(), codecs);
        byte[]? bioscod0 = reloaded.ReadModulePayload(reloaded.Modules[0], decompressed: true);
        Assert.NotNull(bioscod0);
        byte[] expectedId = { 0x86, 0x80, 0xB1, 0x08 };
        Assert.True(bioscod0!.AsSpan().IndexOf(expectedId) >= 0, "Replacement PCI ID 8086:08B1 not found in rebuilt BIOSCOD0.");
    }

    // =========================================================================
    // 5. Unified Cross-Legacy Recipes & Codec-Backed Compressed Round-Trips
    // =========================================================================

    [Fact]
    public void UnlockLegacyHiddenOptionsRecipe_WorksAcrossAmiAwardAndPhoenix()
    {
        var codecs = CreateCodecs();
        var recipe = new UnlockLegacyHiddenOptionsRecipe();

        var images = new IFirmwareImage[]
        {
            new AmiLegacyEngine().Load(BuildSyntheticAmiBios8Rom(codecs, false), "ami.rom", new ContainerInfo { PayloadLength = 0x80000 }, codecs),
            new AwardEngine().Load(BuildSyntheticAward600Rom(codecs, false), "award.bin", new ContainerInfo { PayloadLength = 0x80000 }, codecs),
            new PhoenixLegacyEngine().Load(BuildSyntheticPhoenix40Wph(codecs, CodecId.None), "phx.wph", new ContainerInfo(), codecs),
        };

        foreach (var img in images)
        {
            var prev = recipe.Preview(img);
            Assert.True(prev.IsApplicable, $"Unlock recipe not applicable for {img.Family}: {prev.Summary}");
            var planRes = recipe.BuildPlan(img);
            Assert.True(planRes.Success, $"Unlock recipe BuildPlan failed for {img.Family}: {planRes.Error}");
            var build = img.Rebuild(planRes.Plan);
            Assert.True(build.Success, $"Unlock recipe Rebuild failed for {img.Family}: {build.Error}");
            Assert.True(build.Verification.Passed);
        }
    }

    [Fact]
    public void BiosSignOnEditRecipe_WorksAcrossAmiAwardAndPhoenix()
    {
        var codecs = CreateCodecs();
        var recipe = new BiosSignOnEditRecipe { NewText = "CUSTOM MODDED BIOS", TargetDmiKey = "Product" };

        var images = new IFirmwareImage[]
        {
            new AmiLegacyEngine().Load(BuildSyntheticAmiBios8Rom(codecs, false), "ami.rom", new ContainerInfo { PayloadLength = 0x80000 }, codecs),
            new AwardEngine().Load(BuildSyntheticAward600Rom(codecs, false), "award.bin", new ContainerInfo { PayloadLength = 0x80000 }, codecs),
            new PhoenixLegacyEngine().Load(BuildSyntheticPhoenix40Wph(codecs, CodecId.None), "phx.wph", new ContainerInfo(), codecs),
        };

        foreach (var img in images)
        {
            var prev = recipe.Preview(img);
            Assert.True(prev.IsApplicable, $"SignOn recipe not applicable for {img.Family}: {prev.Summary}");
            var planRes = recipe.BuildPlan(img);
            Assert.True(planRes.Success, planRes.Error);
            var build = img.Rebuild(planRes.Plan);
            Assert.True(build.Success, build.Error);
        }
    }

    [Fact]
    public void Award600_CbromInsertDeleteAndRoundTrip()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAward600Rom(codecs, useCompression: true);
        var engine = new AwardEngine();
        var img = (AwardImage)engine.Load(rom, "award_cbrom.bin", new ContainerInfo { PayloadLength = rom.Length }, codecs);
        Assert.Equal(4, img.Modules.Count);

        // Insert a new OEM0 module (0x4002)
        byte[] oemPayload = Encoding.ASCII.GetBytes("AWARD_CBROM_OEM0_SLIC_EXTENSION_DATA_0123456789");
        var insPlan = new FirmwarePatchPlan();
        insPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            NewBytes = oemPayload,
            EnginePayload = ((ushort)0x4002, "OEM0.BIN", false),
            Description = "Insert OEM0.BIN (0x4002)",
        });

        var insRes = img.Rebuild(insPlan);
        Assert.True(insRes.Success, insRes.Error);
        Assert.True(insRes.Verification.Passed);
        Assert.True(Checksums.VerifySum8(insRes.OutputBytes));

        var afterIns = (AwardImage)engine.Load(insRes.OutputBytes, "award_ins.bin", new ContainerInfo { PayloadLength = insRes.OutputBytes.Length }, codecs);
        Assert.Equal(5, afterIns.Modules.Count);
        var oemMod = afterIns.Modules.First(m => m.ModuleId == 0x4002);
        Assert.Equal("OEM0.BIN", oemMod.Filename);
        Assert.SequenceEqual<byte>(oemPayload, afterIns.ReadModulePayload(oemMod, decompressed: true)!);

        // Delete OEM0 module
        var delPlan = new FirmwarePatchPlan();
        delPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            TargetNodeId = oemMod.NodeId,
            Description = "Delete OEM0.BIN",
        });
        var delRes = afterIns.Rebuild(delPlan);
        Assert.True(delRes.Success, delRes.Error);
        var afterDel = (AwardImage)engine.Load(delRes.OutputBytes, "award_del.bin", new ContainerInfo { PayloadLength = delRes.OutputBytes.Length }, codecs);
        Assert.Equal(4, afterDel.Modules.Count);
    }

    [Fact]
    public void Phoenix40_ModuleInsertDeleteAndWphRewrap()
    {
        var codecs = CreateCodecs();
        byte[] wph = BuildSyntheticPhoenix40Wph(codecs, CodecId.PhoenixLzint);
        var engine = new PhoenixLegacyEngine();
        var img = (PhoenixLegacyImage)engine.Load(wph, "phx_mod.wph", new ContainerInfo(), codecs);
        Assert.Equal(6, img.Modules.Count);

        byte[] userPayload = Encoding.ASCII.GetBytes("PHOENIX_USER0_CUSTOM_EXTENSION_DATA_9876543210");
        var insPlan = new FirmwarePatchPlan();
        insPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            NewBytes = userPayload,
            EnginePayload = ('U', (byte)0, CodecId.PhoenixLzint),
            Description = "Insert USER0.ROM (LZINT)",
        });

        var insRes = img.Rebuild(insPlan);
        Assert.True(insRes.Success, insRes.Error);
        Assert.Equal(wph.Length, insRes.OutputBytes.Length);
        Assert.True(insRes.Verification.Passed);

        var afterIns = (PhoenixLegacyImage)engine.Load(insRes.OutputBytes, "phx_ins.wph", new ContainerInfo(), codecs);
        Assert.Equal(7, afterIns.Modules.Count);
        var userMod = afterIns.Modules.First(m => m.ClassChar == 'U');
        Assert.SequenceEqual<byte>(userPayload, afterIns.ReadModulePayload(userMod, decompressed: true)!);

        var delPlan = new FirmwarePatchPlan();
        delPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            TargetNodeId = userMod.NodeId,
            Description = "Delete USER0.ROM",
        });
        var delRes = afterIns.Rebuild(delPlan);
        Assert.True(delRes.Success, delRes.Error);
        var afterDel = (PhoenixLegacyImage)engine.Load(delRes.OutputBytes, "phx_del.wph", new ContainerInfo(), codecs);
        Assert.Equal(6, afterDel.Modules.Count);
        Assert.True(Checksums.VerifySum16LE(delRes.OutputBytes.AsSpan(0, 0x80000)));
    }

    [Fact]
    public void LegacyCompressedRoundTrips_WhenCodecsRegistered()
    {
        var codecs = CreateCodecs();

        Assert.True(codecs.TryGet(CodecId.Lh5, out var lh5) && lh5 != null && lh5.CanEncode && lh5.CanDecode, "Lh5 codec must be registered.");
        Assert.True(codecs.TryGet(CodecId.PhoenixLzint, out var lzint) && lzint != null && lzint.CanEncode && lzint.CanDecode, "PhoenixLzint codec must be registered.");
        Assert.True(codecs.TryGet(CodecId.PhoenixLzss, out var lzss) && lzss != null && lzss.CanEncode && lzss.CanDecode, "PhoenixLzss codec must be registered.");

        // 1. AMIBIOS8 with -lh5- compressed 1B/21/20
        byte[] amiLh5 = BuildSyntheticAmiBios8Rom(codecs, useCompression: true);
        var amiEngine = new AmiLegacyEngine();
        var amiImg = (AmiLegacyImage)amiEngine.Load(amiLh5, "ami_lh5.rom", new ContainerInfo { PayloadLength = amiLh5.Length }, codecs);
        Assert.NotNull(amiImg.Setup);
        Assert.True(amiImg.Setup!.SetOptimalDefault(amiImg.Setup.AllQuestions[1], 1, out _));
        var amiBuild = amiImg.Rebuild(new FirmwarePatchPlan());
        Assert.True(amiBuild.Success, amiBuild.Error);
        var amiReload = (AmiLegacyImage)amiEngine.Load(amiBuild.OutputBytes, "ami_lh5_mod.rom", new ContainerInfo { PayloadLength = amiBuild.OutputBytes.Length }, codecs);
        Assert.Equal(1L, amiReload.Setup!.AllQuestions[1].OptimalDefault);

        // 2. Award 6.00PG with -lh5- compressed original.tmp / EPA / awardext.rom
        byte[] awdLh5 = BuildSyntheticAward600Rom(codecs, useCompression: true);
        var awdEngine = new AwardEngine();
        var awdImg = (AwardImage)awdEngine.Load(awdLh5, "awd_lh5.bin", new ContainerInfo { PayloadLength = awdLh5.Length }, codecs);
        Assert.NotNull(awdImg.Setup);
        Assert.True(awdImg.Setup!.SetOptimalDefault(awdImg.Setup.AllQuestions[1], 1, out _));
        var awdBuild = awdImg.Rebuild(new FirmwarePatchPlan());
        Assert.True(awdBuild.Success, awdBuild.Error);
        var awdReload = (AwardImage)awdEngine.Load(awdBuild.OutputBytes, "awd_lh5_mod.bin", new ContainerInfo { PayloadLength = awdBuild.OutputBytes.Length }, codecs);
        Assert.Equal(1L, awdReload.Setup!.AllQuestions[1].OptimalDefault);

        // 3. Phoenix 4.0 with LZINT compressed BIOSCOD0 / TEMPLAT0 / STRINGS0
        byte[] phxLzint = BuildSyntheticPhoenix40Wph(codecs, CodecId.PhoenixLzint);
        var phxEngine = new PhoenixLegacyEngine();
        var phxImg = (PhoenixLegacyImage)phxEngine.Load(phxLzint, "phx_lzint.wph", new ContainerInfo(), codecs);
        Assert.NotNull(phxImg.Setup);
        Assert.True(phxImg.Setup!.SetAccessLevel(phxImg.Setup.AllQuestions[1], SetupAccessLevel.User, out _));
        var phxBuild = phxImg.Rebuild(new FirmwarePatchPlan());
        Assert.True(phxBuild.Success, phxBuild.Error);
        var phxReload = (PhoenixLegacyImage)phxEngine.Load(phxBuild.OutputBytes, "phx_lzint_mod.wph", new ContainerInfo(), codecs);
        Assert.Equal(SetupAccessLevel.User, phxReload.Setup!.AllQuestions[1].AccessLevel);

        // 4. Phoenix 4.0 with LZSS compressed BIOSCOD0 / TEMPLAT0 / STRINGS0
        byte[] phxLzss = BuildSyntheticPhoenix40Wph(codecs, CodecId.PhoenixLzss);
        var phxLzssImg = (PhoenixLegacyImage)phxEngine.Load(phxLzss, "phx_lzss.wph", new ContainerInfo(), codecs);
        Assert.NotNull(phxLzssImg.Setup);
        Assert.True(phxLzssImg.Setup!.SetOptimalDefault(phxLzssImg.Setup.AllQuestions[1], 1, out _));
        var phxLzssBuild = phxLzssImg.Rebuild(new FirmwarePatchPlan());
        Assert.True(phxLzssBuild.Success, phxLzssBuild.Error);
        var phxLzssReload = (PhoenixLegacyImage)phxEngine.Load(phxLzssBuild.OutputBytes, "phx_lzss_mod.wph", new ContainerInfo(), codecs);
        Assert.Equal(1L, phxLzssReload.Setup!.AllQuestions[1].OptimalDefault);
    }

    // =========================================================================
    // 6. Wave 6: Real AMIBIOS8 Core 8.00, GNAL, _AMIDMI_, $BCS, 4MB Mirror,
    //    LegacyPatchExecutor, Award NCPUCODE 0xFF Wipe, & Live Real-ROM Tests
    // =========================================================================

    [Fact]
    public void AmiBios8_RealCore8Format_GnalStrings_BcsChecksum_4MbMirror_AndSpiRecipe()
    {
        var codecs = CreateCodecs();
        byte[] rom2Mb = BuildRealCore8SyntheticRom(codecs);

        // Verify 2 MB real Core 8.00 parse
        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom2Mb, "realcore8_2mb.rom", new ContainerInfo { PayloadLength = rom2Mb.Length }, codecs);

        Assert.True(img.IsRealCore8, "Expected real AMIBIOSC0800 Core 8.00 mode.");
        Assert.False(img.IsMirrored4Mb);
        Assert.Equal(6, img.Modules.Count); // 0x15, 0x11, 0x1B, 0x20, 0x21, 0x06 (+ 0x3C? let's verify exact count = 6: 0x15,0x3C,0x11,0x1B,0x21,0x06)
        Assert.True(img.Modules.All(m => m.Checksum32Valid), "All real Core 8.00 modules must pass 32-bit dword checksum.");
        Assert.True(img.BcsOffset >= 0, "$BCS checksum marker must be detected.");

        // Verify GIF89a logo scan
        var logoEngine = new AmiLegacyImageSlotEngine();
        var logos = logoEngine.Scan(img);
        Assert.Equal(1, logos.Count);
        Assert.Equal(ImageFormatKind.Gif, logos[0].Format);
        Assert.Equal(640, logos[0].Width);
        Assert.Equal(480, logos[0].Height);

        // Verify Intel microcode in uncompressed 0x11
        var uc = new AmiLegacyMicrocodeEngine().Scan(img);
        Assert.Equal(1, uc.Count);
        Assert.Equal(0x0001067Au, uc[0].PrimaryCpuId);

        // Verify GNAL language strings & in-place rename + LH5 re-encode
        Assert.NotNull(img.Setup);
        var setup = (AmiLegacySetupModel)img.Setup!;
        Assert.True(setup.StringCount >= 4, $"Expected >=4 GNAL strings, got {setup.StringCount}");
        Assert.True(setup.RenameString(1, "Custom Bios Menu", out _));

        // Apply LegacySpiChipPatchRecipe (patches W25X16 -> W25Q32BV in BOTH Module 1B & BootBlock + recalcs $BCS!)
        var spiRecipe = new LegacySpiChipPatchRecipe();
        var spiPreview = spiRecipe.Preview(img);
        Assert.True(spiPreview.IsApplicable, spiPreview.Summary);
        var spiPlan = spiRecipe.BuildPlan(img);
        Assert.True(spiPlan.Success, spiPlan.Error);

        var build2Mb = img.Rebuild(spiPlan.Plan);
        Assert.True(build2Mb.Success, build2Mb.Error);
        Assert.True(build2Mb.Verification.Passed);
        Assert.True(Checksums.VerifySum32LE(build2Mb.OutputBytes.AsSpan(build2Mb.OutputBytes.Length - 0x10000, 0x10000)),
            "$BCS 64 KB BootBlock bank must dword-sum to 0 after SPI driver patch.");

        // Mirror 2 MB -> 4 MB and verify round-trip detection, parse, and mirrored rebuild
        byte[] rom4Mb = AmiLegacyEngine.BuildMirrored4MbRom(build2Mb.OutputBytes);
        Assert.Equal(0x400000, rom4Mb.Length);
        Assert.True(AmiLegacyEngine.IsMirrored4MbAmiRom(rom4Mb));

        var img4Mb = (AmiLegacyImage)engine.Load(rom4Mb, "realcore8_4mb.rom", new ContainerInfo { PayloadLength = rom4Mb.Length }, codecs);
        Assert.True(img4Mb.IsMirrored4Mb);
        Assert.True(img4Mb.IsRealCore8);
        Assert.Equal(6, img4Mb.Modules.Count);

        // Verify SPI recipe now reports already patched (not applicable)
        Assert.False(spiRecipe.Preview(img4Mb).IsApplicable);

        // Re-patch Module 0x15 via UniversalPatchEngine (MOD:0x15 P:...) and verify both 2 MB halves mirror identically
        var rules = UniversalPatchEngine.ParsePatchesText("MOD:0x15 P:6681C80002:6681C80000\n", out var parseErrs);
        Assert.Equal(0, parseErrs.Count);
        var (patchPlan, patchSummary) = img4Mb.ApplyPatchRules(rules);
        Assert.Equal(1, patchSummary.TotalHits);
        var build4Mb = img4Mb.Rebuild(patchPlan);
        Assert.True(build4Mb.Success, build4Mb.Error);
        Assert.Equal(0x400000, build4Mb.OutputBytes.Length);
        Assert.SequenceEqual<byte>(build4Mb.OutputBytes.AsSpan(0, 0x200000), build4Mb.OutputBytes.AsSpan(0x200000, 0x200000));
    }

    [Fact]
    public void LegacyPatchExecutor_PatternAndOffsetRules_WorkAcrossAwardAndPhoenix()
    {
        var codecs = CreateCodecs();

        // 1. Award 6.00PG: patch original.tmp (MOD:0x5000) with nibble-wildcard P: rule
        byte[] awdRom = BuildSyntheticAward600Rom(codecs, useCompression: true);
        var awdImg = (AwardImage)new AwardEngine().Load(awdRom, "awd_patch.bin", new ContainerInfo { PayloadLength = awdRom.Length }, codecs);
        var awdRules = UniversalPatchEngine.ParsePatchesText(
            "MOD:0x5000 P:417761726442494F53:41776172644D4F4421\n", out var err1);
        Assert.Equal(0, err1.Count);
        var (awdPlan, awdSum) = awdImg.ApplyPatchRules(awdRules);
        Assert.Equal(1, awdSum.TotalHits);
        var awdBuilt = awdImg.Rebuild(awdPlan);
        Assert.True(awdBuilt.Success, awdBuilt.Error);
        Assert.True(Checksums.VerifySum8(awdBuilt.OutputBytes));

        // 2. Phoenix 4.0: patch BIOSCOD0 (MOD:B00) conditional jump 75 18 -> EB 18 via nibble-preserving rule
        byte[] phxWph = BuildSyntheticPhoenix40Wph(codecs, CodecId.PhoenixLzint);
        var phxImg = (PhoenixLegacyImage)new PhoenixLegacyEngine().Load(phxWph, "phx_patch.wph", new ContainerInfo(), codecs);
        var phxRules = UniversalPatchEngine.ParsePatchesText(
            "MOD:B00 P:7518:EB..\n", out var err2);
        Assert.Equal(0, err2.Count);
        var (phxPlan, phxSum) = phxImg.ApplyPatchRules(phxRules);
        Assert.True(phxSum.TotalHits >= 1);
        var phxBuilt = phxImg.Rebuild(phxPlan);
        Assert.True(phxBuilt.Success, phxBuilt.Error);
        Assert.Equal(phxWph.Length, phxBuilt.OutputBytes.Length);
    }

    [Fact]
    public void Award600_NcpucodeShrink_WipesStaleMicrocodeTailWith0xFF()
    {
        var codecs = CreateCodecs();
        byte[] rom = BuildSyntheticAward600Rom(codecs, useCompression: false);
        var engine = new AwardEngine();
        var img = (AwardImage)engine.Load(rom, "awd_shrink.bin", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        var ucMod = img.Modules.First(m => m.ModuleId == 0x4001);

        // Replace 2048-byte NCPUCODE with a smaller 1024-byte dummy block -> freed tail must be 0xFF!
        byte[] smaller = new byte[1024];
        Array.Fill<byte>(smaller, 0xAA);
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = ucMod.NodeId,
            NewBytes = smaller,
            Description = "Shrink NCPUCODE.BIN to test 0xFF tail wipe",
        });

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);

        var reloaded = (AwardImage)engine.Load(built.OutputBytes, "awd_shrunk.bin", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, codecs);
        var shrunkUc = reloaded.Modules.First(m => m.ModuleId == 0x4001);
        // QC F2: the edit fits its existing LHA slot, so the chain stays where it was (in-place Tier-1) and only the
        // freed tail of the NCPUCODE footprint is erased — nothing else in the module area moves.
        Assert.Equal(ucMod.RomOffset, shrunkUc.RomOffset, "In-place Award rebuild must keep the shrunk module at its stock offset.");
        Assert.True(shrunkUc.TotalDiskFootprint < ucMod.TotalDiskFootprint);
        Assert.True(built.ZeroShiftGapMode, "A shrink that fits its slot must use the in-place path.");
        Assert.SequenceEqual<byte>(
            rom.AsSpan(0, ucMod.RomOffset),
            built.OutputBytes.AsSpan(0, ucMod.RomOffset));

        int shrunkLen = 2 + 25 + Encoding.ASCII.GetByteCount(ucMod.Filename) + 1024 + (ucMod.HasTrailing2ByteChecksum ? 2 : 0);
        int freedStart = ucMod.RomOffset + shrunkLen;
        int freedEnd = ucMod.RomOffset + ucMod.TotalDiskFootprint;
        Assert.True(freedStart < freedEnd, "Expected the shrunk module to free bytes inside its old footprint.");
        for (int i = freedStart; i < freedEnd; i++)
            Assert.Equal((byte)0xFF, built.OutputBytes[i]); // stale microcode tail erased

        // Everything after the shrunk module up to the checksum slot before the BootBlock stays erased (0xFF)
        var lastModEnd = reloaded.Modules.Max(m => m.RomOffset + m.TotalDiskFootprint);
        for (int i = lastModEnd; i < reloaded.BootBlockOffset - 1; i++)
            Assert.Equal((byte)0xFF, built.OutputBytes[i]);
    }

    [Fact]
    public void RealHardware_AllFiveAmiBios8ExampleRoms_ParseAndRebuildCleanly()
    {
        string examplesDir = RealFixtures.LegacyRoot;
        if (!Directory.Exists(examplesDir))
            return; // Gracefully no-op on machines without local hardware ROM fixtures

        var codecs = CreateCodecs();
        var engine = new AmiLegacyEngine();

        var fixtures = new List<(string Name, byte[] Bytes, int MinModules, bool ExpectMirrored4Mb)>();

        void TryAddFile(string relPath, int minMods, bool mirrored4Mb = false)
        {
            string full = Path.Combine(examplesDir, relPath);
            if (File.Exists(full))
                fixtures.Add((relPath, File.ReadAllBytes(full), minMods, mirrored4Mb));
        }

        void TryAddZipRom(string zipName, int minMods)
        {
            string full = Path.Combine(examplesDir, zipName);
            if (!File.Exists(full)) return;
            using var zip = ZipFile.OpenRead(full);
            var romEntry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".rom", StringComparison.OrdinalIgnoreCase));
            if (romEntry == null) return;
            using var s = romEntry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            fixtures.Add((romEntry.Name, ms.ToArray(), minMods, false));
        }

        TryAddFile("P5E3PRO_Premium0803_16Mbit_2MB.ROM", 29);
        TryAddFile("P5E3PRO_Premium0803_W25Q32BV_4MB.ROM", 29, mirrored4Mb: true);
        TryAddFile("RAMPAGEIII-BLACK-EDITION-ASUS-0602-uclk-trfc.ROM", 35);
        TryAddZipRom("rampageii-asus-extreme-2101-cfg-unlocked-uclk-trfc.zip", 31);
        TryAddZipRom("rampageiii-extreme-asus-1502-uclk-trfc-v2.zip", 34);

        Assert.True(fixtures.Count >= 3, $"Expected real AMIBIOS8 fixtures in {examplesDir}, found {fixtures.Count}.");

        var ucEngine = new AmiLegacyMicrocodeEngine();
        var logoEngine = new AmiLegacyImageSlotEngine();

        foreach (var (name, bytes, minMods, expect4Mb) in fixtures)
        {
            int conf = engine.ProbeConfidence(bytes, new ContainerInfo { PayloadLength = bytes.Length }, out var fam);
            Assert.Equal(FirmwareFamily.LegacyAmiBios8, fam);
            Assert.True(conf >= 90, $"{name}: low probe confidence {conf}");

            var img = (AmiLegacyImage)engine.Load(bytes, name, new ContainerInfo { PayloadLength = bytes.Length }, codecs);
            Assert.True(img.IsRealCore8, $"{name}: did not parse in real Core 8.00 mode");
            Assert.Equal(expect4Mb, img.IsMirrored4Mb);
            Assert.True(img.Modules.Count >= minMods, $"{name}: expected >= {minMods} modules, got {img.Modules.Count}");
            Assert.True(img.Modules.All(m => m.Checksum32Valid), $"{name}: some module failed Checksum32");

            // Verify Module 0x11 Intel microcodes & 0x20 PCI OpROMs & 0x21 GNAL Setup strings & 0x06 _AMIDMI_
            var ucs = ucEngine.Scan(img);
            Assert.True(ucs.Count > 0, $"{name}: expected >0 Intel microcodes in Module 0x11");

            var oproms = img.Modules.Where(m => m.ModuleId == 0x20).ToList();
            Assert.True(oproms.Count >= 3, $"{name}: expected >=3 PCI Option ROM modules (0x20)");
            byte[]? firstOprom = img.ReadModulePayload(oproms[0], decompressed: true);
            Assert.NotNull(firstOprom);
            Assert.Equal((byte)0x55, firstOprom![0]);
            Assert.Equal((byte)0xAA, firstOprom[1]);

            var mod06 = img.Modules.FirstOrDefault(m => m.ModuleId == 0x06);
            Assert.NotNull(mod06);
            byte[]? dmi = img.ReadModulePayload(mod06!, decompressed: true);
            Assert.NotNull(dmi);
            Assert.True(LegacyBinaryHelpers.IndexOfAscii(dmi!, "_AMIDMI_") >= 0, $"{name}: _AMIDMI_ not found in Module 0x06");

            Assert.NotNull(img.Setup);
            Assert.True(((AmiLegacySetupModel)img.Setup!).StringCount >= 50, $"{name}: expected GNAL strings in Module 0x21");

            // Check logos on P5E3PRO & Rampage III BE
            if (name.Contains("P5E3PRO", StringComparison.OrdinalIgnoreCase) || name.Contains("BLACK-EDITION", StringComparison.OrdinalIgnoreCase))
            {
                var logos = logoEngine.Scan(img);
                Assert.True(logos.Count >= 1, $"{name}: expected >=1 GIF logo slot");
            }

            // Tier-0 no-edit byte-exact rebuild
            var noOp = img.Rebuild(new FirmwarePatchPlan());
            Assert.True(noOp.Success, $"{name}: no-edit rebuild failed: {noOp.Error}");
            Assert.SequenceEqual<byte>(bytes, noOp.OutputBytes);

            // Real edited LH5 rebuild (modify 1 byte in decompressed Module 0x06 DMI padding or Module 0x21 GNAL string)
            var mod21 = img.Modules.First(m => m.ModuleId == 0x21 && (m.SubId & 0xFFFF) == 0x5553);
            byte[]? orig21 = img.ReadModulePayload(mod21, decompressed: true);
            Assert.NotNull(orig21);
            var mod21Copy = (byte[])orig21!.Clone();
            // Flip a safe character inside the first printable ASCII word > 10 chars in GNAL
            int strPos = LegacyBinaryHelpers.IndexOfAscii(mod21Copy, "Enabled");
            if (strPos >= 0) mod21Copy[strPos] = (byte)'e';

            var editPlan = new FirmwarePatchPlan();
            editPlan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                TargetNodeId = mod21.NodeId,
                PreviousBytes = orig21,
                NewBytes = mod21Copy,
                Description = $"Test LH5 round-trip edit on {name} Module 0x21",
            });
            var editedBuild = img.Rebuild(editPlan);
            Assert.True(editedBuild.Success, $"{name}: edited LH5 rebuild failed: {editedBuild.Error}");
            Assert.Equal(bytes.Length, editedBuild.OutputBytes.Length);
            Assert.True(editedBuild.Verification.Passed);

            // Reload rebuilt ROM and verify edit survived LH5 recompression + 32-bit checksum + 4MB mirroring!
            var reloaded = (AmiLegacyImage)engine.Load(editedBuild.OutputBytes, $"{name}.mod", new ContainerInfo { PayloadLength = editedBuild.OutputBytes.Length }, codecs);
            Assert.Equal(img.Modules.Count, reloaded.Modules.Count);
            Assert.True(reloaded.Modules.All(m => m.Checksum32Valid));
            var mod21After = reloaded.Modules.First(m => m.NodeId == mod21.NodeId);
            Assert.SequenceEqual<byte>(mod21Copy, reloaded.ReadModulePayload(mod21After, decompressed: true)!);
        }
    }

    [Fact]
    public void AllLegacyRecipes_StrictlyRejectUefiImages_EvenWithEditableSetupModel()
    {
        var recipes = LegacyEngineBootstrap.CreateDefaultRecipes();
        Assert.Equal(5, recipes.Count);

        var uefiFamilies = new[]
        {
            FirmwareFamily.UefiAmiAptio,
            FirmwareFamily.UefiInsydeH2O,
            FirmwareFamily.UefiPhoenixSct,
            FirmwareFamily.UefiGeneric,
        };

        foreach (var fam in uefiFamilies)
        {
            var fakeUefi = new FakeUefiImageWithHiddenSetup(fam);
            foreach (var recipe in recipes)
            {
                var prev = recipe.Preview(fakeUefi);
                Assert.False(prev.IsApplicable, $"Legacy recipe '{recipe.Id}' falsely reported IsApplicable=true on {fam}: {prev.Summary}");

                var plan = recipe.BuildPlan(fakeUefi);
                Assert.False(plan.Success, $"Legacy recipe '{recipe.Id}' falsely succeeded BuildPlan on {fam}: {plan.Summary}");
            }
        }
    }

    private sealed class FakeUefiImageWithHiddenSetup : IFirmwareImage
    {
        public FakeUefiImageWithHiddenSetup(FirmwareFamily family)
        {
            Family = family;
            Setup = new FakeHiddenSetupModel(family);
        }

        public string SourceName => $"fake_{Family}.rom";
        public FirmwareFamily Family { get; }
        public byte[] RawBytes { get; } = new byte[0x10000];
        public ContainerInfo Container { get; } = new();
        public FirmwareNode RootNode { get; } = new() { Id = "ROOT", Kind = FirmwareNodeKind.Root, Name = "FakeUEFI" };
        public IReadOnlyList<FlashRegion> Regions { get; } = Array.Empty<FlashRegion>();
        public IReadOnlyList<string> Warnings { get; } = Array.Empty<string>();
        public ISetupModel? Setup { get; }
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => null;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => BuildResult.Fail("Fake image");
    }

    private sealed class FakeHiddenSetupModel : ISetupModel
    {
        public FakeHiddenSetupModel(FirmwareFamily family)
        {
            Family = family;
            AllQuestions = new[]
            {
                new SetupQuestion
                {
                    Id = "Q1",
                    QuestionId = 1,
                    Name = "Hidden UEFI Option",
                    AccessLevel = SetupAccessLevel.Hidden,
                    Visibility = SetupVisibility.Suppressed,
                },
            };
        }

        public FirmwareFamily Family { get; }
        public string SourceDescription => "Fake UEFI Setup";
        public IReadOnlyList<SetupMenuEntry> MenuEntries { get; } = Array.Empty<SetupMenuEntry>();
        public IReadOnlyList<SetupForm> Forms { get; } = Array.Empty<SetupForm>();
        public IReadOnlyList<SetupQuestion> AllQuestions { get; }
        public IReadOnlyList<SetupSuppression> Suppressions { get; } = Array.Empty<SetupSuppression>();
        public IReadOnlyList<SetupEdit> PendingEdits { get; } = Array.Empty<SetupEdit>();
        public IReadOnlyList<string> Diagnostics { get; } = Array.Empty<string>();
        public bool CanEditDefaults => true;
        public bool CanToggleVisibility => true;
        public bool CanRenameStrings => true;
        public bool SupportsDualSyncDefaults => false;
        public bool SetOptimalDefault(SetupQuestion q, long v, out string m) { m = ""; return true; }
        public bool SetFailsafeDefault(SetupQuestion q, long v, out string m) { m = ""; return true; }
        public bool SetAccessLevel(SetupQuestion q, SetupAccessLevel l, out string m) { m = ""; return true; }
        public bool SetSuppressionActive(SetupSuppression s, bool a, out string m) { m = ""; return true; }
        public bool RenameString(ushort id, string t, out string m) { m = ""; return true; }
        public bool UndoLastEdit() => false;
        public string? ExportRuntimeCommand(SetupQuestion q, long v) => null;
    }

    // =========================================================================
    // Synthetic Legacy ROM Builders (Realistic Binary Fixtures)
    // =========================================================================

    private static byte[] BuildSyntheticAmiBios8Rom(CodecRegistry codecs, bool useCompression)
    {
        const int romSize = 0x80000; // 512 KB
        const int bbOff = romSize - 0x10000; // 64 KB BootBlock at 0x70000
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // 1. Build uncompressed Module 0x1B (SLAB with 2 12-byte sub-modules + AMIS setup table)
        var mod1B = new byte[4096];
        // SLAB header: 2 sub-modules, headerSize=4
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(0, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(2, 2), 4);
        // Sub-module 0: POST Core at 0x100, dest 0x000F0000, size 0x200
        BinaryPrimitives.WriteUInt32LittleEndian(mod1B.AsSpan(4, 4), 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(mod1B.AsSpan(8, 4), 0x000F0000);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(12, 2), 0x200);
        mod1B[14] = 0x00; // POST Core
        mod1B[15] = 0x01;
        // Sub-module 1: Setup Control Data at 0x400, dest 0x000E0000, size 0x400
        BinaryPrimitives.WriteUInt32LittleEndian(mod1B.AsSpan(16, 4), 0x400);
        BinaryPrimitives.WriteUInt32LittleEndian(mod1B.AsSpan(20, 4), 0x000E0000);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(24, 2), 0x400);
        mod1B[26] = 0x02; // Setup Control Data
        mod1B[27] = 0x01;

        // AMIS Setup Table inside 1B at 0x400: 2 forms, 2 items
        int s = 0x400;
        Encoding.ASCII.GetBytes("AMIS").CopyTo(mod1B.AsSpan(s));
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(s + 4, 2), 2); // formCount
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(s + 6, 2), 2); // itemCount
        int c = s + 8;
        // Form 1: Main (visible)
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 2, 2), 1);
        mod1B[c + 4] = 0x01;
        c += 8;
        // Form 2: Advanced (visible)
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 2, 2), 2);
        mod1B[c + 4] = 0x01;
        c += 8;
        // Item 1: Quick Boot (visible, User, Optimal=1, Failsafe=0)
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 0, 2), 0x0010);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 4, 2), 3); // "Quick Boot"
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 6, 2), 0);
        mod1B[c + 8] = 1; // OneOf
        mod1B[c + 9] = 0x03; // Show=1 | User(1)<<1
        mod1B[c + 10] = 0x20;
        mod1B[c + 11] = 0x01;
        mod1B[c + 12] = 1; // Optimal
        mod1B[c + 13] = 0; // Failsafe
        mod1B[c + 14] = 0; // Min
        mod1B[c + 15] = 1; // Max
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 16, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 18, 2), 5); // Disabled/Enabled
        c += 24;
        // Item 2: Intel VT-x (HIDDEN! Show=0, Access=Hidden)
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 0, 2), 0x0011);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 2, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 4, 2), 4); // "Intel VT-x"
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 6, 2), 0);
        mod1B[c + 8] = 1;
        mod1B[c + 9] = 0x08; // Show=0 | Hidden(4)<<1
        mod1B[c + 10] = 0x21;
        mod1B[c + 11] = 0x01;
        mod1B[c + 12] = 0;
        mod1B[c + 13] = 0;
        mod1B[c + 14] = 0;
        mod1B[c + 15] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 16, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(c + 18, 2), 5);

        // 2. Build Module 0x21 (AMIL string table)
        byte[] mod21 = BuildStringTable("AMIL", new[] { "Main", "Advanced", "Quick Boot", "Intel VT-x", "Disabled", "Enabled" }, slotPad: 4);

        // 3. Build Module 0x06 (DMI Data)
        var mod06 = new byte[128];
        Encoding.ASCII.GetBytes("AMI-OEM-BOARD-REV1\0\0\0\0\0\0\0\0\0\0").CopyTo(mod06, 0);

        // 4. Build Module 0x11 (Intel Microcode bank: Core 2 E0 0x1067A rev 0x0A07)
        byte[] mod11 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000A07u, 0x04092008u, 0x11u);

        // 5. Build Module 0x20 (PCI Option ROM 512B)
        var mod20 = new byte[512];
        mod20[0] = 0x55; mod20[1] = 0xAA; mod20[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(mod20.AsSpan(0x18, 2), 0x40);
        Encoding.ASCII.GetBytes("PCIR").CopyTo(mod20.AsSpan(0x40));
        BinaryPrimitives.WriteUInt16LittleEndian(mod20.AsSpan(0x44, 2), 0x8086);
        BinaryPrimitives.WriteUInt16LittleEndian(mod20.AsSpan(0x46, 2), 0x2822);
        Checksums.FixSum8InPlace(mod20, 511);

        // Pack modules sequentially at start of ROM with 20-byte AMI8 headers
        var rawMods = new (byte Id, byte[] Data, bool Compress)[]
        {
            (0x1B, mod1B, useCompression),
            (0x21, mod21, useCompression),
            (0x06, mod06, false),
            (0x11, mod11, false),
            (0x20, mod20, useCompression),
        };

        var encodedMods = new List<(byte Id, byte[] Comp, int OrigLen, bool Uncomp)>();
        foreach (var m in rawMods)
        {
            if (m.Compress)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(codecs, CodecId.Lh5, m.Data);
                Assert.True(enc.Success, enc.Error);
                encodedMods.Add((m.Id, enc.Data, m.Data.Length, false));
            }
            else
            {
                encodedMods.Add((m.Id, m.Data, m.Data.Length, true));
            }
        }

        int cursor = 0x0000;
        var offsets = new int[encodedMods.Count];
        for (int i = 0; i < encodedMods.Count; i++)
        {
            offsets[i] = cursor;
            cursor = BinaryCursor.AlignUp(cursor + 20 + encodedMods[i].Comp.Length, 16);
        }

        for (int i = 0; i < encodedMods.Count; i++)
        {
            int off = offsets[i];
            uint nextPhys = i + 1 < encodedMods.Count
                ? LegacyBinaryHelpers.RomOffsetToPhysical(offsets[i + 1], romSize)
                : 0xFFFFFFFFu;
            var em = encodedMods[i];

            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x00, 4), nextPhys);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x04, 4), 0x000E0000u);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x08, 4), (uint)em.OrigLen);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0C, 4), (uint)em.Comp.Length);
            rom[off + 0x10] = em.Id;
            rom[off + 0x11] = em.Uncomp ? (byte)0x80 : (byte)0x00;
            rom[off + 0x12] = 0x00;
            rom[off + 0x13] = 0x00;
            em.Comp.CopyTo(rom.AsSpan(off + 20));
            Checksums.FixSum8InPlace(rom.AsSpan(off, 20 + em.Comp.Length), 0x12);
        }

        // Fixed $ROMHOLE at 0x60000 (4 KB)
        int holeOff = 0x60000;
        Encoding.ASCII.GetBytes("$ROMHOLE").CopyTo(rom.AsSpan(holeOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(holeOff + 8, 4), 0x1000u);
        Encoding.ASCII.GetBytes("NVRAM_OEM_FIXED_DATA").CopyTo(rom.AsSpan(holeOff + 16));

        // BootBlock at 0x70000: AMIBIOSC0800 header + AMIBOOT.ROM + x86 Reset Vector
        int amiHdrOff = bbOff + 0xF400;
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(rom.AsSpan(amiHdrOff));
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(amiHdrOff + 12, 2), 0x0014);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(amiHdrOff + 14, 2), 0x0000);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(amiHdrOff + 16, 4), LegacyBinaryHelpers.RomOffsetToPhysical(offsets[0], romSize));
        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(rom.AsSpan(bbOff + 0xF500));

        // Reset Vector at last 16 bytes (JMP FAR F000:E05B)
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;

        // Balance Main Area & Global 8-bit zero-sum using last padding byte before BootBlock
        Checksums.FixSum8InPlace(rom.AsSpan(0, bbOff), bbOff - 1);
        return rom;
    }

    private static byte[] BuildSyntheticAward600Rom(CodecRegistry codecs, bool useCompression)
    {
        const int romSize = 0x80000; // 512 KB
        const int bbOff = romSize - 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // 1. System BIOS `original.tmp` (0x5000, 16 KB synthetic)
        var origTmp = new byte[0x4000];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG, An Energy Star Ally\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0").CopyTo(origTmp, 0x100);

        byte[] enCode = BuildStringTable("_ENC", new[]
        {
            "CPU Hyper-Threading",
            "DRAM Command Rate",
            "Disabled",
            "Enabled",
            "1T",
            "2T",
        }, slotPad: 4);
        enCode.CopyTo(origTmp, 0x400);

        // Embedded _ITEM.BIN at 0x800 (30-byte records, 2 items)
        int itm = 0x800;
        Encoding.ASCII.GetBytes("_ITM").CopyTo(origTmp.AsSpan(itm));
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(itm + 4, 2), 30); // recordSize
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(itm + 6, 2), 2);  // itemCount
        int r0 = itm + 8;
        // Item 0: Normal visible item (CPU Hyper-Threading)
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r0 + 0x00, 2), 0x0000); // Normal
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r0 + 0x02, 2), 1);      // Label
        origTmp[r0 + 0x06] = 1;    // Advanced BIOS Features
        origTmp[r0 + 0x09] = 2;    // Enum
        origTmp[r0 + 0x0A] = 0x41; // CMOS 0x41
        origTmp[r0 + 0x0B] = 0x01; // Mask 0x01
        origTmp[r0 + 0x0C] = 0;    // Shift 0
        origTmp[r0 + 0x0D] = 0;    // Failsafe
        origTmp[r0 + 0x0E] = 1;    // Optimal
        origTmp[r0 + 0x0F] = 0;    // Min
        origTmp[r0 + 0x10] = 1;    // Max
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r0 + 0x11, 2), 3);      // Disabled/Enabled

        int r1 = r0 + 30;
        // Item 1: HIDDEN item (DRAM Command Rate, CMOS 0x42 mask 0x30 shift 4)
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r1 + 0x00, 2), 0x0001); // Hidden/Disabled
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r1 + 0x02, 2), 2);      // Label
        origTmp[r1 + 0x06] = 2;    // Advanced Chipset Features
        origTmp[r1 + 0x09] = 2;
        origTmp[r1 + 0x0A] = 0x42;
        origTmp[r1 + 0x0B] = 0x30;
        origTmp[r1 + 0x0C] = 4;
        origTmp[r1 + 0x0D] = 0;
        origTmp[r1 + 0x0E] = 0;
        origTmp[r1 + 0x0F] = 0;
        origTmp[r1 + 0x10] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(origTmp.AsSpan(r1 + 0x11, 2), 5); // 1T / 2T

        // Internal 8-bit zero-sum on original.tmp
        Checksums.FixSum8InPlace(origTmp, origTmp.Length - 1);

        // 2. EPA AWBM Logo (0x4000)
        byte[] epaAwbm = BuildSyntheticAwbm(136, 84, fillByte: 0x33);

        // 3. NCPUCODE.BIN (0x4001)
        byte[] ncpucode = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x00000F41u, 0x00000012u, 0x08152005u, 0x1Du);

        // 4. awardext.rom (0x4080)
        var awardext = new byte[1024];
        Encoding.ASCII.GetBytes("AWARDEXT_CODE_BLOCK").CopyTo(awardext, 0);

        // Serialize LHA chain into start of ROM
        var entries = new (string Name, ushort Id, byte[] Data, bool Compress)[]
        {
            ("original.tmp", 0x5000, origTmp, useCompression),
            ("AWARDEPA.BMP", 0x4000, epaAwbm, useCompression),
            ("NCPUCODE.BIN", 0x4001, ncpucode, false),
            ("awardext.rom", 0x4080, awardext, useCompression),
        };

        int cursor = 0;
        foreach (var e in entries)
        {
            byte[] comp = e.Data;
            if (e.Compress)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(codecs, CodecId.Lh5, e.Data);
                Assert.True(enc.Success, enc.Error);
                comp = enc.Data;
            }
            byte[] block = AwardLhaContainer.SerializeModule(e.Name, e.Id, 0x0000, e.Data, comp, isCompressedLh5: e.Compress, includeTrailing2ByteChecksum: true, levelId: 1);
            block.CopyTo(rom.AsSpan(cursor));
            cursor += block.Length;
        }

        // Award BootBlock at top of ROM
        Encoding.ASCII.GetBytes("Award BootBlock BIOS v1.0 *BBSS* Phoenix - AwardBIOS v6.00PG").CopyTo(rom.AsSpan(bbOff + 0x100));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;

        // Global 8-bit zero-sum using padding byte before BootBlock
        Checksums.FixSum8InPlace(rom, bbOff - 1);
        return rom;
    }

    private static byte[] BuildSyntheticPhoenix40Wph(CodecRegistry codecs, CodecId codec)
    {
        const int romSize = 0x80000; // 512 KB
        const int bbOff = romSize - 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // 1. BIOSCOD0: contains ThinkPad 1802 whitelist pattern (PCI 8086:4232 table + JNZ 75 xx + "1802: Unauthorized network card")
        var bioscod0 = new byte[1024];
        // PCI VEN:DEV whitelist table at +0x40
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x40, 2), 0x8086);
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x42, 2), 0x4232); // Intel 3945ABG
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x44, 2), 0x168C);
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x46, 2), 0x001C);
        // Conditional jump at +0x100 right before error message at +0x110
        bioscod0[0x100] = 0x75; // JNZ short +0x18
        bioscod0[0x101] = 0x18;
        Encoding.ASCII.GetBytes("1802: Unauthorized network card is plugged in").CopyTo(bioscod0.AsSpan(0x110));

        // 2. TEMPLAT0: 2 menus (Menu 1 Main visible, Menu 2 Advanced HIDDEN), 2 items (Item 2 AHCI HIDDEN)
        var templat0 = new byte[1024];
        Encoding.ASCII.GetBytes("PTMP").CopyTo(templat0, 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x24, 2), 2); // menuCount
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x26, 2), 2); // itemCount
        int p = 0x28;
        // Menu 1: Main (visible)
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 2, 2), 1);
        templat0[p + 4] = 0x01;
        p += 8;
        // Menu 2: Advanced (HIDDEN!)
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 2, 2), 2);
        templat0[p + 4] = 0x02;
        p += 8;
        // Item 1: Boot Order (visible)
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x00, 2), 0x0100);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x02, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x04, 2), 3);
        templat0[p + 0x08] = 1;
        templat0[p + 0x09] = 0x01; // Visible
        templat0[p + 0x0A] = 0;
        templat0[p + 0x0B] = 0;
        templat0[p + 0x0C] = 1;
        templat0[p + 0x0D] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x0E, 2), 5);
        p += 20;
        // Item 2: AHCI SATA Mode (HIDDEN inside hidden Menu 2)
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x00, 2), 0x0101);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x02, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x04, 2), 4);
        templat0[p + 0x08] = 1;
        templat0[p + 0x09] = 0x02; // Hidden
        templat0[p + 0x0A] = 0;
        templat0[p + 0x0B] = 0;
        templat0[p + 0x0C] = 1;
        templat0[p + 0x0D] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x0E, 2), 5);

        // 3. STRINGS0
        byte[] strings0 = BuildStringTable("PSTR", new[] { "Main", "Advanced", "Boot Order", "AHCI SATA Mode", "Compatibility", "AHCI" }, slotPad: 4);

        // 4. SETUP0, ACPI0, UPDATE0
        byte[] setup0 = Encoding.ASCII.GetBytes("PHOENIX_SETUP0_CODE_BLOCK_PADDING_0123456789");
        var acpi0 = new byte[256];
        Encoding.ASCII.GetBytes("DSDT").CopyTo(acpi0, 0);
        byte[] update0 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000006FBu, 0x000000BAu, 0x08202008u, 0x80u);

        var modDefs = new (char Cls, byte Inst, byte[] Data, CodecId Codec)[]
        {
            ('B', 0, bioscod0, codec),
            ('T', 0, templat0, codec),
            ('S', 0, strings0, codec),
            ('E', 0, setup0, CodecId.None),
            ('A', 0, acpi0, CodecId.None),
            ('C', 0, update0, CodecId.None),
        };

        int cursor = 0x0000;
        var modOffsets = new int[modDefs.Length];
        uint prevPhys = 0xFFFFFFFFu;

        for (int i = 0; i < modDefs.Length; i++)
        {
            var m = modDefs[i];
            byte[] comp = m.Data;
            if (m.Codec != CodecId.None)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(codecs, m.Codec, m.Data);
                Assert.True(enc.Success, enc.Error);
                comp = enc.Data;
            }

            int off = BinaryCursor.AlignUp(cursor, 16);
            modOffsets[i] = off;
            byte compByte = PhoenixLegacyCatalog.CodecToCompressionByte(m.Codec, 0x00);

            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x00, 4), prevPhys);
            rom[off + 0x04] = (byte)m.Cls;
            rom[off + 0x05] = m.Inst;
            rom[off + 0x06] = compByte;
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(off + 0x07, 2), 0x0000);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(off + 0x09, 2), 0x5000);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0B, 4), (uint)comp.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0F, 4), (uint)m.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x13, 4), 0xFFFFFFFFu);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x17, 4), 0u);
            comp.CopyTo(rom.AsSpan(off + 27));

            prevPhys = LegacyBinaryHelpers.RomOffsetToPhysical(off, romSize);
            cursor = off + 27 + comp.Length;
        }

        // Write BCP chain inside F000 BootBlock
        int bcpPos = bbOff + 0x200;
        // BCPSYS (24 bytes): tag + ver(1) + len(24) + tailModulePhysAddr(4)
        Encoding.ASCII.GetBytes("BCPSYS").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 24;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bcpPos + 8, 4), prevPhys);
        bcpPos += 24;

        // BCPVPD (80 bytes): editable DMI Key=Value strings
        Encoding.ASCII.GetBytes("BCPVPD").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 80;
        Encoding.ASCII.GetBytes("Manufacturer=LENOVO\0\0\0\0\0Product=ThinkPad T61\0\0\0\0\0\0\0\0\0\0").CopyTo(rom.AsSpan(bcpPos + 8));
        bcpPos += 80;

        // BCPNV (16 bytes)
        Encoding.ASCII.GetBytes("BCPNV\0").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 16;
        bcpPos += 16;

        // BCPSM (16 bytes)
        Encoding.ASCII.GetBytes("BCPSM\0").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 16;

        Encoding.ASCII.GetBytes("$PHOENIX PhoenixBIOS 4.0 Release 6.1").CopyTo(rom.AsSpan(bbOff + 0x400));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;

        // Balance Phoenix 16-bit LE global zero-sum checksum at even padding word before BootBlock
        Checksums.FixSum16LEInPlace(rom, bbOff - 2);

        // Append WinPhlash .WPH trailer (256 bytes)
        var trailer = new byte[256];
        Encoding.ASCII.GetBytes("$WPH_PHOENIX_FLASH_TRAILER_T61").CopyTo(trailer, 0);

        var full = new byte[rom.Length + trailer.Length];
        rom.CopyTo(full, 0);
        trailer.CopyTo(full, rom.Length);
        return full;
    }

    private static byte[] BuildStringTable(string magic4, string[] strings, int slotPad)
    {
        int headerLen = 6 + strings.Length * 2;
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(magic4));
        var lenBuf = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)strings.Length);
        ms.Write(lenBuf);

        int[] offsets = new int[strings.Length];
        int cur = headerLen;
        for (int i = 0; i < strings.Length; i++)
        {
            offsets[i] = cur;
            cur += Encoding.ASCII.GetByteCount(strings[i]) + 1 + slotPad;
        }

        foreach (int off in offsets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)off);
            ms.Write(lenBuf);
        }

        foreach (string s in strings)
        {
            ms.Write(Encoding.ASCII.GetBytes(s));
            for (int p = 0; p < 1 + slotPad; p++) ms.WriteByte(0);
        }

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticAwbm(ushort width, ushort height, byte fillByte)
    {
        var data = new byte[8 + 48 + (width * height) / 2];
        Encoding.ASCII.GetBytes("AWBM").CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), height);
        Array.Fill(data, fillByte, 8, data.Length - 8);
        return data;
    }

    private static byte[] BuildRealCore8SyntheticRom(CodecRegistry codecs)
    {
        const int romSize = 0x200000; // 2 MB
        const int bbOff = romSize - 0x10000; // Top 64 KB BootBlock at 0x1F0000
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // 1. Module 0x15 (uncompressed, Flags=0x90) with P5E3-style `or ax, 0x200` (66 81 C8 00 02)
        var mod15 = new byte[0x400];
        new byte[] { 0x66, 0x81, 0xC8, 0x00, 0x02 }.CopyTo(mod15, 0x120);

        // 2. Module 0x3C (uncompressed GIF89a 640x480 splash logo)
        var mod3C = new byte[0x200];
        Encoding.ASCII.GetBytes("GIF89a").CopyTo(mod3C, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(mod3C.AsSpan(6, 2), 640);
        BinaryPrimitives.WriteUInt16LittleEndian(mod3C.AsSpan(8, 2), 480);

        // 3. Module 0x11 (uncompressed Intel microcode)
        byte[] mod11 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000A07u, 0x04092008u, 0x11u);

        // 4. Module 0x1B (AMI-LH5 compressed) containing Winbond W25X16 SPI driver copy #1 + 1B enum item
        var mod1B = new byte[0x4000];
        // W25X16 flash base 0x200000 + REMS EF 14 + RDID EF 30
        new byte[] { 0x00, 0x00, 0x20, 0x00 }.CopyTo(mod1B, 0x1000);
        new byte[] { 0x3D, 0xEF, 0x14 }.CopyTo(mod1B, 0x1200);
        new byte[] { 0x3D, 0xEF, 0x30 }.CopyTo(mod1B, 0x1220);
        // Real 1B enum item: 01 <Token=1> <CmosMask=0x16B7> <Cfg=0x80 hidden> <Help=0,0,0> <Label0=2 Disabled> <Label1=3 Enabled>
        mod1B[0x2000] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(0x2001, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(0x2003, 2), 0x16B7);
        mod1B[0x2005] = 0x80; // Hidden
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(0x2009, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(mod1B.AsSpan(0x200B, 2), 3);

        // 5. Module 0x21 (AMI-LH5 compressed real GNAL language pack, SubId = "US" 0x00045553)
        byte[] mod21 = BuildSyntheticGnalStrings(new[]
        {
            "",
            "Memory Remap Feature",
            "Disabled",
            "Enabled",
            "Advanced Chipset",
            "Auto",
            "Manual",
            "System Configuration",
            "SATA Configuration",
            "AHCI Mode",
            "IDE Mode",
            "RAID Mode",
            "USB Configuration",
            "Legacy USB Support",
            "EHCI Hand-Off",
            "Power Management",
            "ACPI APIC Support",
            "Hardware Monitor",
        });

        // 6. Module 0x06 (AMI-LH5 compressed _AMIDMI_ SMBIOS)
        var mod06 = new byte[0x400];
        Encoding.ASCII.GetBytes("_AMIDMI_\0American Megatrends Inc.\0ASUS\0P5E3 Premium\0").CopyTo(mod06, 0);

        var modDefs = new (byte Id, byte Flags, uint SubId, byte[] Data, bool Compress)[]
        {
            (0x15, 0x90, 0x00000000u, mod15, false),
            (0x3C, 0x80, 0x00000000u, mod3C, false),
            (0x11, 0x90, 0x00000000u, mod11, false),
            (0x1B, 0x00, 0x00000000u, mod1B, true),
            (0x21, 0x00, 0x00045553u, mod21, true),
            (0x06, 0x00, 0x00000000u, mod06, true),
        };

        var encoded = new List<(byte Id, byte Flags, uint SubId, byte[] OnDiskPayload, int AllocLen)>();
        foreach (var m in modDefs)
        {
            if (m.Compress)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(codecs, CodecId.Lh5, m.Data);
                Assert.True(enc.Success, enc.Error);
                int exactLen = 8 + enc.Data.Length;
                int allocLen = BinaryCursor.AlignUp(exactLen, 4);
                var pay = new byte[allocLen];
                Array.Fill<byte>(pay, 0xFF);
                BinaryPrimitives.WriteUInt32LittleEndian(pay.AsSpan(0, 4), (uint)exactLen);
                BinaryPrimitives.WriteUInt32LittleEndian(pay.AsSpan(4, 4), (uint)m.Data.Length);
                enc.Data.CopyTo(pay, 8);
                encoded.Add((m.Id, m.Flags, m.SubId, pay, allocLen));
            }
            else
            {
                int allocLen = BinaryCursor.AlignUp(m.Data.Length, 4);
                var pay = new byte[allocLen];
                Array.Fill<byte>(pay, 0xFF);
                m.Data.CopyTo(pay, 0);
                encoded.Add((m.Id, m.Flags, m.SubId, pay, allocLen));
            }
        }

        // Write real Core 8.00 20-byte module chain starting at 0x000010
        int cursor = 0x000010;
        var offsets = new int[encoded.Count];
        for (int i = 0; i < encoded.Count; i++)
        {
            offsets[i] = cursor;
            cursor = BinaryCursor.AlignUp(cursor + 20 + encoded[i].AllocLen + 64, 16);
        }

        for (int i = 0; i < encoded.Count; i++)
        {
            int hdr = offsets[i];
            var em = encoded[i];
            uint nextLink = i + 1 < encoded.Count ? (uint)(offsets[i + 1] + 8) : 0xFFFFFFFFu;
            ushort szLo = em.AllocLen >= 0xFFFF ? (ushort)0xFFFF : (ushort)em.AllocLen;

            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hdr + 0x00, 4), (uint)em.AllocLen);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hdr + 0x04, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hdr + 0x08, 4), nextLink);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(hdr + 0x0C, 2), szLo);
            rom[hdr + 0x0E] = em.Id;
            rom[hdr + 0x0F] = em.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hdr + 0x10, 4), em.SubId);
            em.OnDiskPayload.CopyTo(rom.AsSpan(hdr + 20));

            uint sum = Checksums.Sum32LE(rom.AsSpan(hdr, 20 + em.AllocLen));
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(hdr + 0x04, 4), unchecked(0u - sum));
        }

        // Real AMIBIOSC0800 22-byte root header outside BootBlock (0x1C07EA, ptr at +0x12)
        int rootOff = 0x1C07EA;
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(rom.AsSpan(rootOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(rootOff + 0x12, 4), (uint)(offsets[0] + 8));

        // BootBlock (0x1F0000..0x1FFFFF):
        // - Include the x86 search literal "AMIBIOSC" (must NOT fool the parser!)
        Encoding.ASCII.GetBytes("AMIBIOSC").CopyTo(rom.AsSpan(bbOff + 0x036C));
        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(rom.AsSpan(bbOff + 0x0500));
        // - Winbond W25X16 SPI driver copy #2 in BootBlock
        new byte[] { 0x00, 0x00, 0x20, 0x00 }.CopyTo(rom.AsSpan(bbOff + 0x0F54));
        new byte[] { 0x3D, 0xEF, 0x14 }.CopyTo(rom.AsSpan(bbOff + 0x12AA));
        new byte[] { 0x3D, 0xEF, 0x30 }.CopyTo(rom.AsSpan(bbOff + 0x12D7));
        // - Reset Vector
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;
        // - $BCS 32-bit BootBlock checksum marker at 0x1FFF4C + dword at 0x1FFF50
        Encoding.ASCII.GetBytes("$BCS").CopyTo(rom.AsSpan(0x1FFF4C));
        Assert.True(AmiLegacyEngine.FixBootBlockBcsChecksum(rom, bbOff, 0x10000, out _));

        return rom;
    }

    private static byte[] BuildSyntheticGnalStrings(string[] strings)
    {
        int tableBase = 0x18;
        int dataStart = tableBase + strings.Length * 2;
        using var ms = new MemoryStream();
        var hdr = new byte[tableBase];
        Encoding.ASCII.GetBytes("GNALSU").CopyTo(hdr, 0);
        ms.Write(hdr);

        var offsets = new ushort[strings.Length];
        int cur = dataStart;
        for (int i = 0; i < strings.Length; i++)
        {
            if (string.IsNullOrEmpty(strings[i]))
            {
                offsets[i] = 0;
            }
            else
            {
                // Real AMIBIOS8 GNAL offsets are relative to the offset-table base (+0x18), not to the magic.
                offsets[i] = (ushort)(cur - tableBase);
                cur += Encoding.ASCII.GetByteCount(strings[i]) + 1;
            }
        }

        var w = new byte[2];
        foreach (ushort off in offsets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(w, off);
            ms.Write(w);
        }

        foreach (string s in strings)
        {
            if (string.IsNullOrEmpty(s)) continue;
            ms.Write(Encoding.ASCII.GetBytes(s));
            ms.WriteByte(0);
        }

        return ms.ToArray();
    }

    private static FirmwareNode? FindNodeById(FirmwareNode root, string id)
    {
        if (root.Id == id) return root;
        foreach (var c in root.Children)
        {
            var found = FindNodeById(c, id);
            if (found != null) return found;
        }
        return null;
    }
}
