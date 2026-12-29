using System.Text;

namespace BiosStudio.Engines.Uefi.Hii;

public struct StrLoc
{
    public int TextOff;
    public int AllocLen;
    public bool Ucs2;
}

public static class HiiStrings
{
    /// <summary>
    /// AMI's internal languages are named <c>x-…</c> (they hold internal names, not screen text). They stay
    /// readable — a board that ships only an internal table still needs its prompts — but they lose every
    /// preference against a real language (FE-12).
    /// </summary>
    public static bool IsInternalLanguage(string? language)
        => !string.IsNullOrEmpty(language) && language!.StartsWith("x-", StringComparison.OrdinalIgnoreCase);

    public static uint LeU32(byte[] b, int p) =>
        (uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24));

    public static bool TryStringCandidate(byte[] b, int i, int end, out int len)
    {
        len = 0;
        if (i < 0 || i + 8 > end) return false;
        uint raw = LeU32(b, i);
        int l = (int)(raw & 0x00FFFFFFu);
        if (l <= 0x38) return false;
        if ((raw & 0xFF000000u) != 0x04000000u) return false;
        if (LeU32(b, i + 4) != 0x34u) return false;
        if (i + l > end) return false;
        if (b[i + l - 2] != 0x00 || b[i + l - 1] != 0x00) return false;
        len = l;
        return true;
    }

    public static bool TryParseStringPackage(byte[] b, int off, int len,
        out string language, out int dataOff, out int dataEnd)
    {
        language = ""; dataOff = 0; dataEnd = 0;
        if (off + 8 > b.Length) return false;
        if (LeU32(b, off + 4) != 0x34u) return false;
        dataOff = off + 4 + 48;
        dataEnd = off + len;
        if (dataOff > dataEnd) return false;
        language = Encoding.UTF8.GetString(b, off + 46, 5);
        return true;
    }

    public struct SibtBlock
    {
        public byte Type;
        public int Len;
        public bool HasData;
        public int DataOff;
        public int DataLen;
        public int Pos;
        public List<(int TextOff, int Len)>? Strs;
    }

    public static bool TryScsuLen(byte[] b, int start, int end, out int len)
    {
        int k = start;
        while (k < end && b[k] != 0) k++;
        if (k >= end) { len = 0; return false; }
        len = k - start + 1;
        return true;
    }

    public static bool TryUcs2Len(byte[] b, int start, int end, out int chars)
    {
        int q = start;
        while (q + 2 <= end)
        {
            if (b[q] == 0 && b[q + 1] == 0)
            {
                chars = (q - start) / 2 + 1;
                return true;
            }
            q += 2;
        }
        chars = 0;
        return false;
    }

    public static bool TrySibtBlock(byte[] b, int pos, int end, out SibtBlock blk)
    {
        blk = default;
        if (pos + 1 > end) return false;
        byte typ = b[pos];
        int q = pos + 1;
        int len;
        switch (typ)
        {
            case 0x00: len = 0; break;
            case 0x10:
                if (!TryScsuLen(b, q, end, out len)) return false;
                break;
            case 0x11:
                if (!TryScsuLen(b, q + 1, end, out len)) return false;
                break;
            case 0x12:
            {
                if (q + 2 > end) return false;
                int cnt = b[q] | (b[q + 1] << 8);
                int p2 = q + 2, sum = 0;
                for (int k = 0; k < cnt; k++)
                {
                    if (!TryScsuLen(b, p2, end, out int l2)) return false;
                    sum += l2; p2 += l2;
                }
                len = sum;
                break;
            }
            case 0x13: return false;
            case 0x14:
                if (!TryUcs2Len(b, q, end, out int c14)) return false;
                len = c14 * 2;
                break;
            case 0x15:
                if (!TryUcs2Len(b, q + 1, end, out int c15)) return false;
                len = c15 * 2;
                break;
            case 0x16:
            {
                if (q + 2 > end) return false;
                int cnt = b[q] | (b[q + 1] << 8);
                int p2 = q + 2, sum = 2;
                for (int k = 0; k < cnt; k++)
                {
                    if (!TryUcs2Len(b, p2, end, out int l2)) return false;
                    sum += l2 * 2; p2 += l2 * 2;
                }
                len = sum;
                break;
            }
            case 0x17:
            {
                if (q + 3 > end) return false;
                int cnt = b[q + 1] | (b[q + 2] << 8);
                int p2 = q + 3, sum = 3;
                for (int k = 0; k < cnt; k++)
                {
                    if (!TryUcs2Len(b, p2, end, out int l2)) return false;
                    sum += l2 * 2; p2 += l2 * 2;
                }
                len = sum;
                break;
            }
            case 0x20: case 0x21: len = 2; break;
            case 0x22: len = 1; break;
            case 0x30:
                if (q + 2 > end) return false;
                len = b[q + 1];
                break;
            case 0x31:
                if (q + 3 > end) return false;
                len = b[q + 1] | (b[q + 2] << 8);
                break;
            case 0x32:
                if (q + 5 > end) return false;
                len = b[q + 1] | (b[q + 2] << 8) | (b[q + 3] << 16) | (b[q + 4] << 24);
                break;
            default: return false;
        }
        if (len < 0) return false;
        if (len > 0 && q + len > end) return false;
        blk.Type = typ;
        blk.Len = len;
        blk.Pos = pos;
        blk.Strs = null;
        if (len > 0) { blk.HasData = true; blk.DataOff = q; blk.DataLen = len; }
        return true;
    }

    public static bool RefreshPackage(byte[] b, int off, int len,
        out string language, out List<SibtBlock> blocks,
        out Dictionary<ushort, string> map, out Dictionary<ushort, StrLoc> locs, out int parseEnd)
    {
        map = new Dictionary<ushort, string>();
        var m = BuildMapEx(b, off, len, out language, out blocks, out locs, out parseEnd);
        if (m == null) return false;
        map = m;
        return true;
    }

    public static List<SibtBlock>? TrySibtBlocks(byte[] b, int start, int end, out int stop)
    {
        var blocks = new List<SibtBlock>();
        int p = start;
        while (TrySibtBlock(b, p, end, out SibtBlock blk))
        {
            blocks.Add(blk);
            p += 1 + blk.Len;
        }
        stop = p;
        return blocks.Count > 0 ? blocks : null;
    }

    public static Dictionary<ushort, string>? BuildMapEx(byte[] b, int off, int len,
        out string language, out List<SibtBlock> blocks, out Dictionary<ushort, StrLoc> locs, out int parseEnd)
    {
        language = ""; blocks = new List<SibtBlock>(); locs = new(); parseEnd = 0;
        if (!TryParseStringPackage(b, off, len, out language, out int dataOff, out int dataEnd))
            return null;
        var sb = TrySibtBlocks(b, dataOff, dataEnd, out int stop);
        if (sb == null) return null;
        blocks = sb;
        parseEnd = stop;

        var map = new Dictionary<ushort, string> { [0] = "" };
        ushort idx = 1;
        for (int bi = 0; bi < blocks.Count; bi++)
        {
            var blk = blocks[bi];
            switch (blk.Type)
            {
                case 0x00: break;
                case 0x10:
                    if (blk.HasData && TryEnumSlotsScsu(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl10))
                    { RecordSlots(map, ref idx, locs, b, sl10, false); blocks[bi] = WithStrs(blk, sl10); }
                    break;
                case 0x11:
                    if (blk.HasData && TryEnumSlotsScsu(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl11))
                    { RecordSlots(map, ref idx, locs, b, sl11, false); blocks[bi] = WithStrs(blk, sl11); }
                    break;
                case 0x12:
                    if (blk.HasData && TryEnumSlotsMultiScsu(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl12))
                    { RecordSlots(map, ref idx, locs, b, sl12, false); blocks[bi] = WithStrs(blk, sl12); }
                    break;
                case 0x14:
                    if (blk.HasData && TryEnumSlotsUcs2(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl14))
                    { RecordSlots(map, ref idx, locs, b, sl14, true); blocks[bi] = WithStrs(blk, sl14); }
                    break;
                case 0x15:
                    if (blk.HasData && (blk.DataLen - 1) % 2 == 0 && blk.DataLen >= 3 &&
                        TryEnumSlotsUcs2(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl15))
                    { RecordSlots(map, ref idx, locs, b, sl15, true); blocks[bi] = WithStrs(blk, sl15); }
                    break;
                case 0x16:
                    if (blk.HasData && TryEnumSlotsMultiUcs2(b, blk.DataOff, blk.DataOff + blk.DataLen, out var sl16))
                    { RecordSlots(map, ref idx, locs, b, sl16, true); blocks[bi] = WithStrs(blk, sl16); }
                    break;
                case 0x17:
                    if (blk.HasData && blk.DataLen >= 3 &&
                        TryEnumSlotsMultiUcs2(b, blk.DataOff + 1, blk.DataOff + blk.DataLen, out var sl17))
                    { RecordSlots(map, ref idx, locs, b, sl17, true); blocks[bi] = WithStrs(blk, sl17); }
                    break;
                case 0x20: idx++; break;
                case 0x21:
                    if (blk.HasData)
                        idx = (ushort)(idx + (blk.DataLen >= 2 ? (b[blk.DataOff] | (b[blk.DataOff + 1] << 8)) : 0));
                    break;
                case 0x22:
                    if (blk.HasData)
                        idx = (ushort)(idx + (b[blk.DataOff] & 0xFF));
                    break;
            }
        }
        return map;
    }

    private static SibtBlock WithStrs(SibtBlock blk, List<(int, int)> slots) { blk.Strs = slots; return blk; }

    private static void RecordSlots(Dictionary<ushort, string> map, ref ushort idx, Dictionary<ushort, StrLoc> locs,
        byte[] b, List<(int TextOff, int Len)> slots, bool ucs2)
    {
        foreach (var (to, tl) in slots)
        {
            map[idx] = ucs2
                ? Encoding.Unicode.GetString(b, to, tl - 2)
                : Encoding.UTF8.GetString(b, to, tl - 1);
            locs[idx] = new StrLoc { TextOff = to, AllocLen = tl, Ucs2 = ucs2 };
            idx++;
        }
    }

    public static bool TryEnumSlotsScsu(byte[] b, int start, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        int p = start;
        while (true)
        {
            if (!TryScsuLen(b, p, end, out int l)) return false;
            slots.Add((p, l));
            p += l;
            if (p >= end) return true;
        }
    }

    public static bool TryEnumSlotsUcs2(byte[] b, int start, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        int p = start;
        while (true)
        {
            if ((end - p) < 2 || (end - p) % 2 != 0) return false;
            if (!TryUcs2Len(b, p, end, out int chars)) return false;
            slots.Add((p, chars * 2));
            p += chars * 2;
            if (p >= end) return true;
        }
    }

    public static bool TryEnumSlotsMultiUcs2(byte[] b, int windowStart, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        if (windowStart + 2 > end) return false;
        int cnt = b[windowStart] | (b[windowStart + 1] << 8);
        int p = windowStart + 2;
        for (int k = 0; k < cnt; k++)
        {
            if ((end - p) < 2 || (end - p) % 2 != 0) return false;
            if (!TryUcs2Len(b, p, end, out int chars)) return false;
            slots.Add((p, chars * 2));
            p += chars * 2;
        }
        return true;
    }

    public static bool TryEnumSlotsMultiScsu(byte[] b, int windowStart, int end, out List<(int, int)> slots)
    {
        slots = new List<(int, int)>();
        if (windowStart + 2 > end) return false;
        int cnt = b[windowStart] | (b[windowStart + 1] << 8);
        int p = windowStart + 2;
        for (int k = 0; k < cnt; k++)
        {
            if (!TryScsuLen(b, p, end, out int l)) return false;
            slots.Add((p, l));
            p += l;
        }
        return true;
    }
}

