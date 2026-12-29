using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Hii;

public enum BKind { OneOf, Numeric, CheckBox, String, Ref }

/// <summary>
/// Conditional visibility scope (SuppressIf 0x0A, GrayOutIf 0x19, or DisableIf 0x1E).
/// Unsuppressing splices an early closing `29 02` at <see cref="Start"/> and deletes `29 02` at <see cref="End"/>.
/// </summary>
public sealed class BSupp
{
    public int Index { get; init; }
    public SetupVisibility Effect { get; init; } = SetupVisibility.Suppressed;
    public IfrOp? Op { get; init; }
    public int Start { get; set; } = -1;
    public int End { get; set; } = -1;
    public bool Suppressed { get; set; } = true;
    public List<BQ> Questions { get; } = new();
    public bool CanSplice => Start >= 0 && End >= 0 && Start != End;
    public List<IfrOp>? Ops { get; init; }
    public int OpIdx { get; init; } = -1;
    public int PkgOff { get; init; } = -1;
}

public sealed class BOpt
{
    public IfrOp? Op { get; init; }
    public string Text { get; set; } = "";
    public ushort StrId { get; init; }
    public long? Value { get; set; }
    public byte? TvTag { get; init; }
    public byte Flags { get; set; }
    public int FlagsOff { get; init; } = -1;
    public int ValOff { get; init; } = -1;
    public int ValSize { get; init; }
    public bool IsOptimalDefault => (Flags & 0x10) != 0;
    public bool IsFailsafeDefault => (Flags & 0x20) != 0;
}

public sealed class BDefaultOp
{
    public ushort DefaultId { get; init; }
    public long? Value { get; set; }
    public int ValOff { get; init; } = -1;
    public int ValSize { get; init; }
}

public sealed class BQ
{
    public IfrOp? Op { get; init; }
    public BKind Kind { get; init; }
    public string KindName => Kind switch
    {
        BKind.OneOf => "OneOf", BKind.Numeric => "Numeric", BKind.CheckBox => "CheckBox",
        BKind.String => "String", BKind.Ref => "Ref", _ => "?",
    };
    public string Name { get; set; } = "";
    public string Help { get; set; } = "";
    public ushort Psid { get; init; }
    public ushort Hsid { get; init; }
    public ushort Qid { get; init; }
    public ushort VsId { get; init; }
    public ushort VarOff { get; init; }
    public byte? QFlags { get; init; }
    public byte? Flags { get; set; }
    public int FlagsOff { get; init; } = -1;
    public int GrpSize { get; set; }
    public long? G0 { get; set; }
    public long? G1 { get; set; }
    public long? G2 { get; set; }
    public byte? StrMin { get; set; }
    public byte? StrMax { get; set; }
    public int? Fid { get; set; }
    public List<BOpt> Options { get; } = new();
    public List<BDefaultOp> Defaults { get; } = new();
    public ushort? DefaultId { get; set; }
    public long? DefaultVal { get; set; }
    public string VsName { get; set; } = "";
    public Guid? VsGuid { get; set; }
    public List<int> FpCands { get; } = new();
    public int FpMatch { get; set; } = -1;
    public bool FpIsRef { get; set; }
    public int PageId { get; set; }
    public int Access { get; set; }
    public int Failsafe { get; set; }
    public int Optimal { get; set; }
    /// <summary>Parsed <c>$SPF</c> control record when the Setupdata section was parsed (null on the legacy fingerprint path).</summary>
    public SpfControl? Spf { get; set; }
    public bool FpFromSpf { get; set; }
    /// <summary>Full u32 flags at control+0x1C (low byte = <see cref="AccessRaw"/>).</summary>
    public uint AccessFlags { get; set; }
    /// <summary>Raw byte at control+0x1C: bit0 shown, bit3 reset-required, bit5 callback, bit6 default-in-condition;
    /// bits 1/2/4 are the (unproven) access level.</summary>
    public byte AccessRaw { get; set; }
    public bool Shown => (AccessRaw & 0x01) != 0;
    public bool ResetRequired => (AccessRaw & 0x08) != 0;
    public bool Callback => (AccessRaw & 0x20) != 0;
    public bool DefaultInCondition => (AccessRaw & 0x40) != 0;
    public int AccessBits => AccessRaw & 0x16;
    public int AccessOffset => Spf != null ? Spf.Offset + 0x1C : FpMatch + 16;
    public int FailsafeWidth { get; set; } = 1;
    public int OptimalWidth { get; set; } = 1;
    public ulong? FailsafeValue { get; set; }
    public ulong? OptimalValue { get; set; }
    public List<SpfDeclaredDefault> DeclaredDefaults { get; } = new();
    public int SetupType { get; set; }
    public uint? SetupVarStoreId { get; set; }
    public List<BSupp> Supps { get; } = new();
    public BForm? Form { get; set; }

