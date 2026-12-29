using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Am4 wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// Source of truth: research/recipe-specs-am4.md (top 6: PBO limits, FCLK, VDDG/VDDP, Curve Optimizer preset,
/// DDR4 timing clamps, Power Supply Idle Control). All six share the AM4-only gate in <see cref="Am4Gates"/>
/// and default to Mode=UnlockOnly.
/// </summary>
internal static class RecipeRegistryAm4
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new AmdPboLimitsRecipe(),
        new AmdAm4FclkRecipe(),
        new AmdVddgVddpUnlockRecipe(),
        new AmdAm4CurveOptimizerRecipe(),
        new AmdDramTimingClampsRecipe(),
        new AmdPsiLowCurrentIdleRecipe(),
    ];
}
