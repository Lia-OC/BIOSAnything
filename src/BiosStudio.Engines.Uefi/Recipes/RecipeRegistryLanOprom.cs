using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LAN option-ROM recipe (registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>).
/// <list type="bullet">
///   <item><c>uefi.lan-oprom-replace</c> - replace the Intel LAN PXE option ROM in the AMI CSM module
///   (A062CF1F, oprom record table) with a user-supplied legacy option ROM (v1: Aptio IV CSM boards;
///   Aptio V A0327FE0 packs are not supported yet).</item>
/// </list>
/// </summary>
internal static class RecipeRegistryLanOprom
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new LanOpromReplaceRecipe(),
    ];
}
