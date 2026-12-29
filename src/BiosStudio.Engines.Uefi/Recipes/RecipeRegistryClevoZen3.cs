using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Recipes added by the Clevo NH5xAx Zen 3 hybrid audit wave
/// (research/xmg-apex15-zen3-hybrid-v11.3-teardown.md) — registered from
/// <see cref="UefiEngineBootstrap.CreateRecipes"/>.
/// <list type="bullet">
///   <item><c>uefi.clevo-nh5xax-zen3-audit</c> — report-only verdict (HYBRID / ZEN3-READY, BASE-ONLY (E22 stock),
///   E20 STOCK / BLOCKED, UNKNOWN NH5x VARIANT) with a per-check GUID/microcode/ACPI/DMI table; empty plan, no writes.</item>
/// </list>
/// </summary>
internal static class RecipeRegistryClevoZen3
{
    public static IEnumerable<IModRecipe> Recipes() =>
    [
        new ClevoZen3AuditRecipe(),
    ];
}
