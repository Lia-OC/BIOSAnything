using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// "True -> False" IFR operator flip, extended to the other always-true idioms:
///  - literal True (0x46 -> 0x47): one byte per scope, same size, no relocation, no splice;
///  - EqIdId-self (<c>13 06 q q q q</c>, a place compared with itself — ASUS's permanent hide) and a
///    non-zero numeric constant (notably Uint64 1, <c>45 0A 01 …</c> — AMD's always-hide) are unlocked with
///    the early-End (<c>29 02</c>) splice the unlock-hidden-menus recipe already uses. The same-size
///    constant rewrite (01 -> 00) is exposed by <see cref="AlwaysTrueScan.BuildFlippedBlob"/> for callers
///    that can apply raw IFR byte edits.
/// </summary>
public sealed class IfrTrueFlipRecipe : IModRecipe
{
    public string Id => "uefi.ifr-true-flip";
    public string Name => "IFR SuppressIf True->False flip (all hidden items)";
    public string Description =>
        "Rewrites the literal True opcode 0x46 to False 0x47 inside every literal-True conditional scope of the Setup IFR: "
        + "SuppressIf (0A 82 46 02), GrayOutIf (19 82 46 02), DisableIf (1E 82 46 02). Same-size 1-byte edit per scope "
        + "(no EndIf splice, no relocation) - the classic '46 -> 47' technique. Also unlocks the other always-true "
        + "idioms: SuppressIf EqIdId-self (13 06 q q q q, place compared with itself) and non-zero constants such as "
        + "Uint64 1 (45 0A 01 ...) through the early-End (29 02) splice.";
    public ModRecipeCategory Category => ModRecipeCategory.Unlock;
    public IReadOnlyList<FirmwareFamily> SupportedFamilies { get; } =
    [
        FirmwareFamily.UefiAmiAptio,
        FirmwareFamily.UefiGeneric,
    ];

    public sealed record FlipCounts(int Total, int SuppressIf, int GrayOutIf, int DisableIf,
        int LiteralTrue = 0, int EqIdIdSelf = 0, int ConstantTrue = 0);

    /// <summary>Counts verified always-true conditional scopes inside parsed HII Form packages.</summary>
    public static FlipCounts Scan(BrowserModel browser)
    {
        var c = AlwaysTrueScan.Count(AlwaysTrueScan.Find(browser));
        return new FlipCounts(c.Total, c.S, c.G, c.D, c.Literal, c.EqIdSelf, c.Const);
    }

    /// <summary>Counts always-true conditional scopes in a raw IFR stream (syntactic; for tests/diagnostics).</summary>
    public static FlipCounts Scan(byte[] blob)
    {
        int s = 0, g = 0, d = 0, lit = 0, eq = 0, cst = 0;
        if (blob == null) return new FlipCounts(0, 0, 0, 0);
        for (int i = 0; i + 3 < blob.Length; i++)
        {
            byte op = blob[i];
            if (op != 0x0A && op != 0x19 && op != 0x1E) continue;
            if (blob[i + 1] != 0x82) continue;

            bool isLit = blob[i + 2] == 0x46 && blob[i + 3] == 0x02;
            bool isEq = i + 7 < blob.Length && blob[i + 2] == 0x13 && blob[i + 3] == 0x06
                        && blob[i + 4] == blob[i + 6] && blob[i + 5] == blob[i + 7];
            bool isCst = false;
            if (i + 4 < blob.Length && blob[i + 2] is 0x42 or 0x43 or 0x44 or 0x45)
            {
                int dataLen = blob[i + 2] switch { 0x42 => 1, 0x43 => 2, 0x44 => 4, _ => 8 };
                int lenByte = blob[i + 3] & 0x7F;
                if (lenByte == dataLen + 2 && i + 4 + dataLen <= blob.Length)
                {
                    for (int k = 0; k < dataLen; k++)
                        if (blob[i + 4 + k] != 0) { isCst = true; break; }
                }
            }
            if (!isLit && !isEq && !isCst) continue;
            if (op == 0x0A) s++; else if (op == 0x19) g++; else d++;
            if (isLit) lit++; else if (isEq) eq++; else cst++;
        }
        return new FlipCounts(s + g + d, s, g, d, lit, eq, cst);
    }

