using System.Text.RegularExpressions;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// X299 / C422 / W790 HEDT Re-Size BAR unhide. All seven ASUS X299/C422 CAPs expose
/// <c>Re-Size BAR Support</c> at QID 0x2779, <c>PCI_COMMON</c>+0x4 — OneOf 0..1, optimal default 0,
/// <c>Suppressed, GrayedOut</c> (research/hedt-ws-modding.md §3.8) — while the W790 boards carry the modern
/// <c>PCIe Resizable BAR Support</c> (W790E-SAGE: IntelSetup+0x451 default 0 + a Suppressed Setup+0x16C copy
/// default 1) plus <c>Resizable BAR Max Size</c>. Neither board family has a working string table for these
/// items (X299 options resolve to "CD/DVD Drive"/"PCMCIA Device", W790 to "CPU4_DIMM_H1_AssetTag"/...), so the
/// enable value is resolved by LABEL when the label is real and otherwise by VALUE (the non-zero option of the
/// 0/1 OneOf).
/// <para>
/// Gate: <see cref="IsX299C422OrW790"/> — an Intel HEDT/WS image (see
/// <see cref="HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley"/>) whose Re-Size BAR item has one of the two
/// documented shapes. Purley / Whitley servers (C621, C621A, C741) also satisfy IsIntelHedtOrPurley but expose
/// the same <c>Re-Size BAR Support</c> label in the generic <c>Setup</c> varstore (C621 SAGE Setup+0x146,
/// C621A X12SPA Setup+0xF8, C741 MS33-AR1 Setup+0x1AA) — a different platform generation, rejected here
/// (research/recipe-applicability-matrix.md A9). Consumer boards keep using <c>uefi.rebar-enabler</c> /
/// <c>uefi.mmio-4g-allocation</c>, server boards keep using <c>uefi.rebar-enabler</c>.
/// </para>
/// </summary>
public sealed class HedtReBarUnhideRecipe : IParameterizedModRecipe
{
    private static readonly Regex Pattern = new(
        @"^\s*(Re-?[Ss]ize\s+BAR\s+Support|(PCIe\s+)?Resizable\s+BAR\s+Support)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>W790 shape: "PCIe Resizable BAR Support" (IntelSetup+0x451) / "Resize BAR Support" (Setup+0x11E).</summary>
    private static readonly Regex W790Shape = new(
        @"^\s*((PCIe\s+)?Resizable\s+BAR\s+Support|Resize\s+BAR\s+Support)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>X299/C422 varstore that holds the Re-Size BAR question (ASUS PCI_COMMON+0x4, QID 0x2779).</summary>
    internal const string X299VarStore = "PCI_COMMON";

    public string Id => "uefi.x299-w790-rebar-unhide";
    public string Name => "X299 / C422 / W790 HEDT: unhide & enable Re-Size BAR Support";
    public string Description =>
        "Unhides and enables Re-Size BAR Support on ASUS X299 / C422 (QID 0x2779, PCI_COMMON+0x4, suppressed + " +
        "grayed out, default 0) and the Resizable BAR Support item on W790 (IntelSetup+0x451 default 0 + Setup+0x16C " +
        "copy). Resolves Enable by option label when the label is real, otherwise by value (the non-zero option of " +
        "the 0/1 OneOf) because the X299/W790 string tables are desynced. Mode=Apply (default) flips visibility and " +
        "sets the Optimal & Failsafe default to 1; Mode=UnlockOnly only unhides and exports the setup_var_cv command. " +
        "Not for C621 / C621A / C741 Purley-Whitley servers: they expose Re-Size BAR Support in the generic Setup " +
        "varstore instead (use uefi.rebar-enabler). ReBAR only takes effect with CSM Disabled and a large enough " +
        "64-bit MMIO window.";
    public ModRecipeCategory Category => ModRecipeCategory.Performance;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies => RecipeSetupHelpers.AllUefiFamilies;

    public IReadOnlyList<ModRecipeParameter> Parameters { get; } =
    [
        new("Mode", "Apply Mode", "Apply", ["Apply", "UnlockOnly"],
            "Apply (default) unhides the option AND sets its Optimal & Failsafe default to 1; UnlockOnly only unhides it and exports the runtime command."),
    ];

    /// <summary>
    /// True only for the two shapes this recipe documents:
    /// <list type="bullet">
    /// <item>X299/C422 — <c>Re-Size BAR Support</c> in the ASUS <c>PCI_COMMON</c> varstore (QID 0x2779, PCI_COMMON+0x4);</item>
    /// <item>W790 — <c>PCIe Resizable BAR Support</c> (IntelSetup+0x451) or the <c>Resize BAR Support</c> Setup copy.</item>
    /// </list>
    /// Purley / Whitley servers (C621 / C621A / C741) call the same item <c>Re-Size BAR Support</c> but place it in
    /// the generic <c>Setup</c> varstore — that is not an X299/C422 or W790 layout, so it is rejected.
    /// </summary>
    internal static bool IsSupportedShape(SetupQuestion q)
    {
        if (!Pattern.IsMatch(q.Name)) return false;
        if (W790Shape.IsMatch(q.Name)) return true;
        // "Re-Size BAR Support": only the ASUS PCI_COMMON copy is the X299/C422 item.
        return q.VarRef != null
            && q.VarRef.VarStoreName.Equals(X299VarStore, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Platform gate: Intel HEDT/WS image (X299/C422/W790 class) that actually carries one of the documented
    /// Re-Size BAR shapes. Rejects Purley/Whitley server boards (C621/C621A/C741) whose item lives in Setup, and
    /// every consumer board (no SocketMemoryConfig / HEDT memory controls → IsIntelHedtOrPurley is false).
    /// </summary>
    public static bool IsX299C422OrW790(IFirmwareImage image, UefiSetupModel setup) =>
        HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup)
        && setup.AllQuestions.Any(q => q.Kind == SetupQuestionKind.OneOf && IsSupportedShape(q));

    public ModRecipePreview Preview(IFirmwareImage image) => Preview(image, null);

    public ModRecipePreview Preview(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipePreview { IsApplicable = false, Summary = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup))
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "X299 / C422 / W790 HEDT only (no SocketMemoryConfig / HEDT memory controls detected — consumer boards use uefi.rebar-enabler).",
            };

        var allRebar = setup.AllQuestions
            .Where(q => q.Kind == SetupQuestionKind.OneOf && Pattern.IsMatch(q.Name))
            .ToList();
        var matches = allRebar.Where(IsSupportedShape).ToList();
        if (matches.Count == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = allRebar.Count > 0
                    ? $"Re-Size BAR Support is exposed in the generic Setup varstore on this image ({DescribeShapes(allRebar)}) — " +
                      "that is the Purley / Whitley server (C621 / C621A / C741) layout, not X299 / C422 or W790. " +
                      "Server boards keep using uefi.rebar-enabler."
                    : "No Re-Size BAR / Resizable BAR Support option found in Setup IFR.",
            };

        bool apply = IsApply(parameters);
        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = image.Security?.HasBrickRisk == true ? SecuritySeverity.CriticalBrickRisk : SecuritySeverity.Warning,
            Summary = $"Found {matches.Count} Re-Size/Resizable BAR option(s): {string.Join(", ", matches.Select(m => $"{m.Name.Trim()} [QID 0x{m.QuestionId:X4}, {m.VarRef?.VarStoreName ?? "?"}+0x{(m.VarRef?.ByteOffset ?? 0):X}]").Distinct())} (Mode={(apply ? "Apply" : "UnlockOnly")}).",
        };

        foreach (var q in matches)
        {
            string where = q.VarRef != null ? $"{q.VarRef.VarStoreName}+0x{q.VarRef.ByteOffset:X}" : "no varstore";
            if (!TryResolveEnable(q, out long target, out bool byValue))
            {
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (QID 0x{q.QuestionId:X4}, {where}) — no 0/1 enable option, default left alone.");
                continue;
            }
            string label = byValue
                ? $"{target}; option labels are string-table garbage in this ROM, resolved by value"
                : RecipeSetupHelpers.DescribeOption(q, target);
            if (apply)
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (QID 0x{q.QuestionId:X4}, {where}) and set Optimal & Failsafe default -> {target} ({label}).");
            else
                preview.PlannedSteps.Add($"Unhide '{q.Name.Trim()}' (QID 0x{q.QuestionId:X4}, {where}) (default unchanged; runtime command exported for {target}/{label}).");
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, preview.RuntimeCommands);
        }

