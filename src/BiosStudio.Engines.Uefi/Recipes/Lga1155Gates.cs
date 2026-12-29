using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Platform gate and name/option helpers for the LGA1155 (Sandy Bridge / Ivy Bridge, 6-/7-series)
/// recipe wave (research/older-platforms-lga1155-x58-lga775.md §1.1, §4 S0).
/// <para>
/// LGA1155 and LGA1150 are both AMI Aptio IV with the *same* <c>Setup</c> (EC87D643), Ai Tweaker OCMR
/// (C05FBA7D) and timing (93C483A1) varstore GUIDs — the only reliable discriminator is the image
/// microcode CPUID: Sandy Bridge <c>0x206A7</c> / Ivy Bridge <c>0x306A9</c> (mask 0xFFFFFFF0 also accepts the
/// ES siblings 0x206A2..0x206A7 / 0x306A2..0x306A9) and NO Haswell <c>0x306C3</c> / Broadwell-C <c>0x40671</c>.
/// Per-recipe structural predicates (ratio limits, the <c>DIGI+</c> form, link-speed slots, …) are layered on top.
/// </para>
/// <para>
/// Question names and option labels on these boards carry ANSI colour escapes, doubled percent signs
/// ("100%%") and ASRock <c>%s</c>/<c>%d</c> format placeholders — every name/label comparison goes through
/// <see cref="CleanName"/> / <see cref="NormalizeLabel"/> first.
/// </para>
/// </summary>
public static class Lga1155Gates
{
    public const string OcmrVarStoreName = "VARSTORE_OCMR_SETTINGS_NAME";
    public static readonly Guid OcmrVarStoreGuid = new("C05FBA7D-7A92-49E0-BCEE-233B14DCA803");
    public const string OcmrTimingVarStoreName = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";
    public static readonly Guid OcmrTimingVarStoreGuid = new("93C483A1-D3FA-4E92-B437-733B2A346E23");
    public const string HwmOneofVarStoreName = "SetupHWMOneof";

    public const uint CpuIdSandyBridgeBase = 0x000206A0; // 0x206A2..0x206A7 (Sandy Bridge, incl. ES)
    public const uint CpuIdIvyBridgeBase = 0x000306A0;   // 0x306A2..0x306A9 (Ivy Bridge, incl. ES)
    public const uint CpuIdHaswellBase = 0x000306C0;     // 0x306C3 — LGA1150, must NOT match LGA1155
    public const uint CpuIdBroadwellCBase = 0x00040670;  // 0x40671 — LGA1150, must NOT match LGA1155
    private const uint CpuIdMask = 0xFFFFFFF0u;

    public const string GateRejectReason =
        "LGA1155 (Sandy Bridge 0x206A7 / Ivy Bridge 0x306A9) AMI Aptio IV boards only; Z68/P67/Z77/H61 – " +
        "not Haswell 0x306C3, AM4/AM5, X79/X99/X299 or server.";

    private static readonly Regex AnsiRegex = new(@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    private static readonly Regex SpacesRegex = new(@"[ \t]+", RegexOptions.Compiled);
    private static readonly Regex FormatPlaceholderRegex = new(@"%[sd]", RegexOptions.Compiled);

    /// <summary>Strips ANSI SGR colour escapes, collapses doubled percent signs ("100%%" → "100%") and whitespace.</summary>
    public static string NormalizeLabel(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = AnsiRegex.Replace(text, "");
        s = s.Replace("%%", "%", StringComparison.Ordinal);
        return SpacesRegex.Replace(s, " ").Trim();
    }

    /// <summary>
    /// Question-name normaliser: strips ANSI escapes and ASRock <c>%s</c>/<c>%d</c> format placeholders
    /// (e.g. <c>"CPU Load-Line Calibration      \x1b[1;37;m%s\x1b[;;m"</c> → <c>"CPU Load-Line Calibration"</c>).
    /// </summary>
    public static string CleanName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        string s = AnsiRegex.Replace(name, "");
        s = FormatPlaceholderRegex.Replace(s, "");
        return SpacesRegex.Replace(s, " ").Trim();
    }

