using System.Text;

namespace BiosStudio.Engines.Uefi.Hii;

public sealed class IfrParseFail : Exception
{
    public IfrParseFail(string what) : base(what) { }
}

internal sealed class IfrReader
{
    public readonly byte[] B;
    public int P;
    public readonly int End;

    public IfrReader(byte[] b, int p, int end) { B = b; P = p; End = end; }
    public int Rem => End - P;

    public byte U8()
    {
        if (P + 1 > End) throw new IfrParseFail("u8");
        return B[P++];
    }

    public ushort U16()
    {
        if (P + 2 > End) throw new IfrParseFail("u16");
        ushort v = (ushort)(B[P] | (B[P + 1] << 8));
        P += 2;
        return v;
    }

    public uint U32()
    {
        if (P + 4 > End) throw new IfrParseFail("u32");
        uint v = (uint)B[P] | ((uint)B[P + 1] << 8) | ((uint)B[P + 2] << 16) | ((uint)B[P + 3] << 24);
        P += 4;
        return v;
    }

    public ulong U64()
    {
        if (P + 8 > End) throw new IfrParseFail("u64");
        ulong v = B[P] | ((ulong)B[P + 1] << 8) | ((ulong)B[P + 2] << 16) | ((ulong)B[P + 3] << 24)
                | ((ulong)B[P + 4] << 32) | ((ulong)B[P + 5] << 40) | ((ulong)B[P + 6] << 48) | ((ulong)B[P + 7] << 56);
        P += 8;
        return v;
    }

    public void Skip(int n)
    {
        if (P + n > End) throw new IfrParseFail("skip");
        P += n;
    }

    public string TakeName()
    {
        int s = P;
        while (P < End && B[P] != 0) P++;
        if (P >= End) throw new IfrParseFail("name-no-nul");
        string s2 = Encoding.UTF8.GetString(B, s, P - s);
        P++;
        return s2;
    }
}

public static class IfrOpcodes
{
    private static readonly string[] Names =
    {
        "Unknown(0)",
        "Form", "Subtitle", "Text", "Image", "OneOf", "CheckBox", "Numeric", "Password", "OneOfOption",
        "SuppressIf", "Locked", "Action", "ResetButton", "FormSet", "Ref", "NoSubmitIf", "InconsistentIf",
        "EqIdVal", "EqIdId", "EqIdValList", "And", "Or", "Not", "Rule", "GrayOutIf", "Date", "Time", "String",
        "Refresh", "DisableIf", "Animation", "ToLower", "ToUpper", "Map", "OrderedList", "VarStore",
        "VarStoreNameValue", "VarStoreEfi", "VarStoreDevice", "Version", "End", "Match", "Get", "Set",
        "Read", "Write", "Equal", "NotEqual", "GreaterThan", "GreaterEqual", "LessThan", "LessEqual",
        "BitwiseAnd", "BitwiseOr", "BitwiseNot", "ShiftLeft", "ShiftRight", "Add", "Substract", "Multiply",
        "Divide", "Modulo", "RuleRef", "QuestionRef1", "QuestionRef2", "Uint8", "Uint16", "Uint32", "Uint64",
        "True", "False", "ToUint", "ToString", "ToBoolean", "Mid", "Find", "Token", "StringRef1", "StringRef2",
        "Conditional", "QuestionRef3", "Zero", "One", "Ones", "Undefined", "Length", "Dup", "This", "Span",
        "Value", "Default", "DefaultStore", "FormMap", "Catenate", "Guid", "Security", "ModalTag", "RefreshId",
        "WarningIf", "Match2",
    };

    public static string Name(byte code) => code < Names.Length ? Names[code] : $"Unknown({code})";
}

public sealed class IfrOp
{
    public int Offset { get; set; }
    public byte Code { get; set; }
    public int Length { get; set; }
    public bool ScopeStart { get; set; }
    public bool HasData { get; set; }
    public int DataOff { get; set; }
    public int DataLen { get; set; }
    public HiiFields? F { get; set; }
}