    public ModRecipePreview Preview(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipePreview { IsApplicable = false, Summary = "No editable UEFI HII/IFR Setup model found." };

        var c = Scan(setup.Browser);
        if (c.Total == 0)
            return new ModRecipePreview
            {
                IsApplicable = false,
                Summary = "No always-true SuppressIf/GrayOutIf/DisableIf scope (0x46 True, EqIdId-self, non-zero constant) found in the Setup IFR.",
            };

        var preview = new ModRecipePreview
        {
            IsApplicable = true,
            RiskLevel = image.Security?.HasBrickRisk == true ? SecuritySeverity.CriticalBrickRisk : SecuritySeverity.Warning,
            Summary = $"Will disable {c.Total} always-true conditional scope(s): SuppressIf {c.SuppressIf}, GrayOutIf {c.GrayOutIf}, DisableIf {c.DisableIf} "
                      + $"(literal True {c.LiteralTrue} flipped 0x46->0x47 same-size; EqIdId-self {c.EqIdIdSelf} and non-zero constant {c.ConstantTrue} unlocked by early-End splice).",
        };
        if (c.LiteralTrue > 0)
            preview.PlannedSteps.Add($"Rewrite {c.LiteralTrue} IFR condition byte(s): .. 82 46 02 -> .. 82 47 02.");
        if (c.EqIdIdSelf > 0)
            preview.PlannedSteps.Add($"Splice an early End (29 02) at {c.EqIdIdSelf} EqIdId-self scope(s) (13 06 q q q q).");
        if (c.ConstantTrue > 0)
            preview.PlannedSteps.Add($"Splice an early End (29 02) at {c.ConstantTrue} non-zero-constant scope(s) (e.g. 45 0A 01 00 …).");
        if (image.Security?.HasBrickRisk == true)
            preview.Warnings.Add("Hardware boot verification (Boot Guard / PSB) detected; flashing modified SPI may brick unless verified.");
        return preview;
    }

    public ModRecipeResult BuildPlan(IFirmwareImage image)
    {
        if (image.Setup is not UefiSetupModel setup)
            return new ModRecipeResult { Success = false, Error = "No editable UEFI Setup model loaded." };

        // 0x46 True -> 0x47 False, same-size.
        int literal = setup.FlipIfrTrueOperators(out int s, out int g, out int d);

        // EqIdId-self and non-zero constants: unlock through the model's splice path (same effect as the
        // unlock-hidden-menus recipe, but only for scopes whose condition is unconditionally true).
        int extra = 0;
        foreach (var sc in AlwaysTrueScan.Find(setup.Browser))
        {
            if (sc.Idiom == AlwaysTrueIdiom.LiteralTrue || sc.Suppression == null) continue;
            var ss = setup.Suppressions.FirstOrDefault(x => ReferenceEquals(x.EngineTag, sc.Suppression));
            if (ss == null) continue;
            if (!setup.SetSuppressionActive(ss, false, out _)) continue;
            extra++;
            if (sc.HeadCode == 0x0A) s++; else if (sc.HeadCode == 0x19) g++; else d++;
        }

        int n = literal + extra;
        if (n == 0)
            return new ModRecipeResult { Success = false, Error = "No always-true conditional scope (0x46 True, EqIdId-self, non-zero constant) found in the Setup IFR." };

        var plan = setup.BuildPatchPlan();
        return new ModRecipeResult
        {
            Success = !plan.IsEmpty,
            Error = plan.IsEmpty ? "IFR True->False flip produced no patch operation." : null,
            Summary = $"Disabled {n} always-true conditional scope(s): {literal} literal 0x46 -> 0x47 flip(s), {extra} always-true idiom unlock(s) by splice "
                      + $"(SuppressIf {s}, GrayOutIf {g}, DisableIf {d}).",
            Plan = plan,
        };
    }
}
