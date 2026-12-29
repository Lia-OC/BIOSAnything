using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD "full ABL retrain every boot" recipe (research/memory-training-mods-deep-2026-12-27.md §4 C2).
/// <para>
/// Gate: <see cref="RecipeSetupHelpers.IsAmdPlatform"/> — covers AM4, AM5, sTR5/sWRX8 HEDT and EPYC: the names are
/// shared across the AOD / CBS / AmdSetup / OCMR stores after the AMD HII merge, so one recipe reaches every copy.
/// </para>
/// <para>
/// Targets (OneOf/CheckBox/Numeric): <c>Memory Context Restore</c> (4 copies on TUF B850M / MSI X670E),
/// <c>Power Down Enable</c> (9 copies; MCR and PDE must both be Disabled or the saved training context is not
/// reused), <c>DDR Training Runtime Reduction</c>, AM4/MSI <c>Memory Fast Boot</c>,
/// <c>Memory Context Restore Valid Days</c> (Numeric → 1, clamped to the IFR minimum),
/// <c>Mem Over Clock Fail Count</c> (Numeric 0..10 → 0), <c>Memory Failure Retry</c> / <c>Memory Failure Retry Count</c>
/// and <c>Full Memory Training Prompt Message</c> (+ its <c>Times(Seconds)</c> numeric). Values: MCR / PDE / DTRR /
/// Memory Fast Boot Disabled; Valid Days = 1; Fail Count = 0; Memory Failure Retry + Full Prompt Message Enabled;
/// retry-count / prompt-times numerics kept at the firmware default. EFI_IFR_STRING twins (e.g. the
/// <c>Mem Over Clock Fail Count</c> string) and SubmenuRefs are skipped by kind, and <c>OC Retry Count</c> is
/// deliberately left untouched (retry counts are not a retrain switch).
/// </para>
/// <para>Mode=UnlockOnly default. Measured value targets: 16 TUF B850M 1816, 20 MSI X670E, 4 C8DH, 1 NH50Ax. Risk: Warning.</para>
/// </summary>
public sealed class AmdTrainingForceRetrainRecipe : TrainingRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(Memory\s*Context\s*Restore(\s*Valid\s*Days)?|Power\s*Down\s*Enable|DDR\s*Training\s*Runtime\s*Reduction" +
        @"|Memory\s*Fast\s*Boot|Mem\s*Over\s*Clock\s*Fail\s*Count|Memory\s*Failure\s*Retry(\s*Count)?" +
        @"|Full\s*Memory\s*Training\s*Prompt\s*Message(\s*Times\s*\(Seconds\))?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DisableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Memory Context Restore",
        "Power Down Enable",
        "DDR Training Runtime Reduction",
        "Memory Fast Boot",
    };

    private static readonly HashSet<string> EnableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Memory Failure Retry",
        "Full Memory Training Prompt Message",
    };

    public override string Id => "uefi.amd-training-force-retrain";
    public override string Name => "AMD full ABL retrain policy (MCR / PDE / DTRR off, fail count 0)";
    public override string Description =>
        "Forces a full AMD ABL memory retrain every boot on AM4/AM5/HEDT/EPYC: Memory Context Restore and Power Down " +
        "Enable Disabled (every varstore copy — they must match or the saved training context is reused), DDR Training " +
        "Runtime Reduction and Memory Fast Boot Disabled, Memory Context Restore Valid Days set to 1, Mem Over Clock " +
        "Fail Count reset to 0, Memory Failure Retry / Full Memory Training Prompt Message Enabled; retry-count and " +
        "prompt-times numerics kept. OC Retry Count, String twins and SubmenuRefs are skipped. Mode=UnlockOnly (default) " +
        "only unhides and exports setup_var_cv commands; Apply also rewrites the ROM defaults. Boot time can grow by 10 s " +
        "to minutes.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AMD full-retrain";
    protected override string? AdvisoryWarning =>
        "MCR and Power Down Enable must both be Disabled for a full retrain; MCR Enabled reuses the saved APOB context and skips training.";

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsAmdTrainingPlatform(image, setup);
    protected override string PlatformRejectReason => TrainingGates.AmdRejectReason;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        string name = q.Name.Trim();

        if (name.StartsWith("Memory Context Restore Valid Days", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind != SetupQuestionKind.Numeric) return false;
            value = ClampNumeric(q, 1);
            return true;
        }
        if (name.Equals("Mem Over Clock Fail Count", StringComparison.OrdinalIgnoreCase))
        {
            if (q.Kind != SetupQuestionKind.Numeric) return false;
            value = ClampNumeric(q, 0);
            return true;
        }
        // Retry-count / prompt-times numerics and anything not listed: expose and keep the firmware default.
        if (q.Kind == SetupQuestionKind.Numeric)
            return TryKeep(q, out value);

        if (q.Options.Count == 0) return false;
        if (DisableNames.Contains(name)) return TryDisabled(q, out value);
        if (EnableNames.Contains(name)) return TryEnabled(q, out value);
        return TryKeep(q, out value);
    }
}
