using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Recipes;

/// <summary>
/// One option-ROM record of the AMI CSM module (FFS file GUID A062CF1F / UI "CSMCORE") RAW section
/// table. Record layout: <c>{u16 0x0020, u16 vendorId, u16 deviceId, u32 romSize}</c> immediately
/// followed by the PCI option ROM image (<c>55 AA</c> + PCIR).
/// </summary>
internal sealed class CsmOpromRecord
{
    public int Index { get; init; }
    /// <summary>Offset of the 10-byte record header inside the RAW section payload.</summary>
    public int HeaderOffset { get; init; }
    /// <summary>Offset of the option ROM image inside the RAW section payload.</summary>
    public int RomOffset => HeaderOffset + CsmOpromTable.RecordHeaderLength;
    public ushort Marker { get; init; }
    public ushort VendorId { get; init; }
    public ushort DeviceId { get; init; }
    /// <summary>ROM size from the record's u32 size field.</summary>
    public int Size { get; init; }
    /// <summary>PCIR identity of the ROM actually stored in the record (may differ from <see cref="VendorId"/>:<see cref="DeviceId"/>).</summary>
    public OptionRomEntry? Rom { get; init; }
    /// <summary>True for an Intel (8086) LAN / PXE option ROM record.</summary>
    public bool IsIntelLan { get; init; }
    /// <summary>First printable banner string (Boot Agent / PXE / AMT / LAN) found in the ROM, or "".</summary>
    public string Banner { get; init; } = "";

    public string Identity => $"{VendorId:X4}:{DeviceId:X4}";
}

/// <summary>
/// Parser / rebuilder for the legacy CSM option-ROM container stored in the RAW (0x19) section of
/// the AMI CSM module (<c>A062CF1F-8473-4AA3-8793-600BC4FFE9A8</c>, UI "CSMCORE", Aptio IV CSM
/// boards):
/// <code>
/// RAW payload = 0x1000A-byte legacy 16-bit CSM core prefix
///             + N x { u16 0x0020, u16 vid, u16 did, u32 size } + option ROM image
///             + 16-bit code tail
/// </code>
/// There are no absolute pointers to the option ROMs: the PE32 section, the prefix and the tail are
/// untouched by a replacement, so the record table can be re-packed (same-size or smaller ROM) and
/// the following records simply shift. The CSM locates the ROMs from these records at runtime.
/// </summary>
internal sealed class CsmOpromTable
{
    public const int PrefixLength = 0x1000A;
    public const ushort RecordMarker = 0x0020;
    public const int RecordHeaderLength = 10;
    public const string F2LayoutText = "not supported yet (pack layout F2)";

    /// <summary>Aptio V option-ROM pack module that stores oproms as FREEFORM_SUBTYPE_GUID sections (v2, not supported yet).</summary>
    public static readonly Guid OpromPackGuid = new("A0327FE0-1FDA-4E5B-905D-B510C45A61D0");

    private static readonly byte[] IfeTag = Encoding.ASCII.GetBytes("IFE$");

    public byte[] RawPayload { get; }
    public List<CsmOpromRecord> Records { get; }
    /// <summary>Offset inside <see cref="RawPayload"/> where the trailing 16-bit code blob starts.</summary>
    public int TailOffset { get; }
    public int TailLength => RawPayload.Length - TailOffset;
    public int IntelLanRecordCount => Records.Count(r => r.IsIntelLan);

    private CsmOpromTable(byte[] rawPayload, List<CsmOpromRecord> records, int tailOffset)
    {
        RawPayload = rawPayload;
        Records = records;
        TailOffset = tailOffset;
    }

    // ---------------------------------------------------------------- parse

