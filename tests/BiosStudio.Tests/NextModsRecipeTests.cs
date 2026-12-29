using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Images;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// NextMods recipe wave (research/modding-possibilities-next.md §0 shortlist items 1-6):
///   * uefi.nvme-dxe-inject parameter descriptor fix (NvmExpressDxeBytes path parameter),
///   * uefi.dmi-string-edit — length-preserving DMI/SMBIOS string edits inside the AMI DMI blob (DAF4BF89),
///   * uefi.logo-swap — wraps the boot-logo swapper (UefiImageSlotEngine) with slot budget check,
///   * uefi.acpi-oem-ids — wraps `tables acpi --patch-oem` (6/8-byte OEM ID + per-table checksum repair),
///   * uefi.vbios-gop-check — report-only vBIOS/GOP diagnostic (empty plan).
/// Synthetic ROMs: DMI blob (20-byte AMI header + SMBIOS structures, raw RAW-section file and GUID_DEFINED
/// [LZMA] section), ACPI SDT tables in a FREEFORM RAW section, a 512-byte PCI option ROM (55 AA + PCIR) and
/// the existing SyntheticUefiBuilder gallery/Setup images.
/// </summary>
public sealed class NextModsRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private static readonly Guid DmiGuid = new("DAF4BF89-CE71-4917-B522-C89D32FBC59F");

    private static readonly string[] NextModsIds =
    [
        "uefi.nvme-dxe-inject",
        "uefi.dmi-string-edit",
        "uefi.logo-swap",
        "uefi.acpi-oem-ids",
        "uefi.vbios-gop-check",
    ];

    // ---------------------------------------------------------------- helpers

    private static UefiFirmwareImage Fresh(byte[] rom, string name = "nextmods.rom") =>
        (UefiFirmwareImage)Engine.Load(rom, name, new ContainerInfo { PayloadLength = rom.Length }, Codecs);

    private static IModRecipe Recipe(string id) =>
        UefiEngineBootstrap.CreateRecipes().First(r => r.Id == id);

    private static ModRecipePreview PreviewOf(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var r = Recipe(id);
        return r is IParameterizedModRecipe pr && prms.Length > 0
            ? pr.Preview(img, prms.ToDictionary(p => p.K, p => p.V))
            : r.Preview(img);
    }

    private static ModRecipeResult PlanOf(UefiFirmwareImage img, string id, params (string K, string V)[] prms)
    {
        var r = Recipe(id);
        var pd = prms.Length > 0 ? prms.ToDictionary(p => p.K, p => p.V) : null;
        return r is IParameterizedModRecipe pr ? pr.BuildPlan(img, pd) : r.BuildPlan(img);
    }

    private static UefiFirmwareImage ApplyAndReload(byte[] rom, string id, params (string K, string V)[] prms)
    {
        var img = Fresh(rom);
        var res = PlanOf(img, id, prms);
        Assert.True(res.Success, $"{id}: {res.Error ?? res.Summary}");
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, $"{id} rebuild failed: {built.Error}");
        Assert.True(built.Verification.Passed,
            $"{id} rebuild verification failed: " + string.Join(" | ", built.Verification.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        return Fresh(built.OutputBytes, "nextmods_after.rom");
    }

    private static byte[] BuildFv(int fvLen, params byte[][] files)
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
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);

        int p = 0x48;
        foreach (var f in files)
        {
            int aligned = (f.Length + 7) & ~7;
            Assert.True(p + aligned <= fv.Length, $"FV too small for test files ({p + aligned} > {fvLen}).");
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p += aligned;
        }
        return fv;
    }

    // ---------------------------------------------------------------- synthetic builders

    /// <summary>20-byte AMI DMI header (4D 18 00 18 ...) + Type 0/1/2/127 SMBIOS structures.</summary>
    private static byte[] BuildAmiDmiBlob()
    {
        using var ms = new MemoryStream();
        byte[] hdr = new byte[0x14];
        hdr[0] = (byte)'M'; hdr[1] = 0x18; hdr[2] = 0x00; hdr[3] = 0x18;
        ms.Write(hdr);

        void WriteStruct(byte type, ushort handle, byte[] formattedBody, string[] strings)
        {
            int fmtLen = 4 + formattedBody.Length;
            Assert.True(fmtLen <= 0xFF);
            ms.WriteByte(type);
            ms.WriteByte((byte)fmtLen);
            ms.WriteByte((byte)(handle & 0xFF));
            ms.WriteByte((byte)(handle >> 8));
            ms.Write(formattedBody, 0, formattedBody.Length);
            if (strings.Length == 0)
            {
                ms.WriteByte(0); ms.WriteByte(0);
                return;
            }
            foreach (string s in strings)
            {
                byte[] b = Encoding.ASCII.GetBytes(s);
                ms.Write(b, 0, b.Length);
                ms.WriteByte(0);
            }
            ms.WriteByte(0);
        }

        // Type 0 BIOS Information: fmtLen 0x18 (body 20 B): Vendor@0x04, BiosVersion@0x05, ReleaseDate@0x08
        byte[] t0 = new byte[20];
        t0[0] = 1; t0[1] = 2; t0[4] = 3;
        WriteStruct(0, 0, t0, ["American Megatrends Inc.", "3802", "03/15/2018"]);

        // Type 1 System Information: fmtLen 0x1B (body 23 B): Manuf@0x04, Product@0x05, Version@0x06, Serial@0x07
        byte[] t1 = new byte[23];
        t1[0] = 1; t1[1] = 2; t1[2] = 3; t1[3] = 4; t1[0x15] = 5; t1[0x16] = 6;
        WriteStruct(1, 1, t1, ["System manufacturer", "System Product Name", "System Version", "System Serial Number", "SKU", "To be filled by O.E.M."]);

        // Type 2 Baseboard Information: fmtLen 0x0F (body 11 B): Manuf@0x04, Product@0x05, Version@0x06, Serial@0x07, Asset@0x08
        byte[] t2 = new byte[11];
        t2[0] = 1; t2[1] = 2; t2[2] = 3; t2[3] = 4; t2[4] = 5;
        WriteStruct(2, 2, t2, ["ASUSTeK COMPUTER INC.", "MAXIMUS VIII HERO", "Rev 1.xx", "MB-1234567890", "Default string"]);

        WriteStruct(127, 3, [], []);
        return ms.ToArray();
    }

    private static byte[] BuildRawFfsFile(Guid guid, byte[] payload) =>
        FfRebuilder.BuildFfsFile(guid, 0x02, payload, 0x19, "RawBlob");

    private static byte[] BuildGuidedFfs(Guid ffsGuid, byte[] sectionGuidBytes, byte[] payload)
    {
        int totalSec = 4 + 20 + payload.Length;
        byte[] sec = new byte[totalSec];
        sec[0] = (byte)(totalSec & 0xFF);
        sec[1] = (byte)((totalSec >> 8) & 0xFF);
        sec[2] = (byte)((totalSec >> 16) & 0xFF);
        sec[3] = 0x02; // EFI_SECTION_GUID_DEFINED
        Buffer.BlockCopy(sectionGuidBytes, 0, sec, 4, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(20, 2), 24); // DataOffset
        BinaryPrimitives.WriteUInt16LittleEndian(sec.AsSpan(22, 2), 0x01); // ProcessingRequired
        Buffer.BlockCopy(payload, 0, sec, 24, payload.Length);

        int ffsLen = 24 + sec.Length;
        byte[] ffs = new byte[ffsLen];
        ffsGuid.TryWriteBytes(ffs.AsSpan(0, 16));
        ffs[18] = 0x02; // EFI_FV_FILETYPE_FREEFORM
        ffs[19] = 0x00;
        ffs[20] = (byte)(ffsLen & 0xFF);
        ffs[21] = (byte)((ffsLen >> 8) & 0xFF);
        ffs[22] = (byte)((ffsLen >> 16) & 0xFF);
        ffs[23] = 0xF8;
        Buffer.BlockCopy(sec, 0, ffs, 24, sec.Length);
        FfRebuilder.FileIcFix(ffs, 24, rule: 2);
        ffs[17] = 0xAA;
        return ffs;
    }

    private static byte[] BuildAcpiTable(string signature, string oemId, string oemTableId, int length = 64)
    {
        byte[] t = new byte[length];
        Encoding.ASCII.GetBytes(signature).CopyTo(t, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(4, 4), (uint)length);
        t[8] = 2; // revision
        Encoding.ASCII.GetBytes(oemId.PadRight(6)).CopyTo(t, 10);
        Encoding.ASCII.GetBytes(oemTableId.PadRight(8)).CopyTo(t, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(24, 4), 1);
        Encoding.ASCII.GetBytes("INTL").CopyTo(t, 28);
        Checksums.FixSum8InPlace(t, 9);
        return t;
    }

    private static byte[] BuildAcpiRom()
    {
        byte[] t0 = BuildAcpiTable("SSDT", "AcpiRe", "OEM_RTD3");
        byte[] t1 = BuildAcpiTable("DSDT", "ALASKA", "DSDT_TBL", 48);
        byte[] both = new byte[t0.Length + t1.Length];
        Buffer.BlockCopy(t0, 0, both, 0, t0.Length);
        Buffer.BlockCopy(t1, 0, both, t0.Length, t1.Length);
        byte[] ffs = FfRebuilder.BuildFfsFile(new Guid("CAFEBABE-1111-2222-3333-444455556666"), 0x02, both, 0x19, "AcpiTables");
        return BuildFv(0x3000, ffs);
    }

    private static byte[] BuildOptionRom(ushort vendorId, ushort deviceId, uint classCode, int size = 512)
    {
        byte[] rom = new byte[size];
        rom[0] = 0x55; rom[1] = 0xAA; rom[2] = (byte)(size / 512);
        ushort pcirOff = 0x1A;
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(0x18, 2), pcirOff);
        Encoding.ASCII.GetBytes("PCIR").CopyTo(rom, pcirOff);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(pcirOff + 4, 2), vendorId);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(pcirOff + 6, 2), deviceId);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(pcirOff + 10, 2), 24); // structLen
        rom[pcirOff + 12] = 3;
        rom[pcirOff + 13] = (byte)(classCode & 0xFF);
        rom[pcirOff + 14] = (byte)((classCode >> 8) & 0xFF);
        rom[pcirOff + 15] = (byte)((classCode >> 16) & 0xFF);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(pcirOff + 16, 2), (ushort)(size / 512));
        rom[pcirOff + 20] = 0x00; // legacy code type → checksum verified
        rom[pcirOff + 21] = 0x80; // last image
        int sum = 0;
        for (int i = 0; i < size - 1; i++) sum += rom[i];
        rom[size - 1] = (byte)((-sum) & 0xFF);
        Assert.True(OptionRomParser.TryParseAt(rom, 0, out var parsed) && parsed != null, "synthetic option ROM failed to parse");
        return rom;
    }

    private static byte[] BuildVbiosRom(uint classCode)
    {
        byte[] oprom = BuildOptionRom(0x8086, 0x0412, classCode);
        byte[] opromFfs = FfRebuilder.BuildFfsFile(new Guid("11111111-2222-3333-4444-555555555555"), 0x02, oprom, 0x19, "VgaOptionRom");
        byte[] markerFfs = FfRebuilder.BuildFfsFile(new Guid("22222222-3333-4444-5555-666666666666"), 0x02, Encoding.ASCII.GetBytes("GopDriver"), 0x19, "GopMarker");
        return BuildFv(0x4000, opromFfs, markerFfs);
    }

    private static string TempFile(byte[] content)
    {
        string path = Path.Combine(Path.GetTempPath(), $"nextmods_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, content);
        return path;
    }

    // ================================================================ 1. registration / parameters

    [Fact]
    public void NextMods_Recipes_AreRegisteredWithUniqueIds_AndDeclareParameters()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "duplicate recipe id in registry");

        foreach (string id in NextModsIds)
            Assert.True(recipes.Any(r => r.Id == id), $"recipe '{id}' is not registered");

        foreach (string id in NextModsIds)
        {
            var r = Recipe(id);
            Assert.True(r.Name.Length > 0 && r.Name.Length <= 90, $"{id}: Name length {r.Name.Length}");
            Assert.True(!string.IsNullOrWhiteSpace(r.Description), $"{id}: empty Description");
            Assert.True(r.SupportedFamilies.Count > 0, $"{id}: no SupportedFamilies");
        }

        // NVMe: parameterized now — NvmExpressDxeBytes (file path, default "(none)") + ModuleIsRawPe32.
        var nvme = Recipe("uefi.nvme-dxe-inject") as IParameterizedModRecipe;
        Assert.NotNull(nvme, "uefi.nvme-dxe-inject must implement IParameterizedModRecipe");
        var bytesParam = nvme!.Parameters.FirstOrDefault(p => p.Key == "NvmExpressDxeBytes");
        Assert.NotNull(bytesParam, "NvmExpressDxeBytes parameter missing");
        Assert.Equal("(none)", bytesParam!.DefaultValue);
        Assert.True(bytesParam.Label.Length > 0 && bytesParam.Description.Contains("--param NvmExpressDxeBytes"));
        Assert.True(nvme.Parameters.Any(p => p.Key == "ModuleIsRawPe32" && p.AllowedValues != null && p.AllowedValues.Contains("true") && p.AllowedValues.Contains("false")));

        // DMI: named fields + Find/Replace.
        var dmi = (IParameterizedModRecipe)Recipe("uefi.dmi-string-edit");
        foreach (string key in new[] { "BiosVendor", "BiosVersion", "BiosReleaseDate", "Manufacturer", "ProductName", "SystemVersion", "SerialNumber", "BoardManufacturer", "BoardProduct", "BoardSerial", "Find", "Replace" })
            Assert.True(dmi.Parameters.Any(p => p.Key == key), $"dmi parameter '{key}' missing");
        Assert.Equal("(unchanged)", dmi.Parameters.First(p => p.Key == "Manufacturer").DefaultValue);
        Assert.Equal("(none)", dmi.Parameters.First(p => p.Key == "Find").DefaultValue);

        // Logo swap: Slot + ReplaceLogo; ACPI: OemId/OemTableId/Signatures/Tables/IncludeCompressed.
        var logo = (IParameterizedModRecipe)Recipe("uefi.logo-swap");
        Assert.True(logo.Parameters.Any(p => p.Key == "Slot" && p.DefaultValue == "0"));
        Assert.True(logo.Parameters.Any(p => p.Key == "ReplaceLogo" && p.DefaultValue == "(none)"));

        var acpi = (IParameterizedModRecipe)Recipe("uefi.acpi-oem-ids");
        foreach (string key in new[] { "OemId", "OemTableId", "Signatures", "Tables", "IncludeCompressed" })
            Assert.True(acpi.Parameters.Any(p => p.Key == key), $"acpi parameter '{key}' missing");
        Assert.Equal("ALL", acpi.Parameters.First(p => p.Key == "Signatures").DefaultValue);
        Assert.True(acpi.Parameters.First(p => p.Key == "IncludeCompressed").AllowedValues!.Contains("true"));

        // vBIOS/GOP check is report-only (not parameterized).
        var vbios = Recipe("uefi.vbios-gop-check");
        Assert.False(vbios is IParameterizedModRecipe, "uefi.vbios-gop-check is report-only and exposes no parameters");
    }

    // ================================================================ 2. neutral image gates

    [Fact]
    public void NextMods_NeutralSyntheticFv_AllNotApplicable_AndNoPlan()
    {
        byte[] rom = BuildFv(0x1000); // bare FV header, no files, no markers
        var img = Fresh(rom, "neutral.rom");
        Assert.Null(img.Setup);

        foreach (string id in NextModsIds)
        {
            var r = Recipe(id);
            var prev = r.Preview(img);
            Assert.False(prev.IsApplicable, $"{id}: IsApplicable=true on neutral image — {prev.Summary}");
            Assert.True(!string.IsNullOrWhiteSpace(prev.Summary), $"{id}: empty Summary");

            if (r is IParameterizedModRecipe pr)
            {
                var defaults = pr.Parameters.ToDictionary(p => p.Key, p => p.DefaultValue);
                var prev2 = pr.Preview(img, defaults);
                Assert.False(prev2.IsApplicable, $"{id}: IsApplicable=true with default params on neutral image — {prev2.Summary}");
                Assert.True(!string.IsNullOrWhiteSpace(prev2.Summary), $"{id}: empty Summary with default params");
            }

            var plan = r is IParameterizedModRecipe pr2 ? pr2.BuildPlan(img, null) : r.BuildPlan(img);
            Assert.False(plan.Success, $"{id}: BuildPlan succeeded on neutral image");
        }
    }

    // ================================================================ 3. NVMe parameter fix

    [Fact]
    public void Nvme_ParameterPathPayload_PreviewReady_AndInjects()
    {
        byte[] rom = SyntheticUefiBuilder.BuildAmiAptioRom(out _, out _);
        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.nvme-dxe-inject");

        // no payload → not applicable, but the parameter is advertised with a clear instruction
        var bare = recipe.Preview(img, null);
        Assert.False(bare.IsApplicable);
        Assert.Contains("NvmExpressDxeBytes", bare.Summary);
        Assert.True(bare.Warnings.Any(w => w.Contains("No driver payload supplied")), string.Join(" | ", bare.Warnings));

        // missing file → refused naming the path
        var missing = recipe.Preview(img, new Dictionary<string, string> { ["NvmExpressDxeBytes"] = "C:/nope/NvmExpressDxe.ffs" });
        Assert.False(missing.IsApplicable);
        Assert.Contains("file not found", missing.Summary);

        // existing file + ModuleIsRawPe32=true → Ready, plan inserts
        byte[] fakePe32 = new byte[96];
        fakePe32[0] = (byte)'M'; fakePe32[1] = (byte)'Z';
        string path = TempFile(fakePe32);
        try
        {
            var prms = new Dictionary<string, string>
            {
                ["NvmExpressDxeBytes"] = path,
                ["ModuleIsRawPe32"] = "true",
            };
            var ok = recipe.Preview(img, prms);
            Assert.True(ok.IsApplicable, ok.Summary);
            Assert.Contains("Will inject NvmExpressDxe", ok.Summary);
            Assert.Contains("raw PE32 wrapped as DRIVER FFS", ok.Summary);
            Assert.True(ok.PlannedSteps.Any(s => s.Contains(UefiGuids.NvmExpressDxeGuid.ToString())), string.Join(" | ", ok.PlannedSteps));

            var res = recipe.BuildPlan(img, prms);
            Assert.True(res.Success, res.Error ?? res.Summary);
            Assert.Equal(1, res.Plan.Operations.Count);
            Assert.Equal(PatchOperationKind.InsertNode, res.Plan.Operations[0].Kind);

            var built = img.Rebuild(res.Plan);
            Assert.True(built.Success, built.Error);
            var after = Fresh(built.OutputBytes);
            Assert.True(NvmeDxeInjectRecipe.HasExistingNvmeDriver(after));
            Assert.False(recipe.Preview(after, prms).IsApplicable);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ================================================================ 4. DMI string edit (raw blob)

    [Fact]
    public void Dmi_RawBlob_Found_EditsSameLength_PadsWithSpaces_RefusesGrowth()
    {
        byte[] rom = BuildFv(0x3000, BuildRawFfsFile(DmiGuid, BuildAmiDmiBlob()));

        var prev = PreviewOf(rom, "uefi.dmi-string-edit");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found DMI blob", prev.Summary);
        Assert.Contains("4 SMBIOS structure(s)", prev.Summary);
        Assert.Contains("raw sec", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Type 0 fields") && s.Contains("American Megatrends Inc.")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Manufacturer='System manufacturer'") && s.Contains("(19 B)")), string.Join(" | ", prev.PlannedSteps));

        // named edit: shorter value is space-padded to the 19-byte field, no growth
        var editPrev = PreviewOf(rom, "uefi.dmi-string-edit", ("Manufacturer", "ACME Corp"));
        Assert.True(editPrev.IsApplicable, editPrev.Summary);
        Assert.Contains("'System manufacturer' -> 'ACME Corp'", editPrev.Summary);
        Assert.Contains("19 B in place, 10 B space pad", string.Join(" | ", editPrev.PlannedSteps));

        var img = Fresh(rom);
        var res = PlanOf(img, "uefi.dmi-string-edit", ("Manufacturer", "ACME Corp"));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(1, res.Plan.Operations.Count);
        var op = res.Plan.Operations[0];
        Assert.Equal(PatchOperationKind.OverwriteBytes, op.Kind);
        Assert.Equal(-1, op.TargetSectionOffset); // raw ROM overwrite
        Assert.Equal(19, op.NewBytes.Length);
        Assert.Equal("ACME Corp", Encoding.ASCII.GetString(op.NewBytes, 0, 9));
        for (int i = 9; i < 19; i++) Assert.Equal((byte)' ', op.NewBytes[i]);
        Assert.Equal(19, op.PreviousBytes.Length);

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification.Passed);
        byte[] outBytes = built.OutputBytes;
        Assert.True(outBytes.AsSpan().IndexOf("ACME Corp"u8) >= 0, "edited DMI string not found in rebuilt image");
        Assert.True(outBytes.AsSpan().IndexOf("System manufacturer"u8) < 0, "old DMI string still present");

        var after = Fresh(outBytes);
        // applying the same value again is a no-op ("nothing to change")
        var same = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(after,
            new Dictionary<string, string> { ["Manufacturer"] = "ACME Corp" });
        Assert.False(same.IsApplicable);
        Assert.Contains("nothing to change", same.Summary);

        // generic Find/Replace pair
        var frPrev = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(after,
            new Dictionary<string, string> { ["Find"] = "System Product Name", ["Replace"] = "Custom Board" });
        Assert.True(frPrev.IsApplicable, frPrev.Summary);
        Assert.Contains("Custom Board", frPrev.Summary);
        var frPlan = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).BuildPlan(after,
            new Dictionary<string, string> { ["Find"] = "System Product Name", ["Replace"] = "Custom Board" });
        Assert.True(frPlan.Success, frPlan.Error ?? frPlan.Summary);
        var frBuilt = after.Rebuild(frPlan.Plan);
        Assert.True(frBuilt.Success, frBuilt.Error);
        Assert.True(frBuilt.OutputBytes.AsSpan().IndexOf("Custom Board"u8) >= 0);
        Assert.True(frBuilt.OutputBytes.AsSpan().IndexOf("System Product Name"u8) < 0);

        // growth: 20 chars for a 19-byte field → refused naming the over-by amount and the growth rule
        var growPrev = PreviewOf(rom, "uefi.dmi-string-edit", ("Manufacturer", "ACME Corporation Ltd"));
        Assert.False(growPrev.IsApplicable);
        Assert.Contains("over by +1 B", growPrev.Summary);
        Assert.Contains("growth is refused", growPrev.Summary);
        Assert.Contains("at most 19 characters", growPrev.Summary);
        var growPlan = PlanOf(Fresh(rom), "uefi.dmi-string-edit", ("Manufacturer", "ACME Corporation Ltd"));
        Assert.False(growPlan.Success);
        Assert.Contains("growth is refused", growPlan.Error ?? "");

        // Find/Replace validation
        var half = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(after, new Dictionary<string, string> { ["Find"] = "System Product Name" });
        Assert.False(half.IsApplicable);
        Assert.Contains("Find and Replace must be supplied together", half.Summary);
        var notFound = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(after, new Dictionary<string, string> { ["Find"] = "No Such String", ["Replace"] = "X" });
        Assert.False(notFound.IsApplicable);
        Assert.Contains("was not found in any DMI/SMBIOS string", notFound.Summary);
    }

    // ================================================================ 5. DMI string edit (compressed LZMA section)

    [Fact]
    public void Dmi_CompressedLzmaBlob_RebuildsSection_AndKeepsPadInvariance()
    {
        byte[] blob = BuildAmiDmiBlob();
        var lz = Codecs.GetRequired(CodecId.Lzma).Encode(blob, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000 });
        Assert.True(lz.Success, lz.Error);
        byte[] ffs = BuildGuidedFfs(DmiGuid, UefiGuids.LzmaGuidBytes, lz.Data);
        byte[] rom = BuildFv(0x4000, ffs);

        var img = Fresh(rom);
        var prev = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(img, null);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found DMI blob", prev.Summary);
        Assert.Contains("GUID_DEFINED", prev.Summary);
        Assert.Contains("LZMA", prev.Summary);

        var res = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).BuildPlan(img,
            new Dictionary<string, string> { ["Manufacturer"] = "ACME Corp", ["BiosVersion"] = "3803" });
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(2, res.Plan.Operations.Count);
        Assert.True(res.Plan.Operations.All(o => o.TargetSectionOffset >= 0), "compressed DMI edit must target the owning section");
        Assert.True(res.Plan.Operations.All(o => o.Kind == PatchOperationKind.OverwriteBytes));

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error);
        Assert.True(built.Verification.Passed,
            string.Join(" | ", built.Verification.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));

        // Re-walk the rebuilt image and read the decoded DMI strings back.
        var w = new FfWalker(built.OutputBytes, Codecs);
        w.ScanImage();
        var file = w.Vols.SelectMany(v => v.Files).First(f => f.ParsedGuid == DmiGuid);
        Assert.Equal(1, file.Sections.Count);
        byte[]? dec = w.EnsureDecoded(file.Sections[0]);
        Assert.NotNull(dec);
        var st = SmbiosDmiParser.ParseStructureStream(dec!, 0x14, dec!.Length - 0x14);
        var t1 = st.First(s => s.Type == 1);
        var man = t1.Strings.First(e => e.FieldName == "Manufacturer");
        Assert.Equal(19, man.ByteLength);
        Assert.Equal("ACME Corp", man.Value.TrimEnd());
        var t0 = st.First(s => s.Type == 0);
        Assert.Equal("3803", t0.Strings.First(e => e.FieldName == "BiosVersion").Value.TrimEnd());

        // Rebuilt image still previews as a DMI blob (and the edit is now a no-op)
        var after = Fresh(built.OutputBytes);
        var again = ((IParameterizedModRecipe)Recipe("uefi.dmi-string-edit")).Preview(after,
            new Dictionary<string, string> { ["Manufacturer"] = "ACME Corp" });
        Assert.False(again.IsApplicable);
        Assert.Contains("nothing to change", again.Summary);
    }

    // ================================================================ 6. ACPI OEM IDs

    [Fact]
    public void AcpiOem_SyntheticRawTables_PatchesHeaderChecksum_AndFilters()
    {
        byte[] rom = BuildAcpiRom();

        var prev = PreviewOf(rom, "uefi.acpi-oem-ids");
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("Found 2 ACPI table(s) (2 raw", prev.Summary);
        Assert.Contains("SSDT", prev.Summary);
        Assert.Contains("DSDT", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);

        var prevEdit = PreviewOf(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"));
        Assert.True(prevEdit.IsApplicable, prevEdit.Summary);
        Assert.Contains("2 table(s) will be patched", prevEdit.Summary);
        Assert.Contains("OEM ID='ACME', OEM Table ID unchanged", prevEdit.Summary);
        Assert.Contains("checksum repaired", prevEdit.Summary);
        Assert.True(prevEdit.PlannedSteps.Any(s => s.Contains("'AcpiRe'/'OEM_RTD3' -> 'ACME'/'OEM_RTD3'")), string.Join(" | ", prevEdit.PlannedSteps));

        // Apply to all tables: checksum byte + OEMID bytes differ per table, OemTableId untouched.
        var after = ApplyAndReload(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"));
        var tables = AcpiTableParser.ScanTables(after.RawBytes);
        Assert.Equal(2, tables.Count);
        Assert.Equal("ACME", tables[0].OemId);
        Assert.Equal("OEM_RTD3", tables[0].OemTableId);
        Assert.True(tables[0].ChecksumValid, "table[0] checksum invalid after patch");
        Assert.Equal("ACME", tables[1].OemId);
        Assert.Equal("DSDT_TBL", tables[1].OemTableId);
        Assert.True(tables[1].ChecksumValid, "table[1] checksum invalid after patch");

        // Tables=1 + OemTableId only touches the DSDT row (OEM ID stays ALASKA).
        var tblOnly = ApplyAndReload(rom, "uefi.acpi-oem-ids", ("OemTableId", "ACME_TBL"), ("Tables", "1"));
        var t2 = AcpiTableParser.ScanTables(tblOnly.RawBytes);
        Assert.Equal(2, t2.Count);
        Assert.Equal("AcpiRe", t2[0].OemId);
        Assert.Equal("OEM_RTD3", t2[0].OemTableId);
        Assert.Equal("ALASKA", t2[1].OemId);
        Assert.Equal("ACME_TBL", t2[1].OemTableId);
        Assert.True(t2[1].ChecksumValid);

        // Signatures=SSDT → 1 edit; Tables=0-1 range → 2 edits; Tables=99 → refused.
        var sigPrev = PreviewOf(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"), ("Signatures", "SSDT"));
        Assert.True(sigPrev.IsApplicable, sigPrev.Summary);
        Assert.Contains("1 table(s) will be patched", sigPrev.Summary);
        var rangePrev = PreviewOf(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"), ("Tables", "0-1"));
        Assert.True(rangePrev.IsApplicable, rangePrev.Summary);
        Assert.Contains("2 table(s) will be patched", rangePrev.Summary);
        var nonePrev = PreviewOf(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"), ("Tables", "99"));
        Assert.False(nonePrev.IsApplicable);
        Assert.Contains("no ACPI tables matched the selector", nonePrev.Summary);
        var sigNone = PreviewOf(rom, "uefi.acpi-oem-ids", ("OemId", "ACME"), ("Signatures", "FACP"));
        Assert.False(sigNone.IsApplicable);
        Assert.Contains("no ACPI tables matched the selector", sigNone.Summary);
    }

    [Fact]
    public void AcpiOem_RejectsBadIdsAndSelectors_AndRequiresAChange()
    {
        byte[] rom = BuildAcpiRom();
        var img = Fresh(rom);
        var recipe = (IParameterizedModRecipe)Recipe("uefi.acpi-oem-ids");

        var tooLongId = recipe.Preview(img, new Dictionary<string, string> { ["OemId"] = "TOOLONG" });
        Assert.False(tooLongId.IsApplicable);
        Assert.Contains("OemId 'TOOLONG' is invalid", tooLongId.Summary);

        var tooLongTbl = recipe.Preview(img, new Dictionary<string, string> { ["OemTableId"] = "NINE_CHAR" });
        Assert.False(tooLongTbl.IsApplicable);
        Assert.Contains("OemTableId 'NINE_CHAR' is invalid", tooLongTbl.Summary);

        var badSig = recipe.Preview(img, new Dictionary<string, string> { ["OemId"] = "ACME", ["Signatures"] = "TOOLONG" });
        Assert.False(badSig.IsApplicable);
        Assert.Contains("Signatures selector", badSig.Summary);

        var badIdx = recipe.Preview(img, new Dictionary<string, string> { ["OemId"] = "ACME", ["Tables"] = "abc" });
        Assert.False(badIdx.IsApplicable);
        Assert.Contains("Tables selector", badIdx.Summary);

        var noChange = recipe.BuildPlan(img, null);
        Assert.False(noChange.Success);
        Assert.Contains("No ACPI OEM ID change requested", noChange.Error ?? "");

        // Value equal to current OEM ID → nothing to change.
        var same = recipe.Preview(img, new Dictionary<string, string> { ["OemId"] = "AcpiRe", ["Signatures"] = "SSDT" });
        Assert.False(same.IsApplicable);
        Assert.Contains("already carry the requested OEM ID", same.Summary);
    }

    // ================================================================ 7. Logo swap

    [Fact]
    public void LogoSwap_SyntheticGallery_ListsSlots_SwapsAndRefusesOversize()
    {
        byte[] rom = SyntheticUefiBuilder.BuildGalleryImageRom();
        var img = Fresh(rom, "gallery.rom");
        var recipe = (IParameterizedModRecipe)Recipe("uefi.logo-swap");

        var prev = recipe.Preview(img, null);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("tagged boot logo", prev.Summary);
        Assert.Contains("slot [0]", prev.Summary);
        Assert.Contains("Budget=", string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.StartsWith("Slot [ 0]")), string.Join(" | ", prev.PlannedSteps));

        var badSlot = recipe.Preview(img, new Dictionary<string, string> { ["Slot"] = "99" });
        Assert.False(badSlot.IsApplicable);
        Assert.Contains("out of range", badSlot.Summary);

        var noPayload = recipe.Preview(img, new Dictionary<string, string> { ["Slot"] = "0" });
        Assert.True(noPayload.IsApplicable, noPayload.Summary);
        Assert.Contains("Supply ReplaceLogo", noPayload.Summary);

        var planNoPayload = recipe.BuildPlan(img, null);
        Assert.False(planNoPayload.Success);
        Assert.Contains("ReplaceLogo must be provided", planNoPayload.Error ?? "");

        // Oversize refusal honours the slot byte budget with the same message text as the slot engine.
        var slots = new UefiImageSlotEngine(Codecs).Scan(img);
        Assert.True(slots.Count >= 1);
        int budget = slots[0].ByteBudget;
        string oversizePath = TempFile(new byte[budget + 1]);
        string smallPath = TempFile(SyntheticUefiBuilder.MakeMinimalJpeg(64, 32, extraPayloadBytes: 16));
        try
        {
            var overPrev = recipe.Preview(img, new Dictionary<string, string> { ["Slot"] = "0", ["ReplaceLogo"] = oversizePath });
            Assert.False(overPrev.IsApplicable);
            Assert.Contains($"exceeds budget ({budget:N0} B)", overPrev.Summary.Replace(",", ","));
            Assert.Contains("no IImageRasterizer is configured to re-encode as JPEG", overPrev.Summary);
            var overPlan = recipe.BuildPlan(img, new Dictionary<string, string> { ["Slot"] = "0", ["ReplaceLogo"] = oversizePath });
            Assert.False(overPlan.Success);
            Assert.Contains("exceeds budget", overPlan.Error ?? "");

            var smallPrev = recipe.Preview(img, new Dictionary<string, string> { ["Slot"] = "0", ["ReplaceLogo"] = smallPath });
            Assert.True(smallPrev.IsApplicable, smallPrev.Summary);
            Assert.Contains("will swap slot [0]", smallPrev.Summary);

            var smallPlan = recipe.BuildPlan(img, new Dictionary<string, string> { ["Slot"] = "0", ["ReplaceLogo"] = smallPath });
            Assert.True(smallPlan.Success, smallPlan.Error ?? smallPlan.Summary);
            Assert.Equal(1, smallPlan.Plan.Operations.Count);
            var built = img.Rebuild(smallPlan.Plan);
            Assert.True(built.Success, built.Error);
            Assert.True(built.Verification.Passed,
                string.Join(" | ", built.Verification.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
            Assert.False(built.OutputBytes.AsSpan().SequenceEqual(rom), "logo swap produced no byte change");
        }
        finally
        {
            File.Delete(oversizePath);
            File.Delete(smallPath);
        }
    }

    // ================================================================ 8. vBIOS / GOP check (report-only)

    [Fact]
    public void VbiosGopCheck_SyntheticVgaOptionRom_ReportsOnly_WithEmptyPlan()
    {
        byte[] rom = BuildVbiosRom(classCode: 0x030000); // VGA-class display controller
        var img = Fresh(rom, "vbios.rom");
        var recipe = Recipe("uefi.vbios-gop-check");

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Contains("1 option ROM(s) (1 VGA-class 0x03)", prev.Summary);
        Assert.Contains("GopDriver=1", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("8086:0412") && s.Contains("[VGA]")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("GOP marker scan")), string.Join(" | ", prev.PlannedSteps));
        Assert.True(prev.Warnings.Any(w => w.Contains("never modifies the image")), string.Join(" | ", prev.Warnings));

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.True(res.Plan.IsEmpty, "report-only recipe must return an empty plan");
        Assert.Contains("Report-only", res.Summary);

        // Non-VGA option ROM (network class) still reported, but no VGA-class warning.
        byte[] netRom = BuildVbiosRom(classCode: 0x020000);
        var netPrev = PreviewOf(netRom, "uefi.vbios-gop-check");
        Assert.True(netPrev.IsApplicable, netPrev.Summary);
        Assert.Contains("0 VGA-class 0x03", netPrev.Summary);
        Assert.True(netPrev.Warnings.Any(w => w.Contains("No VGA-class (0x03) option ROM found")), string.Join(" | ", netPrev.Warnings));
    }
}
