using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>Value resolved for one matched question: what to write and whether the ROM default may be rewritten.</summary>
public readonly record struct MemOcTarget(long Value, bool SetDefault, string? Label = null);

/// <summary>
/// A paired mode gate a value needs to take effect (e.g. <c>Tref Ctrl</c> → <c>Manual</c>).
/// <see cref="SameStoreOnly"/> keeps the gate in the value's own VarStore when the knob exists in several stores
/// with per-store gates (AM5 <c>Trfc1</c> + <c>Trfc1 Ctrl</c>); set it to false for a single board-wide gate such as
/// Intel's <c>High DRAM Voltage Mode</c> (OCMR) that also gates the SaSetup rail defaults.
/// </summary>
public readonly record struct MemOcGate(string GateName, string Label, bool SameStoreOnly = true);

/// <summary>
/// Shared implementation for the memory-OC pack recipes (research/memory-oc-recipe-pack-2026-12-28.md §3 R1–R4,
/// R6, R7). Lives in its own file so the pack never edits the shared recipe bases (several units build on those
/// concurrently) and fills the engine gaps the pack needs (§5):
/// <list type="bullet">
///   <item>G2 numeric-override machinery: <see cref="TryFitNumeric"/> (IFR range + step alignment), label tables,
///     <see cref="TryResolve"/>/<see cref="MemOcTarget"/> per-question hook.</item>
///   <item>G3 paired mode gates: <see cref="GatesFor"/> returns (gate question, label); the base promotes the gate
///     question to a write, emits its runtime command before the value command and prints
///     "(gate: Tref Ctrl → Manual)" on the value step.</item>
///   <item>G4 twins: <see cref="MemOcGates.FindStringTwin"/>; String fields are matched (counted) but only ever
///     unlocked, never written, and the numeric carries the value.</item>
///   <item>G5 32-bit numerics: a w32 maximum ≤ 0xFFFFF (tREFI 0..262143) is a real range, not the old
///     "> 0xFFFF = sentinel" rule, and the 1-byte <c>amisetupwriter</c> line carries a width note for w16/w32.</item>
///   <item>G7 XMP profile forms, G1 name normalisation, G8 menu path: <see cref="MemOcGates"/>.</item>
///   <item>G9 preview prints the IFR range/step and the clamped/aligned note.</item>
/// </list>
/// Default <c>Mode=UnlockOnly</c>: matched controls are unlocked and runtime commands exported; only <c>Mode=Apply</c>
/// rewrites the Optimal/Failsafe defaults, and only for targets the engine can dual-sync
/// (<see cref="MemOcTarget.SetDefault"/>).
/// </summary>
public abstract class MemOcRecipeBase : IParameterizedModRecipe
{
    protected static readonly IReadOnlyList<string> ApplyModes = ["UnlockOnly", "Apply"];

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public abstract IReadOnlyList<ModRecipeParameter> Parameters { get; }

    /// <summary>Anchored pattern matched against the NORMALISED question name (G1).</summary>
    protected abstract Regex TargetPattern { get; }
    protected abstract string TargetLabel { get; }

    /// <summary>Also match <see cref="SetupQuestionKind.String"/> twins (unlock-only: BIOS text fields).</summary>
    protected virtual bool IncludeStrings => true;
    protected virtual bool MatchHelpText => false;
    protected virtual SecuritySeverity PreviewRiskLevel => SecuritySeverity.Warning;
    protected virtual int MaxSteps => 60;

    protected abstract bool IsPlatformSupported(IFirmwareImage image, UefiSetupModel setup);
    protected abstract string PlatformRejectReason { get; }

    /// <summary>Content gate after matching: return a reject message to make the recipe N/A, or null to continue.</summary>
    protected virtual string? RejectMatches(IReadOnlyList<SetupQuestion> matches) => null;

    /// <summary>Knob a matched question belongs to (aliases of the same knob collapse to one key for preview grouping).</summary>
    protected virtual string KnobKey(string cleanedName) => cleanedName;

