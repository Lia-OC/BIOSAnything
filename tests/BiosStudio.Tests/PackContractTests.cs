using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Patching;

namespace BiosStudio.Tests;

/// <summary>
/// Cross-cutting contract tests for every built-in <see cref="PatchPack"/> in <see cref="PatchPackLibrary.All"/>
/// (2026-12-26 QC pass — see research/qc-tests-2026-12-26.md).
///
/// Every assertion is a "no new violations" ratchet: violations that are already known are listed in a
/// documented exemption / allow-list below, and anything NOT listed fails the suite naming the offending
/// pack id plus the exact rule. When a listed exemption is fixed the entry is merely reported as stale on
/// stdout ([INFO] lines) — prune it, never re-add it. These tests never modify src or the pack library.
/// </summary>
public sealed class PackContractTests
{
    private sealed record Violation(string Id, string Detail);

    private static void AssertNoNew(string area, List<Violation> violations, IReadOnlyDictionary<string, string> exemptions)
    {
        var unexpected = violations.Where(v => !exemptions.ContainsKey(v.Id)).ToList();
        var stale = exemptions.Keys.Where(k => violations.All(v => !v.Id.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (string s in stale)
            Console.WriteLine($"[INFO] {area}: exemption '{s}' no longer triggers — prune it from PackContractTests.");

        Assert.True(unexpected.Count == 0,
            $"{area}: {unexpected.Count} pack contract violation(s) not in the documented exemption list: "
            + string.Join(" ;; ", unexpected.Take(12).Select(v => $"[{v.Id}] {v.Detail}"))
            + (unexpected.Count > 12 ? $" ;; ... and {unexpected.Count - 12} more" : ""));
    }

    // ================================================================ exemptions

    /// <summary>
    /// Packs whose <see cref="PatchPack.ExpectedHits"/> is larger than their rule count.
    /// ExpectedHits is a verified count of BYTE SITES in a ROM, not a rule count: one 16-byte OCMR pattern
    /// legitimately matches 40/62/22/2 records on its board. The "ExpectedHits &lt;= Rules.Count" invariant
    /// therefore does not hold for multi-hit packs — see research/qc-tests-2026-12-26.md (defect D-PACK-1:
    /// the invariant was proposed with the wrong semantics; this list documents the real meaning).
    /// Do NOT add new entries without a dry-run hit count on a verified board.
    /// </summary>
    private static readonly Dictionary<string, string> MultiHitExpectedHitsExemptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["asus-x299-core-override-2100"] = "1 rule, 40 hits: main OCMR record + 18 per-core mirrors x2",
        ["asus-w790-vcore-2000"] = "1 rule, 62 hits: one Core Override record per core",
        ["asus-z890-ocmr-other-ceilings"] = "4 rules, 22 hits: the 4 OCMR V3 tail patterns each hit several records",
        ["acer-an515-58-runtime-unlock"] = "3 rules, 6 hits: each runtime-patch rule hits twice in SetupUtility",
        ["am4-strix-ocmr-dram-2155"] = "1 rule, 2 hits: DRAM VDD/VDDQ record pair",
        ["asus-x299-vccin-2900"] = "1 rule, 3 hits: 3x 2700 mV OCMR records",
        ["asus-x299-vttddr-1400"] = "1 rule, 2 hits: 2x VTTDDR records",
        ["asus-w790-dram-2070"] = "1 rule, 2 hits: DRAM VDD + VDDQ records",
        ["asus-z790-fsp-dramclamp-1600"] = "1 rule, 2 hits: both SiInitPreMemFsp clamp sites",
    };

    /// <summary>
    /// Packs that intentionally reuse the same exact FindBytes inside the same FFS target as another pack,
    /// with a different replacement. Copied from the allow-list in QcRegressionTests.cs
    /// (PatchPackLibrary_NoConflictingRulePatternsAcrossPacks). One entry per pair; the pair key is
    /// normalised to ordinal order ("lower-id|higher-id") so it does not depend on PatchPackLibrary order.
    /// </summary>
    private static readonly Dictionary<string, string> SharedFindPatternExemptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["asus-w790-dram-2070|asus-z890-ocmr-dram-2070"] =
            "W790 v3 OCMR tail vs Z890 OCMR V3 tail: the same 16-byte 1435 mV record pattern, deliberately different targets (2070 mV with step 1000 on Z890)",
        ["asus-z790-fsp-dramclamp-1600|intel-lga1700-ddr5-clamp-2070"] =
            "same two SiInitPreMemFsp clamp sites: DDR5 2070 mV target (intel-lga1700-ddr5-clamp-2070) vs the DDR4-safe 1600 mV target; mutually exclusive by design",
    };

    // ================================================================ identity + metadata

