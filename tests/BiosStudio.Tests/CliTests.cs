using System.Text;
using System.Text.Json;
using BiosStudio.Cli;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Tests;

public sealed class CliTests
{
    [Fact]
    public void Cli_Help_And_SelfTest_ReturnZero()
    {
        var (helpCode, helpOut, _) = InvokeCli("--help");
        Assert.Equal(0, helpCode);
        Assert.Contains("Registered codecs:  13", helpOut);
        Assert.Contains("Registered engines:", helpOut);
        Assert.Contains("inspect", helpOut);
        Assert.Contains("--selftest", helpOut);

        var (stCode, stOut, _) = InvokeCli("--selftest", "--json");
        Assert.Equal(0, stCode);
        using var doc = JsonDocument.Parse(stOut);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(13, doc.RootElement.GetProperty("registeredCodecs").GetInt32());
    }

    [Fact]
    public void Cli_Inspect_Security_Unwrap_Tables_Verify_And_Walk_WorkEndToEnd()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_CliTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Build synthetic ASUS .CAP wrapping an IFD v2 + UEFI FV + ACPI MSDM + Option ROM
            byte[] spi = new byte[0x40000];
            spi.AsSpan().Fill(0xFF);

            // IFD v2
            BinaryCursor.WriteU32LE(spi, 0x10, IntelFlashDescriptor.Magic);
            BinaryCursor.WriteU32LE(spi, 0x14, 0x00040003u);
            BinaryCursor.WriteU32LE(spi, 0x18, 0x04100208u);
            for (int i = 0; i < 12; i++) BinaryCursor.WriteU32LE(spi, 0x40 + i * 4, 0x00007FFFu);
            BinaryCursor.WriteU32LE(spi, 0x40, 0x00000000u); // IFD
            BinaryCursor.WriteU32LE(spi, 0x44, (0x003Fu << 16) | 0x0010u); // BIOS 0x10000..0x3FFFF
            BinaryCursor.WriteU32LE(spi, 0x80, (0x002u << 20) | (0x003u << 8) | 0x00u); // Locked FLMSTR1

            // Valid minimal UEFI FV at 0x10000 (size 0x30000)
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(spi, 0x10010);
            BinaryCursor.WriteU64LE(spi, 0x10020, 0x30000UL);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(spi, 0x10028);
            BinaryCursor.WriteU32LE(spi, 0x1002C, 0x00000800u);
            BinaryCursor.WriteU16LE(spi, 0x10030, 0x0048);
            spi[0x10037] = 0x02;
            BinaryCursor.WriteU32LE(spi, 0x10038, 0x30);
            BinaryCursor.WriteU32LE(spi, 0x1003C, 0x1000);
            Checksums.FixSum16LEInPlace(spi.AsSpan(0x10000, 0x48), 0x32);

            // AMI Setup GUID marker + _AMIPFAT
            new Guid("899407D7-99FE-43D8-9A21-79EC328CAC21").ToByteArray().CopyTo(spi, 0x10200);
            Encoding.ASCII.GetBytes("_AMIPFAT").CopyTo(spi, 0x10400);

            // Embed valid ACPI MSDM table at 0x11000
            byte[] msdm = new byte[AcpiTableParser.MsdmTableSize];
            Encoding.ASCII.GetBytes("MSDM").CopyTo(msdm, 0);
            BinaryCursor.WriteU32LE(msdm, 4, (uint)msdm.Length);
            msdm[8] = 3;
            Encoding.ASCII.GetBytes("ALASKA").CopyTo(msdm, 10);
            Encoding.ASCII.GetBytes("A M I   ").CopyTo(msdm, 16);
            Encoding.ASCII.GetBytes("AMI ").CopyTo(msdm, 28);
            BinaryCursor.WriteU32LE(msdm, 0x24, 1);
            BinaryCursor.WriteU32LE(msdm, 0x2C, 1);
            BinaryCursor.WriteU32LE(msdm, 0x34, 29);
            Encoding.ASCII.GetBytes("CLI11-22222-33333-44444-55555").CopyTo(msdm, 0x38);
            AcpiTableParser.RepairChecksum(msdm);
            Buffer.BlockCopy(msdm, 0, spi, 0x11000, msdm.Length);

            // Wrap in ASUS .CAP (2048-byte AMI signed capsule header)
            byte[] cap = new byte[0x800 + spi.Length];
            CapsuleUnwrapper.AmiSignedCapsuleGuid.ToByteArray().CopyTo(cap, 0);
            BinaryCursor.WriteU32LE(cap, 16, 0x800);
            BinaryCursor.WriteU32LE(cap, 24, (uint)cap.Length);
            BinaryCursor.WriteU16LE(cap, 28, 0x800);
            Buffer.BlockCopy(spi, 0, cap, 0x800, spi.Length);

            string capPath = Path.Combine(tmpDir, "test_asus.cap");
            string rawPath = Path.Combine(tmpDir, "unwrapped.bin");
            string unlockedPath = Path.Combine(tmpDir, "unlocked.bin");
            File.WriteAllBytes(capPath, cap);

            // 1. inspect --json
            var (iCode, iOut, _) = InvokeCli("inspect", capPath, "--json");
            Assert.Equal(0, iCode);
            using (var j = JsonDocument.Parse(iOut))
            {
                Assert.Equal("UefiAmiAptio", j.RootElement.GetProperty("family").GetString());
                Assert.Equal("AsusCap", j.RootElement.GetProperty("wrapper").GetProperty("wrapperKind").GetString());
                Assert.True(j.RootElement.GetProperty("security").GetProperty("intelBiosGuardPresent").GetBoolean());
            }

