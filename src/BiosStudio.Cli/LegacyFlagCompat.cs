using System.Text;
using BiosStudio.Cli.Commands;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Cli;

/// <summary>
/// Compatibility adapter routing legacy v1 `--*` flags (`--walk`, `--hii`, `--browser`, `--suppwhy`,
/// `--romsave`, `--rename`, `--imglist`, `--imgswap`, `--ucodelist`, `--ucodeswap`, `--selftest`)
/// seamlessly through the universal v2 engines and codecs.
/// </summary>
internal static class LegacyFlagCompat
{
    public static bool TryDispatch(string[] args, CliGlobalOptions opts, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0 || !args[0].StartsWith("--", StringComparison.Ordinal))
            return false;

        string flag = args[0].ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();

        switch (flag)
        {
            case "--walk":
                exitCode = TreeAndModuleCommands.RunTree(rest, opts);
                return true;

            case "--hii":
            case "--browser":
                if (rest.Length < 1) { exitCode = CliRuntime.Fail(opts, $"Usage: {flag} <rom>", 1); return true; }
                exitCode = SetupAndRecipeCommands.RunSetup(new[] { rest[0], "list" }, opts);
                return true;

            case "--suppwhy":
                if (rest.Length < 1) { exitCode = CliRuntime.Fail(opts, "Usage: --suppwhy <rom> [question-id-or-query]", 1); return true; }
                exitCode = rest.Length >= 2
                    ? SetupAndRecipeCommands.RunSetup(new[] { rest[0], "why", rest[1] }, opts)
                    : SetupAndRecipeCommands.RunSetup(new[] { rest[0], "why" }, opts);
                return true;

            case "--romsave":
                exitCode = RunLegacyRomSave(rest, opts);
                return true;

            case "--rename":
                if (rest.Length < 4) { exitCode = CliRuntime.Fail(opts, "Usage: --rename <rom> <q-id> <new-prompt> <out>", 1); return true; }
                exitCode = SetupAndRecipeCommands.RunSetup(new[] { rest[0], "rename", rest[1], rest[2], rest[3] }, opts);
                return true;

            case "--imglist":
                if (rest.Length < 1) { exitCode = CliRuntime.Fail(opts, "Usage: --imglist <rom>", 1); return true; }
                exitCode = MicrocodeImageTableCommands.RunImages(new[] { rest[0], "list" }, opts);
                return true;

            case "--imgswap":
                if (rest.Length < 4) { exitCode = CliRuntime.Fail(opts, "Usage: --imgswap <rom> <slot> <img-file> <out>", 1); return true; }
                exitCode = MicrocodeImageTableCommands.RunImages(new[] { rest[0], "swap", rest[1], rest[2], rest[3] }, opts);
                return true;

            case "--ucodelist":
                if (rest.Length < 1) { exitCode = CliRuntime.Fail(opts, "Usage: --ucodelist <rom>", 1); return true; }
                exitCode = MicrocodeImageTableCommands.RunUcode(new[] { rest[0], "list" }, opts);
                return true;

            case "--ucodeswap":
                if (rest.Length < 3) { exitCode = CliRuntime.Fail(opts, "Usage: --ucodeswap <rom> <donor-rom> <out>", 1); return true; }
                exitCode = MicrocodeImageTableCommands.RunUcode(new[] { rest[0], "swap", rest[1], rest[2] }, opts);
                return true;

            case "--selftest":
                exitCode = RunSelfTest(opts);
                return true;

            default:
                return false;
        }
    }

    private static int RunLegacyRomSave(string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 2)
            return CliRuntime.Fail(opts, "Usage: --romsave <rom> <out>", 1);

        var fw = CliRuntime.LoadFirmware(rest[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{rest[0]}'.", 1);

        var plan = new FirmwarePatchPlan();
        var res = fw.Image.Rebuild(plan);
        int code = CliRuntime.WriteBuildResult(res, rest[1], opts, sourcePath: rest[0], sourceBytes: fw.OriginalBytes);
        if (code == 0 && !opts.Json)
        {
            var diff = ByteDiff.Compare(fw.Image.RawBytes, res.OutputBytes);
            Console.WriteLine($"  No-edit round-trip check: {(diff.IsIdentical ? "BYTE-EXACT IDENTICAL" : $"{diff.TotalChangedBytes} bytes changed")}");
        }
        return code;
    }

    private static int RunSelfTest(CliGlobalOptions opts)
    {
        CliRuntime.EnsureInitialized();

        // Build deterministic BIOS-like sample buffer (repetitive tables + x86 CALL/JMP patterns + text + pseudo-random tail)
        byte[] sample = new byte[8192];
        byte[] text = Encoding.ASCII.GetBytes("BIOSAnything Universal BIOS Self-Test Payload - AMI/Insyde/Phoenix/Award\0");
        for (int i = 0; i < 4096; i += text.Length)
            Buffer.BlockCopy(text, 0, sample, i, Math.Min(text.Length, 4096 - i));
        for (int i = 4096; i < 6144; i += 5)
        {
            sample[i] = 0xE8;
            sample[i + 1] = (byte)(i & 0xFF);
            sample[i + 2] = (byte)((i >> 8) & 0xFF);
        }
        uint rng = 0x13579BDFu;
        for (int i = 6144; i < sample.Length; i++)
        {
            rng = rng * 1664525u + 1013904223u;
            sample[i] = (byte)(rng >> 24);
        }

        var results = new List<object>();
        int failed = 0;

        foreach (var codec in CliRuntime.Codecs.All)
        {
            if (!codec.CanEncode || !codec.CanDecode) continue;
            var enc = codec.Encode(sample);
            var dec = enc.Success
                ? codec.Decode(enc.Data, new CodecOptions { ExpectedUncompressedSize = sample.Length })
                : CodecResult.Fail(codec.Id, enc.Error ?? "Encode failed");
            bool ok = enc.Success && dec.Success && dec.Data.AsSpan().SequenceEqual(sample);
            if (!ok) failed++;

            results.Add(new
            {
                codec.Id,
                codec.Name,
                Passed = ok,
                CompressedBytes = enc.Data.Length,
                Error = ok ? null : (enc.Error ?? dec.Error ?? "Round-trip mismatch"),
            });

            if (!opts.Json)
                Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] Codec {codec.Id,-14} ({codec.Name}): {sample.Length} -> {enc.Data.Length} B");
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Passed = failed == 0,
                RegisteredCodecs = CliRuntime.Codecs.All.Count,
                RegisteredEngines = CliRuntime.Engines.All.Count,
                CodecRoundTrips = results,
            });
        }
        else
        {
            Console.WriteLine($"Self-test complete: {results.Count - failed}/{results.Count} codec round-trips passed, {CliRuntime.Engines.All.Count} engine(s) registered.");
        }

        return failed == 0 ? 0 : 1;
    }
}
