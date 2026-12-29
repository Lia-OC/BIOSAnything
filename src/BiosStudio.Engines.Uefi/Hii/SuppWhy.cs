namespace BiosStudio.Engines.Uefi.Hii;

public sealed class SWOptionRec
{
    public ushort StrId { get; init; }
    public long? Value { get; init; }
    public int OpOff { get; init; }
}

public sealed class SWQRec
{
    public ushort Qid { get; init; }
    public ushort Psid { get; init; }
    public ushort VsId { get; init; }
    public ushort VarOff { get; init; }
    public ushort FormTitleId { get; init; }
    public byte KindCode { get; init; }
    public int PkgOff { get; init; }
    public int OpOff { get; init; }
    public string KindName { get; init; } = "";
    public List<SWOptionRec> Options { get; } = new();
}

public sealed class SuppWhyIndex
{
    public Dictionary<ushort, List<SWQRec>> Qids { get; } = new();
    public Dictionary<ushort, string> VsNames { get; } = new();

    private static string KindOf(byte code) => code switch
    {
        0x05 => "OneOf", 0x06 => "CheckBox", 0x07 => "Numeric", 0x08 => "Password",
        0x0F => "Ref", 0x1A => "Date", 0x1B => "Time", 0x1C => "String", 0x23 => "OrderedList",
        _ => "?",
    };

    private static long? TvLong(object? v) => v switch
    {
        byte b => b, ushort u => u, uint u => u, ulong u => (long)Math.Min(u, long.MaxValue),
        bool bb => bb ? 1 : 0, _ => null,
    };

    public static SuppWhyIndex Build(IReadOnlyList<FormPackageRec> frms)
    {
        var idx = new SuppWhyIndex();
        foreach (var rec in frms)
        {
            SWQRec? curOne = null;
            ushort curFormTitle = 0;
            foreach (var op in rec.Ops)
            {
                var f = op.F;
                switch (op.Code)
                {
                    case 0x01:
                        curFormTitle = f?.TitleStringId ?? 0;
                        break;
                    case 0x05: case 0x06: case 0x07: case 0x08: case 0x0F:
                    case 0x1A: case 0x1B: case 0x1C: case 0x23:
                        if (f?.Qid is ushort qid)
                        {
                            var q = new SWQRec
                            {
                                Qid = qid, Psid = f.Psid ?? 0, VsId = f.Vsid ?? 0, VarOff = f.Vsin ?? 0,
                                KindCode = op.Code, KindName = KindOf(op.Code),
                                PkgOff = rec.Offset, OpOff = op.Offset, FormTitleId = curFormTitle,
                            };
                            if (!idx.Qids.TryGetValue(qid, out var l)) idx.Qids[qid] = l = new List<SWQRec>();
                            l.Add(q);
                            curOne = op.Code == 0x05 ? q : curOne;
                        }
                        break;
                    case 0x09:
                        if (curOne != null && f?.OptionStringId is ushort os)
                            curOne.Options.Add(new SWOptionRec { StrId = os, Value = TvLong(f.TvValue), OpOff = op.Offset });
                        break;
                    case 0x24: case 0x26:
                        if (f?.VsId is ushort vs && !string.IsNullOrEmpty(f.VsName)) idx.VsNames[vs] = f.VsName!;
                        break;
                }
            }
        }
        return idx;
    }

    public SWQRec? Find(ushort qid, int preferPkgOff)
    {
        if (!Qids.TryGetValue(qid, out var l)) return null;
        if (preferPkgOff >= 0)
            foreach (var q in l) if (q.PkgOff == preferPkgOff) return q;
        return l[0];
    }
}

