using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the round-2 QC "engine" findings:
///  - QC2-005: Intel Flash Descriptor region-table parsing. The 64 MB W790 descriptor's FREG9 is a real
///    "Device Expansion 2" entry (0x2FFF0693 = 0x693000..0x2FFFFFF, the gap between ME and BIOS) — it is NOT
///    a GbE region and must not become a blocking "Intel GbE" zone; the 16-slot table ends exactly at FMBA
///    and is never read past it (a table shorter than 5 slots used to be over-read into FLMSTR1);
///    ToFlashRegions() never hands out a region outside the parsed image;
///  - QC2-004 (IFD part): an AMIBIOS8 image whose first DWORD happens to be 0x0FF0A55A (X58 R3E 1502) decodes
///    as overlapping "regions" and must be refused instead of producing bogus FD/GbE/PDR guard zones;
///  - QC2-001: FfRebuilder phase 3 rebuilds the outer container before its nested depth-2 target, so a plan
///    that both rewrites the Setup blob and marks SetupData dirty rebuilds on X299 (R6EE / WS X299 SAGE).
/// </summary>
public sealed class QcFixEngineTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    // =============================================================================================
    // QC2-005 / QC2-004 — Intel Flash Descriptor region table
    // =============================================================================================

    private static byte[] NewImage(int size)
    {
        byte[] rom = new byte[size];
        Array.Fill(rom, (byte)0xFF);
        return rom;
    }

    /// <summary>Writes the FLMAP header of an IFD v2 descriptor the way Intel's tools lay it out:
    /// FLMAP0..2 at 0x04..0x0C, signature at 0x10, FLCOMP at FCBA, FREG0..15 at FRBA, FLMSTR at FMBA.</summary>
    private static void WriteIfdV2Header(byte[] rom, int fcba = 0x30, int frba = 0x40, int fmba = 0x80,
        int fpsba = 0x100, int psl = 115, int nr = 0, int nm = 3)
    {
        BinaryCursor.WriteU32LE(rom, 0x10, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x14, ((uint)(nr & 7) << 24) | ((uint)((frba >> 4) & 0xFF) << 16) | (1u << 8) | (uint)((fcba >> 4) & 0xFF));
        BinaryCursor.WriteU32LE(rom, 0x18, ((uint)(psl & 0xFF) << 24) | ((uint)((fpsba >> 4) & 0xFF) << 16) | ((uint)((nm - 1) & 7) << 8) | (uint)((fmba >> 4) & 0xFF));
        BinaryCursor.WriteU32LE(rom, 0x1C, 0x00080170u); // FMSBA=0x700, MSL=1
        BinaryCursor.WriteU32LE(rom, fcba, 0x0930F0F7u); // FLCOMP: 64 MB density
    }

    private static void WriteFreg(byte[] rom, int frba, int index, uint raw) =>
        BinaryCursor.WriteU32LE(rom, frba + index * 4, raw);

    [Fact]
    public void IntelIfd_W79064Mb_Freg9IsDeviceExpansion2_NotGbe_AndTheRegionTableReadStopsAtFmba()
    {
        // W790E-SAGE-SE 2003 geometry: FLMAP0=0x00040003, FLMAP1=0x73100208 (FMBA=0x80, PSL=115),
        // FRBA=0x40 -> 16 FREG slots ending exactly at FMBA (0x40 + 16*4 == 0x80), FLMSTR1=0x00A00F00.
        byte[] rom = NewImage(64 * 1024 * 1024);
        WriteIfdV2Header(rom, psl: 115, fpsba: 0x100);
        for (int i = 0; i < 16; i++) WriteFreg(rom, 0x40, i, 0x00007FFFu);
        WriteFreg(rom, 0x40, 0, 0x00000000u); // FD   0x000000..0x000FFF
        WriteFreg(rom, 0x40, 1, 0x3FFF3000u); // BIOS 0x3000000..0x3FFFFFF (top 16 MB of the 64 MB part)
        WriteFreg(rom, 0x40, 2, 0x06920001u); // ME   0x001000..0x692FFF
        WriteFreg(rom, 0x40, 9, 0x2FFF0693u); // FREG9 Device Expansion 2: 0x693000..0x2FFFFFF
        BinaryCursor.WriteU32LE(rom, 0x80, 0x00A00F00u); // FLMSTR1: read 0..3, write 1/3
        BinaryCursor.WriteU32LE(rom, 0x84, 0x00400D00u);
        BinaryCursor.WriteU32LE(rom, 0x88, 0x00800900u);

        Assert.True(IntelFlashDescriptor.TryParse(rom, out var ifd), "W790 64 MB descriptor was rejected");
        Assert.Equal(2, ifd!.Version);
        Assert.Equal(0x40, ifd.Frba);
        Assert.Equal(0x80, ifd.Fmba);
        Assert.Equal(16, ifd.RegionTableSlots);
        Assert.Equal(ifd.Fmba, ifd.Frba + ifd.RegionTableSlots * 4); // table ends at FMBA, nothing read past it
        Assert.Equal(16, ifd.Regions.Count);
        Assert.False(ifd.Regions.Any(r => r.RawFreg is 0x00A00F00u or 0x00400D00u or 0x00800900u),
            "an FLMSTR master register was decoded as a FREG slot");

        var used = ifd.Regions.Where(r => r.IsUsed).Select(r => r.Index).OrderBy(i => i).ToArray();
        Assert.SequenceEqual<int>(new[] { 0, 1, 2, 9 }, used);

        var devExp = ifd.Regions.First(r => r.Index == 9);
        Assert.Equal(FlashRegionKind.Unknown, devExp.Kind); // index 9 is Device Expansion 2, NOT GbE (index 3 is)
        Assert.Equal("Device Expansion 2", devExp.Name);
        Assert.Equal(0x693000, devExp.Base);
        Assert.Equal(0x2FFFFFF, devExp.Limit);
        Assert.Equal(0x296D000, devExp.Length);

        var regions = ifd.ToFlashRegions();
        Assert.Equal(4, regions.Count);
        Assert.False(regions.Any(r => r.Kind == FlashRegionKind.Gbe),
            "the 43 MB device-expansion filler must not become a blocking Intel GbE zone");
        var bios = regions.First(r => r.Kind == FlashRegionKind.Bios);
        Assert.Equal(0x3000000, bios.Offset);
        Assert.Equal(0x1000000, bios.Length);
        Assert.Equal(0x296D000, regions.First(r => r.RegionIndex == 9).Length);
    }

    [Fact]
    public void IntelIfd_X29916Mb_And_Z89032Mb_Parse_WithDisjointRegions_AndDevExp2NotGbe()
    {
        // X299 ROG RAMPAGE VI EXTREME ENCORE 2201 / WS X299 SAGE 4902: FD 0..FFF, GbE 1000..2FFF,
        // ME 3000..27FFFF, BIOS 280000..FFFFFF.
        byte[] x299 = NewImage(16 * 1024 * 1024);
        WriteIfdV2Header(x299, psl: 90);
        for (int i = 0; i < 16; i++) WriteFreg(x299, 0x40, i, 0x00007FFFu);
        for (int i = 10; i < 16; i++) WriteFreg(x299, 0x40, i, 0xFFFFFFFFu);
        WriteFreg(x299, 0x40, 0, 0x00000000u);
        WriteFreg(x299, 0x40, 1, 0x0FFF0280u);
        WriteFreg(x299, 0x40, 2, 0x027F0003u);
        WriteFreg(x299, 0x40, 3, 0x00020001u);
        BinaryCursor.WriteU32LE(x299, 0x80, 0x00A00F00u);

        Assert.True(IntelFlashDescriptor.TryParse(x299, out var x299Ifd), "X299 16 MB descriptor was rejected");
        Assert.Equal(16, x299Ifd!.RegionTableSlots);
        var xRegions = x299Ifd.ToFlashRegions();
        Assert.Equal(4, xRegions.Count);
        Assert.Equal(0x1000, xRegions.First(r => r.Kind == FlashRegionKind.Gbe).Offset);
        Assert.Equal(0x2000, xRegions.First(r => r.Kind == FlashRegionKind.Gbe).Length);
        var xBios = xRegions.First(r => r.Kind == FlashRegionKind.Bios);
        Assert.Equal(0x280000, xBios.Offset);
        Assert.Equal(0xFFFFFF - 0x280000 + 1, xBios.Length);

        // Z890 preset 32 MB: FD 0..3FFF, ME 4000..A3BFFF, FREG9 filler A3C000..FFFFFF, BIOS 1000000..1FFFFFF.
        byte[] z890 = NewImage(32 * 1024 * 1024);
        WriteIfdV2Header(z890, psl: 179, fpsba: 0x400);
        for (int i = 0; i < 16; i++) WriteFreg(z890, 0x40, i, 0x00007FFFu);
        WriteFreg(z890, 0x40, 0, 0x00030000u);
        WriteFreg(z890, 0x40, 1, 0x1FFF1000u);
        WriteFreg(z890, 0x40, 2, 0x0A3B0004u);
        WriteFreg(z890, 0x40, 9, 0x0FFF0A3Cu);
        BinaryCursor.WriteU32LE(z890, 0x80, 0x00A00F00u);

        Assert.True(IntelFlashDescriptor.TryParse(z890, out var z890Ifd), "Z890 32 MB descriptor was rejected");
        var zRegions = z890Ifd!.ToFlashRegions();
        Assert.Equal(4, zRegions.Count);
        Assert.False(zRegions.Any(r => r.Kind == FlashRegionKind.Gbe));
        var zDevExp = zRegions.First(r => r.RegionIndex == 9);
        Assert.Equal(0xA3C000, zDevExp.Offset);
        Assert.Equal(0x1000000 - 0xA3C000, zDevExp.Length);
        Assert.Equal(0x1000000, zRegions.First(r => r.Kind == FlashRegionKind.Bios).Offset);
    }

    [Fact]
    public void IntelIfd_RegionTableShorterThanFiveSlots_IsNotOverReadIntoTheMasterRegisters()
    {
        // FRBA=0x40, FMBA=0x50 -> only 4 FREG slots. The v2 region count used to be floored at 5 slots, so
        // FLMSTR1 at 0x50 was decoded as FREG4 (a 2.5 MB "region" at 0xA00FFF..0xF00000 on a >16 MB image).
        byte[] rom = NewImage(32 * 1024 * 1024);
        WriteIfdV2Header(rom, fcba: 0x30, frba: 0x40, fmba: 0x50, fpsba: 0x100, psl: 90);
        WriteFreg(rom, 0x40, 0, 0x00000000u); // FD   0x000000..0x000FFF
        WriteFreg(rom, 0x40, 1, 0x1FFF0200u); // BIOS 0x200000..0x1FFFFFF
        WriteFreg(rom, 0x40, 2, 0x001F0001u); // ME   0x001000..0x1FFFFF
        WriteFreg(rom, 0x40, 3, 0x00001FFFu); // GbE unused v1-style sentinel
        BinaryCursor.WriteU32LE(rom, 0x50, 0x00A00F00u); // FLMSTR1 — must NOT be read as FREG4
        BinaryCursor.WriteU32LE(rom, 0x54, 0x00400D00u);
        BinaryCursor.WriteU32LE(rom, 0x58, 0x00800900u);

        Assert.True(IntelFlashDescriptor.TryParse(rom, out var ifd), "short-table descriptor was rejected");
        Assert.Equal(4, ifd!.RegionTableSlots);
        Assert.Equal(4, ifd.Regions.Count);
        Assert.False(ifd.Regions.Any(r => r.RawFreg is 0x00A00F00u or 0x00400D00u or 0x00800900u),
            "the region table was read past FMBA into the FLMSTR master registers");
        var usedIdx = ifd.Regions.Where(r => r.IsUsed).Select(r => r.Index).OrderBy(i => i).ToArray();
        Assert.True(usedIdx.Length == 3 && usedIdx[0] == 0 && usedIdx[1] == 1 && usedIdx[2] == 2,
            "used regions: " + string.Join(" | ", ifd.Regions.Select(r => $"#{r.Index} {r.Kind} used={r.IsUsed} raw=0x{r.RawFreg:X8} 0x{r.Base:X}-0x{r.Limit:X}")));
    }

    [Fact]
    public void IntelIfd_Amibios8Image_WhoseFirstDwordIsTheMagic_IsNotADescriptor()
    {
        // X58 RAMPAGE III EXTREME 1502 (AMIBIOS8): the module header at 0x00 decodes as an "IFD v1"
        // (magic 0x0FF0A55A at 0x00, FLMAP0=0x03040001, FREG0..4 at 0x40) whose "regions" overlap
        // (GbE 0x10000..0x1FFFF inside BIOS 0..0x1FFFFF, PDR 0x60000..0x1FFFFF on top of both). The guard
        // built FD / GbE / PDR Block zones from it and refused every legacy-ami8-* pack (QC2-004).
        byte[] rom = NewImage(2 * 1024 * 1024);
        BinaryCursor.WriteU32LE(rom, 0x00, IntelFlashDescriptor.Magic);
        BinaryCursor.WriteU32LE(rom, 0x04, 0x03040001u); // FCBA=0x10, FRBA=0x40, NR=3
        BinaryCursor.WriteU32LE(rom, 0x08, 0x03100206u); // FMBA=0x60, NM=3, FPSBA=0x100, PSL=3
        BinaryCursor.WriteU32LE(rom, 0x0C, 0x00000120u);
        BinaryCursor.WriteU32LE(rom, 0x10, 0x00300012u);
        BinaryCursor.WriteU32LE(rom, 0x40, 0x000F0000u); // FREG0 0x000000..0x00FFFF
        BinaryCursor.WriteU32LE(rom, 0x44, 0x01FF0000u); // FREG1 0x000000..0x1FFFFF
        BinaryCursor.WriteU32LE(rom, 0x48, 0x00000FFFu); // FREG2 base 0xFFF000 > limit 0xFFF
        BinaryCursor.WriteU32LE(rom, 0x4C, 0x001F0010u); // FREG3 0x010000..0x01FFFF (inside FREG1)
        BinaryCursor.WriteU32LE(rom, 0x50, 0x01FF0060u); // FREG4 0x060000..0x1FFFFF (overlaps both)
        BinaryCursor.WriteU32LE(rom, 0x60, 0xFFFF0000u);
        BinaryCursor.WriteU32LE(rom, 0x64, 0xFFFF0000u);
        BinaryCursor.WriteU32LE(rom, 0x68, 0xFFFF0218u);

        Assert.False(IntelFlashDescriptor.TryParse(rom, out var ifd), "AMIBIOS8 header decoded as an Intel Flash Descriptor");
        Assert.Null(ifd);
    }

    [Fact]
    public void IntelIfd_ToFlashRegions_DropsRegionsOutsideTheImage_AndClipsTheRest()
    {
        var ifd = new IntelFlashDescriptor { ImageLength = 0x40000 };
        ifd.Regions.Add(new IfdRegionEntry { Index = 1, Kind = FlashRegionKind.Bios, Name = "BIOS Region", Base = 0x20000, Limit = 0x7FFFF, IsUsed = true });
        ifd.Regions.Add(new IfdRegionEntry { Index = 2, Kind = FlashRegionKind.IntelMe, Name = "Intel ME / CSME", Base = 0x80000, Limit = 0x8FFFF, IsUsed = true });
        ifd.Regions.Add(new IfdRegionEntry { Index = 3, Kind = FlashRegionKind.Gbe, Name = "Gigabit Ethernet (GbE)", Base = 0x1000, Limit = 0x1FFF, IsUsed = false });

        var regions = ifd.ToFlashRegions();
        Assert.Equal(1, regions.Count);
        Assert.Equal(0x20000, regions[0].Offset);
        Assert.Equal(0x20000, regions[0].Length); // clipped to the 256 KB image the descriptor was parsed from
        Assert.Equal(0x40000, regions[0].EndOffset);
    }

    // =============================================================================================
    // QC2-001 — FfRebuilder phase 3: outer container before nested depth-2 target
    // =============================================================================================

    private static byte[] LeBytes(long v, int n)
    {
        var r = new byte[n];
        for (int i = 0; i < n; i++) { r[i] = (byte)(v & 0xFF); v >>= 8; }
        return r;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int n = parts.Sum(p => p.Length);
        byte[] r = new byte[n];
        int p0 = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, p0, p.Length); p0 += p.Length; }
        return r;
    }

    /// <summary>UEFI section: 24-bit size + type + payload (extended header when >= 0xFFFFFF).</summary>
    private static byte[] Sec(byte type, byte[] payload)
    {
        int total = 4 + payload.Length;
        byte[] sec;
        if (total < 0xFFFFFF)
        {
            sec = new byte[total];
            sec[0] = (byte)(total & 0xFF); sec[1] = (byte)((total >> 8) & 0xFF); sec[2] = (byte)((total >> 16) & 0xFF);
            sec[3] = type;
            Buffer.BlockCopy(payload, 0, sec, 4, payload.Length);
        }
        else
        {
            total = 8 + payload.Length;
            sec = new byte[total];
            sec[0] = 0xFF; sec[1] = 0xFF; sec[2] = 0xFF; sec[3] = type;
            Buffer.BlockCopy(LeBytes(total, 4), 0, sec, 4, 4);
            Buffer.BlockCopy(payload, 0, sec, 8, payload.Length);
        }
        return sec;
    }

    /// <summary>EFI_SECTION_FREEFORM_SUBTYPE_GUID (0x18): 4-byte header + 16-byte sub-type GUID + body.</summary>
    private static byte[] FreeformSection(Guid subType, byte[] body)
    {
        byte[] payload = new byte[16 + body.Length];
        subType.TryWriteBytes(payload.AsSpan(0, 16));
        Buffer.BlockCopy(body, 0, payload, 16, body.Length);
        return Sec(0x18, payload);
    }

    /// <summary>GUID_DEFINED (0x02) AMI-LZMA section wrapping <paramref name="plain"/>.</summary>
    private static byte[] GuidedLzmaSection(byte[] plain)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        byte[] framed = enc.Data;
        byte[] payload = new byte[20 + framed.Length];
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, payload, 0, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16, 2), 24);   // DataOffset = 4 + 20
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(18, 2), 0x01); // ProcessingRequired
        Buffer.BlockCopy(framed, 0, payload, 20, framed.Length);
        return Sec(0x02, payload);
    }

    private static byte[] Ffs(Guid guid, byte fileType, byte[] sectionStream, byte attr = 0x00)
    {
        int len = 24 + sectionStream.Length;
        byte[] ffs = new byte[len];
        guid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = fileType;
        ffs[19] = attr;
        ffs[20] = (byte)(len & 0xFF); ffs[21] = (byte)((len >> 8) & 0xFF); ffs[22] = (byte)((len >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sectionStream, 0, ffs, 24, sectionStream.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    private static byte[] Fv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0x48), 0x32);
        int p = 0x48;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static byte[] StrPkg(string lang, string[] strings)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[52]);
        foreach (var s in strings)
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
        Buffer.BlockCopy(Encoding.ASCII.GetBytes(lang.PadRight(5)[..5]), 0, pkg, 46, 5);
        return pkg;
    }

    /// <summary>Form package: FormSet → Form → SuppressIf(TRUE) → OneOf with options 5 (not default) and 6 (optimal).</summary>
    private static byte[] FormPkg(Guid formSetGuid, ushort formId, ushort titleId, ushort psid, ushort hsid, ushort qid, ushort varOff)
    {
        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            ops.WriteByte(code);
            ops.WriteByte((byte)((2 + (data?.Length ?? 0)) | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }

        var fsData = new byte[20];
        formSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fsData.AsSpan(18, 2), 1);
        Emit(0x0E, true, fsData);

        byte[] vsName = Encoding.ASCII.GetBytes("CpuSetup\0");
        byte[] vsData = new byte[20 + vsName.Length];
        new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vsData.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(16, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(vsData.AsSpan(18, 2), 0x0080);
        Buffer.BlockCopy(vsName, 0, vsData, 20, vsName.Length);
        Emit(0x24, false, vsData);

        Emit(0x01, true, new byte[] { (byte)(formId & 0xFF), (byte)(formId >> 8), (byte)(titleId & 0xFF), (byte)(titleId >> 8) });
        Emit(0x0A, true);   // EFI_IFR_SUPPRESS_IF
        Emit(0x46, false);  // EFI_IFR_TRUE
        var one = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(0, 2), psid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(2, 2), hsid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(4, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(one.AsSpan(8, 2), varOff);
        one[13] = 0x01;
        Emit(0x05, true, one);
        Emit(0x09, false, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 }); // option value 5, no default flag
        Emit(0x09, false, new byte[] { 0x06, 0x00, 0x30, 0x00, 0x01 }); // option value 6, optimal default (0x10)
        Emit(0x29, false);
        Emit(0x29, false);
        Emit(0x29, false);
        Emit(0x29, false);

        byte[] body = ops.ToArray();
        byte[] pkg = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
        Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
        return pkg;
    }

    /// <summary>SetupData record: 54-byte prefix {qid@0, pageId@12, access@16, hsid@20, psid@48} + padding.</summary>
    private static byte[] SetupDataBody(ushort qid, ushort pageId, byte access, ushort psid, ushort hsid)
    {
        byte[] rec = new byte[128];
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0, 2), qid);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(12, 2), pageId);
        rec[16] = access;
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(20, 2), hsid);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(48, 2), psid);
        rec[52] = 0x01;
        rec[53] = 0x01;
        return rec;
    }

    private static byte[] SetupPayload(Guid formSetGuid, ushort formId, ushort psid, ushort hsid, ushort qid)
    {
        byte[] strPkg = StrPkg("en-US", new[]
        {
            "Main FormSet", "Advanced", "Demo Option", "Demo help", "Disabled", "Enabled",
        });
        byte[] frmPkg = FormPkg(formSetGuid, formId, 2, psid, hsid, qid, 0x3E);
        byte[] pe = new byte[4 + strPkg.Length + frmPkg.Length + 32];
        Array.Fill(pe, (byte)0x90);
        Buffer.BlockCopy(strPkg, 0, pe, 16, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, pe, 16 + strPkg.Length, frmPkg.Length);
        pe[0] = 0x4D; pe[1] = 0x5A;
        return Sec(0x10, pe);
    }

    private static UefiFirmwareImage Load(byte[] rom) =>
        (UefiFirmwareImage)new UefiFirmwareEngine().Load(rom, "synthetic.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

    /// <summary>
    /// Aptio V depth-2 ROM (AMITSE-style): outer AMI-LZMA container → decoded FV → Setup FFS (plain PE32 HII) +
    /// AMITSE FFS (GUID_DEFINED AMI-LZMA → section stream [PE32, 0x18 FE612B72 SetupData]). When
    /// <paramref name="withSiblingIio"/> is set a SocketIioConfig FFS joins the FV, which makes the adapter
    /// promote the whole decoded FV to the Setup blob (the X299 R6EE / WS SAGE shape, blob offset 0).
    /// </summary>
    private static byte[] BuildDepth2AptioRom(bool withSiblingIio, out Guid formSetGuid, out ushort qid)
    {
        formSetGuid = new Guid("7B59104A-C00D-4158-87FF-F04D6396A915");
        qid = 0x0010;
        const ushort psid = 3, hsid = 4, formId = 0x2710;

        byte[] setupFfs = Ffs(UefiGuids.AmiSetupFfsGuid, 0x07, Sec(0x10, SetupPayload(formSetGuid, formId, psid, hsid, qid)[4..]), 0x00);

        byte[] amitsePe = new byte[0x200];
        Array.Fill(amitsePe, (byte)0x90);
        formSetGuid.TryWriteBytes(amitsePe.AsSpan(0x40, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(amitsePe.AsSpan(0x50, 2), formId);
        byte[] amitseStream = Concat(Sec(0x10, amitsePe), FreeformSection(UefiGuids.AmiSetupDataFfsGuid, SetupDataBody(qid, formId, 0x00, psid, hsid)));
        byte[] amitseFfs = Ffs(UefiGuids.AmiTseFfsGuid, 0x07, GuidedLzmaSection(amitseStream));

        var files = new List<byte[]> { setupFfs, amitseFfs };
        if (withSiblingIio)
        {
            byte[] iioPe = new byte[0x180];
            Array.Fill(iioPe, (byte)0x90);
            iioPe[0] = 0x4D; iioPe[1] = 0x5A;
            files.Add(Ffs(UefiGuids.SocketIioConfigGuid, 0x07, Sec(0x10, iioPe)));
        }

        byte[] innerFv = Fv(0x4000, files.ToArray());
        byte[] innerBlob = new byte[0x10 + innerFv.Length];
        innerBlob[0] = (byte)(innerBlob.Length & 0xFF);
        innerBlob[1] = (byte)((innerBlob.Length >> 8) & 0xFF);
        innerBlob[2] = (byte)((innerBlob.Length >> 16) & 0xFF);
        innerBlob[3] = 0x17; // section header prefix used by Aptio V containers
        Buffer.BlockCopy(innerFv, 0, innerBlob, 0x10, innerFv.Length);

        byte[] containerFfs = Ffs(new Guid("9E21FD93-9C72-4C15-8C4B-E77F1DB2D792"), 0x0B, GuidedLzmaSection(innerBlob));
        return Fv(0x10000, containerFfs);
    }

    private static void AssertDepth2OuterPlusNestedRebuild(bool withSiblingIio, bool addExtraInsertSplice)
    {
        byte[] rom = BuildDepth2AptioRom(withSiblingIio, out _, out ushort qid);
        var img = Load(rom);
        var model = img.UefiSetup;
        Assert.NotNull(model);
        Assert.True(model!.SetupDataSectionOffset >= 0, "nested SetupData section was not discovered");

        var q = model.AllQuestions.FirstOrDefault(x => x.EngineTag is BQ b && b.Qid == qid);
        Assert.NotNull(q);
        var bq = (BQ)q!.EngineTag!;
        Assert.True(bq.FpMatch >= 0, "question was not fingerprinted against the nested SetupData records");
        Assert.Equal(1L, q.OptimalDefault);

        // 1. Setup blob rewrite (outer container): unlock the SuppressIf scope (2 length-neutral splices) and
        //    move the IFR OneOf optimal default from option value 1 to option value 0.
        var supp = model.Suppressions.FirstOrDefault(s => s.CanToggle);
        Assert.NotNull(supp);
        Assert.True(model.SetSuppressionActive(supp!, false, out string suppMsg), suppMsg);
        Assert.True(model.SetOptimalDefault(q, 0, out string defMsg), defMsg);

        // 2. SetupData dirty (nested depth-2 target): upgrade the access level.
        Assert.True(model.SetAccessLevel(q, SetupAccessLevel.User, out string accMsg), accMsg);

        var plan = model.BuildPatchPlan();
        int outerSec = model.SetupSectionOffset;
        int innerSec = model.SetupDataSectionOffset;
        Assert.True(outerSec >= 0 && innerSec >= 0, $"unexpected offsets outer=0x{outerSec:X8} inner=0x{innerSec:X8}");

        // Regression shape (QC2-001): the nested target offset is numerically LARGER than the outer ROM section
        // offset, so descending-offset phase 3 used to rebuild the nested SetupData first, shift the decoded
        // container and then fail the outer blob rewrite (SectionMatchesOps) with
        // "Target section 0x.... not found during plan replay".
        Assert.True(innerSec > outerSec, $"expected the nested target 0x{innerSec:X8} to sit after the outer section 0x{outerSec:X8}");
        Assert.True(plan.Operations.Any(o => o.TargetSectionOffset == outerSec && o.Kind == PatchOperationKind.OverwriteBytes),
            "outer Setup blob rewrite op missing");
        Assert.True(plan.Operations.Any(o => o.TargetSectionOffset == outerSec && o.Kind == PatchOperationKind.SpliceRegion),
            "outer suppression splice op missing");
        Assert.True(plan.Operations.Any(o => o.TargetSectionOffset == innerSec && o.Kind == PatchOperationKind.UpdateSetupDefaults),
            "nested SetupData op missing");

        // 3. Optional: a length-changing splice before the nested target. The nested offset must be rebased over
        //    the delta the outer group materialised (Splicer.TranslateOffset).
        if (addExtraInsertSplice)
        {
            // splices target the Setup blob; with a whole-container blob (sibling present) offset 0 is the blob start.
            var blobStart = model.SetupBlobOffset;
            plan.Operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.SpliceRegion,
                TargetSectionOffset = outerSec,
                Offset = blobStart, // before the Aptio container prefix: shifts the whole inner FV by +4
                PreviousBytes = Array.Empty<byte>(),
                NewBytes = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF },
                Description = "QC2-001 test: 4-byte insert before the nested target",
                Sequence = 1000,
            });
        }

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error ?? built.Summary);
        Assert.Equal(rom.Length, built.OutputBytes.Length);

        var img2 = Load(built.OutputBytes);
        var model2 = img2.UefiSetup;
        Assert.NotNull(model2);
        var q2 = model2!.AllQuestions.FirstOrDefault(x => x.EngineTag is BQ b && b.Qid == qid);
        Assert.NotNull(q2);
        Assert.Equal(SetupAccessLevel.User, q2!.AccessLevel); // nested SetupData edit persisted
        Assert.Equal(0L, q2.OptimalDefault);                 // outer Setup blob IFR edit persisted
        Assert.True((q2.Visibility & SetupVisibility.Suppressed) == 0, "outer suppression splice did not persist");
    }

    [Fact]
    public void FfRebuilder_ApplyPlan_OuterContainerBeforeNestedSetupData_SetupBlobIsSetupFfs()
    {
        AssertDepth2OuterPlusNestedRebuild(withSiblingIio: false, addExtraInsertSplice: false);
    }

    [Fact]
    public void FfRebuilder_ApplyPlan_OuterContainerBeforeNestedSetupData_SetupBlobIsWholeContainer()
    {
        // X299 R6EE / WS SAGE shape: the Setup blob is the whole decoded FV (SocketIioConfig sibling merged),
        // so the outer op rewrites the entire container buffer and the nested SetupData target sits inside it.
        AssertDepth2OuterPlusNestedRebuild(withSiblingIio: true, addExtraInsertSplice: false);
    }

    [Fact]
    public void FfRebuilder_ApplyPlan_NestedTarget_IsRebasedOverAnOuterSpliceDelta()
    {
        AssertDepth2OuterPlusNestedRebuild(withSiblingIio: true, addExtraInsertSplice: true);
    }
}
