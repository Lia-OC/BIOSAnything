using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Hii;

public enum VisibilityReasonKind
{
    /// <summary>Setup data access flags (control+0x1C bit 0 clear) hide the item.</summary>
    AccessLevel,
    /// <summary>SuppressIf (0x0A) evaluated true: hidden while the condition holds (re-evaluated on value changes).</summary>
    SuppressIf,
    /// <summary>GrayOutIf (0x19) evaluated true: greyed out while the condition holds.</summary>
    GrayOutIf,
    /// <summary>DisableIf (0x1E) evaluated true at setup start: switched off for the whole session.</summary>
    DisableIfAtBoot,
    /// <summary>A menu link inherits the target form's suppression (FE-6).</summary>
    LinkInheritsForm,
    /// <summary>The page belongs to another processor family / inactive variant.</summary>
    OtherVariant,
}

/// <summary>One concrete reason an item is hidden, greyed or switched off.</summary>
public sealed class VisibilityReason
{
    public VisibilityReasonKind Kind { get; init; }
    public CondTri Value { get; init; } = CondTri.Unknown;
    public string Condition { get; init; } = "";
    public string Text { get; init; } = "";
    public bool AtBoot { get; init; }
    public bool Inherited { get; init; }
    public string? TargetFormTitle { get; init; }
    public BSupp? Scope { get; init; }
}

/// <summary>Evaluation of one conditional scope of a question or form.</summary>
public sealed class ScopeEvaluation
{
    public SetupVisibility Effect { get; init; }
    public CondTri Result { get; init; }
    public string Expression { get; init; } = "";
    public bool AtBoot { get; init; }
    public bool Inherited { get; init; }
    public bool Active => Result == CondTri.True;
    public BSupp? Scope { get; init; }
}

/// <summary>
/// Evaluated visibility verdict of a question (or form) for the current value snapshot. Separates the
/// three IFR mechanisms the way aptio-sim's <c>Session.judge()</c> does:
///  - SuppressIf: hidden while the condition holds (re-evaluated as values change);
///  - GrayOutIf: greyed out now (own scope OR the form's scope);
///  - DisableIf: switched off when setup started — evaluated against the boot snapshot and not
///    re-evaluated on value changes (<see cref="DisabledAtBoot"/> / <see cref="VisibilityReasonKind.DisableIfAtBoot"/>);
///  - a submenu link inherits the target form's suppression ("The menu behind it: …").
/// </summary>
public sealed class CondVisibilityVerdict
{
    public bool AccessHidden { get; set; }
    public bool SuppressedNow { get; set; }
    public bool GrayedNow { get; set; }
    public bool DisabledAtBoot { get; set; }
    public bool LinkHiddenByTarget { get; set; }
    public bool Uncertain { get; set; }
    public CondTri GrayOut { get; set; } = CondTri.False;
    public CondTri Disable { get; set; } = CondTri.False;

    public List<VisibilityReason> Reasons { get; } = new();
    public List<ScopeEvaluation> Scopes { get; } = new();

    public bool HiddenNow => AccessHidden || SuppressedNow || DisabledAtBoot || LinkHiddenByTarget;
    public bool VisibleNow => !HiddenNow;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (AccessHidden) parts.Add("access flags");
            if (SuppressedNow) parts.Add("suppressIf");
            if (DisabledAtBoot) parts.Add("disableIf at boot");
            if (LinkHiddenByTarget) parts.Add("menu behind it hidden");
            if (GrayedNow) parts.Add("grayOutIf");
            if (Uncertain) parts.Add("uncertain");
            string state = HiddenNow ? "hidden" : GrayedNow ? "grayed" : "visible";
            return parts.Count == 0 ? state : $"{state} ({string.Join("; ", parts)})";
        }
    }

    public string ReasonsText => string.Join("; ", Reasons.Select(r => r.Text));
}

