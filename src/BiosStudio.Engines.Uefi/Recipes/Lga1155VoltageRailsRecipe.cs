using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series) voltage-rail unlock: the ASUS String rails that
/// <c>uefi.dram-voltage-unlock</c> does not touch — <c>VCCSA Voltage</c> (OCMR+0x0C2 on Z77-V DELUXE),
/// <c>VCCIO Voltage</c> (+0x0EC), <c>CPU PLL Voltage</c> (+0x116), <c>PCH Voltage</c> (+0x140) and the four
/// <c>DRAM DATA/CTRL REF Voltage on CHA/CHB</c> fields (+0x194/+0x1BE/+0x1E8/+0x212) — plus the ASRock / MSI
/// explicit-voltage OneOf lists (<c>VCCSA Voltage</c>, <c>PCH Voltage</c>, <c>CPU PLL Voltage</c>;
/// <c>System Agent Voltage(SA)</c>, <c>CPU I/O Voltage</c>) (research/older-platforms-lga1155-x58-lga775.md §1.4, §4 S8).
/// <para>
/// DRAM Voltage itself stays in the existing <c>uefi.dram-voltage-unlock</c> recipe. Offsets are read from
/// <c>varRef</c>; hardware-monitor <c>SetupHWMOneof</c> rows are ignored. Mode=UnlockOnly (default) unhides the rails
/// (String rails are unlock-only — a numeric write would corrupt the text; OneOf rails keep their current value and
/// export a setup_var_cv command). Risk class: Info.
/// </para>
/// </summary>
public sealed class Lga1155VoltageRailsRecipe : Lga1155RecipeBase
{
    private static readonly HashSet<string> RailNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "VCCSA Voltage", "VCCIO Voltage", "CPU PLL Voltage", "PCH Voltage",
        "DRAM DATA REF Voltage on CHA", "DRAM DATA REF Voltage on CHB",
        "DRAM CTRL REF Voltage on CHA", "DRAM CTRL REF Voltage on CHB",
        // MSI Z77A-GD65 names the equivalent rails after the CPU-side signal names.
        "System Agent Voltage(SA)", "CPU I/O Voltage",
    };

    public override string Id => "uefi.lga1155-voltage-rails";
    public override string Name => "LGA1155 voltage rails unlock: VCCSA, VCCIO, CPU PLL, PCH, DRAM REF";
    public override string Description =>
        "Unlocks the LGA1155 voltage rails that uefi.dram-voltage-unlock does not touch (Z68/P67/Z77/H61, AMI Aptio IV): " +
        "ASUS String rails 'VCCSA Voltage' (OCMR+0x0C2 on Z77-V DELUXE), 'VCCIO Voltage' (+0x0EC), 'CPU PLL Voltage' (+0x116), " +
        "'PCH Voltage' (+0x140) and 'DRAM DATA REF Voltage on CHA/CHB' + 'DRAM CTRL REF Voltage on CHA/CHB' (+0x194/+0x1BE/+0x1E8/+0x212), " +
        "plus ASRock's explicit-voltage OneOf lists ('VCCSA Voltage' Setup+0x2E5, 'PCH Voltage' +0x265, 'CPU PLL Voltage' +0x266) and " +
        "MSI Z77A-GD65's 'CPU PLL Voltage' +0x466, 'System Agent Voltage(SA)' +0x460, 'CPU I/O Voltage' +0x463. Offsets come from " +
        "varRef; hardware-monitor SetupHWMOneof rows are excluded. String rails are unlock-only (a numeric setup_var_cv would corrupt " +
        "the text field — edit the value in BIOS Setup or with RU.efi); OneOf rails keep their current value and export a runtime " +
        "command. DRAM Voltage itself stays in uefi.dram-voltage-unlock.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the voltage rails and exports runtime commands; Apply is accepted but the rails keep their current values (unlock-only recipe)."),
    ];

    protected override string TargetLabel => "LGA1155 voltage rail";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Info;

    private static bool IsHwm(SetupQuestion q) =>
        q.VarRef != null && q.VarRef.VarStoreName.Contains("HWM", StringComparison.OrdinalIgnoreCase);

    private static bool IsTarget(SetupQuestion q)
    {
        if (q.Kind is not (SetupQuestionKind.String or SetupQuestionKind.OneOf)) return false;
        if (q.Kind == SetupQuestionKind.OneOf && q.Options.Count == 0) return false;
        if (IsHwm(q)) return false;
        return RailNames.Contains(Lga1155Gates.CleanName(q.Name));
    }

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        return setup.AllQuestions.Count(IsTarget) >= 2;
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires VCCSA/VCCIO/CPU PLL/PCH/DRAM-REF voltage rails in the Setup IFR.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(IsTarget);

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);
        if (q.Kind == SetupQuestionKind.String)
            note = "e.g. 1.05000V — edit this text field in BIOS Setup or with RU.efi";
        target = new Lga1155Target(current, false); // unlock-only recipe: rail values are never changed
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string At(SetupQuestion q) => $"{Lga1155Gates.StoreTag(q)}+0x{q.VarRef?.ByteOffset ?? 0:X}";
        int strings = matches.Count(q => q.Kind == SetupQuestionKind.String);
        int oneofs = matches.Count - strings;
        string what = strings > 0 && oneofs > 0 ? $"{strings} String + {oneofs} OneOf rail(s)"
            : strings > 0 ? $"{strings} String rail(s)"
            : $"{oneofs} OneOf rail(s)";
        var parts = matches.OrderBy(m => m.VarRefOrder()).Select(q => $"{Lga1155Gates.CleanName(q.Name)} ({At(q)})");
        return $"Found {resolved} LGA1155 voltage rail(s): {what} — {string.Join(", ", parts)} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "ASUS stores these rails as String text fields (VCCSA/VCCIO/CPU PLL/PCH/DRAM DATA+CTRL REF, e.g. OCMR+0x0C2..+0x212 " +
                     "on Z77-V DELUXE): this recipe unlocks them only — a numeric setup_var_cv write would overwrite the first byte of the " +
                     "text field. Type the voltage in BIOS Setup or with RU.efi.";
        yield return "ASRock / MSI expose explicit-voltage OneOf lists instead (e.g. ASRock VCCSA 0.925V..1.200V, PCH 0.780V.., CPU PLL 1.586V..; " +
                     "MSI CPU PLL +0x466, System Agent Voltage(SA) +0x460, CPU I/O Voltage +0x463): the recipe unlocks them and exports the " +
                     "current-value setup_var_cv command, then pick the voltage in BIOS Setup. Raising rails increases VRM/CPU heat.";
        yield return "DRAM Voltage stays in uefi.dram-voltage-unlock; this recipe covers the other rails only. Mode=UnlockOnly leaves every ROM default unchanged.";
    }
}
