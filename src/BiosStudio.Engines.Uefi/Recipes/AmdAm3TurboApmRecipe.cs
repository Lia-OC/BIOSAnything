using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S3 <c>uefi.amd-am3-turbo-apm</c> - AM3+ Turbo CORE + APM Master Mode expose/preset
/// (research/older-platforms-amd-x79.md §4 S3, §2.1).
/// <para>
/// Targets: <c>AMD Turbo CORE technology</c> (OneOf Auto=0/Disabled=1/Enabled=2 in the ASUS OCMR varstore,
/// present twice per board at OCMR+0xBC and the shadow OCMR+0xBB on M5A99FX - both copies matched, deduped by
/// (store, offset), both rewritten to Enabled=2 by default); <c>Turbo CORE Ratio</c> (IFR String, OCMR+0x2E);
/// <c>Apm Master Mode</c> (OneOf Auto=0/Disabled=1/Enabled=2 at Setup+0x3F, Suppressed+GrayedOut - exposed but
/// Defaults to Auto=0, because the widely-quoted AM3+ guidance is not to disable APM); and the already-visible
/// power knobs <c>Core C6 State</c> (Setup+0x3C), <c>Cool'n'Quiet</c> (Setup+0x37) and <c>C1E</c> (Setup+0x3B),
/// which are left alone unless <c>PowerSaving=Disabled</c> is requested.
/// </para>
/// <para>
/// Gate: AGESA <c>OrochiPI</c> or the <c>SR5690ASetup</c> varstore, plus the OCMR varstore carrying
/// <c>AMD Turbo CORE technology</c> (MSI 990FXA-GD80 has no OCMR store and calls it "AMD Turbo Core Technology"
/// in Setup - it does not fire). Risk = Info.
/// </para>
/// </summary>
public sealed class AmdAm3TurboApmRecipe : OldAmdRecipeBase
{
    public const string RecipeId = "uefi.amd-am3-turbo-apm";

