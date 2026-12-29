using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 memory-preset unlock (research/am4-mods-deep-2026-12-27.md sec. 3.5): MSI <c>Memory Try It!</c> and ASUS
/// <c>Memory Presets</c> / <c>Overclocking Presets</c> trees. Unlock-only - none of the rows is a value this recipe
/// can resolve.
/// <para>
/// MSI B450T: five <c>Memory Try It!</c> OneOf rows in <c>Setup</c> (Q_29F0_43D9A7 +0x3F8, Q_2A4C_43DA9D +0x477,
/// Q_2ACC_43DB97 +0x53E, Q_2B7C_43DC9B +0x679, Q_2BFF_43E109 +0x759; 29/29/31/145/145 options, <c>Disabled=0</c>
/// then every label <c>N/A</c> because MSI fills the list at runtime - so no option can be resolved by text and no
/// default is ever rewritten). ASUS C8DH/C8H: <c>Memory Presets</c> (DRAM Timing Control, Suppressed) with 24
/// <c>Load ... profile</c> SubmenuRefs plus <c>Overclocking Presets</c> and its <c>Load Generic OC Preset</c> /
/// <c>Load Water-cooled OC Preset</c> / <c>Load LN2 profile</c> children; C7H: <c>Memory Presets</c> (Suppressed) with
/// 11 children already Normal and <c>Overclocking Presets</c> Normal.
/// </para>
/// <para>
/// Note the full-width exclamation mark in MSI's <c>Memory Try It！</c> (U+FF01): the pattern accepts both spellings.
/// The ASUS preset refs carry no VarStore of their own, so the match set is name/kind based; the AM4 gate keeps the
/// recipe off Intel Z890/X299 images and the AM5 veto keeps it off AM5.
/// </para>
/// </summary>
public sealed class AmdAm4MemTryItRecipe : Am4DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(Memory Try It\s*[!\uFF01]|Memory Presets|Overclocking Presets|Load Generic OC Preset|Load Water-cooled OC Preset|Load \d+MHz .+ profile|Load The Stilt['\u2019]s .+ profile|Load .+ B-Die.*|Load .+ Hynix.*|Load LN2 profile|Load Raw MHz)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-am4-memtryit";
    public override string Name => "AM4 Memory Try It! / ASUS Memory & Overclocking Presets unlock";
    public override string Description =>
        "Unlocks the AM4 hidden memory-preset trees (unlock only - no value is ever written): MSI 'Memory Try It!' " +
        "x5 (Setup+0x3F8, +0x477, +0x53E, +0x679, +0x759; 29/29/31/145/145 options whose labels are all N/A in the IFR " +
        "because MSI fills them at runtime, so nothing can be resolved by text) and ASUS 'Memory Presets' " +
        "(DRAM Timing Control submenu, Suppressed on C8DH/C8H, 24 'Load ... profile' children on C8DH/C8H and 11 " +
        "already-Normal children on C7H) plus 'Overclocking Presets' with 'Load Generic OC Preset', " +
        "'Load Water-cooled OC Preset' and 'Load LN2 profile'. Mode is fixed to UnlockOnly: the rows are SubmenuRefs " +
        "(no variable) or runtime-populated OneOfs, so the recipe only clears the IFR suppressions and (when " +
        "AlsoUnlockParents=true, the default) keeps the 'Memory Presets' / 'Overclocking Presets' parents visible too. " +
        "The presets themselves write VDDIO/DRAM voltage and timings when picked in BIOS - use only with a matching " +
        "B-Die / Hynix kit. Gate: AM4 only; ASUS B550/X570/PRIME boards ship no preset tree and report N/A.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ["UnlockOnly"],
            "UnlockOnly (only): these rows are SubmenuRefs or runtime-populated OneOfs with unresolved labels, so there is no value to set - the recipe only clears IFR suppressions and exports runtime commands where a default exists."),
        new("AlsoUnlockParents", "Unlock the preset container submenus", "true", ["true", "false"],
            "true (default) keeps 'Memory Presets' and 'Overclocking Presets' themselves unlocked when their children are hidden; false leaves the two container rows untouched and only unlocks the 'Load ...' children."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 memory preset";
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override bool IncludeSubmenuRefs => true;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, AlsoUnlockParents={RecipeSetupHelpers.GetParam(p, "AlsoUnlockParents", "true").ToLowerInvariant()}";

    protected override bool MatchesQuestion(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!base.MatchesQuestion(q, parameters)) return false;
        if (RecipeSetupHelpers.GetBoolParam(parameters, "AlsoUnlockParents", true)) return true;
        string n = CleanName(q);
        return !(n.Equals("Memory Presets", StringComparison.OrdinalIgnoreCase)
                 || n.Equals("Overclocking Presets", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Unlock only: the OneOf rows are runtime-populated (all labels N/A), so no value can be resolved.</summary>
    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = CleanName(q).StartsWith("Memory Try It", StringComparison.OrdinalIgnoreCase)
            ? "MSI fills the Memory Try It option labels at runtime (all N/A in the IFR) - pick a preset in BIOS"
            : "runtime-populated preset list - unlock only";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "The presets write VDDIO/DRAM voltage + timings automatically when picked (e.g. 'Load 5000MHz 1.65v 2x8GB Hynix DJR'): only use them with a matching B-Die / Hynix kit; Memory Try It presets are MSI-validated but not board-DIMM-signed.";
        yield return "Memory Try It! options are all N/A in the IFR (MSI fills them at runtime), so this recipe cannot resolve or set a preset value - it only exposes the hidden rows; choose the preset in BIOS afterwards.";
        yield return "Unlocking is a pure IFR suppression edit for the ASUS SubmenuRefs (no variable, no setup_var command); the MSI OneOf rows export a command for their current default only.";
        yield return "Gate: AM4 only. ASUS B550/X570/PRIME boards carry no Memory Presets tree and report N/A; AM5 and Intel images are rejected by the platform gate.";
    }
}
