using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiosStudio.Cli;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;

namespace BiosStudio.Tests;

/// <summary>
/// QC2-006 regression tests: every CLI command that writes a firmware image must go through the guarded write path
/// (protected-region guard → risk confirmation --yes → rebuild → post-write verifier → WriteBuildResult), not just
/// `patch` and `recipes apply`. Before the fix `setup set-default/unhide/set-access/rename`, `insert`, `delete`,
/// `replace`, `ucode swap`, `me --replace-me/--set-hap` rebuilt and wrote the ROM with no guard, no --yes policy
/// check and no post-write verification.
/// </summary>
public sealed class QcFixCliTests
{
    // ---------------------------------------------------------------- setup edits (default-rewrite + structural)

    [Fact]
    public void Cli_SetupSetDefault_RequiresYes_ThenVerifiesWithReport()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_QcCliSetup_", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
            string romPath = Path.Combine(tmpDir, "aptio.rom");
            string outPath = Path.Combine(tmpDir, "aptio_sd.rom");
            File.WriteAllBytes(romPath, rom);

            string qid = FirstSearchHitId(romPath, "CFG Lock");
            Assert.True(!string.IsNullOrEmpty(qid), "synthetic Aptio ROM must expose a 'CFG Lock' setup question");

            // 1) `setup set-default` rewrites the SetupData record / NVRAM dual-sync defaults → confirmation required.
            var (code, _, err) = InvokeCli("setup", romPath, "set-default", qid, "optimal", "0", outPath);
            Assert.Equal(2, code, "set-default without --yes must be refused (exit 2)");
            Assert.Contains("--yes", err);
            Assert.Contains("default-rewrite", err);
            Assert.False(File.Exists(outPath), "unconfirmed set-default must not write an output file");

            // 2) With --yes → guarded apply: write report + intended-range coverage + backup.
            var (okCode, okOut, okErr) = InvokeCli("setup", romPath, "set-default", qid, "optimal", "0", outPath, "--yes");
            Assert.True(okCode == 0, $"set-default --yes failed ({okCode}): {okErr} {okOut}");
            Assert.True(File.Exists(outPath), "confirmed set-default must write the output ROM");
            Assert.Contains("POST-WRITE VERIFICATION REPORT", okOut);
            Assert.Contains("intended-range coverage", okOut);
            Assert.Contains("Result: PASS", okOut);
            Assert.True(File.Exists(outPath + ".orig.bak"), "backup-on-write must create <out>.orig.bak");
            Assert.True(new FileInfo(outPath).Length == rom.Length, "output size must be preserved");