        preview.Warnings.Add("Re-Size BAR needs CSM (Compatibility Support Module) Disabled — the ASUS item help says so — and a 64-bit MMIO window large enough for the GPU BAR (MMIOH / Above 4G settings where the board offers them).");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Boot Guard / PSB detected: prefer running the exported setup_var_cv command at runtime instead of reflashing SPI!");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image) => BuildPlan(image, null);

    public ModRecipeResult BuildPlan(IFirmwareImage image, IReadOnlyDictionary<string, string>? parameters)
    {
        if (RecipeSetupHelpers.ValidateParameters(Parameters, parameters) is { } paramError)
            return new ModRecipeResult { Success = false, Error = paramError };
        if (!SupportedFamilies.Contains(image.Family) || image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "Requires a UEFI firmware image with an HII/IFR Setup model." };
        if (!HedtPurleyMemoryOcRecipe.IsIntelHedtOrPurley(image, setup))
            return new ModRecipeResult { Success = false, Error = "X299 / C422 / W790 HEDT only (no SocketMemoryConfig / HEDT memory controls detected)." };

        var allRebar = setup.AllQuestions
            .Where(q => q.Kind == SetupQuestionKind.OneOf && Pattern.IsMatch(q.Name))
            .ToList();
        var matches = allRebar.Where(IsSupportedShape).ToList();
        if (matches.Count == 0)
            return new ModRecipeResult
            {
                Success = false,
                Error = allRebar.Count > 0
                    ? $"Re-Size BAR Support lives in the generic Setup varstore ({DescribeShapes(allRebar)}) — Purley / Whitley server (C621 / C621A / C741) layout, not X299 / C422 or W790. Use uefi.rebar-enabler."
                    : "No Re-Size BAR / Resizable BAR Support option found in Setup IFR.",
            };

        bool apply = IsApply(parameters);
        var runtimeCmds = new List<string>();
        int unlocked = 0, modified = 0;

        foreach (var q in matches)
        {
            if (RecipeSetupHelpers.UnlockQuestion(setup, q)) unlocked++;
            if (!TryResolveEnable(q, out long target, out _)) continue;
            RecipeSetupHelpers.AppendRuntimeCommand(setup, q, target, runtimeCmds);
            if (apply)
            {
                bool o1 = setup.SetOptimalDefault(q, target, out _);
                bool o2 = setup.SetFailsafeDefault(q, target, out _);
                if (o1 || o2) modified++;
            }
        }

        if (unlocked == 0 && modified == 0 && runtimeCmds.Count == 0)
            return new ModRecipeResult { Success = false, Error = "Re-Size BAR option was already visible and at the target value (nothing changed)." };

        var plan = setup.BuildPatchPlan();
        var res = new ModRecipeResult
        {
            Success = !plan.IsEmpty || runtimeCmds.Count > 0,
            Error = plan.IsEmpty && runtimeCmds.Count == 0
                ? "No editable Setup target changed and no runtime command was produced."
                : null,
            Summary = $"{(apply ? "Unlocked and enabled" : "Unlocked")} {matches.Count} Re-Size/Resizable BAR option(s) ({unlocked} visibility change(s), {modified} default change(s); Mode={(apply ? "Apply" : "UnlockOnly")}).",
            Plan = plan,
        };
        res.RuntimeCommands.AddRange(runtimeCmds);
        return res;
    }

