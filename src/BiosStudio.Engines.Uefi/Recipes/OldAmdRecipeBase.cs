using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared implementation for the older-platform AMD / X79 recipe wave (research/older-platforms-amd-x79.md §4
/// S1-S4: AM3+ 990FX/970, FM2+, AM1 and X79 AMI Aptio IV images).
/// <para>
/// Rules enforced here (from §4):
///  - gates are positive old-generation predicates (<see cref="OldAmdGates"/>) and platform = UefiAmiAptio only;
///  - targets are resolved by name + VarStore GUID and their byte offset is read from the model - never by QID;
///  - duplicate copies are collapsed by (store, offset) before planning;
///  - <c>Mode=UnlockOnly</c> (default) only flips the IFR suppresssions / access level and exports runtime commands;
///    <c>Mode=Apply</c> also rewrites the Optimal &amp; Failsafe defaults where the target value resolves;
///  - IFR <c>String</c> questions are never default-rewritten (no numeric default record); recipes emit an ASCII
///    runtime write instead and say so in the planned step.
/// </para>
/// </summary>
public abstract class OldAmdRecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ApplyModes = ["UnlockOnly", "Apply"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } = [FirmwareFamily.UefiAmiAptio];

    public virtual IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the Optimal & Failsafe defaults where a target value resolves."),
    ];

    /// <summary>Risk shown in Preview (S2 Danger; S3 Info; S4 Warning; S1 Warning).</summary>
    protected abstract SecuritySeverity PreviewRiskLevel { get; }

    /// <summary>Human noun used in "Found N {TargetLabel} (H hidden/locked; Mode=...)".</summary>
    protected abstract string TargetLabel { get; }

    /// <summary>Reject text when <see cref="Gate"/> is false.</summary>
    protected abstract string RejectReason { get; }

    /// <summary>Platform + target-signature gate; evaluated before any target resolution.</summary>
    protected abstract bool Gate(IFirmwareImage image, UefiSetupModel setup);

    /// <summary>Matched, deduped targets for this image (ordered). SubmenuRef targets are unlocked only.</summary>
    protected abstract List<SetupQuestion> SelectTargets(UefiSetupModel setup);

    /// <summary>Resolves one option target into planned steps, default rewrite and runtime command(s) for the current mode.</summary>
    protected abstract TargetPlan PlanTarget(IFirmwareImage image, UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters);

    /// <summary>Extra recipes-specific warnings shown in Preview and carried on the plan result.</summary>
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];

    /// <summary>Optional rejection after target selection (e.g. S1 when every targeted submenu is already visible).</summary>
    protected virtual string? PostTargetsReject(UefiSetupModel setup, List<SetupQuestion> targets) => null;

    /// <summary>Result of planning one target.</summary>
    protected sealed record TargetPlan(
        IReadOnlyList<string> Steps,
        long? DefaultToSet = null,
        long? NumericRuntimeValue = null,
        string? CustomRuntimeCommand = null,
        bool Unlock = true);

    protected static bool IsKeep(string? raw) => OldAmdHelpers.IsKeep(raw);

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) => OldAmdHelpers.ModeOf(parameters);

    protected static bool IsApply(IReadOnlyDictionary<string, string>? parameters) => OldAmdHelpers.IsApply(parameters);

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires an AMI Aptio UEFI image with an HII/IFR Setup model." };
        if (!Gate(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = RejectReason };

        var targets = SelectTargets(setup);
        if (targets.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = $"No {TargetLabel} found in Setup IFR." };
        if (PostTargetsReject(setup, targets) is { } postReject)
            return new ModRecipePreview { IsApplicable = false, Summary = postReject };

        bool apply = IsApply(parameters);
        string mode = ModeOf(parameters);
        int hidden = targets.Count(RecipeSetupHelpers.IsHiddenOrLocked);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = PreviewRiskLevel,
            Summary = $"Found {targets.Count} {TargetLabel} ({hidden} hidden/locked; Mode={mode}).",
        };

        foreach (var q in targets)
        {
            var tp = q.Kind == SetupQuestionKind.SubmenuRef
                ? new TargetPlan([$"Unhide submenu '{q.Name.Trim()}' (structural SuppressIf scope removal - menu visibility only, no value to set)."])
                : PlanTarget(image, setup, q, apply, parameters);
            foreach (string step in tp.Steps) preview.PlannedSteps.Add(step);
            if (!string.IsNullOrEmpty(tp.CustomRuntimeCommand)) preview.RuntimeCommands.Add(tp.CustomRuntimeCommand);
            else if (tp.NumericRuntimeValue.HasValue)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, tp.NumericRuntimeValue.Value, preview.RuntimeCommands);
        }

        preview.PlannedSteps.Add("Unlock semantics: active SuppressIf/GrayOutIf/DisableIf scopes are spliced open per matched question and SetupData Access/Use is upgraded to USER where a record exists, so a re-parse shows Vis=Normal, Access=User; QIDs are never used as keys.");

        foreach (string w in Warnings(parameters)) preview.Warnings.Add(w);
        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("AMD PSP/PSB (or Boot Guard) signature protection detected: a modified image may be rejected by the vendor capsule check (SPI programmer needed) - prefer the exported setup_var_cv runtime commands over reflashing.");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires an AMI Aptio UEFI image with an HII/IFR Setup model." };
        if (!Gate(image, setup))
            return new ModRecipeResult { Success = false, Error = RejectReason };

        var targets = SelectTargets(setup);
        if (targets.Count == 0)
            return new ModRecipeResult { Success = false, Error = $"No {TargetLabel} found in Setup IFR." };
        if (PostTargetsReject(setup, targets) is { } postReject)
            return new ModRecipeResult { Success = false, Error = postReject };

        bool apply = IsApply(parameters);
        string mode = ModeOf(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, defaults = 0, resolved = 0;

        foreach (var q in targets)
        {
            var tp = q.Kind == SetupQuestionKind.SubmenuRef
                ? new TargetPlan([])
                : PlanTarget(image, setup, q, apply, parameters);

            if (tp.Unlock && RecipeSetupHelpers.UnlockQuestion(setup, q))
                unlocked++;

            if (!string.IsNullOrEmpty(tp.CustomRuntimeCommand))
            {
                runtimeCmds.Add(tp.CustomRuntimeCommand);
                resolved++;
            }
            else if (tp.NumericRuntimeValue.HasValue)
            {
                RecipeSetupHelpers.AppendRuntimeCommand(setup, q, tp.NumericRuntimeValue.Value, runtimeCmds);
                resolved++;
            }

            if (apply && tp.DefaultToSet.HasValue)
            {
                if (setup.SetOptimalDefault(q, tp.DefaultToSet.Value, out _)) defaults++;
                if (setup.SetFailsafeDefault(q, tp.DefaultToSet.Value, out _)) defaults++;
            }
        }

        var plan = setup.BuildPatchPlan();
        bool ok = !plan.IsEmpty || runtimeCmds.Count > 0;
        var res = new ModRecipeResult
        {
            Success = ok,
            Error = ok
                ? null
                : "No editable Setup target changed and no runtime command was produced (targets already visible/at the requested default or not toggleable).",
            Summary = $"{Name}: {targets.Count} matched ({resolved} with a resolved value), {unlocked} unlock change(s), {defaults} default change(s), {plan.Operations.Count} plan op(s) (Mode={mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        foreach (string w in Warnings(parameters)) res.Warnings.Add(w);
        return res;
    }
}
