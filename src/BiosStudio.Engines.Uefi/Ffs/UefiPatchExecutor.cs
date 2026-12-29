using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// Summary of a single FFS file/section instance matched by <see cref="UefiPatchExecutor"/>.
/// </summary>
public sealed class UefiPatchTargetInstance
{
    public Guid FileGuid { get; init; }
    public string? UiName { get; init; }
    public byte SectionType { get; init; }
    public int OuterSectionOffset { get; init; } = -1; // -1 if uncompressed outer FV
    public int BodyOffset { get; init; }               // offset in target buffer (ROM if outer, decoded blob if inner)
    public int BodyLength { get; init; }
    public int HitCount { get; set; }
    public string LocationDescription { get; init; } = "";
}

/// <summary>
/// Execution result for UEFIPatch-compatible rule application against a <see cref="UefiFirmwareImage"/>.
/// </summary>
public sealed class UefiPatchExecutionResult
{
    public bool Success { get; init; }
    public bool DryRun { get; init; }
    public PatchApplySummary Summary { get; init; } = new();
    public FirmwarePatchPlan Plan { get; init; } = new();
    public BuildResult? Build { get; set; }
    public bool PadFilesVerified { get; set; }
    public int PadFileCountChecked { get; set; }
    public List<UefiPatchTargetInstance> MatchedInstances { get; } = new();
    public List<string> DuplicateModuleReports { get; } = new();
    public List<string> Warnings { get; } = new();
    public string? Error { get; init; }

    public string CompactStats => Summary.CompactStats;
}

/// <summary>
/// Executes UEFIPatch-compatible <see cref="PatchRule"/>s across ALL matching UEFI FFS instances
/// (both raw outer FVs and decompressed inner FVs), reporting duplicate module copies (e.g. OCMR_PEI x2),
/// emitting gap-mode <see cref="FirmwarePatchPlan"/> operations, and verifying FV pad-file byte invariance
/// (pad-file invariance guard) after rebuild.
/// </summary>
public static class UefiPatchExecutor
{
    private sealed class SectionTarget
    {
        public required Guid FileGuid { get; init; }
        public required FfFile File { get; init; }
        public required byte SectionType { get; init; }
        public required int OuterSectionOffset { get; init; } // -1 for raw ROM
        public required byte[] HostBuffer { get; init; }
        public required int BodyOffset { get; init; }
        public required int BodyLength { get; init; }
        public required string Location { get; init; }
    }

    public static UefiPatchExecutionResult ApplyPatchesText(
        UefiFirmwareImage image,
        string patchesText,
        bool dryRun = false,
        bool allowProtectedOverride = false)
    {
        var rules = UniversalPatchEngine.ParsePatchesText(patchesText, out var parseErrors);
        if (parseErrors.Count > 0 && rules.Count == 0)
        {
            return new UefiPatchExecutionResult
            {
                Success = false,
                DryRun = dryRun,
                Error = $"Failed to parse patches: {string.Join("; ", parseErrors)}",
            };
        }

        var res = ApplyPatchRules(image, rules, dryRun, allowProtectedOverride);
        foreach (var pe in parseErrors)
            res.Warnings.Add($"Parse warning: {pe}");
        return res;
    }

