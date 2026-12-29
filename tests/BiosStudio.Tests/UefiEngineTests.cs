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
using BiosStudio.Engines.Uefi.Images;
using BiosStudio.Engines.Uefi.Microcode;
using BiosStudio.Engines.Uefi.Recipes;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Tests;

public sealed class UefiEngineTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    [Fact]
    public void WalkAndDetect_AmiAptioCompressedLzmaAndTianoGuid()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out int lzmaSecOff, out int tianoSecOff);
        var container = FirmwareDetector.Detect(rom).Container;

        var engine = new UefiFirmwareEngine();
        int conf = engine.ProbeConfidence(rom, container, out _);
        Assert.True(conf >= 85, $"Expected UEFI confidence >= 85, got {conf}");

        var img = (UefiFirmwareImage)engine.Load(rom, "test_aptio.rom", container, Codecs);
        Assert.Equal(FirmwareFamily.UefiAmiAptio, img.Family);
        Assert.True(img.Walker.Vols.Count >= 1);
        Assert.NotNull(img.Setup);
        Assert.True(img.Setup!.Forms.Count >= 1);
        Assert.True(img.Setup.AllQuestions.Count >= 3);

        // Verify both LZMA and GUIDed Tiano sections decoded and are ReEncodable
        var locLzma = img.Walker.LocateSection(lzmaSecOff);
        Assert.NotNull(locLzma);
        Assert.Equal("AMI-LZMA", locLzma!.Value.Sec.Codec);
        Assert.True(FfRebuilder.ReEncodable(rom, locLzma.Value.Sec, Codecs));

        var locTiano = img.Walker.LocateSection(tianoSecOff);
        Assert.NotNull(locTiano);
        Assert.True(locTiano!.Value.Sec.Codec is "TIANO" or "EFI11");
        Assert.True(FfRebuilder.ReEncodable(rom, locTiano.Value.Sec, Codecs), "TianoGuid AD8012A3 must be ReEncodable");
    }

    [Fact]
    public void NoEditRebuild_ReturnsByteIdenticalVerbatimRom()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out int lzmaSecOff, out _);
        var loc = new FfWalker(rom, Codecs).LocateSection(lzmaSecOff);
        Assert.NotNull(loc);

        var rep = FfRebuilder.Rebuild(rom, lzmaSecOff, loc!.Value.Sec.Decoded!, 0, Array.Empty<SpliceEvent>(), null, Codecs);
        Assert.True(rep.SizeFieldsKept);
        Assert.SequenceEqual<byte>(rom, rep.Rom, "No-edit rebuild must be byte-identical");
    }

    [Fact]
    public void SetupEditor_BrowseUnlockRenameDualSyncAndRebuildGapMode()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var container = FirmwareDetector.Detect(rom).Container;
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "aptio_edit.rom", container, Codecs);
        var setup = img.UefiSetup;
        Assert.NotNull(setup);

        // Check SuppressIf + GrayOutIf + DisableIf all discovered
        Assert.True(setup!.Suppressions.Any(s => s.Effect == SetupVisibility.Suppressed), "Expected SuppressIf");
        Assert.True(setup.Suppressions.Any(s => s.Effect == SetupVisibility.GrayedOut), "Expected GrayOutIf");
        Assert.True(setup.Suppressions.Any(s => s.Effect == SetupVisibility.Disabled), "Expected DisableIf");
        Assert.True(setup.MenuEntries.Count >= 1, "Expected AMITSE menu entries");

        // Find CFG Lock question and verify VarStore + runtime command export
        var cfgQ = setup.AllQuestions.FirstOrDefault(q => q.Name.Contains("CFG Lock", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(cfgQ);
        Assert.NotNull(cfgQ!.VarRef);
        Assert.Equal("CpuSetup", cfgQ.VarRef!.VarStoreName);
        string? rtCmd = setup.ExportRuntimeCommand(cfgQ, 0);
        Assert.NotNull(rtCmd);
        Assert.Contains("setup_var_cv CpuSetup:0x3E", rtCmd!);
        Assert.Contains("RU.efi:", rtCmd!);

        // Unlock all suppressions (SuppressIf / GrayOutIf / DisableIf)
        foreach (var s in setup.Suppressions)
        {
            if (s.CanToggle)
                Assert.True(setup.SetSuppressionActive(s, false, out _));
        }

        // Upgrade SetupData Access/Use -> USER and set Optimal & Failsafe defaults -> 0 (Dual-Sync!)
        Assert.True(setup.SetAccessLevel(cfgQ, SetupAccessLevel.User, out _));
        Assert.True(setup.SetOptimalDefault(cfgQ, 0, out string optMsg));
        Assert.Contains("NVRAM:StdDefaults", optMsg);
        Assert.Contains("SetupData", optMsg);
        Assert.True(setup.SetFailsafeDefault(cfgQ, 0, out _));

        // Rename string (Mode A in-place)
        Assert.True(setup.RenameString(cfgQ.PromptStringId, "CFG UNLK", out _));
        Assert.Equal("CFG UNLK", cfgQ.Name.TrimEnd());

        // Rebuild full ROM cleanly!
        var plan = setup.BuildPatchPlan();
        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.SizePreserved);
        Assert.True(built.Verification.Passed);

        // Re-load rebuilt ROM and verify all edits persisted across IFR, SetupData, and StdDefaults!
        var img2 = (UefiFirmwareImage)new UefiFirmwareEngine().Load(built.OutputBytes, "rebuilt.rom", container, Codecs);
        var setup2 = img2.UefiSetup;
        Assert.NotNull(setup2);
        var cfgQ2 = setup2!.AllQuestions.FirstOrDefault(q => q.QuestionId == cfgQ.QuestionId);
        Assert.NotNull(cfgQ2);
        Assert.Equal("CFG UNLK", cfgQ2!.Name.TrimEnd());
        Assert.Equal(SetupAccessLevel.User, cfgQ2.AccessLevel);
        Assert.Equal(0L, cfgQ2.OptimalDefault);
        Assert.Equal(0L, cfgQ2.FailsafeDefault);
        // Verify NVRAM StdDefaults byte at 0x3E was synced to 0x00
        var stdDef = setup2.NvramDefaults.FirstOrDefault(n => n.Name == "StdDefaults");
        Assert.NotNull(stdDef);
        Assert.Equal((byte)0x00, stdDef!.OriginalData[0x3E]);
    }

    [Fact]
    public void FfsOperations_InsertReplaceDelete_PreservesIntegrity()
    {
        byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out int fvOff, out int firstFileOff);

        // Insert a brand-new FFSv2 driver into FV free space
        var newGuid = new Guid("11223344-5566-7788-99AA-BBCCDDEEFF00");
        byte[] payload = new byte[128];
        Array.Fill(payload, (byte)0x90);
        byte[] newFfs = FfRebuilder.BuildFfsFile(newGuid, 0x07, payload, 0x10, "CustomDxe");

        byte[] inserted = FfRebuilder.InsertFfsFile(rom, fvOff, newFfs, Codecs);
        Assert.Equal(rom.Length, inserted.Length);
        var w1 = new FfWalker(inserted, Codecs);
        w1.ScanImage();
        var found = w1.Vols[0].Files.FirstOrDefault(f => f.ParsedGuid == newGuid);
        Assert.NotNull(found);
        Assert.Equal("CustomDxe", found!.UiName);

        // Replace the first FFS file with a slightly smaller replacement (zero-shift FFS_PAD)
        byte[] repPayload = new byte[32];
        Array.Fill(repPayload, (byte)0xCC);
        byte[] repFfs = FfRebuilder.BuildFfsFile(new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"), 0x07, repPayload, 0x10, "ReplacedDxe");
        byte[] replaced = FfRebuilder.ReplaceFfsFile(inserted, firstFileOff, repFfs, Codecs);
        var w2 = new FfWalker(replaced, Codecs);
        w2.ScanImage();
        Assert.True(w2.Vols[0].Files.Any(f => f.UiName == "ReplacedDxe"));
        Assert.True(w2.Vols[0].Files.Any(f => f.ParsedGuid == newGuid), "Downstream file must survive replace");

        // Delete the newly inserted last FFS file
        byte[] deleted = FfRebuilder.DeleteFfsFile(replaced, found.Off, Codecs);
        var w3 = new FfWalker(deleted, Codecs);
        w3.ScanImage();
        Assert.False(w3.Vols[0].Files.Any(f => f.ParsedGuid == newGuid));
    }

    [Fact]
    public void IntelMicrocode_ScanPlanSwapAndFitPointerSync()
    {
        byte[] targetRom = SyntheticUefiBuilder.BuildIntelMicrocodeRom(cpuid: 0x000906EA, rev: 0x10, size: 2048);
        byte[] donorRom = SyntheticUefiBuilder.BuildIntelMicrocodeRom(cpuid: 0x000906EA, rev: 0x24, size: 2048);

        var engine = new UefiFirmwareEngine();
        var targetImg = engine.Load(targetRom, "target.rom", new ContainerInfo { PayloadLength = targetRom.Length }, Codecs);
        var donorImg = engine.Load(donorRom, "donor.rom", new ContainerInfo { PayloadLength = donorRom.Length }, Codecs);

        var mcEngine = new UefiMicrocodeEngine(Codecs);
        var targetList = mcEngine.Scan(targetImg);
        var donorList = mcEngine.Scan(donorImg);
        Assert.Equal(1, targetList.Count);
        Assert.Equal(0x10u, targetList[0].Revision);
        Assert.Equal(1, donorList.Count);
        Assert.Equal(0x24u, donorList[0].Revision);

        var plan = mcEngine.PlanSwap(targetImg, donorList);
        Assert.True(plan.EraCompatible);
        Assert.Equal(1, plan.SwapCount);

        var built = mcEngine.ApplyPlan(targetImg, plan);
        Assert.True(built.Success, built.Error);

        var rescan = mcEngine.Intel.ScanBytes(built.OutputBytes);
        Assert.Equal(1, rescan.Count);
        Assert.Equal(0x24u, rescan[0].EffectiveRev);
    }

    [Fact]
    public void IntelMicrocode_SdmV1Default2KbAndExplicitHeader_DetectedAndSwapped()
    {
        byte[] targetRom = SyntheticUefiBuilder.BuildIntelSdmV1MicrocodeRom(cpuid: 0x000A0671, rev: 0x00000028, useDefault2KZeroSizes: true);
        byte[] donorRom = SyntheticUefiBuilder.BuildIntelSdmV1MicrocodeRom(cpuid: 0x000A0671, rev: 0x00000032, useDefault2KZeroSizes: true);

        var engine = new UefiFirmwareEngine();
        var targetImg = engine.Load(targetRom, "sdm_target.rom", new ContainerInfo { PayloadLength = targetRom.Length }, Codecs);
        var donorImg = engine.Load(donorRom, "sdm_donor.rom", new ContainerInfo { PayloadLength = donorRom.Length }, Codecs);

        var mcEngine = new UefiMicrocodeEngine(Codecs);
        var tEntries = mcEngine.Scan(targetImg);
        var dEntries = mcEngine.Scan(donorImg);
        Assert.Equal(1, tEntries.Count);
        Assert.Equal(0x000A0671u, tEntries[0].PrimaryCpuId);
        Assert.Equal(0x00000028u, tEntries[0].Revision);
        Assert.Equal(2048, tEntries[0].TotalSize);

        var plan = mcEngine.PlanSwap(targetImg, dEntries);
        Assert.True(plan.EraCompatible);
        Assert.Equal(1, plan.SwapCount);

        var built = mcEngine.ApplyPlan(targetImg, plan);
        Assert.True(built.Success, built.Error);

        var rescan = mcEngine.Intel.ScanBytes(built.OutputBytes);
        Assert.Equal(1, rescan.Count);
        Assert.Equal(0x00000032u, rescan[0].EffectiveRev);
    }

    [Fact]
    public void AmdMicrocode_BhdScanPlanSwapAndFletcher32Sync()
    {
        byte[] targetRom = SyntheticUefiBuilder.BuildAmdMicrocodeRom(procRevId: 0xA212, patchId: 0x0A201205, out int bhdOff, out int bhdBytes);
        byte[] donorRom = SyntheticUefiBuilder.BuildAmdMicrocodeRom(procRevId: 0xA212, patchId: 0x0A20120E, out _, out _);

        var engine = new UefiFirmwareEngine();
        var targetImg = engine.Load(targetRom, "amd_target.rom", new ContainerInfo { PayloadLength = targetRom.Length }, Codecs);
        var donorImg = engine.Load(donorRom, "amd_donor.rom", new ContainerInfo { PayloadLength = donorRom.Length }, Codecs);

        var mcEngine = new UefiMicrocodeEngine(Codecs);
        var tEntries = mcEngine.Scan(targetImg);
        var dEntries = mcEngine.Scan(donorImg);
        Assert.Equal(1, tEntries.Count);
        Assert.Equal(CpuArch.Amd, tEntries[0].Arch);
        Assert.Equal(0x0A201205u, tEntries[0].Revision);

        var plan = mcEngine.PlanSwap(targetImg, dEntries);
        Assert.True(plan.EraCompatible);
        Assert.Equal(1, plan.SwapCount);

        var built = mcEngine.ApplyPlan(targetImg, plan);
        Assert.True(built.Success, built.Error);

        // Verify new patch ID AND valid Fletcher-32 checksum in $BHD header
        uint storedF32 = BinaryPrimitives.ReadUInt32LittleEndian(built.OutputBytes.AsSpan(bhdOff + 4, 4));
        uint expectedF32 = Checksums.Fletcher32(built.OutputBytes.AsSpan(bhdOff + 8, bhdBytes - 8));
        Assert.Equal(expectedF32, storedF32);

        var rescan = mcEngine.Amd.ScanBytes(built.OutputBytes);
        Assert.Equal(1, rescan.Count);
        Assert.Equal(0x0A20120Eu, rescan[0].Revision);
    }

    [Fact]
    public void InsydeH2O_BvdtAndSetupUtilityTabLockUnlock()
    {
        byte[] rom = SyntheticUefiBuilder.BuildInsydeH2ORom();
        var container = FirmwareDetector.Detect(rom).Container;
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "acer_insyde.fd", container, Codecs);

        Assert.Equal(FirmwareFamily.UefiInsydeH2O, img.Family);
        Assert.NotNull(img.InsydeBvdt);
        Assert.Contains("V1.24", string.Join(" ", img.InsydeBvdt!.ExtractedStrings));

        var unlockRecipe = new UnlockAllHiddenMenusRecipe();
        var preview = unlockRecipe.Preview(img);
        Assert.True(preview.IsApplicable);
        Assert.True(preview.PlannedSteps.Any(s => s.Contains("Insyde SetupUtility", StringComparison.OrdinalIgnoreCase)));

        var res = unlockRecipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);

        // Confirm tab lock conditional jump bytes were NOP'd (90 90)
        var sitesAfter = InsydeH2OAdapter.ScanSetupUtilityTabLocks(built.OutputBytes);
        Assert.Equal(0, sitesAfter.Count);
    }

    [Fact]
    public void ModRecipes_CfgLockReBarAndNvmeDxeInject()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var container = FirmwareDetector.Detect(rom).Container;
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "recipes.rom", container, Codecs);

        // 1. CFG Lock recipe
        var cfgRecipe = new CfgLockUnlockRecipe();
        var cfgPreview = cfgRecipe.Preview(img);
        Assert.True(cfgPreview.IsApplicable);
        Assert.True(cfgPreview.RuntimeCommands.Count >= 1);
        var cfgRes = cfgRecipe.BuildPlan(img);
        Assert.True(cfgRes.Success, cfgRes.Error);

        // 2. ReBAR recipe (with user-supplied ReBarDxe PE32)
        var rebarRecipe = new ReBarEnablerRecipe { ReBarDxeModuleBytes = new byte[64], ModuleIsRawPe32 = true };
        var rebarPreview = rebarRecipe.Preview(img);
        Assert.True(rebarPreview.IsApplicable);
        var rebarRes = rebarRecipe.BuildPlan(img);
        Assert.True(rebarRes.Success, rebarRes.Error);
        var rebarBuilt = img.Rebuild(rebarRes.Plan);
        Assert.True(rebarBuilt.Success, rebarBuilt.Error);

        // 3. NVMe DXE injection recipe
        byte[] fakeNvmePe32 = new byte[96];
        fakeNvmePe32[0] = (byte)'M'; fakeNvmePe32[1] = (byte)'Z';
        var nvmeRecipe = new NvmeDxeInjectRecipe { NvmExpressDxeBytes = fakeNvmePe32, ModuleIsRawPe32 = true };
        Assert.True(nvmeRecipe.Preview(img).IsApplicable);
        var nvmeRes = nvmeRecipe.BuildPlan(img);
        Assert.True(nvmeRes.Success, nvmeRes.Error);
        var nvmeBuilt = img.Rebuild(nvmeRes.Plan);
        Assert.True(nvmeBuilt.Success, nvmeBuilt.Error);

        // Reload and verify NvmExpressDxe GUID is now present (recipe reports already present)
        var imgAfterNvme = engine.Load(nvmeBuilt.OutputBytes, "nvme_mod.rom", container, Codecs);
        Assert.True(NvmeDxeInjectRecipe.HasExistingNvmeDriver(imgAfterNvme));
        Assert.False(nvmeRecipe.Preview(imgAfterNvme).IsApplicable);
    }

    [Fact]
    public void ImageSlotEngine_GalleryScanAndPinnedSwap_ZeroGdi()
    {
        byte[] rom = SyntheticUefiBuilder.BuildGalleryImageRom();
        var img = new UefiFirmwareEngine().Load(rom, "gallery.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        var imgEngine = new UefiImageSlotEngine(Codecs);
        var slots = imgEngine.Scan(img);
        Assert.True(slots.Count >= 1, $"Expected >=1 gallery slot, found {slots.Count}");
        Assert.Equal(ImageSlotModelKind.AmiGalleryRec, slots[0].Model);
        Assert.Equal(ImageFormatKind.Jpeg, slots[0].Format);

        // Build a smaller valid minimal JPEG (SOI + SOF0 + EOI) and swap without GDI+ rasterizer!
        byte[] smallJpeg = SyntheticUefiBuilder.MakeMinimalJpeg(64, 32, extraPayloadBytes: 16);
        var swap = imgEngine.PrepareSwap(slots[0], smallJpeg, rasterizer: null);
        Assert.True(swap.Success, swap.Error);
        Assert.Equal(1, swap.Operations.Count);

        var plan = new FirmwarePatchPlan();
        plan.Operations.AddRange(swap.Operations);
        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);

        // Re-scan rebuilt ROM and verify new JPEG dimensions (64x32) and BUG-07b non-zero section description
        var img2 = new UefiFirmwareEngine().Load(built.OutputBytes, "gallery_mod.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        var slots2 = imgEngine.Scan(img2);
        Assert.True(slots2.Count >= 1);
        Assert.Equal(64, slots2[0].Width);
        Assert.Equal(32, slots2[0].Height);
        Assert.Contains("sec 0x", slots2[0].Description);
    }

    [Fact]
    public void Bug03And07a_IntelMicrocode_UsesSdmPlus04RevEvenWithSubHeaderMirror_AndCompressedRomOffMinus1()
    {
        // Build an Intel SDM v1 microcode with sub-header mirror (+0x50 == 1 && +0x54 == sig) and bogus internal metadata 0x6441 at +0x44,
        // while the TRUE SDM UpdateRevision at +0x04 is 0x000000EA!
        byte[] mc1 = BuildIntelSdmMicrocodeWithMirror(cpuid: 0x000506E3, realRev: 0x000000EA, bogusPlus44: 0x00006441);
        byte[] mc2 = BuildIntelSdmMicrocodeWithMirror(cpuid: 0x000906E9, realRev: 0x000000F0, bogusPlus44: 0x000014A1);

        // Place BOTH microcodes inside a single LZMA-compressed section to test BUG-07a (RomOffset == -1 + independent dedup)
        byte[] blob = new byte[mc1.Length + mc2.Length];
        Buffer.BlockCopy(mc1, 0, blob, 0, mc1.Length);
        Buffer.BlockCopy(mc2, 0, blob, mc1.Length, mc2.Length);

        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(blob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);
        byte[] secFfs = BuildGuidedFfs(new Guid("44444444-5555-6666-7777-888888888888"), UefiGuids.LzmaGuidBytes, lzma.Data);
        byte[] rom = BuildCustomFv(0x8000, new[] { secFfs }, erasePolarityOne: true);

        var img = new UefiFirmwareEngine().Load(rom, "ucode_comp.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        var entries = new IntelMicrocodeEngine(Codecs).Scan(img);

        Assert.Equal(2, entries.Count);
        Assert.Equal(0x000000EAu, entries[0].Revision); // MUST be +0x04 (0xEA), NEVER +0x44 (0x6441)!
        Assert.Equal(0x000000F0u, entries[1].Revision); // MUST be +0x04 (0xF0), NEVER +0x44 (0x14A1)!
        Assert.Equal(-1, entries[0].RomOffset);         // Compressed-section microcode has RomOffset == -1 (BUG-07a)
        Assert.Equal(-1, entries[1].RomOffset);
        Assert.True(entries[0].ContainerSectionOffset >= 0);
        Assert.Equal(0, entries[0].BlobOffset);
        Assert.Equal(mc1.Length, entries[1].BlobOffset);
        Assert.Contains("sec 0x", entries[0].LocationDescription);
        Assert.Contains("+0x0", entries[0].LocationDescription);
        Assert.Contains($"+0x{mc1.Length:X}", entries[1].LocationDescription);
    }

    [Fact]
    public void Bug05_AmdMicrocode_SignedPs1HeaderInBl2Type66_ParsedAccurately()
    {
        byte[] rom = BuildCustomFv(0x6000, Array.Empty<byte[]>(), erasePolarityOne: true);
        int bl2Off = 0x1000;
        int ps1Off = 0x1800;
        int ps1Size = 0x400; // 0x100 $PS1 header + 0x300 MPB body

        // Write 256-byte $PS1 signature header ("$PS1" at +0x10)
        "$PS1"u8.CopyTo(rom.AsSpan(ps1Off + 0x10, 4));
        // Write real AMD MPB header at ps1Off + 0x100
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(ps1Off + 0x100, 4), 0x11202025u); // BCD date 2025-11-20
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(ps1Off + 0x104, 4), 0x0B404023u); // Zen 5 patch ID
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(ps1Off + 0x118, 2), 0xB440);      // ProcessorRevId

        // Build $BL2 directory with 1 Type 0x66 entry pointing to ps1Off
        "$BL2"u8.CopyTo(rom.AsSpan(bl2Off, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bl2Off + 8, 4), 1);
        int eo = bl2Off + 16;
        rom[eo] = 0x66;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(eo + 4, 4), (uint)ps1Size);
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(eo + 8, 8), (1UL << 62) | (uint)ps1Off);
        uint f32 = Checksums.Fletcher32(rom.AsSpan(bl2Off + 8, 16 + 24 - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bl2Off + 4, 4), f32);

        var entries = new AmdMicrocodeEngine().ScanBytes(rom);
        Assert.Equal(1, entries.Count);
        Assert.Equal("AMD-BHD-PS1-MPB", entries[0].Format);
        Assert.Equal(0x0B404023u, entries[0].Revision);
        Assert.Equal(0xB440u, entries[0].PlatformFlags);
        Assert.Equal(0xB440u, entries[0].PrimaryCpuId);
        Assert.Equal(ps1Off, entries[0].RomOffset);
        Assert.Equal(ps1Size, entries[0].TotalSize);
        Assert.Equal(ps1Size, entries[0].RawBytes.Length);
        Assert.True(entries[0].RawBytes.AsSpan(0x10, 4).SequenceEqual("$PS1"u8));
    }

    [Fact]
    public void DxeFfsInjector_SetsNxCompat_MatchesBothPolarities_AndInjectsIntoAllDxeFvs()
    {
        // Build a minimal valid PE32+ EFI image with DllCharacteristics = 0 (missing NX_COMPAT 0x0100)
        byte[] pe = BuildMinimalPe32Plus(dllCharacteristics: 0x0000);
        var drvGuid = new Guid("12340000-ABCD-4000-8000-001122334455");
        byte[] dxeFfs = DxeFfsInjector.BuildDxeFfsFromPe32(drvGuid, pe, uiName: "ReBarDxe", emptyByte: 0xFF);

        // Verify PE DllCharacteristics bit 8 (0x0100 NX_COMPAT) was automatically set inside the PE32 section!
        int peStart = 24 + 4; // 24B FFS hdr + 4B PE32 sec hdr
        int peOff = BinaryPrimitives.ReadInt32LittleEndian(dxeFfs.AsSpan(peStart + 0x3C, 4));
        ushort patchedDllChars = BinaryPrimitives.ReadUInt16LittleEndian(dxeFfs.AsSpan(peStart + peOff + 24 + 0x46, 2));
        Assert.True((patchedDllChars & DxeFfsInjector.ImageDllCharacteristicsNxCompat) != 0, "Expected IMAGE_DLLCHARACTERISTICS_NX_COMPAT set");

        // Build dual-FV ROM: FV1 has 0xFF polarity + PciBus, FV2 has 0x00 polarity (X99-CH8 trap!) + CSMCORE
        byte[] pciBusFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiPciBusDxeGuid, 0x07, new byte[32], 0x10, "PciBus", emptyByte: 0xFF);
        byte[] csmCoreFfs = FfRebuilder.BuildFfsFile(UefiGuids.CsmCoreGuid, 0x07, new byte[32], 0x10, "CSMCORE", emptyByte: 0x00);
        byte[] fv1 = BuildCustomFv(0x4000, new[] { pciBusFfs }, erasePolarityOne: true);
        byte[] fv2 = BuildCustomFv(0x4000, new[] { csmCoreFfs }, erasePolarityOne: false);
        byte[] dualRom = new byte[fv1.Length + fv2.Length];
        Buffer.BlockCopy(fv1, 0, dualRom, 0, fv1.Length);
        Buffer.BlockCopy(fv2, 0, dualRom, fv1.Length, fv2.Length);

        var summary = DxeFfsInjector.GetFvFreeSpaceSummary(dualRom, codecs: Codecs);
        Assert.Equal(2, summary.Count);
        Assert.True(summary[0].IsDxeCandidate && summary[0].EmptyByte == 0xFF && summary[0].ExpectedStateByte == 0xF8);
        Assert.True(summary[1].IsDxeCandidate && summary[1].EmptyByte == 0x00 && summary[1].ExpectedStateByte == 0x07);

        // Inject into BOTH DXE FVs simultaneously!
        var inj = DxeFfsInjector.InsertIntoAllDxeFvs(dualRom, dxeFfs, Codecs);
        Assert.True(inj.Success, inj.Error);
        Assert.Equal(2, inj.InjectedTargets.Count);

        // Re-walk and verify BOTH FVs received the driver with matching polarity State bytes (0xF8 and 0x07)!
        var w = new FfWalker(inj.OutputBytes, Codecs);
        w.ScanImage();
        Assert.Equal(2, w.Vols.Count);
        var f1 = w.Vols[0].Files.FirstOrDefault(f => f.ParsedGuid == drvGuid);
        var f2 = w.Vols[1].Files.FirstOrDefault(f => f.ParsedGuid == drvGuid);
        Assert.NotNull(f1);
        Assert.NotNull(f2);
        Assert.Equal((byte)0xF8, f1!.State);
        Assert.Equal((byte)0x07, f2!.State);

        // Also test RAW code-cave FFS builder on 0x00-polarity FV
        var caveGuid = new Guid("CAFEBABE-1111-2222-3333-444455556666");
        byte[] caveFfs = DxeFfsInjector.BuildRawCodeCaveFfs(caveGuid, Encoding.ASCII.GetBytes("message.txt code cave payload"), emptyByte: 0x00);
        byte[] romWithCave = FfRebuilder.InsertFfsFile(inj.OutputBytes, fv1.Length, caveFfs, Codecs);
        var wCave = new FfWalker(romWithCave, Codecs);
        wCave.ScanImage();
        var caveFound = wCave.Vols[1].Files.FirstOrDefault(f => f.ParsedGuid == caveGuid);
        Assert.NotNull(caveFound);
        Assert.Equal((byte)0x01, caveFound!.FileType);
        Assert.Equal((byte)0x07, caveFound.State);
    }

    [Fact]
    public void UefiPatchExecutor_NibbleWildcardPreserve_DuplicateCopies_AndPadFileInvarianceGuard()
    {
        var ocmrGuid = new Guid("AABBCCDD-1122-3344-5566-778899AABBCC");
        byte[] peCopy1 = { 0x4D, 0x5A, 0x90, 0x90, 0x0A, 0x82, 0x46, 0xA3, 0x09, 0x07, 0xCC, 0xCC };
        byte[] peCopy2 = { 0x4D, 0x5A, 0x90, 0x90, 0x0A, 0x82, 0x46, 0xB5, 0x09, 0x07, 0xDD, 0xDD };

        byte[] ffsCopy1 = FfRebuilder.BuildFfsFile(ocmrGuid, 0x06, peCopy1, 0x10, "OCMR_PEI", useDataChecksum: true);
        byte[] ffsCopy2 = FfRebuilder.BuildFfsFile(ocmrGuid, 0x06, peCopy2, 0x10, "OCMR_PEI", useDataChecksum: true);

        // Create an explicit FFS_PAD (0xF0) file between copies to test FFS_PAD pad-file invariance!
        byte[] padFfs = new byte[48];
        Array.Fill(padFfs, (byte)0xFF);
        Array.Clear(padFfs, 0, 16);
        padFfs[18] = 0xF0;
        padFfs[19] = 0x00;
        padFfs[20] = 48; padFfs[21] = 0; padFfs[22] = 0;
        padFfs[23] = 0xF8;
        FfRebuilder.FileIcFix(padFfs, 24, rule: 2);
        padFfs[17] = 0xAA;

        // Place Copy1 + Pad in outer FV1, and Copy2 inside compressed inner FV in FV1
        byte[] innerFv = BuildCustomFv(0x2000, new[] { ffsCopy2 }, erasePolarityOne: true);
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)(innerBlob.Length & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17;
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);
        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(innerBlob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);
        byte[] compFfs = BuildGuidedFfs(new Guid("99887766-5544-3322-1100-AABBCCDDEEFF"), UefiGuids.LzmaGuidBytes, lzma.Data);

        byte[] rom = BuildCustomFv(0x8000, new[] { ffsCopy1, padFfs, compFfs }, erasePolarityOne: true);
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "dup_patch.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        // Nibble wildcard find + nibble preserve replace:
        // Find `0A8246..0907`, replace with `0A8247.F0907` (preserves high nibble A/B of byte +3 while setting low nibble to F!)
        string patchText = $"{ocmrGuid.ToString().ToUpperInvariant()} 10 P:0A8246..0907:0A8247.F0907";
        var res = UefiPatchExecutor.ApplyPatchesText(img, patchText, dryRun: false);

        Assert.True(res.Success, res.Error);
        Assert.Equal("[2/1/0]", res.CompactStats);
        Assert.Equal(2, res.MatchedInstances.Count);
        Assert.True(res.DuplicateModuleReports.Count == 1, "Must report duplicate OCMR_PEI copies");
        Assert.Contains("2 instances", res.DuplicateModuleReports[0]);
        Assert.True(res.PadFilesVerified, "Pad file invariance guard must pass");
        Assert.Equal(1, res.PadFileCountChecked);
        Assert.NotNull(res.Build);
        Assert.True(res.Build!.Success);

        // Verify BOTH copies were patched with nibble preservation (0xA3 -> 0xAF, 0xB5 -> 0xBF)!
        var imgAfter = (UefiFirmwareImage)new UefiFirmwareEngine().Load(res.Build.OutputBytes, "dup_after.rom", new ContainerInfo { PayloadLength = res.Build.OutputBytes.Length }, Codecs);
        var verifyDry = UefiPatchExecutor.ApplyPatchesText(imgAfter, $"{ocmrGuid.ToString().ToUpperInvariant()} 10 P:0A8247AF0907:0A8247AF0907", dryRun: true);
        var verifyDry2 = UefiPatchExecutor.ApplyPatchesText(imgAfter, $"{ocmrGuid.ToString().ToUpperInvariant()} 10 P:0A8247BF0907:0A8247BF0907", dryRun: true);
        Assert.Equal(1, verifyDry.Summary.TotalHits);
        Assert.Equal(1, verifyDry2.Summary.TotalHits);
    }

    [Fact]
    public void AmitseBlockedList_DeadSubtitleRefInjection_AndFlashLockDetector()
    {
        // 1. Test AMITSE Blocked vs VisibleAll top-level list parsing & unblocking
        byte[] tse = new byte[256];
        byte[] fsg = AmitseMenuEditor.AmiSetupFormSetGuidBytes;
        // Cluster 0 (Visible/All): 3 entries (Main=0x2710, Advanced=0x2711, Boot=0x2712)
        ushort[] visFids = { 0x2710, 0x2711, 0x2712 };
        for (int i = 0; i < visFids.Length; i++)
        {
            int off = 0x10 + i * 20;
            Buffer.BlockCopy(fsg, 0, tse, off, 16);
            BinaryPrimitives.WriteUInt16LittleEndian(tse.AsSpan(off + 16, 2), visFids[i]);
        }
        // Cluster 1 (Blocked, >64B away): 1 hidden entry (Chipset=0x2720)
        int blkOff = 0xA0;
        Buffer.BlockCopy(fsg, 0, tse, blkOff, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(tse.AsSpan(blkOff + 16, 2), 0x2720);

        var forms = new List<SetupForm>
        {
            new() { FormId = 0x2710, Title = "Main" },
            new() { FormId = 0x2711, Title = "Advanced" },
            new() { FormId = 0x2712, Title = "Boot" },
            new() { FormId = 0x2720, Title = "Chipset" },
        };

        var lists = AmitseMenuEditor.ScanAmitseMenuLists(tse, forms);
        Assert.Equal(4, lists.Count);
        Assert.Equal(3, lists.Count(e => e.ListKind == AmitseMenuListKind.VisibleAll));
        var blocked = lists.Single(e => e.ListKind == AmitseMenuListKind.Blocked);
        Assert.Equal((ushort)0x2720, blocked.FormId);
        var unblockOp = AmitseMenuEditor.BuildUnblockMenuPatch(tse, blocked, amitseSectionOffset: -1, amitseBlobOffset: 0);
        Assert.Equal(blkOff + 16, unblockOp.Offset);
        Assert.SequenceEqual<byte>(new byte[] { 0x00, 0x00 }, unblockOp.NewBytes);

        // 2. Test Dead-Subtitle zero-shift EFI_IFR_REF (0F 0F) + EFI_IFR_GUID (5F <len>) injection
        byte[] deadSubPkg = BuildFormPkgWithSuppressedSubtitle();
        var fpkgs = HiiScan.ScanForms(deadSubPkg);
        Assert.True(fpkgs.Count == 1);
        var refPatch = AmitseMenuEditor.TryBuildDeadSubtitleRefPatch(deadSubPkg, fpkgs, targetFormId: 0x2712, promptStringId: 0x001D, helpStringId: 0x0002, questionId: 0x0002);
        Assert.NotNull(refPatch);
        Assert.Equal(refPatch!.OriginalBytes.Length, refPatch.ReplacementBytes.Length);
        Assert.Equal((byte)0x0F, refPatch.ReplacementBytes[0]);
        Assert.Equal((byte)0x0F, refPatch.ReplacementBytes[1]);
        Assert.Equal((ushort)0x2712, BinaryPrimitives.ReadUInt16LittleEndian(refPatch.ReplacementBytes.AsSpan(13, 2)));
        Assert.Equal((byte)0x5F, refPatch.ReplacementBytes[15]);
        Assert.Equal((byte)(refPatch.ByteLength - 15), refPatch.ReplacementBytes[16]);

        // 3. Test FindFlashLockQuestions() emitting setup_var_cv + AMISetupWriter
        byte[] flashRom = BuildFlashLockAndPcieRom();
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(flashRom, "locks_pcie.rom", new ContainerInfo { PayloadLength = flashRom.Length }, Codecs);
        Assert.NotNull(img.UefiSetup);
        var locks = img.UefiSetup!.FindFlashLockQuestions();
        Assert.True(locks.Count >= 2, $"Expected >=2 flash lock questions, found {locks.Count}");
        var biosLock = locks.FirstOrDefault(l => l.Question.Name.Contains("BIOS Lock", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(biosLock);
        Assert.Equal(0L, biosLock!.RecommendedValue);
        Assert.Contains("setup_var_cv", biosLock.SetupVarCommand!);
        Assert.Contains("amisetupwriter 0x", biosLock.AmiSetupWriterCommand!);

        var meReflash = locks.FirstOrDefault(l => l.Question.Name.Contains("Re-Flash", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(meReflash);
        Assert.Equal(1L, meReflash!.RecommendedValue); // Me FW Image Re-Flash should recommend Enabled (1)!

        // 4. Test PcieBifurcationAndAspmRecipe on the same ROM
        var pcieRecipe = new PcieBifurcationAndAspmRecipe();
        var pciePrev = pcieRecipe.Preview(img);
        Assert.True(pciePrev.IsApplicable);
        Assert.Contains("Bifurcation=1", pciePrev.Summary);
        Assert.True(pciePrev.RuntimeCommands.Any(c => c.Contains("uefi.mobile-gpu-4070m-fix") && c.Contains("0xbc0")));
        var pcieRes = pcieRecipe.BuildPlan(img);
        Assert.True(pcieRes.Success, pcieRes.Error);
    }

    [Fact]
    public void Wave7_GigabyteC621_MobileGpu4070mFix_GigabyteBdr_AndStrictApplicabilityGuards()
    {
        byte[] c621Rom = BuildSyntheticGigabyteC621Rom(out int bdrFlagRomOff);
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(c621Rom, "C621_AORUS_XTREME.F3", new ContainerInfo { PayloadLength = c621Rom.Length }, Codecs);

        // 1. MobileGpu4070mFixRecipe -> READY, updates ASPM/L1/ClockPM/Above4G/MMIOH/CSM, emits verified GRUB +0xbb0/+0xbc0 & modprobe shadow fix
        var fix4070 = new MobileGpu4070mFixRecipe();
        var prev4070 = fix4070.Preview(img);
        Assert.True(prev4070.IsApplicable, prev4070.Summary);
        Assert.True(prev4070.RuntimeCommands.Any(c => c.Contains("ad106m_set_bar1_64m") && c.Contains("0x00000600") && c.Contains("0x00001f00")));
        Assert.True(prev4070.RuntimeCommands.Any(c => c.Contains("/etc/modprobe.d/nvidia-graphics-drivers.conf") && c.Contains("NVreg_EnableS0ixPowerManagement=0")));

        var res4070 = fix4070.BuildPlan(img);
        Assert.True(res4070.Success, res4070.Error);
        var built4070 = img.Rebuild(res4070.Plan);
        Assert.True(built4070.Success, built4070.Error);

        var imgAfter4070 = (UefiFirmwareImage)new UefiFirmwareEngine().Load(built4070.OutputBytes, "c621_4070m.rom", new ContainerInfo { PayloadLength = built4070.OutputBytes.Length }, Codecs);
        var qAspm = imgAfter4070.UefiSetup!.AllQuestions.First(q => q.Name.Contains("Global IIO ASPM"));
        var qMmioBase = imgAfter4070.UefiSetup.AllQuestions.First(q => q.Name.Contains("MMIO High Base"));
        var qMmioGran = imgAfter4070.UefiSetup.AllQuestions.First(q => q.Name.Contains("MMIO High Granularity"));
        var qAbove4G = imgAfter4070.UefiSetup.AllQuestions.First(q => q.Name.Contains("Above 4G"));
        var qCsm = imgAfter4070.UefiSetup.AllQuestions.First(q => q.Name.Contains("CSM Support"));
        Assert.Equal(0L, qAspm.OptimalDefault);      // Disabled
        Assert.Equal(2L, qMmioBase.OptimalDefault);  // 56T
        Assert.Equal(2L, qMmioGran.OptimalDefault);  // 256G
        Assert.Equal(1L, qAbove4G.OptimalDefault);   // Enabled
        Assert.Equal(0L, qCsm.OptimalDefault);       // Disabled

        // 2. GigabyteBdrBypassRecipe -> READY, patches $BDR +0x63 from 0x01 -> 0x02, then reports N/A after reload
        var bdrRecipe = new GigabyteBdrBypassRecipe();
        var bdrPrev = bdrRecipe.Preview(img);
        Assert.True(bdrPrev.IsApplicable, bdrPrev.Summary);
        var bdrRes = bdrRecipe.BuildPlan(img);
        Assert.True(bdrRes.Success, bdrRes.Error);
        var bdrBuilt = img.Rebuild(bdrRes.Plan);
        Assert.True(bdrBuilt.Success, bdrBuilt.Error);
        Assert.Equal((byte)0x02, bdrBuilt.OutputBytes[bdrFlagRomOff]);

        var imgAfterBdr = (UefiFirmwareImage)new UefiFirmwareEngine().Load(bdrBuilt.OutputBytes, "c621_bdr.rom", new ContainerInfo { PayloadLength = bdrBuilt.OutputBytes.Length }, Codecs);
        Assert.False(bdrRecipe.Preview(imgAfterBdr).IsApplicable);

        // 3. SmmCpuidSpoofRecipe MUST return IsApplicable == false on Xeon C621 (even with PiSmmCpuDxeSmm 0x406E0/0x506E0!) AND on AMD AM5!
        var ctRecipe = new SmmCpuidSpoofRecipe();
        var ctC621 = ctRecipe.Preview(img);
        Assert.False(ctC621.IsApplicable, "SMM CPUID spoof MUST reject Xeon C621");
        Assert.False(ctRecipe.BuildPlan(img).Success);

        byte[] amdRom = SyntheticUefiBuilder.BuildAmdMicrocodeRom(0xB440, 0x0B404023, out _, out _);
        var amdImg = new UefiFirmwareEngine().Load(amdRom, "amd_am5.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        Assert.False(ctRecipe.Preview(amdImg).IsApplicable, "SMM CPUID spoof MUST reject AMD");

        // 4. PcieBifurcationAndAspmRecipe MUST NOT over-match unrelated SocketIioConfig questions like "VT-d Support"!
        var pcieMatches = PcieBifurcationAndAspmRecipe.FindMatchingQuestions(img.UefiSetup!);
        Assert.True(pcieMatches.Any(q => q.Name.Contains("IOU0 Bifurcation")));
        Assert.False(pcieMatches.Any(q => q.Name.Contains("VT-d Support")), "Must not match unrelated SocketIioConfig question");
    }

    [Fact]
    public void BootLogoDiscovery_UncompressedOemLogo_LzmaAorusLogo_PrefixedFreeform_AndEndToEndSwap()
    {
        // (a) Uncompressed outer FV 7BB28B99 OemLogo BMP (64x32)
        byte[] origBmp = ImageStructureHelpers.EncodeRawBitmapTo32BppBmp(new RawBitmap { Width = 64, Height = 32, PixelsArgb = new int[64 * 32] });
        byte[] oemBmpFfs = FfRebuilder.BuildFfsFile(UefiGuids.OemLogoFfsGuid, 0x02, origBmp, 0x19, "OemLogo");

        // (b) Gigabyte prefixed-header (16B vendor prefix) FREEFORM_SUBTYPE_GUID (0x18) JPEG boot logo
        byte[] origJpeg = SyntheticUefiBuilder.MakeMinimalJpeg(160, 90, extraPayloadBytes: 128);
        byte[] subtypePayload = new byte[16 + 16 + origJpeg.Length]; // 16B SubTypeGuid + 16B vendor prefix + JPEG
        new Guid("11112222-3333-4444-5555-666677778888").TryWriteBytes(subtypePayload.AsSpan(0, 16));
        Buffer.BlockCopy(origJpeg, 0, subtypePayload, 32, origJpeg.Length);
        byte[] prefixedFfs = FfRebuilder.BuildFfsFile(new Guid("55556666-7777-8888-9999-AAAABBBBCCCC"), 0x02, subtypePayload, 0x18, "AorusSplash");

        // (c) LZMA-compressed inner FV containing a second 7BB28B99 OemLogo JPEG (320x180)
        byte[] innerJpeg = SyntheticUefiBuilder.MakeMinimalJpeg(320, 180, extraPayloadBytes: 256);
        byte[] innerLogoFfs = FfRebuilder.BuildFfsFile(UefiGuids.OemLogoFfsGuid, 0x02, innerJpeg, 0x19, "AorusBootLogo");
        byte[] innerFv = BuildCustomFv(0x4000, new[] { innerLogoFfs }, erasePolarityOne: true);
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)(innerBlob.Length & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17;
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);
        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(innerBlob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);
        byte[] compFvFfs = BuildGuidedFfs(new Guid("66667777-8888-9999-AAAA-BBBBCCCCDDDD"), UefiGuids.LzmaGuidBytes, lzma.Data);

        byte[] rom = BuildCustomFv(0x10000, new[] { oemBmpFfs, prefixedFfs, compFvFfs }, erasePolarityOne: true);
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "gigabyte_aorus.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        var imgEngine = new UefiImageSlotEngine(Codecs);
        var slots = imgEngine.Scan(img);
        Assert.True(slots.Count >= 3, $"Expected >=3 boot logo slots, found {slots.Count}");
        Assert.True(slots.All(s => s.Description.Contains("[Boot Logo]")), "All 3 logos must be tagged [Boot Logo]");
        Assert.True(slots.Any(s => s.Format == ImageFormatKind.Bmp && s.Width == 64 && s.Height == 32 && s.OwnerSectionOffset < 0));
        Assert.True(slots.Any(s => s.Format == ImageFormatKind.Jpeg && s.Width == 160 && s.Height == 90 && s.OwnerSectionOffset < 0));
        Assert.True(slots.Any(s => s.Format == ImageFormatKind.Jpeg && s.Width == 320 && s.Height == 180 && s.OwnerSectionOffset >= 0));

        // (d) Swap BOTH an uncompressed outer-FV logo AND the LZMA-compressed inner-FV logo end-to-end!
        var outerJpegSlot = slots.First(s => s.Width == 160 && s.Height == 90);
        var innerJpegSlot = slots.First(s => s.Width == 320 && s.Height == 180);
        byte[] repl1 = SyntheticUefiBuilder.MakeMinimalJpeg(80, 40, extraPayloadBytes: 16);
        byte[] repl2 = SyntheticUefiBuilder.MakeMinimalJpeg(200, 100, extraPayloadBytes: 16);

        var sw1 = imgEngine.PrepareSwap(outerJpegSlot, repl1);
        var sw2 = imgEngine.PrepareSwap(innerJpegSlot, repl2);
        Assert.True(sw1.Success, sw1.Error);
        Assert.True(sw2.Success, sw2.Error);

        var plan = new FirmwarePatchPlan();
        plan.Operations.AddRange(sw1.Operations);
        plan.Operations.AddRange(sw2.Operations);
        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);

        var img2 = (UefiFirmwareImage)new UefiFirmwareEngine().Load(built.OutputBytes, "gigabyte_aorus_mod.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        var slots2 = imgEngine.Scan(img2);
        Assert.True(slots2.Any(s => s.Width == 80 && s.Height == 40 && s.OwnerSectionOffset < 0), "Outer FV logo swap must persist");
        Assert.True(slots2.Any(s => s.Width == 200 && s.Height == 100 && s.OwnerSectionOffset >= 0), "Compressed inner FV logo swap must persist");
    }

    [Fact]
    public void Wave8_EightParameterizedRecipes_NegativeGuards_AndPe32LargeSplashFallback()
    {
        // 1. Intel ROM with UV Protection, IA CEP, MMIOH, DVMT, hidden Memory Training, hidden PL1/BD PROCHOT, BIOS Lock, CSM, F1 Error
        byte[] intelRom = BuildWave8IntelRom();
        var intelImg = (UefiFirmwareImage)new UefiFirmwareEngine().Load(intelRom, "intel_w8.rom", new ContainerInfo { PayloadLength = intelRom.Length }, Codecs);

        // Parameterized UndervoltProtectionUnlockRecipe (test DisableCep=false vs true!)
        var uv = new UndervoltProtectionUnlockRecipe();
        Assert.True(uv.Parameters.Count == 2);
        Assert.True(uv.Preview(intelImg).IsApplicable);
        var uvRes = uv.BuildPlan(intelImg, new Dictionary<string, string> { ["Mode"] = "UnlockAndApplyDefaults", ["DisableCep"] = "false" });
        Assert.True(uvRes.Success, uvRes.Error);
        var uvBuilt = intelImg.Rebuild(uvRes.Plan);
        Assert.True(uvBuilt.Success, uvBuilt.Error);
        var afterUv = (UefiFirmwareImage)new UefiFirmwareEngine().Load(uvBuilt.OutputBytes, "uv.rom", new ContainerInfo { PayloadLength = uvBuilt.OutputBytes.Length }, Codecs);
        Assert.Equal(0L, afterUv.UefiSetup!.AllQuestions.First(q => q.Name.Contains("UnderVolt Protection")).OptimalDefault);
        Assert.Equal(1L, afterUv.UefiSetup.AllQuestions.First(q => q.Name.Contains("IA CEP")).OptimalDefault); // kept Enabled because DisableCep=false!

        // Parameterized MmioResourceConfigRecipe (override MmioHighBase=40T, MmioHighGranularity=512G!)
        var mmio = new MmioResourceConfigRecipe();
        var mmioRes = mmio.BuildPlan(intelImg, new Dictionary<string, string> { ["MmioHighBase"] = "40T", ["MmioHighGranularity"] = "512G" });
        Assert.True(mmioRes.Success, mmioRes.Error);
        var mmioBuilt = intelImg.Rebuild(mmioRes.Plan);
        Assert.True(mmioBuilt.Success, mmioBuilt.Error);
        var afterMmio = (UefiFirmwareImage)new UefiFirmwareEngine().Load(mmioBuilt.OutputBytes, "mmio.rom", new ContainerInfo { PayloadLength = mmioBuilt.OutputBytes.Length }, Codecs);
        Assert.Equal(1L, afterMmio.UefiSetup!.AllQuestions.First(q => q.Name.Contains("MMIO High Base")).OptimalDefault);        // 40T = 1
        Assert.Equal(3L, afterMmio.UefiSetup.AllQuestions.First(q => q.Name.Contains("MMIO High Granularity")).OptimalDefault); // 512G = 3

        // Parameterized IgpuDvmtApertureRecipe (override DvmtPreAlloc=128M!)
        var igpu = new IgpuDvmtApertureRecipe();
        var igpuRes = igpu.BuildPlan(intelImg, new Dictionary<string, string> { ["DvmtPreAlloc"] = "128M" });
        Assert.True(igpuRes.Success, igpuRes.Error);
        var igpuBuilt = intelImg.Rebuild(igpuRes.Plan);
        Assert.True(igpuBuilt.Success, igpuBuilt.Error);
        var afterIgpu = (UefiFirmwareImage)new UefiFirmwareEngine().Load(igpuBuilt.OutputBytes, "igpu.rom", new ContainerInfo { PayloadLength = igpuBuilt.OutputBytes.Length }, Codecs);
        Assert.Equal(4L, afterIgpu.UefiSetup!.AllQuestions.First(q => q.Name.Contains("DVMT Pre-Allocated")).OptimalDefault); // 128M = 4

        // MemoryTrainingUnlockRecipe, PowerThermalLimitsUnlockRecipe, FlashLockPrepRecipe, CsmAndBootCleanupRecipe
        Assert.True(new MemoryTrainingUnlockRecipe().Preview(intelImg).IsApplicable);
        Assert.True(new PowerThermalLimitsUnlockRecipe().Preview(intelImg, new Dictionary<string, string> { ["Mode"] = "UnlockAndDisableBdProchot" }).IsApplicable);
        Assert.True(new FlashLockPrepRecipe().Preview(intelImg).IsApplicable);
        Assert.True(new CsmAndBootCleanupRecipe().Preview(intelImg).IsApplicable);

        // STRICT NEGATIVE GUARD: AmdPboCoSocUnlockRecipe MUST reject Intel ROM!
        var amdPbo = new AmdPboCoSocUnlockRecipe();
        Assert.False(amdPbo.Preview(intelImg).IsApplicable, "AMD PBO must be rejected on Intel");

        // 2. AMD AM5 ROM with AmdCbsSetup + PBO Advanced + EFS: AMD PBO READY, Intel UV Protection REJECTED!
        byte[] amdRom = BuildWave8AmdRom();
        var amdImg = (UefiFirmwareImage)new UefiFirmwareEngine().Load(amdRom, "amd_w8.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        Assert.True(amdPbo.Preview(amdImg).IsApplicable, "AMD PBO must be applicable on AMD ROM");
        Assert.False(uv.Preview(amdImg).IsApplicable, "Intel UV Protection must be rejected on AMD ROM");

        // 3. Universal PE32 .rsrc Large Splash Logo Fallback (>= 16 KB BMP inside PE32 .rsrc section!)
        byte[] largeBmp = ImageStructureHelpers.EncodeRawBitmapTo32BppBmp(new RawBitmap { Width = 128, Height = 64, PixelsArgb = new int[128 * 64] }); // > 32 KB
        byte[] peWithRsrc = BuildPe32WithRsrcPayload(largeBmp);
        byte[] peFfs = FfRebuilder.BuildFfsFile(new Guid("BEEFBEEF-1111-2222-3333-444455556666"), 0x07, peWithRsrc, 0x10, "GbtSplashDxe");
        byte[] peRom = BuildCustomFv(0x20000, new[] { peFfs }, erasePolarityOne: true);
        var peImg = (UefiFirmwareImage)new UefiFirmwareEngine().Load(peRom, "pe_splash.rom", new ContainerInfo { PayloadLength = peRom.Length }, Codecs);
        var peSlots = new UefiImageSlotEngine(Codecs).Scan(peImg);
        Assert.True(peSlots.Any(s => s.Format == ImageFormatKind.Bmp && s.Width == 128 && s.Height == 64 && s.Description.Contains("[Boot Logo]")),
            "Expected PE32 .rsrc large BMP splash logo to be discovered and tagged [Boot Logo]");
    }

    private static byte[] BuildPe32WithRsrcPayload(byte[] rsrcPayload)
    {
        int hdrSize = 0x200;
        int rawSize = (rsrcPayload.Length + 0x1FF) & ~0x1FF;
        byte[] pe = new byte[hdrSize + rawSize];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x40);
        pe[0x40] = (byte)'P'; pe[0x41] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x40 + 4, 2), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x40 + 6, 2), 1);    // 1 section
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x40 + 20, 2), 0x70); // opt hdr size
        int opt = 0x40 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt, 2), 0x020B);
        int sec = opt + 0x70;
        Encoding.ASCII.GetBytes(".rsrc\0\0\0").CopyTo(pe, sec);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 16, 4), (uint)rawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sec + 20, 4), (uint)hdrSize);
        Buffer.BlockCopy(rsrcPayload, 0, pe, hdrSize, rsrcPayload.Length);
        return pe;
    }

    private static byte[] BuildWave8IntelRom()
    {
        string[] strs =
        {
            "Intel Setup", "Advanced",
            "UnderVolt Protection", "Disable UV", "Disabled", "Enabled",
            "IA CEP", "Current Excursion Protection",
            "MMIO High Base", "Base", "1T", "40T", "56T",
            "MMIO High Granularity Size", "Gran", "64G", "256G", "512G",
            "DVMT Pre-Allocated", "iGPU", "32M", "64M", "128M",
            "Memory Training", "MRC",
            "BD PROCHOT", "Thermal",
            "BIOS Lock", "Flash",
            "CSM Support", "Legacy",
            "Wait For 'F1' If Error", "Halt",
        };
        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var s in strs) { sm.WriteByte(0x14); byte[] u = Encoding.Unicode.GetBytes(s + "\0"); sm.Write(u, 0, u.Length); }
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
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort off)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }
        var fsData = new byte[20]; UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);
        byte[] vsName = Encoding.ASCII.GetBytes("CpuSetup\0");
        byte[] vs = new byte[20 + vsName.Length];
        new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x200);
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        Emit(0x24, false, vs);
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        // UnderVolt Protection (default Enabled=1)
        Emit(0x05, true, OneOf(3, 4, 0x10, 0x10));
        Emit(0x09, false, new byte[] { 5, 0, 0x00, 0, 0 });
        Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 });
        Emit(0x29, false);

        // IA CEP (default Enabled=1)
        Emit(0x05, true, OneOf(7, 8, 0x11, 0x11));
        Emit(0x09, false, new byte[] { 5, 0, 0x00, 0, 0 });
        Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 });
        Emit(0x29, false);

        // MMIO High Base (1T=0, 40T=1, 56T=2)
        Emit(0x05, true, OneOf(9, 10, 0x12, 0x12));
        Emit(0x09, false, new byte[] { 11, 0, 0x30, 0, 0 });
        Emit(0x09, false, new byte[] { 12, 0, 0x00, 0, 1 });
        Emit(0x09, false, new byte[] { 13, 0, 0x00, 0, 2 });
        Emit(0x29, false);

        // MMIO High Granularity Size (64G=1, 256G=2, 512G=3)
        Emit(0x05, true, OneOf(14, 15, 0x13, 0x13));
        Emit(0x09, false, new byte[] { 16, 0, 0x30, 0, 1 });
        Emit(0x09, false, new byte[] { 17, 0, 0x00, 0, 2 });
        Emit(0x09, false, new byte[] { 18, 0, 0x00, 0, 3 });
        Emit(0x29, false);

        // DVMT Pre-Allocated (32M=1, 64M=2, 128M=4)
        Emit(0x05, true, OneOf(19, 20, 0x14, 0x14));
        Emit(0x09, false, new byte[] { 21, 0, 0x30, 0, 1 });
        Emit(0x09, false, new byte[] { 22, 0, 0x00, 0, 2 });
        Emit(0x09, false, new byte[] { 23, 0, 0x00, 0, 4 });
        Emit(0x29, false);

        // Hidden Memory Training + Hidden BD PROCHOT wrapped in SuppressIf
        Emit(0x0A, true); Emit(0x46, false);
        Emit(0x05, true, OneOf(24, 25, 0x15, 0x15));
        Emit(0x09, false, new byte[] { 5, 0, 0x30, 0, 0 });
        Emit(0x09, false, new byte[] { 6, 0, 0x00, 0, 1 });
        Emit(0x29, false);
        Emit(0x05, true, OneOf(26, 27, 0x16, 0x16));
        Emit(0x09, false, new byte[] { 5, 0, 0x00, 0, 0 });
        Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 });
        Emit(0x29, false);
        Emit(0x29, false); // End SuppressIf

        // BIOS Lock, CSM Support, Wait For 'F1' If Error
        Emit(0x05, true, OneOf(28, 29, 0x17, 0x17)); Emit(0x09, false, new byte[] { 5, 0, 0, 0, 0 }); Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 }); Emit(0x29, false);
        Emit(0x05, true, OneOf(30, 31, 0x18, 0x18)); Emit(0x09, false, new byte[] { 5, 0, 0, 0, 0 }); Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 }); Emit(0x29, false);
        Emit(0x05, true, OneOf(32, 33, 0x19, 0x19)); Emit(0x09, false, new byte[] { 5, 0, 0, 0, 0 }); Emit(0x09, false, new byte[] { 6, 0, 0x30, 0, 1 }); Emit(0x29, false);

        Emit(0x29, false); Emit(0x29, false);
        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");
        return BuildCustomFv(0x6000, new[] { setupFfs }, erasePolarityOne: true);
    }

    private static byte[] BuildWave8AmdRom()
    {
        string[] strs = { "AMD Setup", "AMD Overclocking", "Precision Boost Overdrive", "PBO Advanced", "Auto", "Advanced" };
        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var s in strs) { sm.WriteByte(0x14); byte[] u = Encoding.Unicode.GetBytes(s + "\0"); sm.Write(u, 0, u.Length); }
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
        var fsData = new byte[20]; UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);
        byte[] vsName = Encoding.ASCII.GetBytes("AmdCbsSetup\0");
        byte[] vs = new byte[20 + vsName.Length];
        new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x100);
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        Emit(0x24, false, vs);
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });
        Emit(0x0A, true); Emit(0x46, false);
        byte[] d = new byte[15]; d[0] = 3; d[2] = 4; d[4] = 0x10; d[6] = 1; d[8] = 0x20; d[13] = 2;
        Emit(0x05, true, d);
        Emit(0x09, false, new byte[] { 5, 0, 0x30, 0, 0 });
        Emit(0x09, false, new byte[] { 6, 0, 0x00, 0, 1 });
        Emit(0x29, false);
        Emit(0x29, false);
        Emit(0x29, false); Emit(0x29, false);

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");
        byte[] fv = BuildCustomFv(0x25000, new[] { setupFfs }, erasePolarityOne: true);
        // Place AMD EFS signature 0x55AA55AA at standard offset 0x20000 so AmdEfsParser.TryParse detects AMD platform!
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x20000, 4), 0x55AA55AAu);
        return fv;
    }

    [Fact]
    public void SmmCpuidSpoofRecipe_AndZeroFlashOemDetector()
    {
        // Build ROM with PiSmmCpuDxeSmm containing Skylake CPUID table (E0 06 04 00 + E0 06 05 00),
        // ASUS ME Recovery FFS, ASUS Personal Data FFS, plus ZeroFlash OEM markers
        byte[] smmPe = new byte[64];
        smmPe[0] = (byte)'M'; smmPe[1] = (byte)'Z';
        smmPe[16] = 0x0F; smmPe[17] = 0xA2; // CPUID
        // Skylake-U 0x000406E0 followed by Skylake-S 0x000506E0
        smmPe[24] = 0xE0; smmPe[25] = 0x06; smmPe[26] = 0x04; smmPe[27] = 0x00;
        smmPe[28] = 0xE0; smmPe[29] = 0x06; smmPe[30] = 0x05; smmPe[31] = 0x00;

        byte[] smmFfs = FfRebuilder.BuildFfsFile(new Guid("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014"), 0x0A, smmPe, 0x10, "PiSmmCpuDxeSmm");
        byte[] meRecFfs = FfRebuilder.BuildFfsFile(UefiGuids.AsusMeRecoveryFfsGuid, 0x01, new byte[64]);
        byte[] persFfs = FfRebuilder.BuildFfsFile(UefiGuids.AsusPersonalDataFfsGuid, 0x01, new byte[64]);

        // Zero-flash OEM markers raw file
        using var zf = new MemoryStream();
        zf.Write(Encoding.ASCII.GetBytes("DebugPageDxe"));
        zf.Write(Encoding.Unicode.GetBytes("cE!"));
        zf.Write(UefiGuids.FujitsuHiddenAdminVarGuid.ToByteArray());
        zf.Write(Encoding.ASCII.GetBytes("AmiSetupFormSetVar\0AmdCbsSetup\0"));
        byte[] zfFfs = FfRebuilder.BuildFfsFile(new Guid("10101010-2020-3030-4040-505050505050"), 0x01, zf.ToArray());

        byte[] rom = BuildCustomFv(0x6000, new[] { smmFfs, meRecFfs, persFfs, zfFfs }, erasePolarityOne: true);
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "smm_spoof.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        // 1. ZeroFlash OEM Detector finds all 4 vectors
        var zfMethods = ZeroFlashOemDetector.Detect(img);
        Assert.Equal(4, zfMethods.Count);
        Assert.True(zfMethods.Any(m => m.Vendor.Contains("Lenovo")));
        Assert.True(zfMethods.Any(m => m.Vendor.Contains("Fujitsu")));
        Assert.True(zfMethods.Any(m => m.Vendor.Contains("AMI")));
        Assert.True(zfMethods.Any(m => m.Vendor.Contains("AMD")));

        // 2. SMM CPUID spoof recipe detects sites + both ASUS special FFS files and applies 1-byte 04/05 -> 09 patch
        var ctRecipe = new SmmCpuidSpoofRecipe();
        var prev = ctRecipe.Preview(img);
        Assert.True(prev.IsApplicable);
        Assert.True(prev.Warnings.Any(w => w.Contains("ME Recovery")));
        Assert.True(prev.Warnings.Any(w => w.Contains("Personal Data")));

        var ctRes = ctRecipe.BuildPlan(img);
        Assert.True(ctRes.Success, ctRes.Error);
        var built = img.Rebuild(ctRes.Plan);
        Assert.True(built.Success, built.Error);

        var imgAfter = (UefiFirmwareImage)new UefiFirmwareEngine().Load(built.OutputBytes, "smm_spoof_after.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        var (sitesAfter, alreadyCfl, _) = SmmCpuidSpoofRecipe.Analyze(imgAfter);
        Assert.Equal(0, sitesAfter.Count);
        Assert.True(alreadyCfl);
    }

    // ---- Wave 6 test helpers ----

    private static byte[] BuildIntelSdmMicrocodeWithMirror(uint cpuid, uint realRev, uint bogusPlus44)
    {
        int size = 2048;
        byte[] mc = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x00, 4), 1u);          // HeaderVersion
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x04, 4), realRev);     // REAL UpdateRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x08, 4), 0x05202025u); // Date BCD
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), cpuid);       // ProcessorSignature
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 1u);          // LoaderRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), 0x01u);       // ProcessorFlags
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), 2000u);       // DataSize
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x20, 4), 2048u);       // TotalSize
        // Simulate real Intel BIOS sub-header mirror where +0x50 == 1 && +0x54 == cpuid and +0x44 holds internal metadata!
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x44, 4), bogusPlus44);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x50, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x54, 4), cpuid);
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), unchecked(0u - sum));
        return mc;
    }

    private static byte[] BuildMinimalPe32Plus(ushort dllCharacteristics)
    {
        byte[] pe = new byte[0x100];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x40); // e_lfanew = 0x40
        pe[0x40] = (byte)'P'; pe[0x41] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x40 + 4, 2), 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x40 + 20, 2), 0x70);  // SizeOfOptionalHeader
        int optOff = 0x40 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optOff, 2), 0x020B);   // PE32+
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optOff + 0x46, 2), dllCharacteristics);
        return pe;
    }

    private static byte[] BuildGuidedFfs(Guid ffsGuid, byte[] sectionGuidBytes, byte[] payload)
    {
        int totalSec = 4 + 20 + payload.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02;
        Buffer.BlockCopy(sectionGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01);
        Buffer.BlockCopy(payload, 0, sec, 24, payload.Length);

        int ffsLen = 24 + sec.Length;
        byte[] ffs = new byte[ffsLen];
        ffsGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = 0x0B;
        ffs[20] = (byte)(ffsLen & 0xFF);
        ffs[21] = (byte)((ffsLen >> 8) & 0xFF);
        ffs[22] = (byte)((ffsLen >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, ffs, 24, sec.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    private static byte[] BuildCustomFv(int fvLen, byte[][] ffsFiles, bool erasePolarityOne)
    {
        byte empty = erasePolarityOne ? (byte)0xFF : (byte)0x00;
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, empty);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        // Bit 11 (0x0800) + Bit 16 (0x10000) set only when erasePolarityOne == true!
        uint attrs = erasePolarityOne ? 0x000108FFu : 0x000000FFu;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), attrs);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0); // ExtHeaderOffset = 0
        fv[0x36] = 0;
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Array.Clear(fv, 0x40, 8); // BlockMap zero terminator
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);

        int p = 0x48;
        foreach (var f in ffsFiles)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static byte[] BuildFormPkgWithSuppressedSubtitle()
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
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData); // FormSet
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x01, 0x00 }); // Form 0x2710

        // Suppressed Subtitle block totaling 20 bytes: SuppressIf(2) + True(2) + Subtitle(7) + Subtitle(7) + End(2) = 20B >= 17B!
        Emit(0x0A, true);
        Emit(0x46, false);
        Emit(0x02, false, new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x02, false, new byte[] { 0x03, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x29, false);

        Emit(0x29, false); // End Form
        Emit(0x29, false); // End FormSet

        byte[] body = ops.ToArray();
        byte[] pkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
        Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
        return pkg;
    }

    private static byte[] BuildFlashLockAndPcieRom()
    {
        string[] strs =
        {
            "Setup FormSet",        // 1
            "Advanced",             // 2
            "BIOS Lock",            // 3
            "Enable BIOS Lock",     // 4
            "Disabled",             // 5
            "Enabled",              // 6
            "Me FW Image Re-Flash", // 7
            "Allow ME Reflash",     // 8
            "IOU0 Bifurcation",     // 9
            "IIO PCIe lanes",       // 10
            "x4x4x4x4",             // 11
            "x16",                  // 12
            "PCIe ASPM Support",    // 13
            "ASPM L1 Substates",    // 14
        };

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
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        static byte[] OneOfHdr(ushort psid, ushort hsid, ushort qid, ushort vsid, ushort varOff)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
            d[12] = 0; d[13] = 1; d[14] = 0;
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        // VarStore 1: PchSetup
        byte[] vs1Name = Encoding.ASCII.GetBytes("PchSetup\0");
        byte[] vs1 = new byte[20 + vs1Name.Length];
        new Guid("4570B7F1-ADE8-4943-8DC3-406472842384").TryWriteBytes(vs1.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs1.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs1.AsSpan(18, 2), 0x200);
        Buffer.BlockCopy(vs1Name, 0, vs1, 20, vs1Name.Length);
        Emit(0x24, false, vs1);

        // VarStore 2: SocketIioConfig (DD84017E-7F52-48F9-B16E-50ED9E0DBE27)
        byte[] vs2Name = Encoding.ASCII.GetBytes("SocketIioConfig\0");
        byte[] vs2 = new byte[20 + vs2Name.Length];
        UefiGuids.SocketIioConfigGuid.TryWriteBytes(vs2.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs2.AsSpan(16, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vs2.AsSpan(18, 2), 0x200);
        Buffer.BlockCopy(vs2Name, 0, vs2, 20, vs2Name.Length);
        Emit(0x24, false, vs2);

        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 }); // Form 0x2710

        // BIOS Lock (VsId=1, VarOff=0x17)
        Emit(0x05, true, OneOfHdr(3, 4, 0x0020, 1, 0x17));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x01 });
        Emit(0x29, false);

        // Me FW Image Re-Flash (VsId=1, VarOff=0x22)
        Emit(0x05, true, OneOfHdr(7, 8, 0x0021, 1, 0x22));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x30, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x00, 0x00, 0x01 });
        Emit(0x29, false);

        // IOU0 Bifurcation (VsId=2 SocketIioConfig, VarOff=0x44)
        Emit(0x05, true, OneOfHdr(9, 10, 0x0022, 2, 0x44));
        Emit(0x09, false, new byte[] { 0x0B, 0x00, 0x00, 0x00, 0x00 }); // x4x4x4x4 = 0
        Emit(0x09, false, new byte[] { 0x0C, 0x00, 0x30, 0x00, 0x04 }); // x16 = 4 (default)
        Emit(0x29, false);

        // PCIe ASPM Support (VsId=1, VarOff=0x55)
        Emit(0x05, true, OneOfHdr(13, 14, 0x0023, 1, 0x55));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 }); // Disabled
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x01 }); // Enabled
        Emit(0x29, false);

        Emit(0x29, false); // End Form
        Emit(0x29, false); // End FormSet

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);

        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);

        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");
        return BuildCustomFv(0x6000, new[] { setupFfs }, erasePolarityOne: true);
    }

    private static byte[] BuildSyntheticGigabyteC621Rom(out int bdrFlagRomOff)
    {
        string[] strs =
        {
            "SocketIio FormSet",            // 1
            "IIO Configuration",            // 2
            "Global IIO ASPM",              // 3
            "Disable PCIe ASPM on IIO",     // 4
            "Disabled",                     // 5
            "L1",                           // 6
            "L1 Substates",                 // 7
            "PCIe L1.1/L1.2",               // 8
            "L1.1 & L1.2",                  // 9
            "PCIe Clock Power Management",  // 10
            "ClockPM / CLKREQ#",            // 11
            "Enabled",                      // 12
            "Above 4G Decoding",            // 13
            "64-bit MMIO",                  // 14
            "MMIO High Base",               // 15
            "MMIOH Base Address",           // 16
            "1T",                           // 17
            "40T",                          // 18
            "56T",                          // 19
            "MMIO High Granularity Size",   // 20
            "MMIOH Granularity",            // 21
            "1G",                           // 22
            "64G",                          // 23
            "256G",                         // 24
            "512G",                         // 25
            "CSM Support",                  // 26
            "Compatibility Support Module", // 27
            "IOU0 Bifurcation",             // 28
            "IIO PCIe Port Bifurcation",    // 29
            "x4x4x4x4",                     // 30
            "x16",                          // 31
            "VT-d Support",                 // 32 (unrelated SocketIioConfig question!)
            "Intel Virtualization for I/O", // 33
        };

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
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        static byte[] OneOfHdr(ushort psid, ushort hsid, ushort qid, ushort vsid, ushort varOff)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
            d[12] = 0; d[13] = 4; d[14] = 0;
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        // VarStore 1: SocketIioConfig (DD84017E-7F52-48F9-B16E-50ED9E0DBE27)
        byte[] vsName = Encoding.ASCII.GetBytes("SocketIioConfig\0");
        byte[] vs = new byte[20 + vsName.Length];
        UefiGuids.SocketIioConfigGuid.TryWriteBytes(vs.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
        Buffer.BlockCopy(vsName, 0, vs, 20, vsName.Length);
        Emit(0x24, false, vs);

        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        // Global IIO ASPM (default L1=2)
        Emit(0x05, true, OneOfHdr(3, 4, 0x0030, 1, 0x10));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x02 });
        Emit(0x29, false);

        // L1 Substates (default L1.1 & L1.2 = 3)
        Emit(0x05, true, OneOfHdr(7, 8, 0x0031, 1, 0x11));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x09, 0x00, 0x30, 0x00, 0x03 });
        Emit(0x29, false);

        // PCIe Clock Power Management (default Enabled = 1)
        Emit(0x05, true, OneOfHdr(10, 11, 0x0032, 1, 0x12));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x0C, 0x00, 0x30, 0x00, 0x01 });
        Emit(0x29, false);

        // Above 4G Decoding (default Disabled = 0)
        Emit(0x05, true, OneOfHdr(13, 14, 0x0033, 1, 0x13));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x30, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x0C, 0x00, 0x00, 0x00, 0x01 });
        Emit(0x29, false);

        // MMIO High Base (1T=0 default, 40T=1, 56T=2)
        Emit(0x05, true, OneOfHdr(15, 16, 0x0034, 1, 0x14));
        Emit(0x09, false, new byte[] { 0x11, 0x00, 0x30, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x12, 0x00, 0x00, 0x00, 0x01 });
        Emit(0x09, false, new byte[] { 0x13, 0x00, 0x00, 0x00, 0x02 });
        Emit(0x29, false);

        // MMIO High Granularity Size (1G=0 default, 64G=1, 256G=2, 512G=3)
        Emit(0x05, true, OneOfHdr(20, 21, 0x0035, 1, 0x15));
        Emit(0x09, false, new byte[] { 0x16, 0x00, 0x30, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x17, 0x00, 0x00, 0x00, 0x01 });
        Emit(0x09, false, new byte[] { 0x18, 0x00, 0x00, 0x00, 0x02 });
        Emit(0x09, false, new byte[] { 0x19, 0x00, 0x00, 0x00, 0x03 });
        Emit(0x29, false);

        // CSM Support (default Enabled = 1)
        Emit(0x05, true, OneOfHdr(26, 27, 0x0036, 1, 0x16));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x0C, 0x00, 0x30, 0x00, 0x01 });
        Emit(0x29, false);

        // IOU0 Bifurcation
        Emit(0x05, true, OneOfHdr(28, 29, 0x0037, 1, 0x17));
        Emit(0x09, false, new byte[] { 0x1E, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x1F, 0x00, 0x30, 0x00, 0x04 });
        Emit(0x29, false);

        // VT-d Support (unrelated SocketIioConfig question)
        Emit(0x05, true, OneOfHdr(32, 33, 0x0038, 1, 0x18));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
        Emit(0x09, false, new byte[] { 0x0C, 0x00, 0x30, 0x00, 0x01 });
        Emit(0x29, false);

        Emit(0x29, false); // End Form
        Emit(0x29, false); // End FormSet

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);

        byte[] setupPayload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, setupPayload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, setupPayload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, setupPayload, 0x10, "Setup");

        // Shared EDK2 PiSmmCpuDxeSmm with 0x406E0/0x506E0 (must be REJECTED by the SMM CPUID spoof recipe on Xeon C621!)
        byte[] smmPe = new byte[64];
        smmPe[0] = (byte)'M'; smmPe[1] = (byte)'Z';
        smmPe[16] = 0x0F; smmPe[17] = 0xA2;
        smmPe[24] = 0xE0; smmPe[25] = 0x06; smmPe[26] = 0x04; smmPe[27] = 0x00;
        smmPe[28] = 0xE0; smmPe[29] = 0x06; smmPe[30] = 0x05; smmPe[31] = 0x00;
        byte[] smmFfs = FfRebuilder.BuildFfsFile(new Guid("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014"), 0x0A, smmPe, 0x10, "PiSmmCpuDxeSmm");

        // Xeon-SP (Skylake-SP 0x00050654) microcode
        byte[] xeonMc = BuildIntelSdmMicrocodeWithMirror(cpuid: 0x00050654, realRev: 0x02006B06, bogusPlus44: 0x1111);
        byte[] mcFfs = FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, xeonMc);

        // Gigabyte $BDR FFS (56E14F88-234B-4C34-B204-299670447247) with +0x63 == 0x01
        byte[] bdrBody = new byte[0x80];
        "$BDR"u8.CopyTo(bdrBody.AsSpan(0, 4));
        bdrBody[0x63] = 0x01;
        byte[] bdrFfs = FfRebuilder.BuildFfsFile(UefiGuids.GigabyteBdrFfsGuid, 0x02, bdrBody, 0x19, "BiosDataRecord", useDataChecksum: true);

        byte[] rom = BuildCustomFv(0x8000, new[] { setupFfs, smmFfs, mcFfs, bdrFfs }, erasePolarityOne: true);
        int p = 0x48;
        p = 0x48 + UefiGuids.Align8((p + setupFfs.Length) - 0x48);
        p = 0x48 + UefiGuids.Align8((p + smmFfs.Length) - 0x48);
        p = 0x48 + UefiGuids.Align8((p + mcFfs.Length) - 0x48);
        bdrFlagRomOff = p + 24 + 4 + 0x63; // FFS hdr (24) + RAW section hdr (4) + 0x63
        return rom;
    }

    [Fact]
    public void IfrTrueFlipRecipe_FlipsLiteralTrueToFalse_SameSize_AndRebuilds()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var container = FirmwareDetector.Detect(rom).Container;
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "ifr_flip.rom", container, Codecs);
        var setup = img.UefiSetup;
        Assert.NotNull(setup);

        var before = setup!.Browser.SetupBlob;
        Assert.True(BiosStudio.Engines.Uefi.Recipes.IfrTrueFlipRecipe.Scan(before).Total >= 3,
            "Expected literal-True SuppressIf/GrayOutIf/DisableIf scopes in the synthetic ROM");

        var recipe = UefiEngineBootstrap.CreateRecipes().First(r => r.Id == "uefi.ifr-true-flip");
        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);

        var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "ifr_flip_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        var afterBlob = after.UefiSetup!.Browser.SetupBlob;
        Assert.Equal(before.Length, afterBlob.Length);
        Assert.Equal(0, BiosStudio.Engines.Uefi.Recipes.IfrTrueFlipRecipe.Scan(afterBlob).Total);

        static int Count(byte[] b, byte[] pat)
        {
            int c = 0;
            for (int i = 0; i + pat.Length <= b.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < pat.Length; j++) if (b[i + j] != pat[j]) { ok = false; break; }
                if (ok) c++;
            }
            return c;
        }
        Assert.Equal(1, Count(afterBlob, new byte[] { 0x0A, 0x82, 0x47, 0x02 }));
        Assert.Equal(1, Count(afterBlob, new byte[] { 0x19, 0x82, 0x47, 0x02 }));
        Assert.Equal(1, Count(afterBlob, new byte[] { 0x1E, 0x82, 0x47, 0x02 }));
    }

    // =========================================================================
    // Wave 9: QC Regression Fixes (HIGH-01..03, MED-01, MED-04) + PMEM + HEDT + AMD AGESA OC
    // =========================================================================

    [Fact]
    public void Wave9_High01_Am4SocRecipes_RejectIntelAndAm5_AcceptAm4()
    {
        var engine = new UefiFirmwareEngine();
        var asusAm4 = new AsusAm4SocOverrideRecipe();

        // 1. Non-AMD (Intel) ROM with "CPU SOC Voltage" -> MUST be rejected
        byte[] intelRom = BuildWave9SetupRom(
            varStoreName: "Setup",
            varStoreGuid: UefiGuids.AmiSetupVarGuid,
            questions: [("CPU SOC Voltage", "SoC", ["Auto", "Manual"], true)]);
        var intelImg = (UefiFirmwareImage)engine.Load(intelRom, "intel.rom", new ContainerInfo { PayloadLength = intelRom.Length }, Codecs);
        Assert.False(asusAm4.Preview(intelImg).IsApplicable, "AM4 SoC recipe must reject Intel ROMs");

        // 2. AM5 ROM (AMD CBS + Memory Context Restore) -> MUST be rejected (SoC > 1.30 V degrades Zen 4/5)
        byte[] am5Rom = BuildWave9SetupRom(
            varStoreName: "AmdCbsConfig",
            varStoreGuid: new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            questions: [
                ("CPU SOC Voltage", "SoC", ["Auto", "Manual"], true),
                ("Memory Context Restore", "AM5 MCR", ["Disabled", "Enabled"], false),
            ]);
        var am5Img = (UefiFirmwareImage)engine.Load(am5Rom, "am5.rom", new ContainerInfo { PayloadLength = am5Rom.Length }, Codecs);
        Assert.False(asusAm4.Preview(am5Img).IsApplicable, "AM4 SoC recipe must reject AM5 ROMs");

        // 3. AM4 ROM (AMD CBS VarStore, no AM5 markers) -> MUST be accepted
        byte[] am4Rom = BuildWave9SetupRom(
            varStoreName: "AmdCbsConfig",
            varStoreGuid: new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            questions: [("CPU SOC Voltage", "SoC", ["Auto", "Manual"], true)]);
        var am4Img = (UefiFirmwareImage)engine.Load(am4Rom, "am4.rom", new ContainerInfo { PayloadLength = am4Rom.Length }, Codecs);
        Assert.True(asusAm4.Preview(am4Img).IsApplicable, "AM4 SoC recipe should accept AM4 ROMs");
    }

    [Fact]
    public void Wave9_High02_IfrTrueFlip_IgnoresPe32DecoyAndFlipsOnlyParsedIfr()
    {
        // Build Setup PE32 with a decoy `0A 82 46 02` in PE32 header/code BEFORE the HII Form package
        byte[] rom = BuildWave9SetupRom(
            varStoreName: "Setup",
            varStoreGuid: UefiGuids.AmiSetupVarGuid,
            questions: [("CFG Lock", "MSR 0xE2", ["Disabled", "Enabled"], true)],
            peDecoy: [0x0A, 0x82, 0x46, 0x02]);
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "ifr_boundary.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        var recipe = new IfrTrueFlipRecipe();
        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        // Only the 1 real parsed IFR SuppressIf scope is counted (NOT the PE32 decoy)
        var counts = IfrTrueFlipRecipe.Scan(img.UefiSetup!.Browser);
        Assert.Equal(1, counts.Total);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);

        var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "ifr_boundary_after.rom",
            new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        // Real IFR scope was flipped (0 remaining parsed literal-True scopes)
        Assert.Equal(0, IfrTrueFlipRecipe.Scan(after.UefiSetup!.Browser).Total);
        // Decoy `0A 82 46 02` in PE32 code region MUST still be intact (untouched!)
        var blobAfter = after.UefiSetup!.Browser.SetupBlob;
        Assert.Equal(1, IfrTrueFlipRecipe.Scan(blobAfter).Total); // only the untouched PE32 decoy remains!
    }

    [Fact]
    public void Wave9_High03_ExtractNode_SlicesAncestorDecodedBufferForInnerFvLeaf()
    {
        // Build an outer FV containing an LZMA-compressed inner FV with a known payload marker
        byte[] innerPayload = Encoding.ASCII.GetBytes("INNER_FV_LEAF_PAYLOAD_MARKER_12345678");
        byte[] innerFfs = FfRebuilder.BuildFfsFile(new Guid("12345678-1234-1234-1234-1234567890AB"), 0x02, innerPayload, 0x19, "InnerLeaf");
        byte[] innerFv = BuildCustomFv(0x2000, [innerFfs], erasePolarityOne: true);
        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(innerFv, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);

        // Wrap LZMA inner FV in a GUID_DEFINED section inside an outer FV
        int totalSec = 4 + 20 + lzma.Data.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02;
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01);
        Buffer.BlockCopy(lzma.Data, 0, sec, 24, lzma.Data.Length);
        int ffsLen = 24 + sec.Length;
        byte[] outerFfs = new byte[ffsLen];
        new Guid("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE").TryWriteBytes(outerFfs.AsSpan(0, 16));
        outerFfs[18] = 0x0B;
        outerFfs[20] = (byte)(ffsLen & 0xFF);
        outerFfs[21] = (byte)((ffsLen >> 8) & 0xFF);
        outerFfs[22] = (byte)((ffsLen >> 16) & 0xFF);
        outerFfs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, outerFfs, 24, sec.Length);
        FfRebuilder.FileIcFix(outerFfs, 24, rule: 2);
        outerFfs[17] = 0xAA;

        byte[] rom = BuildCustomFv(0x4000, [outerFfs], erasePolarityOne: true);
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "inner_extract.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

        // Find the inner RAW section node in the built FirmwareNode tree
        FirmwareNode? FindLeaf(FirmwareNode n)
        {
            if (n.Kind == FirmwareNodeKind.FfsSection && n.EngineTag is FfSection { Type: 0x19 }) return n;
            foreach (var c in n.Children) { var r = FindLeaf(c); if (r != null) return r; }
            return null;
        }
        var leaf = FindLeaf(img.RootNode);
        Assert.NotNull(leaf);
        byte[]? extracted = FfRebuilder.ExtractNode(rom, leaf!, decompressed: true, Codecs);
        Assert.NotNull(extracted);
        Assert.True(innerPayload.SequenceEqual(extracted!));
    }

    [Fact]
    public void Wave9_Med01_MemoryTrainingPlatformGates()
    {
        var engine = new UefiFirmwareEngine();
        var am5Mcr = new Am5McFastBootRecipe();
        var intelMrc = new IntelMrcFastBootRecipe();
        var intelAlgos = new IntelMemTrainingAlgosRecipe();
        var intelUnhide = new IntelMemTrainingUnhideRecipe();

        // Intel ROM with Power Down Enable + MRC Fast Boot + Round Trip Latency
        byte[] intelRom = BuildWave9SetupRom(
            varStoreName: "SaSetup",
            varStoreGuid: UefiGuids.AmiSetupVarGuid,
            questions: [
                ("Power Down Enable", "PDE", ["Disabled", "Enabled"], false),
                ("MRC Fast Boot", "Fast", ["Disabled", "Enabled"], false),
                ("Round Trip Latency", "RTL", ["Disabled", "Enabled"], false),
            ]);
        var intelImg = (UefiFirmwareImage)engine.Load(intelRom, "intel_mem.rom", new ContainerInfo { PayloadLength = intelRom.Length }, Codecs);
        Assert.False(am5Mcr.Preview(intelImg).IsApplicable, "AM5 MCR recipe must reject Intel ROMs");
        Assert.True(intelMrc.Preview(intelImg).IsApplicable);
        Assert.True(intelAlgos.Preview(intelImg).IsApplicable);

        // AMD ROM with same questions -> Intel recipes MUST reject, AM5 MCR MUST accept
        byte[] amdRom = BuildWave9SetupRom(
            varStoreName: "AmdCbsConfig",
            varStoreGuid: new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            questions: [
                ("Power Down Enable", "PDE", ["Disabled", "Enabled"], false),
                ("MRC Fast Boot", "Fast", ["Disabled", "Enabled"], false),
                ("Round Trip Latency", "RTL", ["Disabled", "Enabled"], false),
                ("Memory Training Algorithms", "Algo", ["Disabled", "Enabled"], true),
                ("Memory Context Restore", "MCR", ["Disabled", "Enabled"], false),
            ]);
        var amdImg = (UefiFirmwareImage)engine.Load(amdRom, "amd_mem.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        Assert.True(am5Mcr.Preview(amdImg).IsApplicable, "AM5 MCR recipe must accept an AM5-looking AMD ROM");
        Assert.False(intelMrc.Preview(amdImg).IsApplicable, "Intel MRC Fast Boot must reject AMD ROMs");
        Assert.False(intelAlgos.Preview(amdImg).IsApplicable, "Intel Mem Training Algos must reject AMD ROMs");
        Assert.False(intelUnhide.Preview(amdImg).IsApplicable, "Intel Mem Training Unhide must reject AMD ROMs");

        // AM4-shaped AMD ROM (CBS varstore, no AM5 markers) -> AM5-only recipe must reject (notes §57 G3)
        byte[] am4Rom = BuildWave9SetupRom(
            varStoreName: "AmdCbsConfig",
            varStoreGuid: new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            questions: [
                ("Power Down Enable", "PDE", ["Disabled", "Enabled"], false),
                ("Gear Down Mode", "GDM", ["Disabled", "Enabled"], false),
            ]);
        var am4Img = (UefiFirmwareImage)engine.Load(am4Rom, "am4_mem.rom", new ContainerInfo { PayloadLength = am4Rom.Length }, Codecs);
        Assert.False(am5Mcr.Preview(am4Img).IsApplicable, "AM5 MCR recipe must reject AM4 ROMs");
    }

    [Fact]
    public void Wave9_Med04_InsydeTabLockScanner_RejectsNonPeBlob()
    {
        byte[] rawBlob = new byte[256];
        rawBlob[16] = 0x83; rawBlob[17] = 0xF8; rawBlob[18] = 0x01; rawBlob[19] = 0x75; rawBlob[20] = 0x12;
        var sites = InsydeH2OAdapter.ScanSetupUtilityTabLocks(rawBlob);
        Assert.Equal(0, sites.Count);
    }

    [Fact]
    public void Wave9_PmemFirmwareAnalyzer_ClassifiesTier1Tier2Tier3()
    {
        var engine = new UefiFirmwareEngine();

        // Build valid 40-byte NFIT ACPI table (8-bit checksum == 0)
        byte[] nfit = new byte[40];
        Encoding.ASCII.GetBytes("NFIT").CopyTo(nfit, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(nfit.AsSpan(4, 4), 40);
        nfit[8] = 1;
        byte sum = 0; for (int i = 0; i < nfit.Length; i++) sum = unchecked((byte)(sum + nfit[i]));
        nfit[9] = unchecked((byte)(0 - sum));

        // 1. Tier 1: Cascade Lake-SP (0x50657) microcode + CrystalRidgeDxe + NFIT + SocketMemoryConfig hidden PMEM knobs
        byte[] clxMc = MakeSyntheticIntelMicrocode(0x00050657u, 0x05003604u);
        byte[] tier1Rom = BuildWave9SetupRom(
            varStoreName: "SocketMemoryConfig",
            varStoreGuid: UefiGuids.SocketMemoryConfigGuid,
            questions: [
                ("Volatile Memory Mode", "1LM/2LM", ["1LM", "2LM"], true),
                ("Disable Freeze Lock", "ipmctl", ["Disabled", "Enabled"], true),
                ("ADR", "Async DRAM Refresh", ["Disabled", "Enabled"], true),
            ],
            extraFfs: [
                FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, clxMc),
                FfRebuilder.BuildFfsFile(new Guid("C1111111-2222-3333-4444-555555555555"), 0x07, new byte[64], 0x10, "CrystalRidgeDxe"),
                FfRebuilder.BuildFfsFile(new Guid("D1111111-2222-3333-4444-555555555555"), 0x02, nfit, 0x19, "NfitTable"),
            ]);
        var t1Img = (UefiFirmwareImage)engine.Load(tier1Rom, "c621_tier1.rom", new ContainerInfo { PayloadLength = tier1Rom.Length }, Codecs);
        var t1Report = PmemFirmwareAnalyzer.Analyze(t1Img);
        Assert.Equal(PmemReadinessTier.Tier1NativeHidden, t1Report.Tier);
        Assert.True(t1Report.HasCascadeLakeSpMicrocode);
        Assert.True(t1Report.HasSocketMemoryConfig);
        Assert.True(t1Report.DetectedPmemModules.Count > 0);
        Assert.True(t1Report.DetectedAcpiTables.Any(t => t.StartsWith("NFIT", StringComparison.Ordinal)));
        Assert.True(t1Report.HiddenPmemKnobCount >= 3);

        // 2. Tier 2: Purley SocketMemoryConfig without Cascade Lake-SP microcode or CrystalRidge modules
        byte[] tier2Rom = BuildWave9SetupRom(
            varStoreName: "SocketMemoryConfig",
            varStoreGuid: UefiGuids.SocketMemoryConfigGuid,
            questions: [("Memory Frequency", "Freq", ["Auto", "2666"], false)]);
        var t2Img = (UefiFirmwareImage)engine.Load(tier2Rom, "c621_tier2.rom", new ContainerInfo { PayloadLength = tier2Rom.Length }, Codecs);
        var t2Report = PmemFirmwareAnalyzer.Analyze(t2Img);
        Assert.Equal(PmemReadinessTier.Tier2PartialOrCrossflash, t2Report.Tier);

        // 3. Tier 3: Skylake-SP (0x50654) ONLY -> silicon-blocked!
        byte[] sklMc = MakeSyntheticIntelMicrocode(0x00050654u, 0x02006B06u);
        byte[] tier3Rom = BuildWave9SetupRom(
            varStoreName: "SocketMemoryConfig",
            varStoreGuid: UefiGuids.SocketMemoryConfigGuid,
            questions: [("Volatile Memory Mode", "1LM/2LM", ["1LM", "2LM"], true)],
            extraFfs: [FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, sklMc)]);
        var t3Img = (UefiFirmwareImage)engine.Load(tier3Rom, "skl_only_tier3.rom", new ContainerInfo { PayloadLength = tier3Rom.Length }, Codecs);
        var t3Report = PmemFirmwareAnalyzer.Analyze(t3Img);
        Assert.Equal(PmemReadinessTier.Tier3IncompatibleOrSiliconBlocked, t3Report.Tier);
        Assert.True(t3Report.HasSkylakeSpOnlyMicrocode);
        Assert.True(t3Report.IsSiliconBlocked);
    }

    [Fact]
    public void Wave9_C621PmemEnableRecipe_UnlocksConfiguresAndRejectsNonPurley()
    {
        var engine = new UefiFirmwareEngine();
        var recipe = new C621PmemEnableRecipe();

        byte[] purleyRom = BuildWave9SetupRom(
            varStoreName: "SocketMemoryConfig",
            varStoreGuid: UefiGuids.SocketMemoryConfigGuid,
            questions: [
                ("Volatile Memory Mode", "1LM/2LM", ["1LM", "2LM"], true),
                ("Disable Freeze Lock", "Freeze", ["Disabled", "Enabled"], true),
                ("ADR", "Async DRAM Refresh", ["Disabled", "Enabled"], true),
                ("MMIO High Base", "MMIOH Base", ["1T", "56T"], true),
                ("MMIO High Granularity Size", "MMIOH Size", ["4G", "256G"], true),
            ]);
        var img = (UefiFirmwareImage)engine.Load(purleyRom, "c621_pmem.rom", new ContainerInfo { PayloadLength = purleyRom.Length }, Codecs);

        var prev = recipe.Preview(img, new Dictionary<string, string> { ["MemoryMode"] = "2LM", ["DisableFreezeLock"] = "true", ["EnableAdr"] = "true", ["ConfigureMmioh"] = "true" });
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.RuntimeCommands.Any(c => c.Contains("ipmctl", StringComparison.OrdinalIgnoreCase)));

        var res = recipe.BuildPlan(img, new Dictionary<string, string> { ["MemoryMode"] = "2LM", ["DisableFreezeLock"] = "true", ["EnableAdr"] = "true", ["ConfigureMmioh"] = "true" });
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);

        var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "c621_pmem_after.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Volatile Memory Mode").OptimalDefault);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Disable Freeze Lock").OptimalDefault);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "ADR").OptimalDefault);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "MMIO High Base").OptimalDefault);

        // Consumer Intel desktop (no SocketMemoryConfig / PMEM) -> rejected
        byte[] consumerRom = BuildWave9SetupRom("Setup", UefiGuids.AmiSetupVarGuid, [("CFG Lock", "MSR", ["Disabled", "Enabled"], true)]);
        var consumerImg = (UefiFirmwareImage)engine.Load(consumerRom, "z790.rom", new ContainerInfo { PayloadLength = consumerRom.Length }, Codecs);
        Assert.False(recipe.Preview(consumerImg).IsApplicable);

        // Regression (MSI Claw A1M class): a non-server board carrying generic ADR / freeze-lock /
        // MMIOH / SNC names (PMC ADR Configuration, ADR enable, Disable Sanitize Freeze Lock, MMIO High Base)
        // in its ordinary Setup varstore must NOT be treated as Purley/Whitley.
        byte[] genericAdrRom = BuildWave9SetupRom(
            varStoreName: "Setup",
            varStoreGuid: UefiGuids.AmiSetupVarGuid,
            questions: [
                ("PMC ADR Configuration", "ADR", ["Disabled", "Enabled"], true),
                ("ADR enable", "ADR", ["Disabled", "Enabled"], true),
                ("Disable Sanitize Freeze Lock", "Sanitize", ["Disabled", "Enabled"], true),
                ("MMIO High Base", "MMIOH", ["1T", "56T"], true),
                ("SNC", "Sub-NUMA", ["Disabled", "Enabled"], true),
            ]);
        var genericAdrImg = (UefiFirmwareImage)engine.Load(genericAdrRom, "claw.rom", new ContainerInfo { PayloadLength = genericAdrRom.Length }, Codecs);
        var genericPrev = recipe.Preview(genericAdrImg);
        Assert.False(genericPrev.IsApplicable, "Generic ADR/FreezeLock/MMIOH knobs must not make the C621 PMEM recipe applicable: " + genericPrev.Summary);
    }

    [Fact]
    public void Wave9_HedtPurleyMemoryOcRecipe_UnlocksAndTunesRmtAndScrub()
    {
        var engine = new UefiFirmwareEngine();
        var recipe = new HedtPurleyMemoryOcRecipe();

        byte[] hedtRom = BuildWave9SetupRom(
            varStoreName: "SocketMemoryConfig",
            varStoreGuid: UefiGuids.SocketMemoryConfigGuid,
            questions: [
                ("Rank Margin Tool", "RMT", ["Disabled", "Enabled"], true),
                ("Patrol Scrub", "Scrub", ["Enabled", "Disabled"], true),
                ("Command Timing", "CMD", ["Auto", "1N", "2N"], true),
            ]);
        var img = (UefiFirmwareImage)engine.Load(hedtRom, "c621_oc.rom", new ContainerInfo { PayloadLength = hedtRom.Length }, Codecs);
        var res = recipe.BuildPlan(img, new Dictionary<string, string>
        {
            ["Preset"] = "OcLatencyPreset",
            ["EnableRmt"] = "true",
            ["CommandTiming"] = "1N",
        });
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);

        var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "c621_oc_after.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, Codecs);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Rank Margin Tool").OptimalDefault);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Patrol Scrub").OptimalDefault); // Disabled is index 1
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Command Timing").OptimalDefault); // 1N is index 1

        // AMD ROM -> rejected
        byte[] amdRom = BuildWave9SetupRom("AmdCbsConfig", new Guid("B04535E3-3004-4946-9EB7-149428983053"), [("Rank Margin Tool", "RMT", ["Disabled", "Enabled"], true)]);
        var amdImg = (UefiFirmwareImage)engine.Load(amdRom, "amd.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        Assert.False(recipe.Preview(amdImg).IsApplicable);
    }

    [Fact]
    public void Wave9_AmdAgesaMemoryOcRecipe_EnforcesMcrPowerDownParity()
    {
        var engine = new UefiFirmwareEngine();
        var recipe = new AmdAgesaMemoryOcRecipe();

        byte[] amdRom = BuildWave9SetupRom(
            varStoreName: "AmdCbsConfig",
            varStoreGuid: new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            questions: [
                ("Memory Context Restore", "MCR", ["Disabled", "Enabled"], true),
                ("Power Down Enable", "PDE", ["Disabled", "Enabled"], true),
                ("TSME", "Transparent SME", ["Enabled", "Disabled"], true),
                ("UCLK DIV1 MODE", "UCLK", ["Auto", "UCLK=MEMCLK"], true),
                ("DDR5 Nitro Mode", "Nitro", ["Disabled", "Enabled"], true),
            ]);

        // 1. FastBootParitySafe -> BOTH MCR and Power Down Enable must be Enabled (1)
        var imgFast = (UefiFirmwareImage)engine.Load(amdRom, "am5_fast.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        var resFast = recipe.BuildPlan(imgFast, new Dictionary<string, string> { ["Preset"] = "FastBootParitySafe", ["EnforceMcrPowerDownParity"] = "true" });
        Assert.True(resFast.Success, resFast.Error);
        var builtFast = imgFast.Rebuild(resFast.Plan);
        Assert.True(builtFast.Success, builtFast.Error);
        var afterFast = (UefiFirmwareImage)engine.Load(builtFast.OutputBytes, "am5_fast_after.rom", new ContainerInfo { PayloadLength = builtFast.OutputBytes.Length }, Codecs);
        Assert.Equal(1L, afterFast.UefiSetup!.AllQuestions.First(q => q.Name == "Memory Context Restore").OptimalDefault);
        Assert.Equal(1L, afterFast.UefiSetup!.AllQuestions.First(q => q.Name == "Power Down Enable").OptimalDefault);

        // 2. TightLatency1to1 -> BOTH MCR & Power Down Disabled (0), TSME Disabled (1), UCLK=MEMCLK (1)
        var imgTight = (UefiFirmwareImage)engine.Load(amdRom, "am5_tight.rom", new ContainerInfo { PayloadLength = amdRom.Length }, Codecs);
        var resTight = recipe.BuildPlan(imgTight, new Dictionary<string, string> { ["Preset"] = "TightLatency1to1", ["DisableTsme"] = "true", ["EnforceMcrPowerDownParity"] = "true" });
        Assert.True(resTight.Success, resTight.Error);
        var builtTight = imgTight.Rebuild(resTight.Plan);
        Assert.True(builtTight.Success, builtTight.Error);
        var afterTight = (UefiFirmwareImage)engine.Load(builtTight.OutputBytes, "am5_tight_after.rom", new ContainerInfo { PayloadLength = builtTight.OutputBytes.Length }, Codecs);
        Assert.Equal(0L, afterTight.UefiSetup!.AllQuestions.First(q => q.Name == "Memory Context Restore").OptimalDefault);
        Assert.Equal(0L, afterTight.UefiSetup!.AllQuestions.First(q => q.Name == "Power Down Enable").OptimalDefault);
        Assert.Equal(1L, afterTight.UefiSetup!.AllQuestions.First(q => q.Name == "TSME").OptimalDefault);
        Assert.Equal(1L, afterTight.UefiSetup!.AllQuestions.First(q => q.Name == "UCLK DIV1 MODE").OptimalDefault);

        // 3. Intel ROM -> rejected
        byte[] intelRom = BuildWave9SetupRom("SaSetup", UefiGuids.AmiSetupVarGuid, [("Power Down Enable", "PDE", ["Disabled", "Enabled"], false)]);
        var intelImg = (UefiFirmwareImage)engine.Load(intelRom, "intel.rom", new ContainerInfo { PayloadLength = intelRom.Length }, Codecs);
        Assert.False(recipe.Preview(intelImg).IsApplicable);
    }

    [Fact]
    public void InsydeH2O_MultiModuleInnerFv_BindsPerModuleStringsAndIgnoresShell()
    {
        // Build a realistic InsydeH2O compressed inner FV containing:
        //  1. Shell (string-only en-US decoy that previously hijacked all Setup strings!)
        //  2. SetupUtilityApp (3935B0A1, 0 forms — previously aborted Step 1!)
        //  3. SetupUtility (FE3542FE) with "Advanced" and "Main" FormSets (both FormId=0x0001)
        //  4. CbsSetupDxeSSP ("AMD CBS", VarStore=AmdCbsConfig)
        //  5. AmdPbsSetupDxe ("AMD PBS Option", VarStore=AMD_PBS_SETUP)
        byte[] shellStrs = BuildWave9StringPkg(["%EShell> %N", "SimpleTextOut", "WinNTThunk"]);
        byte[] shellFfs = FfRebuilder.BuildFfsFile(new Guid("7C04A583-9E3E-4F1C-AD65-E05268D0B4D1"), 0x09, shellStrs, 0x10, "Shell");

        byte[] appFfs = FfRebuilder.BuildFfsFile(UefiGuids.InsydeSetupUtilityAppGuid, 0x09, new byte[64], 0x10, "SetupUtilityApp");

        // SetupUtility: emit "Advanced" first, "Main" second — adapter must order Main -> Advanced!
        byte[] suAdvPayload = BuildSingleFormSetBlob("Advanced", "SystemConfig", UefiGuids.InsydeSystemConfigGuid,
            [("IOMMU", "AMD IOMMU", ["Disabled", "Enabled"], true)]);
        byte[] suMainPayload = BuildSingleFormSetBlob("Main", "SystemConfig", UefiGuids.InsydeSystemConfigGuid,
            [("SATA Mode", "AHCI", ["AHCI", "RAID"], false)]);
        byte[] suCombined = new byte[suAdvPayload.Length + suMainPayload.Length];
        Buffer.BlockCopy(suAdvPayload, 0, suCombined, 0, suAdvPayload.Length);
        Buffer.BlockCopy(suMainPayload, 0, suCombined, suAdvPayload.Length, suMainPayload.Length);
        byte[] suFfs = FfRebuilder.BuildFfsFile(UefiGuids.InsydeSetupUtilityGuid, 0x07, suCombined, 0x10, "SetupUtility");

        byte[] cbsPayload = BuildSingleFormSetBlob("AMD CBS", "AmdCbsConfig", new Guid("B04535E3-3004-4946-9EB7-149428983053"),
            [("Precision Boost Overdrive", "PBO", ["Auto", "Enabled"], true)]);
        byte[] cbsFfs = FfRebuilder.BuildFfsFile(new Guid("8E38A88A-C267-4131-A8CD-C0BC80A24CB5"), 0x07, cbsPayload, 0x10, "CbsSetupDxeSSP");

        byte[] pbsPayload = BuildSingleFormSetBlob("AMD PBS Option", "AMD_PBS_SETUP", new Guid("A339D746-F678-49B3-9FC7-54CE0F9DF226"),
            [("IMC Fan Control", "Fan", ["Disabled", "Enabled"], true)]);
        byte[] pbsFfs = FfRebuilder.BuildFfsFile(new Guid("BBB77CB9-762D-436C-AC40-8EE4901C3446"), 0x07, pbsPayload, 0x10, "AmdPbsSetupDxe");

        byte[] innerFv = BuildCustomFv(0x10000, [shellFfs, appFfs, suFfs, cbsFfs, pbsFfs], erasePolarityOne: true);
        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(innerFv, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);

        // Wrap LZMA inner FV + $BVDT$ marker in outer FV
        int totalSec = 4 + 20 + lzma.Data.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF); sec[1] = (byte)((totalSec >> 8) & 0xFF); sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02;
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01);
        Buffer.BlockCopy(lzma.Data, 0, sec, 24, lzma.Data.Length);
        int ffsLen = 24 + sec.Length;
        byte[] fvImgFfs = new byte[ffsLen];
        new Guid("20BC8AC9-94D1-4208-AB28-5D673FD73486").TryWriteBytes(fvImgFfs.AsSpan(0, 16));
        fvImgFfs[18] = 0x0B;
        fvImgFfs[20] = (byte)(ffsLen & 0xFF); fvImgFfs[21] = (byte)((ffsLen >> 8) & 0xFF); fvImgFfs[22] = (byte)((ffsLen >> 16) & 0xFF);
        fvImgFfs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, fvImgFfs, 24, sec.Length);
        FfRebuilder.FileIcFix(fvImgFfs, 24, rule: 2);
        fvImgFfs[17] = 0xAA;

        byte[] bvdt = Encoding.ASCII.GetBytes("$BVDT$\0\0\0\005.22.10\0$1.07.07RTR2\0$NH50Ax\0");
        byte[] bvdtFfs = FfRebuilder.BuildFfsFile(new Guid("99999999-8888-7777-6666-555555555555"), 0x01, bvdt);
        byte[] rom = BuildCustomFv(0x10000, [fvImgFfs, bvdtFfs], erasePolarityOne: true);

        var det = FirmwareDetector.Detect(rom);
        var engine = new UefiFirmwareEngine();
        var img = (UefiFirmwareImage)engine.Load(rom, "nh50ax_synth.rom", det.Container, Codecs);

        Assert.Equal(FirmwareFamily.UefiInsydeH2O, img.Family);
        var setup = img.UefiSetup;
        Assert.NotNull(setup);
        Assert.Equal(4, setup!.Forms.Count);

        // Zero Shell strings may leak into Setup!
        Assert.False(setup.Forms.Any(f => f.Title.Contains("Shell", StringComparison.OrdinalIgnoreCase)));
        Assert.False(setup.AllQuestions.Any(q => q.Name.Contains("SimpleTextOut", StringComparison.OrdinalIgnoreCase)));

        // Exact ordered FormSet titles: Main -> Advanced -> AMD CBS -> AMD PBS Option
        Assert.Equal("Main", setup.Forms[0].Title);
        Assert.Equal("Advanced", setup.Forms[1].Title);
        Assert.Equal("AMD CBS", setup.Forms[2].Title);
        Assert.Equal("AMD PBS Option", setup.Forms[3].Title);
        Assert.Equal(4, setup.MenuEntries.Count);

        // Per-FormSet VarStore resolution must NOT collide across modules!
        var pboQ = setup.AllQuestions.First(q => q.Name == "Precision Boost Overdrive");
        var fanQ = setup.AllQuestions.First(q => q.Name == "IMC Fan Control");
        Assert.Equal("AmdCbsConfig", pboQ.VarRef!.VarStoreName);
        Assert.Equal("AMD_PBS_SETUP", fanQ.VarRef!.VarStoreName);

        // Editing AMD CBS question and rebuilding must persist cleanly inside the compressed inner FV
        Assert.True(setup.SetOptimalDefault(pboQ, 1L, out _));
        var plan = setup.BuildPatchPlan();
        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);

        var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "nh50ax_after.rom",
            FirmwareDetector.Detect(built.OutputBytes).Container, Codecs);
        Assert.Equal(1L, after.UefiSetup!.AllQuestions.First(q => q.Name == "Precision Boost Overdrive").OptimalDefault);
    }

    private static byte[] BuildWave9StringPkg(string[] strs)
    {
        using var sms = new MemoryStream();
        sms.Write(new byte[52]);
        foreach (var s in strs)
        {
            sms.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            sms.Write(u, 0, u.Length);
        }
        sms.WriteByte(0x00);
        sms.WriteByte(0x00);
        byte[] strPkg = sms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);
        return strPkg;
    }

    private static byte[] BuildSingleFormSetBlob(
        string formSetTitle,
        string varStoreName,
        Guid varStoreGuid,
        (string Name, string Help, string[] Options, bool Hidden)[] questions)
    {
        var strs = new List<string> { formSetTitle, formSetTitle };
        ushort AddStr(string s) { strs.Add(s); return (ushort)strs.Count; }

        using var fms = new MemoryStream();
        fms.Write(new byte[4]);

        byte[] fs = new byte[22];
        fs[0] = 0x0E; fs[1] = 0x80 | 22;
        varStoreGuid.TryWriteBytes(fs.AsSpan(2, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(20, 2), 1);
        fms.Write(fs);

        byte[] vsNameBytes = Encoding.ASCII.GetBytes(varStoreName + "\0");
        byte[] vs = new byte[22 + vsNameBytes.Length];
        vs[0] = 0x24; vs[1] = (byte)vs.Length;
        varStoreGuid.TryWriteBytes(vs.AsSpan(2, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(20, 2), 0x100);
        Buffer.BlockCopy(vsNameBytes, 0, vs, 22, vsNameBytes.Length);
        fms.Write(vs);

        fms.Write(new byte[] { 0x01, 0x86, 0x01, 0x00, 0x02, 0x00 }); // FORM FormId=1, Title=2

        for (int i = 0; i < questions.Length; i++)
        {
            var (qName, qHelp, opts, hidden) = questions[i];
            ushort pSid = AddStr(qName);
            ushort hSid = AddStr(qHelp);
            if (hidden) { fms.Write(new byte[] { 0x0A, 0x82, 0x46, 0x02 }); }
            byte[] qop = new byte[17];
            qop[0] = 0x05; qop[1] = 0x80 | 17;
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(2, 2), pSid);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(4, 2), hSid);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(6, 2), (ushort)(0x100 + i));
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(10, 2), (ushort)(0x10 + i));
            fms.Write(qop);
            for (int oi = 0; oi < opts.Length; oi++)
            {
                ushort oSid = AddStr(opts[oi]);
                byte[] oop = new byte[7];
                oop[0] = 0x09; oop[1] = 7;
                BinaryPrimitives.WriteUInt16LittleEndian(oop.AsSpan(2, 2), oSid);
                oop[4] = (byte)(oi == 0 ? 0x30 : 0x00);
                oop[5] = 0x00; oop[6] = (byte)oi;
                fms.Write(oop);
            }
            fms.Write(new byte[] { 0x29, 0x02 });
            if (hidden) fms.Write(new byte[] { 0x29, 0x02 });
        }

        fms.Write(new byte[] { 0x29, 0x02, 0x29, 0x02 });
        byte[] frmPkg = fms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);

        byte[] strPkg = BuildWave9StringPkg(strs.ToArray());
        byte[] blob = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, blob, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, blob, strPkg.Length, frmPkg.Length);
        return blob;
    }

    private static byte[] MakeSyntheticIntelMicrocode(uint cpuid, uint rev)
    {
        byte[] mc = new byte[2048];
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0, 4), 1);       // HeaderVersion = 1
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(4, 4), rev);     // UpdateRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(8, 4), 0x05152024u); // Date (MMDDYYYY BCD)
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(12, 4), cpuid);  // ProcessorSignature
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(20, 4), 1);      // LoaderRevision = 1
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(24, 4), 0x87);   // ProcessorFlags
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(28, 4), 2000);   // DataSize
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(32, 4), 2048);   // TotalSize
        uint sum = 0;
        for (int i = 0; i < mc.Length; i += 4)
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32LittleEndian(mc.AsSpan(i, 4)));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(16, 4), unchecked(0u - sum));
        return mc;
    }

    private static byte[] BuildWave9SetupRom(
        string varStoreName,
        Guid varStoreGuid,
        (string Name, string Help, string[] Options, bool Hidden)[] questions,
        byte[]? peDecoy = null,
        byte[][]? extraFfs = null)
    {
        var strs = new List<string> { "Wave9 Setup", "Main Form" };
        ushort AddStr(string s) { strs.Add(s); return (ushort)strs.Count; }

        using var fms = new MemoryStream();
        fms.Write(new byte[4]); // HII Form package header

        // FORM_SET (0x0E): 2B header + 20B data = 22B
        byte[] fs = new byte[22];
        fs[0] = 0x0E; fs[1] = 0x80 | 22;
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fs.AsSpan(2, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fs.AsSpan(20, 2), 1);
        fms.Write(fs);

        // VARSTORE (0x24)
        byte[] vsNameBytes = Encoding.ASCII.GetBytes(varStoreName + "\0");
        byte[] vs = new byte[22 + vsNameBytes.Length];
        vs[0] = 0x24; vs[1] = (byte)vs.Length;
        varStoreGuid.TryWriteBytes(vs.AsSpan(2, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(20, 2), 0x100);
        Buffer.BlockCopy(vsNameBytes, 0, vs, 22, vsNameBytes.Length);
        fms.Write(vs);

        // FORM (0x01)
        fms.Write(new byte[] { 0x01, 0x86, 0x01, 0x00, 0x02, 0x00 });

        for (int i = 0; i < questions.Length; i++)
        {
            var (qName, qHelp, opts, hidden) = questions[i];
            ushort pSid = AddStr(qName);
            ushort hSid = AddStr(qHelp);

            if (hidden)
            {
                fms.Write(new byte[] { 0x0A, 0x82 }); // SUPPRESS_IF
                fms.Write(new byte[] { 0x46, 0x02 }); // TRUE
            }

            // ONE_OF (0x05): 2B header + 15B data = 17B, scope=1
            byte[] qop = new byte[17];
            qop[0] = 0x05; qop[1] = 0x80 | 17;
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(2, 2), pSid);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(4, 2), hSid);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(6, 2), (ushort)(0x100 + i));
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(qop.AsSpan(10, 2), (ushort)(0x10 + i));
            qop[12] = 0x00; qop[13] = 0x00; qop[14] = 0x00;
            fms.Write(qop);

            for (int oi = 0; oi < opts.Length; oi++)
            {
                ushort oSid = AddStr(opts[oi]);
                byte flags = (byte)(oi == 0 ? 0x30 : 0x00); // Optimal+Failsafe = option 0
                byte[] oop = new byte[7];
                oop[0] = 0x09; oop[1] = 7;
                BinaryPrimitives.WriteUInt16LittleEndian(oop.AsSpan(2, 2), oSid);
                oop[4] = flags; oop[5] = 0x00; oop[6] = (byte)oi;
                fms.Write(oop);
            }
            fms.Write(new byte[] { 0x29, 0x02 }); // END ONE_OF
            if (hidden)
                fms.Write(new byte[] { 0x29, 0x02 }); // END SUPPRESS_IF
        }

        fms.Write(new byte[] { 0x29, 0x02 }); // END FORM
        fms.Write(new byte[] { 0x29, 0x02 }); // END FORM_SET
        byte[] frmPkg = fms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);

        // Build HII String package
        using var sms = new MemoryStream();
        sms.Write(new byte[52]);
        foreach (var s in strs)
        {
            sms.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            sms.Write(u, 0, u.Length);
        }
        sms.WriteByte(0x00);
        sms.WriteByte(0x00);
        byte[] strPkg = sms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);

        byte[] setupPayload = new byte[64 + strPkg.Length + frmPkg.Length];
        setupPayload[0] = (byte)'M'; setupPayload[1] = (byte)'Z';
        if (peDecoy != null) Buffer.BlockCopy(peDecoy, 0, setupPayload, 16, peDecoy.Length);
        Buffer.BlockCopy(strPkg, 0, setupPayload, 64, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, setupPayload, 64 + strPkg.Length, frmPkg.Length);

        var ffsList = new List<byte[]>
        {
            FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, setupPayload, 0x10, "Setup"),
        };
        if (extraFfs != null) ffsList.AddRange(extraFfs);

        int fvSize = 0x10000;
        return BuildCustomFv(fvSize, ffsList.ToArray(), erasePolarityOne: true);
    }
}

