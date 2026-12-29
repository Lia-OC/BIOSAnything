using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Intel300500 wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// </summary>
internal static class RecipeRegistryIntel300500
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        // Spec: research/recipe-specs-intel-300-500.md §4 C1–C6. All six are gated by
        // IntelConsumerGates.IsIntelConsumerDesktop (Intel 100–500-series consumer desktop only).
        new IntelAvxRatioOffsetRecipe(),   // uefi.intel-avx-ratio-offset
        new IntelCoreRatioLimitsRecipe(),  // uefi.intel-core-ratio-limits
        new IntelVrLoadlineRecipe(),       // uefi.intel-vr-loadline
        new IntelTvbUnlockRecipe(),        // uefi.intel-tvb-unlock
        new IntelOverclockingMenuRecipe(), // uefi.intel-overclocking-menu
        new IntelVrmDigiRecipe(),          // uefi.intel-vrm-digi
    ];
}
