using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R4 — Intel DRAM voltage preset (research/memory-oc-recipe-pack-2026-12-28.md §3 R4): <c>DRAM VDD</c> /
/// <c>DRAM VDDQ</c> / <c>DRAM VPP</c> in mV plus the <c>High DRAM Voltage Mode</c> PMIC gate, on Intel desktop
/// DDR5 (Z690/Z790/Z890) and DDR4 (Z390–Z590).
/// <para>
/// Anchors: ASUS OCMR String+Numeric twins <c>DRAM VDD Voltage</c> / <c>DRAM VDDQ Voltage</c> (w16 0..65535, repeated on
/// Extreme Tweaker and Advanced Memory Voltages) and <c>DRAM VPP Voltage</c>, SaSetup <c>Memory Voltage</c> /
/// <c>Memory Voltage VDD</c> / <c>Memory Voltage VDDQ</c> / <c>Memory Voltage VPP</c> (w16, step 5 mV), MSI Setup
/// <c>DRAM Voltage</c> / <c>DRAM VDDQ Voltage</c> / <c>DRAM VPP Voltage</c>, and the DDR4 SaSetup <c>Memory Voltage</c>
/// OneOf with volt labels ("1.10 Volts" = 1100, "1.45 Volts" = 1450, ceiling 1650). String twins are unlock-only; the
/// Numeric twin carries the value.
/// </para>
/// <para>
/// Never matched: PMIC0..3 per-DIMM rails, <c>DRAM Voltage Boost</c>, <c>Pmic Vddq Level</c>, the <c>Eventual DRAM
/// Voltage</c> read-back, the XMP User Profile DIMMA1..B2 tables (G7) and the hardware-monitor <c>DRAM Voltage</c>
/// OneOf (Ignore/Monitor/N/A). <c>DRAM Voltage Mode</c> (MSI Link/Unlink) is unlocked but never written.
/// </para>
/// <para>
/// Values below 1100 mV are refused; a value above 1435 mV (the PMIC secure-mode clamp) needs
/// <c>AllowHighVoltage=true</c> and the gate set to Enabled. Default Mode=UnlockOnly; Apply with a value is Danger.
/// </para>
/// </summary>
public sealed class MemOcIntelDramVoltageRecipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(DRAM VDD Voltage|DRAM VDDQ Voltage|DRAM VPP Voltage|DRAM Voltage|DRAM Voltage Mode|Memory Voltage" +
        @"|Memory Voltage VDD|Memory Voltage VDDQ|Memory Voltage VPP|High DRAM Voltage Mode)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const long MinMv = 1100;
    private const long HighClampMv = 1435;

    public override string Id => "uefi.intel-dram-voltage-preset";
    public override string Name => "Intel DRAM voltage preset (VDD / VDDQ / VPP mV + High DRAM Voltage Mode gate)";
    public override string Description =>
        "Sets the Intel desktop DIMM rails in mV - DRAM VDD, DRAM VDDQ, DRAM VPP - and hands the High DRAM Voltage " +
        "Mode PMIC gate: Preset=Jedec (1100/1100/1800 mV), Daily (1350/1350/1800), Oc (1450/1450/1800) or explicit " +
        "VddMv / VddqMv / VppMv. Covers the ASUS OCMR String+Numeric twins (DRAM VDD Voltage OCMR+0x1BE w16, VDDQ " +
        "+0x1C0, VPP +0x1CB, on Extreme Tweaker and Advanced Memory Voltages), the SaSetup Memory Voltage / Memory " +
        "Voltage VDD / VDDQ / VPP defaults (step 5 mV), MSI Setup DRAM Voltage / DRAM VDDQ / DRAM VPP (step 5 mV) and, " +
        "on DDR4 Z390-Z590, the SaSetup Memory Voltage OneOf (volt labels 1.10 Volts .. 1.65 Volts) plus the DRAM " +
        "Voltage String unlock. Values below 1100 mV are refused; above 1435 mV (PMIC secure-mode clamp) needs " +
        "AllowHighVoltage=true and sets High DRAM Voltage Mode=Enabled (Auto mode does that only when needed). String " +
        "twins, DRAM Voltage Mode (Link/Unlink), DRAM Voltage Boost, Pmic Vddq Level, PMIC0..3 rails, the Eventual DRAM " +
        "Voltage read-back and the XMP profile tables are never written. UnlockOnly (default) exports runtime " +
        "commands; Apply with a value is Danger.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the rail controls and exports runtime commands for the requested mV; Apply also writes them into the Optimal/Failsafe defaults (Danger with a value)."),
        new("Preset", "Voltage preset", "Keep", ["Keep", "Jedec", "Daily", "Oc"],
            "Jedec = VDD 1100 / VDDQ 1100 / VPP 1800 mV; Daily = 1350/1350/1800; Oc = 1450/1450/1800 (lowest rung of the 1.45-<1.52 V air band). Keep = no write."),
        new("VddMv", "DRAM VDD (mV)", "Keep", null, "Explicit DRAM VDD in mV (>= 1100); overrides Preset. Clamped to the field's IFR max and aligned to its step (5 mV on MSI / SaSetup)."),
        new("VddqMv", "DRAM VDDQ (mV)", "Keep", null, "Explicit DRAM VDDQ in mV (>= 1100); overrides Preset."),
        new("VppMv", "DRAM VPP (mV)", "Keep", null, "Explicit DRAM VPP in mV (>= 1100; 1800 is JEDEC nominal - bench use only); overrides Preset."),
        new("HighVoltageGate", "High DRAM Voltage Mode", "Auto", ["Auto", "Enabled", "Disabled"],
            "Auto = set High DRAM Voltage Mode=Enabled only when a rail value above 1435 mV is requested; Enabled / Disabled write that label explicitly."),
        new("AllowHighVoltage", "Allow > 1435 mV", "false", ["false", "true"],
            "Must be true for any DRAM VDD / VDDQ value above 1435 mV (PMIC secure-mode clamp). VPP is nominal 1800 mV and is not held to this gate. The gate is a capability, not a recommendation."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel DRAM voltage rail";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsIntelDesktop(image, setup) && MemOcGates.HasIntelDdr4OrDdr5Signal(image, setup);
    protected override string PlatformRejectReason =>
        "Intel desktop DDR4/DDR5 DRAM rails only (not DDR3 boards such as H61/Z77; not AMD - AM5 rails belong to the AM5 rail recipe - not X299/W790/C621 HEDT/Purley and not an OEM laptop).";

    /// <summary>Content gate: require a real rail anchor (a numeric rail or a volt-label OneOf), so a bare "DRAM Voltage" String / monitor item cannot make the recipe READY.</summary>
    protected override string? RejectMatches(IReadOnlyList<SetupQuestion> matches)
    {
        bool rail = matches.Any(q =>
            q.Kind == SetupQuestionKind.Numeric
            || (q.Kind == SetupQuestionKind.OneOf && MemOcGates.HasVoltLabels(q)));
        return rail ? null : "No editable DRAM rail anchor (numeric DRAM VDD/VDDQ/VPP or volt-label Memory Voltage) found on this board.";
    }

    protected override string KnobKey(string n) => n.ToLowerInvariant() switch
    {
        "dram vdd voltage" or "memory voltage" or "memory voltage vdd" or "dram voltage" => "DRAM VDD",
        "dram vddq voltage" or "memory voltage vddq" => "DRAM VDDQ",
        "dram vpp voltage" or "memory voltage vpp" => "DRAM VPP",
        "high dram voltage mode" => "High DRAM Voltage Mode",
        "dram voltage mode" => "DRAM Voltage Mode",
        _ => n,
    };

    private sealed record Requested(long? Vdd, long? Vddq, long? Vpp, string Gate, bool AllowHigh, string? Note);

    private static Requested Read(IReadOnlyDictionary<string, string>? parameters)
    {
        string preset = RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep").Trim();
        (long? vdd, long? vddq, long? vpp) = preset.ToLowerInvariant() switch
        {
            "jedec" => (1100L, 1100L, 1800L),
            "daily" => (1350L, 1350L, 1800L),
            "oc" => (1450L, 1450L, 1800L),
            _ => ((long?)null, (long?)null, (long?)null),
        };
        string? note = null;
        foreach (string key in new[] { "VddMv", "VddqMv", "VppMv" })
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
            if (IsKeep(raw)) continue;
            if (!TryNumberParam(raw, out long mv)) { note = $"{key} '{raw}' is not an integer - ignored"; continue; }
            switch (key)
            {
                case "VddMv": vdd = mv; break;
                case "VddqMv": vddq = mv; break;
                default: vpp = mv; break;
            }
        }
        string gate = RecipeSetupHelpers.GetParam(parameters, "HighVoltageGate", "Auto").Trim();
        bool allow = RecipeSetupHelpers.GetBoolParam(parameters, "AllowHighVoltage", false);
        return new Requested(vdd, vddq, vpp, gate, allow, note);
    }

    protected override IEnumerable<MemOcGate> GatesFor(string knob, SetupQuestion valueQ, long targetValue,
        IReadOnlyDictionary<string, string>? parameters)
    {
        // Only the VDD/VDDQ rails request the gate; the gate question itself resolves through TryResolve.
        if (knob is not ("DRAM VDD" or "DRAM VDDQ")) yield break;
        string gate = RecipeSetupHelpers.GetParam(parameters, "HighVoltageGate", "Auto").Trim();
        if (gate.Equals("Disabled", StringComparison.OrdinalIgnoreCase)) yield break;
        if (targetValue > HighClampMv || gate.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            yield return new MemOcGate("High DRAM Voltage Mode", "Enabled", SameStoreOnly: false);
    }

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);
        var req = Read(parameters);

        if (knob == "DRAM Voltage Mode")
        {
            note = "Link/Unlink mode selector - left unchanged (VDD/VDDQ coupling is the user's own profile)";
            return false;
        }
        if (knob == "High DRAM Voltage Mode")
        {
            if (req.Gate.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
                return TryGate(q, "Enabled", out target, out note);
            if (req.Gate.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                return TryGate(q, "Disabled", out target, out note);
            note = "Auto: set to Enabled only when a rail value above 1435 mV is requested (the gate is a capability, not a recommendation)";
            return false;
        }

        long? want = knob switch
        {
            "DRAM VDD" => req.Vdd,
            "DRAM VDDQ" => req.Vddq,
            "DRAM VPP" => req.Vpp,
            _ => null,
        };
        if (want is null) { note = "no voltage requested for this rail (Keep)"; return false; }

        long mv = want.Value;
        if (mv < MinMv)
        {
            note = $"{mv} mV refused - below {MinMv} mV (a 0 mV write on a w16 mV field would be a real 0 V target)";
            return false;
        }
        // The 1.435 V PMIC secure-mode clamp is about the VDD/VDDQ rail (High DRAM Voltage Mode). VPP is nominally
        // 1.8 V (JEDEC), so the high-voltage acknowledgement must not block the Jedec/Daily/Oc VPP 1800 step.
        bool hvRail = knob is "DRAM VDD" or "DRAM VDDQ";
        if (hvRail && mv > HighClampMv && !req.AllowHigh)
        {
            note = $"{mv} mV needs AllowHighVoltage=true (above {HighClampMv} mV is the PMIC secure-mode clamp; set High DRAM Voltage Mode=Enabled and accept the risk) - not applied";
            return false;
        }

        if (q.Kind == SetupQuestionKind.OneOf)
        {
            if (!MemOcGates.HasVoltLabels(q))
            {
                note = "not a voltage selector (enable / display switch)";
                return false;
            }
            if (!MemOcGates.TryResolveVoltOption(q, mv, out long v))
            {
                note = $"{mv} mV: this selector offers only {MemOcGates.VoltLabelList(q)} V - skipped, not clamped";
                return false;
            }
            target = new MemOcTarget(v, true, $"{mv.ToString(CultureInfo.InvariantCulture)} mV");
            return true;
        }

        if (!TryFitNumeric(q, mv, out long fitted, out bool canDefault, out note)) return false;
        if (fitted < MinMv)
        {
            note = $"{fitted} mV is below {MinMv} mV - not applied";
            return false;
        }
        target = new MemOcTarget(fitted, canDefault);
        return true;
    }

    private static bool TryGate(SetupQuestion q, string label, out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        if (q.Kind != SetupQuestionKind.OneOf || !MemOcGates.TryExactLabel(q, label, out long v))
        {
            note = $"High DRAM Voltage Mode offers no '{label}' option on this board";
            return false;
        }
        target = new MemOcTarget(v, true, label);
        return true;
    }

    protected override SecuritySeverity RiskFor(IReadOnlyDictionary<string, string>? parameters)
    {
        if (!IsApplyMode(parameters)) return SecuritySeverity.Warning;
        var r = Read(parameters);
        return r.Vdd is not null || r.Vddq is not null || r.Vpp is not null ? SecuritySeverity.Danger : SecuritySeverity.Warning;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep")}, Vdd={RecipeSetupHelpers.GetParam(parameters, "VddMv", "Keep")}, " +
        $"Vddq={RecipeSetupHelpers.GetParam(parameters, "VddqMv", "Keep")}, Vpp={RecipeSetupHelpers.GetParam(parameters, "VppMv", "Keep")}, " +
        $"Gate={RecipeSetupHelpers.GetParam(parameters, "HighVoltageGate", "Auto")}";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        var r = Read(parameters);
        yield return "1.435 V is a PMIC secure-mode clamp, not a target: a higher value needs High DRAM Voltage Mode=Enabled AND AllowHighVoltage=true. The gate is a capability, not a recommendation.";
        yield return "Safe band: JEDEC nominal 1.10 V (VPP 1.8 V); daily up to 1.45 V air / under 1.52 V air, under 1.55 V water; above 1.55 V not recommended. Values below 1100 mV are refused.";
        yield return "Two stores per rail on ASUS: the OCMR Numeric twin (Extreme Tweaker / Advanced Memory Voltages) and the SaSetup Memory Voltage* defaults - both are written by design (the preview lists both offsets). If only one is written, expect 'the BIOS shows 1.45 V but trains at 1.10 V' or the reverse.";
        yield return "Never touched: Eventual DRAM Voltage (read-back), DRAM Voltage Boost, Pmic Vddq Level, the PMIC0..3 per-DIMM rails, DRAM Voltage Mode (MSI Link/Unlink) and the XMP User Profile tables. The broad unlock is already available from uefi.dram-voltage-unlock - this recipe sets a named mV target.";
        yield return "DDR4 Z390-Z590 boards resolve the SaSetup Memory Voltage OneOf by its volt labels (1.10 Volts .. 1.65 Volts; 1650 mV ceiling) and only unlock the DRAM Voltage String.";
        if (r.Note is { Length: > 0 } n) yield return n;
        if (r.Gate.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && (r.Vdd ?? r.Vddq) > HighClampMv)
            yield return "HighVoltageGate=Disabled with a value above 1435 mV: the PMIC clamps at 1.435 V, so the written value is not what the DIMMs see.";
    }
}
