using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Engines.Legacy.Recipes;

/// <summary>
/// Unified one-click hidden menu &amp; setup option unlocker across ALL Legacy BIOS families:
/// AMIBIOS6/8 (Module 1B Show/Access flags), Award / Phoenix-Award (`_ITEM.BIN` StatusFlags),
/// and Phoenix 4.0 / FirstBIOS (`TEMPLAT0` visibility/suppression flags).
/// </summary>
public sealed class UnlockLegacyHiddenOptionsRecipe : IModRecipe
{
    public string Id => "legacy-unlock-hidden-options";
    public string Name => "Unlock All Hidden Legacy BIOS Setup Options & Menus";
    public string Description =>
        "Unhides suppressed, disabled, and show-only setup items across AMIBIOS8 (1B/21), " +
        "Award/Phoenix-Award (_ITEM.BIN), and Phoenix 4.0 (TEMPLAT0/STRINGS0).";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyAmiBios6,
        FirmwareFamily.LegacyAmiBios8,
        FirmwareFamily.LegacyAward,
        FirmwareFamily.LegacyPhoenixAward,
        FirmwareFamily.LegacyPhoenix,
    };

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!SupportedFamilies.Contains(image.Family) ||
            image is not (AmiLegacyImage or AwardImage or PhoenixLegacyImage))
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Only applicable to Legacy BIOS families (loaded image is {image.Family}).",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var setup = image.Setup;
        if (setup == null || !setup.CanToggleVisibility)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"No editable legacy Setup table detected in {image.SourceName}.",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var locked = FindHiddenQuestions(setup);
        if (locked.Count == 0)
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "All detected legacy Setup options are already visible and editable.",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            Summary = $"Found {locked.Count} hidden/restricted legacy Setup option(s) in {image.Family} ready to unlock.",
            RiskLevel = SecuritySeverity.Warning,
        };

        foreach (var q in locked)
            preview.PlannedSteps.Add($"Unlock '{q.Name}' ({q.Id}): {q.AccessLevel} / {q.Visibility} -> User / Normal");

        preview.Warnings.Add("Clear CMOS after flashing so BIOS reloads updated setup menus cleanly.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!SupportedFamilies.Contains(image.Family) ||
            image is not (AmiLegacyImage or AwardImage or PhoenixLegacyImage))
            return new ModRecipeResult { Success = false, Error = $"Only applicable to Legacy BIOS families (loaded image is {image.Family})." };

        var setup = image.Setup;
        if (setup == null || !setup.CanToggleVisibility)
            return new ModRecipeResult { Success = false, Error = "No editable legacy Setup table present." };

        var locked = FindHiddenQuestions(setup);
        if (locked.Count == 0)
            return new ModRecipeResult { Success = false, Error = "No hidden or read-only Setup options to unlock." };

        var plan = new FirmwarePatchPlan();
        int unlocked = 0;

        foreach (var q in locked)
        {
            if (setup.SetAccessLevel(q, SetupAccessLevel.User, out string msg))
            {
                unlocked++;
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateSetupDefaults,
                    TargetNodeId = q.Id,
                    Description = msg,
                });
            }
        }

        if (unlocked == 0)
            return new ModRecipeResult { Success = false, Error = "Failed to unlock any Setup items." };

        // QC F5: declare the module slots the model-owned edit rewrote (UpdateSetupDefaults is ignored by every legacy
        // rebuild — the operation only carries the intended byte ranges for the CLI guard / post-write verifier).
        AddLegacySetupRangeOps(plan, image, setup);

        return new ModRecipeResult
        {
            Success = true,
            Summary = $"Unlocked {unlocked} hidden/restricted legacy Setup item(s) in {image.Family}.",
            Plan = plan,
        };
    }

    /// <summary>
    /// Appends declarative <see cref="PatchOperationKind.UpdateSetupDefaults"/> operations carrying the ROM byte
    /// ranges a model-owned legacy Setup edit rewrites (the legacy rebuilds ignore this operation kind, the CLI
    /// post-write verifier maps it to intended ranges via <c>BiosSafetyGate.EditsFromPlan</c>).
    /// </summary>
    internal static void AddLegacySetupRangeOps(FirmwarePatchPlan plan, IFirmwareImage image, ISetupModel setup)
    {
        var ranges = new List<(int Offset, int Length, string Label)>();

        if (image is AmiLegacyImage ami && setup is AmiLegacySetupModel amiSetup)
        {
            foreach (var m in ami.Modules)
            {
                bool touched = (m.ModuleId == 0x1B && amiSetup.Has1BEdits) || (m.ModuleId == 0x21 && amiSetup.Has21Edits);
                if (!touched) continue;
                int slot = m.AllocatedSlotLength > 0 ? m.AllocatedSlotLength : m.HeaderLength + m.CompressedSize;
                ranges.Add((m.RomOffset, slot, $"AMIBIOS Module 0x{m.ModuleId:X2} slot"));
            }
        }
        else if (image is AwardImage award && setup is AwardSetupModel awardSetup)
        {
            foreach (var m in award.Modules)
            {
                bool touched = (awardSetup.HasOriginalTmpEdits
                                    && (m.ModuleId == 0x5000 || m.Filename.Equals("original.tmp", StringComparison.OrdinalIgnoreCase)))
                    || (awardSetup.HasItemBinEdits
                                    && (m.Filename.Equals("_ITEM.BIN", StringComparison.OrdinalIgnoreCase) || m.ModuleId == 0x40B5));
                if (!touched) continue;
                ranges.Add((m.RomOffset, m.TotalDiskFootprint, $"Award Module {m.Filename} slot"));
            }
        }
        else if (image is PhoenixLegacyImage phx && setup is PhoenixSetupModel phxSetup)
        {
            foreach (var m in phx.Modules)
            {
                bool touched = (phxSetup.HasTemplatEdits && m.ClassChar == 'T') || (phxSetup.HasStringsEdits && m.ClassChar == 'S');
                if (!touched) continue;
                ranges.Add((m.RomOffset, m.HeaderLength + m.CompressedSize, $"Phoenix Module {m.FileName} slot"));
            }
            if (phxSetup.HasVpdEdits && phxSetup.BcpVpdRomOffset >= 0 && phxSetup.GetUpdatedBcpVpd() is { } vpd)
                ranges.Add((phxSetup.BcpVpdRomOffset, vpd.Length, "Phoenix BCPVPD DMI strings"));
        }

        foreach (var (offset, length, label) in ranges)
        {
            if (offset < 0 || length <= 0) continue;
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetSectionOffset = offset,
                NewBytes = new byte[length],
                Description = $"{label} rewrite @0x{offset:X} (intended range).",
            });
        }
    }

    private static List<SetupQuestion> FindHiddenQuestions(ISetupModel setup) =>
        setup.AllQuestions
            .Where(q => q.AccessLevel == SetupAccessLevel.Hidden
                        || q.AccessLevel == SetupAccessLevel.Oem
                        || q.AccessLevel == SetupAccessLevel.Supervisor
                        || q.Visibility != SetupVisibility.Normal)
            .ToList();
}

