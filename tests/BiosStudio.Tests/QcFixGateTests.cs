using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Regression guards for the 2026-12-27 QC2-008 / QC2-009 / QC2-010 / QC2-011 / QC2-018 gate fixes (+ D-PACK-2):
///  - AM4 wave rejects AMD HEDT boards identified only by their filename/container hint (ASRock Rack WRX80D8-2T 11.16);
///  - AM4 wave and uefi.epyc-memory-speed reject legacy FM2+/AM3+ boards that expose only a bare $PSP directory
///    (ASUS A88X-PRO 2603) and the generic tRFC/Command Rate names no longer satisfy the AM4 marker on their own;
///  - patch-pack compatibility: W790 packs veto X299/C421, C621 packs veto W790/MS33/Whitley/Eagle/Birch,
///    asus-intel-training-ifr-defaults rejects AMD ASUS boards (incl. X470-F without an EFS region),
///    am4-strix-ocmr-dram-2155 only lists the verified Strix AM4 refresh boards, unknown arch is Possible;
///  - asus-x299-vccsa-2000 carries no single ExpectedHits (1 on eight boards, 2 on R6E 4401 / Apex 4401);
///  - asus-z890-ocmr-other-ceilings text matches its 4 shipped rules (22 hits);
///  - RecipePlatformGates.DistinctControls includes BitWidth in the dedupe key.
/// </summary>
public sealed class QcFixGateTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private const string Setup = "Setup";

    private sealed record Tq(string VarStore, string Name, string[] Options, bool Hidden = false, ushort? Offset = null);

    private static Tq Q(string varStore, string name, string[] options, bool hidden = false, ushort? offset = null) =>
        new(varStore, name, options, hidden, offset);

    private static UefiFirmwareImage Fresh(byte[] rom, string name, params FlashRegion[] regions)
    {
        var img = (UefiFirmwareImage)Engine.Load(rom, name,
            new ContainerInfo { PayloadLength = rom.Length }, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    /// <summary>Loads with explicit regions (A88X-style bare $PSP directory / AM5 AodDxe detection shapes).</summary>
    private static UefiFirmwareImage FreshWithRegions(byte[] rom, string name, IReadOnlyList<FlashRegion> regions)
    {
        var ci = new ContainerInfo { PayloadLength = rom.Length };
        foreach (var r in regions) ci.Regions.Add(r);
        var img = (UefiFirmwareImage)Engine.Load(rom, name, ci, Codecs);
        Assert.NotNull(img.Setup);
        return img;
    }

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(UefiFirmwareImage img, string id) => Recipe(id).Preview(img);

    // ---------------------------------------------------------------- synthetic ROM builder (one AMI Setup formset)

    private static byte[] BuildRom(params Tq[] questions)
    {
        var vsOrder = new List<string>();
        foreach (var q in questions)
            if (!vsOrder.Any(v => v.Equals(q.VarStore, StringComparison.OrdinalIgnoreCase))) vsOrder.Add(q.VarStore);
        ushort VsId(string n) => (ushort)(vsOrder.FindIndex(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)) + 1);

        var strs = new List<string> { "Gate Setup", "Advanced" };
        var meta = new List<(int NameIdx, int[] OptIdx)>();
        foreach (var q in questions)
        {
            int ni = strs.Count; strs.Add(q.Name);
            strs.Add("help");
            var ois = new List<int>();
            foreach (var o in q.Options) { ois.Add(strs.Count); strs.Add(o); }
            meta.Add((ni, ois.ToArray()));
        }

        using var sm = new MemoryStream();
        sm.Write(new byte[52]);
        foreach (var s in strs)
        {
            sm.WriteByte(0x14);
            byte[] u = Encoding.Unicode.GetBytes(s + "\0");
            sm.Write(u, 0, u.Length);
        }
        sm.WriteByte(0x00); sm.WriteByte(0x00);
        byte[] strPkg = sm.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(0, 4), (0x04u << 24) | (uint)strPkg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(4, 4), 0x34);
        BinaryPrimitives.WriteUInt32LittleEndian(strPkg.AsSpan(8, 4), 0x34);
        Encoding.ASCII.GetBytes("en-US").CopyTo(strPkg, 46);

        using var ops = new MemoryStream();
        void Emit(byte code, bool scope, byte[]? data = null)
        {
            ops.WriteByte(code);
            ops.WriteByte((byte)((2 + (data?.Length ?? 0)) | (scope ? 0x80 : 0)));
            if (data != null) ops.Write(data, 0, data.Length);
        }
        static byte[] OneOf(ushort ps, ushort hs, ushort qid, ushort vsid, ushort off)
        {
            byte[] d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), ps);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hs);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), off);
            d[12] = 0; d[13] = 5; d[14] = 0;
            return d;
        }

        var fsData = new byte[20];
        UefiGuids.AmiSetupFormSetGuid.TryWriteBytes(fsData.AsSpan(0, 16));
        Emit(0x0E, true, fsData);

        for (int i = 0; i < vsOrder.Count; i++)
        {
            string vn = vsOrder[i];
            byte[] vnBytes = Encoding.ASCII.GetBytes(vn + "\0");
            byte[] vs = new byte[20 + vnBytes.Length];
            new Guid("B08F97FF-E6E8-4193-A997-5E9E9B0ADB32").TryWriteBytes(vs.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(16, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(vs.AsSpan(18, 2), 0x400);
            Buffer.BlockCopy(vnBytes, 0, vs, 20, vnBytes.Length);
            Emit(0x24, false, vs);
        }
        Emit(0x01, true, new byte[] { 0x10, 0x27, 0x02, 0x00 });

        for (int i = 0; i < meta.Count; i++)
        {
            var m = meta[i];
            var q = questions[i];
            ushort off = q.Offset ?? (ushort)(0x10 + i);
            if (q.Hidden) { ops.WriteByte(0x0A); ops.WriteByte(0x82); ops.WriteByte(0x46); ops.WriteByte(0x02); }
            Emit(0x05, true, OneOf((ushort)(m.NameIdx + 1), (ushort)(m.NameIdx + 2), (ushort)(0x10 + i), VsId(q.VarStore), off));
            for (int j = 0; j < m.OptIdx.Length; j++)
                Emit(0x09, false, new byte[] { (byte)(m.OptIdx[j] + 1), (byte)((m.OptIdx[j] + 1) >> 8), j == 0 ? (byte)0x30 : (byte)0x00, 0, (byte)j });
            Emit(0x29, false);
            if (q.Hidden) Emit(0x29, false);
        }
        Emit(0x29, false); Emit(0x29, false);

        byte[] fbody = ops.ToArray();
        byte[] frmPkg = new byte[4 + fbody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frmPkg.AsSpan(0, 4), (0x02u << 24) | (uint)frmPkg.Length);
        Buffer.BlockCopy(fbody, 0, frmPkg, 4, fbody.Length);
        byte[] payload = new byte[strPkg.Length + frmPkg.Length];
        Buffer.BlockCopy(strPkg, 0, payload, 0, strPkg.Length);
        Buffer.BlockCopy(frmPkg, 0, payload, strPkg.Length, frmPkg.Length);
        byte[] setupFfs = FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, payload, 0x10, "Setup");

        int fvLen = 0x6000;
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
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        Buffer.BlockCopy(setupFfs, 0, fv, 0x48, setupFfs.Length);
        return fv;
    }

    /// <summary>Minimal AMD EFS/$PSP Gen1 container (same shape as ServerRecipeTests.WrapAmdEfs).</summary>
    private static byte[] WrapAmdEfs(byte[] fvBytes)
    {
        byte[] rom = new byte[0x24000 + fvBytes.Length];
        Array.Fill(rom, (byte)0xFF);
        BinaryCursor.WriteU32LE(rom, 0x20000, AmdEfsParser.EfsMagic);
        BinaryCursor.WriteU32LE(rom, 0x20020, 0x21000);
        Encoding.ASCII.GetBytes("$PSP").CopyTo(rom, 0x21000);
        BinaryCursor.WriteU32LE(rom, 0x21008, 1);
        rom[0x21010] = 0x00;
        BinaryCursor.WriteU32LE(rom, 0x21014, 0x100);
        BinaryCursor.WriteU64LE(rom, 0x21018, 0x22000UL | (1UL << 62));
        AmdEfsParser.RecalculateDirectoryChecksum(rom.AsSpan(0x21000, 32));
        Buffer.BlockCopy(fvBytes, 0, rom, 0x24000, fvBytes.Length);
        return rom;
    }

    /// <summary>Strips the EFS magic so only the fallback direct $PSP directory scan succeeds (EfsOffset == -1, A88X shape).</summary>
    private static byte[] StripEfsMagic(byte[] rom)
    {
        var copy = (byte[])rom.Clone();
        BinaryCursor.WriteU32LE(copy, 0x20000, 0);
        return copy;
    }

    // ---------------------------------------------------------------- QC2-018: DistinctControls BitWidth

    private static SetupQuestion NumericAt(int bitWidth, string name = "Timing") => new()
    {
        Id = $"Q_{bitWidth}",
        QuestionId = 0x20,
        Kind = SetupQuestionKind.Numeric,
        Name = name,
        VarRef = new SetupVarRef
        {
            VarStoreId = 1,
            VarStoreName = "Setup",
            ByteOffset = 0x40,
            BitWidth = bitWidth,
        },
    };

    [Fact]
    public void DistinctControls_KeyIncludesBitWidth_KeepsSameOffsetDifferentWidth()
    {
        var distinct = RecipePlatformGates.DistinctControls(new[]
        {
            NumericAt(8),
            NumericAt(16),
            NumericAt(8), // exact duplicate of the first
        });
        Assert.Equal(2, distinct.Count, "BitWidth must be part of the DistinctControls key (QC2-018)");
        Assert.Equal(8, distinct[0].VarRef!.BitWidth);
        Assert.Equal(16, distinct[1].VarRef!.BitWidth);
    }

    // ---------------------------------------------------------------- QC2-008: AM4 wave vs WRX80 HEDT

    private static Tq[] Am4LikeQuestions() =>
    [
        Q("VARSTORE_OCMR_SETTINGS_NAME", "FCLK Frequency", ["Auto", "1800MHz"], hidden: true),
        Q(Setup, "PBO Limits", ["Auto", "Motherboard", "Manual"], hidden: true),
        Q(Setup, "Precision Boost Overdrive", ["Auto", "Enabled"], hidden: true),
        Q(Setup, "Command Rate", ["Auto", "1T", "2T"], hidden: true),
    ];

    [Fact]
    public void Am4Wave_RejectsWrx80BoardHint_EvenWithoutHedtQuestionNames()
    {
        byte[] rom = BuildRom(Am4LikeQuestions());

        foreach (string name in new[] { "WRX80D8-2T_11.16.ROM", "Pro-WS-WRX80E-SAGE-SE-WIFI-ASUS-1901.CAP" })
        {
            var img = Fresh(rom, name);
            var prev = PreviewOf(img, "uefi.amd-pbo-limits");
            Assert.False(prev.IsApplicable, $"{name}: AM4 wave must reject AMD HEDT: {prev.Summary}");
            Assert.Contains("AMD AM4 only", prev.Summary);
            Assert.False(Recipe("uefi.amd-dram-timing-clamps").Preview(img).IsApplicable);
        }

        // Positive control: the same AM4 vocabulary with an ordinary AM4 filename stays applicable.
        var am4 = PreviewOf(Fresh(rom, "ROG-STRIX-B550-E-GAMING-ASUS-3645.CAP"), "uefi.amd-pbo-limits");
        Assert.True(am4.IsApplicable, am4.Summary);
    }

    // ---------------------------------------------------------------- QC2-009: A88X (FM2+) / generic timing names

    [Fact]
    public void Am4Wave_RejectsLegacyA88xPspOnlyImage_AndGenericTimingNamesAlone()
    {
        // A88X-like image: only generic DDR3/DDR4 timing names + a bare $PSP directory, no AM4-era marker.
        byte[] rom = BuildRom(
            Q(Setup, "Memory Clock", ["Auto", "800MHz", "1333MHz", "1866MHz"], hidden: true),
            Q(Setup, "Command Rate", ["Auto", "1T", "2T"], hidden: true),
            Q(Setup, "tRFC", ["Auto", "560"], hidden: true));
        var img = FreshWithRegions(rom, "ASUS_A88X-PRO_2603.CAP",
            new[] { new FlashRegion { Kind = FlashRegionKind.AmdPspDirectory, Offset = 0x1000, Length = 0x100 } });

        var dram = PreviewOf(img, "uefi.amd-dram-timing-clamps");
        Assert.False(dram.IsApplicable, $"A88X must not be AM4: {dram.Summary}");
        Assert.Contains("AMD AM4 only", dram.Summary);

        var fclk = PreviewOf(img, "uefi.amd-am4-fclk");
        Assert.False(fclk.IsApplicable, fclk.Summary);
    }

    [Fact]
    public void EpycMemorySpeed_RejectsLegacyPspOnlyA88x_AndAcceptsServerEfs()
    {
        // A88X-shape: bare $PSP directory with the EFS magic removed -> EfsOffset == -1, no BIOS directory.
        byte[] fv = BuildRom(Q(Setup, "Memory Clock", ["Auto", "1333MHz", "1866MHz"], hidden: true));
        byte[] legacy = StripEfsMagic(WrapAmdEfs(fv));
        var legacyImg = FreshWithRegions(legacy, "ASUS_A88X-PRO_2603.CAP",
            new[] { new FlashRegion { Kind = FlashRegionKind.AmdPspDirectory, Offset = 0x21000, Length = 0x20 } });
        var legacyPrev = PreviewOf(legacyImg, "uefi.epyc-memory-speed");
        Assert.False(legacyPrev.IsApplicable, $"A88X must not be EPYC: {legacyPrev.Summary}");

        // Server-shape: real EFS header + AmdSetup CBS store + a server-only EPYC marker (SEV-SNP) -> applicable.
        byte[] server = WrapAmdEfs(BuildRom(
            Q(Setup, "Memory Clock", ["Auto", "1600MHz", "3200 MHz"], hidden: true),
            Q("AmdSetup", "SEV-SNP Support", ["Disabled", "Enabled"], hidden: true)));
        var serverImg = Fresh(server, "server_rom.bin");
        var serverPrev = PreviewOf(serverImg, "uefi.epyc-memory-speed");
        Assert.True(serverPrev.IsApplicable, serverPrev.Summary);
    }

    // ---------------------------------------------------------------- QC2-010: pack compatibility gates

    private sealed class StubImage : IFirmwareImage
    {
        public StubImage(string name, FirmwareFamily family, byte[] raw, IReadOnlyList<FlashRegion> regions, IEnumerable<Guid> guids)
        {
            SourceName = name;
            Family = family;
            RawBytes = raw;
            Regions = regions;
            RootNode = new FirmwareNode { Id = "root", Kind = FirmwareNodeKind.Root, Name = name };
            int i = 0;
            foreach (var g in guids)
                RootNode.AddChild(new FirmwareNode { Id = $"f{i++}", Kind = FirmwareNodeKind.FfsFile, Name = g.ToString(), FileGuid = g });
        }

        public string SourceName { get; }
        public FirmwareFamily Family { get; }
        public byte[] RawBytes { get; }
        public ContainerInfo Container { get; } = new();
        public FirmwareNode RootNode { get; }
        public IReadOnlyList<FlashRegion> Regions { get; }
        public IReadOnlyList<string> Warnings { get; } = Array.Empty<string>();
        public ISetupModel? Setup => null;
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => node.DecodedPayload;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => BuildResult.Fail("stub");
    }

    private static PatchPackMatchLevel Assess(string packId, IFirmwareImage image)
    {
        Assert.True(PatchPackLibrary.TryGet(packId, out var pack) && pack != null, $"{packId} missing");
        return PatchPackLibrary.AssessCompatibility(pack!, image).Level;
    }

    private static readonly Guid SetupGuid = new("899407D7-99FE-43D8-9A21-79EC328CAC21");
    private static readonly Guid ClientPchPmGuid = new("F7731B4C-58A2-4DF4-8980-5645D39ECE58");
    private static readonly Guid W790OcmrGuid = new("1CBC329B-CE88-4C76-8728-6B697A9A766D");
    private static readonly Guid IntelSetupGuid = new("ABBCE13D-E25A-4D9F-A1F9-2F7710786892");
    private static readonly Guid SocketSetupGuid = new("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666");
    private static readonly Guid AodSetupGuid = new("07D279A1-34E4-4168-993B-178B3ACC68EF");
    private static readonly Guid AmdPbsGuid = new("BBB77CB9-762D-436C-AC40-8EE4901C3446");
    private static readonly Guid Lga1851FspGuid = new("5B7CC220-E183-481C-87F4-27A92D8DB88F");
    private static readonly FlashRegion[] IntelMeRegion = { new FlashRegion { Kind = FlashRegionKind.IntelMe, Offset = 0x3000, Length = 0x10000 } };

    [Fact]
    public void PackCompatibility_W790VsX299AndC621_GatedBothWays()
    {
        // X299/R6EE: client-PCH marker vetoes the W790 packs; C621 packs were already excluded.
        var x299 = new StubImage("ROG-RAMPAGE-VI-EXTREME-ENCORE-ASUS-2201.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            IntelMeRegion, new[] { SetupGuid, ClientPchPmGuid });
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-w790-dram-2070", x299));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-w790-vcore-2000", x299));

        // C621 SAGE: C621 packs stay Compatible; the ASUS W790 packs must NOT (no W790 board hint / W790 OCMR HII).
        var c621 = new StubImage("WS-C621E-SAGE-ASUS-7202.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            IntelMeRegion, new[] { SetupGuid, IntelSetupGuid, SocketSetupGuid });
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-w790-dram-2070", c621));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-w790-vcore-2000", c621));
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("c621-intelsetup-volt-limits", c621));
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("c621-socketsetup-mem-power", c621));
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("intel-server-pl12-ifr-cap", c621));

        // W790E-SAGE: W790 packs stay Compatible; C621/C622 and server PL12 packs must be Incompatible (0 hits there).
        var w790 = new StubImage("Pro-WS-W790E-SAGE-SE-ASUS-2003.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            IntelMeRegion, new[] { SetupGuid, IntelSetupGuid, SocketSetupGuid, W790OcmrGuid });
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("asus-w790-dram-2070", w790));
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("asus-w790-vcore-2000", w790));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("c621-intelsetup-volt-limits", w790));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("c621-socketsetup-mem-power", w790));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("intel-server-pl12-ifr-cap", w790));

        // GB MS33-AR1 (W790 generation, verified 2 hits for PL12): PL12 must stay Compatible there.
        // SocketIioConfig GUID bytes stand in for the real Setup varstore (makes IsXeonOrHedtPlatform true).
        var ms33 = new StubImage("gb_ms33ar1_r24.bin", FirmwareFamily.UefiAmiAptio,
            new Guid("DD84017E-7F52-48F9-B16E-50ED9E0DBE27").ToByteArray(),
            IntelMeRegion, new[] { SetupGuid, IntelSetupGuid, SocketSetupGuid });
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("intel-server-pl12-ifr-cap", ms33));
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("c621-intelsetup-volt-limits", ms33));
    }

    [Fact]
    public void PackCompatibility_AsusIntelTraining_RejectsAmdAsusBoardsAndUnknownArchIsPossible()
    {
        // X470-F 6254 has no EFS region; the AMD FFS markers (AodSetupDxe / AmdPbsSetupDxe) must reject the pack.
        var x470 = new StubImage("ROG-STRIX-X470-F-GAMING-ASUS-6254.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            Array.Empty<FlashRegion>(), new[] { SetupGuid, AodSetupGuid, AmdPbsGuid });
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-intel-training-ifr-defaults", x470));

        // A88X has only the AMD $PSP directory (already AMD via region) - also Incompatible.
        var a88x = new StubImage("ASUS_A88X-PRO_2603.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            new[] { new FlashRegion { Kind = FlashRegionKind.AmdPspDirectory, Offset = 0x1000, Length = 0x100 } }, new[] { SetupGuid });
        Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("asus-intel-training-ifr-defaults", a88x));

        // ASUS Z890 HERO (Intel LGA1851 FSP marker) stays Compatible.
        var z890 = new StubImage("ROG-MAXIMUS-Z890-HERO-ASUS-3503.CAP", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            IntelMeRegion, new[] { SetupGuid, Lga1851FspGuid });
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("asus-intel-training-ifr-defaults", z890));

        // Unknown architecture (no IFD/EFS/markers) is Possible, never Compatible, for arch-gated packs (QC2-010).
        var unknown = new StubImage("unknown_dump.bin", FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(),
            Array.Empty<FlashRegion>(), new[] { SetupGuid });
        Assert.Equal(PatchPackMatchLevel.Possible, Assess("asus-z890-ocmr-other-ceilings", unknown));
    }

    [Fact]
    public void PackCompatibility_Am4StrixPack_OnlyListsVerifiedStrixRefreshBoards()
    {
        var amdEfs = new[] { new FlashRegion { Kind = FlashRegionKind.AmdEfs, Offset = 0x20000, Length = 0x1000 } };
        var x570e = new StubImage("ROG-STRIX-X570-E-GAMING-WIFI-II-ASUS-5044.CAP", FirmwareFamily.UefiAmiAptio,
            Array.Empty<byte>(), amdEfs, new[] { SetupGuid });
        Assert.Equal(PatchPackMatchLevel.Compatible, Assess("am4-strix-ocmr-dram-2155", x570e));

        foreach (string other in new[]
                 {
                     "ASUS_A88X-PRO_2603.CAP",
                     "ROG-STRIX-X470-F-GAMING-ASUS-6254.CAP",
                     "TUF-B450-PLUS-GAMING-ASUS-4645.CAP",
                     "PRIME-X570-PRO-ASUS-5044.CAP",
                 })
        {
            var img = new StubImage(other, FirmwareFamily.UefiAmiAptio, Array.Empty<byte>(), amdEfs, new[] { SetupGuid });
            Assert.Equal(PatchPackMatchLevel.Incompatible, Assess("am4-strix-ocmr-dram-2155", img));
        }
    }

    // ---------------------------------------------------------------- QC2-011 / D-PACK-2: pack metadata

    [Fact]
    public void PackMetadata_X299Vccsa_HasNoSingleExpectedHits_AndTextDocumentsBothCounts()
    {
        Assert.True(PatchPackLibrary.TryGet("asus-x299-vccsa-2000", out var pack) && pack != null);
        Assert.Null(pack!.ExpectedHits); // 1 hit on 8 boards, 2 on R6E 4401 / Apex 4401 — a fixed count refused verified boards
        Assert.Equal(1, pack.Rules.Count);
        Assert.Contains("1 hit", pack.Platform);
        Assert.Contains("2 hits", pack.Platform);
        Assert.Contains("Apex", pack.Platform);
        Assert.Contains("no single ExpectedHits", pack.Description);
    }

    [Fact]
    public void PackMetadata_Z890OtherCeilings_TextMatchesFourShippedRules_AndExpectedHits22()
    {
        Assert.True(PatchPackLibrary.TryGet("asus-z890-ocmr-other-ceilings", out var pack) && pack != null);
        Assert.Equal(4, pack!.Rules.Count);
        Assert.Equal(22, pack.ExpectedHits); // verified dry-run on out_z890_preset: 8+5+5+4
        Assert.Contains("4 rules", pack.Platform);
        Assert.Contains("4 rules", pack.Description);
        Assert.DoesNotContain("7 rules", pack.Platform);
        Assert.DoesNotContain("7 rules", pack.Description);
        Assert.DoesNotContain("(7 rules)", pack.Platform);
    }
}