    [Fact]
    public void AllPacks_HaveUniqueIdAndCompleteMetadata()
    {
        var packs = PatchPackLibrary.All;
        Assert.True(packs.Count > 0, "PatchPackLibrary.All is empty");

        var violations = new List<Violation>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in packs)
        {
            string id = p.Id ?? "";
            if (string.IsNullOrWhiteSpace(id))
                violations.Add(new Violation($"<no-id:{p.Name}>", "Id is null/empty/whitespace"));
            else if (!seenIds.Add(id))
                violations.Add(new Violation(id, "duplicate pack Id (case-insensitive)"));

            if (string.IsNullOrWhiteSpace(p.Name)) violations.Add(new Violation(id, "Name is empty"));
            if (string.IsNullOrWhiteSpace(p.Description)) violations.Add(new Violation(id, "Description is empty"));
            if (string.IsNullOrWhiteSpace(p.Platform)) violations.Add(new Violation(id, "Platform is empty"));
            if (p.Rules == null || p.Rules.Count == 0) violations.Add(new Violation(id, "pack has 0 parsed rules"));
            if (p.VendorKeyword != null && string.IsNullOrWhiteSpace(p.VendorKeyword))
                violations.Add(new Violation(id, $"VendorKeyword is whitespace (must be null or a vendor token): '{p.VendorKeyword}'"));
            if (p.RequiredGuids == null || p.RequiredGuids.Any(g => g == Guid.Empty))
                violations.Add(new Violation(id, "RequiredGuids contains Guid.Empty"));
            if (p.AlsoRequiredGuids == null || p.AlsoRequiredGuids.Any(g => g == Guid.Empty))
                violations.Add(new Violation(id, "AlsoRequiredGuids contains Guid.Empty"));
            if (p.ExcludeGuids == null || p.ExcludeGuids.Any(g => g == Guid.Empty))
                violations.Add(new Violation(id, "ExcludeGuids contains Guid.Empty"));
            if (!Enum.IsDefined(typeof(SecuritySeverity), p.RiskLevel))
                violations.Add(new Violation(id, $"RiskLevel {(int)p.RiskLevel} is not a defined SecuritySeverity"));
            if (p.ExpectedHits is int eh && eh <= 0)
                violations.Add(new Violation(id, $"ExpectedHits is set to {eh} (must be > 0 when set)"));
            if (p.TargetFamilies == null || p.TargetFamilies.Count == 0)
                violations.Add(new Violation(id, "TargetFamilies is empty"));
            else if (p.TargetFamilies.Any(f => !Enum.IsDefined(typeof(FirmwareFamily), f)))
                violations.Add(new Violation(id, "TargetFamilies contains an undefined FirmwareFamily"));
            if (p.TargetArch.HasValue && !Enum.IsDefined(typeof(CpuArch), p.TargetArch.Value))
                violations.Add(new Violation(id, $"TargetArch {(int)p.TargetArch.Value} is not a defined CpuArch"));
        }

