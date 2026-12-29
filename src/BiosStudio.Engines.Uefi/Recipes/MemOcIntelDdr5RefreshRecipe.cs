using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// R1 — Intel DDR5 refresh preset (research/memory-oc-recipe-pack-2026-12-28.md §3 R1): tREFI / tRFC1 / tRFCpb values
/// plus the refresh-mode policy bits on Z690/Z790/Z890 (and B/H siblings).
/// <para>
/// Anchors (option TEXT, never raw value; normalised names, XMP forms skipped — 18 / 17 / 17 / 21 distinct controls on
/// the corpus boards): ASUS OCMR String+Numeric twins <c>DRAM Refresh Interval</c> (OCMR+0x2B2 w32 0..262143),
/// <c>DRAM REF Cycle Time</c> / <c>… 2</c> / <c>… 4</c> / <c>… Same Bank</c>, Z890 <c>*DRAM Refresh Interval</c> (Level2/3),
/// SaSetup <c>tREFI</c> / <c>tRFC</c> / <c>tRFC2</c> / <c>tRFC4</c> / <c>tRFCpb</c>, MSI <c>tREFI</c> / <c>tRFC</c> /
/// <c>tRFC1</c> / <c>tRFCPB</c> in Setup, <c>Fine Granularity Refresh mode</c> (Z790 only), <c>MC Refresh Rate</c>,
/// <c>Per Bank Refresh</c>.
/// </para>
/// <para>
/// Value policy: String twins are unlock-only (the Numeric twin carries the value); tRFC2/tRFC4/tRFCsb are unlock-only
/// and never derived from tRFC; <c>tREFIx9</c> is never matched. Presets are tREFI tiers in clock cycles (Jedec 16383,
/// Relaxed 32767, Oc 65535, Extreme 131071, Thermal 16383 + MC Refresh Rate 2x); each target is clamped to the
/// question's own IFR maximum (SaSetup tREFI 65535 on Z790, 131071 on Z890, OCMR 262143; a too-low tRFC can stop
/// POST — clear CMOS recovers). Default Mode=UnlockOnly.
/// </para>
/// </summary>
public sealed class MemOcIntelDdr5RefreshRecipe : MemOcRecipeBase
{
    private static readonly Regex Pattern = new(
        @"^(\*?DRAM Refresh Interval|DRAM REF Cycle Time( 2| 4| Same Bank)?|Fine Granularity Refresh mode" +
        @"|MC Refresh Rate|Per Bank Refresh|tREFI|tRFC|tRFC1|tRFC2|tRFC4|tRFCpb|tRFCPB)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public override string Id => "uefi.intel-ddr5-refresh-preset";
    public override string Name => "Intel DDR5 refresh preset (tREFI / tRFC1 / tRFCpb / refresh mode)";
    public override string Description =>
        "Sets the Intel DDR5 refresh numbers that uefi.memory-training-unlock and uefi.intel-ddr5-training-policy only " +
        "unlock: tREFI (Preset=Jedec 16383 / Relaxed 32767 / Oc 65535 / Extreme 131071 clock cycles, or Trefi=<int>), " +
        "tRFC1 (Trfc=<int>, clamped to each field's IFR max 8191/65535), tRFCpb (Trfcpb=<int>, 0..15000 on SaSetup, " +
        "0..2047 on MSI Setup) and the policy bits MC Refresh Rate (RefreshRate=Normal|1x|2x|4x), Fine Granularity " +
        "Refresh mode (Fgr, Z790 only) and Per Bank Refresh. Covers ASUS OCMR String+Numeric twins (DRAM Refresh " +
        "Interval OCMR+0x2B2 w32 0..262143, DRAM REF Cycle Time, *DRAM Refresh Interval Level2/3 on Z890) and the " +
        "SaSetup / MSI Setup tREFI/tRFC/tRFC1/tRFCPB numeric blocks, every store copy (only the active one is read at " +
        "boot). Values resolve by option text; String twins stay unlock-only; tRFC2/tRFC4/tRFCsb and tREFIx9 are never " +
        "written. UnlockOnly (default) exports setup_var_cv / amisetupwriter commands and leaves ROM defaults alone; " +
        "Apply rewrites defaults. tREFI above 32767 needs directed airflow; a too-low tRFC can stop POST.";

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unlocks the String + Numeric twins and exports runtime commands for the requested values; Apply also writes them into the Numeric Optimal/Failsafe defaults."),
        new("Preset", "tREFI preset", "Keep", ["Keep", "Jedec", "Relaxed", "Oc", "Extreme", "Thermal"],
            "tREFI tier in clock cycles: Jedec=16383, Relaxed=32767, Oc=65535, Extreme=131071, Thermal=16383 + MC Refresh Rate=2x. Keep = no tREFI write. 16383 is ~3.9 us at 8400 MT/s but 5.5 us at 6000; 32767 ~10.9 us at 6000 (2.8x JEDEC)."),
        new("Trefi", "tREFI (cycles)", "Keep", null,
            "Explicit tREFI in clock cycles (0..262143); overrides Preset. Clamped to each field's IFR max (SaSetup 65535 on Z790 / 131071 on Z890, OCMR 262143). Keep = no write."),
        new("Trfc", "tRFC1 (cycles)", "Keep", null,
            "Applied to DRAM REF Cycle Time / tRFC / tRFC1 only, clamped to each field's IFR max (8191 / 65535). CK = ns x MT/s / 2000: at 6000 MT/s tRFC CK = 3 x ns (16 Gb Hynix 295 ns -> 885), at 8000 MT/s 4 x ns."),
        new("Trfcpb", "tRFCpb (cycles)", "Keep", null,
            "Applied to tRFCpb / tRFCPB only (0..15000 on SaSetup copies, 0..2047 on MSI Setup copies). Keep = no write."),
        new("RefreshRate", "MC Refresh Rate", "Keep", ["Keep", "Normal", "1x", "2x", "4x"],
            "MC Refresh Rate label (NORMAL Refresh / 1x Refresh / 2x Refresh / 4x Refresh)."),
        new("Fgr", "Fine Granularity Refresh mode", "Keep", ["Keep", "Auto", "Disabled", "Enabled"],
            "Fine Granularity Refresh mode (present on Z790 only; 0 hits on Z890)."),
        new("PerBank", "Per Bank Refresh", "Keep", ["Keep", "Auto", "Disabled", "Enabled"],
            "Per Bank Refresh label."),
    ];

