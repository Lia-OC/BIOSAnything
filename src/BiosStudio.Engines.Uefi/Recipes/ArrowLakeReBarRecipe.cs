using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-resizebar-unhide</c> - LGA1851 / Arrow Lake Resize BAR + Above 4G menu unlock
/// (research/arrow-lake-lga1851-deep.md section 3.7, section 6.3 #6).
/// <para>
/// Targets (by name - the vendors disagree on the hyphen and even on the wording):
/// <list type="bullet">
/// <item><description><c>Resize BAR Support</c> / <c>Re-Size BAR Support</c> - ASUS 0x233B at <c>Setup</c>+0xCE5,
/// <b>GrayedOut</b>, default Enabled, gated by <c>[GrayedOut] when 'Q 0x241E' (SystemAccess+0x0000) = 1</c>; MSI
/// 0x1D93 (plus a twin 0x2DA9 at the same offset) at <c>Setup</c>+0x12C5, GrayedOut; ASRock 0x1DD2 at
/// <c>Setup</c>+0xE1E, GrayedOut; Gigabyte 0x2B74 is already Normal.</description></item>
/// <item><description><c>Above 4G Decoding</c> - ASUS 0x233A at <c>Setup</c>+0xCE4 (Suppressed + GrayedOut, two
/// SuppressIf scopes: <c>(0 == 0)</c> and <c>always</c>) with the SaSetup copy 0x0919 at <c>SaSetup</c>+0xA9
/// (Suppressed, min=max=1); MSI calls it <c>Above 4G memory/Crypto Currency mining</c> 0x1D92 at
/// <c>Setup</c>+0x12C4 and also has <c>Above 4GB MMIO BIOS assignment</c> 0x0377 at <c>SaSetup</c>+0xA9 (min=max=1).
/// </description></item>
/// <item><description><c>PCIE Resizable BAR Support</c> - the PchSetup copy at +0x3B6 (Suppressed, default
/// Enabled).</description></item>
/// </list>
/// </para>
/// <para>
/// This is the menu route only: no DXE driver is inserted and no module is added, so it complements (does not
/// replace) <c>uefi.rebar-enabler</c>. Mode=UnlockOnly (default, Risk=Info) unhides and exports runtime commands;
/// Mode=Apply (Risk=Warning) also writes <c>Rebar</c> / <c>Above4G</c> (both default <c>Enabled</c>) by option
/// text. ReBAR only takes effect with CSM off and a large enough 64-bit MMIO window.
/// </para>
/// </summary>
public sealed class ArrowLakeReBarRecipe : ArrowLakeBase
{
    private static readonly Regex Pattern = new(
        @"^(Re-?Size BAR Support|(PCIe )?Resizable BAR Support" +
        @"|Above 4G Decoding|Above 4G memory ?/ ?Crypto Currency mining|Above 4GB MMIO BIOS assignment)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Above4GName = new(
        @"^Above 4G", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<string> States = ["Enabled", "Disabled", "Keep"];

    public override string Id => "uefi.intel-resizebar-unhide";
    public override string Name => "LGA1851: unhide Resize BAR Support & Above 4G Decoding";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) Re-Size BAR menu unlock: matches 'Resize BAR Support' / " +
        "'Re-Size BAR Support' (ASUS Setup+0xCE5 GrayedOut behind SystemAccess 0x241E = 1, MSI Setup+0x12C5, ASRock " +
        "Setup+0xE1E, Gigabyte already Normal), 'Above 4G Decoding' plus the MSI wordings 'Above 4G memory/Crypto " +
        "Currency mining' and 'Above 4GB MMIO BIOS assignment', and the PchSetup 'PCIE Resizable BAR Support' copy - " +
        "all by question name (the vendors disagree on the hyphen and on the prompt text). Unhides them (clears the " +
        "GrayOut / SuppressIf scopes) and exports setup_var_cv / RU.efi commands. Mode=UnlockOnly (default) leaves " +
        "the ROM defaults alone; Mode=Apply writes Rebar / Above4G (both default Enabled) by option TEXT. Menu-only: " +
        "no DXE driver is inserted, so this complements uefi.rebar-enabler rather than replacing it.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults to Rebar / Above4G."),
        new("Rebar", "Resize BAR Support state", "Enabled", States,
            "Applied in Mode=Apply to 'Resize BAR Support' / 'Re-Size BAR Support' and the 'PCIE Resizable BAR Support' copy by option label: Enabled (default), Disabled or Keep."),
        new("Above4G", "Above 4G Decoding state", "Enabled", States,
            "Applied in Mode=Apply to 'Above 4G Decoding' (and the MSI 'Above 4G memory/Crypto Currency mining' / 'Above 4GB MMIO BIOS assignment' wordings) by option label: Enabled (default), Disabled or Keep."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 resize-BAR / above-4G";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;

    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Rebar={RecipeSetupHelpers.GetParam(p, "Rebar", "Enabled")}, Above4G={RecipeSetupHelpers.GetParam(p, "Above4G", "Enabled")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);
        bool above4g = Above4GName.IsMatch(name);
        string raw = RecipeSetupHelpers.GetParam(parameters, above4g ? "Above4G" : "Rebar", "Enabled");
        if (IsKeep(raw)) return TryCurrent(q, out target);

        if (q.Kind == SetupQuestionKind.OneOf)
        {
            if (TryLabel(q, out long v, raw))
            {
                target = new ArrowLakeTarget(v, true);
                return true;
            }
            note = $"this store has no '{raw}' option (options: {string.Join(", ", q.Options.Select(o => o.Text))})";
            return false;
        }
        if (q.Kind == SetupQuestionKind.CheckBox)
        {
            target = new ArrowLakeTarget(raw.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ? 1 : 0, true);
            return true;
        }
        note = $"{q.Kind} cannot be set to {raw}";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "This is the Setup-menu route only: it clears the GrayOut / SuppressIf scopes and (Mode=Apply) sets the default. It does not insert a DXE driver, so a board whose firmware disables ReBAR below the menu still needs the DXE route (uefi.rebar-enabler).";
        yield return "Resize BAR only takes effect with CSM/Legacy boot off and a 64-bit MMIO window large enough for the BAR: 'Above 4G Decoding' must be Enabled, and on the ASUS boards the GrayOut is gated by the SystemAccess variable 'Q 0x241E = 1' which this recipe does not touch - the item becomes editable once that variable is 0.";
        yield return "Enabling Above 4G Decoding / ReBAR on a board with a legacy (non-UEFI) GPU or an old add-in card can stop it from POSTing; clear CMOS to recover.";
    }
}
