using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Safety;

namespace BiosStudio.Cli.Commands;

internal static class InspectAndSecurityCommands
{
    public static int RunInspect(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: inspect <rom> [--json]", 1);
        if (args.Length > 1)
        {
            string extra = args[1];
            return CliRuntime.Fail(opts,
                CliRuntime.IsOptionToken(extra)
                    ? $"Unknown option '{extra}' for 'inspect'. Usage: inspect <rom> [--json]"
                    : $"Unexpected argument '{extra}' for 'inspect'. Usage: inspect <rom> [--json]", 2);
        }
        if (CliRuntime.IsOptionToken(args[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{args[0]}' for 'inspect'. Usage: inspect <rom> [--json]", 2);

        var fw = CliRuntime.LoadFirmware(args[0]);
        var payload = fw.Detection.Unwrap.Payload;
        int nodeCount = fw.Image != null ? CliRuntime.CountNodes(fw.Image.RootNode) : 0;

        int ucodeCount = 0;
        var scanErrors = new List<string>();
        if (fw.Image != null)
        {
            var ucodeEng = CliRuntime.ResolveMicrocodeEngine(fw.Image);
            if (ucodeEng != null)
            {
                try { ucodeCount = ucodeEng.Scan(fw.Image).Count; }
                catch (Exception ex) { ucodeCount = 0; scanErrors.Add($"microcode scan failed: {ex.Message}"); }
            }
        }

        int imageSlotCount = 0;
        if (fw.Image != null)
        {
            var imgEng = CliRuntime.ResolveImageSlotEngine(fw.Image);
            if (imgEng != null)
            {
                try { imageSlotCount = imgEng.Scan(fw.Image).Count; }
                catch (Exception ex) { imageSlotCount = 0; scanErrors.Add($"image-slot scan failed: {ex.Message}"); }
            }
        }

        var opRoms = OptionRomParser.Scan(payload);
        var acpiTables = AcpiTableParser.ScanTables(payload);
        var smbiosEps = SmbiosDmiParser.ScanEntryPoints(payload);

        // Deep scan (raw payload + every decompressed section/node) — the same buffer set the
        // `tables` command uses. Inspect previously counted raw-only hits, so a 16 MB ASUS ROM
        // with its ACPI/SMBIOS inside LZMA sections reported 0 while the GUI showed 59/64.
        {
            var deep = MicrocodeImageTableCommands.CollectScannableBuffers(fw, payload);
            var acpiList = new List<AcpiTableEntry>();
            var smbiosList = new List<SmbiosEntryPoint>();
            var opromList = new List<OptionRomEntry>();
            foreach (var (_, buf, _) in deep)
            {
                acpiList.AddRange(AcpiTableParser.ScanTables(buf));
                smbiosList.AddRange(SmbiosDmiParser.ScanEntryPoints(buf));
                opromList.AddRange(OptionRomParser.Scan(buf));
            }
            acpiTables = acpiList;
            smbiosEps = smbiosList;
            opRoms = opromList;
        }

        var setup = fw.Image?.Setup;
        bool isZipArchive = fw.OriginalBytes.Length >= 4
            && fw.OriginalBytes[0] == (byte)'P'
            && fw.OriginalBytes[1] == (byte)'K'
            && fw.OriginalBytes[2] == 0x03
            && fw.OriginalBytes[3] == 0x04;
        string? archiveHint = isZipArchive
            ? "Input appears to be a ZIP archive — extract the ROM file first."
            : null;

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                File = fw.Path,
                OriginalSize = fw.OriginalBytes.Length,
                PayloadSize = payload.Length,
                Family = fw.Detection.Family,
                DetectionConfidence = fw.Detection.Confidence,
                Engine = fw.Engine?.EngineName,
                ArchiveHint = archiveHint,
                Wrapper = new
                {
                    fw.Detection.Container.WrapperKind,
                    fw.Detection.Container.Description,
                    fw.Detection.Container.PayloadOffset,
                    fw.Detection.Container.PayloadLength,
                    fw.Detection.Container.IsSigned,
                    fw.Detection.Container.IsPartialUpdate,
                    fw.Detection.Container.VendorHint,
                    fw.Detection.Container.VersionHint,
                    fw.Detection.Container.BoardIdHint,
                },
                Regions = fw.Detection.Container.Regions,
                Security = new
                {
                    fw.Security.HighestSeverity,
                    fw.Security.HasBrickRisk,
                    BootGuardProfile = fw.Security.BootGuard.Profile,
                    fw.Security.IntelBiosGuardPresent,
                    fw.Security.AmdPsbSigned,
                    fw.Security.HasCapsuleSignature,
                    ProtectedRangeCount = fw.Security.ProtectedRanges.Count,
                    FindingCount = fw.Security.Findings.Count,
                },
                Modules = new { NodeCount = nodeCount },
                Setup = setup == null
                    ? null
                    : new
                    {
                        setup.SourceDescription,
                        Forms = setup.Forms.Count,
                        Questions = setup.AllQuestions.Count,
                        Suppressions = setup.Suppressions.Count,
                        setup.CanEditDefaults,
                        setup.CanToggleVisibility,
                        setup.CanRenameStrings,
                    },
                Counts = new
                {
                    Microcode = ucodeCount,
                    ImageSlots = imageSlotCount,
                    OptionRoms = opRoms.Count,
                    AcpiTables = acpiTables.Count,
                    SmbiosEntryPoints = smbiosEps.Count,
                },
                fw.Detection.Evidence,
                ScanErrors = scanErrors,
            });
            return 0;
        }

        Console.WriteLine($"=== BIOSAnything Universal Firmware Inspection ===");
        Console.WriteLine($"File:         {fw.Path} ({fw.OriginalBytes.Length:N0} B)");
        if (archiveHint != null)
            Console.WriteLine($"Hint:         {archiveHint}");
        Console.WriteLine($"Wrapper:      {fw.Detection.Container.WrapperKind} — {fw.Detection.Container.Description}");
        if (!string.IsNullOrEmpty(fw.Detection.Container.VendorHint) || !string.IsNullOrEmpty(fw.Detection.Container.VersionHint))
            Console.WriteLine($"Metadata:     Vendor={fw.Detection.Container.VendorHint ?? "-"}, Version={fw.Detection.Container.VersionHint ?? "-"}, Board={fw.Detection.Container.BoardIdHint ?? "-"}");
        Console.WriteLine($"Family:       {fw.Detection.Family} (confidence {fw.Detection.Confidence}%, engine: {fw.Engine?.EngineName ?? "none"})");
        if (fw.Detection.Evidence.Count > 0)
            Console.WriteLine($"Evidence:     {string.Join("; ", fw.Detection.Evidence)}");

        if (fw.Detection.Container.Regions.Count > 0)
        {
            Console.WriteLine($"Flash Regions ({fw.Detection.Container.Regions.Count}):");
            foreach (var r in fw.Detection.Container.Regions)
                Console.WriteLine($"  - {r.Kind,-18} 0x{r.Offset:X8}..0x{r.EndOffset:X8} ({r.Length,10:N0} B) {(r.IsReadOnly ? "[RO]" : "[RW]")} {r.Name}");
        }

        Console.WriteLine($"Security:     Highest={fw.Security.HighestSeverity}, BrickRisk={fw.Security.HasBrickRisk}, BootGuard={fw.Security.BootGuard.Profile}, BiosGuard={fw.Security.IntelBiosGuardPresent}, AmdPsb={fw.Security.AmdPsbSigned}");
        Console.WriteLine($"              Findings={fw.Security.Findings.Count}, ProtectedRanges={fw.Security.ProtectedRanges.Count}");
        Console.WriteLine($"Structure:    TreeNodes={nodeCount}, Setup={(setup != null ? $"{setup.Forms.Count} forms / {setup.AllQuestions.Count} questions" : "none")}");
        Console.WriteLine($"Payloads:     Microcode={ucodeCount}, ImageSlots={imageSlotCount}, OptionROMs={opRoms.Count}, ACPI={acpiTables.Count}, SMBIOS_EP={smbiosEps.Count}");
        foreach (var se in scanErrors)
            Console.Error.WriteLine($"  [scan warning] {se}");
        return 0;
    }