    public int BitWidth => Kind switch
    {
        BKind.CheckBox => 8,
        BKind.Numeric or BKind.OneOf => GrpSize > 0 ? GrpSize * 8 : 8,
        _ => 8,
    };
}

public sealed class BForm
{
    public IfrOp? Op { get; init; }
    public ushort Fid { get; init; }
    public ushort TitleId { get; init; }
    public string Name { get; set; } = "";
    public string FormSetTitle { get; set; } = "";
    public string ModuleName { get; set; } = "";
    public StringPackageRec? BoundStrings { get; set; }
    public Guid? FormSetGuid { get; init; }
    public int ClassValue { get; init; }
    public int PkgOff { get; init; }
    public List<BQ> Questions { get; } = new();
    public List<BSupp> Supps { get; } = new();
    public List<ushort> ReferencedIn { get; } = new();
}

public sealed class VsRec
{
    public ushort Id { get; init; }
    public ushort Size { get; init; }
    public string Name { get; init; } = "";
    public Guid? Guid { get; init; }
    public bool IsEfiVarStore { get; init; }
}

public sealed class BMenuEntry
{
    public int EntryOff { get; init; }
    public ushort FormId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
/// Pure-managed HII/IFR Browser Model supporting SuppressIf (0x0A), GrayOutIf (0x19), DisableIf (0x1E),
/// VarStore (0x24) + VarStoreEfi (0x26), SetupData 54-byte fingerprinting, and AMITSE menu scanning.
/// </summary>
public sealed class BrowserModel
{
    public List<BForm> Forms { get; } = new();
    public List<BSupp> Supps { get; } = new();
    public List<VsRec> VarStores { get; } = new();
    public Dictionary<ushort, VsRec> VarStoreById { get; } = new();
    public List<BQ> AllQuestions { get; } = new();
    public List<BMenuEntry> Menu { get; } = new();
    public int OrphanQuestions { get; set; }
    public List<string> Notes { get; } = new();
    public byte[] SetupBlob { get; set; } = Array.Empty<byte>();
    public IfrOp? LastFormSetOp { get; set; }
    public int FpNull { get; set; }
    public int FpHit { get; set; }
    public int FpMulti { get; set; }
    public int SpfMatched { get; set; }
    public int SpfUnmatched { get; set; }
    public int SpfFitRejected { get; set; }
    public int SpfTypeMismatch { get; set; }

    internal static int DetermineSuppStart(List<IfrOp> ops, int i)
    {
        if (i + 1 >= ops.Count) return -1;
        // A legal condition can be a multi-op expression whose operators leave the scope bit off
        // (`EqIdVal; Not; EqIdValList(scoped); Or; EqIdVal; Or; End`). Derive the splice point from the
        // whole expression range so the inserted End closes the scope after the complete condition and
        // never lands inside it (which would leave expression opcodes at statement level).
        if (CondEval.TryGetConditionRange(ops, i, out _, out int end))
            return end < ops.Count ? ops[end].Offset : -1;

        // No expression ops after the head: keep the single-op fallback.
        var next = ops[i + 1];
        if (!next.ScopeStart)
            return (i + 2 < ops.Count) ? ops[i + 2].Offset : -1;

        int open = 1, ci = i + 2;
        while (open != 0)
        {
            if (ci >= ops.Count) return -1;
            var l = ops[ci];
            if (l.ScopeStart) open++;
            if (l.Code == 0x29 && l.Length == 2 && !l.ScopeStart) open--;
            ci++;
        }
        return (ci < ops.Count) ? ops[ci].Offset : -1;
    }

