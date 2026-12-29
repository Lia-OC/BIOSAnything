using System.Buffers.Binary;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Hii;

public enum AmitseMenuListKind
{
    TopLevel,
    VisibleAll,
    Blocked,
}

/// <summary>
/// One FormSet+FormId entry found in AMITSE (B1DA0ADF) top-level or blocked menu tables.
/// </summary>
public sealed class AmitseMenuListEntry
{
    public int EntryOffset { get; init; }       // Start of 16-byte FormSet GUID inside AMITSE buffer
    public int FormIdOffset { get; init; }      // EntryOffset + 16 (2-byte LE FormId)
    public Guid FormSetGuid { get; init; }
    public ushort FormId { get; init; }
    public string FormTitle { get; init; } = "";
    public AmitseMenuListKind ListKind { get; set; }
    public int ClusterIndex { get; init; }
    /// <summary>How this entry was found: page-list / order-list / setupdata-order / guid-list-order / form-set-package-order / excluded / legacy.</summary>
    public string Source { get; init; } = "";
    public int SectionIndex { get; init; }
    /// <summary>Host module GUID (AMITSE B1DA0ADF or EsaFull A2DF5376), or empty for a SetupData table entry.</summary>
    public Guid ModuleGuid { get; init; }
    public bool NotInOrderList { get; set; }
    public bool IsExcluded { get; init; }
}

/// <summary>How the root menu (top-level tabs) was derived (mirrors aptio-sim <c>RootMenuMethod</c>).</summary>
public enum AmitseRootMenuMethod
{
    None,
    /// <summary>Aptio V: first AMITSE run whose 32-byte records are all real forms.</summary>
    PageList,
    /// <summary>Aptio V: a later run containing <see cref="AmitseMenuEditor.DisplayOrderFormSetGuid"/> gives the display order.</summary>
    PageOrderList,
    /// <summary>Aptio IV: order of the <c>$SPF</c> form-set table (one form set per tab).</summary>
    SetupDataOrder,
    /// <summary>Aptio IV fallback: consecutive 16-byte GUID list in AMITSE/Setup.</summary>
    GuidListOrder,
    /// <summary>Fallback: order of the form packages.</summary>
    FormSetPackageOrder,
}

/// <summary>One 32-byte root-menu record: form-set GUID, u16 form id, 14 zero bytes.</summary>
public sealed class AmitseMenuRecord
{
    public int Offset { get; init; }
    public Guid FormSetGuid { get; init; }
    public ushort FormId { get; init; }
}

/// <summary>A run of consecutive 32-byte root-menu records inside a host module section.</summary>
public sealed class AmitseMenuRun
{
    public Guid ModuleGuid { get; init; }
    public int SectionIndex { get; init; }
    public int Offset { get; init; }
    public List<AmitseMenuRecord> Records { get; init; } = new();
}

/// <summary>Result of <see cref="AmitseMenuEditor.BuildRootMenu"/>: tabs in display order plus the evidence.</summary>
public sealed class AmitseRootMenu
{
    public List<AmitseMenuListEntry> Entries { get; } = new();
    public List<AmitseMenuListEntry> Excluded { get; } = new();
    public List<AmitseMenuListEntry> NotInOrderList { get; } = new();
    public List<AmitseMenuRun> Runs { get; } = new();
    public AmitseRootMenuMethod Method { get; set; } = AmitseRootMenuMethod.None;
    public string MethodName => Method switch
    {
        AmitseRootMenuMethod.PageList => "page-list",
        AmitseRootMenuMethod.PageOrderList => "page-order-list",
        AmitseRootMenuMethod.SetupDataOrder => "setupdata-order",
        AmitseRootMenuMethod.GuidListOrder => "guid-list-order",
        AmitseRootMenuMethod.FormSetPackageOrder => "form-set-package-order",
        _ => "none",
    };
}

/// <summary>One entry of the <c>$SPF</c> form-set table: GUID, u32 class, and where it sits (formset 0x14 bytes).</summary>
public sealed class AmitseSpfFormSetEntry
{
    public int Index { get; init; }
    public int Offset { get; init; }
    public Guid Guid { get; init; }
    public uint Class { get; init; }
}

/// <summary>
/// A zero-shift dead-Subtitle -> EFI_IFR_REF + EFI_IFR_GUID padding patch (amisetup_wasting technique).
/// </summary>
public sealed class DeadSubtitleRefPatch
{
    public int StartOffset { get; init; }
    public int ByteLength { get; init; }
    public ushort TargetFormId { get; init; }
    public ushort PromptStringId { get; init; }
    public ushort HelpStringId { get; init; }
    public ushort QuestionId { get; init; }
    public byte[] OriginalBytes { get; init; } = Array.Empty<byte>();
    public byte[] ReplacementBytes { get; init; } = Array.Empty<byte>();
    public string Description { get; init; } = "";

    public PatchOperation ToPatchOperation(int setupSectionOffset, int setupBlobOffset, int sequence = 1) => new()
    {
        Kind = PatchOperationKind.OverwriteBytes,
        TargetSectionOffset = setupSectionOffset,
        Offset = setupBlobOffset + StartOffset,
        PreviousBytes = OriginalBytes,
        NewBytes = ReplacementBytes,
        Description = Description,
        Sequence = sequence,
    };
}

