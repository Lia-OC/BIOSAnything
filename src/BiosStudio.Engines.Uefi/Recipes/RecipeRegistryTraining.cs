using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Training wave (research/memory-training-mods-deep-2026-12-27.md §4 C1–C4) — registered from
/// <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// </summary>
internal static class RecipeRegistryTraining
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new IntelTrainingForceRetrainRecipe(),
        new AmdTrainingForceRetrainRecipe(),
        new IntelTrainingMarginUnlockRecipe(),
        new AmdTrainingNitroExtendedRecipe(),
    ];
}