/// <summary>
/// Deterministic synthetic UEFI firmware builder for unit testing without proprietary vendor ROMs.
/// </summary>
internal static class SyntheticUefiBuilder
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    public static byte[] BuildSimpleUncompressedFvRom(out int fvOff, out int firstFileOff)
    {
        fvOff = 0;
        byte[] payload = new byte[64];
        Array.Fill(payload, (byte)0x55);
        byte[] f1 = FfRebuilder.BuildFfsFile(new Guid("12345678-1234-1234-1234-123456789ABC"), 0x07, payload, 0x10, "FirstDxe");
        firstFileOff = 0x48;
        return BuildFv(0x4000, new[] { f1 });
    }

    public static byte[] BuildAmiAptioRom(out int lzmaSecOff, out int tianoSecOff)
    {
        // 1. Build HII String + Form packages for AMI Setup (899407D7)
        byte[] strPkg = BuildHiiStringPackage("en-US", new[]
        {
            "Main FormSet",       // 1
            "Advanced",           // 2
            "CFG Lock",           // 3
            "MSR 0xE2 Lock",      // 4
            "Disabled",           // 5
            "Enabled",            // 6
            "Above 4G Decoding",  // 7
            "Enable >4G MMIO",    // 8
            "Hidden Debug Opt",   // 9
            "Help text",          // 10
        });

        var formSetGuid = new Guid("7B59104A-C00D-4158-87FF-F04D6396A915");
        byte[] frmPkg = BuildHiiFormPackage(formSetGuid);

        byte[] setupPayload = new byte[strPkg.Length + frmPkg.Length + 32];
        Buffer.BlockCopy(strPkg, 0, setupPayload, 16, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, setupPayload, 16 + strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, setupPayload, 0x10, "Setup");

        // 2. Build AMI SetupData (FE612B72) with a 54-byte record matching CFG Lock (Qid=0x0010, Psid=3, Hsid=4)
        byte[] sdRec = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(sdRec.AsSpan(0, 2), 0x0010); // Qid
        BinaryPrimitives.WriteUInt16LittleEndian(sdRec.AsSpan(12, 2), 0x2710); // PageId
        sdRec[16] = 0x00; // Access = Default
        BinaryPrimitives.WriteUInt16LittleEndian(sdRec.AsSpan(20, 2), 0x0004); // Hsid
        BinaryPrimitives.WriteUInt16LittleEndian(sdRec.AsSpan(48, 2), 0x0003); // Psid
        sdRec[52] = 0x01; // Failsafe = 1 (Enabled)
        sdRec[53] = 0x01; // Optimal = 1 (Enabled)
        byte[] setupDataFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupDataFfsGuid, 0x02, sdRec, 0x19, "SetupData");

        // 3. Build AMITSE (B1DA0ADF) with FormSet GUID Data4 + FormId 0x2710
        byte[] tseData = new byte[32];
        byte[] fsgBytes = formSetGuid.ToByteArray();
        Buffer.BlockCopy(fsgBytes, 8, tseData, 4, 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tseData.AsSpan(12, 2), 0x2710);
        byte[] tseFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiTseFfsGuid, 0x07, tseData, 0x10, "AMITSE");

        // 4. Build Inner DXE FV containing Setup, SetupData, AMITSE + free space for recipe injections
        byte[] innerFv = BuildFv(0x4000, new[] { setupFfs, setupDataFfs, tseFfs });
        // Prefix with 0x10 bytes (standard Z890 inner FV offset +0x10)
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)((innerBlob.Length) & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17; // FV_IMAGE
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);

        // 5. Compress Inner Blob into GUID-defined LZMA section
        var lzmaEnc = Codecs.GetRequired(CodecId.Lzma).Encode(innerBlob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(lzmaEnc.Success, lzmaEnc.Error);
        byte[] lzmaFfs = BuildGuidedSectionFfs(new Guid("22222222-3333-4444-5555-666666666666"), UefiGuids.LzmaGuidBytes, lzmaEnc.Data);

        // 6. Also build a GUIDed Tiano (AD8012A3) section to test TianoGuid decoding & ReEncodable!
        byte[] tianoPlain = Encoding.ASCII.GetBytes("Tiano GUIDed Section Payload Verification String " + new string('A', 256));
        var tianoEnc = Codecs.GetRequired(CodecId.Tiano).Encode(tianoPlain);
        Assert.True(tianoEnc.Success, tianoEnc.Error);
        byte[] tianoFfs = BuildGuidedSectionFfs(new Guid("33333333-4444-5555-6666-777777777777"), UefiGuids.TianoGuidBytes, tianoEnc.Data);

        // 7. Build AMI NVRAM FFS (CEF5B9A3) with NVAR "StdDefaults" (offset 0x3E = 0x01)
        byte[] nvarData = BuildAmiNvarEntry("StdDefaults", UefiGuids.AmiStdDefaultsGuid, 0x80, setOff: 0x3E, setVal: 0x01);
        byte[] nvramFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiNvramFfsGuid, 0x01, nvarData);

        // 8. Assemble outer FV (generous free space for gap/growth rebuilds)
        byte[] outerFv = BuildFv(0x10000, new[] { lzmaFfs, tianoFfs, nvramFfs });
        lzmaSecOff = 0x48 + 24;
        int f2Off = 0x48 + UefiGuids.Align8(lzmaFfs.Length);
        tianoSecOff = f2Off + 24;
        return outerFv;
    }

    public static byte[] BuildIntelMicrocodeRom(uint cpuid, byte rev, int size)
    {
        byte[] mc = new byte[size];
        mc[0] = 0x01; // HeaderVersion = 1
        mc[1] = rev;  // UpdateRevision
        mc[2] = 0x25; mc[3] = 0x20; // Date
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(4, 4), cpuid);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), 1); // LoaderRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), 0x01); // PlatformFlags
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 0x30); // DataStart = 0x30 (classic STRICT)
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), (uint)(size - 0x30));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), (uint)size);
        for (int i = 0x30; i < size; i++) mc[i] = (byte)((i + rev) & 0xFF);
        // Balance 32-bit zero-sum checksum at +0x08
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(8, 4), unchecked(0u - sum));

        byte[] mcFfs = FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, mc, useDataChecksum: true);
        byte[] rom = BuildFv(0x4000, new[] { mcFfs });

        // Place an Intel FIT table near the end of ROM pointing at mc @ 0x48 + 24
        int fitOff = rom.Length - 0x100;
        int mcRomOff = 0x48 + 24;
        "_FIT_   "u8.CopyTo(rom.AsSpan(fitOff, 8));
        rom[fitOff + 8] = 2; // 2 entries (header + 1 microcode)
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(fitOff + 12, 2), 0x0100);
        rom[fitOff + 14] = 0x80; // Type 0 + C_V = 1
        // Entry 1: Type 0x01 Microcode
        ulong mcPhys = 0x100000000UL - (ulong)(rom.Length - mcRomOff);
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(fitOff + 16, 8), mcPhys);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(fitOff + 28, 2), 0x0100);
        rom[fitOff + 30] = 0x01; // Type 0x01
        Checksums.FixSum8InPlace(rom.AsSpan(fitOff, 32), 15);
        // FIT pointer at ROM_END - 0x40
        uint fitPhys = (uint)(0x100000000UL - (ulong)(rom.Length - fitOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(rom.Length - 0x40, 4), fitPhys);

        return rom;
    }

    public static byte[] BuildIntelSdmV1MicrocodeRom(uint cpuid, uint rev, bool useDefault2KZeroSizes)
    {
        int size = 2048;
        byte[] mc = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x00, 4), 1u); // HeaderVersion = 1
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x04, 4), rev); // UpdateRevision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x08, 4), 0x05202025u); // Date BCD
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), cpuid); // ProcessorSignature
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 1u); // LoaderRevision = 1
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), 0x01u); // ProcessorFlags
        if (!useDefault2KZeroSizes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), 2000u);
            BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x20, 4), 2048u);
        }
        for (int i = 0x30; i < size; i++) mc[i] = (byte)((i * 3 + rev) & 0xFF);
        uint sum = Checksums.Sum32LE(mc);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), unchecked(0u - sum));

        byte[] mcFfs = FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, mc, useDataChecksum: true);
        return BuildFv(0x4000, new[] { mcFfs });
    }

    public static byte[] BuildAmdMicrocodeRom(ushort procRevId, uint patchId, out int bhdOff, out int bhdTotalBytes)
    {
        byte[] rom = BuildFv(0x4000, Array.Empty<byte[]>());
        bhdOff = 0x1000;
        int mpbOff = 0x1400;
        int mpbSize = 0x200;

        // Build MPB entry
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(mpbOff + 0, 4), 0x08152024u); // BCD date
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(mpbOff + 4, 4), patchId);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(mpbOff + 24, 2), procRevId);

        // Build $BHD directory header + 1 entry (Type 0x66)
        "$BHD"u8.CopyTo(rom.AsSpan(bhdOff, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bhdOff + 8, 4), 1); // 1 entry
        bhdTotalBytes = 16 + 24;
        int eo = bhdOff + 16;
        rom[eo] = 0x66; // Microcode Patch
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(eo + 4, 4), (uint)mpbSize);
        ulong addr = (1UL << 62) | (uint)mpbOff; // AddressMode 1 = physical SPI offset
        BinaryPrimitives.WriteUInt64LittleEndian(rom.AsSpan(eo + 8, 8), addr);

        uint f32 = Checksums.Fletcher32(rom.AsSpan(bhdOff + 8, bhdTotalBytes - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bhdOff + 4, 4), f32);
        return rom;
    }

    public static byte[] BuildInsydeH2ORom()
    {
        byte[] strPkg = BuildHiiStringPackage("en-US", new[] { "Insyde Setup", "Advanced", "CFG Lock", "Help", "Disabled", "Enabled" });
        byte[] frmPkg = BuildHiiFormPackage(new Guid("A04A27F4-DF00-4D42-B552-39511302113D"));

        // Valid minimal PE32 with a .text executable section (RawPtr=0x200, RawSize=0x100) containing
        // the Insyde tab-lock gate `83 F8 01 75 12` (cmp eax, 1; jne +0x12), followed by HII packages at 0x300.
        int textOff = 0x200;
        int textSize = 0x100;
        int hiiOff = textOff + textSize;
        byte[] suPayload = new byte[hiiOff + strPkg.Length + frmPkg.Length];
        suPayload[0] = (byte)'M'; suPayload[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(suPayload.AsSpan(0x3C, 4), 0x40); // e_lfanew
        // PE\0\0 header at 0x40
        suPayload[0x40] = (byte)'P'; suPayload[0x41] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(suPayload.AsSpan(0x46, 2), 1);    // NumberOfSections = 1
        BinaryPrimitives.WriteUInt16LittleEndian(suPayload.AsSpan(0x54, 2), 0x10); // SizeOfOptionalHeader = 0x10
        // Section header at 0x40 + 24 + 0x10 = 0x68
        int secHdr = 0x40 + 24 + 0x10;
        Encoding.ASCII.GetBytes(".text\0\0\0").CopyTo(suPayload, secHdr);
        BinaryPrimitives.WriteInt32LittleEndian(suPayload.AsSpan(secHdr + 16, 4), textSize); // SizeOfRawData
        BinaryPrimitives.WriteInt32LittleEndian(suPayload.AsSpan(secHdr + 20, 4), textOff);  // PointerToRawData
        BinaryPrimitives.WriteUInt32LittleEndian(suPayload.AsSpan(secHdr + 36, 4), 0x60000020u); // IMAGE_SCN_MEM_EXECUTE | CNT_CODE
        // Tab-lock bytes inside .text
        suPayload[textOff + 16] = 0x83; suPayload[textOff + 17] = 0xF8;
        suPayload[textOff + 18] = 0x01; suPayload[textOff + 19] = 0x75; suPayload[textOff + 20] = 0x12;

        Buffer.BlockCopy(strPkg, 0, suPayload, hiiOff, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, suPayload, hiiOff + strPkg.Length, frmPkg.Length);
        byte[] suFfs = FfRebuilder.BuildFfsFile(UefiGuids.InsydeSetupUtilityGuid, 0x07, suPayload, 0x10, "SetupUtility");

        // $BVDT$ raw FFS
        byte[] bvdt = Encoding.ASCII.GetBytes("$BVDT$\0\0\0\005.04.12\0V1.24\0AcerNitro5\0");
        byte[] bvdtFfs = FfRebuilder.BuildFfsFile(new Guid("99999999-8888-7777-6666-555555555555"), 0x01, bvdt);

        return BuildFv(0x6000, new[] { suFfs, bvdtFfs });
    }

    public static byte[] BuildGalleryImageRom()
    {
        byte[] jpeg = MakeMinimalJpeg(128, 64, extraPayloadBytes: 256);
        // AMI Gallery G-A record: [CC 00][idx=1][codec=04 JPEG][u32 size][jpeg]
        byte[] blob = new byte[64 + 8 + jpeg.Length + 64];
        int at = 32;
        blob[at] = 0xCC; blob[at + 1] = 0x00; blob[at + 2] = 0x01; blob[at + 3] = 0x04;
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(at + 4, 4), jpeg.Length);
        Buffer.BlockCopy(jpeg, 0, blob, at + 8, jpeg.Length);

        var lzma = Codecs.GetRequired(CodecId.Lzma).Encode(blob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lzma.Success, lzma.Error);
        byte[] secFfs = BuildGuidedSectionFfs(new Guid("77777777-6666-5555-4444-333333333333"), UefiGuids.LzmaGuidBytes, lzma.Data);
        return BuildFv(0x6000, new[] { secFfs });
    }

    public static byte[] MakeMinimalJpeg(int width, int height, int extraPayloadBytes)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0xFF, 0xD8 }); // SOI
        // SOF0 marker: FF C0, length=11 (00 0B), precision=8, H(BE16), W(BE16), comp=1, 1, 0x11, 0
        ms.Write(new byte[]
        {
            0xFF, 0xC0, 0x00, 0x0B, 0x08,
            (byte)(height >> 8), (byte)(height & 0xFF),
            (byte)(width >> 8), (byte)(width & 0xFF),
            0x01, 0x01, 0x11, 0x00,
        });
        if (extraPayloadBytes >= 4)
        {
            ms.Write(new byte[] { 0xFF, 0xFE, (byte)((extraPayloadBytes - 2) >> 8), (byte)((extraPayloadBytes - 2) & 0xFF) });
            ms.Write(new byte[extraPayloadBytes - 4]);
        }
        ms.Write(new byte[] { 0xFF, 0xD9 }); // EOI
        return ms.ToArray();
    }

    private static byte[] BuildGuidedSectionFfs(Guid ffsGuid, byte[] sectionGuidBytes, byte[] payload)
    {
        int totalSec = 4 + 20 + payload.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02; // EFI_SECTION_GUID_DEFINED
        Buffer.BlockCopy(sectionGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24); // DataOffset = 4 + 20
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01); // ProcessingRequired
        Buffer.BlockCopy(payload, 0, sec, 24, payload.Length);

        int ffsLen = 24 + sec.Length;
        byte[] ffs = new byte[ffsLen];
        ffsGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = 0x0B; // FV_IMAGE
        ffs[19] = 0x00;
        ffs[20] = (byte)(ffsLen & 0xFF);
        ffs[21] = (byte)((ffsLen >> 8) & 0xFF);
        ffs[22] = (byte)((ffsLen >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, ffs, 24, sec.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    private static byte[] BuildFv(int fvLen, byte[][] ffsFiles)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16); // ZeroVector
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu); // ERASE_POLARITY
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48); // HeaderLength
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0);    // Checksum
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0);    // ExtHeaderOffset
        fv[0x36] = 0;
        fv[0x37] = 0x02; // Revision 2
        // BlockMap: 1 entry + zero terminator
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x40, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x44, 4), 0);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);

        int p = 0x48;
        foreach (var f in ffsFiles)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static byte[] BuildHiiStringPackage(string lang, string[] strings)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]); // 4B package hdr + 48B string pkg hdr
        foreach (var s in strings)
        {
            ms.WriteByte(0x14); // SIBT_STRING_UCS2
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            ms.Write(u, 0, u.Length);
        }
        ms.WriteByte(0x00); // SIBT_END
        ms.WriteByte(0x00); // ensure trailing 00 00
        byte[] pkg = ms.ToArray();
        uint hdrWord = (0x04u << 24) | (uint)pkg.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), hdrWord);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(4, 4), 0x34); // HdrSize = 0x34
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(8, 4), 0x34); // StringInfoOffset
        byte[] langBytes = Encoding.ASCII.GetBytes(lang.PadRight(5)[..5]);
        Buffer.BlockCopy(langBytes, 0, pkg, 46, 5);
        pkg[51] = 0x00;
        return pkg;
    }

    private static byte[] BuildHiiFormPackage(Guid formSetGuid)
    {
        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            int len = 2 + (data?.Length ?? 0);
            ops.WriteByte(code);
            ops.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        // FormSet (0x0E, scoped)
        var fsData = new byte[20];
        formSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 1); // Title
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 1); // Help
        Emit(0x0E, true, fsData);

        // VarStore (0x24): CpuSetup, id=1, size=0x80
        byte[] vsName = Encoding.ASCII.GetBytes("CpuSetup\0");
        byte[] vsData = new byte[20 + vsName.Length];
        new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), 0x0080);
        Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
        Emit(0x24, false, vsData);

        // VarStoreEfi (0x26): Setup, id=2, size=0x80
        byte[] efiName = Encoding.ASCII.GetBytes("Setup\0");
        byte[] efiVs = new byte[24 + efiName.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(efiVs.AsSpan(0, 2), 0x0002);
        UefiGuids.AmiSetupVarGuid.TryWriteBytes(efiVs.AsSpan(2, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(efiVs.AsSpan(18, 4), 0x07);
        BinaryPrimitives.WriteUInt16LittleEndian(efiVs.AsSpan(22, 2), 0x0080);
        Buffer.BlockCopy(efiName, 0, efiVs, 24, efiName.Length);
        Emit(0x26, false, efiVs);

        // Form 0x2710 "Advanced"
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        // SuppressIf (0x0A) + True (0x46) wrapping CFG Lock OneOf (Qid=0x0010, VsId=1, VarOff=0x3E)
        Emit(0x0A, true);
        Emit(0x46, false);
        Emit(0x05, true, BuildOneOfData(psid: 3, hsid: 4, qid: 0x0010, vsid: 1, varOff: 0x3E));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 }); // Disabled = 0
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x01 }); // Enabled = 1 (Opt+Mfg Default)
        Emit(0x29, false); // End OneOf
        Emit(0x29, false); // End SuppressIf

        // GrayOutIf (0x19) + True (0x46) wrapping Above 4G Decoding OneOf (Qid=0x0011, VsId=2, VarOff=0x10)
        Emit(0x19, true);
        Emit(0x46, false);
        Emit(0x05, true, BuildOneOfData(psid: 7, hsid: 8, qid: 0x0011, vsid: 2, varOff: 0x10));
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x30, 0x00, 0x00 }); // Disabled = 0 (default)
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x00, 0x00, 0x01 }); // Enabled = 1
        Emit(0x29, false); // End OneOf
        Emit(0x29, false); // End GrayOutIf

        // DisableIf (0x1E) + True (0x46) wrapping CheckBox (Qid=0x0012, VsId=2, VarOff=0x12)
        Emit(0x1E, true);
        Emit(0x46, false);
        Emit(0x06, true, new byte[] { 0x09, 0x00, 0x0A, 0x00, 0x12, 0x00, 0x02, 0x00, 0x12, 0x00, 0x00, 0x00 });
        Emit(0x29, false); // End CheckBox
        Emit(0x29, false); // End DisableIf

        Emit(0x29, false); // End Form
        Emit(0x29, false); // End FormSet

        byte[] body = ops.ToArray();
        byte[] pkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
        Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
        return pkg;
    }

    private static byte[] BuildOneOfData(ushort psid, ushort hsid, ushort qid, ushort vsid, ushort varOff)
    {
        byte[] d = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), psid);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hsid);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
        d[10] = 0x00; // QFlags
        d[11] = 0x00; // Flags (u8 width)
        d[12] = 0x00; d[13] = 0x01; d[14] = 0x00; // min=0, max=1, step=0
        return d;
    }

    private static byte[] BuildAmiNvarEntry(string name, Guid guid, int dataLen, int setOff, byte setVal)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        int totalSize = 10 + 16 + nameBytes.Length + dataLen;
        byte[] buf = new byte[totalSize];
        "NVAR"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)totalSize);
        buf[6] = 0xFF; buf[7] = 0xFF; buf[8] = 0xFF; // Next = 0xFFFFFF (active)
        buf[9] = 0x80 | 0x04 | 0x02; // Valid | LocalGuid | AsciiName
        guid.TryWriteBytes(buf.AsSpan(10, 16));
        Buffer.BlockCopy(nameBytes, 0, buf, 26, nameBytes.Length);
        int dataStart = 26 + nameBytes.Length;
        buf[dataStart + setOff] = setVal;
        return buf;
    }
}
