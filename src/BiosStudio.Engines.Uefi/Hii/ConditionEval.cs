using System.Globalization;
using System.Numerics;
using System.Text;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>
/// Three-valued result of an IFR condition: <see cref="True"/> means the condition holds (the item is
/// hidden / greyed / disabled), <see cref="False"/> means it does not, <see cref="Unknown"/> means the
/// expression cannot be decided from this image (a referenced question is missing, a device path is used,
/// an opcode has no token, the stack is unbalanced, ...).
/// </summary>
public enum CondTri
{
    False = 0,
    True = 1,
    Unknown = 2,
}

/// <summary>
/// One operand of the IFR postfix evaluator. Mirrors aptio-sim <c>form-engine/src/expr.ts</c>:
/// integers are unsigned 64-bit (as in the UEFI spec), booleans and integers calculate as 64-bit numbers,
/// strings and byte arrays compare lexicographically. Two kinds of "no answer" are kept apart:
/// <see cref="ValueKind.Undefined"/> follows the specification (any operator with an undefined operand is
/// undefined) and <see cref="ValueKind.Unknown"/> follows three-valued logic (so <c>false AND unknown</c>
/// is still a certain false).
/// </summary>
public readonly struct CondValue
{
    public enum ValueKind : byte
    {
        Undefined = 0,
        Unknown = 1,
        Bool = 2,
        Uint = 3,
        String = 4,
        Bytes = 5,
    }

    public ValueKind Kind { get; }
    private readonly bool _b;
    private readonly ulong _u;
    private readonly string? _s;
    private readonly byte[]? _bytes;

    private CondValue(ValueKind kind, bool b, ulong u, string? s, byte[]? bytes)
    {
        Kind = kind;
        _b = b;
        _u = u;
        _s = s;
        _bytes = bytes;
    }

    public static CondValue Undefined => default;
    public static CondValue Unknown => new(ValueKind.Unknown, false, 0, null, null);
    public static CondValue FromBool(bool b) => new(ValueKind.Bool, b, 0, null, null);
    public static CondValue FromUint(ulong v) => new(ValueKind.Uint, false, v, null, null);
    public static CondValue FromString(string s) => new(ValueKind.String, false, 0, s, null);
    public static CondValue FromBytes(byte[] bytes) => new(ValueKind.Bytes, false, 0, null, bytes);

    public bool IsUndefined => Kind == ValueKind.Undefined;
    public bool IsUnknown => Kind == ValueKind.Unknown;
    public bool IsBool => Kind == ValueKind.Bool;
    public bool IsUint => Kind == ValueKind.Uint;
    public bool IsString => Kind == ValueKind.String;
    public bool IsBytes => Kind == ValueKind.Bytes;

    public bool Bool => _b;
    public ulong Uint => _u;
    public string? Str => _s;
    public byte[]? Bytes => _bytes;

    /// <summary>Boolean and integer operands compare and calculate as 64-bit numbers.</summary>
    public bool TryAsUint(out ulong value)
    {
        switch (Kind)
        {
            case ValueKind.Uint: value = _u; return true;
            case ValueKind.Bool: value = _b ? 1UL : 0UL; return true;
            default: value = 0; return false;
        }
    }

    public string Describe() => Kind switch
    {
        ValueKind.Bool => _b ? "true" : "false",
        ValueKind.Uint => _u.ToString(CultureInfo.InvariantCulture),
        ValueKind.String => $"\"{_s}\"",
        ValueKind.Bytes => "bytes[" + (_bytes?.Length ?? 0) + "]",
        ValueKind.Unknown => "unknown",
        _ => "undefined",
    };

    public override string ToString() => Describe();
}

/// <summary>
/// Everything an IFR expression can ask about. Mirrors <c>ExprContext</c> in aptio-sim's expr.ts.
/// <see cref="Question"/> returns <see cref="CondValue.Unknown"/> when the question does not exist in the
/// model and <see cref="CondValue.Undefined"/> when it carries no value.
/// </summary>
public interface ICondContext
{
    CondValue Question(ushort questionId, Guid? formSetGuid = null);
    /// <summary>Value of the question the expression belongs to.</summary>
    CondValue Self();
    /// <summary>Null when the string does not exist.</summary>
    string? String(ushort stringId);
    CondTri Security(Guid permissionGuid);
    CondValue Store(ushort varStoreId, ushort offset, byte valueType);
}

