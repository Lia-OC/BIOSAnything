using System.Buffers.Binary;
using System.Text;
using BiosStudio.Cli;
using BiosStudio.Codecs;
using BiosStudio.Codecs.Lzma;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Regression tests for the hardening pass (LZMA effort ladder, deep-scan inspect,
/// $FPT/$FPT-deep scanning, SMBIOS/RSDP false-positive gating, CLI option validation).
/// </summary>
public sealed class HardeningTests
{
    [Fact]
    public void Lzma_EffortLadder_ProducesSmallerStreamAtHigherEffort()
    {
        // Highly compressible mixed payload: bigger fb/mc must not produce a larger stream and
        // should be able to fit factory "ultra" compressed payloads that level 5 cannot match.
        byte[] data = new byte[300_000];
        var rnd = new Random(1234);
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i / 97) % 23 + (i % 13));

        byte[] lvl5 = Lzma7zEnc.EncodeStream(data, 3, 0, 0, 1 << 20, numThreads: 1, allowNative: true, writeEndMark: false, fastBytes: 32, matchCycles: 32);
        byte[] ultra = Lzma7zEnc.EncodeStream(data, 3, 0, 0, 1 << 20, numThreads: 1, allowNative: true, writeEndMark: false, fastBytes: 273, matchCycles: 152);

        Assert.True(ultra.Length <= lvl5.Length, $"fb=273 stream ({ultra.Length}) must be <= fb=32 stream ({lvl5.Length})");

        // Both streams must round-trip through the raw decoder.
        byte[] back5 = DecodeRaw(data.Length, lvl5, new LzmaDecoder(3, 0, 0, 1 << 20));
        byte[] backU = DecodeRaw(data.Length, ultra, new LzmaDecoder(3, 0, 0, 1 << 20));
        Assert.SequenceEqual<byte>(data, back5, "fb=32 stream must decode to the original payload");
        Assert.SequenceEqual<byte>(data, backU, "fb=273 stream must decode to the original payload");
    }

    private static byte[] DecodeRaw(int expectedLen, byte[] stream, LzmaDecoder dec)
    {
        dec.Init();
        byte[] dest = new byte[expectedLen];
        var res = dec.DecodeToBuf(dest, 0, expectedLen, stream, 0, stream.Length, ELzmaFinishMode.Any,
            out _, out int destUsed, out _);
        if (res != SRes.Ok) throw new InvalidOperationException($"decode failed: {res}");
        return dest.AsSpan(0, destUsed).ToArray();
    }

    [Fact]
    public void VerifyBasic_IncludesPadFileInvarianceCheck()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var v = FfRebuilder.VerifyBasic(rom, rom, CodecsBootstrap.CreateDefaultRegistry());
        Assert.True(v.Checks.Any(c => c.Name.Contains("Pad-File Invariance", StringComparison.OrdinalIgnoreCase)
                                   && c.Passed), "VerifyBasic must include a passing FV pad-file invariance check for identical images");
    }

    [Fact]
    public void IntelMeParser_FindsFptDeepInsideRegion_NotOnlyFirst8K()
    {
        // Standalone ME region with a valid $FPT header located at 0x3000 (beyond the old 0x2000 window).
        byte[] me = new byte[0x10000];
        Array.Fill(me, (byte)0xFF);
        int fpt = 0x3000;
        Encoding.ASCII.GetBytes("$FPT").CopyTo(me, fpt);
        BinaryPrimitives.WriteUInt32LittleEndian(me.AsSpan(fpt + 4), 2);   // 2 entries
        me[fpt + 8] = 0x20; me[fpt + 9] = 0x10; me[fpt + 10] = 0x20;      // header len 0x20
        // Entry 0: FTPR
        int e0 = fpt + 0x20;
        Encoding.ASCII.GetBytes("FTPR").CopyTo(me, e0);
        BinaryPrimitives.WriteUInt32LittleEndian(me.AsSpan(e0 + 8), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(me.AsSpan(e0 + 12), 0x2000);
        // Entry 1: MFS
        int e1 = e0 + 32;
        Encoding.ASCII.GetBytes("MFS\0").CopyTo(me, e1);
        BinaryPrimitives.WriteUInt32LittleEndian(me.AsSpan(e1 + 8), 0x4000);
        BinaryPrimitives.WriteUInt32LittleEndian(me.AsSpan(e1 + 12), 0x1000);
        // Header 8-bit zero-sum checksum over 0x20 bytes
        Checksums.FixSum8InPlace(me.AsSpan(fpt, 0x20), 11);

        bool ok = IntelMeParser.TryParse(me, null, out var info);
        Assert.True(ok, "TryParse must find a valid $FPT beyond the first 8 KB of the ME region");
        Assert.NotNull(info);
        Assert.Equal(fpt, info!.FptOffset);
        Assert.True(info.FptChecksumValid);
        Assert.Equal(2, info.Partitions.Count);
        Assert.Equal("FTPR", info.Partitions[0].Name);
    }

    [Fact]
    public void SmbiosEntryPoint_RejectsBadChecksumFalsePositive()
    {
        byte[] buf = new byte[0x200];
        // "_SM_" + junk so the checksum won't zero out
        Encoding.ASCII.GetBytes("_SM_").CopyTo(buf, 0x40);
        buf[0x45] = 31;  // length
        buf[0x46] = 2;   // major
        buf[0x47] = 8;   // minor
        Encoding.ASCII.GetBytes("_DMI_").CopyTo(buf, 0x50);
        Assert.Equal(0, SmbiosDmiParser.ScanEntryPoints(buf).Count);

        // Now make the checksums valid (intermediate _DMI_ checksum first, then the whole EPS) -> it must be reported.
        Checksums.FixSum8InPlace(buf.AsSpan(0x50, 15), 5);
        Checksums.FixSum8InPlace(buf.AsSpan(0x40, 31), 4);
        Assert.Equal(1, SmbiosDmiParser.ScanEntryPoints(buf).Count);
    }

    [Fact]
    public void AcpiRsdp_RejectsBadChecksumOrRevision()
    {
        byte[] buf = new byte[0x100];
        Encoding.ASCII.GetBytes("RSD PTR ").CopyTo(buf, 0x20);
        buf[0x20 + 15] = 15; // impossible revision
        Encoding.ASCII.GetBytes("OEMID ").CopyTo(buf, 0x20 + 9);
        Checksums.FixSum8InPlace(buf.AsSpan(0x20, 20), 8);
        Assert.Equal(0, AcpiTableParser.ScanRsdp(buf).Count, "rev=15 must be rejected");

        // rev 0 with valid checksum -> reported
        buf[0x20 + 15] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x20 + 16), 0x1234);
        Checksums.FixSum8InPlace(buf.AsSpan(0x20, 20), 8);
        Assert.Equal(1, AcpiTableParser.ScanRsdp(buf).Count);
    }

    [Fact]
    public void Cli_InvalidGlobalOptionValues_ReportUsageErrorNotUnknownCommand()
    {
        var (code, _, err) = InvokeCli("--mt", "0", "inspect", "x.bin");
        Assert.Equal(2, code);
        Assert.Contains("--mt requires", err);

        var (code2, _, err2) = InvokeCli("--engine=bogus", "inspect", "x.bin");
        Assert.Equal(2, code2);
        Assert.Contains("--engine must be", err2);

        var (code3, out3, _) = InvokeCli("--version");
        Assert.Equal(0, code3);
        Assert.Contains("BIOSAnything", out3);
    }

    [Fact]
    public void MobileGpu4070mFix_GrubGa100Helper_RestoresPciCommandRegister()
    {
        string grub = MobileGpu4070mFixRecipe.BuildGrubEcamBar1Script();
        int save = grub.Split("read_word $cmd orig_cmd").Length - 1;
        int restore = grub.Split("write_word $cmd $orig_cmd 0x0002").Length - 1;
        Assert.True(save >= 2, "both set_bar1 helpers must save the PCI command word");
        Assert.True(restore >= 2, "both set_bar1 helpers must restore the PCI command word after writing BAR1");
    }

    [Fact]
    public void NvidiaPcie20Patch_FermiAndTeslaOffsets_ApplyAndDetect()
    {
        // Fermi: 0x68 += 2, 0x6B -= 2, auto-detected from a "Fermi" board string.
        byte[] fermi = new byte[0x400];
        fermi[0] = 0x55; fermi[1] = 0xAA;
        Encoding.ASCII.GetBytes("Fermi").CopyTo(fermi, 0x100);
        fermi[0x68] = 0x7E; fermi[0x6B] = 0x7A;
        var r = NvidiaPcie20Patch.Apply(fermi);
        Assert.True(r.Success, r.Error);
        Assert.Equal(NvidiaPcieGeneration.Fermi, r.Generation);
        Assert.Equal((byte)0x80, r.OutputBytes[0x68]);
        Assert.Equal((byte)0x78, r.OutputBytes[0x6B]);

        // Tesla 1.0 (forced): 0x8C := 0xFD
        byte[] t1 = new byte[0x200]; t1[0] = 0x55; t1[1] = 0xAA;
        var r1 = NvidiaPcie20Patch.Apply(t1, NvidiaPcieGeneration.Tesla10);
        Assert.True(r1.Success, r1.Error);
        Assert.Equal((byte)0xFD, r1.OutputBytes[0x8C]);

        // Tesla 2.0 (forced): 0x107 := 0xFD
        byte[] t2 = new byte[0x200]; t2[0] = 0x55; t2[1] = 0xAA;
        var r2 = NvidiaPcie20Patch.Apply(t2, NvidiaPcieGeneration.Tesla20);
        Assert.True(r2.Success, r2.Error);
        Assert.Equal((byte)0xFD, r2.OutputBytes[0x107]);

        // Unknown generation must be refused instead of guessing an offset.
        var r3 = NvidiaPcie20Patch.Apply(t1);
        Assert.False(r3.Success);

        // Non-option-ROM input rejected.
        var r4 = NvidiaPcie20Patch.Apply(new byte[0x200]);
        Assert.False(r4.Success);
    }

    [Fact]
    public void Cli_GpuPcie2_Command_AppliesTeslaPatch()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "BIOSAnything_gpupcie2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string inPath = Path.Combine(tmp, "tesla.rom");
            string outPath = Path.Combine(tmp, "tesla_pcie2.rom");
            byte[] rom = new byte[0x200]; rom[0] = 0x55; rom[1] = 0xAA;
            File.WriteAllBytes(inPath, rom);
            var (code, stdout, stderr) = InvokeCli("gpu-pcie2", inPath, outPath, "--gen", "tesla1");
            Assert.True(code == 0, $"gpu-pcie2 failed: {code} {stderr} {stdout}");
            byte[] output = File.ReadAllBytes(outPath);
            Assert.Equal((byte)0xFD, output[0x8C]);
            Assert.Contains("PCI-E 2.0 mod applied", stdout);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Cli_Replace_RoundTripsExtractedPayload_ByteIdentical()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "BIOSAnything_replace_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string romPath = Path.Combine(tmp, "simple.rom");
            File.WriteAllBytes(romPath, rom);

            var (treeCode, treeOut, treeErr) = InvokeCli("tree", romPath);
            Assert.True(treeCode == 0, $"tree failed: {treeErr}");
            var m = System.Text.RegularExpressions.Regex.Match(treeOut, @"\[FfsFile\][^(]*\(([^)]+)\)");
            Assert.True(m.Success, "tree output did not list an FfsFile node: " + treeOut);
            string id = m.Groups[1].Value;

            string payloadPath = Path.Combine(tmp, "payload.bin");
            var (exCode, _, exErr) = InvokeCli("extract", romPath, id, payloadPath);
            Assert.True(exCode == 0, $"extract failed: {exErr}");

            string outPath = Path.Combine(tmp, "replaced.rom");
            var (repCode, repOut, repErr) = InvokeCli("replace", romPath, id, payloadPath, outPath);
            Assert.True(repCode == 0, $"replace failed: {repErr} {repOut}");
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(outPath),
                "replace with the extracted file body must rebuild the FFS header and round-trip byte-identically");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Lzma_HostileFramedHeader_IsRejected_NoException()
    {
        var codecs = CodecsBootstrap.CreateDefaultRegistry();
        var lzma = codecs.GetRequired(CodecId.Lzma);

        // 13-byte header declaring a 0x7FFFFFFF dictionary + 2 GB output (used to throw OverflowException)
        byte[] hostile = new byte[13 + 32];
        hostile[0] = 0x5D;
        BinaryPrimitives.WriteUInt32LittleEndian(hostile.AsSpan(1, 4), 0x7FFFFFFFu);
        BinaryPrimitives.WriteUInt64LittleEndian(hostile.AsSpan(5, 8), 0x7FFFFFFFUL);
        var res = lzma.Decode(hostile);
        Assert.False(res.Success, "hostile LZMA header must be rejected, not decoded");

        // 0xFFC00001 dictionary used to round to a zero-length dictionary and 'succeed' with 0 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(hostile.AsSpan(1, 4), 0xFFC00001u);
        BinaryPrimitives.WriteUInt64LittleEndian(hostile.AsSpan(5, 8), 64UL);
        var res2 = lzma.Decode(hostile);
        Assert.False(res2.Success, "zero-dictionary overflow header must be rejected");

        // ComputeDicBufSize must never return negative / zero for extreme 32-bit values
        foreach (uint d in new[] { 0x7FFFFFFFu, 0x80000000u, 0xFFC00001u, 0xFFFFFFFFu })
            Assert.True(LzmaDecoder.ComputeDicBufSize(d) > 0, $"ComputeDicBufSize(0x{d:X}) must be > 0");
    }

    [Fact]
    public void Lzma_TruncatedFramedStream_IsRejected()
    {
        var codecs = CodecsBootstrap.CreateDefaultRegistry();
        var lzma = codecs.GetRequired(CodecId.Lzma);
        byte[] data = new byte[60_000];
        new Random(7).NextBytes(data);
        var enc = lzma.Encode(data, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 1 << 20, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);

        byte[] trunc = enc.Data.AsSpan(0, enc.Data.Length / 2).ToArray();
        var dec = lzma.Decode(trunc);
        Assert.False(dec.Success, "a truncated LZMA1 stream must not be reported as a clean decode");

        // the untruncated stream still decodes to the original bytes
        var good = lzma.Decode(enc.Data);
        Assert.True(good.Success, good.Error);
        Assert.SequenceEqual<byte>(data, good.Data);
    }

    [Fact]
    public void GpuVbios_TryParse_PcirOutsideImage_DoesNotThrow()
    {
        // 0x55AA image with ImageLength = 1 block (512 B) but PCIR pointer at 0x300 (inside the file,
        // outside the declared image): used to compute scanEnd < p and throw in Slice().
        byte[] rom = new byte[0x600];
        rom[0] = 0x55; rom[1] = 0xAA; rom[2] = 1; // 1 block = 512 B
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(0x18, 2), 0x300); // PCIR offset beyond the image
        bool ok = GpuVbiosParser.TryParse(rom, out GpuVbiosInfo? info);
        Assert.False(ok, "a PCIR outside its declared image must not parse as a valid VBIOS");
        Assert.Null(info);
    }

    [Fact]
    public void InjectFfsValidation_RejectsRawPe32_AcceptsValidFfs()
    {
        byte[] pe = new byte[64];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        Assert.False(DxeFfsInjector.TryValidateFfsFile(pe, out string? err1));
        Assert.NotNull(err1);

        byte[] ffs = DxeFfsInjector.BuildDxeFfsFromPe32(Guid.NewGuid(), pe, "Demo");
        Assert.True(DxeFfsInjector.TryValidateFfsFile(ffs, out string? err2), err2);

        // corrupted size field must be rejected
        byte[] bad = (byte[])ffs.Clone();
        bad[20] ^= 0x55;
        Assert.False(DxeFfsInjector.TryValidateFfsFile(bad, out _));
    }

    [Fact]
    public void Cli_HelpAfterCommand_IsNotTreatedAsFile()
    {
        var (code, stdout, _) = InvokeCli("inspect", "--help");
        Assert.True(code == 0, $"inspect --help returned {code}");
        Assert.Contains("BIOSAnythingCli", stdout);
    }

    [Fact]
    public void NewToggleRecipes_ApplyAndRebuild_OnSyntheticSetup()
    {
        byte[] intelRom = BuildToggleTestRom(
            ("Intel Virtualization Technology", "VT-x", ["Disabled", "Enabled"]),
            ("VT-d", "Directed I/O", ["Disabled", "Enabled"]),
            ("Extreme Memory Profile", "XMP", ["Disabled", "Profile 1", "Profile 2"]),
            ("Speed Shift", "HWP", ["Disabled", "Enabled"]),
            ("C-States", "CPU C states", ["Disabled", "Enabled"]),
            ("Spread Spectrum", "BCLK SSC", ["Disabled", "Enabled"]),
            ("Security Device Support", "TPM", ["Disabled", "Enabled"]),
            ("Legacy USB Support", "USB", ["Disabled", "Enabled"]),
            ("Hyper-Threading", "SMT", ["Disabled", "Enabled"]),
            ("DRAM Voltage", "VDIMM", ["Auto", "1.20V", "1.35V", "1.50V"]),
            ("Smart Fan Control", "Fan", ["Disabled", "Enabled"]),
            ("SATA Mode Selection", "SATA", ["RAID", "AHCI"]),
            ("VMD Controller", "VMD", ["Enabled", "Disabled"]),
            ("Secure Boot", "SecureBoot", ["Enabled", "Disabled"]),
            ("Restore on AC Power Loss", "AC", ["Power Off", "Power On", "Last State"]),
            ("Fast Boot", "Fast boot", ["Enabled", "Disabled"]),
            ("Power Down Enable", "PDE", ["Disabled", "Enabled"]),
            ("MRC Fast Boot", "MRC", ["Enabled", "Disabled"]),
            ("Round Trip Latency", "Training algo", ["Auto", "Disabled", "Enabled"]),
            ("SenseAmp Offset Training", "Training algo", ["Enabled", "Disabled"]),
            ("CPU SOC Voltage", "Vendor SoC", ["Auto", "Manual mode", "Offset mode"]));

        byte[] am5Rom = WrapWithSyntheticAmdEfs(BuildToggleTestRom(
            ("Memory Context Restore", "MCR", ["Disabled", "Enabled"]),
            ("Power Down Enable", "PDE", ["Disabled", "Enabled"]),
            ("MRC Fast Boot", "MRC", ["Enabled", "Disabled"]),
            ("CPU SOC Voltage", "Vendor SoC", ["Auto", "Manual mode", "Offset mode"])));

        byte[] am4Rom = WrapWithSyntheticAmdEfs(BuildToggleTestRom(
            ("CPU SOC Voltage", "Vendor SoC", ["Auto", "Manual mode", "Offset mode"]),
            ("CPU NB/SoC Voltage", "Vendor SoC", ["Auto", "Override Mode", "Offset Mode"]),
            ("CPU VDDCR_SOC Voltage", "Vendor SoC", ["Auto", "Offset Mode", "Fixed Mode"]),
            ("MRC Fast Boot", "MRC", ["Enabled", "Disabled"])));

        var codecs = CodecsBootstrap.CreateDefaultRegistry();
        var engine = new UefiFirmwareEngine();

        UefiFirmwareImage Fresh(byte[] targetRom, string name = "toggle.rom")
        {
            var img = (UefiFirmwareImage)engine.Load(targetRom, name, new ContainerInfo { PayloadLength = targetRom.Length }, codecs);
            Assert.NotNull(img.Setup);
            return img;
        }

        // sanity: the synthetic Setup parsed all Intel questions
        Assert.True(Fresh(intelRom).Setup!.AllQuestions.Count >= 11);

        void ExpectOn(byte[] targetRom, string recipeId, string questionName, long expectedValue, params (string Key, string Value)[] prms)
        {
            var img = Fresh(targetRom);
            var recipe = UefiEngineBootstrap.CreateRecipes().First(r => r.Id == recipeId);
            var prev = recipe.Preview(img);
            Assert.True(prev.IsApplicable, $"{recipeId} preview not applicable: {prev.Summary}");

            var paramDict = prms.Length > 0 ? prms.ToDictionary(p => p.Key, p => p.Value) : null;
            ModRecipeResult res = recipe is IParameterizedModRecipe pr && paramDict != null
                ? pr.BuildPlan(img, paramDict)
                : recipe.BuildPlan(img);
            Assert.True(res.Success, $"{recipeId}: {res.Error}");

            var built = img.Rebuild(res.Plan);
            Assert.True(built.Success, $"{recipeId} rebuild failed: {built.Error}");

            var after = (UefiFirmwareImage)engine.Load(built.OutputBytes, "toggle_after.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, codecs);
            var q = after.Setup!.AllQuestions.FirstOrDefault(x => x.Name.Contains(questionName, StringComparison.OrdinalIgnoreCase));
            Assert.True(q != null, $"{recipeId}: question '{questionName}' not found after rebuild. Available: " + string.Join(" | ", after.Setup!.AllQuestions.Select(x => x.Name)));
            Assert.Equal(expectedValue, q!.OptimalDefault);
        }

        void ExpectRejected(byte[] targetRom, string recipeId)
        {
            var img = Fresh(targetRom);
            var recipe = UefiEngineBootstrap.CreateRecipes().First(r => r.Id == recipeId);
            var prev = recipe.Preview(img);
            Assert.False(prev.IsApplicable, $"{recipeId} should be rejected on this platform, but preview returned Applicable: {prev.Summary}");
        }

        // --- Intel & generic toggle recipes ---
        ExpectOn(intelRom, "uefi.virtualization-passthrough", "Intel Virtualization Technology", 1);
        ExpectOn(intelRom, "uefi.virtualization-passthrough", "VT-d", 1);
        ExpectOn(intelRom, "uefi.xmp-docp-expo", "Extreme Memory Profile", 1);
        ExpectOn(intelRom, "uefi.xmp-docp-expo", "Extreme Memory Profile", 2, ("Profile", "Profile2"));
        ExpectOn(intelRom, "uefi.speed-shift-epp", "Speed Shift", 1);
        ExpectOn(intelRom, "uefi.cstate-c1e-stability", "C-States", 0);       // already Disabled -> stays 0
        ExpectOn(intelRom, "uefi.cstate-c1e-stability", "C-States", 1, ("Mode", "Enable"));
        ExpectOn(intelRom, "uefi.spread-spectrum-disable", "Spread Spectrum", 0);
        ExpectOn(intelRom, "uefi.tpm-ftpm-ptt-enable", "Security Device Support", 1);
        ExpectOn(intelRom, "uefi.usb-legacy-boot", "Legacy USB Support", 1);
        ExpectOn(intelRom, "uefi.hyperthreading-cores", "Hyper-Threading", 1);

        // UnlockOnly mode must NOT change the ROM default.
        ExpectOn(intelRom, "uefi.speed-shift-epp", "Speed Shift", 0, ("Mode", "UnlockOnly"));

        // BIOS-level VDIMM / DRAM-voltage unlock (full-tier): default UnlockOnly keeps "Auto" (0);
        // Apply + SetVoltage=Max picks the highest option the BIOS list exposes (1.50V = value 3).
        ExpectOn(intelRom, "uefi.dram-voltage-unlock", "DRAM Voltage", 0);
        ExpectOn(intelRom, "uefi.dram-voltage-unlock", "DRAM Voltage", 3, ("Mode", "Apply"), ("SetVoltage", "Max"));

        // Fan-control menu unlock: UnlockOnly keeps the default; Apply picks Enabled.
        ExpectOn(intelRom, "uefi.fan-control-unlock", "Smart Fan Control", 0);
        ExpectOn(intelRom, "uefi.fan-control-unlock", "Smart Fan Control", 1, ("Mode", "Apply"));
        ExpectOn(intelRom, "uefi.sata-ahci-vmd", "SATA Mode Selection", 1);
        ExpectOn(intelRom, "uefi.sata-ahci-vmd", "VMD Controller", 1);
        ExpectOn(intelRom, "uefi.secure-boot-disable", "Secure Boot", 1);
        ExpectOn(intelRom, "uefi.ac-power-loss-on", "Restore on AC Power Loss", 1);
        ExpectOn(intelRom, "uefi.fast-boot-disable", "Fast Boot", 1);
        ExpectOn(intelRom, "uefi.intel-mrc-fast-boot", "MRC Fast Boot", 1, ("Mode", "Apply"));
        ExpectOn(intelRom, "uefi.intel-mem-training-algos", "Round Trip Latency", 2, ("Mode", "Apply"), ("Tune", "Oc"));
        ExpectOn(intelRom, "uefi.intel-mem-training-algos", "SenseAmp Offset Training", 1, ("Mode", "Apply"), ("Tune", "Oc"));

        // Cross-platform negative guards on Intel ROM: AMD AM5 & AM4 recipes must be rejected!
        ExpectRejected(intelRom, "uefi.am5-mcr-fast-boot");
        ExpectRejected(intelRom, "uefi.asus-am4-soc-override");

        // --- AMD AM5 recipes (with AMD EFS + DDR5/MCR markers) ---
        ExpectOn(am5Rom, "uefi.am5-mcr-fast-boot", "Memory Context Restore", 1, ("Mode", "Apply"));
        ExpectOn(am5Rom, "uefi.am5-mcr-fast-boot", "Power Down Enable", 1, ("Mode", "Apply"));
        ExpectOn(am5Rom, "uefi.am5-mcr-fast-boot", "Memory Context Restore", 0, ("Mode", "Apply"), ("Profile", "Stock"));
        // Cross-platform negative guards on AM5 ROM: AM4 1.8V route & Intel MRC must be rejected!
        ExpectRejected(am5Rom, "uefi.asus-am4-soc-override");
        ExpectRejected(am5Rom, "uefi.intel-mrc-fast-boot");

        // --- AMD AM4 vendor SoC-voltage routes (>1.55 V, AMD EFS without AM5 markers) ---
        ExpectOn(am4Rom, "uefi.asus-am4-soc-override", "CPU SOC Voltage", 1, ("Mode", "Apply"));
        ExpectOn(am4Rom, "uefi.msi-am4-soc-override", "CPU NB/SoC Voltage", 1, ("Mode", "Apply"));
        ExpectOn(am4Rom, "uefi.asrock-am4-soc-fixed", "CPU VDDCR_SOC Voltage", 2, ("Mode", "Apply"));
        ExpectRejected(am4Rom, "uefi.intel-mrc-fast-boot");
    }

    private static byte[] WrapWithSyntheticAmdEfs(byte[] fvBytes)
    {
        byte[] rom = new byte[0x24000 + fvBytes.Length];
        Array.Fill(rom, (byte)0xFF);
        // Minimal valid AMD EFS at 0x20000 pointing to a $PSP directory at 0x21000 with 1 entry
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000);
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, 0x21000);
        BinaryCursor.WriteU32LE(rom, 0x21008, 1);
        rom[0x21010] = 0x00; // AMD Public Key entry
        BinaryCursor.WriteU32LE(rom, 0x21014, 0x100);
        BinaryCursor.WriteU64LE(rom, 0x21018, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x21000, 32));
        Buffer.BlockCopy(fvBytes, 0, rom, 0x24000, fvBytes.Length);
        return rom;
    }

    /// <summary>
    /// Builds a single-FV UEFI image whose AMI Setup FFS carries one OneOf question per entry
    /// (default option = option[0], value = option index).
    /// </summary>
    private static byte[] BuildToggleTestRom(params (string Name, string Help, string[] Options)[] questions)
    {
        var strs = new List<string> { "Toggle Setup", "Advanced" };
        var meta = new List<(int NameIdx, int HelpIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            int hi = strs.Count; strs.Add(q.Help);
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, hi, ois.ToArray()));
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

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.HelpIdx + 1), (ushort)(0x10 + i), (ushort)(0x10 + i)));
            for (int j = 0; j < m.OptIdx.Length; j++)
                Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
            Emit(0x29, false);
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

        // Minimal single-FV container with erase polarity 1 (0xFF).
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