/// <summary>
/// Postfix expression evaluator rendering human-readable explanations for SuppressIf (0x0A),
/// GrayOutIf (0x19), DisableIf (0x1E), NoSubmitIf (0x10), InconsistentIf (0x11), and WarningIf (0x63).
/// </summary>
public static class SuppWhy
{
    public sealed class Result
    {
        public bool Ok { get; set; }
        public string Text { get; set; } = "";
        public string FailReason { get; set; } = "";
        public byte HeadCode { get; set; }
        public byte ScopeCode { get; set; }
        public bool ScopedHead { get; set; }
        public int CondLen { get; set; }
        public int EndIdx { get; set; } = -1;
        /// <summary>Tri-state result of evaluating the condition against <see cref="ICondContext"/>.</summary>
        public CondTri Evaluated { get; set; } = CondTri.Unknown;
        /// <summary>Human phrase for <see cref="Evaluated"/> ("now true — the condition holds", ...).</summary>
        public string EvaluatedText { get; set; } = "";
        /// <summary>Set when the condition is a single always-true idiom (0x46, EqIdId-self, non-zero constant).</summary>
        public AlwaysTrueIdiom? AlwaysTrue { get; set; }
        /// <summary>True for DisableIf (0x1E): decided once, when setup starts.</summary>
        public bool DecidedAtBoot => ScopeCode == 0x1E;
        public string TimingNote => ScopeCode switch
        {
            0x0A => "Suppressed while the condition holds (re-evaluated as values change)",
            0x19 => "Greyed out while the condition holds (re-evaluated as values change)",
            0x1E => "Switched off when setup started (decided once, not re-evaluated on value changes)",
            0x10 => "Refused on save while the condition holds (NoSubmitIf)",
            0x11 => "Validator: value is inconsistent while the condition holds (InconsistentIf)",
            0x63 => "Warning while the condition holds (WarningIf)",
            _ => "",
        };
        public List<byte> UnknownOps { get; } = new();
        public List<(ushort Qid, string Desc)> Refs { get; } = new();
        public List<RefInfo> RefInfos { get; } = new();
        internal HashSet<ushort> RefSeen { get; } = new();

        public sealed class RefInfo
        {
            public ushort Qid { get; init; }
            public SWQRec? Rec { get; init; }
            public string Name { get; init; } = "";
            public string Desc { get; init; } = "";
        }
    }

    private sealed class SWNode
    {
        public IfrOp Op = null!;
        public string Name = "";
        public List<SWNode> Ch { get; } = new();
        public string Leaf = "";
        public string LeafPred = "";
    }

    private static (int, int) Arity(byte c) => c switch
    {
        0x12 or 0x13 or 0x14 or 0x28 or 0x2B or 0x2D or 0x3F or 0x40 or 0x41 or 0x51 => (0, 1),
        0x42 or 0x43 or 0x44 or 0x45 or 0x46 or 0x47 or 0x52 or 0x53 or 0x54 or 0x55 => (0, 1),
        0x4E or 0x4F or 0x58 or 0x60 => (0, 1),
        0x17 or 0x37 or 0x20 or 0x21 or 0x48 or 0x49 or 0x4A or 0x56 => (1, 1),
        0x15 or 0x16 or 0x2A or 0x64 or 0x2F or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 => (2, 1),
        0x35 or 0x36 or 0x38 or 0x39 or 0x3A or 0x3B or 0x3C or 0x3D or 0x3E => (2, 1),
        0x4C or 0x4D or 0x59 or 0x5E => (2, 1),
        0x4B or 0x50 => (3, 1),
        0x57 => (1, 2),
        0x2C or 0x2E => (1, 0),
        _ => (-1, -1),
    };

    private static bool IsEnd(IfrOp op) => op.Code == 0x29 && op.Length == 2 && !op.ScopeStart;
    public static bool IsConditionalScopeCode(byte c) => c is 0x0A or 0x10 or 0x11 or 0x19 or 0x1E or 0x63;

    public static Result Describe(byte[] blob, List<IfrOp> ops, int i, SuppWhyIndex idx,
        Func<ushort, string> resolve, int preferPkgOff = -1)
    {
        var r = new Result();
        try { return DescribeCore(ops, i, idx, resolve, preferPkgOff, r); }
        catch (Exception ex) { r.Ok = false; r.FailReason = "exception: " + ex.Message; return r; }
    }

