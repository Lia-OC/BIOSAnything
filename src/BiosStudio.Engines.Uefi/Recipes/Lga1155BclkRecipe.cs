using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series) base-clock tuning: the ASUS <c>BCLK/PEG Frequency</c> String text
/// field (OCMR+0x004 on Z77-V DELUXE, 80–300 MHz), <c>CPU bus speed : DRAM speed ratio mode</c> (OCMR+0x03A,
/// Auto/100:133/100:100), <c>BCLK Recovery</c> (OCMR+0x032), <c>Internal PLL Overvoltage</c> (Setup+0x835) and ASRock's
/// numeric <c>Host Clock Override (BCLK)</c> (Setup+0x2C1, 0.1 MHz units, 950..1500) — research/older-platforms-lga1155-x58-lga775.md §2.1, §4 S3.
/// <para>
/// LGA1155 has no <c>CPU Strap</c> 125/167 MHz selector (that is an LGA1150 knob): ASUS exposes a free-form BCLK text
/// field plus a 100:133 / 100:100 DRAM ratio selector. Every offset is read from <c>varRef</c>; option values resolve by
/// label TEXT. The BCLK String is unlock-only (a numeric <c>setup_var_cv</c> would corrupt it) — <c>--param Bclk=105.0</c>
/// emits an RU.efi text hint for ASUS and a clamped numeric write for ASRock. Mode=UnlockOnly by default; OCMR defaults are
/// never rewritten (StdDefaults dual-sync would corrupt unrelated Setup defaults).
/// </para>
/// </summary>
public sealed class Lga1155BclkRecipe : Lga1155RecipeBase
{
    private static readonly HashSet<string> StringBclkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BCLK/PEG Frequency", "BCLK/PCIE Frequency",
    };

    private static readonly HashSet<string> OneOfNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CPU bus speed : DRAM speed ratio mode", "BCLK Recovery", "Internal PLL Overvoltage",
    };

    private const string NumericBclkName = "Host Clock Override (BCLK)";

    public override string Id => "uefi.lga1155-bclk";
    public override string Name => "LGA1155 BCLK tune: BCLK/PEG Frequency, DRAM ratio mode, recovery, PLL OV";
    public override string Description =>
        "Unlocks and tunes the LGA1155 base-clock controls (Z68/P67/Z77/H61, AMI Aptio IV): ASUS 'BCLK/PEG Frequency' " +
        "(String text field, OCMR+0x004 on Z77-V DELUXE, 80–300 MHz; 'BCLK/PCIE Frequency' on Z68/P67), " +
        "'CPU bus speed : DRAM speed ratio mode' (Auto / 100:133 / 100:100, OCMR+0x03A), 'BCLK Recovery' (OCMR+0x032), " +
        "'Internal PLL Overvoltage' (Setup+0x835) and ASRock's numeric 'Host Clock Override (BCLK)' (Setup+0x2C1, 0.1 MHz units, " +
        "950..1500 = 95.0–150.0 MHz). Offsets are read from varRef; option values resolve by option TEXT. BCLK on ASUS is a String " +
        "field: unlock-only, with --param Bclk=105.0 emitting an RU.efi text hint (ASRock gets a clamped numeric write). " +
        "Mode=UnlockOnly (default) leaves ROM defaults alone (the OCMR varstore is not StdDefaults-safe); Mode=Apply rewrites " +
        "defaults only where the varstore is safe. Warning: BCLK >105 MHz is board/CPU dependent (≈103 stable / 105+ lottery).";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the BCLK controls and exports runtime commands (OCMR defaults are never rewritten); Apply also rewrites defaults where the varstore is StdDefaults-safe."),
        new("Bclk", "BCLK target (MHz)", "Leave", null,
            "Target base clock in MHz, e.g. 105.0. On ASUS the BCLK/PEG Frequency field is a String (unlock + RU.efi text hint only); on ASRock's numeric Host Clock Override the value is converted to 0.1 MHz units and clamped to the IFR range. Leave keeps the current value."),
        new("DramRatio", "CPU bus speed : DRAM speed ratio mode", "Leave", ["Leave", "Auto", "100:133", "100:100"],
            "Sets 'CPU bus speed : DRAM speed ratio mode' by option text; Leave keeps the ROM default (Auto)."),
        new("BclkRecovery", "BCLK Recovery", "Leave", ["Leave", "Auto", "Disabled", "Enabled"],
            "Sets 'BCLK Recovery' (ASUS Z77) by option text; Leave keeps the ROM default."),
        new("PllOvervoltage", "Internal PLL Overvoltage", "Leave", ["Leave", "Auto", "Enabled", "Disabled"],
            "Sets 'Internal PLL Overvoltage' by option text; Leave keeps the ROM default."),
    ];

    protected override string TargetLabel => "LGA1155 BCLK";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    private static bool IsTarget(SetupQuestion q)
    {
        string n = Lga1155Gates.CleanName(q.Name);
        if (StringBclkNames.Contains(n)) return q.Kind == SetupQuestionKind.String;
        if (OneOfNames.Contains(n)) return q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0;
        if (n.Equals(NumericBclkName, StringComparison.OrdinalIgnoreCase)) return q.Kind == SetupQuestionKind.Numeric;
        return false;
    }

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        // MSI Z77A-GD65 parses no BCLK item at all -> must stay N/A; require a real BCLK control, not just PLL OV.
        return setup.AllQuestions.Any(q => IsTarget(q) && (
            StringBclkNames.Contains(Lga1155Gates.CleanName(q.Name)) || q.Kind == SetupQuestionKind.Numeric));
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires a 'BCLK/PEG Frequency' / 'BCLK/PCIE Frequency' String or ASRock's numeric 'Host Clock Override (BCLK)'.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(IsTarget);

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        string n = Lga1155Gates.CleanName(q.Name);
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);
        string bclkRaw = RecipeSetupHelpers.GetParam(parameters, "Bclk", "Leave");

        if (q.Kind == SetupQuestionKind.String)
        {
            note = Lga1155Gates.IsLeave(bclkRaw) ? "e.g. 105.0 (80–300 MHz range)" : $"enter {bclkRaw} MHz in the BIOS text field (RU.efi)";
            target = new Lga1155Target(current, false);
            return true;
        }

        if (n.Equals(NumericBclkName, StringComparison.OrdinalIgnoreCase))
        {
            if (Lga1155Gates.IsLeave(bclkRaw)) { target = new Lga1155Target(current, false); return true; }
            decimal? mhz = Lga1155Gates.DecimalParam(parameters, "Bclk");
            if (mhz == null)
            {
                note = $"Bclk '{bclkRaw}' is not a number";
                target = new Lga1155Target(current, false);
                return true;
            }
            long requested = (long)Math.Round(mhz.Value * 10m, MidpointRounding.AwayFromZero); // 0.1 MHz units
            long value = Lga1155Gates.ClampToQuestion(q, requested);
            if (value != requested) note = $"{requested / 10.0:0.0} MHz clamped to {value / 10.0:0.0} MHz (IFR range)";
            target = new Lga1155Target(value, true);
            return true;
        }

        if (n.Equals("CPU bus speed : DRAM speed ratio mode", StringComparison.OrdinalIgnoreCase))
            return ResolveLabelTarget(q, parameters, "DramRatio", current, out target, out note);

        if (n.Equals("BCLK Recovery", StringComparison.OrdinalIgnoreCase))
            return ResolveLabelTarget(q, parameters, "BclkRecovery", current, out target, out note);

        // Internal PLL Overvoltage
        return ResolveLabelTarget(q, parameters, "PllOvervoltage", current, out target, out note);
    }

    private static bool ResolveLabelTarget(SetupQuestion q, IReadOnlyDictionary<string, string>? parameters, string key, long current,
        out Lga1155Target target, out string? note)
    {
        note = null;
        string want = RecipeSetupHelpers.GetParam(parameters, key, "Leave");
        if (Lga1155Gates.IsLeave(want)) { target = new Lga1155Target(current, false); return true; }
        if (Lga1155Gates.TryResolveLabel(q, want, out long v)) { target = new Lga1155Target(v, true); return true; }
        note = $"{Lga1155Gates.CleanName(q.Name)} has no '{want}' option";
        target = new Lga1155Target(current, false);
        return true;
    }

    protected override IEnumerable<string> ExtraRuntimeCommands(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, bool apply,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, "Bclk", "Leave");
        if (Lga1155Gates.IsLeave(raw)) yield break;
        foreach (var q in matches.Where(m => m.Kind == SetupQuestionKind.String))
            yield return $"{Lga1155Gates.CleanName(q.Name)}: RU.efi text — enter {raw} MHz in the BIOS text field (String field; no numeric setup_var_cv)";
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string At(SetupQuestion q) => $"{Lga1155Gates.StoreTag(q)}+0x{q.VarRef?.ByteOffset ?? 0:X3}";
        var parts = new List<string>();
        foreach (var q in matches.OrderBy(m => m.VarRefOrder()).ThenBy(m => Lga1155Gates.CleanName(m.Name)))
        {
            string n = Lga1155Gates.CleanName(q.Name);
            if (q.Kind == SetupQuestionKind.String)
                parts.Add($"{n} ({At(q)}, 80–300 MHz String)");
            else if (n.Equals(NumericBclkName, StringComparison.OrdinalIgnoreCase))
                parts.Add($"{n} ({At(q)}, Numeric 0.1 MHz units)");
            else
                parts.Add($"{n} ({At(q)})");
        }
        return $"Found {resolved} LGA1155 BCLK option(s): {string.Join("; ", parts)} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "BCLK >105 MHz is board/CPU dependent (≈103 stable / 105+ lottery); Sandy/Ivy Bridge ties the PCIe/DMI clocks " +
                     "to the base clock, so high BCLK can disturb SATA/PCIe/USB devices and needs a matching DRAM ratio.";
        yield return "ASUS 'BCLK/PEG Frequency' is a String text field (OCMR+0x004 on Z77-V DELUXE): unlock only — type the value in BIOS " +
                     "Setup or with RU.efi; --param Bclk=105.0 emits the RU.efi text hint instead of a numeric write. ASRock's numeric " +
                     "'Host Clock Override (BCLK)' is written in 0.1 MHz units (1050 = 105.0 MHz) and clamped to its IFR range.";
        yield return "Mode=UnlockOnly leaves every ROM default unchanged. A failed BCLK (no POST) is recovered with Clear CMOS.";
    }
}

internal static class Lga1155QuestionOrder
{
    /// <summary>Sort key: varstore rank (OCMR before Setup) then offset, so previews list mixed-varstore items predictably.</summary>
    public static int VarRefOrder(this SetupQuestion q) =>
        (Lga1155Gates.InOcmr(q) ? 0 : 0x10000) + (q.VarRef?.ByteOffset ?? 0);
}
