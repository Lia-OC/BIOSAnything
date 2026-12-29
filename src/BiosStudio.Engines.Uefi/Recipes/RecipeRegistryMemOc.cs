using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the memory-OC pack wave (research/memory-oc-recipe-pack-2026-12-28.md §3 R1–R4, R6, R7) —
/// registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// </summary>
internal static class RecipeRegistryMemOc
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new MemOcIntelDdr5RefreshRecipe(),     // R1 uefi.intel-ddr5-refresh-preset
        new MemOcAm5RefreshRecipe(),           // R2 uefi.amd-am5-refresh-preset
        new MemOcAm5OdtRttRecipe(),            // R3 uefi.amd-am5-odt-rtt
        new MemOcIntelDramVoltageRecipe(),     // R4 uefi.intel-dram-voltage-preset
        new MemOcIntelOdtRttDdr4Recipe(),      // R6 uefi.intel-odt-rtt-ddr4
        new MemOcAm4OdtRttRecipe(),            // R7 uefi.amd-am4-odt-rtt
    ];
}
