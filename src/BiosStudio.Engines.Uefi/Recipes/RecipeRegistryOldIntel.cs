using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the OldIntel wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// <para>
/// LGA1150 (Haswell / Haswell Refresh / Devil's Canyon 0x306C3, Broadwell-C 0x40671, AMI Aptio IV)
/// research/older-platforms-lga1150.md §4. Gate fixes for this wave live in the existing recipes:
/// <c>uefi.rebar-enabler</c> (G2: name-only Above 4G Decoding / Re-Size BAR, never `Memory Remap`),
/// <c>uefi.intel-vrm-digi</c> (widened to the LGA1150 DIGI+ VRM form) and <c>uefi.dram-voltage-unlock</c>
/// (G1: ASUS String-typed `DRAM Voltage` on OCMR C05FBA7D, HWM one-ofs excluded).
/// </para>
/// </summary>
internal static class RecipeRegistryOldIntel
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new Lga1150BclkStrapRecipe(),
        new Lga1150DramTimingsRecipe(),
        new Lga1150OcLockRecipe(),
    ];
}
