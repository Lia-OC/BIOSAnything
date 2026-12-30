using System.IO.Compression;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Security;

namespace BiosStudio.Tests;

public sealed class CorePlatformTests
{
    [Fact]
    public void IntelIfd_V1_And_V2_Parse_LockCheck_And_Unlock()
    {
        // --- IFD v1 (4 regions: Descriptor, BIOS, ME, GbE; locked FLMSTR1) ---
        byte[] v1Rom = BuildSyntheticIfdV1Rom(locked: true);
        Assert.True(IntelFlashDescriptor.TryParse(v1Rom, out var ifd1));
        Assert.NotNull(ifd1);
        Assert.Equal(1, ifd1!.Version);
        Assert.Equal(0x10, ifd1.SignatureOffset);
        Assert.False(ifd1.IsHostAccessUnlocked);

        var v1Bios = ifd1.Regions.First(r => r.Kind == FlashRegionKind.Bios);
        Assert.True(v1Bios.IsUsed);
        Assert.Equal(0x20000, v1Bios.Base);
        Assert.Equal(0x20000, v1Bios.Length);

        var v1Me = ifd1.Regions.First(r => r.Kind == FlashRegionKind.IntelMe);
        Assert.True(v1Me.IsUsed);
        Assert.Equal(0x01000, v1Me.Base);

        byte[] v1UnlockedRom = ifd1.UnlockHostAccess(v1Rom);
        Assert.True(IntelFlashDescriptor.TryParse(v1UnlockedRom, out var ifd1Unlocked));
        Assert.True(ifd1Unlocked!.IsHostAccessUnlocked);
        // Requester ID preserved
        Assert.Equal(ifd1.HostMaster!.RequesterId, ifd1Unlocked.HostMaster!.RequesterId);

        // --- IFD v2 (15-bit masks, 0x00007FFF unused sentinel, EC at FREG8, locked FLMSTR1) ---
        byte[] v2Rom = BuildSyntheticIfdV2Rom(locked: true);
        Assert.True(IntelFlashDescriptor.TryParse(v2Rom, out var ifd2));
        Assert.NotNull(ifd2);
        Assert.Equal(2, ifd2!.Version);
        Assert.False(ifd2.IsHostAccessUnlocked);

        var ecRegion = ifd2.Regions.FirstOrDefault(r => r.Kind == FlashRegionKind.EmbeddedController);
        Assert.NotNull(ecRegion);
        Assert.True(ecRegion!.IsUsed);
        Assert.Equal(0x30000, ecRegion.Base);
        Assert.Equal(0x10000, ecRegion.Length);

        byte[] v2UnlockedRom = ifd2.UnlockHostAccess(v2Rom);
        Assert.True(IntelFlashDescriptor.TryParse(v2UnlockedRom, out var ifd2Unlocked));
        Assert.True(ifd2Unlocked!.IsHostAccessUnlocked);
        Assert.Equal(ifd2.HostMaster!.RequesterId, ifd2Unlocked.HostMaster!.RequesterId);
    }

    [Fact]
    public void AmdEfs_Psp_Pl2_Bhd_Fletcher32_And_PsbSecurity()
    {
        byte[] rom = BuildSyntheticAmdEfsRom(includePsbSigning: true);

        Assert.True(AmdEfsParser.TryParse(rom, out var efs));
        Assert.NotNull(efs);
        Assert.Equal(0x20000, efs!.EfsOffset);
        Assert.Equal(3, efs.Directories.Count); // $PSP, $PL2, $BHD
        Assert.True(efs.Directories.All(d => d.ChecksumValid), "All AMD directories should pass Fletcher-32 check.");

        var bhd = efs.Directories.First(d => d.Cookie == "$BHD");
        Assert.True(bhd.Entries.Any(e => e.Type == 0x62 && e.FileOffset == 0x40000));
        Assert.True(bhd.Entries.Any(e => e.Type == 0x66 && e.FileOffset == 0x50000));

        var regions = efs.ToFlashRegions(rom.Length);
        Assert.True(regions.Any(r => r.Kind == FlashRegionKind.AmdEfs));
        Assert.True(regions.Any(r => r.Kind == FlashRegionKind.AmdPspDirectory));
        Assert.True(regions.Any(r => r.Kind == FlashRegionKind.AmdBiosDirectory));
        Assert.True(regions.Any(r => r.Kind == FlashRegionKind.Bios));
        Assert.True(regions.Any(r => r.Kind == FlashRegionKind.Microcode));

        // Security analyzer should detect AMD PSB signing (Type 0x05 + 0x07)
        var det = FirmwareDetector.Detect(rom);
        var analyzer = new UniversalSecurityAnalyzer();
        var sec = analyzer.AnalyzeFull(det.Unwrap.Payload, det.Container);
        Assert.True(sec.AmdPsbSigned);
        Assert.True(sec.Findings.Any(f => f.Code == "AMD_PSB_SIGNED"));
        Assert.True(sec.CheckModifiedRanges(new[] { (0x40100, 16) }).Count > 0);
    }

    [Fact]
    public void CapsuleUnwrapper_AsusCap_Unwrap_And_Rewrap()
    {
        byte[] innerSpi = BuildSyntheticIfdV2Rom(locked: false);
        WriteMinimalFvHeader(innerSpi, 0x10000, 0x10000);
        // Stamp AMI Setup GUID inside BIOS region
        new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21").ToByteArray().CopyTo(innerSpi, 0x10100);

        byte[] cap = new byte[0x800 + innerSpi.Length];
        CapsuleUnwrapper.AmiSignedCapsuleGuid.ToByteArray().CopyTo(cap, 0);
        BinaryCursor.WriteU32LE(cap, 16, 0x800); // HeaderSize
        BinaryCursor.WriteU32LE(cap, 20, 0x00010000); // Flags
        BinaryCursor.WriteU32LE(cap, 24, (uint)cap.Length); // CapsuleImageSize
        BinaryCursor.WriteU16LE(cap, 28, 0x800); // RomImageOffset
        Buffer.BlockCopy(innerSpi, 0, cap, 0x800, innerSpi.Length);

        var unwrap = CapsuleUnwrapper.Unwrap(cap, "ROG_STRIX_Z790.CAP");
        Assert.Equal(WrapperKind.AsusCap, unwrap.Container.WrapperKind);
        Assert.True(unwrap.Container.IsSigned);
        Assert.Equal(0x800, unwrap.Container.PayloadOffset);
        Assert.Equal(innerSpi.Length, unwrap.Payload.Length);
        Assert.SequenceEqual<byte>(innerSpi, unwrap.Payload);

        // Rewrap round-trip must be byte-identical
        byte[] rewrapped = unwrap.Rewrap(unwrap.Payload);
        Assert.SequenceEqual<byte>(cap, rewrapped);

        var det = FirmwareDetector.Detect(cap, "ROG_STRIX_Z790.CAP");
        Assert.Equal(FirmwareFamily.UefiAmiAptio, det.Family);
        Assert.NotNull(det.IntelIfd);
    }

    [Fact]
    public void CapsuleUnwrapper_DellPfs_ZlibCompressed_And_Crc32()
    {
        byte[] biosFv = new byte[0x2000];
        biosFv.AsSpan().Fill(0xFF);
        WriteMinimalFvHeader(biosFv, 0, 0x2000);

        byte[] pfsRaw = BuildSyntheticDellPfs(biosFv, withSignature: true);

        // Compress with Zlib and prepend Dell's 16-byte custom chunk header
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(pfsRaw, 0, pfsRaw.Length);
            compressed = ms.ToArray();
        }

        byte[] dellChunkSig = { 0xAA, 0xEE, 0xAA, 0x76, 0x1B, 0xEC, 0xBB, 0x20, 0xF1, 0xE6, 0x51, 0x00 };
        byte[] wrapped = new byte[0x40 + 4 + dellChunkSig.Length + compressed.Length];
        BinaryCursor.WriteU32LE(wrapped, 0x40, (uint)compressed.Length);
        Buffer.BlockCopy(dellChunkSig, 0, wrapped, 0x44, dellChunkSig.Length);
        Buffer.BlockCopy(compressed, 0, wrapped, 0x44 + dellChunkSig.Length, compressed.Length);

