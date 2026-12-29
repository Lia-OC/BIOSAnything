using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Am4Deep wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Source of truth: research/am4-mods-deep-2026-12-27.md (top 5: CBS ACS/DMA, MSI AOD menu unlock, PBS ASPM/L1SS,
/// per-core Curve Optimizer, Memory Try It! / Memory Presets). All five share the AM4-only gate in
/// <see cref="Am4DeepGates"/>, de-duplicate targets on name + (VarStore, offset) and default to Mode=UnlockOnly.
/// </summary>
internal static class RecipeRegistryAm4Deep
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new AmdCbsAcsDmaRecipe(),
        new AmdAodMenuUnlockRecipe(),
        new AmdPbsAspmL1Recipe(),
        new AmdAm4CoPerCoreRecipe(),
        new AmdAm4MemTryItRecipe(),
    ];
}