            // 2. security + --unlock-ifd (guarded path: the descriptor is a blocked zone → needs the explicit override;
            //    the synthetic image also carries an Intel BIOS Guard marker → --yes).
            var (sCode, sOut, sErr) = InvokeCli("security", capPath, "--unlock-ifd", unlockedPath, "--allow-protected-regions", "--yes");
            Assert.Equal(0, sCode);
            Assert.Contains("INTEL_BIOS_GUARD", sOut);
            Assert.True(File.Exists(unlockedPath));
            Assert.True(IntelFlashDescriptor.TryParse(File.ReadAllBytes(unlockedPath), out var uIfd) && uIfd!.IsHostAccessUnlocked);

            // 3. unwrap
            var (uCode, _, _) = InvokeCli("unwrap", capPath, rawPath);
            Assert.Equal(0, uCode);
            Assert.SequenceEqual<byte>(spi, File.ReadAllBytes(rawPath));

            // 4. tables acpi --json
            var (tCode, tOut, _) = InvokeCli("tables", rawPath, "acpi", "--json");
            Assert.Equal(0, tCode);
            Assert.Contains("CLI11-22222-33333-44444-55555", tOut);

            // 5. verify: the unlocked copy differs inside the Intel Flash Descriptor header — a hard-block
            //    write-guard zone — so the zone-aware Protected Range Safety check must flag it (QC fix 2026-12-30 F20).
            //    An identical pair still verifies clean.
            var (vSameCode, vSameOut, _) = InvokeCli("verify", rawPath, rawPath);
            Assert.Equal(0, vSameCode);
            Assert.Contains("[PASS] Protected Range Safety", vSameOut);
            var (vCode, vOut, _) = InvokeCli("verify", rawPath, unlockedPath);
            Assert.Equal(2, vCode);
            Assert.Contains("[FAIL] Protected Range Safety", vOut);
            Assert.Contains("Intel Flash Descriptor header", vOut);

            // 6. Legacy v1 --walk compat
            var (wCode, wOut, _) = InvokeCli("--walk", rawPath);
            Assert.Equal(0, wCode);
            Assert.Contains("Firmware Tree", wOut);

            // 7. recipes list
            var (rCode, rOut, _) = InvokeCli("recipes", rawPath, "list");
            Assert.Equal(0, rCode);
            Assert.Contains("Available Mod Recipes", rOut);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_UcodeList_NoDuplicateEntries_OnUefiAndLegacyRoms()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_CliUcode_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Build a minimal valid 2 KB Intel SDM v1 microcode patch (TotalSize=0 -> 2048 B, 32-bit zero-sum)
            byte[] ucode = new byte[2048];
            BinaryCursor.WriteU32LE(ucode, 0x00, 1);          // HeaderVersion
            BinaryCursor.WriteU32LE(ucode, 0x04, 0x000000F4); // UpdateRevision
            BinaryCursor.WriteU32LE(ucode, 0x08, 0x08152024); // Date BCD MMDDYYYY
            BinaryCursor.WriteU32LE(ucode, 0x0C, 0x000906EA); // CPUID
            BinaryCursor.WriteU32LE(ucode, 0x14, 1);          // LoaderRevision
            BinaryCursor.WriteU32LE(ucode, 0x18, 0x22);       // ProcessorFlags
            BinaryCursor.WriteU32LE(ucode, 0x1C, 2000);       // DataSize
            BinaryCursor.WriteU32LE(ucode, 0x20, 2048);       // TotalSize
            uint sum = Checksums.Sum32LE(ucode);
            BinaryCursor.WriteU32LE(ucode, 0x10, unchecked(0u - sum));

            // 1. Minimal UEFI ROM containing 1 microcode patch in a RAW FFS file
            byte[] uefi = new byte[0x10000];
            uefi.AsSpan().Fill(0xFF);
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(uefi, 0x10);
            BinaryCursor.WriteU64LE(uefi, 0x20, (ulong)uefi.Length);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(uefi, 0x28);
            BinaryCursor.WriteU32LE(uefi, 0x2C, 0x00000800u);
            BinaryCursor.WriteU16LE(uefi, 0x30, 0x0048);
            uefi[0x37] = 0x02;
            BinaryCursor.WriteU32LE(uefi, 0x38, 0x10);
            BinaryCursor.WriteU32LE(uefi, 0x3C, 0x1000);
            Checksums.FixSum16LEInPlace(uefi.AsSpan(0, 0x48), 0x32);

            int ffsOff = 0x48;
            int ffsSize = 24 + ucode.Length;
            new Guid("17088572-377F-44EF-8F4E-B09FFF46A070").ToByteArray().CopyTo(uefi, ffsOff);
            uefi[ffsOff + 0x11] = 0xAA;
            uefi[ffsOff + 0x12] = 0x01; // RAW
            uefi[ffsOff + 0x13] = 0x00;
            BinaryCursor.WriteU24LE(uefi, ffsOff + 0x14, ffsSize);
            uefi[ffsOff + 0x17] = 0xF8;
            // FFS header checksum (zero File + State)
            byte hdrSum = 0;
            for (int i = 0; i < 24; i++)
                if (i != 0x10 && i != 0x11 && i != 0x17) hdrSum += uefi[ffsOff + i];
            uefi[ffsOff + 0x10] = (byte)(0x100 - hdrSum);
            Buffer.BlockCopy(ucode, 0, uefi, ffsOff + 24, ucode.Length);