    private static string DescribeShapes(IEnumerable<SetupQuestion> qs) =>
        string.Join(", ", qs.Select(q => $"{q.Name.Trim()} [QID 0x{q.QuestionId:X4}, {q.VarRef?.VarStoreName ?? "?"}+0x{(q.VarRef?.ByteOffset ?? 0):X}]").Distinct());

    private static bool IsApply(IReadOnlyDictionary<string, string>? parameters) =>
        !RecipeSetupHelpers.GetParam(parameters, "Mode", "Apply").Equals("UnlockOnly", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Enable value: by label when the ROM has a real "Enabled"/"Enable" option, else by value — the
    /// non-zero option of a 0/1 OneOf (X299 "CD/DVD Drive=0 / PCMCIA Device=1", W790 "…AssetTag=0/1").
    /// </summary>
    private static bool TryResolveEnable(SetupQuestion q, out long value, out bool byValue)
    {
        value = 0;
        byValue = false;
        foreach (var o in q.Options)
        {
            string t = o.Text.Trim();
            if (t.Equals("Enabled", StringComparison.OrdinalIgnoreCase) || t.Equals("Enable", StringComparison.OrdinalIgnoreCase))
            {
                value = o.Value;
                return true;
            }
        }
        if (q.Options.Any(o => o.Value == 0) && q.Options.Any(o => o.Value == 1))
        {
            value = 1;
            byValue = true;
            return true;
        }
        return false;
    }
}
