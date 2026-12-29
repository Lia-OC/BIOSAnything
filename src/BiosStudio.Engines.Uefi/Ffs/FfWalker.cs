using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// Parsed UEFI FFS section node inside a Firmware File.
/// </summary>
public sealed class FfSection
{
    public int Off { get; set; }
    public uint Size { get; set; }
    public int HdrSize { get; set; }
    public byte Type { get; set; }
    public string? Guid { get; set; }
    public Guid? ParsedGuid { get; set; }
    public ushort DataOffset { get; set; }
    public ushort Attr { get; set; }
    public byte[]? Decoded { get; set; }
    public string? Codec { get; set; }
    public CodecId CodecId { get; set; } = CodecId.None;
    public int DecodedLen { get; set; }
    public uint UncompressedLen { get; set; }
    public string? UiName { get; set; }
    public FfVolume? EmbeddedVol { get; set; }
    public List<string> Warnings { get; } = new();
    internal bool DecodeAttempted { get; set; }
    internal bool InnerFvWalked { get; set; }
    internal FfVolume? InnerFvCache { get; set; }
    internal int InnerFvOffCache { get; set; } = -1;
    /// <summary>Serializes lazy decode / inner-FV walk when callers share a walked image.</summary>
    internal readonly object Gate = new();

    public string Desc => $"sec 0x{Off:X8} sz=0x{Size:X} {UefiGuids.SectionTypeName(Type)}{(Guid != null ? " " + Guid : "")}";
}

/// <summary>
/// Parsed UEFI Firmware File System (FFS) file inside a Firmware Volume.
/// </summary>
public sealed class FfFile
{
    public int Off { get; set; }
    public uint Size { get; set; }
    public int HdrSize { get; set; }
    public byte FileType { get; set; }
    public byte Attr { get; set; }
    public byte State { get; set; }
    public string Guid { get; set; } = "";
    public Guid ParsedGuid { get; set; }
    public string? UiName { get; set; }
    public List<FfSection> Sections { get; } = new();
    public FfVolume? EmbeddedVol { get; set; }
    public List<string> Warnings { get; } = new();

    public bool IsFixedOrXip =>
        (Attr & 0x04) != 0 || FileType is 0x03 or 0x04 or 0x06 ||
        Guid.StartsWith(UefiGuids.VolumeTopFileGuidPrefix, StringComparison.OrdinalIgnoreCase);

    public string Desc =>
        $"FFS 0x{Off:X8} {Guid}{(string.IsNullOrEmpty(UiName) ? "" : " [" + UiName + "]")} type={FileType:X2} {UefiGuids.FileTypeName(FileType)} size=0x{Size:X} state={State:X2} attr={Attr:X2}";
}

/// <summary>
/// An FFS file reached by <see cref="FfWalker.EnumerateNestedFiles"/>, including files that live inside
/// the decoded payload of a compressed/GUID-defined section. Offsets of <see cref="File"/> are relative to
/// <see cref="HostBuffer"/> (the ROM for <see cref="Depth"/> 0, a decoded section payload otherwise).
/// </summary>
public sealed class FfNestedFile
{
    public required FfFile File { get; init; }
    public required byte[] HostBuffer { get; init; }
    /// <summary>
    /// ROM offset of the section that directly produced <see cref="HostBuffer"/> when <see cref="Depth"/> is 1;
    /// for deeper nesting this is the outermost ROM section (the buffer is then reached through a recompress
    /// chain); -1 when the host buffer is the ROM itself.
    /// </summary>
    public required int OuterSectionOffset { get; init; }
    /// <summary>0 = plain outer-ROM FV file, 1 = inside the decoded payload of a ROM section, 2+ = nested deeper.</summary>
    public required int Depth { get; init; }
    public int VolumeOffInHost { get; init; }
    /// <summary>
    /// Offset of the section whose decoded payload is <see cref="HostBuffer"/> (a ROM offset when
    /// <see cref="Depth"/> is 1, an offset inside the parent decoded buffer when deeper); -1 for the ROM.
    /// </summary>
    public int HostSectionOffset { get; init; } = -1;
    public string Path { get; init; } = "";
    public bool Rebuildable => Depth <= 1;
}

/// <summary>
/// A leaf section reached by <see cref="FfWalker.EnumerateNestedSections"/>. For a compressed section whose
/// decoded payload is neither a firmware volume nor a section stream (a bare PE32 module image) the entry is
/// a virtual <c>PE32</c> leaf: <see cref="HostBuffer"/> is the decoded payload and <see cref="DecodedPayload"/> is set.
/// </summary>
public sealed class FfNestedSection
{
    public required FfFile File { get; init; }
    public required FfSection Section { get; init; }
    public required byte[] HostBuffer { get; init; }
    public required int OuterSectionOffset { get; init; }
    public required int Depth { get; init; }
    public int VolumeOffInHost { get; init; }
    /// <summary>
    /// Offset of the section whose decoded payload is <see cref="HostBuffer"/> (a ROM offset when
    /// <see cref="Depth"/> is 1, an offset inside the parent decoded buffer when deeper); -1 for the ROM.
    /// </summary>
    public int HostSectionOffset { get; init; } = -1;
    public string Path { get; init; } = "";
    /// <summary>Decoded payload for virtual leaves (compressed section that decodes to a bare module image).</summary>
    public byte[]? DecodedPayload { get; init; }
    public bool Rebuildable => Depth <= 1;
}

/// <summary>
/// Parsed UEFI Firmware Volume (_FVH).
/// </summary>
public sealed class FfVolume
{
    public int Off { get; set; }
    public uint FvLen { get; set; }
    public uint Attrs { get; set; }
    public int Rev { get; set; }
    public string FsGuid { get; set; } = "";
    public Guid ParsedFsGuid { get; set; }
    public string? FvNameGuid { get; set; }
    public int FfsVer { get; set; }
    public int HeaderSize { get; set; }
    public int BodyOff { get; set; }
    public int Vend { get; set; }
    public byte EmptyByte { get; set; }
    public int FreeSpaceOffset { get; set; } = -1;
    public int FreeSpaceLength { get; set; }
    public List<FfFile> Files { get; } = new();
    public List<string> Warnings { get; } = new();

