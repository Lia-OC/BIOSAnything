using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>Second half of the old-AMD/X79 wave (timing records, X79 BCLK/ratios/IIO).</summary>
internal static class RecipeRegistryOldAmd2
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        // research/older-platforms-amd-x79.md §4 S6: 41-byte DDR3 timing records (VARSTORE_OCMR_TIMING_SETTINGS_NAME).
        new AmdAptio4TimingRecordsRecipe(),
        // §4 S7: X79 BCLK Frequency (String, OCMR+0x04) + CPU Strap (OCMR+0x2C, 100/125/166/250 MHz).
        new X79BclkStrapRecipe(),
        // §4 S8: X79 1..12-Core Ratio Limit + Max Freq Ratio + Turbo Mode + CPU Core Ratio (fills the ratio gate hole).
        new X79RatioLimitsRecipe(),
        // §4 S9: X79 IOU1/2/3 lane split + MMIOH Size + IOH Resource Selection + port link speeds.
        new X79IioBifurcationRecipe(),
        // §4 S10: X79 ME 8 MeAltDisable strap (PCHSTRP10[7] @0x128, IFD v1 + $FPT v0x20).
        new X79MeAltDisableRecipe(),
    ];
}