    public static BrowserModel Build(byte[] setupBlob, IReadOnlyList<FormPackageRec> frms, Func<ushort, string> resolve)
    {
        var m = new BrowserModel { SetupBlob = setupBlob };
        string R(ushort id) { try { return resolve(id); } catch { return ""; } }

        foreach (var pkg in frms)
        {
            // QC D2: the per-module bound package is a preference, not a hard override. Insyde modules
            // frequently ship several string packages and the form's IDs may live in a sibling package;
            // falling back to the global/pool resolver keeps prompts/options/forms named instead of blank.
            Func<ushort, string> pkgResolve = pkg.BoundStrings != null
                ? id => id == 0 ? ""
                    : pkg.BoundStrings.Map.TryGetValue(id, out var st) && !string.IsNullOrWhiteSpace(st) ? st
                    : R(id)
                : R;
            // Keep the AMITSE menu scan anchored on the AMI Setup FormSet (7B59104A); multi-module blobs
            // also contain AMD CBS/AOD/PBS (and other vendor) FormSets whose GUID is not in AMITSE.
            var walker = new PkgWalker(m, pkg, pkgResolve);
            walker.Run();
            if (walker.FormSetOp != null)
            {
                bool isAmiSetupFs = walker.FormSetGuid == UefiGuids.AmiSetupFormSetGuid;
                if (m.LastFormSetOp == null || isAmiSetupFs) m.LastFormSetOp = walker.FormSetOp;
            }
        }

        if (m.Supps.Any(s => s.End < 0))
            m.Notes.Add($"{m.Supps.Count(s => s.End < 0)} conditional scope(s) never closed");
        return m;
    }

    /// <summary>
    /// Returns verified parsed IFR opcode offsets for literal-True conditional scopes
    /// (<c>SuppressIf 0x0A</c> / <c>GrayOutIf 0x19</c> / <c>DisableIf 0x1E</c> followed immediately by
    /// <c>EFI_IFR_TRUE 0x46 0x02</c>) strictly inside parsed HII Form packages — never scanning raw PE32
    /// <c>.text</c>/<c>.rdata</c> bytes (QC HIGH-02).
    /// </summary>
    public List<(int Offset, byte Opcode)> FindLiteralTrueControlScopes()
    {
        var hits = new List<(int Offset, byte Opcode)>();
        var seen = new HashSet<int>();
        var blob = SetupBlob;
        if (blob.Length < 4) return hits;

        foreach (var s in Supps)
        {
            var op = s.Op;
            if (op == null || (op.Code != 0x0A && op.Code != 0x19 && op.Code != 0x1E)) continue;
            if (op.Length != 2 || !op.ScopeStart) continue;
            if (s.Ops == null || s.OpIdx < 0 || s.OpIdx + 1 >= s.Ops.Count) continue;

            var cond = s.Ops[s.OpIdx + 1];
            if (cond.Code != 0x46 || cond.Length != 2 || cond.ScopeStart) continue;
            if (cond.Offset != op.Offset + 2) continue;

            int off = op.Offset;
            if (off < 0 || off + 3 >= blob.Length) continue;
            if (blob[off] != op.Code || blob[off + 1] != 0x82 || blob[off + 2] != 0x46 || blob[off + 3] != 0x02) continue;

            if (seen.Add(off))
                hits.Add((off, op.Code));
        }
        return hits;
    }

    public static List<SpliceEvent> DeriveSplices(BrowserModel m)
    {
        var ev = new List<SpliceEvent>();
        foreach (var s in m.Supps)
        {
            if (s.Suppressed || !s.CanSplice) continue;
            string tag = s.Effect switch
            {
                SetupVisibility.GrayedOut => "ungray",
                SetupVisibility.Disabled => "enable",
                _ => "unsuppress",
            };
            ev.Add(new SpliceEvent { Off = s.Start, Next = new byte[] { 0x29, 0x02 }, Desc = $"{tag} S{s.Index}: insert 2902 @0x{s.Start:X8}" });
            ev.Add(new SpliceEvent { Off = s.End, Prev = new byte[] { 0x29, 0x02 }, Desc = $"{tag} S{s.Index}: delete 2902 @0x{s.End:X8}" });
        }
        return ev;
    }