/// <summary>
/// 3-Layer AMI Setup helper:
///  1. Parses AMITSE (B1DA0ADF) PE32 for the canonical Setup FormSet GUID signature
///     (<c>4A 10 59 7B 0D C0 58 41 87 FF F0 4D 63 96 A9 15 &lt;FormId LE&gt;</c>), classifying Visible/All
///     vs Blocked top-level menu tables and generating zero-shift unblock patches.
///  2. Locates suppressed/dead <c>EFI_IFR_SUBTITLE</c> (0x02) spans (&gt;= 17 bytes) and builds
///     zero-shift 15-byte <c>EFI_IFR_REF</c> (0F 0F) + <c>EFI_IFR_GUID</c> (5F &lt;padLen&gt;) replacement
///     patches (<c>amisetup_wasting</c> technique) so zero IFR offsets shift.
/// </summary>
public static class AmitseMenuEditor
{
    // 7B59104A-C00D-4158-87FF-F04D6396A915 in EFI wire order
    public static readonly byte[] AmiSetupFormSetGuidBytes =
        Convert.FromHexString("4A10597B0DC0584187FFF04D6396A915");

    // ---- root-menu (aptio-sim firmware-core/src/ami/rootmenu.ts) constants --------------------------
    public const int MenuRecordSize = 32;
    public const int MaxMenuRecordsPerRun = 256;
    public const int MaxMenuRuns = 200;
    /// <summary>AMITSE file GUID B1DA0ADF-4F77-4070-A88E-BFFE1C60529A.</summary>
    public static readonly Guid AmitseFileGuid = new("B1DA0ADF-4F77-4070-A88E-BFFE1C60529A");
    /// <summary>EsaFull file GUID A2DF5376-C2ED-49C0-90FF-8B173B0FD066 (scanned before AMITSE, as aptio-sim does).</summary>
    public static readonly Guid EsaFullFileGuid = new("A2DF5376-C2ED-49C0-90FF-8B173B0FD066");
    /// <summary>EFI_HII_DRIVER_HEALTH_FORMSET_GUID — never reported as an excluded page.</summary>
    public static readonly Guid DriverHealthFormSetGuid = new("F22FC20C-8CF4-45EB-8E06-AD4E50B95DD3");
    /// <summary>First record of the display-order list in every image that has one (9204ECBE-1665-41D3-AEC7-3FC47B11D35D).</summary>
    public static readonly Guid DisplayOrderFormSetGuid = new("9204ECBE-1665-41D3-AEC7-3FC47B11D35D");
    /// <summary>Event-only form set: PCI resource shortage page (never a tab).</summary>
    public static readonly Guid PciResourceErrorFormSetGuid = new("932D37B0-0D4A-11E0-81E0-0800200C9A66");
    /// <summary>Event-only form set: recovery flash page (never a tab).</summary>
    public static readonly Guid RecoveryFormSetGuid = new("80E1202E-2697-4264-9CC9-80762C3E5863");

    /// <summary>True when the form set is one of the two event-only pages the display-order list names but the screen never shows.</summary>
    public static bool IsEventFormSet(Guid formSetGuid)
        => formSetGuid == PciResourceErrorFormSetGuid || formSetGuid == RecoveryFormSetGuid;

    /// <summary>
    /// Scans an AMITSE (B1DA0ADF) PE32/FFS buffer for all <c>&lt;FormSetGuid 16B&gt;&lt;FormId LE16&gt;</c>
    /// menu table entries and classifies contiguous clusters into Visible/All vs Blocked lists.
    /// </summary>
    public static List<AmitseMenuListEntry> ScanAmitseMenuLists(
        byte[] amitseBytes,
        IReadOnlyList<SetupForm>? knownForms = null,
        Guid? customFormSetGuid = null)
    {
        ArgumentNullException.ThrowIfNull(amitseBytes);
        var entries = new List<AmitseMenuListEntry>();
        if (amitseBytes.Length < 18) return entries;

        var guidPatterns = new List<(Guid Guid, byte[] Bytes)>
        {
            (UefiGuids.AmiSetupFormSetGuid, AmiSetupFormSetGuidBytes),
        };
        if (customFormSetGuid.HasValue && customFormSetGuid.Value != Guid.Empty && customFormSetGuid.Value != UefiGuids.AmiSetupFormSetGuid)
        {
            guidPatterns.Add((customFormSetGuid.Value, customFormSetGuid.Value.ToByteArray()));
        }

        var formTitles = new Dictionary<ushort, string>();
        if (knownForms != null)
        {
            foreach (var f in knownForms)
                if (!formTitles.ContainsKey(f.FormId)) formTitles[f.FormId] = f.Title;
        }

        var rawHits = new List<(int Off, Guid Guid, ushort FormId)>();
        for (int i = 0; i + 18 <= amitseBytes.Length; i++)
        {
            foreach (var (g, pat) in guidPatterns)
            {
                if (amitseBytes[i] == pat[0] && amitseBytes.AsSpan(i, 16).SequenceEqual(pat))
                {
                    ushort fid = BinaryPrimitives.ReadUInt16LittleEndian(amitseBytes.AsSpan(i + 16, 2));
                    rawHits.Add((i, g, fid));
                    i += 17; // advance past match
                    break;
                }
            }
        }

        if (rawHits.Count == 0) return entries;

        // Cluster hits that lie within 64 bytes of each other (handles 18B, 20B, 24B, 32B struct strides)
        var clusters = new List<List<(int Off, Guid Guid, ushort FormId)>>();
        foreach (var hit in rawHits)
        {
            if (clusters.Count == 0 || hit.Off - clusters[^1][^1].Off > 64)
                clusters.Add(new List<(int, Guid, ushort)> { hit });
            else
                clusters[^1].Add(hit);
        }

        // Classify clusters:
        //  - Single cluster => TopLevel
        //  - Multiple clusters => cluster with Main/Boot/Exit tabs (or largest) = VisibleAll;
        //    secondary smaller cluster(s) (especially containing hidden/Chipset/Debug FormIds) = Blocked!
        int primaryCluster = 0;
        if (clusters.Count > 1)
        {
            int bestScore = int.MinValue;
            for (int c = 0; c < clusters.Count; c++)
            {
                int score = clusters[c].Count * 10;
                foreach (var item in clusters[c])
                {
                    if (formTitles.TryGetValue(item.FormId, out var title) &&
                        (title.Equals("Main", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Boot", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Exit", StringComparison.OrdinalIgnoreCase) ||
                         title.Equals("Save & Exit", StringComparison.OrdinalIgnoreCase)))
                    {
                        score += 25;
                    }
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    primaryCluster = c;
                }
            }
        }

        for (int c = 0; c < clusters.Count; c++)
        {
            var kind = clusters.Count == 1
                ? AmitseMenuListKind.TopLevel
                : (c == primaryCluster ? AmitseMenuListKind.VisibleAll : AmitseMenuListKind.Blocked);

            foreach (var h in clusters[c])
            {
                formTitles.TryGetValue(h.FormId, out var title);
                entries.Add(new AmitseMenuListEntry
                {
                    EntryOffset = h.Off,
                    FormIdOffset = h.Off + 16,
                    FormSetGuid = h.Guid,
                    FormId = h.FormId,
                    FormTitle = title ?? $"Form 0x{h.FormId:X4}",
                    ListKind = kind,
                    ClusterIndex = c,
                });
            }
        }

        return entries;
    }

