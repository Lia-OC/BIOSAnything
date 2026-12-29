using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 per-core Curve Optimizer apply (research/am4-mods-deep-2026-12-27.md sec. 3.4): sets the per-core
/// <c>Core N Curve Optimizer Sign</c> + <c>Core N Curve Optimizer Magnitude</c> rows on the boards whose Setup tree
/// actually reads them, and switches the <c>Curve Optimizer</c> selector to <c>Per Core</c>.
/// <para>
/// Verified layout: ASUS 500-series OCMR - Sign <c>+0x6E+i</c> (u8, Positive=0 / Negative=1) and Magnitude
/// <c>+0xAE+2i</c> (u16, 0..30) for 64 cores, selector <c>OCMR+0x6A</c> (C8DH +0x7A, C8H +0x76, PRIME X570 +0x68);
/// MSI B450T Setup - Sign <c>+0x593+i</c> / Magnitude <c>+0x5A3+2i</c> (16 cores) and Sign <c>+0x7C5+i</c> /
/// Magnitude <c>+0x7CD+2i</c> (8 cores), both <c>Suppressed, GrayedOut</c>, selectors <c>Setup+0x58F</c> and
/// <c>+0x7C1</c>. The rows are matched and resolved BY NAME (never by computed offset), so a board with a different
/// stride is not written at a guessed address.
/// </para>
/// <para>
/// Gate: the matched rows must include at least one OCMR- or Setup-backed row. ASUS 400-series (B450-F, X470-F,
/// TUF B450-PLUS, C7H), TUF B450-PLUS 1804 and Gigabyte/ASRock either carry the rows only in <c>AOD_SETUP</c> - which
/// those boards' Setup tree never references - or not at all, so they report N/A instead of writing an AOD copy
/// nobody reads (the all-core recipe still unlocks them). Per-CCX Curve Optimizer does not exist on AM4 and is not
/// matched. AOD copies are unlocked but never written.
/// </para>
/// </summary>
public sealed class AmdAm4CoPerCoreRecipe : Am4DeepBase
{
    private static readonly Regex Pattern = new(
        @"^Core (\d+) Curve Optimizer (Sign|Magnitude)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string AodOnlyReason =
        "Curve Optimizer is only in the AMD Overclocking (AOD) module, which this board's Setup does not reference.";

    public override string Id => "uefi.amd-am4-co-per-core";
    public override string Name => "AM4 per-core Curve Optimizer (OCMR / MSI Setup rows)";
    public override string Description =>
        "Applies per-core Curve Optimizer values on AM4 boards whose Setup tree reads them: ASUS 500-series " +
        "(VARSTORE_OCMR_SETTINGS_NAME, Core N Sign +0x6E+i / Magnitude +0xAE+2i, selector +0x6A) and MSI B450T " +
        "(Setup, Core N Sign +0x593+i / Magnitude +0x5A3+2i and +0x7C5+i / +0x7CD+2i, selectors +0x58F / +0x7C1). " +
        "Mode=UnlockOnly (default) only unhides the per-core rows and exports setup_var_cv / RU.efi / amisetupwriter " +
        "runtime commands. Mode=Apply with Cores=0:20,1:18,2:25:pos (or ranges 8-15:30) switches every Curve " +
        "Optimizer selector copy to 'Per Core' (resolved by label), then sets each named row's Sign (Negative=1 / " +
        "Positive=0) and Magnitude (0..30, skipped above the IFR maximum) - values are resolved by option text, the " +
        "rows by name, never by a computed offset. AllOthers=N optionally writes magnitude N with the Preset sign to " +
        "every unlisted core. Boards whose per-core rows exist only in AOD_SETUP (ASUS 400-series, X470-F, TUF, C7H) " +
        "or not at all (Gigabyte, ASRock) report N/A: their Setup tree never references the AOD formset. Per-CCX " +
        "Curve Optimizer does not exist on AM4 and is never matched.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the per-core rows (+ selector) and exports runtime commands; Apply switches the selector to Per Core and writes the Cores / AllOthers values."),
        new("Preset", "Per-core preset", "PerCoreNeg", ["PerCoreNeg", "PerCorePos", "UnlockOnly"],
            "Sign used for Cores entries without an explicit sign and for AllOthers: PerCoreNeg = Negative, PerCorePos = Positive, UnlockOnly = never switch the selector or rewrite defaults."),
        new("Cores", "Per-core values", "Keep", null,
            "Comma list i:m[:sign] (e.g. 0:20,1:18,2:25:pos) or ranges a-b:m[:sign] (8-15:30). m = magnitude 0..30; optional sign neg|pos overrides Preset for that core or range. Keep or empty = no per-core value written."),
        new("AllOthers", "Unlisted cores", "Keep", null,
            "Keep = unlisted cores are only unlocked; a number 0..30 applies magnitude N with the Preset sign to every unlisted core."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 per-core Curve Optimizer";
    protected override bool IncludeCheckBox => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(p, "Preset", "PerCoreNeg")}, Cores={RecipeSetupHelpers.GetParam(p, "Cores", "Keep")}, AllOthers={RecipeSetupHelpers.GetParam(p, "AllOthers", "Keep")}";