    /// <summary>
    /// Pairs parsed <c>$SPF</c> Setupdata records to IFR questions by (form-set GUID[/class], IFR opcode offset
    /// counted from the package header), with aptio-sim's ≥90 % fit test over up to 200 questions per form.
    /// A form set whose table does not fit is rejected wholesale (no qid-only matching); filler (type 0) records
    /// are skipped. Replaces the 54-byte fingerprint scan when a real <c>$SPF</c> section is present.
    /// </summary>
    public void ApplySetupData(SpfSetupData sd)
    {
        // form-set index -> ifrOffset -> control (filler type 0 excluded from pairing)
        var byFormSet = new Dictionary<int, Dictionary<int, SpfControl>>();
        foreach (var page in sd.Pages)
        {
            if (!byFormSet.TryGetValue(page.FormSetIndex, out var map))
                byFormSet[page.FormSetIndex] = map = new Dictionary<int, SpfControl>();
            foreach (var c in page.Controls)
            {
                if (c.Type == 0) continue;
                map[c.IfrOffset] = c;
            }
        }

        foreach (var bf in Forms)
        {
            if (bf.FormSetGuid == null) continue;
            var controls = new Dictionary<int, SpfControl>();
            bool any = false;
            for (int i = 0; i < sd.FormSets.Count; i++)
            {
                var fs = sd.FormSets[i];
                if (fs.Guid != bf.FormSetGuid.Value) continue;
                if (sd.Version == SpfSetupData.VersionFramework && fs.ClassValue != (uint)bf.ClassValue) continue;
                if (!byFormSet.TryGetValue(i, out var map)) continue;
                any = true;
                foreach (var kv in map) controls[kv.Key] = kv.Value;
            }
            if (!any) continue;

            int checkedCount = 0, hit = 0;
            foreach (var q in bf.Questions)
            {
                if (q.Op == null) continue;
                checkedCount++;
                if (controls.TryGetValue(q.Op.Offset - bf.PkgOff, out var c) && SameItem(c, q, sd))
                    hit++;
                if (checkedCount >= 200) break;
            }
            if (checkedCount > 0 && hit < checkedCount * 0.9)
            {
                SpfFitRejected++;
                Notes.Add($"setupdata fit rejected for form '{bf.Name}' (0x{bf.Fid:X4}): {hit}/{checkedCount} opcode offsets matched");
                continue;
            }

            foreach (var q in bf.Questions)
            {
                if (q.Op == null) continue;
                if (!controls.TryGetValue(q.Op.Offset - bf.PkgOff, out var c) || !SameItem(c, q, sd))
                {
                    SpfUnmatched++;
                    continue;
                }
                BindSetupControl(q, c, sd);
                SpfMatched++;
            }
        }
        if (SpfTypeMismatch > 0)
            Notes.Add($"{SpfTypeMismatch} setupdata control(s) have a type that disagrees with the IFR question kind");
        if (SpfUnmatched > 0)
            Notes.Add($"{SpfUnmatched} question(s) have no setupdata control at their opcode offset");
    }

    private static bool SameItem(SpfControl c, BQ q, SpfSetupData sd) =>
        sd.Version == SpfSetupData.VersionFramework ? c.PromptId == q.Psid : c.QuestionId == q.Qid;

    private void BindSetupControl(BQ q, SpfControl c, SpfSetupData sd)
    {
        q.Spf = c;
        q.FpMatch = c.Offset;
        q.FpFromSpf = true;
        q.FpIsRef = q.Kind == BKind.Ref;
        q.PageId = c.PageFormId;
        q.SetupType = c.Type;
        q.AccessFlags = c.Flags;
        q.AccessRaw = (byte)(c.Flags & 0xFF);
        q.Access = q.AccessRaw;
        q.FailsafeWidth = c.FailsafeWidth;
        q.OptimalWidth = c.OptimalWidth;
        q.FailsafeValue = c.Failsafe;
        q.OptimalValue = c.Optimal;
        q.Failsafe = c.Failsafe.HasValue ? (int)Math.Min(c.Failsafe.Value, int.MaxValue) : 0;
        q.Optimal = c.Optimal.HasValue ? (int)Math.Min(c.Optimal.Value, int.MaxValue) : 0;
        q.DeclaredDefaults.Clear();
        q.DeclaredDefaults.AddRange(c.Declared);
        if (!SpfSetupData.TypeMatches(c, q.Kind)) SpfTypeMismatch++;

        // Variable table fallback when the IFR form did not declare a store name/GUID for the question.
        if (c.VariableIndex < (uint)sd.Variables.Count)
        {
            var v = sd.Variables[(int)c.VariableIndex];
            if (string.IsNullOrEmpty(q.VsName) && !string.IsNullOrEmpty(v.Name)) q.VsName = v.Name;
            if (q.VsGuid == null && v.Guid != Guid.Empty) q.VsGuid = v.Guid;
            q.SetupVarStoreId = v.VarStoreId;
        }
    }

