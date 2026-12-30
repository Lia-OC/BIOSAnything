using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// SPD write-protection unlock recipe - registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <list type="bullet">
///   <item><c>uefi.spd-write-unlock</c> - clears the SMBus HOSTC.SPD_WD (bit 4) write protection: Aptio V boards via the
///   stock "SPD Write Disable" / "DRAM SPD Write" Setup option default, Aptio IV (8/9-series) boards by patching the
///   SPD_WD immediate in the Intel-reference PEIMs SmBusPei (9EA28D33) and PchSmbusArpDisabled (643DF777).</item>
/// </list>
/// </summary>
internal static class RecipeRegistrySpdWrite
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new SpdWriteUnlockRecipe(),
    ];
}
