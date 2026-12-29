using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S4 <c>uefi.amd-fm2-igpu-uma</c> - FM2+/AM1 iGPU UMA frame buffer + GPU Boost / VDDNB / APU Frequency
/// (research/older-platforms-amd-x79.md §4 S4, §2.2, §2.3). The AMD analogue of the Intel DVMT recipe.
/// <para>
/// Targets: <c>UMA Frame Buffer Size</c> (OneOf in the ec87d643 Setup varstore: FM2+ Setup+0x4C on A88X-PRO,
/// Setup+0x4B on A78M-A, Setup+0x57 on A88XM-PLUS; AM1 Setup+0x54 on AM1I-A; 4 copies per board at one offset,
/// deduped by (store, offset) preferring the visible primary copy; options Auto=0/32M=1/64M=2/128M=4/256M=8/
/// 512M=16/1G=32/2G=64, AM1 has no Auto) and the MSI FM2+ spelling <c>Integrated Graphics Share Memory</c>
/// (Setup+0x53 on A88X-G41, identical option set); <c>Integrated Graphics</c> (Setup store: FM2+ Auto/Force,
/// AM1 Auto/Disabled/Force); and the hidden ASUS OCMR iGPU controls <c>GPU Boost</c> (OCMR+0x92: Auto/Turbo Mode/
/// Extreme Mode/Manual Mode), <c>GPU Engine Frequency</c> (OCMR+0x93 primary GPUOC Level 1-10 + OCMR+0x94 shadow
/// encoding), <c>VDDNB Voltage</c> (IFR String, OCMR+0xEF on FM2+, +0xC3 on AM1) and <c>APU Frequency</c>
/// (16-bit Numeric, OCMR+0x02, 90-300 MHz; unlock only).
/// </para>
/// <para>
/// Gate (<see cref="OldAmdGates.IsFm2Am1"/>): positive AMD identity (AGESA string / SR5690ASetup / AMD-only question
/// names) + UefiAmiAptio + ec87d643 "Setup" varstore carrying the UMA selector (or MSI's Share Memory spelling on an
/// AMD image) + no <c>NB HT Voltage</c> (AM3+ has HT, FM2+/AM1 do not) + no AMD CBS/PBS/AOD varstores, no Intel
/// Sandy/Ivy microcode and not AM5 (AM4/AM5 keep "UMA Frame buffer Size" in AmdSetup/AOD_SETUP, not in Setup).
/// Risk Warning (UMA size itself is Info; GPU Boost / GPU Engine Frequency / VDDNB are Warning-level OC knobs).
/// </para>
/// </summary>
public sealed class AmdFm2IgpuUmaRecipe : OldAmdRecipeBase
{
    public const string RecipeId = "uefi.amd-fm2-igpu-uma";

