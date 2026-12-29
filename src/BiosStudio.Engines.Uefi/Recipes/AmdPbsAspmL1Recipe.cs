using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AM4 PBS PCIe power-management quartet (research/am4-mods-deep-2026-12-27.md sec. 3.3): <c>PM L1 SS</c>,
/// <c>Clock Power Management(CLKREQ#)</c>, <c>Data Link Feature Exchange</c> and <c>Unused GPP Clocks Off</c>.
/// <para>
/// All four live in the <c>AMD_PBS_SETUP</c> VarStore and are suppressed by default on 500-series boards (PM L1 SS at
/// PBS+0x25 on B550-E/GB, +0x1C on C8DH/C8H/X570 and +0x70 on 400-series; CLKREQ# at +0x4 / +0x6; Data Link Feature
/// Exchange "+0x3E / +0x1D; Unused GPP Clocks Off +0x03, already Normal on 400-series). The Intel
/// <c>ASPM Support</c> / <c>L1 Substates</c> names live in <c>Setup</c>/<c>PcieSetup</c> on Intel images, so the
/// VarStore filter plus the AM4 gate are double protection.
/// </para>
/// <para>
/// Encodings are inverted for Data Link Feature Exchange (<c>Disabled=1*, Enable=0</c>) and Unused GPP Clocks Off is
/// <c>Enabled=1*</c> - every target is resolved by option TEXT. Risk is Info (unlocking only flips visibility; the
/// optional Apply is the standard stutter/riser tweak and costs idle power). Linux <c>pcie_aspm=off</c> achieves the
/// same without flashing.
/// </para>
/// </summary>
public sealed class AmdPbsAspmL1Recipe : Am4DeepBase
{
    private static readonly Regex Pattern = new(
        @"^(PM L1 SS|Clock Power Management\(CLKREQ#\)|Data Link Feature Exchange|Unused GPP Clocks Off)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.amd-pbs-aspm-l1";
    public override string Name => "AM4 PBS PCIe ASPM / L1SS / CLKREQ# / DLFE unlock";
    public override string Description =>
        "Unlocks the hidden AMD PBS PCIe power-management rows (AMD_PBS_SETUP VarStore): 'PM L1 SS' " +
        "(PBS+0x25 on B550-E/GB, +0x1C on C8DH/C8H/PRIME X570, +0x70 on 400-series; Disabled=0, L1.1=1, L1.2=2, " +
        "L1.1_L1.2=3), 'Clock Power Management(CLKREQ#)' (PBS+0x4 on 500-series, +0x6 on 400-series; Disabled=0, " +
        "Enabled=1), 'Data Link Feature Exchange' (PBS+0x3E on B550-E, +0x1D on C8DH; inverted encoding Disabled=1, " +
        "Enabled=0) and 'Unused GPP Clocks Off' (PBS+0x03; Disabled=0, Enabled=1). Mode=UnlockOnly (default) only " +
        "unhides the rows and exports setup_var_cv / RU.efi / amisetupwriter runtime commands; Mode=Apply with " +
        "L1ss=Disabled|L1_1|L1_2|L1_1_L1_2 and ClkReq/Dlfe/GppClocksOff=Disabled|Enabled rewrites the Optimal & " +
        "Failsafe defaults, resolving every target by option TEXT (never by index - the copy at the same offset differs " +
        "per chipset). Disabling L1SS/CLKREQ# is the usual NVMe/GPU stutter fix; on Linux pcie_aspm=off does the same " +
        "without flashing. Gate: AM4 only, AMD_PBS_SETUP VarStore only.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) only unhides the four PBS rows and exports runtime commands; Apply also rewrites the Optimal & Failsafe defaults per the targets below."),
        new("L1ss", "PM L1 SS target", "Disabled", ["Keep", "Disabled", "L1_1", "L1_2", "L1_1_L1_2"],
            "Target for 'PM L1 SS' when Mode=Apply: Disabled (0), L1_1 (L1.1), L1_2 (L1.2) or L1_1_L1_2 (L1.1_L1.2), resolved by label; Keep leaves the default untouched."),
        new("ClkReq", "Clock Power Management (CLKREQ#) target", "Keep", ["Keep", "Disabled", "Enabled"],
            "Target for 'Clock Power Management(CLKREQ#)' when Mode=Apply; Keep (default) leaves the default untouched."),
        new("Dlfe", "Data Link Feature Exchange target", "Keep", ["Keep", "Disabled", "Enabled"],
            "Target for 'Data Link Feature Exchange' when Mode=Apply; Keep (default) leaves the default untouched. Encoding is inverted (Disabled=1, Enabled=0) - resolved by label."),
        new("GppClocksOff", "Unused GPP Clocks Off target", "Keep", ["Keep", "Disabled", "Enabled"],
            "Target for 'Unused GPP Clocks Off' when Mode=Apply; Keep (default) leaves the default untouched."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM4 PBS PCIe power-management";
    protected override bool IncludeNumeric => false;
    protected override bool IncludeCheckBox => false;
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    /// <summary>AMD_PBS_SETUP only - keeps the recipe off Intel ASPM / L1 Substates names in Setup/PcieSetup.</summary>
    protected override bool ExtraMatches(SetupQuestion q) => Am4DeepGates.IsPbsStore(q);

    protected override string ParamTag(IReadOnlyDictionary<string, string>? p, string mode) =>
        $"Mode={mode}, L1ss={RecipeSetupHelpers.GetParam(p, "L1ss", "Disabled")}, ClkReq={RecipeSetupHelpers.GetParam(p, "ClkReq", "Keep")}, Dlfe={RecipeSetupHelpers.GetParam(p, "Dlfe", "Keep")}, GppClocksOff={RecipeSetupHelpers.GetParam(p, "GppClocksOff", "Keep")}";

    protected override bool TryResolve(SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        string n = CleanName(q);

        if (n.Equals("PM L1 SS", StringComparison.OrdinalIgnoreCase))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, "L1ss", "Disabled");
            if (!apply || IsKeep(want)) return TryCurrent(q, out target);
            string label = want.ToUpperInvariant() switch
            {
                "DISABLED" => "Disabled",
                "L1_1" => "L1.1",
                "L1_2" => "L1.2",
                "L1_1_L1_2" => "L1.1_L1.2",
                _ => "",
            };
            if (label.Length == 0)
            {
                note = $"L1ss '{want}' must be Keep, Disabled, L1_1, L1_2 or L1_1_L1_2";
                return false;
            }
            if (!ResolveLabel(q, label, out long lv, out note)) return false;
            target = new Am4Target(lv, true);
            return true;
        }

