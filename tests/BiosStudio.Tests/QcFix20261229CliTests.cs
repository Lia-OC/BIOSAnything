using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiosStudio.Cli;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Tests;

/// <summary>
/// CLI QC fix tests (2026-12-29): guards, backup/JSON semantics, argument validation, SMBIOS pool scanning,
/// legacy boot-block zone alignment and the exit-code contract.
/// </summary>
public sealed class QcFix20261229CliTests
{
    private static readonly Guid TargetGuid = new("AAAAAAAA-1111-2222-3333-444444444444");
    private static readonly string PatchRule = $"{TargetGuid} 10 P:1122334455667788:1122334455667799";

    // ---------------------------------------------------------------- F1: ucode swap backup + in-place guard

    [Fact]
    public void F1_UcodeSwap_BackupIsTarget_AndInPlaceRefused()
    {
        string dir = TempDir("CliF1");
        try
        {
            string target = Path.Combine(dir, "target.bin");
            string donor = Path.Combine(dir, "donor.bin");
            string outPath = Path.Combine(dir, "out.bin");
            File.WriteAllBytes(target, BuildUcodeRom(0x000000F4));
            File.WriteAllBytes(donor, BuildUcodeRom(0x000000F5));
            byte[] targetBytes = File.ReadAllBytes(target);

            var (code, stdout, err) = InvokeCli("ucode", target, "swap", donor, outPath, "--yes", "--json");
            Assert.True(code == 0, $"ucode swap failed ({code}): {err} {stdout}");
            Assert.True(File.Exists(outPath + ".orig.bak"), "backup must be created");
            Assert.SequenceEqual<byte>(targetBytes, File.ReadAllBytes(outPath + ".orig.bak"),
                "F1: the rollback backup must be the TARGET ROM, not the donor");
            Assert.False(File.ReadAllBytes(outPath).AsSpan().SequenceEqual(targetBytes), "swap output must differ from target");

            // In-place output must be refused without --force (used to compare against the donor and pass).
            var (inCode, inOut, _) = InvokeCli("ucode", target, "swap", donor, target, "--yes", "--json");
            Assert.Equal(2, inCode);
            Assert.True(IsJsonObject(inOut), "refusal must be a JSON document: " + inOut);
            Assert.SequenceEqual<byte>(targetBytes, File.ReadAllBytes(target), "refused in-place swap must not modify the input");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F2: backup failure in --json mode

    [Fact]
    public void F2_JsonBackupFailure_SingleDocumentAndRefusesUnlessForce()
    {
        string dir = TempDir("CliF2");
        try
        {
            string rom = Path.Combine(dir, "rom.bin");
            string outPath = Path.Combine(dir, "out.bin");
            File.WriteAllBytes(rom, BuildPatternRom());
            Directory.CreateDirectory(outPath + ".orig.bak"); // blocked backup target

            var (code, stdout, _) = InvokeCli("patch", rom, "-p", PatchRule, outPath, "--json");
            Assert.Equal(2, code);
            Assert.True(IsJsonObject(stdout), "stdout must be exactly one JSON document: " + stdout);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.Contains("backup NOT created", doc.RootElement.GetProperty("error").GetString() ?? "");
            }
            Assert.False(File.Exists(outPath), "rc=2 backup failure must not write the output");

            var (forceCode, forceOut, forceErr) = InvokeCli("patch", rom, "-p", PatchRule, outPath, "--json", "--force");
            Assert.Equal(0, forceCode);
            Assert.True(IsJsonObject(forceOut), "force path must be one JSON document: " + forceOut);
            using (var doc = JsonDocument.Parse(forceOut))
            {
                Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("backupError").ValueKind);
            }
            Assert.True(File.Exists(outPath));
            Assert.Contains("backup NOT created", forceErr);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F3 / F4: patch argument parsing

    [Fact]
    public void F3_UnknownPatchSwitch_IsRefusedNotUsedAsOutputPath()
    {
        string dir = TempDir("CliF3");
        try
        {
            string rom = Path.Combine(dir, "rom.bin");
            File.WriteAllBytes(rom, BuildPatternRom());
            var (code, _, err) = InvokeCliInDir(dir, "patch", rom, "-p", PatchRule, "--dryrun");
            Assert.Equal(2, code);
            Assert.Contains("Unknown option '--dryrun'", err);
            Assert.False(File.Exists(Path.Combine(dir, "--dryrun")), "a mistyped switch must never become an output file");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public void F4_PatchInlineRerun_OverwritesExistingOutput()
    {
        string dir = TempDir("CliF4");
        try
        {
            string rom = Path.Combine(dir, "rom.bin");
            string outPath = Path.Combine(dir, "out.bin");
            File.WriteAllBytes(rom, BuildPatternRom());

            var (c1, _, e1) = InvokeCli("patch", rom, "-p", PatchRule, outPath, "--yes");
            Assert.True(c1 == 0, $"first run failed: {e1}");
            byte[] first = File.ReadAllBytes(outPath);

            var (c2, _, e2) = InvokeCli("patch", rom, "-p", PatchRule, outPath, "--yes");
            Assert.True(c2 == 0, $"second run failed: {e2}");
            Assert.DoesNotContain("[PARSE ERROR]", e2);
            Assert.True(File.Exists(outPath));
            Assert.SequenceEqual<byte>(first, File.ReadAllBytes(outPath), "re-run must overwrite the same patched output");

            // A binary output that also exists must never be parsed as a patch spec when inline rules are used.
            var (c3, _, e3) = InvokeCli("patch", rom, "-p", PatchRule, outPath);
            Assert.Equal(0, c3);
            Assert.DoesNotContain("not a text patch spec", e3);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F5: setup why --json DTO

    [Fact]
    public void F5_SetupWhyJson_IsSerializableAndProjected()
    {
        string dir = TempDir("CliF5");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);

            var (code, stdout, err) = InvokeCli("setup", romPath, "why", "--json");
            Assert.True(code == 0, $"setup why --json failed ({code}): {err}");
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    Assert.True(item.TryGetProperty("suppressions", out var supp), "suppressions property missing");
                    Assert.Equal(JsonValueKind.Array, supp.ValueKind);
                    foreach (var s in supp.EnumerateArray())
                    {
                        Assert.True(s.TryGetProperty("conditionSummary", out _));
                        Assert.False(s.TryGetProperty("engineTag", out _), "engine tags must not be serialized");
                    }
                }
            }

            string qid = FirstSearchHitId(romPath, "CFG Lock");
            Assert.True(!string.IsNullOrEmpty(qid), "synthetic Aptio ROM must expose CFG Lock");
            var (oneCode, oneOut, oneErr) = InvokeCli("setup", romPath, "why", qid, "--json");
            Assert.True(oneCode == 0, $"setup why <qid> --json failed ({oneCode}): {oneErr}");
            using (var doc = JsonDocument.Parse(oneOut))
            {
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("suppressions").ValueKind);
            }
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F6 / F7: tables options + SMBIOS pool

    [Fact]
    public void F6_TablesMalformedOptions_AreRejectedWithRc2()
    {
        string dir = TempDir("CliF6");
        try
        {
            string rom = Path.Combine(dir, "rom.bin");
            File.WriteAllBytes(rom, BuildPatternRom());

            var (c1, o1, e1) = InvokeCli("tables", rom, "acpi", "--extract", "abc", Path.Combine(dir, "t1.bin"), "--json");
            Assert.Equal(2, c1);
            Assert.True(IsJsonObject(o1));
            Assert.False(File.Exists(Path.Combine(dir, "t1.bin")));

            var (c2, o2, _) = InvokeCli("tables", rom, "acpi", "--extract", "0", "--json");
            Assert.Equal(2, c2);
            Assert.True(IsJsonObject(o2));

            var (c3, o3, _) = InvokeCli("tables", rom, "acpi", "--patch-oem", "zz", "AMI", Path.Combine(dir, "t3.bin"), "--json");
            Assert.Equal(2, c3);
            Assert.True(IsJsonObject(o3));

            var (c4, o4, _) = InvokeCli("tables", rom, "dmi", "--edit-dmi", "xx", "Manufacturer", "FOO", Path.Combine(dir, "t4.bin"), "--json");
            Assert.Equal(2, c4);
            Assert.True(IsJsonObject(o4));

            var (c5, o5, _) = InvokeCli("tables", rom, "oprom", "--extract", "abc", Path.Combine(dir, "t5.bin"), "--json");
            Assert.Equal(2, c5);
            Assert.True(IsJsonObject(o5));
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public void F7_SmbiosStructurePool_FoundAndEditable()
    {
        string dir = TempDir("CliF7");
        try
        {
            byte[] rom = BuildSmbiosPoolRom();
            string romPath = Path.Combine(dir, "dmi.rom");
            string outPath = Path.Combine(dir, "dmi_out.rom");
            File.WriteAllBytes(romPath, rom);

            var (code, stdout, err) = InvokeCli("tables", romPath, "dmi", "--json");
            Assert.True(code == 0, $"tables dmi failed ({code}): {err}");
            using (var doc = JsonDocument.Parse(stdout))
            {
                var structures = doc.RootElement.GetProperty("structures");
                Assert.True(structures.GetArrayLength() >= 4, "raw SMBIOS structure pool must be detected: " + stdout);
                bool sawVendor = false;
                foreach (var s in structures.EnumerateArray())
                {
                    var st = s.GetProperty("struct");
                    if (st.GetProperty("type").GetInt32() == 0 &&
                        st.GetProperty("fields").TryGetProperty("Vendor", out var v) && v.GetString() == "TestVendor")
                        sawVendor = true;
                }
                Assert.True(sawVendor, "Type 0 vendor string missing from scanned pool");
            }

            var (editCode, editOut, editErr) = InvokeCli("tables", romPath, "dmi", "--edit-dmi", "1", "Manufacturer", "ACME", outPath, "--yes", "--json");
            Assert.True(editCode == 0, $"tables --edit-dmi failed ({editCode}): {editErr} {editOut}");
            Assert.True(File.Exists(outPath));
            var (readCode, readOut, _) = InvokeCli("tables", outPath, "dmi", "--json");
            Assert.Equal(0, readCode);
            Assert.Contains("ACME", readOut);

            // Compressed-table in-place edits print a clear refusal (rc 2) instead of a dead option.
            byte[] fvRom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string fvPath = Path.Combine(dir, "fv.rom");
            File.WriteAllBytes(fvPath, fvRom);
            var (poCode, poOut, _) = InvokeCli("tables", fvPath, "acpi", "--patch-oem", "0", "NEWID", Path.Combine(dir, "po.bin"), "--json");
            Assert.True(poCode == 1 || poCode == 2, $"unexpected patch-oem exit {poCode}");
            Assert.True(IsJsonObject(poOut));
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F8: raw output guard + parent dirs

    [Fact]
    public void F8_ExtractRefusesInPlace_AndCreatesParentDirectories()
    {
        string dir = TempDir("CliF8");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string romPath = Path.Combine(dir, "simple.rom");
            File.WriteAllBytes(romPath, rom);
            var (_, treeOut, _) = InvokeCli("tree", romPath);
            var m = Regex.Match(treeOut, @"\[FfsFile\][^(]*\(([^)]+)\)");
            Assert.True(m.Success, "tree must list a file node: " + treeOut);
            string id = m.Groups[1].Value;

            var (code, stdout, _) = InvokeCli("extract", romPath, id, romPath, "--json");
            Assert.Equal(2, code);
            Assert.True(IsJsonObject(stdout));
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(romPath), "refused in-place extract must not destroy the ROM");

            string nested = Path.Combine(dir, "a", "b", "payload.bin");
            var (okCode, _, okErr) = InvokeCli("extract", romPath, id, nested);
            Assert.True(okCode == 0, $"nested extract failed: {okErr}");
            Assert.True(File.Exists(nested), "parent directories must be created for the output file");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F9: security --unlock-ifd guarded

    [Fact]
    public void F9_SecurityUnlockIfd_UsesGuardBackupAndRefusesInPlace()
    {
        string dir = TempDir("CliF9");
        try
        {
            byte[] rom = BuildIfdMeFvRom();
            string romPath = Path.Combine(dir, "ifd.bin");
            string outPath = Path.Combine(dir, "unlocked.bin");
            File.WriteAllBytes(romPath, rom);

            var (blockedCode, blockedOut, _) = InvokeCli("security", romPath, "--unlock-ifd", outPath, "--json");
            Assert.Equal(2, blockedCode);
            Assert.True(IsJsonObject(blockedOut));
            Assert.False(File.Exists(outPath), "blocked unlock must not write output");

            var (okCode, okOut, okErr) = InvokeCli("security", romPath, "--unlock-ifd", outPath, "--allow-protected-regions", "--yes");
            Assert.True(okCode == 0, $"guarded unlock failed ({okCode}): {okErr} {okOut}");
            Assert.True(File.Exists(outPath));
            Assert.True(File.Exists(outPath + ".orig.bak"), "unlock must create the rollback backup");
            Assert.True(IntelFlashDescriptor.TryParse(File.ReadAllBytes(outPath), out var ifd) && ifd!.IsHostAccessUnlocked,
                "output IFD host access must be unlocked");

            var (inPlaceCode, _, _) = InvokeCli("security", romPath, "--unlock-ifd", romPath, "--allow-protected-regions", "--yes", "--json");
            Assert.Equal(2, inPlaceCode);
            Assert.SequenceEqual<byte>(rom, File.ReadAllBytes(romPath), "in-place unlock without --force must be refused");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F10: legacy boot-block zone + flag coherence

    [Fact]
    public void F10_LegacyBootBlockZone_Is128K_AndForceAloneDoesNotBypassGuard()
    {
        // Core zone alignment: AMIEBBLK in the top 128 KB → zone covers 0x1E0000..0x200000 (engine range), not 64 KB.
        byte[] payload = new byte[0x200000];
        Array.Fill(payload, (byte)0xFF);
        Encoding.ASCII.GetBytes("AMIEBBLK").CopyTo(payload, 0x1F0000);
        var sec = new SecurityReport();
        sec.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "Legacy BootBlock", Offset = 0x1F0000, Length = 0x10000,
            Severity = SecuritySeverity.Danger, Reason = "boot block",
        });
        var zones = BiosSafetyGate.BuildZones(payload, null, sec, null, FirmwareFamily.LegacyAmiBios8);
        var bb = zones.FirstOrDefault(z => z.Kind == SafetyZoneKind.LegacyBootBlock);
        Assert.NotNull(bb);
        Assert.Equal(0x1E0000, bb!.Offset);
        Assert.Equal(0x20000, bb.Length);

        var early = BiosSafetyGate.Evaluate(payload, null, sec, new List<SafetyEdit> { new(0x1E0010, 2, "bootblock poke") }, null, FirmwareFamily.LegacyAmiBios8);
        Assert.Equal(SafetyGateVerdict.Blocked, early.Verdict);

        // CLI flag coherence: --force alone must not open a blocked region; --allow-protected-regions does.
        string dir = TempDir("CliF10");
        try
        {
            byte[] rom = BuildPatternRom(fileType: 0x03); // BootBlock FV
            string romPath = Path.Combine(dir, "boot.rom");
            File.WriteAllBytes(romPath, rom);

            var (forceCode, _, forceErr) = InvokeCli("patch", romPath, "-p", PatchRule, Path.Combine(dir, "f.bin"), "--yes", "--force");
            Assert.Equal(2, forceCode);
            Assert.Contains("protected-region write guard BLOCKED", forceErr);
            Assert.False(File.Exists(Path.Combine(dir, "f.bin")));

            var (allowCode, allowOut, allowErr) = InvokeCli("patch", romPath, "-p", PatchRule, Path.Combine(dir, "a.bin"), "--yes", "--allow-protected-regions");
            Assert.True(allowCode == 0, $"--allow-protected-regions apply failed ({allowCode}): {allowErr} {allowOut}");
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F11 / F14 / F18: JSON contract + exit codes

    [Fact]
    public void F11_F14_JsonModesAlwaysEmitSingleValidDocument_OnRefusalsAndSuccessPaths()
    {
        string dir = TempDir("CliF11");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string romPath = Path.Combine(dir, "simple.rom");
            File.WriteAllBytes(romPath, rom);

            var refusalCases = new[]
            {
                new[] { "bogus", "--json" },
                new[] { "inspect", Path.Combine(dir, "missing.bin"), "--json" },
                new[] { "inspect", romPath, "--bogus", "--json" },
                new[] { "tree", Path.Combine(dir, "missing.bin"), "--json" },
                new[] { "security", romPath, "--unlock-ifd", Path.Combine(dir, "u.bin"), "--json" },
                new[] { "tables", romPath, "acpi", "--extract", "abc", Path.Combine(dir, "t.bin"), "--json" },
                new[] { "verify", romPath, romPath, "--by_module", "--json" },
                new[] { "insert", romPath, "nope", romPath, Path.Combine(dir, "i.bin"), "--guid", "BAD", "--json" },
                new[] { "patch", romPath, "-p", PatchRule, "--dryrun", "--json" },
            };
            foreach (var args in refusalCases)
            {
                var (code, stdout, _) = InvokeCli(args);
                Assert.True(code != 0, $"expected non-zero exit for '{string.Join(" ", args)}'");
                Assert.True(IsJsonObject(stdout), $"expected one JSON failure document for '{string.Join(" ", args)}': got '{stdout}'");
                using var doc = JsonDocument.Parse(stdout);
                Assert.False(doc.RootElement.GetProperty("success").GetBoolean(), $"failure doc must carry success=false: {stdout}");
            }

            // F14: zero-hit patch success is JSON, not a sentence.
            var (phCode, phOut, _) = InvokeCli("patch", romPath, "-p", "00000000-0000-0000-0000-000000000000 10 P:DEADBEEF:DEADBEEF", Path.Combine(dir, "nohit.bin"), "--json");
            Assert.Equal(0, phCode);
            using (var doc = JsonDocument.Parse(phOut))
            {
                Assert.True(doc.RootElement.GetProperty("noOp").GetBoolean());
                Assert.Equal(0, doc.RootElement.GetProperty("hits").GetInt32());
            }

            // F14: export-setupvar with --json emits a JSON summary document.
            byte[] aptio = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string aptioPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(aptioPath, aptio);
            var (exCode, exOut, exErr) = InvokeCli("setup", aptioPath, "export-setupvar", "--out", Path.Combine(dir, "vars.json"), "--json");
            Assert.True(exCode == 0, $"export-setupvar failed: {exErr}");
            using (var doc = JsonDocument.Parse(exOut))
            {
                Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("exported").GetInt32() > 0);
                Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
            }

            // F18: exit-code contract documented in --help; incompatible pack is a policy refusal (rc 2).
            var (helpCode, helpOut, _) = InvokeCli("--help");
            Assert.Equal(0, helpCode);
            Assert.Contains("Exit Codes:", helpOut);
            Assert.Contains("blocked/refused", helpOut);
            var (packsCode, packsOut, _) = InvokeCli("patch", "packs", aptioPath, "--json");
            Assert.Equal(0, packsCode);
            string? incompatId = null;
            using (var packsDoc = JsonDocument.Parse(packsOut))
            {
                foreach (var p in packsDoc.RootElement.EnumerateArray())
                {
                    if (string.Equals(p.GetProperty("compatibility").GetString(), "Incompatible", StringComparison.OrdinalIgnoreCase))
                    {
                        incompatId = p.GetProperty("id").GetString();
                        break;
                    }
                }
            }
            Assert.True(!string.IsNullOrEmpty(incompatId), "a built-in pack must be incompatible with the synthetic Aptio image");
            var (packCode, packOut, _) = InvokeCli("patch", aptioPath, incompatId!, Path.Combine(dir, "pack.bin"), "--json");
            Assert.Equal(2, packCode, $"pack rc={packCode} out={packOut}");
            Assert.True(IsJsonObject(packOut));
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F12 / F16: setup value validation

    [Fact]
    public void F12_F16_SetupSetDefault_DomainValidated_AndSetAccessRejectsNumeric()
    {
        string dir = TempDir("CliF12");
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(dir, "aptio.rom");
            File.WriteAllBytes(romPath, rom);
            string qid = FirstSearchHitId(romPath, "CFG Lock");
            Assert.True(!string.IsNullOrEmpty(qid));

            string outPath = Path.Combine(dir, "sd.bin");
            var (badCode, badOut, badErr) = InvokeCli("setup", romPath, "set-default", qid, "optimal", "999", outPath, "--yes", "--json");
            Assert.Equal(1, badCode);
            Assert.True(IsJsonObject(badOut), "value rejection must be JSON: " + badOut);
            Assert.Contains("not an allowed option", badOut);
            Assert.False(File.Exists(outPath));

            var (negCode, _, negErr) = InvokeCli("setup", romPath, "set-default", qid, "optimal", "-5", outPath, "--yes");
            Assert.Equal(1, negCode);
            Assert.Contains("not an allowed option", negErr);

            // Valid option label text still resolves.
            var (okCode, _, okErr) = InvokeCli("setup", romPath, "set-default", qid, "optimal", "Disabled", outPath, "--yes");
            Assert.True(okCode == 0, $"valid option label should be accepted: {okErr}");

            var (accCode, _, accErr) = InvokeCli("setup", romPath, "set-access", qid, "7", Path.Combine(dir, "sa.bin"));
            Assert.Equal(1, accCode);
            Assert.Contains("Invalid access level '7'", accErr);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- F13 / F15 / F17

    [Fact]
    public void F13_F15_InsertRejectsBadGuidAndType_AndTreeRejectsBadOptions()
    {
        string dir = TempDir("CliF13");
        try
        {
            byte[] rom = BuildPatternRom();
            string romPath = Path.Combine(dir, "simple.rom");
            File.WriteAllBytes(romPath, rom);
            string payload = Path.Combine(dir, "payload.bin");
            File.WriteAllBytes(payload, Enumerable.Repeat((byte)0x5A, 48).ToArray());

            var (_, treeOut, _) = InvokeCli("tree", romPath);
            var fv = Regex.Match(treeOut, @"\[FirmwareVolume\][^(]*\(([^)]+)\)");
            Assert.True(fv.Success, "tree output missing FV node: " + treeOut);

            string outA = Path.Combine(dir, "ins_a.bin");
            var (guidCode, guidOut, guidErr) = InvokeCli("insert", romPath, fv.Groups[1].Value, payload, outA, "--guid", "NOT-A-GUID", "--type", "RAW", "--yes", "--json");
            Assert.Equal(2, guidCode);
            Assert.True(IsJsonObject(guidOut));
            Assert.Contains("valid GUID", guidOut);
            Assert.False(File.Exists(outA));

            var (typeCode, typeOut, typeErr) = InvokeCli("insert", romPath, fv.Groups[1].Value, payload, outA, "--guid", "11111111-2222-3333-4444-555555555555", "--type", "BOGUS", "--yes", "--json");
            Assert.Equal(2, typeCode);
            Assert.True(IsJsonObject(typeOut));
            Assert.Contains("Invalid --type", typeOut);

            var (d1, d1Out, _) = InvokeCli("tree", romPath, "--depth", "abc", "--json");
            Assert.Equal(2, d1);
            Assert.True(IsJsonObject(d1Out));
            var (d2, _, _) = InvokeCli("tree", romPath, "--depth", "-1");
            Assert.Equal(2, d2);
            var (f1, _, _) = InvokeCli("tree", romPath, "--filter");
            Assert.Equal(2, f1);
            var (mtCode, mtOut, mtErr) = InvokeCli("inspect", romPath, "--mt=4", "--json");
            Assert.Equal(0, mtCode, $"inspect --mt=4 rc={mtCode} err={mtErr} out={mtOut}");
            Assert.True(IsJsonObject(mtOut));
            var (fsCode, fsOut, fsErr) = InvokeCli("tree", romPath, "free-space", "--json");
            Assert.Equal(0, fsCode, $"tree free-space rc={fsCode} err={fsErr} out={fsOut}");
            Assert.True(IsJsonObject(fsOut) || fsOut.TrimStart().StartsWith("[", StringComparison.Ordinal));

            // F17: --by-module text output is formatted, not anonymous-object ToString().
            string patched = Path.Combine(dir, "patched.bin");
            var (pCode, pOut, pErr) = InvokeCli("patch", romPath, "-p", PatchRule, patched, "--yes");
            Assert.True(pCode == 0, $"patch failed: {pErr}");
            Assert.True(File.Exists(patched), $"patch wrote nothing: out={pOut} err={pErr}");
            var (vCode, vOut, vErr) = InvokeCli("verify", romPath, patched, "--by-module");
            Assert.Equal(0, vCode, $"verify rc={vCode} err={vErr} out={vOut}");
            Assert.Contains("  - [", vOut);
            Assert.DoesNotContain("{ Kind =", vOut);
        }
        finally { TryDelete(dir); }
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] BuildPatternRom(byte fileType = 0x07)
    {
        byte[] pe = new byte[64];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 }, 0, pe, 16, 8);
        byte[] ffs = FfRebuilder.BuildFfsFile(TargetGuid, fileType, pe, 0x10, "Target", null, useDataChecksum: true);
        return BuildFv(0x4000, ffs);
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

    private static byte[] BuildUcodeRom(uint revision)
    {
        byte[] ucode = new byte[2048];
        BinaryCursor.WriteU32LE(ucode, 0x00, 1);
        BinaryCursor.WriteU32LE(ucode, 0x04, revision);
        BinaryCursor.WriteU32LE(ucode, 0x08, 0x08152024);
        BinaryCursor.WriteU32LE(ucode, 0x0C, 0x000906EA);
        BinaryCursor.WriteU32LE(ucode, 0x14, 1);
        BinaryCursor.WriteU32LE(ucode, 0x18, 0x22);
        BinaryCursor.WriteU32LE(ucode, 0x1C, 2000);
        BinaryCursor.WriteU32LE(ucode, 0x20, 2048);
        uint sum = Checksums.Sum32LE(ucode);
        BinaryCursor.WriteU32LE(ucode, 0x10, unchecked(0u - sum));

        byte[] rom = new byte[0x10000];
        Array.Fill(rom, (byte)0xFF);
        new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(rom, 0x10);
        BinaryCursor.WriteU64LE(rom, 0x20, (ulong)rom.Length);
        Encoding.ASCII.GetBytes("_FVH").CopyTo(rom, 0x28);
        BinaryCursor.WriteU32LE(rom, 0x2C, 0x00000800u);
        BinaryCursor.WriteU16LE(rom, 0x30, 0x0048);
        rom[0x37] = 0x02;
        BinaryCursor.WriteU32LE(rom, 0x38, 0x10);
        BinaryCursor.WriteU32LE(rom, 0x3C, 0x1000);
        Checksums.FixSum16LEInPlace(rom.AsSpan(0, 0x48), 0x32);

        int ffsOff = 0x48;
        int ffsSize = 24 + ucode.Length;
        new Guid("17088572-377F-44EF-8F4E-B09FFF46A070").ToByteArray().CopyTo(rom, ffsOff);
        rom[ffsOff + 0x11] = 0xAA;
        rom[ffsOff + 0x12] = 0x01; // RAW
        rom[ffsOff + 0x13] = 0x00;
        BinaryCursor.WriteU24LE(rom, ffsOff + 0x14, ffsSize);
        rom[ffsOff + 0x17] = 0xF8;
        byte hdrSum = 0;
        for (int i = 0; i < 24; i++)
            if (i != 0x10 && i != 0x11 && i != 0x17) hdrSum += rom[ffsOff + i];
        rom[ffsOff + 0x10] = (byte)(0x100 - hdrSum);
        Buffer.BlockCopy(ucode, 0, rom, ffsOff + 24, ucode.Length);
        return rom;
    }

    /// <summary>Raw SMBIOS structure pool (Types 0,1,2,3,127) embedded in a RAW FFS file inside a synthetic FV.</summary>
    private static byte[] BuildSmbiosPoolRom()
    {
        using var ms = new MemoryStream();
        void WriteStruct(byte type, ushort handle, byte fmtLen, Action<byte[]>? fillFields, params string[] strings)
        {
            byte[] fmt = new byte[fmtLen];
            fmt[0] = type; fmt[1] = fmtLen;
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), handle);
            fillFields?.Invoke(fmt);
            ms.Write(fmt, 0, fmt.Length);
            foreach (var s in strings) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); ms.WriteByte(0); }
            if (strings.Length == 0) ms.WriteByte(0);
            ms.WriteByte(0);
        }

        WriteStruct(0, 0, 0x12, f => { f[0x04] = 1; f[0x05] = 2; f[0x08] = 3; }, "TestVendor", "TestBIOS", "01/01/2024");
        WriteStruct(1, 1, 0x1B, f => { f[0x04] = 1; f[0x05] = 2; }, "TestMaker", "TestProduct");
        WriteStruct(2, 2, 0x0F, f => { f[0x04] = 1; f[0x05] = 2; }, "BoardMaker", "Board");
        WriteStruct(3, 3, 0x15, null, "ChassisMaker", "Chassis");
        WriteStruct(127, 0xFFFF, 4, null);

        byte[] pool = ms.ToArray();
        byte[] rawFfs = FfRebuilder.BuildFfsFile(new Guid("BBBBBBBB-2222-3333-4444-555555555555"), 0x01, pool, 0x19, null);
        return BuildFv(0x4000, rawFfs);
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

    private static string FirstSearchHitId(string romPath, string query)
    {
        var (code, stdout, _) = InvokeCli("setup", romPath, "search", query, "--json");
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return "";
        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return "";
        return doc.RootElement[0].GetProperty("id").GetString() ?? "";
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

    private static (int ExitCode, string StdOut, string StdErr) InvokeCliInDir(string cwd, params string[] args)
    {
        string? origCwd = null;
        try
        {
            origCwd = Directory.GetCurrentDirectory();
            Directory.SetCurrentDirectory(cwd);
            return InvokeCli(args);
        }
        finally
        {
            if (origCwd != null) Directory.SetCurrentDirectory(origCwd);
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
