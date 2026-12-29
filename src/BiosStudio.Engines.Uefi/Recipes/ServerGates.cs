using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Applicability gates, control grouping, value/label resolution and runtime-command formatting shared by the
/// EPYC (SP3/SP5) and Xeon Scalable server recipes (research/recipe-specs-epyc-server.md).
/// Kept in its own file so the shared gate/base helpers (RecipeSetupHelpers / RecipePlatformGates /
/// SetupToggleRecipeBase) are never modified.
/// </summary>
internal static class ServerGates
{
    public sealed record ControlGroup(SetupQuestion Representative, IReadOnlyList<SetupQuestion> Copies);

    private static readonly string[] WorkstationHints = ["W790", "MS33", "X299", "RAMPAGE", "TRX40", "WRX80"];

    // The W790 / MS33 workstation generation (Xeon W-2400/3400) — the only workstation path the Xeon SNC recipe
    // targets (UMA-Based Clustering). X299 / Rampage / TRX40 / WRX80 share the Socket* VarStores but are HEDT
    // boards whose SNC / RAS items must stay N/A.
    private static readonly string[] W790Hints = ["W790", "MS33"];

    // ---------------------------------------------------------------- platform gates

    /// <summary>
    /// AMD CBS marker: an <c>AmdSetup*</c>/<c>AmdCbs*</c> VarStore (GUID 3a997502-647a-4c82-998e-52ef9486a247),
    /// a CbsSetupDxe FormSet module, or the CbsSetupDxe FFS module GUID.
    /// </summary>
    public static bool HasAmdCbsMarker(IFirmwareImage image, UefiSetupModel setup)
    {
        foreach (var v in AllVarStores(setup))
        {
            if (v.Guid == UefiGuids.AmdCbsVarGuid) return true;
            if (v.Name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase)) return true;
            if (v.Name.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (setup.FormPackages.Any(f => !string.IsNullOrWhiteSpace(f.ModuleName)
                && (f.ModuleName.Contains("CbsSetup", StringComparison.OrdinalIgnoreCase)
                    || f.ModuleName.Contains("AmdCbs", StringComparison.OrdinalIgnoreCase))))
            return true;
        return image is UefiFirmwareImage uefi && RecipeSetupHelpers.HasFfsGuid(uefi, UefiGuids.AmdCbsSetupDxeGuid);
    }

    /// <summary>
    /// An AmdSetup*/CBS VarStore (GUID 3a997502…) is present in the parsed Setup model.
    /// </summary>
    public static bool HasAmdSetupVarStore(UefiSetupModel setup) =>
        AllVarStores(setup).Any(v => v.Guid == UefiGuids.AmdCbsVarGuid
            || v.Name.Contains("AmdSetup", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every VarStore record of the parsed Setup model: the 0x24 records in <c>Browser.VarStores</c> plus the EFI
    /// varstores (0x26) that only live in <c>Browser.VarStoreById</c>. The Xeon Scalable ROMs declare
    /// SocketMemoryConfig / SocketCommonRcConfig / SocketMpLinkConfig / SocketPowerManagementConfig as EFI
    /// varstores, so a <c>VarStores</c>-only check never sees them.
    /// </summary>
    public static IEnumerable<VsRec> AllVarStores(UefiSetupModel setup)
    {
        foreach (var v in setup.Browser.VarStores) yield return v;
        foreach (var v in setup.Browser.VarStoreById.Values)
            if (!setup.Browser.VarStores.Any(x => x.Id == v.Id)) yield return v;
    }

    /// <summary>
    /// VarStore presence by GUID or name, checked over <see cref="AllVarStores"/> and — as a fallback for models
    /// whose VarStore records were lost in a multi-module merge — over the question VarRefs themselves.
    /// </summary>
    private static bool HasVarStore(UefiSetupModel setup, Guid guid, string name, bool contains = false)
    {
        foreach (var v in AllVarStores(setup))
        {
            if (v.Guid == guid) return true;
            if (contains ? v.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
                         : v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var q in setup.AllQuestions)
        {
            var r = q.VarRef;
            if (r == null) continue;
            if (r.VarStoreGuid == guid) return true;
            if (contains ? r.VarStoreName.Contains(name, StringComparison.OrdinalIgnoreCase)
                         : r.VarStoreName.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// AMD EPYC server platform: an AMD image with an AmdSetup/CBS marker <b>and a server-only EPYC marker</b>
    /// (<see cref="Am5DeepGates.EpycMarker"/>: SEV-SNP Support, xGMI Link Configuration, PSP Firmware Versions,
    /// Number of Sockets, Socket-N Pn NTB/link names). Consumer AM4 boards (<see cref="Am4Gates.IsAm4Platform"/>)
    /// and AMD HEDT/workstation boards (sWRX8/TRX40/WRX80) are excluded.
    /// <para>
    /// "IsAm5Platform == false" is deliberately NOT the consumer test: EPYC 9004 (SP5) carries Zen 4 microcode and
    /// DDR5 question names, so <see cref="RecipeSetupHelpers.IsAm5Platform"/> is TRUE on real SP5 server images
    /// (H13SSL). The positive EPYC marker is what separates server firmware from AM5 consumer boards (both have
    /// AmdSetup/CBS stores and EFS headers).
    /// </para>
    /// </summary>
    public static bool IsAmdServerPlatform(IFirmwareImage image, UefiSetupModel setup) =>
        RecipeSetupHelpers.IsAmdPlatform(image, setup)
        && HasAmdCbsMarker(image, setup)
        && setup.AllQuestions.Any(q => Am5DeepGates.EpycMarker.IsMatch(q.Name))
        && !Am4Gates.IsHedtWorkstationPlatform(image, setup)
        && !Am4Gates.IsAm4Platform(image, setup);

    public static bool HasSocketMemoryConfig(UefiSetupModel setup) =>
        HasVarStore(setup, UefiGuids.SocketMemoryConfigGuid, "SocketMemoryConfig");

    public static bool HasSocketCommonRcConfig(UefiSetupModel setup) =>
        HasVarStore(setup, UefiGuids.SocketCommonRcConfigGuid, "SocketCommonRcConfig", contains: true);

    public static bool HasSocketMpLinkConfig(UefiSetupModel setup) =>
        HasVarStore(setup, UefiGuids.SocketMpLinkConfigGuid, "SocketMpLinkConfig", contains: true);

    /// <summary>
    /// Workstation / HEDT boards (Xeon W W790, MS33-AR1, X299, Rampage, TRX40/WRX80) share the Socket* VarStores
    /// with the Xeon Scalable servers. The server recipes scope themselves to server ROMs (report A7 negative
    /// controls: W790 / MS33 must not show); vendor hint = the ROM filename / source name.
    /// </summary>
    public static bool IsWorkstationClassBoard(IFirmwareImage image)
    {
        string name = image.SourceName ?? "";
        foreach (string hint in WorkstationHints)
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>True only for the W790 / MS33 Xeon W workstation generation (the UMA-Based Clustering path).</summary>
    public static bool IsW790ClassBoard(IFirmwareImage image)
    {
        string name = image.SourceName ?? "";
        foreach (string hint in W790Hints)
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---------------------------------------------------------------- question helpers

    public static bool IsSetupVarStore(SetupQuestion q) =>
        q.VarRef != null && q.VarRef.VarStoreName.Equals("Setup", StringComparison.OrdinalIgnoreCase);

    public static bool IsEditable(SetupQuestion q) =>
        q.Kind is SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric
        && q.VarRef != null
        && !string.IsNullOrEmpty(q.VarRef.VarStoreName)
        && q.VarRef.VarStoreName != "-"
        && (q.Kind != SetupQuestionKind.OneOf || q.Options.Count > 0);

    /// <summary>
    /// Collapses duplicate HII copies of the same control (same VarStore + byte offset + kind + width, e.g.
    /// AMI Setup + CBS module copies or duplicated HII packages). The representative prefers a visible copy when
    /// several copies differ only in visibility; <see cref="ControlGroup.Copies"/> keeps every copy so unlock
    /// splices and hidden counts still see the suppressed instance.
    /// </summary>
    public static List<ControlGroup> GroupControls(IEnumerable<SetupQuestion> questions)
    {
        var order = new List<string>();
        var groups = new Dictionary<string, List<SetupQuestion>>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in questions)
        {
            string key = q.VarRef != null && q.VarRef.ByteOffset >= 0 && !string.IsNullOrEmpty(q.VarRef.VarStoreName)
                ? $"vs:{q.VarRef.VarStoreId}:{q.VarRef.VarStoreName}:{q.VarRef.ByteOffset}:{q.Kind}:{q.VarRef.BitWidth}"
                : $"q:{q.Name.Trim()}:{q.QuestionId}:{q.Kind}";
            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = new List<SetupQuestion>();
                order.Add(key);
            }
            list.Add(q);
        }

        var result = new List<ControlGroup>();
        foreach (string key in order)
        {
            var copies = groups[key];
            var rep = copies.FirstOrDefault(c => !RecipeSetupHelpers.IsHiddenOrLocked(c)) ?? copies[0];
            result.Add(new ControlGroup(rep, copies));
        }
        return result;
    }

    /// <summary>
    /// For each exact question-name group that has an AMI Setup VarStore copy (ec87d643), drop the copies from
    /// auxiliary VarStores (AMD CBS <c>AmdSetup*</c> etc.). The vendor Setup copy is the documented control on
    /// SP3 Supermicro boards; on SP5 (no Setup copy) the AmdSetup copy is kept.
    /// </summary>
    public static List<SetupQuestion> PreferSetupVarStore(IEnumerable<SetupQuestion> questions)
    {
        var list = questions.ToList();
        return list.Where(q => IsSetupVarStore(q)
                || !list.Any(o => !ReferenceEquals(o, q)
                    && o.Name.Trim().Equals(q.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                    && IsSetupVarStore(o)))
            .ToList();
    }

    public static bool GroupHidden(ControlGroup g) => g.Copies.Any(RecipeSetupHelpers.IsHiddenOrLocked);

    public static bool UnlockGroup(UefiSetupModel setup, ControlGroup g)
    {
        bool changed = false;
        foreach (var q in g.Copies)
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) changed = true;
        return changed;
    }

    // ---------------------------------------------------------------- runtime command

    /// <summary>
    /// Runtime command formatter. Same shape as RecipeSetupHelpers.AppendRuntimeCommand: the <c>amisetupwriter</c>
    /// suffix is only emitted for the AMI <c>Setup</c> VarStore (via
    /// <see cref="RecipeSetupHelpers.FormatAmiSetupWriterCommand"/>): amisetupwriter only writes the Setup variable,
    /// so appending it for AmdSetup / SocketMemoryConfig / SocketCommonRcConfig / SocketMpLinkConfig items writes the
    /// wrong variable at an offset that may be valid in Setup by coincidence.
    /// </summary>
    public static void AppendRuntimeCommand(UefiSetupModel setup, SetupQuestion q, long val, List<string> dst)
    {
        string? sv = setup.ExportRuntimeCommand(q, val);
        string? ami = RecipeSetupHelpers.FormatAmiSetupWriterCommand(q, val);
        if (!string.IsNullOrEmpty(sv) && !string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {sv}  |  {ami}");
        else if (!string.IsNullOrEmpty(sv))
            dst.Add($"{q.Name}: {sv}");
        else if (!string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {ami}");
    }

    // ---------------------------------------------------------------- label / value resolution

    private static readonly Regex JunkLabelRegex = new(
        @"^(Hard\s*Drive|Removable\s*Drive|Change\s*Settings|Add a new EFI boot option.*|Network\s*Card|BEV\s*Device|Leaky\s*bucket.*|Antenna\d+|CPU\d+_DIMM.*|Core\s*Voltage\s*Mode|N/A\s*MHz|SAR\s*CDB.*|\s*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>True when an option text is a string-ID collision artefact and must not be trusted as a label.</summary>
    public static bool IsJunkLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string t = text.Trim();
        return t.Length == 0 || t == "-" || JunkLabelRegex.IsMatch(t);
    }

    public static string NormalizeLabel(string? text) =>
        WhitespaceRegex.Replace((text ?? "").Trim(), " ").ToLowerInvariant();

    public static bool HasOptionValue(SetupQuestion q, long value) =>
        q.Kind switch
        {
            SetupQuestionKind.OneOf => q.Options.Count > 0 && q.Options.Any(o => o.Value == value),
            SetupQuestionKind.Numeric => (!q.MinValue.HasValue || value >= q.MinValue.Value)
                                      && (!q.MaxValue.HasValue || value <= q.MaxValue.Value),
            SetupQuestionKind.CheckBox => value is 0 or 1,
            _ => false,
        };

    /// <summary>Exact label match (whitespace-normalised, case-insensitive) over a OneOf option list; junk labels are ignored.</summary>
    public static bool TryResolveByExactLabels(SetupQuestion q, out long value, params string[] labels)
    {
        foreach (string label in labels)
        {
            string want = NormalizeLabel(label);
            if (want.Length == 0) continue;
            foreach (var o in q.Options)
            {
                if (IsJunkLabel(o.Text)) continue;
                if (NormalizeLabel(o.Text) == want) { value = o.Value; return true; }
            }
        }
        value = 0;
        return false;
    }

    /// <summary>Substring match over non-junk option labels.</summary>
    public static bool TryResolveByLabelContaining(SetupQuestion q, out long value, params string[] fragments)
    {
        foreach (string frag in fragments)
        {
            string want = NormalizeLabel(frag);
            if (want.Length == 0) continue;
            foreach (var o in q.Options)
            {
                if (IsJunkLabel(o.Text)) continue;
                if (NormalizeLabel(o.Text).Contains(want, StringComparison.Ordinal)) { value = o.Value; return true; }
            }
        }
        value = 0;
        return false;
    }

    /// <summary>
    /// Resolve by clean label first; when the label is missing (junk-labelled ROM) fall back to the value table
    /// entry (only when that value exists on the question).
    /// </summary>
    public static bool TryResolveSemantic(SetupQuestion q, string[] labels, long? fallbackValue, out long value)
    {
        if (TryResolveByExactLabels(q, out value, labels)) return true;
        if (fallbackValue.HasValue && HasOptionValue(q, fallbackValue.Value))
        {
            value = fallbackValue.Value;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>
    /// Human label for a resolved value: the option text when it is a real label, otherwise the numeric value plus
    /// the semantic name (report §2.3: "DescribeOption must print the numeric meaning when the label is rejected").
    /// </summary>
    public static string Describe(SetupQuestion q, long value, string semantic)
    {
        var opt = q.Options.FirstOrDefault(o => o.Value == value);
        if (opt != null && !IsJunkLabel(opt.Text)) return opt.Text.Trim();
        return $"{value} = {semantic}";
    }
}
