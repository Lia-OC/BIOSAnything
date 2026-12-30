using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Security;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-26 QC-fix C round:
/// D10 pack metadata, HAP strap resolution (PSL/ME generation), Boot Guard semantics
/// (IBBS flags, FIT placeholders), AMD PSB ($PSP 0x05+0x07 only), BIOS Guard platform gating,
/// and the new dry-run verified AM5 / LGA1851 / Z790 packs.
/// </summary>
public sealed class SecurityAndPackFixTests
{
    // ---------------------------------------------------------------- D10 pack metadata

    [Fact]
    public void PatchPackLibrary_NoEmptyVendorKeyword_AndPacksHaveVendorOrGuidGate()
    {
        // Packs that are deliberately generic (core-module patches / legacy AMIBIOS8 module rules).
        var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "rebar-uefi", "cfg-lock-msr-e2",
            "legacy-ami8-x58-mc-cfg-unlock", "legacy-ami8-x58-uclk-unlock",
        };

        foreach (var p in PatchPackLibrary.All)
        {
            Assert.True(p.VendorKeyword != "", $"{p.Id}: VendorKeyword must be null (no vendor gate) or a real vendor, not an empty string");
            if (!generic.Contains(p.Id))
            {
                bool gated = !string.IsNullOrWhiteSpace(p.VendorKeyword) || p.RequiredGuids.Count > 0;
                Assert.True(gated, $"{p.Id}: has neither VendorKeyword nor RequiredGuids (D10 Compatible-but-0-hit class)");
            }
        }

        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("ASUS", map["asus-z890-ocmr-other-ceilings"].VendorKeyword);
        Assert.True(map["asus-z890-ocmr-other-ceilings"].RequiredGuids.Contains(new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21")));

        // intel-server-pl12-ifr-cap: every rule targets SocketSetup 6B6FD380; must be listed + HEDT-scoped
        Assert.True(map["intel-server-pl12-ifr-cap"].RequiredGuids.Contains(new Guid("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666")));
        Assert.True(map["intel-server-pl12-ifr-cap"].RequireXeonOrHedt);
        Assert.Null(map["intel-server-pl12-ifr-cap"].VendorKeyword);

        // Lenovo T580: vendor detector returns "Lenovo/Phoenix" on the .FL1 -> vendor keyword + rule GUIDs
        Assert.Equal("Lenovo", map["lenovo-thinkpad-t580-unlock"].VendorKeyword);
        Assert.True(map["lenovo-thinkpad-t580-unlock"].RequiredGuids.Contains(new Guid("32442D09-1D11-4E27-8AAB-90FE6ACB0489")));

        // Acer AN515-58: vendor detector reports only "Insyde" (no Acer token) -> GUID gate, no vendor keyword
        Assert.Null(map["acer-an515-58-runtime-unlock"].VendorKeyword);
        Assert.True(map["acer-an515-58-runtime-unlock"].RequiredGuids.Contains(new Guid("FE3542FE-C1D3-4EF8-657C-8048606FF670")));

        Assert.True(map["wrx80-aod-cpu-1800"].RequiredGuids.Contains(new Guid("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5")));
        Assert.True(map["wrx80-pbs-vrm-2000"].RequiredGuids.Contains(new Guid("BBB77CB9-762D-436C-AC40-8EE4901C3446")));
        Assert.True(map["epyc-cbs-pbo-default"].RequiredGuids.Contains(new Guid("8E38A88A-C267-4131-A8CD-C0BC80A24CB5")));
        Assert.True(map["epyc-cbs-ctdp-default"].RequiredGuids.Contains(new Guid("8E38A88A-C267-4131-A8CD-C0BC80A24CB5")));
        Assert.True(map["epyc-cbs-tdp-control-default"].RequiredGuids.Contains(new Guid("2E1B8E61-9D16-466B-A802-3B1E92EA95EC")));

        // Legacy AMIBIOS8 packs stay GUID-less (module-number rules) but legacy-only
        foreach (var id in new[] { "legacy-ami8-x58-mc-cfg-unlock", "legacy-ami8-x58-uclk-unlock" })
        {
            Assert.Equal(0, map[id].RequiredGuids.Count);
            Assert.Equal(1, map[id].TargetFamilies.Count);
            Assert.Equal(FirmwareFamily.LegacyAmiBios8, map[id].TargetFamilies[0]);
        }
    }

    [Fact]
    public void PatchPackLibrary_NewVerifiedPacks_HaveRulesGuidsAndExpectedHits()
    {
        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var nitro = map["am5-aod-ddr5-nitro-training"];
        Assert.Equal(7, nitro.Rules.Count);
        Assert.Equal(7, nitro.ExpectedHits);
        Assert.Equal(CpuArch.Amd, nitro.TargetArch);
        Assert.True(nitro.RequiredGuids.Contains(new Guid("442BA91E-B0A8-499F-94F7-2E922C9AAE0D")));

        var hi = map["intel-lga1851-fsp-highdram-2070"];
        Assert.Equal(1, hi.Rules.Count);
        Assert.Equal(1, hi.ExpectedHits);
        Assert.True(hi.RequiredGuids.Contains(new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F")));

        var vpp = map["intel-lga1851-fsp-vpp-2300"];
        Assert.Equal(1, vpp.Rules.Count);
        Assert.Equal(1, vpp.ExpectedHits);
        Assert.True(vpp.RequiredGuids.Contains(new Guid("5B7CC220-E183-481C-87F4-27A92D8DB88F")));

        var rpl1600 = map["asus-z790-fsp-dramclamp-1600"];
        Assert.Equal(1, rpl1600.Rules.Count);
        Assert.Equal(2, rpl1600.ExpectedHits);
        Assert.Equal("ASUS", rpl1600.VendorKeyword);
        Assert.True(rpl1600.RequiredGuids.Contains(new Guid("D9117BD7-0807-4F38-B773-AD86A791EAFC")));

        var rpl2070 = map["asus-z790-fsp-dramclamp-2070"];
        Assert.Equal(1, rpl2070.Rules.Count);
        Assert.Equal(1, rpl2070.ExpectedHits);
        Assert.Equal("ASUS", rpl2070.VendorKeyword);

        // No duplication of the existing packs' rules: the new FSP packs must not repeat the
        // intel-lga1851-ddr5-clamp-2070 5-byte rule or asus-z890-ocmr-dram-2070's OCMR rule.
        var existingSearches = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "5B7CC220-E183-481C-87F4-27A92D8DB88F|12|BA9B050000",
            "899407D7-99FE-43D8-9A21-79EC328CAC21|10|022800008C30020080380100F4010000",
        };
        foreach (var id in new[] { "intel-lga1851-fsp-highdram-2070", "intel-lga1851-fsp-vpp-2300", "am5-aod-ddr5-nitro-training" })
        {
            foreach (var r in map[id].Rules)
            {
                string key = $"{r.TargetLabel}|{r.SectionType}|{Convert.ToHexString(r.FindBytes)}";
                Assert.False(existingSearches.Contains(key), $"duplicate rule {key} in {id}");
            }
        }
    }

    // ---------------------------------------------------------------- HAP strap resolution

    [Fact]
    public void IntelIfd_V2_Csme16_Psl115_ResolvesPchstrp55_And_RefusesCsme19Psl179()
    {
        // CSME 16 IFWI/BPDT PSL 115 (MSI Z690 / B760F / ASRock W790 layout): HAP = PCHSTRP55[16] @ 0x1DC
        byte[] csme16 = BuildIfdV2FptRom(new[] { "PSVN", "UEP" }, psl: 115);
        BinaryCursor.WriteU32LE(csme16, 0x100, 0x1FF00000u); // PCHSTRP0: bit 16 = 0 and must stay 0

        Assert.True(IntelFlashDescriptor.TryParse(csme16, out var ifd));
        Assert.Equal(2, ifd!.Version);
        Assert.True(ifd.HapStrap.Resolved, ifd.HapStrap.Reason);
        Assert.Equal(55, ifd.HapStrap.WordIndex);
        Assert.Equal(16, ifd.HapStrap.BitIndex);
        Assert.Equal(0x1DC, ifd.HapStrap.StrapOffset);
        Assert.Equal(false, ifd.HapOrMeAltDisableSet);
        Assert.Contains("PCHSTRP55[16]", ifd.HapFlagName);

        byte[] patched = ifd.SetHapBitInCopy(csme16, true);
        Assert.Equal(1u << 16, BinaryCursor.ReadU32LE(patched, 0x1DC) & (1u << 16));
        Assert.Equal(0x1FF00000u, BinaryCursor.ReadU32LE(patched, 0x100)); // unrelated PCHSTRP0 untouched
        Assert.True(IntelFlashDescriptor.TryParse(patched, out var ifd2));
        Assert.Equal(true, ifd2!.HapOrMeAltDisableSet);
        Assert.Equal(false, ifd2.SetHapBitInCopy(patched, false).AsSpan(0x1DC, 4).SequenceEqual(new byte[] { 0, 0, 1, 0 }));

        // CSME 19 / Arrow Lake: PSL 179, fpsba 0x400 — no published HAP strap, must refuse
        byte[] z890 = BuildIfdV2FptRom(new[] { "PSVN", "UEP" }, psl: 179, fpsba: 0x400);
        BinaryCursor.WriteU32LE(z890, 0x400, 0x00018000u); // stock PCHSTRP31 has bit 16 accidentally set
        Assert.True(IntelFlashDescriptor.TryParse(z890, out var z890Ifd));
        Assert.False(z890Ifd!.HapStrap.Resolved);
        Assert.Null(z890Ifd.HapOrMeAltDisableSet); // honest unknown, not a bogus PCHSTRP0 value
        Assert.Contains("unresolved", z890Ifd.HapFlagName);
        Assert.Throws<InvalidOperationException>(() => z890Ifd.SetHapBitInCopy(z890, true));
        Assert.Equal(0x00018000u, BinaryCursor.ReadU32LE(z890, 0x400)); // buffer not mutated
    }

    [Fact]
    public void IntelIfd_V2_Csme12_14_Psl90_And_Me11_LegacyFpt_Resolve()
    {
        // CSME 12 H / 14 S (Z390/Z490): PSL 90 -> PCHSTRP32[16] @ +0x80
        byte[] csme14 = BuildIfdV2FptRom(new[] { "PSVN", "UEP" }, psl: 90);
        Assert.True(IntelFlashDescriptor.TryParse(csme14, out var ifd14));
        Assert.True(ifd14!.HapStrap.Resolved);
        Assert.Equal(32, ifd14.HapStrap.WordIndex);
        Assert.Equal(0x180, ifd14.HapStrap.StrapOffset);

        // ME 11 (legacy FPT, FTPR first): PCHSTRP0[16] @ fpsba+0x00
        byte[] me11 = BuildIfdV2FptRom(new[] { "FTPR" }, psl: 90);
        Assert.True(IntelFlashDescriptor.TryParse(me11, out var ifd11));
        Assert.True(ifd11!.HapStrap.Resolved);
        Assert.Equal(0, ifd11.HapStrap.WordIndex);
        Assert.Equal(16, ifd11.HapStrap.BitIndex);
        Assert.Equal(0x100, ifd11.HapStrap.StrapOffset);

        // CSME 16 PCH-S A0 PSL 114 -> PCHSTRP52 @ +0xD0; PSL 70 -> PCHSTRP31 @ +0x7C
        byte[] a0 = BuildIfdV2FptRom(new[] { "PSVN", "UEP" }, psl: 114);
        Assert.True(IntelFlashDescriptor.TryParse(a0, out var ifdA0));
        Assert.Equal(52, ifdA0!.HapStrap.WordIndex);
        Assert.Equal(0x1D0, ifdA0.HapStrap.StrapOffset);

        byte[] p70 = BuildIfdV2FptRom(new[] { "PSVN", "UEP" }, psl: 70);
        Assert.True(IntelFlashDescriptor.TryParse(p70, out var ifd70));
        Assert.Equal(31, ifd70!.HapStrap.WordIndex);
        Assert.Equal(0x17C, ifd70.HapStrap.StrapOffset);
    }

    // ---------------------------------------------------------------- Boot Guard semantics

    [Fact]
    public void SecurityAnalyzer_BootGuardPlaceholders_AreNotProvisioned_NoBrickRisk()
    {
        // GB Z890 MASTER / GB W790 AI TOP shape: FIT 0x0B/0x0C with size 0, target all-FF.
        byte[] rom = BuildFitRom(kmSize: 0, kmFill: 0xFF, bpmSize: 0, bpmFill: 0xFF, kmUnexpected: false);
        var report = new UniversalSecurityAnalyzer().AnalyzeFull(rom, new ContainerInfo { PayloadLength = rom.Length });

        Assert.True(report.BootGuard.FitPresent);
        Assert.False(report.BootGuard.HasKeyManifest);
        Assert.False(report.BootGuard.HasBootPolicyManifest);
        Assert.True(report.BootGuard.KeyManifestPlaceholder);
        Assert.True(report.BootGuard.BootPolicyManifestPlaceholder);
        Assert.Equal(BootGuardProfile.NotPresent, report.BootGuard.Profile);
        Assert.False(report.HasBrickRisk);
        Assert.False(report.Findings.Any(f => f.Code == "INTEL_BOOT_GUARD_VERIFIED"));
        Assert.True(report.Findings.Any(f => f.Code == "INTEL_BOOT_GUARD_PLACEHOLDER" && f.Severity == SecuritySeverity.Info));

        // Clevo P7xx shape: non-zero sizes (0x241 / 0x2DF) but target all-00.
        byte[] clevo = BuildFitRom(kmSize: 0x241, kmFill: 0x00, bpmSize: 0x2DF, bpmFill: 0x00, kmUnexpected: false);
        var report2 = new UniversalSecurityAnalyzer().AnalyzeFull(clevo, new ContainerInfo { PayloadLength = clevo.Length });
        Assert.Equal(BootGuardProfile.NotPresent, report2.BootGuard.Profile);
        Assert.False(report2.HasBrickRisk);
        Assert.True(report2.BootGuard.KeyManifestPlaceholder);
        Assert.True(report2.BootGuard.BootPolicyManifestPlaceholder);

        // Non-erased data that is not __KEYM__ stays UnknownConfigured (real corruption risk).
        byte[] weird = BuildFitRom(kmSize: 0x100, kmFill: 0x41, bpmSize: 0x100, bpmFill: 0x42, kmUnexpected: true);
        var report3 = new UniversalSecurityAnalyzer().AnalyzeFull(weird, new ContainerInfo { PayloadLength = weird.Length });
        Assert.Equal(BootGuardProfile.UnknownConfigured, report3.BootGuard.Profile);
        Assert.True(report3.HasBrickRisk);
    }

    // ---------------------------------------------------------------- AMD PSB

    [Fact]
    public void SecurityAnalyzer_AmdPsb_RequiresRtmKeyAndSignature_NotOemKey()
    {
        // 0x0A OEM public key + 0x0B soft fuse chain are generic AMD boilerplate — NOT PSB evidence.
        byte[] boilerplate = BuildAmdEfsWithPsp(new byte[] { 0x0A, 0x0B }, includeBhdResetImage: false);
        var report = new UniversalSecurityAnalyzer().AnalyzeFull(boilerplate, new ContainerInfo { PayloadLength = boilerplate.Length });
        Assert.False(report.AmdPsbSigned);
        Assert.False(report.Findings.Any(f => f.Code is "AMD_PSB_SIGNED" or "AMD_PSB_KEY_ONLY"));
        Assert.False(report.ProtectedRanges.Any(r => r.Name.Contains("PSB-Signed BIOS Reset Image")));

        // 0x05 alone (key without signature): Danger, not "signed".
        byte[] keyOnly = BuildAmdEfsWithPsp(new byte[] { 0x05, 0x0A }, includeBhdResetImage: true);
        var reportKey = new UniversalSecurityAnalyzer().AnalyzeFull(keyOnly, new ContainerInfo { PayloadLength = keyOnly.Length });
        Assert.False(reportKey.AmdPsbSigned);
        Assert.True(reportKey.Findings.Any(f => f.Code == "AMD_PSB_KEY_ONLY" && f.Severity == SecuritySeverity.Danger));
        Assert.False(reportKey.Findings.Any(f => f.Code == "AMD_PSB_SIGNED"));

        // 0x05 + 0x07: PSB-ready image → CriticalBrickRisk finding + protected $BHD 0x62 range.
        byte[] signed = BuildAmdEfsWithPsp(new byte[] { 0x05, 0x07 }, includeBhdResetImage: true);
        var reportSigned = new UniversalSecurityAnalyzer().AnalyzeFull(signed, new ContainerInfo { PayloadLength = signed.Length });
        Assert.True(reportSigned.AmdPsbSigned);
        Assert.True(reportSigned.Findings.Any(f => f.Code == "AMD_PSB_SIGNED" && f.Severity == SecuritySeverity.CriticalBrickRisk));
        Assert.True(reportSigned.ProtectedRanges.Any(r => r.Name.Contains("PSB-Signed BIOS Reset Image")));
    }

    // ---------------------------------------------------------------- BIOS Guard

    [Fact]
    public void SecurityAnalyzer_BiosGuard_RequiresIntelPlatformAndBinaryStructure()
    {
        // AMD image with a binary _AMIPFAT token and text "BGUP" mentions: must NOT report Intel BIOS Guard.
        byte[] amd = new byte[0x4000];
        Encoding.ASCII.GetBytes("$PSP").CopyTo(amd, 0x100);
        Encoding.ASCII.GetBytes("$BHD").CopyTo(amd, 0x120);
        Encoding.ASCII.GetBytes("_AMIPFAT").CopyTo(amd, 0x1000); // neighbors are 0x00 -> binary token
        Encoding.ASCII.GetBytes("ERR_BAD_BGUP\0Finished BGUP flashing, Error code: %s").CopyTo(amd, 0x2000);

        var reportAmd = new UniversalSecurityAnalyzer().AnalyzeFull(amd, new ContainerInfo { PayloadLength = amd.Length });
        Assert.False(reportAmd.IntelBiosGuardPresent);
        Assert.False(reportAmd.Findings.Any(f => f.Code == "INTEL_BIOS_GUARD"));
        Assert.True(reportAmd.Findings.Any(f => f.Code == "BIOS_GUARD_MARKERS_NON_INTEL" && f.Severity == SecuritySeverity.Info));

        // Text-only mentions ("ERR_BAD_BGUP", "Finished BGUP flashing") are not structures at all.
        byte[] textOnly = new byte[0x4000];
        Encoding.ASCII.GetBytes("ERR_BAD_BGUP\0Finished BGUP flashing, Error code: %s\0").CopyTo(textOnly, 0x100);
        var reportText = new UniversalSecurityAnalyzer().AnalyzeFull(textOnly, new ContainerInfo { PayloadLength = textOnly.Length });
        Assert.False(reportText.IntelBiosGuardPresent);
        Assert.False(reportText.Findings.Any(f => f.Code is "INTEL_BIOS_GUARD" or "BIOS_GUARD_MARKERS_NON_INTEL"));

        // Intel platform (container carries an IFD region) + binary _AMIPFAT token → real finding (Danger).
        byte[] intel = new byte[0x4000];
        Encoding.ASCII.GetBytes("_AMIPFAT").CopyTo(intel, 0x1000);
        var intelContainer = new ContainerInfo { PayloadLength = intel.Length };
        intelContainer.Regions.Add(new FlashRegion { Kind = FlashRegionKind.FlashDescriptor, Name = "Flash Descriptor (IFD)", Offset = 0, Length = 0x1000 });
        var reportIntel = new UniversalSecurityAnalyzer().AnalyzeFull(intel, intelContainer);
        Assert.True(reportIntel.IntelBiosGuardPresent);
        Assert.True(reportIntel.Findings.Any(f => f.Code == "INTEL_BIOS_GUARD" && f.Severity == SecuritySeverity.Danger));
    }

    // ---------------------------------------------------------------- synthetic builders

    private static byte[] BuildIfdV2FptRom(string[] partitionNames, int psl, int fpsba = 0x100)
    {
        byte[] rom = new byte[0x100000];
        rom.AsSpan().Fill(0xFF);

        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x14, 0x00040003u); // FCBA=0x30, FRBA=0x40, NR=0
        BinaryCursor.WriteU32LE(rom, 0x18, (uint)((psl << 24) | (((fpsba >> 4) & 0xFF) << 16) | (0x01 << 8) | 0x80)); // FMBA=0x80, NM=2
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00000070u); // FMSBA=0x700

        BinaryCursor.WriteU32LE(rom, 0x40, 0x00000000u); // FREG0 FD 0..0xFFF
        BinaryCursor.WriteU32LE(rom, 0x44, (0x00FFu << 16) | 0x0020u); // FREG1 BIOS 0x20000..0xFFFFF
        BinaryCursor.WriteU32LE(rom, 0x48, (0x001Fu << 16) | 0x0002u); // FREG2 ME 0x2000..0x1FFFF
        for (int i = 3; i < 16; i++) BinaryCursor.WriteU32LE(rom, 0x40 + i * 4, 0xFFFFFFFFu);

        BinaryCursor.WriteU32LE(rom, 0x80, 0x00A00F00u); // FLMSTR1 locked host
        BinaryCursor.WriteU32LE(rom, 0x84, 0x00400D00u);

        for (int w = 0; w < psl && fpsba + w * 4 + 4 <= 0x1000; w++)
            BinaryCursor.WriteU32LE(rom, fpsba + w * 4, 0u);
        BinaryCursor.WriteU32LE(rom, fpsba, 0x1FF00000u);

        // $FPT at ME base + 0x10 = 0x2010
        int fpt = 0x2010;
        Encoding.ASCII.GetBytes("$FPT").CopyTo(rom, fpt);
        BinaryCursor.WriteU32LE(rom, fpt + 4, (uint)partitionNames.Length);
        rom[fpt + 8] = 0x20;
        rom[fpt + 9] = 0x10;
        rom[fpt + 10] = 0x20;
        Checksums.FixSum8InPlace(rom.AsSpan(fpt, 0x20), 0x0B);
        int ent = fpt + 0x20;
        for (int i = 0; i < partitionNames.Length; i++)
        {
            string name = partitionNames[i].PadRight(4).Substring(0, 4);
            Encoding.ASCII.GetBytes(name).CopyTo(rom, ent + i * 32);
            BinaryCursor.WriteU32LE(rom, ent + i * 32 + 8, 0x2000);
            BinaryCursor.WriteU32LE(rom, ent + i * 32 + 12, 0x1000);
        }
        return rom;
    }

