using System.Buffers.Binary;
using System.Text;

namespace BiosStudio.Engines.Uefi.Hii;

/// <summary>Form set entry of an AMI <c>$SPF</c> Setupdata section (<c>0x14</c> bytes: GUID, u32 class).</summary>
public sealed class SpfFormSet
{
    public Guid Guid { get; init; }
    public int Offset { get; init; }
    public uint ClassValue { get; init; }
    /// <summary>Length of the form package this table was built from; null for the first (unused) entry.</summary>
    public int? PackageLength { get; init; }
}

/// <summary>Variable record of a <c>$SPF</c> section (<c>0x7C</c> bytes).</summary>
public sealed class SpfVariable
{
    public Guid Guid { get; init; }
    public string Name { get; init; } = "";
    public uint Attributes { get; init; }
    /// <summary>Variable store id in the forms, or null when no form uses the variable (0xFFFF).</summary>
    public uint? VarStoreId { get; init; }
    public uint Size { get; init; }
    public int Offset { get; init; }
}

/// <summary>Declared default entry <c>{u16 default id, value}</c> that follows failsafe/optimal in a control record.</summary>
public sealed class SpfDeclaredDefault
{
    public ushort DefaultId { get; init; }
    public ulong? Value { get; set; }
    public int ValueOffset { get; init; }
    public int ValueWidth { get; init; }
}

/// <summary>
/// Control record of a <c>$SPF</c> Setupdata section (AMI setupdata.ts model). Widths of failsafe/optimal and the
/// declared-default list are read from the record itself, not assumed to be 1 byte.
/// </summary>
public sealed class SpfControl
{
    public int Offset { get; init; }
    public ushort Type { get; init; }
    public ushort QuestionId { get; init; }
    public ushort? TargetPage { get; init; }
    public ushort OwnPage { get; init; }
    public ushort HelpId { get; init; }
    public ushort PromptId { get; init; }
    /// <summary>u32 flags at +0x1C; low byte: bit0 shown, bit3 reset-required, bit5 callback, bit6 default-in-condition,
    /// bits 1/2/4 the (unproven) access level.</summary>
    public uint Flags { get; init; }
    public uint VariableIndex { get; init; }
    /// <summary>Offset of the opcode inside the form package, counted from the 4-byte package header.</summary>
    public int IfrOffset { get; init; }
    public long ConditionDistance { get; init; }
    /// <summary>0x40..0x70 record: failsafe at +0x40, optimal at +0x40+failsafeWidth, then declared defaults.</summary>
    public int FailsafeWidth { get; init; }
    public int OptimalWidth { get; init; }
    public int FailsafeOffset { get; init; }
    public int OptimalOffset { get; init; }
    /// <summary>End offset of the variable-length record (after declared defaults), absolute in the source buffer.</summary>
    public int RecordEnd { get; set; }
    public ulong? Failsafe { get; init; }
    public ulong? Optimal { get; init; }
    public List<SpfDeclaredDefault> Declared { get; } = new();
    /// <summary>Owning page's form id (0 when the control was not referenced by a page).</summary>
    public ushort PageFormId { get; init; }
    public int PageIndex { get; init; }
    public int PageRecordOffset { get; init; }
}

public sealed class SpfPage
{
    public int Index { get; init; }
    public int Offset { get; init; }
    public int FormSetIndex { get; init; }
    public ushort FormId { get; init; }
    public ushort TitleId { get; init; }
    public ushort ParentPage { get; init; }
    public ushort VariableIndex { get; init; }
    public List<SpfControl> Controls { get; } = new();
}

/// <summary>
/// Parsed AMI <c>$SPF</c> Setupdata section (version 0x200 UEFI forms, or 0x102 EFI Framework forms).
/// Layout: docs/ami-data-format.md section 1 and aptio-sim packages/firmware-core/src/ami/setupdata.ts.
/// All offsets on the objects are absolute offsets inside the source buffer (section body start + field offset).
/// </summary>
public sealed class SpfSetupData
{
    public const ushort VersionUefi = 0x200;
    public const ushort VersionFramework = 0x102;
    public const int HeaderSize = 0x48;
    public const int PageHeader = 0x20;
    public const int ControlHeader = 0x40;
    private const int MaxPages = 8192;
    private const int MaxControls = 400_000;
    private const int MaxVariables = 4096;
    private const int MaxFormSets = 1024;
    private const int MaxProblems = 50;

