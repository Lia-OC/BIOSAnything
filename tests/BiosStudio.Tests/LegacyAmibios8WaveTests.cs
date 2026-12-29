using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Core.Patching;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Legacy.AmiLegacy;
using BiosStudio.Engines.Legacy.Recipes;
using BiosStudio.Engines.Legacy.Shared;

namespace BiosStudio.Tests;

/// <summary>
/// AMIBIOS8 wave: S11 (GNAL +0x18 bias, 0x1B setup-record decode, `legacy.ami8-setup-record-edit`,
/// `legacy-unlock-hidden-options` applicability) and S12 (AMIEBBLK module 0x55 targeting + the two X58 packs).
/// Hermetic fixtures: a hand-built GNAL dictionary, hand-built 0x1B descriptors and a minimal AMIBIOSC0800 ROM
/// with AMIEBBLK containers. A real-ROM test at the end runs only when the local corpus is present.
/// </summary>
public sealed class LegacyAmibios8WaveTests
{
    private static CodecRegistry CreateCodecs()
    {
        var reg = new CodecRegistry();
        CodecsBootstrap.RegisterAll(reg);
        return reg;
    }

    // ---------------------------------------------------------------- fixtures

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
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x14, 4), 0x1238); // size field, not used by the reader
        ms.Write(hdr);

        var offsets = new ushort[strings.Length];
        int cur = dataStart;
        for (int i = 0; i < strings.Length; i++)
        {
            if (string.IsNullOrEmpty(strings[i]))
            {
                offsets[i] = 0;
            }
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

    private static readonly string[] WaveGnalStrings =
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

    /// <summary>1B payload with one 0x81 enum, one 0xC1 choice/numeric and one 0x83 (OEM tier) enum record.</summary>
    private static byte[] BuildRecord1B(out int eupCfgOffset, out int quickCfgOffset)
    {
        var b = new byte[0x200];

        // 0x40: enum 01 | prompt 1 | cmos 0x16B7 | cfg 0x81 | 02 | help 2 | nopts 2 | Enabled, Disabled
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

        // 0x60: choice/numeric 01 | prompt 5 | cmos 0x3553 | cfg 0xC1 | 00 | aux 6 | extra 0x8B2B
        p = 0x60;
        b[p] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 1, 2), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 3, 2), 0x3553);
        b[p + 5] = 0xC1;
        b[p + 6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 7, 2), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 9, 2), 0x8B2B);

        // 0x80: enum 01 | prompt 9 (EuP Ready) | cmos 0x16F5 | cfg 0x83 (OEM tier) | 02 | help 10 | nopts 2 | Disabled, Enabled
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

        // 0xA0: enum "Quick Boot" cfg 0x81 (plain User tier)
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
        return b;
    }

    /// <summary>Writes a 20-byte AMIBIOS8 Core 8.00 module header + payload into <paramref name="buf"/> at <paramref name="hdr"/>.</summary>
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
    /// Minimal 2 MB AMIBIOSC0800 ROM: an uncompressed 0x21 (GNAL) + 0x1B module in the main chain, optional
    /// AMIEBBLK containers holding a module 0x55, AMIBIOSC0800 root header, 64 KB BootBlock with $BCS + reset vector.
    /// </summary>
    private static byte[] BuildMiniCore8Rom(byte[] mod1B, byte[] mod21, params (int BlockOffset, int PatternOffset)[] ebblkBlocks)
    {
        const int romSize = 0x80000;
        const int bbOff = romSize - 0x10000;
        var rom = new byte[romSize];
        Array.Fill<byte>(rom, 0xFF);

        var mods = new (byte Id, uint SubId, byte[] Payload)[]
        {
            (0x21, 0x00045553u, mod21),
            (0x1B, 0x00000000u, mod1B),
        };

        int cursor = 0x10;
        var offsets = new int[mods.Length];
        for (int i = 0; i < mods.Length; i++)
        {
            offsets[i] = cursor;
            cursor = BinaryCursor.AlignUp(cursor + 20 + mods[i].Payload.Length + 64, 16);
        }
        for (int i = 0; i < mods.Length; i++)
        {
            uint nextLink = i + 1 < mods.Length ? (uint)(offsets[i + 1] + 8) : 0xFFFFFFFFu;
            WriteCore8Module(rom, offsets[i], mods[i].Id, mods[i].SubId, mods[i].Payload, nextLink);
        }

        foreach (var (blockOffset, patternOffset) in ebblkBlocks)
        {
            const int payloadLen = 0x400;
            var payload = new byte[payloadLen];
            var pattern = new byte[] { 0x66, 0xC7, 0x45, 0xD4, 0x1E, 0x00 };
            pattern.CopyTo(payload, patternOffset);

            Encoding.ASCII.GetBytes("AMIEBBLK").CopyTo(rom.AsSpan(blockOffset));
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(blockOffset + 0x08, 4), 0x18);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(blockOffset + 0x0C, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(blockOffset + 0x0E, 2), 3);
            BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(blockOffset + 0x14, 4), 0x20);
            WriteCore8Module(rom, blockOffset + 0x18, 0x55, 0u, payload, 0xFFFFFFFFu, 0x80);
        }

        // AMIBIOSC0800 root header outside the BootBlock with first-module link at +0x12 (kept clear of
        // the AMIEBBLK blocks the tests place at 0x10000 / 0x48000)
        int rootOff = bbOff - 0x10000;
        Encoding.ASCII.GetBytes("AMIBIOSC0800").CopyTo(rom.AsSpan(rootOff));
        BinaryPrimitives.WriteUInt32LittleEndian(rom.AsSpan(rootOff + 0x12, 4), (uint)(offsets[0] + 8));

        // BootBlock: AMIBOOT.ROM recovery string, $BCS 32-bit zero-sum, x86 reset vector
        Encoding.ASCII.GetBytes("AMIBOOT.ROM").CopyTo(rom.AsSpan(bbOff + 0x0500));
        Encoding.ASCII.GetBytes("$BCS").CopyTo(rom.AsSpan(bbOff + 0xFF4C));
        rom[romSize - 16] = 0xEA;
        rom[romSize - 15] = 0x5B;
        rom[romSize - 14] = 0xE0;
        rom[romSize - 13] = 0x00;
        rom[romSize - 12] = 0xF0;
        Assert.True(AmiLegacyEngine.FixBootBlockBcsChecksum(rom, bbOff, 0x10000, out _));
        return rom;
    }

    private static byte[] Pad4(byte[] src)
    {
        int len = BinaryCursor.AlignUp(src.Length, 4);
        var copy = new byte[len];
        Array.Copy(src, copy, src.Length);
        return copy;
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

    // ---------------------------------------------------------------- S11: GNAL bias + 0x1B decode

    [Fact]
    public void GnalBias_Fix_DecodesRealStringAddresses_And0x1BRecords()
    {
        byte[] gnal = BuildGnal(WaveGnalStrings);
        byte[] mod1B = BuildRecord1B(out int eupCfgOffset, out int quickCfgOffset);

        var model = new AmiLegacySetupModel(FirmwareFamily.LegacyAmiBios8, mod1B, gnal, "synthetic 1B/21");

        // GNAL: string address = gnal + 0x18 + entry (the old gnal + entry read every string 0x18 bytes early)
        Assert.Equal(WaveGnalStrings.Length - 1, model.StringCount);
        Assert.Equal("Memory Configuration Protect", model.ResolveString(1));
        Assert.Equal("DRAM Frequency", model.ResolveString(5));
        Assert.Equal("Enabled", model.ResolveString(3));
        Assert.Equal("Disabled", model.ResolveString(4));

        // 0x1B: two inline-enum records (0x81 + 0x83) and one 11-byte choice/numeric record
        Assert.Equal(1, model.Forms.Count);
        Assert.Equal("AMIBIOS8 Setup Items (Module 0x1B / GNAL)", model.Forms[0].Title);
        Assert.Equal(4, model.AllQuestions.Count);
        Assert.Equal(3, model.EnumRecordCount);
        Assert.Equal(1, model.NumericRecordCount);
        Assert.Equal(4, model.SetupRecords.Count);

        var mem = model.AllQuestions.First(q => q.Name == "Memory Configuration Protect");
        Assert.Equal(SetupQuestionKind.OneOf, mem.Kind);
        Assert.Equal(2, mem.Options.Count);
        Assert.Equal("Enabled", mem.Options[0].Text);
        Assert.Equal("Disabled", mem.Options[1].Text);
        Assert.Equal(1L, mem.MaxValue);
        Assert.Equal(SetupAccessLevel.User, mem.AccessLevel);
        Assert.Equal(SetupVisibility.Normal, mem.Visibility);

        var dram = model.AllQuestions.First(q => q.Name == "DRAM Frequency");
        Assert.Equal(SetupQuestionKind.Numeric, dram.Kind);
        Assert.Equal("Select the DRAM operating frequency.", dram.Help);
        Assert.NotNull(dram.VarRef);
        Assert.Equal(0x53, dram.VarRef!.ByteOffset);
        Assert.Equal((byte)0x35, dram.VarRef.CmosBitMask);
        Assert.Equal((ushort)5, dram.VarRef.LegacyTokenId);

        // cfg bit 7 is NOT a hide bit: 0x81 -> User, 0x83 -> Oem tier; nothing is marked Hidden/Suppressed
        Assert.Equal(SetupAccessLevel.User, AmiLegacySetupModel.AccessLevelFromCfg(0x81));
        Assert.Equal(SetupAccessLevel.Supervisor, AmiLegacySetupModel.AccessLevelFromCfg(0x82));
        Assert.Equal(SetupAccessLevel.Oem, AmiLegacySetupModel.AccessLevelFromCfg(0x83));
        Assert.Equal((byte)0x81, AmiLegacySetupModel.CfgForAccessLevel(0x83, SetupAccessLevel.User));
        Assert.Equal((byte)0x82, AmiLegacySetupModel.CfgForAccessLevel(0x81, SetupAccessLevel.Supervisor));

        var eup = model.AllQuestions.First(q => q.Name == "EuP Ready");
        Assert.Equal(SetupAccessLevel.Oem, eup.AccessLevel);
        Assert.Equal(0, model.Suppressions.Count);
        Assert.True(model.CanToggleVisibility, "Real 0x1B records must expose an editable cfg byte.");

        // SetAccessLevel(User) clears only the low-nibble tier — bit 7 (0x80) is never touched
        Assert.True(model.SetAccessLevel(eup, SetupAccessLevel.User, out string msg));
        Assert.Contains("0x83 -> 0x81", msg);
        Assert.Equal((byte)0x81, model.GetUpdated1B()[eupCfgOffset]);
        Assert.Equal(SetupAccessLevel.User, eup.AccessLevel);

        // Hiding is refused: there is no visibility bit on a 0x1B record
        var quick = model.AllQuestions.First(q => q.Name == "Quick Boot");
        Assert.False(model.SetAccessLevel(quick, SetupAccessLevel.Hidden, out string hideMsg));
        Assert.Contains("no hide bit", hideMsg);
        Assert.Equal((byte)0x81, model.GetUpdated1B()[quickCfgOffset]);

        // SetRecordCfg refuses to clear bit 7 and accepts a documented cfg value
        var dramRec = model.SetupRecords.First(r => r.Prompt == "DRAM Frequency");
        Assert.False(model.SetRecordCfg(dramRec.QuestionId, 0x01, out string refuseMsg));
        Assert.Contains("bit 7", refuseMsg);
        Assert.True(model.SetRecordCfg(dramRec.QuestionId, 0xC3, out _));
        Assert.Equal((byte)0xC3, dramRec.Cfg);
        Assert.Equal((byte)0xC3, model.GetUpdated1B()[dramRec.CfgOffset]);
    }

    [Fact]
    public void GnalBias_OldReader_WouldHaveTruncatedStrings()
    {
        // Regression guard: reading gnal + entry (no +0x18) lands 0x18 bytes early inside the previous string.
        byte[] gnal = BuildGnal(WaveGnalStrings);
        int entry1 = BinaryPrimitives.ReadUInt16LittleEndian(gnal.AsSpan(0x18 + 2, 2));
        Assert.Equal((byte)'M', gnal[0x18 + entry1]);   // real address = table base (+0x18) + entry
        Assert.NotEqual((byte)'M', gnal[entry1]);       // the old gnal + entry read landed 0x18 bytes early
    }

    // ---------------------------------------------------------------- S11: recipe + applicability

    [Fact]
    public void Ami8SetupRecordEditRecipe_UnlockOnly_AndParams()
    {
        byte[] gnal = BuildGnal(WaveGnalStrings);
        byte[] mod1B = BuildRecord1B(out int eupCfgOffset, out _);
        var model = new AmiLegacySetupModel(FirmwareFamily.LegacyAmiBios8, mod1B, gnal, "synthetic 1B/21");
        var image = FakeImage(FirmwareFamily.LegacyAmiBios8, model);
        var recipe = new Ami8SetupRecordEditRecipe();

        Assert.Equal("legacy.ami8-setup-record-edit", recipe.Id);
        Assert.Equal(2, recipe.Parameters.Count);

        // UnlockOnly (no params): the single restricted enum record (cfg 0x83) -> User tier
        var preview = recipe.Preview(image);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.Contains("3 inline-enum + 1 choice/numeric", preview.Summary);
        Assert.Contains("1 record(s) selected", preview.Summary);
        Assert.Contains("0x83 -> 0x81", string.Join(" | ", preview.PlannedSteps));
        Assert.Contains("bit 7", string.Join(" | ", preview.Warnings));

        // Explicit cfg for a named item
        var p2 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "Quick Boot", ["Cfg"] = "0x82" });
        Assert.True(p2.IsApplicable, p2.Summary);
        Assert.Contains("0x81 -> 0x82", string.Join(" | ", p2.PlannedSteps));

        // Clearing bit 7 and giving Cfg without Item are refused
        var p3 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "Quick Boot", ["Cfg"] = "0x01" });
        Assert.False(p3.IsApplicable);
        Assert.Contains("bit 7", p3.Summary);
        var p4 = recipe.Preview(image, new Dictionary<string, string> { ["Cfg"] = "0x82" });
        Assert.False(p4.IsApplicable);
        Assert.Contains("Item", p4.Summary);

        // Unknown item
        var p5 = recipe.Preview(image, new Dictionary<string, string> { ["Item"] = "No Such Option" });
        Assert.False(p5.IsApplicable);

        // UEFI images are rejected
        var uefiPrev = recipe.Preview(FakeImage(FirmwareFamily.UefiAmiAptio, model));
        Assert.False(uefiPrev.IsApplicable);

        // BuildPlan edits the single byte in place and records the operation
        var plan = recipe.BuildPlan(image);
        Assert.True(plan.Success, plan.Error);
        Assert.Equal(1, plan.Plan.Operations.Count);
        Assert.Equal((byte)0x81, model.GetUpdated1B()[eupCfgOffset]);
        Assert.Contains("AMIBIOS8 0x1B record", plan.Plan.Operations[0].Description);
    }

    [Fact]
    public void LegacyUnlockHiddenOptionsRecipe_IsApplicable_OnDecodedAmi8Records()
    {
        var codecs = CreateCodecs();
        byte[] gnal = Pad4(BuildGnal(WaveGnalStrings));
        byte[] mod1B = BuildRecord1B(out int eupCfgOffset, out _);
        byte[] rom = BuildMiniCore8Rom(mod1B, gnal);

        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "ami8_wave.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);
        Assert.True(img.IsRealCore8);
        Assert.NotNull(img.Setup);
        var setup = (AmiLegacySetupModel)img.Setup!;
        Assert.Equal(4, setup.AllQuestions.Count);

        var recipe = new UnlockLegacyHiddenOptionsRecipe();
        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.Contains("1 hidden/restricted legacy Setup option(s)", preview.Summary);
        Assert.Contains("EuP Ready", string.Join(" | ", preview.PlannedSteps));

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error);
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification.Passed);
        int mod1BOffset = img.Modules.First(m => m.ModuleId == 0x1B).RomOffset;
        Assert.Equal((byte)0x81, built.OutputBytes[mod1BOffset + 20 + eupCfgOffset]);

        // Reload: the record now sits at the User tier and the GNAL strings still resolve
        var reloaded = (AmiLegacyImage)engine.Load(built.OutputBytes, "ami8_wave_mod.rom", new ContainerInfo { PayloadLength = built.OutputBytes.Length }, codecs);
        var setup2 = (AmiLegacySetupModel)reloaded.Setup!;
        var eup2 = setup2.AllQuestions.First(q => q.Name == "EuP Ready");
        Assert.Equal(SetupAccessLevel.User, eup2.AccessLevel);
        Assert.Equal((byte)0x81, setup2.SetupRecords.First(r => r.Prompt == "EuP Ready").Cfg);
        Assert.Equal("Memory Configuration Protect", setup2.ResolveString(1));
    }

    // ---------------------------------------------------------------- S12: AMIEBBLK 0x55 + packs

    [Fact]
    public void AmiLegacyImage_EnumeratesAmieblkModule0x55_AndPatchTargetsActiveCopy()
    {
        var codecs = CreateCodecs();
        byte[] gnal = Pad4(BuildGnal(WaveGnalStrings));
        byte[] mod1B = BuildRecord1B(out _, out _);
        byte[] rom = BuildMiniCore8Rom(mod1B, gnal, (0x10000, 0x20), (0x48000, 0x40));

        var engine = new AmiLegacyEngine();
        var img = (AmiLegacyImage)engine.Load(rom, "ami8_ebblk.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        Assert.Equal(2, img.ExtendedBootBlockModules.Count);
        Assert.True(img.ExtendedBootBlockModules.All(m => m.ModuleId == 0x55 && m.IsExtendedBootBlock));
        Assert.Equal("AMIEBBLK_55_0", img.ExtendedBootBlockModules[0].NodeId);
        Assert.Equal("AMIEBBLK_55_1", img.ExtendedBootBlockModules[1].NodeId);
        Assert.Equal(0x10018, img.ExtendedBootBlockModules[0].RomOffset);
        Assert.Equal(0x48018, img.ExtendedBootBlockModules[1].RomOffset);

        var echo = FindNodeById(img.RootNode, "AMI_EBBLK");
        Assert.NotNull(echo);
        Assert.Equal(2, echo!.Children.Count);

        var rules = UniversalPatchEngine.ParsePatchesText("MOD:55 P:66C745D41E00:66C745D4FF01\n", out var errs);
        Assert.Equal(0, errs.Count);
        var (plan, summary) = img.ApplyPatchRules(rules);

        // Exactly one hit, on the ACTIVE copy (highest offset = closest to the BootBlock), reported as a ROM offset
        Assert.Equal(1, summary.TotalHits);
        Assert.Equal(1, summary.MatchedRules);
        Assert.Equal(0x48018 + 20 + 0x40, summary.Hits[0].Offset);
        Assert.Contains("active copy", string.Join(" | ", summary.Warnings));
        Assert.Equal(1, plan.Operations.Count);
        Assert.Equal(PatchOperationKind.ReplaceNode, plan.Operations[0].Kind);
        Assert.Equal("AMIEBBLK_55_1", plan.Operations[0].TargetNodeId);

        var built = img.Rebuild(plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification.Passed);
        Assert.Equal(rom.Length, built.OutputBytes.Length);

        // Only the active copy changed (payload bytes + 32-bit header checksum); the earlier duplicate stays stock
        var patchedRom = built.OutputBytes;
        Assert.Equal((byte)0xFF, patchedRom[0x48018 + 20 + 0x40 + 4]);
        Assert.Equal((byte)0x01, patchedRom[0x48018 + 20 + 0x40 + 5]);
        Assert.SequenceEqual<byte>(rom.AsSpan(0x10018, 0x414), patchedRom.AsSpan(0x10018, 0x414));
        Assert.True(Checksums.VerifySum32LE(patchedRom.AsSpan(0x48018, 20 + 0x400)));
        Assert.True(Checksums.VerifySum32LE(patchedRom.AsSpan(0x10018, 20 + 0x400)));

        // Re-parsed image still enumerates both AMIEBBLK copies -> an already-patched ROM gives 0 hits
        var reloaded = (AmiLegacyImage)engine.Load(patchedRom, "ami8_ebblk_mod.rom", new ContainerInfo { PayloadLength = patchedRom.Length }, codecs);
        Assert.Equal(2, reloaded.ExtendedBootBlockModules.Count);
        var (_, sum2) = reloaded.ApplyPatchRules(rules);
        Assert.Equal(0, sum2.TotalHits);
    }

    [Fact]
    public void Mod55_OnRomWithoutAmieblk_ReportsNoMatchingModule()
    {
        var codecs = CreateCodecs();
        byte[] gnal = Pad4(BuildGnal(WaveGnalStrings));
        byte[] mod1B = BuildRecord1B(out _, out _);
        byte[] rom = BuildMiniCore8Rom(mod1B, gnal);

        var img = (AmiLegacyImage)new AmiLegacyEngine().Load(rom, "ami8_noebblk.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);
        Assert.Equal(0, img.ExtendedBootBlockModules.Count);

        var rules = UniversalPatchEngine.ParsePatchesText("MOD:55 P:66C745D41E00:66C745D4FF01\n", out _);
        var (_, summary) = img.ApplyPatchRules(rules);
        Assert.Equal(0, summary.TotalHits);
        Assert.Contains("no matching module found", string.Join(" | ", summary.Warnings));
    }

    [Fact]
    public void X58Packs_TargetEbblkModule0x55_AndAreLegacyAmi8Only()
    {
        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        foreach (string id in new[] { "legacy-ami8-x58-trfc-lut-511", "legacy-ami8-x58-uclk-check-bypass" })
        {
            Assert.True(map.ContainsKey(id), $"missing pack {id}");
            Assert.Equal(1, map[id].TargetFamilies.Count);
            Assert.Equal(FirmwareFamily.LegacyAmiBios8, map[id].TargetFamilies[0]);
            Assert.True(map[id].Rules.All(r => r.TargetKind == PatchTargetKind.LegacyModule && r.LegacyModuleSelector == "55"));
        }
        Assert.Equal(1, map["legacy-ami8-x58-trfc-lut-511"].Rules.Count);
        Assert.Equal(2, map["legacy-ami8-x58-uclk-check-bypass"].Rules.Count);

        var codecs = CreateCodecs();
        byte[] gnal = Pad4(BuildGnal(WaveGnalStrings));
        byte[] mod1B = BuildRecord1B(out _, out _);
        byte[] rom = BuildMiniCore8Rom(mod1B, gnal, (0x10000, 0x20), (0x48000, 0x40));
        var img = (AmiLegacyImage)new AmiLegacyEngine().Load(rom, "ami8_pack.rom", new ContainerInfo { PayloadLength = rom.Length }, codecs);

        Assert.Equal(PatchPackMatchLevel.Incompatible,
            PatchPackLibrary.AssessCompatibility(map["legacy-ami8-x58-trfc-lut-511"], FakeImage(FirmwareFamily.LegacyPhoenixAward, FakeSetup())).Level);

        var (_, trfcSum) = img.ApplyPatchRules(map["legacy-ami8-x58-trfc-lut-511"].Rules);
        Assert.Equal(1, trfcSum.TotalHits);
        Assert.Equal(0x48018 + 20 + 0x40, trfcSum.Hits[0].Offset);
    }

    private static ISetupModel FakeSetup() => new AmiLegacySetupModel(
        FirmwareFamily.LegacyPhoenixAward,
        BuildRecord1B(out _, out _),
        BuildGnal(WaveGnalStrings),
        "fake");

    // ---------------------------------------------------------------- real-corpus acceptance (skipped when absent)

    [Fact]
    public void RealR3E_S11_S12_Acceptance()
    {
        string romPath = RealFixtures.P(@"mine-legacy\roms\R3E_stock_1502.ROM");
        if (!File.Exists(romPath)) return;

        var codecs = CreateCodecs();
        byte[] bytes = File.ReadAllBytes(romPath);
        var img = (AmiLegacyImage)new AmiLegacyEngine().Load(bytes, "RampageIII-Extreme-ASUS-1502.ROM", new ContainerInfo { PayloadLength = bytes.Length }, codecs);

        // S11: 67 inline-enum + 192 choice/numeric records, one form, real names
        Assert.NotNull(img.Setup);
        var setup = (AmiLegacySetupModel)img.Setup!;
        Assert.Equal(1, setup.Forms.Count);
        Assert.Equal("AMIBIOS8 Setup Items (Module 0x1B / GNAL)", setup.Forms[0].Title);
        Assert.Equal(259, setup.AllQuestions.Count);
        Assert.Equal(67, setup.EnumRecordCount);
        Assert.Equal(192, setup.NumericRecordCount);
        foreach (string name in new[] { "Memory Configuration Protect", "DRAM Frequency", "UCLK Frequency", "CAS# Latency", "Intel VT-d", "CPU Turbo Power Limit" })
            Assert.True(setup.AllQuestions.Any(q => q.Name == name), $"missing decoded AMIBIOS8 Setup item '{name}'");

        // S11b: legacy-unlock-hidden-options is applicable and names the restricted records
        var unlock = new UnlockLegacyHiddenOptionsRecipe();
        var up = unlock.Preview(img);
        Assert.True(up.IsApplicable, up.Summary);
        Assert.Contains("hidden/restricted legacy Setup option(s)", up.Summary);

        // S11: the new recipe previews over the whole record table
        var edit = new Ami8SetupRecordEditRecipe();
        var ep = edit.Preview(img);
        Assert.True(ep.IsApplicable, ep.Summary);
        Assert.Contains("67 inline-enum + 192 choice/numeric", ep.Summary);

        // S12: MOD:55 hits the active AMIEBBLK copy once, at the documented ROM offset
        Assert.Equal(2, img.ExtendedBootBlockModules.Count);
        var rules = UniversalPatchEngine.ParsePatchesText("MOD:55 P:66C745D41E00:66C745D4FF01\n", out _);
        var (_, sum) = img.ApplyPatchRules(rules);
        Assert.Equal(1, sum.TotalHits);
        Assert.Equal(0x1DA9EE, sum.Hits[0].Offset);

        var map = PatchPackLibrary.All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var (_, uclk) = img.ApplyPatchRules(map["legacy-ami8-x58-uclk-check-bypass"].Rules);
        Assert.Equal(2, uclk.TotalHits);
        Assert.Equal(0x1C8F66, uclk.Hits[0].Offset);
        Assert.Equal(0x1C9002, uclk.Hits[1].Offset);
    }

    private static FirmwareNode? FindNodeById(FirmwareNode root, string id)
    {
        if (root.Id == id) return root;
        foreach (var c in root.Children)
        {
            var found = FindNodeById(c, id);
            if (found != null) return found;
        }
        return null;
    }
}
