using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Safety;
using BiosStudio.Core.Security;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Cli.Commands;

internal static class Wave6Commands
{
    // ---- patch ----

    public static int RunPatch(string[] args, CliGlobalOptions opts)
    {
        if (args.Length == 0)
        {
            return CliRuntime.Fail(opts, "Usage: patch packs | patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"] [--force] [--json]", 1);
        }

        if (args[0].Equals("packs", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length >= 3)
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[2]}' for 'patch packs'. Usage: patch packs [rom] [--json]", 2);
            if (args.Length >= 2)
            {
                if (CliRuntime.IsOptionToken(args[1]))
                    return CliRuntime.Fail(opts, $"Unknown option '{args[1]}' for 'patch packs'.", 2);
                var packFw = CliRuntime.LoadFirmware(args[1]);
                if (packFw.Image == null)
                    return CliRuntime.Fail(opts, $"No firmware engine recognized '{args[1]}'.", 1);
                var assessed = PatchPackLibrary.AssessAll(packFw.Image, packFw.Detection);
                if (opts.Json)
                {
                    CliRuntime.WriteJson(assessed.Select(a => new
                    {
                        a.Pack.Id,
                        a.Pack.Name,
                        a.Pack.Platform,
                        a.Pack.RiskLevel,
                        RuleCount = a.Pack.Rules.Count,
                        Compatibility = a.Level,
                        a.Reason,
                    }));
                    return 0;
                }
                Console.WriteLine($"Built-in UEFIPatch Packs for {Path.GetFileName(args[1])} ({packFw.Image.Family}):");
                foreach (var a in assessed)
                {
                    string badge = a.Level switch
                    {
                        PatchPackMatchLevel.Compatible => "COMPATIBLE  ",
                        PatchPackMatchLevel.Possible => "POSSIBLE    ",
                        _ => "INCOMPATIBLE",
                    };
                    Console.WriteLine($"  [{badge}] {a.Pack.Id,-24} ({a.Pack.Rules.Count} rules) {a.Pack.Name}");
                    Console.WriteLine($"                 {a.Reason}");
                }
                return 0;
            }

            var packs = PatchPackLibrary.All;
            if (opts.Json)
            {
                CliRuntime.WriteJson(packs.Select(p => new { p.Id, p.Name, p.Platform, p.RiskLevel, RuleCount = p.Rules.Count, p.Description }));
                return 0;
            }
            Console.WriteLine($"Built-in UEFIPatch Packs ({packs.Count}):");
            foreach (var p in packs)
                Console.WriteLine($"  {p.Id,-24} [{p.RiskLevel,-7}] ({p.Rules.Count} rules) {p.Name} — {p.Platform}\n      {p.Description}");
            return 0;
        }

