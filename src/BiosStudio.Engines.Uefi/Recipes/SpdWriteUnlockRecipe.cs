using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// Clears the chipset SMBus <c>HOSTC.SPD_WD</c> (bit 4) write protection so DIMM SPD EEPROMs can be
/// rewritten (custom XMP / SPD repair).
///
/// Two stock firmware families need two different edits:
///  * <b>SetupOption</b> (Aptio V, 100-series and newer): the stock Setup already has a visible
///    <c>"SPD Write Disable"</c> (TRUE/FALSE) or ASUS <c>"DRAM SPD Write"</c> (Disabled/Enabled, inverted
///    values) question backed by a policy byte that gates the <c>OR AL,10h</c> in <c>SiInitPreMem</c>.
///    This recipe rewrites the optimal + failsafe default of that question (and any hidden twin sharing
///    the same varstore byte) to the open value (FALSE / Enabled), resolved by option label text - never
///    by value, because the numeric encoding differs per board/vendor.
///  * <b>PeimPatch</b> (Aptio IV, 8/9-series): the bit is set unconditionally in PEI. Two Intel-reference
///    PEIMs push the mask into a read-modify-write helper:
///      - <c>SmBusPei</c> 9EA28D33-0175-4788-BEA8-6950516030A5: pattern
///        <c>6A 18 53 BF ?? ?? ?? ?? 57 E8</c> (push 0x18 = ARP_EN|SPD_WD) -&gt; <c>6A 08</c>;
///      - <c>PchSmbusArpDisabled</c> 643DF777-F312-42ED-81CC-1B1F57E18AD6: pattern
///        <c>6A 10 [50-57] E8 ?? ?? ?? ?? 6A 08</c> (push 0x10 = SPD_WD) -&gt; <c>6A 00</c>.
///    Each site is optional and generation-dependent (7-series sets neither, 8-series only SmBusPei,
///    9-series both, early Z97 builds only PchSmbusArpDisabled). Every FFS copy of the module (main +
///    recovery volume) is patched; a copy whose PE32 lives inside a compressed section is rewritten
///    through the section recompression path.
///
/// Mode: <c>Auto</c> (SetupOption when an SPD Setup option exists, else PeimPatch), <c>SetupOption</c>,
/// <c>PeimPatch</c>. <c>SetDefault=No</c> leaves Setup defaults untouched and only exports the runtime
/// <c>setup_var_cv</c> command (SetupOption path only).
///
/// Warning: with SPD_WD clear any OS-level SMBus access can overwrite DIMM SPD. A corrupted SPD can stop
/// the board from POSTing until the DIMM's SPD is repaired. PeimPatch makes that state permanent (the
/// BIOS no longer sets the lock on any boot), which is why it is Danger-tier and requires <c>--yes</c>.
/// </summary>
public sealed class SpdWriteUnlockRecipe : IParameterizedModRecipe
{
    public static readonly Guid SmBusPeiGuid = new("9EA28D33-0175-4788-BEA8-6950516030A5");
    public static readonly Guid PchSmbusArpDisabledGuid = new("643DF777-F312-42ED-81CC-1B1F57E18AD6");

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Unlock mode", "Auto", ["Auto", "SetupOption", "PeimPatch"],
            "Auto: SetupOption when the Setup HII carries an SPD-write option (Aptio V), else the Aptio IV PEIM immediate patch. " +
            "SetupOption only edits the Setup default to the open value; PeimPatch only patches SmBusPei / PchSmbusArpDisabled."),
        new("SetDefault", "Edit Setup defaults", "Yes", ["Yes", "No"],
            "SetupOption path only: Yes rewrites the optimal + failsafe default to the open value; No leaves defaults untouched " +
            "and only reports the option / exports the runtime setup_var_cv command."),
    ];

    public string Id => "uefi.spd-write-unlock";
    public string Name => "SPD Write Protection Unlock (SMBus HOSTC.SPD_WD)";
    public string Description =>
        "Clears the chipset SMBus HOSTC.SPD_WD (bit 4) write protection so DIMM SPD EEPROMs can be reprogrammed. " +
        "Aptio V: sets the stock 'SPD Write Disable' / 'DRAM SPD Write' Setup option default (and hidden twins sharing " +
        "the byte) to the open value (FALSE / Enabled). Aptio IV (8/9-series): patches the SPD_WD immediate in the " +
        "Intel-reference PEIMs SmBusPei (6A 18 -> 6A 08) and PchSmbusArpDisabled (6A 10 -> 6A 00) in every FV copy. " +
        "SPD corruption risk: with SPD_WD clear any OS SMBus access can overwrite DIMM SPD and stop the board from POSTing.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    private const string SpdRiskWarning =
        "SPD EEPROM corruption risk: with SMBus HOSTC.SPD_WD clear, any OS-level SMBus access (vendor tools, i2cset, " +
        "RWEverything, malicious code) can overwrite DIMM SPD. A corrupted SPD can stop the board from POSTing until the " +
        "DIMM's SPD is repaired (boot with a good DIMM to reflash it, or an external SPI programmer). Use a spare DIMM.";

    // ------------------------------------------------------------------ setup scan model

    private enum SpdOptionKind { None, WriteDisable, DramSpdWrite }

    private sealed class SetupGroup
    {
        public string Key = "";
        public List<SetupQuestion> Questions = new();
        public List<SetupQuestion> ResolvedQuestions = new();
        public long OpenValue;
        public string OpenLabel = "";
        public bool HasVisible;
        public bool Ambiguous;
        public bool Resolvable;
        public bool NeedsEdit;
        public SetupQuestion? Rep;
    }

    private sealed class SetupInfo
    {
        public List<SetupQuestion> Matched = new();
        public List<SetupGroup> AllGroups = new();
        public List<SetupGroup> PrimaryGroups = new();
        public List<SetupGroup> ResolvableGroups = new();
        public List<SetupGroup> EditGroups = new();
    }

    private static string CleanName(string s) =>
        Whitespace.Replace(s.Replace('\u001b', ' ').Replace('{', ' ').Replace('}', ' '), " ").Trim();

    private static SpdOptionKind Classify(string cleanName)
    {
        if (cleanName.Equals("DRAM SPD Write", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("DRAM SPD Write ", StringComparison.OrdinalIgnoreCase))
            return SpdOptionKind.DramSpdWrite;
        if (cleanName.Equals("SPD Write Disable", StringComparison.OrdinalIgnoreCase)
            || cleanName.StartsWith("SPD Write Disable ", StringComparison.OrdinalIgnoreCase))
            return SpdOptionKind.WriteDisable;
        return SpdOptionKind.None;
    }

    /// <summary>Resolves the "open" option value by label text. 'SPD Write Disable' opens with FALSE/Disabled;
    /// 'DRAM SPD Write' opens with Enabled (ASUS inverts the numeric encoding per board, so the raw value is
    /// never assumed).</summary>
    private static bool TryResolveOpenOption(SetupQuestion q, SpdOptionKind kind, out long value, out string label)
    {
        bool wantEnabled = kind == SpdOptionKind.DramSpdWrite;
        value = wantEnabled ? 1L : 0L;
        label = wantEnabled ? "Enabled" : "FALSE";
        if (q.Kind == SetupQuestionKind.CheckBox) return true;
        if (q.Options.Count == 0) return false;

        string[] prefs = wantEnabled
            ? ["Enabled", "Enable", "On", "TRUE"]
            : ["FALSE", "Disabled", "Disable", "Off"];
        foreach (string pref in prefs)
        {
            var exact = q.Options.FirstOrDefault(o => o.Text != null && o.Text.Trim().Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { value = exact.Value; label = exact.Text!.Trim(); return true; }
        }
        foreach (string pref in prefs)
        {
            var starts = q.Options.FirstOrDefault(o => o.Text != null && o.Text.Trim().StartsWith(pref, StringComparison.OrdinalIgnoreCase));
            if (starts != null) { value = starts.Value; label = starts.Text!.Trim(); return true; }
        }
        return false;
    }

    private static string WhereOf(SetupQuestion q)
    {
        if (q.VarRef == null) return "no varstore ref";
        string store = string.IsNullOrWhiteSpace(q.VarRef.VarStoreName) || q.VarRef.VarStoreName == "-"
            ? (q.VarRef.VarStoreGuid?.ToString() ?? "?")
            : q.VarRef.VarStoreName;
        return $"{store}+0x{q.VarRef.ByteOffset:X}";
    }

    private static SetupInfo BuildSetupInfo(UefiSetupModel setup)
    {
        var info = new SetupInfo();
        var groups = new Dictionary<string, SetupGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var q in setup.AllQuestions)
        {
            if (q.Kind is not (SetupQuestionKind.OneOf or SetupQuestionKind.CheckBox)) continue;
            var kind = Classify(CleanName(q.Name));
            if (kind == SpdOptionKind.None) continue;
            info.Matched.Add(q);
            if (!TryResolveOpenOption(q, kind, out long val, out string lbl)) continue;

            string key = q.VarRef != null
                ? $"{q.VarRef.VarStoreGuid}|{q.VarRef.VarStoreName}|0x{q.VarRef.ByteOffset:X}"
                : $"q:{q.QuestionId}";
            if (!groups.TryGetValue(key, out var g))
            {
                g = new SetupGroup { Key = key };
                groups[key] = g;
                info.AllGroups.Add(g);
            }
            if (g.ResolvedQuestions.Count == 0)
            {
                g.OpenValue = val;
                g.OpenLabel = lbl;
            }
            else if (g.OpenValue != val)
            {
                g.Ambiguous = true;
            }
            g.Questions.Add(q);
            g.ResolvedQuestions.Add(q);
            if (q.Visibility == SetupVisibility.Normal)
            {
                g.HasVisible = true;
                if (g.Rep == null || g.Rep.Visibility != SetupVisibility.Normal) g.Rep = q;
            }
            g.Rep ??= q;
        }

        var visibleGroups = info.AllGroups.Where(g => g.HasVisible).ToList();
        info.PrimaryGroups = visibleGroups.Count > 0 ? visibleGroups : info.AllGroups.ToList();
        foreach (var g in info.PrimaryGroups)
        {
            g.Resolvable = g.ResolvedQuestions.Count > 0 && !g.Ambiguous;
            if (!g.Resolvable) continue;
            g.NeedsEdit = g.ResolvedQuestions.Any(q => q.OptimalDefault != g.OpenValue);
            info.ResolvableGroups.Add(g);
            if (g.NeedsEdit) info.EditGroups.Add(g);
        }
        return info;
    }

    private static string AlreadyOpenMessage(SetupInfo info)
    {
        var rep = info.ResolvableGroups.FirstOrDefault()?.Rep;
        string what = rep != null
            ? $"'{CleanName(rep.Name)}' = {rep.Options.FirstOrDefault(o => o.Value == rep.OptimalDefault)?.Text?.Trim() ?? rep.OptimalDefault?.ToString() ?? "?"} [{WhereOf(rep)}]"
            : "SPD write option";
        return $"SPD write protection is already open in Setup defaults ({what}) - nothing to change.";
    }

    private static string UnresolvedSetupMessage(SetupInfo info)
    {
        string names = string.Join(", ", info.Matched.Select(q => $"'{CleanName(q.Name)}'").Distinct());
        return $"SPD-write Setup option found ({names}) but no open value option (FALSE / Enabled) could be resolved from its labels - refusing to guess the value.";
    }

    // ------------------------------------------------------------------ peim scan model

    private sealed class PeimHit
    {
        public required FfFile File { get; init; }
        public required string ModuleName { get; init; }
        public required byte[] HostBuffer { get; init; }
        public int OuterSectionOffset { get; init; } = -1;
        public int BodyOffset { get; init; }
        public int PatternOffset { get; init; }
        public byte OldByte { get; init; }
        public byte NewByte { get; init; }
        public string Location { get; init; } = "";
        public int PatchOffsetInHost => BodyOffset + PatternOffset + 1;
    }

    private sealed class ModuleInstance
    {
        public required Guid Guid { get; init; }
        public required string ModuleName { get; init; }
        public required FfFile File { get; init; }
        public required byte[] HostBuffer { get; init; }
        public int OuterSectionOffset { get; init; } = -1;
        public string Location { get; init; } = "";
        public List<PeimHit> Hits { get; } = new();
    }

    private sealed class PeimScan
    {
        public List<PeimHit> Hits { get; } = new();
        public List<string> Errors { get; } = new();
        public int SmBusCopies;
        public int ArpCopies;
        public int SmBusSites;
        public int ArpSites;
    }

    private const int SmBusPatternLength = 10; // 6A 18 53 BF ?? ?? ?? ?? 57 E8
    private const int ArpPatternLength = 10;   // 6A 10 [50-57] E8 ?? ?? ?? ?? 6A 08

    private static bool MatchSmBusPattern(ReadOnlySpan<byte> body, int i)
    {
        if (i + SmBusPatternLength > body.Length) return false;
        return body[i] == 0x6A && body[i + 1] == 0x18 && body[i + 2] == 0x53 && body[i + 3] == 0xBF
            && body[i + 8] == 0x57 && body[i + 9] == 0xE8;
    }

    private static bool MatchArpPattern(ReadOnlySpan<byte> body, int i)
    {
        if (i + ArpPatternLength > body.Length) return false;
        return body[i] == 0x6A && body[i + 1] == 0x10
            && body[i + 2] >= 0x50 && body[i + 2] <= 0x57
            && body[i + 3] == 0xE8
            && body[i + 8] == 0x6A && body[i + 9] == 0x08;
    }

    private static void ScanSectionForPattern(ModuleInstance inst, ReadOnlySpan<byte> body, int bodyAbsOffset)
    {
        bool smbus = inst.Guid == SmBusPeiGuid;
        int len = smbus ? SmBusPatternLength : ArpPatternLength;
        for (int i = 0; i + len <= body.Length; i++)
        {
            bool hit = smbus ? MatchSmBusPattern(body, i) : MatchArpPattern(body, i);
            if (!hit) continue;
            inst.Hits.Add(new PeimHit
            {
                File = inst.File,
                ModuleName = inst.ModuleName,
                HostBuffer = inst.HostBuffer,
                OuterSectionOffset = inst.OuterSectionOffset,
                BodyOffset = bodyAbsOffset,
                PatternOffset = i,
                OldByte = smbus ? (byte)0x18 : (byte)0x10,
                NewByte = smbus ? (byte)0x08 : (byte)0x00,
                Location = inst.Location,
            });
        }
    }

    private static PeimScan ScanPeims(IFirmwareImage image)
    {
        var scan = new PeimScan();
        if (image is not UefiFirmwareImage uefi) return scan;

        try
        {
            var leaves = uefi.Walker.EnumerateNestedSections(
                decodeOnly: f => f.ParsedGuid == SmBusPeiGuid || f.ParsedGuid == PchSmbusArpDisabledGuid);
            var instances = new List<ModuleInstance>();
            var byFile = new Dictionary<FfFile, ModuleInstance>();

            foreach (var ns in leaves)
            {
                var guid = ns.File.ParsedGuid;
                bool isSm = guid == SmBusPeiGuid;
                bool isArp = guid == PchSmbusArpDisabledGuid;
                if (!isSm && !isArp) continue;
                string modName = isSm ? "SmBusPei" : "PchSmbusArpDisabled";

                if (ns.Depth > 1)
                {
                    scan.Errors.Add($"SPD_WD scan: {modName} copy at '{ns.Path}' is nested more than one compressed section deep - unsupported, refusing to patch.");
                    continue;
                }
                if (!byFile.TryGetValue(ns.File, out var inst))
                {
                    int outer = ns.Depth == 0 ? -1 : ns.OuterSectionOffset;
                    string loc = ns.Depth == 0
                        ? $"FFS 0x{ns.File.Off:X8} ({modName})"
                        : $"sec 0x{ns.OuterSectionOffset:X8} -> FFS 0x{ns.File.Off:X} ({modName})";
                    inst = new ModuleInstance
                    {
                        Guid = guid,
                        ModuleName = modName,
                        File = ns.File,
                        HostBuffer = ns.HostBuffer,
                        OuterSectionOffset = outer,
                        Location = loc,
                    };
                    byFile[ns.File] = inst;
                    instances.Add(inst);
                }

                var sec = ns.Section;
                int bodyOff = sec.Off + sec.HdrSize;
                int bodyLen = (int)sec.Size - sec.HdrSize;
                if (bodyOff < 0 || bodyLen <= 0 || bodyOff > ns.HostBuffer.Length - bodyLen) continue;
                ScanSectionForPattern(inst, ns.HostBuffer.AsSpan(bodyOff, bodyLen), bodyOff);
            }

            foreach (var grp in instances.GroupBy(i => i.Guid))
            {
                var copies = grp.ToList();
                bool isSm = grp.Key == SmBusPeiGuid;
                if (isSm) scan.SmBusCopies = copies.Count; else scan.ArpCopies = copies.Count;
                string name = isSm ? "SmBusPei" : "PchSmbusArpDisabled";

                bool ambiguous = false;
                foreach (var c in copies)
                {
                    if (c.Hits.Count >= 2)
                    {
                        ambiguous = true;
                        scan.Errors.Add($"SPD_WD scan: {name} at {c.Location} has {c.Hits.Count} matching SPD_WD set-sites (expected exactly 1) - refusing to patch.");
                    }
                }
                if (ambiguous) continue;

                int withHit = copies.Count(c => c.Hits.Count == 1);
                if (withHit == 0) continue; // site absent on this generation
                if (withHit != copies.Count)
                {
                    scan.Errors.Add($"SPD_WD scan: {name} SPD_WD pattern found in {withHit} of {copies.Count} module copies - refusing a partial patch.");
                    continue;
                }
                foreach (var c in copies) scan.Hits.Add(c.Hits[0]);
                if (isSm) scan.SmBusSites = withHit; else scan.ArpSites = withHit;
            }
        }
        catch (Exception ex)
        {
            scan.Errors.Add($"SPD_WD PEIM scan failed: {ex.Message}");
        }
        return scan;
    }

    private static string NoPeimSiteMessage(PeimScan scan)
    {
        string present = scan.SmBusCopies + scan.ArpCopies > 0
            ? $"modules found (SmBusPei x{scan.SmBusCopies}, PchSmbusArpDisabled x{scan.ArpCopies}) but no SPD_WD set-site pattern"
            : "no SmBusPei (9EA28D33) / PchSmbusArpDisabled (643DF777) modules";
        return $"BIOS does not set SPD_WD: {present} - 6/7-series boards are already open (or this image is already patched); nothing to change.";
    }

    // ------------------------------------------------------------------ path decision

    private sealed class Resolution
    {
        public bool Ok;
        public bool IsSetup;
        public string Message = "";
        public UefiSetupModel? Setup;
        public SetupInfo? SetupInfo;
    }

    private static Resolution Decide(IFirmwareImage image, string mode)
    {
        if (!RecipeSetupHelpers.AllUefiFamilies.Contains(image.Family))
            return new Resolution
            {
                Ok = false,
                Message = $"Requires a UEFI firmware image (loaded family: {image.Family}); legacy AMIBIOS8/Award images are not supported.",
            };

        bool peimOnly = mode.Equals("PeimPatch", StringComparison.OrdinalIgnoreCase);
        bool setupOnly = mode.Equals("SetupOption", StringComparison.OrdinalIgnoreCase);

        if (!peimOnly)
        {
            if (image.Setup is UefiSetupModel setup)
            {
                var info = BuildSetupInfo(setup);
                if (info.Matched.Count > 0)
                {
                    if (info.ResolvableGroups.Count == 0)
                        return new Resolution { Ok = false, Message = UnresolvedSetupMessage(info) };
                    if (info.EditGroups.Count == 0)
                        return new Resolution { Ok = false, Message = AlreadyOpenMessage(info) };
                    return new Resolution { Ok = true, IsSetup = true, Setup = setup, SetupInfo = info };
                }
            }
            if (setupOnly)
                return new Resolution
                {
                    Ok = false,
                    Message = "No editable UEFI Setup model with an 'SPD Write Disable' / 'DRAM SPD Write' option found; " +
                              "Mode=SetupOption does not patch PEI modules (use Mode=PeimPatch or Auto for Aptio IV).",
                };
        }

        return new Resolution { Ok = true, IsSetup = false };
    }

    // ------------------------------------------------------------------ setup path preview / plan

    private static void AppendSetupWarnings(List<string> dst, bool setDefault)
    {
        dst.Add(SpdRiskWarning);
        if (setDefault)
        {
            dst.Add("Edits Setup defaults only: existing NVRAM keeps the old value until Load Optimized Defaults / CMOS clear, " +
                    "or select the option in BIOS Setup (or run the exported setup_var_cv command); a later Load Optimized " +
                    "Defaults re-applies the edited (open) default.");
        }
        else
        {
            dst.Add("SetDefault=No: ROM defaults are not modified - set the option in BIOS Setup or apply the exported runtime " +
                    "setup_var_cv command, then save & reboot.");
        }
        dst.Add("Effect is board-dependent: the option gates HOSTC.SPD_WD on ASUS Z170-A / Gigabyte Z170X-UD5 (verified " +
                "policy-gated), while some boards (e.g. MSI Z390 ACE) set the bit unconditionally in SiInit. Verify HOSTC bit 4 " +
                "reads 0 (setpci -s 00:1f.4 40.b) before writing SPD.");
    }

    private static ModRecipePreview PreviewSetup(UefiSetupModel setup, SetupInfo info, bool setDefault, string mode)
    {
        var steps = new List<string>();
        var runtimeCmds = new List<string>();
        var parts = new List<string>();
        int totalQuestions = 0;
        foreach (var g in info.EditGroups)
        {
            var rep = g.Rep!;
            totalQuestions += g.ResolvedQuestions.Count;
            string oldLabel = rep.OptimalDefault.HasValue
                ? RecipeSetupHelpers.DescribeOption(rep, rep.OptimalDefault.Value)
                : "(none)";
            parts.Add($"'{CleanName(rep.Name)}' {oldLabel} -> {g.OpenLabel} [{WhereOf(rep)}]");
            if (setDefault)
                steps.Add($"Set optimal+failsafe default of '{CleanName(rep.Name)}' -> {g.OpenValue} ({g.OpenLabel}) [{WhereOf(rep)}] " +
                          $"(stock default {oldLabel}).");
            else
                steps.Add($"Leave ROM default of '{CleanName(rep.Name)}' unchanged (stock default {oldLabel}) - SetDefault=No; " +
                          $"select {g.OpenLabel} in BIOS Setup or run the runtime command [{WhereOf(rep)}].");

            foreach (var q in g.ResolvedQuestions)
            {
                if (ReferenceEquals(q, rep)) continue;
                string qOld = q.OptimalDefault.HasValue ? RecipeSetupHelpers.DescribeOption(q, q.OptimalDefault.Value) : "(none)";
                bool hidden = q.Visibility != SetupVisibility.Normal;
                string qLabel = TryResolveOpenOption(q, Classify(CleanName(q.Name)), out _, out string ownLbl) ? ownLbl : g.OpenLabel;
                if (setDefault)
                    steps.Add($"Set optimal+failsafe default of twin '{CleanName(q.Name)}' -> {g.OpenValue} ({qLabel}) [{WhereOf(q)}] " +
                              $"(stock default {qOld}{(hidden ? ", hidden twin sharing the same var byte" : "")}).");
                else
                    steps.Add($"Leave twin '{CleanName(q.Name)}' default unchanged ({qOld}) - hidden twin sharing the same var byte [{WhereOf(q)}].");
            }

            RecipeSetupHelpers.AppendRuntimeCommand(setup, rep, g.OpenValue, runtimeCmds);
        }

        var p = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"SPD write unlock (SetupOption, Mode={mode}): {info.EditGroups.Count} Setup byte(s) / {totalQuestions} question default(s): " +
                      string.Join("; ", parts) + (setDefault ? "." : " - SetDefault=No, runtime command only."),
        };
        p.PlannedSteps.AddRange(steps);
        p.RuntimeCommands.AddRange(runtimeCmds);
        AppendSetupWarnings(p.Warnings, setDefault);
        return p;
    }

    private static ModRecipeResult BuildPlanSetup(UefiSetupModel setup, SetupInfo info, bool setDefault, string mode)
    {
        var runtimeCmds = new List<string>();
        int changed = 0;

        foreach (var g in info.EditGroups)
        {
            var rep = g.Rep!;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, rep, g.OpenValue, runtimeCmds);
            if (!setDefault) continue;
            foreach (var q in g.ResolvedQuestions)
            {
                bool o1 = setup.SetOptimalDefault(q, g.OpenValue, out _);
                bool o2 = setup.SetFailsafeDefault(q, g.OpenValue, out _);
                if (o1 || o2) changed++;
            }
        }

        var plan = setDefault ? setup.BuildPatchPlan() : new FirmwarePatchPlan();
        if (setDefault && plan.IsEmpty && changed == 0)
            return new ModRecipeResult
            {
                Success = false,
                Error = "Setup SPD default edit produced no patch operation (the default may be read-only on this image).",
            };
        if (!setDefault && runtimeCmds.Count == 0)
            return new ModRecipeResult
            {
                Success = false,
                Error = "SetDefault=No but no runtime setup_var_cv command could be exported for the SPD option.",
            };

        var res = new ModRecipeResult
        {
            Success = setDefault ? !plan.IsEmpty : runtimeCmds.Count > 0,
            Error = setDefault && plan.IsEmpty ? "Setup SPD default edit produced no patch operation." : null,
            Summary = $"Prepared SPD write unlock (SetupOption, Mode={mode}): {info.EditGroups.Count} Setup byte(s), " +
                      $"{changed} question default edit(s){(setDefault ? "" : "; SetDefault=No - defaults left unchanged")}.",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        AppendSetupWarnings(res.Warnings, setDefault);
        return res;
    }

    // ------------------------------------------------------------------ peim path preview / plan

    private static void AppendPeimWarnings(List<string> dst, PeimScan scan)
    {
        dst.Add(SpdRiskWarning);
        dst.Add("Permanent code patch: the stock BIOS sets HOSTC.SPD_WD (bit 4) unconditionally in PEI on every boot; this patch " +
                "clears the immediate so the lock is never set - there is no Setup toggle to re-enable it.");
        dst.Add("Bench / spare-DIMM territory: keep an SPI programmer (CH341A) or the board's USB flash-back recovery path before flashing.");
        if (scan.SmBusCopies > 1 || scan.ArpCopies > 1)
            dst.Add($"All module copies are patched (SmBusPei x{scan.SmBusCopies}, PchSmbusArpDisabled x{scan.ArpCopies}) so the unlock " +
                    "holds on either boot path (main + recovery firmware volumes).");
        if (scan.SmBusSites == 0 && scan.ArpSites > 0)
            dst.Add("SmBusPei SPD_WD site absent on this build - the bit is set only from PchSmbusArpDisabled (early Z97 layout).");
        if (scan.ArpSites == 0 && scan.SmBusSites > 0)
            dst.Add("PchSmbusArpDisabled SPD_WD site absent on this build - the bit is set only from SmBusPei (8-series layout).");
    }

    private static ModRecipePreview PreviewPeim(IFirmwareImage image, string mode)
    {
        var scan = ScanPeims(image);
        if (scan.Errors.Count > 0)
            return new ModRecipePreview { IsApplicable = false, Summary = string.Join("; ", scan.Errors) };
        if (scan.Hits.Count == 0)
            return new ModRecipePreview { IsApplicable = false, Summary = NoPeimSiteMessage(scan) };

        var p = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Danger,
            Summary = $"SPD write unlock (PeimPatch, Mode={mode}): {scan.Hits.Count} byte(s) patched - SmBusPei 6A 18 -> 6A 08 x{scan.SmBusSites}, " +
                      $"PchSmbusArpDisabled 6A 10 -> 6A 00 x{scan.ArpSites}; SPD_WD is no longer set on every boot.",
        };
        foreach (var h in scan.Hits)
            p.PlannedSteps.Add($"Patch {h.ModuleName}: 6A {h.OldByte:X2} -> 6A {h.NewByte:X2} at {h.Location} (module +0x{h.PatternOffset:X}).");
        AppendPeimWarnings(p.Warnings, scan);
        return p;
    }

    private static ModRecipeResult BuildPlanPeim(IFirmwareImage image, string mode)
    {
        var scan = ScanPeims(image);
        if (scan.Errors.Count > 0)
            return new ModRecipeResult { Success = false, Error = string.Join("; ", scan.Errors) };
        if (scan.Hits.Count == 0)
            return new ModRecipeResult { Success = false, Error = NoPeimSiteMessage(scan) };

        var plan = new FirmwarePatchPlan();
        int seq = 0;
        var checksummed = new HashSet<FfFile>();

        foreach (var h in scan.Hits)
        {
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.OverwriteBytes,
                TargetSectionOffset = h.OuterSectionOffset,
                Offset = h.PatchOffsetInHost,
                PreviousBytes = new[] { h.OldByte },
                NewBytes = new[] { h.NewByte },
                Description = $"SPD_WD clear: {h.ModuleName} 6A {h.OldByte:X2} -> 6A {h.NewByte:X2} at {h.Location}",
                Sequence = ++seq,
            });

            if (checksummed.Add(h.File)) AddFfsDataChecksumOp(plan, h, ref seq);
        }

        var res = new ModRecipeResult
        {
            Success = true,
            Summary = $"Planned {scan.Hits.Count} SPD_WD immediate patch(es) (Mode={mode}): SmBusPei x{scan.SmBusSites}, " +
                      $"PchSmbusArpDisabled x{scan.ArpSites} across SmBusPei x{scan.SmBusCopies} / ArpDisabled x{scan.ArpCopies} module copies.",
            Plan = plan,
        };
        AppendPeimWarnings(res.Warnings, scan);
        return res;
    }

    /// <summary>Recomputes the owning FFS file's data checksum (EFI_FFS_ATTRIB_CHECKSUM 0x40) after the patched byte.</summary>
    private static void AddFfsDataChecksumOp(FirmwarePatchPlan plan, PeimHit h, ref int seq)
    {
        var f = h.File;
        if ((f.Attr & 0x40) == 0) return;
        int fBodyStart = f.Off + f.HdrSize;
        int fBodyLen = (int)f.Size - f.HdrSize;
        if (fBodyStart < 0 || fBodyLen <= 0 || fBodyStart > h.HostBuffer.Length - fBodyLen) return;
        int dcRule = FfRebuilder.DataCksumRule(h.HostBuffer[f.Off + 0x11], h.HostBuffer, fBodyStart, fBodyLen);
        if (dcRule < 0) return;
        byte[] bodyCopy = HexUtil.Slice(h.HostBuffer, fBodyStart, fBodyLen);
        int rel = h.PatchOffsetInHost - fBodyStart;
        if (rel < 0 || rel >= bodyCopy.Length) return;
        bodyCopy[rel] = h.NewByte;
        byte newCk = FfRebuilder.Cksum8(bodyCopy, 0, fBodyLen - (dcRule == 1 ? 2 : 0));
        byte oldCk = h.HostBuffer[f.Off + 0x11];
        if (newCk == oldCk) return;
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = h.OuterSectionOffset,
            Offset = f.Off + 0x11,
            PreviousBytes = new[] { oldCk },
            NewBytes = new[] { newCk },
            Description = $"Recompute FFS data checksum for {h.ModuleName} @0x{f.Off:X}",
            Sequence = ++seq,
        });
    }

    // ------------------------------------------------------------------ recipe contract

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "Auto");
        bool setDefault = !RecipeSetupHelpers.GetParam(parameters, "SetDefault", "Yes").Equals("No", StringComparison.OrdinalIgnoreCase);

        var dec = Decide(image, mode);
        if (!dec.Ok) return new ModRecipePreview { IsApplicable = false, Summary = dec.Message };
        if (dec.IsSetup) return PreviewSetup(dec.Setup!, dec.SetupInfo!, setDefault, mode);
        return PreviewPeim(image, mode);
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };

        string mode = RecipeSetupHelpers.GetParam(parameters, "Mode", "Auto");
        bool setDefault = !RecipeSetupHelpers.GetParam(parameters, "SetDefault", "Yes").Equals("No", StringComparison.OrdinalIgnoreCase);

        var dec = Decide(image, mode);
        if (!dec.Ok) return new ModRecipeResult { Success = false, Error = dec.Message };
        if (dec.IsSetup) return BuildPlanSetup(dec.Setup!, dec.SetupInfo!, setDefault, mode);
        return BuildPlanPeim(image, mode);
    }
}