        if (n.Equals("Clock Power Management(CLKREQ#)", StringComparison.OrdinalIgnoreCase))
            return ResolveToggle(q, RecipeSetupHelpers.GetParam(parameters, "ClkReq", "Keep"), "ClkReq", apply, out target, out note);

        if (n.Equals("Data Link Feature Exchange", StringComparison.OrdinalIgnoreCase))
            return ResolveToggle(q, RecipeSetupHelpers.GetParam(parameters, "Dlfe", "Keep"), "Dlfe", apply, out target, out note);

        if (n.Equals("Unused GPP Clocks Off", StringComparison.OrdinalIgnoreCase))
            return ResolveToggle(q, RecipeSetupHelpers.GetParam(parameters, "GppClocksOff", "Keep"), "GppClocksOff", apply, out target, out note);

        return TryCurrent(q, out target);
    }

    private static bool ResolveToggle(SetupQuestion q, string want, string key, bool apply, out Am4Target target, out string? note)
    {
        target = default;
        note = null;
        if (!apply || IsKeep(want)) return TryCurrent(q, out target);
        if (want.Equals("Disabled", StringComparison.OrdinalIgnoreCase) || want.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
        {
            if (!ResolveLabel(q, want.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? "Disabled" : "Enabled", out long v, out note))
                return false;
            target = new Am4Target(v, true);
            return true;
        }
        note = $"{key} '{want}' must be Keep, Disabled or Enabled";
        return false;
    }

    /// <summary>Resolve an option by its exact text (the PBS rows use inverted encodings, so the label is the contract).</summary>
    private static bool ResolveLabel(SetupQuestion q, string label, out long value, out string? note)
    {
        note = null;
        if (RecipeSetupHelpers.TryResolveByPreferredLabels(q, out value, label)) return true;
        note = $"no '{label}' option on this selector";
        return false;
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Disabling L1SS / CLKREQ# is the standard NVMe/GPU stutter + riser stability tweak but costs idle power; on Linux 'pcie_aspm=off' achieves the same without flashing.";
        yield return "Data Link Feature Exchange is inverted in the IFR (Disabled=1, Enabled=0) and Unused GPP Clocks Off is Enabled=1*: every target is resolved by option label, never by index.";
        yield return "PM L1 SS / CLKREQ# are AMD_PBS_SETUP rows hidden by the board vendor; the optional Apply rewrites the ROM default and should only be used when you actually want ASPM off.";
        yield return "Unlocking only flips visibility (pure IFR edit); nothing is written to NVRAM by the recipe itself - the exported setup_var_cv / amisetupwriter commands do that at runtime.";
    }
}
