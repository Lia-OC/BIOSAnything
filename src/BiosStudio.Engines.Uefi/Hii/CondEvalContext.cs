namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>
/// Browser-model backed expression context: resolves a question id (optionally inside a named form set)
/// to its parsed <see cref="BQ"/> and returns that question's value as the board currently ships it.
/// The default value order is the same one the engine uses for display: SetupData/SPF optimal, declared
/// default, optimal option flag, checkbox flag bit, first option / minimum. Callers can inject exact
/// values (<see cref="ValueProvider"/>), a varstore reader (<c>store</c>) and a string lookup.
/// </summary>
public sealed class CondEvalContext : ICondContext
{
    private readonly Dictionary<ushort, List<BQ>> _byQid = new();
    private readonly HashSet<BForm> _forms = new();
    private readonly List<BForm> _formList = new();
    private readonly Func<ushort, string?> _strings;
    private readonly Func<ushort, ushort, byte, CondValue>? _store;

    /// <summary>The question whose scope is being evaluated ("this" / 0x58), or null.</summary>
    public BQ? SelfQuestion { get; set; }

    /// <summary>Optional exact value override; return null to fall back to the default resolver.</summary>
    public Func<BQ, CondValue?>? ValueProvider { get; set; }

    public IReadOnlyList<BQ> Questions { get; }
    public IReadOnlyList<BForm> Forms => _formList;

    public CondEvalContext(IEnumerable<BQ> questions, Func<ushort, string?>? strings = null,
        Func<ushort, ushort, byte, CondValue>? store = null)
    {
        var list = questions as IReadOnlyList<BQ> ?? questions.ToList();
        Questions = list;
        foreach (var q in list)
        {
            if (q.Qid == 0) continue;
            if (!_byQid.TryGetValue(q.Qid, out var l)) _byQid[q.Qid] = l = new List<BQ>();
            l.Add(q);
            if (q.Form != null && _forms.Add(q.Form)) _formList.Add(q.Form);
        }
        _strings = strings ?? (_ => null);
        _store = store;
    }

    public static CondEvalContext FromBrowser(BrowserModel model, Func<ushort, string?>? strings = null,
        Func<ushort, ushort, byte, CondValue>? store = null)
        => new(model.AllQuestions, strings, store);

    /// <summary>Value of one question as the board currently ships it.</summary>
    public CondValue ValueOf(BQ q)
    {
        if (ValueProvider != null)
        {
            var over = ValueProvider(q);
            if (over.HasValue) return over.Value;
        }
        if (q.Kind == BKind.Ref) return CondValue.Undefined;
        if (q.Kind == BKind.String) return CondValue.Undefined;

        ulong? raw = RawOf(q);
        if (raw == null) return CondValue.Undefined;
        if (q.Kind == BKind.CheckBox)
        {
            ulong v = raw.Value;
            // Gigabyte declares counters as nameless checkboxes and compares them with numbers above 1.
            return v > 1 ? CondValue.FromUint(v) : CondValue.FromBool(v != 0);
        }
        return CondValue.FromUint(raw.Value);
    }

    private static ulong? RawOf(BQ q)
    {
        if (q.FpMatch >= 0) return (ulong)(uint)q.Optimal;
        foreach (var d in q.Defaults)
            if (d.DefaultId == 0 && d.Value.HasValue) return unchecked((ulong)d.Value.Value);
        if (q.DefaultVal.HasValue) return unchecked((ulong)q.DefaultVal.Value);
        foreach (var o in q.Options)
        {
            long? ov = o.Value;
            if (o.IsOptimalDefault && ov.HasValue) return unchecked((ulong)ov.Value);
        }
        if (q.Kind == BKind.CheckBox && q.Flags.HasValue) return (q.Flags.Value & 0x01) != 0 ? 1UL : 0UL;
        if (q.Kind == BKind.OneOf && q.Options.Count > 0)
        {
            long? ov = q.Options[0].Value;
            if (ov.HasValue) return unchecked((ulong)ov.Value);
        }
        if (q.Kind == BKind.Numeric && q.G0.HasValue) return unchecked((ulong)q.G0.Value);
        return null;
    }

    public CondValue Question(ushort questionId, Guid? formSetGuid = null)
    {
        if (!_byQid.TryGetValue(questionId, out var list) || list.Count == 0) return CondValue.Unknown;
        BQ? pick = null;
        if (formSetGuid.HasValue)
        {
            foreach (var q in list)
                if (q.Form?.FormSetGuid == formSetGuid.Value) { pick = q; break; }
            if (pick == null) return CondValue.Unknown;
        }
        else if (SelfQuestion != null)
        {
            // Variant-aware: a Setup module shared by several CPU families repeats question ids; prefer the
            // copy in the caller's own package before falling back to file order.
            int pkg = SelfQuestion.Form?.PkgOff ?? int.MinValue;
            foreach (var q in list)
                if (q.Form?.PkgOff == pkg && !ReferenceEquals(q, SelfQuestion)) { pick = q; break; }
        }
        pick ??= list[0];
        return ValueOf(pick);
    }

    public CondValue Self() => SelfQuestion == null ? CondValue.Unknown : ValueOf(SelfQuestion);

    public string? String(ushort stringId) => _strings(stringId);

    public CondTri Security(Guid permissionGuid) => CondTri.True;

    public CondValue Store(ushort varStoreId, ushort offset, byte valueType)
        => _store != null ? _store(varStoreId, offset, valueType) : CondValue.Unknown;

    /// <summary>
    /// Resolves the target form of a menu link: same package first, then same form set, then a unique or
    /// first match. Mirrors the package-first preference of the question resolver.
    /// </summary>
    public BForm? ResolveForm(ushort formId, BQ? from)
    {
        BForm? fallback = null;
        foreach (var f in _formList)
        {
            if (f.Fid != formId) continue;
            if (from?.Form != null && ReferenceEquals(f, from.Form)) continue;
            if (from?.Form != null && f.PkgOff == from.Form.PkgOff) return f;
            fallback ??= f;
        }
        if (fallback != null) return fallback;
        foreach (var f in _formList) if (f.Fid == formId) return f;
        return null;
    }

    /// <summary>Creates a shallow copy with another "self" question (the same values and lookups).</summary>
    public CondEvalContext WithSelf(BQ? self)
    {
        var c = new CondEvalContext(Questions, _strings, _store) { ValueProvider = ValueProvider };
        c.SelfQuestion = self;
        return c;
    }
}