/// <summary>
/// Legacy BIOS Sign-On Message &amp; OEM DMI String Editor recipe across Award (`original.tmp`),
/// AMIBIOS6/8 (Module 0x06 DMI Data / BIOS Tag), and Phoenix 4.0 (`BCPVPD` DMI fields).
/// Enforces strict length-preserving in-place patching so internal code/table offsets never shift.
/// </summary>
public sealed class BiosSignOnEditRecipe : IModRecipe
{
    public string NewText { get; set; } = "BIOSAnything Modded BIOS";
    public string TargetDmiKey { get; set; } = "Product";

    public string Id => "legacy-signon-dmi-editor";
    public string Name => "Legacy BIOS Sign-On Message & OEM DMI String Editor";
    public string Description =>
        "Safely edits Award BIOS Sign-On text, AMIBIOS DMI/Tag strings (Module 0x06), or Phoenix BCPVPD DMI strings in-place.";
    public ModRecipeCategory Category => ModRecipeCategory.LegacyPatch;

    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = new[]
    {
        FirmwareFamily.LegacyAmiBios6,
        FirmwareFamily.LegacyAmiBios8,
        FirmwareFamily.LegacyAward,
        FirmwareFamily.LegacyPhoenixAward,
        FirmwareFamily.LegacyPhoenix,
    };

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!SupportedFamilies.Contains(image.Family) ||
            image is not (AmiLegacyImage or AwardImage or PhoenixLegacyImage))
        {
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = $"Only applicable to Legacy BIOS families (loaded image is {image.Family}).",
                RiskLevel = SecuritySeverity.Info,
            };
        }

        if (image is AwardImage && image.Setup is AwardSetupModel awardSetup && awardSetup.SignOnOffset >= 0)
        {
            bool fits = Encoding.ASCII.GetByteCount(NewText) <= awardSetup.SignOnMaxLength;
            var p = new ModRecipePreview
            {
                IsApplicable = fits,
                Summary = fits
                    ? $"Replace Award BIOS Sign-On '{awardSetup.SignOnMessage}' -> '{NewText}' (slot {awardSetup.SignOnMaxLength}B)."
                    : $"New Sign-On text ({Encoding.ASCII.GetByteCount(NewText)}B) exceeds Award slot capacity ({awardSetup.SignOnMaxLength}B).",
                RiskLevel = SecuritySeverity.Info,
            };
            if (fits) p.PlannedSteps.Add($"Patch Award original.tmp Sign-On at +0x{awardSetup.SignOnOffset:X} and fix internal checksum.");
            return p;
        }

        if (image is PhoenixLegacyImage && image.Setup is PhoenixSetupModel phxSetup && phxSetup.DmiStrings.TryGetValue(TargetDmiKey, out var dmi))
        {
            bool fits = Encoding.ASCII.GetByteCount(NewText) <= dmi.MaxByteLength;
            var p = new ModRecipePreview
            {
                IsApplicable = fits,
                Summary = fits
                    ? $"Replace Phoenix BCPVPD '{TargetDmiKey}': '{dmi.Value}' -> '{NewText}' (slot {dmi.MaxByteLength}B)."
                    : $"New DMI text exceeds BCPVPD '{TargetDmiKey}' slot capacity ({dmi.MaxByteLength}B).",
                RiskLevel = SecuritySeverity.Info,
            };
            if (fits) p.PlannedSteps.Add($"Patch Phoenix BCPVPD '{TargetDmiKey}' at +0x{dmi.OffsetInVpd:X}.");
            if (fits) p.Warnings.Add("Phoenix BCPVPD DMI strings live inside the BootBlock; applying this recipe requires --allow-protected-regions.");
            return p;
        }

        if (image is AmiLegacyImage ami)
        {
            if (TryFindAmiDmiSlot(ami, out var dmiMod, out _, out int off, out int maxLen, out string oldVal))
            {
                bool fits = Encoding.ASCII.GetByteCount(NewText) <= maxLen;
                var p = new ModRecipePreview
                {
                    IsApplicable = fits,
                    Summary = fits
                        ? $"Replace AMIBIOS Module 0x{dmiMod.ModuleId:X2} DMI string '{oldVal}' -> '{NewText}' (slot {maxLen}B)."
                        : $"New text exceeds AMIBIOS DMI slot capacity ({maxLen}B).",
                    RiskLevel = SecuritySeverity.Info,
                };
                if (fits) p.PlannedSteps.Add($"Patch AMIBIOS Module 0x{dmiMod.ModuleId:X2} at +0x{off:X}.");
                return p;
            }
        }

        return new ModRecipePreview
        {
            IsApplicable = false,
            Summary = $"No editable Sign-On or DMI string slot located in {image.SourceName}.",
            RiskLevel = SecuritySeverity.Info,
        };
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!SupportedFamilies.Contains(image.Family) ||
            image is not (AmiLegacyImage or AwardImage or PhoenixLegacyImage))
            return new ModRecipeResult { Success = false, Error = $"Only applicable to Legacy BIOS families (loaded image is {image.Family})." };

        if (image is AwardImage && image.Setup is AwardSetupModel awardSetup && awardSetup.SignOnOffset >= 0)
        {
            if (!awardSetup.SetSignOnMessage(NewText, out string msg))
                return new ModRecipeResult { Success = false, Error = msg };

            var plan = new FirmwarePatchPlan();
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetNodeId = "AWARD_SIGNON",
                Description = msg,
            });
            UnlockLegacyHiddenOptionsRecipe.AddLegacySetupRangeOps(plan, image, awardSetup);
            return new ModRecipeResult { Success = true, Summary = msg, Plan = plan };
        }

        if (image is PhoenixLegacyImage && image.Setup is PhoenixSetupModel phxSetup && phxSetup.DmiStrings.ContainsKey(TargetDmiKey))
        {
            if (!phxSetup.SetDmiString(TargetDmiKey, NewText, out string msg))
                return new ModRecipeResult { Success = false, Error = msg };

            var plan = new FirmwarePatchPlan
            {
                // The BCPVPD DMI strings live inside the Phoenix BootBlock; the declared range makes the protected-region
                // guard flag it (the user confirms with --allow-protected-regions) and override the engine's own guard.
                AllowProtectedRangeOverride = true,
            };
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.UpdateSetupDefaults,
                TargetNodeId = $"BCPVPD_{TargetDmiKey}",
                Description = msg,
            });
            UnlockLegacyHiddenOptionsRecipe.AddLegacySetupRangeOps(plan, image, phxSetup);
            return new ModRecipeResult { Success = true, Summary = msg, Plan = plan };
        }

        if (image is AmiLegacyImage ami)
        {
            if (TryFindAmiDmiSlot(ami, out var dmiMod, out byte[] data, out int off, out int maxLen, out string oldVal))
            {
                byte[] updated = (byte[])data.Clone();
                if (!LegacyBinaryHelpers.WriteAsciiInPlace(updated, off, maxLen, NewText, 0x00))
                    return new ModRecipeResult { Success = false, Error = $"New text exceeds AMIBIOS DMI slot capacity ({maxLen}B)." };

                var plan = new FirmwarePatchPlan();
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.ReplaceNode,
                    TargetNodeId = dmiMod.NodeId,
                    Description = $"Update AMIBIOS DMI/Tag string '{oldVal}' -> '{NewText}'.",
                    PreviousBytes = data,
                    NewBytes = updated,
                });
                return new ModRecipeResult { Success = true, Summary = $"Updated AMIBIOS DMI string '{oldVal}' -> '{NewText}'.", Plan = plan };
            }
        }

        return new ModRecipeResult { Success = false, Error = "No editable Sign-On or DMI string slot found." };
    }

    /// <summary>
    /// Locates the AMIBIOS DMI string slot. QC F6: the DMI Data module (0x06, `_AMIDMI_` SMBIOS table — 3 KB of
    /// NUL-terminated strings on a real P5Q Deluxe) is tried FIRST; the ROM ID / BIOS Tag module (0x0C, e.g. an 8-byte
    /// "A0999001" board tag) is only a fallback. The old code took whichever of 0x06/0x0C came first in physical chain
    /// order, picked 0x0C on real boards, found no string slot and reported the recipe as Not Applicable.
    /// </summary>
    private static bool TryFindAmiDmiSlot(
        AmiLegacyImage ami,
        out AmiModuleEntry module,
        out byte[] data,
        out int offset,
        out int maxLen,
        out string oldValue)
    {
        module = null!;
        data = Array.Empty<byte>();
        offset = -1;
        maxLen = 0;
        oldValue = "";

        var ordered = ami.Modules
            .Where(m => m.ModuleId == 0x06 || m.ModuleId == 0x0C)
            .OrderBy(m => m.ModuleId == 0x06 ? 0 : 1)
            .ThenBy(m => m.RomOffset)
            .ToList();

        foreach (var candidate in ordered)
        {
            byte[]? payload = ami.ReadModulePayload(candidate, decompressed: true);
            if (payload == null) continue;

            int start = 0;
            int dmiMagic = LegacyBinaryHelpers.IndexOfAscii(payload, "_AMIDMI_");
            if (candidate.ModuleId == 0x06 && dmiMagic >= 0)
                start = dmiMagic + 8; // DMI string area follows the `_AMIDMI_` table header

            if (TryFindFirstStringSlot(payload, start, out int off, out int len, out string oldVal))
            {
                module = candidate;
                data = payload;
                offset = off;
                maxLen = len;
                oldValue = oldVal;
                return true;
            }
            if (start > 0 && TryFindFirstStringSlot(payload, 0, out off, out len, out oldVal))
            {
                module = candidate;
                data = payload;
                offset = off;
                maxLen = len;
                oldValue = oldVal;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindFirstStringSlot(ReadOnlySpan<byte> buf, out int offset, out int maxLen, out string value) =>
        TryFindFirstStringSlot(buf, 0, out offset, out maxLen, out value);

    private static bool TryFindFirstStringSlot(ReadOnlySpan<byte> buf, int startIndex, out int offset, out int maxLen, out string value)
    {
        offset = -1;
        maxLen = 0;
        value = "";
        int pos = Math.Max(0, startIndex);
        while (pos < buf.Length)
        {
            if (buf[pos] < 0x20 || buf[pos] > 0x7E) { pos++; continue; }
            int start = pos;
            while (pos < buf.Length && buf[pos] >= 0x20 && buf[pos] <= 0x7E) pos++;
            if (pos < buf.Length && buf[pos] == 0 && pos - start >= 4)
            {
                int padEnd = pos;
                while (padEnd < buf.Length && buf[padEnd] == 0) padEnd++;
                offset = start;
                maxLen = Math.Min(Math.Max(pos - start, Math.Max(0, padEnd - start - 1)), buf.Length - start);
                value = Encoding.ASCII.GetString(buf.Slice(start, pos - start));
                return true;
            }
            pos++;
        }
        return false;
    }
}