    public static CsmOpromTable? TryParse(byte[]? rawPayload, out string? error)
    {
        error = null;
        if (rawPayload == null || rawPayload.Length < PrefixLength + RecordHeaderLength + 512)
        {
            error = $"RAW payload too small ({rawPayload?.Length ?? 0} B) for a CSM option-ROM table";
            return null;
        }
        if (rawPayload[0] != 0x01 || rawPayload[1] != 0x00 || rawPayload[2] != 0x00 || rawPayload[3] != 0x00)
        {
            error = $"CSM RAW prefix does not start with the expected 01 00 00 00 header (found {rawPayload[0]:X2} {rawPayload[1]:X2} {rawPayload[2]:X2} {rawPayload[3]:X2})";
            return null;
        }
        if (rawPayload.AsSpan(0, Math.Min(0x40, rawPayload.Length)).IndexOf(IfeTag) < 0)
        {
            error = "CSM RAW prefix has no IFE$ tag in its first 0x40 bytes";
            return null;
        }

        int len = rawPayload.Length;
        int p = PrefixLength;
        var records = new List<CsmOpromRecord>();
        while (p + RecordHeaderLength <= len)
        {
            ushort marker = BinaryPrimitives.ReadUInt16LittleEndian(rawPayload.AsSpan(p, 2));
            if (marker != RecordMarker) break;
            ushort vid = BinaryPrimitives.ReadUInt16LittleEndian(rawPayload.AsSpan(p + 2, 2));
            ushort did = BinaryPrimitives.ReadUInt16LittleEndian(rawPayload.AsSpan(p + 4, 2));
            uint sizeU = BinaryPrimitives.ReadUInt32LittleEndian(rawPayload.AsSpan(p + 6, 4));
            if (sizeU < 512 || (sizeU & 511) != 0 || sizeU > int.MaxValue ||
                (long)p + RecordHeaderLength + sizeU > len)
            {
                error = $"record {records.Count} at RAW+0x{p:X} ({vid:X4}:{did:X4}) is malformed: size {sizeU} does not fit the payload";
                return null;
            }
            int size = (int)sizeU;
            int romOff = p + RecordHeaderLength;
            var romSpan = rawPayload.AsSpan(romOff, size);
            if (romSpan[0] != 0x55 || romSpan[1] != 0xAA)
            {
                error = $"record {records.Count} at RAW+0x{p:X} ({vid:X4}:{did:X4}) has no 0x55AA option-ROM signature";
                return null;
            }
            if (!TryParseRecordRom(romSpan, out var entry) || entry == null)
            {
                error = $"record {records.Count} at RAW+0x{p:X} ({vid:X4}:{did:X4}) has no valid PCIR structure";
                return null;
            }
            bool isLan = IsIntelLan(vid, did, entry, romSpan);
            records.Add(new CsmOpromRecord
            {
                Index = records.Count,
                HeaderOffset = p,
                Marker = marker,
                VendorId = vid,
                DeviceId = did,
                Size = size,
                Rom = entry,
                IsIntelLan = isLan,
                Banner = ExtractBanner(romSpan),
            });
            p = romOff + size;
        }

        if (records.Count == 0)
        {
            error = $"no 0x0020 oprom record found at RAW+0x{PrefixLength:X}";
            return null;
        }
        return new CsmOpromTable(rawPayload, records, p);
    }

    // ---------------------------------------------------------------- identity helpers

    /// <summary>
    /// True when a PCIR class code denotes the PCI network base class (0x02). Some Intel option ROMs
    /// store the class code bytes big-endian (e.g. <c>00 00 02</c>) while standard ROMs store
    /// <c>02 00 00</c>; both orderings are accepted.
    /// </summary>
    public static bool IsNetworkClass(uint classCode) =>
        ((classCode >> 16) & 0xFF) == 0x02 || (classCode & 0xFF) == 0x02;

    /// <summary>
    /// Intel LAN record predicate: record vendor 0x8086 plus an Intel NIC device id range
    /// (0x10xx / 0x15xx), a network-class PCIR, or Boot Agent / PXE strings. The record's vid:did is
    /// a mapping hint and can differ from the stored ROM's own PCIR identity.
    /// </summary>
    public static bool IsIntelLan(ushort vid, ushort did, OptionRomEntry? rom, ReadOnlySpan<byte> romBytes)
    {
        if (vid != 0x8086) return false;
        int hi = did & 0xFF00;
        if (hi == 0x1000 || hi == 0x1500) return true;
        if (rom != null && IsNetworkClass(rom.ClassCode)) return true;
        return ContainsAscii(romBytes, "Boot Agent") || ContainsAscii(romBytes, "PXE");
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> haystack, string needle)
    {
        Span<byte> pat = stackalloc byte[needle.Length];
        for (int i = 0; i < needle.Length; i++) pat[i] = (byte)needle[i];
        return haystack.IndexOf(pat) >= 0;
    }

