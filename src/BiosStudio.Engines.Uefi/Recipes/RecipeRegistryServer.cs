using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Server wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// Spec: research/recipe-specs-epyc-server.md.
/// </summary>
internal static class RecipeRegistryServer
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new EpycWorkloadProfileRecipe(),
        new EpycNpsTopologyRecipe(),
        new EpycCtdpPplRecipe(),
        new EpycMemorySpeedRecipe(),
        new IntelServerRasPolicyRecipe(),
        new IntelServerSncRecipe(),
    ];
}
