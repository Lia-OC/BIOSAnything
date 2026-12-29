using System.Globalization;
using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// AMD EPYC / Supermicro SystemAccess visibility gate (research\epyc-server-mods.md §1 item 3, §3.7,
/// ranked-opportunity 1 + 7). On ROMED8-2T 4.30 the "AMD CBS" SubmenuRef (QID 0x0046) is
/// <c>GrayOutIf EqIdVal(Q_01AD, 1)</c>, where Q 0x01AD is an <b>unnamed</b> Numeric in varstore
/// <c>SystemAccess</c> (e770bb69-bcb4-4d04-9e97-23ff9456feac) at byte offset 0. On H13SSL the same gate is
/// Q 0x0212 (it also greys Above 4G Decoding / Re-Size BAR Support, Q 0x0062/0x0063); on H12SSL Q 0x020A.
/// Setting that byte's default to 0 stops AMD CBS (and on Supermicro Above 4G / Re-Size BAR) from being
/// greyed out; the zero-flash route is <c>setup_var_cv SystemAccess:0x0 0x1 0x0</c>.
/// The gate question is resolved by varstore + byte offset + "unnamed Numeric referenced by a
/// SystemAccess+0x0000 = 1 suppression", never by QID alone (QIDs are reused across FormSets: on ROMED8
/// Q 0x01AD is also the USB "XHCI Controller0 enable" OneOf in AmdSetupSSP). A <c>GateQid</c> override is
/// accepted for boards whose IFR condition cannot be parsed.
/// </summary>
public sealed class AmdSystemAccessUnlockRecipe : IParameterizedModRecipe
{
    /// <summary>VarStore GUID of the EPYC visibility gate store (also referenced by PBS with id 0xF000).</summary>
    public static readonly Guid SystemAccessVarGuid = new("e770bb69-bcb4-4d04-9e97-23ff9456feac");

    /// <summary>Suppression condition text produced by SuppWhy: "when 'Q 0x01AD' (Numeric, SystemAccess+0x0000) = 1".</summary>
    private static readonly Regex GateCondition = new(
        @"Q\s*0x(?<qid>[0-9A-Fa-f]+)'?\s*\(\s*Numeric\s*,\s*SystemAccess\s*\+\s*0x0+\s*\)\s*=\s*1\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Guarded items worth naming first (the CBS / ReBAR / SR-IOV / power menus the gate exists for).</summary>
    private static readonly Regex GuardedPriority = new(
        @"AMD\s*CBS|Above\s*4G|Re-?[Ss]ize\s*BAR|SR-?IOV|cTDP|Precision\s*Boost|Package\s*Power|PPT|Trusted\s*Computing|TPM",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Id => "uefi.amd-systemaccess-unlock";
    public string Name => "AMD SystemAccess visibility gate unlock";
    public string Description =>
        "Sets the default of the unnamed SystemAccess gate Numeric (varstore SystemAccess e770bb69-bcb4-4d04-9e97-23ff9456feac, offset 0x0) to 0 so the items it greys out stop " +
        "being greyed: on ROMED8-2T 4.30 the AMD CBS SubmenuRef (Q 0x0046, gated by Q 0x01AD), on H13SSL Above 4G Decoding / Re-Size BAR Support + AMD CBS (gate Q 0x0212), on H12SSL Q 0x020A; " +
        "the same gate exists on ASUS AM5 (TUF B850M: gate Q 0x0344 greys Above 4G Decoding / Resize BAR / SR-IOV Support, 101 items). AMD platforms only — Intel boards (ASUS Z790/Z890) carry the same varstore for their own gate and are refused. " +
        "Mode=UnlockOnly (default) only unhides the gate control and exports the zero-flash setup_var_cv SystemAccess:0x0 0x1 0x0 line; Mode=Apply also rewrites the gate byte's Optimal & Failsafe default to 0. " +
        "A greyed-out CBS ref is not a promise the menu renders (GENOAD8X / SIENAD8 already show AMD CBS Normal) and the runtime variable write is inferred from the IFR gate, not hardware-verified.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply mode", "UnlockOnly", ["UnlockOnly", "Apply"],
            "UnlockOnly (default) unhides the gate control and exports setup_var_cv SystemAccess:0x0 0x1 0x0; Apply also sets the gate byte's Optimal & Failsafe default to 0 (gate open)."),
        new("GateQid", "Gate question id override (hex)", "Auto", null,
            "Question id (e.g. 0x01AD, 0x0212, 0x020A) of the SystemAccess gate byte, for boards whose GrayOutIf condition cannot be parsed. Auto resolves it from the 'when Q 0x.... (Numeric, SystemAccess+0x0000) = 1' suppression."),
    ];