    /// <summary>
    /// Tolerant PCIR parse for ROMs already stored in a record (the record size can be smaller than
    /// the first image's PCIR image length on multi-image Marvell-type ROMs, so the strict
    /// <see cref="OptionRomParser.TryParseAt(ReadOnlySpan{byte}, int, out OptionRomEntry?)"/> bounds
    /// test is not applied here).
    /// </summary>
    internal static bool TryParseRecordRom(ReadOnlySpan<byte> rom, out OptionRomEntry? entry)
    {
        entry = null;
        if (rom.Length < 0x40) return false;
        if (rom[0] != 0x55 || rom[1] != 0xAA) return false;
        int po = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(0x18, 2));
        if (po < 0x1A || po > 0x1000 || po + 24 > rom.Length) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(po, 4)) != OptionRomParser.PcirSignature) return false;
        ushort structLen = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(po + 0x0A, 2));
        if (structLen < 24 || structLen > 64) return false;

        ushort vid = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(po + 4, 2));
        ushort did = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(po + 6, 2));
        uint classCode = (uint)(rom[po + 0x0D] | (rom[po + 0x0E] << 8) | (rom[po + 0x0F] << 16));
        ushort img512 = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(po + 0x10, 2));
        ushort codeRev = BinaryPrimitives.ReadUInt16LittleEndian(rom.Slice(po + 0x12, 2));
        byte codeType = rom[po + 0x14];
        byte indicator = rom[po + 0x15];
        int blocks = img512 > 0 ? img512 : rom[2];
        if (blocks == 0) return false;

        entry = new OptionRomEntry
        {
            Offset = 0,
            TotalSize = blocks * 512,
            InitSize512 = rom[2],
            PcirOffset = (ushort)po,
            VendorId = vid,
            DeviceId = did,
            StructureLength = structLen,
            StructureRevision = rom[po + 0x0C],
            ClassCode = classCode,
            ImageLength512 = img512,
            CodeRevision = codeRev,
            CodeType = codeType,
            Indicator = indicator,
            ChecksumValid = Checksums.VerifySum8(rom),
        };
        return true;
    }

    /// <summary>First printable banner string (Boot Agent / PXE / AMT / LAN), capped at 64 chars.</summary>
    public static string ExtractBanner(ReadOnlySpan<byte> rom)
    {
        string? fallback = null;
        for (int i = 0; i < rom.Length; i++)
        {
            byte b = rom[i];
            if (b < 0x20 || b > 0x7E) continue;
            int start = i;
            while (i < rom.Length && rom[i] >= 0x20 && rom[i] <= 0x7E) i++;
            int len = i - start;
            if (len < 6) continue;
            string s = Encoding.ASCII.GetString(rom.Slice(start, len)).Trim();
            if (s.Contains("Boot Agent", StringComparison.OrdinalIgnoreCase)
                || s.Contains("PXE", StringComparison.OrdinalIgnoreCase))
            {
                return s.Length > 64 ? s[..64] : s;
            }
            fallback ??= s.IndexOf("AMT", StringComparison.OrdinalIgnoreCase) >= 0
                         || s.IndexOf("LAN", StringComparison.OrdinalIgnoreCase) >= 0
                         || s.IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) >= 0
                ? s
                : null;
        }
        if (fallback == null) return "";
        return fallback.Length > 64 ? fallback[..64] : fallback;
    }

    // ---------------------------------------------------------------- rebuild

    /// <summary>
    /// Rebuilds the RAW payload with <paramref name="newRom"/> placed in record
    /// <paramref name="recordIndex"/>: the record's u32 size is updated and everything after the
    /// record (following records + tail) shifts. Same-size or smaller only; refuses growth past
    /// the record slot.
    /// </summary>
    public bool TryRebuildWithReplacement(int recordIndex, byte[]? newRom, out byte[]? newRawPayload, out string? error)
    {
        newRawPayload = null;
        error = null;
        if (recordIndex < 0 || recordIndex >= Records.Count)
        {
            error = $"oprom record index {recordIndex} is out of range (0..{Records.Count - 1})";
            return false;
        }
        if (newRom == null || newRom.Length == 0)
        {
            error = "replacement ROM is empty";
            return false;
        }
        if (newRom.Length < 512 || (newRom.Length & 511) != 0)
        {
            error = $"replacement ROM size {newRom.Length:N0} B is not a non-zero multiple of 512";
            return false;
        }
        var rec = Records[recordIndex];
        if (newRom.Length > rec.Size)
        {
            error = $"replacement ROM ({newRom.Length:N0} B) is larger than the target record slot ({rec.Size:N0} B); v1 supports same-size or smaller replacements only";
            return false;
        }

        int newLen = RawPayload.Length - rec.Size + newRom.Length;
        byte[] payload = new byte[newLen];
        Buffer.BlockCopy(RawPayload, 0, payload, 0, rec.HeaderOffset);
        int w = rec.HeaderOffset;
        Buffer.BlockCopy(RawPayload, rec.HeaderOffset, payload, w, RecordHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(w + 6, 4), (uint)newRom.Length);
        w += RecordHeaderLength;
        Buffer.BlockCopy(newRom, 0, payload, w, newRom.Length);
        w += newRom.Length;
        int tailStart = rec.RomOffset + rec.Size;
        int tailLen = RawPayload.Length - tailStart;
        Buffer.BlockCopy(RawPayload, tailStart, payload, w, tailLen);
        w += tailLen;
        if (w != newLen)
        {
            error = "internal error: rebuilt CSM RAW payload length mismatch";
            return false;
        }
        newRawPayload = payload;
        return true;
    }
}

