using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Gates, name normalisation and option-text resolvers shared by the memory-OC recipe pack
/// (research/memory-oc-recipe-pack-2026-12-28.md §5 G1/G4/G7/G8).
/// <para>
/// Kept in its own file so the pack never edits the shared recipe bases: several units build on those
/// concurrently.
/// </para>
/// </summary>
internal static class MemOcGates
{
    // ---------------------------------------------------------------- G1: display-name normaliser

    // HII "biospath" markup left in AMI/EDK-II vendor string packages (ASRock X870E Taichi, MSI AM5):
    //   \x1b{f3#  \x1b{w1430#  \x1b{a1#              display attributes        -> drop the tag
    //   \x1b{p200#\x1b[1;37;m%d.%03dV\x1b[;;m       value-display suffix      -> truncate here
    //   \x1b[1;37;m  \x1b[;;m                        ANSI SGR                  -> drop
    // Order matters: truncate at the first \x1b{p<digits># suffix, then drop attribute tags, then CSI.
    private static readonly Regex PrintSuffixTag = new(@"\x1b\{p\d+#.*$", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttrTag = new(@"\x1b\{[^{}]*?[#}]", RegexOptions.Compiled);
    private static readonly Regex CsiSgr = new(@"\x1b\[[0-9;]*m", RegexOptions.Compiled);

    /// <summary>
    /// Normalises a Setup question prompt before it is pattern-matched: drops the HII value-display suffix and
    /// attribute markup, then trims. <see cref="SetupQuestion.Name"/> itself is never modified (display only).
    /// </summary>
    public static string CleanQuestionName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = PrintSuffixTag.Replace(raw, "");
        s = AttrTag.Replace(s, "");
        s = CsiSgr.Replace(s, "");
        return s.Trim(' ', '#', '-', '\t');
    }

    // ---------------------------------------------------------------- G7: XMP profile form exclusion

