using BiosStudio.Core.Common;

namespace BiosStudio.Cli.Commands;

/// <summary>
/// GPU VBIOS helpers (adjacent firmware class): NVIDIA legacy PCI-E 2.0 link-speed mod
/// (Tesla 1.0 / Tesla 2.0 / Fermi) as documented in the BIOSMod notes.
/// </summary>
internal static class GpuVbiosCommands
{
    public static int RunPcie2(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: gpu-pcie2 <nvidia-vbios.rom> <out.rom> [--gen tesla1|tesla2|fermi] [--force] [--json]", 1);

        string inPath = args[0], outPath = args[1];
        if (CliRuntime.IsOptionToken(inPath) || CliRuntime.IsOptionToken(outPath))
            return CliRuntime.Fail(opts, "Usage: gpu-pcie2 <nvidia-vbios.rom> <out.rom> [--gen tesla1|tesla2|fermi] [--force] [--json]", 2);
        var gen = NvidiaPcieGeneration.Unknown;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i].Equals("--gen", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    return CliRuntime.Fail(opts, "--gen requires a value (tesla1, tesla2, or fermi).", 2);
                string g = args[++i].ToLowerInvariant();
                gen = g switch
                {
                    "tesla1" or "tesla10" or "tesla-1.0" or "tesla1.0" => NvidiaPcieGeneration.Tesla10,
                    "tesla2" or "tesla20" or "tesla-2.0" or "tesla2.0" => NvidiaPcieGeneration.Tesla20,
                    "fermi" => NvidiaPcieGeneration.Fermi,
                    _ => (NvidiaPcieGeneration)(-1),
                };
                if ((int)gen == -1)
                    return CliRuntime.Fail(opts, $"Unknown --gen '{g}'. Use tesla1, tesla2 or fermi.", 2);
            }
            else if (CliRuntime.IsOptionToken(args[i]))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{args[i]}' for 'gpu-pcie2'. Usage: gpu-pcie2 <vbios> <out> [--gen tesla1|tesla2|fermi] [--force] [--json]", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[i]}' for 'gpu-pcie2'.", 2);
            }
        }

        if (!File.Exists(inPath))
            return CliRuntime.Fail(opts, $"VBIOS file not found: {inPath}", 1);

        string fullIn = Path.GetFullPath(inPath);
        string fullOut = Path.GetFullPath(outPath);
        if (string.Equals(fullIn, fullOut, StringComparison.OrdinalIgnoreCase) && !opts.Force)
            return CliRuntime.Fail(opts, $"Refusing to overwrite input VBIOS in place: '{outPath}'. Write to a new file or pass --force.", 2);

        byte[] rom = File.ReadAllBytes(fullIn);
        var res = NvidiaPcie20Patch.Apply(rom, gen);

        if (!res.Success)
        {
            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    Success = false,
                    res.Error,
                    ExitCode = 2,
                    Generation = res.Generation.ToString(),
                    res.GenerationAutoDetected,
                    OutputPath = (string?)null,
                    res.Changes,
                    res.Warnings,
                });
            }
            else
            {
                Console.Error.WriteLine($"PCI-E 2.0 mod FAILED: {res.Error}");
            }
            return 2;
        }


        // Write atomically BEFORE reporting success so JSON never claims success on a failed disk write.
        string? dir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmpPath = fullOut + ".tmp." + Environment.ProcessId;
        try
        {
            File.WriteAllBytes(tmpPath, res.OutputBytes);
            File.Move(tmpPath, fullOut, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Success = true,
                Error = (string?)null,
                Generation = res.Generation.ToString(),
                res.GenerationAutoDetected,
                OutputPath = outPath,
                res.Changes,
                res.Warnings,
            });
        }
        else
        {
            Console.WriteLine($"GPU PCI-E 2.0 mod applied: generation={res.Generation}{(res.GenerationAutoDetected ? " (auto-detected)" : " (forced)")} -> {outPath}");
            foreach (var c in res.Changes) Console.WriteLine($"  {c}");
            Console.WriteLine("Flash with nvflash (or a hardware programmer) after keeping a backup; verify with GPU-Z / nvidia-smi (Link speed 5.0 GT/s).");
            foreach (var w in res.Warnings) Console.WriteLine($"  [WARN] {w}");
        }
        return 0;
    }
}