    /// <summary>
    /// Fingerprints each question against AMI SetupData (FE612B72) 54-byte records:
    /// qid@0(2), pageId@12(2), access@16(1), hsid@20(2), psid@48(2), failsafe@52(1), optimal@53(1).
    /// Legacy fallback only: used for blobs that are not a parseable <c>$SPF</c> section (synthetic images and
    /// atypical old layout); width-aware records require <see cref="ApplySetupData"/>.
    /// </summary>
    public void FingerprintScan(byte[] setupData)
    {
        var anchor = new Dictionary<int, List<BQ>>();
        foreach (var q in AllQuestions)
        {
            int key = q.Qid | (q.Hsid << 16);
            if (!anchor.TryGetValue(key, out var l)) anchor[key] = l = new List<BQ>();
            l.Add(q);
        }
        int n = setupData.Length;
        for (int p = 0; p + 54 <= n; p++)
        {
            int key = setupData[p] | (setupData[p + 1] << 8) | (setupData[p + 20] << 16) | (setupData[p + 21] << 24);
            if (!anchor.TryGetValue(key, out var l)) continue;
            foreach (var q in l)
            {
                if (setupData[p + 48] == (q.Psid & 0xFF) && setupData[p + 49] == (q.Psid >> 8))
                    q.FpCands.Add(p);
            }
        }
        var knownFormIds = new HashSet<int>();
        foreach (var f in Forms) knownFormIds.Add(f.Fid);

        foreach (var q in AllQuestions)
        {
            if (q.FpCands.Count == 0) { FpNull++; continue; }

            int p = q.FpCands[0];
            if (q.FpCands.Count > 1)
            {
                // QC D3: SetupData records are variable-length, so scanning all byte offsets yields coincidental
                // candidates for the same (qid, hsid, psid) anchor. Prefer the candidate whose PageId is the form
                // that owns the question, then one whose PageId is any known form; when neither discriminates the
                // question keeps FpMatch = -1 (the old unique-candidate rule).
                int ownedFid = q.Form?.Fid ?? -1;
                var owned = q.FpCands.Where(c => PageIdOf(setupData, c) == ownedFid).ToList();
                var known = q.FpCands.Where(c => knownFormIds.Contains(PageIdOf(setupData, c))).ToList();
                if (owned.Count == 1) p = owned[0];
                else if (owned.Count == 0 && known.Count == 1) p = known[0];
                else { FpNull++; FpMulti++; continue; }
            }

            q.FpMatch = p;
            q.FpIsRef = q.Kind == BKind.Ref;
            q.PageId = setupData[p + 12] | (setupData[p + 13] << 8);
            q.Access = setupData[p + 16];
            q.AccessRaw = (byte)q.Access;
            q.AccessFlags = q.AccessRaw;
            q.Failsafe = setupData[p + 52];
            q.Optimal = setupData[p + 53];
            q.FailsafeWidth = 1;
            q.OptimalWidth = 1;
            q.FailsafeValue = (ulong)q.Failsafe;
            q.OptimalValue = (ulong)q.Optimal;
            FpHit++;
        }

        static int PageIdOf(byte[] sd, int p) => sd[p + 12] | (sd[p + 13] << 8);
    }

    /// <summary>
    /// Scans AMITSE (B1DA0ADF) for top-level setup menu form-id entries matching the last FormSet GUID Data4.
    /// </summary>
    public void MenuScan(byte[] amitse)
    {
        var fso = LastFormSetOp;
        if (fso == null) { Notes.Add("no FormSet found — menu scan skipped"); return; }
        int po = fso.DataOff;
        if (po < 0 || po + 16 > SetupBlob.Length) return;
        var pat = new byte[8];
        Buffer.BlockCopy(SetupBlob, po + 8, pat, 0, 8);
        int p = 0;
        while (p + 10 <= amitse.Length)
        {
            bool hit = true;
            for (int k = 0; k < 8; k++) if (amitse[p + k] != pat[k]) { hit = false; break; }
            if (hit)
            {
                ushort fid = (ushort)(amitse[p + 8] | (amitse[p + 9] << 8));
                var fo = Forms.FirstOrDefault(x => x.Fid == fid);
                if (fo != null) Menu.Add(new BMenuEntry { EntryOff = p + 8, FormId = fid, Name = fo.Name });
                p += 10;
            }
            else p++;
        }
    }
}

internal enum FrameKind { Plain, Form, ConditionalScope, Numeric, CheckBox, OneOf, String }

internal sealed class ScopeFrame
{
    public readonly FrameKind Kind;
    public readonly BSupp? Supp;
    public ScopeFrame(FrameKind kind, BSupp? supp = null) { Kind = kind; Supp = supp; }
}

internal sealed class PkgWalker
{
    private readonly BrowserModel _m;
    private readonly FormPackageRec _pkg;
    private readonly List<IfrOp> _ops;
    private readonly Func<ushort, string> _r;
    private readonly List<ScopeFrame> _frames = new();
    private readonly List<BSupp> _openSupps = new();
    private readonly Dictionary<ushort, List<ushort>> _refMap = new();
    private readonly Dictionary<ushort, VsRec> _pkgVarStoreById = new();
    private Guid? _curFormSetGuid;
    private string _curFormSetTitle = "";
    private BForm? _curForm;
    private BQ? _curNum, _curCB, _curOne, _curStr;