/// <summary>
/// Tri-state IFR condition evaluator: a literal port of aptio-sim's <c>packages/form-engine/src/expr.ts</c>
/// (which follows EDK II's SetupBrowserDxe/Expression.c). Never throws; any unknown opcode or unbalanced
/// stack yields <see cref="CondValue.Unknown"/>.
/// </summary>
public static class CondEval
{
    public const int MaxSteps = 10_000;
    public const int MaxStack = 256;
    public const int MaxText = 4096;

    private static readonly BigInteger Mask64 = (BigInteger.One << 64) - 1;

    // ---- opcode table ------------------------------------------------------------------------

    /// <summary>
    /// Expression opcodes (mirrors aptio-sim <c>isExpressionOpcode</c>): the tokens with a meaning in the
    /// evaluator plus the raw expression opcodes Map/ToString/Find/Token/Span/Match2 (0x22/0x49/0x4C/0x4D/
    /// 0x59/0x64) that are kept position-correct although they have no token of their own.
    /// </summary>
    public static bool IsExpressionOpcode(byte code) => code switch
    {
        0x12 or 0x13 or 0x14 => true,                       // EqIdVal / EqIdId / EqIdValList
        0x15 or 0x16 or 0x17 => true,                       // And / Or / Not
        0x20 or 0x21 or 0x22 => true,                       // ToLower / ToUpper / Map (raw)
        0x28 => true,                                       // Version
        0x2A or 0x2B or 0x2C => true,                       // Match / Get / Set
        0x2F or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 => true, // Equal .. LessEqual
        0x35 or 0x36 or 0x37 or 0x38 or 0x39 => true,       // BitwiseAnd / Or / Not, ShiftLeft / Right
        0x3A or 0x3B or 0x3C or 0x3D or 0x3E => true,       // Add / Substract / Multiply / Divide / Modulo
        0x3F or 0x40 or 0x41 => true,                       // RuleRef / QuestionRef1 / QuestionRef2
        0x42 or 0x43 or 0x44 or 0x45 => true,               // Uint8/16/32/64
        0x46 or 0x47 or 0x48 => true,                       // True / False / ToUint
        0x49 or 0x4A or 0x4B or 0x4C or 0x4D => true,       // ToString (raw) / ToBoolean / Mid / Find (raw) / Token (raw)
        0x4E or 0x4F or 0x50 or 0x51 => true,               // StringRef1 / StringRef2 / Conditional / QuestionRef3
        0x52 or 0x53 or 0x54 or 0x55 or 0x56 or 0x57 or 0x58 => true, // Zero/One/Ones/Undefined/Length/Dup/This
        0x59 or 0x5E or 0x60 or 0x64 => true,               // Span (raw) / Catenate / Security / Match2 (raw)
        _ => false,
    };

    /// <summary>
    /// Finds the expression that follows a conditional scope head (SuppressIf 0x0A / GrayOutIf 0x19 /
    /// DisableIf 0x1E, or the validator heads) at <paramref name="headIdx"/>. Mirrors aptio-sim's
    /// <c>readExpr</c>: one opcode without scope, or everything up to the End of a scoped opcode; several
    /// consecutive expression opcodes all belong to the expression because some compilers leave the scope
    /// out. Returns false when there is no expression at all.
    /// </summary>
    public static bool TryGetConditionRange(IReadOnlyList<IfrOp> ops, int headIdx, out int start, out int end)
    {
        start = headIdx + 1;
        end = start;
        if (ops == null || headIdx < 0 || headIdx >= ops.Count) return false;
        int i = headIdx + 1;
        while (i < ops.Count && IsExpressionOpcode(ops[i].Code))
        {
            int depth = 0;
            do
            {
                if (i >= ops.Count) break;
                var op = ops[i];
                if (op.Code == 0x29 && !op.ScopeStart)
                {
                    depth--;
                }
                else if (op.ScopeStart)
                {
                    depth++;
                }
                i++;
            } while (depth > 0 && i < ops.Count);
        }
        end = i;
        return end > start;
    }

    // ---- public evaluation API ---------------------------------------------------------------