    /// <summary>Only an OCMR- or Setup-backed row proves the board's own Setup reads per-core CO.</summary>
    protected override string? GateRejectReason(IFirmwareImage image, UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches) =>
        matches.Any(Am4DeepGates.IsSetupOrOcmrStore) ? null : AodOnlyReason;

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        // AOD copies are dead UI on every board in this wave: unlock only, never write.
        if (!Am4DeepGates.IsSetupOrOcmrStore(q))
        {
            note = "AOD copy - this board's Setup does not reference the AOD formset; unlock only";
            return false;
        }

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "PerCoreNeg");
        if (preset.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase)) return TryCurrent(q, out target);

        var m = Pattern.Match(CleanName(q));
        if (!m.Success) return TryCurrent(q, out target);
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int core))
            return TryCurrent(q, out target);
        bool isSign = m.Groups[2].Value.Equals("Sign", StringComparison.OrdinalIgnoreCase);

        var (cores, _) = ParseCores(RecipeSetupHelpers.GetParam(parameters, "Cores", "Keep"));
        string presetSign = preset.Equals("PerCorePos", StringComparison.OrdinalIgnoreCase) ? "Positive" : "Negative";
        string? allOthersRaw = RecipeSetupHelpers.GetParam(parameters, "AllOthers", "Keep");
        int? allOthers = null;
        if (!IsKeep(allOthersRaw) && TryNumberParam(allOthersRaw, out long ao) && ao >= 0 && ao <= 30)
            allOthers = (int)ao;

        bool listed = cores.TryGetValue(core, out var spec);

        if (isSign)
        {
            string? wantSign = listed ? (spec.Sign ?? presetSign) : (allOthers.HasValue ? presetSign : null);
            if (wantSign == null) return TryCurrent(q, out target);
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long sv, wantSign))
            {
                target = new Am4Target(sv, true);
                return true;
            }
            note = $"no '{wantSign}' option on this selector";
            return false;
        }

        // Magnitude row.
        int? wantMag = listed ? spec.Mag : allOthers;
        if (wantMag is not { } mag) return TryCurrent(q, out target);
        if (mag < 0 || mag > 30)
        {
            note = $"magnitude {mag} is outside 0..30 - skipped";
            return false;
        }
        if (q.MaxValue is { } max && mag > max)
        {
            note = $"magnitude {mag} is above the IFR maximum {max} - skipped";
            return false;
        }
        target = new Am4Target(mag, true);
        return true;
    }

    /// <summary>Switch every OCMR/Setup <c>Curve Optimizer</c> selector copy to 'Per Core' when applying a preset.</summary>
    protected override IEnumerable<Am4DeepExtra> Extras(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!apply) yield break;
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "PerCoreNeg");
        if (preset.Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase)) yield break;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in setup.AllQuestions)
        {
            if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) continue;
            if (!CleanName(q).Equals("Curve Optimizer", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Am4DeepGates.IsSetupOrOcmrStore(q)) continue;
            if (!seen.Add(TargetKey(q))) continue;
            if (!RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, "Per Core")) continue;
            yield return new Am4DeepExtra(q, v, SetDefault: true, "Curve Optimizer selector -> Per Core", EmitCommand: true);
        }
    }

    /// <summary>Parses the <c>Cores</c> list: <c>i:m[:sign]</c> and <c>a-b:m[:sign]</c>, comma / space / semicolon separated.</summary>
    private static (Dictionary<int, (int Mag, string? Sign)> Map, List<string> Errors) ParseCores(string? raw)
    {
        var map = new Dictionary<int, (int Mag, string? Sign)>();
        var errors = new List<string>();
        if (IsKeep(raw)) return (map, errors);

        foreach (string tok in raw!.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = tok.Split(':');
            if (parts.Length < 2)
            {
                errors.Add($"token '{tok}' ignored: expected i:m[:sign] or a-b:m[:sign]");
                continue;
            }
            if (!TryNumberParam(parts[1], out long mag) || mag < 0 || mag > 30)
            {
                errors.Add($"token '{tok}' ignored: magnitude must be 0..30");
                continue;
            }
            string? sign = null;
            if (parts.Length >= 3)
            {
                string s = parts[2].Trim();
                if (s.Equals("pos", StringComparison.OrdinalIgnoreCase) || s.Equals("positive", StringComparison.OrdinalIgnoreCase) || s == "+")
                    sign = "Positive";
                else if (s.Equals("neg", StringComparison.OrdinalIgnoreCase) || s.Equals("negative", StringComparison.OrdinalIgnoreCase) || s == "-")
                    sign = "Negative";
                else
                {
                    errors.Add($"token '{tok}' ignored: sign must be neg|pos");
                    continue;
                }
            }

            string idx = parts[0].Trim();
            int lo, hi;
            int dash = idx.IndexOf('-', 1);
            if (dash > 0)
            {
                if (!int.TryParse(idx[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out lo)
                    || !int.TryParse(idx[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out hi))
                {
                    errors.Add($"token '{tok}' ignored: range must be a-b");
                    continue;
                }
            }
            else
            {
                if (!int.TryParse(idx, NumberStyles.Integer, CultureInfo.InvariantCulture, out lo))
                {
                    errors.Add($"token '{tok}' ignored: core index must be an integer or a-b range");
                    continue;
                }
                hi = lo;
            }
            if (lo < 0 || hi < lo || hi > 63)
            {
                errors.Add($"token '{tok}' ignored: core index must be 0..63");
                continue;
            }
            for (int i = lo; i <= hi; i++) map[i] = ((int)mag, sign);
        }
        return (map, errors);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Per-core Curve Optimizer is the real tuning tool (best two cores most negative, worst cores least), but a bad map means WHEA errors / reboots: start at <=15 per core, stress-test (CoreCycler / y-cruncher), then raise in steps.";
        yield return "Per-core values override the all-core preset (uefi.amd-am4-curve-optimizer). The selector is switched to 'Per Core' by label; X3D parts run tighter bins - do not combine with raised SoC/VDDG or FCLK>1800 on 1:1 memory.";
        yield return "Rows are resolved by NAME and option TEXT, never by a computed offset; values above the IFR maximum (30) are skipped rather than clamped. No board was flashed here.";
        yield return "AOD_SETUP copies (ASUS 400-series / X470-F / TUF / C7H) are unlocked but never written - those boards report N/A because their Setup tree does not reference the AOD formset.";
        var (_, errors) = ParseCores(RecipeSetupHelpers.GetParam(parameters, "Cores", "Keep"));
        foreach (string e in errors) yield return "Cores: " + e;
    }
}
