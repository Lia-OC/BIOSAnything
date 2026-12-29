using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Vendors;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// One-click hidden menu &amp; locked option unlocker across AMI Aptio IV/V (SuppressIf + GrayOutIf +
/// DisableIf + SetupData Access=USER), InsydeH2O (IFR + SetupUtility PE32 tab lock), and Phoenix SCT.
/// </summary>
public sealed class UnlockAllHiddenMenusRecipe : IModRecipe
{
    public string Id => "uefi.unlock-hidden-menus";
    public string Name => "Unlock All Hidden BIOS Menus & Locked Options";
    public string Description =>
        "Unsuppresses SuppressIf/GrayOutIf/DisableIf IFR blocks (bulk scope unlock only; per-question access flags stay untouched) and scans InsydeH2O SetupUtility PE32 tab locks.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No editable UEFI HII/IFR Setup model found." };

        int activeSupps = setup.Suppressions.Count(s => s.Active && s.CanToggle);

        var tabLocks = image.Family == FirmwareFamily.UefiInsydeH2O
            ? InsydeH2OAdapter.ScanSetupUtilityTabLocks(setup.Browser.SetupBlob, setup.SetupSectionOffset, setup.SetupBlobOffset)
            : new List<InsydeTabLockSite>();

        bool applicable = activeSupps > 0 || tabLocks.Count > 0;
        var preview = new ModRecipePreview
        {
            IsApplicable = applicable,
            RiskLevel = image.Security?.HasBrickRisk == true ? SecuritySeverity.CriticalBrickRisk : SecuritySeverity.Warning,
            Summary = applicable
                ? $"Will unlock {activeSupps} IFR suppression/gray-out/disable block(s) and patch {tabLocks.Count} Insyde PE32 tab gate(s)."
                : "All discoverable menus and options are already unlocked.",
        };

        if (activeSupps > 0)
            preview.PlannedSteps.Add($"Splice early End (29 02) on {activeSupps} active SuppressIf/GrayOutIf/DisableIf block(s).");
        foreach (var tl in tabLocks)
            preview.PlannedSteps.Add($"Patch {tl.Description}.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Hardware boot verification (Boot Guard / AMD PSB) detected; flashing modified SPI may brick unless verified.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No editable UEFI Setup model loaded." };

        var (supps, _) = AmiAptioAdapter.UnlockAllHidden(setup);
        var plan = setup.BuildPatchPlan();

        int tabPatched = 0;
        if (image.Family == FirmwareFamily.UefiInsydeH2O)
        {
            var tabLocks = InsydeH2OAdapter.ScanSetupUtilityTabLocks(setup.Browser.SetupBlob, setup.SetupSectionOffset, setup.SetupBlobOffset);
            int seq = plan.Operations.Count;
            foreach (var tl in tabLocks)
            {
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.OverwriteBytes,
                    TargetSectionOffset = tl.SectionOffset,
                    Offset = tl.OffsetInBuffer,
                    PreviousBytes = tl.OriginalBytes,
                    NewBytes = tl.PatchedBytes,
                    Description = tl.Description,
                    Sequence = ++seq,
                });
                tabPatched++;
            }
        }

        return new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Summary = $"Unlocked {supps} IFR block(s), patched {tabPatched} Insyde tab gate(s).",
            Error = plan.IsEmpty ? "Nothing to unlock." : null,
            Plan = plan,
        };
    }
}
