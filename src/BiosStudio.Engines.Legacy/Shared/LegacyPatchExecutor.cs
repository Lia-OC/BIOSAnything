using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;

namespace BiosStudio.Engines.Legacy.Shared;

/// <summary>
/// Executes UEFIPatch-compatible `MOD:&lt;selector&gt; P|O:&lt;findOrOffset&gt;:&lt;replace&gt;` rules against
/// AMIBIOS6/8, Award / Phoenix-Award, and Phoenix 4.0 legacy images, producing a transactional
/// <see cref="FirmwarePatchPlan"/> with automatic AMI-LH5 / Award-LHA / Phoenix-LZINT recompression
/// and full per-rule hit/miss reporting.
/// </summary>
public static class LegacyPatchExecutor
{
    public static (FirmwarePatchPlan Plan, PatchApplySummary Summary) BuildPatchPlan(
        IFirmwareImage image,
        IReadOnlyList<PatchRule> rules)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(rules);

        var legacyRules = rules.Where(r => r.TargetKind == PatchTargetKind.LegacyModule).ToList();
        var summary = new PatchApplySummary { TotalRules = legacyRules.Count };
        var plan = new FirmwarePatchPlan();

        if (legacyRules.Count == 0)
        {
            summary.Warnings.Add("No legacy (MOD:<id>) rules supplied.");
            return (plan, summary);
        }

        // Collect all patchable module nodes from the image tree
        var allNodes = Flatten(image.RootNode)
            .Where(n => n.EngineTag is AmiModuleEntry or AwardModuleEntry or PhoenixModuleEntry)
            .ToList();

        // The Memory Init PE32 (module 0x55) exists ONLY inside AMIEBBLK containers, and several X58 boards carry two
        // identical AMIEBBLK copies (Rampage III Extreme @0x20018 + 0x1C0018, P6T/Sabertooth @0x10018 + 0x1C0018).
        // Only the copy closest to the BootBlock (highest ROM offset) is the active extended bootblock the boards
        // execute — community mods leave the earlier duplicate stock. Drop the duplicates from the patchable set so
        // `MOD:55` behaves identically on stock and already-modded images (1 hit on stock, 0 on an already-patched copy).
        var ebblk55Nodes = allNodes
            .Where(n => n.EngineTag is AmiModuleEntry { IsExtendedBootBlock: true, ModuleId: 0x55 })
            .ToList();
        FirmwareNode? activeEbblk55 = ebblk55Nodes.Count > 1
            ? ebblk55Nodes.OrderByDescending(n => n.Offset).First()
            : null;
        if (activeEbblk55 != null)
            allNodes = allNodes.Where(n => !ebblk55Nodes.Contains(n) || ReferenceEquals(n, activeEbblk55)).ToList();

        // Track working payloads per node so multiple rules targeting the same module compose cleanly
        var workingBuffers = new Dictionary<string, (FirmwareNode Node, byte[] Original, byte[] Current, bool Modified)>(StringComparer.OrdinalIgnoreCase);
        var matchedRuleSet = new HashSet<PatchRule>();