    /// <summary>Runs a postfix expression (ops[start..end)) and returns its value. Never throws.</summary>
    public static CondValue Evaluate(IReadOnlyList<IfrOp> ops, int start, int end, ICondContext ctx)
    {
        if (ops == null || ctx == null) return CondValue.Unknown;
        if (start < 0) start = 0;
        if (end > ops.Count) end = ops.Count;
        int count = end - start;
        if (count <= 0 || count > MaxSteps) return CondValue.Unknown;

        try
        {
            var stack = new List<CondValue>(Math.Min(count, 16));
            for (int i = start; i < end; i++)
            {
                var op = ops[i];
                var f = op.F;
                CondValue v;
                switch (op.Code)
                {
                    case 0x46: v = CondValue.FromBool(true); break;
                    case 0x47: v = CondValue.FromBool(false); break;
                    case 0x52: v = CondValue.FromUint(0); break;
                    case 0x53: v = CondValue.FromUint(1); break;
                    case 0x54: v = CondValue.FromUint(ulong.MaxValue); break;
                    case 0x55: v = CondValue.Undefined; break;
                    // The value is the board's UEFI revision, which the token does not carry.
                    case 0x28: v = CondValue.Unknown; break;
                    case 0x57:
                        if (stack.Count < 1) return CondValue.Unknown;
                        v = stack[^1];
                        break;
                    case 0x58: v = ctx.Self(); break;

                    case 0x42: v = CondValue.FromUint(f?.U8Val ?? 0); break;
                    case 0x43: v = CondValue.FromUint(f?.U16Val ?? 0); break;
                    case 0x44: v = CondValue.FromUint(f?.U32Val ?? 0); break;
                    case 0x45: v = CondValue.FromUint(f?.U64Val ?? 0); break;

                    case 0x12:
                        if (f == null) return CondValue.Unknown;
                        v = EqualsAny(ctx.Question(f.EqQuestionId ?? 0), new[] { f.EqValue ?? 0 });
                        break;
                    case 0x14:
                        if (f == null) return CondValue.Unknown;
                        v = EqualsAny(ctx.Question(f.EqQuestionId ?? 0), f.EqValues ?? new List<ushort>());
                        break;
                    case 0x13:
                    {
                        if (f == null) return CondValue.Unknown;
                        var a = ctx.Question(f.EqQuestionId ?? 0);
                        var b = ctx.Question(f.EqOtherId ?? 0);
                        if (a.IsUnknown || b.IsUnknown) { v = CondValue.Unknown; break; }
                        int? c = Compare(a, b);
                        v = c == null ? CondValue.Undefined : CondValue.FromBool(c == 0);
                        break;
                    }
                    case 0x40:
                        if (f == null) return CondValue.Unknown;
                        v = ctx.Question(f.EqQuestionId ?? 0);
                        break;
                    case 0x41:
                    case 0x51:
                    {
                        if (stack.Count < 1) return CondValue.Unknown;
                        var id = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        // A device path selects a form set of a running driver, which a file cannot name.
                        if (id.IsUnknown || (op.Code == 0x51 && (f?.RefDpid ?? 0) != 0)) { v = CondValue.Unknown; break; }
                        if (!id.TryAsUint(out ulong n) || n > 0xFFFF) { v = CondValue.Undefined; break; }
                        v = ctx.Question((ushort)n, op.Code == 0x51 ? f?.RefFsg?.ToGuid() : null);
                        break;
                    }
                    case 0x4E:
                        if (f == null) return CondValue.Unknown;
                        v = StringOrUnknown(ctx.String(f.U16Val ?? 0));
                        break;
                    case 0x4F:
                    {
                        if (stack.Count < 1) return CondValue.Unknown;
                        var id = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        if (id.IsUnknown) { v = CondValue.Unknown; break; }
                        if (!id.TryAsUint(out ulong n) || n > 0xFFFF) { v = CondValue.Undefined; break; }
                        v = StringOrUnknown(ctx.String((ushort)n));
                        break;
                    }
                    case 0x18:
                    case 0x3F:
                        // Rules are not part of the form model.
                        v = CondValue.Unknown;
                        break;
                    case 0x60:
                    {
                        var s = ctx.Security(f?.PlainGuid?.ToGuid() ?? Guid.Empty);
                        v = s == CondTri.Unknown ? CondValue.Unknown : CondValue.FromBool(s == CondTri.True);
                        break;
                    }
                    case 0x2B:
                        if (f == null) return CondValue.Unknown;
                        v = ctx.Store(f.VsId ?? 0, f.VsInfo ?? 0, f.VsType ?? 0);
                        break;
                    case 0x2C:
                        // Looking at a page must not write settings, so the operand is only consumed.
                        if (stack.Count < 1) return CondValue.Unknown;
                        stack.RemoveAt(stack.Count - 1);
                        v = CondValue.Unknown;
                        break;

                    case 0x17:
                    case 0x37:
                    case 0x4A:
                    case 0x48:
                    case 0x21:
                    case 0x20:
                    case 0x56:
                    {
                        if (stack.Count < 1) return CondValue.Unknown;
                        var a = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        v = Unary(op.Code, a);
                        break;
                    }
                    case 0x15:
                    case 0x16:
                    {
                        if (stack.Count < 2) return CondValue.Unknown;
                        var b = stack[^1];
                        var a = stack[^2];
                        stack.RemoveRange(stack.Count - 2, 2);
                        v = Logic(op.Code == 0x16, a, b);
                        break;
                    }
                    case 0x2F: case 0x30: case 0x31: case 0x32: case 0x33: case 0x34:
                    case 0x3A: case 0x3B: case 0x3C: case 0x3D: case 0x3E:
                    case 0x38: case 0x39: case 0x35: case 0x36:
                    case 0x2A: case 0x5E:
                    {
                        if (stack.Count < 2) return CondValue.Unknown;
                        var b = stack[^1];
                        var a = stack[^2];
                        stack.RemoveRange(stack.Count - 2, 2);
                        v = Binary(op.Code, a, b);
                        break;
                    }
                    case 0x50:
                    {
                        if (stack.Count < 3) return CondValue.Unknown;
                        // EDK II takes the last pushed value for true. Real images agree: GB-Z890-TACHYON-F2
                        // grays "First Point Frequency" with (mask & 1) == 0, 0, 1, conditional, so a clear
                        // bit must give 1.
                        var ifTrue = stack[^1];
                        var ifFalse = stack[^2];
                        var cond = stack[^3];
                        stack.RemoveRange(stack.Count - 3, 3);
                        if (cond.IsUnknown) v = CondValue.Unknown;
                        else if (!cond.IsBool) v = CondValue.Undefined;
                        else v = cond.Bool ? ifTrue : ifFalse;
                        break;
                    }
                    case 0x4B:
                    {
                        if (stack.Count < 3) return CondValue.Unknown;
                        var length = stack[^1];
                        var bas = stack[^2];
                        var source = stack[^3];
                        stack.RemoveRange(stack.Count - 3, 3);
                        v = Mid(source, bas, length);
                        break;
                    }
                    // Its effect on the stack is not known, so nothing after it can be trusted.
                    default:
                        return CondValue.Unknown;
                }

                if (stack.Count >= MaxStack) return CondValue.Unknown;
                stack.Add(v);
            }
            return stack.Count == 1 ? stack[^1] : CondValue.Unknown;
        }
        catch
        {
            return CondValue.Unknown;
        }
    }

