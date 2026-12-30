using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

using BiosStudio.Cli;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Tests;

/// <summary>
/// CLI QC fix tests (2026-12-30): F19–F28 plus the `verify` ACPI relocated-stock-invalid-table false positive
/// and the verify write-guard zone model (F20).
/// </summary>
public sealed class QcFix20261230CliTests
{
    private static readonly Guid TargetGuid = new("AAAAAAAA-1111-2222-3333-444444444444");
    private static readonly string NoHitRule = $"{TargetGuid} 10 P:0102030405060708:1122334455667788";

    // ---------------------------------------------------------------- F19: export-setupvar in-place guard

    [Fact]
    public void QcFix20261230Cli_F19_ExportSetupVar_InPlaceRefused_InputIntact()
    {
        string dir = TempDir("CliF19");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            // Positional <out> == input ROM → refused (rc 2), the ROM must stay byte-identical.
            var (code, _, err) = InvokeCli("setup", romPath, "export-setupvar", romPath);
            Assert.Equal(2, code);
            Assert.Contains("refusing to overwrite the input file in place", err);
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(romPath), "refused export must not touch the input ROM");
            Assert.False(File.Exists(romPath + ".orig.bak"), "no backup must be created on refusal");

            // --out <input> --json → single failure doc with exitCode 2, input still intact.
            var (jcode, jout, _) = InvokeCli("setup", romPath, "export-setupvar", "--out", romPath, "--json");
            Assert.Equal(2, jcode);
            using (var doc = JsonDocument.Parse(jout))
            {
                Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.Equal(2, doc.RootElement.GetProperty("exitCode").GetInt32());
            }
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(romPath), "refused --out export must not touch the input ROM");

            // Writing to a new file still works.
            string outPath = Path.Combine(dir, "vars.json");
            var (okCode, okOut, _) = InvokeCli("setup", romPath, "export-setupvar", "--out", outPath, "--json");
            Assert.True(okCode == 0, $"export-setupvar --out failed ({okCode}): {okOut}");
            Assert.True(File.Exists(outPath) && new FileInfo(outPath).Length > 0, "export file must be written");
            Assert.Contains("\"success\": true", okOut);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F20: verify uses the write-guard zone model

    [Fact]
    public void QcFix20261230Cli_F20_Verify_FlagsBlockZoneDiff_FailsOnDescriptorByte()
    {
        string dir = TempDir("CliF20");
        try
        {
            byte[] orig = BuildIfdMeFvRom();
            string origPath = Path.Combine(dir, "orig.bin");
            string modPath = Path.Combine(dir, "mod.bin");
            File.WriteAllBytes(origPath, orig);

            // Identical copy verifies clean.
            var (sameCode, sameOut, _) = InvokeCli("verify", origPath, origPath, "--json");
            Assert.True(sameCode == 0, $"identical verify must pass ({sameCode}): {sameOut}");

            // Flip one byte inside the Intel Flash Descriptor header (4 KiB hard-block zone).
            byte[] mod = (byte[])orig.Clone();
            mod[0x90] ^= 0xFF;
            File.WriteAllBytes(modPath, mod);

            var (code, stdout, _) = InvokeCli("verify", origPath, modPath, "--json");
            Assert.Equal(2, code);
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            Assert.False(root.GetProperty("passed").GetBoolean());
            Assert.Equal(2, root.GetProperty("exitCode").GetInt32());
            var check = root.GetProperty("checks").EnumerateArray()
                .First(c => c.GetProperty("name").GetString() == "Protected Range Safety");
            Assert.False(check.GetProperty("passed").GetBoolean(), "Protected Range Safety must fail on an FD header diff");
            Assert.Contains("Intel Flash Descriptor header", check.GetProperty("detail").GetString() ?? "");
            Assert.Contains("blocked write-guard zone", check.GetProperty("detail").GetString() ?? "");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F21: insert guard uses the free-space slot

    [Fact]
    public void QcFix20261230Cli_F21_Insert_IntoFvWithFitNearStart_IsNotFalselyBlocked()
    {
        string dir = TempDir("CliF21");
        try
        {
            // FV @0 with a RAW file whose body starts with a minimal 1-entry Intel FIT table at 0x60 (FIT zone
            // 0x60..0x70, exactly the layout shape that used to falsely block a 1 KB insert into the main FV).
            byte[] fit = BuildTinyFitTable();
            byte[] raw = FfRebuilder.BuildFfsFile(new Guid("12345678-1234-1234-1234-123456789ABC"), 0x01, fit, useDataChecksum: false);
            byte[] rom = BuildFv(0x4000, raw);
            string romPath = Path.Combine(dir, "fitfv.rom");
            File.WriteAllBytes(romPath, rom);

            // The security analyzer must really expose the FIT table as a protected range, otherwise this test
            // would not exercise the guard.
            var (secCode, secOut, _) = InvokeCli("security", romPath, "--json");
            Assert.True(secCode == 0, $"security failed ({secCode})");
            Assert.Contains("Intel FIT Table", secOut);

            byte[] payload = new byte[1024];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 3);
            string payloadPath = Path.Combine(dir, "payload_1k.bin");
            File.WriteAllBytes(payloadPath, payload);

            string outPath = Path.Combine(dir, "ins.bin");
            var (code, stdout, err) = InvokeCli("insert", romPath, "fv0_0", payloadPath, outPath,
                "--guid", "11111111-2222-3333-4444-555555555555", "--type", "RAW", "--yes", "--json");
            Assert.True(code == 0, $"1 KB FV insert must not be guard-blocked ({code}): {err} {stdout}");
            Assert.True(File.Exists(outPath), "insert output must be written");

            byte[] outBytes = File.ReadAllBytes(outPath);
            Assert.Equal(rom.Length, outBytes.Length);
            Assert.SequenceEqual<byte>(fit, outBytes.AsSpan(0x60, fit.Length).ToArray(), "FIT table bytes must be untouched");

            // The write lands in the trailing free space (after the FIT file), not at the FV base.
            var (vCode, vOut, _) = InvokeCli("verify", romPath, outPath, "--json");
            Assert.True(vCode == 0, $"verify of insert output must pass ({vCode}): {vOut}");
            using var doc = JsonDocument.Parse(vOut);
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            int start = doc.RootElement.GetProperty("ranges")[0].GetProperty("start").GetInt32();
            Assert.True(start >= 0x70, $"insert must write at free space (>= 0x70), got 0x{start:X}");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F22: exitCode on every non-zero --json exit

    [Fact]
    public void QcFix20261230Cli_F22_EveryNonZeroJsonExit_CarriesExitCode()
    {
        string dir = TempDir("CliF22");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);
            string outPath = Path.Combine(dir, "out.bin");
            string missing = Path.Combine(dir, "does-not-exist.rom");

            var cases = new List<(string Label, int Expected, string[] Args)>
            {
                ("option error", 2, new[] { "--mt", "0", "--json", "inspect", romPath }),
                ("unknown command", 1, new[] { "bogus", "--json" }),
                ("exception path", 1, new[] { "inspect", missing, "--json" }),
                ("inline rule refusal", 2, new[] { "patch", romPath, "-p", "", outPath, "--json" }),
                ("unknown recipe", 1, new[] { "recipes", romPath, "apply", "uefi.no-such-recipe", outPath, "--json" }),
                ("setup search option", 2, new[] { "setup", romPath, "search", "--bogus", "--json" }),
                ("verify failure", 2, new[] { "verify", Path.Combine(dir, "ifd_a.bin"), Path.Combine(dir, "ifd_b.bin"), "--json" }),
            };
            byte[] ifd = BuildIfdMeFvRom();
            File.WriteAllBytes(Path.Combine(dir, "ifd_a.bin"), ifd);
            byte[] ifdMod = (byte[])ifd.Clone();
            ifdMod[0x90] ^= 0xFF;
            File.WriteAllBytes(Path.Combine(dir, "ifd_b.bin"), ifdMod);

            foreach (var c in cases)
            {
                var (code, stdout, err) = InvokeCli(c.Args);
                Assert.True(code == c.Expected, $"{c.Label}: expected rc {c.Expected}, got {code} ({err})");
                Assert.True(IsJsonObject(stdout), $"{c.Label}: stdout must be one JSON object: {stdout}");
                using var doc = JsonDocument.Parse(stdout);
                Assert.True(doc.RootElement.TryGetProperty("exitCode", out var ec),
                    $"{c.Label}: JSON document must carry exitCode: {stdout}");
                Assert.Equal(code, ec.GetInt32());
            }
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F23: recipes apply carries runtime/warnings + risk

    [Fact]
    public void QcFix20261230Cli_F23_RecipesApply_JsonCarriesRuntimeCommandsAndWarnings()
    {
        string dir = TempDir("CliF23");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);
            string outPath = Path.Combine(dir, "out.rom");

            var (code, stdout, err) = InvokeCli("recipes", romPath, "apply", "uefi.cfg-oc-lock-unlock", outPath,
                "--yes", "--json");
            Assert.True(code == 0, $"recipes apply failed ({code}): {err} {stdout}");
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("runtimeCommands", out var rt), "apply JSON must carry runtimeCommands");
            Assert.True(rt.ValueKind == JsonValueKind.Array && rt.GetArrayLength() > 0, "runtimeCommands must be populated");
            Assert.True(root.TryGetProperty("recipeWarnings", out var rw), "apply JSON must carry recipeWarnings");
            Assert.True(rw.ValueKind == JsonValueKind.Array, "recipeWarnings must be an array");
            Assert.True(root.TryGetProperty("verificationPassed", out _), "write-result fields must still be present");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F24: unknown --param keys/values refused

    [Fact]
    public void QcFix20261230Cli_F24_UnknownParamAndBadValue_AreRefused()
    {
        string dir = TempDir("CliF24");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            // Non-parameterized recipe rejects any --param (used to silently accept Foo=bar, exit 0).
            var (c1, o1, _) = InvokeCli("recipes", romPath, "preview", "uefi.asrock-z490-bclk-unlock",
                "--param", "Foo=bar", "--json");
            Assert.Equal(2, c1);
            Assert.Contains("does not accept parameters", o1);
            Assert.Contains("\"exitCode\": 2", o1);

            // Parameterized recipe rejects unknown keys (uefi.fast-boot-disable declares Mode).
            var (c2, o2, e2) = InvokeCli("recipes", romPath, "preview", "uefi.fast-boot-disable",
                "--param", "Zzz=1");
            Assert.Equal(2, c2);
            Assert.Contains("unknown parameter 'Zzz'", e2 + o2);

            // Parameterized recipe rejects values outside AllowedValues.
            var (c3, o3, e3) = InvokeCli("recipes", romPath, "preview", "uefi.fast-boot-disable",
                "--param", "Mode=BOGUS");
            Assert.Equal(2, c3);
            Assert.Contains("invalid value 'BOGUS' for parameter 'Mode'", e3 + o3);

            // A valid declared parameter still works.
            var (c4, o4, e4) = InvokeCli("recipes", romPath, "preview", "uefi.fast-boot-disable",
                "--param", "Mode=UnlockOnly", "--json");
            Assert.True(c4 == 0, $"valid --param preview failed ({c4}): {e4}");
            Assert.True(IsJsonObject(o4), "valid preview must emit a JSON object");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F25: legacy compat flags reject extras

    [Fact]
    public void QcFix20261230Cli_F25_LegacyCompatFlags_RejectTrailingArguments()
    {
        string dir = TempDir("CliF25");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            var cases = new List<(string Label, string[] Args)>
            {
                ("--selftest extra", new[] { "--selftest", "bogus", "--json" }),
                ("--ucodelist extra", new[] { "--ucodelist", romPath, "extra" }),
                ("--hii extra", new[] { "--hii", romPath, "extra" }),
                ("--imglist extra", new[] { "--imglist", romPath, "extra" }),
                ("--suppwhy extra", new[] { "--suppwhy", romPath, "q", "extra" }),
                ("--romsave extra", new[] { "--romsave", romPath, Path.Combine(dir, "o.rom"), "extra" }),
            };
            foreach (var c in cases)
            {
                var (code, stdout, err) = InvokeCli(c.Args);
                Assert.Equal(2, code);
                string combined = err + stdout;
                Assert.True(combined.Contains("Unexpected argument") || combined.Contains("Unknown option"),
                    $"{c.Label}: expected an argument rejection, got: {combined}");
            }

            // --selftest with no extra args still passes.
            var (okCode, _, okErr) = InvokeCli("--selftest");
            Assert.True(okCode == 0, $"--selftest failed: {okErr}");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F26: setup search option token

    [Fact]
    public void QcFix20261230Cli_F26_SetupSearch_UnknownOptionRefused()
    {
        string dir = TempDir("CliF26");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            var (code, stdout, err) = InvokeCli("setup", romPath, "search", "--bogus");
            Assert.Equal(2, code);
            Assert.Contains("Unknown option '--bogus' for 'setup search'", err);
            Assert.True(string.IsNullOrEmpty(stdout), "refused search must not print a result list: " + stdout);

            // A real query still works.
            var (okCode, okOut, _) = InvokeCli("setup", romPath, "search", "CFG");
            Assert.True(okCode == 0, "normal setup search failed");
            Assert.Contains("matching 'CFG'", okOut);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F27: empty inline patch rule

    [Fact]
    public void QcFix20261230Cli_F27_EmptyInlinePatchRule_Refused_AndNoOpLabelled()
    {
        string dir = TempDir("CliF27");
        try
        {
            byte[] rom = BuildPatternRom();
            string romPath = Path.Combine(dir, "pattern.rom");
            File.WriteAllBytes(romPath, rom);
            string outPath = Path.Combine(dir, "out.bin");

            var (c1, o1, _) = InvokeCli("patch", romPath, "-p", "", outPath, "--json");
            Assert.Equal(2, c1);
            Assert.Contains("non-empty patch rule", o1);
            Assert.False(File.Exists(outPath), "-p \"\" must not write an output file");

            var (c2, o2, _) = InvokeCli("patch", romPath, "--patch=", outPath, "--json");
            Assert.Equal(2, c2);
            Assert.Contains("non-empty patch rule", o2);
            Assert.False(File.Exists(outPath), "--patch= must not write an output file");

            // A real 0-hit patch is still a no-op success, but says clearly that nothing was written.
            var (c3, o3, _) = InvokeCli("patch", romPath, "-p", NoHitRule, outPath, "--json");
            Assert.Equal(0, c3);
            using var doc = JsonDocument.Parse(o3);
            Assert.True(doc.RootElement.GetProperty("noOp").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("outputWritten").GetBoolean());
            Assert.False(File.Exists(outPath), "0-hit no-op must not create the output file");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F28: re-applying / nothing-to-change is a no-op

    [Fact]
    public void QcFix20261230Cli_F28_NothingToChangeRecipe_IsNoOpSuccess()
    {
        string dir = TempDir("CliF28");
        try
        {
            // A ROM whose single FACP table already carries the requested OEM ID → the recipe returns
            // Success=false "already carry ... nothing to change"; the CLI must map it to a no-op (rc 0).
            byte[] facp = BuildAcpiTable("FACP", 0x30, "TEST", "TESTTBL", validChecksum: true, fill: 0x33);
            byte[] raw = FfRebuilder.BuildFfsFile(new Guid("12345678-1234-1234-1234-123456789ABC"), 0x01, facp);
            byte[] rom = BuildFv(0x4000, raw);
            string romPath = Path.Combine(dir, "acpi.rom");
            File.WriteAllBytes(romPath, rom);
            string outPath = Path.Combine(dir, "out.rom");

            var (code, stdout, err) = InvokeCli("recipes", romPath, "apply", "uefi.acpi-oem-ids",
                outPath, "--param", "OemId=TEST", "--yes", "--json");
            Assert.True(code == 0, $"already-applied recipe must exit 0 ({code}): {err} {stdout}");
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.True(root.GetProperty("noOp").GetBoolean());
            Assert.Equal(0, root.GetProperty("exitCode").GetInt32());
            Assert.False(File.Exists(outPath), "no-op must not write an output file");

            // Text mode is also a no-op success.
            var (tcode, tout, _) = InvokeCli("recipes", romPath, "apply", "uefi.acpi-oem-ids",
                outPath, "--param", "OemId=TEST", "--yes");
            Assert.Equal(0, tcode);
            Assert.Contains("no changes", tout);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- verify ACPI relocation false positive

    [Fact]
    public void QcFix20261230Cli_Verify_Acpi_RelocatedStockInvalidTable_IsNotRegression()
    {
        string dir = TempDir("CliAcpi");
        try
        {
            byte[] orig = BuildAcpiRom(relocate: false, mutateDmar: false, breakFacp: false);
            byte[] relocated = BuildAcpiRom(relocate: true, mutateDmar: false, breakFacp: false);
            string origPath = Path.Combine(dir, "orig.bin");
            string relocPath = Path.Combine(dir, "reloc.bin");
            File.WriteAllBytes(origPath, orig);
            File.WriteAllBytes(relocPath, relocated);

            // Relocating an unchanged stock-invalid table (DMAR) by a layout change must NOT be a regression.
            var (code, stdout, _) = InvokeCli("verify", origPath, relocPath, "--json");
            Assert.True(code == 0, $"relocated stock-invalid table must verify clean ({code}): {stdout}");
            using (var doc = JsonDocument.Parse(stdout))
            {
                var check = doc.RootElement.GetProperty("checks").EnumerateArray()
                    .First(c => c.GetProperty("name").GetString() == "ACPI Table Checksums");
                Assert.True(check.GetProperty("passed").GetBoolean(), check.GetProperty("detail").GetString() ?? "");
                Assert.Contains("0 regressions", check.GetProperty("detail").GetString() ?? "");
                Assert.Contains("stock unpopulated template", check.GetProperty("detail").GetString() ?? "");
            }

            // A modified stock-invalid table (same signature/length/OEM, bytes changed) IS a regression.
            byte[] modified = BuildAcpiRom(relocate: true, mutateDmar: true, breakFacp: false);
            string modifiedPath = Path.Combine(dir, "modified.bin");
            File.WriteAllBytes(modifiedPath, modified);
            var (mCode, mOut, _) = InvokeCli("verify", origPath, modifiedPath);
            Assert.Equal(2, mCode);
            Assert.Contains("[FAIL] ACPI Table Checksums: 1 ACPI checksum regression(s) introduced!", mOut);

            // Breaking a valid stock table (FACP) is also a regression.
            byte[] broken = BuildAcpiRom(relocate: true, mutateDmar: false, breakFacp: true);
            string brokenPath = Path.Combine(dir, "broken.bin");
            File.WriteAllBytes(brokenPath, broken);
            var (bCode, bOut, _) = InvokeCli("verify", origPath, brokenPath);
            Assert.Equal(2, bCode);
            Assert.Contains("[FAIL] ACPI Table Checksums: 1 ACPI checksum regression(s) introduced!", bOut);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] BuildPatternRom()
    {
        byte[] pe = new byte[64];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 }, 0, pe, 16, 8);
        byte[] ffs = FfRebuilder.BuildFfsFile(TargetGuid, 0x07, pe, 0x10, "Target", null, useDataChecksum: true);
        return BuildFv(0x4000, ffs);
    }

    private static byte[] BuildTinyFitTable()
    {
        byte[] fit = new byte[16];
        Encoding.ASCII.GetBytes("_FIT_   ").CopyTo(fit, 0);
        fit[8] = 1; // entry count = 1 (the header entry itself); type 0, C_V = 0
        return fit;
    }

    private static byte[] BuildAcpiTable(string signature, int length, string oemId, string oemTableId, bool validChecksum, byte fill)
    {
        byte[] t = new byte[length];
        Array.Fill(t, fill);
        Encoding.ASCII.GetBytes(signature.PadRight(4)).CopyTo(t, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(4, 4), (uint)length);
        t[8] = 2; // revision
        Encoding.ASCII.GetBytes(oemId.PadRight(6)).CopyTo(t, 10);
        Encoding.ASCII.GetBytes(oemTableId.PadRight(8)).CopyTo(t, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(24, 4), 1);
        Encoding.ASCII.GetBytes("TEST").CopyTo(t, 28);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(32, 4), 1);
        Checksums.FixSum8InPlace(t, 9);
        if (!validChecksum) t[9] ^= 0x01;
        return t;
    }

    /// <summary>
    /// Synthetic UEFI FV holding one RAW file with three ACPI tables: FACP (valid), DMAR (stock-unpopulated,
    /// checksum BAD), SLIC (stock-unpopulated, checksum BAD). <paramref name="relocate"/> inserts a filler FFS
    /// file before it (shifting every table), <paramref name="mutateDmar"/> edits a DMAR payload byte and
    /// <paramref name="breakFacp"/> edits a FACP payload byte so its checksum goes bad.
    /// </summary>
    private static byte[] BuildAcpiRom(bool relocate, bool mutateDmar, bool breakFacp)
    {
        byte[] facp = BuildAcpiTable("FACP", 0x30, "TEST", "TESTTBL", validChecksum: true, fill: 0x33);
        byte[] dmar = BuildAcpiTable("DMAR", 0x30, "TEST", "DMARTBL", validChecksum: false, fill: 0x44);
        byte[] slic = BuildAcpiTable("SLIC", 0x30, "TEST", "SLICTBL", validChecksum: false, fill: 0x55);
        if (breakFacp) facp[0x2F] ^= 0xFF;
        if (mutateDmar) dmar[0x2F] ^= 0xFF;

        byte[] payload = facp.Concat(dmar).Concat(slic).ToArray();
        byte[] raw = FfRebuilder.BuildFfsFile(new Guid("12345678-1234-1234-1234-123456789ABC"), 0x01, payload, useDataChecksum: false);
        if (!relocate) return BuildFv(0x4000, raw);

        byte[] fillerBody = new byte[0x100];
        Array.Fill(fillerBody, (byte)0x5A);
        byte[] filler = FfRebuilder.BuildFfsFile(new Guid("22345678-1234-1234-1234-123456789ABC"), 0x01, fillerBody, useDataChecksum: false);
        return BuildFv(0x4000, filler, raw);
    }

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
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x32, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0);
        fv[0x36] = 0;
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x40, 4), 0);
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

    /// <summary>IFD v2 with FD @0..0xFFF, Intel ME (IC) @0x1000..0xFFFF and a BIOS region FV @0x10000..0x3FFFF.</summary>
    private static byte[] BuildIfdMeFvRom()
    {
        byte[] spi = new byte[0x40000];
        spi.AsSpan().Fill(0xFF);
        BinaryCursor.WriteU32LE(spi, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(spi, 0x14, 0x00040003u);
        BinaryCursor.WriteU32LE(spi, 0x18, 0x04100208u);
        for (int i = 0; i < 12; i++) BinaryCursor.WriteU32LE(spi, 0x40 + i * 4, 0x00007FFFu);
        BinaryCursor.WriteU32LE(spi, 0x40, 0x00000000u);
        BinaryCursor.WriteU32LE(spi, 0x44, (0x003Fu << 16) | 0x0010u);
        BinaryCursor.WriteU32LE(spi, 0x48, (0x000Fu << 16) | 0x0001u);
        BinaryCursor.WriteU32LE(spi, 0x80, (0x002u << 20) | (0x003u << 8) | 0x00u);

        new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(spi, 0x10010);
        BinaryCursor.WriteU64LE(spi, 0x10020, 0x30000UL);
        Encoding.ASCII.GetBytes("_FVH").CopyTo(spi, 0x10028);
        BinaryCursor.WriteU32LE(spi, 0x1002C, 0x00000800u);
        BinaryCursor.WriteU16LE(spi, 0x10030, 0x0048);
        spi[0x10037] = 0x02;
        BinaryCursor.WriteU32LE(spi, 0x10038, 0x30);
        BinaryCursor.WriteU32LE(spi, 0x1003C, 0x1000);
        Checksums.FixSum16LEInPlace(spi.AsSpan(0x10000, 0x48), 0x32);
        return spi;
    }

    private static bool IsJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (!t.StartsWith("{", StringComparison.Ordinal) || !t.EndsWith("}", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(t);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private static string TempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"BiosStudio_{prefix}_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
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