    /// <summary>
    /// Resolves one matched, editable (non-String) question. Return false to leave it unlock-only (no value, no
    /// runtime command) — <paramref name="note"/> explains why.
    /// </summary>
    protected abstract bool TryResolve(SetupQuestion q, string name, bool apply, IReadOnlyDictionary<string, string>? parameters,
        out MemOcTarget target, out string? note);

    /// <summary>Paired mode gates required for a resolved value (G3). Empty when the knob has no gate.</summary>
    protected virtual IEnumerable<MemOcGate> GatesFor(string knob, SetupQuestion valueQ, long targetValue,
        IReadOnlyDictionary<string, string>? parameters) => [];

    protected virtual SecuritySeverity RiskFor(IReadOnlyDictionary<string, string>? parameters) => PreviewRiskLevel;
    protected virtual IEnumerable<string> Warnings(IReadOnlyDictionary<string, string>? parameters) => [];
    protected virtual string ParamTag(IReadOnlyDictionary<string, string>? parameters, string mode) => $"Mode={mode}";

    // ---------------------------------------------------------------- matching

    protected static string Clean(SetupQuestion q) => MemOcGates.CleanQuestionName(q.Name);

    protected static bool HasVarStore(SetupQuestion q) =>
        q.VarRef != null && !string.IsNullOrEmpty(q.VarRef.VarStoreName) && q.VarRef.VarStoreName != "-";

    protected virtual bool MatchesQuestion(SetupQuestion q, string name)
    {
        if (MemOcGates.InXmpProfileForm(q)) return false;                       // G7
        if (name.Length > 80 || name.Contains(" - ")) return false;            // mis-bound string package guard
        bool hit = TargetPattern.IsMatch(name)
                   || (MatchHelpText && TargetPattern.IsMatch(MemOcGates.CleanQuestionName(q.Help)));
        if (!hit) return false;
        return q.Kind switch
        {
            SetupQuestionKind.OneOf => HasVarStore(q) && q.Options.Count > 0,
            SetupQuestionKind.CheckBox or SetupQuestionKind.Numeric => HasVarStore(q),
            SetupQuestionKind.String => IncludeStrings && HasVarStore(q),
            _ => false,
        };
    }

    protected static List<SetupQuestion> DistinctMatches(IEnumerable<SetupQuestion> matches) =>
        RecipePlatformGates.DistinctControls(matches);

    // ---------------------------------------------------------------- parameter helpers

    protected static string ModeOf(IReadOnlyDictionary<string, string>? parameters) =>
        RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly");