    /// <summary>What a condition means for the item it controls: only a true result acts.</summary>
    public static CondTri EvaluateCondition(IReadOnlyList<IfrOp> ops, int start, int end, ICondContext ctx)
        => Truthiness(Evaluate(ops, start, end, ctx));

    /// <summary>The tri-state of a value as a condition: boolean true or a non-zero integer acts.</summary>
    public static CondTri Truthiness(CondValue v)
    {
        if (v.IsUnknown) return CondTri.Unknown;
        if (v.IsBool) return v.Bool ? CondTri.True : CondTri.False;
        if (v.IsUint) return v.Uint != 0 ? CondTri.True : CondTri.False;
        if (v.IsUndefined) return CondTri.False;
        // A non-boolean non-integer (string, bytes) result is false.
        return CondTri.False;
    }

    /// <summary>Evaluates the condition of the conditional scope head at <paramref name="headIdx"/>.</summary>
    public static CondTri EvaluateScope(IReadOnlyList<IfrOp> ops, int headIdx, ICondContext ctx)
    {
        if (!TryGetConditionRange(ops, headIdx, out int s, out int e)) return CondTri.Unknown;
        return EvaluateCondition(ops, s, e, ctx);
    }

    /// <summary>True when the expression at the scope head is a single constant-true idiom.</summary>
    public static bool IsSingleConditionOp(IReadOnlyList<IfrOp> ops, int headIdx, out IfrOp? cond)
    {
        cond = null;
        if (!TryGetConditionRange(ops, headIdx, out int s, out int e)) return false;
        if (e - s != 1) return false;
        cond = ops[s];
        return true;
    }

