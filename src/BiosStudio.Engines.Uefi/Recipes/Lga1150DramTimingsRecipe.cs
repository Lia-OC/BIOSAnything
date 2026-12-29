using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// LGA1150 (Haswell, ASUS Z87/Z97/H81/B85) primary DRAM timing preset: tCL / tRCD / tRP / tRAS inside the
/// 61-question <c>DRAM Timing Control</c> form (research/older-platforms-lga1150.md §4 #3, §2.2).
/// <para>
/// ASUS ships every timing as a <c>String</c> display field (e.g. <c>DRAM CAS# Latency</c> @TIMING+0x01) plus a
/// hidden blank-named 8-bit <c>Numeric</c> twin one byte earlier (QID 63 @+0x00) that carries the real value.
/// The recipe matches the pair: the String is unlock-only (never written as a number), the Numeric twin is the
/// value control (runtime <c>setup_var_cv</c> in UnlockOnly, default rewrite in Apply where safe).
/// </para>
/// <para>
/// Gate: Aptio IV + Haswell/Broadwell-C (<c>0x306C3</c>/<c>0x40671</c>) OR LGA1155 Sandy/Ivy Bridge (<c>0x206A7</c>/<c>0x306A9</c>)
/// microcode + the <c>DRAM Timing Control</c> form + a <c>DRAM CAS# Latency</c> String with its numeric twin at offset-1.
/// LGA1155 uses the identical <c>93C483A1</c> store and 41-byte record stride (Z77-V DELUXE: 68 q, 31 String + blank-named
/// numeric twin pairs; tRFC's 16-bit twin sits at offset-2, +0xF6 for the String at +0xF8). Offsets are read from <c>varRef</c>
/// (Z97-A/Z87-A: 0x00/0x01, 0x52/0x53, 0x7B/0x7C, 0xA4/0xA5). The TIMING varstore (93C483A1) is not on the
/// engine's aux list, so ROM defaults are never rewritten — runtime commands only. A wrong timing = no POST;
/// Clear CMOS recovers.
/// </para>
/// </summary>
public sealed class Lga1150DramTimingsRecipe : Lga1150RecipeBase
{
    private static readonly (string Name, string ParamKey, string Short)[] Timings =
    [
        ("DRAM CAS# Latency", "Cas", "tCL"),
        ("DRAM RAS# to CAS# Delay", "Rcd", "tRCD"),
        ("DRAM RAS# PRE Time", "Rp", "tRP"),
        ("DRAM RAS# ACT Time", "Ras", "tRAS"),
        ("DRAM REF Cycle Time", "Trfc", "tRFC"),
        ("DRAM COMMAND Mode", "Cmd", "tCMD"),
    ];

    public override string Id => "uefi.lga1150-dram-timings";
    public override string Name => "LGA1150 DRAM timing preset (tCL / tRCD / tRP / tRAS — DRAM Timing Control form)";
    public override string Description =>
        "Sets the primary ASUS LGA1150 / LGA1155 timings in the DRAM Timing Control form (61 q on Z97-A, 68 q on Z77-V DELUXE; " +
        "VARSTORE_OCMR_TIMING_SETTINGS_NAME 93C483A1-D3FA-4E92-B437-733B2A346E23): DRAM CAS# Latency (tCL), DRAM RAS# to CAS# Delay " +
        "(tRCD), DRAM RAS# PRE Time (tRP), DRAM RAS# ACT Time (tRAS), plus optional DRAM REF Cycle Time (tRFC, 16-bit twin at " +
        "offset-2) and DRAM COMMAND Mode (tCMD). Each timing is a String display field plus a hidden blank-named 8-bit Numeric twin " +
        "at offset-1 (e.g. CAS String @+0x01, Numeric @+0x00): the String is unlock-only, the Numeric carries the value (clamped to " +
        "0..255). Default Mode=UnlockOnly unhides both twins and exports setup_var_cv/amisetupwriter commands; the TIMING varstore " +
        "is not StdDefaults-safe so ROM defaults are never rewritten. A wrong timing stops the board from POSTing — Clear CMOS recovers.";
    public override ModRecipeCategory Category => ModRecipeCategory.Performance;