    private static byte[] BuildFitRom(int kmSize, byte kmFill, int bpmSize, byte bpmFill, bool kmUnexpected)
    {
        int romSize = 0x40000;
        byte[] rom = new byte[romSize];
        rom.AsSpan().Fill(0xFF);
        uint ToPhys(int fileOff) => (uint)(0x100000000UL - (ulong)(romSize - fileOff));

        int kmOff = 0x30000;
        int bpmOff = 0x31000;
        int fitOff = 0x38000;
        BinaryCursor.WriteU32LE(rom, romSize - 0x40, ToPhys(fitOff));

        // FIT Size fields are in 16-byte paragraphs, so the probed span is sizeField * 16 bytes.
        if (kmUnexpected)
        {
            for (int i = 0; i < kmSize * 16; i++) rom[kmOff + i] = kmFill;
            for (int i = 0; i < bpmSize * 16; i++) rom[bpmOff + i] = bpmFill;
        }
        else
        {
            if (kmFill != 0xFF) rom.AsSpan(kmOff, Math.Max(kmSize * 16, 16)).Fill(kmFill);
            if (bpmFill != 0xFF) rom.AsSpan(bpmOff, Math.Max(bpmSize * 16, 16)).Fill(bpmFill);
        }

        Encoding.ASCII.GetBytes("_FIT_   ").CopyTo(rom, fitOff);
        BinaryCursor.WriteU24LE(rom, fitOff + 8, 3); // header + KM + BPM
        BinaryCursor.WriteU16LE(rom, fitOff + 12, 0x0100);
        rom[fitOff + 14] = 0x80; // Type 0x00, C_V=1

        BinaryCursor.WriteU64LE(rom, fitOff + 16, ToPhys(kmOff));
        BinaryCursor.WriteU24LE(rom, fitOff + 24, kmSize);
        rom[fitOff + 30] = 0x0B;

        BinaryCursor.WriteU64LE(rom, fitOff + 32, ToPhys(bpmOff));
        BinaryCursor.WriteU24LE(rom, fitOff + 40, bpmSize);
        rom[fitOff + 46] = 0x0C;

        Checksums.FixSum8InPlace(rom.AsSpan(fitOff, 48), 15);
        return rom;
    }

    private static byte[] BuildAmdEfsWithPsp(byte[] pspTypes, bool includeBhdResetImage)
    {
        byte[] rom = new byte[0x80000];
        rom.AsSpan().Fill(0xFF);

        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20014, 0x21000);

        // $PSP at 0x21000 with pspTypes entries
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
            // $BHD at 0x30000 with a 0x62 BIOS Reset Image at 0x40000
            int bhdOff = 0x30000;
            Encoding.ASCII.GetBytes("$BHD").CopyTo(rom, bhdOff);
            BinaryCursor.WriteU32LE(rom, bhdOff + 8, 1);
            rom[bhdOff + 16] = 0x62;
            rom[bhdOff + 18] = 0x01;
            BinaryCursor.WriteU32LE(rom, bhdOff + 20, 0x4000);
            BinaryCursor.WriteU64LE(rom, bhdOff + 24, 0x40000UL | (1UL << 62));
            AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(bhdOff, 16 + 24));
            // link $BHD from EFS +0x18
            BinaryCursor.WriteU32LE(rom, 0x20018, 0x30000);
        }

        return rom;
    }
}