public static class IfrOps
{
    public static List<IfrOp> ParseOperations(byte[] blob, int off, int end)
    {
        var ops = new List<IfrOp>();
        int p = off;
        while (p < end)
        {
            if (p + 2 > end) break;
            int lenRaw = blob[p + 1];
            int len = lenRaw & 0x7F;
            if (len < 2) break;
            if (p + len > end) break;
            var op = new IfrOp
            {
                Offset = p,
                Code = blob[p],
                Length = len,
                ScopeStart = (lenRaw & 0x80) != 0,
            };
            if (len > 2)
            {
                op.HasData = true;
                op.DataOff = p + 2;
                op.DataLen = len - 2;
            }
            ops.Add(op);
            p += len;
        }
        if (ops.Count == 0) throw new IfrParseFail("no-ops");
        return ops;
    }

    public static string RawHex(IfrOp op, byte[] blob)
    {
        int rawLen = op.ScopeStart ? op.Length | 0x80 : op.Length;
        var sb = new StringBuilder();
        sb.Append("{ ").Append(op.Code.ToString("X2")).Append(' ').Append(rawLen.ToString("X2"));
        if (op.HasData)
            for (int k = 0; k < op.DataLen; k++)
                sb.Append(' ').Append(blob[op.DataOff + k].ToString("X2"));
        sb.Append(" }");
        return sb.ToString();
    }
}

public sealed class IfrGuidRec
{
    public uint D1 { get; init; }
    public ushort D2 { get; init; }
    public ushort D3 { get; init; }
    public byte[] D4 { get; init; } = new byte[8];

    public bool IsTiano => D1 == 0x0F0B1735u && D2 == 0x87A0 && D3 == 0x4193
        && D4[0] == 0xB2 && D4[1] == 0x66 && D4[2] == 0x53 && D4[3] == 0x8C
        && D4[4] == 0x38 && D4[5] == 0xAF && D4[6] == 0x48 && D4[7] == 0xCE;

    public bool IsFramework => D1 == 0x1A5DCA31u && D2 == 0x11D5 && D3 == 0x3149
        && D4[0] == 0xB7 && D4[1] == 0x82 && D4[2] == 0xAE && D4[3] == 0x6B
        && D4[4] == 0x2B && D4[5] == 0x17 && D4[6] == 0x8C && D4[7] == 0xD7;

    public Guid ToGuid() => new((int)D1, (short)D2, (short)D3, D4[0], D4[1], D4[2], D4[3], D4[4], D4[5], D4[6], D4[7]);

    public override string ToString() =>
        string.Format("{0:X8}-{1:X4}-{2:X4}-{3:X2}{4:X2}-{5:X2}{6:X2}{7:X2}{8:X2}{9:X2}{10:X2}",
            D1, D2, D3, D4[0], D4[1], D4[2], D4[3], D4[4], D4[5], D4[6], D4[7]);
}

public sealed class HiiFields
{
    public ushort? FormId, TitleStringId;
    public ushort? SubtitlePrompt, SubtitleHelp;
    public byte? SubtitleFlags;
    public ushort? TextPrompt, TextHelp, TextId;
    public ushort? ImageId;
    public ushort? Psid, Hsid, Qid, Vsid, Vsin;
    public byte? QFlags;
    public byte? Flags;
    public long? G0, G1, G2;
    public int GrpSize;
    public ushort? MinSize, MaxSize;
    public byte? StrMinSize, StrMaxSize;
    public ushort? OptionStringId;
    public byte? TvTag;
    public object? TvValue;
    public ushort? Prompt, Help;
    public ushort? ConfigStringId;
    public ushort? ResetDefaultId;
    public IfrGuidRec? FormSetGuid;
    public ushort? FsTitle, FsHelp;
    public byte? FsFlags;
    public List<IfrGuidRec>? FsClassGuids;
    public ushort? RefFid, RefRQid, RefDpid;
    public IfrGuidRec? RefFsg;
    public ushort? ErrorStringId;
    public ushort? EqQuestionId, EqValue, EqOtherId, EqLen;
    public List<ushort>? EqValues;
    public byte? RuleId;
    public IfrGuidRec? VsGuid;
    public ushort? VsId, VsSize, VsInfo;
    public string? VsName;
    public uint? VsEfiAttrs;
    public ushort? VsDevicePathId;
    public byte? VsType;
    public byte? U8Val;
    public ushort? U16Val;
    public uint? U32Val;
    public ulong? U64Val;
    public byte? FormatByte;
    public ushort? FmFormId;
    public List<(ushort TitleId, IfrGuidRec M)>? FmMethods;
    public IfrGuidRec? GuidOpGuid;
    public byte? GuidExt;
    public byte[]? GuidRest;
    public ushort? EdkQuestionId;
    public byte[]? EdkRest;
    public IfrGuidRec? PlainGuid;
    public ushort? WarnStringId;
    public byte? WarnTimeout;