/// <summary>
/// Evaluated visibility helpers built on <see cref="CondEval"/>: turn a question's SuppressIf / GrayOutIf /
/// DisableIf scopes (and a menu link's target form) into a verdict with evaluated reasons instead of the
/// old "a scope exists, so it is suppressed" rule.
/// </summary>
public static class CondVisibility
{
    /// <summary>Evaluated visibility of a question for the value snapshot in <paramref name="ctx"/>.</summary>
    /// <param name="q">The question.</param>
    /// <param name="blob">Setup IFR blob the scope ops point into (for rendering the condition).</param>
    /// <param name="idx">String/variable-name index for the renderer (optional).</param>
    /// <param name="resolve">String resolver for the renderer (optional).</param>
    /// <param name="ctx">Current value snapshot.</param>
    /// <param name="bootCtx">Setup-start snapshot for DisableIf; defaults to <paramref name="ctx"/>.</param>
    public static CondVisibilityVerdict Judge(BQ q, byte[] blob, SuppWhyIndex? idx, Func<ushort, string>? resolve,
        CondEvalContext ctx, CondEvalContext? bootCtx = null)
    {
        ArgumentNullException.ThrowIfNull(q);
        ArgumentNullException.ThrowIfNull(ctx);
        var v = new CondVisibilityVerdict();
        var boot = bootCtx ?? ctx;
        blob ??= Array.Empty<byte>();

        // Setup data access flags: bit 0 clear means "may not be shown" (only trusted when a SetupData
        // record was matched; stock images set the bit on every row and hide through conditions).
        if (q.FpMatch >= 0 && (q.Access & 0x01) == 0)
        {
            v.AccessHidden = true;
            v.Reasons.Add(new VisibilityReason
            {
                Kind = VisibilityReasonKind.AccessLevel,
                Value = CondTri.True,
                Text = $"The firmware's setup data gives this item access level 0x{q.Access & 0xFF:X2}, which hides it.",
            });
        }

        var prevCur = ctx.SelfQuestion;
        var prevBoot = boot.SelfQuestion;
        try
        {
            foreach (var s in q.Supps)
                AddScope(v, s, q, blob, idx, resolve, ctx, boot, inheritedFrom: null);
        }
        finally
        {
            ctx.SelfQuestion = prevCur;
            boot.SelfQuestion = prevBoot;
        }

        // FE-6: a menu link inherits the target form's suppression.
        if (q.Kind == BKind.Ref && q.Fid is int tf && tf > 0 && tf <= ushort.MaxValue)
        {
            var target = ctx.ResolveForm((ushort)tf, q);
            if (target != null && target.Supps.Count > 0)
                AddTargetFormReasons(v, target, blob, idx, resolve, ctx);
        }

        return v;
    }

