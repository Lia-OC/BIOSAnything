using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Platform gate and name/option helpers for the LGA1150 (Haswell / Haswell Refresh / Devil's Canyon,
/// Broadwell-C) recipe wave (research/older-platforms-lga1150.md §4).
/// <para>
/// The gate is family + Setup-shape, never microcode-string only: the ROM must be an AMI Aptio IV
/// image (all ASUS Z87/Z97/H81/B85 `.CAP`s classify as <see cref="FirmwareFamily.UefiAmiAptio"/>)
/// and carry an Intel Haswell (<c>0x306C3</c>) or Broadwell-C (<c>0x40671</c>) microcode update.
/// Per-recipe structural predicates (a <c>CPU Strap</c> OneOf that offers <c>125MHz</c>, the
/// <c>DRAM Timing Control</c> form, the Ai Tweaker OCMR varstore) are layered on top by each recipe.
/// </para>
/// <para>
/// The Ai Tweaker varstores use a different GUID from the AMD OCMR store and are NOT on the engine's
/// AMD aux-varstore exclusion list, so the base class refuses to rewrite their ROM defaults: without
/// that guard the engine's StdDefaults dual-sync fallback would write OCMR offsets into the Setup-layout
/// AMI StdDefaults record (same corruption class as notes §56). They are unlocked + exported as
/// runtime <c>setup_var_cv</c> commands instead.
/// </para>
/// </summary>
public static class Lga1150Gates
{
    public const string OcmrVarStoreName = "VARSTORE_OCMR_SETTINGS_NAME";
    public static readonly Guid OcmrVarStoreGuid = new("C05FBA7D-7A92-49E0-BCEE-233B14DCA803");
    public const string OcmrTimingVarStoreName = "VARSTORE_OCMR_TIMING_SETTINGS_NAME";
    public static readonly Guid OcmrTimingVarStoreGuid = new("93C483A1-D3FA-4E92-B437-733B2A346E23");
    public const string HwmOneofVarStoreName = "SetupHWMOneof";

    public const uint CpuIdHaswell = 0x000306C3;
    public const uint CpuIdBroadwellC = 0x00040671;
    private const uint CpuIdMask = 0xFFFFFFF0u;
    private const uint HaswellBase = 0x000306C0u;
    private const uint BroadwellBase = 0x00040670u;

    /// <summary>Intel closed the BCLK base-clock loophole on 306C3 with the 2016 microcode refresh (rev 0x24 on
    /// every ASUS 2018 re-issue) — a strap/BCLK overclock needs an older revision (bit-tech, Feb 2016).</summary>
    public const uint HaswellRevBclkClosed = 0x24;

    public const string GateRejectReason =
        "LGA1150 (Haswell / Haswell Refresh / Devil's Canyon 0x306C3, Broadwell-C 0x40671) AMI Aptio IV boards only; " +
        "does not apply to AM4/AM5, Skylake 100/200-series, HEDT X299/W790 or server C621 ROMs.";

    private static readonly Regex AnsiRegex = new(@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    private static readonly Regex SpacesRegex = new(@"[ \t]+", RegexOptions.Compiled);

    /// <summary>Strips ANSI SGR colour escapes (ASUS option text carries <c>'\x1b[1;31;m140%'</c>) and
    /// collapses the doubled percent sign found in several LGA1150 string packs ("100%%").</summary>
    public static string NormalizeLabel(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = AnsiRegex.Replace(text, "");
        s = s.Replace("%%", "%", StringComparison.Ordinal);
        return SpacesRegex.Replace(s, " ").Trim();
    }

    /// <summary>True when a question is backed by the named varstore on this platform (GUID aware when present).</summary>
    public static bool IsInVarStore(SetupQuestion q, string name, Guid guid)
    {
        if (q.VarRef == null) return false;
        if (q.VarRef.VarStoreGuid is Guid g) return g == guid;
        return q.VarRef.VarStoreName.Equals(name, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>Display text of the option carrying <paramref name="value"/> (ANSI-stripped), or "0x…" when absent.</summary>
    public static string DescribeValue(SetupQuestion q, long value)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == value);
        return opt != null ? NormalizeLabel(opt.Text) : $"0x{value:X}";
    }

    /// <summary>Parses an integer parameter; -1 when absent / not a number.</summary>
    public static int IntParam(IReadOnlyDictionary<string, string>? parameters, string key, int defaultValue = -1)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        if (raw.Length == 0) return defaultValue;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx) ? hx : defaultValue;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : defaultValue;
    }

    /// <summary>Parses the leading integer of a value like "600KHz" / "9"; -1 when absent.</summary>
    public static int LeadingInt(IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        if (raw.Length == 0) return -1;
        int i = 0;
        while (i < raw.Length && char.IsDigit(raw[i])) i++;
        return i > 0 && int.TryParse(raw[..i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1;
    }

    /// <summary>True when a parameter value means "do not change this item" (absent / empty / "Leave" / "Keep" / "Auto").</summary>
    public static bool IsLeave(string? val) =>
        string.IsNullOrWhiteSpace(val)
        || val.Trim().Equals("Leave", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Scans the image microcode for Haswell (<c>0x306C3</c>) and Broadwell-C (<c>0x40671</c>).
    /// <paramref name="maxHaswellRev"/> is the highest 306C3 revision present (0 when none) — used for the
    /// "BCLK closed by microcode" warning.
    /// </summary>
    public static bool HasHaswellOrBroadwellMicrocode(IFirmwareImage image, out uint maxHaswellRev, out bool hasBroadwell)
    {
        maxHaswellRev = 0;
        hasBroadwell = false;
        bool hasHaswell = false;
        if (image is not UefiFirmwareImage uefi) return false;
        foreach (var mc in uefi.MicrocodeEngine.Intel.Scan(uefi))
        {
            uint[] ids = mc.CoveredCpuIds.Length > 0 ? mc.CoveredCpuIds : [mc.PrimaryCpuId];
            foreach (uint id in ids)
            {
                switch (id & CpuIdMask)
                {
                    case HaswellBase:
                        hasHaswell = true;
                        if (mc.Revision > maxHaswellRev) maxHaswellRev = mc.Revision;
                        break;
                    case BroadwellBase:
                        hasBroadwell = true;
                        break;
                }
            }
        }
        return hasHaswell || hasBroadwell;
    }

    /// <summary>
    /// True for an AMI Aptio IV LGA1150 image: not AMD (EFS/CBS/AOD), family <see cref="FirmwareFamily.UefiAmiAptio"/>
    /// and carrying Haswell or Broadwell-C microcode. The per-recipe structural predicate must still be checked.
    /// </summary>
    public static bool IsLga1150Platform(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (image.Family != FirmwareFamily.UefiAmiAptio) return false;
        setup ??= image.Setup as UefiSetupModel;
        if (setup == null) return false;
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        return HasHaswellOrBroadwellMicrocode(image, out _, out _);
    }

    /// <summary>True when the Setup model carries the ASUS Ai Tweaker OCMR varstore (GUID C05FBA7D …).</summary>
    public static bool HasOcmrVarStore(UefiSetupModel setup) =>
        setup.AllQuestions.Any(q => IsInVarStore(q, OcmrVarStoreName, OcmrVarStoreGuid));

    /// <summary>True when a form with this title exists in the model.</summary>
    public static bool HasFormTitled(UefiSetupModel setup, string title) =>
        setup.AllQuestions.Any(q => q.ParentForm != null && q.ParentForm.Title.Trim().Equals(title, StringComparison.OrdinalIgnoreCase))
        || setup.Forms.Any(f => f.Title.Trim().Equals(title, StringComparison.OrdinalIgnoreCase));

    /// <summary>Questions whose trimmed name matches (case-insensitive) exactly.</summary>
    public static List<SetupQuestion> Named(UefiSetupModel setup, string name) =>
        setup.AllQuestions.Where(q => q.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
}