    /// <summary>
    /// Creates a zero-shift <see cref="PatchOperation"/> that unblocks a blocked AMITSE top-level menu entry
    /// by replacing its 2-byte FormId with <paramref name="replacementFormId"/> (default 0x0000 = disabled match).
    /// </summary>
    public static PatchOperation BuildUnblockMenuPatch(
        byte[] amitseBytes,
        AmitseMenuListEntry entry,
        int amitseSectionOffset,
        int amitseBlobOffset,
        ushort replacementFormId = 0x0000,
        int sequence = 1)
    {
        ArgumentNullException.ThrowIfNull(amitseBytes);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.FormIdOffset < 0 || entry.FormIdOffset + 2 > amitseBytes.Length)
            throw new ArgumentOutOfRangeException(nameof(entry), "FormIdOffset outside AMITSE buffer.");

        byte[] prev = amitseBytes[entry.FormIdOffset..(entry.FormIdOffset + 2)];
        byte[] next = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(next, replacementFormId);

        return new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            TargetSectionOffset = amitseSectionOffset,
            Offset = amitseBlobOffset + entry.FormIdOffset,
            PreviousBytes = prev,
            NewBytes = next,
            Description = $"AMITSE unblock {entry.FormTitle} (0x{entry.FormId:X4} -> 0x{replacementFormId:X4}) @0x{entry.FormIdOffset:X}",
            Sequence = sequence,
        };
    }

    /// <summary>
    /// Locates a suppressed or unused <c>EFI_IFR_SUBTITLE</c> (0x02) byte span of at least 17 bytes inside
    /// <paramref name="formPackages"/> and builds a zero-shift 15-byte <c>EFI_IFR_REF</c> (<c>0F 0F</c>)
    /// + <c>EFI_IFR_GUID</c> (<c>5F &lt;padLen&gt;</c>) replacement patch targeting <paramref name="targetFormId"/>.
    /// </summary>
    public static DeadSubtitleRefPatch? TryBuildDeadSubtitleRefPatch(
        byte[] setupBlob,
        IReadOnlyList<FormPackageRec> formPackages,
        ushort targetFormId,
        ushort promptStringId,
        ushort helpStringId = 0,
        ushort questionId = 0x2F00)
    {
        ArgumentNullException.ThrowIfNull(setupBlob);
        ArgumentNullException.ThrowIfNull(formPackages);

        // Pass 1: Look for a SuppressIf (0x0A) block whose body contains ONLY Subtitle (0x02) / End (0x29) ops and spans >= 17 bytes
        foreach (var pkg in formPackages)
        {
            var ops = pkg.Ops;
            for (int i = 0; i < ops.Count; i++)
            {
                if (ops[i].Code == 0x0A && ops[i].ScopeStart)
                {
                    int startOff = ops[i].Offset;
                    int depth = 1;
                    int j = i + 1;
                    bool hasSubtitle = false;
                    bool hasDisallowed = false;

                    // Advance past condition expression until body starts
                    int condDepth = 0;
                    bool condDone = false;
                    while (j < ops.Count && depth > 0)
                    {
                        var op = ops[j];
                        if (!condDone)
                        {
                            if (op.ScopeStart) condDepth++;
                            else if (op.Code == 0x29 && op.Length == 2 && !op.ScopeStart)
                            {
                                if (condDepth > 0) condDepth--;
                                else { depth--; break; }
                            }
                            if (condDepth == 0) condDone = true;
                        }
                        else
                        {
                            if (op.ScopeStart) depth++;
                            if (op.Code == 0x29 && op.Length == 2 && !op.ScopeStart) depth--;
                            else if (op.Code == 0x02) hasSubtitle = true;
                            else if (op.Code != 0x29 && op.Code != 0x5F) hasDisallowed = true;
                        }
                        j++;
                    }

                    if (depth == 0 && hasSubtitle && !hasDisallowed && j > i)
                    {
                        var lastOp = ops[j - 1];
                        int spanLen = (lastOp.Offset + lastOp.Length) - startOff;
                        if (spanLen >= 17 && startOff >= 0 && startOff + spanLen <= setupBlob.Length)
                        {
                            return ConstructRefPatch(setupBlob, startOff, spanLen, targetFormId, promptStringId, helpStringId, questionId,
                                $"Suppressed Subtitle block (0x{startOff:X}..0x{startOff + spanLen:X}, {spanLen} B)");
                        }
                    }
                }
            }
        }

        // Pass 2: Look for a single or contiguous run of EFI_IFR_SUBTITLE (0x02) opcodes spanning >= 17 bytes
        foreach (var pkg in formPackages)
        {
            var ops = pkg.Ops;
            int i = 0;
            while (i < ops.Count)
            {
                if (ops[i].Code != 0x02 || ops[i].ScopeStart) { i++; continue; }
                int startOff = ops[i].Offset;
                int endOff = startOff + ops[i].Length;
                int k = i + 1;
                while (k < ops.Count && ops[k].Code == 0x02 && !ops[k].ScopeStart && ops[k].Offset == endOff)
                {
                    endOff += ops[k].Length;
                    k++;
                }
                int spanLen = endOff - startOff;
                if (spanLen >= 17 && startOff >= 0 && endOff <= setupBlob.Length)
                {
                    return ConstructRefPatch(setupBlob, startOff, spanLen, targetFormId, promptStringId, helpStringId, questionId,
                        $"Dead Subtitle run ({k - i} op(s) @0x{startOff:X}, {spanLen} B)");
                }
                i = k;
            }
        }

        return null;
    }

    private static DeadSubtitleRefPatch ConstructRefPatch(
        byte[] setupBlob,
        int startOff,
        int spanLen,
        ushort targetFormId,
        ushort promptStringId,
        ushort helpStringId,
        ushort questionId,
        string sourceHint)
    {
        byte[] orig = setupBlob[startOff..(startOff + spanLen)];
        byte[] repl = new byte[spanLen];

        // 15-byte EFI_IFR_REF: 0F 0F <PromptId LE16> <HelpId LE16> <Qid LE16> <VsId=0> <VarOff=0> <QFlags=0> <FormId LE16>
        repl[0] = 0x0F;
        repl[1] = 0x0F;
        BinaryPrimitives.WriteUInt16LittleEndian(repl.AsSpan(2, 2), promptStringId);
        BinaryPrimitives.WriteUInt16LittleEndian(repl.AsSpan(4, 2), helpStringId);
        BinaryPrimitives.WriteUInt16LittleEndian(repl.AsSpan(6, 2), questionId);
        // bytes 8..12 remain 0x00 (VarStoreId=0, VarOffset=0, QuestionFlags=0)
        BinaryPrimitives.WriteUInt16LittleEndian(repl.AsSpan(13, 2), targetFormId);

        // Pad remaining bytes (>= 2) with EFI_IFR_GUID (0x5F <len> 00...) so total byte length is IDENTICAL (zero shift!)
        int pos = 15;
        int rem = spanLen - 15;
        while (rem > 0)
        {
            int chunk;
            if (rem <= 0x7F) chunk = rem;
            else if (rem == 0x80) chunk = 0x40; // split 128 into 64 + 64 so remainder is never 1 byte
            else chunk = 0x7F;

            repl[pos] = 0x5F;
            repl[pos + 1] = (byte)chunk;
            pos += chunk;
            rem -= chunk;
        }

        return new DeadSubtitleRefPatch
        {
            StartOffset = startOff,
            ByteLength = spanLen,
            TargetFormId = targetFormId,
            PromptStringId = promptStringId,
            HelpStringId = helpStringId,
            QuestionId = questionId,
            OriginalBytes = orig,
            ReplacementBytes = repl,
            Description = $"Zero-shift IFR Ref (FormId 0x{targetFormId:X4}) replacing {sourceHint}",
        };
    }

    // =====================================================================================
    // Root menu / tab builder (aptio-sim firmware-core/src/ami/rootmenu.ts, core report §2/C5)
    // =====================================================================================

    /// <summary>
    /// True when a 32-byte menu record starts at <paramref name="o"/>: 16 GUID bytes (at least 10 non-zero),
    /// u16 form id, then 14 zero bytes.
    /// </summary>
    public static bool IsMenuRecord(byte[] d, int o)
    {
        if (d == null || o < 0 || o + MenuRecordSize > d.Length) return false;
        for (int i = 18; i < MenuRecordSize; i++) if (d[o + i] != 0) return false;
        int used = 0;
        for (int i = 0; i < 16; i++) if (d[o + i] != 0) used++;
        return used >= 10;
    }

    /// <summary>
    /// Verifies that <paramref name="guidOffset"/> holds a full 32-byte AMITSE menu record for
    /// (<paramref name="expectedGuid"/>, <paramref name="expectedFormId"/>). Used before writing a FormId
    /// so a coincidence in code/data without the 14-zero tail is rejected.
    /// </summary>
    public static bool IsVerifiedMenuRecord(byte[] d, int guidOffset, Guid expectedGuid, ushort expectedFormId)
    {
        if (d == null || guidOffset < 0 || guidOffset + MenuRecordSize > d.Length) return false;
        if (!IsMenuRecord(d, guidOffset)) return false;
        if (new Guid(d.AsSpan(guidOffset, 16)) != expectedGuid) return false;
        return BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(guidOffset + 16)) == expectedFormId;
    }

    private static bool PlausibleGuid(byte[] d, int o)
    {
        if (o < 0 || o + 16 > d.Length) return false;
        int used = 0;
        for (int i = 0; i < 16; i++) if (d[o + i] != 0) used++;
        return used >= 10;
    }

    /// <summary>
    /// PE32/TE raw-data ranges of a module image (an MZ header may sit behind a small section-header
    /// prefix). Returns null when the buffer is not a PE so callers scan the whole buffer. aptio-sim
    /// only scans PE32/TE section data for menu records.
    /// </summary>
    public static List<(int Start, int End)>? TryPeSectionRanges(byte[] d)
    {
        if (d == null || d.Length < 0x40) return null;
        int mz = -1;
        for (int k = 0; k <= 8 && k + 2 <= d.Length; k += 4)
            if (d[k] == 0x4D && d[k + 1] == 0x5A) { mz = k; break; }
        if (mz < 0 || mz + 0x40 > d.Length) return null;
        int lfanew = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(mz + 0x3C));
        int pe = mz + lfanew;
        if (lfanew < 0 || pe + 24 > d.Length) return null;
        if (d[pe] != (byte)'P' || d[pe + 1] != (byte)'E' || d[pe + 2] != 0 || d[pe + 3] != 0) return null;
        int nsec = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pe + 6));
        int opt = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pe + 20));
        if (nsec <= 0 || nsec > 64) return null;
        int sec = pe + 24 + opt;
        var ranges = new List<(int Start, int End)>();
        for (int i = 0; i < nsec; i++)
        {
            if (sec + 40 > d.Length) break;
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(sec + 16));
            uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(sec + 20));
            sec += 40;
            if (rawSize == 0 || rawPtr == 0) continue;
            long s = (long)mz + rawPtr;
            long e = s + rawSize;
            if (s < 0 || e > d.Length || e <= s) continue;
            ranges.Add(((int)s, (int)e));
        }
        return ranges.Count > 0 ? ranges : null;
    }

    /// <summary>
    /// Finds runs of 32-byte root-menu records (form-set GUID, u16 form id, 14 zero bytes) in the PE32/TE
    /// sections of a host module. The run starts at a record whose GUID is in <paramref name="knownFormSets"/>
    /// (all records are then collected while the shape holds, up to 256).
    /// </summary>
    public static List<AmitseMenuRun> FindMenuRuns(byte[] moduleBytes, ISet<Guid>? knownFormSets = null,
        Guid moduleGuid = default, int sectionIndex = 0)
    {
        var runs = new List<AmitseMenuRun>();
        if (moduleBytes == null || moduleBytes.Length < MenuRecordSize) return runs;
        var ranges = TryPeSectionRanges(moduleBytes) ?? new List<(int Start, int End)> { (0, moduleBytes.Length) };
        foreach (var (rStart, rEnd) in ranges)
        {
            int seenTo = rStart;
            for (int o = rStart; o + MenuRecordSize <= rEnd && runs.Count < MaxMenuRuns; o += 4)
            {
                if (o < seenTo || !IsMenuRecord(moduleBytes, o)) continue;
                var g = new Guid(moduleBytes.AsSpan(o, 16));
                if (knownFormSets != null && !knownFormSets.Contains(g)) continue;

                int start = o;
                while (start - MenuRecordSize >= seenTo && start - MenuRecordSize >= rStart
                       && IsMenuRecord(moduleBytes, start - MenuRecordSize)
                       && o - start < MaxMenuRecordsPerRun * MenuRecordSize)
                    start -= MenuRecordSize;

                var recs = new List<AmitseMenuRecord>();
                int end = start;
                while (end + MenuRecordSize <= rEnd && IsMenuRecord(moduleBytes, end) && recs.Count < MaxMenuRecordsPerRun)
                {
                    recs.Add(new AmitseMenuRecord
                    {
                        Offset = end,
                        FormSetGuid = new Guid(moduleBytes.AsSpan(end, 16)),
                        FormId = BinaryPrimitives.ReadUInt16LittleEndian(moduleBytes.AsSpan(end + 16)),
                    });
                    end += MenuRecordSize;
                }
                seenTo = end;
                runs.Add(new AmitseMenuRun { ModuleGuid = moduleGuid, SectionIndex = sectionIndex, Offset = start, Records = recs });
                o = end - 4;
            }
        }
        return runs;
    }

    /// <summary>
    /// Consecutive 16-byte GUIDs (at 16-byte steps) that contain at least three known form sets — the
    /// Aptio IV fallback when the <c>$SPF</c> form-set table does not cover all Setup form sets.
    /// </summary>
    public static List<AmitseMenuRecord> FindGuidList(byte[] moduleBytes, ISet<Guid> knownFormSets)
    {
        var best = new List<AmitseMenuRecord>();
        if (moduleBytes == null || knownFormSets == null || knownFormSets.Count == 0) return best;
        int bestKnown = 2;
        var ranges = TryPeSectionRanges(moduleBytes) ?? new List<(int Start, int End)> { (0, moduleBytes.Length) };
        foreach (var (rStart, rEnd) in ranges)
        {
            int seenTo = rStart;
            for (int o = rStart; o + 16 <= rEnd; o += 4)
            {
                if (o < seenTo || !PlausibleGuid(moduleBytes, o)) continue;
                if (!knownFormSets.Contains(new Guid(moduleBytes.AsSpan(o, 16)))) continue;
                var list = new List<AmitseMenuRecord>();
                int at = o;
                while (at + 16 <= rEnd && list.Count < MaxMenuRecordsPerRun && PlausibleGuid(moduleBytes, at))
                {
                    var g = new Guid(moduleBytes.AsSpan(at, 16));
                    if (knownFormSets.Contains(g))
                        list.Add(new AmitseMenuRecord { Offset = at, FormSetGuid = g });
                    at += 16;
                }
                seenTo = at;
                int distinct = list.Select(x => x.FormSetGuid).Distinct().Count();
                if (distinct > bestKnown) { best = list; bestKnown = distinct; }
            }
        }
        return best;
    }

    /// <summary>
    /// Parses the <c>$SPF</c> form-set table (header +0x40: u32 count, u32 relative offsets, entries of
    /// GUID + u32 class, 0x14 bytes each; entry 0 is not a form set). Returns the first valid table in the
    /// blob (SetupData blob or decoded AMITSE), or null.
    /// </summary>
    public static List<AmitseSpfFormSetEntry>? ParseSpfFormSetTable(byte[]? blob)
    {
        if (blob == null || blob.Length < 0x48) return null;
        for (int p = 0; p + 0x48 <= blob.Length; p++)
        {
            if (blob[p] != (byte)'$' || blob[p + 1] != (byte)'S' || blob[p + 2] != (byte)'P' || blob[p + 3] != (byte)'F') continue;
            ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(p + 4));
            if (ver != 0x200 && ver != 0x102) continue;
            uint fss = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(p + 0x40));
            if (fss < 0x48 || (long)p + fss + 4 > blob.Length) continue;
            int tab = p + (int)fss;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(tab));
            if (count < 1 || count > 512) continue;
            var list = new List<AmitseSpfFormSetEntry>();
            bool ok = true;
            for (int k = 0; k < count; k++)
            {
                int relPos = tab + 4 + 4 * k;
                if (relPos + 4 > blob.Length) { ok = false; break; }
                uint rel = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(relPos));
                long eLong = (long)tab + rel;
                if (eLong < 0 || eLong + 20 > blob.Length) { ok = false; break; }
                int e = (int)eLong;
                list.Add(new AmitseSpfFormSetEntry
                {
                    Index = k,
                    Offset = e,
                    Guid = new Guid(blob.AsSpan(e, 16)),
                    Class = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(e + 16)),
                });
            }
            if (ok && list.Count > 0) return list;
        }
        return null;
    }

    /// <summary>
    /// Returns the module payloads of a host buffer: the buffer itself when it already is a PE/blob, or
    /// every decoded (AMI-LZMA / Tiano / raw) section payload when it is an FFS file (B1DA0ADF / A2DF5376).
    /// The AMITSE FFS file on Aptio V keeps its PE32 behind a GUID-defined compressed section.
    /// </summary>
    public static List<byte[]> DecodeMenuHostPayloads(byte[]? buffer, CodecRegistry? codecs = null)
    {
        var list = new List<byte[]>();
        if (buffer == null || buffer.Length < 4) return list;
        uint fsize = 0;
        bool looksFfs = buffer.Length >= 24 && IsFfsFileHeader(buffer, out fsize);
        if (!looksFfs)
        {
            list.Add(buffer);
            return list;
        }
        try
        {
            var w = new FfWalker(buffer, codecs ?? CodecRegistry.Default, eagerDecode: false);
            var secs = w.WalkFileSections(0, 24, fsize);
            foreach (var s in secs)
            {
                byte[]? dec = w.EnsureDecoded(s);
                if (dec != null && dec.Length > 0)
                {
                    list.Add(dec);
                    continue;
                }
                if (s.Size > s.HdrSize && s.Off >= 0 && s.Off + s.Size <= buffer.Length)
                {
                    if (s.Type is 0x10 or 0x19 or 0x0B or 0x12 or 0x13)
                    {
                        var raw = new byte[s.Size - s.HdrSize];
                        Buffer.BlockCopy(buffer, s.Off + s.HdrSize, raw, 0, raw.Length);
                        list.Add(raw);
                    }
                }
            }
        }
        catch
        {
            // fall through: treat as a plain blob
        }
        if (list.Count == 0) list.Add(buffer);
        return list;
    }

    private static bool IsFfsFileHeader(byte[] buffer, out uint fileSize)
    {
        fileSize = 0;
        var g = new Guid(buffer.AsSpan(0, 16));
        bool host = g == AmitseFileGuid || g == EsaFullFileGuid;
        bool typeOk = buffer[18] is 0x01 or 0x02 or 0x03 or 0x05 or 0x06 or 0x07 or 0x08 or 0x0A or 0x0B;
        fileSize = (uint)(buffer[20] | (buffer[21] << 8) | (buffer[22] << 16));
        if (host && typeOk && fileSize >= 24 && fileSize <= buffer.Length) return true;
        // Any other FFS file (e.g. an EsaFull copy under another GUID): only when the header size is exact
        // and a section header follows.
        if (typeOk && fileSize >= 28 && fileSize <= buffer.Length)
        {
            uint secSize = (uint)(buffer[24] | (buffer[25] << 8) | (buffer[26] << 16));
            if (secSize >= 4 && 24 + secSize <= fileSize) return true;
        }
        return false;
    }

    /// <summary>
    /// Port of aptio-sim <c>findRootMenu</c>: builds the top-level tab list for an AMI Setup.
    /// <list type="bullet">
    /// <item><b>Aptio V:</b> the page list is the first AMITSE/EsaFull run of ≥2 32-byte records that are all
    /// real forms; the display order is a later run containing <c>9204ECBE-…</c> (≥2 real pages), adopted
    /// when fewer than two page titles are lost and at least two of its pages are in the page list. Pages
    /// of other modules are kept when they resolve; event-only form sets (<c>932D37B0…</c>, <c>80E1202E…</c>)
    /// and DriverHealth are never tabs.</item>
    /// <item><b>Aptio IV:</b> one form set per tab, in the order of the <c>$SPF</c> form-set table; fallback
    /// to the AMITSE/Setup GUID list, then to form-package order.</item>
    /// </list>
    /// </summary>
    /// <param name="forms">Parsed forms (SetupForm with FormSetGuid); grouped per form set in list order.</param>
    /// <param name="amitseBytes">AMITSE buffer: decoded PE, or the FFS file (its compressed section is decoded here).</param>
    /// <param name="setupDataBytes">SetupData (FE612B72) blob holding the <c>$SPF</c> form-set table.</param>
    /// <param name="esaFullBytes">Optional EsaFull buffer (scanned before AMITSE).</param>
    /// <param name="codecs">Codec registry for FFS-wrapped hosts (default: <see cref="CodecRegistry.Default"/>).</param>
    /// <param name="extraKnownFormSets">Extra form-set GUIDs to accept as menu records (e.g. other modules' pages).</param>
    /// <param name="setupFormSetGuids">When the caller knows which form sets belong to the Setup module, the
    /// Aptio IV table must cover exactly this set (faithful to aptio-sim's coverage check).</param>
    public static AmitseRootMenu BuildRootMenu(
        IReadOnlyList<SetupForm>? forms,
        byte[]? amitseBytes = null,
        byte[]? setupDataBytes = null,
        byte[]? esaFullBytes = null,
        CodecRegistry? codecs = null,
        ISet<Guid>? extraKnownFormSets = null,
        ISet<Guid>? setupFormSetGuids = null)
    {
        var result = new AmitseRootMenu();
        var allForms = forms ?? Array.Empty<SetupForm>();
        var byGuid = new Dictionary<Guid, List<SetupForm>>();
        var guidOrder = new List<Guid>();
        foreach (var f in allForms)
        {
            if (f.FormSetGuid is not Guid g) continue;
            if (!byGuid.TryGetValue(g, out var l)) { byGuid[g] = l = new List<SetupForm>(); guidOrder.Add(g); }
            l.Add(f);
        }

        SetupForm? Resolve(Guid g, ushort fid)
        {
            if (!byGuid.TryGetValue(g, out var l) || l.Count == 0) return null;
            foreach (var f in l) if (f.FormId == fid) return f;
            return fid == 0 ? l[0] : null;
        }

        // Hosts: EsaFull first, then AMITSE (aptio-sim order). Decode FFS-wrapped buffers.
        var hosts = new List<(Guid ModuleGuid, byte[] Buffer)>();
        if (esaFullBytes != null) hosts.Add((EsaFullFileGuid, esaFullBytes));
        if (amitseBytes != null) hosts.Add((AmitseFileGuid, amitseBytes));
        var payloads = new List<(Guid ModuleGuid, int Section, byte[] Data)>();
        foreach (var (mg, buf) in hosts)
        {
            var list = DecodeMenuHostPayloads(buf, codecs);
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].Length >= MenuRecordSize) payloads.Add((mg, i, list[i]));
        }

        // Known form sets for record validation: every parsed form set + every form set named by the
        // $SPF tables (so an order run naming another module's page is not split at that record) + extras.
        var spfTable = ParseSpfFormSetTable(setupDataBytes);
        if (spfTable == null)
            foreach (var (_, _, p) in payloads)
                if ((spfTable = ParseSpfFormSetTable(p)) != null) break;

        var known = new HashSet<Guid>(byGuid.Keys);
        if (extraKnownFormSets != null) foreach (var g in extraKnownFormSets) known.Add(g);
        if (spfTable != null) foreach (var e in spfTable) known.Add(e.Guid);

        var runs = new List<AmitseMenuRun>();
        foreach (var (mg, sec, p) in payloads)
            runs.AddRange(FindMenuRuns(p, known, mg, sec));
        result.Runs.AddRange(runs);

        // ---- Aptio V: 32-byte page list + 9204ECBE display-order run --------------------------------
        bool IsPage(AmitseMenuRecord r) => r.FormId != 0 && Resolve(r.FormSetGuid, r.FormId) != null;

        var pageRun = runs.FirstOrDefault(r => r.Records.Count >= 2 && r.Records.All(IsPage));
        if (pageRun != null)
        {
            List<AmitseMenuListEntry> ToEntries(AmitseMenuRun run, IEnumerable<AmitseMenuRecord> recs, string source, AmitseMenuListKind kind)
                => recs.Select(r =>
                {
                    var sf = Resolve(r.FormSetGuid, r.FormId);
                    return new AmitseMenuListEntry
                    {
                        EntryOffset = r.Offset,
                        FormIdOffset = r.Offset + 16,
                        FormSetGuid = r.FormSetGuid,
                        FormId = r.FormId,
                        FormTitle = sf?.Title ?? $"Form 0x{r.FormId:X4}",
                        ListKind = kind,
                        ClusterIndex = 0,
                        ModuleGuid = run.ModuleGuid,
                        SectionIndex = run.SectionIndex,
                        Source = source,
                    };
                }).ToList();

            var pages = ToEntries(pageRun, pageRun.Records, "page-list", AmitseMenuListKind.TopLevel);
            var orderRun = runs.FirstOrDefault(r => !ReferenceEquals(r, pageRun)
                && r.Records.Any(x => x.FormSetGuid == DisplayOrderFormSetGuid)
                && r.Records.Count(IsPage) >= 2);
            var ordered = orderRun != null
                ? ToEntries(orderRun, orderRun.Records.Where(r => IsPage(r) && !IsEventFormSet(r.FormSetGuid)), "order-list", AmitseMenuListKind.TopLevel)
                : new List<AmitseMenuListEntry>();

            bool Same(AmitseMenuListEntry a, AmitseMenuListEntry b) => a.FormSetGuid == b.FormSetGuid && a.FormId == b.FormId;
            var inPages = new HashSet<(Guid, ushort)>(pageRun.Records.Select(r => (r.FormSetGuid, r.FormId)));
            foreach (var run in runs)
            {
                if (ReferenceEquals(run, pageRun) || ReferenceEquals(run, orderRun)) continue;
                foreach (var r in run.Records)
                {
                    if (!known.Contains(r.FormSetGuid) || r.FormSetGuid == DriverHealthFormSetGuid) continue;
                    if (inPages.Contains((r.FormSetGuid, r.FormId))) continue;
                    var sf = Resolve(r.FormSetGuid, r.FormId);
                    result.Excluded.Add(new AmitseMenuListEntry
                    {
                        EntryOffset = r.Offset,
                        FormIdOffset = r.Offset + 16,
                        FormSetGuid = r.FormSetGuid,
                        FormId = r.FormId,
                        FormTitle = sf?.Title ?? $"Form 0x{r.FormId:X4}",
                        ListKind = AmitseMenuListKind.Blocked,
                        ClusterIndex = 0,
                        ModuleGuid = run.ModuleGuid,
                        SectionIndex = run.SectionIndex,
                        Source = "excluded",
                        IsExcluded = true,
                    });
                }
            }

            var shown = new HashSet<string>(ordered.Select(o => o.FormTitle).Where(t => t.Length > 0), StringComparer.OrdinalIgnoreCase);
            var lost = pages.Where(p => !ordered.Any(o => Same(p, o)))
                            .Where(p => p.FormTitle.Length > 0 && !shown.Contains(p.FormTitle)).ToList();
            int overlap = ordered.Count(o => pages.Any(p => Same(p, o)));
            bool useOrder = orderRun != null && lost.Count < 2 && overlap >= 2;
            if (useOrder)
            {
                result.Entries.AddRange(ordered);
                foreach (var p in pages.Where(p => !ordered.Any(o => Same(p, o))))
                {
                    p.NotInOrderList = true;
                    result.NotInOrderList.Add(p);
                }
                result.Method = AmitseRootMenuMethod.PageOrderList;
            }
            else
            {
                result.Entries.AddRange(pages);
                result.Method = AmitseRootMenuMethod.PageList;
            }
            return result;
        }

        // ---- Aptio IV: one form set per tab, the $SPF form-set table order --------------------------
        bool IsSetupCandidate(Guid g) => !IsEventFormSet(g) && (setupFormSetGuids == null || setupFormSetGuids.Contains(g));
        var setupGroups = guidOrder.Where(g => byGuid[g].Count > 0 && IsSetupCandidate(g)).ToList();
        if (setupGroups.Count < 2) { result.Method = AmitseRootMenuMethod.None; return result; }
        var setupSet = new HashSet<Guid>(setupGroups);

        if (spfTable != null)
        {
            var listed = new List<(Guid G, AmitseSpfFormSetEntry E)>();
            var seen = new HashSet<Guid>();
            foreach (var e in spfTable)
            {
                if (!setupSet.Contains(e.Guid) || IsEventFormSet(e.Guid)) continue;
                if (!seen.Add(e.Guid)) continue;
                listed.Add((e.Guid, e));
            }
            bool covered;
            if (setupFormSetGuids != null)
            {
                covered = listed.Count == setupGroups.Count;
            }
            else
            {
                // Setup's form sets come first in `forms` (the adapter carves Setup, then appends merged
                // sibling HII modules and event-only drivers). Every group up to the last table-listed one
                // must be listed; groups after it belong to other modules and are not tabs.
                int lastListed = -1;
                for (int i = 0; i < setupGroups.Count; i++) if (seen.Contains(setupGroups[i])) lastListed = i;
                covered = lastListed >= 1 && listed.Count == lastListed + 1;
            }
            if (listed.Count >= 2 && covered)
            {
                foreach (var (g, e) in listed)
                {
                    var root = byGuid[g][0];
                    result.Entries.Add(new AmitseMenuListEntry
                    {
                        EntryOffset = e.Offset,
                        FormIdOffset = -1,
                        FormSetGuid = g,
                        FormId = root.FormId,
                        FormTitle = root.Title,
                        ListKind = AmitseMenuListKind.TopLevel,
                        ClusterIndex = e.Index,
                        Source = "setupdata-order",
                    });
                }
                result.Method = AmitseRootMenuMethod.SetupDataOrder;
                return result;
            }
        }

        // Fallback 1: consecutive GUID list in AMITSE / EsaFull.
        foreach (var (_, _, p) in payloads)
        {
            var list = FindGuidList(p, setupSet);
            var distinct = list.Select(x => x.FormSetGuid).Distinct().ToList();
            if (distinct.Count != setupGroups.Count) continue;
            var seenG = new HashSet<Guid>();
            var entries = new List<AmitseMenuListEntry>();
            foreach (var r in list)
            {
                if (!seenG.Add(r.FormSetGuid)) continue;
                var root = byGuid[r.FormSetGuid][0];
                entries.Add(new AmitseMenuListEntry
                {
                    EntryOffset = r.Offset,
                    FormIdOffset = -1,
                    FormSetGuid = r.FormSetGuid,
                    FormId = root.FormId,
                    FormTitle = root.Title,
                    ListKind = AmitseMenuListKind.TopLevel,
                    Source = "guid-list-order",
                });
            }
            if (entries.Count == setupGroups.Count)
            {
                result.Entries.AddRange(entries);
                result.Method = AmitseRootMenuMethod.GuidListOrder;
                return result;
            }
        }

        // Fallback 2: form-package order.
        foreach (var g in setupGroups)
        {
            var root = byGuid[g][0];
            result.Entries.Add(new AmitseMenuListEntry
            {
                EntryOffset = -1,
                FormIdOffset = -1,
                FormSetGuid = g,
                FormId = root.FormId,
                FormTitle = root.Title,
                ListKind = AmitseMenuListKind.TopLevel,
                Source = "form-set-package-order",
            });
        }
        result.Method = AmitseRootMenuMethod.FormSetPackageOrder;
        return result;
    }
}
