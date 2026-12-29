using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD CBS SMU / package-power controls (research\mined-local-uefi-unlocks.md §1 #2, §3 C2;
/// research\insyde-laptop-unlocks.md ranked-4). On the XMG/Clevo NH50Ax (AmdSetup CBS, SMU Common Options
/// + XFR Enhancement forms) the controls are e.g. <c>cTDP Control</c> Q_00EB AmdSetup+0x169, <c>cTDP</c> Q_00EC +0x16A (u32),
/// <c>Package Power Limit Control</c> Q_00EF +0x174, <c>Package Power Limit</c> Q_00F0 +0x175 (u32),
/// <c>Precision Boost Overdrive</c> Q_00E2 +0x156, <c>PPT Limit</c> Q_00E3 +0x157 (0..65535),
/// <c>BoostFmaxEn</c> +0x215, <c>BoostFmax</c> +0x211 (u32), <c>Determinism Control</c> +0x21C,
/// <c>Determinism Slider</c> +0x168, <c>Fixed SOC Pstate</c> +0x180, <c>CPPC Preferred Cores</c> +0x22F,
/// <c>Max Voltage Offset</c> +0x244 — 13 controls, most Suppressed. Offsets differ per board (H13SSL has
/// <c>Package Power Limit Control</c> AmdSetup+0x3A4 / <c>Package Power Limit</c> +0x3A5, <c>TDP Control</c> +0x39F),
/// so matching is by question NAME in the AmdSetup* store and every offset shown in previews comes from the
/// parsed question's VarRef, never from a hard-coded table. uefi.power-thermal-unlock is N/A on the Clevo ROM and
/// uefi.amd-pbo-co-soc-unlock only sees the PBO scalar.
/// Mode=UnlockOnly (default) only unhides and exports setup_var_cv commands at the current defaults.
/// Mode=Apply only writes where the user supplied an explicit raw value (cTdp / Ppl / Ppt / BoostFmax):
/// the matching Numeric is set and its Control toggle flipped to Manual; nothing is guessed, and a Manual
/// control is never enabled while its numeric is still at the reset 0.
/// </summary>
public sealed class AmdCbsSmuPowerRecipe : IParameterizedModRecipe
{
    private static readonly Regex Pattern = new(
        @"^(cTDP\s+Control|cTDP|Package\s+Power\s+Limit\s+Control|Package\s+Power\s+Limit|BoostFmaxEn|BoostFmax|Precision\s+Boost\s+Overdrive|PPT\s+Limit|" +
        @"Determinism\s+Control|Determinism\s+Slider|Fixed\s+SOC\s+Pstate|Max\s+Voltage\s+Offset|CPPC\s+Preferred\s+Cores)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Anchor controls that must exist in the CBS AmdSetup store for this recipe to claim the image.</summary>
    private static readonly string[] Anchors =
        ["cTDP Control", "Package Power Limit Control", "PPT Limit", "Package Power Limit", "Precision Boost Overdrive"];

    /// <summary>Toggle that must be flipped to Manual when its numeric is written.</summary>
    private static readonly Dictionary<string, string> ControlOfNumeric = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cTDP"] = "cTDP Control",
        ["Package Power Limit"] = "Package Power Limit Control",
        ["PPT Limit"] = "Precision Boost Overdrive",
        ["BoostFmax"] = "BoostFmaxEn",
    };

    /// <summary>Parameter key (raw numeric value) -> numeric prompt.</summary>
    private static readonly (string Param, string Numeric)[] NumericParams =
    [
        ("cTdp", "cTDP"),
        ("Ppl", "Package Power Limit"),
        ("Ppt", "PPT Limit"),
        ("BoostFmax", "BoostFmax"),
    ];

    public string Id => "uefi.amd-cbs-smu-power";
    public string Name => "AMD CBS SMU / package power unlock (cTDP, Package Power Limit, PPT Limit, BoostFmax)";
    public string Description =>
        "Unhides the AMD CBS SMU power controls that live in the AmdSetup* store: cTDP Control, cTDP, Package Power Limit Control, Package Power Limit, " +
        "Precision Boost Overdrive, PPT Limit, BoostFmaxEn, BoostFmax, Determinism Control/Slider, Fixed SOC Pstate, Max Voltage Offset and CPPC Preferred Cores " +
        "(matched by question name — offsets come from each parsed question's VarRef; on the Clevo NH50Ax there are 13 controls and uefi.power-thermal-unlock is N/A there). " +
        "Mode=UnlockOnly (default) only unhides and exports setup_var_cv commands at the current defaults. Mode=Apply also writes ONLY the numerics the user names explicitly — cTdp=, Ppl=, Ppt=, BoostFmax= (raw field values, " +
        "checked against the IFR Min..Max) — and flips the matching Control toggle to Manual; values are never guessed and a Manual control is never enabled while its numeric is still 0. " +
        "Each numeric parameter defaults to 'Keep' (leave it at 'Keep' or empty to leave that value unchanged in Mode=Apply).";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly (default) only unhides the SMU power controls and exports runtime commands; Apply also writes the numerics named by cTdp/Ppl/Ppt/BoostFmax and their Control toggles."),
        new("cTdp", "cTDP value (raw)", "Keep", null,
            "Raw value for the 'cTDP' Numeric (resolved by name in the AmdSetup* store; offset read from the question's VarRef, e.g. Clevo NH50Ax +0x16A, u32). Decimal or 0x hex; refused when outside the IFR Min..Max. Leave at 'Keep' (default) or empty to leave this value unchanged. Only used in Mode=Apply."),
        new("Ppl", "Package Power Limit value (raw)", "Keep", null,
            "Raw value for the 'Package Power Limit' Numeric (resolved by name; e.g. Clevo NH50Ax AmdSetup+0x175 / H13SSL +0x3A5, u32). Decimal or 0x hex; refused when outside the IFR Min..Max. Leave at 'Keep' (default) or empty to leave this value unchanged. Only used in Mode=Apply."),
        new("Ppt", "PPT Limit value", "Keep", null,
            "Value for the 'PPT Limit' Numeric (resolved by name; e.g. Clevo NH50Ax AmdSetup+0x157, 0..65535); also flips Precision Boost Overdrive to Manual. Leave at 'Keep' (default) or empty to leave this value unchanged. Only used in Mode=Apply."),
        new("BoostFmax", "BoostFmax value (raw)", "Keep", null,
            "Raw value for the 'BoostFmax' Numeric (resolved by name; e.g. Clevo NH50Ax AmdSetup+0x211, u32); also flips BoostFmaxEn to Manual. Leave at 'Keep' (default) or empty to leave this value unchanged. Only used in Mode=Apply."),
    ];

    /// <summary>'Keep' sentinel (AM4/backlog convention) and empty both mean "leave this numeric untouched".</summary>
    private static bool IsKeep(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase);

    private static bool ApplyOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("Apply", StringComparison.OrdinalIgnoreCase);

    private static bool IsAmdSetupVarStore(SetupQuestion q) =>
        (q.VarRef?.VarStoreName ?? "").StartsWith("AmdSetup", StringComparison.OrdinalIgnoreCase);

    private static List<SetupQuestion> Matches(UefiSetupModel setup) =>
        RecipePlatformGates.DistinctControls(setup.AllQuestions.Where(q =>
            q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
            && q.VarRef != null && IsAmdSetupVarStore(q)
            && !string.IsNullOrWhiteSpace(q.Name) && q.Name.Length <= 80 && Pattern.IsMatch(q.Name.Trim())));

    private static string Where(SetupQuestion q) => $"{q.VarRef?.VarStoreName}+0x{(q.VarRef?.ByteOffset ?? 0):X}";

    private static string Range(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.Numeric
            ? $"Numeric {q.MinValue ?? 0}..{(q.MaxValue.HasValue ? q.MaxValue.Value.ToString(CultureInfo.InvariantCulture) : "max")}"
            : $"OneOf {string.Join("/", q.Options.Select(o => (o.Text ?? "").Trim()))}";

    private static bool TryParseRaw(string text, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private sealed record Target(SetupQuestion Q, long? Value, bool Write, string Note);

    private static List<Target> ResolveTargets(List<SetupQuestion> matches, IReadOnlyDictionary<string, string>? parameters, bool apply, out List<string> notes)
    {
        notes = new List<string>();
        // 1. Which numerics did the user name (Apply only), and are they in range?
        var numericWrites = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (apply)
        {
            foreach (var (param, numericName) in NumericParams)
            {
                string raw = RecipeSetupHelpers.GetParam(parameters, param, "Keep");
                if (IsKeep(raw)) continue;
                var q = matches.FirstOrDefault(m => m.Kind == SetupQuestionKind.Numeric && m.Name.Trim().Equals(numericName, StringComparison.OrdinalIgnoreCase));
                if (q == null)
                {
                    notes.Add($"Parameter {param}={raw}: no '{numericName}' Numeric in this image — ignored.");
                    continue;
                }
                if (!TryParseRaw(raw, out long v))
                {
                    notes.Add($"Parameter {param}={raw} is not a decimal or 0x-hex number — ignored.");
                    continue;
                }
                long min = q.MinValue ?? 0, max = q.MaxValue ?? long.MaxValue;
                if (v < min || v > max)
                {
                    notes.Add($"Parameter {param}={v} is outside the IFR range {min}..{max} of '{numericName}' ({Where(q)}) — refused.");
                    continue;
                }
                numericWrites[numericName] = v;
            }
            if (numericWrites.Count == 0)
                notes.Add("No numeric target supplied: Apply only unhides — no cTDP / Package Power Limit / PPT Limit / BoostFmax default is written (values are never guessed, and a Manual control is never enabled while its numeric is 0).");
        }
        else
        {
            // UnlockOnly never writes: a value the user passed must not be silently dropped.
            string ignored = string.Join(", ", NumericParams
                .Select(np => (np.Param, Value: RecipeSetupHelpers.GetParam(parameters, np.Param, "Keep")))
                .Where(x => !IsKeep(x.Value))
                .Select(x => $"{x.Param}={x.Value}"));
            if (ignored.Length > 0)
                notes.Add($"Mode=UnlockOnly: {ignored} ignored — no default is written; pass Mode=Apply to write the value together with its Control toggle.");
        }

        // 2. Resolve per question.
        var list = new List<Target>();
        foreach (var q in matches)
        {
            string name = q.Name.Trim();
            if (q.Kind == SetupQuestionKind.Numeric)
            {
                if (numericWrites.TryGetValue(name, out long v))
                    list.Add(new Target(q, v, true, "user value"));
                else
                    list.Add(new Target(q, q.OptimalDefault, false, "keep"));
                continue;
            }
            // Control toggle: flip to Manual only when its numeric is being written.
            string? numericForControl = ControlOfNumeric.FirstOrDefault(kv => kv.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Key;
            if (numericForControl != null && numericWrites.ContainsKey(numericForControl)
                && RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long manual, "Manual"))
            {
                list.Add(new Target(q, manual, true, $"Manual for {numericForControl}={numericWrites[numericForControl]}"));
                continue;
            }
            long? cur = q.OptimalDefault ?? q.Options.FirstOrDefault()?.Value;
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
                Summary = "AMD-only recipe (AMD CBS SMU power controls in the AmdSetup store). Intel power limits use uefi.power-thermal-unlock.",
            };

        var matches = Matches(setup);
        if (matches.Count == 0 || !matches.Any(m => Anchors.Contains(m.Name.Trim(), StringComparer.OrdinalIgnoreCase)))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No AMD CBS SMU power controls (CBS names: cTDP Control / Package Power Limit Control / PPT Limit / Precision Boost Overdrive) found in the AmdSetup* varstore(s) — the store(s) WERE scanned; AM5 CBS uses different names (PPT Control / PPT / Fast PPT Limit / Slow PPT Limit / TDC Control / EDC Control), so AM5 boards stay N/A (AM5 PBO limits: see uefi.am5-pbo-limits).",
            };

        bool apply = ApplyOf(parameters);
        int hidden = matches.Count(RecipeSetupHelpers.IsHiddenOrLocked);
        var targets = ResolveTargets(matches, parameters, apply, out var notes);
        int writes = targets.Count(t => t.Write && t.Value.HasValue);
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} AMD CBS SMU power control(s) ({hidden} hidden/locked): {string.Join(", ", matches.Select(m => m.Name.Trim()).Distinct())} "
                    + $"(Mode={(apply ? "Apply" : "UnlockOnly")}{(apply ? $", {writes} default(s) to write" : "")}).",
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
        preview.Warnings.Add("cTDP / Package Power Limit / PPT Limit / BoostFmax are raw SMU field values: the firmware's own unit applies (the IFR range only bounds the field) — cross-check the board's CBS help text or a known-good value before writing.");
        preview.Warnings.Add("Raising package power on a laptop is VRM/thermal risk: validate with a stress test and watch CPU/VRM temperatures before keeping the image.");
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
        if (matches.Count == 0 || !matches.Any(m => Anchors.Contains(m.Name.Trim(), StringComparer.OrdinalIgnoreCase)))
            return new ModRecipeResult { Success = false, Error = "No AMD CBS SMU power controls (CBS names: cTDP Control / Package Power Limit Control / PPT Limit / Precision Boost Overdrive) found in the AmdSetup* varstore(s) — the store(s) WERE scanned; AM5 CBS uses different names (PPT Control / PPT / Fast PPT Limit / Slow PPT Limit / TDC Control / EDC Control), so AM5 boards stay N/A (AM5 PBO limits: see uefi.am5-pbo-limits)." };

        bool apply = ApplyOf(parameters);
        var targets = ResolveTargets(matches, parameters, apply, out var notes);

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
            Error = plan.IsEmpty && runtimeCmds.Count == 0 ? "No SMU power control changed." : null,
            Summary = $"AMD CBS SMU power: {matches.Count} matched, {unlocked} unlocked, {rewrites} default(s) rewritten (Mode={(apply ? "Apply" : "UnlockOnly")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        res.Warnings.AddRange(notes);
        res.Warnings.Add("Power limit changes are VRM/thermal risk: validate with a stress test before keeping the image.");
        return res;
    }
}
