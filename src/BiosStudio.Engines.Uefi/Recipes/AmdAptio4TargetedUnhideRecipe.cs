using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// S1 <c>uefi.amd-aptio4-targeted-unhide</c> - targeted chipset-page unlock for the 2011-2014 AMI Aptio IV
/// generation (research/older-platforms-amd-x79.md §4 S1, §2.1-§2.4).
/// <para>
/// Unhides the chipset submenus that are hidden on AM3+ 990FX/970 (ASUS M5A99FX / M5A97 / Crosshair V, MSI
/// 990FXA-GD80), FM2+/AM1 (ASUS A88X-PRO / A88XM-PLUS / A78M-A / AM1I-A) and X79 (ASUS P9X79 / X79-DELUXE /
/// Rampage IV, MSI X79A-GD45):
/// AM3+ <c>RD890 Configuration</c>, <c>SB GEC Configuration</c>, <c>SB GPP Port Configuration</c>,
/// <c>SB Debug Configuration</c>; FM2+/AM1 <c>NB Configuration</c>, <c>GFX Configuration</c>, <c>North Bridge</c>,
/// <c>South Bridge</c>, <c>TDP Configuration</c>; X79 <c>System Agent Configuration</c>,
/// <c>PCI Subsystem Settings</c>, <c>Trusted Computing</c>, <c>ME Subsystem</c>,
/// <c>PCI Express Ports Configuration</c>.
/// </para>
/// <para>
/// SubmenuRef QIDs are per-ROM and are never used: targets resolve by name and each copy's own SuppressIf scope
/// is spliced out (the same structural edit as <c>uefi.unlock-hidden-menus</c>, verified on M5A99FX 404->0
/// suppressed in research §3.3) - not the 0x46->0x47 byte flip, which the Setup model cannot see.
/// Gate (<see cref="OldAmdGates.IsOldAptio4Generation"/>): UefiAmiAptio + 899407D7 Setup FFS + ec87d643 "Setup"
/// varstore + an old-generation marker (AGESA string, SR5690ASetup, old-style IOU2 - PCIe Port, or UMA-in-Setup on an
/// image with a positive AMD identity), excluding AMD CBS/PBS/AOD-era AM4/AM5, modern Intel HII kits, Intel Sandy/Ivy
/// desktop microcode and the EPYC/Supermicro SystemAccess visibility gate.
/// </para>
/// </summary>
public sealed class AmdAptio4TargetedUnhideRecipe : OldAmdRecipeBase
{
    public const string RecipeId = "uefi.amd-aptio4-targeted-unhide";

    public override string Id => RecipeId;
    public override string Name => "AM3+/FM2+/AM1/X79 Aptio IV targeted chipset submenu unlock";
    public override string Description =>
        "Structurally unhides the hidden chipset pages of 2011-2014 AMI Aptio IV images: AM3+ RD890 Configuration / SB GEC Configuration / SB GPP Port Configuration / SB Debug Configuration, " +
        "FM2+/AM1 NB Configuration / GFX Configuration / North Bridge / South Bridge / TDP Configuration, X79 System Agent Configuration / PCI Subsystem Settings / Trusted Computing / ME Subsystem / PCI Express Ports Configuration. " +
        "SubmenuRefs resolve by name in the Setup IFR (QIDs differ per board) and the enclosing SuppressIf scope is spliced out - the same structural unlock as uefi.unlock-hidden-menus, not the 0x46->0x47 byte flip that the Setup model cannot see. " +
        "Gate: UefiAmiAptio + 899407D7 Setup FFS + ec87d643 Setup varstore + an old-generation marker (AGESA string, SR5690ASetup varstore, UMA-in-Setup on an AMD image or old-style 'IOU2 - PCIe Port'), " +
        "refusing AMD CBS/PBS/AOD-era AM4/AM5, modern Intel (SocketIioConfig/PchSetup/CpuSetup/SaSetup), Intel Sandy/Ivy desktop microcode and SystemAccess-gated images. Mode=UnlockOnly and Mode=Apply both perform the same structural unhide; no values are changed.";
    public override ModRecipeCategory Category => ModRecipeCategory.Unlock;

    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;
    protected override string TargetLabel => "targeted Aptio IV chipset submenu(s)";
    protected override string RejectReason => OldAmdGates.Aptio4RejectReason;

    /// <summary>Names of the hidden chipset pages across the three chipset families (research §4 S1).</summary>
    private static readonly string[] TargetNames =
    [
        // AM3+ 990FX/970 + SB950
        "RD890 Configuration", "SB GEC Configuration", "SB GPP Port Configuration", "SB Debug Configuration",
        // FM2+ / AM1
        "NB Configuration", "GFX Configuration", "North Bridge", "South Bridge", "TDP Configuration",
        // X79 (LGA2011)
        "System Agent Configuration", "PCI Subsystem Settings", "Trusted Computing", "ME Subsystem", "PCI Express Ports Configuration",
    ];

    protected override bool Gate(IFirmwareImage image, UefiSetupModel setup) =>
        OldAmdGates.IsOldAptio4Generation(image, setup);

    /// <summary>
    /// One entry per target name. Several boards ship the same submenu twice (NB Configuration: hidden under
    /// Advanced + visible under North Bridge; System Agent Configuration: hidden + visible on X79) - keep the
    /// hidden/locked copy because that is the one whose SuppressIf scope needs the splice.
    /// </summary>
    protected override List<SetupQuestion> SelectTargets(UefiSetupModel setup)
    {
        var byName = new Dictionary<string, SetupQuestion>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var q in setup.AllQuestions)
        {
            if (q.Kind != SetupQuestionKind.SubmenuRef) continue;
            string name = q.Name.Trim();
            if (!TargetNames.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase))) continue;
            if (!byName.TryGetValue(name, out var cur))
            {
                byName[name] = q;
                order.Add(name);
                continue;
            }
            if (!RecipeSetupHelpers.IsHiddenOrLocked(cur) && RecipeSetupHelpers.IsHiddenOrLocked(q))
                byName[name] = q;
        }
        return order.Select(n => byName[n]).ToList();
    }

    protected override string? PostTargetsReject(UefiSetupModel setup, List<SetupQuestion> targets)
    {
        int hidden = targets.Count(RecipeSetupHelpers.IsHiddenOrLocked);
        return hidden == 0
            ? "All targeted chipset submenus are already visible/locked-open on this image - nothing to unhide (use uefi.unlock-hidden-menus for other suppressed items)."
            : null;
    }

    // SubmenuRef targets never resolve a value; the base class plans their unhide step itself.
    protected override TargetPlan PlanTarget(IFirmwareImage image, UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters) =>
        new([$"Unhide submenu '{q.Name.Trim()}' (menu visibility only)."]);

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) =>
    [
        "Unhide is a structural IFR SuppressIf splice per targeted SubmenuRef (equivalent to uefi.unlock-hidden-menus on these images); after applying, re-parse with `setup <out> search \"<menu>\"` to confirm Vis=Normal.",
        "Only the listed chipset submenus are touched; individual suppressed options inside them (e.g. Apm Master Mode, AMD Turbo CORE, CPU Bus Frequency) are handled by the S2/S3/S4 recipes or uefi.unlock-hidden-menus.",
    ];
}
