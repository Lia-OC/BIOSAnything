namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>How a conditional scope's condition is unconditionally true.</summary>
public enum AlwaysTrueIdiom
{
    /// <summary><c>46 02</c> — EFI_IFR_TRUE (the classic 46 -> 47 flip).</summary>
    LiteralTrue,
    /// <summary><c>13 06 q q q q</c> — EFI_IFR_EQ_ID_ID where both ids are the same question: "a comparison of a place with itself is always true" (ASUS's permanent-hide trick).</summary>
    EqIdIdSelf,
    /// <summary><c>42/43/44/45 &lt;len&gt; &lt;non-zero constant&gt;</c> — e.g. <c>45 0A 01 00 00 00 00 00 00 00</c> (Uint64 1), AMD's always-hide.</summary>
    NonZeroConstant,
}

/// <summary>
/// One conditional scope (SuppressIf 0x0A / GrayOutIf 0x19 / DisableIf 0x1E) whose condition is an
/// always-true idiom. <see cref="FlipOffset"/>/<see cref="FlipFrom"/>/<see cref="FlipTo"/> describe the
/// same-size byte rewrite that makes the condition constant false where one exists (0x46 -> 0x47, or the
/// constant bytes -> zero). A scope without a same-size rewrite (EqIdId-self) is unlocked with the
/// early-End <c>29 02</c> splice (<see cref="BSupp.CanSplice"/>).
/// </summary>
public sealed class AlwaysTrueScope
{
    public BSupp? Suppression { get; init; }
    public int HeadOffset { get; init; } = -1;
    public byte HeadCode { get; init; }
    public int CondIndex { get; init; } = -1;
    public int CondOpIndex { get; init; } = -1;
    public AlwaysTrueIdiom Idiom { get; init; }
    public int FlipOffset { get; init; } = -1;
    public byte[] FlipFrom { get; init; } = Array.Empty<byte>();
    public byte[] FlipTo { get; init; } = Array.Empty<byte>();
    public string Expression { get; init; } = "";
    public string HeadName => HeadCode switch { 0x0A => "SuppressIf", 0x19 => "GrayOutIf", 0x1E => "DisableIf", _ => $"0x{HeadCode:X2}" };
    public bool CanSameSizeFlip => FlipTo.Length > 0 && FlipTo.Length == FlipFrom.Length;
    public string Technique => CanSameSizeFlip ? "same-size" : "splice";
}

