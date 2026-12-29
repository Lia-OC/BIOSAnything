using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Shared UEFI Setup option resolution and runtime command formatting helpers for Wave 8 recipes.
/// </summary>
internal static class RecipeSetupHelpers
{

    // QC perf: compiled once instead of Regex.IsMatch(..., pattern) per question (2,000+ calls per Preview).
    private static readonly Regex ExpoMarkerRegex = new(@"\bEXPO\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Ddr5MarkerRegex = new(@"\bDDR5\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static readonly IReadOnlyList<FirmwareFamily> AllUefiFamilies =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiInsydeH2O,
        FirmwareFamily.UefiPhoenixSct,
        FirmwareFamily.UefiGeneric,
    ];

    public static bool IsHiddenOrLocked(SetupQuestion q) =>
        q.Visibility != SetupVisibility.Normal
        || q.Suppressions.Any(s => s.Active && s.CanToggle)
        || (q.EngineTag is BQ { FpMatch: >= 0 } bq && bq.AccessBits != 0 && bq.AccessBits != 0x04);

    public static bool UnlockQuestion(UefiSetupModel setup, SetupQuestion q)
    {
        bool changed = false;
        foreach (var s in q.Suppressions)
            if (s.Active && s.CanToggle && setup.SetSuppressionActive(s, false, out _))
                changed = true;
        if (setup.SetAccessLevel(q, SetupAccessLevel.User, out _))
            changed = true;
        return changed;
    }

    /// <summary>
    /// Option-text predicates for boolean toggles. AMI Aptio / Insyde menus spell the same toggle either
    /// "Enabled/Disabled" (ASUS) or "Enable/Disable" (Intel reference, X299/C621 Socket* forms: "Hyper-Threading
    /// [ALL]" = Disable/Enable, VT-d = Enable/Disable). Matching only the "-d" spelling made toggle recipes
    /// report "no resolvable toggle" on those boards, so the recipe never applied there.
    /// </summary>
    public static bool IsEnabledLabel(string text) =>
        text.StartsWith("Enable", StringComparison.OrdinalIgnoreCase)
        || text.Equals("On", StringComparison.OrdinalIgnoreCase);

