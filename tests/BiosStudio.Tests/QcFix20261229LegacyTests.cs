using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Legacy.Recipes;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-29 Legacy engine QC findings:
///  - F1: Award rebuild must preserve firmware blocks outside the LHA chain (AGESA `$AMD`, fixed `*ALIN16*` NCPUCODE);
///  - F2: Award rebuild writes an edited module in place when it still fits its slot (no blanket chain move);
///  - F3: fixed-address / offset-sensitive Award modules are written in place or rejected, never silently dropped;
///  - F4: AMI 0x1B inline-enum records require cfg bit 7 (0x80);
///  - F5: legacy Setup edits declare the intended ROM ranges for the post-write verifier;
///  - F6: AMI DMI recipe reads the DMI Data module (0x06) before the ROM ID tag module (0x0C);
///  - F7: Ami1BSlabParser decodes the real Core 8.00 SLAB directory (8-byte records + name table);
///  - F8: Phoenix whitelist recipe parameters (Mode / TargetVendorId / …) are reachable through the interface;
///  - F9: AwardSetupModel decodes a real `_ITEM.BIN` module (25-byte MenuItem rows) and unlocks it;
///  - F10: Award microcode engine scans the fixed `*ALIN16*` NCPUCODE block; Phoenix microcode engine scans Class C;
///  - F11: AMI Core 8.00 link pointer wrap no longer throws on Load;
///  - F12: Award LHA skipSize ≥ 0x80000000 no longer throws on Load;
///  - F13: legacy SPI chip patch declares the recalculated `$BCS` dword as an intended range;
///  - F14: RenameString fails cleanly when the slot is too small and slots are clamped to the buffer;
///  - F15: donor microcode matching considers Extended Signature Table CPUIDs.
/// </summary>
public sealed class QcFix20261229LegacyTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    private static ContainerInfo Whole(int length) => new() { PayloadOffset = 0, PayloadLength = length };

    // =====================================================================================
    // Fixtures
    // =====================================================================================

    /// <summary>
    /// 512 KB Award 6.00PG ROM: 3-module LHA chain @0x10000 (original.tmp 0x5000, HT.DLL 0x407A offset-sensitive
    /// uncompressed, awardext.rom 0x4080), an AGESA-like `$AMD` firmware block @0x20000 (with an erased hole inside),
    /// a fixed-address NCPUCODE `*ALIN16*` block @0x30000 (2 Intel microcodes) and a 64 KB BootBlock @0x70000.
    /// </summary>
    private static byte[] BuildAwardWithFirmwareBlocks(bool compressMain)
    {
        const int romSize = 0x80000;
        const int bbOff = romSize - 0x10000;
        const int chainStart = 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // original.tmp: Sign-On text + a `_ENC`-free minimal payload
        var origTmp = new byte[0x4000];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG, An Energy Star Ally\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0").CopyTo(origTmp, 0x100);
        for (int i = 0x800; i < 0xC00; i++) origTmp[i] = (byte)(i & 0xFF);
        Checksums.FixSum8InPlace(origTmp, origTmp.Length - 1);

        var htDll = new byte[0x500];
        htDll[0] = 0x4D; htDll[1] = 0x5A; htDll[2] = 0x90; // "MZ" + NOP
        for (int i = 3; i < htDll.Length; i++) htDll[i] = (byte)(i * 7);

        var awardExt = new byte[1024];
        Encoding.ASCII.GetBytes("AWARDEXT_CODE_BLOCK").CopyTo(awardExt, 0);

        var entries = new (string Name, ushort Id, byte[] Data, bool Compress)[]
        {
            ("original.tmp", 0x5000, origTmp, compressMain),
            ("HT.DLL", 0x407A, htDll, false),
            ("awardext.rom", 0x4080, awardExt, false),
        };

        int cursor = chainStart;
        foreach (var e in entries)
        {
            byte[] comp = e.Data;
            if (e.Compress)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(Codecs, CodecId.Lh5, e.Data);
                Assert.True(enc.Success, enc.Error);
                comp = enc.Data;
            }
            byte[] block = AwardLhaContainer.SerializeModule(e.Name, e.Id, 0x0000, e.Data, comp,
                isCompressedLh5: e.Compress, includeTrailing2ByteChecksum: true, levelId: 1);
            block.CopyTo(rom.AsSpan(cursor));
            cursor += block.Length;
            rom[cursor] = 0x00; // 1-byte inter-module gap
            cursor += 1;
        }

        // AGESA-like firmware block outside the LHA chain (0x20000..0x24000) with an erased 0x100 hole at 0x21000
        for (int i = 0x20000; i < 0x24000; i++)
            rom[i] = (i >= 0x21000 && i < 0x21100) ? (byte)0xFF : (byte)(0x40 + (i * 13 & 0x3F));
        Encoding.ASCII.GetBytes("$AMDAGESA").CopyTo(rom.AsSpan(0x20000));

        // Fixed-address NCPUCODE block (*ALIN16* footer terminates a 0x1000-byte block at 0x30000)
        const int ncpuStart = 0x30000;
        const int ncpuLen = 0x1000;
        var micro0 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000106A5u, 0x00000011u, 0x04142009u, 0x03u);
        var micro1 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000206C2u, 0x00000013u, 0x09072010u, 0x03u);
        micro0.CopyTo(rom.AsSpan(ncpuStart));
        micro1.CopyTo(rom.AsSpan(ncpuStart + micro0.Length));
        int footer = ncpuStart + ncpuLen;
        Encoding.ASCII.GetBytes("*ALIN16*").CopyTo(rom.AsSpan(footer));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(footer + 8, 4), ncpuLen);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(footer + 12, 4), 0u);
        Encoding.ASCII.GetBytes("NCPUCODE.BIN").CopyTo(rom.AsSpan(footer + 16));

        // BootBlock
        Encoding.ASCII.GetBytes("Award BootBlock BIOS v1.0 *BBSS* Phoenix - AwardBIOS v6.00PG").CopyTo(rom.AsSpan(bbOff + 0x100));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;

        Checksums.FixSum8InPlace(rom, bbOff - 1);
        return rom;
    }

    private static AwardImage LoadAward(byte[] rom) =>
        (AwardImage)new AwardEngine().Load(rom, "award_fixture.rom", Whole(rom.Length), Codecs);

    /// <summary>Real AMIBIOS8 GNAL layout: table at +0x18, entries RELATIVE to +0x18 (string address = 0x18 + entry).</summary>
    private static byte[] BuildGnal(string[] strings)
    {
        const int tableBase = 0x18;
        int dataStart = tableBase + strings.Length * 2;
        using var ms = new MemoryStream();
        var hdr = new byte[tableBase];
        Encoding.ASCII.GetBytes("GNALSU").CopyTo(hdr, 0);
        hdr[6] = 0x04;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x08, 4), 0x18);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x14, 4), 0x1238);
        ms.Write(hdr);

        var offsets = new ushort[strings.Length];
        int cur = dataStart;
        for (int i = 0; i < strings.Length; i++)
        {
            if (string.IsNullOrEmpty(strings[i])) { offsets[i] = 0; continue; }
            offsets[i] = (ushort)(cur - tableBase);
            cur += Encoding.ASCII.GetByteCount(strings[i]) + 1;
        }
        var w = new byte[2];
        foreach (ushort off in offsets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(w, off);
            ms.Write(w);
        }
        foreach (string s in strings)
        {
            if (string.IsNullOrEmpty(s)) continue;
            ms.Write(Encoding.ASCII.GetBytes(s));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    private static byte[] Pad4(byte[] src)
    {
        int len = (src.Length + 3) & ~3;
        var copy = new byte[len];
        Array.Copy(src, copy, src.Length);
        return copy;
    }

    private static byte[] BuildGnalStringsFixture() => BuildGnal(new[]
    {
        "",
        "Memory Configuration Protect",
        "Enable or disable memory protection.",
        "Enabled",
        "Disabled",
        "Quick Boot",
        "Skip memory test during POST.",
        "Auto",
    });

    /// <summary>
    /// 0x1B payload with one documented inline-enum record (cfg 0x81) and one record whose cfg byte has NO bit 7
    /// (0x01) — the shape a real string table can contain by accident. Only the 0x81 record may decode.
    /// </summary>
    private static byte[] BuildOneBWithUndocumentedCfg(out int validCfgOffset, out int bogusCfgOffset)
    {
        var b = new byte[0x200];
        int p = 0x40;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x16B7);
        b[p + 5] = 0x81;
        b[p + 6] = 0x02;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 2);
        b[p + 9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 10, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 12, 2), 4);
        validCfgOffset = p + 5;

        p = 0x80;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x1638);
        b[p + 5] = 0x01; // no bit 7 -> not a documented inline-enum record
        b[p + 6] = 0x02;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 6);
        b[p + 9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 10, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 12, 2), 4);
        bogusCfgOffset = p + 5;
        return b;
    }

    private static byte[] BuildOneBValid(out int cfgOffset)
    {
        var b = new byte[0x200];
        int p = 0x40;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x16B7);
        b[p + 5] = 0x81;
        b[p + 6] = 0x02;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 2);
        b[p + 9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 10, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 12, 2), 4);
        cfgOffset = p + 5;
        return b;
    }

    private static void WriteCore8Module(byte[] buf, int hdr, byte modId, uint subId, byte[] payload, uint nextLink, byte flags = 0x80)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + 0x00, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + 0x04, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + 0x08, 4), nextLink);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(hdr + 0x0C, 2), (ushort)Math.Min(payload.Length, 0xFFFF));
        buf[hdr + 0x0E] = modId;
        buf[hdr + 0x0F] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + 0x10, 4), subId);
        payload.CopyTo(buf.AsSpan(hdr + 20));
        uint sum = Checksums.Sum32LE(buf.AsSpan(hdr, 20 + payload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(hdr + 0x04, 4), unchecked(0u - sum));
    }

    /// <summary>
    /// 512 KB AMIBIOSC0800 ROM with the given Core 8.00 modules in chain order (first entry = chain head), an
    /// AMIBIOSC0800 root header, a 64 KB BootBlock holding `$BCS` + reset vector. Optionally patches the RootNode
    /// first-module link to <paramref name="linkOverride"/>.
    /// </summary>
    private static byte[] BuildCore8Rom((int Id, uint SubId, byte[] Payload)[] mods, uint? linkOverride = null, Action<byte[], int>? bootBlockHook = null)
    {
        const int romSize = 0x80000;
        const int bbOff = romSize - 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        // Core 8.00 module payloads must be DWORD-aligned (allocCompSize % 4 == 0) for the 32-bit checksum.
        var payloads = mods.Select(m => Pad4(m.Payload)).ToArray();
        int cursor = 0x10;
        var offsets = new int[mods.Length];
        for (int i = 0; i < mods.Length; i++)
        {
            offsets[i] = cursor;
            cursor = BinaryCursor.AlignUp(cursor + 20 + payloads[i].Length + 64, 16);
        }
        for (int i = 0; i < mods.Length; i++)
        {
            uint nextLink = i + 1 < mods.Length ? (uint)(offsets[i + 1] + 8) : 0xFFFFFFFFu;
            WriteCore8Module(rom, offsets[i], (byte)mods[i].Id, mods[i].SubId, payloads[i], nextLink);
        }

        int rootOff = bbOff - 0x10000;
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(rom.AsSpan(rootOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(rootOff + 0x12, 4), linkOverride ?? (uint)(offsets[0] + 8));

        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(rom.AsSpan(bbOff + 0x0500));
        Encoding.ASCII.GetBytes("$BCS").CopyTo(rom.AsSpan(bbOff + 0xFF4C));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;
        bootBlockHook?.Invoke(rom, bbOff);
        Assert.True(AmiLegacyEngine.FixBootBlockBcsChecksum(rom, bbOff, 0x10000, out _), "fixture $BCS fix-up failed");
        return rom;
    }

    private static AmiLegacyImage LoadAmi(byte[] rom) =>
        (AmiLegacyImage)new AmiLegacyEngine().Load(rom, "ami_fixture.rom", Whole(rom.Length), Codecs);

    private static byte[] BuildPhoenix40Rom(CodecId codec)
    {
        const int romSize = 0x80000;
        const int bbOff = romSize - 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        var bioscod0 = new byte[1024];
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x40, 2), 0x8086);
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x42, 2), 0x4232);
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x44, 2), 0x168C);
        BinaryPrimitives.WriteUInt16LittleEndian(bioscod0.AsSpan(0x46, 2), 0x001C);
        bioscod0[0x100] = 0x75;
        bioscod0[0x101] = 0x18;
        Encoding.ASCII.GetBytes("1802: Unauthorized network card is plugged in").CopyTo(bioscod0.AsSpan(0x110));

        var templat0 = new byte[1024];
        Encoding.ASCII.GetBytes("PTMP").CopyTo(templat0, 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x24, 2), 1); // menuCount
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x26, 2), 1); // itemCount
        int p = 0x28;
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 2, 2), 1);
        templat0[p + 4] = 0x01;
        p += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x00, 2), 0x0100);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x02, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x04, 2), 3);
        templat0[p + 0x08] = 1;
        templat0[p + 0x09] = 0x01;
        templat0[p + 0x0C] = 1;
        templat0[p + 0x0D] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(p + 0x0E, 2), 5);

        byte[] strings0 = BuildSimplePstrTable(new[] { "Main", "Boot Order", "Disabled", "Enabled" });
        byte[] setup0 = Encoding.ASCII.GetBytes("PHOENIX_SETUP0_CODE_BLOCK_PADDING_0123456789");
        var acpi0 = new byte[256];
        Encoding.ASCII.GetBytes("DSDT").CopyTo(acpi0, 0);
        byte[] update0 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000006FBu, 0x000000BAu, 0x08202008u, 0x80u);

        var modDefs = new (char Cls, byte Inst, byte[] Data, CodecId Codec)[]
        {
            ('B', 0, bioscod0, codec),
            ('T', 0, templat0, codec),
            ('S', 0, strings0, codec),
            ('E', 0, setup0, CodecId.None),
            ('A', 0, acpi0, CodecId.None),
            ('C', 0, update0, CodecId.None),
        };

        int cursor = 0;
        uint prevPhys = 0xFFFFFFFFu;
        var modOffsets = new int[modDefs.Length];
        for (int i = 0; i < modDefs.Length; i++)
        {
            var m = modDefs[i];
            byte[] comp = m.Data;
            if (m.Codec != CodecId.None)
            {
                var enc = LegacyBinaryHelpers.EncodeAndVerifyModule(Codecs, m.Codec, m.Data);
                Assert.True(enc.Success, enc.Error);
                comp = enc.Data;
            }
            int off = BinaryCursor.AlignUp(cursor, 16);
            modOffsets[i] = off;
            byte compByte = PhoenixLegacyCatalog.CodecToCompressionByte(m.Codec, 0x00);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x00, 4), prevPhys);
            rom[off + 0x04] = (byte)m.Cls;
            rom[off + 0x05] = m.Inst;
            rom[off + 0x06] = compByte;
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(off + 0x09, 2), 0x5000);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0B, 4), (uint)comp.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0F, 4), (uint)m.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x13, 4), 0xFFFFFFFFu);
            comp.CopyTo(rom.AsSpan(off + 27));
            prevPhys = LegacyBinaryHelpers.RomOffsetToPhysical(off, romSize);
            cursor = off + 27 + comp.Length;
        }

        int bcpPos = bbOff + 0x200;
        Encoding.ASCII.GetBytes("BCPSYS").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 24;
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(bcpPos + 8, 4), prevPhys);
        bcpPos += 24;

        Encoding.ASCII.GetBytes("BCPVPD").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 80;
        Encoding.ASCII.GetBytes("Manufacturer=LENOVO\0\0\0\0\0Product=ThinkPad T61\0\0\0\0\0\0\0\0\0\0").CopyTo(rom.AsSpan(bcpPos + 8));
        bcpPos += 80;

        Encoding.ASCII.GetBytes("BCPNV\0").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 16;
        bcpPos += 16;

        Encoding.ASCII.GetBytes("BCPSM\0").CopyTo(rom.AsSpan(bcpPos));
        rom[bcpPos + 6] = 1;
        rom[bcpPos + 7] = 16;

        Encoding.ASCII.GetBytes("$PHOENIX PhoenixBIOS 4.0 Release 6.1").CopyTo(rom.AsSpan(bbOff + 0x400));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;

        Checksums.FixSum16LEInPlace(rom, bbOff - 2);
        return rom;
    }

    private static PhoenixLegacyImage LoadPhoenix(byte[] rom) =>
        (PhoenixLegacyImage)new PhoenixLegacyEngine().Load(rom, "phx_fixture.rom", Whole(rom.Length), Codecs);

    private static byte[] BuildSimplePstrTable(string[] strings)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("PSTR"));
        var lenBuf = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)strings.Length);
        ms.Write(lenBuf);
        int headerLen = 6 + strings.Length * 2;
        int cur = headerLen;
        var offsets = new int[strings.Length];
        for (int i = 0; i < strings.Length; i++)
        {
            offsets[i] = cur;
            cur += Encoding.ASCII.GetByteCount(strings[i]) + 1 + 4;
        }
        foreach (int off in offsets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(lenBuf, (ushort)off);
            ms.Write(lenBuf);
        }
        foreach (string s in strings)
        {
            ms.Write(Encoding.ASCII.GetBytes(s));
            for (int p = 0; p < 5; p++) ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    // =====================================================================================
    // F1 — Award rebuild must preserve every byte outside the LHA module footprints
    // =====================================================================================

    [Fact]
    public void Award600_Load_MarksNonChainFirmwareBlocksAsProtectedHoles()
    {
        var img = LoadAward(BuildAwardWithFirmwareBlocks(compressMain: true));

        var holes = img.Regions.Where(r => r.Kind == FlashRegionKind.RomHole).ToList();
        // The hole covers the fixed block and its *ALIN16* footer/fix-up bytes.
        Assert.True(holes.Any(h => h.Name.Contains("NCPUCODE Block (*ALIN16*") && h.Offset == 0x30000 && h.EndOffset >= 0x3101C),
            "Fixed *ALIN16* NCPUCODE block must be a protected ROM hole. Holes: " +
            string.Join(" | ", holes.Select(h => $"0x{h.Offset:X}+0x{h.Length:X} {h.Name}")));
        // The AGESA-like $AMD block is protected on both sides of its internal erased 0x100 hole.
        Assert.True(holes.Any(h => h.Offset == 0x20000 && h.EndOffset == 0x21000),
            "AGESA-like $AMD block (first half) outside the LHA chain must be a protected ROM hole.");
        Assert.True(holes.Any(h => h.Offset == 0x21100 && h.EndOffset == 0x24000),
            "AGESA-like $AMD block (second half) outside the LHA chain must be a protected ROM hole.");

        // Fixed NCPUCODE block must also surface as a MicrocodeBank node.
        var nodes = new List<FirmwareNode>();
        CollectNodes(img.RootNode, nodes);
        Assert.True(nodes.Any(n => n.Kind == FirmwareNodeKind.MicrocodeBank && n.EngineTag is AwardNcpuCodeBlock),
            "Fixed *ALIN16* block must be exposed as a MicrocodeBank node.");
    }

    [Fact]
    public void Award600_SignOnRebuild_PreservesAgesaAndNcpuCodeBlocks_ByteForByte()
    {
        var rom = BuildAwardWithFirmwareBlocks(compressMain: true);
        var img = LoadAward(rom);
        var setup = (AwardSetupModel)img.Setup!;
        Assert.True(setup.SetSignOnMessage("BIOSAnything Legacy", out string signOnMsg), signOnMsg);

        var built = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification!.Passed);

        // QC F1: $AMD AGESA block and the fixed *ALIN16* NCPUCODE block must be byte-identical after the rebuild.
        Assert.SequenceEqual<byte>(rom.AsSpan(0x20000, 0x4000), built.OutputBytes.AsSpan(0x20000, 0x4000));
        Assert.SequenceEqual<byte>(rom.AsSpan(0x30000, 0x1000), built.OutputBytes.AsSpan(0x30000, 0x1000));
        Assert.SequenceEqual<byte>(rom.AsSpan(0x70000), built.OutputBytes.AsSpan(0x70000));

        Assert.NotNull(built.Verification.Checks.FirstOrDefault(c => c.Name == "StockBytesPreserved" && c.Passed));
        Assert.NotNull(built.Verification.Checks.FirstOrDefault(c => c.Name == "ProtectedHolesPreserved" && c.Passed));
        Assert.NotNull(built.Verification.Checks.FirstOrDefault(c => c.Name == "ModifiedTargetsWritten" && c.Passed));
    }

    // =====================================================================================
    // F2 — Award Tier-1 in-place rebuild
    // =====================================================================================

    [Fact]
    public void Award600_SignOnEdit_FittingItsSlot_IsWrittenInPlace_AndEverythingElseIsByteIdentical()
    {
        var rom = BuildAwardWithFirmwareBlocks(compressMain: false); // -lh0-: the edit keeps the exact slot length
        var img = LoadAward(rom);
        var mod5000 = img.Modules.First(m => m.ModuleId == 0x5000);
        var setup = (AwardSetupModel)img.Setup!;
        Assert.True(setup.SetSignOnMessage("BIOSAnything Legacy", out string msg), msg);

        var built = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(built.Success, built.Error);
        Assert.True(built.ZeroShiftGapMode, "An edit that fits its slot must use the in-place Tier-1 path.");
        Assert.Contains("in place", built.Summary);

        var reloaded = LoadAward(built.OutputBytes);
        Assert.Equal(img.Modules.Count, reloaded.Modules.Count);
        foreach (var (before, after) in img.Modules.Zip(reloaded.Modules))
        {
            Assert.Equal(before.NodeId, after.NodeId);
            Assert.Equal(before.RomOffset, after.RomOffset, $"Module {before.Filename} moved (QC F2 in-place violation).");
        }

        // Everything outside the module 0x5000 footprint is byte-identical — except the single stock global 8-bit
        // checksum byte in the last main-area slot before the BootBlock (the balance fix-up rewrites it in place).
        int slotStart = mod5000.RomOffset;
        int slotEnd = mod5000.RomOffset + mod5000.TotalDiskFootprint;
        int checksumSlot = img.BootBlockOffset - 1;
        Assert.SequenceEqual<byte>(rom.AsSpan(0, slotStart), built.OutputBytes.AsSpan(0, slotStart));
        Assert.SequenceEqual<byte>(rom.AsSpan(slotEnd, checksumSlot - slotEnd), built.OutputBytes.AsSpan(slotEnd, checksumSlot - slotEnd));
        Assert.SequenceEqual<byte>(rom.AsSpan(img.BootBlockOffset), built.OutputBytes.AsSpan(img.BootBlockOffset));
    }

    [Fact]
    public void Award600_Relayout_KeepsChainAnchoredModulesAtStockOffsets_AndNeverMovesChainToZero()
    {
        var rom = BuildAwardWithFirmwareBlocks(compressMain: true); // LH5 re-encode may outgrow the slot
        var img = LoadAward(rom);
        var htBefore = img.Modules.First(m => m.Filename == "HT.DLL");
        int chainStart = img.Modules.Min(m => m.RomOffset);
        var setup = (AwardSetupModel)img.Setup!;
        Assert.True(setup.SetSignOnMessage("BIOSAnything Legacy Signon Text", out string msg), msg);

        var built = img.Rebuild(new FirmwarePatchPlan());
        Assert.True(built.Success, built.Error);

        var reloaded = LoadAward(built.OutputBytes);
        var htAfter = reloaded.Modules.First(m => m.Filename == "HT.DLL");
        Assert.Equal(htBefore.RomOffset, htAfter.RomOffset, "Offset-sensitive HT.DLL must never be relocated.");

        int newChainStart = reloaded.Modules.Min(m => m.RomOffset);
        Assert.True(newChainStart >= chainStart - 0x2000,
            $"Relayout must keep the chain at its stock region (stock 0x{chainStart:X}, new 0x{newChainStart:X}).");
    }

    // =====================================================================================
    // F3 — fixed / offset-sensitive module edits are in place or rejected
    // =====================================================================================

    [Fact]
    public void Award600_OffsetSensitiveModule_SameSizeReplaceNode_IsWrittenInPlace()
    {
        var rom = BuildAwardWithFirmwareBlocks(compressMain: false);
        var img = LoadAward(rom);
        var ht = img.Modules.First(m => m.Filename == "HT.DLL");
        byte[] payload = img.ReadModulePayload(ht, decompressed: true)!;
        byte[] updated = (byte[])payload.Clone();
        updated[0x10] ^= 0xFF;

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = ht.NodeId,
            PreviousBytes = payload,
            NewBytes = updated,
            Description = "HT.DLL same-size edit",
        });

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification!.Passed, built.Error);
        Assert.NotNull(built.Verification.Checks.FirstOrDefault(c => c.Name == "ModifiedTargetsWritten" && c.Passed));

        var reloaded = LoadAward(built.OutputBytes);
        var htAfter = reloaded.Modules.First(m => m.Filename == "HT.DLL");
        Assert.Equal(ht.RomOffset, htAfter.RomOffset, "Offset-sensitive module must stay at its hard-coded offset.");
        byte[] after = reloaded.ReadModulePayload(htAfter, decompressed: true)!;
        Assert.Equal(updated[0x10], after[0x10], "The edited payload byte must actually have been written.");
        Assert.Equal(updated.Length, after.Length);
    }

    [Fact]
    public void Award600_OffsetSensitiveModule_GrowingReplaceNode_IsRejectedWithExplicitError()
    {
        var rom = BuildAwardWithFirmwareBlocks(compressMain: false);
        var img = LoadAward(rom);
        var ht = img.Modules.First(m => m.Filename == "HT.DLL");
        byte[] payload = img.ReadModulePayload(ht, decompressed: true)!;
        var grown = new byte[payload.Length + 8];
        payload.CopyTo(grown, 0);

        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = ht.NodeId,
            PreviousBytes = payload,
            NewBytes = grown,
            Description = "HT.DLL growing edit",
        });

        var built = img.Rebuild(plan);
        Assert.False(built.Success, "Growing a fixed-address / offset-sensitive module must be rejected, not silently dropped.");
        Assert.Contains("fixed offset", built.Error ?? "");
        Assert.Contains("HT.DLL", built.Error ?? "");
    }

    // =====================================================================================
    // F4 — AMI 0x1B enum records require cfg bit 7 (0x80)
    // =====================================================================================

    [Fact]
    public void Ami8_EnumDecoder_RejectsCfgByteWithoutBit7()
    {
        byte[] gnal = BuildGnalStringsFixture();
        byte[] mod1B = BuildOneBWithUndocumentedCfg(out int validCfgOffset, out int bogusCfgOffset);

        var model = new AmiLegacySetupModel(FirmwareFamily.LegacyAmiBios8, mod1B, gnal, "synthetic 1B/21 (cfg gate)");

        Assert.Equal(1, model.EnumRecordCount);
        Assert.Equal(1, model.AllQuestions.Count);
        Assert.Equal("Memory Configuration Protect", model.AllQuestions[0].Name);
        Assert.True(model.AllQuestions.All(q => !q.Id.Contains("1638")));
        Assert.Equal(0x81, mod1B[validCfgOffset]);
        Assert.Equal(0x01, mod1B[bogusCfgOffset]);

        // The unlock recipe must not rewrite the undocumented cfg byte either.
        var img = LoadAmi(BuildCore8Rom(new[]
        {
            (0x1B, 0x00000000u, mod1B),
            (0x21, 0x00045553u, gnal),
        }));
        var recipe = new UnlockLegacyHiddenOptionsRecipe();
        var res = recipe.BuildPlan(img);
        // Nothing is hidden in this fixture (cfg 0x81 = User tier), so the unlock must be a no-op/failure.
        Assert.False(res.Success, "Unlock must not find unlockable items when the only restricted-tier record has no bit 7.");
    }

    // =====================================================================================
    // F5 — legacy Setup edits declare their intended ROM ranges
    // =====================================================================================

    [Fact]
    public void Ami8_SetupEdit_DeclaresModuleSlotAsIntendedRange()
    {
        byte[] gnal = BuildGnalStringsFixture();
        byte[] mod1B = BuildOneBValid(out int cfgOffset);
        // Make the record Supervisor-tier (cfg 0x82) so the unlock recipe has work to do.
        mod1B[cfgOffset] = 0x82;
        var img = LoadAmi(BuildCore8Rom(new[]
        {
            (0x1B, 0x00000000u, mod1B),
            (0x21, 0x00045553u, gnal),
        }));

        var res = new UnlockLegacyHiddenOptionsRecipe().BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var declared = res.Plan!.Operations.Where(o => o.TargetSectionOffset >= 0 && o.NewBytes.Length > 0).ToList();
        Assert.True(declared.Count > 0, "QC F5: a legacy Setup edit must declare its intended ROM range(s).");
        var mod1BEntry = img.Modules.First(m => m.ModuleId == 0x1B);
        Assert.True(declared.Any(o => o.TargetSectionOffset == mod1BEntry.RomOffset),
            "The Module 0x1B slot must be declared as an intended range.");

        var built = img.Rebuild(res.Plan!);
        Assert.True(built.Success, built.Error);
    }

    [Fact]
    public void Award600_SignOnEdit_DeclaresIntendedRange()
    {
        var img = LoadAward(BuildAwardWithFirmwareBlocks(compressMain: false));
        var setup = (AwardSetupModel)img.Setup!;
        Assert.True(setup.SetSignOnMessage("BIOSAnything Legacy", out string msg), msg);

        var plan = new FirmwarePatchPlan();
        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(plan.Operations.Any(o => o.Kind == PatchOperationKind.UpdateSetupDefaults && o.TargetSectionOffset >= 0 && o.NewBytes.Length > 0),
            "QC F5: an Award Sign-On edit must declare the rewritten module slot as an intended range.");
    }

    // =====================================================================================
    // F6 — AMI DMI recipe prefers Module 0x06 over Module 0x0C
    // =====================================================================================

    [Fact]
    public void Ami8SignOnDmiRecipe_SelectsModule06_BeforeModule0C()
    {
        // Physical chain order deliberately puts the ROM-ID tag (0x0C, 8 bytes "A0999001") BEFORE the DMI module (0x06).
        var tag = Encoding.ASCII.GetBytes("A0999001");
        var dmi = new byte[0x400];
        Encoding.ASCII.GetBytes("_AMIDMI_").CopyTo(dmi, 0);
        dmi[8] = 0x00;
        Encoding.ASCII.GetBytes("American Megatrends Inc.").CopyTo(dmi, 0x2E);
        byte[] gnal = BuildGnalStringsFixture();
        byte[] mod1B = BuildOneBValid(out _);

        var img = LoadAmi(BuildCore8Rom(new[]
        {
            (0x0C, 0u, tag),
            (0x06, 0u, dmi),
            (0x1B, 0x00000000u, mod1B),
            (0x21, 0x00045553u, gnal),
        }));

        Assert.True(img.Modules.Count == 4, $"fixture modules={img.Modules.Count}: {string.Join(",", img.Modules.Select(m => $"0x{m.ModuleId:X2}@{m.RomOffset:X}"))}");
        Assert.NotNull(img.ReadModulePayload(img.Modules.First(m => m.ModuleId == 0x06), decompressed: true));
        var recipe = new BiosSignOnEditRecipe { NewText = "BIOSAnything Mod" };
        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.Contains("Module 0x06", preview.Summary);
        Assert.Contains("American Megatrends Inc.", preview.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var op = res.Plan!.Operations.First(o => o.Kind == PatchOperationKind.ReplaceNode);
        var mod06 = img.Modules.First(m => m.ModuleId == 0x06);
        Assert.Equal(mod06.NodeId, op.TargetNodeId);

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        var reloaded = LoadAmi(built.OutputBytes);
        byte[] after = reloaded.ReadModulePayload(reloaded.Modules.First(m => m.ModuleId == 0x06), decompressed: true)!;
        Assert.Contains("BIOSAnything Mod", Encoding.ASCII.GetString(after));
    }

    // =====================================================================================
    // F7 — real Core 8.00 SLAB directory decoding
    // =====================================================================================

    [Fact]
    public void Ami1BSlabParser_DecodesRealCore8Directory_AndRejectsGarbage()
    {
        var buf = new byte[0x100];
        const int count = 3;
        const int hdrSize = 0x60;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), hdrSize);
        var dests = new uint[] { 0x000F0000u, 0x000F4000u, 0x000FC000u };
        var sizes = new uint[] { 0x4000u, 0x8000u, 0x2000u };
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + i * 8, 4), dests[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + i * 8 + 4, 4), sizes[i]);
        }
        int c = 4 + count * 8;
        Encoding.ASCII.GetBytes("4.12\0").CopyTo(buf, c);
        c += 6;
        void Name(byte type, int recIndex, string name)
        {
            buf[c] = type;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(c + 1, 2), (ushort)(4 + recIndex * 8));
            Encoding.ASCII.GetBytes(name).CopyTo(buf, c + 3);
            c += 3 + name.Length + 1;
        }
        Name(1, 0, "POST_CSEG");
        Name(1, 1, "DIM_CSEG");
        Name(3, 2, "SHADOWREGIONS");

        var subs = Ami1BSlabParser.ParseSubModules(buf);
        Assert.Equal(3, subs.Count);
        Assert.Equal("POST_CSEG", subs[0].Name);
        Assert.Equal("DIM_CSEG", subs[1].Name);
        Assert.Equal("SHADOWREGIONS", subs[2].Name);
        Assert.Equal(0x000F0000u, subs[0].DestAddress);
        Assert.Equal(0x8000, subs[1].Size);
        Assert.Equal(3, subs[2].SubModuleType);
        Assert.True(subs.All(s => s.OffsetIn1B == -1), "Real SLAB records describe destination segments, not in-buffer slices.");

        // Garbage name table -> layout rejected (no bogus entries).
        var garbage = (byte[])buf.Clone();
        Array.Fill(garbage, (byte)0xEE, 4 + count * 8, hdrSize - (4 + count * 8));
        Assert.Equal(0, Ami1BSlabParser.ParseSubModules(garbage).Count);
    }

    // =====================================================================================
    // F8 — Phoenix whitelist recipe parameters
    // =====================================================================================

    [Fact]
    public void PhoenixWhitelistRecipe_ParameterOverrides_AreReachableThroughInterface()
    {
        var rom = BuildPhoenix40Rom(CodecId.None);
        var img = LoadPhoenix(rom);
        var recipe = new PhoenixWhitelistRecipe();
        IParameterizedModRecipe parameterized = recipe;
        Assert.True(parameterized.Parameters.Count >= 5, "Recipe must publish its Mode/Target*/Replacement* parameters.");

        var parameters = new Dictionary<string, string>
        {
            ["Mode"] = "TableEntrySwap",
            ["TargetVendorId"] = "0x8086",
            ["TargetDeviceId"] = "0x4232",
            ["ReplacementVendorId"] = "0x8086",
            ["ReplacementDeviceId"] = "0x08B1",
        };

        var preview = parameterized.Preview(img, parameters);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.Contains("TableEntrySwap", preview.Summary);

        var res = parameterized.BuildPlan(img, parameters);
        Assert.True(res.Success, res.Error);
        var op = res.Plan!.Operations.First(o => o.Kind == PatchOperationKind.ReplaceNode);
        var payloadBefore = img.ReadNodePayload(FindNode(img.RootNode, op.TargetNodeId!), decompressed: true)!;

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        var reloaded = LoadPhoenix(built.OutputBytes);
        var payloadAfter = reloaded.ReadNodePayload(FindNode(reloaded.RootNode, op.TargetNodeId!)!, decompressed: true)!;
        Assert.Equal(0x08B1, BinaryPrimitives.ReadUInt16LittleEndian(payloadAfter.AsSpan(0x42, 2)));
        Assert.Equal(0x8086, BinaryPrimitives.ReadUInt16LittleEndian(payloadAfter.AsSpan(0x40, 2)));
        Assert.Equal(payloadBefore[0x100], payloadAfter[0x100]); // TableEntrySwap must not touch the branch opcode

        // The default (instance property) recipe must be untouched by the parameterized call.
        Assert.Equal(PhoenixWhitelistPatchMode.BranchBypass, recipe.Mode);
        Assert.True(recipe.TargetVendorId == null);

        // Invalid mode is reported, not thrown.
        var bad = parameterized.Preview(img, new Dictionary<string, string> { ["Mode"] = "Nope" });
        Assert.False(bad.IsApplicable);
        Assert.Contains("Nope", bad.Summary);

        // Device-ID filter that matches nothing -> hit exists but no table entry for that device.
        var miss = parameterized.BuildPlan(img, new Dictionary<string, string>
        {
            ["Mode"] = "TableEntrySwap",
            ["TargetVendorId"] = "0x8086",
            ["TargetDeviceId"] = "0x9999",
        });
        Assert.False(miss.Success);
    }

    private static FirmwareNode FindNode(FirmwareNode root, string id)
    {
        if (root.Id == id) return root;
        foreach (var c in root.Children)
        {
            var hit = FindNodeOrNull(c, id);
            if (hit != null) return hit;
        }
        throw new AssertFailedException($"Node '{id}' not found.");
    }

    private static FirmwareNode? FindNodeOrNull(FirmwareNode node, string id)
    {
        if (node.Id == id) return node;
        foreach (var c in node.Children)
        {
            var hit = FindNodeOrNull(c, id);
            if (hit != null) return hit;
        }
        return null;
    }

    private static void CollectNodes(FirmwareNode node, List<FirmwareNode> acc)
    {
        acc.Add(node);
        foreach (var c in node.Children) CollectNodes(c, acc);
    }

    // =====================================================================================
    // F9 — real Award `_ITEM.BIN` module decoding
    // =====================================================================================

    private static byte[] BuildRealItemBin(int rows)
    {
        var buf = new byte[16 + rows * 25 + 16];
        Encoding.ASCII.GetBytes("_ITEM.BIN").CopyTo(buf, 0);
        ushort[] statuses = { 0x0008, 0x0008, 0x0004, 0x0000, 0x0113, 0x0008 };
        for (int i = 0; i < rows; i++)
        {
            int off = 16 + i * 25;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x00, 2), statuses[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x02, 2), (ushort)(0x0E00 + i));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x04, 2), 0xF842);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x06, 2), 0x0040);
            buf[off + 0x08] = 0xFD;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x09, 2), 0x0001);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x0D, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x0F, 2), 1);
            buf[off + 0x11] = 0x42;
            buf[off + 0x12] = 0xA1;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x17, 2), (ushort)(0x031C + i));
        }
        return buf;
    }

    [Fact]
    public void AwardSetupModel_DecodesRealItemBinRows_AndUnlocksThem()
    {
        byte[] itemBin = BuildRealItemBin(rows: 6);
        var origTmp = new byte[0x2000];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG").CopyTo(origTmp, 0x100);

        var model = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "real _ITEM.BIN", externalEnCode: null, externalItemBin: itemBin);

        // Rows 0..3 are well-formed; row 4 (ItemStatus 0x0113) breaks the leading run and stops the walk.
        Assert.Equal(4, model.RealItemRecordCount);
        Assert.Equal(4, model.AllQuestions.Count);
        Assert.Equal(SetupAccessLevel.Hidden, model.AllQuestions[0].AccessLevel);
        Assert.Equal(SetupAccessLevel.Hidden, model.AllQuestions[1].AccessLevel);
        Assert.Equal(SetupAccessLevel.Oem, model.AllQuestions[2].AccessLevel);
        Assert.Equal(SetupAccessLevel.User, model.AllQuestions[3].AccessLevel);

        // Unlock: hidden (0x0008) / show-only (0x0004) bits are cleared, unrelated status bits are preserved.
        Assert.True(model.SetAccessLevel(model.AllQuestions[0], SetupAccessLevel.User, out string msg1), msg1);
        Assert.Contains("0x0008", msg1);
        Assert.True(model.SetAccessLevel(model.AllQuestions[2], SetupAccessLevel.User, out string msg2), msg2);
        Assert.True(model.HasItemBinEdits);
        Assert.True(model.HasEdits);

        byte[] updated = model.GetUpdatedItemBin()!;
        Assert.Equal(0x0000, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 0 * 25, 2)));
        Assert.Equal(0x0000, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 2 * 25, 2)));
        Assert.Equal(0x0008, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 1 * 25, 2)));
        // original.tmp itself was not touched by an external _ITEM.BIN edit.
        Assert.False(model.HasOriginalTmpEdits);

        // An external _ITEM.BIN without any well-formed rows leaves the model inert (no fake questions).
        var empty = new byte[64];
        Encoding.ASCII.GetBytes("_ITEM.BIN").CopyTo(empty, 0);
        var inert = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "empty _ITEM.BIN", null, empty);
        Assert.Equal(0, inert.RealItemRecordCount);
        Assert.Equal(0, inert.AllQuestions.Count);
        Assert.False(inert.CanToggleVisibility);
    }

    // =====================================================================================
    // F10 — microcode scanning: Award fixed NCPUCODE block + Phoenix Class C module
    // =====================================================================================

    [Fact]
    public void AwardMicrocodeEngine_ScansFixedAlin16Block()
    {
        var img = LoadAward(BuildAwardWithFirmwareBlocks(compressMain: false));
        var entries = new AwardMicrocodeEngine().Scan(img);

        Assert.Equal(2, entries.Count);
        Assert.True(entries.All(e => e.LocationDescription.Contains("Award[*ALIN16*:")),
            $"Expected the fixed *ALIN16* bank location, got: {string.Join("; ", entries.Select(e => e.LocationDescription))}");
        Assert.Equal(0x000106A5u, entries[0].PrimaryCpuId);
        Assert.Equal(0x30000, entries[0].RomOffset);
        Assert.Equal(0x000206C2u, entries[1].PrimaryCpuId);
    }

    [Fact]
    public void PhoenixMicrocodeEngine_ScansClassCUpdateModule()
    {
        var img = LoadPhoenix(BuildPhoenix40Rom(CodecId.None));
        var engine = new PhoenixLegacyMicrocodeEngine();
        Assert.Equal(CpuArch.Intel, engine.SupportedArch);

        var entries = engine.Scan(img);
        Assert.Equal(1, entries.Count);
        Assert.Equal(0x000006FBu, entries[0].PrimaryCpuId);
        Assert.Contains("Phoenix[C0:", entries[0].LocationDescription);
        Assert.True(img.Warnings.Any(w => w.Contains("Phoenix 4.0 microcode", StringComparison.Ordinal)));
    }

    // =====================================================================================
    // F11 / F12 — malformed LHA / Core 8.00 link pointers must not throw
    // =====================================================================================

    [Fact]
    public void AmiLegacy_Core8WrappedLinkPointer_LoadsWithoutException()
    {
        byte[] gnal = BuildGnalStringsFixture();
        byte[] mod1B = BuildOneBValid(out _);
        var rom = BuildCore8Rom(new[]
        {
            (0x1B, 0x00000000u, mod1B),
            (0x21, 0x00045553u, gnal),
        }, linkOverride: 0xFFFFFFF8u); // +12 wraps to 4 in 32-bit, (int)linkPos - 8 is negative

        AmiLegacyImage img = LoadAmi(rom); // must not throw ArgumentOutOfRangeException
        Assert.Equal(0, img.Modules.Count);

        // Every wrapped pointer value in the dangerous range must be rejected by the link validator.
        for (uint link = 0xFFFFFFF0u; link <= 0xFFFFFFFEu; link += 3)
            Assert.False(AmiLegacyImage.IsValidCore8ModuleLink(rom, link, 0x70000));
    }

    [Fact]
    public void AwardLha_HugeSkipSize_IsRejectedWithoutException()
    {
        var rom = new byte[0x20000];
        Array.Fill<byte>(rom, 0xFF);
        const int off = 0x1000;
        // Level-0 header with skipSize >= 0x80000000 (would narrow to a negative int)
        rom[off + 0x00] = 20;
        Encoding.ASCII.GetBytes("-lh5-").CopyTo(rom.AsSpan(off + 2));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 7, 4), 0xFFFFFFF0u);
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0B, 4), 0x4000u);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(off + 0x11, 2), 0x5000);
        rom[off + 0x14] = 0;   // level 0
        rom[off + 0x15] = 4;   // nameLen
        Encoding.ASCII.GetBytes("test").CopyTo(rom.AsSpan(off + 0x16));
        rom[off + 0x01] = Checksums.Sum8(rom.AsSpan(off + 2, 20));

        Assert.False(AwardLhaContainer.TryParseModuleAt(rom, off, rom.Length, out _));
        Assert.True(AwardLhaContainer.LooksLikeLhaAt(rom, off, rom.Length));

        // Full engine load of the crafted image must not throw either.
        var img = (AwardImage)new AwardEngine().Load(rom, "bad_lha.rom", Whole(rom.Length), Codecs);
        Assert.Equal(0, img.Modules.Count);
    }

    // =====================================================================================
    // F13 — SPI chip patch declares the recalculated $BCS dword
    // =====================================================================================

    [Fact]
    public void AmiSpiChipPatch_DeclaresRecalculatedBcsDwordRange()
    {
        byte[] gnal = BuildGnalStringsFixture();
        byte[] mod1B = BuildOneBValid(out _);
        var rom = BuildCore8Rom(new[]
        {
            (0x1B, 0x00000000u, mod1B),
            (0x21, 0x00045553u, gnal),
        }, bootBlockHook: (buf, bbOff) =>
        {
            // Winbond W25X16 driver fingerprint inside the BootBlock: base 2 MB, REMS EF 14, RDID EF 30
            byte[] basePat = { 0x00, 0x00, 0x20, 0x00 };
            basePat.CopyTo(buf, bbOff + 0x2000);
            buf[bbOff + 0x2040] = 0xEF;
            buf[bbOff + 0x2041] = 0x14;
            buf[bbOff + 0x2060] = 0xEF;
            buf[bbOff + 0x2061] = 0x30;
        });

        var img = LoadAmi(rom);
        var recipe = new LegacySpiChipPatchRecipe();
        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        Assert.True(res.Plan!.AllowProtectedRangeOverride);

        int bcs = img.BcsOffset;
        Assert.True(bcs >= 0);
        var bcsOps = res.Plan.Operations
            .Where(o => o.Kind == PatchOperationKind.OverwriteBytes && o.Offset == bcs + 4)
            .ToList();
        Assert.Equal(1, bcsOps.Count);
        Assert.Equal(4, bcsOps[0].NewBytes.Length);

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        Assert.SequenceEqual<byte>(bcsOps[0].NewBytes, built.OutputBytes.AsSpan(bcs + 4, 4));
        Assert.Equal(0x15, built.OutputBytes[img.BootBlockOffset + 0x2041]);
        Assert.Equal(0x40, built.OutputBytes[img.BootBlockOffset + 0x2061]);
        Assert.Equal(0x40, built.OutputBytes[img.BootBlockOffset + 0x2002]);
    }

    // =====================================================================================
    // F14 — string slot bounds
    // =====================================================================================

    [Fact]
    public void AwardSetupModel_RenameString_TooLongFails_AndTruncatedTableIsClamped()
    {
        // `_ENC` table: "Enabled" (slot 8) / "Disabled" (slot 9) with a corrupted offset entry pointing past the buffer.
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("_ENC"));
        ms.Write(new byte[] { 0x02, 0x00 });
        int headerLen = 6 + 4;
        ms.Write(new byte[] { (byte)headerLen, 0x00 });              // string 1 offset
        ms.Write(new byte[] { (byte)(headerLen + 8), 0x00 });        // string 2 offset
        ms.Write(Encoding.ASCII.GetBytes("Enabled\0"));
        ms.Write(new byte[] { 0x00, 0x00, 0x00 });
        ms.Write(Encoding.ASCII.GetBytes("Disabled\0"));
        ms.Write(new byte[] { 0x00, 0x00 });
        byte[] enc = ms.ToArray();

        // Corrupt string 1's *next* offset so the old "next - abs - 1" arithmetic exceeded the buffer.
        BinaryPrimitives.WriteUInt16LittleEndian(enc.AsSpan(6, 2), (ushort)headerLen);
        BinaryPrimitives.WriteUInt16LittleEndian(enc.AsSpan(8, 2), 0xFFF0);

        var origTmp = new byte[0x400];
        Encoding.ASCII.GetBytes("Award Modular BIOS v6.00PG").CopyTo(origTmp, 0x40);
        enc.CopyTo(origTmp, 0x100);

        var model = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "clamped _ENC");
        Assert.True(model.CanRenameStrings, "Both _ENC strings must parse even though the offset table is truncated.");

        string longText = new string('X', 200);
        Assert.False(model.RenameString(1, longText, out string msg));
        Assert.True(msg.Length > 0);
        Assert.False(model.HasEdits);
        Assert.SequenceEqual<byte>(origTmp.AsSpan(0, 0x400), model.GetUpdatedOriginalTmp().AsSpan(0, 0x400));

        // A fitting rename still works and only touches the slot bytes.
        Assert.True(model.RenameString(1, "Active", out string okMsg), okMsg);
        Assert.True(model.HasEdits);
        byte[] updated = model.GetUpdatedOriginalTmp();
        byte[] slot = updated.AsSpan(0x100 + headerLen, 8).ToArray();
        Assert.True(Encoding.ASCII.GetString(slot).StartsWith("Active", StringComparison.Ordinal));
        Assert.SequenceEqual<byte>(origTmp.AsSpan(0, 0x100), updated.AsSpan(0, 0x100));
    }

    // =====================================================================================
    // F15 — donor microcode matching honours Extended Signature Table CPUIDs
    // =====================================================================================

    [Fact]
    public void MicrocodeHelper_MatchesDonorByExtendedSignatureTableCpuId()
    {
        var target = new MicrocodeEntry
        {
            Arch = CpuArch.Intel,
            PrimaryCpuId = 0x000106A2u,
            Revision = 0x00000010u,
            PlatformFlags = 0x03u,
            DateDisplay = "2010-01-01",
            SortDateOrdinal = 20100101,
        };
        var donor = new MicrocodeEntry
        {
            Arch = CpuArch.Intel,
            PrimaryCpuId = 0x000106A4u, // different primary signature …
            CoveredCpuIds = new[] { 0x000106A4u, 0x000106A2u }, // … but the EXT table also covers the target CPUID
            Revision = 0x00000020u,
            PlatformFlags = 0x03u,
            DateDisplay = "2011-01-01",
            SortDateOrdinal = 20110101,
        };

        var plan = LegacyIntelMicrocodeHelper.BuildSwapPlan(new[] { target }, new[] { donor }, forceEraMismatch: false);
        Assert.True(plan.EraCompatible);
        var action = plan.Actions.First(a => ReferenceEquals(a.Target, target));
        Assert.Equal(MicrocodeMatchDecision.Swap, action.Decision);
        Assert.True(ReferenceEquals(action.Replacement, donor));

        // A donor that neither matches by primary nor by EXT signature must stay Uncovered.
        var other = new MicrocodeEntry
        {
            Arch = CpuArch.Intel,
            PrimaryCpuId = 0x000306A9u,
            CoveredCpuIds = new[] { 0x000306A9u },
            Revision = 0x00000030u,
            PlatformFlags = 0x03u,
        };
        var uncovered = LegacyIntelMicrocodeHelper.BuildSwapPlan(new[] { target }, new[] { other }, forceEraMismatch: false);
        Assert.False(uncovered.EraCompatible);
        Assert.Equal(MicrocodeMatchDecision.Uncovered, uncovered.Actions.First(a => ReferenceEquals(a.Target, target)).Decision);
    }
}