/// <summary>
/// Finds always-true conditional scopes beyond the literal <c>0x46</c>: the self-comparison
/// <c>13 06 q q q q</c> and a non-zero numeric constant (notably Uint64 1, <c>45 0A 01 00 …</c>).
/// Scanned from the parsed op stream (never from raw PE bytes — a decoy in code/data is not a scope).
/// </summary>
public static class AlwaysTrueScan
{
    /// <summary>
    /// Checks one condition opcode for an always-true idiom. <paramref name="blob"/> may be null when only
    /// the op fields are known.
    /// </summary>
    public static bool IsAlwaysTrueOp(byte[]? blob, IfrOp cond, out AlwaysTrueIdiom idiom,
        out int flipOffset, out byte[] flipFrom, out byte[] flipTo)
    {
        idiom = AlwaysTrueIdiom.LiteralTrue;
        flipOffset = -1;
        flipFrom = Array.Empty<byte>();
        flipTo = Array.Empty<byte>();
        if (cond == null) return false;

        switch (cond.Code)
        {
            case 0x46 when cond.Length == 2:
                idiom = AlwaysTrueIdiom.LiteralTrue;
                flipOffset = cond.Offset;
                flipFrom = new byte[] { 0x46 };
                flipTo = new byte[] { 0x47 };
                return true;

            case 0x13 when cond.Length == 6:
                if (cond.F == null) return false;
                if ((cond.F.EqQuestionId ?? 0) != (cond.F.EqOtherId ?? 0)) return false;
                idiom = AlwaysTrueIdiom.EqIdIdSelf;
                return true;

            case 0x42 when cond.Length == 3:
            case 0x43 when cond.Length == 4:
            case 0x44 when cond.Length == 6:
            case 0x45 when cond.Length == 10:
            {
                int dataLen = cond.Length - 2;
                if (cond.DataOff < 0 || cond.DataLen != dataLen) return false;
                bool nonZero;
                if (cond.F != null)
                {
                    nonZero = cond.Code switch
                    {
                        0x42 => (cond.F.U8Val ?? 0) != 0,
                        0x43 => (cond.F.U16Val ?? 0) != 0,
                        0x44 => (cond.F.U32Val ?? 0) != 0,
                        _ => (cond.F.U64Val ?? 0) != 0,
                    };
                }
                else
                {
                    nonZero = false;
                    if (blob != null && cond.DataOff + dataLen <= blob.Length)
                        for (int k = 0; k < dataLen; k++) if (blob[cond.DataOff + k] != 0) { nonZero = true; break; }
                    if (!nonZero) return false;
                }
                if (!nonZero) return false;
                idiom = AlwaysTrueIdiom.NonZeroConstant;
                flipOffset = cond.DataOff;
                var from = new byte[dataLen];
                if (blob != null && cond.DataOff >= 0 && cond.DataOff + dataLen <= blob.Length)
                {
                    Buffer.BlockCopy(blob, cond.DataOff, from, 0, dataLen);
                }
                else
                {
                    // Synthesise the little-endian constant from the parsed field.
                    switch (cond.Code)
                    {
                        case 0x42: from[0] = cond.F?.U8Val ?? 0; break;
                        case 0x43: BitConverter.GetBytes(cond.F?.U16Val ?? 0).CopyTo(from, 0); break;
                        case 0x44: BitConverter.GetBytes(cond.F?.U32Val ?? 0).CopyTo(from, 0); break;
                        default: BitConverter.GetBytes(cond.F?.U64Val ?? 0).CopyTo(from, 0); break;
                    }
                }
                flipFrom = from;
                flipTo = new byte[dataLen];
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Finds always-true scopes in a browser model. Only scopes that actually enclose something
    /// (<see cref="BSupp.CanSplice"/>) and are still marked suppressed count, so a scope already unlocked
    /// by a splice or a flip is not reported again.
    /// </summary>
    public static List<AlwaysTrueScope> Find(BrowserModel browser, bool activeOnly = true)
    {
        var res = new List<AlwaysTrueScope>();
        if (browser == null) return res;
        foreach (var s in browser.Supps)
        {
            if (s.Op == null || s.Ops == null || s.OpIdx < 0) continue;
            if (s.Op.Code is not (0x0A or 0x19 or 0x1E)) continue;
            if (s.Op.Length != 2 || !s.Op.ScopeStart) continue;
            if (activeOnly && (!s.Suppressed || !s.CanSplice)) continue;
            if (!CondEval.IsSingleConditionOp(s.Ops, s.OpIdx, out var cond) || cond == null) continue;
            if (!IsAlwaysTrueOp(browser.SetupBlob, cond, out var idiom, out int flipOff, out var from, out var to)) continue;
            res.Add(new AlwaysTrueScope
            {
                Suppression = s,
                HeadOffset = s.Op.Offset,
                HeadCode = s.Op.Code,
                CondIndex = s.OpIdx,
                CondOpIndex = s.OpIdx + 1,
                Idiom = idiom,
                FlipOffset = flipOff,
                FlipFrom = from,
                FlipTo = to,
                Expression = idiom switch
                {
                    AlwaysTrueIdiom.LiteralTrue => "true",
                    AlwaysTrueIdiom.EqIdIdSelf => $"Q 0x{cond.F?.EqQuestionId ?? 0:X4} == Q 0x{cond.F?.EqOtherId ?? 0:X4} (same place)",
                    _ => $"constant {cond.F?.U64Val ?? cond.F?.U32Val ?? cond.F?.U16Val ?? cond.F?.U8Val ?? 0} != 0",
                },
            });
        }
        return res;
    }

    /// <summary>Syntactic scan over parsed form packages (no browser model needed).</summary>
    public static List<AlwaysTrueScope> Find(byte[] blob, IReadOnlyList<FormPackageRec> packages)
    {
        var res = new List<AlwaysTrueScope>();
        if (packages == null) return res;
        foreach (var pkg in packages)
        {
            var ops = pkg.Ops;
            if (ops == null) continue;
            for (int i = 0; i < ops.Count; i++)
            {
                var head = ops[i];
                if (head.Code is not (0x0A or 0x19 or 0x1E)) continue;
                if (head.Length != 2 || !head.ScopeStart) continue;
                if (!CondEval.IsSingleConditionOp(ops, i, out var cond) || cond == null) continue;
                if (!IsAlwaysTrueOp(blob, cond, out var idiom, out int flipOff, out var from, out var to)) continue;
                res.Add(new AlwaysTrueScope
                {
                    HeadOffset = head.Offset,
                    HeadCode = head.Code,
                    CondIndex = i,
                    CondOpIndex = i + 1,
                    Idiom = idiom,
                    FlipOffset = flipOff,
                    FlipFrom = from,
                    FlipTo = to,
                });
            }
        }
        return res;
    }

    /// <summary>Counts scopes by head opcode: (total, suppressIf, grayOutIf, disableIf, literalTrue, eqIdIdSelf, nonZeroConstant).</summary>
    public static (int Total, int S, int G, int D, int Literal, int EqIdSelf, int Const) Count(IEnumerable<AlwaysTrueScope> scopes)
    {
        int total = 0, s = 0, g = 0, d = 0, lit = 0, eq = 0, c = 0;
        foreach (var sc in scopes)
        {
            total++;
            if (sc.HeadCode == 0x0A) s++; else if (sc.HeadCode == 0x19) g++; else if (sc.HeadCode == 0x1E) d++;
            if (sc.Idiom == AlwaysTrueIdiom.LiteralTrue) lit++;
            else if (sc.Idiom == AlwaysTrueIdiom.EqIdIdSelf) eq++;
            else c++;
        }
        return (total, s, g, d, lit, eq, c);
    }

    /// <summary>
    /// Applies the same-size flip of one scope to a copy of the blob (the 0x46 -> 0x47 opcode rewrite or
    /// the constant bytes -> zero rewrite). Returns null when the scope has no same-size rewrite or the
    /// bytes on disk do not match the recorded original.
    /// </summary>
    public static byte[]? BuildFlippedBlob(byte[] blob, AlwaysTrueScope scope)
    {
        if (blob == null || scope == null || !scope.CanSameSizeFlip) return null;
        int off = scope.FlipOffset;
        if (off < 0 || off + scope.FlipFrom.Length > blob.Length) return null;
        for (int k = 0; k < scope.FlipFrom.Length; k++)
            if (blob[off + k] != scope.FlipFrom[k]) return null;
        var copy = (byte[])blob.Clone();
        Buffer.BlockCopy(scope.FlipTo, 0, copy, off, scope.FlipTo.Length);
        return copy;
    }

    /// <summary>In-place same-size flip (validated against the recorded original bytes).</summary>
    public static bool ApplySameSizeFlip(byte[] blob, AlwaysTrueScope scope)
    {
        if (blob == null || scope == null || !scope.CanSameSizeFlip) return false;
        int off = scope.FlipOffset;
        if (off < 0 || off + scope.FlipFrom.Length > blob.Length) return false;
        for (int k = 0; k < scope.FlipFrom.Length; k++)
            if (blob[off + k] != scope.FlipFrom[k]) return false;
        Buffer.BlockCopy(scope.FlipTo, 0, blob, off, scope.FlipTo.Length);
        return true;
    }
}
