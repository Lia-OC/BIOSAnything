using System.Globalization;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Platform gate shared by the Intel 100/200/300/400/500-series (LGA1151 / LGA1200 consumer desktop)
/// recipes (research/recipe-specs-intel-300-500.md §1.3).
/// Name matching alone is not enough: the very same knobs (AVX2 Ratio Offset, Core N Max Ratio,
/// AC Loadline, Thermal Velocity Boost, OverClocking Performance Menu, DIGI+ VRM) also exist on
/// Z790 (Alder/Raptor Lake) and partially on W790 / X299, so the gate is:
///   1. reject AMD (EFS / AM5 AodDxe / CBS / PBS / AODSetup varstores);
///   2. reject HEDT / server varstore fingerprints (SocketIioConfig / SocketSetup / SocketMemoryConfig);
///   3. require at least one Intel microcode CPUID inside the SKL/KBL/CFL/CFL-R/CML/RKL allow-list
///      (mask 0xFFFFFFF0): 0x506E0, 0x906E0, 0xA0650, 0xA0670.
/// </summary>
internal static class IntelConsumerGates
{
    public const string RejectReason =
        "Intel 100–500-series consumer desktop only (LGA1151/LGA1200: Skylake/Kaby Lake/Coffee Lake/Comet Lake/Rocket Lake " +
        "microcode 0x506E0 / 0x906E0 / 0xA0650 / 0xA0670); does not apply to AM4/AM5, X299, W790, Z790 or C621.";

    private static readonly uint[] CpuIdMasks =
    [
        0x000506E0u, // Skylake / Kaby Lake
        0x000906E0u, // Coffee Lake / Coffee Lake Refresh
        0x000A0650u, // Comet Lake
        0x000A0670u, // Rocket Lake
    ];

    /// <summary>True for Intel consumer desktop 100..500-series ROMs only (see class summary).</summary>
    public static bool IsIntelConsumerDesktop(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (RecipeSetupHelpers.IsAmdPlatform(image, setup)) return false;
        if (image is not UefiFirmwareImage uefi) return false;
        setup ??= image.Setup as UefiSetupModel;
        if (setup == null) return false;

        // HEDT / server fingerprints: X299 (SocketIioConfig), Purley/Whitley C621/C621A (SocketSetup +
        // SocketMemoryConfig), W790/Sapphire Rapids (SocketMemoryConfig variants).
        if (setup.Browser.VarStores.Any(v =>
                v.Name.Contains("SocketIioConfig", StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains("SocketSetup", StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains("SocketMemoryConfig", StringComparison.OrdinalIgnoreCase)))
            return false;

        foreach (var mc in uefi.MicrocodeEngine.Intel.Scan(uefi))
        {
            uint[] ids = mc.CoveredCpuIds.Length > 0 ? mc.CoveredCpuIds : [mc.PrimaryCpuId];
            foreach (uint id in ids)
            {
                uint mask = id & 0x00FFFFF0u;
                if (Array.IndexOf(CpuIdMasks, mask) >= 0) return true;
            }
        }
        return false;
    }

    /// <summary>True when a setup question (trimmed, case-insensitive) has exactly this name.</summary>
    public static bool HasQuestionNamed(UefiSetupModel setup, string name) =>
        setup.AllQuestions.Any(q => q.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when any form title contains the fragment (e.g. "DIGI+ VRM", "Digi+ Power Control").</summary>
    public static bool HasFormTitleContaining(UefiSetupModel setup, string fragment) =>
        setup.AllQuestions.Any(q => q.ParentForm != null
            && q.ParentForm.Title.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    /// <summary>Default / "leave unchanged" target for a matched question.</summary>
    public static long DefaultTarget(SetupQuestion q) =>
        q.OptimalDefault ?? (q.Options.Count > 0 ? q.Options[0].Value : 0L);

    /// <summary>Clamps a requested value to the question's declared IFR range (never invents a value above maxValue).</summary>
    public static long ClampToQuestion(SetupQuestion q, long value)
    {
        if (q.MinValue is long lo && value < lo) value = lo;
        if (q.MaxValue is long hi && value > hi) value = hi;
        return value;
    }

    /// <summary>Exact option-text lookup (trimmed, case-insensitive). Never resolves by raw index.</summary>
    public static bool TryExactText(SetupQuestion q, string label, out long value)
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

    /// <summary>First Enabled-like / Disabled-like option by text.</summary>
    public static bool TryOnOff(SetupQuestion q, bool enabled, out long value)
    {
        value = 0;
        foreach (var o in q.Options)
        {
            if (enabled ? RecipeSetupHelpers.IsEnabledLabel(o.Text) : RecipeSetupHelpers.IsDisabledLabel(o.Text))
            {
                value = o.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>Parses an integer parameter ("-1" default when absent/unparseable).</summary>
    public static int IntParam(IReadOnlyDictionary<string, string>? parameters, string key, int defaultValue = -1)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : defaultValue;
    }

    /// <summary>Parses the leading integer of a value like "600KHz" / "600"; -1 when absent.</summary>
    public static int LeadingIntParam(IReadOnlyDictionary<string, string>? parameters, string key)
    {
        string raw = RecipeSetupHelpers.GetParam(parameters, key, "");
        if (raw.Length == 0) return -1;
        int i = 0;
        while (i < raw.Length && char.IsDigit(raw[i])) i++;
        return i > 0 && int.TryParse(raw[..i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1;
    }

    /// <summary>True when a param value is the literal "Leave" (or empty), i.e. "do not change this item".</summary>
    public static bool IsLeave(string? val) =>
        string.IsNullOrWhiteSpace(val) || val.Trim().Equals("Leave", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a param value expresses a positive boolean (true/1/yes/on).</summary>
    public static bool IsTrue(string? val) =>
        val != null && (val.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
                        || val.Trim().Equals("1", StringComparison.OrdinalIgnoreCase)
                        || val.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)
                        || val.Trim().Equals("on", StringComparison.OrdinalIgnoreCase));
}