public sealed class StringPackageRec
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public string Language { get; set; } = "";
    public Dictionary<ushort, string> Map { get; set; } = new();
    public List<HiiStrings.SibtBlock> Blocks { get; set; } = new();
    public Dictionary<ushort, StrLoc> Locs { get; set; } = new();
    public int ParseEnd { get; set; }

    public bool Refresh(byte[] blob)
    {
        if (!HiiStrings.RefreshPackage(blob, Offset, Length,
                out string lang, out var blocks, out var map, out var locs, out int parseEnd))
            return false;
        Language = lang; Blocks = blocks; Map = map; Locs = locs; ParseEnd = parseEnd;
        return true;
    }
}

public sealed class FormPackageRec
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public List<ushort> Ids { get; init; } = new();
    public List<IfrOp> Ops { get; init; } = new();
    public string? ModuleName { get; set; }
    public StringPackageRec? BoundStrings { get; set; }
    public ushort MinId => Ids.Count > 0 ? Ids[0] : (ushort)0;
    public ushort MaxId => Ids.Count > 0 ? Ids[^1] : (ushort)0;
    public int UsedStrings => Ids.Count;
}

public static class HiiScan
{
    public static bool TryFormCandidate(byte[] b, int i, int end, out int len)
    {
        len = 0;
        if (i + 5 > end) return false;
        uint raw = HiiStrings.LeU32(b, i);
        int l = (int)(raw & 0x00FFFFFFu);
        if (l <= 4) return false;
        if ((raw & 0xFF000000u) != 0x02000000u) return false;
        if (b[i + 4] != 0x0E) return false;
        if (i + l > end) return false;
        if ((ushort)(b[i + l - 2] | (b[i + l - 1] << 8)) != 0x0229) return false;
        len = l;
        return true;
    }

