using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the OldAmd wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// First half (old-AMD/X79 specs S1-S4, research/older-platforms-amd-x79.md §4):
/// S1 targeted Aptio IV chipset-page unlock, S2 AM3+ BCLK/PCIe clock, S3 AM3+ Turbo CORE/APM,
/// S4 FM2+/AM1 iGPU UMA frame buffer. S6-S10 live in <see cref="RecipeRegistryOldAmd2"/>.
/// </summary>
internal static class RecipeRegistryOldAmd
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new AmdAptio4TargetedUnhideRecipe(),
        new AmdAm3FsbBclkRecipe(),
        new AmdAm3TurboApmRecipe(),
        new AmdFm2IgpuUmaRecipe(),
    ];
}