    public sealed class TimeT { public byte H, M, S; }
    public sealed class DateT { public ushort Year; public byte Month, Day; }
    public sealed class HiiRefRec { public ushort? Qid, Fid, Dpid; public IfrGuidRec? Fsg; }
}

public static class IfrParsers
{
    public static bool TryParseFields(byte[] blob, IfrOp op)
    {
        if (!op.HasData) return false;
        var f = new HiiFields();
        var r = new IfrReader(blob, op.DataOff, op.DataOff + op.DataLen);
        try
        {
            switch (op.Code)
            {
                case 0x01: f.FormId = r.U16(); f.TitleStringId = r.U16(); break;
                case 0x02: f.SubtitlePrompt = r.U16(); f.SubtitleHelp = r.U16(); f.SubtitleFlags = r.U8(); break;
                case 0x03: f.TextPrompt = r.U16(); f.TextHelp = r.U16(); f.TextId = r.U16(); break;
                case 0x04: f.ImageId = r.U16(); break;
                case 0x05: ParseQuestion7(r, f); ParseCondGroup(r, f); break;
                case 0x06: ParseQuestion7(r, f); break;
                case 0x07: ParseQuestion7(r, f); ParseCondGroup(r, f); break;
                case 0x08: ParseQuestion6(r, f); f.MinSize = r.U16(); f.MaxSize = r.U16(); break;
                case 0x09: ParseOneOfOption(r, f); break;
                case 0x0C: ParseAction(r, f); break;
                case 0x0D: f.Prompt = r.U16(); f.Help = r.U16(); f.ResetDefaultId = r.U16(); break;
                case 0x0E: ParseFormSet(r, f); break;
                case 0x0F: ParseRef(r, f); break;
                case 0x10: case 0x11: f.ErrorStringId = r.U16(); break;
                case 0x12: f.EqQuestionId = r.U16(); f.EqValue = r.U16(); break;
                case 0x13: f.EqQuestionId = r.U16(); f.EqOtherId = r.U16(); break;
                case 0x14:
                    f.EqQuestionId = r.U16(); f.EqLen = r.U16();
                    f.EqValues = new List<ushort>();
                    for (int k = 0; k < f.EqLen.Value; k++) f.EqValues.Add(r.U16());
                    break;
                case 0x18: f.RuleId = r.U8(); break;
                case 0x1A: case 0x1B: ParseQuestion7(r, f); break;
                case 0x1C: ParseQuestion6(r, f); f.StrMinSize = r.U8(); f.StrMaxSize = r.U8(); f.Flags = r.U8(); break;
                case 0x1D: f.U8Val = r.U8(); break;
                case 0x1F: f.U16Val = r.U16(); break;
                case 0x23: ParseQuestion6(r, f); f.U8Val = r.U8(); f.Flags = r.U8(); break;
                case 0x24: f.VsGuid = ParseGuid(r); f.VsId = r.U16(); f.VsSize = r.U16(); f.VsName = r.TakeName(); break;
                case 0x25: f.VsId = r.U16(); f.VsGuid = ParseGuid(r); break;
                case 0x26: ParseVarStoreEfi(r, f); break;
                case 0x27: f.VsDevicePathId = r.U16(); break;
                case 0x28: f.U16Val = r.U16(); break; // EFI_IFR_VERSION
                case 0x2A: f.PlainGuid = ParseGuid(r); break;
                case 0x2B: case 0x2C: case 0x2D: case 0x2E: f.VsId = r.U16(); f.VsInfo = r.U16(); f.VsType = r.U8(); break;
                case 0x3F: f.RuleId = r.U8(); break;
                case 0x40: case 0x41: f.EqQuestionId = r.U16(); break;
                case 0x42: f.U8Val = r.U8(); break;
                case 0x43: f.U16Val = r.U16(); break;
                case 0x44: f.U32Val = r.U32(); break;
                case 0x45: f.U64Val = r.U64(); break;
                case 0x49: case 0x4C: f.FormatByte = r.U8(); break;
                case 0x4E: case 0x4F: f.U16Val = r.U16(); break;
                case 0x51: ParseQuestionRef3(r, f); break;
                case 0x59: f.Flags = r.U8(); break;
                case 0x5B: f.ResetDefaultId = r.U16(); f.TvValue = ParseTypeValue(r, f); break;
                case 0x5C: f.U16Val = r.U16(); f.ResetDefaultId = r.U16(); break;
                case 0x5D: ParseFormMap(r, f); break;
                case 0x5F: ParseGuidOp(r, f); break;
                case 0x60: case 0x62: case 0x64: f.PlainGuid = ParseGuid(r); break;
                case 0x61: f.U16Val = r.U16(); break; // EFI_IFR_MODAL_TAG
                case 0x63: f.WarnStringId = r.U16(); f.WarnTimeout = r.U8(); break;
                default: return true;
            }
        }
        catch (IfrParseFail) { return false; }
        op.F = f;
        return true;
    }

