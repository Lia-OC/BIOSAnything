using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Patching;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards added after the 2026-12-25 QC pass (research/code-qc-report.md):
/// D4 legacy family scoping, D9 no conflicting rule patterns across packs, D11 ExpectedHits table.
/// </summary>
public sealed class QcRegressionTests
{
    [Fact]
    public void PatchPackLibrary_ExpectedHits_SetForBoardSpecificPacks()
    {
        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(40, map["asus-x299-core-override-2100"].ExpectedHits);
        Assert.Equal(62, map["asus-w790-vcore-2000"].ExpectedHits);
        Assert.Equal(22, map["asus-z890-ocmr-other-ceilings"].ExpectedHits);
        Assert.Equal(2, map["intel-server-pl12-ifr-cap"].ExpectedHits);
        Assert.Equal(6, map["lenovo-thinkpad-t580-unlock"].ExpectedHits);
        Assert.Null(map["asrock-am5-600-800"].ExpectedHits);
    }

    [Fact]
    public void PatchPackLibrary_NoConflictingRulePatternsAcrossPacks()
    {
        // D9: two packs must never carry the same exact search pattern with different replacements.
        // Known, intentional overlap: the W790 and Z890 ASUS OCMR DRAM records share the same 16-byte
        // pattern (both were verified on their own board; the Z890 rule additionally widens the step to
        // 1000 uV). Applying both is harmless (the second finds nothing after the first rewrote the bytes).
        var allowedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "asus-w790-dram-2070|asus-z890-ocmr-dram-2070",
            "asus-z890-ocmr-dram-2070|asus-w790-dram-2070",
            // Same ASUS Z790 SiInitPreMemFsp clamp sites, two deliberate targets: DDR4-safe 1600 mV vs
            // the DDR5 2070 mV pack (intel-lga1700-ddr5-clamp-2070). Mutually exclusive by design.
            "intel-lga1700-ddr5-clamp-2070|asus-z790-fsp-dramclamp-1600",
            "asus-z790-fsp-dramclamp-1600|intel-lga1700-ddr5-clamp-2070",
        };
        var seen = new Dictionary<string, (string Pack, string Replace)>();
        var conflicts = new List<string>();
        foreach (var p in PatchPackLibrary.All)
        {
            foreach (var r in p.Rules)
            {
                if (r.Kind != PatchRuleKind.Pattern) continue;
                bool exact = true;
                foreach (byte m in r.FindMask) if (m != 0xFF) { exact = false; break; }
                if (!exact) continue;
                string key = $"{r.TargetLabel}|{Convert.ToHexString(r.FindBytes)}";
                string repl = Convert.ToHexString(r.ReplaceBytes);
                if (seen.TryGetValue(key, out var prev))
                {
                    if (prev.Replace != repl && !allowedPairs.Contains($"{prev.Pack}|{p.Id}"))
                        conflicts.Add($"{prev.Pack} vs {p.Id}: {key} {prev.Replace} != {repl}");
                }
                else seen[key] = (p.Id, repl);
            }
        }
        Assert.True(conflicts.Count == 0, "Conflicting pack rules: " + string.Join(" ; ", conflicts.Take(5)));
    }

    [Fact]
    public void PatchPackLibrary_LegacyX58Packs_TargetOnlyLegacyAmiBios8()
    {
        var legacy = PatchPackLibrary.All.Where(p => p.Id.StartsWith("legacy-ami8-", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(legacy.Count >= 2);
        foreach (var p in legacy)
        {
            Assert.Equal(1, p.TargetFamilies.Count);
            Assert.Equal(FirmwareFamily.LegacyAmiBios8, p.TargetFamilies[0]);
        }
    }

    [Fact]
    public void PatchPackLibrary_AllPacks_HaveUniqueIdsAndRules()
    {
        var ids = PatchPackLibrary.All.Select(p => p.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var p in PatchPackLibrary.All)
        {
            Assert.True(!string.IsNullOrWhiteSpace(p.Name));
            Assert.True(p.Rules.Count > 0, $"{p.Id} has no parsed rules");
        }
    }
}