    private static Result DescribeCore(List<IfrOp> ops, int i, SuppWhyIndex idx,
        Func<ushort, string> resolve, int preferPkgOff, Result r)
    {
        if (i < 0 || i >= ops.Count) { r.FailReason = "op index out of range"; return r; }
        if (!IsConditionalScopeCode(ops[i].Code)) { r.FailReason = $"op 0x{ops[i].Code:X2} is not a conditional scope op"; return r; }
        if (i + 1 >= ops.Count) { r.FailReason = "no condition op after head"; return r; }
        r.ScopeCode = ops[i].Code;
        r.HeadCode = ops[i + 1].Code;

        int endIdx;
        if (ops[i + 1].ScopeStart)
        {
            r.ScopedHead = true;
            int bal = 1, j = i + 2;
            endIdx = -1;
            while (j < ops.Count)
            {
                if (ops[j].ScopeStart) bal++;
                if (IsEnd(ops[j])) { bal--; if (bal == 0) { endIdx = j; break; } }
                j++;
            }
            if (endIdx < 0) { r.FailReason = "unbalanced scoped condition"; return r; }
        }
        else { r.ScopedHead = false; endIdx = i + 1; }

        r.EndIdx = endIdx;
        int condEnd = r.ScopedHead ? endIdx : endIdx + 1;
        // Some compilers leave the scope bit off a multi-op expression; the token stream still belongs to
        // the condition (aptio-sim's readExpr). Widen the range when that yields more expression opcodes.
        if (CondEval.TryGetConditionRange(ops, i, out int rangeStart, out int rangeEnd) && rangeStart == i + 1 && rangeEnd > condEnd)
            condEnd = rangeEnd;
        r.CondLen = condEnd - (i + 1);

        var stack = new List<SWNode>();
        for (int j = i + 1; j < condEnd; j++)
        {
            var op = ops[j];
            var (pop, push) = Arity(op.Code);
            if (pop < 0)
            {
                r.UnknownOps.Add(op.Code);
                r.FailReason = $"unknown op {IfrOpcodes.Name(op.Code)} (0x{op.Code:X2})";
                return r;
            }
            if (stack.Count < pop) { r.FailReason = $"stack underflow at {IfrOpcodes.Name(op.Code)}"; return r; }
            var node = new SWNode { Op = op, Name = IfrOpcodes.Name(op.Code) };
            for (int k = 0; k < pop; k++) node.Ch.Add(stack[stack.Count - 1 - k]);
            node.Ch.Reverse();
            if (op.Code == 0x57 && node.Ch.Count == 1) node.Ch.Add(node.Ch[0]);
            BuildLeaf(node, idx, resolve, preferPkgOff, r);
            if (pop > 0) stack.RemoveRange(stack.Count - pop, pop);
            for (int k = 0; k < push; k++) stack.Add(node);
        }
        if (stack.Count != 1) { r.FailReason = $"stack depth {stack.Count} != 1"; return r; }

        r.Ok = true;
        r.Text = Render(stack[0], 2);
        return r;
    }

