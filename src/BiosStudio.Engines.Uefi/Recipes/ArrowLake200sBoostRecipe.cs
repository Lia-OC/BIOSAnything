using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-200s-boost-enable</c> - LGA1851 / Arrow Lake Intel 200S Boost profile
/// (research/arrow-lake-lga1851-deep.md section 5, section 6.3 #7).
/// <para>
/// Intel's 200S Boost is the warranty-safe Core Ultra 200S overclocking profile (NGU / D2D / memory). In the
/// firmware it is a two-stage switch:
/// <list type="bullet">
/// <item><description><c>Performance Preferences</c> 0x2DE7 in <c>VARSTORE_OCMR_SETTINGS_NAME</c> (+0xCBB),
/// Normal, <c>Intel Default Settings=0</c> / <c>ASUS Advanced OC Profile=1</c> (ASUS).</description></item>
/// <item><description><c>Intel Default Settings</c> 0x2DE8 (+0xCBC, <c>Performance=0</c> / <c>Extreme=1</c>) - the
/// dependent selector, Suppressed while Performance Preferences = ASUS Advanced OC Profile.</description></item>
/// <item><description><c>Intel 200S Boost</c> 0x2E4E at <c>VARSTORE_OCMR_SETTINGS_NAME</c>+0x156 (ASUS,
/// Suppressed, <c>Disabled=0</c> / <c>Enabled=1</c>, gated by Performance Preferences plus <c>Q 0x2593
/// (OCMR+0x8D5) = 7</c>), <c>Intel&#174; 200S Boost</c> 0x2A65 at <c>Setup</c>+3876 on Gigabyte, <c>Intel 200S
/// Boost</c> 0x29AD at <c>Setup</c>+0xF6B on MSI (Suppressed + GrayedOut), and the hidden <c>Intel OC 200S</c>
/// form (SubmenuRef 0x05B6, varstore <c>AmiOcSetuop</c>) with its <c>200S Boost</c> GrayedOut mirror.</description></item>
/// </list>
/// </para>
/// <para>
/// Mode=UnlockOnly (default, Risk=Info) unhides every part and exports runtime commands with the current
/// defaults; Mode=Apply (Risk=Warning) writes <c>Preferences</c> (default <c>Intel Default Settings</c>, so the
/// dependent selector is no longer suppressed) and <c>Boost</c> (default <c>Enabled</c>) by option TEXT. The
/// numeric Auto gate <c>Q 0x2593 = 7</c> has no prompt name and is reported as a warning rather than written.
/// </para>
/// </summary>
public sealed class ArrowLake200sBoostRecipe : ArrowLakeBase
{
    private static readonly Regex Pattern = new(
        @"^(Performance Preferences|Intel Default Settings|Intel 200S Boost|200S Boost|Intel OC 200S)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<string> PreferencesValues =
        ["Intel Default Settings", "ASUS Advanced OC Profile", "Keep"];

    private static readonly IReadOnlyList<string> BoostValues = ["Enabled", "Disabled", "Keep"];

    public override string Id => "uefi.intel-200s-boost-enable";
    public override string Name => "LGA1851: enable Intel 200S Boost profile (IDS gate + boost)";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) Intel 200S Boost profile: matches 'Performance Preferences' " +
        "(Intel Default Settings / ASUS Advanced OC Profile), the dependent 'Intel Default Settings' " +
        "(Performance / Extreme) selector, 'Intel 200S Boost' (ASUS OCMR, Gigabyte Setup, MSI Setup) and the hidden " +
        "'Intel OC 200S' form with its '200S Boost' mirror (AmiOcSetuop store) by question name. Unhides them and " +
        "exports setup_var_cv / RU.efi commands. Mode=UnlockOnly (default) changes no value; Mode=Apply writes " +
        "Preferences (default Intel Default Settings - the value that un-suppresses the dependent selector and the " +
        "boost item) and Boost (default Enabled) by option TEXT. The unnamed numeric Auto gate Q 0x2593 = 7 " +
        "(OCMR+0x8D5) is reported, not written. 200S Boost is Intel's warranty-safe NGU / D2D / memory OC profile for " +
        "Core Ultra 200S K parts.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults to Preferences / Boost."),
        new("Preferences", "Performance Preferences", "Intel Default Settings", PreferencesValues,
            "Applied in Mode=Apply to 'Performance Preferences' by option label: Intel Default Settings (default) or ASUS Advanced OC Profile; Keep leaves it untouched. Intel Default Settings is the value that un-suppresses the boost item."),
        new("Boost", "Intel 200S Boost", "Enabled", BoostValues,
            "Applied in Mode=Apply to 'Intel 200S Boost' / '200S Boost' by option label: Enabled (default), Disabled or Keep."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 Intel 200S Boost";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => true;      // 'Intel OC 200S' menu link
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Preferences={RecipeSetupHelpers.GetParam(p, "Preferences", "Intel Default Settings")}, Boost={RecipeSetupHelpers.GetParam(p, "Boost", "Enabled")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);
        if (name.Equals("Performance Preferences", StringComparison.OrdinalIgnoreCase))
        {
            string pref = RecipeSetupHelpers.GetParam(parameters, "Preferences", "Intel Default Settings");
            if (IsKeep(pref)) return TryCurrent(q, out target);
            if (TryLabel(q, out long pv, pref))
            {
                target = new ArrowLakeTarget(pv, true);
                return true;
            }
            note = $"this store has no '{pref}' option (options: {string.Join(", ", q.Options.Select(o => o.Text))})";
            return false;
        }
        if (name.EndsWith("200S Boost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("200S Boost", StringComparison.OrdinalIgnoreCase))
        {
            string boost = RecipeSetupHelpers.GetParam(parameters, "Boost", "Enabled");
            if (IsKeep(boost)) return TryCurrent(q, out target);
            if (TryLabel(q, out long bv, boost))
            {
                target = new ArrowLakeTarget(bv, true);
                return true;
            }
            note = $"this store has no '{boost}' option (options: {string.Join(", ", q.Options.Select(o => o.Text))})";
            return false;
        }
        // 'Intel Default Settings' dependent selector: no parameter, keep whatever the store ships (Performance).
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Intel 200S Boost is Intel's warranty-safe Core Ultra 200S overclocking profile (NGU, D2D and memory clock headroom). It is only valid on the K/KF SKUs and only with the 800-series platform; the CPU still has to accept the profile or the board falls back to Intel Default Settings.";
        yield return "The ASUS boost item is gated twice: by 'Performance Preferences' = Intel Default Settings (this recipe sets it in Mode=Apply) and by the unnamed numeric 'Q 0x2593' (OCMR+0x8D5) = 7, which has no prompt name and therefore cannot be resolved by name - this recipe unlocks and writes the named controls only and reports the gate instead of guessing an offset.";
        yield return "Gigabyte spells the prompt 'Intel(R) 200S Boost' and MSI ships it in Setup (Suppressed + GrayedOut); the recipe matches the normalised name, so all three vendors resolve. The hidden 'Intel OC 200S' menu (AmiOcSetuop store) is unlocked as a submenu link only - it carries no value of its own.";
    }
}
