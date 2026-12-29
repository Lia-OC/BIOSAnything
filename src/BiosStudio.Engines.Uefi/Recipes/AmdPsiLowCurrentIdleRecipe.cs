using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 Power Supply Idle Control -> Low Current Idle / Typical Current Idle (research/recipe-specs-am4.md sec. 3.6).
/// <para>
/// Hidden on every board tested and matched by no other recipe. Options are resolved by LABEL, never by index:
/// the order differs between MSI ('Auto*' first: Auto=0xF*, Low Current Idle=0x1, Typical Current Idle=0x0) and
/// GB ('Typical Current Idle' first: Typical=0x0, Low Current=0x1, Auto=0xF*); the CBS copy is AmdSetup+0x25
/// (X470-F also +0x27 / +0xFC), the vendor copies are Setup+0x3C0/+0x4F8/+0x47F (MSI) and Setup+0x14A (GB).
/// Keyed by name only - the CBS question id drifts (0x0012/0x0013/0x0014).
/// </para>
/// <para>
/// Apply verified mechanically on MSI B450 TOMAHAWK: <c>setup set-default 0x29B9 optimal 0 -> Verification=PASS</c>
/// (Typical Current Idle=0x0*). Default Mode=UnlockOnly.
/// </para>
/// </summary>
public sealed class AmdPsiLowCurrentIdleRecipe : Am4RecipeBase
{
    private static readonly Regex Pattern = new(
        @"^Power Supply Idle Control$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-psi-low-current-idle";
    public override string Name => "AM4 Power Supply Idle Control -> Low Current Idle / Typical Current Idle";
    public override string Description =>
        "Unlocks the hidden AM4 CBS 'Power Supply Idle Control' option (MSI B450 TOMAHAWK Setup+0x3C0/+0x4F8/+0x47F + AmdSetup+0x25, " +
        "GB B550 AORUS PRO Setup+0x14A + AmdSetup+0x25, ASUS/ASRock AmdSetup+0x25 CBS copies) and optionally sets it by option " +
        "label: Value=LowCurrentIdle (default; AMD's low idle-power state, Low Current Idle=0x1) | TypicalCurrentIdle (the known " +
        "fix for idle crashes with old/group-regulated PSUs, Typical Current Idle=0x0) | Auto (0xF). Values are resolved by " +
        "TEXT (option order differs between MSI and GB). Default Mode=UnlockOnly; Apply rewrites the Optimal & Failsafe default " +
        "(set-default verified on MSI 0x29B9 -> Verification=PASS).";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the option and exports the runtime command; Apply also rewrites the Optimal & Failsafe defaults."),
        new("Value", "Idle state", "LowCurrentIdle", ["LowCurrentIdle", "TypicalCurrentIdle", "Auto"],
            "LowCurrentIdle (default) = Low Current Idle (0x1); TypicalCurrentIdle = Typical Current Idle (0x0, idle-crash fix); Auto = firmware default (0xF)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 Power Supply Idle Control";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Value={RecipeSetupHelpers.GetParam(p, "Value", "LowCurrentIdle")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;

        string want = RecipeSetupHelpers.GetParam(parameters, "Value", "LowCurrentIdle");
        string[] labels = want.ToLowerInvariant() switch
        {
            "lowcurrentidle" or "low current idle" or "lowcurrent" or "low current" => ["Low Current Idle", "Low Current"],
            "typicalcurrentidle" or "typical current idle" or "typical" => ["Typical Current Idle", "Typical Current", "Typical"],
            "auto" => ["Auto"],
            _ => [],
        };
        if (labels.Length == 0)
        {
            note = $"Value '{want}' must be LowCurrentIdle, TypicalCurrentIdle or Auto";
            return false;
        }
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
        {
            target = new Am4Target(v, true);
            return true;
        }
        note = $"no '{labels[0]}' option on this selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Low Current Idle is AMD's low idle-power state (what Auto selects); Typical Current Idle is the usual fix for idle crashes/reboots with old or group-regulated PSUs and a common OC-stability choice. Not a voltage change.";
        yield return "Keyed by name only: the CBS question id/offset drift per board (AmdSetup+0x25, X470-F +0x27/+0xFC, MSI Setup+0x3C0/+0x4F8/+0x47F, GB Setup+0x14A) - every copy is written so they stay consistent.";
        yield return "The ASUS/ASRock Setup-model copies only appear once the AMD CBS HII is visible in the merged model; Apply path verified mechanically on MSI B450 TOMAHAWK (set-default 0x29B9 optimal 0 -> Verification=PASS), no board was flashed.";
    }
}
