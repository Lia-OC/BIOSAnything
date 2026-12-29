using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series) Vcore mode: the ASUS <c>CPU Voltage</c> OneOf
/// (Manual Mode=1 / Offset Mode=2 @OCMR+0x042 on Z77-V DELUXE), <c>Offset Mode Sign</c> (+=0 / –=1 @OCMR+0x043),
/// the <c>CPU % MODE % Voltage</c> String offset field (@OCMR+0x044, 0.0025 V increment) and the iGPU twins
/// (<c>iGPU Voltage</c> @+0x24A, <c>iGPU Offset Mode Sign</c> @+0x24B, <c>iGPU % MODE % Voltage</c> @+0x24C);
/// ASRock's <c>CPU Voltage</c> OneOf (Auto / Offset Mode / Fixed Mode @Setup+0x02A).
/// (research/older-platforms-lga1155-x58-lga775.md §1.4, §4 S4).
/// <para>
/// All offsets are read from <c>varRef</c>; option values resolve by label TEXT. Mode=UnlockOnly (default) exports
/// <c>setup_var_cv VARSTORE_OCMR_SETTINGS_NAME:0x42 0x1 0x2</c> (Offset Mode) and <c>:0x43</c> (sign) plus the unlock for
/// the String offset fields. The OCMR varstore is not on the engine's aux-varstore list, so its ROM defaults are never
/// rewritten (AMI StdDefaults dual-sync would corrupt unrelated Setup defaults). MSI Z77A-GD65 has no by-name match
/// (<c>CPU Core Voltage</c> is a different control) and stays N/A.
/// </para>
/// </summary>
public sealed class Lga1155VcoreOffsetRecipe : Lga1155RecipeBase
{
    private static readonly string[] CpuOffsetStrings = ["CPU % MODE % Voltage", "CPU Offset Voltage", "CPU Offset Mode Voltage"];
    private static readonly string[] IgpuOffsetStrings = ["iGPU % MODE % Voltage", "iGPU Offset Voltage", "iGPU Offset Mode Voltage"];