        foreach (var rule in legacyRules)
        {
            string sel = (rule.LegacyModuleSelector ?? "").Trim();
            if (string.IsNullOrEmpty(sel))
            {
                summary.Errors.Add($"Line {rule.LineNumber}: empty legacy module selector.");
                continue;
            }

            // Special selector: MOD:BOOTBLOCK (for advanced SPI driver / BootBlock patches)
            if (sel.Equals("BOOTBLOCK", StringComparison.OrdinalIgnoreCase) && image is AmiLegacyImage amiForBb)
            {
                byte[] romWork = amiForBb.ReadWorkingRom();
                var bbSlice = romWork.AsSpan(amiForBb.BootBlockOffset, amiForBb.BootBlockLength);
                var bbSum = UniversalPatchEngine.ApplyRulesToBuffer(bbSlice, new[] { rule }, "AMIBIOS8 BootBlock", out _);
                summary.Errors.AddRange(bbSum.Errors);
                summary.Warnings.AddRange(bbSum.Warnings);
                if (bbSum.TotalHits > 0)
                {
                    matchedRuleSet.Add(rule);
                    summary.TotalHits += bbSum.TotalHits;
                    plan.AllowProtectedRangeOverride = true;
                    foreach (var hit in bbSum.Hits)
                    {
                        summary.Hits.Add(new PatchRuleHit
                        {
                            Rule = hit.Rule,
                            Offset = amiForBb.BootBlockOffset + hit.Offset,
                            OriginalBytes = hit.OriginalBytes,
                            PatchedBytes = hit.PatchedBytes,
                            TargetDescription = hit.TargetDescription,
                        });
                        plan.Operations.Add(new PatchOperation
                        {
                            Kind = PatchOperationKind.OverwriteBytes,
                            Offset = amiForBb.BootBlockOffset + hit.Offset,
                            PreviousBytes = hit.OriginalBytes,
                            NewBytes = hit.PatchedBytes,
                            Description = $"Legacy patch (BootBlock @0x{amiForBb.BootBlockOffset + hit.Offset:X}): {rule.RawLine}",
                        });
                    }
                }
                continue;
            }

            var targetNodes = allNodes.Where(n => MatchesLegacySelector(n, sel)).ToList();
            if (targetNodes.Count == 0)
            {
                summary.Warnings.Add($"Rule line {rule.LineNumber} ({rule.TargetLabel}): no matching module found in {image.SourceName}.");
                continue;
            }

            if (targetNodes.Count > 1)
            {
                summary.Warnings.Add($"Rule line {rule.LineNumber} ({rule.TargetLabel}): matched {targetNodes.Count} module instances ({string.Join(", ", targetNodes.Select(n => n.Id))}); scanning all copies.");
            }
            else if (activeEbblk55 != null && targetNodes.Count == 1 && ReferenceEquals(targetNodes[0], activeEbblk55))
            {
                summary.Warnings.Add(
                    $"Rule line {rule.LineNumber} ({rule.TargetLabel}): {ebblk55Nodes.Count} AMIEBBLK copies of module 0x55 found " +
                    $"({string.Join(", ", ebblk55Nodes.Select(n => $"{n.Id}@0x{n.Offset:X}"))}); scanning only the active copy " +
                    $"closest to the BootBlock ({activeEbblk55.Id} @0x{activeEbblk55.Offset:X}).");
            }

            foreach (var node in targetNodes)
            {
                if (!workingBuffers.TryGetValue(node.Id, out var state))
                {
                    byte[]? payload = image.ReadNodePayload(node, decompressed: true);
                    if (payload == null)
                    {
                        summary.Warnings.Add($"Could not read/decompress payload for module '{node.Name}' ({node.Id}).");
                        continue;
                    }
                    state = (node, payload, (byte[])payload.Clone(), false);
                }

                var ruleSum = UniversalPatchEngine.ApplyRulesToBuffer(state.Current, new[] { rule }, $"{node.Name} ({node.Id})", out byte[] patched);
                summary.Errors.AddRange(ruleSum.Errors);
                summary.Warnings.AddRange(ruleSum.Warnings);

                if (ruleSum.TotalHits > 0)
                {
                    matchedRuleSet.Add(rule);
                    summary.TotalHits += ruleSum.TotalHits;
                    if (node.EngineTag is AmiModuleEntry { IsExtendedBootBlock: true } ebMod)
                    {
                        // EBBLK payloads are addressed by ROM offset (the module header sits immediately before the
                        // payload), so report the absolute ROM address of each hit instead of the payload-relative one.
                        int payloadBase = ebMod.RomOffset + ebMod.HeaderLength;
                        foreach (var hit in ruleSum.Hits)
                        {
                            summary.Hits.Add(new PatchRuleHit
                            {
                                Rule = hit.Rule,
                                Offset = payloadBase + hit.Offset,
                                OriginalBytes = hit.OriginalBytes,
                                PatchedBytes = hit.PatchedBytes,
                                TargetDescription = hit.TargetDescription,
                            });
                        }
                    }
                    else
                    {
                        summary.Hits.AddRange(ruleSum.Hits);
                    }
                    state = (state.Node, state.Original, patched, true);
                }

                workingBuffers[node.Id] = state;
            }
        }

        foreach (var (_, state) in workingBuffers)
        {
            if (!state.Modified) continue;
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceNode,
                TargetNodeId = state.Node.Id,
                Description = $"Apply legacy pattern patch(es) to {state.Node.Name} ({state.Node.Id}).",
                PreviousBytes = state.Original,
                NewBytes = state.Current,
            });
        }

        summary.MatchedRules = matchedRuleSet.Count;
        summary.UnmatchedRules = summary.TotalRules - summary.MatchedRules;
        return (plan, summary);
    }

    private static bool MatchesLegacySelector(FirmwareNode node, string selector)
    {
        if (string.Equals(node.Id, selector, StringComparison.OrdinalIgnoreCase))
            return true;

        string clean = selector.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? selector[2..]
            : selector;

        if (node.EngineTag is AmiModuleEntry ami)
        {
            if (byte.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte modId))
                return ami.ModuleId == modId;
            return false;
        }

        if (node.EngineTag is AwardModuleEntry awd)
        {
            if (ushort.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort modId))
                return awd.ModuleId == modId;
            return awd.Filename.Equals(selector, StringComparison.OrdinalIgnoreCase);
        }

        if (node.EngineTag is PhoenixModuleEntry phx)
        {
            if (phx.FileName.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileNameWithoutExtension(phx.FileName).Equals(selector, StringComparison.OrdinalIgnoreCase))
                return true;

            // Match "B0" or "B00" (ClassChar + instance) or single ClassChar "B"
            if (selector.Length == 1)
                return char.ToUpperInvariant(selector[0]) == char.ToUpperInvariant(phx.ClassChar);

            if (selector.Length >= 2 && char.ToUpperInvariant(selector[0]) == char.ToUpperInvariant(phx.ClassChar)
                && byte.TryParse(selector[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte inst))
                return phx.Instance == inst;
        }

        return false;
    }

    private static IEnumerable<FirmwareNode> Flatten(FirmwareNode root)
    {
        yield return root;
        foreach (var c in root.Children)
            foreach (var sub in Flatten(c))
                yield return sub;
    }
}