    public static bool IsDisabledLabel(string text) =>
        text.StartsWith("Disable", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Off", StringComparison.OrdinalIgnoreCase);

    public static long ResolveDisabledValue(SetupQuestion q)
    {
        var opt = q.Options.FirstOrDefault(o => IsDisabledLabel(o.Text));
        return opt?.Value ?? 0L;
    }

    public static long ResolveEnabledValue(SetupQuestion q)
    {
        var opt = q.Options.FirstOrDefault(o => IsEnabledLabel(o.Text));
        return opt?.Value ?? 1L;
    }

    /// <summary>
    /// Like ResolveByPreferredLabels but returns false instead of silently falling back to
    /// OptimalDefault / the first option / 0 when none of the labels match. Use this whenever a
    /// missing label must skip the question rather than write a wrong value (e.g. '1N' matched
    /// nothing on a string question with options 'CD/DVD Drive'... and wrote 0).
    /// </summary>
    public static bool TryResolveByPreferredLabels(SetupQuestion q, out long value, params string[] preferredLabels)
    {
        foreach (string pref in preferredLabels)
        {
            if (string.IsNullOrWhiteSpace(pref)) continue;
            var exact = q.Options.FirstOrDefault(o => o.Text.Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { value = exact.Value; return true; }
            var contains = q.Options.FirstOrDefault(o => o.Text.Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (contains != null) { value = contains.Value; return true; }
        }
        value = 0;
        return false;
    }

    public static long ResolveByPreferredLabels(SetupQuestion q, params string[] preferredLabels)
    {
        foreach (string pref in preferredLabels)
        {
            if (string.IsNullOrWhiteSpace(pref)) continue;
            var exact = q.Options.FirstOrDefault(o => o.Text.Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact.Value;
            var contains = q.Options.FirstOrDefault(o => o.Text.Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (contains != null) return contains.Value;
        }
        return q.OptimalDefault ?? q.Options.FirstOrDefault()?.Value ?? 0L;
    }

    public static string DescribeOption(SetupQuestion q, long val)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == val);
        return opt != null ? opt.Text : $"0x{val:X}";
    }

    /// <summary>QC D12: skips the question when it has no default (previously `?? 0L` emitted 'write 0').</summary>
    public static void AppendRuntimeCommand(UefiSetupModel setup, SetupQuestion q, long? val, List<string> dst)
    {
        if (val.HasValue) AppendRuntimeCommand(setup, q, val.Value, dst);
    }

    public static void AppendRuntimeCommand(UefiSetupModel setup, SetupQuestion q, long val, List<string> dst)
    {
        // A SubmenuRef has no value of its own: UefiSetupModel.ResolveSubmenuRefVarStore borrows the target
        // form's varstore at ByteOffset 0, so a numeric command for it would target an unrelated first byte.
        if (q.Kind is SetupQuestionKind.SubmenuRef or SetupQuestionKind.Unknown) return;
        string? sv = setup.ExportRuntimeCommand(q, val);
        string? ami = FormatAmiSetupWriterCommand(q, val);
        if (!string.IsNullOrEmpty(sv) && !string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {sv}  |  {ami}");
        else if (!string.IsNullOrEmpty(sv))
            dst.Add($"{q.Name}: {sv}");
        else if (!string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {ami}");
    }

    /// <summary>
    /// QC 2026-12-28: the <c>amisetupwriter 0xOFF 0xVAL</c> companion is only meaningful for a real named
    /// non-CMOS varstore at a positive offset. Previously every non-null VarRef produced one, so a
    /// SubmenuRef-style borrowed ref (store borrowed from the target form, ByteOffset 0) or a ref with no
    /// varstore name emitted a misleading <c>amisetupwriter 0x0 0x0</c> (offset 0 of the Setup variable, not
    /// the borrowed store). The setup_var_cv / RU.efi form still carries the full store:offset target.
    /// <para>
    /// QC 2026-12-29 (F7): <c>amisetupwriter</c> only ever writes the AMI <c>Setup</c> variable, so the command
    /// is emitted only for a question whose VarStore is named <c>Setup</c>. Appending it for PchSetup / SaSetup /
    /// AmdSetupRPL / SocketMemoryConfig / OCMR items would write offset <c>X</c> of the <c>Setup</c> variable
    /// instead — the wrong byte on a board where Setup happens to populate that offset. Same rule as
    /// <see cref="ServerGates.AppendRuntimeCommand"/>.
    /// </para>
    /// </summary>
    internal static string? FormatAmiSetupWriterCommand(SetupQuestion q, long val)
    {
        if (q.Kind is SetupQuestionKind.SubmenuRef or SetupQuestionKind.Unknown) return null;
        var vr = q.VarRef;
        if (vr == null || vr.IsLegacyCmos) return null;
        if (string.IsNullOrWhiteSpace(vr.VarStoreName) || vr.VarStoreName == "-") return null;
        if (!vr.VarStoreName.Equals("Setup", StringComparison.OrdinalIgnoreCase)) return null;
        if (vr.ByteOffset <= 0) return null;
        return $"amisetupwriter 0x{vr.ByteOffset:X} 0x{val:X}";
    }

    public static string GetParam(IReadOnlyDictionary<string, string>? parameters, string key, string defaultValue)
    {
        if (parameters != null)
        {
            foreach (var kv in parameters)
                if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return kv.Value.Trim();
        }
        return defaultValue;
    }

    /// <summary>
    /// Validates the <c>Mode</c> override (<c>--param Mode=...</c>) against the recipe's declared
    /// <see cref="ModRecipeParameter"/> list (QC2-015). <c>Mode</c> is the one parameter every parameterized recipe
    /// interprets as a behaviour switch, and the bases used to treat <em>any</em> value other than
    /// <c>UnlockOnly</c> as the default-rewriting Apply mode — so a typo such as <c>Mode=Applyy</c> silently
    /// rewrote Setup defaults instead of being rejected. A supplied Mode must now be one of the declared
    /// <see cref="ModRecipeParameter.AllowedValues"/> (case-insensitive; <c>Apply</c>/<c>UnlockOnly</c> when the
    /// recipe declares none). Other parameters are deliberately NOT rejected here: numeric/enum values such as
    /// <c>CommandRate=4T</c> or <c>VrmSwitchingKhz=100KHz</c> are clamped or skipped by each recipe with a note in
    /// the preview steps, which is the established contract (Am4RecipeTests, Intel300500RecipeTests).
    /// Returns an error message, or null when the Mode override is valid (or absent).
    /// </summary>
    public static string? ValidateParameters(IReadOnlyList<ModRecipeParameter>? declared, IReadOnlyDictionary<string, string>? supplied)
    {
        if (supplied == null || supplied.Count == 0) return null;
        var decl = declared ?? Array.Empty<ModRecipeParameter>();
        foreach (var kv in supplied)
        {
            if (!kv.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase)) continue;

            var p = decl.FirstOrDefault(d => d.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> allowed = p?.AllowedValues is { Count: > 0 } ? p.AllowedValues! : DefaultApplyModes;
            string val = (kv.Value ?? string.Empty).Trim();
            if (val.Length == 0 || !allowed.Any(a => a.Equals(val, StringComparison.OrdinalIgnoreCase)))
                return $"invalid value '{kv.Value}' for parameter 'Mode' — allowed: {string.Join(" | ", allowed)}.";
        }
        return null;
    }

    private static readonly IReadOnlyList<string> DefaultApplyModes = ["Apply", "UnlockOnly"];

    public static bool GetBoolParam(IReadOnlyDictionary<string, string>? parameters, string key, bool defaultValue)
    {
        string val = GetParam(parameters, key, defaultValue ? "true" : "false");
        return val.Equals("true", StringComparison.OrdinalIgnoreCase)
            || val.Equals("1", StringComparison.OrdinalIgnoreCase)
            || val.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasFfsGuid(UefiFirmwareImage uefi, Guid target)
    {
        foreach (var v in uefi.Walker.Vols)
        {
            if (v.Files.Any(f => f.ParsedGuid == target)) return true;
            foreach (var f in v.Files)
            {
                foreach (var s in f.Sections)
                {
                    if (s.Type is not (0x01 or 0x02) || s.Codec == null) continue;
                    var (ivol, _) = uefi.Walker.GetOrWalkInnerFv(s);
                    if (ivol != null && ivol.Files.Any(x => x.ParsedGuid == target)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>True when the image is an AMD UEFI platform (EFS, AM5 AodDxe, or AMD CBS/PBS/Setup VarStores).</summary>
    public static bool IsAmdPlatform(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (AmdEfsParser.TryParse(image.RawBytes, out _)) return true;
        if (image is UefiFirmwareImage uefi && HasFfsGuid(uefi, UefiGuids.Am5AodDxeGuid)) return true;
        setup ??= image.Setup as UefiSetupModel;
        if (setup != null && setup.Browser.VarStores.Any(v =>
            v.Name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("AmdPbs", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains("AodSetup", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    /// <summary>
    /// True when an AMD UEFI image is AM5 (DDR5 / Zen 4 / Zen 5): detects AM5 AodDxe GUID,
    /// AM5 EFS/ISH regions, DDR5/EXPO/MCR/Nitro Setup markers, or Zen 4/5 $PS1 microcode CPUIDs.
    /// </summary>
    public static bool IsAm5Platform(IFirmwareImage image, UefiSetupModel? setup = null)
    {
        if (image is UefiFirmwareImage uefi)
        {
            if (HasFfsGuid(uefi, UefiGuids.Am5AodDxeGuid)) return true;
            // EFS Gen2 / ISH (0x48 / 0x4A) regions reported by AmdEfsParser
            if (uefi.Regions.Any(r => r.Name.Contains("ISH", StringComparison.OrdinalIgnoreCase)
                                   || r.Name.Contains("0x48", StringComparison.OrdinalIgnoreCase)
                                   || r.Name.Contains("0x4A", StringComparison.OrdinalIgnoreCase)))
                return true;
            // Zen 4 (Family 19h Model 60h-7Fh -> 0x00A6xxxx/0x00A7xxxx) or Zen 5 (Family 1Ah -> 0x00B4xxxx/0x00B6xxxx)
            foreach (var mc in uefi.MicrocodeEngine.Amd.Scan(uefi))
            {
                uint famMod = mc.PrimaryCpuId & 0x00FF0000u;
                if (famMod is 0x00A60000u or 0x00A70000u or 0x00B40000u or 0x00B60000u)
                    return true;
            }
        }
        setup ??= image.Setup as UefiSetupModel;
        if (setup != null)
        {
            foreach (var q in setup.AllQuestions)
            {
                string n = q.Name;
                // Word-boundary matches only: a plain Contains("EXPO") matched strings like
                // "don't exposes TPM to OS" and misclassified AM4 laptops/boards as AM5.
                if (n.Contains("Memory Context Restore", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("DDR Training Runtime Reduction", StringComparison.OrdinalIgnoreCase)
                    || ExpoMarkerRegex.IsMatch(n)
                    || Ddr5MarkerRegex.IsMatch(n))
                    return true;
            }
        }
        return false;
    }
}