        AssertNoNew("PackContractTests.Metadata", violations, new Dictionary<string, string>());
    }

    [Fact]
    public void AllPacks_ExpectedHits_IsPositiveAndAtMostRuleCount_UnlessDocumentedMultiHitPack()
    {
        var violations = new List<Violation>();
        foreach (var p in PatchPackLibrary.All)
        {
            if (p.ExpectedHits is not int expected) continue;

            if (expected <= 0)
                violations.Add(new Violation(p.Id, $"ExpectedHits={expected} (must be > 0 when set)"));
            else if (p.Rules != null && expected > p.Rules.Count)
                violations.Add(new Violation(p.Id, $"ExpectedHits={expected} > Rules.Count={p.Rules.Count} — either the pack hits several sites per rule (add to MultiHitExpectedHitsExemptions with the dry-run count) or the count is wrong"));
        }

        AssertNoNew("PackContractTests.ExpectedHits", violations, MultiHitExpectedHitsExemptions);
    }

    // ================================================================ rule shape

    [Fact]
    public void AllPacks_Rules_HaveMinPatternLength_AndLengthMatchedReplacement()
    {
        var violations = new List<Violation>();

        foreach (var p in PatchPackLibrary.All)
        {
            if (p.Rules == null) continue;
            foreach (var r in p.Rules)
            {
                string at = $"line {r.LineNumber} '{Shorten(r.RawLine)}'";

                // Target binding: a UEFI rule must name a GUID + whitelisted section type, a legacy rule a module selector.
                if (r.TargetKind == PatchTargetKind.UefiSection)
                {
                    if (r.FileGuid == null || r.FileGuid == Guid.Empty)
                        violations.Add(new Violation(p.Id, $"{at}: UEFI rule without a FileGuid"));
                    if (r.SectionType is not byte st || !UniversalPatchEngine.IsAllowedUefiSectionType(st))
                        violations.Add(new Violation(p.Id, $"{at}: section type 0x{(r.SectionType ?? 0):X2} is not UEFIPatch-whitelisted"));
                }
                else if (string.IsNullOrWhiteSpace(r.LegacyModuleSelector))
                {
                    violations.Add(new Violation(p.Id, $"{at}: legacy rule without a MOD:<selector>"));
                }

                if (r.Kind == PatchRuleKind.Pattern)
                {
                    if (r.FindBytes == null || r.FindBytes.Length < 4)
                        violations.Add(new Violation(p.Id, $"{at}: FindBytes.Length={r.FindBytes?.Length ?? 0} < 4 (too short to be a unique site)"));
                    if (r.FindBytes == null || r.ReplaceBytes == null || r.FindBytes.Length != r.ReplaceBytes.Length)
                        violations.Add(new Violation(p.Id, $"{at}: FindBytes.Length={r.FindBytes?.Length ?? 0} != ReplaceBytes.Length={r.ReplaceBytes?.Length ?? 0}"));
                    if (r.FindMask == null || r.FindBytes == null || r.FindMask.Length != r.FindBytes.Length)
                        violations.Add(new Violation(p.Id, $"{at}: FindMask.Length={r.FindMask?.Length ?? 0} != FindBytes.Length={r.FindBytes?.Length ?? 0}"));
                    if (r.ReplaceMask == null || r.ReplaceBytes == null || r.ReplaceMask.Length != r.ReplaceBytes.Length)
                        violations.Add(new Violation(p.Id, $"{at}: ReplaceMask.Length={r.ReplaceMask?.Length ?? 0} != ReplaceBytes.Length={r.ReplaceBytes?.Length ?? 0}"));
                }
                else // Offset rule: writes ReplaceBytes at TargetOffset, has no search pattern by design.
                {
                    if (r.TargetOffset is not int off || off < 0)
                        violations.Add(new Violation(p.Id, $"{at}: offset rule without TargetOffset"));
                    if (r.ReplaceBytes == null || r.ReplaceBytes.Length == 0)
                        violations.Add(new Violation(p.Id, $"{at}: offset rule with an empty ReplaceBytes"));
                    if (r.FindBytes != null && r.FindBytes.Length != 0)
                        violations.Add(new Violation(p.Id, $"{at}: offset rule carries FindBytes (Len={r.FindBytes.Length})"));
                }
            }
        }

        AssertNoNew("PackContractTests.RuleShape", violations, new Dictionary<string, string>());
    }

    // ================================================================ duplicate search patterns

    [Fact]
    public void AllPacks_DuplicateFindPatterns_OnlyForDocumentedPairs()
    {
        // A "duplicate" is the same exact (mask 0xFF) FindBytes inside the SAME FFS target module (or the
        // same legacy MOD: selector). The same byte sequence in a DIFFERENT module is a different site and
        // is not a duplicate: e.g. SiInitPreMemFsp D9117BD7 (LGA1700) and 5B7CC220 (LGA1851) both carry the
        // 1435 mV clamp immediate BA9B050000, and AodDxe 442BA91E / AmdPbsSetupDxe BBB77CB9 both carry the
        // SuppressIf{Uint64 1} idiom — each pack is gated to its own module.
        var violations = new List<Violation>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // target|find -> pack id

        foreach (var p in PatchPackLibrary.All)
        {
            if (p.Rules == null) continue;
            var withinPack = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in p.Rules)
            {
                if (r.Kind != PatchRuleKind.Pattern) continue;
                if (r.FindMask.Length != r.FindBytes.Length || r.FindMask.Any(m => m != 0xFF)) continue; // wildcarded pattern: not an exact duplicate

                string key = $"{r.TargetLabel}|{Convert.ToHexString(r.FindBytes)}";

                // Two identical rules inside ONE pack double-count every hit of that site.
                withinPack[key] = withinPack.TryGetValue(key, out int n) ? n + 1 : 1;
                if (withinPack[key] == 2)
                    violations.Add(new Violation(p.Id, $"duplicate rule inside the pack: {r.TargetLabel} {Shorten(r.FindPatternHex)} (line {r.LineNumber})"));

                if (seen.TryGetValue(key, out string? owner))
                {
                    if (owner != null && !owner.Equals(p.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        // Normalise the pair so the exemption/allow-list key does not depend on pack order.
                        string pair = string.CompareOrdinal(owner, p.Id) <= 0 ? $"{owner}|{p.Id}" : $"{p.Id}|{owner}";
                        violations.Add(new Violation(pair,
                            $"both packs patch {r.TargetLabel} {Shorten(r.FindPatternHex)} -> {owner}:{Shorten(ReplaceOf(owner, key))} vs {p.Id}:{Convert.ToHexString(r.ReplaceBytes)}"));
                    }
                }
                else
                {
                    seen[key] = p.Id;
                }
            }
        }

        AssertNoNew("PackContractTests.DuplicateFindPatterns", violations, SharedFindPatternExemptions);
    }

    // ================================================================ helpers

    private static string? ReplaceOf(string packId, string targetFindKey)
    {
        var pack = PatchPackLibrary.All.FirstOrDefault(p => p.Id.Equals(packId, StringComparison.OrdinalIgnoreCase));
        if (pack?.Rules == null) return null;
        foreach (var r in pack.Rules)
        {
            if (r.Kind != PatchRuleKind.Pattern) continue;
            if ($"{r.TargetLabel}|{Convert.ToHexString(r.FindBytes)}".Equals(targetFindKey, StringComparison.OrdinalIgnoreCase))
                return Convert.ToHexString(r.ReplaceBytes);
        }
        return null;
    }

    private static string Shorten(string? s, int max = 48)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
