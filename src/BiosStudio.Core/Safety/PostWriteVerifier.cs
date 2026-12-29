using System.Text;
using System.Text.Json.Serialization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Core.Safety;

/// <summary>
/// One post-write check (checksum, pad-file invariance, length, ...).
/// </summary>
public sealed class WriteCheck
{
    public string Name { get; init; } = "";
    public bool Passed { get; init; }
    public string Detail { get; init; } = "";
    /// <summary>True for checksum recomputation/validation rows (FFS header/data, FV header, ...).</summary>
    public bool IsChecksum { get; init; }
}

/// <summary>
/// A contiguous diff range between the input ROM and the written ROM with intended-range coverage.
/// </summary>
public sealed class WriteDiffRange
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public bool Covered { get; init; }
    public string? Label { get; init; }
    [JsonIgnore] public int EndOffset => Offset + Length;
}

/// <summary>
/// A changed byte run that is NOT inside any intended rule/recipe range — a stray write.
/// </summary>
public sealed class WriteStrayChange
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public string HexPreview { get; init; } = "";
    [JsonIgnore] public int EndOffset => Offset + Length;
}

/// <summary>
/// Machine-readable post-write verification report: what bytes changed, whether every changed byte lies in an
/// intended rule/recipe range, and the result of the FFS/FV checksum + pad-file self-checks.
/// </summary>
public sealed class WriteReport
{
    public string Mode { get; init; } = "UEFI";
    public int InputLength { get; init; }
    public int OutputLength { get; init; }
    public bool SizePreserved => InputLength == OutputLength;
    public long TotalChangedBytes { get; init; }
    public int IntendedEditCount { get; init; }
    public int LayoutShiftWindows { get; init; }
    public long LayoutShiftBytes { get; init; }
    public bool IntendedRangesCoverAllDiffs => StrayChanges.Count == 0;
    public List<WriteDiffRange> Ranges { get; init; } = new();
    public List<WriteStrayChange> StrayChanges { get; init; } = new();
    public List<WriteCheck> Checks { get; init; } = new();
    public int ChecksumChecksPassed => Checks.Count(c => c.IsChecksum && c.Passed);
    public int ChecksumChecksTotal => Checks.Count(c => c.IsChecksum);

    public bool Success => StrayChanges.Count == 0 && Checks.All(c => c.Passed);

    public string Summary
    {
        get
        {
            string verdict = Success ? "PASS" : (StrayChanges.Count > 0 ? "FAIL (stray byte changes)" : "FAIL (self-check)");
            return $"Post-write verify {verdict}: {TotalChangedBytes:N0} byte(s) across {Ranges.Count} range(s), " +
                   $"{StrayChanges.Count} stray, checksums {ChecksumChecksPassed}/{ChecksumChecksTotal} OK";
        }
    }