    /// <summary>Offset of the <c>$SPF</c> section body inside the source buffer.</summary>
    public int Base { get; private init; }
    public ushort Version { get; private init; }
    public Guid? LayoutGuid { get; private set; }
    public List<SpfFormSet> FormSets { get; } = new();
    public List<SpfVariable> Variables { get; } = new();
    public List<SpfPage> Pages { get; } = new();
    public List<string> Problems { get; } = new();
    /// <summary>Highest offset reached by any parsed control record (used to bound raw-ROM slices).</summary>
    public int DataEnd { get; private set; }
    public bool IsFramework => Version == VersionFramework;
    public int LayoutGuidOffset => Base + 0x14;

    public static bool IsSetupData(byte[] d, int at = 0)
    {
        if (d == null) return false;
        if (at < 0 || at + HeaderSize > d.Length) return false;
        return d[at] == (byte)'$' && d[at + 1] == (byte)'S' && d[at + 2] == (byte)'P' && d[at + 3] == (byte)'F';
    }

    /// <summary>Finds the first plausible <c>$SPF</c> section in a buffer (content, not GUID, discovery).</summary>
    public static SpfSetupData? TryFind(byte[] blob, int searchFrom = 0, int searchEnd = -1)
    {
        if (blob == null || blob.Length < HeaderSize) return null;
        if (searchEnd < 0 || searchEnd > blob.Length) searchEnd = blob.Length;
        if (searchFrom < 0) searchFrom = 0;
        ReadOnlySpan<byte> sig = "$SPF"u8;
        int p = searchFrom;
        while (p + HeaderSize <= searchEnd)
        {
            int hit = blob.AsSpan(p, searchEnd - p).IndexOf(sig);
            if (hit < 0) return null;
            int at = p + hit;
            var sd = TryParse(blob, at);
            if (sd != null && (sd.Version == VersionUefi || sd.Version == VersionFramework)
                && sd.FormSets.Count > 0 && sd.Pages.Count > 0 && sd.Pages.Any(pg => pg.Controls.Count > 0))
                return sd;
            p = at + 1;
        }
        return null;
    }

    /// <summary>
    /// Parses a <c>$SPF</c> section starting at <paramref name="baseOffset"/> (absolute offset in <paramref name="d"/>).
    /// Never throws: returns null only when the signature/basic tables are unusable; other damage is recorded in
    /// <see cref="Problems"/> and parsing continues with the records that fit.
    /// </summary>
    public static SpfSetupData? TryParse(byte[] d, int baseOffset = 0)
    {
        if (!IsSetupData(d, baseOffset)) return null;
        int len = d.Length;
        int b = baseOffset;
        var sd = new SpfSetupData { Base = b, Version = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(b + 4, 2)) };
        void Problem(string text) { if (sd.Problems.Count < MaxProblems) sd.Problems.Add(text); }

        if (sd.Version != VersionUefi && sd.Version != VersionFramework)
            Problem($"Unknown setupdata version 0x{sd.Version:x4}");
        if (b + 0x24 <= len) sd.LayoutGuid = new Guid(d.AsSpan(b + 0x14, 16));

