using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R2 — AM5 refresh preset (research/memory-oc-recipe-pack-2026-12-28.md §3 R2): <c>Tref</c> + <c>Tref Ctrl</c>,
/// <c>Trfc1</c>/<c>Trfc2</c>/<c>TrfcSb</c> + their <c>… Ctrl</c> mode gates, the ASUS OCMR <c>Refresh Interval</c> /
/// <c>Trfc1</c>/<c>Trfc2</c>/<c>Trfcsb</c> String+Numeric twins, the ASRock/MSI decorated Setup numerics
/// (<c>\x1b{a1#Refresh Interval (tREFI)…</c>, G1 normaliser) and <c>Bank Refresh Mode</c>.
/// <para>
/// Every number is written together with its paired gate (<c>Tref Ctrl</c> / <c>Trfc1 Ctrl</c> / <c>Trfc2 Ctrl</c> /
/// <c>TrfcSb Ctrl</c> → <c>Manual</c>, resolved by label — AGESA ignores the numeric while the gate says Auto; the gate
/// is matched per VarStore, so the ASUS OCMR twin with no gate is written without one). Six family copies per knob
/// (3 AmdSetup + 3 AodSetup) are all written; only the active CPU family's store is read at boot.
/// </para>
/// <para>
/// <c>Trfc1</c> requests below 300 are refused (50 with Ctrl=Auto is the Auto sentinel, not a value); Trfc2/TrfcSb are
/// never derived from Trfc1. AM5 <c>Tref</c> is 16-bit (max 65535) so there is no Extreme tier. Default
/// Mode=UnlockOnly; Apply is opt-in and Danger for Tref &gt; 32767 or an explicit Trfc1.
/// </para>
/// </summary>
public sealed class MemOcAm5RefreshRecipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(Tref|Tref Ctrl|Trfc1|Trfc2|TrfcSb|Trfc1 Ctrl|Trfc2 Ctrl|TrfcSb Ctrl" +
        @"|Refresh Interval|Refresh Interval \(tREFI\)|Refresh Cycle Time \(tRFC1\)|Refresh Cycle Time \(tRFC2\)" +
        @"|Refresh Cycle Time \(tRFCSb\)|Bank Refresh Mode)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Community floor for a 16 Gb Hynix part at ~6000 MT/s (spec §3 R2 hazards).</summary>
    private const long Trfc1Floor = 300;

    public override string Id => "uefi.amd-am5-refresh-preset";
    public override string Name => "AMD AM5 refresh preset (Tref / Trfc1-2-Sb + Ctrl gates / Bank Refresh Mode)";
    public override string Description =>
        "Sets the AMD AM5 (Zen 4/5) DDR5 refresh numbers: Tref (Preset=Jedec 16383 / Relaxed 32767 / Oc 65535 or " +
        "Trefi=<int>), Trfc1 (Trfc1=<int>, floor 300), Trfc2, TrfcSb and Bank Refresh Mode (Auto / Normal / Fine " +
        "Granularity / Mixed). Each number is written together with its paired mode gate - Tref Ctrl / Trfc1 Ctrl / " +
        "Trfc2 Ctrl / TrfcSb Ctrl -> Manual (label-resolved; Auto is 255 on Tref Ctrl and 0 on the Trfc gates) - " +
        "because AGESA ignores the value while the gate is Auto. Covers the six AGESA family copies (AmdSetupRPL/PHX/" +
        "STXKRK + AodSetupStx/Rpl/Phx), the ASUS OCMR Refresh Interval / Trfc1 / Trfc2 / Trfcsb String+Numeric twins " +
        "(String unlock-only) and the ASRock/MSI decorated Setup fields (Refresh Interval (tREFI), Refresh Cycle Time " +
        "(tRFC1/2/Sb) - HII markup normalised). Trfc1 below 300 is refused (50 is the Auto sentinel); Trfc2/TrfcSb are " +
        "never derived from Trfc1. UnlockOnly (default) exports runtime commands gate-first; Apply rewrites defaults.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the controls and exports runtime commands gate-first; Apply also writes the requested values (and Manual gates) into the Optimal/Failsafe defaults."),
        new("Preset", "Tref preset", "Keep", ["Keep", "Jedec", "Relaxed", "Oc"],
            "Tref tier in clock cycles: Jedec=16383, Relaxed=32767, Oc=65535 (Tref is 16-bit on AM5, no Extreme tier). Keep = no Tref write."),
        new("Trefi", "Tref (cycles)", "Keep", null,
            "Explicit Tref value (0..65535), overrides Preset. Clamped to each field's IFR max."),
        new("Trfc1", "Trfc1 (cycles)", "Keep", null,
            "Applied to Trfc1 / Refresh Cycle Time (tRFC1) and its OCMR twin. Refused below 300 (community floor for 16 Gb Hynix at 6000 MT/s; 50 is the Auto sentinel). Clamped to each field's IFR max."),
        new("Trfc2", "Trfc2 (cycles)", "Keep", null,
            "Applied to Trfc2 / Refresh Cycle Time (tRFC2) only - never derived from Trfc1."),
        new("TrfcSb", "TrfcSb (cycles)", "Keep", null,
            "Applied to TrfcSb / Trfcsb / Refresh Cycle Time (tRFCSb) only - never derived from Trfc1."),
        new("BankRefresh", "Bank Refresh Mode", "Keep", ["Keep", "Auto", "Normal", "Fine Granularity", "Mixed"],
            "Bank Refresh Mode label (AOD: Normal / Fine Granularity / Mixed Mode / Auto; OCMR: Normal Mode / Fine Granularity Refresh Mode / Mixed(REFab/REFsb) Mode / Auto)."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "AM5 refresh (Tref/Trfc)";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsAm5(image, setup);
    protected override string PlatformRejectReason => MemOcGates.Am5RejectReason;

    protected override string KnobKey(string n) => n.ToLowerInvariant() switch
    {
        "tref" => "Tref",
        "tref ctrl" => "Tref Ctrl",
        "trfc1" => "Trfc1",
        "trfc2" => "Trfc2",
        "trfcsb" => "TrfcSb",
        "trfc1 ctrl" => "Trfc1 Ctrl",
        "trfc2 ctrl" => "Trfc2 Ctrl",
        "trfcsb ctrl" => "TrfcSb Ctrl",
        "refresh interval" => "tREFI (OCMR)",
        "refresh interval (trefi)" => "tREFI (Setup)",
        "refresh cycle time (trfc1)" => "tRFC1 (Setup)",
        "refresh cycle time (trfc2)" => "tRFC2 (Setup)",
        "refresh cycle time (trfcsb)" => "tRFCsb (Setup)",
        "bank refresh mode" => "Bank Refresh Mode",
        _ => n,
    };

    protected override IEnumerable<MemOcGate> GatesFor(string knob, SetupQuestion valueQ, long targetValue,
        IReadOnlyDictionary<string, string>? parameters)
    {
        // Same-store gates: the AM5 knob exists in six family stores, each with its own Ctrl OneOf. The ASUS OCMR
        // twins (Refresh Interval / Trfc1 / Trfc2 / Trfcsb) and the ASRock/MSI Setup fields have no gate -> none.
        switch (knob)
        {
            case "Tref": return [new MemOcGate("Tref Ctrl", "Manual")];
            case "Trfc1": return [new MemOcGate("Trfc1 Ctrl", "Manual")];
            case "Trfc2": return [new MemOcGate("Trfc2 Ctrl", "Manual")];
            case "TrfcSb": return [new MemOcGate("TrfcSb Ctrl", "Manual")];
            default: return [];
        }
    }

    private static long? PresetTref(string preset) => preset.Trim().ToLowerInvariant() switch
    {
        "jedec" => 16383,
        "relaxed" => 32767,
        "oc" => 65535,
        _ => null,
    };

    private static long? RequestedTref(IReadOnlyDictionary<string, string>? parameters)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, "Trefi", "Keep");
        if (!IsKeep(raw) && TryNumberParam(raw, out long v)) return v;
        return PresetTref(RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep"));
    }

    private static bool IsTrefKnob(string knob) => knob is "Tref" or "tREFI (OCMR)" or "tREFI (Setup)";

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);

        if (IsTrefKnob(knob))
        {
            long? req = RequestedTref(parameters);
            if (req is null) { note = "no Tref requested (Preset=Keep, Trefi=Keep)"; return false; }
            if (!TryFitNumeric(q, req.Value, out long fitted, out bool canDefault, out note)) return false;
            target = new MemOcTarget(fitted, canDefault);
            return true;
        }

        if (knob is "Trfc1" or "tRFC1 (Setup)" or "Trfc2" or "tRFC2 (Setup)" or "TrfcSb" or "tRFCsb (Setup)")
        {
            (string key, string label) = knob switch
            {
                "Trfc1" or "tRFC1 (Setup)" => ("Trfc1", "Trfc1"),
                "Trfc2" or "tRFC2 (Setup)" => ("Trfc2", "Trfc2"),
                _ => ("TrfcSb", "TrfcSb"),
            };
            string raw = RecipeSetupHelpers.GetParam(parameters, key, "Keep");
            if (IsKeep(raw)) { note = $"{key}=Keep"; return false; }
            if (!TryNumberParam(raw, out long req)) { note = $"{key} '{raw}' is not an integer"; return false; }
            if (key == "Trfc1" && req < Trfc1Floor)
            {
                note = $"{req} is below the community floor ~{Trfc1Floor} for 16 Gb Hynix at 6000 MT/s " +
                       "(Trfc1 default 50 with Ctrl=Auto is a sentinel, not a value) - not applied";
                return false;
            }
            if (!TryFitNumeric(q, req, out long fitted, out bool canDefault, out note)) return false;
            target = new MemOcTarget(fitted, canDefault);
            return true;
        }

        if (knob.EndsWith(" Ctrl", StringComparison.OrdinalIgnoreCase))
        {
            note = "paired mode gate - set to Manual automatically when its value is written";
            return false;
        }

        if (knob.Equals("Bank Refresh Mode", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "BankRefresh", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Trim().ToLowerInvariant() switch
            {
                "auto" => ["Auto"],
                "normal" => ["Normal", "Normal Mode"],
                "fine granularity" => ["Fine Granularity", "Fine Granularity Refresh Mode"],
                "mixed" => ["Mixed Mode", "Mixed(REFab/REFsb) Mode"],
                _ => [],
            };
            if (labels.Length == 0)
            {
                note = $"BankRefresh '{raw}' must be Keep, Auto, Normal, Fine Granularity or Mixed";
                return false;
            }
            if (!RecipeSetupHelpers.TryResolveByPreferredLabels(q, out long v, labels))
            {
                note = $"no '{labels[0]}' option on this selector";
                return false;
            }
            target = new MemOcTarget(v, true, labels[0]);
            return true;
        }

        note = "unmatched refresh control";
        return false;
    }

    protected override SecuritySeverity RiskFor(IReadOnlyDictionary<string, string>? parameters)
    {
        if (!IsApplyMode(parameters)) return SecuritySeverity.Warning;
        // Spec §3 R2: Danger for Apply with Tref > 32767 or an explicit Trfc1 (any allowed Trfc1 is a real timing).
        bool trfc1 = !IsKeep(RecipeSetupHelpers.GetParam(parameters, "Trfc1", "Keep"));
        return RequestedTref(parameters) is > 32767 || trfc1 ? SecuritySeverity.Danger : SecuritySeverity.Warning;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep")}, Trefi={RecipeSetupHelpers.GetParam(parameters, "Trefi", "Keep")}, " +
        $"Trfc1={RecipeSetupHelpers.GetParam(parameters, "Trfc1", "Keep")}, Trfc2={RecipeSetupHelpers.GetParam(parameters, "Trfc2", "Keep")}, " +
        $"TrfcSb={RecipeSetupHelpers.GetParam(parameters, "TrfcSb", "Keep")}, BankRefresh={RecipeSetupHelpers.GetParam(parameters, "BankRefresh", "Keep")}";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        yield return "Every number is paired with its mode gate (Tref Ctrl / Trfc1 Ctrl / Trfc2 Ctrl / TrfcSb Ctrl -> Manual) - AGESA ignores the value while the gate reads Auto. The preview shows the gate on the value line and the gate's runtime command is emitted first.";
        yield return "Six family copies per knob (AmdSetupRPL/PHX/STXKRK + AodSetupStx/Rpl/Phx) plus the ASUS OCMR twins all get the value; only the active CPU family's store is read at boot. Setting Trfc1 on 8 copies is expected.";
        yield return "ASRock and MSI AM5 string packages leave HII markup in the prompt (Refresh Interval (tREFI) etc.); the name normaliser strips it, so those boards are matched instead of looking like they have no tREFI.";
        yield return "AM5 boots from a cached training when Memory Context Restore is enabled: a value that fails at full training can still appear to work until NVRAM is cleared. Pair with uefi.amd-am5-training-policy Preset=Training and a cold boot.";
        yield return "Trfc1 below 300 is refused (50 with Ctrl=Auto is the Auto sentinel, not a value); Trfc2 / TrfcSb are never derived from Trfc1. A too-low tRFC can stop POST - clear CMOS recovers.";
        yield return "Unlock is already available via uefi.memory-training-unlock / uefi.amd-agesa-memory-oc - this recipe sets the number. Mode=UnlockOnly (default) leaves ROM defaults untouched.";
    }
}
