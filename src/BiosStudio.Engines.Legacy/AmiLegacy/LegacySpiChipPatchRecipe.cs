using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Legacy.AmiLegacy;

/// <summary>
/// Legacy AMIBIOS8 SPI Flash Chip Support Recipe (`legacy.spi-chip-patch`, P5E3 Pro W25Q32BV methodology):
/// Scans both copies of the AMIBIOS8 SPI flash driver (decompressed Module 0x1B AND uncompressed BootBlock)
/// for Winbond 16 Mbit W25X16 (`0x90` REMS `EF 14`, `0x9F` RDID `EF 30`, 2 MB base `0x200000`)
/// and patches them to Winbond 32 Mbit W25Q32BV/FV/JV (`EF 15`, `EF 40`, 4 MB base `0x400000`)
/// with automatic BootBlock `$BCS` 32-bit checksum recalculation.
/// </summary>
public sealed class LegacySpiChipPatchRecipe : IModRecipe
{
    // Exact x86 instruction byte patterns observed in real AMIBIOS8 Winbond SPI flash drivers:
    // 1. REMS 0x90 check: cmp ax, 0x14EF (3D EF 14) or cmp dx/cx, 0x14EF / literal EF 14
    // 2. RDID 0x9F check: cmp al, 0x30 / cmp ax, 0x30EF (EF 30)
    // 3. 2 MB flash write address base: add/sub 0x00200000 (00 00 20 00) -> 0x00400000 (00 00 40 00)
    private static readonly byte[] RemsW25X16Pattern = { 0xEF, 0x14 };
    private static readonly byte[] RdidW25X16Pattern = { 0xEF, 0x30 };
    private static readonly byte[] Base2MbPattern = { 0x00, 0x00, 0x20, 0x00 };

    public string Id => "legacy.spi-chip-patch";
    public string Name => "AMIBIOS8 SPI Flash Driver Patch (W25X16 2 MB -> W25Q32BV 4 MB)";
    public string Description =>
        "Scans AMIBIOS8 Module 0x1B and BootBlock for Winbond W25X16 (EF 14 / EF 30 / 2 MB base) SPI flash checks " +
        "and patches both copies for 32 Mbit W25Q32BV/FV/JV (EF 15 / EF 40 / 4 MB base) + $BCS BootBlock checksum.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[] { FirmwareFamily.LegacyAmiBios8 };

    public sealed class SpiDriverMatch
    {
        public required string RegionName { get; init; }
        public int RemsOffset { get; init; } = -1;
        public int RdidOffset { get; init; } = -1;
        public int BaseOffset { get; init; } = -1;
        public bool IsComplete => RemsOffset >= 0 && RdidOffset >= 0;
    }

    public List<SpiDriverMatch> ScanDrivers(AmiLegacyImage ami)
    {
        var matches = new List<SpiDriverMatch>();

        var mod1B = ami.Modules.FirstOrDefault(m => m.ModuleId == 0x1B);
        if (mod1B != null)
        {
            byte[]? data1B = ami.ReadModulePayload(mod1B, decompressed: true);
            if (data1B != null)
            {
                var m1B = FindWinbondDriverWindow(data1B, "Module 0x1B (unpacked)");
                if (m1B != null) matches.Add(m1B);
            }
        }

        // Also scan BootBlock copy (working ROM bytes — offsets are relative to this buffer, not RawBytes)
        byte[] romWork = ami.ReadWorkingRom();
        if (ami.BootBlockOffset >= 0 && ami.BootBlockOffset + ami.BootBlockLength <= romWork.Length)
        {
            var bbSpan = romWork.AsSpan(ami.BootBlockOffset, ami.BootBlockLength);
            var mBb = FindWinbondDriverWindow(bbSpan, "BootBlock");
            if (mBb != null)
            {
                matches.Add(new SpiDriverMatch
                {
                    RegionName = "BootBlock",
                    RemsOffset = mBb.RemsOffset >= 0 ? ami.BootBlockOffset + mBb.RemsOffset : -1,
                    RdidOffset = mBb.RdidOffset >= 0 ? ami.BootBlockOffset + mBb.RdidOffset : -1,
                    BaseOffset = mBb.BaseOffset >= 0 ? ami.BootBlockOffset + mBb.BaseOffset : -1,
                });
            }
        }

        return matches;
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not AmiLegacyImage ami || !SupportedFamilies.Contains(image.Family))
            return new ModRecipePreview { IsApplicable = false, Summary = $"Only applicable to Legacy AMIBIOS8 images (loaded image is {image.Family})." };