    public string Desc =>
        $"FV 0x{Off:X8} len=0x{FvLen:X} attrs=0x{Attrs:X8} rev={Rev} fs={FsGuid}{(FfsVer != 0 ? " FfsVer" + FfsVer : "")} headersz=0x{HeaderSize:X} body=0x{BodyOff:X}";
}

/// <summary>
/// Reference-parity FV -> FFS -> Section walker unified with single-section decoding and
/// <see cref="CodecRegistry"/> dispatch across LZMA, LZMA86, Tiano, EFI1.1, AMD-Zlib, Zlib, Brotli, GZip, and Raw.
/// </summary>
public sealed class FfWalker
{
    private readonly byte[] _d;
    private readonly int _n;
    private readonly CodecRegistry _codecs;
    private readonly HashSet<int> _walked = new();

    public List<FfVolume> Vols { get; } = new();
    public int MaxDepth { get; set; } = 4;
    public bool EagerDecode { get; set; }

    public FfWalker(byte[] rom, CodecRegistry? codecs = null, bool eagerDecode = true)
    {
        _d = rom ?? throw new ArgumentNullException(nameof(rom));
        _n = rom.Length;
        _codecs = codecs ?? CodecRegistry.Default;
        EagerDecode = eagerDecode;
    }

    private static int Le24(ReadOnlySpan<byte> d, int o) => d[o] | (d[o + 1] << 8) | (d[o + 2] << 16);
    private static uint Le32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(o, 4));
    private static ulong Le64(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(o, 8));

    internal static bool ValidFileHeader(ReadOnlySpan<byte> d, int p, int vend)
    {
        if (p < 0 || p + 24 > vend) return false;
        int fs = Le24(d, p + 20);
        if (fs < 24 || p + fs > vend) return false;
        int sum = 0;
        for (int i = 0; i < 23; i++) if (i != 17) sum += d[p + i];
        return (sum & 0xFF) == 0;
    }

    private static bool UniformFill(ReadOnlySpan<byte> d, int a, int b, byte v)
    {
        for (int i = a; i < b; i++) if (d[i] != v) return false;
        return true;
    }

    public static int FindFvSig(ReadOnlySpan<byte> d, int from)
    {
        for (int i = from < 0 ? 0 : from; i + 4 <= d.Length; i++)
            if (d[i] == 0x5F && d[i + 1] == 0x46 && d[i + 2] == 0x56 && d[i + 3] == 0x48)
                return i;
        return -1;
    }

    public bool ValidateFv(int voff)
    {
        if (voff < 0 || voff + 0x48 > _n) return false;
        if (Le32(_d, voff + 0x28) != UefiGuids.FvSignature) return false;
        int rev = _d[voff + 0x37];
        if (rev != 1 && rev != 2) return false;
        ulong fvlen = Le64(_d, voff + 0x20);
        if (fvlen < 0x48 || fvlen >= 0xFFFFFFFF) return false;
        int vend = (int)Math.Min((long)voff + (long)fvlen, _n);
        int e = voff + 0x38;
        for (int i = 0; i < 8192; i++)
        {
            if (e + 8 > vend) return false;
            uint nb = Le32(_d, e), ln = Le32(_d, e + 4);
            if (nb == 0 || ln == 0) return true;
            e += 8;
        }
        return false;
    }

    public (FfVolume Vol, FfFile File, FfSection Sec)? LocateSection(int off)
    {
        // Fast path: check already-walked volumes first
        foreach (var vol in Vols)
        {
            if (off < vol.Off || off >= vol.Vend) continue;
            foreach (var f in vol.Files)
            {
                if (off < f.Off || off >= f.Off + (int)f.Size) continue;
                foreach (var s in f.Sections)
                    if (off >= s.Off && off < s.Off + (int)s.Size)
                    {
                        EnsureDecoded(s);
                        return (vol, f, s);
                    }
            }
        }

        int o = FindFvSig(_d, 0);
        while (o >= 0)
        {
            int v = o - 0x28;
            if (v >= 0 && !_walked.Contains(v) && ValidateFv(v))
            {
                var vol = WalkFv(v);
                if (vol != null)
                {
                    foreach (var f in vol.Files)
                    {
                        if (off < f.Off || off >= f.Off + (int)f.Size) continue;
                        foreach (var s in f.Sections)
                            if (off >= s.Off && off < s.Off + (int)s.Size)
                            {
                                EnsureDecoded(s);
                                return (vol, f, s);
                            }
                    }
                }
            }
            o = FindFvSig(_d, o + 4);
        }
        return null;
    }

    public static (FfVolume? Vol, int Off) WalkInnerFv(byte[] blob, CodecRegistry? codecs = null, bool eagerDecode = false)
    {
        var w = new FfWalker(blob, codecs, eagerDecode);
        var v10 = w.WalkFv(0x10);
        if (v10 != null && v10.Files.Count > 0) return (v10, 0x10);
        for (int i = 0x28; i + 4 <= blob.Length; i++)
        {
            if (Le32(blob, i) != UefiGuids.FvSignature) continue;
            var vol = w.WalkFv(i - 0x28);
            if (vol != null && vol.Files.Count > 0) return (vol, i - 0x28);
        }
        return (v10, 0x10);
    }

    /// <summary>
    /// Decodes a section on demand (caching the result on <paramref name="s"/> so each section is
    /// decompressed at most once across the entire image lifetime).
    /// </summary>
    public byte[]? EnsureDecoded(FfSection s)
    {
        lock (s.Gate)
        {
            if (s.DecodeAttempted) return s.Decoded;
            s.DecodeAttempted = true;
            if (s.Type != 0x01 && s.Type != 0x02) return s.Decoded;
            if (s.Decoded != null) return s.Decoded;

            int secEnd = Math.Min(s.Off + (int)s.Size, _n);
            if (s.Off < 0 || s.Off + s.HdrSize > secEnd) return null;

            var dec = DecodeSectionBody(_d, s.Off, s.HdrSize, s.Type, secEnd, _codecs,
                out ushort dataOff, out string? label, out CodecId cid, out string? warn, out uint ulen);
            if (dataOff != 0) s.DataOffset = dataOff;
            if (ulen != 0) s.UncompressedLen = ulen;
            if (label != null) s.Codec = label;
            if (cid != CodecId.None) s.CodecId = cid;
            if (warn != null && !s.Warnings.Contains(warn)) s.Warnings.Add(warn);
            if (dec != null)
            {
                s.Decoded = dec;
                s.DecodedLen = dec.Length;
            }
            return s.Decoded;
        }
    }

    /// <summary>
    /// Ensures <paramref name="s"/> is decoded and returns its cached inner Firmware Volume (walked non-eagerly
    /// so nested inner sections are only decompressed when specifically requested).
    /// </summary>
    public (FfVolume? Vol, int Off) GetOrWalkInnerFv(FfSection s)
    {
        lock (s.Gate)
        {
            if (s.InnerFvWalked) return (s.InnerFvCache, s.InnerFvOffCache);
            byte[]? dec = EnsureDecoded(s);
            s.InnerFvWalked = true;
            if (dec == null || dec.Length < 0x48) return (null, -1);
            var (ivol, ioff) = WalkInnerFv(dec, _codecs, eagerDecode: false);
            s.InnerFvCache = ivol;
            s.InnerFvOffCache = ioff;
            return (ivol, ioff);
        }
    }

    /// <summary>
    /// Decodes every compressed/guided section across all walked volumes once.
    /// </summary>
    public void EnsureAllDecoded()
    {
        foreach (var v in Vols)
            foreach (var f in v.Files)
                foreach (var s in f.Sections)
                    EnsureDecoded(s);
    }

    // =========================================================================
    // Nested (decoded) structure enumeration — QC D3 / D6 / D13
    //
    // Aptio V images wrap HII modules (and the FE612B72 SetupData records) in GUID_DEFINED [AMI-LZMA]
    // sections whose decoded payload is either
    //   (a) a nested firmware volume (FV_IMAGE → decoded FV → files), or
    //   (b) a nested *section stream* (a 0x10 PE32 section, often followed by a 0x18
    //       FREEFORM_SUBTYPE_GUID section — that is where AMITSE (B1DA0ADF) keeps SetupData on
    //       WS X299 SAGE class boards).
    // The default walker only decodes sections of the outer ROM volumes, so anything inside (a)/(b) was
    // unreachable for rule matching and for the HII model. The helpers below descend recursively and hand
    // back the host buffer + the ROM section offset needed to recompress a write.
    // =========================================================================

    private sealed class NestedAcc
    {
        public List<FfNestedFile>? Files;
        public List<FfNestedSection>? Sections;
        public Func<FfFile, bool>? DecodeOnly;
        public int MaxDepth = 3;
        public int Budget = 250_000;
    }

    /// <summary>
    /// Enumerates every FFS file reachable from the outer volumes, descending into compressed/GUID-defined
    /// sections whose decoded payload is a nested firmware volume or a nested section stream.
    /// <paramref name="decodeOnly"/> restricts which non-ROM files get their compressed sections decoded
    /// (pass a GUID prefix filter to keep big containers cheap; null decodes everything up to
    /// <paramref name="maxDepth"/>).
    /// </summary>
    public List<FfNestedFile> EnumerateNestedFiles(Func<FfFile, bool>? decodeOnly = null, int maxDepth = 3)
    {
        var acc = new NestedAcc { Files = new(), DecodeOnly = decodeOnly, MaxDepth = maxDepth };
        foreach (var v in Vols)
            WalkNested(acc, _d, v, outerSec: -1, depth: 0, romSecOff: -1, hostSec: -1, $"vol0x{v.Off:X8}");
        return acc.Files!;
    }

    /// <summary>
    /// Enumerates every leaf section reachable from the outer volumes, descending through nested firmware
    /// volumes and nested section streams (see <see cref="EnumerateNestedFiles"/>).
    /// </summary>
    public List<FfNestedSection> EnumerateNestedSections(Func<FfFile, bool>? decodeOnly = null, int maxDepth = 3)
    {
        var acc = new NestedAcc { Sections = new(), DecodeOnly = decodeOnly, MaxDepth = maxDepth };
        foreach (var v in Vols)
            WalkNested(acc, _d, v, outerSec: -1, depth: 0, romSecOff: -1, hostSec: -1, $"vol0x{v.Off:X8}");
        return acc.Sections!;
    }

    private void WalkNested(NestedAcc acc, byte[] host, FfVolume vol, int outerSec, int depth, int romSecOff, int hostSec, string path)
    {
        foreach (var f in vol.Files)
        {
            if (--acc.Budget < 0) return;
            acc.Files?.Add(new FfNestedFile
            {
                File = f, HostBuffer = host, OuterSectionOffset = outerSec, Depth = depth,
                VolumeOffInHost = vol.Off, HostSectionOffset = hostSec, Path = path,
            });
            if (f.EmbeddedVol != null)
                WalkNested(acc, host, f.EmbeddedVol, outerSec, depth, romSecOff, hostSec, path + "/ev");
            WalkNestedStream(acc, host, f, f.Sections, outerSec, depth, romSecOff, hostSec, path, vol.Off);
        }
    }

    private void WalkNestedStream(NestedAcc acc, byte[] host, FfFile file, IReadOnlyList<FfSection> secs,
        int outerSec, int depth, int romSecOff, int hostSec, string path, int volOffInHost)
    {
        foreach (var s in secs)
        {
            if (s.EmbeddedVol != null)
                WalkNested(acc, host, s.EmbeddedVol, outerSec, depth, romSecOff, hostSec, path + "/s17");

            if (s.Type is 0x01 or 0x02 && (s.Decoded != null || s.Codec != null))
            {
                bool inRom = ReferenceEquals(host, _d);
                bool mayDecode = inRom || acc.DecodeOnly == null || acc.DecodeOnly(file);
                if (mayDecode && depth < acc.MaxDepth)
                {
                    byte[]? dec = inRom
                        ? EnsureDecoded(s)
                        : (s.Decoded ?? DecodeSectionAt(host, s.Off, _codecs, out _, out _, out _, out _));
                    if (!inRom && dec != null) { s.Decoded = dec; s.DecodedLen = dec.Length; }
                    if (dec != null)
                    {
                        // Only a section that lives in the outer ROM can be recompressed directly; deeper
                        // layers are flagged via Depth (a 2-level write goes through the inner-payload path).
                        int childOuter = depth == 0 ? s.Off : (depth == 1 ? outerSec : outerSec);
                        int childRom = depth == 0 ? s.Off : romSecOff;
                        int childDepth = depth + 1;
                        string cpath = path + $">s0x{s.Off:X}";

                        var (iv, io) = WalkInnerFv(dec, _codecs, eagerDecode: false);
                        if (IsRealInnerVolume(dec, iv))
                        {
                            WalkNested(acc, dec, iv!, childOuter, childDepth, childRom, s.Off, cpath);
                            continue;
                        }

                        var sub = ParseSectionStream(dec, 0, dec.Length);
                        if (sub.Count > 0)
                        {
                            WalkNestedStream(acc, dec, file, sub, childOuter, childDepth, childRom, s.Off, cpath, 0);
                            continue;
                        }

                        // Bare module image behind a compressed section: expose it as a virtual PE32 leaf.
                        var virt = new FfSection
                        {
                            Off = 0, Size = (uint)dec.Length, HdrSize = 0, Type = 0x10,
                            Codec = s.Codec, CodecId = s.CodecId, Decoded = dec, DecodedLen = dec.Length,
                        };
                        acc.Sections?.Add(new FfNestedSection
                        {
                            File = file, Section = virt, HostBuffer = dec, OuterSectionOffset = childOuter,
                            Depth = childDepth, HostSectionOffset = s.Off, DecodedPayload = dec, Path = cpath,
                        });
                        continue;
                    }
                }
            }

            acc.Sections?.Add(new FfNestedSection
            {
                File = file, Section = s, HostBuffer = host, OuterSectionOffset = outerSec, Depth = depth,
                VolumeOffInHost = volOffInHost, HostSectionOffset = hostSec, Path = path,
            });
        }
    }

    /// <summary>
    /// True when the decoded payload of a compressed section really is a firmware volume (and not a
    /// <c>_FVH</c> byte sequence that happens to occur inside PE32 code).
    /// </summary>
    internal static bool IsRealInnerVolume(byte[] dec, FfVolume? iv)
    {
        if (iv == null || iv.Files.Count == 0) return false;
        if (iv.FfsVer != 0) return true; // FFSv2 / FFSv3 / NV-data filesystem GUID
        int n = Math.Min(iv.Files.Count, 4);
        if (n < 2) return false;
        int good = 0;
        for (int i = 0; i < n; i++)
            if (ValidFileHeader(dec, iv.Files[i].Off, Math.Min(dec.Length, iv.Vend))) good++;
        return good == n;
    }

    /// <summary>
    /// Parses a UEFI section stream (the decoded payload of a GUID_DEFINED / compressed section) without
    /// decoding anything. Returns an empty list when the buffer is not a well-formed section stream
    /// (the parsed chain must cover the buffer; a PE32 image or random data yields nothing).
    /// </summary>
    public static List<FfSection> ParseSectionStream(byte[] blob, int start, int end, int maxSections = 8192)
    {
        var list = new List<FfSection>();
        int lo = Math.Max(0, start), hi = Math.Min(blob.Length, end);
        int p = lo;
        long covered = 0;
        for (int iter = 0; iter < maxSections && p + 4 <= hi; iter++)
        {
            uint ssz = (uint)Le24(blob, p);
            byte styp = blob[p + 3];
            int hdr = 4;
            if (ssz == 0xFFFFFF)
            {
                if (p + 8 > hi) break;
                ssz = Le32(blob, p + 4);
                hdr = 8;
            }
            if (ssz < 4 || p + ssz > hi) break;

            var s = new FfSection { Off = p, Size = ssz, HdrSize = hdr, Type = styp };
            int body = p + hdr;
            int secEnd = p + (int)ssz;
            if (styp == 0x18 && body + 16 <= secEnd)
            {
                s.Guid = UefiGuids.FormatGuid(blob, body);
                s.ParsedGuid = UefiGuids.ReadGuid(blob, body);
                s.DataOffset = (ushort)(hdr + 16);
            }
            else if (styp is 0x01 or 0x02 && body + 5 <= secEnd)
            {
                if (styp == 0x02 && body + 20 <= secEnd)
                {
                    s.Guid = UefiGuids.FormatGuid(blob, body);
                    s.ParsedGuid = UefiGuids.ReadGuid(blob, body);
                    s.DataOffset = (ushort)(blob[body + 16] | (blob[body + 17] << 8));
                    s.Attr = (ushort)(blob[body + 18] | (blob[body + 19] << 8));
                }
                else if (styp == 0x01)
                {
                    s.UncompressedLen = (uint)Le32(blob, body);
                    s.DataOffset = (ushort)(hdr + 5);
                    s.Codec = blob[body + 4] switch
                    {
                        0 => "RAW", 1 => "TIANO", 2 => "AMI-LZMA", 0x86 => "LZMAF86", _ => null,
                    };
                }
            }

            list.Add(s);
            covered += ssz;
            p += (int)ssz;
            if (p % 4 != 0 && p + 4 <= hi) p += 4 - (p % 4);
        }

        // A real section stream covers (almost) the whole decoded payload. Anything else is a false match.
        if (list.Count == 0 || covered * 10 < (long)(hi - lo) * 9) return new List<FfSection>();
        return list;
    }

    public List<FfSection> WalkFileSections(int foff, int hdrSize, uint size)
    {
        var f = new FfFile { Off = foff, HdrSize = hdrSize, Size = size };
        SecWalk(f, foff + hdrSize, foff + (int)size, 0);
        return f.Sections;
    }

    public FfVolume? WalkFv(int voff, int depth = 0)
    {
        if (voff < 0 || voff + 0x38 > _n) return null;
        if (Le32(_d, voff + 0x28) != UefiGuids.FvSignature) return null;
        _walked.Add(voff);

        ulong fvlenRaw = Le64(_d, voff + 0x20);
        var vol = new FfVolume
        {
            Off = voff,
            FvLen = fvlenRaw > 0xFFFFFFFF ? uint.MaxValue : (uint)fvlenRaw,
            Attrs = Le32(_d, voff + 0x2C),
            Rev = _d[voff + 0x37],
            FsGuid = UefiGuids.FormatGuid(_d, voff + 0x10),
            ParsedFsGuid = UefiGuids.ReadGuid(_d, voff + 0x10),
        };
        vol.FfsVer = UefiGuids.GuidEquals(_d, voff + 0x10, UefiGuids.Ffs3GuidBytes) ? 3
                   : UefiGuids.GuidEquals(_d, voff + 0x10, UefiGuids.Ffs2GuidBytes) ? 2 : 0;

        int extoff = _d[voff + 0x34] | (_d[voff + 0x35] << 8);
        int hdrlenF = _d[voff + 0x30] | (_d[voff + 0x31] << 8);
        if (vol.Rev > 1 && extoff != 0 && voff + extoff + 20 <= _n)
        {
            vol.FvNameGuid = UefiGuids.FormatGuid(_d, voff + extoff);
            long hs = extoff + (long)Le32(_d, voff + extoff + 16);
            vol.HeaderSize = hs >= int.MaxValue - 16 ? int.MaxValue : UefiGuids.Align8((int)hs);
        }
        else
        {
            vol.HeaderSize = UefiGuids.Align8(hdrlenF);
        }

        // Preserve exact v1 ERASE_POLARITY check (bit 11 = 0x0800 in PI spec, bit 16 = 0x10000 in v1 EFI_FVB_ERASE_POLARITY_BIT)
        vol.EmptyByte = (vol.Attrs & 0x00010000) != 0 || (vol.Attrs & 0x00000800) != 0 ? (byte)0xFF : (byte)0x00;

        bool overrun = fvlenRaw > (ulong)(_n - voff);
        vol.Vend = fvlenRaw >= (ulong)(_n - voff) ? _n : voff + (int)fvlenRaw;
        if (overrun) vol.Warnings.Add($"len overruns image/next vol (0x{vol.FvLen:X} @0x{voff:X})");
        Vols.Add(vol);

        vol.BodyOff = (int)Math.Min((long)voff + vol.HeaderSize, _n);
        int p = vol.BodyOff;
        long fileIter = 0;

        while (p + 24 <= vol.Vend)
        {
            fileIter++;
            if (fileIter > 4_000_000)
            {
                vol.Warnings.Add("file-loop cap (4M iterations) hit - possible misparse");
                break;
            }

            bool free = true;
            for (int i = 0; i < 24; i++)
                if (_d[p + i] != vol.EmptyByte) { free = false; break; }
            if (free)
            {
                vol.FreeSpaceOffset = p;
                vol.FreeSpaceLength = vol.Vend - p;
                vol.Warnings.Add($"free space at 0x{p:X}: {vol.Vend - p} bytes of {vol.EmptyByte:X2}");
                break;
            }

            int rem = vol.Vend - p;
            if (rem < 24)
            {
                vol.Warnings.Add($"tail <24B (raw area) at 0x{p:X}");
                break;
            }

            var f = new FfFile
            {
                Off = p,
                Guid = UefiGuids.FormatGuid(_d, p),
                ParsedGuid = UefiGuids.ReadGuid(_d, p),
                FileType = _d[p + 18],
                Attr = _d[p + 19],
                State = _d[p + 23],
            };

            long size = Le24(_d, p + 20);
            int hdrsize = 24;
            if ((f.Attr & 0x01) != 0)
            {
                if (vol.FfsVer == 3 && p + 32 <= _n) { size = (long)Le64(_d, p + 24); hdrsize = 32; }
                else if (vol.FfsVer == 2 && vol.Rev == 2 && p + 28 <= _n) { size = Le32(_d, p + 24); hdrsize = 28; }
            }
            f.HdrSize = hdrsize;
            f.Size = size > uint.MaxValue ? uint.MaxValue : (uint)size;
            vol.Files.Add(f);

            if (size == 0)
            {
                f.Warnings.Add("zero-size file, stop");
                break;
            }
            if (size < 24 || size > rem)
            {
                f.Warnings.Add($"size 0x{size:X} exceeds remaining 0x{rem:X} (raw area), stop");
                break;
            }

            int apow = UefiGuids.Align1[(f.Attr & 0x38) >> 3];
            if (vol.Rev > 1 && (f.Attr & 0x02) != 0) apow = UefiGuids.Align2[(f.Attr & 0x38) >> 3];
            int align = apow != 0 ? 1 << apow : 1;
            if (p % align != 0) f.Warnings.Add($"unaligned (align={align})");

            byte fempty = (f.State & 0x80) != 0 ? (byte)0xFF : (byte)0x00;
            int body = p + hdrsize;
            int bodyend = p + (int)size;
            if (depth < MaxDepth)
            {
                if ((f.FileType == 0x01 || f.FileType == 0x00) && body + 0x2C <= _n &&
                    Le32(_d, body + 0x28) == UefiGuids.FvSignature)
                {
                    f.EmbeddedVol = WalkFv(body, depth + 1);
                }
                else if (f.FileType != 0xF0 && f.FileType != 0xFE)
                {
                    SecWalk(f, body, bodyend, depth);
                }
            }

            p += (int)size;
            int aligned = vol.BodyOff + UefiGuids.Align8(p - vol.BodyOff);
            bool packed = aligned != p
                && !UniformFill(_d, p, Math.Min(aligned, vol.Vend), vol.EmptyByte)
                && ValidFileHeader(_d, f.Off, vol.Vend)
                && ValidFileHeader(_d, p, vol.Vend)
                && !ValidFileHeader(_d, aligned, vol.Vend);

            if (packed)
            {
                f.Warnings.Add("next file packed at exact end (no align)");
            }
            else
            {
                int pad = aligned - p;
                if (pad != 0)
                {
                    if (p + pad <= vol.Vend)
                    {
                        for (int i = 0; i < pad; i++)
                            if (_d[p + i] != fempty) { f.Warnings.Add($"align pad 0x{pad:X} bytes not {fempty:X2}"); break; }
                    }
                    p += pad;
                }
            }
        }
        return vol;
    }

    /// <summary>
    /// Single-section decode helper (unified replacement for v1 FfSecDecode).
    /// Decodes a compressed or GUID-defined section using <see cref="CodecRegistry"/>.
    /// </summary>
    public static byte[]? DecodeSectionAt(
        byte[] rom,
        int secOff,
        CodecRegistry? codecs,
        out string? codecLabel,
        out CodecId codecId,
        out string? warn,
        out uint ulen)
    {
        codecLabel = null;
        codecId = CodecId.None;
        warn = null;
        ulen = 0;
        var reg = codecs ?? CodecRegistry.Default;
        int p = secOff;
        if (p < 0 || p + 4 > rom.Length) { warn = "section header truncated"; return null; }

        uint ssz = (uint)Le24(rom, p);
        byte styp = rom[p + 3];
        int hdr = 4;
        if (ssz == 0xFFFFFF)
        {
            if (p + 8 > rom.Length) { warn = "ext section header truncated"; return null; }
            ssz = Le32(rom, p + 4);
            hdr = 8;
        }
        int secEnd = Math.Min(p + (int)ssz, rom.Length);
        int body = p + hdr;
        if (body > secEnd) { warn = "section body truncated"; return null; }

        return DecodeSectionBody(rom, p, hdr, styp, secEnd, reg, out _, out codecLabel, out codecId, out warn, out ulen);
    }

    private static byte[]? DecodeSectionBody(
        byte[] d,
        int secOff,
        int hdr,
        byte styp,
        int secEnd,
        CodecRegistry codecs,
        out ushort dataOffset,
        out string? codecLabel,
        out CodecId codecId,
        out string? warn,
        out uint ulen)
    {
        dataOffset = 0;
        codecLabel = null;
        codecId = CodecId.None;
        warn = null;
        ulen = 0;
        int body = secOff + hdr;

        if (styp == 0x01)
        {
            if (body + 5 > secEnd) { warn = "compressed body truncated"; return null; }
            ulen = Le32(d, body);
            byte ctype = d[body + 4];
            int pay = body + 5;
            dataOffset = (ushort)(hdr + 5);
            var span = d.AsSpan(pay, secEnd - pay);

            if (ctype == 0)
            {
                codecLabel = "RAW";
                codecId = CodecId.None;
                if ((uint)span.Length != ulen) warn = $"RAW len {span.Length:X} != ulen {ulen:X}";
                return span.ToArray();
            }
            if (ctype == 1)
            {
                return DecodeTianoOrEfi11(span, codecs, ulen, out codecLabel, out codecId, out warn);
            }
            if (ctype == 2)
            {
                return DecodeViaCodec(span, CodecId.Lzma, "AMI-LZMA", codecs, ulen, out codecLabel, out codecId, out warn);
            }
            if (ctype == 0x86)
            {
                return DecodeViaCodec(span, CodecId.Lzma86, "LZMAF86", codecs, ulen, out codecLabel, out codecId, out warn);
            }
            warn = $"unknown compression type 0x{ctype:X2}";
            return null;
        }

        if (styp == 0x02)
        {
            if (body + 20 > secEnd) { warn = "guided header truncated"; return null; }
            dataOffset = (ushort)(d[body + 16] | (d[body + 17] << 8));
            int pay = secOff + dataOffset;
            if (pay < body + 20 || pay > secEnd) { warn = "guided DataOffset out of range"; return null; }
            var span = d.AsSpan(pay, secEnd - pay);

            if (UefiGuids.IsLzmaGuided(d, body))
            {
                if (span.Length < 13) { warn = "LZMA payload truncated"; return null; }
                ulen = (uint)Le64(d, pay + 5);
                return DecodeViaCodec(span, CodecId.Lzma, "AMI-LZMA", codecs, ulen, out codecLabel, out codecId, out warn);
            }
            if (UefiGuids.GuidEquals(d, body, UefiGuids.LzmaF86GuidBytes))
            {
                return DecodeViaCodec(span, CodecId.Lzma86, "LZMAF86", codecs, null, out codecLabel, out codecId, out warn);
            }
            if (UefiGuids.GuidEquals(d, body, UefiGuids.TianoGuidBytes))
            {
                return DecodeTianoOrEfi11(span, codecs, null, out codecLabel, out codecId, out warn);
            }
            if (UefiGuids.IsAmdZlibGuided(d, body))
            {
                return DecodeAmdZlib(span, codecs, out codecLabel, out codecId, out warn, out ulen);
            }
            if (UefiGuids.GuidEquals(d, body, UefiGuids.BrotliGuidBytes))
            {
                return DecodeBrotli(span, codecs, out codecLabel, out codecId, out warn, out ulen);
            }
            if (UefiGuids.GuidEquals(d, body, UefiGuids.GzipGuidBytes))
            {
                return DecodeGzip(span, codecs, out codecLabel, out codecId, out warn, out ulen);
            }
            if (UefiGuids.GuidEquals(d, body, UefiGuids.Crc32GuidBytes))
            {
                codecLabel = "CRC32";
                codecId = CodecId.None;
                ulen = (uint)span.Length;
                return span.ToArray();
            }
            return null;
        }

        return null;
    }

    private static byte[]? DecodeViaCodec(
        ReadOnlySpan<byte> payload,
        CodecId requested,
        string fallbackLabel,
        CodecRegistry codecs,
        uint? expectedLen,
        out string? label,
        out CodecId resolved,
        out string? warn)
    {
        label = fallbackLabel;
        resolved = requested;
        warn = null;
        if (!codecs.TryGet(requested, out var codec) || codec == null || !codec.CanDecode)
        {
            warn = $"codec {requested} not registered";
            return null;
        }
        var opts = expectedLen.HasValue ? new CodecOptions { ExpectedUncompressedSize = (int)expectedLen.Value } : null;
        var res = codec.Decode(payload, opts);
        if (!res.Success)
        {
            warn = res.Error ?? $"{fallbackLabel} decode failed";
            return null;
        }
        resolved = res.ResolvedCodec;
        if (res.Warnings.Count > 0) warn = string.Join("; ", res.Warnings);
        return res.Data;
    }

    private static byte[]? DecodeTianoOrEfi11(
        ReadOnlySpan<byte> payload,
        CodecRegistry codecs,
        uint? expectedLen,
        out string? label,
        out CodecId resolved,
        out string? warn)
    {
        label = null;
        resolved = CodecId.Tiano;
        warn = null;
        var opts = expectedLen.HasValue ? new CodecOptions { ExpectedUncompressedSize = (int)expectedLen.Value } : null;

        if (codecs.TryGet(CodecId.Tiano, out var tiano) && tiano != null && tiano.CanDecode)
        {
            var r = tiano.Decode(payload, opts);
            if (r.Success)
            {
                resolved = r.ResolvedCodec;
                label = r.ResolvedCodec == CodecId.Efi11 ? "EFI11" : "TIANO";
                if (r.Warnings.Count > 0) warn = "tiano: " + string.Join("; ", r.Warnings);
                return r.Data;
            }
            warn = "tiano: " + r.Error;
        }
        if (codecs.TryGet(CodecId.Efi11, out var efi11) && efi11 != null && efi11.CanDecode)
        {
            var r = efi11.Decode(payload, opts);
            if (r.Success)
            {
                resolved = CodecId.Efi11;
                label = "EFI11";
                if (r.Warnings.Count > 0) warn = "efi11: " + string.Join("; ", r.Warnings);
                return r.Data;
            }
            warn = "efi11: " + r.Error;
        }
        warn ??= "Tiano/EFI11 codec not registered";
        return null;
    }

    private static byte[]? DecodeAmdZlib(
        ReadOnlySpan<byte> payload,
        CodecRegistry codecs,
        out string? label,
        out CodecId resolved,
        out string? warn,
        out uint ulen)
    {
        label = "AMD-ZLIB";
        resolved = CodecId.AmdZlib;
        warn = null;
        ulen = 0;

        if (codecs.TryGet(CodecId.AmdZlib, out var codec) && codec != null && codec.CanDecode)
        {
            var r = codec.Decode(payload);
            if (r.Success)
            {
                ulen = (uint)r.Data.Length;
                if (r.Warnings.Count > 0) warn = string.Join("; ", r.Warnings);
                return r.Data;
            }
            warn = "AMD-Zlib decode failed: " + r.Error;
            return null;
        }

        // Built-in BCL fallback so AMD-Zlib works even with a minimal CodecRegistry
        if (payload.Length < 0x102) { warn = "AMD-Zlib payload truncated"; return null; }
        uint csize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0x14, 4));
        if (csize == 0 || 0x100 + csize > payload.Length) { warn = "AMD-Zlib payload truncated"; return null; }
        try
        {
            using var src = new MemoryStream(payload.Slice(0x100, (int)csize).ToArray());
            using var zs = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            zs.CopyTo(dst);
            var outBytes = dst.ToArray();
            ulen = (uint)outBytes.Length;
            return outBytes;
        }
        catch (Exception ex)
        {
            warn = "AMD-Zlib decode failed: " + ex.Message;
            return null;
        }
    }

    private static byte[]? DecodeBrotli(
        ReadOnlySpan<byte> payload,
        CodecRegistry codecs,
        out string? label,
        out CodecId resolved,
        out string? warn,
        out uint ulen)
    {
        label = "BROTLI";
        resolved = CodecId.Brotli;
        warn = null;
        ulen = 0;

        if (codecs.TryGet(CodecId.Brotli, out var codec) && codec != null && codec.CanDecode)
        {
            var r = codec.Decode(payload);
            if (r.Success)
            {
                ulen = (uint)r.Data.Length;
                if (r.Warnings.Count > 0) warn = string.Join("; ", r.Warnings);
                return r.Data;
            }
            warn = "Brotli decode failed: " + r.Error;
            return null;
        }

        // Built-in .NET 9 BCL fallback (UEFI Brotli section prefixes 8B UncompressedSize + 8B ScratchSize)
        if (payload.Length < 17) { warn = "Brotli payload truncated"; return null; }
        ulong declared = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
        try
        {
            using var src = new MemoryStream(payload.Slice(16).ToArray());
            using var bs = new BrotliStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            bs.CopyTo(dst);
            var outBytes = dst.ToArray();
            ulen = declared > 0 && declared <= uint.MaxValue ? (uint)declared : (uint)outBytes.Length;
            return outBytes;
        }
        catch (Exception ex)
        {
            warn = "Brotli decode failed: " + ex.Message;
            return null;
        }
    }

    private static byte[]? DecodeGzip(
        ReadOnlySpan<byte> payload,
        CodecRegistry codecs,
        out string? label,
        out CodecId resolved,
        out string? warn,
        out uint ulen)
    {
        label = "GZIP";
        resolved = CodecId.Gzip;
        warn = null;
        ulen = 0;

        if (codecs.TryGet(CodecId.Gzip, out var codec) && codec != null && codec.CanDecode)
        {
            var r = codec.Decode(payload);
            if (r.Success)
            {
                ulen = (uint)r.Data.Length;
                return r.Data;
            }
            warn = "GZip decode failed: " + r.Error;
            return null;
        }

        try
        {
            using var src = new MemoryStream(payload.ToArray());
            using var gs = new GZipStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            gs.CopyTo(dst);
            var outBytes = dst.ToArray();
            ulen = (uint)outBytes.Length;
            return outBytes;
        }
        catch (Exception ex)
        {
            warn = "GZip decode failed: " + ex.Message;
            return null;
        }
    }

    private void SecWalk(FfFile f, int bo, int boEnd, int depth)
    {
        int p = bo;
        long secIter = 0;
        while (p + 4 <= boEnd)
        {
            secIter++;
            if (secIter > 2_000_000)
            {
                f.Warnings.Add("section-loop cap (2M iterations) hit - possible misparse");
                break;
            }

            uint ssz = (uint)Le24(_d, p);
            byte styp = _d[p + 3];
            int hdr = 4;
            if (ssz == 0xFFFFFF)
            {
                if (p + 8 > boEnd) break;
                ssz = Le32(_d, p + 4);
                hdr = 8;
            }
            if (ssz < 4 || p + ssz > boEnd)
            {
                f.Warnings.Add($"non-UEFI data at 0x{p:X} ({boEnd - p} bytes left)");
                break;
            }

            var s = new FfSection { Off = p, Size = ssz, HdrSize = hdr, Type = styp };
            f.Sections.Add(s);
            int body = p + hdr;
            int secEnd = p + (int)ssz;
            bool decOk = false;

            if (styp == 0x15 && body + 2 <= secEnd) // EFI_SECTION_USER_INTERFACE (UTF-16LE name)
            {
                int strBytes = secEnd - body;
                while (strBytes >= 2 && _d[body + strBytes - 2] == 0 && _d[body + strBytes - 1] == 0)
                    strBytes -= 2;
                if (strBytes > 0)
                {
                    s.UiName = Encoding.Unicode.GetString(_d, body, strBytes);
                    f.UiName ??= s.UiName;
                }
            }
            else if (styp == 0x01 || styp == 0x02)
            {
                if (styp == 0x02 && body + 20 <= boEnd)
                {
                    s.Guid = UefiGuids.FormatGuid(_d, body);
                    s.ParsedGuid = UefiGuids.ReadGuid(_d, body);
                    s.DataOffset = (ushort)(_d[body + 16] | (_d[body + 17] << 8));
                    s.Attr = (ushort)(_d[body + 18] | (_d[body + 19] << 8));
                }

                if (EagerDecode)
                {
                    s.DecodeAttempted = true;
                    var dec = DecodeSectionBody(_d, p, hdr, styp, secEnd, _codecs,
                        out ushort dataOff, out string? label, out CodecId cid, out string? warn, out uint ulen);
                    if (dataOff != 0) s.DataOffset = dataOff;
                    s.UncompressedLen = ulen;
                    s.Codec = label;
                    s.CodecId = cid;
                    if (warn != null) s.Warnings.Add(warn);
                    if (dec != null)
                    {
                        s.Decoded = dec;
                        s.DecodedLen = dec.Length;
                        decOk = true;
                    }
                }
                else
                {
                    ProbeSectionCodecMetadata(s, body, secEnd);
                    decOk = s.Codec != null;
                }
            }

            if (decOk)
            {
                p += (int)ssz; // decoded section: NO 4-byte align pad (reference parity)
                continue;
            }

            if (styp == 0x17 && depth < MaxDepth && body + 0x2C <= boEnd &&
                Le32(_d, body + 0x28) == UefiGuids.FvSignature)
            {
                s.EmbeddedVol = WalkFv(body, depth + 1);
            }

            p += (int)ssz;
            if (p % 4 != 0 && p + 4 <= boEnd)
            {
                int pad = 4 - p % 4;
                for (int i = 0; i < pad; i++)
                    if (_d[p + i] != 0) { f.Warnings.Add($"section align pad at 0x{p:X} not 00"); break; }
                p += pad;
            }
        }
    }

    private void ProbeSectionCodecMetadata(FfSection s, int body, int secEnd)
    {
        if (s.Type == 0x01)
        {
            if (body + 5 > secEnd) return;
            s.UncompressedLen = Le32(_d, body);
            s.DataOffset = (ushort)(s.HdrSize + 5);
            byte ctype = _d[body + 4];
            (s.Codec, s.CodecId) = ctype switch
            {
                0 => ("RAW", CodecId.None),
                1 => ("TIANO", CodecId.Tiano),
                2 => ("AMI-LZMA", CodecId.Lzma),
                0x86 => ("LZMAF86", CodecId.Lzma86),
                _ => ((string?)null, CodecId.None),
            };
        }
        else if (s.Type == 0x02 && body + 20 <= secEnd)
        {
            int pay = s.Off + s.DataOffset;
            if (pay < body + 20 || pay > secEnd) return;
            if (UefiGuids.IsLzmaGuided(_d, body))
            {
                s.Codec = "AMI-LZMA";
                s.CodecId = CodecId.Lzma;
                if (pay + 13 <= secEnd) s.UncompressedLen = (uint)Le64(_d, pay + 5);
            }
            else if (UefiGuids.GuidEquals(_d, body, UefiGuids.LzmaF86GuidBytes))
            {
                s.Codec = "LZMAF86";
                s.CodecId = CodecId.Lzma86;
            }
            else if (UefiGuids.GuidEquals(_d, body, UefiGuids.TianoGuidBytes))
            {
                s.Codec = "TIANO";
                s.CodecId = CodecId.Tiano;
            }
            else if (UefiGuids.IsAmdZlibGuided(_d, body))
            {
                s.Codec = "AMD-ZLIB";
                s.CodecId = CodecId.AmdZlib;
            }
            else if (UefiGuids.GuidEquals(_d, body, UefiGuids.BrotliGuidBytes))
            {
                s.Codec = "BROTLI";
                s.CodecId = CodecId.Brotli;
            }
            else if (UefiGuids.GuidEquals(_d, body, UefiGuids.GzipGuidBytes))
            {
                s.Codec = "GZIP";
                s.CodecId = CodecId.Gzip;
            }
            else if (UefiGuids.GuidEquals(_d, body, UefiGuids.Crc32GuidBytes))
            {
                s.Codec = "CRC32";
                s.CodecId = CodecId.None;
                s.UncompressedLen = (uint)(secEnd - pay);
            }
        }
    }

    public List<int> ScanImage(int[]? known = null)
    {
        if (known != null)
        {
            foreach (int v in known)
                if (!_walked.Contains(v)) WalkFv(v);
        }
        var extra = new List<int>();
        int o = FindFvSig(_d, 0);
        while (o >= 0)
        {
            int v = o - 0x28;
            if (v >= 0 && !_walked.Contains(v) && v + 0x48 <= _n && ValidateFv(v))
            {
                extra.Add(v);
                WalkFv(v);
            }
            o = FindFvSig(_d, o + 4);
        }
        return extra;
    }

    public int CountFiles() => Vols.Sum(v => v.Files.Count);
    public int CountSections() => Vols.Sum(v => v.Files.Sum(f => f.Sections.Count));
    public int CountDecodedSections() => Vols.Sum(v => v.Files.Sum(f => f.Sections.Count(s => s.Decoded != null)));
}
