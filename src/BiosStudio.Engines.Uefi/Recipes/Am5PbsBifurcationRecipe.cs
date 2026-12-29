using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD PBS PCIe/GFX lane bifurcation (research/am5-mods-deep-2026-12-27.md §11 S7). Verified on all 12 stock AM5
/// ROMs (<c>AMD_PBS_SETUP</c>, GUID a339d746-…): <c>PCIe/GFX Lanes Configuration</c> appears TWICE at +0x18 —
/// q0x000D with the 4-way set (x16=0, x8x8=1, x8x4x4=2, x4x4x4x4=3) and q0x000C with the 2-way set (x8=0, x4x4=1);
/// both Suppressed, qids drift (MSI X670E 0x000A/0x000B, ASUS B650E-F/B850-F 0x000C/0x000D). Also in the PBS
/// "PCIe/GFX Lanes Configuration"/"AMD PBS Option" form: <c>PCIe Slot Present Check</c> 0x000E @+0x9D,
/// <c>Primary Video Adaptor</c> 0x0026 @+0x02 (IGD=1/PEG=2), <c>Unused GPP Clocks Off</c> 0x0009 @+0x03,
/// <c>Clock Power Management(CLKREQ#)</c> 0x000A @+0x04, <c>GPP0/GPP1 SSC control</c> 0x0017/0x0018 @+0x44/+0x45 and
/// <c>External CLK Control</c> 0x07D5 @+0x43.
/// <para>
/// <c>Mode=UnlockOnly</c> (default) unhides the PBS lane options; <c>Mode=Apply</c> with <c>Lanes=x8x8</c> (or x8x4x4 /
/// x4x4x4x4 / x16) writes the option of that text on the 4-way selector, and <c>Lanes=x4x4</c> / <c>x8</c> writes the
/// 2-way selector. Every value is resolved by option TEXT; the same-name pair is told apart by its option list, never
/// by qid.
/// </para>
/// </summary>
public sealed class Am5PbsBifurcationRecipe : Am5DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(PCIe/GFX Lanes Configuration|PCIe Slot Present Check|Primary Video Adaptor|Unused GPP Clocks Off" +
        @"|Clock Power Management\(CLKREQ#\)|GPP[01] SSC control|External CLK Control)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyList<string> LaneChoices =
        ["Keep", "x16", "x8x8", "x8x4x4", "x4x4x4x4", "x8", "x4x4"];

    public override string Id => "uefi.am5-pbs-bifurcation";
    public override string Name => "AM5 AMD PBS PCIe/GFX lane bifurcation (x16 / x8x8 / x8x4x4 / x4x4x4x4)";
    public override string Description =>
        "Unlocks and optionally sets the AMD PBS lane-bifurcation selectors on AM5: 'PCIe/GFX Lanes Configuration' " +
        "(two Suppressed selectors at AMD_PBS_SETUP+0x18 - the 4-way x16/x8x8/x8x4x4/x4x4x4x4 item and the 2-way " +
        "x8/x4x4 item) plus its form neighbours 'PCIe Slot Present Check', 'Primary Video Adaptor' (IGD/PEG), " +
        "'Unused GPP Clocks Off', 'Clock Power Management(CLKREQ#)', 'GPP0/GPP1 SSC control' and 'External CLK " +
        "Control'. Mode=UnlockOnly (default) only unhides and exports runtime commands; Mode=Apply with Lanes=x8x8 " +
        "(or x16/x8x4x4/x4x4x4x4) writes that option on the 4-way selector, Lanes=x8 or x4x4 on the 2-way selector - " +
        "by option TEXT, never by qid (qids drift per board). Risk=Danger: a wrong split with the card in the other " +
        "slot gives no video (recoverable by CMOS clear). All other matched items are unlock-only.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the PBS lane options and exports runtime commands; Apply also writes the Lanes choice below."),
        new("Lanes", "Lane bifurcation", "Keep", LaneChoices,
            "Written in Mode=Apply by option text: x16 / x8x8 / x8x4x4 / x4x4x4x4 on the 4-way 'PCIe/GFX Lanes Configuration' selector, x8 / x4x4 on the 2-way one. Keep = leave every selector unchanged."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 PBS bifurcation";
    protected override bool IncludeStrings => false;
    protected override bool IncludeSubmenuRefs => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Danger;

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, Lanes={RecipeSetupHelpers.GetParam(p, "Lanes", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am5Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply) return TryCurrent(q, out target);

        string lanesRaw = RecipeSetupHelpers.GetParam(parameters, "Lanes", "Keep");
        if (IsKeep(lanesRaw)) return TryCurrent(q, out target);
        if (!CleanName(q).Equals("PCIe/GFX Lanes Configuration", StringComparison.OrdinalIgnoreCase))
            return TryCurrent(q, out target);

        string want = lanesRaw.Trim();
        var exact = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(want, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            target = new Am5Target(exact.Value, true);
            return true;
        }
        // This selector is the other lane set (the two same-name items at +0x18 offer x16/x8x8/x8x4x4/x4x4x4x4 and
        // x8/x4x4 respectively): leave it at its current value rather than guess.
        note = $"'{want}' is not offered by this selector (options: {string.Join(", ", q.Options.Select(o => o.Text.Trim()))})";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Lane bifurcation is Danger-class: splitting x16 into x8x8 / x4x4x4x4 with the card in the 'wrong' slot gives no video until a CMOS clear (the selector is in the AMD_PBS_SETUP NVRAM variable, so a clear restores Auto/x16).";
        yield return "Two 'PCIe/GFX Lanes Configuration' items share AMD_PBS_SETUP+0x18: the 4-way x16/x8x8/x8x4x4/x4x4x4x4 one and the 2-way x8/x4x4 one (qids drift per board, MSI X670E 0x000A/0x000B). Values are resolved by option text only.";
        yield return "'Primary Video Adaptor' (Int Graphics (IGD) / Ext Graphics (PEG)) is on the same PBS form: selecting PEG on a board with no discrete GPU installed leaves the panel dark. The recipe leaves it unchanged and only unlocks it.";
        yield return "No AM5 board was flashed here: the PBS lane selectors are Suppressed on all twelve stock ROMs, so the split behaviour is untested on hardware.";
    }
}
