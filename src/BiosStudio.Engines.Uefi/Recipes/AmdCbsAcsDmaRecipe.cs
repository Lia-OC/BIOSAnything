using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 CBS <c>ACS Enable</c> + <c>DMAr Support</c> + <c>DMA Protection</c> (research/am4-mods-deep-2026-12-27.md
/// sec. 3.1): the VFIO / IOMMU isolation trio, hidden by default on every AM4 board checked.
/// <para>
/// Verified layout (merged model): 500-series <c>AmdSetup+0x14B</c> (ACS), <c>+0x14A</c> (DMAr) and <c>+0x1CA</c>
/// (DMA Protection) with duplicate copies at <c>+0x236</c>/<c>+0x237</c>; 400-series <c>ACS Enable</c> at
/// <c>+0x108</c> (Normal), <c>+0xF2</c> and <c>+0x14B</c>. MSI B450T also carries <c>Setup+0x545/0x546</c>,
/// <c>+0x67B/0x67C</c>, <c>+0x75B/0x75C</c> copies (the ones MSI's own AMD CBS page reads) - those Setup copies are
/// matched here so the row the board reads is not left hidden; every other board keeps the AmdSetup-only filter.
/// </para>
/// <para>
/// Option values are resolved by TEXT because the encodings differ per vendor/copy: <c>ACS Enable</c> is
/// <c>Enable=1, Disabled=0, Auto=0xF*</c> while <c>DMAr Support</c>/<c>DMA Protection</c> are
/// <c>Auto=0xF*, Enabled=1, Disabled=0</c> on the AmdSetup copies and <c>Auto=0xF, Disabled=0, Enabled=1</c> (Disabled
/// and Enabled in the opposite order) on MSI's Setup copies. Targets are keyed on name + (VarStore, offset) so each
/// distinct variable is written once.
/// </para>
/// </summary>
public sealed class AmdCbsAcsDmaRecipe : Am4DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(ACS Enable|DMAr Support|DMA Protection)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-cbs-acs-dma";
    public override string Name => "AM4 CBS ACS Enable + DMAr Support + DMA Protection unlock";
    public override string Description =>
        "Unlocks (and optionally enables) the hidden AM4 CBS IOMMU/VFIO isolation trio: 'ACS Enable' " +
        "(AmdSetup+0x14B on 500-series, +0x108/+0xF2/+0x14B on 400-series), 'DMAr Support' (AmdSetup+0x14A + dup +0x237) " +
        "and 'DMA Protection' (AmdSetup+0x1CA + dup +0x236), plus MSI B450T's Setup+0x545/0x546, +0x67B/0x67C, " +
        "+0x75B/0x75C copies that the MSI AMD CBS page actually reads. Mode=UnlockOnly (default) only unhides the rows " +
        "and exports setup_var_cv / RU.efi / amisetupwriter runtime commands; Mode=Apply with Acs/Dmar/DmaProtection=Enable " +
        "rewrites the Optimal & Failsafe defaults to the Enable/Enabled option resolved by TEXT (never by index - the " +
        "option order differs between the AmdSetup and MSI Setup copies). ACS is what gives clean VFIO/IOMMU " +
        "groups; DMAr Support is reported to be a no-op on AM4 unless the board's IOMMU block is enabled. " +
        "Gate: AM4 only (AM5 has ACS Enable too and is rejected). MSI Setup copies are resolved by label and skipped when the label is missing.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched rows and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults to the Enable option."),
        new("Acs", "ACS Enable target", "Enable", ["Keep", "Enable"],
            "Target for 'ACS Enable' when Mode=Apply: Enable selects the row's Enable=1 option by label; Keep leaves the default untouched (runtime command still exported)."),
        new("Dmar", "DMAr Support target", "Enable", ["Keep", "Enable"],
            "Target for 'DMAr Support' when Mode=Apply: Enable selects the row's Enabled=1 option by label; Keep leaves the default untouched."),
        new("DmaProtection", "DMA Protection target", "Enable", ["Keep", "Enable"],
            "Target for 'DMA Protection' when Mode=Apply: Enable selects the row's Enabled=1 option by label; Keep leaves the default untouched."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 CBS ACS/DMA";
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    /// <summary>AmdSetup copies always; MSI's Setup copies only for the two DMAr/DMA Protection rows (never ACS).</summary>
    protected override bool ExtraMatches(SetupQuestion q)
    {
        if (Am4DeepGates.IsAmdSetupStore(q)) return true;
        if (!Am4DeepGates.IsSetupStore(q)) return false;
        string n = CleanName(q);
        return n.Equals("DMAr Support", StringComparison.OrdinalIgnoreCase)
               || n.Equals("DMA Protection", StringComparison.OrdinalIgnoreCase);
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Acs={RecipeSetupHelpers.GetParam(p, "Acs", "Enable")}, Dmar={RecipeSetupHelpers.GetParam(p, "Dmar", "Enable")}, DmaProtection={RecipeSetupHelpers.GetParam(p, "DmaProtection", "Enable")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        string want;
        if (n.Equals("ACS Enable", StringComparison.OrdinalIgnoreCase))
            want = RecipeSetupHelpers.GetParam(parameters, "Acs", "Enable");
        else if (n.Equals("DMAr Support", StringComparison.OrdinalIgnoreCase))
            want = RecipeSetupHelpers.GetParam(parameters, "Dmar", "Enable");
        else if (n.Equals("DMA Protection", StringComparison.OrdinalIgnoreCase))
            want = RecipeSetupHelpers.GetParam(parameters, "DmaProtection", "Enable");
        else
            return TryCurrent(q, out target);

        if (!apply || IsKeep(want)) return TryCurrent(q, out target);

        // Label-resolved, never index-based: ACS Enable is Enable=1 while the DMAr/DMA Protection rows are Enabled=1
        // with Disabled/Enabled in the opposite order on MSI's Setup copies.
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "Enable", "Enabled"))
        {
            target = new Am4Target(v, true);
            return true;
        }
        note = "no Enable/Enabled option on this selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "ACS (Access Control Services) relaxes PCIe peer-to-peer isolation so VFIO/IOMMU groups split cleanly; some devices assume isolation and can misbehave with ACS forced on - not a daily-gaming tweak.";
        yield return "DMAr Support on AM4 is reported to be a no-op unless the board's IOMMU block is enabled; the default is Auto on most boards and setting Enabled is harmless.";
        yield return "All copies of each name are written (AmdSetup + the MSI Setup copies) so the BIOS's own read wins whichever copy is live; targets are keyed on name + (VarStore, offset).";
        yield return "Mode=UnlockOnly only unhides the rows and exports the setup_var_cv / amisetupwriter commands; no default is rewritten until Mode=Apply.";
    }
}