    public static List<StringPackageRec> ScanStrings(byte[] blob) => ScanStrings(blob, 0, blob.Length);

    public static List<StringPackageRec> ScanStrings(byte[] blob, int start, int end)
    {
        var res = new List<StringPackageRec>();
        int lo = Math.Max(0, start);
        int hi = Math.Min(blob.Length, end);
        int i = lo;
        while (i < hi)
        {
            StringPackageRec? rec = null;
            if (HiiStrings.TryStringCandidate(blob, i, hi, out int len))
            {
                var map = HiiStrings.BuildMapEx(blob, i, len, out string lang, out var blocks, out var locs, out int parseEnd);
                if (map != null)
                    rec = new StringPackageRec { Offset = i, Length = len, Language = lang, Map = map, Blocks = blocks, Locs = locs, ParseEnd = parseEnd };
            }
            if (rec != null) { res.Add(rec); i += rec.Length; }
            else i += 1;
        }
        // FE-12: internal "x-" language packages sort behind every real language (stable: offset order is
        // kept inside each group, so resolvers that take "the first hit" prefer en-*/real tables).
        if (res.Count > 1 && res.Any(sp => HiiStrings.IsInternalLanguage(sp.Language)))
            res = res.OrderBy(sp => HiiStrings.IsInternalLanguage(sp.Language) ? 1 : 0).ToList();
        return res;
    }