        var unwrap = CapsuleUnwrapper.Unwrap(wrapped, "Latitude_5420_1.18.0.exe");
        Assert.Equal(WrapperKind.DellPfs, unwrap.Container.WrapperKind);
        Assert.True(unwrap.Container.IsSigned);
        Assert.True(unwrap.Container.IsPartialUpdate);
        Assert.Equal("Dell", unwrap.Container.VendorHint);
        Assert.Equal("1.18.0.0", unwrap.Container.VersionHint);
        Assert.Equal(1, unwrap.PfsSections.Count);
        Assert.SequenceEqual<byte>(biosFv, unwrap.Payload);
    }

    [Fact]
    public void CapsuleUnwrapper_InsydeIFlash_Bvdt_PhoenixWph_And_LenovoFl1()
    {
        // 1. Insyde $_IFLASH_BIOSIMG + $_IFLASH_BIOSCER + $BVDT$
        byte[] fd = new byte[0x4000];
        fd.AsSpan().Fill(0xFF);
        WriteMinimalFvHeader(fd, 0, 0x4000);
        Encoding.ASCII.GetBytes("$BVDT$").CopyTo(fd, 0x200);
        Encoding.Unicode.GetBytes("V1.23\0").CopyTo(fd, 0x210);
        Encoding.Unicode.GetBytes("ACER_NITRO5\0").CopyTo(fd, 0x220);

        byte[] iflash = new byte[24 + fd.Length + 24 + 64];
        Encoding.ASCII.GetBytes("$_IFLASH_BIOSIMG").CopyTo(iflash, 0);
        BinaryCursor.WriteU32LE(iflash, 16, (uint)fd.Length);
        BinaryCursor.WriteU32LE(iflash, 20, (uint)fd.Length);
        Buffer.BlockCopy(fd, 0, iflash, 24, fd.Length);
        int cerOff = 24 + fd.Length;
        Encoding.ASCII.GetBytes("$_IFLASH_BIOSCER").CopyTo(iflash, cerOff);
        BinaryCursor.WriteU32LE(iflash, cerOff + 16, 64);
        BinaryCursor.WriteU32LE(iflash, cerOff + 20, 64);

        var insRes = CapsuleUnwrapper.Unwrap(iflash, "isflash.bin");
        Assert.Equal(WrapperKind.InsydeIFlash, insRes.Container.WrapperKind);
        Assert.True(insRes.Container.IsSigned);
        Assert.Equal("V1.23", insRes.Container.VersionHint);
        Assert.Equal("ACER_NITRO5", insRes.Container.BoardIdHint);
        Assert.Equal(2, insRes.IFlashChunks.Count);
        Assert.SequenceEqual<byte>(fd, insRes.Payload);

        var insDet = FirmwareDetector.Detect(iflash, "isflash.bin");
        Assert.Equal(FirmwareFamily.UefiInsydeH2O, insDet.Family);

        // 2. Phoenix .WPH (128 KB ROM + 2 KB $WPH trailer)
        byte[] wph = new byte[0x20000 + 0x800];
        Encoding.ASCII.GetBytes("BCPSYS").CopyTo(wph, 0x1F000);
        Encoding.ASCII.GetBytes("$PHOENIX").CopyTo(wph, 0x1F100);
        Encoding.ASCII.GetBytes("$WPH_TRAILER").CopyTo(wph, 0x20000);

        var wphRes = CapsuleUnwrapper.Unwrap(wph, "T61_BIOS.WPH");
        Assert.Equal(WrapperKind.PhoenixWph, wphRes.Container.WrapperKind);
        Assert.Equal(0x20000, wphRes.Payload.Length);
        Assert.Equal(0x800, wphRes.Container.TrailerLength);
        Assert.SequenceEqual<byte>(wph, wphRes.Rewrap(wphRes.Payload));

        // 3. Lenovo .FL1 partial UEFI capsule
        byte[] fl1Body = new byte[0x2000];
        WriteMinimalFvHeader(fl1Body, 0, 0x2000);
        Encoding.ASCII.GetBytes("SecureCore").CopyTo(fl1Body, 0x200);
        byte[] fl1 = new byte[0x200 + fl1Body.Length];
        CapsuleUnwrapper.LenovoThinkPadCapsuleGuid.ToByteArray().CopyTo(fl1, 0);
        BinaryCursor.WriteU32LE(fl1, 16, 0x200);
        BinaryCursor.WriteU32LE(fl1, 24, (uint)fl1.Length);
        Buffer.BlockCopy(fl1Body, 0, fl1, 0x200, fl1Body.Length);

        var fl1Det = FirmwareDetector.Detect(fl1, "$01E0000.FL1");
        Assert.Equal(WrapperKind.LenovoFl1, fl1Det.Container.WrapperKind);
        Assert.True(fl1Det.Container.IsPartialUpdate);
        Assert.Equal(FirmwareFamily.UefiPhoenixSct, fl1Det.Family);
    }

    [Fact]
    public void SecurityAnalyzer_IntelBootGuard_Fit_Km_Bpm_Ibbs_And_BiosGuard()
    {
        // Build 256 KB synthetic BIOS image with FIT at 0x38000, ACM at 0x30000, KM at 0x34000, BPM at 0x35000
        int romSize = 0x40000;
        byte[] rom = new byte[romSize];
        rom.AsSpan().Fill(0xFF);
        WriteMinimalFvHeader(rom, 0x00000, 0x20000); // DXE FV (unhashed)
        WriteMinimalFvHeader(rom, 0x20000, 0x20000); // BootBlock FV (hashed IBB)

        // Helper: file offset -> x86 top-of-4GB physical address
        uint ToPhys(int fileOff) => (uint)(0x100000000UL - (ulong)(romSize - fileOff));

        int acmOff = 0x28000;
        int kmOff = 0x30000;
        int bpmOff = 0x31000;
        int fitOff = 0x38000;

        // Write FIT pointer at ROM_END - 0x40
        BinaryCursor.WriteU32LE(rom, romSize - 0x40, ToPhys(fitOff));

        // Write __KEYM__ at kmOff
        Encoding.ASCII.GetBytes("__KEYM__").CopyTo(rom, kmOff);

        // Write __ACBP__ + __IBBS__ at bpmOff
        Encoding.ASCII.GetBytes("__ACBP__").CopyTo(rom, bpmOff);
        int ibbsOff = bpmOff + 0x40;
        Encoding.ASCII.GetBytes("__IBBS__").CopyTo(rom, ibbsOff);
        rom[ibbsOff + 8] = 0x20; // CBnT v2
        BinaryCursor.WriteU16LE(rom, ibbsOff + 0x0A, 0x40); // ElementSize = 0x40
        BinaryCursor.WriteU32LE(rom, ibbsOff + 0x10, 0x00000003u); // Flags: Bit 0 (Measured) | Bit 1 (Verified)

        // Segment table inside __IBBS__ at +0x24: SegmentCount=2 + 2 * 12B segments (ends cleanly at +0x3D <= 0x40)
        int segCountPos = ibbsOff + 0x24;
        rom[segCountPos] = 2;
        // Segment 0: HASHED (Flags=0), covers [0x20000 .. 0x30000) (64 KB)
        int s0 = segCountPos + 1;
        BinaryCursor.WriteU16LE(rom, s0 + 0, 0);
        BinaryCursor.WriteU16LE(rom, s0 + 2, 0); // HASHED
        BinaryCursor.WriteU32LE(rom, s0 + 4, ToPhys(0x20000));
        BinaryCursor.WriteU32LE(rom, s0 + 8, 0x10000);
        // Segment 1: NON-HASHED (Flags=1), covers [0x10000 .. 0x14000)
        int s1 = s0 + 12;
        BinaryCursor.WriteU16LE(rom, s1 + 0, 0);
        BinaryCursor.WriteU16LE(rom, s1 + 2, 1); // NON-HASHED
        BinaryCursor.WriteU32LE(rom, s1 + 4, ToPhys(0x10000));
        BinaryCursor.WriteU32LE(rom, s1 + 8, 0x04000);

        // Build FIT Table (4 entries: Header + 0x02 ACM + 0x0B KM + 0x0C BPM) with C_V=1 checksum
        Encoding.ASCII.GetBytes("_FIT_   ").CopyTo(rom, fitOff);
        BinaryCursor.WriteU24LE(rom, fitOff + 8, 4);
        BinaryCursor.WriteU16LE(rom, fitOff + 12, 0x0100);
        rom[fitOff + 14] = 0x80; // Type=0x00, C_V=1

        // Entry 1: Type 0x02 Startup ACM (Size is in 16-byte paragraphs: 0x400 * 16 = 0x4000 B)
        BinaryCursor.WriteU64LE(rom, fitOff + 16, ToPhys(acmOff));
        BinaryCursor.WriteU24LE(rom, fitOff + 24, 0x400);
        rom[fitOff + 30] = 0x02;

        // Entry 2: Type 0x0B Key Manifest (0x40 * 16 = 0x400 B)
        BinaryCursor.WriteU64LE(rom, fitOff + 32, ToPhys(kmOff));
        BinaryCursor.WriteU24LE(rom, fitOff + 40, 0x40);
        rom[fitOff + 46] = 0x0B;

        // Entry 3: Type 0x0C Boot Policy Manifest (0x20 * 16 = 0x200 B)
        BinaryCursor.WriteU64LE(rom, fitOff + 48, ToPhys(bpmOff));
        BinaryCursor.WriteU24LE(rom, fitOff + 56, 0x20);
        rom[fitOff + 62] = 0x0C;

        // Compute FIT 8-bit zero-sum checksum at fitOff + 15
        Checksums.FixSum8InPlace(rom.AsSpan(fitOff, 64), 15);

        // Also stamp Intel BIOS Guard marker "_AMIPFAT"
        Encoding.ASCII.GetBytes("_AMIPFAT").CopyTo(rom, 0x02000);

        var analyzer = new UniversalSecurityAnalyzer();
        var report = analyzer.AnalyzeFull(rom, new ContainerInfo { PayloadLength = romSize });

        Assert.True(report.BootGuard.FitPresent);
        Assert.Equal(fitOff, report.BootGuard.FitOffset);
        Assert.True(report.BootGuard.HasStartupAcm);
        Assert.True(report.BootGuard.HasKeyManifest);
        Assert.True(report.BootGuard.HasBootPolicyManifest);
        // IBBS Flags 0x3 = ENABLE_VTD | INITIAL_MEASURE_LOC3 — NOT "measured + verified" (the fused FPF profile decides that)
        Assert.Equal(BootGuardProfile.Provisioned, report.BootGuard.Profile);
        Assert.Equal(0x3u, report.BootGuard.IbbsFlags);
        Assert.Contains("ENABLE_VTD", report.BootGuard.IbbsFlagsDecoded ?? "");
        Assert.Contains("INITIAL_MEASURE_LOC3", report.BootGuard.IbbsFlagsDecoded ?? "");
        Assert.DoesNotContain("Measured", report.BootGuard.Summary.Split('.')[0]);
        Assert.Equal(1, report.BootGuard.HashedIbbSegments.Count);
        Assert.Equal(0x20000, report.BootGuard.HashedIbbSegments[0].Offset);
        Assert.Equal(0x10000, report.BootGuard.HashedIbbSegments[0].Length);

        Assert.True(report.HasBrickRisk);
        Assert.True(report.IntelBiosGuardPresent);
        Assert.True(report.Findings.Any(f => f.Code == "INTEL_BOOT_GUARD_VERIFIED"));
        Assert.True(report.Findings.Any(f => f.Code == "INTEL_BIOS_GUARD"));

        // Modifying inside hashed IBB [0x20000..0x30000) triggers protection hit; DXE [0x01000..0x01100) does not
        Assert.True(report.CheckModifiedRanges(new[] { (0x20500, 32) }).Count > 0);
        Assert.Equal(0, report.CheckModifiedRanges(new[] { (0x01000, 32) }).Count);
    }

    [Fact]
    public void OptionRom_Scan_ChecksumFix_And_Replace()
    {
        byte[] buf = new byte[0x2000];
        buf.AsSpan().Fill(0xFF);

        // Chained ROM #1 at 0x0400: Legacy x86 (1024B = 2 blocks), Intel 8086:2822, Indicator=0x00 (not last), bad checksum initially
        byte[] oprom1 = BuildSyntheticOptionRom(0x8086, 0x2822, blocks512: 2, codeType: 0x00, isLast: false, fixChecksum: false);
        oprom1[^1] ^= 0x55; // break checksum intentionally
        Buffer.BlockCopy(oprom1, 0, buf, 0x0400, oprom1.Length);

        // Chained ROM #2 at 0x0800: UEFI GOP (1024B = 2 blocks), NVIDIA 10DE:2684, Indicator=0x80 (last)
        byte[] oprom2 = BuildSyntheticOptionRom(0x10DE, 0x2684, blocks512: 2, codeType: 0x03, isLast: true, fixChecksum: false);
        Buffer.BlockCopy(oprom2, 0, buf, 0x0800, oprom2.Length);

        var roms = OptionRomParser.Scan(buf, aligned512Only: true);
        Assert.Equal(2, roms.Count);
        Assert.Equal((ushort)0x8086, roms[0].VendorId);
        Assert.Equal((ushort)0x2822, roms[0].DeviceId);
        Assert.Equal((byte)0x00, roms[0].CodeType);
        Assert.False(roms[0].IsLastImage);
        Assert.False(roms[0].ChecksumValid);

        Assert.Equal((ushort)0x10DE, roms[1].VendorId);
        Assert.Equal((byte)0x03, roms[1].CodeType);
        Assert.True(roms[1].IsLastImage);

        // Replace ROM #1 with updated legacy ROM and auto-repair checksum
        byte[] updated = BuildSyntheticOptionRom(0x8086, 0x282A, blocks512: 2, codeType: 0x00, isLast: false, fixChecksum: false);
        byte[] patchedBuf = OptionRomParser.ReplaceInCopy(buf, roms[0], updated, fixChecksum: true);

        var reparsed = OptionRomParser.Scan(patchedBuf, aligned512Only: true);
        Assert.Equal(2, reparsed.Count);
        Assert.Equal((ushort)0x282A, reparsed[0].DeviceId);
        Assert.True(reparsed[0].ChecksumValid);
        Assert.True(OptionRomParser.VerifyChecksum(OptionRomParser.Extract(patchedBuf, reparsed[0])));
    }

    [Fact]
    public void AcpiTable_Scan_Slic_Msdm_ChecksumFix_And_Replace()
    {
        byte[] buf = new byte[0x1000];

        // 1. RSDP v2 at 0x0040
        Encoding.ASCII.GetBytes("RSD PTR ").CopyTo(buf, 0x40);
        Encoding.ASCII.GetBytes("DELL  ").CopyTo(buf, 0x49);
        buf[0x4F] = 2; // ACPI 2.0
        BinaryCursor.WriteU32LE(buf, 0x50, 0xBF000000u);
        BinaryCursor.WriteU32LE(buf, 0x54, 36);
        BinaryCursor.WriteU64LE(buf, 0x58, 0xBF001000UL);
        Checksums.FixSum8InPlace(buf.AsSpan(0x40, 20), 8);
        Checksums.FixSum8InPlace(buf.AsSpan(0x40, 36), 32);

        // 2. SLIC 2.1 (374B) at 0x0100
        byte[] slic = BuildSyntheticSlic("LENOVO", "TP-7U   ");
        Buffer.BlockCopy(slic, 0, buf, 0x100, slic.Length);

        // 3. MSDM (85B) at 0x0300
        byte[] msdm = BuildSyntheticMsdm("ALASKA", "A M I   ", "ABCDE-12345-FGHIJ-67890-KLMNO");
        Buffer.BlockCopy(msdm, 0, buf, 0x300, msdm.Length);

        var rsdps = AcpiTableParser.ScanRsdp(buf);
        Assert.Equal(1, rsdps.Count);
        Assert.True(rsdps[0].ChecksumValid);
        Assert.True(rsdps[0].ExtendedChecksumValid);
        Assert.Equal("DELL", rsdps[0].OemId);

        var tables = AcpiTableParser.ScanTables(buf);
        Assert.Equal(2, tables.Count);

        var slicEntry = tables.First(t => t.Signature == "SLIC");
        Assert.True(slicEntry.ChecksumValid);
        Assert.NotNull(slicEntry.Slic);
        Assert.Equal("RSA1", slicEntry.Slic!.PubKeyMagic);
        Assert.Equal("WINDOWS", slicEntry.Slic.WindowsFlag);
        Assert.Equal("LENOVO", slicEntry.Slic.MarkerOemId);

        var msdmEntry = tables.First(t => t.Signature == "MSDM");
        Assert.True(msdmEntry.ChecksumValid);
        Assert.NotNull(msdmEntry.Msdm);
        Assert.Equal("ABCDE-12345-FGHIJ-67890-KLMNO", msdmEntry.Msdm!.ProductKey);

        // Patch MSDM OEM ID + replace key in-place and confirm checksum stays valid
        byte[] newMsdm = BuildSyntheticMsdm("ASUS  ", "NOTEBOOK", "ZZZZZ-99999-YYYYY-88888-XXXXX");
        newMsdm[9] = 0xAA; // intentionally bad checksum; ReplaceTableInCopy must repair it
        byte[] patchedBuf = AcpiTableParser.ReplaceTableInCopy(buf, msdmEntry, newMsdm, repairChecksum: true);
        var reparsed = AcpiTableParser.ScanTables(patchedBuf).First(t => t.Signature == "MSDM");
        Assert.True(reparsed.ChecksumValid);
        Assert.Equal("ASUS", reparsed.OemId);
        Assert.Equal("ZZZZZ-99999-YYYYY-88888-XXXXX", reparsed.Msdm!.ProductKey);
    }

    [Fact]
    public void SmbiosDmi_EntryPoints_Structures_And_SafeInPlaceEdit()
    {
        byte[] buf = new byte[0x800];

        // 1. SMBIOS 2.x Entry Point at 0x0020 (31 bytes)
        Encoding.ASCII.GetBytes("_SM_").CopyTo(buf, 0x20);
        buf[0x25] = 0x1F;
        buf[0x26] = 2;
        buf[0x27] = 7;
        Encoding.ASCII.GetBytes("_DMI_").CopyTo(buf, 0x30);
        BinaryCursor.WriteU16LE(buf, 0x36, 0x100);
        BinaryCursor.WriteU32LE(buf, 0x38, 0x000F0100u);
        BinaryCursor.WriteU16LE(buf, 0x3C, 4);
        buf[0x3E] = 0x27;
        Checksums.FixSum8InPlace(buf.AsSpan(0x30, 15), 5);
        Checksums.FixSum8InPlace(buf.AsSpan(0x20, 31), 4);

        // 2. SMBIOS 3.x Entry Point at 0x0060 (24 bytes)
        Encoding.ASCII.GetBytes("_SM3_").CopyTo(buf, 0x60);
        buf[0x66] = 24;
        buf[0x67] = 3;
        buf[0x68] = 4;
        BinaryCursor.WriteU32LE(buf, 0x6C, 0x100);
        Checksums.FixSum8InPlace(buf.AsSpan(0x60, 24), 5);

        // 3. Raw DMI Structure Stream starting at 0x100: Type 0, Type 1, Type 2, Type 127
        int p = 0x100;
        // Type 0 (BIOS Info, fmtLen=0x18): Vendor=1, Version=2, Date=3
        buf[p] = 0; buf[p + 1] = 0x18; BinaryCursor.WriteU16LE(buf, p + 2, 0x0000);
        buf[p + 4] = 1; buf[p + 5] = 2; buf[p + 8] = 3;
        p += 0x18;
        p = WriteNullStr(buf, p, "American Megatrends");
        p = WriteNullStr(buf, p, "F12a");
        p = WriteNullStr(buf, p, "01/15/2025");
        buf[p++] = 0; // end of Type 0 strings

        // Type 1 (System Info, fmtLen=0x1B): Manufacturer=1, Product=2, Version=3, Serial=4
        buf[p] = 1; buf[p + 1] = 0x1B; BinaryCursor.WriteU16LE(buf, p + 2, 0x0001);
        buf[p + 4] = 1; buf[p + 5] = 2; buf[p + 6] = 3; buf[p + 7] = 4;
        var sysGuid = Guid.Parse("11223344-5566-7788-99AA-BBCCDDEEFF00");
        sysGuid.ToByteArray().CopyTo(buf, p + 8);
        p += 0x1B;
        p = WriteNullStr(buf, p, "Gigabyte Technology");
        p = WriteNullStr(buf, p, "Z790 AORUS MASTER");
        p = WriteNullStr(buf, p, "Rev 1.0");
        p = WriteNullStr(buf, p, "SN1234567890");
        buf[p++] = 0;

        // Type 127 (End-of-Table, fmtLen=4, no strings -> 0x00 0x00)
        buf[p] = 127; buf[p + 1] = 4; BinaryCursor.WriteU16LE(buf, p + 2, 0x00FE);
        p += 4; buf[p++] = 0; buf[p++] = 0;

        var eps = SmbiosDmiParser.ScanEntryPoints(buf);
        Assert.Equal(2, eps.Count);
        Assert.True(eps.All(e => e.ChecksumValid && e.IntermediateChecksumValid));

        var structs = SmbiosDmiParser.ParseStructureStream(buf, 0x100, p - 0x100);
        Assert.Equal(3, structs.Count);
        Assert.Equal("American Megatrends", structs[0].Fields["Vendor"]);
        Assert.Equal("Z790 AORUS MASTER", structs[1].Fields["ProductName"]);
        Assert.Equal(sysGuid.ToString(), structs[1].Fields["UUID"]);

        // Safe in-place edit of SerialNumber (shorter string -> space padded, exact offsets preserved!)
        var serialEntry = structs[1].Strings.First(s => s.FieldName == "SerialNumber");
        byte[] edited = SmbiosDmiParser.EditStringInPlaceCopy(buf, serialEntry, "SN9999");
        var reparsed = SmbiosDmiParser.ParseStructureStream(edited, 0x100, p - 0x100);
        Assert.Equal(3, reparsed.Count);
        Assert.Equal("SN9999      ", reparsed[1].Fields["SerialNumber"]);
        Assert.Equal((byte)127, reparsed[2].Type);
        Assert.Equal(structs[2].Offset, reparsed[2].Offset);

        // Over-length string must throw
        Assert.Throws<InvalidOperationException>(() =>
            SmbiosDmiParser.EditStringInPlaceCopy(buf, serialEntry, "THIS_SERIAL_IS_WAY_TOO_LONG"));
    }

    [Fact]
    public void FirmwareDetector_Recognizes_All_Uefi_And_Legacy_Families()
    {
        // 1. UefiGeneric
        byte[] uefiGen = new byte[0x2000];
        WriteMinimalFvHeader(uefiGen, 0, 0x2000);
        Assert.Equal(FirmwareFamily.UefiGeneric, FirmwareDetector.Detect(uefiGen).Family);

        // 2. UefiAmiAptio
        byte[] uefiAmi = (byte[])uefiGen.Clone();
        new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21").ToByteArray().CopyTo(uefiAmi, 0x200);
        Assert.Equal(FirmwareFamily.UefiAmiAptio, FirmwareDetector.Detect(uefiAmi).Family);

        // 3. UefiInsydeH2O
        byte[] uefiIns = (byte[])uefiGen.Clone();
        Encoding.ASCII.GetBytes("$BVDT$").CopyTo(uefiIns, 0x200);
        Assert.Equal(FirmwareFamily.UefiInsydeH2O, FirmwareDetector.Detect(uefiIns).Family);

        // 4. UefiPhoenixSct
        byte[] uefiSct = (byte[])uefiGen.Clone();
        Encoding.ASCII.GetBytes("SecureCore").CopyTo(uefiSct, 0x200);
        Assert.Equal(FirmwareFamily.UefiPhoenixSct, FirmwareDetector.Detect(uefiSct).Family);

        // 5. LegacyAmiBios8 (128 KB with BootBlock annotation)
        byte[] ami8 = new byte[0x20000];
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(ami8, 0x1F400);
        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(ami8, 0x1F500);
        var ami8Det = FirmwareDetector.Detect(ami8);
        Assert.Equal(FirmwareFamily.LegacyAmiBios8, ami8Det.Family);
        Assert.True(ami8Det.Container.Regions.Any(r => r.Kind == FlashRegionKind.BootBlock && r.Offset == 0x10000));

        // 6. LegacyAmiBios6
        byte[] ami6 = new byte[0x20000];
        Encoding.ASCII.GetBytes("AMIBIOSC0627").CopyTo(ami6, 0x1F400);
        Assert.Equal(FirmwareFamily.LegacyAmiBios6, FirmwareDetector.Detect(ami6).Family);

        // 7. LegacyAward (4.51PG)
        byte[] awd = new byte[0x20000];
        Encoding.ASCII.GetBytes("-lh5-").CopyTo(awd, 0x0002);
        Encoding.ASCII.GetBytes("Award Modular BIOS v4.51PG").CopyTo(awd, 0x1000);
        Assert.Equal(FirmwareFamily.LegacyAward, FirmwareDetector.Detect(awd).Family);

        // 8. LegacyPhoenixAward (6.00PG)
        byte[] pawd = new byte[0x20000];
        Encoding.ASCII.GetBytes("-lh5-").CopyTo(pawd, 0x0002);
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG").CopyTo(pawd, 0x1000);
        Assert.Equal(FirmwareFamily.LegacyPhoenixAward, FirmwareDetector.Detect(pawd).Family);

        // 9. LegacyPhoenix (4.0)
        byte[] phx = new byte[0x20000];
        Encoding.ASCII.GetBytes("BCPSYS").CopyTo(phx, 0x1F000);
        Encoding.ASCII.GetBytes("PhoenixBIOS 4.0 Release 6.0").CopyTo(phx, 0x1F200);
        Assert.Equal(FirmwareFamily.LegacyPhoenix, FirmwareDetector.Detect(phx).Family);
    }

    [Fact]
    public void IntelIfd_Series89_V1With7FFF_DecodesAsV1_And_ParsesHapVsccAndMeFpt()
    {
        // Exact Intel 8/9-series layout (M6I Z87/Z97 & 370SMA11 HM87): FMBA=0x60, NR=3, FREG4=0x00007FFF, FLMSTR1=0x0A0B0000
        byte[] rom = new byte[0x40000];
        rom.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x14, 0x03040003u); // FCBA=0x30, FRBA=0x40, NR=3
        BinaryCursor.WriteU32LE(rom, 0x18, 0x15100206u); // FMBA=0x60, NM=2, FPSBA=0x100, PSL=0x15
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000020u);

        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u); // FREG0 IFD
        BinaryCursor.WriteU32LE(rom, 0x44, (0x003Fu << 16) | 0x0020u); // FREG1 BIOS 0x20000..0x3FFFF
        BinaryCursor.WriteU32LE(rom, 0x48, (0x001Eu << 16) | 0x0001u); // FREG2 ME   0x01000..0x1EFFF
        BinaryCursor.WriteU32LE(rom, 0x4C, (0x001Fu << 16) | 0x001Fu); // FREG3 GbE
        BinaryCursor.WriteU32LE(rom, 0x50, 0x00007FFFu);               // FREG4 unused 8/9-series sentinel!

        BinaryCursor.WriteU32LE(rom, 0x60, 0x0A0B0000u); // FLMSTR1: v1 Read=0x0B, Write=0x0A (BIOS bit 1 IS writable!)
        BinaryCursor.WriteU32LE(rom, 0x64, 0x0C0D0000u);
        BinaryCursor.WriteU32LE(rom, 0x68, 0x08080118u);

        // PCHSTRP0 at 0x100 (bit 16 is NOT the HAP strap on IFD v1) and PCHSTRP10 at 0x128 (MeAltDisable bit 7)
        BinaryCursor.WriteU32LE(rom, 0x100, 0x00000000u);
        BinaryCursor.WriteU32LE(rom, 0x128, 0x00000000u);

        // VSCC table at 0xE00 pointed to by FLUMAP1 at 0xEFC (VTBA=0xE0, VTL=2 dwords)
        BinaryCursor.WriteU32LE(rom, 0x0EFC, 0x000002E0u);
        BinaryCursor.WriteU32LE(rom, 0x0E00, 0x001840EFu); // W25Q128 (EF 40 18)
        BinaryCursor.WriteU32LE(rom, 0x0E04, 0x20052005u);

        // Embed Intel ME $FPT + $MN2 inside ME region (0x01000)
        int fptOff = 0x01010;
        Encoding.ASCII.GetBytes("$FPT").CopyTo(rom, fptOff);
        BinaryCursor.WriteU32LE(rom, fptOff + 4, 1); // 1 partition (FTPR)
        rom[fptOff + 8] = 0x20;
        rom[fptOff + 9] = 0x10;
        rom[fptOff + 10] = 0x20;
        Checksums.FixSum8InPlace(rom.AsSpan(fptOff, 0x20), 0x0B);
        int ent = fptOff + 0x20;
        Encoding.ASCII.GetBytes("FTPR").CopyTo(rom, ent);
        BinaryCursor.WriteU32LE(rom, ent + 8, 0x1000);
        BinaryCursor.WriteU32LE(rom, ent + 12, 0x4000);
        Encoding.ASCII.GetBytes("$MN2").CopyTo(rom, 0x02000);
        BinaryCursor.WriteU16LE(rom, 0x0201C, 11);
        BinaryCursor.WriteU16LE(rom, 0x0201E, 7);
        BinaryCursor.WriteU16LE(rom, 0x02020, 0);
        BinaryCursor.WriteU16LE(rom, 0x02022, 1229);

        Assert.True(IntelFlashDescriptor.TryParse(rom, out var ifd));
        Assert.Equal(1, ifd!.Version);
        Assert.Equal(0x0Bu, ifd.HostMaster!.ReadAccessMask);
        Assert.Equal(0x0Au, ifd.HostMaster.WriteAccessMask);
        Assert.True(ifd.HostMaster.CanWriteRegion(1)); // BIOS is RW, not RO!
        Assert.False(ifd.IsHostAccessUnlocked);
        Assert.Equal(false, ifd.HapOrMeAltDisableSet);
        // ME 6-10 / IFD v1: MeAltDisable is PCHSTRP10[7] @ FPSBA+0x28 (0x128), NOT PCHSTRP0 bit 0
        Assert.True(ifd.HapStrap.Resolved);
        Assert.Equal(10, ifd.HapStrap.WordIndex);
        Assert.Equal(7, ifd.HapStrap.BitIndex);
        Assert.Equal(0x128, ifd.HapStrap.StrapOffset);
        Assert.Contains("PCHSTRP10[7]", ifd.HapFlagName);
        Assert.Equal(1, ifd.VsccEntries.Count);
        Assert.Equal("EF 40 18", ifd.VsccEntries[0].JedecHex);

        // Toggle MeAltDisable + unlock FLMSTR1 cleanly in v1 format
        byte[] hapRom = ifd.SetHapBitInCopy(ifd.UnlockHostAccess(rom), true);
        Assert.Equal(1u << 7, BinaryCursor.ReadU32LE(hapRom, 0x128) & (1u << 7));
        Assert.Equal(0u, BinaryCursor.ReadU32LE(hapRom, 0x100)); // PCHSTRP0 must stay untouched
        Assert.True(IntelFlashDescriptor.TryParse(hapRom, out var ifd2));
        Assert.Equal(1, ifd2!.Version);
        Assert.True(ifd2.IsHostAccessUnlocked);
        Assert.Equal(true, ifd2.HapOrMeAltDisableSet);

        // Intel ME $FPT parsing + region extract/replace + dual-SPI split/merge
        Assert.True(IntelMeParser.TryParse(rom, ifd, out var me));
        Assert.True(me!.FptChecksumValid);
        Assert.Equal("11.7.0.1229", me.VersionString);
        Assert.Equal(1, me.Partitions.Count);

        byte[] meBlob = IntelMeParser.ExtractRegion(rom, ifd, FlashRegionKind.IntelMe);
        Assert.Equal(0x1E000, meBlob.Length);
        var (c1, c2) = IntelMeParser.SplitDualSpi(rom, 0x10000);
        Assert.SequenceEqual<byte>(rom, IntelMeParser.MergeDualSpi(c1, c2));
    }

    [Fact]
    public void AmdEfs_Gen2_Am5_Ish0x48_Pl2_Type0x49_Bl2_And_0x62()
    {
        byte[] rom = new byte[0x80000];
        rom.AsSpan().Fill(0xFF);

        // EFS Gen 2 at 0x20000 pointing to $PSP at 0x21000 via +0x14 (AM5 layout!)
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20014, 0x21000);

        // $PSP at 0x21000: Type 0x48 (L2A ISH) -> 0x22000
        int pspOff = 0x21000;
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, pspOff);
        BinaryCursor.WriteU32LE(rom, pspOff + 8, 1);
        rom[pspOff + 16] = 0x48;
        BinaryCursor.WriteU32LE(rom, pspOff + 20, 0x20);
        BinaryCursor.WriteU64LE(rom, pspOff + 24, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pspOff, 32));

        // 32-byte Image Slot Header (ISH) at 0x22000 -> $PL2 at 0x30000 (+0x10)
        BinaryCursor.WriteU32LE(rom, 0x22010, 0x30000);

        // $PL2 at 0x30000: Type 0x49 -> $BL2 at 0x40000
        int pl2Off = 0x30000;
        Encoding.ASCII.GetBytes("$PL2").CopyTo(rom, pl2Off);
        BinaryCursor.WriteU32LE(rom, pl2Off + 8, 1);
        rom[pl2Off + 16] = 0x49;
        BinaryCursor.WriteU32LE(rom, pl2Off + 20, 0x40);
        BinaryCursor.WriteU64LE(rom, pl2Off + 24, 0x40000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pl2Off, 32));

        // $BL2 at 0x40000: Type 0x62 BIOS Reset Image at 0x50000 (size 0x20000)
        int bl2Off = 0x40000;
        Encoding.ASCII.GetBytes("$BL2").CopyTo(rom, bl2Off);
        BinaryCursor.WriteU32LE(rom, bl2Off + 8, 1);
        rom[bl2Off + 16] = 0x62;
        rom[bl2Off + 18] = 0x01;
        BinaryCursor.WriteU32LE(rom, bl2Off + 20, 0x20000);
        BinaryCursor.WriteU64LE(rom, bl2Off + 24, 0x50000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(bl2Off, 16 + 24));

        Assert.True(AmdEfsParser.TryParse(rom, out var efs));
        Assert.Equal(3, efs!.Directories.Count); // $PSP + $PL2 + $BL2
        Assert.True(efs.Directories.Any(d => d.Cookie == "$PL2" && d.FileOffset == 0x30000));
        Assert.True(efs.Directories.Any(d => d.Cookie == "$BL2" && d.FileOffset == 0x40000));
        Assert.True(efs.ToFlashRegions(rom.Length).Any(r => r.Kind == FlashRegionKind.Bios && r.Offset == 0x50000));
    }

    [Fact]
    public void SecurityAnalyzer_FitType0x07Ibb_PointerValidation_And_HpSureStart()
    {
        int romSize = 0x20000;
        byte[] rom = new byte[romSize];
        rom.AsSpan().Fill(0xFF);
        uint ToPhys(int off) => (uint)(0x100000000UL - (ulong)(romSize - off));

        // Valid Intel uCode header at 0x04000
        BinaryCursor.WriteU32LE(rom, 0x04000, 1);
        BinaryCursor.WriteU32LE(rom, 0x04014, 1);

        // FIT table at 0x18000 (3 entries: Header, Type 0x01 uCode, Type 0x07 IBB 0x100 paragraphs = 0x1000 B at 0x10000)
        int fitOff = 0x18000;
        BinaryCursor.WriteU32LE(rom, romSize - 0x40, ToPhys(fitOff));
        Encoding.ASCII.GetBytes("_FIT_   ").CopyTo(rom, fitOff);
        BinaryCursor.WriteU24LE(rom, fitOff + 8, 3);
        BinaryCursor.WriteU16LE(rom, fitOff + 12, 0x0100);
        rom[fitOff + 14] = 0x80;

        BinaryCursor.WriteU64LE(rom, fitOff + 16, ToPhys(0x04000));
        rom[fitOff + 30] = 0x01; // Microcode

        BinaryCursor.WriteU64LE(rom, fitOff + 32, ToPhys(0x10000));
        BinaryCursor.WriteU24LE(rom, fitOff + 40, 0x100); // 0x100 * 16 = 0x1000 B
        rom[fitOff + 46] = 0x07; // BIOS Startup Module IBB
        Checksums.FixSum8InPlace(rom.AsSpan(fitOff, 48), 15);

        Encoding.ASCII.GetBytes("HP Sure Start").CopyTo(rom, 0x08000);

        var sec = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = romSize });
        Assert.True(sec.ProtectedRanges.Any(p => p.Name.Contains("Type 0x07") && p.Offset == 0x10000 && p.Length == 0x1000));
        Assert.True(sec.Findings.Any(f => f.Code == "HP_SURE_START"));
        Assert.True(UniversalSecurityAnalyzer.ValidateFitPointers(rom).Passed);

        // Corrupting uCode header must fail ValidateFitPointers
        rom[0x04000] = 0x99;
        Assert.False(UniversalSecurityAnalyzer.ValidateFitPointers(rom).Passed);
    }

    [Fact]
    public void UniversalPatchEngine_NibbleWildcard_NibblePreserve_Legacy_And_Packs()
    {
        // All built-in packs must parse with zero errors
        Assert.True(PatchPackLibrary.All.Count >= 6);
        Assert.True(PatchPackLibrary.TryGet("asrock-am5-600-800", out var asrock));
        Assert.True(asrock!.Rules.Count >= 11);

        // Verify exact PBO Advanced rule: preserves original wildcard bytes (0xAB, 0xCD, 0xEF) while flipping 01 -> 02!
        var pboRule = asrock.Rules.First(r => r.FindPatternHex.Contains("00101000FF000907.."));
        byte[] sample = Convert.FromHexString("112200101000FF000907AB001000FF0907CD000000000907EF0000000129023344");
        var summary = UniversalPatchEngine.ApplyRulesToBuffer(sample, new[] { pboRule }, "AodDXE", out byte[] patched);

        Assert.Equal(1, summary.TotalHits);
        Assert.Equal("[1/1/0]", summary.CompactStats);
        byte[] expected = Convert.FromHexString("112200101000FF000907AB001000FF0907CD000000000907EF0000000229023344");
        Assert.SequenceEqual<byte>(expected, patched);

        // Verify Legacy MOD: + O: offset rule with nibble-preserve '.'
        var legacyRules = UniversalPatchEngine.ParsePatchesText("MOD:0x1B O:2:F. ", out var errs);
        Assert.Equal(0, errs.Count);
        Assert.Equal(PatchTargetKind.LegacyModule, legacyRules[0].TargetKind);
        var legSum = UniversalPatchEngine.ApplyRulesToBuffer(new byte[] { 0x10, 0x20, 0x37, 0x40 }, legacyRules, "MOD:1B", out byte[] legPatched);
        Assert.Equal(1, legSum.TotalHits);
        Assert.Equal((byte)0xF7, legPatched[2]); // high nibble overwritten to F, low nibble 7 preserved!
    }

    [Fact]
    public void PatchPackLibrary_Am5VoltagePacks_ExistAndApply()
    {
        Assert.True(PatchPackLibrary.TryGet("am5-aod-vdd-clamp", out var vddClamp));
        Assert.Equal(5, vddClamp!.Rules.Count); // AodDxe, AodSmm, AodSetup x2, DRIVER 66BB09D1
        byte[] sample = Convert.FromHexString("AABBCCB872060000DDEE");
        var sum = UniversalPatchEngine.ApplyRulesToBuffer(sample, new[] { vddClamp.Rules[0] }, "AodDxe", out byte[] patched);
        Assert.Equal(1, sum.TotalHits);
        Assert.SequenceEqual<byte>(Convert.FromHexString("AABBCCB816080000DDEE"), patched);

        Assert.True(PatchPackLibrary.TryGet("asus-am5-aod-soc-unlock", out var socUnlock));
        Assert.Equal(2, socUnlock!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("asus-am5-soc-offset-unlock", out var socOffset));
        Assert.Equal(2, socOffset!.Rules.Count);

        Assert.True(PatchPackLibrary.TryGet("asrock-am5-600-800", out var asrock));
        Assert.True(asrock!.Rules.Count >= 11);

        Assert.True(PatchPackLibrary.TryGet("am4-aod-soc-ceiling", out var am4Soc));
        Assert.Equal(15, am4Soc!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("am4-soc-fixed-vendor", out var am4Fixed));
        Assert.Equal(2, am4Fixed!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("asus-z170d3-vdimm-2000", out var z170d3));
        Assert.Equal(1, z170d3!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("asus-am5-high-dram-2070", out var am5High));
        Assert.Equal(1, am5High!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("intel-z390-dram-ifr-ceiling", out var z390));
        Assert.Equal(4, z390!.Rules.Count);
        Assert.True(PatchPackLibrary.TryGet("intel-z370-128gb-cap", out var z370cap));
        Assert.Equal(1, z370cap!.Rules.Count);
    }

    [Fact]
    public void TableLocator_GpuVbios_And_FlashRecoverySheet()
    {
        // 1. TableLocator: CPUID + PCI DID + SPI JEDEC + IFR 1300mV Voltage Clamp
        byte[] buf = new byte[0x400];
        BinaryCursor.WriteU32LE(buf, 0x10, 0x000406E0u);
        BinaryCursor.WriteU32LE(buf, 0x14, 0x000506E0u);
        BinaryCursor.WriteU16LE(buf, 0x40, 0x3E0F);
        BinaryCursor.WriteU16LE(buf, 0x42, 0x3E1F);
        BinaryCursor.WriteU16LE(buf, 0x44, 0x3EC2);
        buf[0x80] = 0xEF; buf[0x81] = 0x30; buf[0x82] = 0x15; // W25X16
        buf[0x90] = 0xEF; buf[0x91] = 0x40; buf[0x92] = 0x16; // W25Q32BV
        byte[] ifrClamp = Convert.FromHexString("0794F301F401F72701F106011411000014050500");
        Buffer.BlockCopy(ifrClamp, 0, buf, 0x100, ifrClamp.Length);

        var tables = TableLocator.ScanBuffer(buf, "TestModule");
        Assert.True(tables.Any(t => t.Kind == LocatedTableKind.CpuIdTable));
        Assert.True(tables.Any(t => t.Kind == LocatedTableKind.PciHostBridgeDidTable));
        Assert.True(tables.Any(t => t.Kind == LocatedTableKind.SpiFlashJedecTable));
        Assert.True(tables.Any(t => t.Kind == LocatedTableKind.VoltageCeilingClamp));

        // 2. GpuVbiosParser: AMD legacy ROM with checksum at +0x21
        byte[] amdVbios = BuildSyntheticOptionRom(GpuVbiosParser.AmdVendorId, 0x73BF, blocks512: 2, codeType: 0x00, isLast: true, fixChecksum: false);
        Checksums.FixSum8InPlace(amdVbios, 0x21);
        Assert.True(GpuVbiosParser.TryParse(amdVbios, out var gpuInfo));
        Assert.Equal("AMD / ATI", gpuInfo!.VendorName);
        Assert.Equal(0x21, gpuInfo.Images[0].ChecksumOffset);
        Assert.True(gpuInfo.Images[0].ChecksumValid);

        // 3. FlashRecoverySheetGenerator
        var det = FirmwareDetector.Detect(buf);
        var sec = new UniversalSecurityAnalyzer().AnalyzeFull(buf, det.Container);
        string md = FlashRecoverySheetGenerator.Generate(buf, buf, "orig.bin", "mod.bin", det, sec);
        Assert.Contains("SHA-256", md);
        Assert.Contains("Error 280", md);
        Assert.Contains("CH341A", md);
        Assert.Contains("Clear CMOS", md);
    }

    [Fact]
    public void PatchPackLibrary_AssessCompatibility_IntelXeonC621_AmdAm5_Lga1151_And_LegacyAmi8()
    {
        var bdrGuid = new Guid("56E14F88-234B-4C34-B204-299670447247");
        var smmGuid = new Guid("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014");
        var aodGuid = new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D");
        var setupGuid = new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21");

        // 1. Gigabyte C621 AORUS XTREME (Intel Xeon-SP Purley + $BDR + PiSmmCpuDxeSmm + SocketIioConfig)
        byte[] c621Raw = new byte[0x400];
        new Guid("DD84017E-7F52-48F9-B16E-50ED9E0DBE27").ToByteArray().CopyTo(c621Raw, 0x100);
        var c621Img = new StubFirmwareImage("C621AORUSXTREME.F3", FirmwareFamily.UefiAmiAptio, c621Raw,
            new[] { new FlashRegion { Kind = FlashRegionKind.FlashDescriptor, Offset = 0, Length = 0x1000 } },
            new[] { bdrGuid, smmGuid, setupGuid });

        var c621Map = PatchPackLibrary.AssessAll(c621Img).ToDictionary(a => a.Pack.Id);
        Assert.Equal(PatchPackMatchLevel.Compatible, c621Map["gigabyte-bdr-bypass"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, c621Map["asrock-am5-600-800"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, c621Map["asus-c6h-vrm"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, c621Map["skl-to-cfl-smm-cpuid"].Level); // Xeon/HEDT excluded!

        // 2. ASRock AM5 board (AMD EFS + AodDXE + Setup)
        var am5Img = new StubFirmwareImage("B650M_ASRock_3.30.ROM", FirmwareFamily.UefiAmiAptio, new byte[0x200],
            new[] { new FlashRegion { Kind = FlashRegionKind.AmdEfs, Offset = 0, Length = 0x1000 } },
            new[] { aodGuid, setupGuid });
        var am5Map = PatchPackLibrary.AssessAll(am5Img).ToDictionary(a => a.Pack.Id);
        Assert.Equal(PatchPackMatchLevel.Compatible, am5Map["asrock-am5-600-800"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, am5Map["rebar-uefi"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, am5Map["cfg-lock-msr-e2"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, am5Map["skl-to-cfl-smm-cpuid"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, am5Map["gigabyte-bdr-bypass"].Level);

        // 3. Intel 100/200-series LGA1151 (Intel IFD + PiSmmCpuDxeSmm, NOT Xeon/HEDT)
        var lgaImg = new StubFirmwareImage("M8I_Z170.bin", FirmwareFamily.UefiAmiAptio, new byte[0x200],
            new[] { new FlashRegion { Kind = FlashRegionKind.FlashDescriptor, Offset = 0, Length = 0x1000 } },
            new[] { smmGuid, setupGuid });
        var lgaMap = PatchPackLibrary.AssessAll(lgaImg).ToDictionary(a => a.Pack.Id);
        Assert.Equal(PatchPackMatchLevel.Compatible, lgaMap["skl-to-cfl-smm-cpuid"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, lgaMap["asrock-am5-600-800"].Level);

        // 4. Legacy AMIBIOS8: all UEFI packs must be Incompatible
        var ami8Img = new StubFirmwareImage("P5E3PRO.ROM", FirmwareFamily.LegacyAmiBios8, new byte[0x200],
            Array.Empty<FlashRegion>(), Array.Empty<Guid>());
        var ami8Map = PatchPackLibrary.AssessAll(ami8Img).ToDictionary(a => a.Pack.Id);
        // UEFI packs must stay Incompatible on an AMIBIOS8 image ...
        Assert.Equal(PatchPackMatchLevel.Incompatible, ami8Map["asrock-am5-600-800"].Level);
        Assert.Equal(PatchPackMatchLevel.Incompatible, ami8Map["skl-to-cfl-smm-cpuid"].Level);
        // ... while the two legacy AMIBIOS8 X58 packs are now scoped to LegacyAmiBios8 (QC D4) and
        // therefore apply to their own family instead of being "POSSIBLE" on every UEFI ROM.
        Assert.Equal(PatchPackMatchLevel.Possible, ami8Map["legacy-ami8-x58-mc-cfg-unlock"].Level);
        Assert.Equal(PatchPackMatchLevel.Possible, ami8Map["legacy-ami8-x58-uclk-unlock"].Level);
    }

    private sealed class StubFirmwareImage : IFirmwareImage
    {
        public StubFirmwareImage(string name, FirmwareFamily family, byte[] raw, IReadOnlyList<FlashRegion> regions, IEnumerable<Guid> guids)
        {
            SourceName = name;
            Family = family;
            RawBytes = raw;
            Regions = regions;
            RootNode = new FirmwareNode { Id = "root", Kind = FirmwareNodeKind.Root, Name = name };
            int i = 0;
            foreach (var g in guids)
                RootNode.AddChild(new FirmwareNode { Id = $"f{i++}", Kind = FirmwareNodeKind.FfsFile, Name = g.ToString(), FileGuid = g });
        }

        public string SourceName { get; }
        public FirmwareFamily Family { get; }
        public byte[] RawBytes { get; }
        public ContainerInfo Container { get; } = new();
        public FirmwareNode RootNode { get; }
        public IReadOnlyList<FlashRegion> Regions { get; }
        public IReadOnlyList<string> Warnings { get; } = Array.Empty<string>();
        public ISetupModel? Setup => null;
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => node.DecodedPayload;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => BuildResult.Fail("stub");
    }

    [Fact]
    public void GlobalRomSearcher_Utf16Le_Ascii_HexWildcard_AndAutoMode()
    {
        var img = new StubFirmwareImage("test.rom", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            Array.Empty<FlashRegion>(), Array.Empty<Guid>());

        // Build a nested FV -> LZMA -> Inner FV -> PciBusDxe -> PE32 leaf payload
        byte[] payload = new byte[256];
        byte[] utf16 = Encoding.Unicode.GetBytes("PCI Out of Resources condition");
        Buffer.BlockCopy(utf16, 0, payload, 16, utf16.Length);
        byte[] ascii = Encoding.ASCII.GetBytes("AORUS_BOARD_REV1");
        Buffer.BlockCopy(ascii, 0, payload, 120, ascii.Length);
        byte[] sig = { 0x48, 0x83, 0xEC, 0x28, 0x48, 0x8B, 0x05 };
        Buffer.BlockCopy(sig, 0, payload, 180, sig.Length);

        var fv = new FirmwareNode { Id = "fv0", Kind = FirmwareNodeKind.FirmwareVolume, Name = "FV @0x00100000" };
        var lzma = new FirmwareNode { Id = "lz0", Kind = FirmwareNodeKind.FfsSection, Name = "GUID_DEFINED [LZMA]", Codec = CodecId.Lzma };
        var file = new FirmwareNode { Id = "f0", Kind = FirmwareNodeKind.FfsFile, Name = "PciBusDxe (93B80004)" };
        var sec = new FirmwareNode
        {
            Id = "f0_s0",
            Kind = FirmwareNodeKind.FfsSection,
            Name = "PE32",
            Offset = 0x2000,
            Length = payload.Length,
            DecodedPayload = payload,
        };
        file.AddChild(sec);
        lzma.AddChild(file);
        fv.AddChild(lzma);
        img.RootNode.AddChild(fv);

        // 1. Auto mode finds UTF-16LE UEFI string case-insensitively
        var utf16Hits = GlobalRomSearcher.Search(img, "pci out of resources", RomSearchMode.Auto);
        Assert.Equal(1, utf16Hits.Count);
        Assert.Equal("UTF-16LE", utf16Hits[0].MatchKind);
        Assert.Equal("f0_s0", utf16Hits[0].NodeId);
        Assert.Equal(16, utf16Hits[0].PayloadOffset);
        Assert.Contains("PciBusDxe", utf16Hits[0].NodeName);
        Assert.Contains("PCI Out of Resources", utf16Hits[0].Preview);

        // 2. ASCII mode finds ASCII string
        var asciiHits = GlobalRomSearcher.Search(img, "aorus_board", RomSearchMode.Ascii);
        Assert.Equal(1, asciiHits.Count);
        Assert.Equal("ASCII", asciiHits[0].MatchKind);
        Assert.Equal(120, asciiHits[0].PayloadOffset);

        // 3. Auto mode detects space-separated hex with wildcard and matches
        var hexAutoHits = GlobalRomSearcher.Search(img, "48 83 EC .. 48 8B", RomSearchMode.Auto);
        Assert.Equal(1, hexAutoHits.Count);
        Assert.Equal("HEX", hexAutoHits[0].MatchKind);
        Assert.Equal(180, hexAutoHits[0].PayloadOffset);

        // 4. Explicit Hex mode supports single-nibble wildcard (`2.`)
        var hexNibbleHits = GlobalRomSearcher.Search(img, "4883EC2.488B", RomSearchMode.Hex);
        Assert.Equal(1, hexNibbleHits.Count);
        Assert.Equal(180, hexNibbleHits[0].PayloadOffset);
    }

    [Fact]
    public void ParameterizedModRecipe_Contract_AndOverrideDispatch()
    {
        var recipe = new StubParameterizedRecipe();
        Assert.Equal(2, recipe.Parameters.Count);
        Assert.Equal("56T", recipe.Parameters[0].DefaultValue);

        var img = new StubFirmwareImage("test.rom", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            Array.Empty<FlashRegion>(), Array.Empty<Guid>());

        var defaultPreview = recipe.Preview(img);
        Assert.Contains("56T", defaultPreview.Summary);

        var customPreview = recipe.Preview(img, new Dictionary<string, string> { ["MmioHighBase"] = "40T" });
        Assert.Contains("40T", customPreview.Summary);

        var customPlan = recipe.BuildPlan(img, new Dictionary<string, string> { ["MmioHighBase"] = "1T" });
        Assert.True(customPlan.Success);
        Assert.Contains("1T", customPlan.Summary);
    }

    private sealed class StubParameterizedRecipe : IParameterizedModRecipe
    {
        public string Id => "test.stub-param";
        public string Name => "Stub Parameterized Recipe";
        public string Description => "Unit-test parameterized recipe";
        public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
        public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[] { FirmwareFamily.UefiAmiAptio };
        public IReadOnlyList<ModRecipeParameter> Parameters { get; } = new[]
        {
            new ModRecipeParameter("MmioHighBase", "MMIO High Base", "56T", new[] { "56T", "40T", "1T" }, "Target MMIOH base"),
            new ModRecipeParameter("Above4G", "Above 4G Decoding", "Enabled", new[] { "Enabled", "Keep" }),
        };

        public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
        public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

        public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
        {
            string mBase = parameters != null && parameters.TryGetValue("MmioHighBase", out string? v) ? v : "56T";
            return new ModRecipePreview { IsApplicable = true, Summary = $"MMIOH={mBase}" };
        }

        public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
        {
            string mBase = parameters != null && parameters.TryGetValue("MmioHighBase", out string? v) ? v : "56T";
            return new ModRecipeResult { Success = true, Summary = $"Applied MMIOH={mBase}" };
        }
    }

    [Fact]
    public void Wave9_Crit01_Crit02_HedtPatchPacks_Decode22000_AndRequireHedt()
    {
        // CRIT-01: Verify hedt-x299-dram-2200 and hedt-rampagevi-dram-2200 decode u32 max == 22000 (> min == 10000)
        foreach (string packId in new[] { "hedt-x299-dram-2200", "hedt-rampagevi-dram-2200" })
        {
            Assert.True(PatchPackLibrary.TryGet(packId, out var pack) && pack != null);
            var rule = pack!.Rules[0];
            uint oldMax = BinaryCursor.ReadU32LE(rule.FindBytes, 4);
            uint newMax = BinaryCursor.ReadU32LE(rule.ReplaceBytes, 4);
            uint minVal = BinaryCursor.ReadU32LE(rule.ReplaceBytes, 8);
            Assert.Equal(21000u, oldMax);
            Assert.Equal(22000u, newMax);
            Assert.Equal(10000u, minVal);
            Assert.True(newMax > minVal);
        }

        // CRIT-02: All 9 hedt-* packs must require HEDT/Xeon and NEVER exclude HEDT/Xeon
        var hedtPacks = PatchPackLibrary.All.Where(p => p.Id.StartsWith("hedt-", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(9, hedtPacks.Count);
        Assert.True(hedtPacks.All(p => p.RequireXeonOrHedt && !p.ExcludeXeonOrHedt));

        var setupGuid = new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21");
        var intelRegions = new[] { new FlashRegion { Kind = FlashRegionKind.IntelMe, Name = "ME", Offset = 0x3000, Length = 0x10000 } };

        // Consumer ASUS Z390 M11G must reject hedt-x299-dram-2200
        var consumerImg = new StubFirmwareImage("ASUS_M11G_Z390.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(), intelRegions, new[] { setupGuid });
        Assert.True(PatchPackLibrary.TryGet("hedt-x299-dram-2200", out var x299Pack));
        var consumerAssess = PatchPackLibrary.AssessCompatibility(x299Pack!, consumerImg);
        Assert.Equal(PatchPackMatchLevel.Incompatible, consumerAssess.Level);

        // Actual ASUS X299 HEDT must accept hedt-x299-dram-2200
        // X299 packs are gated to the client-PCH PowerMgmtDxe (F7731B4C) so they no longer show Compatible on
        // W790/C621 (server PCH, no PowerMgmtDxe) — the HEDT stub must carry that marker too.
        var clientPchPm = new Guid("F7731B4C-58A2-4DF4-8980-5645D39ECE58");
        var hedtImg = new StubFirmwareImage("ASUS_STRIX_X299-E.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(), intelRegions, new[] { setupGuid, clientPchPm });
        var hedtAssess = PatchPackLibrary.AssessCompatibility(x299Pack!, hedtImg);
        Assert.Equal(PatchPackMatchLevel.Compatible, hedtAssess.Level);
    }

    [Fact]
    public void Wave9_AmdApcbParser_ParsesHeaderGroupsTokensAndChecksum()
    {
        // Build a valid APCB v3 block with Group 0x1704 (MEMG) + Group 0x3000 (TOKN) containing 2 memory tokens
        using var ms = new MemoryStream();
        ms.Write(new byte[0x20]); // 32B APCB header placeholder

        // Group 1: MEMG (0x1704), 16B header + 16B type entry = 32B
        byte[] g1 = new byte[32];
        Encoding.ASCII.GetBytes("MEMG").CopyTo(g1, 0);
        BinaryCursor.WriteU16LE(g1, 4, AmdApcbParser.GroupIdMemory);
        BinaryCursor.WriteU16LE(g1, 6, 16);
        BinaryCursor.WriteU16LE(g1, 8, 1);
        BinaryCursor.WriteU32LE(g1, 12, 32);
        BinaryCursor.WriteU16LE(g1, 16, AmdApcbParser.GroupIdMemory);
        BinaryCursor.WriteU16LE(g1, 18, 0x0001);
        BinaryCursor.WriteU16LE(g1, 20, 16);
        ms.Write(g1);

        // Group 2: TOKN (0x3000), 16B header + 16B type header + 2 * 8B tokens = 48B
        byte[] g2 = new byte[48];
        Encoding.ASCII.GetBytes("TOKN").CopyTo(g2, 0);
        BinaryCursor.WriteU16LE(g2, 4, AmdApcbParser.GroupIdTokens);
        BinaryCursor.WriteU16LE(g2, 6, 16);
        BinaryCursor.WriteU16LE(g2, 8, 1);
        BinaryCursor.WriteU32LE(g2, 12, 48);
        BinaryCursor.WriteU16LE(g2, 16, AmdApcbParser.GroupIdTokens);
        BinaryCursor.WriteU16LE(g2, 18, 0x0001); // U8 tokens
        BinaryCursor.WriteU16LE(g2, 20, 32);
        BinaryCursor.WriteU32LE(g2, 32, 0x5E7762D4u); // APCB_TOKEN_UID_MEM_PROC_ODT
        BinaryCursor.WriteU32LE(g2, 36, 48u);
        BinaryCursor.WriteU32LE(g2, 40, 0xD2C78E41u); // APCB_TOKEN_UID_MEM_CONTEXT_RESTORE
        BinaryCursor.WriteU32LE(g2, 44, 1u);
        ms.Write(g2);

        byte[] apcb = ms.ToArray();
        Encoding.ASCII.GetBytes("APCB").CopyTo(apcb, 0);
        BinaryCursor.WriteU16LE(apcb, 4, 0x20);
        BinaryCursor.WriteU16LE(apcb, 6, 0x0030);
        BinaryCursor.WriteU32LE(apcb, 8, (uint)apcb.Length);
        BinaryCursor.WriteU32LE(apcb, 12, 0x12345678u);
        AmdApcbParser.RepairChecksum(apcb);

        var report = AmdApcbParser.Parse(apcb);
        Assert.True(report.HasApcb);
        Assert.Equal(1, report.Blocks.Count);
        Assert.True(report.AllChecksumsValid);
        Assert.Equal(2, report.TotalGroups);
        Assert.Equal(2, report.TotalTokens);
        Assert.Equal(2, report.TotalKnownMemoryTokens);
        Assert.True(report.Blocks[0].AllTokens.Any(t => t.Name.Contains("PROC_ODT") && t.RawValue == 48));
        Assert.True(report.Blocks[0].AllTokens.Any(t => t.Name.Contains("CONTEXT_RESTORE") && t.RawValue == 1));
    }

    [Fact]
    public void Wave9_AcpiTableParser_DecodesNfitPcatPmttHmat()
    {
        // Build NFIT (36B hdr + 4B rsv + 8B SPA + 8B RegionMap = 56B)
        byte[] nfit = new byte[56];
        Encoding.ASCII.GetBytes("NFIT").CopyTo(nfit, 0);
        BinaryCursor.WriteU32LE(nfit, 4, (uint)nfit.Length);
        nfit[8] = 1;
        Encoding.ASCII.GetBytes("INTEL ").CopyTo(nfit, 10);
        Encoding.ASCII.GetBytes("PURLEY  ").CopyTo(nfit, 16);
        BinaryCursor.WriteU16LE(nfit, 0x28, 0); BinaryCursor.WriteU16LE(nfit, 0x2A, 8); // Type 0 SPA
        BinaryCursor.WriteU16LE(nfit, 0x30, 1); BinaryCursor.WriteU16LE(nfit, 0x32, 8); // Type 1 Region Map
        AcpiTableParser.RepairChecksum(nfit);

        // Build PCAT (36B hdr + 4B rsv + 12B Type 0 Platform Capability Info with 1LM|2LM|AppDirect = 0x0B)
        byte[] pcat = new byte[52];
        Encoding.ASCII.GetBytes("PCAT").CopyTo(pcat, 0);
        BinaryCursor.WriteU32LE(pcat, 4, (uint)pcat.Length);
        pcat[8] = 1;
        Encoding.ASCII.GetBytes("INTEL ").CopyTo(pcat, 10);
        Encoding.ASCII.GetBytes("PURLEY  ").CopyTo(pcat, 16);
        BinaryCursor.WriteU16LE(pcat, 0x28, 0); BinaryCursor.WriteU16LE(pcat, 0x2A, 12);
        pcat[0x28 + 9] = 0x0B; // 1LM | 2LM | AppDirect
        AcpiTableParser.RepairChecksum(pcat);

        byte[] combined = new byte[nfit.Length + pcat.Length];
        Buffer.BlockCopy(nfit, 0, combined, 0, nfit.Length);
        Buffer.BlockCopy(pcat, 0, combined, nfit.Length, pcat.Length);

        var tables = AcpiTableParser.ScanTables(combined, requireValidChecksum: true);
        Assert.Equal(2, tables.Count);
        var n = tables.First(t => t.Signature == "NFIT");
        Assert.NotNull(n.Pmem);
        Assert.Equal(2, n.Pmem!.SubStructureCount);
        Assert.Contains("SPA=1", n.Pmem.Summary);

        var p = tables.First(t => t.Signature == "PCAT");
        Assert.NotNull(p.Pmem);
        Assert.Equal(1, p.Pmem!.SubStructureCount);
        Assert.True(p.Pmem.Details.Any(d => d.Contains("1LM") && d.Contains("2LM") && d.Contains("AppDirect")));
    }

    // ---- Synthetic binary builders ----

    private static byte[] BuildSyntheticIfdV1Rom(bool locked)
    {
        byte[] rom = new byte[0x40000]; // 256 KB
        rom.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        // FLMAP0: FCBA=0x03 (0x30), NC=0, FRBA=0x04 (0x40), NR=3 (4 regions: 0..3)
        BinaryCursor.WriteU32LE(rom, 0x14, 0x03040003u);
        // FLMAP1: FMBA=0x08 (0x80), NM=2 (3 masters), FPSBA=0x10 (0x100), PSL=4
        BinaryCursor.WriteU32LE(rom, 0x18, 0x04100208u);
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000020u);

        // FREG0 (IFD): 0x00000..0x00FFF -> Base=0, Limit=0
        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u);
        // FREG1 (BIOS): 0x20000..0x3FFFF -> Base=0x20, Limit=0x3F
        BinaryCursor.WriteU32LE(rom, 0x44, (0x003Fu << 16) | 0x0020u);
        // FREG2 (ME): 0x01000..0x1EFFF -> Base=0x01, Limit=0x1E
        BinaryCursor.WriteU32LE(rom, 0x48, (0x001Eu << 16) | 0x0001u);
        // FREG3 (GbE): 0x1F000..0x1FFFF -> Base=0x1F, Limit=0x1F
        BinaryCursor.WriteU32LE(rom, 0x4C, (0x001Fu << 16) | 0x001Fu);
        // FREG4 (PDR): unused v1 sentinel 0x00001FFF
        BinaryCursor.WriteU32LE(rom, 0x50, 0x00001FFFu);

        // FLMSTR1 at 0x80: RequesterId=0x0000; locked = Read 0x0B (Desc+BIOS+GbE), Write 0x0A (BIOS+GbE only)
        uint flmstr1 = locked ? 0x0A0B0000u : 0xFFFF0000u;
        BinaryCursor.WriteU32LE(rom, 0x80, flmstr1);
        BinaryCursor.WriteU32LE(rom, 0x84, 0x0D0D0000u);
        BinaryCursor.WriteU32LE(rom, 0x88, 0x08080118u);
        return rom;
    }

    private static byte[] BuildSyntheticIfdV2Rom(bool locked)
    {
        byte[] rom = new byte[0x40000]; // 256 KB
        rom.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        // FLMAP0: FCBA=0x03, FRBA=0x04, NR=0 (v2 Skylake+ reserved 0)
        BinaryCursor.WriteU32LE(rom, 0x14, 0x00040003u);
        // FLMAP1: FMBA=0x08 (0x80), NM=2 (3 masters)
        BinaryCursor.WriteU32LE(rom, 0x18, 0x04100208u);
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000020u);

        // Initialize FREG0..FREG11 to v2 unused sentinel 0x00007FFF
        for (int i = 0; i < 12; i++)
            BinaryCursor.WriteU32LE(rom, 0x40 + i * 4, 0x00007FFFu);

        // FREG0 (IFD): 0x00000..0x00FFF
        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u);
        // FREG1 (BIOS): 0x10000..0x2FFFF
        BinaryCursor.WriteU32LE(rom, 0x44, (0x002Fu << 16) | 0x0010u);
        // FREG2 (ME): 0x01000..0x0FFFF
        BinaryCursor.WriteU32LE(rom, 0x48, (0x000Fu << 16) | 0x0001u);
        // FREG8 (EC): 0x30000..0x3FFFF
        BinaryCursor.WriteU32LE(rom, 0x40 + 8 * 4, (0x003Fu << 16) | 0x0030u);

        // FLMSTR1 at 0x80: v2 layout [7:0]=ReqId (0x42), [19:8]=ReadMask, [31:20]=WriteMask
        uint flmstr1 = locked ? ((0x002u << 20) | (0x003u << 8) | 0x42u) : (0xFFFFFF00u | 0x42u);
        BinaryCursor.WriteU32LE(rom, 0x80, flmstr1);
        return rom;
    }

    private static byte[] BuildSyntheticAmdEfsRom(bool includePsbSigning)
    {
        byte[] rom = new byte[0x60000]; // 384 KB
        rom.AsSpan().Fill(0xFF);

        // EFS at 0x20000
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000); // $PSP
        BinaryCursor.WriteU32LE(rom, 0x20028, 0x23000); // $BHD

        // $PSP at 0x21000 (3 entries: 0x00 AMD Key, 0x05 RTM Key, 0x40 -> $PL2 at 0x22000)
        int pspOff = 0x21000;
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, pspOff);
        BinaryCursor.WriteU32LE(rom, pspOff + 8, 3);
        // Entry 0: Type 0x00
        rom[pspOff + 16] = 0x00; BinaryCursor.WriteU32LE(rom, pspOff + 20, 0x400); BinaryCursor.WriteU64LE(rom, pspOff + 24, 0x24000UL | (1UL << 62));
        // Entry 1: Type 0x05 (BIOS RTM Public Key) or 0x01
        rom[pspOff + 32] = includePsbSigning ? (byte)0x05 : (byte)0x01;
        BinaryCursor.WriteU32LE(rom, pspOff + 36, 0x400); BinaryCursor.WriteU64LE(rom, pspOff + 40, 0x24400UL | (1UL << 62));
        // Entry 2: Type 0x40 ($PL2)
        rom[pspOff + 48] = 0x40; BinaryCursor.WriteU32LE(rom, pspOff + 52, 0x40); BinaryCursor.WriteU64LE(rom, pspOff + 56, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pspOff, 16 + 3 * 16));

        // $PL2 at 0x22000 (1 entry: Type 0x07 BIOS RTM Signature)
        int pl2Off = 0x22000;
        Encoding.ASCII.GetBytes("$PL2").CopyTo(rom, pl2Off);
        BinaryCursor.WriteU32LE(rom, pl2Off + 8, 1);
        rom[pl2Off + 16] = includePsbSigning ? (byte)0x07 : (byte)0x08;
        BinaryCursor.WriteU32LE(rom, pl2Off + 20, 0x100);
        BinaryCursor.WriteU64LE(rom, pl2Off + 24, 0x24800UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(pl2Off, 16 + 16));

        // $BHD at 0x23000 (2 entries: 0x62 BIOS Reset Image at 0x40000, 0x66 Microcode at 0x50000)
        int bhdOff = 0x23000;
        Encoding.ASCII.GetBytes("$BHD").CopyTo(rom, bhdOff);
        BinaryCursor.WriteU32LE(rom, bhdOff + 8, 2);
        // Entry 0 (24B): Type 0x62
        rom[bhdOff + 16] = 0x62; rom[bhdOff + 18] = 0x01; // ResetImage flag
        BinaryCursor.WriteU32LE(rom, bhdOff + 20, 0x10000);
        BinaryCursor.WriteU64LE(rom, bhdOff + 24, 0x40000UL | (1UL << 62));
        BinaryCursor.WriteU64LE(rom, bhdOff + 32, 0x76000000UL);
        // Entry 1 (24B): Type 0x66
        rom[bhdOff + 40] = 0x66;
        BinaryCursor.WriteU32LE(rom, bhdOff + 44, 0x1000);
        BinaryCursor.WriteU64LE(rom, bhdOff + 48, 0x50000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(bhdOff, 16 + 2 * 24));

        // Minimal UEFI FV inside $BHD 0x62
        WriteMinimalFvHeader(rom, 0x40000, 0x10000);
        return rom;
    }

    private static byte[] BuildSyntheticDellPfs(byte[] biosFv, bool withSignature)
    {
        byte[] sig = withSignature ? new byte[256] : Array.Empty<byte>();
        int secHdrSize = 0x38;
        int payloadSize = secHdrSize + biosFv.Length + sig.Length;
        byte[] pfs = new byte[16 + payloadSize + 16];

        // Header
        Encoding.ASCII.GetBytes("PFS.HDR.").CopyTo(pfs, 0);
        BinaryCursor.WriteU32LE(pfs, 8, 1);
        BinaryCursor.WriteU32LE(pfs, 12, (uint)payloadSize);

        // Section 0
        int s = 16;
        Guid.NewGuid().ToByteArray().CopyTo(pfs, s);
        BinaryCursor.WriteU32LE(pfs, s + 16, 1);
        BinaryCursor.WriteU16LE(pfs, s + 24, 1);  // Major
        BinaryCursor.WriteU16LE(pfs, s + 26, 18); // Minor
        BinaryCursor.WriteU16LE(pfs, s + 28, 0);
        BinaryCursor.WriteU16LE(pfs, s + 30, 0);
        BinaryCursor.WriteU32LE(pfs, s + 40, (uint)biosFv.Length);
        BinaryCursor.WriteU32LE(pfs, s + 44, (uint)sig.Length);
        Buffer.BlockCopy(biosFv, 0, pfs, s + secHdrSize, biosFv.Length);
        if (sig.Length > 0) Buffer.BlockCopy(sig, 0, pfs, s + secHdrSize + biosFv.Length, sig.Length);

        // Footer
        int f = 16 + payloadSize;
        BinaryCursor.WriteU32LE(pfs, f, (uint)payloadSize);
        BinaryCursor.WriteU32LE(pfs, f + 4, Checksums.Crc32(pfs.AsSpan(0, f)));
        Encoding.ASCII.GetBytes("PFS.FTR.").CopyTo(pfs, f + 8);
        return pfs;
    }

    private static byte[] BuildSyntheticOptionRom(ushort vid, ushort did, int blocks512, byte codeType, bool isLast, bool fixChecksum)
    {
        byte[] rom = new byte[blocks512 * 512];
        BinaryCursor.WriteU16LE(rom, 0, OptionRomParser.RomSignature);
        rom[2] = (byte)blocks512;
        BinaryCursor.WriteU16LE(rom, 0x18, 0x0040); // PcirOffset

        int p = 0x40;
        Encoding.ASCII.GetBytes("PCIR").CopyTo(rom, p);
        BinaryCursor.WriteU16LE(rom, p + 4, vid);
        BinaryCursor.WriteU16LE(rom, p + 6, did);
        BinaryCursor.WriteU16LE(rom, p + 10, 0x18); // StructLength=24
        rom[p + 12] = 0x00;
        rom[p + 15] = 0x03; // Display class
        BinaryCursor.WriteU16LE(rom, p + 16, (ushort)blocks512);
        BinaryCursor.WriteU16LE(rom, p + 18, 0x0102);
        rom[p + 20] = codeType;
        rom[p + 21] = isLast ? (byte)0x80 : (byte)0x00;

        if (fixChecksum)
            OptionRomParser.RepairChecksum(rom);
        return rom;
    }

    private static byte[] BuildSyntheticSlic(string oemId, string oemTableId)
    {
        byte[] slic = new byte[AcpiTableParser.SlicTableSize];
        Encoding.ASCII.GetBytes("SLIC").CopyTo(slic, 0);
        BinaryCursor.WriteU32LE(slic, 4, (uint)slic.Length);
        slic[8] = 1;
        WritePadded(slic.AsSpan(10, 6), oemId);
        WritePadded(slic.AsSpan(16, 8), oemTableId);
        Encoding.ASCII.GetBytes("MSFT").CopyTo(slic, 28);

        // PubKey at 0x24
        BinaryCursor.WriteU32LE(slic, 0x24, 0);
        BinaryCursor.WriteU32LE(slic, 0x28, 156);
        Encoding.ASCII.GetBytes("RSA1").CopyTo(slic, 0x34);
        BinaryCursor.WriteU32LE(slic, 0x38, 1024);

        // Marker at 0xC0
        BinaryCursor.WriteU32LE(slic, 0xC0, 1);
        BinaryCursor.WriteU32LE(slic, 0xC4, 182);
        BinaryCursor.WriteU32LE(slic, 0xC8, 0x00020001u);
        WritePadded(slic.AsSpan(0xCC, 6), oemId);
        WritePadded(slic.AsSpan(0xD2, 8), oemTableId);
        Encoding.ASCII.GetBytes("WINDOWS ").CopyTo(slic, 0xDA);
        BinaryCursor.WriteU32LE(slic, 0xE2, 0x00020001u);

        AcpiTableParser.RepairChecksum(slic);
        return slic;
    }

    private static byte[] BuildSyntheticMsdm(string oemId, string oemTableId, string key)
    {
        byte[] msdm = new byte[AcpiTableParser.MsdmTableSize];
        Encoding.ASCII.GetBytes("MSDM").CopyTo(msdm, 0);
        BinaryCursor.WriteU32LE(msdm, 4, (uint)msdm.Length);
        msdm[8] = 3;
        WritePadded(msdm.AsSpan(10, 6), oemId);
        WritePadded(msdm.AsSpan(16, 8), oemTableId);
        Encoding.ASCII.GetBytes("AMI ").CopyTo(msdm, 28);
        BinaryCursor.WriteU32LE(msdm, 0x24, 1);
        BinaryCursor.WriteU32LE(msdm, 0x2C, 1);
        BinaryCursor.WriteU32LE(msdm, 0x34, 29);
        Encoding.ASCII.GetBytes(key).AsSpan(0, 29).CopyTo(msdm.AsSpan(0x38, 29));
        AcpiTableParser.RepairChecksum(msdm);
        return msdm;
    }

    private static void WriteMinimalFvHeader(byte[] buf, int offset, int fvLength)
    {
        new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(buf, offset + 0x10);
        BinaryCursor.WriteU64LE(buf, offset + 0x20, (ulong)fvLength);
        Encoding.ASCII.GetBytes("_FVH").CopyTo(buf, offset + 0x28);
        BinaryCursor.WriteU32LE(buf, offset + 0x2C, 0x00000800u); // ERASE_POLARITY
        BinaryCursor.WriteU16LE(buf, offset + 0x30, 0x0048); // HeaderLength = 72
        buf[offset + 0x37] = 0x02; // Revision 2
        BinaryCursor.WriteU32LE(buf, offset + 0x38, (uint)(fvLength / 0x1000));
        BinaryCursor.WriteU32LE(buf, offset + 0x3C, 0x1000);
        Checksums.FixSum16LEInPlace(buf.AsSpan(offset, 0x48), 0x32);
    }

    private static int WriteNullStr(byte[] buf, int offset, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        Buffer.BlockCopy(bytes, 0, buf, offset, bytes.Length);
        buf[offset + bytes.Length] = 0;
        return offset + bytes.Length + 1;
    }

    private static void WritePadded(Span<byte> dest, string value)
    {
        dest.Fill((byte)' ');
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        bytes.AsSpan(0, Math.Min(dest.Length, bytes.Length)).CopyTo(dest);
    }
}
