using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Laptop wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// </summary>
internal static class RecipeRegistryLaptop
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new AmdPbsGraphicsModeRecipe(),
        new AmdLaptopMaxVoltageOffsetRecipe(),
        new IntelLaptopThermalTripPointsRecipe(),
        new IntelLaptopOcFeatureRecipe(),
        new AmdLaptopSvmUnlockRecipe(),
    ];
}