    /// <summary>Evaluated visibility of a form from its own SuppressIf / GrayOutIf / DisableIf scopes.</summary>
    public static CondVisibilityVerdict JudgeForm(BForm form, byte[] blob, SuppWhyIndex? idx,
        Func<ushort, string>? resolve, CondEvalContext ctx, CondEvalContext? bootCtx = null)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(ctx);
        var v = new CondVisibilityVerdict();
        var boot = bootCtx ?? ctx;
        blob ??= Array.Empty<byte>();
        var prevCur = ctx.SelfQuestion;
        var prevBoot = boot.SelfQuestion;
        try
        {
            ctx.SelfQuestion = null;
            boot.SelfQuestion = null;
            foreach (var s in form.Supps)
                AddScope(v, s, null, blob, idx, resolve, ctx, boot, inheritedFrom: null);
        }
        finally
        {
            ctx.SelfQuestion = prevCur;
            boot.SelfQuestion = prevBoot;
        }
        return v;
    }

    /// <summary>Evaluates one scope against the right snapshot (DisableIf uses the boot snapshot).</summary>
    public static CondTri EvaluateScope(BSupp s, ICondContext ctx)
    {
        if (s?.Ops == null || s.OpIdx < 0 || s.OpIdx >= s.Ops.Count) return CondTri.Unknown;
        return CondEval.EvaluateScope(s.Ops, s.OpIdx, ctx);
    }

    private static void AddTargetFormReasons(CondVisibilityVerdict v, BForm target, byte[] blob,
        SuppWhyIndex? idx, Func<ushort, string>? resolve, CondEvalContext ctx)
    {
        var prev = ctx.SelfQuestion;
        ctx.SelfQuestion = null;
        try
        {
            foreach (var ts in target.Supps)
            {
                var tri = EvaluateScope(ts, ctx);
                string expr = ExprText(ts, blob, idx, resolve);
                v.Scopes.Add(new ScopeEvaluation
                {
                    Effect = ts.Effect, Result = tri, Expression = expr, Inherited = true, Scope = ts,
                });
                if (tri == CondTri.Unknown) { v.Uncertain = true; continue; }
                if (tri != CondTri.True) continue;
                string prefix = ts.Effect switch
                {
                    SetupVisibility.GrayedOut => "Greyed out while: ",
                    SetupVisibility.Disabled => "Switched off when setup started: ",
                    _ => "Hidden while: ",
                };
                v.Reasons.Add(new VisibilityReason
                {
                    Kind = VisibilityReasonKind.LinkInheritsForm,
                    Value = CondTri.True,
                    Condition = expr,
                    Text = $"The menu behind it: {prefix}{expr}",
                    Inherited = true,
                    AtBoot = ts.Effect == SetupVisibility.Disabled,
                    TargetFormTitle = target.Name,
                    Scope = ts,
                });
                if (ts.Effect == SetupVisibility.GrayedOut)
                {
                    v.GrayedNow = true;
                    v.GrayOut = CondTri.True;
                }
                else
                {
                    v.LinkHiddenByTarget = true;
                }
            }
        }
        finally
        {
            ctx.SelfQuestion = prev;
        }
    }

    private static void AddScope(CondVisibilityVerdict v, BSupp s, BQ? self, byte[] blob, SuppWhyIndex? idx,
        Func<ushort, string>? resolve, CondEvalContext ctx, CondEvalContext boot, string? inheritedFrom)
    {
        string expr = ExprText(s, blob, idx, resolve);
        bool atBoot = s.Effect == SetupVisibility.Disabled;
        var use = atBoot ? boot : ctx;

        var prev = use.SelfQuestion;
        use.SelfQuestion = self;
        CondTri tri;
        try { tri = EvaluateScope(s, use); }
        finally { use.SelfQuestion = prev; }

        v.Scopes.Add(new ScopeEvaluation
        {
            Effect = s.Effect, Result = tri, Expression = expr, AtBoot = atBoot, Scope = s,
        });
        if (tri == CondTri.Unknown)
        {
            v.Uncertain = true;
            if (s.Effect == SetupVisibility.Disabled) v.Disable = CondTri.Unknown;
            else if (s.Effect == SetupVisibility.GrayedOut && v.GrayOut != CondTri.True) v.GrayOut = CondTri.Unknown;
            return;
        }

        switch (s.Effect)
        {
            case SetupVisibility.GrayedOut:
                if (tri == CondTri.True)
                {
                    v.GrayedNow = true;
                    v.GrayOut = CondTri.True;
                    v.Reasons.Add(new VisibilityReason
                    {
                        Kind = VisibilityReasonKind.GrayOutIf,
                        Value = CondTri.True, Condition = expr,
                        Text = $"Greyed out while: {expr}", Scope = s,
                    });
                }
                break;

            case SetupVisibility.Disabled:
                if (tri == CondTri.True)
                {
                    v.DisabledAtBoot = true;
                    v.Disable = CondTri.True;
                    v.Reasons.Add(new VisibilityReason
                    {
                        Kind = VisibilityReasonKind.DisableIfAtBoot,
                        Value = CondTri.True, Condition = expr,
                        Text = $"Switched off when setup started: {expr}", AtBoot = true, Scope = s,
                    });
                }
                break;

            default:
                if (tri == CondTri.True)
                {
                    v.SuppressedNow = true;
                    v.Reasons.Add(new VisibilityReason
                    {
                        Kind = VisibilityReasonKind.SuppressIf,
                        Value = CondTri.True, Condition = expr,
                        Text = $"Hidden while: {expr}", Scope = s,
                    });
                }
                break;
        }
    }

    /// <summary>Renders a scope's condition exactly as "setup why" does (never throws, may be "(unparsed: …)").</summary>
    public static string ExprText(BSupp s, byte[] blob, SuppWhyIndex? idx, Func<ushort, string>? resolve)
    {
        if (s?.Ops == null || s.OpIdx < 0 || s.OpIdx >= s.Ops.Count) return "";
        if (blob != null && blob.Length > 0 && idx != null && resolve != null)
        {
            try
            {
                var why = SuppWhy.Describe(blob, s.Ops, s.OpIdx, idx, resolve, s.PkgOff);
                return SuppWhy.Text(why);
            }
            catch
            {
                // fall through to the opcode-only description
            }
        }
        var cond = s.OpIdx + 1 < s.Ops.Count ? s.Ops[s.OpIdx + 1] : null;
        return cond == null ? "" : $"condition 0x{cond.Code:X2}";
    }
}