    public PkgWalker(BrowserModel m, FormPackageRec pkg, Func<ushort, string> r)
    {
        _m = m; _pkg = pkg; _ops = pkg.Ops; _r = r;
    }

    public IfrOp? FormSetOp { get; private set; }
    public Guid? FormSetGuid { get; private set; }

    public void Run()
    {
        for (int idx = 0; idx < _ops.Count; idx++) Walk(_ops[idx], idx);
        if (_frames.Count != 0 || _openSupps.Count != 0)
            _m.Notes.Add($"package 0x{_pkg.Offset:X8}: {_frames.Count} scope(s), {_openSupps.Count} conditional scope(s) left open");
        FillReferencedIn();
    }

    private void Walk(IfrOp op, int idx)
    {
        var f = op.F;
        switch (op.Code)
        {
            case 0x0E: OnFormSet(op, f); break;
            case 0x24: OnVarStore(op, f, isEfi: false); break;
            case 0x26: OnVarStore(op, f, isEfi: true); break;
            case 0x0A when op.Length == 2 && op.ScopeStart: OnConditionalScope(op, idx, SetupVisibility.Suppressed); break;
            case 0x19 when op.Length == 2 && op.ScopeStart: OnConditionalScope(op, idx, SetupVisibility.GrayedOut); break;
            case 0x1E when op.Length == 2 && op.ScopeStart: OnConditionalScope(op, idx, SetupVisibility.Disabled); break;
            case 0x01: OnForm(op, f); break;
            case 0x0F: OnRef(op, f); break;
            case 0x1C: OnQuestion(op, f, BKind.String); break;
            case 0x07: OnQuestion(op, f, BKind.Numeric); break;
            case 0x06: OnQuestion(op, f, BKind.CheckBox); break;
            case 0x05: OnQuestion(op, f, BKind.OneOf); break;
            case 0x09: OnOneOfOption(op, f); break;
            case 0x5B: OnDefault(op, f); break;
            case 0x29 when op.Length == 2: OnEnd(op); break;
            default:
                if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
                break;
        }
    }

    private void OnFormSet(IfrOp op, HiiFields? f)
    {
        if (f?.FormSetGuid != null)
        {
            FormSetOp = op;
            _curFormSetGuid = f.FormSetGuid.ToGuid();
            FormSetGuid = _curFormSetGuid;
        }
        if (f?.FsTitle is ushort fst && fst != 0)
            _curFormSetTitle = ResolveTitle(fst).Trim();
        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
    }

    private void OnVarStore(IfrOp op, HiiFields? f, bool isEfi)
    {
        var rec = new VsRec
        {
            Id = f?.VsId ?? 0,
            Size = f?.VsSize ?? 0,
            Name = f?.VsName ?? "",
            Guid = f?.VsGuid?.ToGuid(),
            IsEfiVarStore = isEfi,
        };
        if (!isEfi) _m.VarStores.Add(rec); // Preserve R11 0x24 store list count
        if (rec.Id != 0)
        {
            if (!_pkgVarStoreById.ContainsKey(rec.Id) || (isEfi && string.IsNullOrEmpty(_pkgVarStoreById[rec.Id].Name) && !string.IsNullOrEmpty(rec.Name)))
                _pkgVarStoreById[rec.Id] = rec;
        }
        if (rec.Id != 0 && !_m.VarStoreById.ContainsKey(rec.Id))
            _m.VarStoreById[rec.Id] = rec;
        else if (rec.Id != 0 && isEfi && string.IsNullOrEmpty(_m.VarStoreById[rec.Id].Name) && !string.IsNullOrEmpty(rec.Name))
            _m.VarStoreById[rec.Id] = rec;

        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
    }

    private void OnConditionalScope(IfrOp op, int idx, SetupVisibility effect)
    {
        var s = new BSupp
        {
            Index = _m.Supps.Count,
            Effect = effect,
            Op = op,
            Start = BrowserModel.DetermineSuppStart(_ops, idx),
            Ops = _ops,
            OpIdx = idx,
            PkgOff = _pkg.Offset,
        };
        _m.Supps.Add(s);
        _frames.Add(new ScopeFrame(FrameKind.ConditionalScope, s));
        _openSupps.Add(s);
    }