    protected static bool IsApplyMode(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "UnlockOnly").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    protected static bool IsKeep(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("Keep", StringComparison.OrdinalIgnoreCase);

    protected static bool TryNumberParam(string? raw, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        raw = raw.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Parses a decimal parameter that may carry a unit suffix ("43.6" / "43.6 ohm" / "43.6Ω").</summary>
    protected static bool TryDoubleParam(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        int i = 0;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
        if (i == 0) return false;
        return double.TryParse(s[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    // ---------------------------------------------------------------- value helpers

    /// <summary>
    /// Current value of a control (OptimalDefault, else the first option, else FailsafeDefault, else IFR minimum).
    /// Used for unlock-only runtime commands of list selectors — never for a numeric whose 0 is a sentinel.
    /// </summary>
    protected static bool TryCurrent(SetupQuestion q, out MemOcTarget target)
    {
        long? cur = q.OptimalDefault
                    ?? (q.Options.Count > 0 ? (long?)q.Options[0].Value : null)
                    ?? q.FailsafeDefault
                    ?? q.MinValue;
        if (cur is null)
        {
            target = default;
            return false;
        }
        target = new MemOcTarget(cur.Value, false);
        return true;
    }

    /// <summary>
    /// Fits a requested numeric to the question's IFR range: below <see cref="SetupQuestion.MinValue"/> is refused,
    /// above a real maximum is capped, an IFR step &gt; 1 is aligned to the nearest step.
    /// <para>
    /// G5: the old rule treated ANY maximum above 0xFFFF as an AMD 0xFFFFFFFF "auto" sentinel and silently dropped the
    /// default rewrite — which would drop 32-bit DDR5 tREFI (I1 OCMR 0..262143, Z890 SaSetup 0..131071,
    /// MSI Setup 0..262143). A 32-bit field whose maximum is a plausible count (≤ 0xFFFFF) is now a real range; only
    /// wider maxima (0xFFFFFFFF and friends) keep the sentinel rule (unlock / runtime command only).
    /// </para>
    /// </summary>
    protected static bool TryFitNumeric(SetupQuestion q, long requested, out long value, out bool canRewriteDefault, out string? note)
    {
        value = requested;
        note = null;
        long? max = q.MaxValue;
        long min = q.MinValue ?? 0;
        int width = q.VarRef?.BitWidth ?? 16;
        bool sentinelMax = max is { } mx && mx > 0xFFFF && !(width >= 32 && mx <= 0xFFFFF);
        canRewriteDefault = !sentinelMax && width is >= 8 and <= 32;
        if (sentinelMax)
            note = $"IFR maximum is a sentinel (0x{max!.Value:X}) - unlock / runtime command only, default not rewritten";
        bool realRange = max is not null || q.MinValue is not null;
        if (!realRange) return true;
        if (requested < min)
        {
            note = $"{requested} is below the IFR minimum {min} - not applied";
            return false;
        }
        long step = q.Step ?? 0;
        if (step > 1 && value > min && (value - min) % step != 0)
        {
            long aligned = min + ((value - min + step / 2) / step) * step;
            if (max is { } ms && !sentinelMax && aligned > ms) aligned -= step;
            note = $"{value} aligned to the IFR step {step} -> {aligned}";
            value = aligned;
        }
        if (max is { } m && !sentinelMax && value > m)
        {
            note = $"{value} capped to the IFR maximum {m}";
            value = m;
        }
        return true;
    }

    /// <summary>IFR range/step text for the preview (G9), e.g. " (range 0..262143, step 1)".</summary>
    protected static string RangeTag(SetupQuestion q)
    {
        if (q.Kind != SetupQuestionKind.Numeric) return "";
        long min = q.MinValue ?? 0;
        string max = q.MaxValue is { } m ? m.ToString(CultureInfo.InvariantCulture) : "?";
        long step = q.Step is { } s && s > 1 ? s : 1;
        return $" (range {min}..{max}, step {step})";
    }

    /// <summary>
    /// Runtime command line for one control: <c>setup_var_cv</c> + RU.efi hint (from the engine) plus
    /// <c>amisetupwriter</c>. G5: for a w16/w32 field the amisetupwriter form is annotated with the width, because
    /// <c>amisetupwriter 0xOFF 0xVAL</c> writes a single byte and would silently truncate a 32-bit tREFI.
    /// </summary>
    protected static void AppendRuntimeCommand(UefiSetupModel setup, SetupQuestion q, long value, List<string> dst)
    {
        string? sv = setup.ExportRuntimeCommand(q, value);
        string? ami = null;
        string? plain = RecipeSetupHelpers.FormatAmiSetupWriterCommand(q, value);
        if (plain != null && q.VarRef != null)
        {
            int bits = q.VarRef.BitWidth;
            int bytes = Math.Max(1, (bits + 7) / 8);
            ami = plain;
            if (bytes > 1)
                ami += $"  (w{bits}: {bytes}-byte field - amisetupwriter writes ONE byte, use setup_var_cv for the full value)";
        }
        if (!string.IsNullOrEmpty(sv) && !string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {sv}  |  {ami}");
        else if (!string.IsNullOrEmpty(sv))
            dst.Add($"{q.Name}: {sv}");
        else if (!string.IsNullOrEmpty(ami))
            dst.Add($"{q.Name}: {ami}");
    }

    // ---------------------------------------------------------------- analysis model

    private sealed class Item
    {
        public required SetupQuestion Q { get; init; }
        public required string Name { get; init; }
        public required bool IsString { get; init; }
        public bool Resolved { get; set; }
        public MemOcTarget Target { get; set; }
        public string? Note { get; set; }
        public SetupQuestion? StringTwin { get; set; }
        /// <summary>Set when this item IS a triggered paired gate: the value item it gates.</summary>
        public string? GateFor { get; set; }
        /// <summary>Gate items triggered by this value item (printed as "(gate: Tref Ctrl -> Manual)").</summary>
        public List<Item> Gates { get; } = new();
    }

    private sealed class Analysis
    {
        public required UefiSetupModel Setup { get; init; }
        public required List<Item> Items { get; init; }
        public required int MatchCount { get; init; }
        public required bool Apply { get; init; }
        public required string Mode { get; init; }
        public required IReadOnlyDictionary<string, string>? Parameters { get; init; }
    }

    private bool TryAnalyse(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters, out Analysis analysis, out string error)
    {
        analysis = null!;
        error = "";
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError) { error = paramError; return false; }
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
        {
            error = "Requires a UEFI firmware image with an HII/IFR Setup model.";
            return false;
        }
        if (!IsPlatformSupported(image, setup)) { error = PlatformRejectReason; return false; }

        var matches = DistinctMatches(setup.AllQuestions.Where(q => MatchesQuestion(q, Clean(q))));
        if (matches.Count == 0)
        {
            error = $"No {TargetLabel} option found in Setup IFR.";
            return false;
        }
        if (RejectMatches(matches) is { } reject) { error = reject; return false; }

        bool apply = IsApplyMode(parameters);
        string mode = ModeOf(parameters);
        var items = new List<Item>(matches.Count);

        foreach (var q in matches)
        {
            string name = Clean(q);
            if (q.Kind == SetupQuestionKind.String)
            {
                items.Add(new Item
                {
                    Q = q, Name = name, IsString = true, Resolved = false,
                    Note = "BIOS text field - unlock only, the value is typed in BIOS (its Numeric twin carries it)",
                });
                continue;
            }
            if (TryResolve(q, name, apply, parameters, out MemOcTarget t, out string? note))
                items.Add(new Item { Q = q, Name = name, IsString = false, Resolved = true, Target = t, Note = note });
            else
                items.Add(new Item { Q = q, Name = name, IsString = false, Resolved = false, Note = note });
        }

        // G3: paired mode gates for every resolved value (gate command emitted before the value command).
        var gateSeen = new HashSet<SetupQuestion>();
        foreach (var it in items.Where(i => i.Resolved).ToList())
        {
            string knob = KnobKey(it.Name);
            foreach (var g in GatesFor(knob, it.Q, it.Target.Value, parameters))
            {
                var gq = FindGate(setup, it.Q, g);
                if (gq is null) continue;
                if (!MemOcGates.TryLabelOrPrefix(gq, g.Label, out long gv)) continue;   // board offers no such gate label
                if (!gateSeen.Add(gq)) continue;
                var gi = items.FirstOrDefault(i => ReferenceEquals(i.Q, gq));
                if (gi is null)
                {
                    gi = new Item { Q = gq, Name = Clean(gq), IsString = false };
                    items.Add(gi);
                }
                gi.Resolved = true;
                gi.Target = new MemOcTarget(gv, true, g.Label);
                gi.GateFor = it.Name;
                gi.Note = null;
                it.Gates.Add(gi);
            }
        }

        // G4: a Numeric write pairs with its String twin (unlock-only). The twin is normally already in the match set;
        // when the recipe pattern only matched the Numeric it is listed here so the user knows the BIOS field exists.
        foreach (var it in items.Where(i => i.Resolved && i.Q.Kind == SetupQuestionKind.Numeric).ToList())
        {
            var twin = MemOcGates.FindStringTwin(setup, it.Q);
            if (twin is null) continue;
            it.StringTwin = twin;
            if (items.Any(x => ReferenceEquals(x.Q, twin))) continue;
            items.Add(new Item
            {
                Q = twin, Name = Clean(twin), IsString = true, Resolved = false,
                Note = $"String twin of the Numeric '{it.Name}' at 0x{it.Q.VarRef?.ByteOffset:X} - unlock only, value typed in BIOS",
            });
        }

        analysis = new Analysis
        {
            Setup = setup, Items = items, MatchCount = matches.Count, Apply = apply, Mode = mode, Parameters = parameters,
        };
        return true;
    }

    /// <summary>
    /// Finds the gate question. Same-store by default (AM5 <c>Trfc1</c> exists in six family stores, each with its own
    /// <c>Trfc1 Ctrl</c>, and the ASUS OCMR twin has no gate at all); a gate declared with
    /// <see cref="MemOcGate.SameStoreOnly"/> = false falls back to the first board-wide copy.
    /// </summary>
    private static SetupQuestion? FindGate(UefiSetupModel setup, SetupQuestion valueQ, MemOcGate g)
    {
        string want = MemOcGates.CleanQuestionName(g.GateName);
        string store = valueQ.VarRef?.VarStoreName ?? "";
        SetupQuestion? fallback = null;
        foreach (var c in setup.AllQuestions)
        {
            if (c.Kind != SetupQuestionKind.OneOf || c.Options.Count == 0) continue;
            if (!MemOcGates.CleanQuestionName(c.Name).Equals(want, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(store) && string.Equals(c.VarRef?.VarStoreName, store, StringComparison.OrdinalIgnoreCase))
                return c;
            if (!g.SameStoreOnly) fallback ??= c;
        }
        return fallback;
    }

    // ---------------------------------------------------------------- preview / plan

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!TryAnalyse(image, parameters, out Analysis a, out string error))
            return new ModRecipePreview { IsApplicable = false, Summary = error };

        int hidden = a.Items.Count(i => RecipeSetupHelpers.IsHiddenOrLocked(i.Q));
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = RiskFor(parameters),
            Summary = BuildSummary(a, hidden),
        };

        int steps = 0;
        foreach (var it in a.Items)
        {
            if (steps++ >= MaxSteps) break;
            preview.PlannedSteps.Add(StepFor(a, it));
        }
        if (a.Items.Count > MaxSteps)
            preview.PlannedSteps.Add($"... and {a.Items.Count - MaxSteps} more matched option(s) (all are unlocked; the runtime commands below cover every resolved one).");

        AppendRuntimeCommands(a, preview.RuntimeCommands);
        foreach (string w in Warnings(parameters)) preview.Warnings.Add(w);
        if (preview.RuntimeCommands.Count > 0 && image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv / RU.efi commands at runtime instead of reflashing SPI!");

        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!TryAnalyse(image, parameters, out Analysis a, out string error))
            return new ModRecipeResult { Success = false, Error = error };

        var runtimeCmds = new List<string>();
        AppendRuntimeCommands(a, runtimeCmds);

        int unlocked = 0, defaults = 0, resolved = 0;
        foreach (var it in a.Items)
            if (RecipeSetupHelpers.UnlockQuestion(a.Setup, it.Q)) unlocked++;

        foreach (var it in a.Items)
        {
            if (!it.Resolved) continue;
            resolved++;
            if (!a.Apply || !it.Target.SetDefault) continue;
            if (a.Setup.SetOptimalDefault(it.Q, it.Target.Value, out _)) defaults++;
            if (a.Setup.SetFailsafeDefault(it.Q, it.Target.Value, out _)) defaults++;
        }

        var plan = a.Setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced (options already at target or not toggleable)."
                : null,
            Summary = $"Prepared {Name}: {a.MatchCount} matched ({resolved} with a resolved value), {unlocked} unlock change(s), {defaults} default change(s) (Mode={a.Mode}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        foreach (string w in Warnings(parameters)) res.Warnings.Add(w);
        return res;
    }

    /// <summary>G3: gate commands first, then value commands, so a runtime user flips a mode gate before the number.</summary>
    private static void AppendRuntimeCommands(Analysis a, List<string> dst)
    {
        foreach (var it in a.Items.Where(i => i.Resolved && i.GateFor != null))
            AppendRuntimeCommand(a.Setup, it.Q, it.Target.Value, dst);
        foreach (var it in a.Items.Where(i => i.Resolved && i.GateFor == null))
            AppendRuntimeCommand(a.Setup, it.Q, it.Target.Value, dst);
    }

    private string BuildSummary(Analysis a, int hidden)
    {
        var groups = a.Items
            .Where(i => !i.IsString || i.Resolved)
            .GroupBy(i => KnobKey(i.Name), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Key: g.Key, Count: g.Count()))
            .Where(x => x.Count > 1)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        string copies = groups.Count == 0 ? "" : "; copies: " + string.Join(", ", groups.Select(g => $"{g.Key} x{g.Count}"));
        return $"Found {a.MatchCount} {TargetLabel} option(s) ({hidden} hidden/locked; {ParamTag(a.Parameters, a.Mode)}{copies}).";
    }

    private string StepFor(Analysis a, Item it)
    {
        string store = MemOcGates.StoreTag(it.Q);
        if (it.IsString)
        {
            string? menu = MemOcGates.MenuPath(it.Q);
            string note = string.IsNullOrEmpty(it.Note) ? "" : $"; {it.Note}";
            return $"Unlock String field '{it.Name}' [{store}]{(menu is null ? "" : $" (menu: {menu})")}{note}.";
        }
        if (!it.Resolved)
        {
            string note = string.IsNullOrEmpty(it.Note) ? "" : $"; {it.Note}";
            return $"Unhide '{it.Name}' [{store}] (unlock only{note}).";
        }

        string value = it.Q.Kind == SetupQuestionKind.Numeric
            ? it.Target.Value.ToString(CultureInfo.InvariantCulture)
            : $"{it.Target.Value} ({it.Target.Label ?? RecipeSetupHelpers.DescribeOption(it.Q, it.Target.Value)})";
        string range = RangeTag(it.Q);
        string fit = string.IsNullOrEmpty(it.Note) ? "" : $" ({it.Note})";
        string gate = GateSuffix(it);
        string twin = it.StringTwin != null && !a.Items.Any(x => x.IsString && ReferenceEquals(x.Q, it.StringTwin))
            ? $" String twin at 0x{it.StringTwin.VarRef?.ByteOffset:X} unlocked (typed in BIOS)."
            : "";

        if (a.Apply && it.Target.SetDefault)
            return $"Set '{it.Name}' [{store}] Optimal & Failsafe default -> {value}{range}{fit} and unlock visibility{gate}.{twin}";
        if (a.Apply)
            return $"Unhide '{it.Name}' [{store}] - value {value}{range}{fit} is emitted as a runtime command only (default not rewritten){gate}.{twin}";
        return $"Unhide '{it.Name}' [{store}] and export runtime command for {value}{range}{fit}{gate}; ROM default left unchanged (Mode={a.Mode}).{twin}";
    }

    private static string GateSuffix(Item it)
    {
        if (it.GateFor != null)
            return $" (paired mode gate for '{it.GateFor}')";
        if (it.Gates.Count == 0) return "";
        return " (gate: " + string.Join(", ", it.Gates.Select(g => $"{g.Name} -> {g.Target.Label ?? g.Target.Value.ToString(CultureInfo.InvariantCulture)}")) + ")";
    }
}