    public override string Id => RecipeId;
    public override string Name => "AM3+ Turbo CORE + APM Master Mode expose/preset";
    public override string Description =>
        "Exposes and presets the hidden AM3+ Turbo CORE / APM controls: AMD Turbo CORE technology (both OCMR copies at OCMR+0xBC and the shadow OCMR+0xBB on M5A99FX -> Enabled=2 by default), Turbo CORE Ratio (IFR String at OCMR+0x2E, optional ASCII value), Apm Master Mode (Setup+0x3F, exposed but kept at Auto=0 by default), and the already-visible Core C6 State / Cool'n'Quiet / C1E knobs (left alone unless PowerSaving=Disabled). " +
        "Offsets are read from the model (they differ per board: e.g. OCMR+0xE7/+0xE8 on M5A97, +0xBD/+0xBC on Crosshair V) and copies collapse by (store, offset); QIDs are never used. " +
        "Gate: AGESA OrochiPI or SR5690ASetup && AMD Turbo CORE technology present in the c05fba7d OCMR varstore; AM4/AM5/modern boards are refused. Risk Info; Mode=UnlockOnly default, Mode=Apply rewrites defaults.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the Optimal & Failsafe defaults where a target value resolves."),
        new("Turbo", "AMD Turbo CORE technology", "Enabled", ["Enabled", "Disabled", "Auto", "Keep"],
            "Value for both AMD Turbo CORE technology copies (option text resolved: Enabled=2 / Disabled=1 / Auto=0). Keep leaves the defaults untouched (unlock only)."),
        new("Apm", "Apm Master Mode", "Auto", ["Auto", "Disabled", "Enabled", "Keep"],
            "Value for Apm Master Mode (Auto=0/Disabled=1/Enabled=2). Default Auto keeps the firmware/community-recommended setting; disabling APM removes the APM TDP throttle."),
        new("PowerSaving", "Core C6 / Cool'n'Quiet / C1E", "Keep", ["Keep", "Disabled"],
            "Keep leaves the already-visible Core C6 State, Cool'n'Quiet and C1E knobs alone; Disabled sets all three to their Disabled option by label."),
        new("TurboRatio", "Turbo CORE Ratio (String)", "Keep", null,
            "Optional value for the Turbo CORE Ratio IFR String field (e.g. 42). Keep leaves the field untouched; written as an ASCII runtime command (no numeric default exists)."),
    ];

    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;
    protected override string TargetLabel => "AM3+ Turbo CORE / APM control(s)";
    protected override string RejectReason => OldAmdGates.Am3RejectReason + " An 'AMD Turbo CORE technology' question in the c05fba7d OCMR varstore is required.";

    private static readonly string[] OcmrTargets = ["AMD Turbo CORE technology", "Turbo CORE Ratio"];
    private static readonly string[] SetupTargets = ["Apm Master Mode", "Core C6 State", "Cool'n'Quiet", "C1E"];

    protected override bool Gate(IFirmwareImage image, UefiSetupModel setup) =>
        OldAmdGates.IsAm3Orochi(image, setup)
        && OldAmdGates.HasOcmrVarStore(setup)
        && setup.AllQuestions.Any(q => OldAmdHelpers.IsOldOcmrStore(q) && OldAmdHelpers.NameIs(q, "AMD Turbo CORE technology"));

    protected override List<SetupQuestion> SelectTargets(UefiSetupModel setup) =>
        OldAmdHelpers.DistinctByStoreOffset(setup.AllQuestions.Where(q =>
            q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.String or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
            && ((OldAmdHelpers.IsOldOcmrStore(q) && OcmrTargets.Any(n => OldAmdHelpers.NameIs(q, n)))
                || (OldAmdHelpers.IsOldSetupStore(q) && SetupTargets.Any(n => OldAmdHelpers.NameIs(q, n))))));

    protected override TargetPlan PlanTarget(IFirmwareImage image, UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        string name = q.Name.Trim();
        string spot = OldAmdHelpers.Spot(q);

        if (name.Equals("AMD Turbo CORE technology", StringComparison.OrdinalIgnoreCase))
        {
            string wanted = RecipeSetupHelpers.GetParam(parameters, "Turbo", "Enabled");
            if (IsKeep(wanted))
                return new TargetPlan([$"Unhide '{name}' ({spot}) (Turbo=Keep; no default change)."]);
            if (!OldAmdHelpers.TryResolveOption(q, wanted, out long v))
                return new TargetPlan([$"Unhide '{name}' ({spot}); no '{wanted}' option on this selector (options: {OldAmdHelpers.OfferList(q)}) - default not written."]);
            string step = apply
                ? $"Set '{name}' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide '{name}' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        if (name.Equals("Turbo CORE Ratio", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "TurboRatio", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Unhide 'Turbo CORE Ratio' [String] at {spot} (no ratio value requested; pass --param TurboRatio=<n>, e.g. 42, to emit a String write)."]);
            string value = raw.Trim();
            if (!OldAmdHelpers.TryParseInt(value, out long ratio) || ratio < 1 || ratio > 255)
                return new TargetPlan([$"Unhide 'Turbo CORE Ratio' [String] at {spot}; TurboRatio '{value}' is not an integer 1-255 - value not written."]);
            string cmd = OldAmdHelpers.AsciiRuntimeCommand(q, value);
            string step = apply
                ? $"Unhide 'Turbo CORE Ratio' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {OldAmdHelpers.AsciiHex(value)}); IFR String fields have no numeric default record, type it in BIOS Setup or use the exported runtime command."
                : $"Unhide 'Turbo CORE Ratio' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {OldAmdHelpers.AsciiHex(value)}) via runtime command; ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], null, null, cmd);
        }

        if (name.Equals("Apm Master Mode", StringComparison.OrdinalIgnoreCase))
        {
            string wanted = RecipeSetupHelpers.GetParam(parameters, "Apm", "Auto");
            if (IsKeep(wanted))
                return new TargetPlan([$"Unhide '{name}' ({spot}) (Apm=Keep; no default change)."]);
            if (!OldAmdHelpers.TryResolveOption(q, wanted, out long v))
                return new TargetPlan([$"Unhide '{name}' ({spot}); no '{wanted}' option on this selector (options: {OldAmdHelpers.OfferList(q)}) - default not written."]);
            string step = apply
                ? $"Set '{name}' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot}) (APM TDP-throttle switch; Auto keeps the firmware default)."
                : $"Unhide '{name}' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        if (name.Equals("Core C6 State", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Cool'n'Quiet", StringComparison.OrdinalIgnoreCase)
            || name.Equals("C1E", StringComparison.OrdinalIgnoreCase))
        {
            string ps = RecipeSetupHelpers.GetParam(parameters, "PowerSaving", "Keep");
            if (IsKeep(ps))
                return new TargetPlan([$"Expose '{name}' ({spot}) (already visible on these boards; default unchanged for PowerSaving=Keep)."]);
            if (!OldAmdHelpers.TryResolveOption(q, "Disabled", out long v))
                return new TargetPlan([$"Expose '{name}' ({spot}); no Disabled option on this selector (options: {OldAmdHelpers.OfferList(q)}) - default not written."]);
            string step = apply
                ? $"Set '{name}' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide '{name}' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        return new TargetPlan([$"Unhide '{name}' at {spot}."]);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) =>
    [
        "Apm Master Mode is exposed but defaults to Auto (0): the widely-quoted M5A99FX OC guidance is to leave APM alone; disabling it removes the APM TDP throttle but changes boost behaviour.",
        "AMD Turbo CORE technology is matched on both OCMR copies (primary OCMR+0xBC and shadow OCMR+0xBB on M5A99FX; offsets differ per board and are read from the model) and both are written to Enabled (2) in Mode=Apply.",
        "Turbo CORE Ratio is an IFR String question (no numeric default): a requested ratio is only emitted as an ASCII runtime write, never patched into the ROM default.",
        "Core C6 State / Cool'n'Quiet / C1E are already visible on AM3+ ASUS; they stay untouched unless PowerSaving=Disabled is passed.",
    ];
}