    private static void ParseQuestion6(IfrReader r, HiiFields f)
    {
        f.Psid = r.U16(); f.Hsid = r.U16(); f.Qid = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
    }

    private static void ParseQuestion7(IfrReader r, HiiFields f)
    {
        ParseQuestion6(r, f);
        f.Flags = r.U8();
    }

    private static void ParseCondGroup(IfrReader r, HiiFields f)
    {
        switch ((f.Flags ?? 0) & 3)
        {
            case 0: f.G0 = r.U8(); f.G1 = r.U8(); f.G2 = r.U8(); f.GrpSize = 1; break;
            case 1: f.G0 = r.U16(); f.G1 = r.U16(); f.G2 = r.U16(); f.GrpSize = 2; break;
            case 2: f.G0 = r.U32(); f.G1 = r.U32(); f.G2 = r.U32(); f.GrpSize = 4; break;
            case 3: f.G0 = (long)r.U64(); f.G1 = (long)r.U64(); f.G2 = (long)r.U64(); f.GrpSize = 8; break;
        }
    }

    private static void ParseOneOfOption(IfrReader r, HiiFields f)
    {
        f.OptionStringId = r.U16();
        f.Flags = r.U8();
        f.TvValue = ParseTypeValue(r, f);
    }

    private static void ParseAction(IfrReader r, HiiFields f)
    {
        f.Prompt = r.U16(); f.Help = r.U16();
        f.EqQuestionId = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
        int entryLen = r.Rem;
        f.ConfigStringId = entryLen >= 2 ? r.U16() : null;
    }

    private static void ParseRef(IfrReader r, HiiFields f)
    {
        f.Psid = r.U16(); f.Hsid = r.U16(); f.Qid = r.U16(); f.Vsid = r.U16(); f.Vsin = r.U16();
        f.QFlags = r.U8();
        int entryLen = r.Rem;
        f.RefFid = entryLen >= 2 ? r.U16() : null;
        f.RefRQid = entryLen >= 4 ? r.U16() : null;
        f.RefFsg = entryLen >= 20 ? ParseGuid(r) : null;
        // EFI_IFR_REF4 carries exactly 22 data bytes after the question header (FormId, QuestionId, Guid, DevicePath).
        f.RefDpid = entryLen >= 22 ? r.U16() : null;
    }

