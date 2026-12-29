using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// ENG-FIX unit tests for the aptio-sim review (TOP-10 #1, #4, #5 and the AMITSE/$SPF root menu):
///  - tri-state IFR condition evaluator (expr.ts semantics: Undefined vs Unknown, non-short-circuit AND/OR,
///    conditionals, 64-bit integers, string/bytes compare, this / cross form-set refs, Get/Set);
///  - evaluated visibility (SuppressIf vs GrayOutIf vs DisableIf-at-boot, link inherits target form);
///  - always-true idioms beyond 0x46 (EqIdId-self <c>13 06 q q q q</c>, non-zero constant / Uint64 1);
///  - AMITSE 32-byte records: page list, 9204ECBE display-order run, event exclusions, DriverHealth,
///    Aptio IV $SPF form-set-table order and the GUID-list / package-order fallbacks;
///  - cited defects in HiiStrings (internal "x-" languages, tiny extra string table).
/// </summary>
public sealed class QcFixAptioMenuEvalTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // ---- byte helpers -------------------------------------------------------------------------

    private static byte[] U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] U64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }
    private static byte[] U8(int v) => new[] { (byte)v };

    private static byte[] Cat(params byte[][] parts)
    {
        int n = 0;
        foreach (var p in parts) n += p?.Length ?? 0;
        var r = new byte[n];
        int o = 0;
        foreach (var p in parts)
        {
            if (p == null) continue;
            Buffer.BlockCopy(p, 0, r, o, p.Length);
            o += p.Length;
        }
        return r;
    }

    private static byte[] Op(byte code, bool scope, byte[]? data = null)
    {
        int len = 2 + (data?.Length ?? 0);
        return Cat(new[] { code, (byte)(len | (scope ? 0x80 : 0)) }, data ?? Array.Empty<byte>());
    }

    private static List<IfrOp> ParseOps(byte[] blob)
    {
        var ops = IfrOps.ParseOperations(blob, 0, blob.Length);
        foreach (var op in ops) IfrParsers.TryParseFields(blob, op);
        return ops;
    }

    private sealed class ToyCtx : ICondContext
    {
        public Func<ushort, Guid?, CondValue> QuestionFn = (_, _) => CondValue.Unknown;
        public CondValue SelfValue = CondValue.Undefined;
        public Func<ushort, string?> StringFn = _ => null;
        public Func<ushort, ushort, byte, CondValue> StoreFn = (_, _, _) => CondValue.Unknown;
        public CondTri SecurityValue = CondTri.True;
        public CondValue Question(ushort questionId, Guid? formSetGuid = null) => QuestionFn(questionId, formSetGuid);
        public CondValue Self() => SelfValue;
        public string? String(ushort stringId) => StringFn(stringId);
        public CondTri Security(Guid permissionGuid) => SecurityValue;
        public CondValue Store(ushort varStoreId, ushort offset, byte valueType) => StoreFn(varStoreId, offset, valueType);
    }

    private static CondValue Eval(byte[] expr, ICondContext ctx)
    {
        var ops = ParseOps(expr);
        return CondEval.Evaluate(ops, 0, ops.Count, ctx);
    }

    private static CondTri EvalTri(byte[] expr, ICondContext ctx)
    {
        var ops = ParseOps(expr);
        return CondEval.EvaluateCondition(ops, 0, ops.Count, ctx);
    }

    // ---- form package builder -----------------------------------------------------------------

    private sealed class PkgBuilder
    {
        private readonly MemoryStream _ms = new();

        public PkgBuilder Op(byte code, bool scope, byte[]? data = null)
        {
            var b = QcFixAptioMenuEvalTests.Op(code, scope, data);
            _ms.Write(b, 0, b.Length);
            return this;
        }

        public PkgBuilder FormSet(Guid guid, ushort titleId = 1)
        {
            var d = new byte[20];
            guid.TryWriteBytes(d.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16), titleId);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(18), 0);
            return Op(0x0E, true, d);
        }

        public PkgBuilder Form(ushort fid, ushort titleId) => Op(0x01, true, Cat(U16(fid), U16(titleId)));

        public PkgBuilder OneOf(ushort qid, ushort psid, ushort vsid = 1, ushort voff = 0, byte g0 = 0, byte g1 = 0, byte g2 = 0)
            => Op(0x05, true, Cat(U16(psid), U16(0), U16(qid), U16(vsid), U16(voff), new byte[] { 0x00, 0x00, g0, g1, g2 }));

        public PkgBuilder CheckBox(ushort qid, ushort psid, ushort vsid = 1, ushort voff = 0, byte flags = 0)
            => Op(0x06, false, Cat(U16(psid), U16(0), U16(qid), U16(vsid), U16(voff), new byte[] { 0x00, flags }));

        public PkgBuilder Ref(ushort qid, ushort psid, ushort targetFid)
            => Op(0x0F, false, Cat(U16(psid), U16(0), U16(qid), U16(0), U16(0), new byte[] { 0x00 }, U16(targetFid)));

        public PkgBuilder End() => Op(0x29, false);

        public byte[] Build()
        {
            var body = _ms.ToArray();
            var pkg = new byte[4 + body.Length];
            int len = pkg.Length;
            pkg[0] = (byte)(len & 0xFF);
            pkg[1] = (byte)((len >> 8) & 0xFF);
            pkg[2] = (byte)((len >> 16) & 0xFF);
            pkg[3] = 0x02; // UEFI forms package
            Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
            return pkg;
        }
    }

    // =========================================================================================
    // 1. Tri-state condition evaluator (expr.ts semantics)
    // =========================================================================================

    [Fact]
    public void CondEval_ConstantsAndTruthiness_FollowExprTs()
    {
        var ctx = new ToyCtx
        {
            StringFn = id => id == 7 ? "TRUE" : id == 8 ? "FALSE" : id == 9 ? "yes" : null,
        };

        Assert.Equal(CondTri.True, EvalTri(Op(0x46, false), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x47, false), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x52, false), ctx));            // Zero
        Assert.Equal(CondTri.True, EvalTri(Op(0x53, false), ctx));             // One
        Assert.Equal(CondTri.True, EvalTri(Op(0x54, false), ctx));             // Ones
        Assert.Equal(CondTri.False, EvalTri(Op(0x55, false), ctx));            // Undefined -> false (only true acts)
        Assert.Equal(CondTri.True, EvalTri(Op(0x45, false, U64(1)), ctx));     // Uint64 1 (AMD always-hide)
        Assert.Equal(CondTri.False, EvalTri(Op(0x45, false, U64(0)), ctx));    // Uint64 0 (never)
        Assert.Equal(CondTri.True, EvalTri(Op(0x45, false, U64(0x8000_0000_0000_0001UL)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Op(0x42, false, U8(5)), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x42, false, U8(0)), ctx));
        Assert.Equal(CondTri.Unknown, EvalTri(Op(0x28, false), ctx));          // Version: not carried by the token

        // A string result never acts by itself; ToBoolean(TRUE) does.
        Assert.Equal(CondTri.False, EvalTri(Op(0x4E, false, U16(7)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x4E, false, U16(7)), Op(0x4A, false)), ctx));
        Assert.Equal(CondTri.False, EvalTri(Cat(Op(0x4E, false, U16(8)), Op(0x4A, false)), ctx));
        // "yes" is not TRUE/FALSE -> Undefined -> false
        Assert.Equal(CondTri.False, EvalTri(Cat(Op(0x4E, false, U16(9)), Op(0x4A, false)), ctx));
        // StringRef of a missing id -> UNKNOWN
        Assert.Equal(CondTri.Unknown, EvalTri(Op(0x4E, false, U16(99)), ctx));
    }

    [Fact]
    public void CondEval_AndOr_AreNotShortCircuit_AndThreeValued()
    {
        var ctx = new ToyCtx();
        // EqIdVal on a question the model does not know -> UNKNOWN
        byte[] unknownCond = Op(0x12, false, Cat(U16(0x0999), U16(1)));
        Assert.Equal(CondTri.Unknown, EvalTri(unknownCond, ctx));

        // false AND unknown -> certain false; true OR unknown -> certain true.
        Assert.Equal(CondTri.False, EvalTri(Cat(Op(0x47, false), unknownCond, Op(0x15, false)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x46, false), unknownCond, Op(0x16, false)), ctx));
        // true AND unknown -> unknown; false OR unknown -> unknown.
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x46, false), unknownCond, Op(0x15, false)), ctx));
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x47, false), unknownCond, Op(0x16, false)), ctx));

        // A non-boolean operand makes the whole logic UNDEFINED (even next to a deciding operand).
        var undefined = Eval(Cat(Op(0x47, false), Op(0x42, false, U8(5)), Op(0x15, false)), ctx);
        Assert.True(undefined.IsUndefined, "false AND 5 must be UNDEFINED, got " + undefined.Describe());
        Assert.Equal(CondTri.False, CondEval.Truthiness(undefined));
        var undefinedOr = Eval(Cat(Op(0x46, false), Op(0x42, false, U8(5)), Op(0x16, false)), ctx);
        Assert.True(undefinedOr.IsUndefined, "true OR 5 must be UNDEFINED, got " + undefinedOr.Describe());

        // NOT only applies to booleans.
        Assert.Equal(CondTri.False, EvalTri(Cat(Op(0x46, false), Op(0x17, false)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x47, false), Op(0x17, false)), ctx));
        Assert.True(Eval(Cat(Op(0x42, false, U8(1)), Op(0x17, false)), ctx).IsUndefined);
    }

    [Fact]
    public void CondEval_Conditional_TakesLastPushedForTrue()
    {
        // (mask & 1) == 0, 0, 1, conditional — a clear bit must give 1 (GB-Z890-TACHYON-F2 case).
        byte[] expr = Cat(
            Op(0x58, false),                       // this (mask)
            Op(0x42, false, U8(1)),
            Op(0x35, false),                       // bitwiseAnd
            Op(0x42, false, U8(0)),
            Op(0x2F, false),                       // equal
            Op(0x42, false, U8(0)),                // ifFalse
            Op(0x42, false, U8(1)),                // ifTrue
            Op(0x50, false));                      // conditional

        var even = new ToyCtx { SelfValue = CondValue.FromUint(4) };
        Assert.Equal(CondTri.True, EvalTri(expr, even));
        var odd = new ToyCtx { SelfValue = CondValue.FromUint(5) };
        Assert.Equal(CondTri.False, EvalTri(expr, odd));

        // Non-boolean condition -> UNDEFINED; unknown condition -> UNKNOWN.
        var nonBool = Eval(Cat(Op(0x42, false, U8(1)), Op(0x46, false), Op(0x47, false), Op(0x50, false)), even);
        Assert.True(nonBool.IsUndefined, "conditional with integer condition must be UNDEFINED");
        var unk = Eval(Cat(Op(0x12, false, Cat(U16(0x0999), U16(0))), Op(0x46, false), Op(0x47, false), Op(0x50, false)), even);
        Assert.True(unk.IsUnknown, "conditional with UNKNOWN condition must be UNKNOWN");
    }

    [Fact]
    public void CondEval_CompareTypes_StringBytesNumeric_AndArithmeticEdges()
    {
        var ctx = new ToyCtx
        {
            QuestionFn = (id, _) => id switch
            {
                1 => CondValue.FromUint(0x1_0000_0000UL), // > 0xffffffff
                2 => CondValue.FromUint(0x1_0001UL),
                3 => CondValue.FromString("abc"),
                4 => CondValue.FromString("abd"),
                5 => CondValue.FromBytes(new byte[] { 1, 2 }),
                6 => CondValue.FromBytes(new byte[] { 1, 3 }),
                7 => CondValue.FromBool(true),
                _ => CondValue.Unknown,
            },
        };

        // *_VAL opcodes carry 16-bit constants; the question value is not cut to 16 bits and a value above
        // 0xffffffff compares FALSE rather than wrapping.
        Assert.Equal(CondTri.False, EvalTri(Op(0x12, false, Cat(U16(1), U16(0))), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x12, false, Cat(U16(2), U16(1))), ctx));       // 0x1_0001 is not 1
        Assert.Equal(CondTri.False, EvalTri(Op(0x12, false, Cat(U16(2), U16(0))), ctx));       // 0x1_0001 is not 0
        Assert.Equal(CondTri.True, EvalTri(Op(0x12, false, Cat(U16(7), U16(1))), ctx));        // bool true == 1
        Assert.Equal(CondTri.False, EvalTri(Op(0x12, false, Cat(U16(7), U16(0))), ctx));

        // EqIdValList
        Assert.Equal(CondTri.True, EvalTri(Op(0x14, false, Cat(U16(7), U16(2), U16(3), U16(1))), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x14, false, Cat(U16(7), U16(2), U16(3), U16(0))), ctx));

        // Strings compare lexicographically; bytes too.
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x40, false, U16(3)), Op(0x40, false, U16(4)), Op(0x33, false)), ctx));
        Assert.Equal(CondTri.False, EvalTri(Cat(Op(0x40, false, U16(4)), Op(0x40, false, U16(3)), Op(0x33, false)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x40, false, U16(3)), Op(0x40, false, U16(3)), Op(0x2F, false)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x40, false, U16(5)), Op(0x40, false, U16(6)), Op(0x33, false)), ctx));
        // Mixed types -> UNDEFINED -> false
        var mixed = Eval(Cat(Op(0x40, false, U16(3)), Op(0x40, false, U16(5)), Op(0x2F, false)), ctx);
        Assert.True(mixed.IsUndefined, "string vs bytes must be UNDEFINED");
        Assert.Equal(CondTri.False, CondEval.Truthiness(mixed));

        // divide/modulo by zero -> UNDEFINED; shift >= 64 -> 0
        var div0 = Eval(Cat(Op(0x42, false, U8(1)), Op(0x42, false, U8(0)), Op(0x3D, false)), ctx);
        Assert.True(div0.IsUndefined, "1 / 0 must be UNDEFINED");
        var mod0 = Eval(Cat(Op(0x42, false, U8(1)), Op(0x42, false, U8(0)), Op(0x3E, false)), ctx);
        Assert.True(mod0.IsUndefined, "1 % 0 must be UNDEFINED");
        var shl = Eval(Cat(Op(0x42, false, U8(1)), Op(0x42, false, U8(64)), Op(0x38, false)), ctx);
        Assert.Equal(CondTri.False, CondEval.Truthiness(shl));
        Assert.Equal(0UL, shl.Uint);
        // 64-bit wrap on add: 0xffffffffffffffff + 1 == 0
        var wrap = Eval(Cat(Op(0x54, false), Op(0x42, false, U8(1)), Op(0x3A, false)), ctx);
        Assert.Equal(0UL, wrap.Uint);

        // Catenate and wildcard Match (pattern pushed first, text last).
        var cat = Eval(Cat(Op(0x40, false, U16(3)), Op(0x40, false, U16(4)), Op(0x5E, false)), ctx);
        Assert.True(cat.IsString && cat.Str == "abcabd", "catenate strings");
        Assert.True(CondEval.WildcardMatch("Advanced CPU Settings", "adv*sett?ng[a-z]"), "wildcard match");
        Assert.False(CondEval.WildcardMatch("Advanced CPU Settings", "bios*"));
    }

    [Fact]
    public void CondEval_EqIdId_This_QuestionRefs_GetSet_AndUnknownOps()
    {
        var ctx = new ToyCtx
        {
            QuestionFn = (id, _) => id switch
            {
                0x10 => CondValue.FromUint(7),
                0x11 => CondValue.FromUint(7),
                0x12 => CondValue.FromUint(8),
                0x13 => CondValue.Undefined,
                _ => CondValue.Unknown,
            },
            SelfValue = CondValue.FromUint(42),
            StoreFn = (vs, off, ty) => vs == 1 && off == 0x10 ? CondValue.FromBool(true) : CondValue.Unknown,
        };

        // EqIdId: equal values, both ways; same undefined id -> UNDEFINED; unknown operand -> UNKNOWN.
        Assert.Equal(CondTri.True, EvalTri(Op(0x13, false, Cat(U16(0x10), U16(0x11))), ctx));
        Assert.Equal(CondTri.False, EvalTri(Op(0x13, false, Cat(U16(0x10), U16(0x12))), ctx));
        Assert.True(Eval(Op(0x13, false, Cat(U16(0x13), U16(0x13))), ctx).IsUndefined,
            "EqIdId with an undefined value is UNDEFINED per expr.ts");
        Assert.True(Eval(Op(0x13, false, Cat(U16(0x10), U16(0x0999))), ctx).IsUnknown,
            "EqIdId with a missing question is UNKNOWN");

        // This / Dup / Zero.
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x58, false), Op(0x58, false), Op(0x2F, false)), ctx)); // this == this
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x46, false), Op(0x57, false), Op(0x16, false)), ctx)); // dup keeps true

        // QuestionRef1 / QuestionRef2 (id from stack) / QuestionRef3 (form-set GUID, device path).
        Assert.Equal(CondTri.True, EvalTri(Op(0x40, false, U16(0x10)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Cat(Op(0x43, false, U16(0x10)), Op(0x41, false)), ctx));
        Guid? seenFs = null;
        var fsGuid = new Guid("6001C1D2-3A4B-4C5D-8E6F-708192A3B4C5");
        var q3Ctx = new ToyCtx { QuestionFn = (id, fs) => { seenFs = fs; return id == 0x10 ? CondValue.FromUint(7) : CondValue.Unknown; } };
        // 0x51 QuestionRef3: data = u16 devicePathId + guid(16); the id is pushed as Uint16 first.
        byte[] q3Scoped = Cat(Op(0x43, false, U16(0x10)), Op(0x51, false, Cat(U16(0), GuidBytes(fsGuid))));
        Assert.Equal(CondTri.True, EvalTri(q3Scoped, q3Ctx));
        Assert.True(seenFs == fsGuid, "QuestionRef3 must pass the form-set GUID into the context");
        byte[] q3Dp = Cat(Op(0x43, false, U16(0x10)), Op(0x51, false, Cat(U16(1), GuidBytes(fsGuid))));
        Assert.Equal(CondTri.Unknown, EvalTri(q3Dp, q3Ctx)); // device path cannot be named from the file

        // Get reads a varstore; Set is consumed and ignored (looking at a page must not write settings).
        Assert.Equal(CondTri.True, EvalTri(Op(0x2B, false, Cat(U16(1), U16(0x10), U8(4))), ctx));
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x46, false), Op(0x2C, false, Cat(U16(1), U16(0x10), U8(4)))), ctx));

        // Raw expression opcodes without a token (Map 0x22) abandon the rest -> UNKNOWN.
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x46, false), Op(0x22, false), Op(0x46, false), Op(0x15, false)), ctx));
        // Unbalanced stack -> UNKNOWN; a single value is the result.
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x46, false), Op(0x46, false)), ctx));
        Assert.Equal(CondTri.Unknown, EvalTri(Cat(Op(0x46, false), Op(0x15, false)), ctx));
        Assert.Equal(CondTri.True, EvalTri(Op(0x46, false), ctx));
        // Empty expression -> UNKNOWN (the evaluator handles it without throwing).
        Assert.Equal(CondTri.Unknown, CondEval.EvaluateCondition(new List<IfrOp>(), 0, 0, ctx));
        // Security opcode follows the context.
        var deny = new ToyCtx { SecurityValue = CondTri.False };
        var secGuid = new Guid("11111111-2222-3333-4444-555555555555");
        Assert.Equal(CondTri.False, EvalTri(Op(0x60, false, GuidBytes(secGuid)), deny));
        Assert.Equal(CondTri.True, EvalTri(Op(0x60, false, GuidBytes(secGuid)), ctx));
    }

    private static byte[] GuidBytes(Guid g) { var b = new byte[16]; g.TryWriteBytes(b); return b; }

    [Fact]
    public void CondEval_GetOperands_AreVarStoreIdOffsetAndType()
    {
        (ushort vs, ushort off, byte ty) seen = default;
        var ctx = new ToyCtx
        {
            StoreFn = (vs, off, ty) => { seen = (vs, off, ty); return CondValue.FromUint(3); },
        };
        var v = Eval(Op(0x2B, false, Cat(U16(0x1234), U16(0x55), U8(2))), ctx);
        Assert.True(v.IsUint && v.Uint == 3, "Get must push the store value");
        Assert.Equal((ushort)0x1234, seen.vs);
        Assert.Equal((ushort)0x55, seen.off);
        Assert.Equal((byte)2, seen.ty);
    }

    // =========================================================================================
    // 2. Evaluated visibility: SuppressIf vs GrayOutIf vs DisableIf-at-boot, link inheritance
    // =========================================================================================

    private static byte[] BuildVisibilityPkg(Guid fsGuid)
    {
        var pb = new PkgBuilder();
        pb.FormSet(fsGuid, 1);
        // Target form 0x10 is itself wrapped in a SuppressIf True scope (form-level visibility): a menu link
        // to this form inherits that suppression (FE-6).
        pb.Op(0x0A, true).Op(0x46, false);        // SuppressIf True around the form
        pb.Form(0x10, 2);
        pb.OneOf(0x20, 0x20);
        pb.End();                                  // end OneOf
        pb.End();                                  // end form 0x10
        pb.End();                                  // end SuppressIf (form-level scope)
        // Main form 0x11.
        pb.Form(0x11, 3);
        pb.Op(0x0A, true).Op(0x46, false);        // SuppressIf True
        pb.OneOf(0x10, 0x10);
        pb.End().End();

        pb.Op(0x19, true).Op(0x12, false, Cat(U16(0x12), U16(0))); // GrayOutIf q12 == 0
        pb.OneOf(0x11, 0x11);
        pb.End().End();

        pb.Op(0x1E, true).Op(0x12, false, Cat(U16(0x12), U16(1))); // DisableIf q12 == 1 (decided at boot)
        pb.Op(0x19, true).Op(0x12, false, Cat(U16(0x12), U16(0))); // GrayOutIf q12 == 0 (re-evaluated now)
        pb.OneOf(0x13, 0x13);
        pb.End().End().End();

        pb.Ref(0x14, 0x14, 0x10);                 // link to the suppressed form 0x10

        // Drop-down question q12 so the conditions have something real to read.
        pb.OneOf(0x12, 0x12, 1, 0x20, 0, 1, 1).End();
        pb.End();                                  // end form 0x11
        pb.End();                                  // end FormSet
        return pb.Build();
    }

    [Fact]
    public void CondVisibility_SeparatesSuppressGrayDisableAtBoot_AndLinkInheritsForm()
    {
        var fsGuid = new Guid("A1B2C3D4-1111-4222-8333-444455556666");
        byte[] pkg = BuildVisibilityPkg(fsGuid);
        var pkgs = HiiScan.ScanForms(pkg);
        Assert.Equal(1, pkgs.Count);
        var model = BrowserModel.Build(pkg, pkgs, id => $"S{id}");
        var idx = SuppWhyIndex.Build(pkgs);
        var blob = model.SetupBlob;

        BQ Q(ushort qid) => model.AllQuestions.First(q => q.Qid == qid);
        var qAlways = Q(0x10);
        var qGray = Q(0x11);
        var qBoth = Q(0x13);
        var qLink = Q(0x14);
        var qVal = Q(0x12);
        Assert.Equal(BKind.Ref, qLink.Kind);
        Assert.Equal(1, qAlways.Supps.Count);
        Assert.Equal(2, qBoth.Supps.Count);

        // Current snapshot: q12 = 0. Boot snapshot: q12 = 1 (the user changed it after setup started).
        CondEvalContext MakeCtx(ulong q12) => new(model.AllQuestions, id => null)
        {
            ValueProvider = q => q.Qid == 0x12 ? CondValue.FromUint(q12) : null,
        };
        var boot = MakeCtx(1);
        var now = MakeCtx(0);

        // SuppressIf True: hidden now and forever; evaluated why says so.
        var vAlways = CondVisibility.Judge(qAlways, blob, idx, id => $"S{id}", now, boot);
        Assert.True(vAlways.SuppressedNow, "always-true SuppressIf must hide");
        Assert.True(vAlways.HiddenNow, "verdict.HiddenNow");
        Assert.Equal(VisibilityReasonKind.SuppressIf, vAlways.Reasons[0].Kind);
        Assert.Contains("Hidden while: always", vAlways.Reasons[0].Text);

        // GrayOutIf is evaluated against the current value.
        var vGray = CondVisibility.Judge(qGray, blob, idx, id => $"S{id}", now, boot);
        Assert.True(vGray.GrayedNow, "GrayOutIf q12==0 must gray q11 while q12 is 0");
        Assert.False(vGray.HiddenNow, "gray is not hidden");
        Assert.Equal(VisibilityReasonKind.GrayOutIf, vGray.Reasons[0].Kind);
        var now1 = MakeCtx(1);
        var vGray1 = CondVisibility.Judge(qGray, blob, idx, id => $"S{id}", now1, boot);
        Assert.False(vGray1.GrayedNow, "GrayOutIf must re-evaluate when the value changes");

        // DisableIf is decided at setup start: boot q12=1 -> disabled; now q12=0 -> still disabled, and the
        // separately re-evaluated GrayOutIf q12==0 is true at the same time.
        var vBoth = CondVisibility.Judge(qBoth, blob, idx, id => $"S{id}", now, boot);
        Assert.True(vBoth.DisabledAtBoot, "DisableIf evaluated with the boot snapshot");
        Assert.True(vBoth.GrayedNow, "GrayOutIf evaluated with the current snapshot");
        Assert.True(vBoth.Reasons.Any(r => r.Kind == VisibilityReasonKind.DisableIfAtBoot && r.AtBoot), "disable reason");
        Assert.Contains("Switched off when setup started", vBoth.Reasons.First(r => r.Kind == VisibilityReasonKind.DisableIfAtBoot).Text);
        Assert.Contains("Greyed out while", vBoth.Reasons.First(r => r.Kind == VisibilityReasonKind.GrayOutIf).Text);
        Assert.Contains("disableIf at boot", vBoth.Summary);
        // With boot q12=0 the DisableIf is false even though the current value is 1.
        var vBootOff = CondVisibility.Judge(qBoth, blob, idx, id => $"S{id}", MakeCtx(1), MakeCtx(0));
        Assert.False(vBootOff.DisabledAtBoot, "DisableIf must NOT be re-evaluated from the current value");

        // FE-6: the link to form 0x10 inherits the target form's suppression.
        var vLink = CondVisibility.Judge(qLink, blob, idx, id => $"S{id}", now, boot);
        Assert.True(vLink.LinkHiddenByTarget, "link must inherit the target form's suppression");
        Assert.True(vLink.HiddenNow, "link hidden by target form");
        var inherited = vLink.Reasons.First(r => r.Kind == VisibilityReasonKind.LinkInheritsForm);
        Assert.True(inherited.Inherited, "reason flagged inherited");
        Assert.Contains("The menu behind it: Hidden while: always", inherited.Text);
        Assert.Equal("S2", inherited.TargetFormTitle);
        Assert.Equal(CondTri.True, vLink.Scopes.First(s => s.Inherited).Result);

        // SuppWhy evolved: evaluated tri-state, always-true idiom tag, and timing per scope kind.
        var whySupp = SuppWhy.DescribeEvaluated(blob, qAlways.Supps[0].Ops!, qAlways.Supps[0].OpIdx, idx, id => $"S{id}", now, qAlways.Supps[0].PkgOff);
        Assert.Equal(CondTri.True, whySupp.Evaluated);
        Assert.Equal(AlwaysTrueIdiom.LiteralTrue, whySupp.AlwaysTrue);
        Assert.Equal("always", SuppWhy.Text(whySupp));
        Assert.Contains("now true", whySupp.EvaluatedText);
        Assert.False(whySupp.DecidedAtBoot, "SuppressIf is not a boot decision");
        Assert.Contains("re-evaluated", whySupp.TimingNote);

        var disableScope = qBoth.Supps.First(s => s.Effect == SetupVisibility.Disabled);
        var whyDis = SuppWhy.DescribeEvaluated(blob, disableScope.Ops!, disableScope.OpIdx, idx, id => $"S{id}", boot, disableScope.PkgOff);
        Assert.Equal(CondTri.True, whyDis.Evaluated);
        Assert.True(whyDis.DecidedAtBoot, "DisableIf is a boot decision");
        Assert.Contains("when setup started", whyDis.TimingNote);
        Assert.Contains("Switched off when setup started", SuppWhy.EvaluatedSummary(whyDis));

        // UI summary still renders through the old renderer.
        Assert.True(SuppWhy.Describe(blob, qAlways.Supps[0].Ops!, qAlways.Supps[0].OpIdx, idx, id => $"S{id}").Ok);
        Assert.Equal(SetupVisibility.Suppressed, qAlways.Supps[0].Effect);
        Assert.True(qVal.Qid == 0x12);
    }

    // =========================================================================================
    // 3. Always-true idioms beyond 0x46: EqIdId-self and Uint64 1
    // =========================================================================================

    private static byte[] BuildAlwaysTruePkg(Guid fsGuid)
    {
        var pb = new PkgBuilder();
        pb.FormSet(fsGuid, 2);
        pb.Form(0x10, 3);
        pb.Op(0x0A, true).Op(0x45, false, U64(1));
        pb.OneOf(0x30, 0x30);
        pb.End().End();
        pb.Op(0x0A, true).Op(0x13, false, Cat(U16(0x0A), U16(0x0A)));
        pb.OneOf(0x31, 0x31);
        pb.End().End();
        pb.Op(0x0A, true).Op(0x46, false);
        pb.OneOf(0x32, 0x32);
        pb.End().End();
        pb.End();                               // end form
        pb.End();                               // end FormSet
        return pb.Build();
    }

    [Fact]
    public void AlwaysTrueScan_FindsEqIdIdSelfAndUint64One_AndSameSizeFlip()
    {
        var fsGuid = new Guid("0A0B0C0D-1111-4222-8333-444455556666");
        byte[] blob = BuildAlwaysTruePkg(fsGuid);
        var pkgs = HiiScan.ScanForms(blob);
        Assert.Equal(1, pkgs.Count);
        var model = BrowserModel.Build(blob, pkgs, id => $"S{id}");

        var scopes = AlwaysTrueScan.Find(model);
        var counts = AlwaysTrueScan.Count(scopes);
        Assert.Equal(3, counts.Total);
        Assert.Equal(3, counts.S);
        Assert.Equal(1, counts.Literal);
        Assert.Equal(1, counts.EqIdSelf);
        Assert.Equal(1, counts.Const);
        Assert.Equal(3, scopes.Select(s => s.Idiom).Distinct().Count());

        var constScope = scopes.Single(s => s.Idiom == AlwaysTrueIdiom.NonZeroConstant);
        Assert.True(constScope.CanSameSizeFlip, "Uint64 1 has a same-size rewrite");
        Assert.Equal("same-size", constScope.Technique);
        Assert.SequenceEqual<byte>(new byte[] { 0x01, 0, 0, 0, 0, 0, 0, 0 }, constScope.FlipFrom);
        Assert.SequenceEqual<byte>(new byte[8], constScope.FlipTo);
        Assert.Equal((byte)0x01, blob[constScope.FlipOffset]);

        var flipped = AlwaysTrueScan.BuildFlippedBlob(blob, constScope);
        Assert.NotNull(flipped);
        Assert.Equal(blob.Length, flipped!.Length);
        Assert.Equal((byte)0x00, flipped[constScope.FlipOffset]);
        // 45 0A 01 00 00 00 00 00 00 00 -> 45 0A 00 00 00 00 00 00 00 00 (Uint64 1 -> Uint64 0 = never)
        Assert.SequenceEqual<byte>(
            new byte[] { 0x45, 0x0A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
            flipped.AsSpan(constScope.FlipOffset - 2, 10));
        // The flipped constant scope no longer evaluates true.
        var flippedPkgs = HiiScan.ScanForms(flipped);
        var flippedModel = BrowserModel.Build(flipped, flippedPkgs, id => $"S{id}");
        var after = AlwaysTrueScan.Find(flippedModel);
        var afterCounts = AlwaysTrueScan.Count(after);
        Assert.Equal(2, afterCounts.Total);
        Assert.Equal(0, afterCounts.Const);

        // Offsets validate before writing: a mismatch refuses the edit.
        var tampered = (byte[])blob.Clone();
        tampered[constScope.FlipOffset] = 0x02;
        Assert.Null(AlwaysTrueScan.BuildFlippedBlob(tampered, constScope));
        Assert.False(AlwaysTrueScan.ApplySameSizeFlip(tampered, constScope));

        var lit = scopes.Single(s => s.Idiom == AlwaysTrueIdiom.LiteralTrue);
        Assert.SequenceEqual<byte>(new byte[] { 0x46 }, lit.FlipFrom);
        Assert.SequenceEqual<byte>(new byte[] { 0x47 }, lit.FlipTo);
        var litFlipped = AlwaysTrueScan.BuildFlippedBlob(blob, lit);
        Assert.Equal((byte)0x47, litFlipped![lit.FlipOffset]);

        var eq = scopes.Single(s => s.Idiom == AlwaysTrueIdiom.EqIdIdSelf);
        Assert.False(eq.CanSameSizeFlip, "EqIdId-self needs the 29 02 splice");
        Assert.Equal("splice", eq.Technique);
        Assert.True(eq.Suppression!.CanSplice, "scope encloses a question -> splice available");

        // SuppWhy renders the non-0x46 idioms as "always" too (was "when ..." / not recognised).
        var idx = SuppWhyIndex.Build(pkgs);
        var whyEq = SuppWhy.Describe(blob, eq.Suppression.Ops!, eq.Suppression.OpIdx, idx, id => $"S{id}", eq.Suppression.PkgOff);
        Assert.Equal("always", SuppWhy.Text(whyEq));
        var whyConst = SuppWhy.Describe(blob, constScope.Suppression!.Ops!, constScope.Suppression.OpIdx, idx, id => $"S{id}", constScope.Suppression.PkgOff);
        Assert.Equal("always", SuppWhy.Text(whyConst));

        // Recipe scan sees all three idioms (previously 0x46 only -> 1).
        var rc = IfrTrueFlipRecipe.Scan(model);
        Assert.Equal(3, rc.Total);
        Assert.Equal(1, rc.LiteralTrue);
        Assert.Equal(1, rc.EqIdIdSelf);
        Assert.Equal(1, rc.ConstantTrue);
        Assert.Equal(3, IfrTrueFlipRecipe.Scan(blob).Total);

        // Raw syntactic scan: only scopes with the head shape 0A/19/1E 82 count.
        byte[] decoy = Cat(blob, new byte[] { 0x13, 0x06, 0x0A, 0x00, 0x0A, 0x00, 0x45, 0x0A, 0x01, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Equal(3, IfrTrueFlipRecipe.Scan(decoy).Total);
    }

    // =========================================================================================
    // 3b. Cited parser/why defects: Version (0x28), Read (0x2D), Write (0x2E) in conditions
    // =========================================================================================

    [Fact]
    public void SuppWhy_RendersVersionAndReadWrite_InsteadOfUnparsed()
    {
        var fsGuid = new Guid("0B0C0D0E-1111-4222-8333-444455556666");
        var pb = new PkgBuilder();
        pb.FormSet(fsGuid, 1);
        pb.Form(0x10, 2);
        pb.Op(0x0A, true).Op(0x2D, false, Cat(U16(1), U16(0x10), U8(0))); // SuppressIf Read(VS 1 @0x10)
        pb.OneOf(0x40, 0x40);
        pb.End().End();
        pb.Op(0x19, true).Op(0x28, false, U16(0x100));                   // GrayOutIf Version(0x100)
        pb.OneOf(0x41, 0x41);
        pb.End().End();
        pb.End(); // form
        pb.End(); // FormSet
        byte[] pkg = pb.Build();
        var pkgs = HiiScan.ScanForms(pkg);
        Assert.Equal(1, pkgs.Count);
        var model = BrowserModel.Build(pkg, pkgs, id => $"S{id}");
        var idx = SuppWhyIndex.Build(pkgs);

        var readScope = model.Supps.First(s => s.Effect == SetupVisibility.Suppressed);
        var whyRead = SuppWhy.Describe(pkg, readScope.Ops!, readScope.OpIdx, idx, id => $"S{id}", readScope.PkgOff);
        Assert.True(whyRead.Ok, whyRead.FailReason);
        Assert.Contains("read(VS", SuppWhy.Text(whyRead));
        Assert.DoesNotContain("unparsed", SuppWhy.Text(whyRead));

        var verScope = model.Supps.First(s => s.Effect == SetupVisibility.GrayedOut);
        var whyVer = SuppWhy.Describe(pkg, verScope.Ops!, verScope.OpIdx, idx, id => $"S{id}", verScope.PkgOff);
        Assert.True(whyVer.Ok, whyVer.FailReason);
        Assert.Contains("UEFI version", SuppWhy.Text(whyVer));
        // Version is "known to be unknown" (the token carries no value): tri-state Unknown, never a false positive.
        var ctx = CondEvalContext.FromBrowser(model, id => null);
        var evalVer = SuppWhy.DescribeEvaluated(pkg, verScope.Ops!, verScope.OpIdx, idx, id => $"S{id}", ctx, verScope.PkgOff);
        Assert.Equal(CondTri.Unknown, evalVer.Evaluated);
    }

    // =========================================================================================
    // 4. Root menu: Aptio V 32-byte records, 9204ECBE order run
    // =========================================================================================

    private static readonly Guid FsA = new("11111111-AAAA-4AAA-8AAA-AAAAAAAAAAAA");
    private static readonly Guid FsB = new("22222222-BBBB-4BBB-8BBB-BBBBBBBBBBBB");
    private static readonly Guid FsC = new("33333333-CCCC-4CCC-8CCC-CCCCCCCCCCCC");
    private static readonly Guid EventPci = new("932D37B0-0D4A-11E0-81E0-0800200C9A66");
    private static readonly Guid EventRecovery = new("80E1202E-2697-4264-9CC9-80762C3E5863");
    private static readonly Guid OrderPrefix = new("9204ECBE-1665-41D3-AEC7-3FC47B11D35D");
    private static readonly Guid DriverHealth = new("F22FC20C-8CF4-45EB-8E06-AD4E50B95DD3");

    private static byte[] Rec(Guid fs, ushort fid)
    {
        var r = new byte[32];
        fs.TryWriteBytes(r.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(16), fid);
        return r;
    }

    private static List<SetupForm> MenuForms()
    {
        return new List<SetupForm>
        {
            new() { FormSetGuid = FsA, FormId = 0x10, Title = "Main" },
            new() { FormSetGuid = FsA, FormId = 0x11, Title = "Advanced" },
            new() { FormSetGuid = FsA, FormId = 0x12, Title = "Exit" },
            new() { FormSetGuid = FsA, FormId = 0x13, Title = "Setup" },
            new() { FormSetGuid = FsA, FormId = 0x14, Title = "Monitor" },
            new() { FormSetGuid = FsB, FormId = 0x20, Title = "Server Mgmt" },
            new() { FormSetGuid = FsB, FormId = 0x21, Title = "IntelRCSetup" },
        };
    }

    [Fact]
    public void BuildRootMenu_AptioV_PageList_OrderRun_EventsExcluded_DriverHealthIgnored()
    {
        byte[] buf = new byte[0x600];
        // Run 1 (page list): three real pages, first in the file.
        Buffer.BlockCopy(Cat(Rec(FsA, 0x10), Rec(FsA, 0x11), Rec(FsA, 0x12)), 0, buf, 0x40, 96);
        // Run 2 (display order): starts with 9204ECBE, names pages of another module, event-only pages too.
        byte[] order = Cat(
            Rec(OrderPrefix, 0),
            Rec(FsA, 0x12),                 // Exit first
            Rec(FsB, 0x20),                 // another module's page
            Rec(FsA, 0x10),                 // Main
            Rec(EventPci, 1),
            Rec(EventRecovery, 1),
            Rec(FsA, 0x11));                // Advanced
        Buffer.BlockCopy(order, 0, buf, 0x200, order.Length);
        // Run 3: AMITSE's own kept-out list: the Setup index page + DriverHealth + a duplicate page.
        byte[] rest = Cat(Rec(FsA, 0x13), Rec(DriverHealth, 1), Rec(FsA, 0x10), Rec(FsA, 0x14));
        Buffer.BlockCopy(rest, 0, buf, 0x400, rest.Length);

        var root = AmitseMenuEditor.BuildRootMenu(MenuForms(), buf, null);
        Assert.Equal(AmitseRootMenuMethod.PageOrderList, root.Method);
        Assert.Equal("page-order-list", root.MethodName);
        Assert.Equal("Exit|Server Mgmt|Main|Advanced", string.Join("|", root.Entries.Select(e => e.FormTitle)));
        Assert.True(root.Entries.All(e => e.Source == "order-list"), "entries come from the order run");
        Assert.True(root.Entries.All(e => e.ModuleGuid == AmitseMenuEditor.AmitseFileGuid));
        Assert.Equal(0x200 + 32 * 1, root.Entries[0].EntryOffset);
        Assert.Equal(root.Entries[0].EntryOffset + 16, root.Entries[0].FormIdOffset);
        Assert.False(root.Entries.Any(e => e.FormSetGuid == EventPci || e.FormSetGuid == EventRecovery),
            "event-only form sets are never tabs");
        Assert.False(root.Entries.Any(e => e.FormTitle == "Setup"), "the Setup index page is not a tab");

        // Excluded: records from the other runs that are known, not in the page list, and not DriverHealth.
        Assert.True(root.Excluded.Any(e => e.FormSetGuid == FsA && e.FormId == 0x13 && e.FormTitle == "Setup" && e.IsExcluded));
        Assert.False(root.Excluded.Any(e => e.FormSetGuid == DriverHealth), "DriverHealth is never reported as excluded");
        Assert.False(root.Excluded.Any(e => e.FormSetGuid == FsA && e.FormId == 0x10), "a page-list entry is not excluded");
        Assert.True(root.NotInOrderList.Count == 0, "no page lost from the order list");
        Assert.Equal(3, root.Runs.Count);
        Assert.Equal(7, root.Runs.First(r => r.Records.Any(x => x.FormSetGuid == OrderPrefix)).Records.Count);

        // Every page record verifies against the 32-byte rule; 18-byte-only hits do not.
        Assert.True(AmitseMenuEditor.IsMenuRecord(buf, 0x40));
        Assert.True(AmitseMenuEditor.IsVerifiedMenuRecord(buf, 0x40, FsA, 0x10));
        Assert.False(AmitseMenuEditor.IsVerifiedMenuRecord(buf, 0x40, FsA, 0x11));
        byte[] legacy = new byte[0x80];
        Buffer.BlockCopy(AmitseMenuEditor.AmiSetupFormSetGuidBytes, 0, legacy, 0x10, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(legacy.AsSpan(0x20), 0x2710);
        // A second 18-byte entry directly after the first overwrites the tail: this is the legacy table
        // shape the old ScanAmitseMenuLists accepted and which must NOT verify as a 32-byte record.
        Buffer.BlockCopy(AmitseMenuEditor.AmiSetupFormSetGuidBytes, 0, legacy, 0x22, 16);
        Assert.False(AmitseMenuEditor.IsMenuRecord(legacy, 16), "an 18-byte hit has no 14-zero tail");
        Assert.False(AmitseMenuEditor.IsVerifiedMenuRecord(legacy, 16, UefiGuids.AmiSetupFormSetGuid, 0x2710));
    }

    [Fact]
    public void BuildRootMenu_AptioV_KeepsPageList_WhenOrderListLosesTwoPages()
    {
        byte[] buf = new byte[0x400];
        // Page list has four real pages (Main, Advanced, Exit, Monitor).
        byte[] pages = Cat(Rec(FsA, 0x10), Rec(FsA, 0x11), Rec(FsA, 0x12), Rec(FsA, 0x14));
        Buffer.BlockCopy(pages, 0, buf, 0x40, pages.Length);
        // Order list only has Main + Advanced -> Exit and Monitor are lost (2 lost) -> keep the page list.
        byte[] order = Cat(Rec(OrderPrefix, 0), Rec(FsA, 0x10), Rec(FsA, 0x11));
        Buffer.BlockCopy(order, 0, buf, 0x200, order.Length);

        var root = AmitseMenuEditor.BuildRootMenu(MenuForms(), buf, null);
        Assert.Equal(AmitseRootMenuMethod.PageList, root.Method);
        Assert.Equal("Main|Advanced|Exit|Monitor", string.Join("|", root.Entries.Select(e => e.FormTitle)));
        Assert.True(root.Entries.All(e => e.Source == "page-list"));
    }

    [Fact]
    public void BuildRootMenu_AptioV_IgnoresRunsThatAreNotAllRealForms()
    {
        byte[] buf = new byte[0x400];
        // First run: two records of a GUID no parsed form set owns -> never a page run.
        Buffer.BlockCopy(Cat(Rec(Guid.NewGuid(), 0x10), Rec(Guid.NewGuid(), 0x11)), 0, buf, 0x40, 64);
        // Second run: all real pages BUT one record has... only one record -> too short to prove anything.
        Buffer.BlockCopy(Rec(FsA, 0x10), 0, buf, 0x100, 32);
        // Third run: real pages (two) -> this is the page list.
        Buffer.BlockCopy(Cat(Rec(FsA, 0x11), Rec(FsA, 0x12)), 0, buf, 0x180, 64);

        var root = AmitseMenuEditor.BuildRootMenu(MenuForms(), buf, null);
        Assert.Equal(AmitseRootMenuMethod.PageList, root.Method);
        Assert.Equal("Advanced|Exit", string.Join("|", root.Entries.Select(e => e.FormTitle)));
    }

    // =========================================================================================
    // 5. Root menu: Aptio IV $SPF form-set-table order + fallbacks
    // =========================================================================================

    /// <summary>Builds a minimal $SPF blob whose form-set table lists <paramref name="entries"/> in order.</summary>
    private static byte[] BuildSpf(Guid[] entries, ushort version = 0x200)
    {
        const int tab = 0x48;
        int n = entries.Length;                       // includes the sentinel (entry 0)
        int entriesOff = tab + 4 + 4 * n;
        var blob = new byte[entriesOff + 20 * n];
        Encoding.ASCII.GetBytes("$SPF").CopyTo(blob, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(0x40), tab);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(0x44), (uint)blob.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(tab), (uint)n);
        for (int k = 0; k < n; k++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(tab + 4 + 4 * k), (uint)(entriesOff - tab + 20 * k));
            entries[k].TryWriteBytes(blob.AsSpan(entriesOff + 20 * k, 16));
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(entriesOff + 20 * k + 16), (uint)(k == 0 ? 0 : 1 << (k - 1)));
        }
        return blob;
    }

    private static List<SetupForm> AptioIvForms()
    {
        return new List<SetupForm>
        {
            new() { FormSetGuid = FsA, FormId = 0x0400, Title = "Main" },
            new() { FormSetGuid = FsA, FormId = 0x0401, Title = "Security" },
            new() { FormSetGuid = FsB, FormId = 0x0405, Title = "Ai Tweaker" },
            new() { FormSetGuid = FsB, FormId = 0x0406, Title = "Submenu" },
            new() { FormSetGuid = FsC, FormId = 0x040A, Title = "Boot" },
            new() { FormSetGuid = EventPci, FormId = 0x0001, Title = "!!!! PCI Resource ERROR !!!!" },
            new() { FormSetGuid = EventRecovery, FormId = 0x0001, Title = "Flashing..." },
        };
    }

    [Fact]
    public void BuildRootMenu_AptioIV_SetupDataOrder_UsesSpfTableOrder_AndSkipsEvents()
    {
        // $SPF form-set table order: sentinel, Boot (C), Main (A), Ai Tweaker (B), event pages.
        byte[] spf = BuildSpf(new[]
        {
            new Guid("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9"), FsC, FsA, FsB, EventPci, EventRecovery,
        });
        var table = AmitseMenuEditor.ParseSpfFormSetTable(spf);
        Assert.NotNull(table);
        Assert.Equal(6, table!.Count);
        Assert.Equal(0u, table[0].Class);
        Assert.Equal(FsC, table[1].Guid);
        Assert.Equal(2u, table[2].Class);

        var root = AmitseMenuEditor.BuildRootMenu(AptioIvForms(), null, spf);
        Assert.Equal(AmitseRootMenuMethod.SetupDataOrder, root.Method);
        Assert.Equal("setupdata-order", root.MethodName);
        // One form set per tab; the first form of each form set is the tab page; order = table order.
        Assert.Equal("Boot|Main|Ai Tweaker", string.Join("|", root.Entries.Select(e => e.FormTitle)));
        Assert.Equal("0x040A|0x0400|0x0405", string.Join("|", root.Entries.Select(e => "0x" + e.FormId.ToString("X4"))));
        Assert.True(root.Entries.All(e => e.Source == "setupdata-order"));
        Assert.Equal(FsC, root.Entries[0].FormSetGuid);
        Assert.Equal(table[1].Offset, root.Entries[0].EntryOffset);
        Assert.False(root.Entries.Any(e => e.FormSetGuid == EventPci || e.FormSetGuid == EventRecovery));
    }

    [Fact]
    public void BuildRootMenu_AptioIV_FallsBackToGuidList_ThenPackageOrder_WhenTableIncomplete()
    {
        var forms = AptioIvForms();
        // Table lists only two of the three Setup form sets -> incomplete when the caller names the Setup set.
        byte[] spf = BuildSpf(new[] { new Guid("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9"), FsA, FsB });

        // AMITSE holds a consecutive GUID list (B, C, A at 16-byte steps) -> guid-list-order.
        byte[] amitse = new byte[0x200];
        byte[] list = Cat(GuidBytes(FsB), GuidBytes(FsC), GuidBytes(FsA));
        Buffer.BlockCopy(list, 0, amitse, 0x80, list.Length);

        var setupSet = new HashSet<Guid> { FsA, FsB, FsC };
        var root = AmitseMenuEditor.BuildRootMenu(forms, amitse, spf, null, null, null, setupSet);
        Assert.Equal(AmitseRootMenuMethod.GuidListOrder, root.Method);
        Assert.Equal("Ai Tweaker|Boot|Main", string.Join("|", root.Entries.Select(e => e.FormTitle)));
        Assert.True(root.Entries.All(e => e.Source == "guid-list-order"));

        // Without any GUID list -> package order.
        var pkgOrder = AmitseMenuEditor.BuildRootMenu(forms, null, spf, null, null, null, setupSet);
        Assert.Equal(AmitseRootMenuMethod.FormSetPackageOrder, pkgOrder.Method);
        Assert.Equal("Main|Ai Tweaker|Boot", string.Join("|", pkgOrder.Entries.Select(e => e.FormTitle)));
        Assert.True(pkgOrder.Entries.All(e => e.Source == "form-set-package-order" && e.EntryOffset == -1));

        // A complete table (covering the three Setup form sets) wins over the GUID list again.
        byte[] full = BuildSpf(new[] { new Guid("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9"), FsB, FsA, FsC });
        var tableOrder = AmitseMenuEditor.BuildRootMenu(forms, amitse, full, null, null, null, setupSet);
        Assert.Equal(AmitseRootMenuMethod.SetupDataOrder, tableOrder.Method);
        Assert.Equal("Ai Tweaker|Main|Boot", string.Join("|", tableOrder.Entries.Select(e => e.FormTitle)));
    }

    [Fact]
    public void BuildRootMenu_NoAmitse_NoTable_OneFormSet_ReturnsNone()
    {
        var forms = new List<SetupForm> { new() { FormSetGuid = FsA, FormId = 0x2710, Title = "Setup" } };
        var root = AmitseMenuEditor.BuildRootMenu(forms, null, null);
        Assert.Equal(AmitseRootMenuMethod.None, root.Method);
        Assert.Equal(0, root.Entries.Count);
        Assert.Equal(0, AmitseMenuEditor.BuildRootMenu(null, null, null).Entries.Count);
    }

    // =========================================================================================
    // 6. HiiStrings cited defects: internal "x-" languages and tiny string tables
    // =========================================================================================

    private static byte[] BuildStringPkg(string language, string[] strs)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]);
        foreach (var s in strs)
        {
            ms.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            ms.Write(u, 0, u.Length);
        }
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        byte[] pkg = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x04u << 24) | (uint)pkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes(language).CopyTo(pkg, 46);
        return pkg;
    }

    [Fact]
    public void HiiStrings_InternalLanguage_IsPreferenceNotPrimaryKey()
    {
        Assert.True(HiiStrings.IsInternalLanguage("x-EN"));
        Assert.True(HiiStrings.IsInternalLanguage("X-uefi"));
        Assert.False(HiiStrings.IsInternalLanguage("en-US"));
        Assert.False(HiiStrings.IsInternalLanguage(null));

        // Internal table first (closer to the form), real French table second. Both contain ids 3 and 4.
        byte[] internalPkg = BuildStringPkg("x-EN", new[] { "English", "Internal Main", "P", "H" });
        byte[] frenchPkg = BuildStringPkg("fr-FR", new[] { "Français", "Main", "P", "H" });
        byte[] blob = Cat(internalPkg, frenchPkg);
        var strings = HiiScan.ScanStrings(blob);
        Assert.Equal(2, strings.Count);
        Assert.Equal("fr-FR", strings[0].Language);       // non-internal first in the scan order too

        var form = new FormPackageRec { Offset = blob.Length + 16, Length = 64, Ids = new List<ushort> { 3, 4 } };
        var bound = HiiScan.BindBestStringPackage(form, strings);
        Assert.NotNull(bound);
        Assert.Equal("fr-FR", bound!.Language);
    }

    [Fact]
    public void HiiStrings_TinyExtraTable_LosesToTheRealTable()
    {
        // Stub table (4 texts) sits directly before the form; the real 80-text table is further away.
        var stubTexts = new List<string> { "English", "Main", "P", "H" };
        var bigTexts = new List<string> { "English" };
        for (int i = 1; i <= 80; i++) bigTexts.Add("Text" + i);
        byte[] stub = BuildStringPkg("en-US", stubTexts.ToArray());
        byte[] big = BuildStringPkg("en-US", bigTexts.ToArray());
        byte[] blob = Cat(big, stub);
        var strings = HiiScan.ScanStrings(blob);
        Assert.Equal(2, strings.Count);

        var form = new FormPackageRec
        {
            Offset = blob.Length + 16,
            Length = 64,
            Ids = new List<ushort> { 3, 80 },
            // MaxId = 80 -> 8 % = 6.4; the stub maps 5 ids (0 + 4) -> tiny; the big one maps 81.
        };
        var bound = HiiScan.BindBestStringPackage(form, strings);
        Assert.NotNull(bound);
        Assert.Equal(big.Length, bound!.Length);
        Assert.Equal("Text79", bound.Map[80]);
    }

    // =========================================================================================
    // 7. Real ROM verification (guarded: path must exist on this machine)
    // =========================================================================================

    private static UefiSetupModel? LoadRealSetup(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, Path.GetFileName(path));
        byte[] payload = det.Unwrap.Payload;
        var img = new UefiFirmwareEngine().Load(payload, Path.GetFileName(path),
            new ContainerInfo { PayloadLength = payload.Length }, Codecs);
        return img.Setup as UefiSetupModel;
    }

    private static byte[]? InternalBytes(UefiSetupModel m, string name) =>
        (byte[]?)typeof(UefiSetupModel).GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(m);

    [Fact]
    public void RealRom_AptioIV_Z97A_And_Z87A_TabOrderIsSpfTableOrder()
    {
        string root = RealFixtures.P(@"older-lga1150\roms");
        foreach (var (file, expected) in new[]
        {
            ("Z97-A-ASUS-3503.CAP", "My Favorites|Main|Ai Tweaker|Advanced|Monitor|Boot|Tool|Exit"),
            ("Z87-A-ASUS-2103.CAP", "My Favorites|Main|Ai Tweaker|Advanced|Monitor|Boot|Exit|Tool"),
        })
        {
            var setup = LoadRealSetup(Path.Combine(root, file));
            if (setup == null) continue; // ROM not present on this machine
            var amitse = InternalBytes(setup, "AmitseBytes");
            var sd = InternalBytes(setup, "SetupDataBytes");
            var menu = AmitseMenuEditor.BuildRootMenu(setup.Forms, amitse, sd, null, Codecs);
            Assert.Equal(AmitseRootMenuMethod.SetupDataOrder, menu.Method);
            Assert.Equal(expected, string.Join("|", menu.Entries.Select(e => e.FormTitle)));
            Assert.Equal(menu.Entries.Count, menu.Entries.Select(e => e.FormSetGuid).Distinct().Count());
            Assert.False(menu.Entries.Any(e => AmitseMenuEditor.IsEventFormSet(e.FormSetGuid)));
        }
    }

    [Fact]
    public void RealRom_AptioV_Z790Hero_PageList_And_EvaluatedVisibility()
    {
        var setup = LoadRealSetup(RealFixtures.P(@"mem-oc-intel\dl\z790hero.cap"));
        if (setup == null) return;
        var amitse = InternalBytes(setup, "AmitseBytes");
        var sd = InternalBytes(setup, "SetupDataBytes");
        var menu = AmitseMenuEditor.BuildRootMenu(setup.Forms, amitse, sd, null, Codecs);
        Assert.Equal(AmitseRootMenuMethod.PageList, menu.Method);
        Assert.Equal("My Favorites|Main|Extreme Tweaker|Advanced|Monitor|Boot|Tool|Exit",
            string.Join("|", menu.Entries.Select(e => e.FormTitle)));
        Assert.True(menu.Entries.All(e => e.Source == "page-list" && e.ModuleGuid == AmitseMenuEditor.AmitseFileGuid));
        Assert.True(menu.Excluded.Any(e => e.FormTitle == "Setup" && e.IsExcluded), "Setup index page is excluded");
        Assert.True(menu.Excluded.Any(e => e.FormTitle == "Security"), "Security page kept out of the top level");
        Assert.False(menu.Entries.Any(e => e.FormTitle == "Setup" || e.FormTitle == "Security"));

        // Evaluated visibility agrees with the always-true scopes: every question wrapped by a literal-True
        // scope is judged suppressed by the tri-state evaluator + CondVisibility.
        var model = setup.Browser;
        var idx = setup.WhyIndex;
        var ctx = CondEvalContext.FromBrowser(model, id => { var s = setup.ResolveString(id); return s.StartsWith("(str ", StringComparison.Ordinal) ? null : s; });
        var always = AlwaysTrueScan.Find(model);
        Assert.True(always.Count(a => a.HeadCode == 0x0A) > 50, "Z790 Hero has many always-true SuppressIf scopes");
        int checkedQ = 0;
        foreach (var sc in always.Where(a => a.HeadCode == 0x0A && a.Suppression != null).Take(200))
        {
            foreach (var q in sc.Suppression!.Questions.Take(4))
            {
                var v = CondVisibility.Judge(q, model.SetupBlob, idx, setup.ResolveString, ctx);
                Assert.True(v.SuppressedNow, $"question qid=0x{q.Qid:X4} inside an always-true SuppressIf must be hidden");
                checkedQ++;
            }
        }
        Assert.True(checkedQ > 0, "checked at least one question inside an always-true scope");
    }

    [Fact]
    public void RealRom_AptioV_X299_PrimeDeluxe_PageList()
    {
        var setup = LoadRealSetup(RealFixtures.P(@"x299-refresh\PRIME-X299-DELUXE-ASUS-4401.CAP"));
        if (setup == null) return;
        var amitse = InternalBytes(setup, "AmitseBytes");
        var sd = InternalBytes(setup, "SetupDataBytes");
        var menu = AmitseMenuEditor.BuildRootMenu(setup.Forms, amitse, sd, null, Codecs);
        Assert.Equal(AmitseRootMenuMethod.PageList, menu.Method);
        Assert.Equal("My Favorites|Main|Ai Tweaker|Advanced|Monitor|Boot|Tool|Exit",
            string.Join("|", menu.Entries.Select(e => e.FormTitle)));
    }
}
