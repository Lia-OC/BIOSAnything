using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM5 Infinity Fabric / UCLK 1:1 preset (research/am5-mods-deep-2026-12-27.md §11 S4): <c>UCLK DIV1 MODE</c>
/// (Auto=255, UCLK=MEMCLK=1, UCLK=MEMCLK/2=0), <c>Infinity Fabric Frequency and Dividers</c> (u16/OneOf list of MHz
/// steps, Auto=65535), <c>Memory Target Speed</c> (AOD OneOf 2000..12000 MTs step 200 / CBS Numeric 2000..11200,
/// Suppressed), <c>Fclk VDCI Mode Pref</c> (Rpl: Auto/Predictive; Stx/Phx: Auto/Bypass/SyncFIFO/VdciPredictive) and
/// <c>Active Memory Timing Settings</c> (Auto=255 / Enabled=1).
/// <para>
/// Verified layout (TUF B850M, AodSetupRpl): UCLK DIV1 MODE 0x9B @+0x96, Infinity Fabric Frequency and Dividers 0x9A
/// @+0x94, Memory Target Speed 0x1019 @+0x3D, Active Memory Timing Settings 0x2C @+0x3C, Fclk VDCI Mode Pref 0x9C
/// @+0x216; Stx-only Fclk VDCI Mode Pref P0 0x17 @+0x1C7. Values are resolved by option TEXT / numeric range — the
/// options encode MHz (and MTs) directly and the labels carry the unit ("2000 MHz", "6000 MTs").
/// </para>
/// <para>
/// <c>Mode=UnlockOnly</c> (default) unhides and exports runtime commands with current defaults; <c>Mode=Apply</c> sets
/// <c>UclkDiv1=1to1|2to1</c>, <c>FclkMhz=2000</c> and <c>MemTarget=6000</c> where the board offers them. DDR5-6000
/// 1:1 (UCLK=MEMCLK, FCLK 2000 MHz) is the AM5 sweet spot.
/// </para>
/// </summary>
public sealed class Am5FclkUclkRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(UCLK DIV1 MODE|Infinity Fabric Frequency and Dividers|Memory Target Speed|Fclk VDCI Mode Pref( P0)?|Active Memory Timing Settings)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.am5-fclk-uclk";
    public override string Name => "AM5 Infinity Fabric / UCLK 1:1 preset (FCLK, UCLK DIV1, memory target)";
    public override string Description =>
        "AM5 memory-controller ratio preset: UCLK DIV1 MODE (1:1 = UCLK=MEMCLK vs 1:2 = UCLK=MEMCLK/2), Infinity " +
        "Fabric Frequency and Dividers (FCLK MHz step list), Memory Target Speed (2000..12000 MTs, Suppressed), " +
        "Fclk VDCI Mode Pref and Active Memory Timing Settings. Mode=UnlockOnly (default) unlocks and exports runtime " +
        "commands with the current defaults; Mode=Apply with UclkDiv1=1to1|2to1, FclkMhz=2000 and MemTarget=6000 " +
        "writes the matching option by text/value. DDR5-6000 1:1 (UCLK=MEMCLK, FCLK 2000 MHz) is the AM5 sweet spot. " +
        "AOD + CBS copies are all covered (AodSetupRpl/Stx/Phx, AmdSetupRPL/PHX/STXKRK, ASUS OCMR). Risk=Warning.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides and exports runtime commands; Apply also writes the UclkDiv1 / FclkMhz / MemTarget values below."),
        new("UclkDiv1", "UCLK ratio", "Keep", ["Keep", "1to1", "2to1"],
            "1to1 = UCLK=MEMCLK (1:1, the DDR5-6000 sweet spot); 2to1 = UCLK=MEMCLK/2. Resolved by option text."),
        new("FclkMhz", "FCLK (MHz)", "Keep", null,
            "Infinity Fabric frequency in MHz (e.g. 2000); must be one of the option labels the board offers ('2000 MHz')."),
        new("MemTarget", "Memory target speed (MT/s)", "Keep", null,
            "Memory Target Speed in MT/s (e.g. 6000); written to the AOD OneOf ('6000 MTs') or the CBS numeric (u16) copy."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 FCLK/UCLK";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, UclkDiv1={RecipeSetupHelpers.GetParam(p, "UclkDiv1", "Keep")}, " +
        $"FclkMhz={RecipeSetupHelpers.GetParam(p, "FclkMhz", "Keep")}, MemTarget={RecipeSetupHelpers.GetParam(p, "MemTarget", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string name = CleanName(q);

        if (name.Equals("UCLK DIV1 MODE", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "UclkDiv1", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Equals("2to1", StringComparison.OrdinalIgnoreCase) || raw.Equals("2:1", StringComparison.OrdinalIgnoreCase)
                ? ["UCLK=MEMCLK/2", "1:2"]
                : raw.Equals("1to1", StringComparison.OrdinalIgnoreCase) || raw.Equals("1:1", StringComparison.OrdinalIgnoreCase)
                    ? ["UCLK=MEMCLK", "1:1"]
                    : [];
            if (labels.Length == 0)
            {
                note = $"UclkDiv1 '{raw}' is not 1to1 or 2to1";
                return false;
            }
            if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
            {
                target = new Am5Target(v, true);
                return true;
            }
            note = $"no '{labels[0]}' option on this UCLK selector";
            return false;
        }

        if (name.Equals("Infinity Fabric Frequency and Dividers", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "FclkMhz", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            if (!TryNumberParam(raw, out long mhz) || mhz < 100 || mhz > 4000)
            {
                note = $"FclkMhz '{raw}' is not a plausible FCLK (100..4000 MHz)";
                return false;
            }
            if (q.Kind != SetupQuestionKind.OneOf) { note = "FCLK selector is not a OneOf list here"; return false; }
            if (TryResolveNumericLabel(q, mhz, out long v, out note))
            {
                target = new Am5Target(v, true);
                return true;
            }
            return false;
        }

        if (name.Equals("Memory Target Speed", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "MemTarget", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            if (!TryNumberParam(raw, out long mt) || mt < 2000 || mt > 20000)
            {
                note = $"MemTarget '{raw}' is not a plausible memory speed (2000..20000 MT/s)";
                return false;
            }
            if (q.Kind == SetupQuestionKind.Numeric)
            {
                if (!TryFitNumeric(q, mt, out long nv, out bool rewrite, out note)) return false;
                target = new Am5Target(nv, rewrite);
                return true;
            }
            if (TryResolveNumericLabel(q, mt, out long v, out note))
            {
                target = new Am5Target(v, true);
                return true;
            }
            return false;
        }

        // Fclk VDCI Mode Pref / Fclk VDCI Mode Pref P0 / Active Memory Timing Settings: unlock only.
        return TryCurrent(q, out target);
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "UCLK 1:1 (UCLK=MEMCLK) is only stable up to the board/IMC ceiling (DDR5-6000 1:1 = FCLK 2000 MHz on most Zen 4/5 parts; 1:2 above). Setting 1:1 with an unstable memory clock is a no-POST, cleared by CMOS.";
        yield return "Infinity Fabric Frequency and Dividers offers fixed MHz steps per board ('2000 MHz' etc.) - FclkMhz must match one of them; the recipe skips the selector with a note when it does not.";
        yield return "Memory Target Speed is Suppressed (and GrayedOut in the AOD copies) on all twelve stock ROMs: UnlockOnly clears the suppression and exports a runtime command, Mode=Apply writes the default where the IFR range allows.";
        yield return "No AM5 board was flashed here: FCLK/UCLK stability is per-die and per-kit and is the user's responsibility.";
    }
}