    public override string Id => RecipeId;
    public override string Name => "FM2+/AM1 iGPU UMA frame buffer + GPU Boost / VDDNB unlock";
    public override string Description =>
        "The missing FM2+/AM1 iGPU recipe: resolves and optionally sets UMA Frame Buffer Size (Setup varstore, FM2+ Setup+0x4C / AM1 Setup+0x54, plus the MSI 'Integrated Graphics Share Memory' spelling at Setup+0x53; 4+ duplicate copies collapse by (store, offset)) and Integrated Graphics (Auto/Force, AM1 adds Disabled), " +
        "and unhides the ASUS OCMR iGPU controls GPU Boost (Auto/Turbo/Extreme/Manual), GPU Engine Frequency (GPUOC Level 1-10; shadow copy unlock-only), VDDNB Voltage (IFR String offset-voltage text) and APU Frequency (16-bit 90-300 MHz Numeric, unlock only). " +
        "Options resolve by text (Auto/32M/.../2G); String fields (VDDNB Voltage) get an ASCII runtime write, never a default rewrite. " +
        "Gate: positive AMD identity (AGESA string, SR5690ASetup varstore or AMD-only question names) + ec87d643 Setup varstore with UMA/share-memory in Setup && no NB HT Voltage && no AMD CBS/PBS/AOD-era varstore && no Intel Sandy/Ivy microcode (AM4/AM5 keep UMA in AmdSetup/AOD_SETUP and are refused); Intel and AM3+ images are refused. Risk: Warning (UMA size is Info; GPU Boost/GPU clock/VDDNB are OC controls).";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the matched controls and exports setup_var_cv / RU.efi runtime commands; Apply also rewrites the OneOf defaults where a target value resolves."),
        new("Uma", "UMA Frame Buffer Size", "Keep", ["Keep", "Auto", "32M", "64M", "128M", "256M", "512M", "768M", "1G", "2G"],
            "UMA frame buffer size (option text resolved; Auto=0/32M=1/64M=2/128M=4/256M=8/512M=16/1G=32/2G=64). Keep leaves the current default; AM1 has no Auto option so 32M..2G only."),
        new("IntegratedGraphics", "Integrated Graphics", "Keep", ["Keep", "Auto", "Disabled", "Force"],
            "Integrated Graphics mode (FM2+: Auto=0/Force=2; AM1 also Disabled=1). Keep leaves the current default."),
        new("GpuBoost", "GPU Boost", "Keep", ["Keep", "Auto", "Turbo", "Extreme", "Manual"],
            "Hidden OCMR GPU Boost selector (Auto=0/Turbo Mode=1/Extreme Mode=2/Manual Mode=3), matched by option text. Keep leaves the current default."),
        new("GpuLevel", "GPU Engine Frequency (GPUOC Level)", "Keep", ["Keep", "Level1", "Level2", "Level3", "Level4", "Level5", "Level6", "Level7", "Level8", "Level9", "Level10"],
            "Hidden OCMR GPU Engine Frequency level (GPUOC Level 1-10 on the primary OCMR+0x93 copy; values are descending on ASUS, e.g. Level 1 = 35 ... Level 10 = 26). Keep leaves it alone."),
        new("Vddnb", "VDDNB Voltage (offset text)", "Keep", null,
            "Offset-voltage text for the hidden VDDNB Voltage IFR String field (e.g. +0.05 or -0.1). Keep leaves the field untouched; written as an ASCII runtime command (no numeric default exists)."),
    ];

    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;
    protected override string TargetLabel => "FM2+/AM1 iGPU UMA/GPU control(s)";
    protected override string RejectReason => OldAmdGates.Fm2Am1RejectReason;

    private static readonly string[] SetupTargets = ["UMA Frame Buffer Size", "Integrated Graphics Share Memory", "Integrated Graphics"];
    private static readonly string[] OcmrTargets = ["GPU Boost", "GPU Engine Frequency", "VDDNB Voltage", "APU Frequency"];

    protected override bool Gate(IFirmwareImage image, UefiSetupModel setup) =>
        OldAmdGates.IsFm2Am1(image, setup);

    protected override List<SetupQuestion> SelectTargets(UefiSetupModel setup) =>
        OldAmdHelpers.DistinctByStoreOffset(setup.AllQuestions.Where(q =>
            q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.Numeric or SetupQuestionKind.String or SetupQuestionKind.CheckBox
            && ((OldAmdHelpers.IsOldSetupStore(q) && SetupTargets.Any(n => OldAmdHelpers.NameIs(q, n)))
                || (OldAmdHelpers.IsOldOcmrStore(q) && OcmrTargets.Any(n => OldAmdHelpers.NameIs(q, n))))));

    protected override TargetPlan PlanTarget(IFirmwareImage image, UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        string name = q.Name.Trim();
        string spot = OldAmdHelpers.Spot(q);

        // ---- UMA frame buffer (ASUS "UMA Frame Buffer Size", MSI "Integrated Graphics Share Memory")
        if (name.Equals("UMA Frame Buffer Size", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Integrated Graphics Share Memory", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Uma", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Expose '{name}' ({spot}; {OldAmdHelpers.OfferList(q)}) - pass --param Uma=256M|1G|2G to set a size."]);
            if (!OldAmdHelpers.TryResolveOption(q, raw, out long v))
                return new TargetPlan([$"Unhide '{name}' ({spot}); no '{raw}' option on this board's selector (options: {OldAmdHelpers.OfferList(q)}) - value not written."]);
            string step = apply
                ? $"Set '{name}' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide '{name}' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        // ---- Integrated Graphics (FM2+: Auto/Force, AM1: Auto/Disabled/Force)
        if (name.Equals("Integrated Graphics", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "IntegratedGraphics", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Expose 'Integrated Graphics' ({spot}; {OldAmdHelpers.OfferList(q)}) - pass --param IntegratedGraphics=Force to force the iGPU on."]);
            if (!OldAmdHelpers.TryResolveOption(q, raw, out long v))
                return new TargetPlan([$"Unhide 'Integrated Graphics' ({spot}); no '{raw}' option on this selector (options: {OldAmdHelpers.OfferList(q)}) - value not written."]);
            string step = apply
                ? $"Set 'Integrated Graphics' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide 'Integrated Graphics' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        // ---- GPU Boost (Auto / Turbo Mode / Extreme Mode / Manual Mode)
        if (name.Equals("GPU Boost", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "GpuBoost", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Expose 'GPU Boost' ({spot}; {OldAmdHelpers.OfferList(q)}) - pass --param GpuBoost=Turbo|Extreme|Manual to set it."]);
            string label = raw switch
            {
                "Turbo" => "Turbo Mode",
                "Extreme" => "Extreme Mode",
                "Manual" => "Manual Mode",
                _ => raw,
            };
            if (!OldAmdHelpers.TryResolveOption(q, label, out long v))
                return new TargetPlan([$"Unhide 'GPU Boost' ({spot}); no '{label}' option on this selector (options: {OldAmdHelpers.OfferList(q)}) - value not written."]);
            string step = apply
                ? $"Set 'GPU Boost' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide 'GPU Boost' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        // ---- GPU Engine Frequency (GPUOC Level 1-10; two encodings at OCMR+0x93/+0x94, primary = lowest offset)
        if (name.Equals("GPU Engine Frequency", StringComparison.OrdinalIgnoreCase))
        {
            int primaryOff = setup.AllQuestions
                .Where(x => OldAmdHelpers.IsOldOcmrStore(x) && OldAmdHelpers.NameIs(x, "GPU Engine Frequency"))
                .Select(x => x.VarRef!.ByteOffset)
                .DefaultIfEmpty(q.VarRef?.ByteOffset ?? -1)
                .Min();
            if (q.VarRef != null && q.VarRef.ByteOffset != primaryOff)
                return new TargetPlan([$"Expose shadow 'GPU Engine Frequency' copy ({spot}; alternative GPUOC encoding, left unchanged - the primary copy at OCMR+0x{primaryOff:X} carries the value)."]);
            string raw = RecipeSetupHelpers.GetParam(parameters, "GpuLevel", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Expose 'GPU Engine Frequency' ({spot}; GPUOC Level 1-10) - pass --param GpuLevel=Level5 to set a level."]);
            string lvlText = raw.Trim();
            string lvlNum = lvlText.StartsWith("Level", StringComparison.OrdinalIgnoreCase) ? lvlText[5..].Trim() : lvlText;
            string label = $"GPUOC Level {lvlNum}";
            if (!OldAmdHelpers.TryResolveOption(q, label, out long v))
                return new TargetPlan([$"Unhide 'GPU Engine Frequency' ({spot}); no '{label}' option on this selector (options: {OldAmdHelpers.OfferList(q)}) - value not written."]);
            string step = apply
                ? $"Set 'GPU Engine Frequency' Optimal & Failsafe default -> {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) and unlock visibility ({spot})."
                : $"Unhide 'GPU Engine Frequency' and export runtime command for {v} ({RecipeSetupHelpers.DescribeOption(q, v)}) ({spot}); ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], apply ? v : null, v);
        }

        // ---- VDDNB Voltage (IFR String; offset voltage text e.g. +0.05)
        if (name.Equals("VDDNB Voltage", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Vddnb", "Keep");
            if (IsKeep(raw))
                return new TargetPlan([$"Expose 'VDDNB Voltage' [String] at {spot} (iGPU/NB rail offset voltage, e.g. +0.05; pass --param Vddnb=+0.05 to emit an ASCII write)."]);
            string value = raw.Trim();
            if (!OldAmdHelpers.IsPrintableAscii(value) || !IsOffsetVoltageText(value))
                return new TargetPlan([$"Unhide 'VDDNB Voltage' [String] at {spot}; Vddnb '{value}' is not a decimal offset voltage (e.g. +0.05, -0.1) - value not written."]);
            string cmd = OldAmdHelpers.AsciiRuntimeCommand(q, value);
            string step = apply
                ? $"Unhide 'VDDNB Voltage' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {OldAmdHelpers.AsciiHex(value)}); IFR String fields have no numeric default record, type it in BIOS Setup or use the exported runtime command."
                : $"Unhide 'VDDNB Voltage' [String] at {spot} -> String write \"{value}\" at {spot} (ASCII bytes {OldAmdHelpers.AsciiHex(value)}) via runtime command; ROM default left unchanged (Mode=UnlockOnly).";
            return new TargetPlan([step], null, null, cmd);
        }

        // ---- APU Frequency (16-bit Numeric OCMR+0x02, 90-300 MHz APU BCLK; unlock only)
        if (name.Equals("APU Frequency", StringComparison.OrdinalIgnoreCase))
            return new TargetPlan([$"Expose 'APU Frequency' (Numeric at {spot}, {q.MinValue?.ToString() ?? "?"}..{q.MaxValue?.ToString() ?? "?"} MHz APU BCLK) - unlock only, default left unchanged (BCLK is not set by this recipe)."]);

        return new TargetPlan([$"Unhide '{name}' at {spot}."]);
    }

    private static bool IsOffsetVoltageText(string value)
    {
        // Optional sign, decimal digits, at most one dot (e.g. +0.05, -0.1, 1.25).
        if (value.Length is 0 or > 8) return false;
        int i = 0;
        if (value[0] is '+' or '-') i = 1;
        if (i >= value.Length) return false;
        bool dot = false, digit = false;
        for (; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsAsciiDigit(c)) { digit = true; continue; }
            if (c == '.' && !dot) { dot = true; continue; }
            return false;
        }
        return digit;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) =>
    [
        "UMA Frame Buffer Size reserves system RAM for the iGPU (Auto/32M..2G); 1G/2G need enough installed RAM (AMD KB PA-280). Changing the UMA size itself is Info-level; the recipe also exposes GPU Boost / GPU Engine Frequency / VDDNB Voltage / APU Frequency, which are Warning-level overclock controls left at their defaults unless a parameter asks.",
        "GPU Boost on Kaveri couples to VDDNB automatically (about 1.225/1.25/1.3375/1.3875 V); VDDNB Voltage is an IFR String field (offset text, no numeric default) - use the ASCII runtime command or type it in BIOS Setup.",
        "Dedupe: UMA Frame Buffer Size exists 4x on A88X-PRO/A78M-A/AM1I-A at one (Setup, offset) and MSI's 'Integrated Graphics Share Memory' 10x at Setup+0x53; copies collapse by (store, offset) preferring the visible primary copy. AM1I-A's primary copy has no 'Auto' option, and the AM1 VDDNB Voltage offset differs from FM2+ (OCMR+0xC3 vs +0xEF) - offsets are always read from the model.",
        "GPU Engine Frequency has two encodings (OCMR+0x93 primary, OCMR+0x94 shadow); only the primary (lowest offset) copy gets the value, the shadow copy is exposed but left unchanged.",
    ];
}