        uint pagesAtRel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(b + 0x2c, 4));
        uint controlsAtRel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(b + 0x30, 4));
        uint variablesAtRel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(b + 0x34, 4));
        uint sizesAtRel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(b + 0x38, 4));
        uint formSetsAtRel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(b + 0x40, 4));

        bool Inside(long at, long length) => at >= b + HeaderSize && length >= 0 && at + length <= len;
        if (pagesAtRel > int.MaxValue - b || controlsAtRel > int.MaxValue - b)
        {
            Problem("The setupdata tables lie outside the section");
            return null;
        }
        int pagesAt = b + (int)pagesAtRel;
        int controlsAt = b + (int)controlsAtRel;
        if (!Inside(pagesAt, 4) || !Inside(controlsAt, 0))
        {
            Problem("The setupdata tables lie outside the section");
            return null;
        }

        // Table of `count` offsets, each relative to `at`, or to `offsetBase` when given.
        List<int> Table(long at, int max, string what, long offsetBase)
        {
            var result = new List<int>();
            if (at > int.MaxValue || !Inside(at, 4)) { Problem($"The {what} table lies outside the section"); return result; }
            uint rawCount = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)at, 4));
            long room = (len - at - 4) / 4;
            long count = rawCount;
            if (rawCount > max || count > room)
            {
                Problem($"The {what} table claims {rawCount} entries");
                count = Math.Min(Math.Min(max, room), rawCount);
                if (count < 0) count = 0;
            }
            for (int i = 0; i < count; i++)
            {
                long rel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)at + 4 + 4 * i, 4));
                long off = offsetBase + rel;
                result.Add(off > int.MaxValue ? -1 : (int)off);
            }
            return result;
        }

        int formSetsAt = (int)Math.Min(int.MaxValue, b + (long)formSetsAtRel);
        long sizesAt = b + (long)sizesAtRel;
        if (formSetsAtRel <= int.MaxValue)
        {
            var fsOffsets = Table(formSetsAt, MaxFormSets, "form set", formSetsAt);
            for (int i = 0; i < fsOffsets.Count; i++)
            {
                int o = fsOffsets[i];
                if (o < 0 || !Inside(o, 20)) continue;
                int? pkgLen = null;
                if (i > 0 && Inside(sizesAt, 8L * i))
                    pkgLen = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)sizesAt + 8 * (i - 1), 4)));
                sd.FormSets.Add(new SpfFormSet
                {
                    Guid = new Guid(d.AsSpan(o, 16)),
                    Offset = o,
                    ClassValue = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 16, 4)),
                    PackageLength = pkgLen,
                });
            }
        }

        if (variablesAtRel <= int.MaxValue)
        {
            int variablesAt = b + (int)variablesAtRel;
            foreach (int o in Table(variablesAt, MaxVariables, "variable", variablesAt))
            {
                if (o < 0 || !Inside(o, 0x7c)) { Problem("A variable record lies outside the section"); continue; }
                var name = new StringBuilder();
                for (int i = o + 0x10; i < o + 0x60; i += 2)
                {
                    ushort c = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(i, 2));
                    if (c == 0) break;
                    name.Append((char)c);
                }
                uint store = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 0x64, 4));
                sd.Variables.Add(new SpfVariable
                {
                    Guid = new Guid(d.AsSpan(o, 16)),
                    Name = name.ToString(),
                    Attributes = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 0x60, 4)),
                    VarStoreId = store == 0xffff ? null : store,
                    Size = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 0x78, 4)),
                    Offset = o,
                });
            }
        }

        // Page offsets count from the start of the section, control offsets from the control table.
        var pageOffsets = Table(pagesAt, MaxPages, "page", b);
        int totalControls = 0;
        foreach (int o in pageOffsets)
        {
            if (o < 0 || !Inside(o, PageHeader)) { Problem("A page record lies outside the section"); continue; }
            uint rawCount = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 0x1c, 4));
            long room = (len - o - PageHeader) / 4;
            long count = rawCount;
            if (count > room) { Problem($"A page claims {rawCount} controls"); count = 0; }
            if (totalControls + count > MaxControls) { Problem("Too many controls; the rest is skipped"); count = 0; }
            totalControls += (int)count;

            var page = new SpfPage
            {
                Index = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 0x10, 2)),
                Offset = o,
                FormSetIndex = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 8, 2)),
                FormId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 10, 2)),
                TitleId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 14, 2)),
                ParentPage = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 0x12, 2)),
                VariableIndex = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 0x18, 2)),
            };
            for (int i = 0; i < count; i++)
            {
                long rel = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + PageHeader + 4 * i, 4));
                long cLong = controlsAt + rel;
                if (cLong > int.MaxValue) { Problem("A control record lies outside the section"); continue; }
                int c = (int)cLong;
                if (!Inside(c, ControlHeader)) { Problem("A control record lies outside the section"); continue; }
                var control = ReadControl(d, c, page, Problem);
                page.Controls.Add(control);
                if (control.RecordEnd > sd.DataEnd) sd.DataEnd = Math.Min(control.RecordEnd, len);
            }
            sd.Pages.Add(page);
        }
        return sd;
    }

    private static SpfControl ReadControl(byte[] d, int c, SpfPage page, Action<string> problem)
    {
        int failsafeWidth = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x38, 2));
        int optimalWidth = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x3a, 2));
        ushort target = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x18, 2));
        int at = c + ControlHeader;

        ulong? Take(int width)
        {
            if (width <= 0) return null;
            ulong? value = at + width <= d.Length ? ReadValue(d, at, width) : null;
            at += width;
            return value;
        }

        ulong? failsafe = Take(failsafeWidth);
        ulong? optimal = Take(optimalWidth);

        var control = new SpfControl
        {
            Offset = c,
            Type = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x14, 2)),
            QuestionId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x0c, 2)),
            TargetPage = target == 0xffff ? null : target,
            OwnPage = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x16, 2)),
            HelpId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x20, 2)),
            PromptId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(c + 0x3c, 2)),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(c + 0x1c, 4)),
            VariableIndex = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(c + 0x08, 4)),
            IfrOffset = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(c + 0x28, 4))),
            ConditionDistance = (long)BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(c + 0x30, 8)),
            FailsafeWidth = failsafeWidth,
            OptimalWidth = optimalWidth,
            FailsafeOffset = c + 0x40,
            OptimalOffset = c + 0x40 + failsafeWidth,
            Failsafe = failsafe,
            Optimal = optimal,
            PageFormId = page.FormId,
            PageIndex = page.Index,
            PageRecordOffset = page.Offset,
            RecordEnd = c + ControlHeader,
        };

        // Aptio IV leaves the count at 0 and stores no list. Ids: standard, manufacturing, safe, vendor.
        uint rawDeclared = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(c + 0x10, 4));
        int declaredCount = (int)Math.Min(rawDeclared, 16u);
        if (optimalWidth > 0)
        {
            for (int i = 0; i < declaredCount; i++)
            {
                if (at + 2 > d.Length) break;
                ushort defaultId = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(at, 2));
                at += 2;
                int valueOff = at;
                ulong? value = Take(optimalWidth);
                if (value.HasValue)
                {
                    control.Declared.Add(new SpfDeclaredDefault
                    {
                        DefaultId = defaultId,
                        Value = value,
                        ValueOffset = valueOff,
                        ValueWidth = optimalWidth,
                    });
                }
            }
            // Declared list must fit inside the record; the record end is variable, so only warn when the
            // arithmetic itself did not fit in the buffer.
            if (at > d.Length) problem("A declared default list runs past the section end");
        }
        control.RecordEnd = Math.Min(at, d.Length);
        return control;
    }

    /// <summary>Reads a value of width 1/2/4/8; any other width means "no value" (undefined).</summary>
    public static ulong? ReadValue(byte[] d, int o, int width)
    {
        if (o < 0 || width <= 0 || o + width > d.Length) return null;
        switch (width)
        {
            case 1: return d[o];
            case 2: return BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o, 2));
            case 4: return BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));
            case 8: return BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(o, 8));
            default: return null;
        }
    }

    /// <summary>Type-code mapping used for the IFR-kind sanity check (option list covers OneOf and CheckBox).</summary>
    public static bool TypeMatches(SpfControl control, BKind kind)
    {
        ushort t = control.Type;
        return kind switch
        {
            BKind.OneOf => t == 6,
            BKind.CheckBox => t == 6,
            BKind.Numeric => t == 0xB,
            BKind.String => t == 0x13 || t == 0xD,
            BKind.Ref => t == 1,
            _ => true,
        };
    }

    private static int ToInt(uint v) => v > int.MaxValue ? int.MaxValue : (int)v;
}
