using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Microcode;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Xeon E5 v3 (Haswell-EP, CPUID 0x000306F2) "turbo unlock" preparation recipe.
///
/// The community X99 turbo-boost-unlock method removes the Haswell-EP microcode update from
/// the BIOS so Intel's overclocking mailbox (MSR 0x150) is no longer locked down; the turbo ratios can
/// then be programmed with a UEFI tool/driver (unlocked overclocking mailbox) or the board's per-core ratio items.
///
/// This recipe invalidates every 0x000306F2 microcode entry in place (every signature dword in the
/// update header/sub-header is rewritten to 0xFFFFFFFF and the update checksum is adjusted so the
/// update still sums to zero), leaving the other microcodes (306F1 / 406F1 / 406F0 …) untouched.
/// It does NOT program ratios itself.
/// </summary>
public sealed class XeonE5v3TurboUnlockRecipe : IModRecipe
{
    public const uint HaswellEpCpuid = 0x000306F2;
    private const uint DeadSignature = 0xFFFFFFFF;

    public string Id => "uefi.xeon-e5-v3-turbo-unlock";
    public string Name => "Xeon E5 v3 Turbo Unlock (invalidate 0x306F2 microcode)";
    public string Description =>
        "Invalidates the Intel Haswell-EP (CPUID 0x000306F2) microcode updates in a UEFI BIOS (signatures -> 0xFFFFFFFF, " +
        "checksum re-balanced in place) so the CPU's overclocking mailbox is exposed for a turbo-ratio driver/tool. " +
        "X99 turbo-unlock preparation; other microcodes are left intact. Needs a full reflash — keep a programmer backup.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private sealed class Site
    {
        public required IntelUcodeHit Hit;
        public List<int> SigOffsets { get; } = new();
        public int ChecksumOffset { get; init; }
        public uint OldChecksum { get; init; }
        public uint NewChecksum { get; set; }
        public int BaseOffset => Hit.SecOff >= 0 ? Hit.BlobOff : Hit.RomOff;
        public int TargetSection => Hit.SecOff >= 0 ? Hit.SecOff : -1;
    }

    private static List<Site> FindSites(IFirmwareImage image)
    {
        var sites = new List<Site>();
        List<IntelUcodeHit> hits;
        try
        {
            hits = new IntelMicrocodeEngine().ScanBytes(image.RawBytes);
        }
        catch
        {
            return sites;
        }

        foreach (var h in hits)
        {
            bool target = h.Sig == HaswellEpCpuid || h.Sigs.Contains(HaswellEpCpuid);
            if (!target || h.Total < 0x40 || h.Bytes.Length < h.Total) continue;

            var sigOffs = new List<int>();
            for (int i = 0; i + 4 <= h.Total; i += 4)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(h.Bytes.AsSpan(i, 4)) == HaswellEpCpuid)
                    sigOffs.Add(i);
            }
            if (sigOffs.Count == 0) continue;

            int csumOff = h.Format == "ext" ? 0x10 : 0x08;
            uint delta = unchecked(DeadSignature - HaswellEpCpuid);
            uint newCsum = unchecked(h.CsumField - (uint)sigOffs.Count * delta);
            var s = new Site
            {
                Hit = h,
                ChecksumOffset = csumOff,
                OldChecksum = h.CsumField,
                NewChecksum = newCsum,
            };
            s.SigOffsets.AddRange(sigOffs);
            sites.Add(s);
        }
        return sites;
    }

    private static string WhereOf(Site s) =>
        s.Hit.SecOff >= 0
            ? $"sec 0x{s.Hit.SecOff:X8}+0x{s.Hit.BlobOff:X}"
            : $"raw 0x{s.Hit.RomOff:X8}";

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image." };

        var sites = FindSites(image);
        if (sites.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No Intel Haswell-EP (CPUID 0x000306F2) microcode update found — nothing to invalidate " +
                          "(this recipe targets X99 / Haswell-EP boards).",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {sites.Count} Haswell-EP (0x306F2) microcode update(s): invalidating signatures + re-balancing checksums.",
        };
        foreach (var s in sites)
        {
            preview.PlannedSteps.Add(
                $"Invalidate 0x306F2 signature(s) at {WhereOf(s)} ({s.Hit.Format}, {s.Hit.Total:N0} B, {s.SigOffsets.Count} dword(s): " +
                string.Join(", ", s.SigOffsets.Select(o => $"+0x{o:X}")) + $") and set checksum 0x{s.OldChecksum:X8} -> 0x{s.NewChecksum:X8}.");
        }
        preview.Warnings.Add(
            "Invalidates the Haswell-EP microcode only — ratio programming needs a separate UEFI tool/driver (OC mailbox MSR 0x150) " +
            "or the board's per-core turbo settings; this recipe does not set ratios.");
        preview.Warnings.Add(
            "All 0x306F2 copies (main + backup firmware volumes) are patched; keep an SPI programmer backup before flashing.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (!SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Not applicable to {image.Family} firmware." };

        var sites = FindSites(image);
        if (sites.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No Intel Haswell-EP (0x000306F2) microcode update found." };

        var plan = new FirmwarePatchPlan();
        int seq = 0;
        byte[] oldSig = BitConverter.GetBytes(HaswellEpCpuid);
        byte[] newSig = BitConverter.GetBytes(DeadSignature);
        foreach (var s in sites)
        {
            foreach (int off in s.SigOffsets)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.OverwriteBytes,
                    TargetSectionOffset = s.TargetSection,
                    Offset = s.BaseOffset + off,
                    PreviousBytes = oldSig,
                    NewBytes = newSig,
                    Description = "0x306F2 microcode signature -> 0xFFFFFFFF",
                    Sequence = ++seq,
                });
            }
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = s.TargetSection,
                Offset = s.BaseOffset + s.ChecksumOffset,
                PreviousBytes = BitConverter.GetBytes(s.OldChecksum),
                NewBytes = BitConverter.GetBytes(s.NewChecksum),
                Description = "0x306F2 microcode checksum re-balance",
                Sequence = ++seq,
            });
        }

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Planned {plan.Operations.Count} in-place patch(es) across {sites.Count} Haswell-EP microcode update(s).",
            Plan = plan,
            Warnings =
            {
                "After flashing, program the turbo ratios with a UEFI tool/driver (OC mailbox) — the microcode removal alone only unlocks the mailbox.",
            },
        };
    }
}
