using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Backlog wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// </summary>
internal static class RecipeRegistryBacklog
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        // research\recipe-backlog-2026-12-26.md B01 / B05 / B06 / B08 / B09
        new MemoryTrainingPresetRecipe(),      // uefi.memory-training-preset (Intel consumer port; supersedes intel-training-oc-preset there)
        new AmdSystemAccessUnlockRecipe(),     // uefi.amd-systemaccess-unlock (EPYC / Supermicro SystemAccess gate)
        new SriovAbove4gRecipe(),              // uefi.sriov-above4g (SR-IOV + Above 4G + Re-Size BAR)
        new AmdCbsFanCurveRecipe(),            // uefi.amd-cbs-fan-curve (Clevo NH50Ax CBS/PBS fan curve, 39 controls)
        new AmdCbsSmuPowerRecipe(),            // uefi.amd-cbs-smu-power (cTDP / Package Power Limit / PPT / BoostFmax)
    ];
}