    private static void BuildLeaf(SWNode n, SuppWhyIndex idx, Func<ushort, string> resolve, int preferPkgOff, Result r)
    {
        var f = n.Op.F;
        void NoteRef(ushort qid, SWQRec? q, string nm)
        {
            if (!r.RefSeen.Add(qid)) return;
            if (q == null)
            {
                r.Refs.Add((qid, "not found in any form package"));
                r.RefInfos.Add(new Result.RefInfo { Qid = qid, Rec = null, Name = nm, Desc = "not found in any form package" });
                return;
            }
            string vs = idx.VsNames.TryGetValue(q.VsId, out var vn) ? $"'{vn}'" : $"0x{q.VsId:X4}";
            string ft = q.FormTitleId == 0 ? "" : resolve(q.FormTitleId);
            if (ft.StartsWith("(str ")) ft = "";
            string desc = $"{q.KindName}{(nm.Length > 0 ? " '" + nm + "'" : "")}, VS {vs}+0x{q.VarOff:X4}, @0x{q.OpOff:X8}" +
                (ft.Length > 0 ? $" on form '{ft}'" : "");
            r.Refs.Add((qid, desc));
            r.RefInfos.Add(new Result.RefInfo { Qid = qid, Rec = q, Name = nm, Desc = desc });
        }

        string QName(ushort qid)
        {
            var q = idx.Find(qid, preferPkgOff);
            if (q == null) { NoteRef(qid, null, ""); return $"'Q 0x{qid:X4}'"; }
            string nm = q.Psid == 0 ? "" : resolve(q.Psid);
            if (!string.IsNullOrEmpty(nm) && !nm.StartsWith("(str ")) { NoteRef(qid, q, nm); return $"'{nm}'"; }
            NoteRef(qid, q, "");
            string vs = idx.VsNames.TryGetValue(q.VsId, out var vn) ? vn : $"0x{q.VsId:X4}";
            return $"'Q 0x{qid:X4}' ({q.KindName}, {vs}+0x{q.VarOff:X4})";
        }

        string? OptText(ushort qid, long? val)
        {
            var q = idx.Find(qid, preferPkgOff);
            if (q == null || val is null) return null;
            foreach (var o in q.Options) if (o.Value == val) return resolve(o.StrId);
            return null;
        }

        switch (n.Op.Code)
        {
            case 0x12:
            {
                ushort qid = f?.EqQuestionId ?? 0;
                long v = f?.EqValue ?? 0;
                var q = idx.Find(qid, preferPkgOff);
                string name = QName(qid);
                string opt = q?.KindCode == 0x05 ? (OptText(qid, v) ?? "") : "";
                string val = opt.Length > 0 && !opt.StartsWith("(str ") ? $"'{opt}'" : v.ToString();
                n.Leaf = $"{name} == {val}";
                n.LeafPred = q?.KindCode == 0x06
                    ? (v != 0 ? $"{name} is checked" : $"{name} is unchecked")
                    : (opt.Length > 0 && !opt.StartsWith("(str ") ? $"{name} is {val}" : $"{name} = {val}");
                break;
            }
            case 0x13:
                n.Leaf = n.LeafPred = $"{QName(f?.EqQuestionId ?? 0)} == {QName(f?.EqOtherId ?? 0)}";
                break;
            case 0x14:
            {
                ushort qid = f?.EqQuestionId ?? 0;
                var vals = f?.EqValues ?? new List<ushort>();
                string name = QName(qid);
                var q = idx.Find(qid, preferPkgOff);
                var texts = new List<string>();
                bool allOpt = q?.KindCode == 0x05 && vals.Count > 0;
                foreach (var v in vals)
                {
                    string? t = allOpt ? OptText(qid, v) : null;
                    texts.Add(t is { Length: > 0 } && !t.StartsWith("(str ") ? $"'{t}'" : v.ToString());
                }
                n.Leaf = n.LeafPred = $"{name} is one of [{string.Join(", ", texts)}]";
                break;
            }
            case 0x40: case 0x41: case 0x51:
                n.Leaf = QName(f?.EqQuestionId ?? 0);
                n.LeafPred = $"{n.Leaf} != 0";
                break;
            case 0x2B: case 0x2C:
            {
                ushort vs = f?.VsId ?? 0, info = f?.VsInfo ?? 0;
                string vsName = idx.VsNames.TryGetValue(vs, out var vn) ? $"'{vn}'" : $"0x{vs:X4}";
                n.Leaf = $"VS {vsName}@0x{info:X4}";
                n.LeafPred = $"{n.Leaf} != 0";
                break;
            }
            case 0x42: n.Leaf = n.LeafPred = (f?.U8Val ?? 0).ToString(); break;
            case 0x43: n.Leaf = n.LeafPred = (f?.U16Val ?? 0).ToString(); break;
            case 0x44: n.Leaf = n.LeafPred = (f?.U32Val ?? 0).ToString(); break;
            case 0x45: n.Leaf = n.LeafPred = (f?.U64Val ?? 0).ToString(); break;
            case 0x28: n.Leaf = n.LeafPred = "UEFI version"; break;
            case 0x2D: n.Leaf = n.LeafPred = ReadStoreText("read", f, idx); break;
            case 0x2E: n.Leaf = n.LeafPred = ReadStoreText("write", f, idx); break;
            case 0x60: n.Leaf = n.LeafPred = $"security({(f?.PlainGuid != null ? f.PlainGuid.ToString() : "?")})"; break;
            case 0x46: n.Leaf = n.LeafPred = "true"; break;
            case 0x47: n.Leaf = n.LeafPred = "false"; break;
            case 0x52: n.Leaf = n.LeafPred = "0"; break;
            case 0x53: n.Leaf = n.LeafPred = "1"; break;
            case 0x54: n.Leaf = n.LeafPred = "-1 (ones)"; break;
            case 0x55: n.Leaf = n.LeafPred = "undefined"; break;
            case 0x58: n.Leaf = "current question's value"; n.LeafPred = "current question != 0"; break;
            case 0x4E: case 0x4F: n.Leaf = n.LeafPred = $"string 0x{f?.U16Val ?? 0:X4}"; break;
            default: n.Leaf = n.LeafPred = $"{n.Name}(...)"; break;
        }
    }