            string uefiPath = Path.Combine(tmpDir, "uefi_ucode.bin");
            File.WriteAllBytes(uefiPath, uefi);

            var (uCode, uOut, _) = InvokeCli("ucode", uefiPath, "list", "--json");
            Assert.Equal(0, uCode);
            using (var doc = JsonDocument.Parse(uOut))
                Assert.Equal(1, doc.RootElement.GetArrayLength());

            // 2. Minimal Legacy AMIBIOS8 ROM containing 1 Module 0x11 microcode bank
            int amiSize = 0x20000;
            byte[] ami = new byte[amiSize];
            ami.AsSpan().Fill(0xFF);
            int modOff = 0x0000;
            BinaryCursor.WriteU32LE(ami, modOff + 0x00, 0xFFFFFFFFu); // Next = end
            BinaryCursor.WriteU32LE(ami, modOff + 0x08, (uint)ucode.Length);
            BinaryCursor.WriteU32LE(ami, modOff + 0x0C, (uint)ucode.Length);
            ami[modOff + 0x10] = 0x11; // P6 Microcode
            ami[modOff + 0x11] = 0x80; // Uncompressed
            Buffer.BlockCopy(ucode, 0, ami, modOff + 0x14, ucode.Length);

            int rootOff = 0x1F400;
            Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(ami, rootOff);
            BinaryCursor.WriteU16LE(ami, rootOff + 12, 0x14);
            BinaryCursor.WriteU32LE(ami, rootOff + 16, (uint)(0x100000000UL - (ulong)amiSize));
            Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(ami, 0x1F500);

            string amiPath = Path.Combine(tmpDir, "ami8_ucode.rom");
            File.WriteAllBytes(amiPath, ami);

            var (aCode, aOut, _) = InvokeCli("ucode", amiPath, "list", "--json");
            Assert.Equal(0, aCode);
            using (var doc = JsonDocument.Parse(aOut))
                Assert.Equal(1, doc.RootElement.GetArrayLength());
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_WrappedPhoenixWph_SetupRebuild_PreservesExactPayloadSize_AndReopensCleanly()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_CliWph_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Minimal Phoenix 4.0 128 KB ROM + 256-byte $WPH trailer
            int romSize = 0x20000;
            byte[] rom = new byte[romSize];
            rom.AsSpan().Fill(0xFF);

            // Place TEMPLAT0 (uncompressed, 1 hidden item) + STRINGS0 at 0x1000..0x1800
            byte[] strPayload = Encoding.ASCII.GetBytes("Main\0Advanced\0Virtualization\0Enable VT-x\0\0");
            byte[] tmplPayload = new byte[64];
            // Simple Phoenix template header + 1 suppressed item
            BinaryCursor.WriteU16LE(tmplPayload, 0, 2); // menu count
            BinaryCursor.WriteU16LE(tmplPayload, 2, 16); // menu 0 offset
            BinaryCursor.WriteU16LE(tmplPayload, 4, 32); // menu 1 offset
            // 27-byte Phoenix module header helper
            uint ToPhys(int off) => (uint)(0x100000000UL - (ulong)(romSize - off));

            int mod0Off = 0x1000; // STRINGS0
            BinaryCursor.WriteU32LE(rom, mod0Off, 0xFFFFFFFFu); // prev = end
            rom[mod0Off + 4] = (byte)'S';
            rom[mod0Off + 5] = 0;
            rom[mod0Off + 6] = 0x00; // uncompressed
            BinaryCursor.WriteU32LE(rom, mod0Off + 11, (uint)strPayload.Length);
            BinaryCursor.WriteU32LE(rom, mod0Off + 15, (uint)strPayload.Length);
            BinaryCursor.WriteU32LE(rom, mod0Off + 19, 0xFFFFFFFFu);
            Buffer.BlockCopy(strPayload, 0, rom, mod0Off + 27, strPayload.Length);

            int mod1Off = 0x1200; // TEMPLAT0 pointing back to mod0Off
            BinaryCursor.WriteU32LE(rom, mod1Off, ToPhys(mod0Off));
            rom[mod1Off + 4] = (byte)'T';
            rom[mod1Off + 5] = 0;
            rom[mod1Off + 6] = 0x00; // uncompressed
            BinaryCursor.WriteU32LE(rom, mod1Off + 11, (uint)tmplPayload.Length);
            BinaryCursor.WriteU32LE(rom, mod1Off + 15, (uint)tmplPayload.Length);
            BinaryCursor.WriteU32LE(rom, mod1Off + 19, 0xFFFFFFFFu);
            Buffer.BlockCopy(tmplPayload, 0, rom, mod1Off + 27, tmplPayload.Length);

            // BCPSYS in F000 BootBlock pointing to tail module mod1Off
            int bcpOff = 0x1F000;
            Encoding.ASCII.GetBytes("BCPSYS").CopyTo(rom, bcpOff);
            rom[bcpOff + 6] = 1;
            rom[bcpOff + 7] = 0x20;
            BinaryCursor.WriteU32LE(rom, bcpOff + 16, ToPhys(mod1Off));
            Encoding.ASCII.GetBytes("$PHOENIX").CopyTo(rom, 0x1F100);
            Checksums.FixSum16LEInPlace(rom, romSize - 0x12);

