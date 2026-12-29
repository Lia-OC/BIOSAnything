using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD CBS + PBS fan curve unlock (research\mined-local-uefi-unlocks.md §1 #1, §3 C1;
/// research\insyde-laptop-unlocks.md §1 ranked-3). Verified on the XMG/Clevo NH50Ax (InsydeH2O, AM4):
/// 11 CBS <c>Fan Control</c> items at AmdSetup+0x182..0x18C (Fan Table Control, Low/Medium/High/Critical
/// Temperature, Low/Medium/High Pwm, Temperature Hysteresis, Pwm Frequency, Fan Polarity) and 28 PBS
/// <c>IMC Fan Control</c> items at AMD_PBS_SETUP+0x3D..0x5A (IMC Fan Control, Thermal Solution,
/// AMD StartUp PWM Enable, StartUp PWM, Thermal Sensor Select, PWM Stepping/Ramping, CPU AC0-7, CPU CRT,
/// CPU AL0-7, Hysteresis, Fan Cntr Option 1/2, AMD Fan Policy) — 39 controls in total, of which
/// uefi.fan-control-unlock only sees the 'IMC Fan Control' title (1 option).
/// Name-based and anchored by exact prompt text; restricted to questions whose VarStore is the CBS
/// <c>AmdSetup</c> or PBS <c>AMD_PBS_SETUP</c> store. Temperatures are NEVER guessed: Mode=UnlockOnly
/// (default) or Apply with Preset=Keep only unhides; the Balanced/Silent/Max presets are explicit opt-ins
/// that also write the four CBS fan-table temperatures and three PWM steps and flip Fan Table Control to
/// Manual / AMD StartUp PWM Enable to Enabled.
/// </summary>
public sealed class AmdCbsFanCurveRecipe : IParameterizedModRecipe
{
    private static readonly Regex Pattern = new(
        @"^(Fan\s+Table\s+Control|IMC\s+Fan\s+Control|AMD\s+Fan\s+Policy|Thermal\s+Solution|Thermal\s+Sensor\s+Select|AMD\s+StartUp\s+PWM\s+Enable|StartUp\s+PWM|" +
        @"PWM\s+(Stepping|Ramping)|CPU\s+AC[0-7]|CPU\s+CRT|CPU\s+AL[0-7]|Hysteresis|Fan\s+Cntr\s+Option\s+[12]|" +
        @"(Low|Medium|High|Critical)\s+(Temperature|Pwm)|Temperature\s+Hysteresis|Pwm\s+Frequency|Fan\s+Polarity)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>CBS fan-table preset: Low/Medium/High/Critical temperature ( C) then Low/Medium/High PWM (%).</summary>
    private static readonly Dictionary<string, int[]> TablePresets = new(StringComparer.OrdinalIgnoreCase)
    {
        // research\mined-local-uefi-unlocks.md C1: Balanced = 45/55/70/95  C -> 25/45/70 %.
        ["Balanced"] = [45, 55, 70, 95, 25, 45, 70],
        // Quieter ladder: spins up later, lower minimum duty.
        ["Silent"] = [50, 62, 75, 95, 20, 35, 60],
        // Aggressive ladder: spins up early, high minimum duty.
        ["Max"] = [40, 48, 58, 75, 50, 75, 100],
    };

    private static readonly (string Name, int PresetIndex)[] TableFields =
    [
        ("Low Temperature", 0), ("Medium Temperature", 1), ("High Temperature", 2), ("Critical Temperature", 3),
        ("Low Pwm", 4), ("Medium Pwm", 5), ("High Pwm", 6),
    ];

    public string Id => "uefi.amd-cbs-fan-curve";
    public string Name => "AMD CBS/PBS fan curve unlock (Clevo NH50Ax 11 CBS + 28 PBS IMC fan controls)";
    public string Description =>
        "Unhides the AMD CBS 'Fan Control' fan table (AmdSetup+0x182..0x18C: Fan Table Control, Low/Medium/High/Critical Temperature, Low/Medium/High Pwm, Temperature Hysteresis, Pwm Frequency, Fan Polarity) " +
        "and the AMD PBS 'IMC Fan Control' curve (AMD_PBS_SETUP+0x3D..0x58: IMC Fan Control, Thermal Solution, AMD StartUp PWM Enable, StartUp PWM, Thermal Sensor Select, PWM Stepping/Ramping, CPU AC0-7 temp thresholds, " +
        "CPU CRT, CPU AL0-7 PWM steps, Hysteresis, Fan Cntr Option 1/2, AMD Fan Policy) — 39 controls on a Clevo NH50Ax (11 CBS + 28 PBS), 37 of them hidden/locked today. " +
        "Mode=UnlockOnly (default) only unhides and exports setup_var_cv commands at the current defaults. Mode=Apply only unhides when Preset=Keep; Preset=Balanced|Silent|Max is an explicit opt-in that also writes " +
        "the CBS fan table temperatures/PWMs and sets Fan Table Control=Manual, AMD StartUp PWM Enable=Enabled and IMC Fan Control=Enabled. Temperatures are never guessed.";
    public ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly (default) only unhides the CBS/PBS fan controls and exports runtime commands; Apply also sets defaults — only for Preset=Balanced|Silent|Max."),
        new("Preset", "Fan table preset", "Keep", ["Keep", "Balanced", "Silent", "Max"],
            "Keep (default) never touches a temperature or PWM. Balanced = 45/55/70/95  C -> 25/45/70 %; Silent = 50/62/75/95  C -> 20/35/60 %; Max = 40/48/58/75  C -> 50/75/100 %. Only used in Mode=Apply."),
    ];

    private static bool ApplyOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("Apply", StringComparison.OrdinalIgnoreCase);

    private static string PresetOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Preset", "Keep");

    private static bool IsCbsFanVarStore(SetupQuestion q)
    {
        string n = q.VarRef?.VarStoreName ?? "";
        return n.StartsWith("AmdSetup", StringComparison.OrdinalIgnoreCase)
            || n.Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase);
    }

    private static List<SetupQuestion> Matches(UefiSetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions.Where(q =>
            q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
            && q.VarRef != null && IsCbsFanVarStore(q)
            && !string.IsNullOrWhiteSpace(q.Name) && q.Name.Length <= 80 && Pattern.IsMatch(q.Name.Trim())));

    /// <summary>CBS Fan Control question in the exact 'AmdSetup' store (not the AM5 AmdSetupRPL / AmdSetupPHX copies).</summary>
    private static bool IsCbsFanStore(SetupQuestion q) =>
        (q.VarRef?.VarStoreName ?? "").Equals("AmdSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>PBS IMC Fan Control question in the 'AMD_PBS_SETUP' store.</summary>
    private static bool IsPbsFanStore(SetupQuestion q) =>
        (q.VarRef?.VarStoreName ?? "").Equals("AMD_PBS_SETUP", StringComparison.OrdinalIgnoreCase);

    // The reported family (Clevo NH50Ax / NH5xVR) carries BOTH halves: the CBS 'Fan Control' fan table in
    // AmdSetup and the PBS 'IMC Fan Control' curve in AMD_PBS_SETUP. Consumer AM5 boards (ASUS TUF B850M
    // AmdSetupRPL) expose only a partial copy and are refused so their Q-Fan / OCMR fan tables are not touched.
    private const string BothHalvesMissing =
        "This AMD image has no CBS 'Fan Control' fan table in the AmdSetup store AND PBS 'IMC Fan Control' items in AMD_PBS_SETUP — " +
        "uefi.amd-cbs-fan-curve targets the AMD laptop CBS+PBS fan curve (Clevo NH50Ax / NH5xVR); desktop boards use uefi.fan-control-unlock.";

    private static string Where(SetupQuestion q) => $"{q.VarRef?.VarStoreName}+0x{(q.VarRef?.ByteOffset ?? 0):X}";

    private static string Range(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.Numeric ? $"Numeric {q.MinValue ?? 0}..{q.MaxValue ?? 255}" : $"OneOf {string.Join("/", q.Options.Select(o => o.Text.Trim()))}";

    private sealed record Target(SetupQuestion Q, long? Value, bool Write, string Note);

    private static List<Target> ResolveTargets(UefiSetupModel setup, List<SetupQuestion> matches, bool apply, string preset, out List<string> notes)
    {
        notes = new List<string>();
        var list = new List<Target>();
        bool presetActive = apply && !preset.Equals("Keep", StringComparison.OrdinalIgnoreCase);
        if (apply && !presetActive)
            notes.Add("Preset=Keep: Apply only unhides — no temperature or PWM default is written (temperatures are never guessed).");
        if (!apply && !preset.Equals("Keep", StringComparison.OrdinalIgnoreCase))
            notes.Add($"Mode=UnlockOnly: Preset={preset} ignored — fan-table temperatures/PWMs are only written in Mode=Apply.");

        foreach (var q in matches)
        {
            string name = q.Name.Trim();
            if (presetActive && TablePresets.TryGetValue(preset, out int[]? table))
            {
                var field = TableFields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (field.Name != null)
                {
                    long v = table[field.PresetIndex];
                    long min = q.MinValue ?? 0, max = q.MaxValue ?? 255;
                    if (v < min || v > max)
                    {
                        notes.Add($"Preset {preset} value {v} for '{name}' is outside the IFR range {min}..{max} — skipped.");
                        list.Add(new Target(q, q.OptimalDefault, false, "range"));
                    }
                    else list.Add(new Target(q, v, true, $"preset {preset}"));
                    continue;
                }
                if (name.Equals("Fan Table Control", StringComparison.OrdinalIgnoreCase))
                {
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long manual, "Manual"))
                    { list.Add(new Target(q, manual, true, "preset manual")); continue; }
                    notes.Add($"'{name}' offers no 'Manual' option — left at its default.");
                    list.Add(new Target(q, q.OptimalDefault ?? q.Options.FirstOrDefault()?.Value, false, "no-manual"));
                    continue;
                }
                if (name.Equals("AMD StartUp PWM Enable", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("IMC Fan Control", StringComparison.OrdinalIgnoreCase))
                {
                    if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long en, "Enabled"))
                    { list.Add(new Target(q, en, true, $"preset {name}=Enabled")); continue; }
                    notes.Add($"'{name}' offers no 'Enabled' option — left at its default.");
                }
            }

            // UnlockOnly / Preset=Keep / other controls: keep the current default, export it as a runtime command.
            long? cur = q.Kind == SetupQuestionKind.Numeric
                ? q.OptimalDefault
                : q.OptimalDefault ?? q.Options.FirstOrDefault()?.Value;
            list.Add(new Target(q, cur, false, "keep"));
        }
        return list;
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "AMD-only recipe (AMD CBS 'Fan Control' / PBS 'IMC Fan Control' fan curve). Intel boards use uefi.fan-control-unlock.",
            };

        var matches = Matches(setup);
        if (matches.Count == 0 || !matches.Any(IsCbsFanStore) || !matches.Any(IsPbsFanStore))
            return new ModRecipePreview { IsApplicable = false, Summary = BothHalvesMissing };

        bool apply = ApplyOf(parameters);
        string preset = PresetOf(parameters);
        int cbs = matches.Count(IsCbsFanStore);
        int pbs = matches.Count(IsPbsFanStore);
        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);
        var targets = ResolveTargets(setup, matches, apply, preset, out var notes);

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} fan control option(s) ({hidden} hidden/locked): {string.Join(", ", matches.Select(m => m.Name.Trim()).Distinct())} "
                    + $"[CBS Fan Control (AmdSetup) {cbs}, PBS IMC Fan Control (AMD_PBS_SETUP) {pbs}] (Mode={(apply ? "Apply" : "UnlockOnly")}, Preset={preset}).",
        };

        foreach (var t in targets)
        {
            string qName = t.Q.Name.Trim();
            if (t.Write && t.Value.HasValue)
            {
                preview.PlannedSteps.Add($"Set '{qName}' ({Where(t.Q)}, {Range(t.Q)}) Optimal & Failsafe default -> {t.Value} ({RecipeSetupHelpers.DescribeOption(t.Q, t.Value.Value)}) and unlock visibility [{t.Note}].");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, t.Q, t.Value.Value, preview.RuntimeCommands);
            }
            else if (t.Value.HasValue)
            {
                preview.PlannedSteps.Add($"Unhide '{qName}' ({Where(t.Q)}, {Range(t.Q)}, default {t.Value}) (default unchanged; runtime command exported for {t.Value}/{RecipeSetupHelpers.DescribeOption(t.Q, t.Value.Value)}).");
                RecipeSetupHelpers.AppendRuntimeCommand(setup, t.Q, t.Value.Value, preview.RuntimeCommands);
            }
            else
            {
                preview.PlannedSteps.Add($"Unhide '{qName}' ({Where(t.Q)}, {Range(t.Q)}) — no IFR default record, value left for the user.");
            }
        }
        foreach (string n in notes) preview.Warnings.Add(n);
        preview.Warnings.Add("Fan defaults on this platform are 0 (Auto): flipping Fan Table Control to Manual without a full temperature/PWM table stalls the fan — only Preset=Balanced|Silent|Max writes the table.");
        preview.Warnings.Add("Fan curve changes are thermal-risk: validate with a stress test and watch CPU/VRM temperatures before keeping the image.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("PSB / Boot Guard brick risk detected: prefer the exported runtime commands or an SPI programmer.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!RecipeSetupHelpers.IsAmdPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = "AMD-only recipe (not an AMD platform)." };

        var matches = Matches(setup);
        if (matches.Count == 0 || !matches.Any(IsCbsFanStore) || !matches.Any(IsPbsFanStore))
            return new ModRecipeResult { Success = false, Error = BothHalvesMissing };

        bool apply = ApplyOf(parameters);
        string preset = PresetOf(parameters);
        var targets = ResolveTargets(setup, matches, apply, preset, out var notes);

        var runtimeCmds = new List<string>();
        int unlocked = 0, rewrites = 0;
        foreach (var t in targets)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, t.Q)) unlocked++;
            if (t.Value.HasValue)
                RecipeSetupHelpers.AppendRuntimeCommand(setup, t.Q, t.Value.Value, runtimeCmds);
            if (apply && t.Write && t.Value.HasValue)
            {
                bool o1 = setup.SetOptimalDefault(t.Q, t.Value.Value, out _);
                bool o2 = setup.SetFailsafeDefault(t.Q, t.Value.Value, out _);
                if (o1 || o2) rewrites++;
            }
        }

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No fan control option changed." : null,
            Summary = $"AMD CBS/PBS fan curve: {matches.Count} matched, {unlocked} unlocked, {rewrites} default(s) rewritten (Mode={(apply ? "Apply" : "UnlockOnly")}, Preset={preset}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        res.Warnings.AddRange(notes);
        res.Warnings.Add("Fan curve changes are thermal-risk: validate with a stress test before keeping the image.");
        return res;
    }
}