    public static List<FormPackageRec> ScanForms(byte[] blob) => ScanForms(blob, 0, blob.Length);

    public static List<FormPackageRec> ScanForms(byte[] blob, int start, int end)
    {
        var res = new List<FormPackageRec>();
        int lo = Math.Max(0, start);
        int hi = Math.Min(blob.Length, end);
        int i = lo;
        while (i < hi)
        {
            FormPackageRec? rec = null;
            if (TryFormCandidate(blob, i, hi, out int len))
            {
                List<IfrOp>? ops = null;
                try { ops = IfrOps.ParseOperations(blob, i + 4, i + len); }
                catch (IfrParseFail) { ops = null; }

                // QC D13 (MSI B850 / Setup=0 forms): a real form package's IFR op stream consumes the declared
                // package length (≤3 bytes of trailing alignment padding tolerated) and holds more than one op.
                // A PE32 code blob whose first bytes happen to look like a package header (len24 | type 0x02,
                // 0x0E next) parses to a single op and stops — accepting it AND skipping ahead by its bogus
                // length swallowed the genuine FormSet that followed in the same module.
                bool complete = false;
                if (ops != null && ops.Count > 1)
                {
                    int lastEnd = ops[^1].Offset + ops[^1].Length;
                    complete = lastEnd >= i + len - 3;
                }
                if (ops != null && complete)
                {
                    var ids = new List<ushort>();
                    foreach (var op in ops)
                    {
                        IfrParsers.TryParseFields(blob, op);
                        CollectIds(op, ids);
                    }
                    ids.Sort();
                    var ded = new List<ushort>();
                    foreach (var id in ids)
                        if (ded.Count == 0 || ded[^1] != id) ded.Add(id);
                    if (ded.Count > 0)
                        rec = new FormPackageRec { Offset = i, Length = len, Ids = ded, Ops = ops };
                }
            }
            if (rec != null) { res.Add(rec); i += rec.Length; }
            else i += 1;
        }
        return res;
    }

