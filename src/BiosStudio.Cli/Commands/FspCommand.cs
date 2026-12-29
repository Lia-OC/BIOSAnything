using System.Globalization;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Cli.Commands;

/// <summary>
/// Read-only Intel FSP commands (FSP wave):
///   fsp &lt;rom&gt; [--json]                      - FSP map (FSPH headers + headerless fallback)
///   fsp compare &lt;romA&gt; &lt;romB&gt; [--json]       - per-component spec/size/base/cfg diff
///   fsp check-swap &lt;target&gt; &lt;donor&gt; [--json]   - report-only swap feasibility (no writes)
/// Nothing in this file writes files or synthesises FSP/shim bytes.
/// </summary>
internal static class FspCommand
{
    private static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string Show(string s) => string.IsNullOrEmpty(s) ? "(none)" : s;

    public static int Run(string[] args, CliGlobalOptions opts)
    {
        if (args.Length == 0)
            return CliRuntime.Fail(opts, "Usage: fsp <rom> [--json] | fsp compare <romA> <romB> [--json] | fsp check-swap <target> <donor> [--json]", 1);

        string sub = args[0].ToLowerInvariant();
        if (sub == "compare") return RunCompare(args[1..], opts);
        if (sub == "check-swap") return RunCheckSwap(args[1..], opts);
        if (sub.StartsWith("--", StringComparison.Ordinal))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'fsp'. Usage: fsp <rom> [--json] | fsp compare <romA> <romB> | fsp check-swap <target> <donor>", 2);
        return RunMap(args, opts);
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("Usage: fsp <rom> [--json]");
        Console.Error.WriteLine("       fsp compare <romA> <romB> [--json]");
        Console.Error.WriteLine("       fsp check-swap <target> <donor> [--json]");
    }

    private static FspScanResult ScanFirmware(LoadedFirmware fw)
    {
        byte[] payload = fw.Detection.Unwrap.Payload;
        int delta = fw.Detection.Container.PayloadOffset;
        var walker = (fw.Image as UefiFirmwareImage)?.Walker;
        return FspHeaderScanner.Scan(payload, delta, walker);
    }

    // ================================================================ fsp <rom>