            // 3) `setup rename` is a Setup IFR/String rewrite → also goes through the guarded path: either it is refused
            //    for confirmation (exit 2) or it writes with the post-write verifier report. Never a silent rebuild.
            var (renCode, renOut, renErr) = InvokeCli("setup", romPath, "rename", qid, "CFG Lck", outPath + ".ren");
            if (renCode == 0)
            {
                Assert.Contains("POST-WRITE VERIFICATION REPORT", renOut);
                Assert.Contains("Result: PASS", renOut);
                Assert.True(File.Exists(outPath + ".ren.orig.bak"), "rename must still run through WriteBuildResult (backup + report)");
            }
            else
            {
                Assert.Equal(2, renCode, $"unexpected rename exit {renCode}: out={renOut} err={renErr}");
                Assert.True(renErr.Contains("--yes") || renErr.Contains("protected-region"), renErr);
                Assert.False(File.Exists(outPath + ".ren"), "refused rename must not write an output file");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- replace / insert / delete

    [Fact]
    public void Cli_Replace_ModifiedPayload_RequiresYes_ThenVerifies()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_QcCliReplace_", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string romPath = Path.Combine(tmpDir, "simple.rom");
            File.WriteAllBytes(romPath, rom);

            var (treeCode, treeOut, treeErr) = InvokeCli("tree", romPath);
            Assert.True(treeCode == 0, $"tree failed: {treeErr}");
            var fileNode = Regex.Match(treeOut, @"\[FfsFile\][^(]*\(([^)]+)\)");
            Assert.True(fileNode.Success, "tree output did not list an FfsFile node: " + treeOut);
            string id = fileNode.Groups[1].Value;

            string payloadPath = Path.Combine(tmpDir, "body.bin");
            var (exCode, _, exErr) = InvokeCli("extract", romPath, id, payloadPath);
            Assert.True(exCode == 0, $"extract failed: {exErr}");
            byte[] body = File.ReadAllBytes(payloadPath);
            Assert.True(body.Length > 8, "extracted file body too short");
            body[body.Length - 8] ^= 0xFF; // real modification (previously this wrote with no guard and no verification)
            File.WriteAllBytes(payloadPath, body);

            string outPath = Path.Combine(tmpDir, "replaced.rom");
            var (code, outText, errText) = InvokeCli("replace", romPath, id, payloadPath, outPath);
            if (code == 0)
            {
                // BiosRiskPolicy may classify a node-keyed ReplaceNode as a module rewrite rather than a structural FV edit;
                // the write must still be guarded + verified (post-write report + backup), never a bare rebuild.
                Assert.Contains("POST-WRITE VERIFICATION REPORT", outText);
                Assert.Contains("Result: PASS", outText);
                Assert.True(File.Exists(outPath + ".orig.bak"), "replace must create the rollback backup");
                File.Delete(outPath);
                File.Delete(outPath + ".orig.bak");
            }
            else
            {
                Assert.Equal(2, code, $"replace without --yes: unexpected exit {code}: {errText}");
                Assert.Contains("--yes", errText);
                Assert.False(File.Exists(outPath), "refused replace must not write an output file");
            }

            var (okCode, okOut, okErr) = InvokeCli("replace", romPath, id, payloadPath, outPath, "--yes");
            Assert.True(okCode == 0, $"replace --yes failed ({okCode}): {okErr} {okOut}");
            Assert.True(File.Exists(outPath));
            Assert.Contains("POST-WRITE VERIFICATION REPORT", okOut);
            Assert.Contains("Result: PASS", okOut);
            Assert.False(File.ReadAllBytes(outPath).AsSpan().SequenceEqual(rom), "output must differ from the input");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Cli_Insert_And_Delete_RequireYes()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_QcCliInsertDel_", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] rom = SyntheticUefiBuilder.BuildSimpleUncompressedFvRom(out _, out _);
            string romPath = Path.Combine(tmpDir, "simple.rom");
            File.WriteAllBytes(romPath, rom);

            var (treeCode, treeOut, _) = InvokeCli("tree", romPath);
            Assert.True(treeCode == 0, "tree failed");
            var fv = Regex.Match(treeOut, @"\[FirmwareVolume\][^(]*\(([^)]+)\)");
            var fileNode = Regex.Match(treeOut, @"\[FfsFile\][^(]*\(([^)]+)\)");
            Assert.True(fv.Success && fileNode.Success, "tree output missing FV/file node: " + treeOut);

            string payloadPath = Path.Combine(tmpDir, "ins.bin");
            File.WriteAllBytes(payloadPath, Enumerable.Repeat((byte)0x5A, 48).ToArray());

            // insert (InsertNode = structural) → confirmation required
            string insOut = Path.Combine(tmpDir, "ins.rom");
            var (insCode, _, insErr) = InvokeCli("insert", romPath, fv.Groups[1].Value, payloadPath, insOut, "--type", "RAW");
            Assert.Equal(2, insCode, "insert without --yes must be refused");
            Assert.Contains("--yes", insErr);
            Assert.False(File.Exists(insOut), "refused insert must not write an output file");

            var (insOk, insOutText, insOkErr) = InvokeCli("insert", romPath, fv.Groups[1].Value, payloadPath, insOut, "--type", "RAW", "--yes");
            Assert.True(insOk == 0, $"insert --yes failed ({insOk}): {insOkErr} {insOutText}");
            Assert.True(File.Exists(insOut));
            Assert.Contains("POST-WRITE VERIFICATION REPORT", insOutText);

            // delete (DeleteNode = structural) → confirmation required
            string delOut = Path.Combine(tmpDir, "del.rom");
            var (delCode, _, delErr) = InvokeCli("delete", romPath, fileNode.Groups[1].Value, delOut);
            Assert.Equal(2, delCode, "delete without --yes must be refused");
            Assert.Contains("--yes", delErr);
            Assert.False(File.Exists(delOut), "refused delete must not write an output file");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- me --replace-me (raw byte write)

    [Fact]
    public void Cli_MeReplaceRegion_IsGuardBlocked_ThenWritesWithOverrideAndReport()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "BiosStudio_QcCliMe_", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string romPath = Path.Combine(tmpDir, "ifd_me_fv.bin");
            File.WriteAllBytes(romPath, BuildIfdMeFvRom());

            string meBlob = Path.Combine(tmpDir, "me_blob.bin");
            File.WriteAllBytes(meBlob, Enumerable.Range(0, 0x200).Select(i => (byte)(i * 7)).ToArray());

            string outPath = Path.Combine(tmpDir, "me_out.bin");

            // The ME region is a hard-block zone → --replace-me must be refused without --allow-protected-regions.
            var (code, _, err) = InvokeCli("me", romPath, "--replace-me", meBlob, outPath);
            Assert.Equal(2, code, "me --replace-me without --allow-protected-regions must be refused");
            Assert.Contains("protected-region write guard BLOCKED", err);
            Assert.Contains("Intel ME", err);
            Assert.False(File.Exists(outPath), "blocked me --replace-me must not write an output file");

            // Explicit override → write + post-write verify + backup.
            var (okCode, okOut, okErr) = InvokeCli("me", romPath, "--replace-me", meBlob, outPath, "--allow-protected-regions");
            Assert.True(okCode == 0, $"me --replace-me --allow-protected-regions failed ({okCode}): {okErr} {okOut}");
            Assert.True(File.Exists(outPath));
            Assert.Contains("POST-WRITE VERIFICATION REPORT", okOut);
            Assert.Contains("Result: PASS", okOut);
            Assert.True(File.Exists(outPath + ".orig.bak"), "backup-on-write must create <out>.orig.bak");
            byte[] written = File.ReadAllBytes(outPath);
            Assert.Equal(0x40000, written.Length, "me --replace-me must preserve the image size");
            Assert.Equal((byte)0x00, written[0x1000], "ME region must now start with the replacement blob (byte 0 = 0*7)");
            Assert.Equal((byte)0x07, written[0x1001], "ME region byte 1 = 1*7");
            Assert.Equal((byte)0xFF, written[0x1200], "ME region tail must be erased to 0xFF");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>IFD v2 with FD @0..0xFFF, Intel ME (IC) @0x1000..0xFFFF and a BIOS region FV @0x10000..0x3FFFF.</summary>
    private static byte[] BuildIfdMeFvRom()
    {
        byte[] spi = new byte[0x40000];
        spi.AsSpan().Fill(0xFF);

        BinaryCursor.WriteU32LE(spi, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(spi, 0x14, 0x00040003u);
        BinaryCursor.WriteU32LE(spi, 0x18, 0x04100208u);
        for (int i = 0; i < 12; i++) BinaryCursor.WriteU32LE(spi, 0x40 + i * 4, 0x00007FFFu);
        BinaryCursor.WriteU32LE(spi, 0x40, 0x00000000u);              // FLREG0: IFD 0x0000..0x0FFF
        BinaryCursor.WriteU32LE(spi, 0x44, (0x003Fu << 16) | 0x0010u); // FLREG1: BIOS 0x10000..0x3FFFF
        BinaryCursor.WriteU32LE(spi, 0x48, (0x000Fu << 16) | 0x0001u); // FLREG2: ME (IC) 0x1000..0xFFFF
        BinaryCursor.WriteU32LE(spi, 0x80, (0x002u << 20) | (0x003u << 8) | 0x00u); // FLMSTR1

        // Minimal valid FV inside the BIOS region (same shape the CliTests fixture uses)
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

    private static string FirstSearchHitId(string romPath, string query)
    {
        var (code, stdout, _) = InvokeCli("setup", romPath, "search", query, "--json");
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return "";
        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return "";
        return doc.RootElement[0].GetProperty("id").GetString() ?? "";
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
