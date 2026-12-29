using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series) CPU power limits + Turbo enable:
/// <c>Long Duration Power Limit</c> / <c>Short Duration Power Limit</c> / <c>Long Duration Maintained</c> and
/// <c>Turbo Mode</c> (research/older-platforms-lga1155-x58-lga775.md §1.4, §4 S6).
/// <para>
/// ASUS Z77-V DELUXE stores the visible limits as String text fields in <c>CPU PPM Configuration</c>
/// (Long Duration Power Limit @Setup+0x6F5, Long Duration Maintained @Setup+0x71D, Short Duration Power Limit
/// @Setup+0x745 — lowercase names in the Main form) next to hidden numeric twins (Setup+0x8F6 8-bit, +0x8F8 16-bit,
/// Setup+0x8F7 8-bit), and two <c>Turbo Mode</c> OneOfs (Setup+0x4A, +0x8EA). Z68/P67 use +0x4BA/+0x4E2/+0x50A with numeric
/// twins +0x6A0/+0x6A2/+0x6A1; ASRock has numeric w16 limits at Setup+0x299/+0x29B and a 'Long Duration Maintained'
/// OneOf +0x29D plus 'Intel Turbo Boost Technology' +0x28C; MSI Z77A-GD65 names them 'Long Duration Power Limit(W)'
/// +0x453, 'Short Duration Power Limit(W)' +0x455, 'Long Duration Maintained(s)' +0x457 and 'Intel Turbo Boost' +0x443.
/// </para>
/// <para>
/// Offsets always come from <c>varRef</c>; values resolve by option TEXT. The String fields are unlock-only; the numeric
/// twins carry the value (--param Pl1=N / Pl2=N / Tau=N, clamped to the IFR range). Mode=UnlockOnly by default (the Setup
/// varstore is StdDefaults-safe, so Mode=Apply may rewrite its defaults). Warning class: Info.
/// </para>
/// </summary>
public sealed class Lga1155PowerLimitsRecipe : Lga1155RecipeBase
{
    private static readonly Regex PlPattern = new(@"^(Long|Short) Duration Power Limit(\s*\(W\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TauPattern = new(@"^Long Duration Maintained(\s*\(s\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> TurboNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Turbo Mode", "Intel Turbo Boost Technology", "Intel Turbo Boost",
    };

    public override string Id => "uefi.lga1155-power-limits";
    public override string Name => "LGA1155 CPU power limits: PL1 / PL2, tau and Turbo Mode";
    public override string Description =>
        "Unlocks and tunes the LGA1155 CPU power limits and Turbo enable (Z68/P67/Z77/H61, AMI Aptio IV): 'Long Duration Power Limit' " +
        "(PL1) and 'Short Duration Power Limit' (PL2) — ASUS String fields at Setup+0x6F5/+0x745 (Z77-V DELUXE) with hidden numeric twins " +
        "at Setup+0x8F6/+0x8F7, Z68/P67 Strings +0x4BA/+0x50A with twins +0x6A0/+0x6A1, ASRock numeric w16 +0x299/+0x29B, MSI " +
        "'Long Duration Power Limit(W)' +0x453 / 'Short Duration Power Limit(W)' +0x455 — 'Long Duration Maintained' (tau: String +0x71D " +
        "/ numeric +0x8F8 w16; ASRock OneOf +0x29D; MSI +0x457) and 'Turbo Mode' (Setup+0x4A, +0x8EA; ASRock 'Intel Turbo Boost " +
        "Technology' +0x28C; MSI 'Intel Turbo Boost' +0x443). Offsets are read from varRef and values resolve by option TEXT. " +
        "String fields are unlock-only; numeric limits accept --param Pl1=N / Pl2=N / Tau=N (clamped to the IFR range). Mode=UnlockOnly " +
        "(default) exports setup_var_cv/amisetupwriter commands; Mode=Apply rewrites the Setup-varstore numeric/OneOf defaults.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the power-limit controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults of the numeric/OneOf controls in the Setup varstore."),
        new("Pl1", "Long Duration Power Limit (W)", "Keep", null,
            "Long-duration package power limit in watts (PL1), written to each numeric 'Long Duration Power Limit' twin (clamped to the IFR range); the ASUS String twin is unlock-only. Keep leaves the current value."),
        new("Pl2", "Short Duration Power Limit (W)", "Keep", null,
            "Short-duration package power limit in watts (PL2), written to each numeric 'Short Duration Power Limit' twin (clamped). Keep leaves the current value."),
        new("Tau", "Long Duration Maintained (s)", "Keep", null,
            "Long-duration maintained window in seconds: numeric tau twin (clamped) or the 'Ns' label of ASRock's OneOf; Keep leaves the current value."),
        new("Turbo", "Turbo Mode", "Enabled", ["Leave", "Enabled", "Disabled"],
            "Sets 'Turbo Mode' / 'Intel Turbo Boost' by option text (Enabled by default — required for any turbo ratio above base); Leave keeps the ROM default."),
    ];

