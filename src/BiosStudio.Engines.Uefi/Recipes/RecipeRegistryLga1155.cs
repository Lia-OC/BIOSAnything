using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the LGA1155 (Sandy Bridge / Ivy Bridge, 6/7-series) wave
/// (research/older-platforms-lga1155-x58-lga775.md §4 S1–S10) — registered from
/// <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <para>
/// New ids: <c>uefi.lga1155-turbo-ratio</c> (S1), <c>uefi.lga1155-bclk</c> (S3), <c>uefi.lga1155-vcore-offset</c> (S4),
/// <c>uefi.lga1155-power-limits</c> (S6), <c>uefi.lga1155-voltage-rails</c> (S8), <c>uefi.lga1155-pcie-link-speed</c> (S10).
/// Widened / fixed existing recipes (registered by their own waves): <c>uefi.lga1150-dram-timings</c> (S2),
/// <c>uefi.intel-vrm-digi</c> (S5), <c>uefi.igpu-dvmt-aperture</c> (S7), <c>uefi.sata-ahci-vmd</c> (S9).
/// </para>
/// </summary>
internal static class RecipeRegistryLga1155
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new Lga1155TurboRatioRecipe(),
        new Lga1155BclkRecipe(),
        new Lga1155VcoreOffsetRecipe(),
        new Lga1155PowerLimitsRecipe(),
        new Lga1155VoltageRailsRecipe(),
        new Lga1155PcieLinkSpeedRecipe(),
    ];
}