    /// <summary>Human-readable report block printed after a guarded apply.</summary>
    public string RenderText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== POST-WRITE VERIFICATION REPORT ({Mode}) ===");
        sb.AppendLine($"Input {InputLength:N0} B -> Output {OutputLength:N0} B | {TotalChangedBytes:N0} byte(s) changed across {Ranges.Count} range(s) | intended edit range(s): {IntendedEditCount}");
        sb.AppendLine($"  [{(StrayChanges.Count == 0 ? "OK" : "FAIL")}] Intended-range coverage: " +
                      (StrayChanges.Count == 0
                          ? "every changed byte lies inside an intended rule/recipe range"
                          : $"{StrayChanges.Count} stray change(s) outside any intended range: " +
                            string.Join(", ", StrayChanges.Take(6).Select(s => $"0x{s.Offset:X8}+0x{s.Length:X}")) +
                            (StrayChanges.Count > 6 ? " …" : "")));
        if (LayoutShiftWindows > 0)
            sb.AppendLine($"  [OK]   Layout shift: {LayoutShiftBytes:N0} byte(s) in {LayoutShiftWindows} firmware-volume re-layout window(s) " +
                          "(compressed section grew or module inserted/deleted — FV re-walked, FFS checksums + pad invariance validated)");
        foreach (var s in StrayChanges.Take(12))
            sb.AppendLine($"         stray @ 0x{s.Offset:X8}..0x{s.EndOffset:X8} ({s.Length} B): {s.HexPreview}");
        foreach (var c in Checks)
            sb.AppendLine($"  [{(c.Passed ? "OK" : "FAIL")}] {c.Name}: {c.Detail}");
        sb.AppendLine($"Result: {(Success ? "PASS" : "FAIL")}");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Post-write self-check: re-compares the written ROM with the input, verifies every diff is inside the intended
/// rule/recipe ranges (reporting stray byte changes), and folds in engine-supplied structural checks
/// (FFS/FV checksum recomputation, pad-file invariance). Pure Core logic — engine-specific checks live in
/// <c>UefiWriteGuard.ChecksumChecks</c>.
/// </summary>
public static class PostWriteVerifier
{
    public static WriteReport Verify(
        byte[] baseline,
        byte[] output,
        IReadOnlyList<SafetyEdit>? intended,
        IEnumerable<WriteCheck>? checks = null,
        string mode = "UEFI",
        IReadOnlyList<(int Offset, int Length)>? layoutShiftWindows = null,
        IReadOnlyList<string>? unresolvedTargets = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(output);
        var edits = intended ?? Array.Empty<SafetyEdit>();
        var windows = layoutShiftWindows ?? Array.Empty<(int Offset, int Length)>();

        var diff = ByteDiff.Compare(baseline, output);
        var ranges = new List<WriteDiffRange>();
        var strays = new List<WriteStrayChange>();
        long layoutShiftBytes = 0;
        int layoutWindowsUsed = 0;

        foreach (var r in diff.Ranges)
        {
            var uncovered = new List<(int Start, int End)> { (r.Start, r.End) };
            string? label = null;

            List<(int Start, int End)> Subtract(List<(int Start, int End)> current, int eLo, int eHi)
            {
                var next = new List<(int Start, int End)>();
                foreach (var iv in current)
                {
                    int lo = iv.Start, hi = iv.End;
                    if (eHi <= lo || eLo >= hi)
                    {
                        next.Add((lo, hi));
                        continue;
                    }
                    if (eLo > lo) next.Add((lo, Math.Min(eLo, hi)));
                    if (eHi < hi) next.Add((Math.Max(eHi, lo), hi));
                }
                return next;
            }

            foreach (var e in edits)
            {
                if (e == null || e.Length <= 0) continue;
                int eLo = e.Offset;
                int eHi = e.Offset + e.Length;
                if (eHi <= r.Start || eLo >= r.End) continue;

                uncovered = Subtract(uncovered, eLo, eHi);
                label ??= e.Label;
                if (uncovered.Count == 0) break;
            }

            // Bytes changed purely because a firmware volume was re-laid out (compressed section grew, module
            // inserted/deleted) are not "stray": they are accounted for by the layout-shift window and validated
            // by the FFS/FV checksum + pad-file invariance checks.
            if (uncovered.Count > 0 && windows.Count > 0)
            {
                long before = uncovered.Sum(iv => (long)(iv.End - iv.Start));
                bool usedWindow = false;
                foreach (var w in windows)
                {
                    if (w.Length <= 0) continue;
                    int wLo = w.Offset, wHi = w.Offset + w.Length;
                    if (wHi <= r.Start || wLo >= r.End) continue;
                    var after = Subtract(uncovered, wLo, wHi);
                    if (after.Count != uncovered.Count || after.Sum(iv => (long)(iv.End - iv.Start)) != uncovered.Sum(iv => (long)(iv.End - iv.Start)))
                        usedWindow = true;
                    uncovered = after;
                    if (uncovered.Count == 0) break;
                }
                if (usedWindow)
                {
                    long afterBytes = uncovered.Sum(iv => (long)(iv.End - iv.Start));
                    layoutShiftBytes += before - afterBytes;
                    layoutWindowsUsed = Math.Max(layoutWindowsUsed, 1);
                    label ??= "layout-shift window (FV re-layout)";
                }
            }

            bool covered = uncovered.Count == 0;
            ranges.Add(new WriteDiffRange
            {
                Offset = r.Start,
                Length = r.Length,
                Covered = covered,
                Label = covered ? label : null,
            });

            foreach (var iv in uncovered)
            {
                int len = iv.End - iv.Start;
                strays.Add(new WriteStrayChange
                {
                    Offset = iv.Start,
                    Length = len,
                    HexPreview = BiosSafetyGate.HexPreview(output, iv.Start, len),
                });
            }
        }

        var allChecks = new List<WriteCheck>
        {
            new()
            {
                Name = "Image length preserved",
                Passed = baseline.Length == output.Length,
                Detail = $"{output.Length:N0} B vs baseline {baseline.Length:N0} B",
            },
        };
        // A planned section target that could not be mapped to a ROM range means the intended-range coverage
        // below is not trustworthy (the fallback envelope is the whole image): fail the self-check so a stray
        // change can never be waved through.
        if (unresolvedTargets != null && unresolvedTargets.Count > 0)
        {
            allChecks.Add(new WriteCheck
            {
                Name = "All planned section targets resolved",
                Passed = false,
                Detail = $"{unresolvedTargets.Count} planned section target(s) could not be mapped to a ROM range: " +
                         string.Join("; ", unresolvedTargets.Take(4)),
            });
        }
        if (checks != null) allChecks.AddRange(checks);

        return new WriteReport
        {
            Mode = mode,
            InputLength = baseline.Length,
            OutputLength = output.Length,
            TotalChangedBytes = diff.TotalChangedBytes,
            IntendedEditCount = edits.Count,
            LayoutShiftWindows = layoutWindowsUsed,
            LayoutShiftBytes = layoutShiftBytes,
            Ranges = ranges,
            StrayChanges = strays,
            Checks = allChecks,
        };
    }

