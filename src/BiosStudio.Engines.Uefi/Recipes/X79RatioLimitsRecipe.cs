using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S8 <c>uefi.x79-ratio-limits</c> - X79 (Sandy Bridge-E / Ivy Bridge-E) per-core turbo ratio limits
/// (research/older-platforms-amd-x79.md §4 S8). Fills the hole left by <c>uefi.intel-core-ratio-limits</c>, whose
/// 100-500-series microcode gate (0x506E0 / 0x906E0 / 0xA0650 / 0xA0670) excludes X79 by construction.
/// <para>
/// Targets (Setup varstore EC87D643..., offsets resolved from the model - P9X79 is one lower than X79-DELUXE):
/// <c>1-Core ... 8-Core Ratio Limit</c> Numerics (SET+0x5A...+0x61 on X79-DELUXE, +0x59... on P9X79, 0..255),
/// <c>9-Core ... 12-Core Ratio Limit</c> (SET+0x5E6 / +0x60E / +0x636 / +0x65E, Suppressed+GrayedOut; these are
/// String fields on the boards inspected), the hidden companion Strings of 1..12-Core, <c>Max Freq Ratio</c>
/// (SET+0x55, default 255 = no limit), <c>Set Boot Freq Ratio</c>, <c>Turbo Mode</c>, <c>CPU Core Ratio</c>
/// (Auto / Sync All Cores / Per Core) and <c>Enhanced Intel SpeedStep Technology</c>.
/// </para>
/// </summary>
public sealed class X79RatioLimitsRecipe : OldAmd2RecipeBase
{
    private static readonly Regex PerCoreName = new(@"^(\d+)\s*-\s*Core\s+Ratio\s+Limit$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] SyncLabels = ["Auto", "Sync All Cores", "Per Core"];

    public override string Id => "uefi.x79-ratio-limits";
    public override string Name => "X79 Per-Core Turbo Ratio Limits (1..12-Core, Max Freq Ratio, Sync All Cores)";
    public override string Description =>
        "X79 (LGA2011, ASUS Aptio IV Setup varstore ec87d643) per-core turbo ratios: unlocks and (optionally) sets " +
        "'1-Core Ratio Limit' ... '8-Core Ratio Limit' (Numerics, Setup+0x5A...+0x61 on X79-DELUXE / +0x59... on P9X79, 0..255), " +
        "'9-Core' ... '12-Core Ratio Limit' (Setup+0x5E6/+0x60E/+0x636/+0x65E, Suppressed+GrayedOut - String fields on these " +
        "boards), the hidden companion Strings, 'Max Freq Ratio' (default 255 = no limit), 'Set Boot Freq Ratio', 'Turbo Mode', " +
        "'CPU Core Ratio' (Auto / Sync All Cores / Per Core) and 'Enhanced Intel SpeedStep Technology'. Gate: '1-Core Ratio Limit' " +
        "+ 'IOU2 - PCIe Port' (X79 signature; the 100-500-series consumer microcode gate is NOT used). Mode=UnlockOnly (default) " +
        "is a pure unhide; Mode=Apply with Ratio=NN writes the per-core Numerics (capped to each question's declared 0..255 " +
        "range), Preset=AllCore / SyncAllCores applies Ratio to every matched core (and selects 'Sync All Cores'), Cores=N limits " +
        "the write to that core's limit, Turbo=Enabled/Disabled sets 'Turbo Mode'.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;
    protected override string TargetLabel => "X79 ratio limit";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the ratio controls and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults for the values supplied here."),
        new("Preset", "Preset", "Leave", ["Leave", "AllCore", "SyncAllCores", "Auto", "PerCore"],
            "AllCore = write Ratio to every matched per-core limit; SyncAllCores = select 'CPU Core Ratio' = 'Sync All Cores' and write Ratio to every core; Auto / PerCore select that 'CPU Core Ratio' mode; Leave = use Ratio / Cores as given."),
        new("Ratio", "Target ratio", "Leave",
            Description: "Per-core turbo ratio to write (e.g. 45 for 4.5 GHz; capped to each question's declared 0..255 range). Leave = keep the ROM default."),
        new("Cores", "Which core limit", "All", ["All", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12"],
            "All (default) writes every matched per-core Numeric; N limits the write to the 'N-Core Ratio Limit' knob."),
        new("Turbo", "Turbo Mode", "Leave", ["Leave", "Enabled", "Disabled"],
            "Selects 'Turbo Mode' by option text. Leave = keep the ROM default."),
    ];

    protected override string? Reject(IFirmwareImage image, UefiSetupModel setup) => X79Gates.RejectRatioLimits(setup);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode)
    {
        var parts = new List<string> { $"Mode={mode}" };
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Leave");
        string ratio = RecipeSetupHelpers.GetParam(parameters, "Ratio", "Leave");
        string cores = RecipeSetupHelpers.GetParam(parameters, "Cores", "All");
        string turbo = RecipeSetupHelpers.GetParam(parameters, "Turbo", "Leave");
        if (!IsLeave(preset)) parts.Add($"Preset={preset}");
        if (!IsLeave(ratio)) parts.Add($"Ratio={ratio}");
        if (!cores.Equals("All", StringComparison.OrdinalIgnoreCase)) parts.Add($"Cores={cores}");
        if (!IsLeave(turbo)) parts.Add($"Turbo={turbo}");
        return string.Join(", ", parts);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Per-core ratio limits are only honoured when 'Turbo Mode' is Enabled and the CPU multiplier is unlocked (K-SKU / Xeon); a ratio above the part's rated turbo ceiling is ignored by the CPU.";
        yield return "'9-Core' ... '12-Core Ratio Limit' are the 12-core Xeon fields (hidden + grayed on the desktop boards) and are String fields here - unlocked only, never rewritten.";
        yield return "'Max Freq Ratio' defaults to 255 (no limit) on X79, so the classic ceiling tweak is already maxed; the per-core fields are the real limit.";
    }

