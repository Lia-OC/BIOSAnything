using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM5 memory-context fast boot control: Memory Context Restore (MCR), Power Down Enable (PDE) and
/// DDR Training Runtime Reduction (DTRR) — the AGESA knobs behind Zen 4/5 fast-boot training behaviour.
/// Default is UnlockOnly; Apply + Profile=Fast|Stock sets the trio together (MCR and PDE must match or
/// the saved training context is not reused).
/// </summary>
public sealed class Am5McFastBootRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Memory\s*Context\s*Restore|Power\s*Down\s*Enable|DDR\s*Training\s*Runtime\s*Reduction)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.am5-mcr-fast-boot";
    public override string Name => "AM5 Memory Context Restore / Power Down fast boot";
    public override string Description =>
        "Unlocks and sets the AM5 memory-context trio — Memory Context Restore, Power Down Enable and DDR Training Runtime Reduction. Profile=Fast enables all three (reuse saved training, short POST); Profile=Stock disables all three (full retrain every boot). Keep Memory Context Restore and Power Down Enable matched (both Enabled or both Disabled) or the saved training context is ignored.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knobs and exports runtime commands; Apply also rewrites the ROM defaults."),
        new("Profile", "Profile", "Fast", ["Fast", "Stock"],
            "Fast = Memory Context Restore / Power Down Enable / DDR Training Runtime Reduction Enabled; Stock = all Disabled (full training every boot)."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 Memory Context Restore / Power Down";
    protected override bool MatchHelpText => false;
    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        image.Setup is UefiSetupModel setup && TrainingGates.IsAm5TrainingPlatform(image, setup);
    protected override string PlatformRejectReason => "AM5-only recipe (requires an AMD AM5/DDR5 UEFI firmware image with a positive AMD AOD/CBS/PBS marker; AM4, Intel and AMD HEDT/EPYC boards are rejected).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string profile = RecipeSetupHelpers.GetParam(parameters, "Profile", "Fast");
        if (!profile.Equals("Stock", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasEnableOption(q)) return false;
            value = RecipeSetupHelpers.ResolveEnabledValue(q);
            return true;
        }
        if (!HasDisableOption(q)) return false;
        value = RecipeSetupHelpers.ResolveDisabledValue(q);
        return true;
    }
}

/// <summary>
/// Intel MRC fast-boot policy: MRC Fast Boot (ASUS) / Memory Fast Boot (MSI) reuses saved memory training
/// on warm boots. Training=Full picks the "retrain every boot" choice (Disabled, else Slow Training);
/// Reuse picks Enabled; NoTraining picks "No Training" when the option list offers it. Default UnlockOnly.
/// </summary>
public sealed class IntelMrcFastBootRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(MRC\s*Fast\s*Boot|Memory\s*Fast\s*Boot)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Z890 (LGA1851) renamed the SaSetup MRC knob from "MRC Fast Boot" (Z790 SaSetup+0x191) to plain "Fast Boot"
    // (SaSetup+0x1C1, forms DRAM Timing Control / Memory Configuration). The boot-speed "Fast Boot" is a different
    // question in the Setup varstore (Setup+0x2, Boot Configuration) and must NOT be picked up here.
    private static readonly Regex Z890FastBootPattern = new(@"^\s*Fast\s*Boot\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-mrc-fast-boot";
    public override string Name => "Intel MRC Fast Boot policy (retrain vs reuse)";
    public override string Description =>
        "Unlocks and sets Intel MRC Fast Boot / Memory Fast Boot (Z890 calls the same SaSetup+0x1C1 knob 'Fast Boot'). Training=Full selects the option that retrains every boot (Disabled, else Slow Training), Reuse selects Enabled (reuse saved training), NoTraining selects 'No Training' only when the firmware offers it. No Training can leave a system unbootable after a settings change.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the knob and exports runtime commands; Apply also rewrites the ROM default."),
        new("Training", "Training policy", "Full", ["Full", "Reuse", "NoTraining"],
            "Full = retrain every boot (Disabled, else Slow Training); Reuse = Enabled; NoTraining = the 'No Training' option when present."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel MRC Fast Boot";
    protected override bool MatchHelpText => false;
    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => "Intel-only recipe (loaded firmware is an AMD platform).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        (base.MatchesQuestion(q) || IsZ890FastBoot(q)) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    /// <summary>Z890's "Fast Boot" in the SaSetup varstore (SaSetup+0x1C1) — the renamed MRC Fast Boot switch.</summary>
    private static bool IsZ890FastBoot(SetupQuestion q) =>
        Z890FastBootPattern.IsMatch(q.Name)
        && q.VarRef != null
        && q.VarRef.VarStoreName.Equals("SaSetup", StringComparison.OrdinalIgnoreCase)
        && q.Name.Length <= 80 && !q.Name.Contains(" - ");

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string training = RecipeSetupHelpers.GetParam(parameters, "Training", "Full");

        if (training.Equals("Reuse", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasEnableOption(q)) return false;
            value = RecipeSetupHelpers.ResolveEnabledValue(q);
            return true;
        }
        if (training.Equals("NoTraining", StringComparison.OrdinalIgnoreCase))
        {
            var no = q.Options.FirstOrDefault(o => o.Text.Contains("No Training", StringComparison.OrdinalIgnoreCase));
            if (no == null) return false;
            value = no.Value;
            return true;
        }
        // Full: prefer Disabled, else Slow Training, never Auto.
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
        return false;
    }
}

