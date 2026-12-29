using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the NextMods wave — registered from <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// Each wave owns its own file so parallel work never edits the bootstrap list.
/// <list type="bullet">
///   <item><c>uefi.dmi-string-edit</c> — length-preserving DMI/SMBIOS string edits inside the AMI DMI blob (DAF4BF89).</item>
///   <item><c>uefi.logo-swap</c> — wraps the boot-logo swapper (`logo` / UefiImageSlotEngine) with slot budget check.</item>
///   <item><c>uefi.acpi-oem-ids</c> — wraps `tables acpi --patch-oem` (6/8-byte OEM ID + per-table checksum repair).</item>
///   <item><c>uefi.vbios-gop-check</c> — report-only vBIOS / GOP diagnostic (empty plan, no writes).</item>
/// </list>
/// (<c>uefi.nvme-dxe-inject</c> keeps its registration in <see cref="UefiEngineBootstrap"/>; its parameter
/// descriptor fix lives in <see cref="NvmeDxeInjectRecipe"/>.)
/// </summary>
internal static class RecipeRegistryNextMods
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new DmiStringEditRecipe(),
        new LogoSwapRecipe(),
        new AcpiOemIdsRecipe(),
        new VbiosGopCheckRecipe(),
    ];
}