    /// <summary>
    /// Selects the best matching <see cref="StringPackageRec"/> for a <see cref="FormPackageRec"/> within
    /// the same FFS module: prefers en-US (then any English), prefers packages that actually contain the form's MinId or MaxId string,
    /// and tie-breaks by nearest edge-to-edge byte gap (preferring a string package preceding the form package).
    /// </summary>
    public static StringPackageRec? BindBestStringPackage(FormPackageRec fp, IReadOnlyList<StringPackageRec> moduleStrings)
    {
        if (moduleStrings.Count == 0) return null;
        static int EdgeGap(StringPackageRec sp, FormPackageRec fp)
        {
            if (sp.Offset + sp.Length <= fp.Offset) return fp.Offset - (sp.Offset + sp.Length);
            if (fp.Offset + fp.Length <= sp.Offset) return sp.Offset - (fp.Offset + fp.Length);
            return 0;
        }
        // QC D2: ID containment must be the PRIMARY key (a shell/locale package sorted first by language
        // used to win even when it contained none of the form's strings, blanking every prompt). Language
        // preference is the tie-break, then edge-to-edge proximity / package-precedes-form.
        static bool ContainsId(StringPackageRec sp, ushort id) => id != 0 && sp.Map.ContainsKey(id);
        // FE-12: ASUS XI / B550 ship a small extra table (4 texts) in front of the real one. A package
        // holding under 8 % of the form's highest string id is such a stub — it only wins when nothing
        // bigger contains the form's ids.
        static bool TinyTable(StringPackageRec sp, FormPackageRec fp)
            => fp.MaxId >= 50 && sp.Map.Count > 0 && sp.Map.Count < fp.MaxId * 0.08;
        static int Coverage(StringPackageRec sp, FormPackageRec fp)
        {
            int c = 0;
            foreach (var id in fp.Ids) if (id != 0 && sp.Map.ContainsKey(id)) c++;
            return c;
        }
        return moduleStrings
            .OrderBy(sp => ContainsId(sp, fp.MinId) || ContainsId(sp, fp.MaxId) ? 0 : 1)
            .ThenBy(sp => HiiStrings.IsInternalLanguage(sp.Language) ? 1 : 0)
            .ThenBy(sp => TinyTable(sp, fp) ? 1 : 0)
            .ThenBy(sp => sp.Language.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? 0
                        : sp.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenByDescending(sp => Coverage(sp, fp))
            .ThenBy(sp => EdgeGap(sp, fp))
            .ThenBy(sp => sp.Offset <= fp.Offset ? 0 : 1)
            .FirstOrDefault();
    }

    private static void CollectIds(IfrOp op, List<ushort> ids)
    {
        HiiFields? f = op.F;
        if (f == null) return;
        switch (op.Code)
        {
            case 0x01: if (f.TitleStringId != null) ids.Add(f.TitleStringId.Value); break;
            case 0x02:
                if (f.SubtitlePrompt != null) ids.Add(f.SubtitlePrompt.Value);
                if (f.SubtitleHelp != null) ids.Add(f.SubtitleHelp.Value);
                break;
            case 0x03:
                if (f.TextPrompt != null) ids.Add(f.TextPrompt.Value);
                if (f.TextHelp != null) ids.Add(f.TextHelp.Value);
                if (f.TextId != null) ids.Add(f.TextId.Value);
                break;
            case 0x05: case 0x06: case 0x07: case 0x08: case 0x0F:
            case 0x1A: case 0x1B: case 0x1C: case 0x23:
                if (f.Psid != null) ids.Add(f.Psid.Value);
                if (f.Hsid != null) ids.Add(f.Hsid.Value);
                break;
            case 0x09:
                if (f.OptionStringId != null) ids.Add(f.OptionStringId.Value);
                if ((f.TvTag == 0x07 || f.TvTag == 0x0A) && f.TvValue is ushort sv) ids.Add(sv);
                break;
            case 0x0C:
                if (f.Prompt != null) ids.Add(f.Prompt.Value);
                if (f.Help != null) ids.Add(f.Help.Value);
                if (f.ConfigStringId != null) ids.Add(f.ConfigStringId.Value);
                break;
            case 0x0D:
                if (f.Prompt != null) ids.Add(f.Prompt.Value);
                if (f.Help != null) ids.Add(f.Help.Value);
                break;
            case 0x0E:
                if (f.FsTitle != null) ids.Add(f.FsTitle.Value);
                if (f.FsHelp != null) ids.Add(f.FsHelp.Value);
                break;
            case 0x10: case 0x11: if (f.ErrorStringId != null) ids.Add(f.ErrorStringId.Value); break;
            case 0x27: if (f.VsDevicePathId != null) ids.Add(f.VsDevicePathId.Value); break;
            case 0x4E: if (f.U16Val != null) ids.Add(f.U16Val.Value); break;
            case 0x51: if (f.RefDpid != null) ids.Add(f.RefDpid.Value); break;
            case 0x5B: if ((f.TvTag == 0x07 || f.TvTag == 0x0A) && f.TvValue is ushort dv) ids.Add(dv); break;
            case 0x5C: if (f.U16Val != null) ids.Add(f.U16Val.Value); break;
            case 0x5D:
                if (f.FmMethods != null) foreach (var m in f.FmMethods) ids.Add(m.TitleId);
                break;
            case 0x5F: CollectGuidIds(f, ids); break;
            case 0x63: if (f.WarnStringId != null) ids.Add(f.WarnStringId.Value); break;
        }
    }

    private static void CollectGuidIds(HiiFields f, List<ushort> ids)
    {
        var g = f.GuidOpGuid;
        if (g == null || f.GuidRest == null) return;
        if (g.IsTiano)
        {
            if (f.GuidRest.Length >= 1 && f.GuidExt == 0x01 && f.EdkRest != null && f.EdkRest.Length >= 5)
                ids.Add((ushort)(f.EdkRest[0] | (f.EdkRest[1] << 8)));
        }
        else if (g.IsFramework)
        {
            if (f.GuidRest.Length >= 3 && f.GuidExt == 0x01 && f.EdkRest != null && f.EdkRest.Length == 4)
                ids.Add((ushort)(f.EdkRest[3] * 100 + f.EdkRest[2]));
        }
    }
}

public static class StrRename
{
    public sealed class Plan
    {
        public bool Compact { get; set; }
        public int Off { get; set; }
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
        public string OldText { get; set; } = "";
        public string NewDisplay { get; set; } = "";
        public int NewSlotLen { get; set; }
        public string Detail { get; set; } = "";
    }