/// <summary>
/// Intel "Memory Training Algorithms" menu (ASUS Z270-WS / Z370–Z490, MSI Z490/Z690): per-stage training
/// flags exposed as OneOf questions. Default UnlockOnly reveals the menu; Apply + Tune=Oc also sets the
/// community OC advice (SenseAmp Offset* Disabled, Read Timing Centering 1D Enabled, Round Trip Latency
/// Enabled, Turn Around Timing Training Disabled).
/// </summary>
public sealed class IntelMemTrainingAlgosRecipe : SetupToggleRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Early\s*Command\s*Training|Late\s*Command\s*Training|Senseamp\s*Offset\s*(Training|Retraining)|SenseAmp\s*Offset\s*(Training|Retraining)|Early\s*ReadMPR\s*Timing\s*Centering\s*2D|Read\s*MPR\s*(Timing\s*)?Training|Receive\s*Enable\s*(Training|Centering\s*1D)|Jedec\s*Write\s*Leveling|Early\s*(Write|Read)\s*(Timing|Time)\s*Centering\s*2D|Write\s*Timing\s*Centering\s*[12]D|Write\s*Voltage\s*Centering\s*[12]D|Read\s*Timing\s*Centering\s*[12]D|Read\s*Voltage\s*Centering\s*[12]D|Dim+m\s*ODT\s*Training|DIMM\s*RON\s*Training|Write\s*Drive\s*Strength.*|Write\s*Slew\s*Rate\s*Training|Read\s*ODT\s*Training|Read\s*Equalization\s*Training|Read\s*Amplifier\s*Training|Command\s*Voltage\s*Centering|Round\s*Trip\s*Latency|Turn\s*Around\s*Timing\s*Training|Rank\s*Margin\s*Tool|DIMM\s*SPD\s*Alias\s*Test|Retrain\s*Margin\s*Check|CMD\s*Slew\s*Rate\s*Training|CMD\s*Drive\s*Strength.*|Cmd\s*Normalization|LPDDR4\s*Write\s*DQ\s*DQS\s*Retraining|CKD\s*PLL\s*Mode|Force\s*CKD\s*Bypass|CUDIMM.*|Weak\s*Lock.*|Comp\s*Override.*|Tx\s*Eq.*|Rx\s*Eq.*|CTLE.*|DFE.*|RTL\s*(Init|Offset).*|IOL\s*(Init|Offset).*|TAT\s*Training.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "SPD Write Disable" (SMBus SPD write-protect, SPS/ME sideband knob) was in this alternation and matched
    // as the single hit on W790 (research/training-intel-hedt-server.md §5.1) — it is not a training algorithm.

    public override string Id => "uefi.intel-mem-training-algos";
    public override string Name => "Intel Memory Training Algorithms menu unlock";
    public override string Description =>
        "Unhides the per-stage Intel Memory Training Algorithms flags (ASUS Z270-WS/Z370/Z390/Z490, MSI Z490/Z690: Early/Late Command Training, SenseAmp Offset, MPR, Jedec Write Leveling, ODT/RON, DFE/Equalization, Round Trip Latency, Turn Around Timing, Rank Margin Tool ...). UnlockOnly (default) only reveals them; Apply + Tune=Oc also sets the community OC advice (SenseAmp Offset* Disabled, Read Timing Centering 1D Enabled, Round Trip Latency Enabled, Turn Around Timing Training Disabled).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the algorithm flags and exports runtime commands; Apply also rewrites the ROM defaults."),
        new("Tune", "Tuning", "Keep", ["Keep", "Oc"],
            "Keep leaves the flags at their current defaults; Oc applies SenseAmp Offset Training/Retraining=Disabled, Read Timing Centering 1D=Enabled, Round Trip Latency=Enabled, Turn Around Timing Training=Disabled advice."),
    ];
    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel Memory Training Algorithms";
    protected override bool MatchHelpText => false;
    protected override bool IsPlatformSupported(IFirmwareImage image) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, image.Setup as UefiSetupModel);
    protected override string PlatformRejectReason => "Intel-only recipe (loaded firmware is an AMD platform).";

    protected override bool MatchesQuestion(SetupQuestion q) =>
        base.MatchesQuestion(q) && q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox;

    protected override bool TryResolveTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, out long value)
    {
        value = 0;
        if (q.Options.Count == 0) return false;
        string tune = RecipeSetupHelpers.GetParam(parameters, "Tune", "Keep");
        if (tune.Equals("Oc", StringComparison.OrdinalIgnoreCase))
        {
            string n = q.Name;
            if (n.Contains("SenseAmp", StringComparison.OrdinalIgnoreCase) || n.Contains("Senseamp", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Turn Around", StringComparison.OrdinalIgnoreCase))
            {
                if (HasDisableOption(q)) { value = RecipeSetupHelpers.ResolveDisabledValue(q); return true; }
            }
            if (n.Contains("Read Timing Centering 1D", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Round Trip Latency", StringComparison.OrdinalIgnoreCase))
            {
                if (HasEnableOption(q)) { value = RecipeSetupHelpers.ResolveEnabledValue(q); return true; }
            }
        }
        if (q.OptimalDefault is not long cur) return false;
        value = cur; // keep current default; recipe only unlocks
        return true;
    }
}