    private static int RunMap(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: fsp <rom> [--json]", 1);
        if (args.Length > 1)
            return CliRuntime.Fail(opts, $"Unexpected argument '{args[1]}' for 'fsp'. Usage: fsp <rom> [--json]", 2);
        if (CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'fsp'.", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        var scan = ScanFirmware(fw);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                File = fw.Path,
                PayloadSize = scan.PayloadSize,
                CapsuleHeaderSize = scan.FileOffsetDelta,
                FspCount = scan.Components.Count,
                scan.Packaging,
                Headerless = scan.Components.Count == 0 && scan.BareModules.Count > 0,
                SetLabel = scan.SetLabel,
                scan.Summary,
                Components = scan.Components.Select(HeaderJson).ToList(),
                BareModules = scan.BareModules.Select(b => new
                {
                    b.Guid,
                    b.Name,
                    b.FspClass,
                    Offset = b.PayloadOffset,
                    FileOffset = b.FileOffset,
                    b.Size,
                    b.Format,
                    b.VersionNote,
                }).ToList(),
            });
            return 0;
        }

        Console.WriteLine($"FSP Map: {fw.Path}");
        Console.WriteLine($"  Payload: {N(scan.PayloadSize)} B (capsule header 0x{scan.FileOffsetDelta:X}; file offset = payload offset + 0x{scan.FileOffsetDelta:X})");
        Console.WriteLine($"  {scan.Summary}");

        for (int i = 0; i < scan.Components.Count; i++)
        {
            var c = scan.Components[i];
            Console.WriteLine($"  [{i + 1}] {c.Component}  {c.ImageId}  spec {c.SpecVersion}  hrev {c.HeaderRevision}  irev 0x{c.ImageRevision:X8}  size 0x{c.ImageSize:X} ({N(c.ImageSize)} B)  base 0x{c.ImageBase:X8}  iattr 0x{c.ImageAttribute:X4}  cattr 0x{c.ComponentAttribute:X4}  API {c.ApiEntryCount}");
            string fv = c.Packaging == "FspFv"
                ? $"; FV payload 0x{c.ImagePayloadOffset:X8}{(string.IsNullOrEmpty(c.FvNameGuid) ? "" : " [" + c.FvNameGuid + "]")}"
                : "";
            Console.WriteLine($"      FSPH payload 0x{c.PayloadOffset:X8} / file 0x{c.FileOffset:X8}  (FV base + 0x94 = FSPH{fv})");
            Console.WriteLine($"      cfg region +0x{c.CfgRegionOffset:X} / 0x{c.CfgRegionSize:X}  template {Show(c.CfgTemplateSignature)}  fileLength {N(c.FileLength)} B  FSPE={(c.HasFspe ? "present" : "absent")}");
            Console.WriteLine($"      API entries: TempRamInit=0x{c.TempRamInitEntryOffset:X} NotifyPhase=0x{c.NotifyPhaseEntryOffset:X} FspMemoryInit=0x{c.FspMemoryInitEntryOffset:X} TempRamExit=0x{c.TempRamExitEntryOffset:X} FspSiliconInit=0x{c.FspSiliconInitEntryOffset:X}  (component via {c.ComponentSource})");
        }

        foreach (var b in scan.BareModules)
        {
            Console.WriteLine($"  - Bare {b.Name} ({b.FspClass})  {b.Guid}  payload 0x{b.PayloadOffset:X8} / file 0x{b.FileOffset:X8}  {N(b.Size)} B  {b.Format}  {b.VersionNote}");
        }

        if (scan.Components.Count == 0 && scan.BareModules.Count == 0)
            Console.WriteLine("  No FSPH headers and no FSP-class modules (A8499E65 SiInitPreMem / 299D6F8B SiInit) found.");

        return 0;
    }

    // ================================================================ fsp compare

    private static int RunCompare(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: fsp compare <romA> <romB> [--json]", 1);
        if (args.Length > 2 || CliRuntime.IsOptionToken(args[0]) || CliRuntime.IsOptionToken(args[1]))
            return CliRuntime.Fail(opts, "Usage: fsp compare <romA> <romB> [--json]", 2);

        var fwA = CliRuntime.LoadFirmware(args[0]);
        var fwB = CliRuntime.LoadFirmware(args[1]);
        var scanA = ScanFirmware(fwA);
        var scanB = ScanFirmware(fwB);
        var cmp = FspSwapAnalyzer.Compare(scanA, scanB);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                FileA = fwA.Path,
                FileB = fwB.Path,
                SetA = scanA.SetLabel,
                SetB = scanB.SetLabel,
                ScanA = ScanSummaryJson(scanA),
                ScanB = ScanSummaryJson(scanB),
                Components = cmp.Components.Select(DiffJson).ToList(),
                Deltas = cmp.Deltas,
                Summary = cmp.Summary,
            });
            return 0;
        }

        Console.WriteLine($"FSP Compare: {fwA.Path} vs {fwB.Path}");
        Console.WriteLine($"  A: {scanA.Summary}");
        Console.WriteLine($"  B: {scanB.Summary}");
        Console.WriteLine();

        if (cmp.Components.Count == 0)
        {
            Console.WriteLine("  No FSPH components on either side - nothing to compare (headerless or non-FSP image).");
            return 0;
        }

        Console.WriteLine("  Comp   Spec A->B     HRev A->B   ImageId A->B                  ImageSize A->B                       ImageBase A->B                 Cfg region A->B                                      UPD template");
        foreach (var d in cmp.Components)
        {
            string spec = d.BothPresent
                ? (d.SpecChanged ? $"{d.A!.SpecVersion}->{d.B!.SpecVersion}" : d.A!.SpecVersion)
                : (d.A != null ? $"{d.A.SpecVersion}->-" : $"-->{d.B!.SpecVersion}");
            string hrev = d.BothPresent
                ? (d.HeaderRevisionChanged ? $"{d.A!.HeaderRevision}->{d.B!.HeaderRevision}" : d.A!.HeaderRevision.ToString(CultureInfo.InvariantCulture))
                : (d.A != null ? $"{d.A.HeaderRevision}->-" : $"-->{d.B!.HeaderRevision}");
            string id = d.BothPresent
                ? (d.ImageIdChanged ? $"{d.A!.ImageId}->{d.B!.ImageId}" : d.A!.ImageId)
                : (d.A != null ? $"{d.A.ImageId}->-" : $"-->{d.B!.ImageId}");
            string size = d.BothPresent
                ? (d.ImageSizeChanged ? $"0x{d.A!.ImageSize:X}->0x{d.B!.ImageSize:X} ({N(d.A.ImageSize)}->{N(d.B.ImageSize)} B)" : $"0x{d.A!.ImageSize:X} ({N(d.A.ImageSize)} B)")
                : (d.A != null ? $"0x{d.A.ImageSize:X}->-" : $"-->0x{d.B!.ImageSize:X}");
            string baseAddr = d.BothPresent
                ? (d.ImageBaseChanged ? $"0x{d.A!.ImageBase:X8}->0x{d.B!.ImageBase:X8}" : $"0x{d.A!.ImageBase:X8}")
                : (d.A != null ? $"0x{d.A.ImageBase:X8}->-" : $"-->0x{d.B!.ImageBase:X8}");
            string cfg = d.BothPresent
                ? (d.CfgRegionChanged
                    ? $"+0x{d.A!.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X}->+0x{d.B!.CfgRegionOffset:X}/0x{d.B.CfgRegionSize:X} ({(d.CfgSizeDelta >= 0 ? "+" : "")}{d.CfgSizeDelta} B)"
                    : $"+0x{d.A!.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X}")
                : (d.A != null ? $"+0x{d.A.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X}->-" : $"-->+0x{d.B!.CfgRegionOffset:X}/0x{d.B.CfgRegionSize:X}");
            string upd = d.BothPresent
                ? (d.CfgTemplateSignatureChanged || d.CfgDiffBytes > 0
                    ? $"{Show(d.A!.CfgTemplateSignature)}->{Show(d.B!.CfgTemplateSignature)} ({d.CfgDiffBytes}/{d.CfgDiffCommonBytes} config bytes differ)"
                    : $"{Show(d.A!.CfgTemplateSignature)} (identical)")
                : (d.A != null ? $"{Show(d.A.CfgTemplateSignature)}->-" : $"-->{Show(d.B!.CfgTemplateSignature)}");

            Console.WriteLine($"  {d.Component,-6} {spec,-12} {hrev,-9} {id,-28} {size,-35} {baseAddr,-29} {cfg,-50} {upd}");
        }

        Console.WriteLine();
        Console.WriteLine("  Deltas:");
        foreach (string delta in cmp.Deltas)
            Console.WriteLine($"    - {delta}");
        foreach (var d in cmp.Components)
        {
            if (!d.BothPresent) continue;
            if (d.DonorFileFitsTargetFv == false)
                Console.WriteLine($"    [BLOCKED] {d.Component}: donor file {N(d.B!.FileLength)} B > target FV {N(d.A!.ImageSize)} B - does not fit");
            else if (d.DonorFvFitsTargetFv == false)
                Console.WriteLine($"    [WARN] {d.Component}: donor FV {N(d.B!.ImageSize)} B > target FV {N(d.A!.ImageSize)} B (donor file {N(d.B.FileLength)} B fits) - relocation/reclaim required");
        }
        foreach (var s in scanA.BareModules.Select(b => $"A headerless: {b.Name} {b.Guid} {N(b.Size)} B {b.Format} @file 0x{b.FileOffset:X8} (version unknown)").Concat(
                     scanB.BareModules.Select(b => $"B headerless: {b.Name} {b.Guid} {N(b.Size)} B {b.Format} @file 0x{b.FileOffset:X8} (version unknown)")))
            Console.WriteLine($"    - {s}");
        Console.WriteLine($"  {cmp.Summary}");
        return 0;
    }

    // ================================================================ fsp check-swap

    private static int RunCheckSwap(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: fsp check-swap <target> <donor> [--json]", 1);
        if (args.Length > 2 || CliRuntime.IsOptionToken(args[0]) || CliRuntime.IsOptionToken(args[1]))
            return CliRuntime.Fail(opts, "Usage: fsp check-swap <target> <donor> [--json]", 2);

        var targetFw = CliRuntime.LoadFirmware(args[0]);
        var donorFw = CliRuntime.LoadFirmware(args[1]);
        var targetScan = ScanFirmware(targetFw);
        var donorScan = ScanFirmware(donorFw);
        var report = FspSwapAnalyzer.AnalyzeSwap(targetScan, donorScan);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Target = targetFw.Path,
                Donor = donorFw.Path,
                TargetSet = report.TargetScan.SetLabel,
                DonorSet = report.DonorScan.SetLabel,
                report.Verdict,
                report.Profile,
                report.Summary,
                TargetScan = ScanSummaryJson(report.TargetScan),
                DonorScan = ScanSummaryJson(report.DonorScan),
                Components = report.Components.Select(DiffJson).ToList(),
                Checks = report.Checks.Select(c => new { c.Severity, c.Name, c.Detail }).ToList(),
                report.Missing,
            });
            return 0;
        }

        Console.WriteLine($"FSP Swap Feasibility (report-only, no bytes written): target {targetFw.Path} <- donor {donorFw.Path}");
        Console.WriteLine($"  Target: {report.TargetScan.Summary}");
        Console.WriteLine($"  Donor:  {report.DonorScan.Summary}");
        Console.WriteLine();

        if (report.Components.Count > 0)
        {
            Console.WriteLine("  Components:");
            foreach (var d in report.Components)
                Console.WriteLine($"    {DescribeSwapComponent(d)}");
            Console.WriteLine();
        }

        Section("Checks:");
        foreach (var c in report.Checks)
            Console.WriteLine($"    [{c.Severity,-7}] {c.Name}: {c.Detail}");

        Console.WriteLine();
        Section("Missing / manual work:");
        foreach (string m in report.Missing)
            Console.WriteLine($"    - {m}");

        Console.WriteLine();
        Console.WriteLine($"  Verdict: {report.Verdict} - {report.Summary}");
        return 0;
    }

    private static void Section(string title) => Console.WriteLine("  " + title);

    private static string DescribeSwapComponent(FspComponentDiff d)
    {
        string t = d.A != null
            ? $"{d.A.Component} target {d.A.ImageId} {d.A.SpecLabel} size 0x{d.A.ImageSize:X} ({N(d.A.ImageSize)} B) base 0x{d.A.ImageBase:X8} cfg +0x{d.A.CfgRegionOffset:X}/0x{d.A.CfgRegionSize:X} ({Show(d.A.CfgTemplateSignature)})"
            : $"{d.Component} target (absent)";
        string dn = d.B != null
            ? $"donor {d.B.ImageId} {d.B.SpecLabel} size 0x{d.B.ImageSize:X} ({N(d.B.ImageSize)} B) base 0x{d.B.ImageBase:X8} cfg +0x{d.B.CfgRegionOffset:X}/0x{d.B.CfgRegionSize:X} ({Show(d.B.CfgTemplateSignature)})"
            : "donor (absent)";
        if (!d.BothPresent)
            return $"{t} | {dn}";
        var extra = new List<string>();
        if (d.CfgSizeDelta != 0 || d.CfgDiffBytes > 0)
            extra.Add($"cfg {(d.CfgSizeDelta >= 0 ? "+" : "")}{d.CfgSizeDelta} B, UPD config diff {d.CfgDiffBytes}/{d.CfgDiffCommonBytes} B");
        if (d.ImageBaseChanged) extra.Add($"base 0x{d.A!.ImageBase:X8}->0x{d.B!.ImageBase:X8}");
        if (d.SpecChanged || d.HeaderRevisionChanged) extra.Add($"spec/hrev {d.A!.SpecLabel}->{d.B!.SpecLabel}");
        extra.Add($"donor file {N(d.B!.FileLength)} B vs target FV {N(d.A!.ImageSize)} B ({(d.DonorFileFitsTargetFv == true ? "fits" : "DOES NOT FIT")})");
        return $"{t} | {dn} | " + string.Join(" | ", extra);
    }

    // ================================================================ JSON projections

    private static object HeaderJson(FspHeaderInfo c) => new
    {
        Component = c.Component,
        ComponentSource = c.ComponentSource,
        Offset = c.PayloadOffset,
        FileOffset = c.FileOffset,
        c.HeaderLength,
        SpecVersion = c.SpecVersion,
        SpecVersionRaw = c.SpecVersionRaw,
        c.HeaderRevision,
        ImageRevision = $"0x{c.ImageRevision:X8}",
        ImageRevisionValue = c.ImageRevision,
        c.ImageId,
        c.ImageSize,
        ImageBase = $"0x{c.ImageBase:X8}",
        ImageBaseValue = c.ImageBase,
        ImageAttribute = $"0x{c.ImageAttribute:X4}",
        ComponentAttribute = $"0x{c.ComponentAttribute:X4}",
        c.ApiEntryCount,
        ApiEntries = new
        {
            c.TempRamInitEntryOffset,
            c.NotifyPhaseEntryOffset,
            c.FspMemoryInitEntryOffset,
            c.TempRamExitEntryOffset,
            c.FspSiliconInitEntryOffset,
        },
        c.CfgRegionOffset,
        c.CfgRegionSize,
        c.CfgTemplateSignature,
        c.FileLength,
        FspHeaderOffsetFromImageBase = FspHeaderInfo.FspHeaderOffsetFromImageBase,
        c.ImagePayloadOffset,
        c.Packaging,
        c.FvNameGuid,
        c.HasFspe,
    };

    private static object ScanSummaryJson(FspScanResult s) => new
    {
        s.PayloadSize,
        CapsuleHeaderSize = s.FileOffsetDelta,
        FspCount = s.Components.Count,
        s.Packaging,
        Headerless = s.Components.Count == 0 && s.BareModules.Count > 0,
        s.SetLabel,
        s.Summary,
        BareModules = s.BareModules.Select(b => new
        {
            b.Guid,
            b.Name,
            b.FspClass,
            Offset = b.PayloadOffset,
            FileOffset = b.FileOffset,
            b.Size,
            b.Format,
            b.VersionNote,
        }).ToList(),
    };

    private static object DiffJson(FspComponentDiff d) => new
    {
        d.Component,
        d.BothPresent,
        A = d.A != null ? HeaderJson(d.A) : null,
        B = d.B != null ? HeaderJson(d.B) : null,
        d.SpecChanged,
        d.HeaderRevisionChanged,
        d.ImageIdChanged,
        d.ImageRevisionChanged,
        d.ImageSizeChanged,
        d.ImageBaseChanged,
        d.ImageAttributeChanged,
        d.CfgRegionChanged,
        d.ApiEntriesChanged,
        d.CfgTemplateSignatureChanged,
        d.CfgSizeDelta,
        d.CfgDiffBytes,
        d.CfgDiffCommonBytes,
        d.ImageSizeDelta,
        d.FileLengthDelta,
        d.DonorFileFitsTargetFv,
        d.DonorFvFitsTargetFv,
    };
}
