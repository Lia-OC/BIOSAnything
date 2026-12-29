using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-cep-unhide</c> - LGA1851 / Arrow Lake IA / GT / SA Current Excursion Protection unhide
/// (research/arrow-lake-lga1851-deep.md section 3.2, section 6.3 #4).
/// <para>
/// Targets (every CEP item, by name):
/// <list type="bullet">
/// <item><description>ASUS: <c>IA CEP Enable</c> 0x2DF0 / <c>GT CEP Enable</c> 0x2DF1 / <c>SA CEP Enable</c> 0x2DF2 in
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c> (+1467/1468/1469), <b>Normal</b>, Auto=0 / Disabled=1 / Enabled=2 - the only
/// vendor that ships them visible - plus the three hidden <c>CEP Enable</c> twins 0x082C / 0x0847 / 0x0861 at
/// <c>CpuSetup</c>+0x3CC/0x3CD/0x3CE (Enabled=1 / Disabled=0, default Enabled).</description></item>
/// <item><description>MSI: <c>IA CEP Support</c> 0x1FFD (and the GT/SA siblings 0x1FFE/0x1FFF) at <c>Setup</c>+0xF5D,
/// Suppressed + GrayedOut, Auto=0 / Disabled=1 / Enabled=2, plus the same three <c>CEP Enable</c> CpuSetup twins.
/// </description></item>
/// <item><description>Gigabyte: <c>IA CEP</c> 0x2A45 (Suppressed + GrayedOut, Auto/Disabled/Enabled).
/// ASRock: <c>IA CEP Enable</c> 0x029B in <c>CpuSetup</c> (Auto/Enabled/Disabled - note the option ORDER differs, so a
/// value-index guess would write the wrong state).</description></item>
/// </list>
/// </para>
/// <para>
/// The three CpuSetup twins are all named <c>CEP Enable</c> at consecutive offsets; <see cref="ArrowLakeBase.Distinct"/>
/// keys them on name + store + offset so all three survive (a name-only dedupe would drop two of them).
/// Mode=UnlockOnly (default, Risk=Info) only unhides; Mode=Apply (Risk=Warning) writes <c>State</c> (default
/// <c>Disabled</c>) by option TEXT, skipping a copy that does not offer the label.
/// </para>
/// </summary>
public sealed class ArrowLakeCepRecipe : ArrowLakeBase
{
    private static readonly Regex Pattern = new(
        @"^((IA|GT|SA) ?)?CEP( (Enable|Support))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<string> States = ["Disabled", "Enabled", "Auto", "Keep"];

    public override string Id => "uefi.intel-cep-unhide";
    public override string Name => "LGA1851: unhide IA / GT / SA CEP Enable controls";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) Current Excursion Protection unlock: matches 'IA CEP Enable', " +
        "'GT CEP Enable', 'SA CEP Enable' (ASUS OCMR, the only visible copies), 'CEP Enable' (the three hidden " +
        "CpuSetup twins per board), 'IA CEP Support' / 'GT CEP Support' / 'SA CEP Support' (MSI Setup) and 'IA CEP' " +
        "(Gigabyte) by question name. Unhides them and exports setup_var_cv / RU.efi commands. Mode=UnlockOnly " +
        "(default) leaves the ROM defaults alone; Mode=Apply writes State (default Disabled) to the Optimal & " +
        "Failsafe defaults by option TEXT - the same toggle is Disabled=1/Enabled=2 in the ASUS OCMR store, " +
        "Enabled=1/Disabled=0 in CpuSetup and Auto/Enabled/Disabled (order swapped) on ASRock. CEP throttles the " +
        "core when voltage droops below the AC/DC load-line model, so disabling it is the companion of an undervolt " +
        "or a raised load line.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults to State."),
        new("State", "CEP state", "Disabled", States,
            "Applied in Mode=Apply to every matched CEP control by option label: Disabled (default), Enabled or Auto (where the store offers it); Keep leaves the ROM default untouched."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 CEP";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, State={RecipeSetupHelpers.GetParam(p, "State", "Disabled")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string state = RecipeSetupHelpers.GetParam(parameters, "State", "Disabled");
        if (IsKeep(state)) return TryCurrent(q, out target);

        if (q.Kind != SetupQuestionKind.OneOf)
        {
            note = $"{state} resolves on a list selector only ({q.Kind} here)";
            return false;
        }
        if (TryLabel(q, out long v, state))
        {
            target = new ArrowLakeTarget(v, true);
            return true;
        }
        note = $"this store has no '{state}' option (options: {string.Join(", ", q.Options.Select(o => o.Text))})";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "CEP (Current Excursion Protection) throttles the core when the VRM voltage droops below what the AC/DC load-line model predicts. Disabling it removes that safety net: pair it with a sane load line and validate stability before keeping it.";
        yield return "The same toggle is encoded differently per store: ASUS OCMR 'IA/GT/SA CEP Enable' is Auto=0 / Disabled=1 / Enabled=2, the CpuSetup 'CEP Enable' twins are Enabled=1 / Disabled=0, MSI 'CEP Support' is Auto=0 / Disabled=1 / Enabled=2 and ASRock lists Enabled before Disabled. Every write here resolves by option TEXT, never by value or index.";
        yield return "ASUS exposes IA/GT/SA CEP at the top level already (Normal); on that board the recipe mainly unhides the three hidden CpuSetup twins, which are what the OS-side tools write.";
    }
}
