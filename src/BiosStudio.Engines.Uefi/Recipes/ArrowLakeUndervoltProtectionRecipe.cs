using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// <c>uefi.intel-undervolt-protection-unhide</c> - LGA1851 / Arrow Lake Undervolt Protection unhide
/// (research/arrow-lake-lga1851-deep.md section 3.1, section 6.3 #3).
/// <para>
/// Verified layout (ASUS Z890 HERO 3503 / Z890-A / B860-F, MSI Z890 CARBON / MEG ACE, GB Z890 MASTER):
/// <c>UnderVolt Protection</c> 0x2025 (ASUS) / 0x1A8B (MSI) / 0x1D3F (GB) in <c>CpuSetup</c> at byte offset
/// 1115 (0x45B), Suppressed, default <b>1 = Enabled</b>, options <c>Disabled=0, Enabled=1</c>. ASRock Z890 Taichi
/// carries the same item at <c>CpuSetup+1121</c> (+6 shift). ASUS ships a second copy 0x00EF in
/// <c>VARSTORE_OCMR_SETTINGS_NAME</c> (+134) gated by <c>Q 0x25BB = 1</c>, options
/// <c>Auto=0, Disabled=1, Enabled=2</c>, default Auto. Every copy is Suppressed on every stock board. Offsets are
/// documented for evidence only - targets are matched by question NAME and values by option TEXT, so the ASRock
/// +6 shift and the OCMR copy resolve without arithmetic.
/// </para>
/// <para>
/// Mode=UnlockOnly (default, Risk=Info) unhides every copy and exports the runtime command for its current
/// default; Mode=Apply (Risk=Warning) also writes <c>State</c> (default <c>Disabled</c>) to the Optimal &amp;
/// Failsafe defaults of each copy that offers that label.
/// </para>
/// </summary>
public sealed class ArrowLakeUndervoltProtectionRecipe : ArrowLakeBase
{
    private static readonly Regex Pattern = new(
        @"^Under ?Volt ?Protection$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<string> States = ["Disabled", "Enabled", "Auto", "Keep"];

    public override string Id => "uefi.intel-undervolt-protection-unhide";
    public override string Name => "LGA1851: unhide UnderVolt Protection (CpuSetup + OCMR copies)";
    public override string Description =>
        "Intel LGA1851 (Arrow Lake / 800-series) Undervolt Protection unlock: matches every 'UnderVolt Protection' " +
        "question by name - the Intel CpuSetup bit (offset 0x45B, +6 on ASRock) and the ASUS OCMR copy " +
        "(Auto/Disabled/Enabled, gated by Q 0x25BB = 1) - unhides it (it is Suppressed on every stock Z890/B860 " +
        "board, default 1 = Enabled) and exports setup_var_cv / RU.efi commands. Mode=UnlockOnly (default) leaves the " +
        "ROM defaults alone; Mode=Apply writes State (default Disabled) to the Optimal & Failsafe defaults of each " +
        "copy that offers that option label (the CpuSetup copies have no 'Auto'; the OCMR copy has Disabled=1, not 0). " +
        "Undervolt Protection is a microcode/processor limiter, so a board that re-arms it still wins over the " +
        "setting. Complements uefi.undervolt-protection-unlock (the generic all-platform blanket).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults to State."),
        new("State", "UnderVolt Protection state", "Disabled", States,
            "Applied in Mode=Apply to 'UnderVolt Protection' by option label: Disabled (default) or Enabled, or Auto where the store offers it (ASUS OCMR copy); Keep leaves the ROM default untouched."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "LGA1851 UnderVolt Protection";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;

    /// <summary>Info while only visibility changes, Warning once a default is rewritten.</summary>
    protected override SecuritySeverity RiskFor(bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        apply ? SecuritySeverity.Warning : SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, State={RecipeSetupHelpers.GetParam(p, "State", "Disabled")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out ArrowLakeTarget target, out string? note)
    {
        target = default;
        note = null;
        if (q.Kind == SetupQuestionKind.String)
        {
            // This recipe never matches strings (IncludeStrings = false); kept as a guard for a store that ships one.
            note = "BIOS text field on this store - unlock-only, type the value in BIOS";
            return false;
        }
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
        yield return "Undervolt Protection is a microcode/processor feature (UVP): it limits how far a voltage may be reduced below the fused minimum and is enabled by default. Clearing it in Setup is what lets a negative voltage offset / undervolt stick, but a processor whose microcode re-arms UVP still wins over the setting.";
        yield return "ASUS ships two copies: the Intel bit in CpuSetup (offset 0x45B here, 0x461 on ASRock, OneOf Disabled=0 / Enabled=1, default Enabled) and the OEM copy in VARSTORE_OCMR_SETTINGS_NAME (Auto=0 / Disabled=1 / Enabled=2, default Auto) behind 'Q 0x25BB = 1'. Both are matched by name and unlocked; values are resolved by option text, so Disabled is 0 in CpuSetup and 1 in the OCMR store.";
        yield return "Mode=Apply rewrites the Setup defaults inside the image: a reflash is required. For a no-reflash experiment export the UnlockOnly setup_var_cv command and run it from a UEFI shell instead.";
    }
}
