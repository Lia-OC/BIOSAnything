using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes derived from Chinese-forum modding practice (2026-12-30 harvest, research\chinese-forums-recipe-hunt-2026-12-30.md)
/// — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <list type="bullet">
///   <item><c>uefi.xeon-e5-v3-turbo-unlock</c> — invalidates the Intel Haswell-EP (0x000306F2) microcode update(s)
///   in place so the overclocking mailbox is exposed (the X99 "turbo unlock" preparation).</item>
/// </list>
/// </summary>
internal static class RecipeRegistryZhMods
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new XeonE5v3TurboUnlockRecipe(),
    ];
}