/// <summary>
/// The decompressed CSM section stream: <c>PE32 (0x10) | RAW (0x19, oprom table) | UI (0x15,
/// "CSMCORE")</c> in any order (the RAW section is required). Rebuilds the stream after a RAW
/// payload change: updates the RAW section header size, re-aligns to 4 bytes and shifts the UI /
/// following sections.
/// </summary>
internal sealed class CsmInnerStream
{
    public byte[] Inner { get; }
    public IReadOnlyList<FfSection> Sections { get; }
    public FfSection RawSection { get; }
    public CsmOpromTable Table { get; }

    public int RawPayloadOffset => RawSection.Off + RawSection.HdrSize;
    public int RawPayloadLength => (int)RawSection.Size - RawSection.HdrSize;

    private CsmInnerStream(byte[] inner, IReadOnlyList<FfSection> sections, FfSection rawSection, CsmOpromTable table)
    {
        Inner = inner;
        Sections = sections;
        RawSection = rawSection;
        Table = table;
    }

    public static CsmInnerStream? TryParse(byte[]? inner, out string? error)
    {
        error = null;
        if (inner == null || inner.Length < 0x40)
        {
            error = "decoded CSM payload is empty or too small";
            return null;
        }
        List<FfSection> secs = FfWalker.ParseSectionStream(inner, 0, inner.Length);
        if (secs.Count == 0)
        {
            error = "decoded CSM payload is not a UEFI section stream";
            return null;
        }
        FfSection? rawSec = null;
        foreach (var s in secs)
        {
            if (s.Type == 0x19) { rawSec = s; break; }
        }
        if (rawSec == null)
        {
            error = "decoded CSM section stream has no RAW (0x19) oprom section";
            return null;
        }
        if (rawSec.HdrSize < 4 || rawSec.Size <= (uint)rawSec.HdrSize)
        {
            error = "CSM RAW section has an invalid header/size";
            return null;
        }
        int payLen = (int)rawSec.Size - rawSec.HdrSize;
        if ((long)rawSec.Off + rawSec.HdrSize + payLen > inner.Length)
        {
            error = "CSM RAW section extends past the decoded payload";
            return null;
        }
        byte[] rawPayload = new byte[payLen];
        Buffer.BlockCopy(inner, rawSec.Off + rawSec.HdrSize, rawPayload, 0, payLen);
        var table = CsmOpromTable.TryParse(rawPayload, out string? terr);
        if (table == null)
        {
            error = terr;
            return null;
        }
        return new CsmInnerStream(inner, secs, rawSec, table);
    }

    /// <summary>
    /// Rebuilds the decompressed CSM section stream with <paramref name="newRawPayload"/> in the RAW
    /// section: RAW header size updated (24-bit or extended), 4-byte alignment padding preserved,
    /// following sections (UI) shifted up/down verbatim.
    /// </summary>
    public byte[] RebuildWithRawPayload(byte[] newRawPayload)
    {
        ArgumentNullException.ThrowIfNull(newRawPayload);
        int newSize = RawSection.HdrSize + newRawPayload.Length;
        byte[] hdr = new byte[RawSection.HdrSize];
        Buffer.BlockCopy(Inner, RawSection.Off, hdr, 0, RawSection.HdrSize);
        if (RawSection.HdrSize == 4)
        {
            if (newSize >= 0xFFFFFF)
                throw new InvalidOperationException("rebuilt CSM RAW section exceeds the 24-bit section size field.");
            hdr[0] = (byte)newSize;
            hdr[1] = (byte)(newSize >> 8);
            hdr[2] = (byte)(newSize >> 16);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), (uint)newSize);
        }

        int oldEnd = RawSection.Off + (int)RawSection.Size;
        int oldNext = (oldEnd + 3) & ~3;
        int oldPadLen = Math.Max(0, Math.Min(oldNext, Inner.Length) - oldEnd);

        using var ms = new MemoryStream(Inner.Length - (int)RawSection.Size + newSize + 8);
        ms.Write(Inner, 0, RawSection.Off);
        ms.Write(hdr, 0, hdr.Length);
        ms.Write(newRawPayload, 0, newRawPayload.Length);
        int newPadLen = (int)((ms.Length + 3) & ~3) - (int)ms.Length;
        if (newPadLen == oldPadLen && oldPadLen > 0)
            ms.Write(Inner, oldEnd, oldPadLen); // preserve the original alignment padding bytes
        else
            for (int i = 0; i < newPadLen; i++) ms.WriteByte(0x00);
        if (oldNext < Inner.Length)
            ms.Write(Inner, oldNext, Inner.Length - oldNext);
        return ms.ToArray();
    }
}
