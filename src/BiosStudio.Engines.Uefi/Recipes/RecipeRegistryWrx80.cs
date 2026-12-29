using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the WRX80 / Threadripper Pro wave (research/wrx80-modding.md) — registered from
/// <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// </summary>
internal static class RecipeRegistryWrx80
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new Wrx80AodMenuExposeRecipe(),      // uefi.wrx80-aod-menu-expose  (ASUS only: Ai Tweaker / OCMR rows)
        new Wrx80CbsEccRecipe(),             // uefi.wrx80-cbs-ecc          (CBS DRAM ECC / parity)
        new Wrx80CbsMemclk2000Recipe(),      // uefi.wrx80-cbs-memclk-2000  (CBS/AOD Memory Clock Speed)
        new Wrx80CbsNpsRecipe(),             // uefi.wrx80-cbs-nps          (CBS/AOD NUMA per socket + interleaving)
        new Wrx80PbsMmio43Recipe(),          // uefi.wrx80-pbs-mmio-43      (PBS / vendor MMIO above 4G limit)
        new Wrx80AmdCbsAodUnhideRecipe(),    // uefi.amd-cbs-aod-unhide     (AOD + CBS + PBS menu unhide)
    ];
}