        var matches = ScanDrivers(ami);
        if (matches.Count == 0)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No Winbond W25X16 (EF 14 / EF 30) SPI driver copy found in Module 0x1B or BootBlock (may already be patched to W25Q32BV).",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            Summary = $"Found {matches.Count} Winbond W25X16 SPI driver copy/copies ready to patch to W25Q32BV (32 Mbit / 4 MB).",
            RiskLevel = SecuritySeverity.Danger,
        };

        foreach (var m in matches)
        {
            preview.PlannedSteps.Add(
                $"[{m.RegionName}] Patch REMS EF 14->EF 15 (@0x{m.RemsOffset:X}), RDID EF 30->EF 40 (@0x{m.RdidOffset:X})" +
                (m.BaseOffset >= 0 ? $", Flash Base 0x200000->0x400000 (@0x{m.BaseOffset:X})." : "."));
        }

        preview.Warnings.Add("Modifies BootBlock SPI driver copy and recalculates $BCS 32-bit checksum (requires AllowProtectedRangeOverride).");
        preview.Warnings.Add("After saving, use BuildMirrored4MbRom / `legacy mirror4m` to mirror the 2 MB output into a 4 MB SPI image before flashing W25Q32BV with a 3.3V programmer.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not AmiLegacyImage ami || !SupportedFamilies.Contains(image.Family))
            return new ModRecipeResult { Success = false, Error = $"Only applicable to Legacy AMIBIOS8 images (loaded image is {image.Family})." };

        var matches = ScanDrivers(ami);
        if (matches.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No unpatched Winbond W25X16 SPI driver found." };

        var plan = new FirmwarePatchPlan { AllowProtectedRangeOverride = true };

        // 1. Patch Module 0x1B copy
        var m1B = matches.FirstOrDefault(m => m.RegionName.StartsWith("Module 0x1B", StringComparison.Ordinal));
        var mod1B = ami.Modules.FirstOrDefault(m => m.ModuleId == 0x1B);
        if (m1B != null && mod1B != null)
        {
            byte[]? orig1B = ami.ReadModulePayload(mod1B, decompressed: true);
            if (orig1B != null)
            {
                byte[] patched1B = (byte[])orig1B.Clone();
                patched1B[m1B.RemsOffset + 1] = 0x15;
                patched1B[m1B.RdidOffset + 1] = 0x40;
                if (m1B.BaseOffset >= 0)
                    patched1B[m1B.BaseOffset + 2] = 0x40;

                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = mod1B.NodeId,
                    Description = "Patch Module 0x1B Winbond SPI driver (W25X16 -> W25Q32BV).",
                    PreviousBytes = orig1B,
                    NewBytes = patched1B,
                });
            }
        }

        // 2. Patch BootBlock copy (engine automatically recalculates $BCS 32-bit checksum!)
        var mBb = matches.FirstOrDefault(m => m.RegionName == "BootBlock");
        if (mBb != null)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = mBb.RemsOffset + 1,
                PreviousBytes = new byte[] { 0x14 },
                NewBytes = new byte[] { 0x15 },
                Description = $"BootBlock REMS W25X16->W25Q32BV @0x{mBb.RemsOffset + 1:X}",
            });
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                Offset = mBb.RdidOffset + 1,
                PreviousBytes = new byte[] { 0x30 },
                NewBytes = new byte[] { 0x40 },
                Description = $"BootBlock RDID W25X16->W25Q32BV @0x{mBb.RdidOffset + 1:X}",
            });
            if (mBb.BaseOffset >= 0)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.OverwriteBytes,
                    Offset = mBb.BaseOffset + 2,
                    PreviousBytes = new byte[] { 0x20 },
                    NewBytes = new byte[] { 0x40 },
                    Description = $"BootBlock Flash Base 2MB->4MB @0x{mBb.BaseOffset + 2:X}",
                });
            }

            // QC F13: the AMIBIOS8 rebuild recalculates the $BCS 32-bit BootBlock checksum dword after any BootBlock
            // write. Declare those 4 bytes as an intended range with the value the rebuild will produce, otherwise the
            // CLI post-write verifier reports the recalculated dword as a stray change and the apply exits 3.
            byte[] romWork = ami.ReadWorkingRom();
            int bcsOffset = ami.BcsOffset;
            if (bcsOffset >= 0 && bcsOffset + 8 <= romWork.Length)
            {
                byte[] simulated = (byte[])romWork.Clone();
                simulated[mBb.RemsOffset + 1] = 0x15;
                simulated[mBb.RdidOffset + 1] = 0x40;
                if (mBb.BaseOffset >= 0) simulated[mBb.BaseOffset + 2] = 0x40;

                if (AmiLegacyEngine.FixBootBlockBcsChecksum(simulated, ami.BootBlockOffset, ami.BootBlockLength, out int bcsCsumOff)
                    && bcsCsumOff == bcsOffset + 4
                    && bcsCsumOff + 4 <= romWork.Length)
                {
                    plan.Operations.Add(new PatchOperation
                    {
                        Kind = PatchOperationKind.OverwriteBytes,
                        Offset = bcsCsumOff,
                        PreviousBytes = romWork.AsSpan(bcsCsumOff, 4).ToArray(),
                        NewBytes = simulated.AsSpan(bcsCsumOff, 4).ToArray(),
                        Description = $"BootBlock $BCS 32-bit checksum dword recalculation @0x{bcsCsumOff:X}.",
                    });
                }
            }
        }

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Prepared W25Q32BV SPI flash driver patch plan ({matches.Count} driver copy/copies + $BCS recalc).",
            Plan = plan,
        };
    }

    private static SpiDriverMatch? FindWinbondDriverWindow(ReadOnlySpan<byte> buf, string regionName)
    {
        // Locate REMS (EF 14) paired closely (within 128 bytes) with RDID (EF 30) — characteristic of AMIBIOS8 Winbond probe!
        int search = 0;
        while (search < buf.Length - 2)
        {
            int rel = buf.Slice(search).IndexOf(RemsW25X16Pattern);
            if (rel < 0) break;
            int remsOff = search + rel;

            int winStart = Math.Max(0, remsOff - 128);
            int winEnd = Math.Min(buf.Length, remsOff + 128);
            int rdidRel = buf.Slice(winStart, winEnd - winStart).IndexOf(RdidW25X16Pattern);
            if (rdidRel >= 0)
            {
                int rdidOff = winStart + rdidRel;
                // Search backward within 2 KB for the 0x00200000 2 MB flash write address base
                int baseWinStart = Math.Max(0, remsOff - 0x800);
                int baseRel = buf.Slice(baseWinStart, remsOff - baseWinStart).LastIndexOf(Base2MbPattern);
                int baseOff = baseRel >= 0 ? baseWinStart + baseRel : -1;

                return new SpiDriverMatch
                {
                    RegionName = regionName,
                    RemsOffset = remsOff,
                    RdidOffset = rdidOff,
                    BaseOffset = baseOff,
                };
            }

            search = remsOff + 2;
        }
        return null;
    }
}