    private sealed record GateInfo(SetupQuestion Question, List<string> Guarded);

    private static bool ApplyOf(IReadOnlyDictionary<string, string>? p) =>
        RecipeSetupHelpers.GetParam(p, "Mode", "UnlockOnly").Equals("Apply", StringComparison.OrdinalIgnoreCase);

    private static bool HasSystemAccessVarStore(UefiSetupModel setup) =>
        setup.Browser.VarStores.Any(v =>
            v.Name.Contains("SystemAccess", StringComparison.OrdinalIgnoreCase) || v.Guid == SystemAccessVarGuid);

    /// <summary>
    /// AMD-only gate. ASUS Intel boards (Z790/Z890 ...) carry the very same SystemAccess varstore and an
    /// unnamed gate Numeric at +0x0000, so the varstore alone is not a platform marker: on Z790 HERO the
    /// recipe used to go READY and claim it "guards 215 item(s)" (TPM State, Above 4G Decoding, SR-IOV ...).
    /// The recipe is the AMD EPYC / Supermicro / ASUS AM5 gate; Intel images are refused.
    /// </summary>
    private static bool IsSystemAccessPlatform(IFirmwareImage image, UefiSetupModel setup) =>
        RecipeSetupHelpers.IsAmdPlatform(image, setup);

    private const string NotAmdReason =
        "Not an AMD platform: the SystemAccess visibility gate is only opened on AMD EPYC / Supermicro / ASUS AM5 images. " +
        "Intel boards carry a SystemAccess varstore too (ASUS Z790/Z890 security gate) and are refused.";

    private static string NameOf(SetupQuestion q) =>
        string.IsNullOrWhiteSpace(q.Name) ? "(unnamed)" : q.Name.Trim();