    private static CondValue StringOrUnknown(string? s) => s == null ? CondValue.Unknown : CondValue.FromString(s);

    // ---- operators (ported from expr.ts) -----------------------------------------------------

    /// <summary>The *_VAL opcodes carry 16-bit constants; the question value is not cut to 16 bits.</summary>
    private static CondValue EqualsAny(CondValue value, IReadOnlyList<ushort> constants)
    {
        if (value.IsUnknown) return CondValue.Unknown;
        if (!value.TryAsUint(out ulong v)) return CondValue.Undefined;
        if (v > 0xFFFF_FFFFUL) return CondValue.FromBool(false);
        for (int i = 0; i < constants.Count; i++)
            if (constants[i] == v) return CondValue.FromBool(true);
        return CondValue.FromBool(false);
    }

    private static int CompareBytes(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int d = a[i] - b[i];
            if (d != 0) return d;
        }
        return a.Length - b.Length;
    }

    /// <summary>Negative, zero or positive; null when the types cannot be compared.</summary>
    private static int? Compare(CondValue a, CondValue b)
    {
        if (a.IsString && b.IsString)
        {
            int c = string.CompareOrdinal(a.Str, b.Str);
            return c < 0 ? -1 : c > 0 ? 1 : 0;
        }
        if (a.IsBytes && b.IsBytes) return CompareBytes(a.Bytes!, b.Bytes!);
        if (a.TryAsUint(out ulong x) && b.TryAsUint(out ulong y))
            return x < y ? -1 : x > y ? 1 : 0;
        return null;
    }

    public static ulong TextToUint(string text)
    {
        var t = (text ?? "").Trim();
        if (t.Length >= 2 && t[0] == '0' && (t[1] == 'x' || t[1] == 'X'))
        {
            var sb = new StringBuilder();
            for (int i = 2; i < t.Length && sb.Length < 64 && Uri.IsHexDigit(t[i]); i++) sb.Append(t[i]);
            if (sb.Length == 0) return 0;
            var bi = BigInteger.Parse("0" + sb, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return (ulong)(bi & Mask64);
        }
        var dec = new StringBuilder();
        for (int i = 0; i < t.Length && dec.Length < 64 && t[i] >= '0' && t[i] <= '9'; i++) dec.Append(t[i]);
        if (dec.Length == 0) return 0;
        var d = BigInteger.Parse(dec.ToString(), CultureInfo.InvariantCulture);
        return (ulong)(d & Mask64);
    }

    private static ulong BytesToUint(byte[] b)
    {
        ulong v = 0;
        for (int i = b.Length - 1; i >= 0; i--) v = (v << 8) | b[i];
        return v;
    }

    private static CondValue ToUint(CondValue v)
    {
        if (v.IsString) return CondValue.FromUint(TextToUint(v.Str ?? ""));
        if (v.IsBytes) return v.Bytes!.Length <= 8 ? CondValue.FromUint(BytesToUint(v.Bytes)) : CondValue.Undefined;
        return v.TryAsUint(out ulong u) ? CondValue.FromUint(u) : CondValue.Undefined;
    }

    private static CondValue ToBoolean(CondValue v)
    {
        if (v.IsBool) return v;
        if (v.IsUint) return CondValue.FromBool(v.Uint != 0);
        if (v.IsString)
        {
            var t = (v.Str ?? "").ToUpperInvariant();
            return t == "TRUE" ? CondValue.FromBool(true) : t == "FALSE" ? CondValue.FromBool(false) : CondValue.Undefined;
        }
        if (v.IsBytes)
        {
            foreach (var b in v.Bytes!) if (b != 0) return CondValue.FromBool(true);
            return CondValue.FromBool(false);
        }
        return CondValue.Undefined;
    }

    /// <summary>Case-insensitive <c>*</c>, <c>?</c> and <c>[a-z]</c> matching without recursion.</summary>
    public static bool WildcardMatch(string text, string pattern)
    {
        var t = (text ?? "").ToUpperInvariant();
        var p = (pattern ?? "").ToUpperInvariant();
        int ti = 0, pi = 0, starP = -1, starT = 0;
        while (ti < t.Length)
        {
            char pc = pi < p.Length ? p[pi] : '\0';
            if (pi < p.Length && pc == '*')
            {
                starP = pi++;
                starT = ti;
                continue;
            }
            if (pi < p.Length)
            {
                if (pc == '[')
                {
                    var set = MatchSet(p, pi, t[ti]);
                    if (set.Hit) { ti++; pi = set.Next; continue; }
                }
                else if (pc == '?' || pc == t[ti])
                {
                    ti++;
                    pi++;
                    continue;
                }
            }
            if (starP < 0) return false;
            pi = starP + 1;
            ti = ++starT;
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi >= p.Length;
    }

    private static (bool Hit, int Next) MatchSet(string pattern, int start, char ch)
    {
        int i = start + 1;
        bool hit = false;
        while (i < pattern.Length && pattern[i] != ']')
        {
            char from = pattern[i];
            if (i + 1 < pattern.Length && pattern[i + 1] == '-' && i + 2 < pattern.Length && pattern[i + 2] != ']')
            {
                if (ch >= from && ch <= pattern[i + 2]) hit = true;
                i += 3;
            }
            else
            {
                if (ch == from) hit = true;
                i++;
            }
        }
        return (hit, i + 1);
    }

    private static CondValue Unary(byte code, CondValue v)
    {
        if (v.IsUnknown) return CondValue.Unknown;
        if (v.IsUndefined) return CondValue.Undefined;
        switch (code)
        {
            case 0x17: return v.IsBool ? CondValue.FromBool(!v.Bool) : CondValue.Undefined;
            case 0x37:
                return v.TryAsUint(out ulong n) ? CondValue.FromUint(~n) : CondValue.Undefined;
            case 0x4A: return ToBoolean(v);
            case 0x48: return ToUint(v);
            case 0x21: return v.IsString ? CondValue.FromString((v.Str ?? "").ToUpperInvariant()) : CondValue.Undefined;
            case 0x20: return v.IsString ? CondValue.FromString((v.Str ?? "").ToLowerInvariant()) : CondValue.Undefined;
            case 0x56:
                if (v.IsString) return CondValue.FromUint((ulong)(v.Str?.Length ?? 0));
                if (v.IsBytes) return CondValue.FromUint((ulong)v.Bytes!.Length);
                return CondValue.Undefined;
            default: return CondValue.Undefined;
        }
    }

    private static CondValue Logic(bool isOr, CondValue a, CondValue b)
    {
        if ((!a.IsUnknown && !a.IsBool) || (!b.IsUnknown && !b.IsBool)) return CondValue.Undefined;
        bool decides = isOr;
        if ((a.IsBool && a.Bool == decides) || (b.IsBool && b.Bool == decides)) return CondValue.FromBool(decides);
        if (a.IsUnknown || b.IsUnknown) return CondValue.Unknown;
        return CondValue.FromBool(!decides);
    }

    private static CondValue Binary(byte code, CondValue a, CondValue b)
    {
        if (a.IsUnknown || b.IsUnknown) return CondValue.Unknown;
        if (a.IsUndefined || b.IsUndefined) return CondValue.Undefined;

        switch (code)
        {
            case 0x2A: // Match: the text is pushed last and the pattern first.
                if (!a.IsString || !b.IsString) return CondValue.Undefined;
                if ((a.Str?.Length ?? 0) > MaxText || (b.Str?.Length ?? 0) > MaxText) return CondValue.Unknown;
                return CondValue.FromBool(WildcardMatch(b.Str ?? "", a.Str ?? ""));
            case 0x5E: // Catenate
                if (a.IsString && b.IsString)
                {
                    string sa = a.Str ?? "", sb = b.Str ?? "";
                    return sa.Length + sb.Length > MaxText ? CondValue.Unknown : CondValue.FromString(sa + sb);
                }
                if (a.IsBytes && b.IsBytes)
                {
                    byte[] ba = a.Bytes!, bb = b.Bytes!;
                    if (ba.Length + bb.Length > MaxText) return CondValue.Unknown;
                    var joined = new byte[ba.Length + bb.Length];
                    Buffer.BlockCopy(ba, 0, joined, 0, ba.Length);
                    Buffer.BlockCopy(bb, 0, joined, ba.Length, bb.Length);
                    return CondValue.FromBytes(joined);
                }
                return CondValue.Undefined;
            case 0x2F: case 0x30: case 0x31: case 0x32: case 0x33: case 0x34:
            {
                int? c = Compare(a, b);
                if (c == null) return CondValue.Undefined;
                return code switch
                {
                    0x2F => CondValue.FromBool(c == 0),
                    0x30 => CondValue.FromBool(c != 0),
                    0x31 => CondValue.FromBool(c > 0),
                    0x32 => CondValue.FromBool(c >= 0),
                    0x33 => CondValue.FromBool(c < 0),
                    _ => CondValue.FromBool(c <= 0),
                };
            }
        }

        if (!a.TryAsUint(out ulong x) || !b.TryAsUint(out ulong y)) return CondValue.Undefined;
        unchecked
        {
            switch (code)
            {
                case 0x3A: return CondValue.FromUint(x + y);
                case 0x3B: return CondValue.FromUint(x - y);
                case 0x3C: return CondValue.FromUint(x * y);
                case 0x3D: return y == 0 ? CondValue.Undefined : CondValue.FromUint(x / y);
                case 0x3E: return y == 0 ? CondValue.Undefined : CondValue.FromUint(x % y);
                case 0x38: return CondValue.FromUint(y >= 64 ? 0 : x << (int)y);
                case 0x39: return CondValue.FromUint(y >= 64 ? 0 : x >> (int)y);
                case 0x35: return CondValue.FromUint(x & y);
                case 0x36: return CondValue.FromUint(x | y);
            }
        }
        return CondValue.Undefined;
    }

    private static CondValue Mid(CondValue source, CondValue bas, CondValue length)
    {
        if (source.IsUnknown || bas.IsUnknown || length.IsUnknown) return CondValue.Unknown;
        if (!bas.TryAsUint(out ulong from) || !length.TryAsUint(out ulong count)) return CondValue.Undefined;
        ulong start = from > 0xFFFF_FFFFUL ? 0xFFFF_FFFFUL : from;
        bool infinite = count > 0xFFFF_FFFFUL;
        ulong endU = infinite ? ulong.MaxValue : start + count;
        if (source.IsString)
        {
            string s = source.Str ?? "";
            int s0 = (int)Math.Min(start, (ulong)s.Length);
            int s1 = infinite ? s.Length : (int)Math.Min((ulong)s.Length, endU);
            if (s1 < s0) s1 = s0;
            return CondValue.FromString(s.Substring(s0, s1 - s0));
        }
        if (source.IsBytes)
        {
            byte[] b = source.Bytes!;
            int s0 = (int)Math.Min(start, (ulong)b.Length);
            int s1 = infinite ? b.Length : (int)Math.Min((ulong)b.Length, endU);
            if (s1 < s0) s1 = s0;
            var slice = new byte[s1 - s0];
            Buffer.BlockCopy(b, s0, slice, 0, slice.Length);
            return CondValue.FromBytes(slice);
        }
        return CondValue.Undefined;
    }
}

/// <summary>
/// A context that knows nothing: every question is UNKNOWN, no strings exist, every security check is
/// granted (as EDK II does on a board without a user manager). Used to render conditions with an empty
/// evaluator and for purely syntactic checks.
/// </summary>
public sealed class CondEvalNullContext : ICondContext
{
    public static readonly CondEvalNullContext Instance = new();
    public CondValue Question(ushort questionId, Guid? formSetGuid = null) => CondValue.Unknown;
    public CondValue Self() => CondValue.Unknown;
    public string? String(ushort stringId) => null;
    public CondTri Security(Guid permissionGuid) => CondTri.True;
    public CondValue Store(ushort varStoreId, ushort offset, byte valueType) => CondValue.Unknown;
}