    public override IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "UnlockOnly", ApplyModes,
            "UnlockOnly (default) unhides both twins and exports runtime commands; Apply also rewrites the Numeric twin defaults where the varstore is safe to dual-sync (the LGA1150 TIMING varstore is not, so runtime commands stay the path)."),
        new("Cas", "tCL (CAS# Latency)", "Keep", null,
            "DRAM CAS# Latency (tCL) applied to the hidden Numeric twin (clamped to the IFR 0..255 range). Keep leaves the current value."),
        new("Rcd", "tRCD (RAS# to CAS# Delay)", "Keep", null,
            "DRAM RAS# to CAS# Delay (tRCD) applied to its Numeric twin (clamped 0..255). Keep leaves the current value."),
        new("Rp", "tRP (RAS# PRE Time)", "Keep", null,
            "DRAM RAS# PRE Time (tRP) applied to its Numeric twin (clamped 0..255). Keep leaves the current value."),
        new("Ras", "tRAS (RAS# ACT Time)", "Keep", null,
            "DRAM RAS# ACT Time (tRAS) applied to its Numeric twin (clamped 0..255). Keep leaves the current value."),
        new("Trfc", "tRFC (REF Cycle Time)", "Keep", null,
            "DRAM REF Cycle Time (tRFC) applied to its 16-bit Numeric twin at offset-2 (clamped to the IFR range, max 255 on Z77). Keep leaves the current value."),
        new("Cmd", "tCMD (COMMAND Mode)", "Keep", null,
            "DRAM COMMAND Mode (tCMD, e.g. 1N/2N) applied to its Numeric twin at offset-1 (clamped 0..255). Keep leaves the current value."),
    ];

    protected override string TargetLabel => "LGA1150 DRAM timing";
    protected override SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;

    private static bool InTimingVarStore(SetupQuestion q) =>
        Lga1150Gates.IsInVarStore(q, Lga1150Gates.OcmrTimingVarStoreName, Lga1150Gates.OcmrTimingVarStoreGuid);

    private static SetupQuestion? FindString(UefiSetupModel setup, string name) =>
        setup.AllQuestions.FirstOrDefault(q =>
            InTimingVarStore(q) && q.Kind == SetupQuestionKind.String
            && q.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The hidden numeric twin that carries the value: at offset-1 (8-bit timings; blank-named on ASUS) or, for the
    /// 16-bit record fields (DRAM REF Cycle Time @+0xF8, twin @+0xF6), a 16-bit Numeric at offset-2.
    /// </summary>
    private static SetupQuestion? FindNumericTwin(UefiSetupModel setup, SetupQuestion stringQ)
    {
        if (stringQ.VarRef == null) return null;
        foreach (int delta in new[] { 1, 2 })
        {
            int twinOff = stringQ.VarRef.ByteOffset - delta;
            if (twinOff < 0) continue;
            var candidates = setup.AllQuestions.Where(q =>
                InTimingVarStore(q) && q.Kind == SetupQuestionKind.Numeric
                && q.VarRef != null && q.VarRef.ByteOffset == twinOff
                && (delta == 1 || q.VarRef.BitWidth == 16)).ToList();
            if (candidates.Count > 0)
                return candidates.FirstOrDefault(q => q.Name.Trim().Length == 0) ?? candidates.First();
        }
        return null;
    }

    private static (string ParamKey, string Short)? KeyForNumericTwin(UefiSetupModel setup, SetupQuestion numeric)
    {
        if (numeric.VarRef == null) return null;
        foreach (var (name, key, sh) in Timings)
        {
            var s = FindString(setup, name);
            if (s == null) continue;
            var twin = FindNumericTwin(setup, s);
            if (twin?.VarRef != null && twin.VarRef.ByteOffset == numeric.VarRef.ByteOffset && twin.Kind == numeric.Kind)
                return (key, sh);
        }
        return null;
    }

    protected override bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup)
    {
        // S2 (LGA1155 wave): the 93C483A1 store, the 41-byte record stride and the item names are identical on Z68/P67/Z77 —
        // only the microcode CPUID gate differed, so accept both LGA1150 and LGA1155.
        if (!Lga1150Gates.IsLga1150Platform(image, setup) && !Lga1155Gates.IsLga1155Platform(image, setup)) return false;
        if (!Lga1150Gates.HasFormTitled(setup, "DRAM Timing Control")) return false;
        var cas = FindString(setup, "DRAM CAS# Latency");
        if (cas == null) return false;
        // The form is only useful to this recipe when the numeric twin really sits at offset-1 (the storage byte).
        return FindNumericTwin(setup, cas) != null;
    }

    protected override string PlatformRejectReason =>
        "LGA1150 (Haswell/Broadwell-C 0x306C3/0x40671) or LGA1155 (Sandy/Ivy Bridge 0x206A7/0x306A9) AMI Aptio IV board only. " +
        "Requires the 'DRAM Timing Control' form with a 'DRAM CAS# Latency' String and its numeric twin at offset-1.";

    protected override IEnumerable<SetupQuestion> FindMatches(UefiSetupModel setup, IReadOnlyDictionary<string, string>? parameters)
    {
        var result = new List<SetupQuestion>();
        foreach (var (name, _, _) in Timings)
        {
            var s = FindString(setup, name);
            if (s == null) continue;
            result.Add(s);
            var twin = FindNumericTwin(setup, s);
            if (twin != null) result.Add(twin);
        }
        return result;
    }

    protected override bool TryResolve(UefiSetupModel setup, SetupQuestion q, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out Lga1150Target target, out string? note)
    {
        target = default;
        note = null;
        if (q.Kind == SetupQuestionKind.String)
        {
            note = q.Name.Trim() switch
            {
                var n when n.Equals("DRAM RAS# ACT Time", StringComparison.OrdinalIgnoreCase) => "e.g. 24",
                var n when n.Equals("DRAM REF Cycle Time", StringComparison.OrdinalIgnoreCase) => "e.g. 208 (tRFC)",
                var n when n.Equals("DRAM COMMAND Mode", StringComparison.OrdinalIgnoreCase) => "e.g. 1 or 2 (tCMD)",
                _ => "e.g. 9",
            };
            target = new Lga1150Target(q.OptimalDefault ?? 0, false);
            return true;
        }

        var key = KeyForNumericTwin(setup, q);
        // The numeric twin carries the value; when no param applies it keeps its current default.
        long current = q.OptimalDefault ?? 0;
        if (key == null) { target = new Lga1150Target(current, false); return true; }
        string raw = RecipeSetupHelpers.GetParam(parameters, key.Value.ParamKey, "Keep");
        if (Lga1150Gates.IsLeave(raw)) { target = new Lga1150Target(current, false); return true; }
        if (!int.TryParse(raw, out int requested))
        {
            note = $"{key.Value.ParamKey} '{raw}' is not an integer";
            target = new Lga1150Target(current, false);
            return true;
        }
        long min = q.MinValue ?? 0;
        long max = q.MaxValue is > 0 and <= 0xFFFF ? q.MaxValue.Value : 255;
        long value = Math.Clamp(requested, min, max);
        if (value != requested) note = $"{requested} clamped to {value} (IFR range {min}..{max})";
        target = new Lga1150Target(value, true);
        return true;
    }

    protected override string BuildSummary(UefiSetupModel setup, IReadOnlyList<SetupQuestion> matches, int resolved, string mode,
        IReadOnlyDictionary<string, string>? parameters)
    {
        var formQuestions = setup.AllQuestions.Where(q => q.ParentForm != null
            && q.ParentForm.Title.Trim().Equals("DRAM Timing Control", StringComparison.OrdinalIgnoreCase)).ToList();
        int visible = formQuestions.Count(q => q.Visibility == SetupVisibility.Normal);
        var parts = new List<string>();
        foreach (var (name, key, sh) in Timings)
        {
            var s = FindString(setup, name);
            if (s == null || s.VarRef == null) continue;
            var twin = FindNumericTwin(setup, s);
            string val = twin != null
                ? (TryResolve(setup, twin, false, parameters, out Lga1150Target t, out _) ? t.Value.ToString() : "?")
                : "?";
            parts.Add($"{sh} {val} @{(twin != null ? $"+0x{twin.VarRef!.ByteOffset:X2}" : "?")} (string +0x{s.VarRef.ByteOffset:X2})");
        }
        return $"DRAM Timing Control: {formQuestions.Count} q ({visible} visible); {string.Join("; ", parts)}; " +
               $"varstore {Lga1150Gates.OcmrTimingVarStoreGuid.ToString().ToUpperInvariant()} (Mode={mode}).";
    }

    protected override IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters, bool apply)
    {
        yield return "A wrong tCL/tRCD/tRP/tRAS value stops the board from POSTing — Clear CMOS recovers. CAS/tRCD/tRP/tRAS are clamped to " +
                     "the IFR range (0..255); no auto-tightening and no timing validation against the SPD.";
        yield return "ASUS stores each timing twice: a String display field (e.g. DRAM CAS# Latency @TIMING+0x01) and a hidden blank-named " +
                     "8-bit Numeric twin @+0x00 that carries the value. Only the Numeric twin is written (setup_var_cv at its offset); " +
                     "the String twin is unlock-only, so the Setup UI text refreshes on the next POST.";
        yield return "The TIMING varstore (93C483A1-D3FA-4E92-B437-733B2A346E23) is not on the engine's aux-varstore list: Mode=Apply " +
                     "never rewrites its ROM defaults (AMI StdDefaults dual-sync would corrupt unrelated Setup defaults) — use the exported runtime command.";
    }
}