        string romPath = args[0];
        bool dryRun = false;
        var inlineRules = new List<string>();
        var positional = new List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                dryRun = true;
            else if (tok == "-p" || tok.Equals("--patch", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    return CliRuntime.Fail(opts, $"{tok} requires a patch rule string. Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"] [--force] [--json]", 2);
                // QC fix 2026-12-30 (F27): an empty inline rule used to become a success no-op that still reported
                // an outputPath while writing nothing.
                string ruleText = args[++i];
                if (string.IsNullOrWhiteSpace(ruleText))
                    return CliRuntime.Fail(opts, $"{tok} requires a non-empty patch rule string. Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"] [--force] [--json]", 2);
                inlineRules.Add(ruleText);
            }
            else if (tok.StartsWith("--patch=", StringComparison.OrdinalIgnoreCase))
            {
                string ruleText = tok[8..];
                if (string.IsNullOrWhiteSpace(ruleText))
                    return CliRuntime.Fail(opts, "--patch= requires a non-empty patch rule string. Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"] [--force] [--json]", 2);
                inlineRules.Add(ruleText);
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                // A mistyped switch used to fall into the output slot and become a file literally named "--dryrun".
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'patch'. Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"] [--force] [--json]", 2);
            }
            else
            {
                positional.Add(tok);
            }
        }

        var rules = new List<PatchRule>();
        var parseErrors = new List<string>();
        string? outPath = null;
        PatchPack? resolvedPack = null;

        if (inlineRules.Count > 0)
        {
            foreach (var line in inlineRules)
            {
                rules.AddRange(UniversalPatchEngine.ParsePatchesText(line, out var inlineErrs));
                parseErrors.AddRange(inlineErrs);
            }
        }

        bool IsTextPatchFile(string path, out string? error)
        {
            error = null;
            if (!File.Exists(path)) return false;
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex) { error = $"cannot read patch file '{path}': {ex.Message}"; return false; }
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                error = $"patch file '{path}' is not a text patch spec (contains binary/NUL bytes).";
                return false;
            }
            return true;
        }

        bool TryLoadPatchSpec(string spec, out int failCode)
        {
            failCode = 0;
            if (PatchPackLibrary.TryGet(spec, out var pack) && pack != null)
            {
                resolvedPack = pack;
                rules.AddRange(pack.Rules);
                return true;
            }
            if (File.Exists(spec))
            {
                if (!IsTextPatchFile(spec, out string? textErr))
                {
                    failCode = CliRuntime.Fail(opts, textErr!, 1);
                    return false;
                }
                var fileRules = UniversalPatchEngine.ParsePatchesText(File.ReadAllText(spec), out parseErrors);
                rules.AddRange(fileRules);
                return true;
            }
            failCode = CliRuntime.Fail(opts, $"Patch file or built-in pack '{spec}' not found. Run 'patch packs' to list built-in packs.", 1);
            return false;
        }

        // Resolve positional args:
        //   patch <rom> <pack-id|patches.txt> [out]         classic form
        //   patch <rom> <pack-id|patches.txt> [out] -p rule spec + inline rules
        //   patch <rom> -p rule [out]                       inline only: a lone positional is ALWAYS the out path
        //                                                   (never re-parsed as a patch spec even when the output exists)
        if (inlineRules.Count == 0)
        {
            if (positional.Count == 0)
                return CliRuntime.Fail(opts, "Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"]", 1);
            if (positional.Count > 2)
                return CliRuntime.Fail(opts, $"Unexpected argument '{positional[2]}' for 'patch'. Usage: patch <rom> <patches.txt|pack-id> [out] [--dry-run] [-p \"<inline-rule>\"]", 2);
            if (!TryLoadPatchSpec(positional[0], out int failCode)) return failCode;
            if (positional.Count == 2) outPath = positional[1];
        }
        else
        {
            if (positional.Count >= 2)
            {
                // Spec + inline form: only accept positional[0] as a spec when it really names a pack or a text file.
                bool isPack = PatchPackLibrary.TryGet(positional[0], out _);
                bool isText = IsTextPatchFile(positional[0], out string? specErr);
                if (!isPack && !isText)
                {
                    if (specErr != null) return CliRuntime.Fail(opts, specErr, 1);
                    return CliRuntime.Fail(opts, $"Unexpected argument '{positional[1]}' for 'patch'. Usage: patch <rom> -p \"<inline-rule>\" [out] [--dry-run]", 2);
                }
                if (positional.Count > 2)
                    return CliRuntime.Fail(opts, $"Unexpected argument '{positional[2]}' for 'patch'. Usage: patch <rom> <patches.txt|pack-id> [out] -p \"<inline-rule>\"", 2);
                if (!TryLoadPatchSpec(positional[0], out int failCode)) return failCode;
                outPath = positional[1];
            }
            else if (positional.Count == 1)
            {
                outPath = positional[0];
            }
        }

        if (parseErrors.Count > 0)
        {
            foreach (var e in parseErrors) Console.Error.WriteLine($"[PARSE ERROR] {e}");
            if (rules.Count == 0) return CliRuntime.Fail(opts, "patch spec produced no valid rules.", 1);
        }
        // QC fix 2026-12-30 (F27): inline rule text that parses to zero rules must be a refusal, not a success no-op.
        if (inlineRules.Count > 0 && rules.Count == 0)
            return CliRuntime.Fail(opts, "inline patch rule(s) produced no valid rules.", 2);

        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{romPath}'.", 1);

        // Safety (QC D1): a built-in pack must be assessed for compatibility with THIS image before its
        // rules are applied. Previously `patch <rom> <pack-id>` skipped AssessCompatibility entirely and
        // could write 179 hits of an ASRock-AM5 pack into an ASUS Z490 with Verification=PASS.
        if (resolvedPack != null)
        {
            var assess = PatchPackLibrary.AssessCompatibility(resolvedPack, fw.Image, fw.Detection);
            if (assess.Level == PatchPackMatchLevel.Incompatible && !opts.Force)
            {
                // Policy refusal = exit 2 (blocked/refused); the old exit 1 was indistinguishable from a usage error.
                return CliRuntime.Fail(opts,
                    $"Refusing to apply built-in pack '{resolvedPack.Id}': INCOMPATIBLE with this image — {assess.Reason} " +
                    "Use a pack that matches this platform, pass a custom patches file, or add --force to apply anyway.", 2);
            }
            if (assess.Level == PatchPackMatchLevel.Incompatible)
                Console.Error.WriteLine($"[WARN] --force: applying INCOMPATIBLE pack '{resolvedPack.Id}': {assess.Reason}");
        }

        bool isDryRun = dryRun || string.IsNullOrEmpty(outPath);
        FirmwarePatchPlan plan;
        PatchApplySummary summary;

        if (fw.Image is UefiFirmwareImage uefiImg)
        {
            var exec = UefiPatchExecutor.ApplyPatchRules(uefiImg, rules, dryRun: true, allowProtectedOverride: opts.Force);
            plan = exec.Plan;
            summary = exec.Summary;
            foreach (var dup in exec.DuplicateModuleReports) summary.Warnings.Add(dup);
            foreach (var w in exec.Warnings) summary.Warnings.Add(w);
            if (!string.IsNullOrEmpty(exec.Error) && summary.Errors.Count == 0 && summary.TotalHits == 0)
                summary.Warnings.Add(exec.Error);
        }
        else if (fw.Image is AmiLegacyImage amiImg)
        {
            (plan, summary) = amiImg.ApplyPatchRules(rules);
            plan.AllowProtectedRangeOverride = opts.Force;
        }
        else if (fw.Image is AwardImage awdImg)
        {
            (plan, summary) = awdImg.ApplyPatchRules(rules);
            plan.AllowProtectedRangeOverride = opts.Force;
        }
        else if (fw.Image is PhoenixLegacyImage phxImg)
        {
            (plan, summary) = phxImg.ApplyPatchRules(rules);
            plan.AllowProtectedRangeOverride = opts.Force;
        }
        else
        {
            return CliRuntime.Fail(opts, $"Engine '{fw.Engine?.EngineName ?? fw.Image.Family.ToString()}' does not support binary patch execution.", 1);
        }

        // QC D11: expected-hit fingerprint gate. A pack verified on N hits must produce exactly N hits here;
        // a mismatch means this ROM is a different build/platform — hard block unless --force.
        if (resolvedPack?.ExpectedHits is int expHits && summary.TotalHits != expHits)
        {
            string msg = $"pack '{resolvedPack.Id}' expects {expHits} hit(s) on its verified boards but this ROM produced {summary.TotalHits} — " +
                         "this ROM is not the build the pack was verified on.";
            if (opts.Force)
            {
                Console.Error.WriteLine($"[WARN] --force: {msg}");
            }
            else
            {
                if (opts.Json)
                    return CliRuntime.Fail(opts, "expected-hit fingerprint mismatch: " + msg, 2,
                        new { DryRun = isDryRun, ExpectedHits = expHits, ObservedHits = summary.TotalHits });
                Console.Error.WriteLine("error: Refusing: " + msg);
                Console.Error.WriteLine("Use a pack verified for this BIOS build, or pass --force (and --yes) to override.");
                return 2;
            }
        }

        // Protected-region write guard: evaluated for dry-run AND apply (deny-by-default, --allow-protected-regions overrides).
        SafetyGateResult guard = SafetyWiring.EvaluateGuard(fw.Image, fw.Detection, fw.Security, plan);

        if (isDryRun)
        {
            bool guardBlocked = guard.IsBlocked && !opts.AllowProtectedRegions;
            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    DryRun = true,
                    summary.CompactStats,
                    summary.TotalRules,
                    summary.MatchedRules,
                    summary.UnmatchedRules,
                    summary.TotalHits,
                    Hits = summary.Hits.Select(h => new
                    {
                        h.Rule.LineNumber,
                        Target = h.TargetDescription,
                        Offset = $"0x{h.Offset:X}",
                        Original = Convert.ToHexString(h.OriginalBytes),
                        Patched = Convert.ToHexString(h.PatchedBytes),
                    }),
                    summary.Warnings,
                    summary.Errors,
                    Guard = guard,
                    GuardBlocked = guardBlocked,
                    // QC fix 2026-12-30 (F22): non-zero --json exits carry exitCode.
                    ExitCode = guardBlocked ? 2 : summary.Errors.Count > 0 ? 1 : 0,
                });
            }
            else
            {
                Console.WriteLine($"Patch Preview {summary.CompactStats}: {summary.TotalHits} hit(s), {summary.MatchedRules}/{summary.TotalRules} rule(s) matched");
                foreach (var h in summary.Hits)
                    Console.WriteLine($"  [L{h.Rule.LineNumber}] {h.TargetDescription} @ +0x{h.Offset:X}: {Convert.ToHexString(h.OriginalBytes)} -> {Convert.ToHexString(h.PatchedBytes)}");
                Console.WriteLine(guard.RenderText());
                if (guard.IsBlocked && opts.AllowProtectedRegions)
                    Console.WriteLine("  [WARN] --allow-protected-regions: protected-region guard override active — apply would write these regions.");
                foreach (var w in summary.Warnings) Console.WriteLine($"  [WARN] {w}");
                foreach (var e in summary.Errors) Console.Error.WriteLine($"  [ERR]  {e}");
            }
            if (guardBlocked)
            {
                if (!opts.Json) SafetyWiring.PrintGuardRefusal(guard, dryRun: true);
                return 2;
            }
            return summary.Errors.Count > 0 ? 1 : 0;
        }

        if (summary.TotalHits == 0)
        {
            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    Success = true,
                    Hits = 0,
                    summary.MatchedRules,
                    summary.TotalRules,
                    NoOp = true,
                    OutputPath = outPath,
                    // QC fix 2026-12-30 (F27): label the no-op clearly — no output file is written on 0 hits.
                    OutputWritten = false,
                });
            }
            else
            {
                Console.WriteLine($"Nothing to patch {summary.CompactStats} (0 rules matched).");
            }
            return 0;
        }

        // QC2-006: enforced in the actual apply path via the shared guarded write helper
        // (protected-region guard → risk confirmation --yes → rebuild → post-write verifier → WriteBuildResult).
        return GuardedApply.Apply(fw, plan, outPath!, opts,
            declaredRisk: resolvedPack?.RiskLevel ?? SecuritySeverity.Info,
            isPack: resolvedPack != null,
            afterBuild: _ =>
            {
                if (!opts.Json)
                    Console.WriteLine($"Applied patches {summary.CompactStats} across {plan.Operations.Count} target(s).");
            });
    }

    // ---- scan-tables ----

    public static int RunScanTables(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: scan-tables <rom> [--json]", 1);
        if (args.Length > 1)
            return CliRuntime.Fail(opts, $"Unexpected argument '{args[1]}' for 'scan-tables'. Usage: scan-tables <rom> [--json]", 2);
        if (CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'scan-tables'. Usage: scan-tables <rom> [--json]", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        byte[] payload = fw.Detection.Unwrap.Payload;
        var hits = new List<LocatedTableEntry>();

        hits.AddRange(TableLocator.ScanBuffer(payload, "RAW_PAYLOAD"));

        if (fw.Image != null)
        {
            var nodes = new List<FirmwareNode>();
            CollectAllNodes(fw.Image.RootNode, nodes);
            foreach (var n in nodes)
            {
                if (n.DecodedPayload is { Length: >= 16 })
                    hits.AddRange(TableLocator.ScanBuffer(n.DecodedPayload, $"{n.Name} ({n.Id})"));
                else if (n.Kind == FirmwareNodeKind.LegacyModule && n.Codec != CodecId.None)
                {
                    byte[]? dec = fw.Image.ReadNodePayload(n, decompressed: true);
                    if (dec is { Length: >= 16 })
                        hits.AddRange(TableLocator.ScanBuffer(dec, $"{n.Name} ({n.Id})"));
                }
            }
        }

        GpuVbiosParser.TryParse(payload, out var gpuVbios);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new { File = fw.Path, TableCount = hits.Count, Tables = hits, GpuVbios = gpuVbios });
            return 0;
        }

        Console.WriteLine($"Table Locator Scan: {Path.GetFileName(fw.Path)} ({hits.Count} hit(s))");
        foreach (var t in hits)
        {
            Console.WriteLine($"  [{t.Kind,-22}] {t.Name} @ 0x{t.Offset:X} ({t.Length} B) in {t.SourceModule}");
            Console.WriteLine($"      {t.Details}");
            if (t.Items.Count > 0)
                Console.WriteLine($"      Items: {string.Join(", ", t.Items.Take(8))}{(t.Items.Count > 8 ? $" (+{t.Items.Count - 8} more)" : "")}");
        }

        if (gpuVbios != null)
        {
            Console.WriteLine($"\nDiscrete GPU VBIOS Detected: {gpuVbios.VendorName} ({gpuVbios.VendorId:X4}:{gpuVbios.DeviceId:X4}), IFR={gpuVbios.HasNvidiaIfrHeader}, GOP={gpuVbios.HasUefiGop}");
            foreach (var img in gpuVbios.Images)
                Console.WriteLine($"  [{img.Index}] {img.CodeTypeName,-18} @ 0x{img.Offset:X} ({img.TotalSize:N0} B) Csum@+0x{img.ChecksumOffset:X}={(img.ChecksumValid ? "OK" : "BAD")} NPDS={img.HasNpds} NPDE={img.HasNpde}");
        }
        return 0;
    }

    // ---- me ----

    public static int RunMe(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: me <rom> [--extract-me <out>] [--replace-me <file> <out>] [--set-hap on|off <out>] [--json]", 1);

        string? extractMeOut = null, replaceMeFile = null, replaceMeOut = null, setHapVal = null, setHapOut = null;
        for (int i = 1; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok.Equals("--extract-me", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) return CliRuntime.Fail(opts, "--extract-me requires an output path.", 2);
                extractMeOut = args[++i];
            }
            else if (tok.Equals("--replace-me", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 2 >= args.Length) return CliRuntime.Fail(opts, "--replace-me requires <file> <out>.", 2);
                replaceMeFile = args[++i];
                replaceMeOut = args[++i];
            }
            else if (tok.Equals("--set-hap", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 2 >= args.Length) return CliRuntime.Fail(opts, "--set-hap requires on|off <out>.", 2);
                setHapVal = args[++i];
                setHapOut = args[++i];
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'me'. Usage: me <rom> [--extract-me <out>] [--replace-me <file> <out>] [--set-hap on|off <out>] [--json]", 2);
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'me'. Usage: me <rom> [--extract-me <out>] [--replace-me <file> <out>] [--set-hap on|off <out>] [--json]", 2);
            }
        }
        if ((extractMeOut != null ? 1 : 0) + (replaceMeFile != null ? 1 : 0) + (setHapVal != null ? 1 : 0) > 1)
            return CliRuntime.Fail(opts, "Specify only one of --extract-me, --replace-me or --set-hap.", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        byte[] payload = fw.Detection.Unwrap.Payload;
        var ifd = fw.Detection.IntelIfd;
        IntelMeParser.TryParse(payload, ifd, out var me);

        // QC2-006: `me --replace-me/--set-hap` edit the unwrapped payload directly. When the engine image owns the
        // same buffer the write is routed through GuardedApply.ApplyDirect so the protected-region guard (IFD/ME
        // regions are hard blocks), the --yes policy and the post-write verifier run exactly as for plan-based writes.
        bool canGuard = fw.Image != null && ReferenceEquals(fw.Image.RawBytes, payload);

        if (extractMeOut != null)
        {
            if (ifd == null) return CliRuntime.Fail(opts, "No Intel IFD found.", 1);
            byte[] meBlob = IntelMeParser.ExtractRegion(payload, ifd, FlashRegionKind.IntelMe);
            if (CliRuntime.CheckSafeOutputPath(args[0], extractMeOut, opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            File.WriteAllBytes(extractMeOut, meBlob);
            if (opts.Json) CliRuntime.WriteJson(new { Success = true, OutputPath = extractMeOut, Bytes = meBlob.Length });
            else Console.WriteLine($"Extracted Intel ME region ({meBlob.Length:N0} B) -> {extractMeOut}");
            return 0;
        }

        if (replaceMeFile != null)
        {
            if (ifd == null) return CliRuntime.Fail(opts, "No Intel IFD found.", 1);
            byte[] rep = File.ReadAllBytes(replaceMeFile);
            byte[] updated = IntelMeParser.ReplaceRegionInCopy(payload, ifd, FlashRegionKind.IntelMe, rep);
            if (canGuard)
            {
                var meReg = ifd.Regions.FirstOrDefault(r => r.Kind == FlashRegionKind.IntelMe && r.IsUsed && r.Length > 0);
                var plan = meReg != null && meReg.Base >= 0
                    ? GuardedApply.PlanRange(meReg.Base, meReg.Length, $"Intel ME region replace ({rep.Length:N0} B)")
                    : GuardedApply.PlanFromDiff(payload, updated, $"Intel ME region replace ({rep.Length:N0} B)");
                return GuardedApply.ApplyDirect(fw, plan, updated, replaceMeOut!, opts, summary: $"Replaced Intel ME region ({rep.Length:N0} B)");
            }
            if (CliRuntime.CheckSafeOutputPath(args[0], replaceMeOut!, opts) is string repErr)
                return CliRuntime.Fail(opts, repErr, 2);
            File.WriteAllBytes(replaceMeOut!, updated);
            if (opts.Json) CliRuntime.WriteJson(new { Success = true, OutputPath = replaceMeOut, Bytes = updated.Length });
            else Console.WriteLine($"Replaced Intel ME region ({rep.Length:N0} B) -> {replaceMeOut}");
            return 0;
        }

        if (setHapVal != null)
        {
            if (ifd == null) return CliRuntime.Fail(opts, "No Intel IFD found.", 1);
            // Strict on/off: a typo used to silently mean "off" and re-enable the ME.
            string val = setHapVal.Trim().ToLowerInvariant();
            bool? parsed = val is "on" or "1" or "true" ? true
                         : val is "off" or "0" or "false" ? false
                         : null;
            if (parsed == null)
                return CliRuntime.Fail(opts, $"--set-hap expects on|off (got '{setHapVal}'). Refusing to touch the HAP bit.", 2);
            bool enable = parsed.Value;
            if (!ifd.HapStrap.Resolved)
            {
                return CliRuntime.Fail(opts,
                    $"refusing to set HAP: {ifd.HapStrap.Reason}. The HAP/MeAltDisable strap word is generation-specific; " +
                    "blind PCHSTRP0[16] patching corrupts unused straps on CSME 12+. No output written.", 2);
            }
            byte[] updated;
            try
            {
                updated = ifd.SetHapBitInCopy(payload, enable);
            }
            catch (InvalidOperationException ex)
            {
                return CliRuntime.Fail(opts, ex.Message, 2);
            }
            int strapOff = ifd.HapStrap.StrapOffset;
            uint before = strapOff >= 0 && strapOff + 4 <= payload.Length ? BinaryCursor.ReadU32LE(payload, strapOff) : 0;
            uint after = strapOff >= 0 && strapOff + 4 <= updated.Length ? BinaryCursor.ReadU32LE(updated, strapOff) : 0;
            string hapLine = $"Set {ifd.HapFlagName} = {enable} ({ifd.HapStrap.Generation}; PCHSTRP{ifd.HapStrap.WordIndex} @0x{strapOff:X}: 0x{before:X8} -> 0x{after:X8})";
            if (canGuard && strapOff >= 0)
            {
                var plan = GuardedApply.PlanRange(strapOff, 4, $"{ifd.HapFlagName} strap word (PCHSTRP{ifd.HapStrap.WordIndex} @0x{strapOff:X})");
                return GuardedApply.ApplyDirect(fw, plan, updated, setHapOut!, opts, summary: hapLine,
                    afterBuild: _ => { if (!opts.Json) Console.WriteLine($"{hapLine} -> {setHapOut}"); });
            }
            if (CliRuntime.CheckSafeOutputPath(args[0], setHapOut!, opts) is string hapErr)
                return CliRuntime.Fail(opts, hapErr, 2);
            File.WriteAllBytes(setHapOut!, updated);
            if (opts.Json) CliRuntime.WriteJson(new { Success = true, OutputPath = setHapOut, Summary = hapLine });
            else Console.WriteLine($"{hapLine} -> {setHapOut}");
            return 0;
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new { File = fw.Path, Ifd = ifd, IntelMe = me });
            return 0;
        }

        Console.WriteLine($"=== Intel IFD & ME/CSME Summary: {Path.GetFileName(fw.Path)} ===");
        if (ifd != null)
        {
            Console.WriteLine($"IFD Version:  v{ifd.Version} (Sig @ 0x{ifd.SignatureOffset:X}, FRBA=0x{ifd.Frba:X}, FMBA=0x{ifd.Fmba:X}, FPSBA=0x{ifd.Fpsba:X})");
            Console.WriteLine($"Host FLMSTR1: {(ifd.IsHostAccessUnlocked ? "UNLOCKED" : "LOCKED")} (Raw=0x{ifd.HostMaster?.RawValue:X8}, R=0x{ifd.HostMaster?.ReadAccessMask:X}, W=0x{ifd.HostMaster?.WriteAccessMask:X})");
            Console.WriteLine($"{ifd.HapFlagName}: {(ifd.HapOrMeAltDisableSet?.ToString() ?? "Unknown")} (PCHSTRP0={(ifd.PchStrap0.HasValue ? $"0x{ifd.PchStrap0.Value:X8}" : "N/A")})");
            Console.WriteLine(ifd.HapStrap.Resolved
                ? $"  HAP strap: PCHSTRP{ifd.HapStrap.WordIndex}[{ifd.HapStrap.BitIndex}] @0x{ifd.HapStrap.StrapOffset:X} = 0x{ifd.HapStrap.WordValue:X8} ({ifd.HapStrap.Generation}; {ifd.HapStrap.Layout})"
                : $"  HAP strap: unresolved — {ifd.HapStrap.Reason}");
            if (ifd.VsccEntries.Count > 0)
            {
                Console.WriteLine($"VSCC SPI Flash Table ({ifd.VsccEntries.Count} entries):");
                foreach (var v in ifd.VsccEntries)
                {
                    var chip = TableLocator.LookupSpiChip(v.ManufacturerId, v.DeviceId0, v.DeviceId1);
                    Console.WriteLine($"  JEDEC {v.JedecHex} ({chip?.Name ?? "Unknown SPI"}) VSCC=0x{v.RawVscc:X8}");
                }
            }
        }
        else
        {
            Console.WriteLine("No Intel Flash Descriptor present.");
        }

        if (me != null)
        {
            Console.WriteLine($"\nIntel ME / CSME @ 0x{me.RegionOffset:X} ({me.RegionLength:N0} B):");
            Console.WriteLine($"  Version:   {me.VersionString} ({me.SkuHint})");
            Console.WriteLine($"  $FPT:      @ 0x{me.FptOffset:X}, HeaderVer=0x{me.HeaderVersion:X2}, Checksum={(me.FptChecksumValid ? "OK" : "BAD")}, $CPD={me.HasCpd}");
            Console.WriteLine($"  Partitions ({me.Partitions.Count}):");
            foreach (var p in me.Partitions)
                Console.WriteLine($"    - {p.Name,-6} Owner={p.Owner,-6} Off=0x{p.Offset:X8} Len={p.Length,10:N0} B Flags=0x{p.Flags:X8}");
        }
        else
        {
            Console.WriteLine("\nNo Intel ME $FPT partition table detected.");
        }

        return 0;
    }

    // ---- package ----

    public static int RunPackage(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: package <rom> <out> [--rewrap <orig-cap>] [--recovery-sheet] [--json]", 1);

        string inPath = args[0];
        string outPath = args[1];
        if (CliRuntime.IsOptionToken(inPath) || CliRuntime.IsOptionToken(outPath))
            return CliRuntime.Fail(opts, $"Unknown option for 'package'. Usage: package <rom> <out> [--rewrap <orig-cap>] [--recovery-sheet] [--json]", 2);
        string? rewrapFrom = null;
        bool writeSheet = false;

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i].Equals("--rewrap", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) return CliRuntime.Fail(opts, "--rewrap requires an original capsule path.", 2);
                rewrapFrom = args[++i];
            }
            else if (args[i].Equals("--recovery-sheet", StringComparison.OrdinalIgnoreCase))
                writeSheet = true;
            else if (CliRuntime.IsOptionToken(args[i]))
                return CliRuntime.Fail(opts, $"Unknown option '{args[i]}' for 'package'. Usage: package <rom> <out> [--rewrap <orig-cap>] [--recovery-sheet] [--json]", 2);
            else
                return CliRuntime.Fail(opts, $"Unexpected argument '{args[i]}' for 'package'. Usage: package <rom> <out> [--rewrap <orig-cap>] [--recovery-sheet] [--json]", 2);
        }

        if (CliRuntime.CheckSafeOutputPath(inPath, outPath, opts) is string pathErr)
            return CliRuntime.Fail(opts, pathErr, 2);

        byte[] rawPayload = File.ReadAllBytes(inPath);
        byte[] outputBytes = rawPayload;
        byte[] origForSheet = rawPayload;

        if (!string.IsNullOrEmpty(rewrapFrom))
        {
            origForSheet = File.ReadAllBytes(rewrapFrom);
            outputBytes = CapsuleUnwrapper.RewrapWithOriginalCapsule(origForSheet, rawPayload, Path.GetFileName(rewrapFrom));
        }

        File.WriteAllBytes(outPath, outputBytes);

        string? sheetPath = null;
        if (writeSheet)
        {
            var det = FirmwareDetector.Detect(outputBytes, Path.GetFileName(outPath));
            var sec = CliRuntime.SecurityAnalyzer.AnalyzeFull(det.Unwrap.Payload, det.Container);
            IntelMeParser.TryParse(det.Unwrap.Payload, det.IntelIfd, out var meInfo);
            var ver = new VerificationResult();
            ver.Checks.Add(UniversalSecurityAnalyzer.ValidateFitPointers(det.Unwrap.Payload, det.Container));

            string md = FlashRecoverySheetGenerator.Generate(
                origForSheet, outputBytes, Path.GetFileName(rewrapFrom ?? inPath), Path.GetFileName(outPath),
                det, sec, meInfo, ver);
            sheetPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".", Path.GetFileNameWithoutExtension(outPath) + "_flash_and_recovery.md");
            File.WriteAllText(sheetPath, md);
        }

        if (opts.Json)
            CliRuntime.WriteJson(new { OutputPath = outPath, OutputSize = outputBytes.Length, RewrappedFrom = rewrapFrom, RecoverySheetPath = sheetPath });
        else
        {
            Console.WriteLine($"Packaged {outputBytes.Length:N0} B -> {outPath}" + (rewrapFrom != null ? $" (re-wrapped from {Path.GetFileName(rewrapFrom)})" : ""));
            if (sheetPath != null) Console.WriteLine($"Recovery sheet written -> {sheetPath}");
        }
        return 0;
    }

    // ---- diff (two-ROM crossflash diff) ----

    public static int RunDiff(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: diff <romA> <romB> [--json]", 1);
        if (args.Length > 2)
            return CliRuntime.Fail(opts, $"Unexpected argument '{args[2]}' for 'diff'. Usage: diff <romA> <romB> [--json]", 2);
        if (CliRuntime.IsOptionToken(args[0]) || CliRuntime.IsOptionToken(args[1]))
            return CliRuntime.Fail(opts, "Unknown option for 'diff'. Usage: diff <romA> <romB> [--json]", 2);

        var a = CliRuntime.LoadFirmware(args[0]);
        var b = CliRuntime.LoadFirmware(args[1]);
        var byteDiff = ByteDiff.Compare(a.Detection.Unwrap.Payload, b.Detection.Unwrap.Payload);

        var nodesA = IndexModules(a.Image);
        var nodesB = IndexModules(b.Image);

        var added = new List<string>();
        var removed = new List<string>();
        var modified = new List<string>();

        foreach (var (k, vB) in nodesB)
        {
            if (!nodesA.TryGetValue(k, out var vA))
                added.Add($"{k} ({vB.Name}, {vB.Length:N0} B)");
            else if (vA.Length != vB.Length || !BytesEqual(vA.Payload, vB.Payload))
                modified.Add($"{k} ({vB.Name}: {vA.Length:N0} B -> {vB.Length:N0} B)");
        }
        foreach (var (k, vA) in nodesA)
        {
            if (!nodesB.ContainsKey(k))
                removed.Add($"{k} ({vA.Name}, {vA.Length:N0} B)");
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                RomA = a.Path,
                RomB = b.Path,
                byteDiff.IsIdentical,
                byteDiff.TotalChangedBytes,
                RangeCount = byteDiff.Ranges.Count,
                AddedModules = added,
                RemovedModules = removed,
                ModifiedModules = modified,
            });
            return 0;
        }

        Console.WriteLine($"=== Two-ROM Crossflash Diff ===");
        Console.WriteLine($"A: {a.Path} ({a.Detection.Family}, {a.Detection.Unwrap.Payload.Length:N0} B)");
        Console.WriteLine($"B: {b.Path} ({b.Detection.Family}, {b.Detection.Unwrap.Payload.Length:N0} B)");
        Console.WriteLine($"Bytes:    {(byteDiff.IsIdentical ? "IDENTICAL" : $"{byteDiff.TotalChangedBytes:N0} byte(s) differ across {byteDiff.Ranges.Count} range(s)")}");
        Console.WriteLine($"Modules:  +{added.Count} added, -{removed.Count} removed, ~{modified.Count} modified");
        foreach (var s in added.Take(25)) Console.WriteLine($"  + {s}");
        foreach (var s in removed.Take(25)) Console.WriteLine($"  - {s}");
        foreach (var s in modified.Take(25)) Console.WriteLine($"  ~ {s}");
        return 0;
    }

    // ---- legacy mirror4m ----

    public static int RunLegacy(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 3 || !args[0].Equals("mirror4m", StringComparison.OrdinalIgnoreCase))
            return CliRuntime.Fail(opts, "Usage: legacy mirror4m <2mb-rom> <4mb-out> [--json]", 1);
        if (args.Length > 3)
            return CliRuntime.Fail(opts, $"Unexpected argument '{args[3]}' for 'legacy mirror4m'. Usage: legacy mirror4m <2mb-rom> <4mb-out> [--json]", 2);
        if (CliRuntime.IsOptionToken(args[1]) || CliRuntime.IsOptionToken(args[2]))
            return CliRuntime.Fail(opts, "Unknown option for 'legacy mirror4m'. Usage: legacy mirror4m <2mb-rom> <4mb-out> [--json]", 2);

        if (CliRuntime.CheckSafeOutputPath(args[1], args[2], opts) is string pathErr)
            return CliRuntime.Fail(opts, pathErr, 2);

        byte[] rom2m = File.ReadAllBytes(args[1]);
        if (rom2m.Length != 2 * 1024 * 1024)
            return CliRuntime.Fail(opts, $"Expected a 2 MB (2,097,152 B) input ROM, got {rom2m.Length:N0} B.", 1);

        byte[] half = (byte[])rom2m.Clone();
        // Recalculate $BCS 32-bit BootBlock dword checksum if present in top 64 KB
        bool fixedBcs = TryFixAmiBcsChecksum(half);

        byte[] rom4m = new byte[4 * 1024 * 1024];
        Buffer.BlockCopy(half, 0, rom4m, 0, half.Length);
        Buffer.BlockCopy(half, 0, rom4m, half.Length, half.Length);

        string outPath = args[2];
        File.WriteAllBytes(outPath, rom4m);

        if (opts.Json)
            CliRuntime.WriteJson(new { OutputPath = outPath, OutputSize = rom4m.Length, BcsChecksumRecalculated = fixedBcs });
        else
            Console.WriteLine($"Mirrored 2 MB -> 4 MB SPI ROM ({rom4m.Length:N0} B, $BCS={(fixedBcs ? "recalculated" : "not present")}) -> {outPath}");
        return 0;
    }

    private static bool TryFixAmiBcsChecksum(byte[] rom2m)
    {
        int bbStart = rom2m.Length - 0x10000;
        var bb = rom2m.AsSpan(bbStart, 0x10000);
        int bcsRel = bb.IndexOf("$BCS"u8);
        if (bcsRel < 0 || bcsRel + 8 > bb.Length) return false;

        int csumOff = bcsRel + 4;
        BinaryCursor.WriteU32LE(bb, csumOff, 0);
        uint sum = Checksums.Sum32LE(bb);
        BinaryCursor.WriteU32LE(bb, csumOff, unchecked(0u - sum));
        return true;
    }

    private static Dictionary<string, (string Name, int Length, byte[]? Payload)> IndexModules(IFirmwareImage? img)
    {
        var map = new Dictionary<string, (string, int, byte[]?)>(StringComparer.OrdinalIgnoreCase);
        if (img == null) return map;
        var nodes = new List<FirmwareNode>();
        CollectAllNodes(img.RootNode, nodes);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            if (n.Kind is not (FirmwareNodeKind.FfsFile or FirmwareNodeKind.LegacyModule)) continue;
            string baseKey = n.FileGuid.HasValue ? n.FileGuid.Value.ToString().ToUpperInvariant()
                : (!string.IsNullOrEmpty(n.ModuleId) ? $"MOD:{n.ModuleId}" : n.Id);
            counts.TryGetValue(baseKey, out int idx);
            counts[baseKey] = idx + 1;
            string key = idx == 0 ? baseKey : $"{baseKey}#{idx}";
            byte[]? raw = img.ReadNodePayload(n, decompressed: false);
            map[key] = (n.Name, n.Length, raw);
        }
        return map;
    }

    private static bool BytesEqual(byte[]? a, byte[]? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        return a.AsSpan().SequenceEqual(b);
    }

    internal static void CollectAllNodes(FirmwareNode root, List<FirmwareNode> list)
    {
        list.Add(root);
        foreach (var c in root.Children)
            CollectAllNodes(c, list);
    }
}
