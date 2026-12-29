using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Intel P6 / NetBurst / Core / Xeon microcode engine for AMIBIOS6 &amp; AMIBIOS8 Module 0x11.
/// </summary>
public sealed class AmiLegacyMicrocodeEngine : IMicrocodeEngine
{
    public CpuArch SupportedArch => CpuArch.Intel;

    public IReadOnlyList<MicrocodeEntry> Scan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not AmiLegacyImage)
            return Array.Empty<MicrocodeEntry>();
        var entries = new List<MicrocodeEntry>();

        foreach (var node in FlattenNodes(image.RootNode))
        {
            if (!string.Equals(node.ModuleId, "0x11", StringComparison.OrdinalIgnoreCase) &&
                node.Kind != FirmwareNodeKind.MicrocodeBank)
                continue;

            byte[]? payload = image.ReadNodePayload(node, decompressed: true);
            if (payload == null || payload.Length < LegacyIntelMicrocodeHelper.HeaderSize)
                continue;

            int baseRomOff = node.Codec == CodecId.None ? node.Offset + node.HeaderLength : -1;
            var found = LegacyIntelMicrocodeHelper.ScanBank(payload, baseRomOff, $"AMI8[0x11:{node.Id}]", node);
            entries.AddRange(found);
        }

        return entries;
    }

    public MicrocodePlan PlanSwap(IFirmwareImage target, IReadOnlyList<MicrocodeEntry> donorEntries, bool forceEraMismatch = false)
    {
        var current = Scan(target);
        return LegacyIntelMicrocodeHelper.BuildSwapPlan(current, donorEntries, forceEraMismatch);
    }

    public BuildResult ApplyPlan(IFirmwareImage target, MicrocodePlan plan)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.IsNoOp)
            return new BuildResult
            {
                Success = true,
                OutputBytes = (byte[])target.RawBytes.Clone(),
                SizePreserved = true,
                ZeroShiftGapMode = true,
                Summary = "No microcode updates required.",
            };

        var current = Scan(target);
        var groupedByNode = current
            .Where(e => e.EngineTag is FirmwareNode)
            .GroupBy(e => (FirmwareNode)e.EngineTag!);

        var patchPlan = new FirmwarePatchPlan();
        foreach (var group in groupedByNode)
        {
            var node = group.Key;
            byte[]? bank = target.ReadNodePayload(node, decompressed: true);
            if (bank == null) continue;

            byte[] updatedBank = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bank, group.ToList(), plan);
            if (!updatedBank.AsSpan().SequenceEqual(bank))
            {
                patchPlan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = node.Id,
                    Description = $"Update Intel microcode bank in AMIBIOS Module 0x11 ({plan.SwapCount} swap(s)).",
                    PreviousBytes = bank,
                    NewBytes = updatedBank,
                });
            }
        }

        if (patchPlan.IsEmpty)
            return BuildResult.Fail("Microcode swap plan did not produce any modified Module 0x11 bank.");

        return target.Rebuild(patchPlan);
    }

    private static IEnumerable<FirmwareNode> FlattenNodes(FirmwareNode root)
    {
        yield return root;
        foreach (var c in root.Children)
        {
            foreach (var sub in FlattenNodes(c))
                yield return sub;
        }
    }
}