    private static string Render(SWNode n, int role)
    {
        if (n.Ch.Count == 0)
        {
            if (role == 2)
                switch (n.Op.Code)
                {
                    case 0x46: return "always";
                    case 0x13 when (n.Op.F?.EqQuestionId ?? -1) == (n.Op.F?.EqOtherId ?? -2): return "always";
                    case 0x53: case 0x54: return "always";
                    case 0x45 when n.Op.F?.U64Val is ulong u64: return u64 == 0 ? "never" : "always";
                    case 0x44 when n.Op.F?.U32Val is uint u32: return u32 == 0 ? "never" : "always";
                    case 0x43 when n.Op.F?.U16Val is ushort u16: return u16 == 0 ? "never" : "always";
                    case 0x42 when n.Op.F?.U8Val is byte u8: return u8 == 0 ? "never" : "always";
                    case 0x47: case 0x52: return "never";
                    case 0x12: case 0x13: case 0x14: case 0x40: case 0x41: case 0x2B: case 0x2D:
                        return "when " + n.LeafPred;
                }
            return role == 0 ? n.Leaf : n.LeafPred;
        }

        string P(SWNode c) => Render(c, 1);
        string V(SWNode c) => Render(c, 0);

        return n.Op.Code switch
        {
            0x17 => $"!({P(n.Ch[0])})",
            0x37 => $"~({V(n.Ch[0])})",
            0x15 => $"({P(n.Ch[0])} && {P(n.Ch[1])})",
            0x16 => $"({P(n.Ch[0])} || {P(n.Ch[1])})",
            0x2F => $"({V(n.Ch[0])} == {V(n.Ch[1])})",
            0x30 => $"({V(n.Ch[0])} != {V(n.Ch[1])})",
            0x31 => $"({V(n.Ch[0])} > {V(n.Ch[1])})",
            0x32 => $"({V(n.Ch[0])} >= {V(n.Ch[1])})",
            0x33 => $"({V(n.Ch[0])} < {V(n.Ch[1])})",
            0x34 => $"({V(n.Ch[0])} <= {V(n.Ch[1])})",
            0x35 => $"({V(n.Ch[0])} & {V(n.Ch[1])})",
            0x36 => $"({V(n.Ch[0])} | {V(n.Ch[1])})",
            0x38 => $"({V(n.Ch[0])} << {V(n.Ch[1])})",
            0x39 => $"({V(n.Ch[0])} >> {V(n.Ch[1])})",
            0x3A => $"({V(n.Ch[0])} + {V(n.Ch[1])})",
            0x3B => $"({V(n.Ch[0])} - {V(n.Ch[1])})",
            0x3C => $"({V(n.Ch[0])} * {V(n.Ch[1])})",
            0x3D => $"({V(n.Ch[0])} / {V(n.Ch[1])})",
            0x3E => $"({V(n.Ch[0])} % {V(n.Ch[1])})",
            0x50 => $"({P(n.Ch[0])}) ? ({P(n.Ch[1])}) : ({P(n.Ch[2])})",
            0x4B => $"Mid({V(n.Ch[0])}, {V(n.Ch[1])}, {V(n.Ch[2])})",
            0x57 => $"({V(n.Ch[0])})",
            _ => n.Ch.Count == 1 ? $"{n.Name.ToLowerInvariant()}({P(n.Ch[0])})"
               : n.Ch.Count == 3 ? $"({P(n.Ch[0])} {n.Name.ToLowerInvariant()} {P(n.Ch[1])} {P(n.Ch[2])})"
               : $"({P(n.Ch[0])} {n.Name.ToLowerInvariant()} {P(n.Ch[1])})",
        };
    }

