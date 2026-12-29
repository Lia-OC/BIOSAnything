using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// ASRock Aptio V BCLK-unlock recipes — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <list type="bullet">
///   <item><c>uefi.asrock-z490-bclk-unlock</c> — Z490 AQUA-class locked-Comet-Lake BCLK unlock: neutralises
///   the IFR conditions hiding the BCLK Frequency items, raises the MSR 0x194 clamp from 102.9375 to 150 MHz
///   and lifts the two FSP-M UPD BCLK bits.</item>
/// </list>
/// </summary>
internal static class RecipeRegistryAsrockBclk
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new AsrockZ490BclkUnlockRecipe(),
    ];
}