    /// <summary>True when a question is backed by the named varstore on this platform (GUID aware when present).</summary>
    public static bool IsInVarStore(SetupQuestion q, string name, Guid guid)
    {
        if (q.VarRef == null) return false;
        if (q.VarRef.VarStoreGuid is Guid g) return g == guid;
        return q.VarRef.VarStoreName.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the question lives in the ASUS Ai Tweaker OCMR varstore (C05FBA7D).</summary>
    public static bool InOcmr(SetupQuestion q) => IsInVarStore(q, OcmrVarStoreName, OcmrVarStoreGuid);

    /// <summary>True when the question lives in the main Setup varstore (EC87D643; name fallback when the GUID is absent).</summary>
    public static bool InSetup(SetupQuestion q) =>
        q.VarRef?.VarStoreGuid is Guid g
            ? g == UefiGuids.AmiSetupVarGuid
            : string.Equals(q.VarRef?.VarStoreName, "Setup", StringComparison.OrdinalIgnoreCase);

    /// <summary>Short varstore tag used in previews: "OCMR", "Setup" or the raw vis name.</summary>
    public static string StoreTag(SetupQuestion q)
    {
        if (InOcmr(q)) return "OCMR";
        if (InSetup(q)) return "Setup";
        return string.IsNullOrEmpty(q.VarRef?.VarStoreName) ? "-" : q.VarRef!.VarStoreName;
    }

    /// <summary>Option value whose (ANSI-stripped, normalised) text equals <paramref name="label"/>, else contains it.</summary>
    public static bool TryResolveLabel(SetupQuestion q, string label, out long value)
    {
        value = 0;
        string want = NormalizeLabel(label);
        if (want.Length == 0) return false;
        foreach (var o in q.Options)
            if (NormalizeLabel(o.Text).Equals(want, StringComparison.OrdinalIgnoreCase)) { value = o.Value; return true; }
        foreach (var o in q.Options)
            if (NormalizeLabel(o.Text).Contains(want, StringComparison.OrdinalIgnoreCase)) { value = o.Value; return true; }
        return false;
    }

    /// <summary>Resolves the first label in <paramref name="labels"/> that the question offers.</summary>
    public static bool TryResolveLabelAny(SetupQuestion q, out long value, params string[] labels)
    {
        foreach (string label in labels)
            if (TryResolveLabel(q, label, out value)) return true;
        value = 0;
        return false;
    }

    /// <summary>Display text of the option carrying <paramref name="value"/> (ANSI-stripped), or "0x…" when absent.</summary>
    public static string DescribeValue(SetupQuestion q, long value)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == value);
        return opt != null ? NormalizeLabel(opt.Text) : $"0x{value:X}";
    }

    /// <summary>Parses an integer parameter; <paramref name="defaultValue"/> when absent / not a number.</summary>
    public static int IntParam(IReadOnlyDictionary<string, string>? parameters, string key, int defaultValue = -1)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        if (raw.Length == 0) return defaultValue;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx) ? hx : defaultValue;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : defaultValue;
    }

    /// <summary>Parses a decimal value like "105.0" / "105" — null when absent / unparseable.</summary>
    public static decimal? DecimalParam(IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        if (raw.Length == 0) return null;
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal d) ? d : null;
    }

    /// <summary>True when a parameter value means "do not change this item" (absent / empty / "Leave").</summary>
    public static bool IsLeave(string? val) =>
        string.IsNullOrWhiteSpace(val)
        || val.Trim().Equals("Leave", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a parameter value means "keep the current value" (absent / empty / "Keep" / "Leave").</summary>
    public static bool IsKeep(string? val) =>
        string.IsNullOrWhiteSpace(val)
        || val.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase)
        || val.Trim().Equals("Leave", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Scans the image microcode for Sandy Bridge (0x206A2..0x206A7) / Ivy Bridge (0x306A2..0x306A9) and for the
    /// LGA1150 Haswell (0x306C3) / Broadwell-C (0x40671) CPUIDs that must veto the LGA1155 gate.
    /// </summary>
    public static bool ScanCpuIds(IFirmwareImage image, out bool hasSandyIvy, out bool hasHaswellBroadwell)
    {
        hasSandyIvy = false;
        hasHaswellBroadwell = false;
        if (image is not UefiFirmwareImage uefi) return false;
        foreach (var mc in uefi.MicrocodeEngine.Intel.Scan(uefi))
        {
            uint[] ids = mc.CoveredCpuIds.Length > 0 ? mc.CoveredCpuIds : [mc.PrimaryCpuId];
            foreach (uint id in ids)
            {
                switch (id & CpuIdMask)
                {
                    case CpuIdSandyBridgeBase:
                    case CpuIdIvyBridgeBase:
                        hasSandyIvy = true;
                        break;
                    case CpuIdHaswellBase:
                    case CpuIdBroadwellCBase:
                        hasHaswellBroadwell = true;
                        break;
                }
            }
        }
        return hasSandyIvy || hasHaswellBroadwell;
    }

    /// <summary>True when the image microcode carries a Sandy Bridge or Ivy Bridge CPUID.</summary>
    public static bool HasSandyIvyMicrocode(IFirmwareImage image)
    {
        ScanCpuIds(image, out bool sandyIvy, out _);
        return sandyIvy;
    }

    /// <summary>
    /// True for an AMI Aptio IV LGA1155 image: not AMD (EFS/CBS/AOD), family <see cref="FirmwareFamily.UefiAmiAptio"/>,
    /// Sandy/Ivy microcode present and NO Haswell/Broadwell-C microcode. The per-recipe structural predicate must
    /// still be checked.
    /// </summary>
    public static bool IsLga1155Platform(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        setup ??= image.Setup as UefiSetupModel;
        if (setup == null) return false;
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        ScanCpuIds(image, out bool sandyIvy, out bool haswellBroadwell);
        return sandyIvy && !haswellBroadwell;
    }

    /// <summary>True when the Setup model carries the ASUS Ai Tweaker OCMR varstore (GUID C05FBA7D …).</summary>
    public static bool HasOcmrVarStore(UefiSetupModel setup) =>
        setup.AllQuestions.Any(InOcmr);

    /// <summary>True when a form with this title exists in the model.</summary>
    public static bool HasFormTitled(UefiSetupModel setup, string title) =>
        setup.AllQuestions.Any(q => q.ParentForm != null && CleanName(q.ParentForm.Title).Equals(title, StringComparison.OrdinalIgnoreCase))
        || setup.Forms.Any(f => CleanName(f.Title).Equals(title, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when any form title contains the fragment (after cleaning).</summary>
    public static bool HasFormTitleContaining(UefiSetupModel setup, string fragment) =>
        setup.AllQuestions.Any(q => q.ParentForm != null
            && CleanName(q.ParentForm.Title).Contains(fragment, StringComparison.OrdinalIgnoreCase))
        || setup.Forms.Any(f => CleanName(f.Title).Contains(fragment, StringComparison.OrdinalIgnoreCase));

    /// <summary>Questions whose cleaned name matches (case-insensitive) exactly.</summary>
    public static List<SetupQuestion> Named(UefiSetupModel setup, string name) =>
        setup.AllQuestions.Where(q => CleanName(q.Name).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>True when a question with this cleaned name exists.</summary>
    public static bool HasQuestionNamed(UefiSetupModel setup, string name) => Named(setup, name).Count > 0;

    /// <summary>
    /// True when <see cref="UefiSetupModel.SetOptimalDefault"/> can rewrite this question's default without the
    /// engine's StdDefaults/MfgDefaults dual-sync fallback writing this varstore's offsets into the Setup-layout
    /// AMI StdDefaults record. The main Setup varstore and engine-excluded aux varstores are safe; the ASUS LGA1155
    /// OCMR (C05FBA7D) / TIMING (93C483A1) stores are refused unless an exact NVRAM record or no StdDefaults exists.
    /// </summary>
    public static bool CanWriteRomDefault(UefiSetupModel setup, SetupQuestion q)
    {
        var vr = q.VarRef;
        if (vr == null || vr.IsLegacyCmos) return false;
        Guid? g = vr.VarStoreGuid;
        if (g == UefiGuids.AmiSetupVarGuid) return true;
        if (g is { } gv && (gv == UefiGuids.AmdAodSetupVarGuid || gv == UefiGuids.AmdCbsVarGuid
                            || gv == UefiGuids.AmdPbsVarGuid || gv == UefiGuids.OcmrSettingsVarGuid))
            return true;
        if (setup.NvramDefaults.Any(n => n.Name.Equals(vr.VarStoreName, StringComparison.OrdinalIgnoreCase)))
            return true;
        return !setup.NvramDefaults.Any(n => n.Name.Equals("StdDefaults", StringComparison.OrdinalIgnoreCase)
                                             || n.Name.Equals("MfgDefaults", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Clamps a requested value to the question's declared IFR range.</summary>
    public static long ClampToQuestion(SetupQuestion q, long value)
    {
        if (q.MinValue is long lo && value < lo) value = lo;
        if (q.MaxValue is long hi && value > hi) value = hi;
        return value;
    }
}
