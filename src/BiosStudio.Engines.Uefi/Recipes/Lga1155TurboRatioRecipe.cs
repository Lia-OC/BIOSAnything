using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series) non-K turbo ratio controls: the <c>Turbo Ratio</c> OneOf
/// (ASUS Z77/Z68/P67, Setup+0x6A3 on Z77-V DELUXE; ASRock spells it <c>CPU Ratio</c>), the
/// <c>Ratio Synchronizing Control</c> OneOf and the <c>1..8-Core Ratio Limit</c> fields
/// (research/older-platforms-lga1155-x58-lga775.md §2.1, §4 S1).
/// <para>
/// ASUS stores each per-core limit twice: a <c>String</c> display field (1..4-Core @Setup+0x603/0x62B/0x653/0x67B on
/// Z77-V DELUXE) and a numeric limit (1..4-Core @Setup+0x72..+0x75, 5..8-Core @Setup+0x51..+0x54); Z68/P67 place the
/// numeric block at +0x6B..+0x6E; MSI Z77A-GD65 exposes 8 numeric limits @Setup+0x444..+0x44B (+ a legacy 4-core copy at
/// +0x45..+0x48); ASRock Z77 Extreme4 has 1..4-Core numeric @Setup+0x3C..+0x3F and a <c>CPU Ratio</c> OneOf @+0x47.
/// The String fields are unlock-only (a numeric write would corrupt the text); the numeric limits carry the value.
/// </para>
/// <para>
/// Offsets are always read from each question's <c>varRef</c> — never hard-coded, never keyed on the IFR question id.
/// Mode=UnlockOnly (default) unhides the controls and exports <c>setup_var_cv</c> runtime commands; Mode=Apply also
/// rewrites the Optimal/Failsafe defaults of the numeric/OneOf controls in the Setup varstore (StdDefaults-safe).
/// Warning: a non-K CPU only honours ratios inside its fused turbo-bin ceiling (+4 bins on Z68/Z75/Z77 is the
/// community-reported maximum); higher values are accepted by Setup but ignored at POST.
/// </para>
/// </summary>
public sealed class Lga1155TurboRatioRecipe : Lga1155RecipeBase
{
    private static readonly Regex RatioLimitRegex = new(@"^([1-8])-Core Ratio Limit$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.lga1155-turbo-ratio";
    public override string Name => "LGA1155 non-K Turbo Ratio: 1-8-core ratio limits + Turbo Ratio mode";
    public override string Description =>
        "Enables non-K turbo ratio tuning on LGA1155 (Z68/P67/Z77/H61, AMI Aptio IV) boards: selects the 'Turbo Ratio' OneOf " +
        "(Auto / By All Cores / By Per Core; the twin Auto/Manual copy is written as Manual when it is the only copy) or ASRock's " +
        "'CPU Ratio' (Auto / All Core / Per Core), sets 'Ratio Synchronizing Control', and sets the '1..8-Core Ratio Limit' fields. " +
        "ASUS ships each core limit as a String display field (1..4-Core @Setup+0x603/0x62B/0x653/0x67B on Z77-V DELUXE) plus a " +
        "numeric limit (1..4-Core @Setup+0x72..+0x75, 5..8-Core @Setup+0x51..+0x54; Z68/P67 +0x6B..+0x6E; MSI 0x444..0x44B; ASRock 0x3C..0x3F): " +
        "the String is unlock-only, the numeric carries the value (--param Ratio=N, clamped to the IFR range). Mode=UnlockOnly " +
        "(default) exports setup_var_cv/amisetupwriter commands; Mode=Apply also rewrites the Setup-varstore defaults. " +
        "Warning: a non-K CPU only honours ratios inside its fused turbo-bin ceiling (typically +4 bins); higher values are ignored at POST.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the ratio controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults of the numeric/OneOf controls in the Setup varstore (String fields stay unlock-only)."),
        new("Ratio", "All-core ratio limit", "Keep", null,
            "Integer CPU ratio (e.g. 39) written to every N-Core Ratio Limit numeric field (clamped to the IFR range); the String fields are unlock-only. Keep leaves the current values."),
        new("RatioMode", "Turbo Ratio mode", "By All Cores", ["Leave", "Auto", "By All Cores", "By Per Core", "Manual"],
            "Selects the Turbo Ratio / CPU Ratio mode by option text: By All Cores (or All Core / Manual on the twin copy), By Per Core, Auto or Manual. Leave keeps the current default."),
        new("Sync", "Ratio Synchronizing Control", "Leave", ["Leave", "Disabled", "Enabled"],
            "Sets 'Ratio Synchronizing Control' (Z77 only) by option text; Leave keeps the ROM default."),
    ];

    protected override string TargetLabel => "LGA1155 turbo ratio";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    private static bool IsRatioLimit(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.String or SetupQuestionKind.Numeric && RatioLimitRegex.IsMatch(Lga1155Gates.CleanName(q.Name));

    private static bool IsModeSelector(SetupQuestion q)
    {
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;
        string n = Lga1155Gates.CleanName(q.Name);
        if (n.Equals("Turbo Ratio", StringComparison.OrdinalIgnoreCase)) return true;
        if (!n.Equals("CPU Ratio", StringComparison.OrdinalIgnoreCase)) return false;
        // ASRock's mode selector offers All Core / Per Core; a plain ratio list selector does not.
        return q.Options.Any(o =>
        {
            string t = Lga1155Gates.NormalizeLabel(o.Text);
            return t.Contains("All Core", StringComparison.OrdinalIgnoreCase)
                || t.Contains("Per Core", StringComparison.OrdinalIgnoreCase)
                || t.Contains("By All Cores", StringComparison.OrdinalIgnoreCase)
                || t.Contains("By Per Core", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static bool IsSyncControl(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.OneOf && Lga1155Gates.CleanName(q.Name).Equals("Ratio Synchronizing Control", StringComparison.OrdinalIgnoreCase);

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        return setup.AllQuestions.Any(IsRatioLimit);
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires at least one 'N-Core Ratio Limit' control in the Setup IFR.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(q => IsRatioLimit(q) || IsModeSelector(q) || IsSyncControl(q));

    /// <summary>
    /// Twin HII copies of a mode selector share the same varstore offset with different option vocabularies (Z77-V DELUXE:
    /// 'Turbo Ratio' Auto/By All Cores/By Per Core + Auto/Manual; ASRock: two 'CPU Ratio' copies). The richest copy carries
    /// the value; a thinner twin is unlocked by the plan (it is part of FindMatches) but never given a conflicting write.
    /// </summary>
    private static bool IsSecondaryModeSelector(UefiSetupModel setup, SetupQuestion q)
    {
        if (!IsModeSelector(q) || q.VarRef == null) return false;
        string name = Lga1155Gates.CleanName(q.Name);
        int max = setup.AllQuestions
            .Where(o => IsModeSelector(o) && o.VarRef != null
                && Lga1155Gates.CleanName(o.Name).Equals(name, StringComparison.OrdinalIgnoreCase)
                && o.VarRef.VarStoreId == q.VarRef.VarStoreId && o.VarRef.ByteOffset == q.VarRef.ByteOffset)
            .Select(o => o.Options.Count)
            .DefaultIfEmpty(q.Options.Count)
            .Max();
        return q.Options.Count < max;
    }

    /// <summary>Highest-offset copy per (name, kind) is the primary ratio-limit storage; older copies are unlock-only.</summary>
    private static bool IsSecondaryCopy(UefiSetupModel setup, SetupQuestion q)
    {
        if (!IsRatioLimit(q) || q.VarRef == null) return false;
        string name = Lga1155Gates.CleanName(q.Name);
        int max = setup.AllQuestions
            .Where(o => o.Kind == q.Kind && Lga1155Gates.CleanName(o.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(o => o.VarRef?.ByteOffset ?? -1)
            .DefaultIfEmpty(-1)
            .Max();
        return q.VarRef.ByteOffset < max;
    }

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        string name = Lga1155Gates.CleanName(q.Name);
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);

        if (IsSecondaryCopy(setup, q) || IsSecondaryModeSelector(setup, q))
            return false; // unlocked via FindMatches, never given a value / runtime write

        if (IsModeSelector(q))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "RatioMode", "By All Cores");
            if (Lga1155Gates.IsLeave(want)) { target = new Lga1155Target(current, false); return true; }
            string[] labels = want.ToUpperInvariant() switch
            {
                "AUTO" => ["Auto"],
                "BY ALL CORES" or "ALL CORE" => ["By All Cores", "All Core", "Manual"],
                "BY PER CORE" or "PER CORE" => ["By Per Core", "Per Core"],
                "MANUAL" => ["Manual", "By All Cores"],
                _ => [want],
            };
            if (Lga1155Gates.TryResolveLabelAny(q, out long mv, labels))
            {
                target = new Lga1155Target(mv, true);
                return true;
            }
            note = $"this selector has no '{want}' option";
            target = new Lga1155Target(current, false);
            return true;
        }

        if (name.Equals("Ratio Synchronizing Control", StringComparison.OrdinalIgnoreCase))
        {
            string sync = RecipeSetupHelpers.GetParam(parameters, "Sync", "Leave");
            if (Lga1155Gates.IsLeave(sync)) { target = new Lga1155Target(current, false); return true; }
            if (Lga1155Gates.TryResolveLabel(q, sync, out long sv)) { target = new Lga1155Target(sv, true); return true; }
            note = $"Ratio Synchronizing Control has no '{sync}' option";
            target = new Lga1155Target(current, false);
            return true;
        }

        // N-Core Ratio Limit
        string rawRatio = RecipeSetupHelpers.GetParam(parameters, "Ratio", "Keep");
        if (q.Kind == SetupQuestionKind.String)
        {
            note = Lga1155Gates.IsKeep(rawRatio) ? "e.g. 39" : $"write ratio {rawRatio} into this text field (BIOS Setup / RU.efi)";
            target = new Lga1155Target(current, false);
            return true;
        }

        if (Lga1155Gates.IsKeep(rawRatio))
        {
            target = new Lga1155Target(current, false);
            return true;
        }
        if (!int.TryParse(rawRatio, NumberStyles.Integer, CultureInfo.InvariantCulture, out int requested))
        {
            note = $"Ratio '{rawRatio}' is not an integer";
            target = new Lga1155Target(current, false);
            return true;
        }
        long lo = q.MinValue ?? 0;
        long hi = q.MaxValue is > 0 and <= 0xFF ? q.MaxValue.Value : 255;
        long value = Math.Clamp(requested, lo, hi);
        if (value != requested) note = $"{requested} clamped to {value} (IFR range {lo}..{hi})";
        target = new Lga1155Target(value, true);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        var limits = matches.Where(IsRatioLimit).ToList();
        var modeSel = matches.FirstOrDefault(IsModeSelector);
        var sync = matches.FirstOrDefault(IsSyncControl);

        int pairs = 0;
        var numericOffsets = new List<int>();
        var stringOffsets = new List<int>();
        for (int core = 1; core <= 8; core++)
        {
            string cname = $"{core}-Core Ratio Limit";
            var s = limits.FirstOrDefault(q => q.Kind == SetupQuestionKind.String && Lga1155Gates.CleanName(q.Name).Equals(cname, StringComparison.OrdinalIgnoreCase));
            var n = limits.FirstOrDefault(q => q.Kind == SetupQuestionKind.Numeric && Lga1155Gates.CleanName(q.Name).Equals(cname, StringComparison.OrdinalIgnoreCase));
            if (s != null && n != null) pairs++;
            if (n?.VarRef != null) numericOffsets.Add(n.VarRef.ByteOffset);
            if (s?.VarRef != null) stringOffsets.Add(s.VarRef.ByteOffset);
        }
        numericOffsets.Sort();
        stringOffsets.Sort();

        string offsets = numericOffsets.Count > 0
            ? $"Setup+0x{numericOffsets[0]:X}..+0x{numericOffsets[^1]:X}"
            : stringOffsets.Count > 0 ? $"Setup+0x{stringOffsets[0]:X}..+0x{stringOffsets[^1]:X}" : "?";

        if (pairs > 0 && modeSel != null)
        {
            string extra = sync != null ? $", Ratio Synchronizing Control ({Where(sync)})" : "";
            return $"Found {resolved} LGA1155 ratio control(s): {pairs} ratio-limit pair(s) + {Lga1155Gates.CleanName(modeSel.Name)} OneOf " +
                   $"({Where(modeSel)}){extra}; numeric limits {offsets}{(stringOffsets.Count > 0 ? $" (String fields +0x{stringOffsets[0]:X}..+0x{stringOffsets[^1]:X})" : "")} (Mode={mode}).";
        }
        if (modeSel != null)
        {
            string extra = sync != null ? $", Ratio Synchronizing Control ({Where(sync)})" : "";
            return $"Found {resolved} LGA1155 ratio control(s): {limits.Count} ratio limit(s) {offsets} + {Lga1155Gates.CleanName(modeSel.Name)} OneOf ({Where(modeSel)}){extra} (Mode={mode}).";
        }
        return $"Found {resolved} LGA1155 ratio control(s): {limits.Count} ratio limit(s) {offsets} (numeric-only path) (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "Non-K turbo ratio limits are bounded by the CPU's fused turbo bins (community-reported ceiling: +4 bins on Z68/Z75/Z77). " +
                     "A ratio above the fused ceiling is accepted by Setup but ignored at POST; no voltage is raised by this recipe.";
        yield return "ASUS stores each 1..4-Core Ratio Limit twice: a String display field (e.g. 1-Core Ratio Limit @Setup+0x603 on Z77-V DELUXE) " +
                     "and a numeric limit (@Setup+0x72..+0x75). Only the numeric limit is written (setup_var_cv at its offset); the String twin " +
                     "is unlock-only, so the Setup UI text refreshes on the next POST.";
        yield return "The Z77-V DELUXE / Maximus V Gene expose two 'Turbo Ratio' HII copies at the same offset (Auto/By All Cores/By Per Core and " +
                     "Auto/Manual): only the copy offering the requested mode label is written. MSI Z77A-GD65's legacy 4-core numeric copy " +
                     "+0x45..+0x48 is unlocked but left unchanged.";
    }
}
