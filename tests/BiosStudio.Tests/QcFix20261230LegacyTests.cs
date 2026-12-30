using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Patching;
using BiosStudio.Core.Safety;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Award;
using BiosStudio.Engines.Legacy.PhoenixLegacy;
using BiosStudio.Engines.Legacy.Recipes;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-30 Legacy engine QC findings:
///  - F1: AMI Core 8.00 relink must never relocate [FIXED] (flags 0x10/0x40) modules (refuse growth, keep offset);
///  - F2: multi-bank microcode swap must not throw duplicate-key on bank-relative BlobOffset;
///  - F3: 4 MB mirrored AMI raw/BootBlock edits declare mirrored intended ranges (both halves, full ROM limit);
///  - F4: AMI/Phoenix Tier-1 in-place rebuild clears only the module's own stock footprint, not the whole slot;
///  - F5: AMIEBBLK NextLinkPos 32-bit overflow no longer throws on Load;
///  - F6: Intel microcode header totalSize/dataSize int overflow no longer throws / loses entries;
///  - F7: setup set-access on a real AMI choice/numeric 0x1B record is refused (no 0xC1 -> 0xC7 write);
///  - F8: legacy.ami8-setup-record-edit --param Cfg validates the NEW cfg against the record shape;
///  - F9: Award real _ITEM.BIN gate accepts documented status bits + u16 MaxVal (hidden rows 12-13 unlock);
///  - F10: resized microcode bank rebuild preserves inter-entry gap bytes;
///  - F11: Award real _ITEM.BIN model reports CanEditDefaults=false.
/// </summary>
public sealed class QcFix20261230LegacyTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();

    private static ContainerInfo Whole(int length) => new() { PayloadOffset = 0, PayloadLength = length };

    // =====================================================================================
    // Common fixtures
    // =====================================================================================

    private static byte[] Pad4(byte[] src)
    {
        int len = BinaryCursor.AlignUp(src.Length, 4);
        var copy = new byte[len];
        Array.Copy(src, copy, src.Length);
        return copy;
    }

    private static void WriteCore8Module(byte[] buf, int hdr, byte modId, uint subId, byte[] payload, uint nextLink, byte flags)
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
    /// AMIBIOSC0800 Core 8.00 ROM of <paramref name="romSize"/> bytes with the given modules in chain order
    /// (first entry = chain head), per-module flags, an AMIBIOSC0800 root header, and a 64 KB BootBlock with $BCS.
    /// <paramref name="hook"/> runs after the module chain / root are written (before BootBlock strings/checksum).
    /// </summary>
    private static byte[] BuildCore8Rom(
        (int Id, uint SubId, byte[] Payload, byte Flags)[] mods,
        int romSize = 0x80000,
        Action<byte[], int, int[]>? hook = null)
    {
        const int bbLen = 0x10000;
        int bbOff = romSize - bbLen;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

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
            WriteCore8Module(rom, offsets[i], (byte)mods[i].Id, mods[i].SubId, payloads[i], nextLink, mods[i].Flags);
        }

        int rootOff = bbOff - 0x10000;
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(rom.AsSpan(rootOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(rootOff + 0x12, 4), mods.Length > 0 ? (uint)(offsets[0] + 8) : 0xFFFFFFFFu);

        hook?.Invoke(rom, bbOff, offsets);

        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(rom.AsSpan(bbOff + 0x0500));
        Encoding.ASCII.GetBytes("$BCS").CopyTo(rom.AsSpan(bbOff + 0xFF4C));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;
        Assert.True(AmiLegacyEngine.FixBootBlockBcsChecksum(rom, bbOff, 0x10000, out _), "fixture $BCS fix-up failed");
        return rom;
    }

    private static AmiLegacyImage LoadAmi(byte[] rom) =>
        (AmiLegacyImage)new AmiLegacyEngine().Load(rom, "ami_fixture.rom", Whole(rom.Length), Codecs);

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
            ms.WriteByte(0);
            ms.Write(new byte[4]);
        }
        return ms.ToArray();
    }

    /// <summary>Phoenix 4.0 / FirstBIOS 512 KB fixture with B/T/S/E/A modules and 1 or 2 Class-C UPDATE banks.</summary>
    private static byte[] BuildPhoenix40Rom(uint cRev = 0xBA, int cBankCount = 1, Action<byte[], int[]>? hook = null)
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
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x24, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(templat0.AsSpan(0x26, 2), 1);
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
        byte[] update = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000006FBu, cRev, 0x08202008u, 0x80u);

        var mods = new List<(char Cls, byte Inst, byte[] Data)>
        {
            ('B', 0, bioscod0),
            ('T', 0, templat0),
            ('S', 0, strings0),
            ('E', 0, setup0),
            ('A', 0, acpi0),
        };
        for (int c = 0; c < cBankCount; c++)
            mods.Add(('C', (byte)c, (byte[])update.Clone()));

        int cursor = 0;
        uint prevPhys = 0xFFFFFFFFu;
        var modOffsets = new int[mods.Count];
        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            int off = BinaryCursor.AlignUp(cursor, 16);
            modOffsets[i] = off;
            byte compByte = PhoenixLegacyCatalog.CodecToCompressionByte(CodecId.None, 0x00);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x00, 4), prevPhys);
            rom[off + 0x04] = (byte)m.Cls;
            rom[off + 0x05] = m.Inst;
            rom[off + 0x06] = compByte;
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(off + 0x09, 2), 0x5000);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0B, 4), (uint)m.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x0F, 4), (uint)m.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(off + 0x13, 4), 0xFFFFFFFFu);
            m.Data.CopyTo(rom.AsSpan(off + 27));
            prevPhys = LegacyBinaryHelpers.RomOffsetToPhysical(off, romSize);
            cursor = off + 27 + m.Data.Length;
        }

        hook?.Invoke(rom, modOffsets);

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

    // GNAL / 0x1B fixtures (real AMIBIOS8 layouts)

    private static readonly string[] GnalStrings =
    {
        "",
        "Memory Configuration Protect",
        "Allows you to lock or unlock the memory configuration.",
        "Enabled",
        "Disabled",
        "DRAM Frequency",
        "Select the DRAM operating frequency.",
        "Quick Boot",
        "Skip the POST memory test.",
        "EuP Ready",
        "Enable EuP power saving.",
        "Auto",
    };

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
            if (string.IsNullOrEmpty(strings[i])) offsets[i] = 0;
            else
            {
                offsets[i] = (ushort)(cur - tableBase);
                cur += Encoding.ASCII.GetByteCount(strings[i]) + 1;
            }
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

    /// <summary>1B payload: 3 inline-enum records (0x81 Quick Boot, 0x83 EuP Ready, 0x81 DRAM mask) + 1 choice/numeric 0xC1.</summary>
    private static byte[] BuildRecord1B(out int eupCfgOffset, out int quickCfgOffset, out int dramCfgOffset)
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

        p = 0x60;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x3553);
        b[p + 5] = 0xC1;
        b[p + 6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 9, 2), 0x8B2B);

        p = 0x80;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x16F5);
        b[p + 5] = 0x83;
        b[p + 6] = 0x02;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 10);
        b[p + 9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 10, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 12, 2), 3);

        p = 0xA0;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 7);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x1638);
        b[p + 5] = 0x81;
        b[p + 6] = 0x02;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 8);
        b[p + 9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 10, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 12, 2), 3);

        eupCfgOffset = 0x80 + 5;
        quickCfgOffset = 0xA0 + 5;
        dramCfgOffset = 0x60 + 5;
        return b;
    }

    private static IFirmwareImage FakeImage(FirmwareFamily family, ISetupModel setup) => new FakeSetupImage(family, setup);

    private sealed class FakeSetupImage : IFirmwareImage
    {
        public FakeSetupImage(FirmwareFamily family, ISetupModel setup)
        {
            Family = family;
            Setup = setup;
        }

        public string SourceName => $"fake_{Family}.rom";
        public FirmwareFamily Family { get; }
        public byte[] RawBytes { get; } = new byte[0x10000];
        public ContainerInfo Container { get; } = new();
        public FirmwareNode RootNode { get; } = new() { Id = "ROOT", Kind = FirmwareNodeKind.Root, Name = "Fake" };
        public IReadOnlyList<FlashRegion> Regions { get; } = Array.Empty<FlashRegion>();
        public IReadOnlyList<string> Warnings { get; } = Array.Empty<string>();
        public ISetupModel? Setup { get; }
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => null;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => BuildResult.Fail("Fake image");
    }

    // =====================================================================================
    // F1 - AMI Core 8.00 relink must never relocate [FIXED] modules
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F1_FixedModuleGrowthIsRefused_AndDeleteNeedsOverride()
    {
        // Fixed 0x11 microcode bank (flags 0x90 = uncompressed + 0x10 fixed, tight slot) + 0x1B + 0x80.
        var uc = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000070Au, 0x08102008u, 0x01u);
        var rom = BuildCore8Rom(new[]
        {
            (0x11, 0u, uc, (byte)0x90),
            (0x1B, 0u, new byte[64], (byte)0x80),
            (0x80, 0u, Enumerable.Repeat(0x5A, 104).Select(x => (byte)x).ToArray(), (byte)0x80),
        });
        var img = LoadAmi(rom);
        var fixedMod = img.Modules.First(m => m.ModuleId == 0x11);
        Assert.True(fixedMod.IsFixedAddress, "0x11 flags 0x90 must be parsed as [FIXED].");

        // 1. Growing the fixed module past its slot must fail loudly, never relocate.
        var grow = new FirmwarePatchPlan();
        grow.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = fixedMod.NodeId,
            NewBytes = new byte[4096],
            Description = "Grow fixed microcode bank",
        });
        var growRes = img.Rebuild(grow);
        Assert.False(growRes.Success, "Growing a fixed-address module out of its slot must fail.");
        Assert.Contains("fixed-address", growRes.Error ?? "");
        Assert.Contains("refusing to relocate", growRes.Error ?? "");

        // 2. Microcode swap path with a larger donor entry fails the same way (report P5Q 0x11 repro).
        var donorUc = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000070Bu, 0x08102008u, 0x01u, totalSize: 4096);
        var donorRom = BuildCore8Rom(new[]
        {
            (0x11, 0u, donorUc, (byte)0x90),
            (0x80, 0u, new byte[128], (byte)0x80),
        });
        var donorImg = LoadAmi(donorRom);
        var mcEngine = new AmiLegacyMicrocodeEngine();
        var donorEntries = mcEngine.Scan(donorImg);
        Assert.Equal(1, donorEntries.Count);
        var mcPlan = mcEngine.PlanSwap(img, donorEntries);
        Assert.Equal(1, mcPlan.SwapCount);
        var swapRes = mcEngine.ApplyPlan(img, mcPlan);
        Assert.False(swapRes.Success, "Resized swap on a fixed microcode bank must be refused.");
        Assert.Contains("fixed-address", swapRes.Error ?? "");
        Assert.Contains("refusing to relocate", swapRes.Error ?? "");

        // 3. Deleting a fixed module without override is refused.
        var del = new FirmwarePatchPlan();
        del.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.DeleteNode,
            TargetNodeId = fixedMod.NodeId,
            Description = "Delete fixed module",
        });
        var delRes = img.Rebuild(del);
        Assert.False(delRes.Success, "Deleting a fixed module without override must fail.");
        Assert.Contains("fixed-address", delRes.Error ?? "");

        // 4. A relink triggered by an insert keeps the fixed module at its stock RomOffset.
        var edited = (byte[])uc.Clone();
        edited[0x30] ^= 0xFF;
        var relink = new FirmwarePatchPlan();
        relink.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = fixedMod.NodeId,
            NewBytes = edited,
            Description = "Same-size fixed payload edit",
        });
        relink.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.InsertNode,
            EnginePayload = (byte)0x22,
            NewBytes = Encoding.ASCII.GetBytes("QC-F1 NEW MODULE PAYLOAD"),
            Description = "Insert a new module to force selective relink",
        });
        var relinkRes = img.Rebuild(relink);
        Assert.True(relinkRes.Success, relinkRes.Error);
        Assert.True(relinkRes.Verification.Passed, "Relink verification must pass.");
        Assert.True(relinkRes.Verification.Checks.Any(c => c.Name == "FixedModulesImmovable" && c.Passed),
            "FixedModulesImmovable verification check must pass.");
        var reloaded = LoadAmi(relinkRes.OutputBytes);
        Assert.Equal(fixedMod.RomOffset, reloaded.Modules.First(m => m.ModuleId == 0x11).RomOffset);
    }

    // =====================================================================================
    // F2 - multi-bank microcode swap duplicate-key crash
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F2_MultiBankMicrocodeSwap_DoesNotThrowDuplicateKey()
    {
        // Direct helper check: two banks both have an entry at BlobOffset 0; a single plan holds one Swap per bank.
        var bankA = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000006FBu, 0x000000BAu, 0x08202008u, 0x80u);
        var bankB = (byte[])bankA.Clone();
        var donorBank = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000006FBu, 0x000000BBu, 0x08202008u, 0x80u);
        object tagA = new(), tagB = new();
        var scanA = LegacyIntelMicrocodeHelper.ScanBank(bankA, 0, "A", tagA);
        var scanB = LegacyIntelMicrocodeHelper.ScanBank(bankB, 0, "B", tagB);
        var donorEntries = LegacyIntelMicrocodeHelper.ScanBank(donorBank, 0, "D", null);
        var plan = LegacyIntelMicrocodeHelper.BuildSwapPlan(scanA.Concat(scanB).ToList(), donorEntries, false);
        Assert.Equal(2, plan.SwapCount);

        // Re-scan the bank (fresh MicrocodeEntry objects, same EngineTag) like ApplyPlan does, then apply.
        var rescanB = LegacyIntelMicrocodeHelper.ScanBank(bankB, 0, "B", tagB);
        var updatedB = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bankB, rescanB, plan);
        Assert.SequenceEqual<byte>(donorBank, updatedB);
        // Bank A is still independently swappable.
        var rescanA = LegacyIntelMicrocodeHelper.ScanBank(bankA, 0, "A", tagA);
        var updatedA = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bankA, rescanA, plan);
        Assert.SequenceEqual<byte>(donorBank, updatedA);

        // End-to-end Phoenix image with UPDATE0 + UPDATE1 (report phx2.wph repro).
        var target = LoadPhoenix(BuildPhoenix40Rom(cRev: 0xBA, cBankCount: 2));
        var donor = LoadPhoenix(BuildPhoenix40Rom(cRev: 0xBB, cBankCount: 1));
        var engine = new PhoenixLegacyMicrocodeEngine();
        var targetEntries = engine.Scan(target);
        Assert.Equal(2, targetEntries.Count);
        Assert.Equal(0, targetEntries[0].BlobOffset);
        Assert.Equal(0, targetEntries[1].BlobOffset);

        var exPlan = engine.PlanSwap(target, engine.Scan(donor));
        Assert.Equal(2, exPlan.SwapCount);
        var build = engine.ApplyPlan(target, exPlan);
        Assert.True(build.Success, build.Error);
        Assert.True(build.Verification.Passed, "Phoenix rebuild verification must pass.");

        var reloaded = LoadPhoenix(build.OutputBytes);
        var after = engine.Scan(reloaded);
        Assert.Equal(2, after.Count);
        Assert.True(after.All(e => e.Revision == 0x000000BBu), "Both UPDATE banks must carry the donor microcode revision.");
    }

    // =====================================================================================
    // F3 - 4 MB mirrored raw/BootBlock edits declare both halves
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F3_Mirrored4MbRawBootBlockEdit_DeclaresBothHalves()
    {
        const int rom2mSize = 0x200000;
        const int patchOffset = 0x1F1000; // inside the 64 KB BootBlock of the 2 MB working window
        var rom2m = BuildCore8Rom(new[]
        {
            (0x80, 0u, Enumerable.Repeat(0x3C, 104).Select(x => (byte)x).ToArray(), (byte)0x80),
        }, rom2mSize);
        Assert.Equal((byte)0xFF, rom2m[patchOffset]);

        byte[] rom4m = AmiLegacyEngine.BuildMirrored4MbRom(rom2m);
        var img = LoadAmi(rom4m);
        Assert.True(img.IsMirrored4Mb);
        Assert.Equal(0x400000, img.RawBytes.Length);

        var plan = new FirmwarePatchPlan { AllowProtectedRangeOverride = true };
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            Offset = patchOffset,
            PreviousBytes = new byte[] { 0xFF },
            NewBytes = new byte[] { 0x22 },
            Description = "BootBlock raw patch",
        });

        var build = img.Rebuild(plan);
        Assert.True(build.Success, build.Error);
        Assert.True(build.Verification.Passed, "AMI mirrored rebuild verification must pass.");
        Assert.Equal(0x400000, build.OutputBytes.Length);
        Assert.Equal((byte)0x22, build.OutputBytes[patchOffset]);
        Assert.Equal((byte)0x22, build.OutputBytes[0x200000 + patchOffset]);
        Assert.SequenceEqual<byte>(build.OutputBytes.AsSpan(0, 0x200000), build.OutputBytes.AsSpan(0x200000, 0x200000));

        // Mirror the CLI post-write verifier: every changed byte (raw op + recomputed $BCS dword, both halves) must
        // lie inside an intended range.
        var edits = BiosSafetyGate.EditsFromPlan(plan, img);
        var report = PostWriteVerifier.Verify(rom4m, build.OutputBytes, edits, mode: "Legacy");
        Assert.Equal(0, report.StrayChanges.Count,
            "Stray changes: " + string.Join(", ", report.StrayChanges.Select(s => $"0x{s.Offset:X8}+0x{s.Length:X}")));
        Assert.True(report.Success, report.Summary);
    }

    // =====================================================================================
    // F4 - Tier-1 rebuild clears only the module's own stock footprint
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F4_AmiTier1Edit_PreservesUnownedBlockInsideSlot()
    {
        const int unownedOff = 0x2000;
        const int unownedLen = 64;
        var payload80 = Enumerable.Repeat(0x42, 104).Select(x => (byte)x).ToArray();
        var rom = BuildCore8Rom(new[]
        {
            (0x80, 0u, payload80, (byte)0x80),
        }, hook: (bytes, _, _) =>
        {
            for (int i = 0; i < unownedLen; i++) bytes[unownedOff + i] = 0xAA;
        });
        var img = LoadAmi(rom);
        var mod80 = img.Modules.First(m => m.ModuleId == 0x80);
        Assert.True(mod80.AllocatedSlotLength > mod80.HeaderLength + mod80.AllocCompSize + unownedLen,
            "Fixture requires module 0x80's slot to span the unowned block.");

        var edited = (byte[])payload80.Clone();
        edited[0x30] ^= 0x5A;
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = mod80.NodeId,
            NewBytes = edited,
            Description = "One-byte edit to module 0x80",
        });

        var build = img.Rebuild(plan);
        Assert.True(build.Success, build.Error);
        Assert.True(build.Verification.Passed, "Region invariant must pass.");
        Assert.SequenceEqual<byte>(rom.AsSpan(unownedOff, unownedLen), build.OutputBytes.AsSpan(unownedOff, unownedLen));
        Assert.Equal(edited[0x30], build.OutputBytes[mod80.RomOffset + 20 + 0x30]);
    }

    [Fact]
    public void QcFix20261230Legacy_F4_PhoenixTier1Edit_PreservesUnownedBlockInsideSlot()
    {
        const int unownedOff = 0x6000;
        const int unownedLen = 64;
        var rom = BuildPhoenix40Rom(hook: (bytes, _) =>
        {
            for (int i = 0; i < unownedLen; i++) bytes[unownedOff + i] = 0xAA;
        });
        var img = LoadPhoenix(rom);
        var last = img.Modules.OrderBy(m => m.RomOffset).Last();
        Assert.True(last.AllocatedSlotLength > last.HeaderLength + last.CompressedSize + unownedLen,
            "Fixture requires the last Phoenix module's slot to span the unowned block.");

        var payload = img.ReadModulePayload(last, decompressed: true)!;
        var edited = (byte[])payload.Clone();
        edited[0x40] ^= 0x33;
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = last.NodeId,
            NewBytes = edited,
            Description = "Edit last Phoenix module in place",
        });

        var build = img.Rebuild(plan);
        Assert.True(build.Success, build.Error);
        Assert.True(build.Verification.Passed, "Phoenix region invariant must pass.");
        Assert.SequenceEqual<byte>(rom.AsSpan(unownedOff, unownedLen), build.OutputBytes.AsSpan(unownedOff, unownedLen));
        Assert.Equal(edited[0x40], build.OutputBytes[last.RomOffset + PhoenixModuleEntry.HeaderSize27 + 0x40]);
    }

    // =====================================================================================
    // F5 - AMIEBBLK NextLinkPos int overflow
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F5_AmiEbbLkNextLinkOverflow_LoadsWithoutException()
    {
        const int blockOff = 0x10000;
        var rom = BuildCore8Rom(new[]
        {
            (0x80, 0u, new byte[104], (byte)0x80),
        }, hook: (bytes, _, _) =>
        {
            var payload = new byte[0x80];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 3);
            Encoding.ASCII.GetBytes("AMIEBBLK").CopyTo(bytes.AsSpan(blockOff));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(blockOff + 0x08, 4), 0x18);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(blockOff + 0x0C, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(blockOff + 0x0E, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(blockOff + 0x14, 4), 0x20);
            WriteCore8Module(bytes, blockOff + 0x18, 0x55, 0u, payload, 0x7FFFFFFFu, 0x80);
        });

        AmiLegacyImage img = LoadAmi(rom); // old code threw ArgumentOutOfRangeException
        Assert.Equal(1, img.ExtendedBootBlockModules.Count);
        Assert.Equal(0x55, img.ExtendedBootBlockModules[0].ModuleId);
        Assert.Equal(blockOff + 0x18, img.ExtendedBootBlockModules[0].RomOffset);
    }

    // =====================================================================================
    // F6 - microcode header totalSize/dataSize int overflow
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F6_MicrocodeHeaderSizeOverflow_RejectedWithoutLosingEntries()
    {
        var good1 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000070Au, 0x08102008u, 0x01u);
        var good2 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x00020652u, 0x00000010u, 0x05092009u, 0x01u);
        var good3 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x000106A5u, 0x0000000Fu, 0x02202009u, 0x01u);

        var bad = (byte[])good2.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0x20, 4), 0x7FFFFC00u); // huge totalSize

        var bank = new byte[8192];
        Array.Fill<byte>(bank, 0xFF);
        good1.CopyTo(bank, 0);
        bad.CopyTo(bank, 2048);
        good3.CopyTo(bank, 4096);

        var entries = LegacyIntelMicrocodeHelper.ScanBank(bank, 0, "test", null); // old code threw in Slice
        Assert.Equal(2, entries.Count);
        Assert.Equal(0x0001067Au, entries[0].PrimaryCpuId);
        Assert.Equal(0x000106A5u, entries[1].PrimaryCpuId);

        // dataSize overflow is rejected the same way (previously made extStart negative).
        var badData = (byte[])good1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badData.AsSpan(0x1C, 4), 0x7FFFFFF0u);
        BinaryPrimitives.WriteUInt32LittleEndian(badData.AsSpan(0x20, 4), 2048u);
        Assert.False(LegacyIntelMicrocodeHelper.TryParseEntryAt(badData, 0, 0, "test", null, out _));

        // End-to-end: AMI Module 0x11 holding the corrupt bank must not abort the microcode scan.
        var rom = BuildCore8Rom(new[]
        {
            (0x11, 0u, bank, (byte)0x80),
            (0x80, 0u, new byte[64], (byte)0x80),
        });
        var img = LoadAmi(rom);
        var scanned = new AmiLegacyMicrocodeEngine().Scan(img);
        Assert.Equal(2, scanned.Count);
    }

    // =====================================================================================
    // F7 - setup set-access on real AMI choice/numeric record
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F7_SetAccessOnRealChoiceNumericRecord_IsRefused()
    {
        byte[] gnal = BuildGnal(GnalStrings);
        byte[] mod1B = BuildRecord1B(out int eupCfgOffset, out _, out int dramCfgOffset);
        var model = new AmiLegacySetupModel(FirmwareFamily.LegacyAmiBios8, mod1B, gnal, "synthetic 1B/21");

        var dram = model.AllQuestions.First(q => q.Name == "DRAM Frequency");
        Assert.Equal(SetupQuestionKind.Numeric, dram.Kind);
        Assert.Equal((byte)0xC1, model.GetUpdated1B()[dramCfgOffset]);

        Assert.False(model.SetAccessLevel(dram, SetupAccessLevel.Oem, out string msg));
        Assert.Contains("carries no access tier", msg);
        Assert.False(model.SetAccessLevel(dram, SetupAccessLevel.Hidden, out _));
        Assert.Equal((byte)0xC1, model.GetUpdated1B()[dramCfgOffset]);
        Assert.False(model.Has1BEdits, "A refused edit must not dirty the 0x1B buffer.");

        // Real inline-enum records remain editable at their documented tier bits.
        var eup = model.AllQuestions.First(q => q.Name == "EuP Ready");
        Assert.True(model.SetAccessLevel(eup, SetupAccessLevel.User, out string okMsg), okMsg);
        Assert.Equal((byte)0x81, model.GetUpdated1B()[eupCfgOffset]);
    }

    // =====================================================================================
    // F8 - legacy.ami8-setup-record-edit --param Cfg shape validation
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F8_RecordEditRecipe_RejectsCfgThatBreaksRecordShape()
    {
        byte[] gnal = BuildGnal(GnalStrings);
        byte[] mod1B = BuildRecord1B(out _, out _, out _);
        var model = new AmiLegacySetupModel(FirmwareFamily.LegacyAmiBios8, mod1B, gnal, "synthetic 1B/21");
        var image = FakeImage(FirmwareFamily.LegacyAmiBios8, model);
        var recipe = new Ami8SetupRecordEditRecipe();

        // 0x8F on an inline-enum record made the parser drop the item on reload.
        var p1 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "Quick Boot", ["Cfg"] = "0x8F" });
        Assert.False(p1.IsApplicable);
        Assert.Contains("inline-enum", p1.Summary);
        Assert.Contains("0x81/0x82/0x83", p1.Summary);
        Assert.False(recipe.BuildPlan(image, new Dictionary<string, string> { ["Item"] = "Quick Boot", ["Cfg"] = "0x8F" }).Success);

        // 0x81 on a choice/numeric record failed (cfg & 0xF0) == 0xC0 on reload.
        var p2 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "DRAM Frequency", ["Cfg"] = "0x81" });
        Assert.False(p2.IsApplicable);
        Assert.Contains("choice/numeric", p2.Summary);
        Assert.Contains("0xC0..0xC5", p2.Summary);

        // Valid shapes for both kinds still work.
        var p3 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "Quick Boot", ["Cfg"] = "0x83" });
        Assert.True(p3.IsApplicable, p3.Summary);
        var p4 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "DRAM Frequency", ["Cfg"] = "0xC3" });
        Assert.True(p4.IsApplicable, p4.Summary);

        // Model-level SetRecordCfg carries the same shape guard.
        var quickRec = model.SetupRecords.First(r => r.Prompt == "Quick Boot");
        Assert.False(model.SetRecordCfg(quickRec.QuestionId, 0x8F, out string m));
        Assert.Contains("inline-enum", m);
        Assert.False(model.SetRecordCfg(quickRec.QuestionId, 0x03, out string mBit7));
        Assert.Contains("bit 7", mBit7);
    }

    // =====================================================================================
    // F9 / F11 - Award real _ITEM.BIN gate, hidden rows, CanEditDefaults
    // =====================================================================================

    private static void WriteRealItemRow(
        byte[] buf, int off, ushort status, ushort nameUid, ushort chipsetReg, ushort chipsetMask,
        byte cmosLoc, ushort cmosMask, ushort firstStr, ushort minVal, ushort maxVal,
        ushort powerOnDef, ushort setupDef, ushort helpUid)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x00, 2), status);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x02, 2), nameUid);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x04, 2), chipsetReg);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x06, 2), chipsetMask);
        buf[off + 0x08] = cmosLoc;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x09, 2), cmosMask);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x0B, 2), firstStr);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x0D, 2), minVal);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x0F, 2), maxVal);
        buf[off + 0x11] = 0x42;
        buf[off + 0x12] = 0xA1;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x13, 2), powerOnDef);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x15, 2), setupDef);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 0x17, 2), helpUid);
    }

    /// <summary>
    /// 99FXAUD3-like _ITEM.BIN: rows 0-13 follow the real table shape (rows 0-7 hidden, row 8 normal, row 9 status
    /// 0x0010, row 10 status 0x0014 show-only, row 11 normal, rows 12-13 hidden MaxVal 0x0FFF, CMOS 0x9C/0x9E);
    /// row 14 breaks the structural invariants (ChipsetReg 0x0100) and stops the walk.
    /// </summary>
    private static byte[] BuildItem99LikeBin()
    {
        const int rows = 16;
        var buf = new byte[16 + rows * 25 + 16];
        Encoding.ASCII.GetBytes("_ITEM.BIN").CopyTo(buf, 0);
        for (int i = 0; i < 8; i++)
            WriteRealItemRow(buf, 16 + i * 25, 0x0008, (ushort)(0x0E00 + i), 0xF842, 0x0040, 0xFD, 0x0001, 0, 0, 0, 0, 0, 0x031C);
        WriteRealItemRow(buf, 16 + 8 * 25, 0x0000, 0x0E08, 0xF842, 0x0080, 0xFD, 0x0001, 0x0121, 0, 1, 0, 0, 0x031D);
        WriteRealItemRow(buf, 16 + 9 * 25, 0x0010, 0x0E09, 0xF870, 0x1000, 0x9C, 0x1000, 0x0E0A, 0, 1, 4096, 4096, 0x0324);
        WriteRealItemRow(buf, 16 + 10 * 25, 0x0014, 0x0310, 0xF866, 0x0001, 0xFD, 0x0001, 0, 0, 0, 0, 0, 0);
        WriteRealItemRow(buf, 16 + 11 * 25, 0x0000, 0x0311, 0xF84E, 0x1000, 0x9E, 0x1000, 0x0E0B, 0, 1, 4096, 4096, 0x0324);
        WriteRealItemRow(buf, 16 + 12 * 25, 0x0008, 0x0000, 0xF84E, 0x0FFF, 0x9C, 0x0FFF, 0, 0, 4095, 4095, 4095, 0);
        WriteRealItemRow(buf, 16 + 13 * 25, 0x0008, 0x0000, 0xF84E, 0x0FFF, 0x9E, 0x0FFF, 0, 0, 4095, 4095, 4095, 0);
        WriteRealItemRow(buf, 16 + 14 * 25, 0x0000, 0x0000, 0x0100, 0xF800, 0x01, 0xFD00, 1, 0, 0, 6, 0, 0);
        WriteRealItemRow(buf, 16 + 15 * 25, 0x0113, 0x0001, 0x0101, 0xF800, 0x02, 0xFD00, 1, 0, 0, 8, 0, 0);
        return buf;
    }

    [Fact]
    public void QcFix20261230Legacy_F9_AwardRealItemGate_DecodesHiddenMaxVal0xFFFRows()
    {
        byte[] itemBin = BuildItem99LikeBin();
        var origTmp = new byte[0x2000];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG").CopyTo(origTmp, 0x100);

        var model = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "real _ITEM.BIN", null, itemBin);
        Assert.Equal(14, model.RealItemRecordCount);
        Assert.Equal(14, model.AllQuestions.Count);

        // Row 9 (status 0x0010) is accepted and is NOT hidden/show-only; row 10 (0x0014) is show-only.
        Assert.Equal(SetupAccessLevel.User, model.AllQuestions[9].AccessLevel);
        Assert.Equal(SetupVisibility.Normal, model.AllQuestions[9].Visibility);
        Assert.Equal(SetupAccessLevel.Oem, model.AllQuestions[10].AccessLevel);
        Assert.Equal((long)4095, model.AllQuestions[12].MaxValue);
        Assert.Equal((long)4095, model.AllQuestions[13].MaxValue);
        Assert.Equal(SetupAccessLevel.Hidden, model.AllQuestions[12].AccessLevel);
        Assert.Equal(SetupAccessLevel.Hidden, model.AllQuestions[13].AccessLevel);

        // Hidden rows 0-7 + 12-13 (10 hidden) and show-only row 10 = 11 suppressions.
        Assert.Equal(11, model.Suppressions.Count);
        Assert.Equal(10, model.AllQuestions.Count(q => q.AccessLevel == SetupAccessLevel.Hidden));

        // Unlock hidden rows 12/13 (and the rest) -> ItemStatus hidden/show-only bits cleared, bit 0x0010 preserved.
        foreach (var q in model.AllQuestions.Where(q => q.AccessLevel != SetupAccessLevel.User).ToList())
            Assert.True(model.SetAccessLevel(q, SetupAccessLevel.User, out string m), m);

        byte[] updated = model.GetUpdatedItemBin()!;
        Assert.Equal(0x0000, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 12 * 25, 2)));
        Assert.Equal(0x0000, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 13 * 25, 2)));
        Assert.Equal(0x0010, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 10 * 25, 2)));
        Assert.Equal(0x0010, BinaryPrimitives.ReadUInt16LittleEndian(updated.AsSpan(16 + 9 * 25, 2)));

        // Reload keeps all 14 rows decoded.
        var reloaded = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "reloaded", null, updated);
        Assert.Equal(14, reloaded.RealItemRecordCount);
    }

    [Fact]
    public void QcFix20261230Legacy_F11_AwardRealItemModel_CanEditDefaultsIsFalse()
    {
        var origTmp = new byte[0x2000];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG").CopyTo(origTmp, 0x100);
        var realModel = new AwardSetupModel(FirmwareFamily.LegacyPhoenixAward, origTmp, "real _ITEM.BIN", null, BuildItem99LikeBin());
        Assert.False(realModel.CanEditDefaults, "Real _ITEM.BIN MenuItem rows only support visibility edits.");
        Assert.True(realModel.CanToggleVisibility);
        Assert.False(realModel.SetOptimalDefault(realModel.AllQuestions[0], 1, out _));
        Assert.False(realModel.SetFailsafeDefault(realModel.AllQuestions[0], 1, out _));

        // Synthetic embedded _ITM table still advertises editable defaults.
        var itmTmp = new byte[0x400];
        Encoding.ASCII.GetBytes("Phoenix - AwardBIOS v6.00PG").CopyTo(itmTmp, 0x20);
        Encoding.ASCII.GetBytes("_ITM").CopyTo(itmTmp, 0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(itmTmp.AsSpan(0x104, 2), 30);
        BinaryPrimitives.WriteUInt16LittleEndian(itmTmp.AsSpan(0x106, 2), 1);
        int r = 0x108;
        BinaryPrimitives.WriteUInt16LittleEndian(itmTmp.AsSpan(r + 0x02, 2), 1);
        itmTmp[r + 0x06] = 1;
        itmTmp[r + 0x09] = 2;
        itmTmp[r + 0x0A] = 0x41;
        itmTmp[r + 0x0B] = 0x01;
        itmTmp[r + 0x0F] = 0;
        itmTmp[r + 0x10] = 1;
        var synthModel = new AwardSetupModel(FirmwareFamily.LegacyAward, itmTmp, "synthetic _ITM");
        Assert.True(synthModel.CanEditDefaults, "Synthetic embedded _ITM must keep editable defaults.");
    }

    // =====================================================================================
    // F10 - resized microcode bank rebuild preserves inter-entry bytes
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_F10_ResizedMicrocodeRebuild_PreservesGapsAndTail()
    {
        var e1 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000070Au, 0x08102008u, 0x01u);
        var e2 = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x00020652u, 0x00000010u, 0x05092009u, 0x01u);
        var e1Big = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x0001067Au, 0x00000070Bu, 0x08102008u, 0x01u, totalSize: 4096);

        // Layout: [entry1 2048][gap 1024 zero][entry2 2048][tail 512 pattern]
        const int gapOff = 2048;
        const int gapLen = 1024;
        const int e2Off = 3072;
        const int tailOff = 5120;
        const int tailLen = 512;
        var bank = new byte[tailOff + tailLen];
        Array.Fill<byte>(bank, 0xFF);
        e1.CopyTo(bank, 0);
        for (int i = gapOff; i < gapOff + gapLen; i++) bank[i] = 0;
        e2.CopyTo(bank, e2Off);
        for (int i = tailOff; i < tailOff + tailLen; i++) bank[i] = (byte)(0xA0 + (i & 0x0F));

        var targets = LegacyIntelMicrocodeHelper.ScanBank(bank, 0, "bank", null);
        Assert.Equal(2, targets.Count);
        var donors = LegacyIntelMicrocodeHelper.ScanBank(e1Big, 0, "donor", null);
        var plan = LegacyIntelMicrocodeHelper.BuildSwapPlan(targets, donors, false);
        Assert.Equal(1, plan.SwapCount);

        byte[] updated = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bank, targets, plan);
        int growth = 4096 - 2048;
        Assert.Equal(bank.Length + growth, updated.Length);
        Assert.SequenceEqual<byte>(e1Big, updated.AsSpan(0, 4096));
        Assert.SequenceEqual<byte>(bank.AsSpan(gapOff, gapLen), updated.AsSpan(4096, gapLen));
        Assert.SequenceEqual<byte>(bank.AsSpan(e2Off, 2048), updated.AsSpan(4096 + gapLen, 2048));
        Assert.SequenceEqual<byte>(bank.AsSpan(tailOff, tailLen), updated.AsSpan(4096 + gapLen + 2048, tailLen));

        // Swapping the second entry (resized) keeps the prefix entry and the gap before it intact.
        var e2Big = LegacyIntelMicrocodeHelper.BuildSyntheticIntelMicrocode(0x00020652u, 0x00000011u, 0x05092009u, 0x01u, totalSize: 4096);
        var donors2 = LegacyIntelMicrocodeHelper.ScanBank(e2Big, 0, "donor2", null);
        var plan2 = LegacyIntelMicrocodeHelper.BuildSwapPlan(targets, donors2, false);
        Assert.Equal(1, plan2.SwapCount);
        byte[] updated2 = LegacyIntelMicrocodeHelper.ApplySwapsToBank(bank, targets, plan2);
        Assert.Equal(bank.Length + growth, updated2.Length);
        Assert.SequenceEqual<byte>(e1, updated2.AsSpan(0, 2048));
        Assert.SequenceEqual<byte>(bank.AsSpan(gapOff, gapLen), updated2.AsSpan(2048, gapLen));
        Assert.SequenceEqual<byte>(e2Big, updated2.AsSpan(3072, 4096));
        Assert.SequenceEqual<byte>(bank.AsSpan(tailOff, tailLen), updated2.AsSpan(3072 + 4096, tailLen));

        // End-to-end on a non-fixed Module 0x11 bank: the resized swap succeeds and the rebuilt module keeps the gaps.
        var targetRom = BuildCore8Rom(new[]
        {
            (0x11, 0u, bank, (byte)0x80),
            (0x80, 0u, new byte[104], (byte)0x80),
        });
        var donorRom = BuildCore8Rom(new[]
        {
            (0x11, 0u, e1Big, (byte)0x80),
            (0x80, 0u, new byte[104], (byte)0x80),
        });
        var targetImg = LoadAmi(targetRom);
        var donorImg = LoadAmi(donorRom);
        var mcEngine = new AmiLegacyMicrocodeEngine();
        var mcPlan = mcEngine.PlanSwap(targetImg, mcEngine.Scan(donorImg));
        Assert.Equal(1, mcPlan.SwapCount);
        var mcRes = mcEngine.ApplyPlan(targetImg, mcPlan);
        Assert.True(mcRes.Success, mcRes.Error);
        var reloaded = LoadAmi(mcRes.OutputBytes);
        var mod11 = reloaded.Modules.First(m => m.ModuleId == 0x11);
        var newBank = reloaded.ReadModulePayload(mod11, decompressed: true)!;
        Assert.Equal(bank.Length + growth, newBank.Length);
        Assert.SequenceEqual<byte>(e1Big, newBank.AsSpan(0, 4096));
        Assert.SequenceEqual<byte>(bank.AsSpan(gapOff, gapLen), newBank.AsSpan(4096, gapLen));
        Assert.SequenceEqual<byte>(bank.AsSpan(e2Off, 2048), newBank.AsSpan(4096 + gapLen, 2048));
        Assert.SequenceEqual<byte>(bank.AsSpan(tailOff, tailLen), newBank.AsSpan(4096 + gapLen + 2048, tailLen));
    }

    // =====================================================================================
    // Real report fixtures (guarded: no-op when the QC scratch corpus is absent)
    // =====================================================================================

    [Fact]
    public void QcFix20261230Legacy_RealFixtures_P5QAndAwardItem99()
    {
        string p5qPath = RealFixtures.P(Path.Combine("qc-2026-12-30-legacy", "P5Q-ASUS-DELUXE-2301.ROM"));
        string awdPath = RealFixtures.P(Path.Combine("qc-2026-12-30-legacy", "99FXAUD3.10e"));
        if (!File.Exists(p5qPath) || !File.Exists(awdPath)) return;

        // P5Q: growing fixed module 0x11 (ucode huge donor) is refused instead of relocated.
        byte[] p5qBytes = File.ReadAllBytes(p5qPath);
        var p5q = LoadAmi(p5qBytes);
        var fixedBank = p5q.Modules.First(m => m.ModuleId == 0x11);
        Assert.True(fixedBank.IsFixedAddress);
        Assert.Equal(0x3DE1C, fixedBank.RomOffset);
        var growPlan = new FirmwarePatchPlan();
        growPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = fixedBank.NodeId,
            NewBytes = new byte[170000],
            Description = "Grow fixed 0x11 past its slot",
        });
        var growRes = p5q.Rebuild(growPlan);
        Assert.False(growRes.Success);
        Assert.Contains("fixed-address", growRes.Error ?? "");
        Assert.Contains("refusing to relocate", growRes.Error ?? "");

        // P5Q: one-byte edit to module 0x80 keeps the unowned block at 0x1C0000 stock.
        var mod80 = p5q.Modules.First(m => m.ModuleId == 0x80);
        var payload80 = p5q.ReadModulePayload(mod80, decompressed: true)!;
        var edited80 = (byte[])payload80.Clone();
        edited80[0x30] ^= 0xFF;
        var modPlan = new FirmwarePatchPlan();
        modPlan.Operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceNode,
            TargetNodeId = mod80.NodeId,
            NewBytes = edited80,
            Description = "P5Q module 0x80 one-byte edit",
        });
        var modRes = p5q.Rebuild(modPlan);
        Assert.True(modRes.Success, modRes.Error);
        Assert.SequenceEqual<byte>(p5qBytes.AsSpan(0x1C0000, 0x100), modRes.OutputBytes.AsSpan(0x1C0000, 0x100));

        // 99FXAUD3.10e: 14 _ITEM.BIN rows decoded (10 hidden) and hidden rows 12/13 unlocked.
        byte[] awdBytes = File.ReadAllBytes(awdPath);
        var awd = (AwardImage)new AwardEngine().Load(awdBytes, "99FXAUD3.10e", Whole(awdBytes.Length), Codecs);
        var setup = awd.Setup as AwardSetupModel;
        Assert.NotNull(setup);
        Assert.Equal(14, setup!.RealItemRecordCount);
        Assert.Equal(11, setup.Suppressions.Count);
        Assert.Equal(10, setup.AllQuestions.Count(q => q.AccessLevel == SetupAccessLevel.Hidden));
        Assert.False(setup.CanEditDefaults);
    }
}
