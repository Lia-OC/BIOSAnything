using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared resolution helpers for the older-platform AMD / X79 recipe wave (research/older-platforms-amd-x79.md §4).
/// <list type="bullet">
/// <item><description>Targets key on (varstore GUID, byte offset) + question name - never on QID (QIDs differ per board).</description></item>
/// <item><description>Duplicate HII copies collapse by (store, offset), preferring the visible copy and then the superset option list.</description></item>
/// <item><description>IFR <c>String</c> questions (ASUS OCMR voltage/ratio/BCLK fields) have no numeric default record: the
/// range lives only in the help text, so values are validated against a parsed help range and emitted as an ASCII
/// <c>setup_var_cv</c> runtime write instead of a default rewrite.</description></item>
/// </list>
/// </summary>
internal static class OldAmdHelpers
{
    public static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    public static bool IsApply(IReadOnlyDictionary<string, string>? parameters) =>
        !ModeOf(parameters).Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    public static bool IsKeep(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase);

    public static bool NameIs(SetupQuestion q, string name) =>
        q.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Question lives in the classic Aptio IV Setup varstore (ec87d643 "Setup").</summary>
    public static bool IsOldSetupStore(SetupQuestion q) =>
        q.VarRef != null && (q.VarRef.VarStoreGuid == OldAmdGates.SetupVarGuid
            || (q.VarRef.VarStoreGuid == null && q.VarRef.VarStoreName.Equals(OldAmdGates.SetupVarName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Question lives in the ASUS old-generation OCMR varstore (c05fba7d "VARSTORE_OCMR_SETTINGS_NAME").</summary>
    public static bool IsOldOcmrStore(SetupQuestion q) =>
        q.VarRef != null && (q.VarRef.VarStoreGuid == OldAmdGates.OcmrVarGuid
            || (q.VarRef.VarStoreGuid == null && q.VarRef.VarStoreName.Equals(OldAmdGates.OcmrVarName, StringComparison.OrdinalIgnoreCase)));

    public static string Spot(SetupQuestion q) =>
        q.VarRef == null ? "(no varstore)" : $"{q.VarRef.VarStoreName}+0x{q.VarRef.ByteOffset:X}";

    public static string OfferList(SetupQuestion q) =>
        q.Options.Count == 0 ? "(none)" : string.Join(", ", q.Options.Select(o => o.Text.Trim()).Where(t => t.Length > 0));

    /// <summary>
    /// Collapses HII duplicates by (varstore GUID/name, byte offset). QIDs never enter the key: the same control
    /// exists 2-4x per board with different QIDs and the same offset (e.g. UMA Frame Buffer Size x4 on A88X-PRO,
    /// AMD Turbo CORE technology at OCMR+0xBB/+0xBC). Keeps the visible copy first, then the one with the most
    /// options (superset list), then source order.
    /// </summary>
    public static List<SetupQuestion> DistinctByStoreOffset(IEnumerable<SetupQuestion> matches)
    {
        var order = new List<string>();
        var best = new Dictionary<string, SetupQuestion>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in matches)
        {
            string key = StoreOffsetKey(q);
            if (!best.TryGetValue(key, out var cur))
            {
                best[key] = q;
                order.Add(key);
                continue;
            }
            if (Prefer(q, cur)) best[key] = q;
        }
        return order.Select(k => best[k]).ToList();
    }

    private static string StoreOffsetKey(SetupQuestion q)
    {
        var vr = q.VarRef;
        string store = vr == null ? "-" : (vr.VarStoreGuid?.ToString() ?? vr.VarStoreName);
        return $"{store}:{vr?.ByteOffset ?? -1}";
    }

    private static bool Prefer(SetupQuestion candidate, SetupQuestion current)
    {
        bool candVisible = candidate.Visibility == SetupVisibility.Normal;
        bool curVisible = current.Visibility == SetupVisibility.Normal;
        if (candVisible != curVisible) return candVisible;
        if (candidate.Options.Count != current.Options.Count) return candidate.Options.Count > current.Options.Count;
        return false;
    }

    /// <summary>Resolves a OneOf option by TEXT (exact trimmed match, then prefix) - option encodings/orders differ per board.</summary>
    public static bool TryResolveOption(SetupQuestion q, string label, out long value)
    {
        value = 0;
        string want = (label ?? "").Trim();
        if (want.Length == 0) return false;
        var exact = q.Options.FirstOrDefault(o => o.Text.Trim().Equals(want, StringComparison.OrdinalIgnoreCase));
        if (exact != null) { value = exact.Value; return true; }
        var prefix = q.Options.FirstOrDefault(o => o.Text.Trim().StartsWith(want, StringComparison.OrdinalIgnoreCase));
        if (prefix != null) { value = prefix.Value; return true; }
        return false;
    }

    public static bool TryParseDecimal(string? raw, out double value) =>
        double.TryParse((raw ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public static bool TryParseInt(string? raw, out long value) =>
        long.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static readonly Regex HelpRangeRegex = new(
        @"(?<lo>\d+(?:\.\d+)?)\s*(?:Mhz|MHz)?\s*(?:-|\u2013|\.\.|to)\s*(?<hi>\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses "Valid input value: 100.0Mhz - 600.0Mhz" / "100 - 150" style ranges out of a String question's help
    /// text (ASUS OCMR String items carry their min/max only there; MinValue/MaxValue are 0/0).
    /// </summary>
    public static bool TryParseHelpRange(string? help, out double lo, out double hi)
    {
        lo = hi = 0;
        if (string.IsNullOrWhiteSpace(help)) return false;
        var m = HelpRangeRegex.Match(help);
        if (!m.Success) return false;
        return double.TryParse(m.Groups["lo"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out lo)
            && double.TryParse(m.Groups["hi"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out hi)
            && hi > lo;
    }

    public static string AsciiHex(string text) => Convert.ToHexString(Encoding.ASCII.GetBytes(text));

    /// <summary>True when every character of the value is printable ASCII (what an IFR String field stores).</summary>
    public static bool IsPrintableAscii(string text) => text.Length > 0 && text.All(c => c >= 0x20 && c <= 0x7E);

    /// <summary>
    /// Runtime write for an IFR String field: setup_var_cv writes the ASCII bytes little-endian at the varstore
    /// offset (size = byte count, value = the byte sequence as a LE integer) plus a RU.efi hint. Model-level only:
    /// whether the BIOS consumes ASCII or UTF-16 at the offset is inferred from the IFR String kind.
    /// </summary>
    public static string AsciiRuntimeCommand(SetupQuestion q, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        ulong le = 0;
        for (int i = 0; i < bytes.Length && i < 8; i++) le |= (ulong)bytes[i] << (8 * i);
        var vr = q.VarRef!;
        string sv = $"setup_var_cv {vr.VarStoreName}:0x{vr.ByteOffset:X} 0x{bytes.Length:X} 0x{le:X}";
        string ru = $"RU.efi: Alt+= -> {vr.VarStoreName} -> Offset 0x{vr.ByteOffset:X} -> ASCII \"{text}\" (bytes {AsciiHex(text)}) -> Ctrl+W";
        return $"{q.Name.Trim()}: {sv}  |  {ru}";
    }
}
