using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Cli.Commands;

internal static class PmemAndApcbCommands
{
    public static int RunApcb(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: apcb <rom> [--json]", 1);
        if (args.Length > 1 || CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, "Usage: apcb <rom> [--json]", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        byte[] payload = fw.Detection.Unwrap.Payload;
        var report = AmdApcbParser.Parse(payload, fw.Detection.AmdEfs);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                File = fw.Path,
                report.HasApcb,
                BlockCount = report.Blocks.Count,
                report.TotalGroups,
                report.TotalTokens,
                report.TotalKnownMemoryTokens,
                report.AllChecksumsValid,
                Blocks = report.Blocks.Select(b => new
                {
                    b.FileOffset,
                    b.Source,
                    b.DirectoryType,
                    Version = $"0x{b.Version:X4}",
                    b.TotalSize,
                    b.UniqueInstance,
                    b.ChecksumValid,
                    GroupCount = b.Groups.Count,
                    TokenCount = b.AllTokens.Count(),
                    b.MemoryTokenCount,
                    Groups = b.Groups.Select(g => new
                    {
                        g.Signature,
                        GroupId = $"0x{g.GroupId:X4}",
                        g.GroupName,
                        g.FileOffset,
                        g.Size,
                        g.TypeEntryCount,
                        TokenCount = g.Tokens.Count,
                    }),
                    MemoryTokens = b.AllTokens.Where(t => t.IsKnownMemoryToken).Select(t => new
                    {
                        Uid = $"0x{t.Uid:X8}",
                        t.Name,
                        t.ValueKind,
                        t.RawValue,
                        t.FileOffset,
                    }),
                }),
                report.Warnings,
            });
            return 0;
        }

        Console.WriteLine($"AMD APCB Inspection: {fw.Path}");
        if (!report.HasApcb)
        {
            Console.WriteLine("  No AMD APCB blocks found ($BHD/$BL2 Type 0x60/0x68 or raw APCB signature).");
            return 0;
        }

        Console.WriteLine($"  Blocks: {report.Blocks.Count} | Groups: {report.TotalGroups} | Tokens: {report.TotalTokens} ({report.TotalKnownMemoryTokens} known memory tokens) | Checksums: {(report.AllChecksumsValid ? "ALL OK" : "CHECK WARNINGS")}");
        for (int i = 0; i < report.Blocks.Count; i++)
        {
            var b = report.Blocks[i];
            Console.WriteLine($"  [{i}] {b.Source} @0x{b.FileOffset:X8} | Ver=0x{b.Version:X4} | Size={b.TotalSize:N0} B | Checksum={(b.ChecksumValid ? "OK" : "BAD")} | Groups={b.Groups.Count}");
            foreach (var g in b.Groups)
                Console.WriteLine($"      - 0x{g.GroupId:X4} {g.GroupName,-20} @0x{g.FileOffset:X8} ({g.Size,6:N0} B, {g.TypeEntryCount} type(s), {g.Tokens.Count} token(s))");

            var memToks = b.AllTokens.Where(t => t.IsKnownMemoryToken).Take(25).ToList();
            if (memToks.Count > 0)
            {
                Console.WriteLine("      Known Memory Tokens:");
                foreach (var t in memToks)
                    Console.WriteLine($"        0x{t.Uid:X8} {t.Name,-46} [{t.ValueKind}] = 0x{t.RawValue:X} ({t.RawValue}) @0x{t.FileOffset:X8}");
            }
        }

        foreach (var w in report.Warnings)
            Console.WriteLine($"  [WARN] {w}");
        return 0;
    }

    public static int RunPmem(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: pmem <rom> [--json]", 1);
        if (args.Length > 1 || CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, "Usage: pmem <rom> [--json]", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        if (fw.Image is not UefiFirmwareImage uefi)
        {
            string msg = $"Optane DC Persistent Memory (PMEM) analysis requires a UEFI firmware image (loaded: {fw.Detection.Family}).";
            return CliRuntime.Fail(opts, msg, 1);
        }

        var report = PmemFirmwareAnalyzer.Analyze(uefi);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                File = fw.Path,
                Tier = report.Tier.ToString(),
                report.Verdict,
                report.PlatformSummary,
                report.IsPurleyOrWhitleyPlatform,
                report.IsSiliconBlocked,
                report.HasCascadeLakeSpMicrocode,
                report.HasIceLakeSpMicrocode,
                report.HasSkylakeSpOnlyMicrocode,
                report.HasSocketMemoryConfig,
                report.HasSocketCommonRcConfig,
                report.HiddenPmemKnobCount,
                report.DetectedMicrocodes,
                report.DetectedPmemModules,
                report.DetectedAcpiTables,
                report.DetectedPmemSetupKnobs,
                report.Warnings,
                report.Recommendations,
            });
            return 0;
        }

        Console.WriteLine($"Intel Optane DC Persistent Memory (PMEM) Readiness: {fw.Path}");
        Console.WriteLine($"  Readiness Tier:  {report.Tier} — {report.Verdict}");
        Console.WriteLine($"  Platform:        {report.PlatformSummary} (Purley/Whitley={report.IsPurleyOrWhitleyPlatform}, SiliconBlocked={report.IsSiliconBlocked})");
        Console.WriteLine($"  CPU Microcode:   Cascade Lake-SP (0x50657)={report.HasCascadeLakeSpMicrocode}, Ice Lake-SP (0x606A6)={report.HasIceLakeSpMicrocode}, Skylake-SP-only={report.HasSkylakeSpOnlyMicrocode}");
        Console.WriteLine($"  VarStores:       SocketMemoryConfig={report.HasSocketMemoryConfig}, SocketCommonRcConfig={report.HasSocketCommonRcConfig}");
        Console.WriteLine($"  PMEM Modules:    {(report.DetectedPmemModules.Count > 0 ? string.Join(", ", report.DetectedPmemModules) : "none")}");
        Console.WriteLine($"  PMEM ACPI:       {(report.DetectedAcpiTables.Count > 0 ? string.Join(", ", report.DetectedAcpiTables) : "none")}");
        Console.WriteLine($"  PMEM Setup Qs:   {report.DetectedPmemSetupKnobs.Count} detected ({report.HiddenPmemKnobCount} hidden/locked)");
        foreach (var w in report.Warnings)
            Console.WriteLine($"  [WARN] {w}");
        foreach (var rec in report.Recommendations)
            Console.WriteLine($"  [REC]  {rec}");
        return 0;
    }
}