    protected override Regex TargetPattern => Pattern;
    protected override string TargetLabel => "Intel DDR5 refresh (tREFI/tRFC)";

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup) =>
        MemOcGates.IsIntelDdr5Desktop(image, setup);
    protected override string PlatformRejectReason => MemOcGates.IntelDdr5RejectReason;

    protected override string KnobKey(string n)
    {
        if (n.StartsWith("*", StringComparison.Ordinal)) n = n[1..];
        return n.ToLowerInvariant() switch
        {
            "dram refresh interval" or "trefi" => "tREFI",
            "dram ref cycle time" or "trfc" or "trfc1" => "tRFC1",
            "dram ref cycle time 2" or "trfc2" => "tRFC2",
            "dram ref cycle time 4" or "trfc4" => "tRFC4",
            "dram ref cycle time same bank" => "tRFCsb",
            "trfcpb" => "tRFCpb",
            _ => n,
        };
    }

    /// <summary>Preset tREFI tier in clock cycles, or null for Keep.</summary>
    private static long? PresetTrefi(string preset) => preset.Trim().ToLowerInvariant() switch
    {
        "jedec" => 16383,
        "relaxed" => 32767,
        "oc" => 65535,
        "extreme" => 131071,
        "thermal" => 16383,
        _ => null,
    };

    /// <summary>tREFI the user asked for (Trefi overrides Preset), independent of each field's IFR clamp.</summary>
    private static long? RequestedTrefi(IReadOnlyDictionary<string, string>? parameters)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, "Trefi", "Keep");
        if (!IsKeep(raw) && TryNumberParam(raw, out long v)) return v;
        return PresetTrefi(RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep"));
    }

    private static bool TryResolveLabel(SetupQuestion q, string raw, string key, string[] labels, out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        if (labels.Length == 0)
        {
            note = $"{key} '{raw}' is not a recognised value";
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

    protected override bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note)
    {
        target = default;
        note = null;
        string knob = KnobKey(name);

        if (knob == "tREFI")
        {
            long? req = RequestedTrefi(parameters);
            if (req is null) { note = "no tREFI requested (Preset=Keep, Trefi=Keep)"; return false; }
            if (!TryFitNumeric(q, req.Value, out long fitted, out bool canDefault, out note)) return false;
            target = new MemOcTarget(fitted, canDefault);
            return true;
        }

        if (knob == "tRFC1")
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Trfc", "Keep");
            if (IsKeep(raw)) { note = "Trfc=Keep"; return false; }
            if (!TryNumberParam(raw, out long req)) { note = $"Trfc '{raw}' is not an integer"; return false; }
            if (!TryFitNumeric(q, req, out long fitted, out bool canDefault, out note)) return false;
            target = new MemOcTarget(fitted, canDefault);
            return true;
        }

        if (knob is "tRFC2" or "tRFC4")
        {
            note = "fine-granularity refresh value - never derived from tRFC, left at its default";
            return false;
        }

        if (knob == "tRFCsb")
        {
            note = "tRFCsb stays unlock-only (IFR max 54 on some boards; use Trfcpb for tRFCpb)";
            return false;
        }

        if (knob == "tRFCpb")
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Trfcpb", "Keep");
            if (IsKeep(raw)) { note = "Trfcpb=Keep"; return false; }
            if (!TryNumberParam(raw, out long req)) { note = $"Trfcpb '{raw}' is not an integer"; return false; }
            if (!TryFitNumeric(q, req, out long fitted, out bool canDefault, out note)) return false;
            target = new MemOcTarget(fitted, canDefault);
            return true;
        }

        if (knob.Equals("Fine Granularity Refresh mode", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "Fgr", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Trim().ToLowerInvariant() switch
            {
                "auto" => ["Auto"],
                "disabled" => ["Disabled", "Disable"],
                "enabled" => ["Enabled", "Enable"],
                _ => [],
            };
            return TryResolveLabel(q, raw, "Fgr", labels, out target, out note);
        }

        if (knob.Equals("MC Refresh Rate", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "RefreshRate", "Keep");
            // Preset=Thermal is 16383 + 2x refresh (halves the effect of the raise) unless RefreshRate overrides it.
            if (IsKeep(raw) && RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep").Trim().Equals("Thermal", StringComparison.OrdinalIgnoreCase))
                raw = "2x";
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Trim().ToLowerInvariant() switch
            {
                "normal" => ["NORMAL Refresh", "Normal Refresh"],
                "1x" => ["1x Refresh"],
                "2x" => ["2x Refresh"],
                "4x" => ["4x Refresh"],
                _ => [],
            };
            return TryResolveLabel(q, raw, "RefreshRate", labels, out target, out note);
        }

        if (knob.Equals("Per Bank Refresh", StringComparison.OrdinalIgnoreCase))
        {
            string raw = RecipeSetupHelpers.GetParam(parameters, "PerBank", "Keep");
            if (IsKeep(raw)) return TryCurrent(q, out target);
            string[] labels = raw.Trim().ToLowerInvariant() switch
            {
                "auto" => ["Auto"],
                "disabled" => ["Disabled", "Disable"],
                "enabled" => ["Enabled", "Enable"],
                _ => [],
            };
            return TryResolveLabel(q, raw, "PerBank", labels, out target, out note);
        }

        note = "unmatched refresh control";
        return false;
    }

    protected override SecuritySeverity RiskFor(IReadOnlyDictionary<string, string>? parameters)
    {
        if (!IsApplyMode(parameters)) return SecuritySeverity.Warning;
        // Spec §3 R1: Danger for Apply with a value beyond the Relaxed tier (32767).
        return RequestedTrefi(parameters) is > 32767 ? SecuritySeverity.Danger : SecuritySeverity.Warning;
    }

    protected override string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) =>
        $"Mode={mode}, Preset={RecipeSetupHelpers.GetParam(parameters, "Preset", "Keep")}, Trefi={RecipeSetupHelpers.GetParam(parameters, "Trefi", "Keep")}, " +
        $"Trfc={RecipeSetupHelpers.GetParam(parameters, "Trfc", "Keep")}, Trfcpb={RecipeSetupHelpers.GetParam(parameters, "Trfcpb", "Keep")}";

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters)
    {
        long? trefi = RequestedTrefi(parameters);
        yield return "tREFI is temperature-bound: presets above 32767 need directed airflow - validate warm (GPU load) and re-test after a cold boot (JEDEC halves refresh above 85 C).";
        yield return "A too-low tRFC can stop POST (clear CMOS recovers; ASUS may need 'Memory OC Fail Count' retries). tRFC scales with the kit: CK = ns x MT/s / 2000 (at 6000 MT/s 3 x ns; at 8000 MT/s 4 x ns).";
        yield return "tRFC2 / tRFC4 / tRFCsb are never derived from tRFC (fine-granularity refresh defaults stay) and tREFIx9 is never touched.";
        yield return "Unlock is already available via uefi.memory-training-unlock - this recipe sets the number. Every store copy gets the value (ASUS OCMR Numeric twin + SaSetup block + every MSI channel form); only the copy the firmware reads at boot matters. Setting tREFI on 9 copies on MSI is expected.";
        yield return "Mode=UnlockOnly (default) leaves ROM defaults untouched and exports setup_var_cv / RU.efi / amisetupwriter commands; Mode=Apply is bench-grade.";
        yield return "Preset=Thermal (16383 + 2x refresh) halves the effect of any tREFI raise - it is a recovery/quiet option, not a set-and-forget OC preset.";
        if (trefi is > 32767)
            yield return $"tREFI {trefi} is above the Relaxed tier (32767): use directed airflow, validate warm and after a cold boot, and drop to 32767 if the kit errors.";
    }
}