    public static UefiPatchExecutionResult ApplyPatchPack(
        UefiFirmwareImage image,
        PatchPack pack,
        bool dryRun = false,
        bool allowProtectedOverride = false)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return ApplyPatchRules(image, pack.Rules, dryRun, allowProtectedOverride);
    }

    public static UefiPatchExecutionResult ApplyPatchRules(
        UefiFirmwareImage image,
        IReadOnlyList<PatchRule> rules,
        bool dryRun = false,
        bool allowProtectedOverride = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(rules);

        var uefiRules = rules
            .Where(r => r.TargetKind == PatchTargetKind.UefiSection && r.FileGuid.HasValue && r.SectionType.HasValue)
            .ToList();

        var aggSummary = new PatchApplySummary { TotalRules = uefiRules.Count };
        var plan = new FirmwarePatchPlan { AllowProtectedRangeOverride = allowProtectedOverride };

        if (uefiRules.Count == 0)
        {
            return new UefiPatchExecutionResult
            {
                Success = false,
                DryRun = dryRun,
                Summary = aggSummary,
                Plan = plan,
                Error = "No UEFI section patch rules provided.",
            };
        }

        var wantedGuids = uefiRules.Select(r => r.FileGuid!.Value).ToHashSet();
        var targets = CollectAllMatchingSections(image, wantedGuids);

        // Group rules by (FileGuid, SectionType)
        var rulesByTarget = uefiRules
            .GroupBy(r => (Guid: r.FileGuid!.Value, SecType: r.SectionType!.Value))
            .ToDictionary(g => g.Key, g => g.ToList());

        var matchedRuleSet = new HashSet<PatchRule>();
        var instances = new List<UefiPatchTargetInstance>();
        var dupReports = new List<string>();
        var warnings = new List<string>();
        int seq = 0;

        // Detect and explicitly report duplicate copies of any targeted (FileGuid, SectionType)
        foreach (var grp in targets.GroupBy(t => (t.FileGuid, t.SectionType)))
        {
            if (!rulesByTarget.ContainsKey(grp.Key)) continue;
            var copies = grp.ToList();
            if (copies.Count > 1)
            {
                string ui = copies.Select(c => c.File.UiName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? grp.Key.FileGuid.ToString().ToUpperInvariant();
                string report = $"Duplicate FFS module '{ui}' ({grp.Key.FileGuid.ToString().ToUpperInvariant()} sec 0x{grp.Key.SectionType:X2}): {copies.Count} instances found — patching ALL copies ({string.Join(", ", copies.Select(c => c.Location))}).";
                dupReports.Add(report);
                warnings.Add(report);
            }
        }

        // Apply matching rules to EVERY discovered instance
        foreach (var t in targets)
        {
            if (!rulesByTarget.TryGetValue((t.FileGuid, t.SectionType), out var targetRules))
                continue;

            var origBody = t.HostBuffer.AsSpan(t.BodyOffset, t.BodyLength);
            var localSummary = UniversalPatchEngine.ApplyRulesToBuffer(origBody, targetRules, t.Location, out byte[] patchedBody);

            foreach (var w in localSummary.Warnings) aggSummary.Warnings.Add(w);
            foreach (var e in localSummary.Errors) aggSummary.Errors.Add(e);

            var inst = new UefiPatchTargetInstance
            {
                FileGuid = t.FileGuid,
                UiName = t.File.UiName,
                SectionType = t.SectionType,
                OuterSectionOffset = t.OuterSectionOffset,
                BodyOffset = t.BodyOffset,
                BodyLength = t.BodyLength,
                HitCount = localSummary.TotalHits,
                LocationDescription = t.Location,
            };
            instances.Add(inst);

            if (localSummary.TotalHits == 0)
                continue;

            foreach (var hit in localSummary.Hits)
            {
                aggSummary.Hits.Add(hit);
                aggSummary.TotalHits++;
                matchedRuleSet.Add(hit.Rule);
            }

            if (!origBody.SequenceEqual(patchedBody))
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.OverwriteBytes,
                    TargetSectionOffset = t.OuterSectionOffset,
                    Offset = t.BodyOffset,
                    PreviousBytes = origBody.ToArray(),
                    NewBytes = patchedBody,
                    Description = $"UEFIPatch {t.FileGuid.ToString().ToUpperInvariant()} 0x{t.SectionType:X2} @ {t.Location} ({localSummary.TotalHits} hit(s))",
                    Sequence = ++seq,
                });

                // If the owning FFS file enforces EFI_FFS_ATTRIB_CHECKSUM (0x40), keep its Data checksum valid!
                if ((t.File.Attr & 0x40) != 0)
                {
                    int fBodyStart = t.File.Off + t.File.HdrSize;
                    int fBodyLen = (int)t.File.Size - t.File.HdrSize;
                    if (fBodyStart >= 0 && fBodyLen > 0 && fBodyStart + fBodyLen <= t.HostBuffer.Length)
                    {
                        int dcRule = FfRebuilder.DataCksumRule(t.HostBuffer[t.File.Off + 0x11], t.HostBuffer, fBodyStart, fBodyLen);
                        if (dcRule >= 0)
                        {
                            byte[] updatedFileBody = HexUtil.Slice(t.HostBuffer, fBodyStart, fBodyLen);
                            int relBodyOff = t.BodyOffset - fBodyStart;
                            if (relBodyOff >= 0 && relBodyOff + patchedBody.Length <= updatedFileBody.Length)
                            {
                                Buffer.BlockCopy(patchedBody, 0, updatedFileBody, relBodyOff, patchedBody.Length);
                                byte newCk = FfRebuilder.Cksum8(updatedFileBody, 0, fBodyLen - (dcRule == 1 ? 2 : 0));
                                if (newCk != t.HostBuffer[t.File.Off + 0x11])
                                {
                                    plan.Operations.Add(new PatchOperation
                                    {
                                        Kind = PatchOperationKind.OverwriteBytes,
                                        TargetSectionOffset = t.OuterSectionOffset,
                                        Offset = t.File.Off + 0x11,
                                        PreviousBytes = new[] { t.HostBuffer[t.File.Off + 0x11] },
                                        NewBytes = new[] { newCk },
                                        Description = $"Recompute FFS data checksum for {t.FileGuid.ToString().ToUpperInvariant()} @0x{t.File.Off:X}",
                                        Sequence = ++seq,
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }

        aggSummary.MatchedRules = matchedRuleSet.Count;
        aggSummary.UnmatchedRules = aggSummary.TotalRules - aggSummary.MatchedRules;

        var result = new UefiPatchExecutionResult
        {
            Success = aggSummary.TotalHits > 0 && aggSummary.Errors.Count == 0,
            DryRun = dryRun,
            Summary = aggSummary,
            Plan = plan,
            Error = aggSummary.TotalHits == 0
                ? $"0 patch hits matched across {instances.Count} candidate FFS section(s) {aggSummary.CompactStats}."
                : (aggSummary.Errors.Count > 0 ? string.Join("; ", aggSummary.Errors) : null),
        };
        result.MatchedInstances.AddRange(instances);
        result.DuplicateModuleReports.AddRange(dupReports);
        result.Warnings.AddRange(warnings);

        if (dryRun || !result.Success)
            return result;

        // Execute transactional gap-mode rebuild
        var built = image.Rebuild(plan);
        result.Build = built;
        result.Warnings.AddRange(built.Warnings);

        if (!built.Success)
        {
            return new UefiPatchExecutionResult
            {
                Success = false,
                DryRun = false,
                Summary = aggSummary,
                Plan = plan,
                Build = built,
                Error = built.Error ?? "Rebuild failed while applying UEFI patches.",
            };
        }

        // Pad-file invariance guard: verify ALL FV pad files (0xF0 / 0xFE) remained byte-identical!
        var (padOk, padCount, padDetail) = VerifyPadFilesUnchanged(image.RawBytes, built.OutputBytes, image.Codecs);
        result.PadFilesVerified = padOk;
        result.PadFileCountChecked = padCount;
        built.Verification.Checks.Add(new VerificationCheck
        {
            Name = "FV pad files unchanged (pad-file invariance guard)",
            Passed = padOk,
            Detail = padDetail,
        });
        if (!padOk)
            result.Warnings.Add($"PAD-FILE INVARIANCE WARNING: {padDetail}");

        return result;
    }

    /// <summary>
    /// Verifies that every FFS pad file (<c>0xF0</c> FFS_PAD / <c>0xFE</c> PAD) across all outer Firmware Volumes
    /// stayed at the exact same offset, size, and byte content between <paramref name="baseline"/> and
    /// <paramref name="rebuilt"/> (guards against silent pad-file corruption).
    /// </summary>
    public static (bool Passed, int PadFilesChecked, string Detail) VerifyPadFilesUnchanged(
        byte[] baseline,
        byte[] rebuilt,
        CodecRegistry? codecs = null)
    {
        var w0 = new FfWalker(baseline, codecs, eagerDecode: false);
        w0.ScanImage();
        var w1 = new FfWalker(rebuilt, codecs, eagerDecode: false);
        w1.ScanImage();

        static List<(int Off, int Size, byte Type)> CollectPads(FfWalker w)
        {
            var pads = new List<(int, int, byte)>();
            foreach (var v in w.Vols)
                foreach (var f in v.Files)
                    if (f.FileType == 0xF0 || f.FileType == 0xFE)
                        pads.Add((f.Off, (int)f.Size, f.FileType));
            return pads;
        }

        var pads0 = CollectPads(w0);
        var pads1 = CollectPads(w1);

        if (pads0.Count != pads1.Count)
            return (false, pads0.Count, $"Pad file count changed: baseline={pads0.Count}, rebuilt={pads1.Count}.");

        for (int i = 0; i < pads0.Count; i++)
        {
            if (pads0[i].Off != pads1[i].Off || pads0[i].Size != pads1[i].Size || pads0[i].Type != pads1[i].Type)
                return (false, pads0.Count, $"Pad file #{i} moved/resized: baseline @0x{pads0[i].Off:X8} ({pads0[i].Size}B) vs rebuilt @0x{pads1[i].Off:X8} ({pads1[i].Size}B).");

            int off = pads0[i].Off;
            int sz = pads0[i].Size;
            if (off < 0 || off + sz > baseline.Length || off + sz > rebuilt.Length)
                return (false, pads0.Count, $"Pad file #{i} @0x{off:X8} out of bounds.");

            if (!baseline.AsSpan(off, sz).SequenceEqual(rebuilt.AsSpan(off, sz)))
                return (false, pads0.Count, $"Pad file #{i} @0x{off:X8} ({sz} B) contents mutated!");
        }

        return (true, pads0.Count, pads0.Count == 0
            ? "0 outer FV pad files present (no pad drift)"
            : $"All {pads0.Count} outer FV pad file(s) byte-identical");
    }

    private static List<SectionTarget> CollectAllMatchingSections(UefiFirmwareImage image, HashSet<Guid> wantedGuids)
    {
        var results = new List<SectionTarget>();
        var walker = image.Walker;

        // QC D3 / D6: rules must also reach sections that live behind GUID_DEFINED [AMI-LZMA] sections —
        // both files inside a decoded nested FV (FvImage → decoded FV → files, MSI B850 / ROG Dominus) and
        // modules whose compressed section decodes to a nested *section stream* (WS C621E SAGE: IntelSetup
        // ABBCE13D → AMI-LZMA → [PE32]). EnumerateNestedSections descends into both, decoding compressed
        // sections of the files a rule targets, and reports the host buffer + ROM section offset needed to
        // recompress the write (see FfRebuilder.ApplyPlan phase 3).
        var nested = walker.EnumerateNestedSections(decodeOnly: f => wantedGuids.Contains(f.ParsedGuid));

        foreach (var ns in nested)
        {
            if (!wantedGuids.Contains(ns.File.ParsedGuid)) continue;
            var sec = ns.Section;
            if (!UniversalPatchEngine.IsAllowedUefiSectionType(sec.Type)) continue;
            if (ns.Depth > 1) continue; // 2-level recompress chain is not supported by the plan replayer

            int bodyOff = sec.Off + sec.HdrSize;
            int bodyLen = (int)sec.Size - sec.HdrSize;
            if (bodyOff < 0 || bodyLen <= 0 || bodyOff + bodyLen > ns.HostBuffer.Length) continue;

            string loc = ns.Depth == 0
                ? $"FFS 0x{ns.File.Off:X8} -> sec 0x{sec.Off:X8}"
                : $"sec 0x{ns.OuterSectionOffset:X8} -> FFS 0x{ns.File.Off:X} -> sec 0x{sec.Off:X}";

            results.Add(new SectionTarget
            {
                FileGuid = ns.File.ParsedGuid,
                File = ns.File,
                SectionType = sec.Type,
                OuterSectionOffset = ns.Depth == 0 ? -1 : ns.OuterSectionOffset,
                HostBuffer = ns.HostBuffer,
                BodyOffset = bodyOff,
                BodyLength = bodyLen,
                Location = loc,
            });
        }

        // EFI_FV_FILETYPE_RAW (0x01) files with no sub-sections when rules target 0x19 (RAW) — e.g. Gigabyte $BDR
        var nestedFiles = walker.EnumerateNestedFiles(decodeOnly: f => wantedGuids.Contains(f.ParsedGuid));
        foreach (var nf in nestedFiles)
        {
            var f = nf.File;
            if (!wantedGuids.Contains(f.ParsedGuid)) continue;
            if (f.FileType != 0x01 || f.Sections.Count != 0) continue;
            if (nf.Depth > 1) continue;
            int bodyOff = f.Off + f.HdrSize;
            int bodyLen = (int)f.Size - f.HdrSize;
            if (bodyOff < 0 || bodyLen <= 0 || bodyOff + bodyLen > nf.HostBuffer.Length) continue;

            string loc = nf.Depth == 0
                ? $"RAW FFS 0x{f.Off:X8}"
                : $"sec 0x{nf.OuterSectionOffset:X8} -> RAW FFS 0x{f.Off:X}";

            results.Add(new SectionTarget
            {
                FileGuid = f.ParsedGuid,
                File = f,
                SectionType = 0x19,
                OuterSectionOffset = nf.Depth == 0 ? -1 : nf.OuterSectionOffset,
                HostBuffer = nf.HostBuffer,
                BodyOffset = bodyOff,
                BodyLength = bodyLen,
                Location = loc,
            });
        }

        return results;
    }
}
