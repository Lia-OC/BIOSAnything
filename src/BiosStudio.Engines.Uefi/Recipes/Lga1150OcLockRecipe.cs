using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1150 (Haswell / Devil's Canyon / Broadwell-C) overclocking + power-limit locks: <c>Overclocking lock</c>,
/// <c>Package power limit lock</c> and <c>Platform power limit lock</c> in the main Setup varstore
/// (research/older-platforms-lga1150.md §4 #12, §3.3). Haswell has no CEP / Undervolt Protection, so this is the
/// real content of the old <c>undervolt-protection-unlock</c> hit on this platform:
/// Z97-A <c>Setup+0x34 / +0x3A / +0x77</c>, Z87-A/H81M-E <c>+0x32 / +0x38 / +0x75</c>, B85M-G <c>+0x26 / +0x2C / +0x69</c>
/// (offsets are read from each question's <c>varRef</c>, never hard-coded).
/// <para>
/// All three are plain Disabled/Enabled OneOfs in the <c>Setup</c> varstore (EC87D643-…), which is the varstore the
/// AMI StdDefaults record mirrors — so unlike the Ai Tweaker knobs these defaults CAN be rewritten safely in
/// Mode=Apply. Value 0 = Disabled = unlocked (XTU / ThrottleStop / undervolting / power-limit changes accepted).
/// </para>
/// </summary>
public sealed class Lga1150OcLockRecipe : Lga1150RecipeBase
{
    private static readonly string[] LockNames =
    [
        "Overclocking lock",
        "Package power limit lock",
        "Platform power limit lock",
    ];

    public override string Id => "uefi.lga1150-oc-lock";
    public override string Name => "LGA1150 OC lock + package/platform power-limit locks (Haswell/Broadwell)";
    public override string Description =>
        "Clears the three Haswell/Broadwell-C overclocking locks in the main Setup varstore (EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9): " +
        "'Overclocking lock' (MSR 0x194 OC_LOCK — blocks XTU/ThrottleStop ratio, voltage and power-limit writes), " +
        "'Package power limit lock' (MSR 0x610 PL1/PL2 write lock) and 'Platform power limit lock' (MSR 0x618 PL3/PL4 lock). " +
        "Z97-A +0x34/+0x3A/+0x77, Z87-A/H81M-E +0x32/+0x38/+0x75, B85M-G +0x26/+0x2C/+0x69 (offsets resolved from varRef). " +
        "Haswell has no CEP / Undervolt Protection, so this replaces the UV half of uefi.undervolt-protection-unlock on this " +
        "platform. Values are resolved by option text (Disabled = 0 = unlocked). Mode=UnlockOnly (default) unhides + exports " +
        "runtime commands; Mode=Apply also writes Disabled into the Optimal & Failsafe defaults (Setup varstore is StdDefaults-safe).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the lock and exports the runtime setup_var_cv write; Apply also rewrites the Optimal & Failsafe defaults to Disabled (the Setup varstore is StdDefaults-safe on LGA1150)."),
    ];

    protected override string TargetLabel => "LGA1150 OC-lock";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        Lga1150Gates.IsLga1150Platform(image, setup)
        && MatchLocks(setup).Any();

    protected override string PlatformRejectReason =>
        Lga1150Gates.GateRejectReason + " Requires the 'Overclocking lock' OneOf in the main Setup varstore.";

    private static IEnumerable<SetupQuestion> MatchLocks(UefiSetupModel setup) =>
        setup.AllQuestions.Where(q =>
            q.Kind == SetupQuestionKind.OneOf
            && q.Options.Count > 0
            && Lga1150Gates.IsInVarStore(q, "Setup", UefiGuids.AmiSetupVarGuid)
            && LockNames.Any(n => q.Name.Trim().Equals(n, StringComparison.OrdinalIgnoreCase))
            && q.Options.Any(o => RecipeSetupHelpers.IsDisabledLabel(o.Text))
            && q.Options.Any(o => RecipeSetupHelpers.IsEnabledLabel(o.Text)));

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        MatchLocks(setup);

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1150Target target, out string? note)
    {
        note = null;
        var opt = q.Options.FirstOrDefault(o => RecipeSetupHelpers.IsDisabledLabel(o.Text));
        if (opt == null)
        {
            note = "no Disabled option on this selector";
            target = new Lga1150Target(q.OptimalDefault ?? 0, false);
            return true;
        }
        target = new Lga1150Target(opt.Value, true);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters) =>
        $"Found {resolved} LGA1150 OC-lock option(s): " +
        string.Join(", ", matches.Select(q => $"{q.Name.Trim()} ({q.VarRef?.VarStoreName}+0x{q.VarRef?.ByteOffset:X})")) +
        $" — set Disabled = 0 (unlocked) (Mode={mode}).";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "0 = Disabled = unlocked: the BIOS lock bits stay set to their ROM default, which already reads Disabled (0) on every " +
                     "LGA1150 ROM checked — the recipe's job is to make them reachable and to export the explicit setup_var_cv write.";
        yield return "Haswell/Broadwell have no CEP / Undervolt Protection, so uefi.undervolt-protection-unlock's UV half matches nothing " +
                     "on this platform; these three locks are the genuine OC blockers (XTU / ThrottleStop ratio, voltage and PL1/PL2/PL3/PL4 writes).";
        yield return "Clearing Overclocking lock alone does not enable K-series ratio changes on locked (non-K) CPUs — a non-K part still needs " +
                     "the microcode/strap route (uefi.lga1150-bclk-strap).";
    }
}