    /// <summary>
    /// True for the per-DIMM <c>XMP User Profile DIMMA1…B2</c> tables (MSI Z790/Z690): they repeat
    /// <c>tRFC1</c> / <c>DRAM Voltage</c> / <c>Command Rate</c> per DIMM and rewriting them corrupts every stored
    /// XMP profile the user can load.
    /// </summary>
    public static bool InXmpProfileForm(SetupQuestion q) =>
        q.ParentForm?.Title is { } title
        && title.TrimStart().StartsWith("XMP User Profile", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- G8: menu path for String-only targets

    /// <summary>Parent form title (menu page) of a question, or null when the parser did not record one.</summary>
    public static string? MenuPath(SetupQuestion q)
    {
        string? title = q.ParentForm?.Title?.Trim();
        return string.IsNullOrEmpty(title) ? null : title;
    }

    /// <summary>"VARSTORE+0xOFFSET" tag for preview steps (empty when the question has no resolved VarStore).</summary>
    public static string StoreTag(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.ByteOffset >= 0
            ? $"{q.VarRef.VarStoreName}+0x{q.VarRef.ByteOffset:X}"
            : "no-varstore";

    // ---------------------------------------------------------------- G4: String/Numeric twin resolver

    public static SetupQuestion? FindStringTwin(UefiSetupModel setup, SetupQuestion q) =>
        FindTwin(setup, q, SetupQuestionKind.String);

    public static SetupQuestion? FindNumericTwin(UefiSetupModel setup, SetupQuestion q) =>
        setup.AllQuestions.FirstOrDefault(c => c.Kind == SetupQuestionKind.Numeric && IsTwin(q, c));

    private static SetupQuestion? FindTwin(UefiSetupModel setup, SetupQuestion q, SetupQuestionKind want)
    {
        SetupQuestion? fallback = null;
        foreach (var c in setup.AllQuestions)
        {
            if (c.Kind != want || ReferenceEquals(c, q) || !IsTwin(q, c)) continue;
            // Prefer the copy on the same menu page: ASUS repeats the VDD/VDDQ pair on both
            // "Extreme Tweaker" and the suppressed "Advanced Memory Voltages" page.
            if (string.Equals(c.ParentForm?.Title?.Trim(), q.ParentForm?.Title?.Trim(), StringComparison.OrdinalIgnoreCase))
                return c;
            fallback ??= c;
        }
        return fallback;
    }

    private static bool IsTwin(SetupQuestion a, SetupQuestion b) =>
        a.VarRef != null && b.VarRef != null
        && string.Equals(a.VarRef.VarStoreName, b.VarRef.VarStoreName, StringComparison.OrdinalIgnoreCase)
        && CleanQuestionName(a.Name).Equals(CleanQuestionName(b.Name), StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- platform gates (§6)

    private static readonly Guid Lga1700SiInitPreMemFspGuid = new("D9117BD7-0807-4F38-B773-AD86A791EAFC");
    private static readonly Guid Lga1851SiInitPreMemFspGuid = new("5B7CC220-E183-481C-87F4-27A92D8DB88F");

    public const string IntelDdr5RejectReason =
        "Intel DDR5 desktop only (Z690/Z790/Z890 and their B/H siblings); DDR4 boards use the DDR4 recipes " +
        "(uefi.intel-odt-rtt-ddr4 / uefi.amd-dram-timing-clamps family), AMD uses the AM5/AM4 recipes, and " +
        "X299/W790/C621 HEDT plus OEM laptops are excluded.";

    public const string IntelDesktopRejectReason =
        "Intel desktop only (not AMD, not the X299/W790/C621 HEDT/Purley family, not an OEM laptop).";

    /// <summary>
    /// DDR4/DDR5 generation signal for the Intel DRAM-rail recipe: the DDR5 desktop shape (LGA1700/LGA1851
    /// SiInitPreMemFsp PEIM + DDR5 Setup names, <see cref="IsIntelDdr5Desktop"/>), a 100–500-series consumer CPUID
    /// (Skylake–Rocket Lake, <see cref="IntelConsumerGates.IsIntelConsumerDesktop"/>) or a DDR4/DDR5 question name.
    /// DDR3 boards (H61/Z77/X79: Sandy/Ivy microcode, no DDR4/DDR5 vocabulary) fail this test — their DRAM-voltage
    /// numerics are a different generation and the recipe's mV presets would be refused by the ROM minimum anyway.
    /// </summary>
    public static bool HasIntelDdr4OrDdr5Signal(IFirmwareImage image, UefiSetupModel setup)
    {
        if (IsIntelDdr5Desktop(image, setup)) return true;
        if (IntelConsumerGates.IsIntelConsumerDesktop(image, setup)) return true;
        return setup.AllQuestions.Any(q =>
            q.Name.Contains("DDR4", StringComparison.OrdinalIgnoreCase)
            || q.Name.Contains("DDR5", StringComparison.OrdinalIgnoreCase));
    }

    public const string Am5RejectReason =
        "AMD AM5 (Zen 4/5) DDR5 only (requires an AM5 marker - the AodDxe module, Zen 4/5 microcode, EXPO/DDR5 " +
        "Setup vocabulary - plus a positive AMD marker); AM4, Intel and AMD HEDT/EPYC are rejected.";

    public const string Am4RejectReason =
        "AMD AM4 (DDR4) only - AM5 uses uefi.amd-am5-odt-rtt; Intel uses uefi.intel-odt-rtt-ddr4.";

    /// <summary>Intel desktop: not AMD, not the X299/W790/C621 SocketMemoryConfig family, not an OEM laptop.</summary>
    public static bool IsIntelDesktop(IFirmwareImage image, UefiSetupModel setup) =>
        !RecipeSetupHelpers.IsAmdPlatform(image, setup)
        && !HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup)
        && !OemLaptopGates.IsOemLaptop(image);

    /// <summary>
    /// Intel DDR5 desktop: <see cref="IsIntelDesktop"/> <b>and</b> the LGA1700 (0xD9117BD7) or LGA1851 (0x5B7CC220)
    /// SiInitPreMemFsp PEIM <b>and</b> DDR5 vocabulary in Setup (same predicate as
    /// <c>uefi.intel-ddr5-training-policy</c>). Z170–Z590 DDR4 boards have neither the PEIM nor DDR5 names.
    /// </summary>
    public static bool IsIntelDdr5Desktop(IFirmwareImage image, UefiSetupModel setup)
    {
        if (!IsIntelDesktop(image, setup)) return false;
        bool hasFsp = image is UefiFirmwareImage uefi
            && (RecipeSetupHelpers.HasFfsGuid(uefi, Lga1700SiInitPreMemFspGuid)
                || RecipeSetupHelpers.HasFfsGuid(uefi, Lga1851SiInitPreMemFspGuid));
        return hasFsp && setup.AllQuestions.Any(q => q.Name.Contains("DDR5", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// AM5: <c>TrainingGates.IsAm5TrainingPlatform</c> (AM5 marker AND a positive AMD marker with the Intel and
    /// AMD-HEDT vetoes). Never gate an AMD recipe on <see cref="RecipeSetupHelpers.IsAm5Platform"/> alone — that is
    /// TRUE on Z790/Z890 because their Setup spells "DDR5" in 'DDR5 DFE Gain', 'DDR5 ODT Timing Config', ...
    /// </summary>
    public static bool IsAm5(IFirmwareImage image, UefiSetupModel setup) =>
        TrainingGates.IsAm5TrainingPlatform(image, setup);

    /// <summary>AM4: <c>Am4Gates.IsAm4Platform</c> (AMD-and-not-AM5 with the Intel/HEDT/EPYC vetoes and an AM4 marker).</summary>
    public static bool IsAm4(IFirmwareImage image, UefiSetupModel setup) =>
        Am4Gates.IsAm4Platform(image, setup);

    // ---------------------------------------------------------------- option-text resolution (never by raw value)

    /// <summary>Exact option text (trimmed, case-insensitive).</summary>
    public static bool TryExactLabel(SetupQuestion q, string label, out long value)
    {
        value = 0;
        string want = label.Trim();
        foreach (var o in q.Options)
        {
            if (o.Text.Trim().Equals(want, StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>Exact text first, then a text that starts with the label (e.g. "RTT_OFF" / "RTT_OFF (Disable)").</summary>
    public static bool TryLabelOrPrefix(SetupQuestion q, string label, out long value)
    {
        if (TryExactLabel(q, label, out value)) return true;
        value = 0;
        string want = label.Trim();
        foreach (var o in q.Options)
        {
            if (o.Text.Trim().StartsWith(want, StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>True when the question offers an option whose text equals (or starts with) the label.</summary>
    public static bool HasLabel(SetupQuestion q, string label) => TryLabelOrPrefix(q, label, out _);

    /// <summary>
    /// RZQ-parenthesis alphabet (AM5): "RZQ (240)", "RZQ/2 (120)", "RZQ/0.5 (480)", "RZQ/6 (40)". The ohm value is the
    /// number inside the trailing parentheses; matching is on that text, never on the option value (the encodings
    /// differ per vendor: ASUS Auto=0, ASRock Auto=255, ...).
    /// </summary>
    public static bool TryResolveParenOhm(SetupQuestion q, double ohms, out long value)
    {
        value = 0;
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            int open = t.LastIndexOf('(');
            int close = t.LastIndexOf(')');
            if (open < 0 || close <= open) continue;
            string inner = t[(open + 1)..close].Trim();
            if (!double.TryParse(inner, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) continue;
            if (Math.Abs(v - ohms) <= 0.05)
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Leading-number alphabet: "40 ohm" / "34.3 ohms" (AM5 Processor ODT / AM4 ProcODT + OCMR ODT RTT) and
    /// "80 DRAM Clock" (Intel DDR4 Skew Control). Parses the leading numeric token and accepts when the remainder is
    /// empty, an ohm word or "DRAM Clock". Tolerance 0.35 so 34 also resolves the "34.3 ohms" label.
    /// </summary>
    public static bool TryResolveLeadingOhm(SetupQuestion q, double ohms, out long value)
    {
        value = 0;
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Length == 0) continue;
            int i = 0;
            while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.')) i++;
            if (i == 0) continue;
            if (!double.TryParse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) continue;
            string rest = t[i..].TrimStart();
            bool restOk = rest.Length == 0
                          || rest.StartsWith("ohm", StringComparison.OrdinalIgnoreCase)
                          || rest.StartsWith("DRAM Clock", StringComparison.OrdinalIgnoreCase);
            if (!restOk) continue;
            if (Math.Abs(v - ohms) <= 0.35)
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// RZQ-token alphabet (AM4 AOD): "RZQ/4" = 60 Ω, "RZQ/5" = 48, "RZQ/6" = 40, "RZQ/7" = 34, "RZQ/3" = 80,
    /// "RZQ/2" = 120, "RZQ/1" = 240 (RZQ = 240 Ω nominal). Matches the exact "RZQ/n" token, never the value.
    /// </summary>
    public static bool TryResolveRzqToken(SetupQuestion q, double ohms, out long value)
    {
        value = 0;
        if (ohms <= 0) return false;
        double n = 240.0 / ohms;
        int rounded = (int)Math.Round(n);
        if (Math.Abs(240.0 / rounded - ohms) > 0.35) return false;
        string token = $"RZQ/{rounded}";
        foreach (var o in q.Options)
        {
            if (o.Text.Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Volt-label alphabet (Intel DDR4 SaSetup "Memory Voltage" OneOf): "1.10 Volts" = 1100, "1.45 Volts" = 1450.
    /// Parsed from the option text so a request is resolved by label, not by the option's raw mV value.
    /// </summary>
    public static bool TryResolveVoltOption(SetupQuestion q, long millivolts, out long value)
    {
        value = 0;
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (!t.EndsWith("Volts", StringComparison.OrdinalIgnoreCase)
                && !t.EndsWith("Volt", StringComparison.OrdinalIgnoreCase)
                && !t.EndsWith("V", StringComparison.OrdinalIgnoreCase)) continue;
            int i = 0;
            while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.')) i++;
            if (i == 0) continue;
            if (!double.TryParse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) continue;
            if (Math.Abs(v * 1000.0 - millivolts) <= 0.5)
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>True when a OneOf option list looks like a voltage list (offers at least one "N.NN Volts" label).</summary>
    public static bool HasVoltLabels(SetupQuestion q) =>
        q.Options.Any(o => o.Text.Trim().EndsWith("Volts", StringComparison.OrdinalIgnoreCase));

    /// <summary>The volt-label options of a OneOf, for a "board offers only ..." note.</summary>
    public static string VoltLabelList(SetupQuestion q) =>
        string.Join(", ", q.Options.Select(o => o.Text.Trim())
            .Where(t => t.EndsWith("Volts", StringComparison.OrdinalIgnoreCase))
            .Select(t => t[..^"Volts".Length].Trim())
            .Where(t => t.Length > 0)
            .Take(8));
}
