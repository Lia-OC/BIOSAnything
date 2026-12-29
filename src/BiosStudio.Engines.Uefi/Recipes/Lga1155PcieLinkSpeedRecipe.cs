using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Ivy Bridge / Z77) PCI Express link-speed control: <c>PCIEX16_1/2/3 Link Speed</c> OneOfs
/// (Auto/Gen1/Gen2/Gen3, Setup+0x24D..+0x24F on Z77-V DELUXE), <c>PEG3 - Gen X</c> (Setup+0x250) and
/// <c>Gen3 Equalization</c> (Setup+0x1D8); ASRock Z77 Extreme4 spells the slots <c>PCIE2 Link Speed</c> /
/// <c>PCIE3 Link Speed</c> (Setup+0x217/+0x218) (research/older-platforms-lga1155-x58-lga775.md §1.4, §4 S10).
/// <para>
/// Gate: LGA1155 + at least one real link-speed slot selector. Z68 / P67 / MSI boards expose only
/// <c>PEG3 - Gen X</c> (no per-slot link-speed OneOf) and are rejected (N/A). Offsets are read from <c>varRef</c>;
/// option values resolve by label TEXT. Mode=Apply (default) rewrites the Setup-varstore defaults for the slots you
/// name (all controls live in the main Setup varstore, which is StdDefaults-safe); Mode=UnlockOnly only unhides and
/// exports runtime commands. Warning class: Info.
/// </para>
/// </summary>
public sealed class Lga1155PcieLinkSpeedRecipe : Lga1155RecipeBase
{
    private static readonly Regex SlotRegex = new(@"^(?:PCIEX16_([1-3])|PCIE([23])) Link Speed$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.lga1155-pcie-link-speed";
    public override string Name => "LGA1155 PCIe link speed: PCIEX16_1/2/3, PEG3 - Gen X, Gen3 Equalization";
    public override string Description =>
        "Forces the LGA1155 PCI Express link speed per slot (Z77, AMI Aptio IV): 'PCIEX16_1/2/3 Link Speed' OneOfs " +
        "(Auto/Gen1/Gen2/Gen3, Setup+0x24D/+0x24E/+0x24F on Z77-V DELUXE — each appears twice in Main + NB PCIe Configuration), " +
        "'PEG3 - Gen X' (Auto/Gen1/Gen2, Setup+0x250) and 'Gen3 Equalization' (Setup+0x1D8), plus ASRock Z77 Extreme4's " +
        "'PCIE2/PCIE3 Link Speed' (Setup+0x217/+0x218, Auto/Gen1/Gen2/Gen3) and 'PEG3 - Gen X' + 'Gen3 Equalization'. Offsets are read " +
        "from varRef and values resolve by option TEXT (--param Slot1=Gen3 / Slot2=Gen2 / Slot3=Gen1 / Peg3=Gen2 / Gen3Eq=Enabled). " +
        "Mode=Apply (default) rewrites the Setup-varstore Optimal & Failsafe defaults; Mode=UnlockOnly only unhides and exports " +
        "setup_var_cv commands. Z68/P67/MSI boards have no per-slot link-speed selector and stay N/A. Warning: Gen3 needs an Ivy Bridge " +
        "CPU and a Gen3-capable card; forcing it on Gen2 hardware can stop the link from training (Clear CMOS recovers).";
    public override ModRecipeCategory Category => ModRecipeCategory.HardwareSupport;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "Apply", ApplyModes,
            "Apply (default) sets the target ROM defaults and unlocks visibility; UnlockOnly only unhides the options and exports runtime commands."),
        new("Slot1", "PCIEX16_1 Link Speed", "Leave", ["Leave", "Auto", "Gen1", "Gen2", "Gen3"],
            "Link speed for slot 1 ('PCIEX16_1 Link Speed'); Leave keeps the ROM default (Auto)."),
        new("Slot2", "PCIEX16_2 / PCIE2 Link Speed", "Leave", ["Leave", "Auto", "Gen1", "Gen2", "Gen3"],
            "Link speed for slot 2 ('PCIEX16_2 Link Speed' on ASUS, 'PCIE2 Link Speed' on ASRock); Leave keeps the ROM default."),
        new("Slot3", "PCIEX16_3 / PCIE3 Link Speed", "Leave", ["Leave", "Auto", "Gen1", "Gen2", "Gen3"],
            "Link speed for slot 3 ('PCIEX16_3 Link Speed' on ASUS, 'PCIE3 Link Speed' on ASRock); Leave keeps the ROM default."),
        new("Peg3", "PEG3 - Gen X", "Leave", ["Leave", "Auto", "Gen1", "Gen2", "Gen3"],
            "Sets 'PEG3 - Gen X' by option text (Auto/Gen1/Gen2 are offered; Gen3 is rejected with a note when absent); Leave keeps the ROM default."),
        new("Gen3Eq", "Gen3 Equalization", "Leave", ["Leave", "Enabled", "Disabled"],
            "Sets 'Gen3 Equalization' by option text; Leave keeps the ROM default."),
    ];

    protected override string TargetLabel => "LGA1155 PCIe link speed";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    private static bool IsSlotSelector(SetupQuestion q) =>
        q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0 && SlotRegex.IsMatch(Lga1155Gates.CleanName(q.Name));

    private static bool IsTarget(SetupQuestion q)
    {
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0) return false;
        string n = Lga1155Gates.CleanName(q.Name);
        return SlotRegex.IsMatch(n)
            || n.Equals("PEG3 - Gen X", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Gen3 Equalization", StringComparison.OrdinalIgnoreCase);
    }

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        // Z68/P67/MSI expose only 'PEG3 - Gen X' — that is not a per-slot link-speed selector, so stay N/A.
        return setup.AllQuestions.Any(IsSlotSelector);
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires a per-slot 'PCIEX16_n Link Speed' / 'PCIE2/PCIE3 Link Speed' selector (Z68/P67/MSI only have 'PEG3 - Gen X').";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(IsTarget);

    /// <summary>
    /// Twin HII copies of a slot selector share varstore+offset but not always the option list: the Main copy lists
    /// Auto/Gen1/Gen2/Gen3 while the NB PCIe Configuration copy can offer only Auto/Gen1/Gen2. Both copies are unlocked by
    /// the plan (they are part of FindMatches), but only the richest copy carries the value / runtime write — otherwise the
    /// plan would emit two conflicting writes to the same offset.
    /// </summary>
    private static bool IsSecondaryTwin(UefiSetupModel setup, SetupQuestion q)
    {
        if (q.VarRef == null) return false;
        string name = Lga1155Gates.CleanName(q.Name);
        int max = setup.AllQuestions
            .Where(o => IsTarget(o) && o.VarRef != null
                && Lga1155Gates.CleanName(o.Name).Equals(name, StringComparison.OrdinalIgnoreCase)
                && o.VarRef.VarStoreId == q.VarRef.VarStoreId && o.VarRef.ByteOffset == q.VarRef.ByteOffset)
            .Select(o => o.Options.Count)
            .DefaultIfEmpty(q.Options.Count)
            .Max();
        return q.Options.Count < max;
    }

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        string n = Lga1155Gates.CleanName(q.Name);
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);
        if (IsSecondaryTwin(setup, q))
            return false; // unlocked via FindMatches, never given a value / runtime write

        string key;
        var m = SlotRegex.Match(n);
        if (m.Success)
        {
            string num = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            key = $"Slot{num}";
        }
        else if (n.Equals("PEG3 - Gen X", StringComparison.OrdinalIgnoreCase))
            key = "Peg3";
        else
            key = "Gen3Eq";

        string want = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (Lga1155Gates.IsLeave(want)) { target = new Lga1155Target(current, false); return true; }
        if (Lga1155Gates.TryResolveLabel(q, want, out long v)) { target = new Lga1155Target(v, true); return true; }
        note = $"{n} has no '{want}' option (offers {string.Join("/", q.Options.Select(o => Lga1155Gates.NormalizeLabel(o.Text)))})";
        target = new Lga1155Target(current, false);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string Off(SetupQuestion q) => $"{Lga1155Gates.StoreTag(q)}+0x{q.VarRef?.ByteOffset ?? 0:X2}";
        var slots = matches.Where(IsSlotSelector).OrderBy(q => q.VarRef?.ByteOffset ?? 0).ToList();
        var others = new List<string>();
        if (matches.Any(q => Lga1155Gates.CleanName(q.Name).Equals("PEG3 - Gen X", StringComparison.OrdinalIgnoreCase)))
            others.Add($"PEG3 - Gen X ({Off(matches.First(q => Lga1155Gates.CleanName(q.Name).Equals("PEG3 - Gen X", StringComparison.OrdinalIgnoreCase)))})");
        if (matches.Any(q => Lga1155Gates.CleanName(q.Name).Equals("Gen3 Equalization", StringComparison.OrdinalIgnoreCase)))
            others.Add($"Gen3 Equalization ({Off(matches.First(q => Lga1155Gates.CleanName(q.Name).Equals("Gen3 Equalization", StringComparison.OrdinalIgnoreCase)))})");

        string slotText = slots.Count > 0
            ? $"{slots.Count} link-speed slot(s) ({Off(slots[0])}..+0x{slots[^1].VarRef?.ByteOffset ?? 0:X})"
            : "0 link-speed slot(s)";
        string tail = others.Count > 0 ? $" + {string.Join(" + ", others)}" : "";
        return $"Found {resolved} LGA1155 PCIe link-speed option(s): {slotText}{tail} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "Gen3 (8 GT/s) requires an Ivy Bridge CPU AND a Gen3-capable add-in card on the slot; Sandy Bridge is Gen2-only. " +
                     "Forcing Gen3 on Gen2 hardware can stop the link from training (Clear CMOS recovers). Gen1/Gen2 are useful to " +
                     "stabilise risers, capture cards or long PCIe extenders.";
        yield return "Each PCIEX16_n Link Speed appears twice in the Z77-V DELUXE IFR (Main + NB PCIe Configuration) at the same Setup " +
                     "offset: both HII copies are unlocked and share one default write. 'PEG3 - Gen X' only offers Auto/Gen1/Gen2 — a " +
                     "Gen3 request is rejected with a note.";
        yield return "Link speed is a per-slot setup value only; no PCIe bifurcation option exists on LGA1155. ASPM stays in uefi.pcie-aspm-mmio.";
    }
}