    public static string Text(Result r) => r.Ok ? r.Text : $"(unparsed: {r.FailReason})";

    private static string ReadStoreText(string verb, HiiFields? f, SuppWhyIndex idx)
    {
        ushort vs = f?.VsId ?? 0, info = f?.VsInfo ?? 0;
        string vsName = idx.VsNames.TryGetValue(vs, out var vn) ? $"'{vn}'" : $"0x{vs:X4}";
        string t = f?.VsType is byte ty ? $", type {ty}" : "";
        return $"{verb}(VS {vsName}@0x{info:X4}{t})";
    }

    /// <summary>
    /// Describes a conditional scope and evaluates it against <paramref name="ctx"/> (tri-state: true,
    /// false or unknown). The text is still produced when the arity renderer gives up, so "setup why" can
    /// report an evaluated answer for conditions the pretty-printer does not understand.
    /// </summary>
    public static Result DescribeEvaluated(byte[] blob, List<IfrOp> ops, int i, SuppWhyIndex idx,
        Func<ushort, string> resolve, ICondContext ctx, int preferPkgOff = -1)
    {
        var r = Describe(blob, ops, i, idx, resolve, preferPkgOff);
        if (ops != null && i >= 0 && i < ops.Count && CondEval.TryGetConditionRange(ops, i, out int cs, out int ce))
        {
            r.Evaluated = CondEval.EvaluateCondition(ops, cs, ce, ctx);
            if (CondEval.IsSingleConditionOp(ops, i, out var cond) && cond != null &&
                AlwaysTrueScan.IsAlwaysTrueOp(blob, cond, out var idiom, out _, out _, out _))
                r.AlwaysTrue = idiom;
        }
        r.EvaluatedText = r.Evaluated switch
        {
            CondTri.True => "now true — the condition holds",
            CondTri.False => "now false — the condition does not hold",
            _ => "unknown — cannot be decided from this image",
        };
        return r;
    }

    /// <summary>One-line "evaluated why": rendered condition plus its tri-state and timing.</summary>
    public static string EvaluatedSummary(Result r)
    {
        string s = Text(r);
        if (r.EvaluatedText.Length > 0) s += $" [{r.EvaluatedText}]";
        if (r.AlwaysTrue is AlwaysTrueIdiom idiom) s += $" (always-true idiom: {idiom})";
        if (r.TimingNote.Length > 0) s += $" — {r.TimingNote}";
        return s;
    }
}
