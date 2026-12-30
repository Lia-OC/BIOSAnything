using BiosStudio.Cli.Commands;

namespace BiosStudio.Cli;

/// <summary>
/// Shared headless CLI dispatcher usable both from `BIOSAnythingCli.exe` and `BIOSAnything.exe --<mode>`.
/// </summary>
public static class CliDispatcher
{
    public static int Run(string[] args)
    {
        CliRuntime.EnsureInitialized();

        var (opts, positional) = CliRuntime.ParseGlobalOptions(args);

        if (opts.OptionErrors.Count > 0)
        {
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = false, Error = string.Join(" ", opts.OptionErrors), ExitCode = 2, OptionErrors = opts.OptionErrors });
            else
            {
                foreach (var err in opts.OptionErrors)
                    Console.Error.WriteLine($"error: {err}");
                Console.Error.WriteLine("Run 'BIOSAnythingCli --help' for usage.");
            }
            return 2;
        }

        if (opts.Version)
        {
            Console.WriteLine("BIOSAnything 1.0 (BIOSAnythingCli) — universal BIOS editor");
            return 0;
        }

        if (positional.Length == 0 || positional[0] is "--help" or "-h" or "help")
        {
            PrintUsage();
            return 0;
        }

        // `inspect --help` (and any `<cmd> ... --help`) used to try to open a file named "--help".
        if (positional.Length > 1 && positional.Skip(1).Any(a => a is "--help" or "-h" or "/?"))
        {
            Console.WriteLine($"BIOSAnythingCli {positional[0]} — run 'BIOSAnythingCli --help' for the full command list.");
            PrintUsage();
            return 0;
        }

        try
        {
            if (LegacyFlagCompat.TryDispatch(positional, opts, out int legacyCode))
                return legacyCode;

            string cmd = positional[0].ToLowerInvariant();
            string[] rest = positional.Skip(1).ToArray();

            return cmd switch
            {
                "inspect" => InspectAndSecurityCommands.RunInspect(rest, opts),
                "security" => InspectAndSecurityCommands.RunSecurity(rest, opts),
                "unwrap" => InspectAndSecurityCommands.RunUnwrap(rest, opts),
                "verify" => InspectAndSecurityCommands.RunVerify(rest, opts),
                "tree" => TreeAndModuleCommands.RunTree(rest, opts),
                "extract" => TreeAndModuleCommands.RunExtract(rest, opts),
                "replace" => TreeAndModuleCommands.RunReplace(rest, opts),
                "insert" => TreeAndModuleCommands.RunInsert(rest, opts),
                "delete" => TreeAndModuleCommands.RunDelete(rest, opts),
                "setup" => SetupAndRecipeCommands.RunSetup(rest, opts),
                "recipes" => SetupAndRecipeCommands.RunRecipes(rest, opts),
                "ucode" => MicrocodeImageTableCommands.RunUcode(rest, opts),
                "images" => MicrocodeImageTableCommands.RunImages(rest, opts),
                "logo" => SearchAndLogoCommands.RunLogo(rest, opts),
                "search" => SearchAndLogoCommands.RunSearch(rest, opts),
                "tables" => MicrocodeImageTableCommands.RunTables(rest, opts),
                "patch" => Wave6Commands.RunPatch(rest, opts),
                "scan-tables" => Wave6Commands.RunScanTables(rest, opts),
                "me" => Wave6Commands.RunMe(rest, opts),
                "package" => Wave6Commands.RunPackage(rest, opts),
                "diff" => Wave6Commands.RunDiff(rest, opts),
                "legacy" => Wave6Commands.RunLegacy(rest, opts),
                "gpu-pcie2" => GpuVbiosCommands.RunPcie2(rest, opts),
                "apcb" => PmemAndApcbCommands.RunApcb(rest, opts),
                "pmem" => PmemAndApcbCommands.RunPmem(rest, opts),
                "fsp" => FspCommand.Run(rest, opts),
                _ => UnknownCommand(positional[0], opts),
            };
        }
        catch (Exception ex)
        {
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = false, Error = ex.Message, ExitCode = 1, ExceptionType = ex.GetType().Name });
            else
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UEFI_STUDIO_TRACE")))
                    Console.Error.WriteLine(ex.ToString());
            }
            return 1;
        }
    }

    private static int UnknownCommand(string command, CliGlobalOptions opts) =>
        CliRuntime.Fail(opts, $"Unknown CLI command: '{command}'. Run 'BIOSAnythingCli --help' for usage.", 1);

    private static void PrintUsage()
    {
        Console.WriteLine("BIOSAnything Universal BIOS CLI (UEFI + Legacy Desktop/Laptop)");
        Console.WriteLine($"  Registered codecs:  {CliRuntime.Codecs.All.Count}");
        Console.WriteLine($"  Registered engines: {CliRuntime.Engines.All.Count}");
        Console.WriteLine();
        Console.WriteLine("Exit Codes:");
        Console.WriteLine("  0  success");
        Console.WriteLine("  1  usage error, input not found, or build/parse error");
        Console.WriteLine("  2  blocked/refused (protected-region guard, --yes confirmation, incompatible pack, in-place overwrite, invalid option)");
        Console.WriteLine("  3  output written but pre-flash verification failed (pass --force to accept)");
        Console.WriteLine();
        Console.WriteLine("Global Flags:");
        Console.WriteLine("  --json                Emit structured JSON output (single document on every exit path, including errors)");
        Console.WriteLine("  --force               Accept a failed verification (exit 0), allow in-place output, and override era-mismatch / pack-compatibility / expected-hit gates; does NOT bypass the protected-region guard (use --allow-protected-regions)");
        Console.WriteLine("  --allow-protected-regions  Override the protected-region write guard AND the engine protected-range override (Intel FD/ME/GbE, AMD $PSP/$BHD, BootBlock FV, Boot Guard IBB, NVRAM/FTW, legacy BootBlock)");
        Console.WriteLine("  --yes, -y             Confirm a high-risk apply (Danger pack/recipe, default-rewrite, BootGuard/PSB board, structural FV edit)");
        Console.WriteLine("  --verify-output       Post-write self-check + machine-readable write report (default ON; --no-verify-output disables)");
        Console.WriteLine("  --backup              Back up the pre-write image next to the output and print its path (default ON; --no-backup disables)");
        Console.WriteLine("  --mt <N> | --mt=<N>   Match-finder thread count for LZMA1 recompression");
        Console.WriteLine("  --engine=cs|native    Select managed C# or native lzma7zenc.dll LZMA encoder (--engine cs also accepted)");
        Console.WriteLine();
        Console.WriteLine("Universal Commands:");
        Console.WriteLine("  inspect  <rom>                                  Full summary (wrapper, regions, family, security, setup, tables)");
        Console.WriteLine("  security <rom> [--unlock-ifd <out>]             Anti-brick security report (BootGuard/BIOS Guard/AMD PSB/IFD/Signatures)");
        Console.WriteLine("  unwrap   <input> <out>                          Unwrap vendor capsules (.CAP, Dell PFS/.HDR, Insyde $_IFLASH, .FL1, .WPH)");
        Console.WriteLine("  tree     <rom> [--depth N] [--filter TEXT] | free-space <rom>");
        Console.WriteLine("  extract  <rom> <node-id> <out> [--raw]          Extract decompressed or raw node payload");
        Console.WriteLine("  replace  <rom> <node-id> <payload> <out>        Replace module/file/section and rebuild");
        Console.WriteLine("  insert   <rom> <parent-id> <payload> <out> [--guid <g>] [--type RAW|PE32|DXE]");
        Console.WriteLine("  delete   <rom> <node-id> <out>                  Delete module/FFS and rebuild");
        Console.WriteLine("  setup    <rom> list|search|why|unhide|set-access|set-default|rename|export-setupvar|flash-locks");
        Console.WriteLine("  recipes  <rom> list [--all]|preview <id>|apply <id> <out> [--param k=v]");
        Console.WriteLine("  patch    packs [rom] | <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<rule>\"] [--yes] [--allow-protected-regions]");
        Console.WriteLine("  scan-tables <rom>                               Scan CPUID, SPI JEDEC, PCI DID, Voltage Clamps, GPU VBIOS");
        Console.WriteLine("  me       <rom> [--extract-me <out>] [--replace-me <f> <out>] [--set-hap on|off <out>]");
        Console.WriteLine("  ucode    <rom> list|extract <idx> <out>|swap <donor-rom> <out>");
        Console.WriteLine("  images   <rom> list|extract <slot> <out>|swap <slot> <img-file> <out>");
        Console.WriteLine("  logo     <rom> [list|extract <out>|swap <new-img> <out>]");
        Console.WriteLine("  search   <rom> <query> [--ascii|--utf16|--hex] [--max N]");
        Console.WriteLine("  tables   <rom> acpi|dmi|oprom [--extract <idx> <out>] [--edit-dmi <type> <field> <value> <out>] [--patch-oem ...] [--replace-oprom ...]");
        Console.WriteLine("                                                 --edit-dmi works on raw and compressed/decompressed DMI stores (rebuilds the owning section/module);");
        Console.WriteLine("                                                 --patch-oem/--replace-oprom target uncompressed (raw) tables only — for tables inside compressed");
        Console.WriteLine("                                                 sections extract the section, edit it, and use 'replace'");
        Console.WriteLine("  package  <rom> <out> [--rewrap <orig-cap>] [--recovery-sheet]");
        Console.WriteLine("  diff     <romA> <romB>                          Two-ROM crossflash module/region diff");
        Console.WriteLine("  legacy   mirror4m <2mb-rom> <4mb-out>           Build 4 MB mirrored SPI ROM with $BCS recalculation");
        Console.WriteLine("  verify   <orig-rom> <mod-rom> [--by-module]     Pre-flash byte-diff, FIT, pad-file, protected-range & checksum verify");
        Console.WriteLine("  gpu-pcie2 <vbios> <out> [--gen tesla1|tesla2|fermi]");
        Console.WriteLine("  apcb     <rom> [--json]                         Inspect AMD APCB ($BHD/$BL2 0x60/0x68) groups & memory tokens");
        Console.WriteLine("  pmem     <rom> [--json]                         Analyze Intel Optane DC Persistent Memory (PMEM) readiness");
        Console.WriteLine("                                                 NVIDIA legacy VBIOS PCI-E 2.0 link-speed mod (Tesla 1.0/2.0/Fermi)");
        Console.WriteLine("  fsp      <rom> [--json] | compare <a> <b> | check-swap <target> <donor>");
        Console.WriteLine("                                                 Read-only Intel FSP map / compare / swap feasibility (FSPH headers, UPD templates)");
        Console.WriteLine();
        Console.WriteLine("v1 Compatibility Flags:");
        Console.WriteLine("  --walk, --hii, --browser, --suppwhy, --romsave, --rename, --imglist, --imgswap, --ucodelist, --ucodeswap, --selftest");
    }
}

internal static class Program
{
    private static int Main(string[] args) => CliDispatcher.Run(args);
}
