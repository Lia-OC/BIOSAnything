using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Arrow Lake (LGA1851 / 800-series) wave (research/arrow-lake-lga1851-deep.md) - registered from
/// <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <para>
/// All six gate on <see cref="ArrowLakeGates.IsArrowLake"/> (Arrow Lake microcode 0xC0660 / 0xC0662 / 0xA06C1, or
/// an Arrow Lake-only Setup name, or an 800-series board string, minus the AM4/AM5, HEDT and LGA1700 vetoes), match
/// their controls by normalised question NAME, resolve every option by TEXT and default to <c>Mode=UnlockOnly</c>.
/// </para>
/// </summary>
internal static class RecipeRegistryArrowLake
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new ArrowLakeUndervoltProtectionRecipe(),  // uefi.intel-undervolt-protection-unhide
        new ArrowLakeCepRecipe(),                  // uefi.intel-cep-unhide
        new ArrowLakeAcDcLoadlineRecipe(),         // uefi.intel-acdc-loadline-unhide
        new ArrowLakeMtaDefaultsRecipe(),          // uefi.intel-mta-arl-defaults
        new ArrowLakeReBarRecipe(),                // uefi.intel-resizebar-unhide
        new ArrowLake200sBoostRecipe(),            // uefi.intel-200s-boost-enable
    ];
}
