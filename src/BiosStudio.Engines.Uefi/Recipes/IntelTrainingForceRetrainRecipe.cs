using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Intel "force a full MRC memory retrain + self-test + retry policy" recipe
/// (research/memory-training-mods-deep-2026-12-27.md §4 C1).
/// <para>
/// Gate: Intel desktop — not AMD, not the X299/C621/W790 SocketMemoryConfig HEDT/Purley family, not an OEM laptop —
/// and at least one matched target. Deliberately <b>no DDR5/FSP requirement</b> (unlike
/// <c>uefi.intel-ddr5-training-policy</c>) so Z170–Z590 DDR4 boards with the native MRC qualify too: the knobs exist
/// across the whole MRC menu history, only the Z890 rename differs.
/// </para>
/// <para>
/// Target names (OneOf/CheckBox): <c>MRC Fast Boot</c> / MSI <c>Memory Fast Boot</c> / Z890 <c>Fast Boot</c> (SaSetup
/// varstore only — the Setup-varstore <c>Fast Boot</c> at Setup+0x2 is the Windows boot toggle and never matches),
/// <c>Retrain on Fast Fail</c>, <c>Memory Test</c>, <c>Memory Test on Warm Boot</c>, <c>MRC ULT Safe Config</c>,
/// <c>Safe Mode Support</c>, <c>Exit On Failure (MRC)</c>, <c>Force ColdReset</c>, <c>MRC Retraining on RTC Power
/// Loss</c>, <c>Memory Fast Boot When OC Fail</c>, <c>MCH Full Check</c>. <c>MRC Memory Scrubbing</c> is unlocked
/// only (never default-written, not counted as a value target).
/// </para>
/// <para>
/// Preset=FullRetrain: fast boot off (Disabled, else Slow Training), Retrain on Fast Fail / Memory Test / Memory Test
/// on Warm Boot / RTC Power Loss retrain on, Exit On Failure / MRC ULT Safe Config / Safe Mode Support / Force
/// ColdReset / Memory Fast Boot When OC Fail off, MCH Full Check on (Auto/Enabled/Disabled resolved by text).
/// Preset=Keep = unlock only. Mode=UnlockOnly default (unhide + setup_var_cv commands); Apply rewrites defaults.
/// Measured: 10 targets on z790hero.cap, 6 on out_z890_preset.cap. Risk: Warning (POST can take 10–60 s+).
/// </para>
/// </summary>
public sealed class IntelTrainingForceRetrainRecipe : TrainingRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^\s*(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot|Retrain\s*on\s*Fast\s*Fail|Memory\s*Test\s*on\s*Warm\s*Boot|Memory\s*Test" +
        @"|MRC\s*ULT\s*Safe\s*Config|Safe\s*Mode\s*Support|Exit\s*On\s*Failure\s*\(MRC\)|Force\s*ColdReset" +
        @"|MRC\s*Retraining\s*on\s*RTC\s*Power\s*Loss|Memory\s*Fast\s*Boot\s*When\s*OC\s*Fail|MCH\s*Full\s*Check)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Unlocked only: the OCMR <c>MRC Memory Scrubbing</c> copy is Suppressed on Z690–Z890 and has no retrain policy value.</summary>
    private static readonly Regex UnlockOnly = new(@"^\s*MRC\s*Memory\s*Scrubbing\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Z890 (LGA1851) renamed the SaSetup MRC knob to plain <c>Fast Boot</c> (SaSetup+0x1C1, forms "DRAM Timing Control" / "Memory Configuration").</summary>
    private static readonly Regex Z890FastBootPattern = new(@"^\s*Fast\s*Boot\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> EnableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Retrain on Fast Fail",
        "Memory Test",
        "Memory Test on Warm Boot",
        "MRC Retraining on RTC Power Loss",
        "MCH Full Check",
    };

    private static readonly HashSet<string> DisableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MRC ULT Safe Config",
        "Safe Mode Support",
        "Exit On Failure (MRC)",
        "Force ColdReset",
        "Memory Fast Boot When OC Fail",
    };

    public override string Id => "uefi.intel-training-force-retrain";
    public override string Name => "Intel full MRC retrain + self-test & retry policy";
    public override string Description =>
        "Forces a full Intel MRC memory retrain with self-test/retry policy: MRC Fast Boot / Memory Fast Boot / Z890 " +
        "SaSetup 'Fast Boot' Disabled (else Slow Training), Retrain on Fast Fail / Memory Test / Memory Test on Warm Boot / " +
        "MRC Retraining on RTC Power Loss Enabled, Exit On Failure (MRC) / MRC ULT Safe Config / Safe Mode Support / Force " +
        "ColdReset / Memory Fast Boot When OC Fail Disabled, MCH Full Check Enabled (resolved by option text); MRC Memory " +
        "Scrubbing is unlocked only. Intel desktop only — no DDR5 requirement (Z170–Z890); X299/W790/C621 HEDT and OEM " +
        "laptops are excluded. Preset=FullRetrain (default) or Keep (unlock only). Mode=UnlockOnly (default) exports " +
        "setup_var_cv commands; Apply also rewrites the ROM defaults. Full retrain can add 10–60 s+ to every POST.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults in the ROM."),
        new("Preset", "Preset", "FullRetrain", ["FullRetrain", "Keep"],
            "FullRetrain = force a full retrain with self-test and retry policy; Keep = unlock only, every default stays at the firmware value."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override Regex? UnlockOnlyPattern => UnlockOnly;
    protected override string TargetLabel => "Intel full-retrain";
    protected override string? AdvisoryWarning =>
        "Full MRC retrain every POST can take 10–60 s+ (more with large DIMMs); disable MRC Fast Boot to find a memory profile, then re-enable it for daily use.";

    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsIntelTrainingDesktop(image, setup);
    protected override string PlatformRejectReason => TrainingGates.IntelDesktopRejectReason;

    /// <summary>Z890's <c>Fast Boot</c> in the SaSetup varstore (SaSetup+0x1C1) — the renamed MRC Fast Boot switch; never the Setup-varstore OS toggle.</summary>
    protected override bool IsExtraTarget(SetupQuestion q) =>
        Z890FastBootPattern.IsMatch(q.Name)
        && q.VarRef != null
        && q.VarRef.VarStoreName.Equals("SaSetup", StringComparison.OrdinalIgnoreCase);

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        if (RecipeSetupHelpers.GetParam(parameters, "Preset", "FullRetrain").Equals("Keep", StringComparison.OrdinalIgnoreCase))
            return TryKeep(q, out value);

        string name = q.Name.Trim();
        if (name.Equals("MRC Fast Boot", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Memory Fast Boot", StringComparison.OrdinalIgnoreCase)
            || Z890FastBootPattern.IsMatch(name))
            return TryFullTraining(q, out value);
        if (EnableNames.Contains(name)) return TryEnabled(q, out value);
        if (DisableNames.Contains(name)) return TryDisabled(q, out value);
        return TryKeep(q, out value);
    }

    /// <summary>Full training: prefer the Disabled option (ASUS "Disabled", Intel "Disable"), else MSI's "Slow Training"; never "No Training".</summary>
    private static bool TryFullTraining(SetupQuestion q, out long value)
    {
        if (HasDisableOption(q))
        {
            value = RecipeSetupHelpers.ResolveDisabledValue(q);
            return true;
        }
        var slow = q.Options.FirstOrDefault(o => o.Text.Contains("Slow Training", StringComparison.OrdinalIgnoreCase));
        if (slow != null)
        {
            value = slow.Value;
            return true;
        }
        value = 0;
        return false;
    }
}