    private static bool TryParseQid(string text, out ushort qid)
    {
        qid = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        if (t.StartsWith("Q_", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        int cut = t.IndexOfAny(['_', ' ']);
        if (cut > 0) t = t[..cut];
        return ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out qid);
    }

    /// <summary>
    /// Resolves the SystemAccess gate byte: an unnamed Numeric at SystemAccess+0x0000 whose QID is named by a
    /// "when 'Q 0x....' (Numeric, SystemAccess+0x0000) = 1" suppression. Falls back to the explicit GateQid
    /// parameter, then to the single candidate when the image has exactly one SystemAccess+0x0000 numeric.
    /// </summary>
    private static GateInfo? ResolveGate(UefiSetupModel setup, string gateQidParam, out string why)
    {
        why = "";
        var candidates = setup.AllQuestions
            .Where(q => q.Kind == SetupQuestionKind.Numeric
                        && q.VarRef != null
                        && (q.VarRef.VarStoreName.Equals("SystemAccess", StringComparison.OrdinalIgnoreCase)
                            || q.VarRef.VarStoreGuid == SystemAccessVarGuid)
                        && q.VarRef.ByteOffset == 0
                        && string.IsNullOrWhiteSpace(q.Name))
            .ToList();
        if (candidates.Count == 0)
        {
            why = "No unnamed Numeric at SystemAccess+0x0000 in the Setup model — this image has no IFR-visible SystemAccess gate to open.";
            return null;
        }

        var candidateQids = candidates.Select(c => c.QuestionId).ToHashSet();
        var refQids = new HashSet<ushort>();
        var guarded = new List<string>();
        foreach (var q in setup.AllQuestions)
        {
            foreach (var s in q.Suppressions)
            {
                if (!s.Active) continue;
                var m = GateCondition.Match(s.ConditionSummary ?? "");
                if (!m.Success) continue;
                if (!ushort.TryParse(m.Groups["qid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort refQid)) continue;
                if (!candidateQids.Contains(refQid)) continue;
                refQids.Add(refQid);
                guarded.Add($"'{NameOf(q)}' [QID 0x{q.QuestionId:X4}, {s.Effect}]");
            }
        }

        SetupQuestion? gate = null;
        if (refQids.Count > 0)
            gate = candidates.FirstOrDefault(c => refQids.Contains(c.QuestionId));
        if (gate == null && !gateQidParam.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseQid(gateQidParam, out ushort wanted))
                gate = candidates.FirstOrDefault(c => c.QuestionId == wanted);
            else
            {
                why = $"GateQid='{gateQidParam}' is not a hex question id (expected e.g. 0x01AD).";
                return null;
            }
            if (gate == null)
            {
                why = $"No unnamed SystemAccess+0x0000 Numeric with QID 0x{wanted:X4} in this image (candidates: {string.Join(", ", candidates.Select(c => $"0x{c.QuestionId:X4}"))}).";
                return null;
            }
        }
        if (gate == null && refQids.Count == 0 && candidates.Count == 1)
            gate = candidates[0];
        if (gate == null)
        {
            why = $"Could not identify the SystemAccess gate: {candidates.Count} unnamed Numeric(s) at SystemAccess+0x0000 ({string.Join(", ", candidates.Select(c => $"0x{c.QuestionId:X4}"))}) " +
                  "and no GrayOutIf condition names one. Pass --param GateQid=0x....";
            return null;
        }
        // Name the menus the gate exists for first, then the rest (the same gate byte greys hundreds of items).
        var ordered = guarded.Distinct()
            .OrderByDescending(g => GuardedPriority.IsMatch(g))
            .ToList();
        return new GateInfo(gate, ordered);
    }

    private static string GateLine(SetupQuestion gate) =>
        $"Q 0x{gate.QuestionId:X4} (unnamed Numeric, SystemAccess+0x{gate.VarRef!.ByteOffset:X4}, " +
        (gate.OptimalDefault.HasValue ? $"default 0x{gate.OptimalDefault.Value:X}" : "no IFR default record") + ")";

    private static string RuntimeLine(UefiSetupModel setup, SetupQuestion gate)
    {
        string? sv = setup.ExportRuntimeCommand(gate, 0);
        // QC 2026-12-28: the gate byte sits at SystemAccess+0x0000; amisetupwriter addresses the Setup
        // variable, so a zero-offset companion would write an unrelated byte. Use the shared formatter
        // (offset 0 / missing store name -> no amisetupwriter line; setup_var_cv + efivarfs stay).
        string? ami = RecipeSetupHelpers.FormatAmiSetupWriterCommand(gate, 0);
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(sv)) parts.Add(sv);
        if (!string.IsNullOrEmpty(ami)) parts.Add(ami);
        parts.Add("efivarfs: SystemAccess payload[0] = 0x00");
        return string.Join("  |  ", parts);
    }

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);
    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsSystemAccessPlatform(image, setup))
            return new ModRecipePreview { IsApplicable = false, Summary = NotAmdReason };
        if (!HasSystemAccessVarStore(setup))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No SystemAccess varstore (e770bb69-bcb4-4d04-9e97-23ff9456feac) in this image — not an AMD EPYC / Supermicro SystemAccess-gated platform.",
            };

        var gate = ResolveGate(setup, RecipeSetupHelpers.GetParam(parameters, "GateQid", "Auto"), out string why);
        if (gate == null)
            return new ModRecipePreview { IsApplicable = false, Summary = why };

        bool apply = ApplyOf(parameters);
        string guardedText = gate.Guarded.Count > 0 ? string.Join(", ", gate.Guarded.Take(5)) : "nothing in the parsed IFR (gate already open or refs not attributed)";
        if (gate.Guarded.Count > 5) guardedText += $", +{gate.Guarded.Count - 5} more item(s)";
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = SecuritySeverity.Warning,
            Summary = $"SystemAccess gate {GateLine(gate.Question)} guards {gate.Guarded.Count} item(s): {guardedText} (Mode={(apply ? "Apply" : "UnlockOnly")}).",
        };

        if (apply)
            preview.PlannedSteps.Add($"Set the SystemAccess gate byte {GateLine(gate.Question)} Optimal & Failsafe default -> 0 (gate open: greyed items become editable). No IFR splice — the gate control itself stays hidden.");
        else
            preview.PlannedSteps.Add($"Export the zero-flash gate write for {GateLine(gate.Question)}; no ROM edit in UnlockOnly (the gate byte default is only rewritten in Mode=Apply).");
        foreach (string g in gate.Guarded.Take(6))
            preview.PlannedSteps.Add($"Gate guards {g} — flips to editable once SystemAccess+0x0000 = 0.");
        preview.RuntimeCommands.Add($"SystemAccess gate (Q 0x{gate.Question.QuestionId:X4}): {RuntimeLine(setup, gate.Question)}");

        preview.Warnings.Add("A greyed-out AMD CBS ref is not a promise the menu renders: GENOAD8X / SIENAD8 already show AMD CBS Normal, and H12SSL additionally suppresses the ref with a literal 1 that this gate cannot open.");
        preview.Warnings.Add("The runtime SystemAccess write (EFI variable payload[0] = 0) is inferred from the IFR GrayOutIf gate, not verified on hardware — prefer the exported setup_var_cv route over reflashing SPI.");
        preview.Warnings.Add("Some items carry a second gate this byte does not open (e.g. ASUS AM5 Above 4G Decoding is also greyed while AMD_PBS_SETUP+0x0005 = 1); pair with uefi.sriov-above4g for the SR-IOV / Above 4G / Re-Size BAR invisibility + enable.");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("PSB / Boot Guard brick risk detected: use the exported runtime command instead of reflashing SPI.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!IsSystemAccessPlatform(image, setup))
            return new ModRecipeResult { Success = false, Error = NotAmdReason };
        if (!HasSystemAccessVarStore(setup))
            return new ModRecipeResult { Success = false, Error = "No SystemAccess varstore (e770bb69-bcb4-4d04-9e97-23ff9456feac) in this image." };

        var gate = ResolveGate(setup, RecipeSetupHelpers.GetParam(parameters, "GateQid", "Auto"), out string why);
        if (gate == null)
            return new ModRecipeResult { Success = false, Error = why };

        bool apply = ApplyOf(parameters);
        var q = gate.Question;
        int modified = 0;
        // Deliberately NO IFR splice / unhide of the unnamed gate control: the useful effect is the gate byte's
        // default value (a raw SetupData/NVRAM default write), which also keeps the apply free of LZMA recompression.
        if (apply)
        {
            bool o1 = setup.SetOptimalDefault(q, 0, out _);
            bool o2 = setup.SetFailsafeDefault(q, 0, out _);
            if (o1 || o2) modified++;
        }

        var runtimeCmds = new List<string> { $"SystemAccess gate (Q 0x{q.QuestionId:X4}): {RuntimeLine(setup, q)}" };
        var plan = setup.BuildPatchPlan();
        // UnlockOnly always delivers the zero-flash runtime line (no ROM edit). Apply only succeeds when a default
        // was actually rewritten: a gate byte already at 0 has nothing to change (the old expression was always
        // true because runtimeCmds is never empty, so its "nothing changed" error was unreachable).
        bool changed = !plan.IsEmpty;
        bool ok = changed || !apply;
        var res = new ModRecipeResult
        {
            Success = ok,
            Error = ok ? null : "SystemAccess gate byte was already at 0 (no default rewritten; nothing changed).",
            Summary = $"SystemAccess gate 0x{q.QuestionId:X4} (SystemAccess+0x0000): {modified} change(s); {gate.Guarded.Count} guarded item(s) (Mode={(apply ? "Apply" : "UnlockOnly")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        res.Warnings.Add("Greyed-out CBS refs are not guaranteed to render after the gate opens; the runtime variable write is untested on hardware.");
        return res;
    }
}
