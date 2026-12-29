using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>Recipes added by the Fsp wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.</summary>
internal static class RecipeRegistryFsp
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new IntelFspSwapPlanRecipe(),
    ];
}
