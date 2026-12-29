using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>Recipes added by the Am5Deep wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.</summary>
internal static class RecipeRegistryAm5Deep
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new Am5PboLimitsRecipe(),        // uefi.am5-pbo-limits        (S1)
        new Am5CurveOptimizerRecipe(),   // uefi.am5-curve-optimizer   (S2)
        new Am5FclkUclkRecipe(),         // uefi.am5-fclk-uclk         (S4)
        new Am5Prom21ChipsetsRecipe(),   // uefi.am5-prom21-chipsets   (S6)
        new Am5PbsBifurcationRecipe(),   // uefi.am5-pbs-bifurcation   (S7)
        new Am5MbistRecipe(),            // uefi.am5-mbist             (S10)
    ];
}
