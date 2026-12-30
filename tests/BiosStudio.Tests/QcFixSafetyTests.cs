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
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;
using BiosStudio.Engines.Uefi.Safety;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-27 safety QC round (full-qc-2026-12-26b.md):
///  - QC2-002: the Boot Block FV zone blocks only the SEC/PEI core files; other PEIMs / defaults records inside
///    the boot volume are confirm-tier unless Boot Guard / AMD PSB is provisioned (whole volume block);
///  - QC2-003: EditsFromPlan resolves a decoded/nested TargetSectionOffset to the outer ROM section's FFS file,
///    never to (TargetSectionOffset, NewBytes.Length), and reports unresolved targets;
///  - QC2-004: legacy families never get Intel IFD zones; a legacy pattern plan is a byte-level edit anchored on the
///    module's ROM slot; the legacy verifier gets a module-chain layout-shift window so a checksum-clean rebuild
///    passes;
///  - QC2-012: a requested backup that cannot be created is reported and refused unless --force / --no-backup;
///  - QC2-014: legacy pattern ops are not "structural" in the risk confirmation text;
///  - QC2-015: recipe Mode parameter is validated against the declared AllowedValues.
/// </summary>
public sealed class QcFixSafetyTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // ---------------------------------------------------------------- synthetic builders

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

    private static byte[] Concat(params byte[][] parts)
    {
        int n = parts.Sum(p => p.Length);
        byte[] r = new byte[n];
        int at = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, at, p.Length); at += p.Length; }
        return r;
    }

    private static byte[] PatternPe(int len = 64)
    {
        byte[] pe = new byte[len];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 }, 0, pe, 16, 8);
        return pe;
    }

    private static UefiFirmwareImage LoadUefi(byte[] rom)
    {
        var container = FirmwareDetector.Detect(rom).Container;
        return (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "qcfix_safety.rom", container, Codecs);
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

    private static string TempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"BiosStudio_{tag}_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------------------------------------------------------- QC2-002: Boot Block FV zones

    /// <summary>Boot FV (SEC core + PEI core + PEIM) followed by a normal DXE FV.</summary>
    private static byte[] BuildBootPlusNormalFvRom()
    {
        byte[] secCore = FfRebuilder.BuildFfsFile(new Guid("C5BC0719-4A23-4F6E-94DA-05FB6A0DFA9C"), 0x03, PatternPe(), 0x10, "SecCore");
        byte[] peiCore = FfRebuilder.BuildFfsFile(new Guid("52C05B14-0B98-496C-BC3B-04B50211D680"), 0x04, PatternPe(), 0x10, "PeiCore");
        byte[] peim = FfRebuilder.BuildFfsFile(new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F"), 0x06, PatternPe(), 0x10, "SiInitPreMemFsp");
        byte[] bootFv = BuildFv(0x8000, secCore, peiCore, peim);

        byte[] dxe = FfRebuilder.BuildFfsFile(new Guid("AAAAAAAA-1111-2222-3333-444444444444"), 0x07, PatternPe(), 0x10, "DxeDriver");
        byte[] normalFv = BuildFv(0x4000, dxe);
        return Concat(bootFv, normalFv);
    }

    [Fact]
    public void UefiWriteGuard_BootBlockFvZone_BlocksOnlySecPeiCoreFiles_NotTheWholeVolume()
    {
        byte[] rom = BuildBootPlusNormalFvRom();
        var img = LoadUefi(rom);
        Assert.True(img.Walker.Vols.Count >= 2, $"expected 2 firmware volumes, got {img.Walker.Vols.Count}");

        var zones = UefiWriteGuard.BuildStructuralZones(img);
        var bootVol = img.Walker.Vols.First(v => v.Files.Any(f => f.FileType is 0x03 or 0x04));
        int bootFvLen = bootVol.Vend - bootVol.Off;
        var coreZones = zones.Where(z => z.Kind == SafetyZoneKind.BootBlockFirmwareVolume).ToList();

        Assert.Equal(2, coreZones.Count);
        Assert.True(coreZones.All(z => z.Length < bootFvLen), "QC2-002: a BootBlockFirmwareVolume zone must not cover the whole FV when no Boot Guard / PSB is provisioned");
        Assert.True(coreZones.All(z => z.Length <= 0x1000), "core-file zones must be the SEC/PEI core files");

        var peimZone = zones.FirstOrDefault(z => z.Kind == SafetyZoneKind.BootBlockModule && z.Name.Contains("SiInitPreMemFsp", StringComparison.Ordinal));
        Assert.NotNull(peimZone);
        Assert.Equal(SafetyEnforcement.Confirm, peimZone!.Enforcement);
    }

    [Fact]
    public void UefiWriteGuard_PeimEditInPeiFv_IsConfirm_PeiCoreEditIsBlocked_DxeElsewhereIsAllowed()
    {
        byte[] rom = BuildBootPlusNormalFvRom();
        var img = LoadUefi(rom);

        var peim = img.Walker.Vols.SelectMany(v => v.Files).First(f => f.FileType == 0x06);
        var peiCore = img.Walker.Vols.SelectMany(v => v.Files).First(f => f.FileType == 0x04);
        var dxe = img.Walker.Vols.SelectMany(v => v.Files).First(f => f.FileType == 0x07 && f.Guid.StartsWith("AAAAAAAA", StringComparison.OrdinalIgnoreCase));

        FirmwarePatchPlan RawWrite(int off) // 1-byte byte-preserving edit
        {
            var p = new FirmwarePatchPlan();
            p.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = -1,
                Offset = off,
                PreviousBytes = new[] { rom[off] },
                NewBytes = new[] { (byte)(rom[off] ^ 0x01) },
                Description = "raw test poke",
                Sequence = 1,
            });
            return p;
        }

        // A PEIM (FSP) inside the PEI volume is an ordinary edit target: Confirmation, not a hard block.
        var gPeim = UefiWriteGuard.EvaluatePlan(img, RawWrite(peim.Off + peim.HdrSize + 8));
        Assert.Equal(SafetyGateVerdict.ConfirmRequired, gPeim.Verdict);
        Assert.True(gPeim.BlockedHits.Count == 0, "PEIM edit in the PEI FV must not be a hard block");
        Assert.True(gPeim.ConfirmHits.Any(h => h.Zone.Kind == SafetyZoneKind.BootBlockModule));
        Assert.True(gPeim.IsAllowed(allowProtectedRegions: false), "confirm-tier edits are allowed once confirmed");

        // The SEC/PEI core file itself stays refused.
        var gCore = UefiWriteGuard.EvaluatePlan(img, RawWrite(peiCore.Off + 0x20));
        Assert.Equal(SafetyGateVerdict.Blocked, gCore.Verdict);
        Assert.True(gCore.BlockedHits.Any(h => h.Zone.Kind == SafetyZoneKind.BootBlockFirmwareVolume));

        // An edit inside any non-Boot-Block volume is clean.
        var gDxe = UefiWriteGuard.EvaluatePlan(img, RawWrite(dxe.Off + dxe.HdrSize + 8));
        Assert.Equal(SafetyGateVerdict.Allow, gDxe.Verdict);
        Assert.Equal(0, gDxe.Hits.Count);
    }

    [Fact]
    public void UefiWriteGuard_HardwareRootOfTrust_SelectsWholeVolumeBlock()
    {
        Assert.False(UefiWriteGuard.HasHardwareRootOfTrust(null));
        Assert.False(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.NotPresent } }));
        Assert.False(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.MeasuredOnly } }));
        Assert.False(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.Provisioned, KeyManifestPlaceholder = true } }));
        Assert.True(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.Provisioned } }));
        Assert.True(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { BootGuard = new BootGuardStatus { Profile = BootGuardProfile.UnknownConfigured } }));
        Assert.True(UefiWriteGuard.HasHardwareRootOfTrust(new SecurityReport { AmdPsbSigned = true }));
    }

    // ---------------------------------------------------------------- QC2-003: nested TargetSectionOffset mapping

    private static byte[] Sec(int type, byte[] payload)
    {
        int total = 4 + payload.Length;
        byte[] sec = new byte[total];
        sec[0] = (byte)(total & 0xFF); sec[1] = (byte)((total >> 8) & 0xFF); sec[2] = (byte)((total >> 16) & 0xFF);
        sec[3] = (byte)type;
        Buffer.BlockCopy(payload, 0, sec, 4, payload.Length);
        return sec;
    }

    private static byte[] FreeformSection(Guid subType, byte[] body)
    {
        byte[] payload = new byte[16 + body.Length];
        subType.TryWriteBytes(payload.AsSpan(0, 16));
        Buffer.BlockCopy(body, 0, payload, 16, body.Length);
        return Sec(0x18, payload);
    }

    private static byte[] GuidedLzmaSection(byte[] plain)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        byte[] payload = new byte[20 + enc.Data.Length];
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, payload, 0, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(18, 2), 0x01);
        Buffer.BlockCopy(enc.Data, 0, payload, 20, enc.Data.Length);
        return Sec(0x02, payload);
    }

    /// <summary>
    /// Aptio V depth-2 layout: outer FFS (9E21FD93) → GUID_DEFINED [AMI-LZMA] → inner FV → AMITSE (B1DA0ADF)
    /// → GUID_DEFINED [AMI-LZMA] → section stream [PE32, 0x18 FE612B72 SetupData]. The SetupData target offset the
    /// adapter reports is the *inner* AMI-LZMA section offset in the decoded container buffer.
    /// </summary>
    private static byte[] BuildNestedAmitseSetupDataRom(out int containerFfsOff, out int containerFfsSize,
        out int amitseSectionOffsetInHost, out int setupDataBodyOffsetInStream, out byte[] amitseStream)
    {
        var dummy = new Guid("7B59104A-C00D-4158-87FF-F04D6396A915");
        byte[] setupData = new byte[128];
        for (int i = 16; i < setupData.Length; i++) setupData[i] = (byte)(0x40 + i);
        dummy.TryWriteBytes(setupData.AsSpan(0, 16));

        byte[] amitsePe = new byte[0x120];
        Array.Fill(amitsePe, (byte)0x90);
        byte[] peSection = Sec(0x10, amitsePe);
        byte[] sdSection = FreeformSection(UefiGuids.AmiSetupDataFfsGuid, setupData);
        amitseStream = Concat(peSection, sdSection);
        setupDataBodyOffsetInStream = peSection.Length + 4 + 16; // section header + sub-type GUID
        byte[] amitseInner = GuidedLzmaSection(amitseStream);
        byte[] amitseFfs = RawFfs(UefiGuids.AmiTseFfsGuid, 0x07, amitseInner);

        byte[] innerFv = BuildFv(0x4000, amitseFfs);
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)(innerBlob.Length & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17;
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);

        byte[] containerFfs = RawFfs(new Guid("9E21FD93-9C72-4C15-8C4B-E77F1DB2D792"), 0x0B, GuidedLzmaSection(innerBlob));
        containerFfsOff = 0x48;
        containerFfsSize = containerFfs.Length;
        // Host buffer for depth-2 entries is the inner FV (at 0x10 of the decoded container); AMITSE sits at 0x48
        // (after the FV header), its compressed section 24 bytes into the file.
        amitseSectionOffsetInHost = 0x10 + 0x48 + 24;
        return BuildFv(0x10000, containerFfs);
    }

    private static byte[] RawFfs(Guid guid, byte fileType, byte[] sectionStream)
    {
        int len = 24 + sectionStream.Length;
        byte[] ffs = new byte[len];
        guid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
        ffs[19] = 0x00;
        ffs[20] = (byte)(len & 0xFF); ffs[21] = (byte)((len >> 8) & 0xFF); ffs[22] = (byte)((len >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sectionStream, 0, ffs, 24, sectionStream.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    [Fact]
    public void UefiWriteGuard_NestedSetupDataTarget_MapsToOuterFfsFile_NeverToInnerOffsetOrBlobLength()
    {
        byte[] rom = BuildNestedAmitseSetupDataRom(out int containerOff, out int containerSize, out int innerSecOff,
            out int setupDataOff, out byte[] stream);
        var img = LoadUefi(rom);

        // The nested AMITSE AMI-LZMA section is reachable at the inner offset (depth 2 of the walker).
        var nested = img.Walker.EnumerateNestedSections();
        Assert.True(nested.Any(n => n.Depth >= 2 && n.HostSectionOffset == innerSecOff && n.OuterSectionOffset >= 0),
            "fixture: expected a depth-2 nested section behind an inner host section");

        // Plan op exactly like UefiSetupModel.BuildPatchPlan emits for the nested SetupData blob:
        //   TargetSectionOffset = inner AMITSE section offset (decoded-buffer coordinates)
        //   Offset             = offset of the 0x18 SetupData body inside that decoded buffer
        byte[] prev = stream.AsSpan(setupDataOff, 64).ToArray();
        byte[] next = (byte[])prev.Clone();
        next[20] ^= 0x01;

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.UpdateSetupDefaults,
            TargetSectionOffset = innerSecOff,
            Offset = setupDataOff,
            PreviousBytes = prev,
            NewBytes = next,
            Description = "AMI SetupData (FE612B72) edits (1)",
            Sequence = 1,
        });

        var edits = UefiWriteGuard.EditsFromPlan(img, plan, out var unresolved);
        Assert.Equal(0, unresolved.Count);
        Assert.Equal(1, edits.Count);

        var e = edits[0];
        Assert.Equal(SafetyEditKind.SetupDefault, e.Kind);
        Assert.Equal(containerOff, e.Offset);
        Assert.Equal(containerSize, e.Length);
        Assert.True(e.Offset != innerSecOff, "QC2-003: the inner decoded offset must not be treated as a ROM offset");
        Assert.True(e.Length != next.Length, "QC2-003: the (TargetSectionOffset, NewBytes.Length) fallback must be gone");
        // The mapped range lies inside the real outer container FFS file.
        var containerFile = img.Walker.Vols.SelectMany(v => v.Files).First(f => f.Off == containerOff);
        Assert.True(e.Offset >= containerFile.Off && e.Offset + e.Length <= containerFile.Off + containerFile.Size,
            "the intended range must lie inside the outer FFS file");
        Assert.Contains("nested", e.Label.ToLowerInvariant());
    }

    [Fact]
    public void UefiWriteGuard_UnresolvedSectionTarget_IsReportedAndFailsPostWriteCoverage()
    {
        byte[] rom = BuildFv(0x4000, FfRebuilder.BuildFfsFile(new Guid("AAAAAAAA-1111-2222-3333-444444444444"), 0x07, PatternPe(), 0x10, "Dxe"));
        var img = LoadUefi(rom);

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = 0x1234567, // no section / nested section / file anywhere near this
            Offset = 0,
            PreviousBytes = new byte[] { 0x11 },
            NewBytes = new byte[] { 0x22 },
            Description = "bogus target",
            Sequence = 1,
        });

        var edits = UefiWriteGuard.EditsFromPlan(img, plan, out var unresolved);
        Assert.Equal(1, unresolved.Count);
        Assert.Equal(1, edits.Count);
        Assert.Equal(0, edits[0].Offset);
        Assert.Equal(rom.Length, edits[0].Length);
        Assert.Contains("UNRESOLVED", edits[0].Label);

        // The post-write check must fail rather than accept "every byte is inside the intended range".
        byte[] output = (byte[])rom.Clone();
        output[0x200] ^= 0xFF;
        var report = UefiWriteGuard.VerifyWrite(img, plan, output);
        Assert.False(report.Success, "an unresolved target must fail the post-write verification");
        Assert.True(report.Checks.Any(c => !c.Passed && c.Name.Contains("section targets resolved", StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------- QC2-004: legacy family + pattern plan

    private static byte[] BuildIfdV2Rom()
    {
        byte[] rom = new byte[0x40000];
        rom.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x14, 0x00040003u);
        BinaryCursor.WriteU32LE(rom, 0x18, 0x04100208u);
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000020u);
        for (int i = 0; i < 12; i++) BinaryCursor.WriteU32LE(rom, 0x40 + i * 4, 0x00007FFFu);
        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u);
        BinaryCursor.WriteU32LE(rom, 0x44, (0x001Fu << 16) | 0x0010u);
        BinaryCursor.WriteU32LE(rom, 0x48, (0x000Fu << 16) | 0x0001u);
        BinaryCursor.WriteU32LE(rom, 0x4C, (0x0020u << 16) | 0x0020u);
        BinaryCursor.WriteU32LE(rom, 0x80, (0x002u << 20) | (0x003u << 8) | 0x42u);
        return rom;
    }

    [Fact]
    public void BiosSafetyGate_LegacyFamily_NeverBuildsIntelIfdZones()
    {
        byte[] rom = BuildIfdV2Rom();

        Assert.True(BiosSafetyGate.IsLegacyFamily(FirmwareFamily.LegacyAmiBios8));
        Assert.True(BiosSafetyGate.IsLegacyFamily(FirmwareFamily.LegacyAward));
        Assert.False(BiosSafetyGate.IsLegacyFamily(FirmwareFamily.UefiAmiAptio));

        var uefiZones = BiosSafetyGate.BuildZones(rom, null, null, null, FirmwareFamily.UefiAmiAptio);
        Assert.True(uefiZones.Any(z => z.Kind == SafetyZoneKind.IntelFlashDescriptor), "UEFI family keeps the IFD zones");
        Assert.True(uefiZones.Any(z => z.Kind == SafetyZoneKind.IntelMe));

        var legacyZones = BiosSafetyGate.BuildZones(rom, null, null, null, FirmwareFamily.LegacyAmiBios8);
        Assert.False(legacyZones.Any(z => z.Kind is SafetyZoneKind.IntelFlashDescriptor or SafetyZoneKind.IntelMe
            or SafetyZoneKind.IntelGbe or SafetyZoneKind.IntelPlatformData or SafetyZoneKind.IntelEmbeddedController),
            "QC2-004: a legacy-family image must never get Intel IFD zones");

        var legacyEval = BiosSafetyGate.Evaluate(rom, null, null, new[] { new SafetyEdit(0x2000, 4, "legacy patch") }, family: FirmwareFamily.LegacyAmiBios8);
        Assert.Equal(SafetyGateVerdict.Allow, legacyEval.Verdict);
        var uefiEval = BiosSafetyGate.Evaluate(rom, null, null, new[] { new SafetyEdit(0x2000, 4, "ME edit") }, family: FirmwareFamily.UefiAmiAptio);
        Assert.Equal(SafetyGateVerdict.Blocked, uefiEval.Verdict);
    }

    /// <summary>Minimal IFirmwareImage stub: only RootNode/RawBytes are needed by the legacy safety helpers.</summary>
    private sealed class StubLegacyImage : IFirmwareImage
    {
        public string SourceName => "stub.rom";
        public FirmwareFamily Family => FirmwareFamily.LegacyAmiBios8;
        public byte[] RawBytes { get; init; } = new byte[0x200000];
        public ContainerInfo Container { get; init; } = new();
        public FirmwareNode RootNode { get; init; } = new();
        public IReadOnlyList<FlashRegion> Regions => Array.Empty<FlashRegion>();
        public IReadOnlyList<string> Warnings => Array.Empty<string>();
        public ISetupModel? Setup => null;
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => null;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => BuildResult.Fail("stub");
    }

    private static StubLegacyImage BuildStubLegacyImage()
    {
        var root = new FirmwareNode { Id = "ROOT", Kind = FirmwareNodeKind.Root, Name = "root", Offset = 0, Length = 0x200000 };
        var chain = new FirmwareNode { Id = "AMI_MODULES", Kind = FirmwareNodeKind.FlashRegion, Name = "AMIBIOS Module Chain", Offset = 0, Length = 0x1F0000 };
        var slab = new FirmwareNode { Id = "AMI_1B_9", Kind = FirmwareNodeKind.LegacyModule, Name = "SLAB", Offset = 0xE6FC4, Length = 220144 };
        var bootBlock = new FirmwareNode { Id = "AMI_BOOTBLOCK", Kind = FirmwareNodeKind.FlashRegion, Name = "AMIBIOS BootBlock", Offset = 0x1F0000, Length = 0x10000 };
        chain.AddChild(slab);
        root.AddChild(chain);
        root.AddChild(bootBlock);
        return new StubLegacyImage { RootNode = root };
    }

    private static FirmwarePatchPlan LegacyPatternPlan()
    {
        byte[] prev = new byte[64];
        byte[] next = new byte[64];
        for (int i = 0; i < prev.Length; i++) { prev[i] = (byte)i; next[i] = (byte)i; }
        next[10] ^= 0x02; next[40] ^= 0x02;

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = "AMI_1B_9",
            Offset = 0,
            PreviousBytes = prev,
            NewBytes = next,
            Description = "Apply legacy pattern patch(es) to 0x1B - SLAB (AMI_1B_9).",
            Sequence = 1,
        });
        return plan;
    }

    [Fact]
    public void BiosSafetyGate_LegacyPatternPlan_IsByteEditOnModuleSlot_NotStructuralWholeBlob()
    {
        var img = BuildStubLegacyImage();
        var plan = LegacyPatternPlan();

        // With the image: anchored on the module's ROM slot, byte-level kind (QC2-004 / QC2-014).
        var edits = BiosSafetyGate.EditsFromPlan(plan, img);
        Assert.Equal(1, edits.Count);
        Assert.Equal(0xE6FC4, edits[0].Offset);
        Assert.Equal(220144, edits[0].Length);
        Assert.Equal(SafetyEditKind.RawBytes, edits[0].Kind);

        // Without an image: exact changed runs of the module buffer, still RawBytes.
        var bare = BiosSafetyGate.EditsFromPlan(plan);
        Assert.Equal(2, bare.Count);
        Assert.True(bare.All(e => e.Kind == SafetyEditKind.RawBytes && e.Length == 1), "expected the 2 changed bytes, not the whole blob");
        Assert.False(bare.Any(e => e.Offset == 0 && e.Length == 64), "the whole module blob must not be reported as one edit");

        // No protection zone hit for a module outside the BootBlock (legacy boot block is the only zone here).
        var sec = new SecurityReport();
        sec.ProtectedRanges.Add(new ProtectedRange { Name = "Legacy BootBlock", Offset = 0x1F0000, Length = 0x10000, Severity = SecuritySeverity.Danger, Reason = "boot block" });
        var guard = BiosSafetyGate.Evaluate(img.RawBytes, img.Container, sec, edits, family: FirmwareFamily.LegacyAmiBios8);
        Assert.Equal(SafetyGateVerdict.Allow, guard.Verdict);

        // An edit inside the legacy BootBlock is still refused.
        var bootEdit = new List<SafetyEdit> { new(0x1F0010, 4, "bootblock poke") };
        var blocked = BiosSafetyGate.Evaluate(img.RawBytes, img.Container, sec, bootEdit, family: FirmwareFamily.LegacyAmiBios8);
        Assert.Equal(SafetyGateVerdict.Blocked, blocked.Verdict);
    }

    [Fact]
    public void BiosRiskPolicy_LegacyPatternPatch_IsNotStructural_ButFfsReplaceStillIs()
    {
        var legacy = BiosRiskPolicy.Evaluate(null, SecuritySeverity.Info, LegacyPatternPlan(), null);
        Assert.False(legacy.Required, "a legacy module pattern patch must not require --yes by itself");
        Assert.False(legacy.Reasons.Any(r => r.Contains("firmware-volume structures", StringComparison.OrdinalIgnoreCase)));

        var ffsReplace = new FirmwarePatchPlan();
        ffsReplace.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            Offset = 0x1000,
            NewBytes = new byte[64],
            Description = "FFS file replace",
            Sequence = 1,
        });
        var structural = BiosRiskPolicy.Evaluate(null, SecuritySeverity.Info, ffsReplace, null);
        Assert.True(structural.Required);
        Assert.True(structural.Reasons.Any(r => r.Contains("firmware-volume structures", StringComparison.OrdinalIgnoreCase)));

        Assert.False(BiosRiskPolicy.IsStructuralOperation(new PatchOperation { Kind = PatchOperationKind.ReplaceNode, TargetNodeId = "AMI_1B_9" }));
        Assert.True(BiosRiskPolicy.IsStructuralOperation(new PatchOperation { Kind = PatchOperationKind.ReplaceNode }));
        Assert.True(BiosRiskPolicy.IsStructuralOperation(new PatchOperation { Kind = PatchOperationKind.InsertNode }));
        Assert.True(BiosRiskPolicy.IsStructuralOperation(new PatchOperation { Kind = PatchOperationKind.UpdateMicrocode }));
    }

    [Fact]
    public void PostWriteVerifier_LegacyLayoutShiftWindow_CoversRelinkedModuleChain_NotTheBootBlock()
    {
        var img = BuildStubLegacyImage();
        var plan = LegacyPatternPlan();

        var windows = PostWriteVerifier.LegacyLayoutShiftWindows(img, plan);
        Assert.Equal(1, windows.Count);
        Assert.Equal(0, windows[0].Offset);
        Assert.Equal(0x1F0000, windows[0].Length); // the module chain region only — BootBlock stays out

        byte[] baseline = img.RawBytes;
        byte[] output = (byte[])baseline.Clone();
        output[0x7A7F6] ^= 0xFF;              // relocated module bytes inside the chain
        output[0x11C000] ^= 0x55;             // old slot erased
        var edits = BiosSafetyGate.EditsFromPlan(plan, img);
        var report = PostWriteVerifier.Verify(baseline, output, edits, null, "Legacy", windows);
        Assert.True(report.Success, report.RenderText());
        Assert.Equal(0, report.StrayChanges.Count);
        Assert.True(report.LayoutShiftBytes > 0);

        // A change outside the window (the boot block) is still a stray write.
        byte[] bad = (byte[])output.Clone();
        bad[0x1F0020] ^= 0xFF;
        var badReport = PostWriteVerifier.Verify(baseline, bad, edits, null, "Legacy", windows);
        Assert.False(badReport.Success);
        Assert.Equal(1, badReport.StrayChanges.Count);
        Assert.Equal(0x1F0020, badReport.StrayChanges[0].Offset);
    }

    // ---------------------------------------------------------------- QC2-012: backup failure surfaces

    [Fact]
    public void BiosWriteBackup_FailureIsReported_NotSilentlySwallowed()
    {
        string dir = TempDir("BackupFail");
        try
        {
            string input = Path.Combine(dir, "in.rom");
            File.WriteAllBytes(input, new byte[64]);
            string output = Path.Combine(dir, "out.rom");
            Directory.CreateDirectory(output + ".orig.bak"); // makes the copy fail on Windows and Unix

            var attempt = BiosWriteBackup.CreateBeforeWriteDetailed(input, output);
            Assert.True(attempt.Requested);
            Assert.True(attempt.Failed, "a failed copy must be reported");
            Assert.Null(attempt.Path);
            Assert.NotNull(attempt.Error);
            Assert.Null(BiosWriteBackup.CreateBeforeWrite(input, output), "the path-only helper returns null on failure");

            // Disabled → nothing requested, no error.
            var off = BiosWriteBackup.CreateBeforeWriteDetailed(input, output, enabled: false);
            Assert.False(off.Requested);
            Assert.False(off.Failed);
            Assert.Null(off.Error);

            // Input vanished after load → the in-memory copy is used instead of failing.
            string goneInput = Path.Combine(dir, "gone.rom");
            string out2 = Path.Combine(dir, "out2.rom");
            byte[] mem = new byte[] { 1, 2, 3, 4 };
            var fromMemory = BiosWriteBackup.CreateBeforeWriteDetailed(goneInput, out2, fallbackContent: mem);
            Assert.False(fromMemory.Failed);
            Assert.Equal("memory", fromMemory.Source);
            Assert.SequenceEqual<byte>(mem, File.ReadAllBytes(out2 + ".orig.bak"));

            // Nothing at all to back up → reported, not silent.
            var nothing = BiosWriteBackup.CreateBeforeWriteDetailed(Path.Combine(dir, "nope.rom"), Path.Combine(dir, "out3.rom"));
            Assert.True(nothing.Failed);
            Assert.Contains("nothing to back up", nothing.Error!);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Patch_BackupFailure_WarnsAndRefuses_UnlessNoBackupOrForce()
    {
        string dir = TempDir("CliBackupFail");
        try
        {
            byte[] rom = BuildFv(0x4000, FfRebuilder.BuildFfsFile(new Guid("AAAAAAAA-1111-2222-3333-444444444444"), 0x07, PatternPe(), 0x10, "Dxe"));
            string romPath = Path.Combine(dir, "rom.bin");
            File.WriteAllBytes(romPath, rom);
            string rule = "AAAAAAAA-1111-2222-3333-444444444444 10 P:1122334455667788:1122334455667799";

            // 1) Backup path blocked (an existing directory) → loud warning + exit 2, nothing written.
            string outPath = Path.Combine(dir, "out.bin");
            Directory.CreateDirectory(outPath + ".orig.bak");
            var (code, _, err) = InvokeCli("patch", romPath, "-p", rule, outPath);
            Assert.Equal(2, code);
            Assert.Contains("backup NOT created", err);
            Assert.False(File.Exists(outPath), "a refused write must not produce an output file");

            // 2) --no-backup skips the backup entirely: no warning, write succeeds.
            var (code2, _, err2) = InvokeCli("patch", romPath, "-p", rule, outPath, "--no-backup");
            Assert.Equal(0, code2, err2);
            Assert.DoesNotContain("backup NOT created", err2);
            Assert.True(File.Exists(outPath));

            // 3) --force accepts the write without a backup, still warning.
            string outPath2 = Path.Combine(dir, "out2.bin");
            Directory.CreateDirectory(outPath2 + ".orig.bak");
            var (code3, _, err3) = InvokeCli("patch", romPath, "-p", rule, outPath2, "--force");
            Assert.Equal(0, code3, err3);
            Assert.Contains("backup NOT created", err3);
            Assert.True(File.Exists(outPath2));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- QC2-015: recipe Mode parameter validation

    [Fact]
    public void Recipes_ModeParameter_IsValidatedAgainstAllowedValues()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var img = LoadUefi(rom);

        var parameterized = CliRuntime.DiscoverRecipes().OfType<IParameterizedModRecipe>().ToList();
        var toggle = parameterized.FirstOrDefault(r => r is SetupToggleRecipeBase or IntelConsumerRecipeBase or Am4RecipeBase or Am4SocVendorRecipeBase);
        Assert.NotNull(toggle);
        var modeParam = toggle!.Parameters.FirstOrDefault(p => p.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase) && p.AllowedValues is { Count: > 0 });
        Assert.NotNull(modeParam);

        // A typo used to fall through "!= UnlockOnly" and silently enable the default-rewriting Apply mode.
        var bad = new Dictionary<string, string> { ["Mode"] = "Applyy" };
        var prev = toggle.Preview(img, bad);
        Assert.False(prev.IsApplicable);
        Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", prev.Summary);
        Assert.Contains(modeParam!.AllowedValues![0], prev.Summary);

        var built = toggle.BuildPlan(img, bad);
        Assert.False(built.Success);
        Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", built.Error ?? "");

        // Mode=1 (numeric) is refused the same way.
        var numeric = toggle.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "1" });
        Assert.False(numeric.Success);
        Assert.Contains("invalid value '1' for parameter 'Mode'", numeric.Error ?? "");

        // A valid value still goes through to the normal applicability path (no parameter error).
        var ok = toggle.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "UnlockOnly" });
        Assert.DoesNotContain("invalid value", ok.Error ?? "");

        // A recipe with its own Mode vocabulary (Disable/Enable/UnlockOnly) accepts its own values verbatim and
        // still rejects a typo — the declared AllowedValues are what counts, not a fixed Apply/UnlockOnly pair.
        var cstate = parameterized.FirstOrDefault(r => r.Id.Equals("uefi.cstate-c1e-stability", StringComparison.OrdinalIgnoreCase));
        if (cstate != null)
        {
            var enable = cstate.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "Enable" });
            Assert.DoesNotContain("invalid value 'Enable'", enable.Error ?? "");
            var typo = cstate.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "Enabel" });
            Assert.False(typo.Success);
            Assert.Contains("invalid value 'Enabel' for parameter 'Mode'", typo.Error ?? "");
            Assert.Contains("Disable", typo.Error ?? "");
        }

        // Non-Mode parameters keep their per-recipe clamping/skip contract (not rejected here).
        var am4 = parameterized.FirstOrDefault(r => r.Id.Equals("uefi.amd-am4-fclk", StringComparison.OrdinalIgnoreCase));
        if (am4 != null)
        {
            var keep = am4.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "UnlockOnly", ["Fclk"] = "not-a-number" });
            Assert.DoesNotContain("invalid value 'not-a-number'", keep.Error ?? "");
        }
    }

    [Fact]
    public void Cli_RecipesPreview_InvalidModeTypo_IsRefusedWithExit1()
    {
        string dir = TempDir("CliModeParam");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            var (code, _, err) = InvokeCli("recipes", romPath, "apply", "uefi.fast-boot-disable", Path.Combine(dir, "o.rom"), "--param", "Mode=Applyy", "--yes");
            // fast-boot-disable may not be applicable on the synthetic ROM; the parameter error must be reported first
            // and must never reach a rebuild/write. QC fix 2026-12-30 (F24): out-of-AllowedValues --param values are
            // refused by the CLI with exit 2 (invalid option/value) before the recipe runs.
            Assert.Equal(2, code);
            Assert.Contains("invalid value 'Applyy' for parameter 'Mode'", err);
            Assert.False(File.Exists(Path.Combine(dir, "o.rom")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