            // Append 256-byte $WPH trailer
            byte[] wph = new byte[romSize + 256];
            Buffer.BlockCopy(rom, 0, wph, 0, romSize);
            Encoding.ASCII.GetBytes("$WPH_TRAILER_DATA").CopyTo(wph, romSize);

            string wphPath = Path.Combine(tmpDir, "phoenix40.wph");
            string outPath = Path.Combine(tmpDir, "rebuilt.rom");
            File.WriteAllBytes(wphPath, wph);

            var (saveCode, saveOut, _) = InvokeCli("--romsave", wphPath, outPath, "--json");
            Assert.Equal(0, saveCode);
            using (var doc = JsonDocument.Parse(saveOut))
            {
                Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("sizePreserved").GetBoolean());
                Assert.Equal(romSize, doc.RootElement.GetProperty("outputSize").GetInt32());
            }

            // Re-opening rebuilt.rom must succeed with exact romSize and LegacyPhoenix family
            var (reCode, reOut, _) = InvokeCli("inspect", outPath, "--json");
            Assert.Equal(0, reCode);
            using (var doc = JsonDocument.Parse(reOut))
            {
                Assert.Equal("LegacyPhoenix", doc.RootElement.GetProperty("family").GetString());
                Assert.Equal(romSize, doc.RootElement.GetProperty("payloadSize").GetInt32());
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Wave6_VerifyAcpiRegression_Patch_ScanTables_Me_Package_Diff_And_Mirror4M()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_CliW6_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Build 64 KB UEFI ROM containing a stock unpopulated ACPI DMAR template (Checksum=0x00, non-zero sum!)
            // plus a RAW FFS file matching a UEFIPatch rule and a CPUID table
            byte[] rom = new byte[0x10000];
            rom.AsSpan().Fill(0xFF);
            rom.AsSpan(0, 0x48).Clear(); // ZeroVector, ExtHeaderOffset=0, BlockMap terminator (0,0)
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(rom, 0x10);
            BinaryCursor.WriteU64LE(rom, 0x20, (ulong)rom.Length);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(rom, 0x28);
            BinaryCursor.WriteU32LE(rom, 0x2C, 0x00000800u);
            BinaryCursor.WriteU16LE(rom, 0x30, 0x0048);
            rom[0x37] = 0x02;
            BinaryCursor.WriteU32LE(rom, 0x38, 0x10);
            BinaryCursor.WriteU32LE(rom, 0x3C, 0x1000);
            Checksums.FixSum16LEInPlace(rom.AsSpan(0, 0x48), 0x32);

            // Stock unpopulated DMAR template at 0x02000 (invalid checksum=0x00 intentionally!)
            Encoding.ASCII.GetBytes("DMAR").CopyTo(rom, 0x2000);
            BinaryCursor.WriteU32LE(rom, 0x2004, 48);
            rom[0x2008] = 1;
            rom[0x2009] = 0x00; // unpopulated
            Encoding.ASCII.GetBytes("INTEL ").CopyTo(rom, 0x200A);
            Encoding.ASCII.GetBytes("BDW     ").CopyTo(rom, 0x2010);

            // FFS with PE32 section containing Skylake CPUID table (0x406E0, 0x506E0) for UEFIPatch + TableLocator
            var smmGuid = new Guid("A3FF0EF5-0C28-42F5-B544-8C7DE1E80014");
            byte[] peBody = new byte[64];
            BinaryCursor.WriteU32LE(peBody, 16, 0x000406E0u);
            BinaryCursor.WriteU32LE(peBody, 20, 0x000506E0u);
            int secSize = 4 + peBody.Length;
            int ffsSize = 24 + secSize;
            int ffsOff = 0x48;
            smmGuid.ToByteArray().CopyTo(rom, ffsOff);
            rom[ffsOff + 0x11] = 0xAA;
            rom[ffsOff + 0x12] = 0x07; // DRIVER
            rom[ffsOff + 0x13] = 0x00; // Attributes (NOT LARGE_FILE!)
            BinaryCursor.WriteU24LE(rom, ffsOff + 0x14, ffsSize);
            rom[ffsOff + 0x17] = 0xF8;
            byte hs = 0;
            for (int i = 0; i < 24; i++) if (i != 0x10 && i != 0x11 && i != 0x17) hs += rom[ffsOff + i];
            rom[ffsOff + 0x10] = (byte)(0x100 - hs);
            BinaryCursor.WriteU24LE(rom, ffsOff + 24, secSize);
            rom[ffsOff + 27] = 0x10; // PE32
            Buffer.BlockCopy(peBody, 0, rom, ffsOff + 28, peBody.Length);

            string romPath = Path.Combine(tmpDir, "stock.bin");
            string patchedPath = Path.Combine(tmpDir, "patched.bin");
            string pkgPath = Path.Combine(tmpDir, "packaged.bin");
            File.WriteAllBytes(romPath, rom);

            // 1. BUG-06 fix: verify byte-identical stock ROM with unpopulated DMAR must PASS (exit 0)!
            var (vCode, vOut, _) = InvokeCli("verify", romPath, romPath);
            Assert.Equal(0, vCode);
            Assert.Contains("0 regressions", vOut);

            // 2. patch packs (+ ROM compatibility assessment) + patch dry-run + live patch apply (`skl-to-cfl-smm-cpuid`!)
            var (pkCode, pkOut, _) = InvokeCli("patch", "packs");
            Assert.Equal(0, pkCode);
            Assert.Contains("asrock-am5-600-800", pkOut);
            Assert.Contains("skl-to-cfl-smm-cpuid", pkOut);

            var (pkRomCode, pkRomOut, _) = InvokeCli("patch", "packs", romPath, "--json");
            Assert.Equal(0, pkRomCode);
            Assert.Contains("\"compatibility\": \"Compatible\"", pkRomOut);

            var (pdCode, pdOut, _) = InvokeCli("patch", romPath, "skl-to-cfl-smm-cpuid", "--dry-run");
            Assert.Equal(0, pdCode);
            Assert.Contains("[1/1/0]", pdOut);

            var (paCode, _, _) = InvokeCli("patch", romPath, "skl-to-cfl-smm-cpuid", patchedPath);
            Assert.Equal(0, paCode);
            byte[] patchedBytes = File.ReadAllBytes(patchedPath);
            Assert.Equal(0x000906E0u, BinaryCursor.ReadU32LE(patchedBytes, ffsOff + 28 + 16));

            // 3. verify --by-module + diff
            var (vmCode, vmOut, _) = InvokeCli("verify", romPath, patchedPath, "--by-module");
            Assert.Equal(0, vmCode);
            Assert.Contains("Scope Diff (--by-module", vmOut);

            var (dCode, dOut, _) = InvokeCli("diff", romPath, patchedPath);
            Assert.Equal(0, dCode);
            Assert.Contains("1 byte(s) differ", dOut);

            // 4. scan-tables + tree free-space + package --recovery-sheet
            var (stCode, stOut, _) = InvokeCli("scan-tables", romPath);
            Assert.Equal(0, stCode);
            Assert.Contains("CpuIdTable", stOut);

            var (fsCode, fsOut, _) = InvokeCli("tree", "free-space", romPath);
            Assert.Equal(0, fsCode);
            Assert.Contains("Free Space Summary", fsOut);

            var (pkgCode, _, _) = InvokeCli("package", patchedPath, pkgPath, "--recovery-sheet");
            Assert.Equal(0, pkgCode);
            Assert.True(File.Exists(Path.Combine(tmpDir, "packaged_flash_and_recovery.md")));

            // 5. legacy mirror4m (2 MB -> 4 MB mirrored SPI with $BCS 32-bit zero-sum!)
            byte[] rom2m = new byte[2 * 1024 * 1024];
            rom2m.AsSpan().Fill(0xFF);
            Encoding.ASCII.GetBytes("$BCS").CopyTo(rom2m, 0x1FFF4C);
            string p2m = Path.Combine(tmpDir, "ami2m.rom");
            string p4m = Path.Combine(tmpDir, "ami4m.rom");
            File.WriteAllBytes(p2m, rom2m);
            var (mCode, mOut, _) = InvokeCli("legacy", "mirror4m", p2m, p4m);
            Assert.Equal(0, mCode);
            Assert.Contains("recalculated", mOut);
            byte[] out4m = File.ReadAllBytes(p4m);
            Assert.Equal(4 * 1024 * 1024, out4m.Length);
            Assert.True(Checksums.VerifySum32LE(out4m.AsSpan(0x1F0000, 0x10000)));
            Assert.True(Checksums.VerifySum32LE(out4m.AsSpan(0x3F0000, 0x10000)));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Wave8_SearchLzmaUtf16Hex_LogoShortcut_AndRecipePreviewParams()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "biosstudio_wave8_cli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Build an inner FV containing PciBusDxe with UTF-16LE "PCI Out of Resources condition" + hex signature
            byte[] innerFv = new byte[0x4000];
            innerFv.AsSpan().Fill(0xFF);
            innerFv.AsSpan(0, 0x48).Clear();
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").TryWriteBytes(innerFv.AsSpan(0x10, 16));
            BinaryCursor.WriteU64LE(innerFv, 0x20, (ulong)innerFv.Length);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(innerFv, 0x28);
            BinaryCursor.WriteU32LE(innerFv, 0x2C, 0x0004FEFFu);
            BinaryCursor.WriteU16LE(innerFv, 0x30, 0x48);
            BinaryCursor.WriteU32LE(innerFv, 0x38, 4);
            BinaryCursor.WriteU32LE(innerFv, 0x3C, 0x1000);
            innerFv[0x37] = 2;
            Checksums.FixSum16LEInPlace(innerFv.AsSpan(0, 0x48), 0x32);

            byte[] dxePeBody = new byte[0x200];
            byte[] utf16Str = Encoding.Unicode.GetBytes("PCI Out of Resources condition");
            Buffer.BlockCopy(utf16Str, 0, dxePeBody, 0x40, utf16Str.Length);
            byte[] hexSig = { 0x48, 0x83, 0xEC, 0x38, 0x48, 0x8B, 0x05 };
            Buffer.BlockCopy(hexSig, 0, dxePeBody, 0x100, hexSig.Length);
            byte[] uiStr = Encoding.Unicode.GetBytes("PciBusDxe\0");

            int peSecSize = 4 + dxePeBody.Length;
            int uiSecSize = 4 + uiStr.Length;
            int peSecAligned = (peSecSize + 3) & ~3;
            int innerFfsTotal = 24 + peSecAligned + uiSecSize;
            int innerFfsOff = 0x48;
            new Guid("93B80004-9FB3-11D4-9A3A-0090273FC14D").TryWriteBytes(innerFv.AsSpan(innerFfsOff, 16));
            innerFv[innerFfsOff + 0x10] = 0;
            innerFv[innerFfsOff + 0x11] = 0;
            innerFv[innerFfsOff + 0x12] = 0x07; // DRIVER
            innerFv[innerFfsOff + 0x13] = 0x00;
            innerFv[innerFfsOff + 0x14] = (byte)(innerFfsTotal & 0xFF);
            innerFv[innerFfsOff + 0x15] = (byte)((innerFfsTotal >> 8) & 0xFF);
            innerFv[innerFfsOff + 0x16] = (byte)((innerFfsTotal >> 16) & 0xFF);
            innerFv[innerFfsOff + 0x17] = 0;
            innerFv[innerFfsOff + 0x10] = Checksums.FixSum8(innerFv.AsSpan(innerFfsOff, 23));
            innerFv[innerFfsOff + 0x11] = 0xAA;
            innerFv[innerFfsOff + 0x17] = 0xF8;

            int s0 = innerFfsOff + 24;
            innerFv[s0] = (byte)(peSecSize & 0xFF);
            innerFv[s0 + 1] = (byte)((peSecSize >> 8) & 0xFF);
            innerFv[s0 + 2] = (byte)((peSecSize >> 16) & 0xFF);
            innerFv[s0 + 3] = 0x10; // PE32
            Buffer.BlockCopy(dxePeBody, 0, innerFv, s0 + 4, dxePeBody.Length);

            int s1 = s0 + peSecAligned;
            innerFv[s1] = (byte)(uiSecSize & 0xFF);
            innerFv[s1 + 1] = (byte)((uiSecSize >> 8) & 0xFF);
            innerFv[s1 + 2] = (byte)((uiSecSize >> 16) & 0xFF);
            innerFv[s1 + 3] = 0x15; // USER_INTERFACE
            Buffer.BlockCopy(uiStr, 0, innerFv, s1 + 4, uiStr.Length);

            // Wrap innerFv in a FIRMWARE_VOLUME_IMAGE section (0x17), then LZMA-compress it
            byte[] fviSection = new byte[4 + innerFv.Length];
            fviSection[0] = (byte)(fviSection.Length & 0xFF);
            fviSection[1] = (byte)((fviSection.Length >> 8) & 0xFF);
            fviSection[2] = (byte)((fviSection.Length >> 16) & 0xFF);
            fviSection[3] = 0x17; // FIRMWARE_VOLUME_IMAGE
            Buffer.BlockCopy(innerFv, 0, fviSection, 4, innerFv.Length);

            CliRuntime.EnsureInitialized();
            var lzmaCodec = CliRuntime.Codecs.GetRequired(CodecId.Lzma);
            var lzmaRes = lzmaCodec.Encode(fviSection);
            Assert.True(lzmaRes.Success);
            byte[] lzmaPayload = lzmaRes.Data;

            // Build outer FV containing:
            //   1) OemLogo (7BB28B99) FFS with a valid 4x4 24-bit BMP boot logo
            //   2) Volume image FFS with GUID_DEFINED [LZMA] section wrapping innerFv
            byte[] rom = new byte[0x20000];
            rom.AsSpan().Fill(0xFF);
            rom.AsSpan(0, 0x48).Clear();
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").TryWriteBytes(rom.AsSpan(0x10, 16));
            BinaryCursor.WriteU64LE(rom, 0x20, (ulong)rom.Length);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(rom, 0x28);
            BinaryCursor.WriteU32LE(rom, 0x2C, 0x0004FEFFu);
            BinaryCursor.WriteU16LE(rom, 0x30, 0x48);
            BinaryCursor.WriteU32LE(rom, 0x38, 32);
            BinaryCursor.WriteU32LE(rom, 0x3C, 0x1000);
            rom[0x37] = 2;
            Checksums.FixSum16LEInPlace(rom.AsSpan(0, 0x48), 0x32);

            // Minimal valid 64x64 24-bit BMP (54-byte header + 12288-byte pixel data = 12342 bytes)
            byte[] bmp = new byte[54 + 64 * 64 * 3];
            bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
            BinaryCursor.WriteU32LE(bmp, 2, (uint)bmp.Length);
            BinaryCursor.WriteU32LE(bmp, 10, 54);
            BinaryCursor.WriteU32LE(bmp, 14, 40);
            BinaryCursor.WriteU32LE(bmp, 18, 64); // width
            BinaryCursor.WriteU32LE(bmp, 22, 64); // height
            BinaryCursor.WriteU16LE(bmp, 26, 1); // planes
            BinaryCursor.WriteU16LE(bmp, 28, 24); // bpp
            BinaryCursor.WriteU32LE(bmp, 34, 64 * 64 * 3); // image size

            int logoFfsOff = 0x48;
            int logoSecLen = 4 + bmp.Length;
            int logoFfsLen = 24 + logoSecLen;
            new Guid("7BB28B99-61BB-11D5-9A5D-0090273FC14D").TryWriteBytes(rom.AsSpan(logoFfsOff, 16));
            rom[logoFfsOff + 0x10] = 0;
            rom[logoFfsOff + 0x11] = 0;
            rom[logoFfsOff + 0x12] = 0x02; // FREEFORM
            rom[logoFfsOff + 0x13] = 0x00;
            rom[logoFfsOff + 0x14] = (byte)(logoFfsLen & 0xFF);
            rom[logoFfsOff + 0x15] = (byte)((logoFfsLen >> 8) & 0xFF);
            rom[logoFfsOff + 0x16] = (byte)((logoFfsLen >> 16) & 0xFF);
            rom[logoFfsOff + 0x17] = 0;
            rom[logoFfsOff + 0x10] = Checksums.FixSum8(rom.AsSpan(logoFfsOff, 23));
            rom[logoFfsOff + 0x11] = 0xAA;
            rom[logoFfsOff + 0x17] = 0xF8;
            rom[logoFfsOff + 24] = (byte)(logoSecLen & 0xFF);
            rom[logoFfsOff + 25] = (byte)((logoSecLen >> 8) & 0xFF);
            rom[logoFfsOff + 26] = (byte)((logoSecLen >> 16) & 0xFF);
            rom[logoFfsOff + 27] = 0x19; // RAW
            Buffer.BlockCopy(bmp, 0, rom, logoFfsOff + 28, bmp.Length);

            int lzFfsOff = (logoFfsOff + logoFfsLen + 7) & ~7;
            int guidSecLen = 24 + lzmaPayload.Length;
            int lzFfsLen = 24 + guidSecLen;
            new Guid("5473C07A-3DCB-4DCA-BD6F-1E9689E7349A").TryWriteBytes(rom.AsSpan(lzFfsOff, 16));
            rom[lzFfsOff + 0x10] = 0;
            rom[lzFfsOff + 0x11] = 0;
            rom[lzFfsOff + 0x12] = 0x0B; // FIRMWARE_VOLUME_IMAGE
            rom[lzFfsOff + 0x13] = 0x00;
            rom[lzFfsOff + 0x14] = (byte)(lzFfsLen & 0xFF);
            rom[lzFfsOff + 0x15] = (byte)((lzFfsLen >> 8) & 0xFF);
            rom[lzFfsOff + 0x16] = (byte)((lzFfsLen >> 16) & 0xFF);
            rom[lzFfsOff + 0x17] = 0;
            rom[lzFfsOff + 0x10] = Checksums.FixSum8(rom.AsSpan(lzFfsOff, 23));
            rom[lzFfsOff + 0x11] = 0xAA;
            rom[lzFfsOff + 0x17] = 0xF8;

            int gs = lzFfsOff + 24;
            rom[gs] = (byte)(guidSecLen & 0xFF);
            rom[gs + 1] = (byte)((guidSecLen >> 8) & 0xFF);
            rom[gs + 2] = (byte)((guidSecLen >> 16) & 0xFF);
            rom[gs + 3] = 0x02; // GUID_DEFINED
            new Guid("EE4E5898-3914-4259-9D6E-DC7BD79403CF").TryWriteBytes(rom.AsSpan(gs + 4, 16));
            BinaryCursor.WriteU16LE(rom, gs + 20, 24); // DataOffset
            BinaryCursor.WriteU16LE(rom, gs + 22, 1);  // ProcessingRequired
            Buffer.BlockCopy(lzmaPayload, 0, rom, gs + 24, lzmaPayload.Length);

            string romPath = Path.Combine(tmpDir, "wave8.rom");
            string logoOut = Path.Combine(tmpDir, "extracted_logo.bmp");
            File.WriteAllBytes(romPath, rom);

            // 1. Global search finds UTF-16LE "PCI Out of Resources" inside LZMA-compressed DXE section
            var (sCode, sOut, sErr) = InvokeCli("search", romPath, "PCI Out of Resources");
            Assert.True(sCode == 0, $"search failed ({sCode}): err={sErr} out={sOut}");
            Assert.Contains("UTF-16LE", sOut);
            Assert.Contains("PciBusDxe", sOut);
            Assert.Contains("PCI Out of Resources", sOut);

            // 2. Global hex wildcard search with --hex --json
            var (hCode, hOut, hErr) = InvokeCli("search", romPath, "48 83 EC .. 48 8B", "--hex", "--json");
            Assert.True(hCode == 0, $"hex search failed ({hCode}): err={hErr} out={hOut}");
            Assert.Contains("\"matchKind\": \"HEX\"", hOut);
            Assert.Contains("PciBusDxe", hOut);

            // 3. 1-command `logo` shortcut: list + extract
            var (lCode, lOut, lErr) = InvokeCli("logo", romPath, "list");
            Assert.True(lCode == 0, $"logo list failed ({lCode}): err={lErr} out={lOut}");
            Assert.Contains("[Boot Logo]", lOut);
            Assert.Contains("64x64", lOut);

            var (eCode, eOut, eErr) = InvokeCli("logo", romPath, "extract", logoOut);
            Assert.True(eCode == 0, $"logo extract failed ({eCode}): err={eErr} out={eOut}");
            byte[] extractedBmp = File.ReadAllBytes(logoOut);
            Assert.True(extractedBmp.Length >= 54 && extractedBmp[0] == (byte)'B' && extractedBmp[1] == (byte)'M');

            // 4. `recipes preview` prints declared IParameterizedModRecipe parameters when present and accepts --param
            var paramRecipes = CliRuntime.DiscoverRecipes().OfType<IParameterizedModRecipe>().ToList();
            if (paramRecipes.Count > 0)
            {
                var pr = paramRecipes[0];
                string firstKey = pr.Parameters[0].Key;
                string firstVal = pr.Parameters[0].AllowedValues is { Count: > 0 } av ? av[^1] : pr.Parameters[0].DefaultValue;
                var (pCode, pOut, pErr) = InvokeCli("recipes", romPath, "preview", pr.Id, "--param", $"{firstKey}={firstVal}");
                Assert.True(pCode == 0, $"recipes preview failed ({pCode}): err={pErr} out={pOut}");
                Assert.Contains("Parameters (--param key=value):", pOut);
                Assert.Contains(firstKey, pOut);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Wave9_GpuPcie2Guards_ZipHint_Apcb_AndPmem()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "biosstudio_wave9_cli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. gpu-pcie2 bare --gen error + same-path overwrite guard
            string vbiosPath = Path.Combine(tmpDir, "fermi.rom");
            byte[] vbios = new byte[1024];
            BinaryCursor.WriteU16LE(vbios, 0, OptionRomParser.RomSignature);
            Encoding.ASCII.GetBytes("GF110").CopyTo(vbios, 0x200);
            File.WriteAllBytes(vbiosPath, vbios);

            var (gErrCode, _, gErr) = InvokeCli("gpu-pcie2", vbiosPath, Path.Combine(tmpDir, "out.rom"), "--gen");
            Assert.Equal(2, gErrCode);
            Assert.Contains("--gen requires a value", gErr);

            var (sameCode, _, sameErr) = InvokeCli("gpu-pcie2", vbiosPath, vbiosPath);
            Assert.Equal(2, sameCode);
            Assert.Contains("Refusing to overwrite input VBIOS", sameErr);

            // 2. ZIP archive hint on inspect
            string zipPath = Path.Combine(tmpDir, "bios.zip");
            File.WriteAllBytes(zipPath, new byte[] { (byte)'P', (byte)'K', 0x03, 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            var (zCode, zOut, _) = InvokeCli("inspect", zipPath);
            Assert.Equal(0, zCode);
            Assert.Contains("ZIP archive", zOut);

            // 3. `apcb` CLI command on synthetic APCB block
            byte[] apcb = new byte[0x50];
            Encoding.ASCII.GetBytes("APCB").CopyTo(apcb, 0);
            BinaryCursor.WriteU16LE(apcb, 4, 0x20);
            BinaryCursor.WriteU16LE(apcb, 6, 0x0030);
            BinaryCursor.WriteU32LE(apcb, 8, (uint)apcb.Length);
            Encoding.ASCII.GetBytes("TOKN").CopyTo(apcb, 0x20);
            BinaryCursor.WriteU16LE(apcb, 0x24, AmdApcbParser.GroupIdTokens);
            BinaryCursor.WriteU16LE(apcb, 0x26, 16);
            BinaryCursor.WriteU32LE(apcb, 0x2C, 48);
            BinaryCursor.WriteU16LE(apcb, 0x30, AmdApcbParser.GroupIdTokens);
            BinaryCursor.WriteU16LE(apcb, 0x32, 0x0001);
            BinaryCursor.WriteU16LE(apcb, 0x34, 32);
            BinaryCursor.WriteU32LE(apcb, 0x40, 0x5E7762D4u); // PROC_ODT
            BinaryCursor.WriteU32LE(apcb, 0x44, 48u);
            AmdApcbParser.RepairChecksum(apcb);
            string apcbPath = Path.Combine(tmpDir, "apcb.bin");
            File.WriteAllBytes(apcbPath, apcb);

            var (aCode, aOut, _) = InvokeCli("apcb", apcbPath);
            Assert.Equal(0, aCode);
            Assert.Contains("Checksum=OK", aOut);
            Assert.Contains("APCB_TOKEN_UID_MEM_PROC_ODT", aOut);

            // 4. `pmem` CLI command on a minimal UEFI ROM
            byte[] uefiRom = new byte[0x10000];
            uefiRom.AsSpan().Fill(0xFF);
            uefiRom.AsSpan(0, 0x48).Clear();
            new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").TryWriteBytes(uefiRom.AsSpan(0x10, 16));
            BinaryCursor.WriteU64LE(uefiRom, 0x20, (ulong)uefiRom.Length);
            Encoding.ASCII.GetBytes("_FVH").CopyTo(uefiRom, 0x28);
            BinaryCursor.WriteU32LE(uefiRom, 0x2C, 0x0004FEFFu);
            BinaryCursor.WriteU16LE(uefiRom, 0x30, 0x48);
            uefiRom[0x37] = 2;
            BinaryCursor.WriteU32LE(uefiRom, 0x38, 16);
            BinaryCursor.WriteU32LE(uefiRom, 0x3C, 0x1000);
            Checksums.FixSum16LEInPlace(uefiRom.AsSpan(0, 0x48), 0x32);
            string uefiPath = Path.Combine(tmpDir, "uefi_pmem.rom");
            File.WriteAllBytes(uefiPath, uefiRom);

            var (pmCode, pmOut, _) = InvokeCli("pmem", uefiPath);
            Assert.Equal(0, pmCode);
            Assert.Contains("Readiness Tier:", pmOut);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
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
}
