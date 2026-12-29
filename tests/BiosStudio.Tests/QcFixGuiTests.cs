using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi;

namespace BiosStudio.Tests;

/// <summary>
/// QC-fix regression tests (2026-12-27) for the recipe-side items bundled with the GUI QC2-007 pass:
/// D-RECIPE-1 (7 recipe Names shortened to the 90-char UI budget) and O-RECIPE-1 (uefi.amd-cbs-smu-power
/// cTdp/Ppl/Ppt/BoostFmax now default to the "Keep" sentinel instead of an empty string).
/// </summary>
public sealed class QcFixGuiTests
{
    private static readonly Dictionary<string, string> ExpectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["uefi.intel-ddr5-training-policy"] = "Intel DDR5 memory training policy unlock & presets",
        ["uefi.intel-vr-loadline"] = "Intel VR Loadline (AC/DC) + Voltage Limit unlock",
        ["uefi.intel-tvb-unlock"] = "Thermal Velocity Boost (TVB) submenu unlock",
        ["uefi.intel-overclocking-menu"] = "Intel OverClocking Performance Menu unlock",
        ["uefi.epyc-workload-profile"] = "AMD EPYC SP5 Workload Profile unlock (CBS block)",
        ["uefi.epyc-nps-topology"] = "EPYC NPS topology + SRAT L3 domain + interleaving",
        ["uefi.amd-systemaccess-unlock"] = "AMD SystemAccess visibility gate unlock",
    };

    [Fact]
    public void ShortenedRecipeNames_AreWithin90Chars_AndKeepTheirIds()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes().ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, expected) in ExpectedNames)
        {
            Assert.True(recipes.ContainsKey(id), $"recipe id '{id}' missing from the registry");
            var name = recipes[id].Name;
            Assert.True(name.Length <= 90, $"{id} Name is {name.Length} chars (> 90): '{name}'");
            Assert.Equal(expected, name, $"{id} Name changed unexpectedly");
            Assert.False(string.IsNullOrWhiteSpace(recipes[id].Description), $"{id} lost its Description elaboration");
        }
    }

    [Fact]
    public void AmdCbsSmuPower_NumericParams_DefaultToKeepSentinel_AndDocumentIt()
    {
        var recipe = UefiEngineBootstrap.CreateRecipes()
            .FirstOrDefault(r => r.Id.Equals("uefi.amd-cbs-smu-power", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(recipe);
        var pr = recipe as IParameterizedModRecipe;
        Assert.NotNull(pr);

        foreach (var key in new[] { "cTdp", "Ppl", "Ppt", "BoostFmax" })
        {
            var p = pr!.Parameters.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(p);
            Assert.Equal("Keep", p!.DefaultValue, $"{key} DefaultValue should be the Keep sentinel");
            Assert.Null(p.AllowedValues, $"{key} must stay free-text (AllowedValues null)");
            Assert.Contains("Keep", p.Description ?? "", $"{key} Description should document the Keep sentinel");
        }
    }
}