    private static IfrGuidRec ParseGuid(IfrReader r)
    {
        uint d1 = r.U32(); ushort d2 = r.U16(); ushort d3 = r.U16();
        var d4 = new byte[8];
        for (int k = 0; k < 8; k++) d4[k] = r.U8();
        return new IfrGuidRec { D1 = d1, D2 = d2, D3 = d3, D4 = d4 };
    }

    private static void ParseFormSet(IfrReader r, HiiFields f)
    {
        f.FormSetGuid = ParseGuid(r);
        f.FsTitle = r.U16();
        f.FsHelp = r.U16();
        if (r.Rem > 0)
        {
            f.FsFlags = r.U8();
            int n = f.FsFlags.Value & 3;
            f.FsClassGuids = new List<IfrGuidRec>();
            for (int k = 0; k < n; k++) f.FsClassGuids.Add(ParseGuid(r));
        }
    }

    private static void ParseVarStoreEfi(IfrReader r, HiiFields f)
    {
        int entryLen = r.Rem;
        f.VsId = r.U16();
        f.VsGuid = ParseGuid(r);
        f.VsEfiAttrs = r.U32();
        if (entryLen >= 24) f.VsSize = r.U16();
        if (entryLen >= 26) f.VsName = r.TakeName();
    }

    private static void ParseQuestionRef3(IfrReader r, HiiFields f)
    {
        int entryLen = r.Rem;
        f.RefDpid = entryLen >= 2 ? r.U16() : null;
        f.RefFsg = entryLen >= 18 ? ParseGuid(r) : null;
    }

    private static object? ParseTypeValue(IfrReader r, HiiFields f)
    {
        byte tag = r.U8();
        f.TvTag = tag;
        switch (tag)
        {
            case 0x00: return r.U8();
            case 0x01: return r.U16();
            case 0x02: return r.U32();
            case 0x03: return r.U64();
            case 0x04: return r.U8() != 0;
            case 0x05: return new HiiFields.TimeT { H = r.U8(), M = r.U8(), S = r.U8() };
            case 0x06: return new HiiFields.DateT { Year = r.U16(), Month = r.U8(), Day = r.U8() };
            case 0x07: return r.U16();
            case 0x08: return null;
            case 0x09: return null;
            case 0x0A: return r.U16();
            case 0x0B:
            {
                int n = r.Rem;
                var b = new byte[n];
                Buffer.BlockCopy(r.B, r.P, b, 0, n);
                r.Skip(n);
                return b;
            }
            case 0x0C: return ParseHiiRef(r);
            default: return null;
        }
    }

    private static HiiFields.HiiRefRec ParseHiiRef(IfrReader r)
    {
        int entryLen = r.Rem;
        return new HiiFields.HiiRefRec
        {
            Qid = entryLen >= 2 ? r.U16() : null,
            Fid = entryLen >= 4 ? r.U16() : null,
            Fsg = entryLen >= 20 ? ParseGuid(r) : null,
            // EFI_HII_REF (TypeValue tag 0x0C) is 22 bytes total: Qid, Fid, Guid, DevicePath.
            Dpid = entryLen >= 22 ? r.U16() : null,
        };
    }

    private static void ParseFormMap(IfrReader r, HiiFields f)
    {
        f.FmFormId = r.U16();
        f.FmMethods = new List<(ushort, IfrGuidRec)>();
        while (r.Rem >= 18)
            f.FmMethods.Add((r.U16(), ParseGuid(r)));
        if (f.FmMethods.Count == 0) throw new IfrParseFail("formmap-no-methods");
    }

    private static void ParseGuidOp(IfrReader r, HiiFields f)
    {
        f.GuidOpGuid = ParseGuid(r);
        int n = r.Rem;
        f.GuidRest = new byte[n];
        Buffer.BlockCopy(r.B, r.P, f.GuidRest, 0, n);
        if (n > 0) f.GuidExt = r.B[r.P];
        if (n > 1)
        {
            f.EdkRest = new byte[n - 1];
            Buffer.BlockCopy(r.B, r.P + 1, f.EdkRest, 0, n - 1);
        }
        f.EdkQuestionId = n > 3 ? (ushort)(r.B[r.P + 1] | (r.B[r.P + 2] << 8)) : null;
    }
}