    protected override List<OldAmd2Item> Resolve(UefiSetupModel setup, bool apply, IReadOnlyDictionary<string, string>? parameters)
    {
        var all = RecipePlatformGates.DistinctControls(setup.AllQuestions);
        var items = new List<OldAmd2Item>();

        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Leave");
        bool allCorePreset = preset.Equals("AllCore", StringComparison.OrdinalIgnoreCase)
                          || preset.Equals("SyncAllCores", StringComparison.OrdinalIgnoreCase);
        bool syncAllCores = preset.Equals("SyncAllCores", StringComparison.OrdinalIgnoreCase);
        bool syncAuto = preset.Equals("Auto", StringComparison.OrdinalIgnoreCase);
        bool syncPerCore = preset.Equals("PerCore", StringComparison.OrdinalIgnoreCase);

        int? ratio = null;
        string? ratioNote = null;
        if (TryIntParam(parameters, "Ratio", out int req))
        {
            if (req < 0 || req > 255) ratioNote = $"Ratio={req} is outside the 0..255 ratio range - not applied";
            else ratio = req;
        }
        int? onlyCore = null;
        string coresRaw = RecipeSetupHelpers.GetParam(parameters, "Cores", "All").Trim();
        if (!allCorePreset && !coresRaw.Equals("All", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(coresRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int c))
            onlyCore = c;

        // 1. Per-core ratio limits, in core order (1..12).
        var perCore = new List<(int Core, SetupQuestion Q)>();
        foreach (var q in all)
        {
            var m = PerCoreName.Match((q.Name ?? "").Trim());
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int core)) continue;
            if (q.Kind is not (SetupQuestionKind.Numeric or SetupQuestionKind.String)) continue;
            perCore.Add((core, q));
        }

        foreach (var (core, q) in perCore.OrderBy(x => x.Core).ThenBy(x => x.Q.Kind == SetupQuestionKind.Numeric ? 0 : 1))
        {
            if (q.Kind == SetupQuestionKind.String)
            {
                items.Add(new OldAmd2Item(q, null, false, core >= 9
                    ? $"{core}-core (Xeon) limit is a String field on this board - unlock only"
                    : "hidden companion String of the ratio limit - unlock only"));
                continue;
            }

            bool applies = ratio.HasValue && (onlyCore is int only ? only == core : true);
            if (!applies)
            {
                items.Add(new OldAmd2Item(q, CurrentValue(q), false, ratioNote));
                continue;
            }

            long min = q.MinValue ?? 0;
            long max = q.MaxValue ?? 255;
            if (max > 255 || max <= 0) max = 255;
            long value = Math.Clamp(ratio!.Value, min, max);
            string? note = value != ratio.Value ? $"Ratio={ratio.Value} capped to the IFR maximum {max}" : null;
            items.Add(new OldAmd2Item(q, value, true, note));
        }

        // 2. The global ceiling / boot ratio / turbo selector / mode selectors.
        foreach (var q in all)
        {
            string n = (q.Name ?? "").Trim();

            if (n.Equals("Max Freq Ratio", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.Numeric)
            {
                items.Add(new OldAmd2Item(q, CurrentValue(q), false, "default 255 = no limit (already the maximum)"));
                continue;
            }
            if (n.Equals("Set Boot Freq Ratio", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.Numeric)
            {
                items.Add(new OldAmd2Item(q, CurrentValue(q), false, "boot-time ratio (default 255 = no limit)"));
                continue;
            }
            if (n.Equals("Turbo Mode", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.OneOf)
            {
                string turbo = RecipeSetupHelpers.GetParam(parameters, "Turbo", "Leave");
                if (IsLeave(turbo))
                {
                    items.Add(new OldAmd2Item(q, CurrentValue(q), false, "required for the per-core limits to be honoured"));
                }
                else if (TryExactLabel(q, turbo, out long tv))
                {
                    items.Add(new OldAmd2Item(q, tv, true));
                }
                else
                {
                    items.Add(new OldAmd2Item(q, null, false, $"Turbo '{turbo}' is not an option on this board (Disabled / Enabled)"));
                }
                continue;
            }
            if (n.Equals("CPU Core Ratio", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.OneOf)
            {
                string? want = syncAllCores ? "Sync All Cores"
                             : syncAuto ? "Auto"
                             : syncPerCore ? "Per Core"
                             : null;
                if (want == null)
                {
                    items.Add(new OldAmd2Item(q, CurrentValue(q), false));
                }
                else if (TryExactLabel(q, want, out long sv))
                {
                    items.Add(new OldAmd2Item(q, sv, true));
                }
                else
                {
                    items.Add(new OldAmd2Item(q, null, false,
                        $"this 'CPU Core Ratio' variant has no '{want}' option ({string.Join(" / ", q.Options.Select(o => o.Text))}) - unlocked only"));
                }
                continue;
            }
            if (n.Equals("Enhanced Intel SpeedStep Technology", StringComparison.OrdinalIgnoreCase) && q.Kind == SetupQuestionKind.OneOf)
            {
                items.Add(new OldAmd2Item(q, null, false, "Auto / Disabled / Enabled - unlock only"));
                continue;
            }
        }

        return items;
    }
}
