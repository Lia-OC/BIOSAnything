using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Legacy.Recipes;

namespace BiosStudio.Engines.Legacy;

/// <summary>
/// Registration entry point for legacy BIOS engines (AMIBIOS6/8, Award 4.51PG / Phoenix-Award 6.00PG, Phoenix 4.0 / FirstBIOS)
/// and built-in legacy modding recipes.
/// </summary>
public static class LegacyEngineBootstrap
{
    public static void Register(FirmwareEngineRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new AmiLegacyEngine());
        registry.Register(new AwardEngine());
        registry.Register(new PhoenixLegacyEngine());
    }

    public static IReadOnlyList<IModRecipe> CreateDefaultRecipes() => new IModRecipe[]
    {
        new UnlockLegacyHiddenOptionsRecipe(),
        new BiosSignOnEditRecipe(),
        new PhoenixWhitelistRecipe(),
        new LegacySpiChipPatchRecipe(),
        new Ami8SetupRecordEditRecipe(),
    };

    public static IImageSlotEngine? ResolveImageSlotEngine(IFirmwareImage image) => image switch
    {
        AmiLegacyImage => new AmiLegacyImageSlotEngine(),
        AwardImage => new AwardImageSlotEngine(),
        _ => null,
    };
}