    public static byte[] Encode(string s, bool ucs2) =>
        ucs2 ? Encoding.Unicode.GetBytes(s) : Encoding.UTF8.GetBytes(s);

    public static bool TryPlan(byte[] blob, StringPackageRec pkg, ushort id, string text, out Plan plan)
    {
        plan = new Plan();
        text = (text ?? "").TrimEnd();
        if (text.Contains('\0')) { plan.Detail = "text contains NUL"; return false; }
        if (!pkg.Locs.TryGetValue(id, out var loc))
        {
            plan.Detail = id == 0
                ? "string id 0 is the empty-string placeholder"
                : $"string id 0x{id:X4} has no editable SIBT location";
            return false;
        }
        plan.OldText = loc.Ucs2
            ? Encoding.Unicode.GetString(blob, loc.TextOff, Math.Max(0, loc.AllocLen - 2))
            : Encoding.UTF8.GetString(blob, loc.TextOff, Math.Max(0, loc.AllocLen - 1));

        byte[] enc = Encode(text, loc.Ucs2);
        int term = loc.Ucs2 ? 2 : 1;

        // Mode A: exact-length slot rewrite (space padded)
        if (enc.Length + term <= loc.AllocLen)
        {
            int slot = loc.AllocLen;
            byte[] nb = new byte[slot];
            Buffer.BlockCopy(enc, 0, nb, 0, enc.Length);
            if (loc.Ucs2)
                for (int i = enc.Length; i < slot - term; i += 2) { nb[i] = 0x20; nb[i + 1] = 0; }
            else
                for (int i = enc.Length; i < slot - term; i++) nb[i] = 0x20;
            for (int i = slot - term; i < slot; i++) nb[i] = 0;
            plan.Off = loc.TextOff;
            plan.Bytes = nb;
            plan.NewSlotLen = slot;
            plan.NewDisplay = loc.Ucs2
                ? Encoding.Unicode.GetString(nb, 0, slot - 2)
                : Encoding.UTF8.GetString(nb, 0, slot - 1);
            plan.Detail = $"slot rewrite @0x{loc.TextOff:X8}: {loc.AllocLen} B slot, space-padded";
            return true;
        }

        // Mode B: compact the package's SIBT region into invisible tail
        int dataOff = pkg.Offset + 52, dataEnd = pkg.Offset + pkg.Length;
        int tail = dataEnd - pkg.ParseEnd;
        int delta = (enc.Length + term) - loc.AllocLen;
        if (delta > tail)
        {
            plan.Detail = $"new name needs +{delta} B; compaction budget is only {tail} B";
            return false;
        }

        HiiStrings.SibtBlock eb = default;
        int eslot = -1;
        bool found = false;
        foreach (var blk in pkg.Blocks)
        {
            if (blk.Strs == null) continue;
            for (int k = 0; k < blk.Strs.Count; k++)
                if (blk.Strs[k].TextOff == loc.TextOff) { eb = blk; eslot = k; found = true; break; }
            if (found) break;
        }
        if (!found) { plan.Detail = "no block owns this string location"; return false; }

        int newSlotLen = enc.Length + term;
        using var ms = new MemoryStream(dataEnd - dataOff + newSlotLen);
        foreach (var blk in pkg.Blocks)
        {
            if (blk.Pos != eb.Pos)
            {
                ms.Write(blob, blk.Pos, 1 + blk.Len);
                continue;
            }
            switch (blk.Type)
            {
                case 0x10: case 0x14:
                    ms.WriteByte(blk.Type);
                    ms.Write(enc, 0, enc.Length);
                    for (int i = 0; i < term; i++) ms.WriteByte(0);
                    break;
                case 0x11: case 0x15:
                    ms.WriteByte(blk.Type);
                    ms.WriteByte(blob[blk.DataOff]);
                    ms.Write(enc, 0, enc.Length);
                    for (int i = enc.Length; i < newSlotLen; i++) ms.WriteByte(0);
                    break;
                case 0x12: case 0x16: case 0x17:
                {
                    int fontSkip = blk.Type == 0x17 ? 1 : 0;
                    ms.WriteByte(blk.Type);
                    if (fontSkip > 0) ms.Write(blob, blk.DataOff, 1);
                    ms.Write(blob, blk.DataOff + fontSkip, 2);
                    var slots = blk.Strs ?? new List<(int, int)>();
                    for (int k = 0; k < slots.Count; k++)
                    {
                        if (k == eslot)
                        {
                            ms.Write(enc, 0, enc.Length);
                            for (int i = enc.Length; i < newSlotLen; i++) ms.WriteByte(0);
                        }
                        else ms.Write(blob, slots[k].TextOff, slots[k].Len);
                    }
                    break;
                }
                default:
                    ms.Write(blob, blk.Pos, 1 + blk.Len);
                    break;
            }
        }

        long fill = (dataEnd - dataOff) - ms.Length;
        if (fill < 0) { plan.Detail = $"compaction overflow {-fill} B"; return false; }
        byte[] region = new byte[dataEnd - dataOff];
        Buffer.BlockCopy(ms.ToArray(), 0, region, 0, (int)ms.Length);
        plan.Compact = true;
        plan.Off = dataOff;
        plan.Bytes = region;
        plan.NewSlotLen = newSlotLen;
        plan.NewDisplay = text;
        plan.Detail = $"package compaction @0x{dataOff:X8}: +{delta} B (tail left {tail - delta} B)";
        return true;
    }
}