    protected override string TargetLabel => "LGA1155 power limit";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    private static bool IsTurbo(SetupQuestion q)
    {
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;
        string n = Lga1155Gates.CleanName(q.Name);
        return TurboNames.Contains(n)
            && q.Options.Any(o => RecipeSetupHelpers.IsEnabledLabel(Lga1155Gates.NormalizeLabel(o.Text)))
            && q.Options.Any(o => RecipeSetupHelpers.IsDisabledLabel(Lga1155Gates.NormalizeLabel(o.Text)));
    }

    private static bool IsTarget(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.String or SetupQuestionKind.Numeric or SetupQuestionKind.OneOf)) return false;
        if (q.Options.Count == 0 && q.Kind == SetupQuestionKind.OneOf) return false;
        string n = Lga1155Gates.CleanName(q.Name);
        if (PlPattern.IsMatch(n)) return true;
        if (TauPattern.IsMatch(n)) return true;
        return IsTurbo(q);
    }

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        return setup.AllQuestions.Any(q => PlPattern.IsMatch(Lga1155Gates.CleanName(q.Name)));
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires a 'Long/Short Duration Power Limit' control in the Setup IFR.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(IsTarget);

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        string n = Lga1155Gates.CleanName(q.Name);
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);

        var pm = PlPattern.Match(n);
        if (pm.Success)
        {
            bool longDuration = pm.Groups[1].Value.Equals("Long", StringComparison.OrdinalIgnoreCase);
            string key = longDuration ? "Pl1" : "Pl2";
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
            if (q.Kind == SetupQuestionKind.String)
            {
                note = Lga1155Gates.IsKeep(raw) ? "e.g. 125 (watts)" : $"enter {raw} W in this text field (BIOS Setup / RU.efi)";
                target = new Lga1155Target(current, false);
                return true;
            }
            if (Lga1155Gates.IsKeep(raw)) { target = new Lga1155Target(current, false); return true; }
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int watts))
            {
                note = $"{key} '{raw}' is not an integer";
                target = new Lga1155Target(current, false);
                return true;
            }
            long value = Lga1155Gates.ClampToQuestion(q, watts);
            if (value != watts) note = $"{watts} clamped to {value} (IFR range {q.MinValue ?? 0}..{q.MaxValue ?? 0})";
            target = new Lga1155Target(value, true);
            return true;
        }

        if (TauPattern.IsMatch(n))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Tau", "Keep");
            if (q.Kind == SetupQuestionKind.String)
            {
                note = Lga1155Gates.IsKeep(raw) ? "e.g. 28 (seconds)" : $"enter {raw} s in this text field (BIOS Setup / RU.efi)";
                target = new Lga1155Target(current, false);
                return true;
            }
            if (Lga1155Gates.IsKeep(raw)) { target = new Lga1155Target(current, false); return true; }
            if (q.Kind == SetupQuestionKind.OneOf)
            {
                string label = raw.Trim().Equals("Auto", StringComparison.OrdinalIgnoreCase)
                    ? "Auto"
                    : int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) ? $"{secs}s" : raw;
                if (Lga1155Gates.TryResolveLabel(q, label, out long tv)) { target = new Lga1155Target(tv, true); return true; }
                note = $"this selector has no '{label}' option";
                target = new Lga1155Target(current, false);
                return true;
            }
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tau))
            {
                note = $"Tau '{raw}' is not an integer";
                target = new Lga1155Target(current, false);
                return true;
            }
            long value = Lga1155Gates.ClampToQuestion(q, tau);
            if (value != tau) note = $"{tau} clamped to {value} (IFR range {q.MinValue ?? 0}..{q.MaxValue ?? 0})";
            target = new Lga1155Target(value, true);
            return true;
        }

        // Turbo Mode / Intel Turbo Boost
        string turbo = RecipeSetupHelpers.GetParam(parameters, "Turbo", "Enabled");
        if (Lga1155Gates.IsLeave(turbo)) { target = new Lga1155Target(current, false); return true; }
        if (Lga1155Gates.TryResolveLabel(q, turbo, out long tv2)) { target = new Lga1155Target(tv2, true); return true; }
        note = $"Turbo Mode has no '{turbo}' option";
        target = new Lga1155Target(current, false);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string Off(SetupQuestion q) => $"{Lga1155Gates.StoreTag(q)}+0x{q.VarRef?.ByteOffset ?? 0:X}";
        var parts = new List<string>();
        foreach (bool longDuration in new[] { true, false })
        {
            string label = longDuration ? "Long Duration Power Limit" : "Short Duration Power Limit";
            var str = matches.FirstOrDefault(q => q.Kind == SetupQuestionKind.String
                && PlPattern.IsMatch(Lga1155Gates.CleanName(q.Name))
                && PlPattern.Match(Lga1155Gates.CleanName(q.Name)).Groups[1].Value.Equals(longDuration ? "Long" : "Short", StringComparison.OrdinalIgnoreCase));
            var num = matches.FirstOrDefault(q => q.Kind == SetupQuestionKind.Numeric
                && PlPattern.IsMatch(Lga1155Gates.CleanName(q.Name))
                && PlPattern.Match(Lga1155Gates.CleanName(q.Name)).Groups[1].Value.Equals(longDuration ? "Long" : "Short", StringComparison.OrdinalIgnoreCase));
            if (str != null && num != null) parts.Add($"{label} ({Off(str)} + twin 0x{num.VarRef?.ByteOffset ?? 0:X})");
            else if (num != null) parts.Add($"{Lga1155Gates.CleanName(num.Name)} ({Off(num)})");
            else if (str != null) parts.Add($"{Lga1155Gates.CleanName(str.Name)} ({Off(str)})");
        }
        var tauStr = matches.FirstOrDefault(q => q.Kind == SetupQuestionKind.String && TauPattern.IsMatch(Lga1155Gates.CleanName(q.Name)));
        var tauNum = matches.FirstOrDefault(q => q.Kind != SetupQuestionKind.String && TauPattern.IsMatch(Lga1155Gates.CleanName(q.Name)));
        if (tauStr != null && tauNum != null) parts.Add($"Long Duration Maintained ({Off(tauStr)} + twin 0x{tauNum.VarRef?.ByteOffset ?? 0:X})");
        else if (tauNum != null) parts.Add($"{Lga1155Gates.CleanName(tauNum.Name)} ({Off(tauNum)})");
        else if (tauStr != null) parts.Add($"Long Duration Maintained ({Off(tauStr)})");

        var turbos = matches.Where(IsTurbo).ToList();
        if (turbos.Count > 0)
            parts.Add($"{Lga1155Gates.CleanName(turbos[0].Name)} ({string.Join(", ", turbos.Select(Off))})");

        return $"Found {resolved} LGA1155 power-limit option(s): {string.Join(", ", parts)} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "Long/Short Duration Power Limit are package power limits in watts (PL1/PL2) and 'Long Duration Maintained' is the tau window " +
                     "in seconds. Raising them lets a turbo multiplier hold longer but increases VRM/CPU heat — validate cooling before a stress test. " +
                     "A limit above the board/VRM ceiling is clamped to the IFR range, never invented.";
        yield return "ASUS stores the visible limits as String text fields (e.g. Long Duration Power Limit @Setup+0x6F5, Short Duration @Setup+0x745, " +
                     "Long Duration Maintained @Setup+0x71D on Z77-V DELUXE) next to hidden numeric twins (@Setup+0x8F6/+0x8F7/+0x8F8): the String is " +
                     "unlock-only, the numeric twin carries the value (setup_var_cv at its offset), so the Setup UI refreshes text on the next POST.";
        yield return "Turbo Mode (Setup+0x4A / +0x8EA) must stay Enabled for any turbo ratio above the base clock. Mode=UnlockOnly leaves every ROM default unchanged.";
    }
}