    public override string Id => "uefi.lga1155-vcore-offset";
    public override string Name => "LGA1155 Vcore offset: CPU Voltage mode, sign and offset field (+ iGPU)";
    public override string Description =>
        "Exposes and tunes the LGA1155 Vcore offset path (Z68/P67/Z77/H61, AMI Aptio IV): 'CPU Voltage' mode OneOf " +
        "(Manual Mode / Offset Mode on ASUS, OCMR+0x042 Z77-V DELUXE; Auto / Offset Mode / Fixed Mode on ASRock Setup+0x02A), " +
        "'Offset Mode Sign' (+ / –, OCMR+0x043), the 'CPU % MODE % Voltage' String offset field (OCMR+0x044, min/max/step from the " +
        "IFR help, 0.0025 V on Z77) and the iGPU twins ('iGPU Voltage', 'iGPU Offset Mode Sign', 'iGPU % MODE % Voltage', " +
        "OCMR+0x24A..+0x24C; Z68/P67 +0x39..+0x3B and 'iGPU Offset Voltage' +0x213). Offsets are read from varRef, values resolve " +
        "by option TEXT. Mode=UnlockOnly (default) exports setup_var_cv runtime commands (e.g. OCMR:0x42 0x1 0x2 = Offset Mode, " +
        "OCMR:0x43 0x1 0x0 = '+') and never rewrites the OCMR ROM defaults (not StdDefaults-safe); String fields are unlock-only. " +
        "MSI Z77A-GD65's 'CPU Core Voltage' is not matched (0 by name) and stays N/A.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides the controls and exports runtime commands; the OCMR varstore defaults are never rewritten because the AMI StdDefaults dual-sync record is Setup-layout."),
        new("VcoreMode", "CPU Voltage mode", "Offset", ["Leave", "Offset", "Manual", "Auto"],
            "CPU Voltage mode by option text: Offset = 'Offset Mode' (default), Manual = 'Manual Mode' (or 'Fixed Mode' on ASRock), Auto = 'Auto'. Leave keeps the ROM default."),
        new("Sign", "Offset Mode Sign", "Leave", ["Leave", "+", "-"],
            "Offset Mode Sign: '+' or '-' by option text; Leave keeps the ROM default."),
        new("IgpuMode", "iGPU Voltage mode", "Leave", ["Leave", "Offset", "Manual", "Auto"],
            "iGPU Voltage mode (same labels as VcoreMode); Leave keeps the ROM default."),
        new("IgpuSign", "iGPU Offset Mode Sign", "Leave", ["Leave", "+", "-"],
            "iGPU Offset Mode Sign: '+' or '-' by option text; Leave keeps the ROM default."),
    ];

    protected override string TargetLabel => "LGA1155 Vcore offset";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    private static bool IsHwm(SetupQuestion q) =>
        q.VarRef != null && (q.VarRef.VarStoreName.Contains("HWM", StringComparison.OrdinalIgnoreCase));

    private static bool IsModeOneOf(SetupQuestion q, string name)
    {
        if (q.Kind != SetupQuestionKind.OneOf || q.Options.Count == 0 || IsHwm(q)) return false;
        if (!Lga1155Gates.CleanName(q.Name).Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
        return q.Options.Any(o => Lga1155Gates.NormalizeLabel(o.Text).Contains("Offset", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSignOneOf(SetupQuestion q, string name) =>
        q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0 && !IsHwm(q)
        && Lga1155Gates.CleanName(q.Name).Equals(name, StringComparison.OrdinalIgnoreCase)
        && q.Options.Any(o => Lga1155Gates.NormalizeLabel(o.Text) == "+")
        && q.Options.Any(o => Lga1155Gates.NormalizeLabel(o.Text) == "-");

    private static bool IsOffsetString(SetupQuestion q, string[] names)
    {
        if (q.Kind != SetupQuestionKind.String || IsHwm(q)) return false;
        string n = Lga1155Gates.CleanName(q.Name);
        return names.Any(x => n.Equals(x, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTarget(SetupQuestion q) =>
        IsModeOneOf(q, "CPU Voltage") || IsSignOneOf(q, "Offset Mode Sign") || IsOffsetString(q, CpuOffsetStrings)
        || IsModeOneOf(q, "iGPU Voltage") || IsSignOneOf(q, "iGPU Offset Mode Sign") || IsOffsetString(q, IgpuOffsetStrings);

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        return setup.AllQuestions.Any(q => IsModeOneOf(q, "CPU Voltage"));
    }

    protected override string PlatformRejectReason =>
        Lga1155Gates.GateRejectReason + " Requires a 'CPU Voltage' OneOf that offers an Offset Mode option.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters) =>
        setup.AllQuestions.Where(IsTarget);

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1155Target target, out string? note)
    {
        target = default;
        note = null;
        string n = Lga1155Gates.CleanName(q.Name);
        long current = q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0);

        if (q.Kind == SetupQuestionKind.String)
        {
            note = n.Contains("iGPU", StringComparison.OrdinalIgnoreCase)
                ? "iGPU offset text field (e.g. +0.050V; step in IFR help) — BIOS Setup / RU.efi"
                : "CPU offset text field (e.g. +0.050V; 0.0025 V step) — BIOS Setup / RU.efi";
            target = new Lga1155Target(current, false);
            return true;
        }

        bool igpu = n.Contains("iGPU", StringComparison.OrdinalIgnoreCase);
        if (IsModeOneOf(q, igpu ? "iGPU Voltage" : "CPU Voltage"))
        {
            string want = RecipeSetupHelpers.GetParam(parameters, igpu ? "IgpuMode" : "VcoreMode", igpu ? "Leave" : "Offset");
            if (Lga1155Gates.IsLeave(want)) { target = new Lga1155Target(current, false); return true; }
            string[] labels = want.ToUpperInvariant() switch
            {
                "OFFSET" => ["Offset Mode", "Offset"],
                "MANUAL" => ["Manual Mode", "Manual", "Fixed Mode"],
                "AUTO" => ["Auto"],
                _ => [want],
            };
            if (Lga1155Gates.TryResolveLabelAny(q, out long mv, labels)) { target = new Lga1155Target(mv, true); return true; }
            note = $"this selector has no '{want}' mode option";
            target = new Lga1155Target(current, false);
            return true;
        }

        // Offset Mode Sign (CPU or iGPU)
        string sign = RecipeSetupHelpers.GetParam(parameters, igpu ? "IgpuSign" : "Sign", "Leave");
        if (Lga1155Gates.IsLeave(sign)) { target = new Lga1155Target(current, false); return true; }
        string signLabel = sign.Trim() switch
        {
            "+" or "Plus" => "+",
            "-" or "Minus" => "-",
            _ => sign.Trim(),
        };
        if (Lga1155Gates.TryResolveLabel(q, signLabel, out long sv)) { target = new Lga1155Target(sv, true); return true; }
        note = $"this selector has no '{sign}' option";
        target = new Lga1155Target(current, false);
        return true;
    }

    private static string Friendly(SetupQuestion q)
    {
        string n = Lga1155Gates.CleanName(q.Name);
        if (n.Equals("CPU % MODE % Voltage", StringComparison.OrdinalIgnoreCase)) return "CPU Offset Voltage";
        if (n.Equals("iGPU % MODE % Voltage", StringComparison.OrdinalIgnoreCase)) return "iGPU Offset Voltage";
        return n;
    }

    protected override string DescribeMatch(SetupQuestion q) => Friendly(q);

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        string At(SetupQuestion q) => $"{Lga1155Gates.StoreTag(q)}+0x{q.VarRef?.ByteOffset ?? 0:X2}";
        var parts = new List<string>();
        foreach (var q in matches.OrderBy(m => m.VarRef?.ByteOffset ?? 0))
        {
            string n = Friendly(q);
            if (q.Kind == SetupQuestionKind.String)
            {
                string step = n.Contains("iGPU", StringComparison.OrdinalIgnoreCase) ? "IFR step" : "0.0025 V step";
                parts.Add($"{n} String ({At(q)}, {step})");
                continue;
            }
            TryResolve(setup, q, false, parameters, out Lga1155Target t, out _);
            parts.Add($"{n} ({At(q)}) -> {Lga1155Gates.DescribeValue(q, t.Value)}={t.Value}");
        }
        return $"Found {resolved} LGA1155 Vcore offset option(s): {string.Join(", ", parts)} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "Offset Mode applies a signed delta to the CPU's requested voltage: Offset Mode=2 at OCMR+0x042 and the sign at " +
                     "OCMR+0x043 take effect after the offset String field is set (0.0025 V increments on Z77). A large positive offset can " +
                     "overheat or damage the CPU — increase in small steps and validate with stress testing.";
        yield return "The offset String field ('CPU % MODE % Voltage' / 'iGPU % MODE % Voltage') is unlock-only: a numeric setup_var_cv " +
                     "write would corrupt the text; enter the value in BIOS Setup or with RU.efi.";
        yield return "Mode=UnlockOnly leaves every ROM default unchanged. The OCMR varstore (C05FBA7D) is not StdDefaults-safe, so its " +
                     "defaults are never rewritten even in Mode=Apply; use the exported runtime commands.";
    }
}