    /// <summary>
    /// QC D8: form/formset titles must not be rescued by the global string map when the form's own bound
    /// package deliberately stores an empty slot for the title id — an empty title is a real "blank"
    /// and should fall back to the FormSet title/ModuleName in <see cref="OnForm"/>, not to some other
    /// module's string with the same numeric id (X299 "Built-in EFI Shell" form names).
    /// </summary>
    private string ResolveTitle(ushort id)
    {
        if (id == 0) return "";
        if (_pkg.BoundStrings != null && _pkg.BoundStrings.Map.TryGetValue(id, out var bound))
            return string.IsNullOrWhiteSpace(bound) ? "" : bound;
        return _r(id);
    }

    private void OnForm(IfrOp op, HiiFields? f)
    {
        string rawName = ResolveTitle(f?.TitleStringId ?? 0).Trim();
        if (string.IsNullOrWhiteSpace(rawName))
            rawName = !string.IsNullOrWhiteSpace(_curFormSetTitle) ? _curFormSetTitle : (_pkg.ModuleName ?? "");

        _curForm = new BForm
        {
            Op = op,
            Fid = f?.FormId ?? 0,
            TitleId = f?.TitleStringId ?? 0,
            Name = rawName,
            FormSetTitle = _curFormSetTitle,
            ModuleName = _pkg.ModuleName ?? "",
            BoundStrings = _pkg.BoundStrings,
            FormSetGuid = _curFormSetGuid,
            PkgOff = _pkg.Offset,
        };
        foreach (var fr in _frames)
            if (fr.Kind == FrameKind.ConditionalScope && fr.Supp != null)
                _curForm.Supps.Add(fr.Supp);
        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Form));
    }

    private void OnRef(IfrOp op, HiiFields? f)
    {
        var q = NewQuestion(op, f, BKind.Ref);
        q.Fid = f?.RefFid;
        q.Form = _curForm;
        AttachSupps(q);
        if (_curForm != null) _curForm.Questions.Add(q); else _m.OrphanQuestions++;
        if (q.Fid is int tf)
        {
            if (!_refMap.TryGetValue((ushort)tf, out var l)) _refMap[(ushort)tf] = l = new List<ushort>();
            if (_curForm != null) l.Add(_curForm.Fid);
        }
        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
    }

    private void OnQuestion(IfrOp op, HiiFields? f, BKind kind)
    {
        var q = NewQuestion(op, f, kind);
        switch (kind)
        {
            case BKind.String:
                _curStr = q; q.StrMin = f?.StrMinSize; q.StrMax = f?.StrMaxSize; break;
            case BKind.Numeric:
                _curNum = q; q.G0 = f?.G0; q.G1 = f?.G1; q.G2 = f?.G2; q.GrpSize = f?.GrpSize ?? 0; break;
            case BKind.CheckBox:
                _curCB = q; break;
            case BKind.OneOf:
                _curOne = q; q.G0 = f?.G0; q.G1 = f?.G1; q.G2 = f?.G2; q.GrpSize = f?.GrpSize ?? 0; break;
        }
        AttachSupps(q);
        if (op.ScopeStart) _frames.Add(new ScopeFrame(KindToFrame(kind)));
    }

    private void OnOneOfOption(IfrOp op, HiiFields? f)
    {
        var top = TopTypedFrame();
        if (top != null && (top.Kind == FrameKind.OneOf || top.Kind == FrameKind.ConditionalScope))
        {
            if (_curOne != null)
            {
                var tag = f?.TvTag;
                int vsz = tag is null ? 0 : TvValueSize(tag.Value);
                int voff = (vsz > 0 && op.HasData && op.DataLen >= vsz) ? op.DataOff + op.DataLen - vsz : -1;
                int flagsOff = op.HasData && op.DataLen >= 3 ? op.DataOff + 2 : -1;
                _curOne.Options.Add(new BOpt
                {
                    Op = op,
                    StrId = f?.OptionStringId ?? 0,
                    Text = _r(f?.OptionStringId ?? 0),
                    Value = TvValueToLong(f?.TvValue),
                    TvTag = tag,
                    Flags = f?.Flags ?? 0,
                    FlagsOff = flagsOff,
                    ValOff = voff,
                    ValSize = vsz,
                });
            }
        }
        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
    }

    private void OnDefault(IfrOp op, HiiFields? f)
    {
        var top = TopTypedFrame();
        if (top != null)
        {
            var target = top.Kind switch
            {
                FrameKind.Numeric => _curNum,
                FrameKind.CheckBox => _curCB,
                FrameKind.OneOf => _curOne,
                _ => null,
            };
            if (target != null && f != null)
            {
                long? val = TvValueToLong(f.TvValue);
                int vsz = f.TvTag is byte tag ? TvValueSize(tag) : 0;
                int voff = (vsz > 0 && op.HasData && op.DataLen >= vsz) ? op.DataOff + op.DataLen - vsz : -1;
                target.DefaultId = f.ResetDefaultId;
                target.DefaultVal = val;
                target.Defaults.Add(new BDefaultOp
                {
                    DefaultId = f.ResetDefaultId ?? 0,
                    Value = val,
                    ValOff = voff,
                    ValSize = vsz,
                });
            }
        }
        if (op.ScopeStart) _frames.Add(new ScopeFrame(FrameKind.Plain));
    }

    private void OnEnd(IfrOp op)
    {
        if (op.ScopeStart || _frames.Count == 0) return;
        var top = _frames[^1];
        _frames.RemoveAt(_frames.Count - 1);
        switch (top.Kind)
        {
            case FrameKind.Plain: break;
            case FrameKind.Form: if (_curForm != null) _m.Forms.Add(_curForm); break;
            case FrameKind.Numeric: FlushQuestion(_curNum); break;
            case FrameKind.CheckBox: FlushQuestion(_curCB); break;
            case FrameKind.OneOf: FlushQuestion(_curOne); break;
            case FrameKind.String: FlushQuestion(_curStr); break;
            case FrameKind.ConditionalScope:
                if (_openSupps.Count > 0)
                {
                    var s = _openSupps[^1];
                    _openSupps.RemoveAt(_openSupps.Count - 1);
                    s.End = op.Offset;
                }
                break;
        }
    }

    private void FlushQuestion(BQ? q)
    {
        if (_curForm != null && q != null) _curForm.Questions.Add(q); else _m.OrphanQuestions++;
    }

    private void AttachSupps(BQ q)
    {
        q.Form = _curForm;
        foreach (var fr in _frames)
            if (fr.Kind == FrameKind.ConditionalScope && fr.Supp != null)
            {
                q.Supps.Add(fr.Supp);
                fr.Supp.Questions.Add(q);
            }
    }

    private ScopeFrame? TopTypedFrame()
    {
        for (int k = _frames.Count - 1; k >= 0; k--)
            if (_frames[k].Kind != FrameKind.Plain) return _frames[k];
        return null;
    }

    private void FillReferencedIn()
    {
        foreach (var kv in _refMap)
            foreach (var src in kv.Value)
                foreach (var fo in _m.Forms)
                    if (fo.PkgOff == _pkg.Offset && fo.Fid == kv.Key && !fo.ReferencedIn.Contains(src)) fo.ReferencedIn.Add(src);
    }

    private BQ NewQuestion(IfrOp op, HiiFields? f, BKind kind)
    {
        int flagsOff = (kind is BKind.OneOf or BKind.CheckBox or BKind.Numeric) && op.HasData && op.DataLen >= 12
            ? op.DataOff + 11 : -1;

        var q = new BQ
        {
            Op = op,
            Kind = kind,
            Name = _r(f?.Psid ?? 0),
            Help = _r(f?.Hsid ?? 0),
            Psid = f?.Psid ?? 0,
            Hsid = f?.Hsid ?? 0,
            Qid = f?.Qid ?? 0,
            VsId = f?.Vsid ?? 0,
            VarOff = f?.Vsin ?? 0,
            QFlags = f?.QFlags,
            Flags = f?.Flags,
            FlagsOff = flagsOff,
        };
        if (_pkgVarStoreById.TryGetValue(q.VsId, out var vs) || _m.VarStoreById.TryGetValue(q.VsId, out vs))
        {
            q.VsName = vs.Name;
            q.VsGuid = vs.Guid;
        }
        _m.AllQuestions.Add(q);
        return q;
    }

    private static FrameKind KindToFrame(BKind kind) => kind switch
    {
        BKind.String => FrameKind.String,
        BKind.Numeric => FrameKind.Numeric,
        BKind.CheckBox => FrameKind.CheckBox,
        BKind.OneOf => FrameKind.OneOf,
        _ => FrameKind.Plain,
    };

    private static int TvValueSize(byte tag) => tag switch
    {
        0x00 => 1, 0x01 => 2, 0x02 => 4, 0x03 => 8, 0x04 => 1,
        0x05 => 3, 0x06 => 3, 0x07 => 2, 0x0A => 2, _ => 0,
    };

    private static long? TvValueToLong(object? v) => v switch
    {
        byte b => b, ushort u => u, uint u => u, ulong u => (long)Math.Min(u, long.MaxValue),
        bool bb => bb ? 1 : 0, _ => null,
    };
}