    /// <summary>
    /// Layout-shift windows for a legacy (AMIBIOS / Award / Phoenix) rebuild. The legacy engines re-encode the
    /// patched module (its compressed size may change) and may relocate it inside the module chain, relinking the
    /// NextLinkPos/checksum of every following module — so bytes move across the whole owning region. Those moved
    /// bytes are layout shift, not stray writes: the engine's own verification (FullReparse, BCS checksum, protected
    /// holes, BootBlock immutability) validates them. One window is returned per owning top-level region (e.g. the
    /// AMIBIOS module chain), so stray detection stays strict outside that region and the BootBlock/holes stay
    /// out of the window.
    /// </summary>
    public static List<(int Offset, int Length)> LegacyLayoutShiftWindows(IFirmwareImage? image, FirmwarePatchPlan? plan)
    {
        var windows = new List<(int Offset, int Length)>();
        if (image == null || plan == null) return windows;

        foreach (var op in plan.Operations)
        {
            if (op.Kind is not (PatchOperationKind.ReplaceNode or PatchOperationKind.ReplaceSectionContent
                or PatchOperationKind.InsertNode or PatchOperationKind.DeleteNode or PatchOperationKind.UpdateMicrocode)) continue;
            if (string.IsNullOrEmpty(op.TargetNodeId)) continue;

            var node = FindNodeById(image.RootNode, op.TargetNodeId!);
            if (node == null) continue;

            var owner = node;
            while (owner.Parent != null && owner.Parent.Kind != FirmwareNodeKind.Root) owner = owner.Parent;

            int off = owner.Offset, len = owner.Length;
            if (off < 0 || len <= 0) { off = node.Offset; len = node.Length; }
            if (off < 0 || len <= 0) continue;
            if (off + len > image.RawBytes.Length) len = image.RawBytes.Length - off;
            if (len <= 0) continue;
            if (!windows.Any(w => w.Offset == off && w.Length == len)) windows.Add((off, len));
        }
        return windows;
    }

    private static FirmwareNode? FindNodeById(FirmwareNode? node, string id)
    {
        if (node == null) return null;
        if (string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase)) return node;
        foreach (var c in node.Children)
        {
            var hit = FindNodeById(c, id);
            if (hit != null) return hit;
        }
        return null;
    }
}
