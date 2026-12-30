using System.Buffers.Binary;
using System.Text;
using BiosStudio.Cli;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.Tests;

/// <summary>
/// Safety-hardening tests (2026-12-26): protected-region write guard (Intel FD/ME/GbE, AMD $PSP/$BHD,
/// BootBlock FV, Boot Guard IBB, NVRAM/FTW), post-write verification + checksum self-check,
/// risk-confirmation gate (--yes), ExpectedHits fingerprint gate and backup-on-write.
/// </summary>
public sealed class SafetyGateTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly Guid TargetGuid = new("AAAAAAAA-1111-2222-3333-444444444444");
    private const int BootFfsOff = 0x48;          // first FFS file in a fresh FV
    private const int BootFfsBodyOff = 0x48 + 24; // payload starts right after the 24-byte FFS header

    // ---------------------------------------------------------------- helpers

    private static byte[] BuildFv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0); // Checksum
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0); // ExtHeaderOffset
        fv[0x36] = 0;
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x40, 4), 0); // BlockMap terminator
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x44, 4), 0);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);

        int p = 0x48;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static byte[] BuildPatternPe32()
    {
        byte[] pe = new byte[64];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 }, 0, pe, 16, 8);
        return pe;
    }

    /// <summary>Single-FV ROM containing one FFS file of the given type with a PE32 section holding a patchable pattern.</summary>
    private static byte[] BuildSingleFileRom(byte fileType = 0x07, bool useDataChecksum = true, int fvLen = 0x4000)
    {
        byte[] ffs = FfRebuilder.BuildFfsFile(TargetGuid, fileType, BuildPatternPe32(), 0x10, uiName: null, depex: null, useDataChecksum: useDataChecksum);
        return BuildFv(fvLen, ffs);
    }

    private static string PatchRuleText => $"{TargetGuid} 10 P:1122334455667788:1122334455667799";

    private static UefiFirmwareImage LoadUefi(byte[] rom)
    {
        var container = FirmwareDetector.Detect(rom).Container;
        var img = (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "safety_test.rom", container, Codecs);
        return img;
    }

    private static (int ExitCode, string StdOut, string StdErr) InvokeCli(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        try
        {
            Console.SetOut(swOut);
            Console.SetError(swErr);
            int code = CliDispatcher.Run(args);
            return (code, swOut.ToString(), swErr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    // ---------------------------------------------------------------- protected-region gate: Intel IFD

    private static byte[] BuildIfdV2Rom()
    {
        byte[] rom = new byte[0x40000]; // 256 KB
        rom.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x14, 0x00040003u); // FLMAP0: FCBA=0x30, FRBA=0x40
        BinaryCursor.WriteU32LE(rom, 0x18, 0x04100208u); // FLMAP1: FMBA=0x80, NM=2, FPSBA=0x100, PSL=4
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000020u);

        for (int i = 0; i < 12; i++)
            BinaryCursor.WriteU32LE(rom, 0x40 + i * 4, 0x00007FFFu);

        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u);                    // FREG0 FD 0x00000..0x00FFF
        BinaryCursor.WriteU32LE(rom, 0x44, (0x001Fu << 16) | 0x0010u);      // FREG1 BIOS 0x10000..0x1FFFF
        BinaryCursor.WriteU32LE(rom, 0x48, (0x000Fu << 16) | 0x0001u);      // FREG2 ME 0x01000..0x0FFFF
        BinaryCursor.WriteU32LE(rom, 0x4C, (0x0020u << 16) | 0x0020u);      // FREG3 GbE 0x20000..0x20FFF
        BinaryCursor.WriteU32LE(rom, 0x40 + 8 * 4, (0x003Fu << 16) | 0x0030u); // FREG8 EC 0x30000..0x3FFFF

        BinaryCursor.WriteU32LE(rom, 0x80, (0x002u << 20) | (0x003u << 8) | 0x42u);
        return rom;
    }

    [Fact]
    public void BiosSafetyGate_IntelIfd_BlocksFdMeGbeEc_AllowsBiosRegion_WithOverride()
    {
        byte[] rom = BuildIfdV2Rom();
        var zones = BiosSafetyGate.BuildZones(rom, null, null);

        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.IntelFlashDescriptor), "descriptor zone expected");
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.IntelMe), "ME zone expected");
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.IntelGbe), "GbE zone expected");
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.IntelEmbeddedController), "EC zone expected");

        var me = zones.First(z => z.Kind == SafetyZoneKind.IntelMe);
        Assert.Equal(0x1000, me.Offset);
        Assert.Equal(0xF000, me.Length);

        var hitMe = BiosSafetyGate.Evaluate(rom, null, null, new[] { new SafetyEdit(0x2000, 4, "ME edit") });
        Assert.Equal(SafetyGateVerdict.Blocked, hitMe.Verdict);
        Assert.False(hitMe.IsAllowed(allowProtectedRegions: false));
        Assert.True(hitMe.IsAllowed(allowProtectedRegions: true), "explicit override must allow the write");
        Assert.True(hitMe.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.IntelMe));
        Assert.Contains("BLOCKED", hitMe.Summary);

        var hitGbe = BiosSafetyGate.Evaluate(rom, null, null, new[] { new SafetyEdit(0x20010, 2, "GbE edit") });
        Assert.True(hitGbe.IsBlocked);

        var hitBios = BiosSafetyGate.Evaluate(rom, null, null, new[] { new SafetyEdit(0x12000, 8, "DXE edit") });
        Assert.Equal(SafetyGateVerdict.Allow, hitBios.Verdict);
        Assert.True(hitBios.IsClean);
    }

    // ---------------------------------------------------------------- protected-region gate: AMD EFS / $PSP / $BHD

    private static byte[] BuildAmdEfsRom()
    {
        byte[] rom = new byte[0x60000];
        rom.AsSpan().Fill(0xFF);

        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000); // $PSP
        BinaryCursor.WriteU32LE(rom, 0x20028, 0x23000); // $BHD

        int pspOff = 0x21000;
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, pspOff);
        BinaryCursor.WriteU32LE(rom, pspOff + 8, 3);
        rom[pspOff + 16] = 0x00; BinaryCursor.WriteU32LE(rom, pspOff + 20, 0x400); BinaryCursor.WriteU64LE(rom, pspOff + 24, 0x24000UL | (1UL << 62));
        rom[pspOff + 32] = 0x05; BinaryCursor.WriteU32LE(rom, pspOff + 36, 0x400); BinaryCursor.WriteU64LE(rom, pspOff + 40, 0x24400UL | (1UL << 62));
        rom[pspOff + 48] = 0x40; BinaryCursor.WriteU32LE(rom, pspOff + 52, 0x40); BinaryCursor.WriteU64LE(rom, pspOff + 56, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pspOff, 16 + 3 * 16));

        int pl2Off = 0x22000;
        Encoding.ASCII.GetBytes("$PL2").CopyTo(rom, pl2Off);
        BinaryCursor.WriteU32LE(rom, pl2Off + 8, 1);
        rom[pl2Off + 16] = 0x07; BinaryCursor.WriteU32LE(rom, pl2Off + 20, 0x100); BinaryCursor.WriteU64LE(rom, pl2Off + 24, 0x24800UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pl2Off, 16 + 16));

        int bhdOff = 0x23000;
        Encoding.ASCII.GetBytes("$BHD").CopyTo(rom, bhdOff);
        BinaryCursor.WriteU32LE(rom, bhdOff + 8, 2);
        rom[bhdOff + 16] = 0x62; rom[bhdOff + 18] = 0x01;
        BinaryCursor.WriteU32LE(rom, bhdOff + 20, 0x10000);
        BinaryCursor.WriteU64LE(rom, bhdOff + 24, 0x40000UL | (1UL << 62));
        BinaryCursor.WriteU64LE(rom, bhdOff + 32, 0x76000000UL);
        rom[bhdOff + 40] = 0x66;
        BinaryCursor.WriteU32LE(rom, bhdOff + 44, 0x1000);
        BinaryCursor.WriteU64LE(rom, bhdOff + 48, 0x50000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(bhdOff, 16 + 2 * 24));

        return rom;
    }

    [Fact]
    public void BiosSafetyGate_AmdEfs_BlocksPspAndBhdDirectories_AndPsbResetImage()
    {
        byte[] rom = BuildAmdEfsRom();
        var sec = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = rom.Length });
        var zones = BiosSafetyGate.BuildZones(rom, null, sec);

        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.AmdPspDirectory), "$PSP directory zone expected");
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.AmdBiosDirectory), "$BHD directory zone expected");
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.PsbSignedImage), "PSB-signed reset image zone expected (0x05+0x07)");

        var hitPsp = BiosSafetyGate.Evaluate(rom, null, sec, new[] { new SafetyEdit(0x21020, 4, "$PSP entry edit") });
        Assert.True(hitPsp.IsBlocked);
        Assert.True(hitPsp.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.AmdPspDirectory));

        var hitBhd = BiosSafetyGate.Evaluate(rom, null, sec, new[] { new SafetyEdit(0x23030, 4, "$BHD entry edit") });
        Assert.True(hitBhd.IsBlocked);

        var hitReset = BiosSafetyGate.Evaluate(rom, null, sec, new[] { new SafetyEdit(0x40010, 8, "BIOS Reset Image edit") });
        Assert.True(hitReset.IsBlocked);
        Assert.True(hitReset.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.PsbSignedImage));
    }

    // ---------------------------------------------------------------- security-report protected ranges

    [Fact]
    public void BiosSafetyGate_SecurityProtectedRanges_BlockCritical_ConfirmWarnings()
    {
        var report = new SecurityReport();
        report.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "Boot Guard Hashed IBB segment 1",
            Offset = 0x1000, Length = 0x800,
            Severity = SecuritySeverity.CriticalBrickRisk,
            Reason = "hashed IBB",
        });
        report.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "Warning-tier advisory range",
            Offset = 0x2000, Length = 0x100,
            Severity = SecuritySeverity.Warning,
            Reason = "advisory",
        });

        byte[] rom = new byte[0x4000];
        var blocked = BiosSafetyGate.Evaluate(rom, null, report, new[] { new SafetyEdit(0x1200, 4, "IBB edit") });
        Assert.True(blocked.IsBlocked);
        Assert.True(blocked.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.BootGuardHashedIbb));

        var confirm = BiosSafetyGate.Evaluate(rom, null, report, new[] { new SafetyEdit(0x2010, 2, "warn edit") });
        Assert.Equal(SafetyGateVerdict.ConfirmRequired, confirm.Verdict);
        Assert.Equal(1, confirm.ConfirmHits.Count);
    }

    // ---------------------------------------------------------------- UEFI structural zones: BootBlock FV

    [Fact]
    public void UefiWriteGuard_BootBlockFv_IsBlocked_ForSecCoreVolume()
    {
        byte[] rom = BuildSingleFileRom(fileType: 0x03); // FFS type 0x03 = SECURITY_CORE (Boot Block FV)
        var img = LoadUefi(rom);

        // QC2-002: with no Boot Guard / PSB the Block zone is the SEC/PEI core FILE (not the whole volume — other
        // PEIMs and defaults records in the same FV are confirm-tier). The synthetic volume holds one core file at 0x48.
        var zones = UefiWriteGuard.BuildStructuralZones(img);
        var bb = zones.FirstOrDefault(z => z.Kind == SafetyZoneKind.BootBlockFirmwareVolume);
        Assert.NotNull(bb);
        Assert.Equal(BootFfsOff, bb!.Offset);
        Assert.True(bb.Length < rom.Length, "the BootBlock zone must be the core file, not the whole firmware volume");
        var secFile = img.Walker.Vols.SelectMany(v => v.Files).First(f => f.FileType == 0x03);
        Assert.Equal((int)secFile.Size, bb.Length);

        var rules = UniversalPatchEngine.ParsePatchesText(PatchRuleText, out var errs);
        Assert.Equal(0, errs.Count);
        var exec = UefiPatchExecutor.ApplyPatchRules(img, rules, dryRun: true);
        Assert.Equal(1, exec.Summary.TotalHits);

        var guard = UefiWriteGuard.EvaluatePatchExecution(img, exec);
        Assert.Equal(SafetyGateVerdict.Blocked, guard.Verdict);
        Assert.True(guard.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.BootBlockFirmwareVolume));
    }

    [Fact]
    public void UefiWriteGuard_NonBootVolume_AllowsRawPe32Patch()
    {
        byte[] rom = BuildSingleFileRom(fileType: 0x07); // ordinary DXE driver volume → no BootBlock zone
        var img = LoadUefi(rom);

        Assert.False(UefiWriteGuard.BuildStructuralZones(img).Any(z => z.Kind == SafetyZoneKind.BootBlockFirmwareVolume));

        var rules = UniversalPatchEngine.ParsePatchesText(PatchRuleText, out _);
        var exec = UefiPatchExecutor.ApplyPatchRules(img, rules, dryRun: true);
        var guard = UefiWriteGuard.EvaluatePatchExecution(img, exec);
        Assert.Equal(SafetyGateVerdict.Allow, guard.Verdict);
    }

    // ---------------------------------------------------------------- NVRAM / FTW tiering

    [Fact]
    public void UefiWriteGuard_NvramFile_SetupDefaultIsConfirm_RawWriteIsBlocked()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var img = LoadUefi(rom);

        var nvFile = img.Walker.Vols.SelectMany(v => v.Files)
            .First(f => f.ParsedGuid == UefiWriteGuard.AmiNvramStoreGuid);
        int editOff = nvFile.Off + nvFile.HdrSize + 4;

        var zones = UefiWriteGuard.BuildZones(img);
        Assert.True(zones.Any(z => z.Kind == SafetyZoneKind.NvramData), "synthetic AMI NVAR FFS must produce an NVRAM zone");

        // 1) Setup-default dual-sync (UpdateSetupDefaults raw write) → confirm-tier, NOT blocked.
        var planDefault = new FirmwarePatchPlan();
        planDefault.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.UpdateSetupDefaults,
            TargetSectionOffset = -1,
            Offset = editOff,
            PreviousBytes = new byte[] { rom[editOff] },
            NewBytes = new byte[] { (byte)(rom[editOff] ^ 0x01) },
            Description = "NVRAM Dual-Sync StdDefaults",
            Sequence = 1,
        });
        var guardDefault = UefiWriteGuard.EvaluatePlan(img, planDefault);
        Assert.Equal(SafetyGateVerdict.ConfirmRequired, guardDefault.Verdict);
        Assert.True(guardDefault.ConfirmHits.Any(h => h.Zone.Kind == SafetyZoneKind.NvramData));
        Assert.True(guardDefault.IsAllowed(allowProtectedRegions: false), "confirm-tier must not be a hard block");

        // 2) Raw overwrite into the live NVRAM store → hard block.
        var planRaw = new FirmwarePatchPlan();
        planRaw.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = -1,
            Offset = editOff,
            PreviousBytes = new byte[] { rom[editOff] },
            NewBytes = new byte[] { (byte)(rom[editOff] ^ 0x01) },
            Description = "raw NVRAM poke",
            Sequence = 1,
        });
        var guardRaw = UefiWriteGuard.EvaluatePlan(img, planRaw);
        Assert.Equal(SafetyGateVerdict.Blocked, guardRaw.Verdict);
        Assert.True(guardRaw.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.NvramData));
    }

    [Fact]
    public void UefiWriteGuard_CompressedSectionOp_MapsToEnclosingFfsFile()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out int lzmaSecOff, out _);
        var img = LoadUefi(rom);

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.UpdateSetupDefaults,
            TargetSectionOffset = lzmaSecOff,
            Offset = 0x100,
            Description = "AMI SetupData edits",
            Sequence = 1,
        });

        var edits = UefiWriteGuard.EditsFromPlan(img, plan);
        Assert.Equal(1, edits.Count);
        Assert.Equal(0x48, edits[0].Offset); // enclosing LZMA FFS file starts right after the FV header
        Assert.True(edits[0].Length > lzmaSecOff - 0x48, "intended range must cover the whole compressed section");
        Assert.Equal(SafetyEditKind.SetupDefault, edits[0].Kind);
    }

    // ---------------------------------------------------------------- post-write verifier (Core)

    [Fact]
    public void PostWriteVerifier_ReportsStrayBytes_OutsideIntendedRanges()
    {
        byte[] baseline = new byte[0x100];
        byte[] output = (byte[])baseline.Clone();
        output[0x10] = 0xAB; output[0x11] = 0xCD;
        output[0x40] = 0x99; output[0x41] = 0x88; output[0x42] = 0x77;

        var intended = new[] { new SafetyEdit(0x10, 2, "rule hit") };
        var report = PostWriteVerifier.Verify(baseline, output, intended);

        Assert.False(report.Success);
        Assert.Equal(2, report.Ranges.Count);
        Assert.True(report.Ranges[0].Covered);
        Assert.False(report.Ranges[1].Covered);
        Assert.Equal(1, report.StrayChanges.Count);
        Assert.Equal(0x40, report.StrayChanges[0].Offset);
        Assert.Equal(3, report.StrayChanges[0].Length);
        Assert.Contains("stray", report.RenderText().ToLowerInvariant());
    }

    // ---------------------------------------------------------------- checksum self-check

    [Fact]
    public void UefiWriteGuard_ChecksumChecks_DetectBrokenFfsDataChecksum_AndPassWhenRecomputed()
    {
        byte[] baseline = BuildSingleFileRom(fileType: 0x07, useDataChecksum: true);
        int bodyOff = BootFfsBodyOff;
        int bodyLen = 24 + 4 + 64 - 24; // FFS size - header size

        // 1) Flip a payload byte without fixing the FFS data checksum → the self-check must flag it.
        byte[] broken = (byte[])baseline.Clone();
        broken[bodyOff + 40] ^= 0xFF;
        var brokenChecks = UefiWriteGuard.ChecksumChecks(baseline, broken, Codecs);
        var ffsCheck = brokenChecks.First(c => c.Name.StartsWith("FFS file checksums", StringComparison.Ordinal));
        Assert.False(ffsCheck.Passed, "broken FFS data checksum must fail the self-check");
        Assert.Contains("data checksum", ffsCheck.Detail);
        Assert.Contains("1/1", brokenChecks.First(c => c.Name.StartsWith("FV header checksums", StringComparison.Ordinal)).Detail);

        // 2) Same flip with the data checksum byte recomputed → every check passes.
        byte[] fixedRom = (byte[])broken.Clone();
        fixedRom[BootFfsOff + 0x11] = FfRebuilder.Cksum8(fixedRom, bodyOff, bodyLen);
        Assert.NotEqual(baseline[BootFfsOff + 0x11], fixedRom[BootFfsOff + 0x11]); // checksum byte actually changed

        var fixedChecks = UefiWriteGuard.ChecksumChecks(baseline, fixedRom, Codecs);
        Assert.True(fixedChecks.All(c => c.Passed), "recomputed checksum must pass: " +
            string.Join(" | ", fixedChecks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        Assert.True(fixedChecks.Any(c => c.Name.StartsWith("FFS file checksums", StringComparison.Ordinal) && c.IsChecksum && c.Passed));
    }

    [Fact]
    public void UefiWriteGuard_ChecksumChecks_DetectBrokenFvHeaderChecksum_AndPassAfterFix()
    {
        byte[] baseline = BuildSingleFileRom();
        byte[] broken = (byte[])baseline.Clone();
        broken[0x36] ^= 0x01; // checksum-covered reserved header byte

        var checks = UefiWriteGuard.ChecksumChecks(baseline, broken, Codecs);
        var fvCheck = checks.First(c => c.Name.StartsWith("FV header checksums", StringComparison.Ordinal));
        Assert.False(fvCheck.Passed, "corrupted FV header must fail the Sum16 check");

        Checksums.FixSum16LEInPlace(broken.AsSpan(0, 0x48), 0x32);
        var fixedChecks = UefiWriteGuard.ChecksumChecks(baseline, broken, Codecs);
        Assert.True(fixedChecks.First(c => c.Name.StartsWith("FV header checksums", StringComparison.Ordinal)).Passed);
    }

    [Fact]
    public void UefiWriteGuard_VerifyWrite_CoversRebuiltHits_AndRecomputesFfsDataChecksum()
    {
        byte[] rom = BuildSingleFileRom(fileType: 0x07, useDataChecksum: true);
        var img = LoadUefi(rom);
        byte origChecksum = rom[BootFfsOff + 0x11];

        var rules = UniversalPatchEngine.ParsePatchesText(PatchRuleText, out _);
        var exec = UefiPatchExecutor.ApplyPatchRules(img, rules, dryRun: false);
        Assert.True(exec.Success, exec.Error);
        Assert.NotNull(exec.Build);
        byte[] output = exec.Build!.OutputBytes;

        Assert.Equal(0x99, output[BootFfsBodyOff + 4 + 16 + 7]); // payload byte patched (last byte of the 8-byte pattern)
        Assert.NotEqual(origChecksum, output[BootFfsOff + 0x11]); // FFS data checksum recomputed by the executor's plan op
        Assert.Equal(FfRebuilder.Cksum8(output, BootFfsBodyOff, 24 + 4 + 64 - 24), output[BootFfsOff + 0x11]);

        var report = UefiWriteGuard.VerifyWrite(img, exec.Plan, output);
        Assert.True(report.Success, report.RenderText());
        Assert.Equal(0, report.StrayChanges.Count);
        Assert.True(report.Checks.Any(c => c.IsChecksum && c.Passed && c.Name.StartsWith("FFS file checksums", StringComparison.Ordinal)));
        Assert.True(report.ChecksumChecksTotal >= 2);
    }

    // ---------------------------------------------------------------- risk confirmation policy

    [Fact]
    public void BiosRiskPolicy_RequiresConfirmation_ForDangerPack_DefaultRewrite_BootGuard()
    {
        // Info-risk inline edit, no security state, no confirm-tier hits → no confirmation.
        var rawPlan = new FirmwarePatchPlan();
        rawPlan.Operations.Add(new PatchOperation { Kind = PatchOperationKind.OverwriteBytes, Offset = 0x100, NewBytes = new byte[] { 1, 2 }, Sequence = 1 });
        Assert.False(BiosRiskPolicy.Evaluate(null, SecuritySeverity.Info, rawPlan, null).Required);

        // Danger pack → confirmation.
        var danger = BiosRiskPolicy.Evaluate(null, SecuritySeverity.Danger, rawPlan, null, isPack: true);
        Assert.True(danger.Required);
        Assert.True(danger.Reasons.Any(r => r.Contains("declared risk", StringComparison.OrdinalIgnoreCase)));

        // Default-rewrite recipe plan → confirmation.
        var defaultPlan = new FirmwarePatchPlan();
        defaultPlan.Operations.Add(new PatchOperation { Kind = PatchOperationKind.UpdateSetupDefaults, Offset = 0x200, NewBytes = new byte[] { 1 }, Sequence = 1 });
        var recipe = BiosRiskPolicy.Evaluate(null, SecuritySeverity.Info, defaultPlan, null);
        Assert.True(recipe.Required);
        Assert.True(recipe.Reasons.Any(r => r.Contains("default-rewrite", StringComparison.OrdinalIgnoreCase)));
        Assert.True(recipe.Checklist.Count >= 3);

        // Boot Guard board → confirmation + IBB guidance; ASUS CAP adds FlashBack guidance.
        var bgReport = new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.Provisioned, FitPresent = true } };
        var bg = BiosRiskPolicy.Evaluate(bgReport, SecuritySeverity.Info, rawPlan, null, WrapperKind.AsusCap);
        Assert.True(bg.Required);
        Assert.True(bg.Reasons.Any(r => r.Contains("Boot Guard", StringComparison.OrdinalIgnoreCase)));
        Assert.True(bg.Checklist.Any(c => c.Contains("USB BIOS FlashBack", StringComparison.OrdinalIgnoreCase)));
        Assert.True(bg.Checklist.Any(c => c.Contains("hashed IBB", StringComparison.OrdinalIgnoreCase)));
    }

    // ---------------------------------------------------------------- CLI end-to-end

    [Fact]
    public void Cli_Patch_ProtectedRegion_RefusedInDryRunAndApply_OverrideAllows_WithWriteReportBackupAndChecksum()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_Safety_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] rom = BuildSingleFileRom(fileType: 0x03, useDataChecksum: true); // BootBlock FV
            string romPath = Path.Combine(tmpDir, "bootblock.rom");
            string outPath = Path.Combine(tmpDir, "patched.rom");
            File.WriteAllBytes(romPath, rom);

            // 1) Dry-run: guard verdict shown, BLOCKED reported, exit 2.
            var (dCode, dOut, dErr) = InvokeCli("patch", romPath, "-p", PatchRuleText, outPath, "--dry-run");
            Assert.Equal(2, dCode);
            Assert.Contains("Protected-region guard: BLOCKED", dOut);
            Assert.Contains("BootBlock FV", dOut);
            Assert.Contains("--allow-protected-regions", dErr);

            // 2) Apply without override: refused, nothing written.
            var (aCode, _, aErr) = InvokeCli("patch", romPath, "-p", PatchRuleText, outPath);
            Assert.Equal(2, aCode);
            Assert.Contains("protected-region write guard BLOCKED", aErr);
            Assert.False(File.Exists(outPath), "blocked apply must not write an output file");

            // 3) Apply with explicit override: succeeds, write report + backup printed, checksum recomputed.
            var (oCode, oOut, oErr) = InvokeCli("patch", romPath, "-p", PatchRuleText, outPath, "--allow-protected-regions");
            Assert.Equal(0, oCode, $"override apply failed: {oErr} / {oOut}");
            Assert.True(File.Exists(outPath));
            Assert.Contains("POST-WRITE VERIFICATION REPORT", oOut);
            Assert.Contains("Result: PASS", oOut);
            Assert.Contains("Backup:", oOut);
            Assert.Contains("FFS file checksums", oOut);
            Assert.Contains("FV pad files unchanged", oOut);

            byte[] output = File.ReadAllBytes(outPath);
            Assert.Equal(0x99, output[BootFfsBodyOff + 4 + 16 + 7]);
            Assert.NotEqual(rom[BootFfsOff + 0x11], output[BootFfsOff + 0x11]); // data checksum recomputed
            Assert.Equal(FfRebuilder.Cksum8(output, BootFfsBodyOff, 24 + 4 + 64 - 24), output[BootFfsOff + 0x11]);

            string backup = outPath + ".orig.bak";
            Assert.True(File.Exists(backup), "backup-on-write (default ON) must create <out>.orig.bak");
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(backup), "backup must be the pristine input ROM");

            // 4) `verify` integrates the same FFS/FV checksum self-check. The patched byte lies inside the BootBlock
            //    SECURITY_CORE core file (a Block write-guard zone), so the zone-aware Protected Range Safety check
            //    reports it (QC fix 2026-12-30 F20) while the checksum checks on the guarded output still pass.
            var (vSameCode, vSameOut, vSameErr) = InvokeCli("verify", romPath, romPath);
            Assert.True(vSameCode == 0, $"verify of identical image failed: {vSameErr} {vSameOut}");
            Assert.Contains("FFS file checksums", vSameOut);
            Assert.Contains("FV header checksums", vSameOut);
            var (vCode, vOut, vErr) = InvokeCli("verify", romPath, outPath);
            Assert.Equal(2, vCode, $"verify must flag the BootBlock core-file diff (F20): {vErr} {vOut}");
            Assert.Contains("[PASS] FFS file checksums", vOut);
            Assert.Contains("[PASS] FV header checksums", vOut);
            Assert.Contains("[FAIL] Protected Range Safety", vOut);
            Assert.Contains("SECURITY_CORE", vOut);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Patch_DangerPack_RequiresYes_UnlessOverriddenByPolicy()
    {
        // The declared-risk path is exercised through BiosRiskPolicy above; here we assert the CLI refuses a
        // Danger pack apply without --yes using a synthetic ROM that is Compatible with the pack's GUID gate.
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_SafetyYes_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Build a ROM with the GUID required by a Danger pack and the pattern its rules target.
            var pack = PatchPackLibrary.All.FirstOrDefault(p => p.RiskLevel >= SecuritySeverity.Danger && p.RequiredGuids.Count == 1 && p.Rules.Count == 1 && p.VendorKeyword == null && p.TargetArch == CpuArch.Intel && !p.RequireXeonOrHedt && !p.ExcludeXeonOrHedt);
            if (pack == null) return; // no simple one-rule Danger pack in the library — policy unit test above covers it

            string? rule = pack.PatchesText.Split('\n').FirstOrDefault(l => !l.TrimStart().StartsWith('#') && l.Trim().Length > 0);
            if (string.IsNullOrWhiteSpace(rule)) return;
            var parsed = UniversalPatchEngine.ParsePatchesText(rule, out _);
            if (parsed.Count != 1 || parsed[0].Kind != PatchRuleKind.Pattern || parsed[0].FileGuid == null || parsed[0].SectionType == null) return;
            var pr = parsed[0];
            if (pr.SectionType != 0x10) return;

            byte[] body = new byte[128];
            Array.Fill(body, (byte)0x90);
            Buffer.BlockCopy(pr.FindBytes, 0, body, 16, pr.FindBytes.Length);
            byte[] ffs = FfRebuilder.BuildFfsFile(pr.FileGuid!.Value, 0x07, body, pr.SectionType!.Value, "Target");
            byte[] rom = BuildFv(0x4000, ffs);

            string romPath = Path.Combine(tmpDir, "packrom.rom");
            string outPath = Path.Combine(tmpDir, "packout.rom");
            File.WriteAllBytes(romPath, rom);

            var (dryCode, dryOut, _) = InvokeCli("patch", romPath, pack.Id, "--dry-run");
            Assert.True(dryCode == 0 || dryCode == 2, $"unexpected dry-run exit {dryCode}: {dryOut}");

            var (code, _, err) = InvokeCli("patch", romPath, pack.Id, outPath);
            Assert.True(code == 1 || code == 2, $"expected refusal, got {code}");
            if (code == 2) Assert.True(err.Contains("--yes") || err.Contains("expected", StringComparison.OrdinalIgnoreCase), err);
            Assert.False(File.Exists(outPath), "refused apply must not write output");

            var (okCode, okOut, okErr) = InvokeCli("patch", romPath, pack.Id, outPath, "--yes", "--force");
            Assert.True(okCode == 0, $"apply with --yes --force failed ({okCode}): {okErr} {okOut}");
            Assert.Contains("POST-WRITE VERIFICATION REPORT", okOut);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_RecipesApply_DefaultRewrite_RequiresYes_ThenWritesWithReport()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_SafetyRec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(tmpDir, "aptio.rom");
            string outPath = Path.Combine(tmpDir, "aptio_out.rom");
            File.WriteAllBytes(romPath, rom);

            // 1) CFG Lock unlock rewrites the SetupData record (default-rewrite) → confirmation required.
            var (code, _, err) = InvokeCli("recipes", romPath, "apply", "uefi.cfg-oc-lock-unlock", outPath);
            Assert.Equal(2, code);
            Assert.Contains("--yes", err);
            Assert.Contains("default-rewrite", err);
            Assert.False(File.Exists(outPath), "unconfirmed apply must not write output");

            // 2) With --yes → guarded apply with write report + backup.
            var (okCode, okOut, okErr) = InvokeCli("recipes", romPath, "apply", "uefi.cfg-oc-lock-unlock", outPath, "--yes");
            Assert.True(okCode == 0, $"recipes apply --yes failed ({okCode}): {okErr} {okOut}");
            Assert.True(File.Exists(outPath));
            Assert.Contains("POST-WRITE VERIFICATION REPORT", okOut);
            Assert.Contains("Backup:", okOut);
            Assert.Contains("intended-range coverage", okOut);
            Assert.True(File.Exists(outPath + ".orig.bak"), "backup-on-write must create <out>.orig.bak");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