    public static int RunSecurity(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 1)
            return CliRuntime.Fail(opts, "Usage: security <rom> [--unlock-ifd <out>] [--json]", 1);

        string? unlockOut = null;
        var pos = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok.Equals("--unlock-ifd", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || CliRuntime.IsOptionToken(args[i + 1]))
                    return CliRuntime.Fail(opts, "--unlock-ifd requires an output path.", 2);
                unlockOut = args[++i];
            }
            else if (CliRuntime.IsOptionToken(tok))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'security'. Usage: security <rom> [--unlock-ifd <out>] [--json]", 2);
            }
            else
            {
                pos.Add(tok);
            }
        }
        if (pos.Count != 1)
            return CliRuntime.Fail(opts, "Usage: security <rom> [--unlock-ifd <out>] [--json]", pos.Count == 0 ? 1 : 2);

        var fw = CliRuntime.LoadFirmware(pos[0]);
        var sec = fw.Security;
        var ifd = fw.Detection.IntelIfd;

        if (!string.IsNullOrEmpty(unlockOut))
        {
            if (ifd == null)
                return CliRuntime.Fail(opts, "No Intel Flash Descriptor found; cannot unlock IFD.", 1);
            if (fw.Image == null)
                return CliRuntime.Fail(opts, $"No firmware engine recognized '{fw.Path}'; cannot guard the IFD write.", 1);

            byte[] payload = fw.Detection.Unwrap.Payload;
            byte[] unlocked = ifd.UnlockHostAccess(payload);
            bool capsuleStripped = payload.Length != fw.OriginalBytes.Length;

            // Route the FLMSTR edit through the guarded write path (guard → --yes policy → backup → verify):
            // the flash descriptor is a hard-block zone, so --allow-protected-regions is required, and the FLMSTR
            // change itself is confirmed like any other raw region write.
            var unlockPlan = GuardedApply.PlanFromDiff(payload, unlocked, "Intel IFD host-access unlock (FLMSTR)");
            string unlockSummary = $"Intel IFD host-access unlock (v{ifd.Version} FLMSTR1)" +
                                   (capsuleStripped ? "; output is the unwrapped firmware payload (vendor capsule removed)" : "");
            if (!opts.Json)
                Console.WriteLine($"Unlocking Intel IFD v{ifd.Version} FLMSTR1 -> {unlockOut} ({unlocked.Length:N0} B)");
            if (capsuleStripped && !opts.Json)
                Console.Error.WriteLine("note: output is the unwrapped firmware payload (vendor capsule removed); the 4 KB vendor capsule was not re-wrapped.");
            int unlockRc = GuardedApply.ApplyDirect(fw, unlockPlan, unlocked, unlockOut, opts, summary: unlockSummary);
            if (unlockRc != 0) return unlockRc;
            // In --json mode the single write-result document above is the command output (no second security report doc).
            if (opts.Json) return 0;
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                File = fw.Path,
                sec.HighestSeverity,
                sec.HasBrickRisk,
                sec.BootGuard,
                sec.IntelBiosGuardPresent,
                sec.AmdPsbSigned,
                sec.HasCapsuleSignature,
                sec.CapsuleSignatureKind,
                Ifd = ifd == null ? null : new { ifd.Version, ifd.IsHostAccessUnlocked, HostMaster = ifd.HostMaster },
                sec.ProtectedRanges,
                sec.Findings,
                UnlockedIfdOut = unlockOut,
            });
            return 0;
        }

        Console.WriteLine($"=== Anti-Brick Security Audit: {Path.GetFileName(fw.Path)} ===");
        Console.WriteLine($"Overall Risk:       {sec.HighestSeverity} (BrickRisk={sec.HasBrickRisk})");
        Console.WriteLine($"Intel Boot Guard:   {sec.BootGuard.Profile} — {sec.BootGuard.Summary}");
        if (sec.BootGuard.FitPresent)
            Console.WriteLine($"  FIT @ 0x{sec.BootGuard.FitOffset:X} | ACM={sec.BootGuard.HasStartupAcm}, KM(0x0B)={sec.BootGuard.HasKeyManifest}, BPM(0x0C)={sec.BootGuard.HasBootPolicyManifest}");
        Console.WriteLine($"Intel BIOS Guard:   {(sec.IntelBiosGuardPresent ? "PRESENT (_AMIPFAT/BGUP)" : "Not detected")}");
        Console.WriteLine($"AMD PSB:            {(sec.AmdPsbSigned ? "SIGNED ($PSP 0x05/0x07)" : "Not detected")}");
        Console.WriteLine($"Vendor Signature:   {(sec.HasCapsuleSignature ? sec.CapsuleSignatureKind ?? "Present" : "None")}");
        if (ifd != null)
            Console.WriteLine($"Intel IFD v{ifd.Version}:       Host FLMSTR1 {(ifd.IsHostAccessUnlocked ? "UNLOCKED" : "LOCKED")} (Read=0x{ifd.HostMaster?.ReadAccessMask:X}, Write=0x{ifd.HostMaster?.WriteAccessMask:X})");

        if (sec.ProtectedRanges.Count > 0)
        {
            Console.WriteLine($"\nProtected Ranges ({sec.ProtectedRanges.Count}):");
            foreach (var pr in sec.ProtectedRanges)
                Console.WriteLine($"  [{pr.Severity}] 0x{pr.Offset:X8}..0x{pr.EndOffset:X8} ({pr.Length,9:N0} B) {pr.Name} — {pr.Reason}");
        }

        if (sec.Findings.Count > 0)
        {
            Console.WriteLine($"\nFindings ({sec.Findings.Count}):");
            foreach (var f in sec.Findings)
            {
                Console.WriteLine($"  [{f.Severity}] {f.Code}: {f.Title}");
                Console.WriteLine($"      {f.Details}");
                if (!string.IsNullOrEmpty(f.Recommendation))
                    Console.WriteLine($"      Advice: {f.Recommendation}");
            }
        }

        return 0;
    }

    public static int RunUnwrap(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: unwrap <input> <out> [--json]", 1);
        if (args.Length > 2 || CliRuntime.IsOptionToken(args[0]) || CliRuntime.IsOptionToken(args[1]))
            return CliRuntime.Fail(opts, "Usage: unwrap <input> <out> [--json]", 2);

        string inPath = args[0];
        string outPath = args[1];
        if (CliRuntime.CheckSafeOutputPath(inPath, outPath, opts) is string pathErr)
            return CliRuntime.Fail(opts, pathErr, 2);
        byte[] raw = File.ReadAllBytes(inPath);
        var res = CapsuleUnwrapper.Unwrap(raw, Path.GetFileName(inPath));

        File.WriteAllBytes(outPath, res.Payload);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Input = inPath,
                Output = outPath,
                OriginalSize = raw.Length,
                PayloadSize = res.Payload.Length,
                res.Container,
                PfsSections = res.PfsSections.Select(s => new { s.Guid, s.VersionString, DataSize = s.Data.Length, s.IsSigned }),
                res.IFlashChunks,
            });
            return 0;
        }

        Console.WriteLine($"Unwrapped {res.Container.WrapperKind}: {res.Container.Description}");
        Console.WriteLine($"  Input:   {inPath} ({raw.Length:N0} B)");
        Console.WriteLine($"  Output:  {outPath} ({res.Payload.Length:N0} B, offset 0x{res.Container.PayloadOffset:X})");
        Console.WriteLine($"  Signed={res.Container.IsSigned}, PartialUpdate={res.Container.IsPartialUpdate}, Vendor={res.Container.VendorHint ?? "-"}, Version={res.Container.VersionHint ?? "-"}");
        foreach (var sec in res.PfsSections)
            Console.WriteLine($"  PFS Section {sec.Guid} v{sec.VersionString}: {sec.Data.Length:N0} B {(sec.IsSigned ? "[Signed]" : "")}");
        foreach (var ch in res.IFlashChunks)
            Console.WriteLine($"  IFlash Chunk {ch.Tag} @ 0x{ch.Offset:X}: Full={ch.FullSize:N0} B, Used={ch.UsedSize:N0} B");
        foreach (var w in res.Container.Warnings)
            Console.WriteLine($"  [WARN] {w}");
        return 0;
    }

    public static int RunVerify(string[] args, CliGlobalOptions opts)
    {
        bool byModule = false;
        var positional = new List<string>();
        foreach (var a in args)
        {
            if (a.Equals("--by-module", StringComparison.OrdinalIgnoreCase)) byModule = true;
            else if (CliRuntime.IsOptionToken(a))
                return CliRuntime.Fail(opts, $"Unknown option '{a}' for 'verify'. Usage: verify <orig-rom> <mod-rom> [--by-module] [--json]", 2);
            else positional.Add(a);
        }

        if (positional.Count < 2)
            return CliRuntime.Fail(opts, "Usage: verify <orig-rom> <mod-rom> [--by-module] [--json]", 1);
        if (positional.Count > 2)
            return CliRuntime.Fail(opts, $"Unexpected argument '{positional[2]}' for 'verify'. Usage: verify <orig-rom> <mod-rom> [--by-module] [--json]", 2);

        var orig = CliRuntime.LoadFirmware(positional[0]);
        var mod = CliRuntime.LoadFirmware(positional[1]);

        var origBytes = orig.Detection.Unwrap.Payload;
        var modBytes = mod.Detection.Unwrap.Payload;
        var diff = ByteDiff.Compare(origBytes, modBytes);

        var touchedProtected = orig.Security.CheckModifiedRanges(
            diff.Ranges.Select(r => (r.Start, r.Length)));

        // QC fix 2026-12-30 (F20): the legacy SecurityReport protected-range list only holds a couple of hardware
        // ranges (FIT/ACM); the real write guard is the deny-by-default zone model (Intel FD/ME/GbE, BootBlock FV
        // core files, NVRAM/FTW, Boot Guard ranges) every write path evaluates. Run that same guard over the diff
        // plan so a diff inside a Block zone (e.g. an Intel Flash Descriptor header byte) cannot verify as PASS.
        SafetyGateResult? zoneGuard = null;
        try
        {
            var guardImage = mod.Image ?? orig.Image;
            if (guardImage != null)
            {
                var verifyGuardPlan = GuardedApply.PlanFromDiff(origBytes, modBytes, "verify diff");
                zoneGuard = SafetyWiring.EvaluateGuard(guardImage, mod.Detection, mod.Security, verifyGuardPlan);
            }
        }
        catch { zoneGuard = null; }
        IReadOnlyList<SafetyGateHit> blockedZoneHits = zoneGuard?.BlockedHits ?? Array.Empty<SafetyGateHit>();
        IReadOnlyList<SafetyGateHit> confirmZoneHits = zoneGuard?.ConfirmHits ?? Array.Empty<SafetyGateHit>();

        string protectedDetail;
        if (touchedProtected.Count == 0 && blockedZoneHits.Count == 0)
        {
            protectedDetail = "0 protected ranges modified";
            if (confirmZoneHits.Count > 0)
                protectedDetail += $"; {confirmZoneHits.Count} confirm-tier protected-zone hit(s): " +
                                   string.Join(", ", confirmZoneHits.Select(h => h.Zone.Name).Distinct());
        }
        else
        {
            var parts = new List<string>();
            if (blockedZoneHits.Count > 0)
                parts.Add($"{blockedZoneHits.Count} blocked write-guard zone hit(s): " +
                          string.Join(", ", blockedZoneHits.Select(h => $"{h.Zone.Name} @ 0x{h.Zone.Offset:X8}..0x{h.Zone.EndOffset:X8}").Distinct()));
            if (touchedProtected.Count > 0)
                parts.Add($"{touchedProtected.Count} protected range(s) touched: {string.Join(", ", touchedProtected.Select(p => p.Name))}");
            if (confirmZoneHits.Count > 0)
                parts.Add($"{confirmZoneHits.Count} confirm-tier protected-zone hit(s): " +
                          string.Join(", ", confirmZoneHits.Select(h => h.Zone.Name).Distinct()));
            protectedDetail = string.Join("; ", parts);
        }

        var checks = new List<VerificationCheck>
        {
            new()
            {
                Name = "ROM Size Match",
                Passed = origBytes.Length == modBytes.Length,
                Detail = $"orig={origBytes.Length:N0} B, mod={modBytes.Length:N0} B",
            },
            new()
            {
                Name = "Protected Range Safety",
                Passed = touchedProtected.Count == 0 && blockedZoneHits.Count == 0,
                Detail = protectedDetail,
            },
            BiosStudio.Core.Security.UniversalSecurityAnalyzer.ValidateFitPointers(modBytes, mod.Detection.Container),
        };

        if (mod.Detection.AmdEfs != null)
        {
            bool allFletcherOk = mod.Detection.AmdEfs.Directories.All(d => d.ChecksumValid);
            checks.Add(new VerificationCheck
            {
                Name = "AMD Directory Fletcher-32",
                Passed = allFletcherOk,
                Detail = $"{mod.Detection.AmdEfs.Directories.Count(d => d.ChecksumValid)}/{mod.Detection.AmdEfs.Directories.Count} directories valid",
            });
        }

        // BUG-06 fix: ACPI regression check vs orig (do not false-fail on stock unpopulated templates like DMAR!).
        // QC fix 2026-12-30: a stock-unpopulated (checksum-BAD) table that is merely relocated by a layout change
        // (an FFS file moved → the byte diff covers its new offset) was counted as a regression. Match invalid mod
        // tables against the stock invalid tables by raw bytes first: byte-identical = same pre-existing template,
        // unchanged, wherever it now sits. True regressions stay flagged: a valid stock table broken (same offset or
        // same table identity), a stock-invalid table whose bytes were modified, or any other invalid table touched
        // by the edit.
        var origAcpi = AcpiTableParser.ScanTables(origBytes);
        var modAcpi = AcpiTableParser.ScanTables(modBytes);
        if (modAcpi.Count > 0)
        {
            static byte[] TableBytes(byte[] rom, AcpiTableEntry t)
            {
                if (t.Offset < 0 || t.Length <= 0 || t.Offset >= rom.Length) return Array.Empty<byte>();
                int len = Math.Min(t.Length, rom.Length - t.Offset);
                return rom.AsSpan(t.Offset, len).ToArray();
            }
            static bool SameIdentity(AcpiTableEntry a, AcpiTableEntry b) =>
                a.Signature.Equals(b.Signature, StringComparison.Ordinal)
                && a.Length == b.Length
                && a.OemId.Equals(b.OemId, StringComparison.OrdinalIgnoreCase)
                && a.OemTableId.Equals(b.OemTableId, StringComparison.OrdinalIgnoreCase);

            var origInvalid = origAcpi.Where(t => !t.ChecksumValid).ToList();
            var origValid = origAcpi.Where(t => t.ChecksumValid).ToList();
            var origInvalidBytes = origInvalid.Select(t => TableBytes(origBytes, t)).ToList();

            int regressed = 0;
            int preExistingInvalid = 0;
            foreach (var t in modAcpi)
            {
                if (t.ChecksumValid) continue;
                byte[] modTable = TableBytes(modBytes, t);

                // Relocated (or in-place) byte-identical copy of a stock-invalid template → pre-existing, not regressed.
                if (modTable.Length > 0 && origInvalidBytes.Any(b => b.Length == modTable.Length && b.AsSpan().SequenceEqual(modTable)))
                {
                    preExistingInvalid++;
                    continue;
                }

                bool touchedByEdit = diff.Ranges.Any(r => r.Start < t.Offset + t.Length && r.End > t.Offset);
                bool stockValidHere = origValid.Any(o => o.Offset == t.Offset);
                bool brokeStockValidTable = origValid.Any(o => SameIdentity(o, t));
                bool modifiedStockInvalid = origInvalid.Any(o => SameIdentity(o, t));
                if (stockValidHere || brokeStockValidTable || modifiedStockInvalid || touchedByEdit)
                    regressed++;
                else
                    preExistingInvalid++;
            }

            checks.Add(new VerificationCheck
            {
                Name = "ACPI Table Checksums",
                Passed = regressed == 0,
                Detail = regressed == 0
                    ? (preExistingInvalid > 0
                        ? $"0 regressions ({modAcpi.Count - preExistingInvalid}/{modAcpi.Count} valid; {preExistingInvalid} stock unpopulated template(s) unchanged)"
                        : $"{modAcpi.Count}/{modAcpi.Count} tables valid")
                    : $"{regressed} ACPI checksum regression(s) introduced!",
            });
        }

        // FV pad-file invariance check (shift guard). AMD secondary-BIOS volumes (type 0x68)
        // are raw token blobs whose bytes can look like an FFS_PAD file to the generic walker, so pads
        // overlapping them are excluded (an APCB edit inside 0x68 is not a pad-file change).
        if (orig.Image != null && mod.Image != null)
        {
            var amdSecondary = CollectAmdSecondaryBiosRanges(orig.Detection, mod.Detection);
            var padCheck = CheckPadFileInvariance(orig.Image, mod.Image, amdSecondary);
            if (padCheck != null) checks.Add(padCheck);
        }

        // FFS / FV checksum self-check (shared with the post-write verifier): flags any write that broke an FFS
        // header/data checksum or an FV header checksum of a structure it touched.
        if (orig.Image is BiosStudio.Engines.Uefi.UefiFirmwareImage && mod.Image is BiosStudio.Engines.Uefi.UefiFirmwareImage modUefi)
        {
            foreach (var cc in BiosStudio.Engines.Uefi.Safety.UefiWriteGuard.ChecksumChecks(origBytes, modBytes, modUefi.Codecs))
            {
                if (cc.Name.StartsWith("FV pad files", StringComparison.OrdinalIgnoreCase)) continue; // already checked above
                checks.Add(new VerificationCheck { Name = cc.Name, Passed = cc.Passed, Detail = cc.Detail });
            }
        }

        // Optional --by-module scope diff
        var changedModules = new List<ScopeChange>();
        if (byModule && !diff.IsIdentical)
        {
            foreach (var reg in orig.Detection.Container.Regions)
            {
                long regChanged = OverlapBytes(diff, reg.Offset, reg.EndOffset);
                if (regChanged > 0)
                    changedModules.Add(new ScopeChange("FlashRegion", null, reg.Name, null, $"0x{reg.Offset:X}", regChanged));
            }
            if (orig.Image != null)
            {
                var allNodes = new List<FirmwareNode>();
                Wave6Commands.CollectAllNodes(orig.Image.RootNode, allNodes);
                foreach (var n in allNodes.Where(x => x.Kind is FirmwareNodeKind.FfsFile or FirmwareNodeKind.LegacyModule))
                {
                    if (n.Offset < 0 || n.Length <= 0 || n.Offset + n.Length > origBytes.Length) continue;
                    long ch = OverlapBytes(diff, n.Offset, n.Offset + n.Length);
                    if (ch > 0)
                        changedModules.Add(new ScopeChange(n.Kind.ToString(), n.Id, n.Name, n.FileGuid, $"0x{n.Offset:X}", ch));
                }
            }
        }

        bool overallPass = checks.All(c => c.Passed);

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Passed = overallPass,
                ExitCode = overallPass ? 0 : 2,
                diff.IsIdentical,
                diff.BaselineLength,
                diff.ModifiedLength,
                diff.TotalChangedBytes,
                RangeCount = diff.Ranges.Count,
                Ranges = diff.Ranges.Take(64),
                TouchedProtectedRanges = touchedProtected,
                Checks = checks,
                ChangedModules = byModule
                    ? changedModules.Select(m => m.Kind == "FlashRegion"
                        ? (object)new { m.Kind, m.Name, m.Offset, m.ChangedBytes }
                        : new { m.Kind, m.Id, m.Name, m.Guid, m.Offset, m.ChangedBytes }).ToList()
                    : null,
            });
            return overallPass ? 0 : 2;
        }

        Console.WriteLine($"=== Pre-Flash Verification ===");
        Console.WriteLine($"Diff:    {(diff.IsIdentical ? "BYTE-IDENTICAL" : $"{diff.TotalChangedBytes:N0} byte(s) changed across {diff.Ranges.Count} range(s)")}");
        foreach (var r in diff.Ranges.Take(20))
            Console.WriteLine($"  0x{r.Start:X8}..0x{r.End:X8} ({r.Length:N0} B)");
        if (diff.Ranges.Count > 20)
            Console.WriteLine($"  ... (+{diff.Ranges.Count - 20} more ranges)");

        if (byModule && changedModules.Count > 0)
        {
            Console.WriteLine($"Scope Diff (--by-module, {changedModules.Count} affected item(s)):");
            foreach (var m in changedModules)
            {
                Console.WriteLine(m.Kind == "FlashRegion"
                    ? $"  - [{m.Kind}] {m.Name} @ {m.Offset} ({m.ChangedBytes:N0} B)"
                    : $"  - [{m.Kind}] {m.Name} ({m.Id}) @ {m.Offset} ({m.ChangedBytes:N0} B)");
            }
        }

        foreach (var chk in checks)
            Console.WriteLine($"[{(chk.Passed ? "PASS" : "FAIL")}] {chk.Name}: {chk.Detail}");

        return overallPass ? 0 : 2;
    }

    private sealed record ScopeChange(string Kind, string? Id, string? Name, Guid? Guid, string Offset, long ChangedBytes);

    private static long OverlapBytes(DiffSummary diff, int start, int end)
    {
        long total = 0;
        foreach (var r in diff.Ranges)
        {
            int lo = Math.Max(r.Start, start);
            int hi = Math.Min(r.End, end);
            if (hi > lo) total += hi - lo;
        }
        return total;
    }

    private static List<(int Offset, int Length)> CollectAmdSecondaryBiosRanges(params FirmwareDetectionResult?[] detections)
    {
        var list = new List<(int Offset, int Length)>();
        foreach (var det in detections)
        {
            if (det == null) continue;
            foreach (var r in det.Container.Regions)
            {
                if (r.Kind == FlashRegionKind.Bios && r.Length > 0 &&
                    (r.Name.Contains("Secondary BIOS Volume", StringComparison.OrdinalIgnoreCase) ||
                     r.Name.Contains("(0x68)", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!list.Any(x => x.Offset == r.Offset && x.Length == r.Length))
                        list.Add((r.Offset, r.Length));
                }
            }
            if (det.AmdEfs != null)
            {
                foreach (var e in det.AmdEfs.AllBiosEntries)
                {
                    if (e.Type != 0x68 || e.FileOffset < 0 || e.Size == 0) continue;
                    int len = (int)Math.Min(e.Size, 0x04000000u);
                    if (!list.Any(x => x.Offset == e.FileOffset && x.Length == len))
                        list.Add((e.FileOffset, len));
                }
            }
        }
        return list;
    }

    private static VerificationCheck? CheckPadFileInvariance(
        IFirmwareImage orig,
        IFirmwareImage mod,
        IReadOnlyList<(int Offset, int Length)>? excludedRanges = null)
    {
        var origNodes = new List<FirmwareNode>();
        var modNodes = new List<FirmwareNode>();
        Wave6Commands.CollectAllNodes(orig.RootNode, origNodes);
        Wave6Commands.CollectAllNodes(mod.RootNode, modNodes);

        static bool IsPad(FirmwareNode n) => n.Kind == FirmwareNodeKind.FfsFile &&
            (string.Equals(n.Subtype, "FFS_PAD", StringComparison.OrdinalIgnoreCase) || n.Name.Contains("FFS_PAD", StringComparison.OrdinalIgnoreCase));

        // A walker can surface the same pad offset more than once (nested/duplicated volume entries);
        // keying a Dictionary<int,...> on the raw node list used to throw
        // "An item with the same key has already been added" on patched ASRock/ASUS/MSI ROMs.
        static List<FirmwareNode> DistinctPads(IEnumerable<FirmwareNode> nodes) => nodes
            .Where(IsPad)
            .GroupBy(n => n.Offset)
            .Select(g => g.First())
            .OrderBy(n => n.Offset)
            .ToList();

        var origPads = DistinctPads(origNodes);
        if (origPads.Count == 0) return null;

        var modPadsByOff = new Dictionary<int, FirmwareNode>();
        foreach (var mp in DistinctPads(modNodes)) modPadsByOff[mp.Offset] = mp;

        int changed = 0;
        int checkedCount = 0;
        int skippedAmd = 0;
        foreach (var op in origPads)
        {
            if (excludedRanges != null && excludedRanges.Count > 0 &&
                excludedRanges.Any(x => op.Offset < x.Offset + x.Length && op.Offset + op.Length > x.Offset))
            {
                skippedAmd++;
                continue;
            }
            checkedCount++;
            if (!modPadsByOff.TryGetValue(op.Offset, out var mp) || mp.Length != op.Length)
            {
                changed++;
                continue;
            }
            if (op.Offset >= 0 && op.Offset + op.Length <= orig.RawBytes.Length && mp.Offset + mp.Length <= mod.RawBytes.Length)
            {
                if (!orig.RawBytes.AsSpan(op.Offset, op.Length).SequenceEqual(mod.RawBytes.AsSpan(mp.Offset, mp.Length)))
                    changed++;
            }
        }

        string skipNote = skippedAmd > 0 ? $" ({skippedAmd} pad node(s) inside AMD secondary BIOS volumes excluded)" : "";
        return new VerificationCheck
        {
            Name = "FV Pad-File Invariance",
            Passed = changed == 0,
            Detail = changed == 0
                ? $"All {checkedCount} FFS_PAD file(s) byte-identical{skipNote}"
                : $"{changed}/{checkedCount} FFS_PAD file(s) shifted or altered (pad-file shift risk){skipNote}",
        };
    }
}
