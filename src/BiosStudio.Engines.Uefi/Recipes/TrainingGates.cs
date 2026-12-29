using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gates shared by the Training-wave recipes (research/memory-training-mods-deep-2026-12-27.md §4
/// C1–C4). Kept in their own file so a gate tweak never touches the shared recipe bases.
/// </summary>
internal static class TrainingGates
{
    /// <summary>Reject text for the Intel desktop training gates (C1 force-retrain, C3 margin unlock).</summary>
    public const string IntelDesktopRejectReason =
        "Intel desktop only (requires an Intel UEFI image that is not AMD, not the X299/W790/C621 SocketMemoryConfig " +
        "HEDT/Purley family and not an OEM laptop). No DDR5 requirement: Z170–Z890 DDR4/DDR5 boards qualify.";

    /// <summary>Reject text for the AMD full-retrain recipe (C2).</summary>
    public const string AmdRejectReason =
        "AMD-only recipe (requires an AMD UEFI image — EFS/$PSP or AMD CBS/AOD/AmdSetup VarStores — with the AGESA " +
        "memory-training controls; Intel boards have none of them).";

    /// <summary>Reject text for the AM5 Nitro-extended recipe (C4).</summary>
    public const string Am5RejectReason =
        "AMD AM5 only (requires an AM5/DDR5 image with AMD AOD/CBS/PBS menus; AM4, Intel and AMD HEDT/EPYC platforms are rejected).";

    /// <summary>
    /// Intel desktop gate for the MRC training policy recipes: Intel (not AMD EFS/PSP or CBS/AOD varstores), not the
    /// X299/C621/W790 <c>SocketMemoryConfig</c> HEDT/Purley family (option labels are string-desynced there — that
    /// family is owned by <c>uefi.hedt-purley-memory-oc</c>) and not an OEM laptop (same reference labels as desktops).
    /// Deliberately no DDR5/FSP requirement, unlike <c>uefi.intel-ddr5-training-policy</c>, so Z170–Z590 DDR4 boards
    /// (native MRC) qualify too.
    /// </summary>
    public static bool IsIntelTrainingDesktop(IFirmwareImage image, UefiSetupModel setup) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, setup)
        && !HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup)
        && !OemLaptopGates.IsOemLaptop(image);

    /// <summary>
    /// AMD gate for the family-wide full-retrain policy: <see cref="RecipeSetupHelpers.IsAmdPlatform"/> — covers
    /// AM4, AM5, sTR5/sWRX8 HEDT and EPYC (the MCR/PDE/DTRR names are shared across AOD/CBS/AmdSetup/OCMR stores).
    /// </summary>
    public static bool IsAmdTrainingPlatform(IFirmwareImage image, UefiSetupModel setup) =>
        RecipeSetupHelpers.IsAmdPlatform(image, setup);

    /// <summary>
    /// AM5 consumer gate for the extended Nitro/PHY tuning recipe and the AM5 MemOc / training-policy recipes:
    /// delegates to <see cref="Am5DeepGates.IsAm5Platform"/> — an AM5/DDR5 marker (<see cref="RecipeSetupHelpers.IsAm5Platform"/>
    /// or an EXPO/DDR5 Setup name) AND a positive AMD AOD/CBS/PBS marker, with the Intel, AMD HEDT/workstation and
    /// EPYC server vetoes.
    /// <para>
    /// The positive AMD marker is what rejects Intel DDR5 desktop boards (Z790/Z890 spell `DDR5` in many Setup
    /// names, so <see cref="RecipeSetupHelpers.IsAm5Platform"/> alone is TRUE there). The
    /// <see cref="Am5DeepGates.EpycMarker"/> veto is what rejects EPYC 9004 SP5 server images (H13SSL carries Zen 4
    /// microcode and DDR5 question names AND SEV-SNP / xGMI Link Configuration / PSP Firmware Versions); the ASUS
    /// TUF B850M AM5 <c>SEV Control</c> item is not in that marker set, so consumer AM5 boards still pass.
    /// </para>
    /// </summary>
    public static bool IsAm5TrainingPlatform(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Am5DeepGates.IsAm5Platform(image, setup)) return false;
        // Am5DeepGates accepts the AM5 knob vocabulary itself as a positive marker, so an Intel DDR5 board that
        // happens to spell 'DDR5 Nitro Mode' / 'Nitro RX Data' passes it - require a real AMD platform marker too.
        return RecipeSetupHelpers.IsAmdPlatform(image, setup) || Am4Gates.HasAm4Marker(image, setup);
    }
}
