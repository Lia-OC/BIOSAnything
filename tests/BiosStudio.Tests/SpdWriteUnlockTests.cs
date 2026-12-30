using System.Buffers.Binary;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Hii;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Tests for uefi.spd-write-unlock: SetupOption path (Aptio V stock "SPD Write Disable" / "DRAM SPD Write"
/// default rewrite incl. hidden twins sharing the var byte, inverted ASUS values, already-open no-op) and
/// PeimPatch path (Aptio IV SmBusPei 6A 18 -> 6A 08 and PchSmbusArpDisabled 6A 10 -> 6A 00 immediate
/// patches, multi-copy / single-site / compressed-inner-FV handling, ambiguous-pattern refusal), plus
/// Mode/SetDefault parameter contract, idempotence, and real-fixture checks.
/// </summary>
public sealed class SpdWriteUnlockTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    private static readonly Guid FormSetGuid = new("7B59104A-C00D-4158-87FF-F04D6396A915");
    private static readonly Guid SetupVarGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");
    private static readonly Guid PchSetupVarGuid = new("A0B1C2D3-E4F5-4678-9ABC-DEF012345678");
    private static readonly Guid OcmrVarGuid = new("C05FBA7D-1A2B-4C3D-8E4F-5A6B7C8D9E0F");
    private static readonly Guid DummyFileGuid = new("11112222-3333-4444-5555-666677778888");

    // ================================================================ synthetic Setup IFR builder

    private sealed class IfrBuilder
    {
        private readonly MemoryStream _ms = new();

        public void Op(byte code, bool scope, params byte[] data)
        {
            int len = 2 + data.Length;
            _ms.WriteByte(code);
            _ms.WriteByte((byte)(len | (scope ? 0x80 : 0)));
            _ms.Write(data, 0, data.Length);
        }

        public void FormSet(Guid fsGuid, ushort titleSid, ushort helpSid)
        {
            var d = new byte[20];
            fsGuid.TryWriteBytes(d.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16, 2), titleSid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(18, 2), helpSid);
            Op(0x0E, true, d);
        }

        public void VarStore(Guid guid, ushort vsid, ushort size, string name)
        {
            byte[] nm = Encoding.ASCII.GetBytes(name + "\0");
            var d = new byte[20 + nm.Length];
            guid.TryWriteBytes(d.AsSpan(0, 16));
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(16, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(18, 2), size);
            Buffer.BlockCopy(nm, 0, d, 20, nm.Length);
            Op(0x24, false, d);
        }

        public void Form(ushort formId, ushort titleSid)
        {
            var d = new byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), formId);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), titleSid);
            Op(0x01, true, d);
        }

        public void OneOf(ushort psid, ushort hsid, ushort qid, ushort vsid, ushort varOff,
            IReadOnlyList<(ushort StringId, byte Value, bool IsDefault)> options, long defaultVal)
        {
            var d = new byte[15];
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0, 2), psid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), hsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(4, 2), qid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6, 2), vsid);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), varOff);
            d[11] = 0; // size = 1 byte
            d[12] = 0; d[13] = 1; d[14] = 0; // min 0 / max 1
            Op(0x05, true, d);
            foreach (var o in options)
            {
                byte flags = o.IsDefault ? (byte)0x30 : (byte)0x00; // 0x10 optimal + 0x20 failsafe
                Op(0x09, false, new byte[] { (byte)o.StringId, (byte)(o.StringId >> 8), flags, 0x00, o.Value });
            }
            Op(0x5B, false, new byte[] { 0x00, 0x00, 0x00, (byte)defaultVal }); // Default(id 0, U8)
            Op(0x29, false);
        }

        public byte[] ToPackage()
        {
            byte[] body = _ms.ToArray();
            var pkg = new byte[4 + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(pkg.AsSpan(0, 4), (0x02u << 24) | (uint)pkg.Length);
            Buffer.BlockCopy(body, 0, pkg, 4, body.Length);
            return pkg;
        }
    }

    private sealed class QSpec
    {
        public required string Name { get; init; }
        public required string VarStore { get; init; }
        public Guid VarStoreGuid { get; init; } = SetupVarGuid;
        public ushort VarOffset { get; init; }
        public ushort Qid { get; init; }
        public bool Hidden { get; init; }
        public required (string Text, byte Value, bool IsDefault)[] Options { get; init; }
    }

    private sealed class SetupFixture
    {
        public required UefiSetupModel Model { get; init; }
        public UefiSetupModel RebuildModelFromSnapshot()
        {
            byte[] blob = Model.GetSetupBlobSnapshot();
            return BuildModelFromBlob(blob, _pkgLen, _stringMap);
        }
        public int _pkgLen;
        public Dictionary<ushort, string> _stringMap = new();

        internal UefiSetupModel BuildModelFromBlob(byte[] blob, int pkgLen, Dictionary<ushort, string> map)
        {
            var fr = new FormPackageRec
            {
                Offset = 0,
                Length = pkgLen,
                Ops = IfrOps.ParseOperations(blob, 4, pkgLen),
            };
            foreach (var op in fr.Ops) IfrParsers.TryParseFields(blob, op);
            var sp = new StringPackageRec { Offset = 0, Length = 0, Language = "en-US", Map = map };
            return new UefiSetupModel(
                FirmwareFamily.UefiAmiAptio, "synthetic spd setup",
                blob, -1, 0, null,
                new List<StringPackageRec> { sp },
                new List<FormPackageRec> { fr });
        }
    }

    private static SetupFixture BuildSetup(IReadOnlyList<QSpec> specs, ushort formId = 0x2710)
    {
        var strings = new Dictionary<ushort, string> { [1] = "Advanced", [2] = "Help" };
        ushort NextSid(string s) { ushort id = (ushort)(strings.Count + 1); while (strings.ContainsKey(id)) id++; strings[id] = s; return id; }

        var varStores = new List<(string Name, Guid Guid)>();
        foreach (var s in specs)
            if (!varStores.Any(v => v.Name.Equals(s.VarStore, StringComparison.OrdinalIgnoreCase)))
                varStores.Add((s.VarStore, s.VarStoreGuid));
        ushort VsId(string name) => (ushort)(varStores.FindIndex(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) + 1);

        var b = new IfrBuilder();
        b.FormSet(FormSetGuid, 1, 2);
        for (int i = 0; i < varStores.Count; i++) b.VarStore(varStores[i].Guid, (ushort)(i + 1), 0x400, varStores[i].Name);
        b.Form(formId, 1);

        foreach (var s in specs)
        {
            ushort psid = NextSid(s.Name);
            ushort hsid = NextSid("Option help");
            var opts = new List<(ushort, byte, bool)>();
            byte defVal = 0;
            foreach (var (text, value, isDefault) in s.Options)
            {
                ushort sid = NextSid(text);
                opts.Add((sid, value, isDefault));
                if (isDefault) defVal = value;
            }
            if (s.Hidden)
            {
                b.Op(0x0A, true);   // SuppressIf
                b.Op(0x46, false);  // True
            }
            b.OneOf(psid, hsid, s.Qid, VsId(s.VarStore), s.VarOffset, opts, defVal);
            if (s.Hidden) b.Op(0x29, false); // End SuppressIf
        }
        b.Op(0x29, false); // End Form
        b.Op(0x29, false); // End FormSet

        byte[] pkg = b.ToPackage();
        var fr = new FormPackageRec
        {
            Offset = 0,
            Length = pkg.Length,
            Ops = IfrOps.ParseOperations(pkg, 4, pkg.Length),
        };
        foreach (var op in fr.Ops) IfrParsers.TryParseFields(pkg, op);
        var sp = new StringPackageRec { Offset = 0, Length = 0, Language = "en-US", Map = strings };
        var model = new UefiSetupModel(
            FirmwareFamily.UefiAmiAptio, "synthetic spd setup",
            pkg, -1, 0, null,
            new List<StringPackageRec> { sp },
            new List<FormPackageRec> { fr });
        return new SetupFixture { Model = model, _pkgLen = pkg.Length, _stringMap = strings };
    }

    private static QSpec AsusDramSpdWrite() => new()
    {
        Name = "DRAM SPD Write",
        VarStore = "Setup",
        VarStoreGuid = SetupVarGuid,
        VarOffset = 0xEC0,
        Qid = 0x0172,
        Options = [("Disabled", 1, true), ("Enabled", 0, false)],
    };

    private static QSpec AsusHiddenTwin() => new()
    {
        Name = "SPD Write Disable",
        VarStore = "Setup",
        VarStoreGuid = SetupVarGuid,
        VarOffset = 0xEC0,
        Qid = 0x04A6,
        Hidden = true,
        Options = [("TRUE", 1, true), ("FALSE", 0, false)],
    };

    private sealed class StubImage : IFirmwareImage
    {
        public string SourceName => "synthetic-spd.rom";
        public FirmwareFamily Family { get; init; } = FirmwareFamily.UefiAmiAptio;
        public byte[] RawBytes { get; init; } = Array.Empty<byte>();
        public ContainerInfo Container { get; init; } = new();
        public FirmwareNode RootNode => null!;
        public IReadOnlyList<FlashRegion> Regions => Array.Empty<FlashRegion>();
        public IReadOnlyList<string> Warnings => Array.Empty<string>();
        public ISetupModel? Setup { get; init; }
        public SecurityReport? Security => null;
        public byte[]? ReadNodePayload(FirmwareNode node, bool decompressed = true) => null;
        public BuildResult Rebuild(FirmwarePatchPlan plan) => throw new NotSupportedException();
    }

    private static StubImage SetupImage(SetupFixture fx) => new() { Setup = fx.Model, RawBytes = new byte[0x200] };

    // ================================================================ synthetic PEIM FV builders

    private static byte[] ModuleBodySmBus(bool withSite)
    {
        var ms = new MemoryStream();
        ms.Write(Enumerable.Repeat((byte)0x90, 32).ToArray());
        if (withSite)
            ms.Write(new byte[] { 0x6A, 0x18, 0x53, 0xBF, 0x40, 0xB0, 0x0F, 0xF8, 0x57, 0xE8, 0x2E, 0x01, 0x00, 0x00 });
        else
            ms.Write(new byte[] { 0x6A, 0x08, 0x53, 0xBF, 0x40, 0xB0, 0x0F, 0xF8, 0x57, 0xE8, 0x2E, 0x01, 0x00, 0x00 });
        ms.Write(Enumerable.Repeat((byte)0xCC, 48).ToArray());
        return ms.ToArray();
    }

    private static byte[] ModuleBodyArp(bool withSite)
    {
        var ms = new MemoryStream();
        ms.Write(Enumerable.Repeat((byte)0x90, 24).ToArray());
        if (withSite)
            ms.Write(new byte[] { 0x6A, 0x10, 0x57, 0xE8, 0x45, 0x00, 0x00, 0x00, 0x6A, 0x08, 0x57, 0xE8, 0x10, 0x00, 0x00, 0x00 });
        else
            ms.Write(new byte[] { 0x6A, 0x08, 0x57, 0xE8, 0x45, 0x00, 0x00, 0x00 });
        ms.Write(Enumerable.Repeat((byte)0xCC, 48).ToArray());
        return ms.ToArray();
    }

    private static byte[] FfsModule(Guid guid, byte[] body, string? uiName = null) =>
        FfRebuilder.BuildFfsFile(guid, 0x06, body, 0x10, uiName, depex: null, useDataChecksum: true);

    private static byte[] BuildFv(int fvLen, params byte[][] files)
    {
        byte[] fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 0x48); // zero vector + header fields (ext-header offset at 0x34 must be 0)
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Array.Clear(fv, 0x40, 8); // block-map terminator (0, 0)
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        int p = 0x48;
        foreach (var f in files)
        {
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static UefiFirmwareImage Load(byte[] rom) =>
        (UefiFirmwareImage)Engine.Load(rom, "synthetic-spd.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

    private static byte[] LzmaFramed(byte[] plain)
    {
        var enc = Codecs.GetRequired(CodecId.Lzma).Encode(plain, new CodecOptions { LzmaProps = 0x5D, DictionarySize = 0x10000, WriteEndMark = false });
        Assert.True(enc.Success, enc.Error);
        return enc.Data;
    }

    /// <summary>FFS file whose single GUID_DEFINED [LZMA] section decodes to <paramref name="innerFv"/>.</summary>
    private static byte[] CompressedInnerFvFile(byte[] innerFv)
    {
        byte[] framed = LzmaFramed(innerFv);
        var payload = new byte[20 + framed.Length];
        Buffer.BlockCopy(UefiGuids.LzmaGuidBytes, 0, payload, 0, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(18, 2), 0x01);
        Buffer.BlockCopy(framed, 0, payload, 20, framed.Length);
        return FfRebuilder.BuildFfsFile(DummyFileGuid, 0x07, payload, 0x02, uiName: null, depex: null, useDataChecksum: false);
    }

    // ================================================================ setup path tests

    [Fact]
    public void Setup_AsusDramSpdWriteVisibleAndHiddenTwin_EditsBothDefaults_AndIsIdempotent()
    {
        var fx = BuildSetup([AsusDramSpdWrite(), AsusHiddenTwin()]);
        var img = SetupImage(fx);
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.RiskLevel == SecuritySeverity.Warning, "SetupOption risk is Warning");
        Assert.True(preview.Summary.Contains("SetupOption"), preview.Summary);
        Assert.True(preview.Summary.Contains("1 Setup byte(s)") && preview.Summary.Contains("2 question default(s)"), preview.Summary);
        Assert.True(preview.Summary.Contains("Disabled -> Enabled"), preview.Summary);
        Assert.True(preview.PlannedSteps.Count == 2, $"expected 2 steps, got {preview.PlannedSteps.Count}");
        Assert.True(preview.PlannedSteps.Any(s => s.Contains("hidden twin")), "hidden twin step present");
        Assert.True(preview.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0xEC0")), "runtime command exported");
        Assert.True(preview.Warnings.Any(w => w.Contains("SPD EEPROM")), "SPD corruption warning present");
        Assert.True(preview.Warnings.Any(w => w.Contains("HOSTC bit 4")), "HOSTC verification warning present");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(!res.Plan.IsEmpty, "plan has operations");
        Assert.True(res.Plan.Operations.Any(o => o.Description.StartsWith("Setup IFR/String edits")), "Setup blob edit op present");
        Assert.True(res.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0xEC0")));

        foreach (var q in fx.Model.AllQuestions.Where(q => q.Name.Contains("SPD Write")))
            Assert.True(q.OptimalDefault == 0, $"question '{q.Name}' optimal default should be 0 (open), got {q.OptimalDefault}");
        Assert.True(fx.Model.AllQuestions.First(q => q.Name == "DRAM SPD Write").FailsafeDefault == 0, "visible failsafe default -> 0");
        Assert.True(fx.Model.AllQuestions.First(q => q.Name == "SPD Write Disable").FailsafeDefault == 0, "hidden failsafe default -> 0");

        // Re-preview on the mutated model and on a fresh model parsed from the edited blob: no-op.
        var preview2 = recipe.Preview(img);
        Assert.False(preview2.IsApplicable, "re-preview must be a no-op");
        Assert.True(preview2.Summary.Contains("already open") && preview2.Summary.Contains("nothing to change"), preview2.Summary);
        var res2 = recipe.BuildPlan(img);
        Assert.False(res2.Success, "re-apply must be a no-op");
        Assert.True((res2.Error ?? "").Contains("nothing to change"), res2.Error ?? "");

        var rebuiltModel = fx.RebuildModelFromSnapshot();
        var imgFresh = new StubImage { Setup = rebuiltModel, RawBytes = new byte[0x200] };
        var preview3 = recipe.Preview(imgFresh);
        Assert.False(preview3.IsApplicable, "fresh model from edited blob must be a no-op: " + preview3.Summary);
        Assert.True(preview3.Summary.Contains("already open"), preview3.Summary);
    }

    [Fact]
    public void Setup_AlreadyOpen_IsNoOp_AndDoesNotTouchHiddenTwinInOtherVarStore()
    {
        // MSI MPG Z790 EDGE layout: visible PchSetup+0x73B already FALSE; hidden twin lives in a different
        // varstore (Setup+0xF28, Auto=2 default) and must not be edited.
        var fx = BuildSetup(
        [
            new QSpec
            {
                Name = "SPD Write Disable", VarStore = "PchSetup", VarStoreGuid = PchSetupVarGuid,
                VarOffset = 0x73B, Qid = 0x0A61,
                Options = [("TRUE", 1, false), ("FALSE", 0, true)],
            },
            new QSpec
            {
                Name = "SPD Write Disable", VarStore = "Setup", VarStoreGuid = SetupVarGuid,
                VarOffset = 0xF28, Qid = 0x1258, Hidden = true,
                Options = [("Auto", 2, true), ("TRUE", 1, false), ("FALSE", 0, false)],
            },
        ]);
        var img = SetupImage(fx);
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.False(preview.IsApplicable, "visible option already open -> no-op: " + preview.Summary);
        Assert.True(preview.Summary.Contains("already open") && preview.Summary.Contains("nothing to change"), preview.Summary);

        var res = recipe.BuildPlan(img);
        Assert.False(res.Success);
        Assert.True((res.Error ?? "").Contains("nothing to change"), res.Error ?? "");
        Assert.True(fx.Model.AllQuestions.First(q => q.QuestionId == 0x1258).OptimalDefault == 2, "hidden other-varstore twin untouched");
    }

    [Fact]
    public void Setup_InvertedAsusValues_ResolvesOpenByLabel_EnabledIsOne()
    {
        // ASUS Rampage V Edition 10: 'DRAM SPD Write' Disabled=0x0 (default), Enabled=0x1 (open value = 1).
        var fx = BuildSetup(
        [
            new QSpec
            {
                Name = "DRAM SPD Write", VarStore = "VARSTORE_OCMR_SETTINGS_NAME", VarStoreGuid = OcmrVarGuid,
                VarOffset = 0x19EF, Qid = 0x013A,
                Options = [("Disabled", 0, true), ("Enabled", 1, false)],
            },
        ]);
        var img = SetupImage(fx);
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.Summary.Contains("Disabled -> Enabled"), preview.Summary);
        Assert.True(preview.PlannedSteps.Any(s => s.Contains("-> 1 (Enabled)")), string.Join(" | ", preview.PlannedSteps));
        Assert.True(preview.RuntimeCommands.Any(c => c.Contains("VARSTORE_OCMR_SETTINGS_NAME:0x19EF") && c.Contains("0x1")), "runtime command targets value 1");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(fx.Model.AllQuestions.First().OptimalDefault == 1, "default set to Enabled = 1");
    }

    [Fact]
    public void Setup_SetDefaultNo_LeavesDefaultsUnchanged_ExportsRuntimeCommandOnly()
    {
        var fx = BuildSetup([AsusDramSpdWrite(), AsusHiddenTwin()]);
        var img = SetupImage(fx);
        var recipe = new SpdWriteUnlockRecipe();
        var pars = new Dictionary<string, string> { ["SetDefault"] = "No" };

        var preview = recipe.Preview(img, pars);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.Summary.Contains("SetDefault=No"), preview.Summary);
        Assert.True(preview.PlannedSteps.Any(s => s.Contains("Leave ROM default")), "step says defaults left unchanged");
        Assert.True(preview.Warnings.Any(w => w.Contains("SetDefault=No")), "SetDefault=No warning");
        Assert.True(preview.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0xEC0")));

        var res = recipe.BuildPlan(img, pars);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.IsEmpty, "no ROM edits with SetDefault=No");
        Assert.True(res.RuntimeCommands.Any(c => c.Contains("setup_var_cv Setup:0xEC0")));
        Assert.True(fx.Model.AllQuestions.First(q => q.Name == "DRAM SPD Write").OptimalDefault == 1, "default untouched");
    }

    [Fact]
    public void Mode_Validation_RejectsUnknownValue_AndModeSelectionRespectsPath()
    {
        var recipe = new SpdWriteUnlockRecipe();
        var fx = BuildSetup([AsusDramSpdWrite()]);
        var img = SetupImage(fx);

        var bad = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "Applyy" });
        Assert.False(bad.IsApplicable);
        Assert.True(bad.Summary.Contains("invalid value") && bad.Summary.Contains("Auto | SetupOption | PeimPatch"), bad.Summary);
        var badPlan = recipe.BuildPlan(img, new Dictionary<string, string> { ["Mode"] = "Applyy" });
        Assert.False(badPlan.Success);
        Assert.True((badPlan.Error ?? "").Contains("invalid value"), badPlan.Error ?? "");

        // SetupOption on a setup-only image is fine; PeimPatch on the same image finds no modules.
        Assert.True(recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "SetupOption" }).IsApplicable, "SetupOption path chosen");
        var peim = recipe.Preview(img, new Dictionary<string, string> { ["Mode"] = "PeimPatch" });
        Assert.False(peim.IsApplicable, "PeimPatch must not fall back to SetupOption");
        Assert.True(peim.Summary.Contains("does not set SPD_WD"), peim.Summary);

        // Parameter contract metadata.
        Assert.True(recipe.Parameters.Count == 2, "two parameters declared");
        Assert.True(recipe.Parameters[0].Key == "Mode" && recipe.Parameters[0].DefaultValue == "Auto", "Mode parameter defaults to Auto");
        Assert.True(recipe.Parameters[0].AllowedValues != null && recipe.Parameters[0].AllowedValues!.SequenceEqual(new[] { "Auto", "SetupOption", "PeimPatch" }),
            "Mode allowed values");
        Assert.True(recipe.Parameters[1].Key == "SetDefault" && recipe.Parameters[1].DefaultValue == "Yes", "SetDefault defaults to Yes");
        Assert.True(recipe.Id == "uefi.spd-write-unlock", "id");
        Assert.True(recipe.Name.Length <= 90, "Name <= 90 chars");
    }

    // ================================================================ peim path tests

    [Fact]
    public void Peim_TwoSites_TwoCopies_PlansAllBytesAndChecksums_AndAppliesCleanly()
    {
        byte[] sm = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(true), "SmBusPei");
        byte[] arp = FfsModule(SpdWriteUnlockRecipe.PchSmbusArpDisabledGuid, ModuleBodyArp(true), "PchSmbusArpDisabled");
        byte[] rom = BuildFv(0x8000, sm, arp, sm, arp);
        var img = Load(rom);
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.RiskLevel == SecuritySeverity.Danger, "PeimPatch is Danger-tier");
        Assert.True(preview.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x2"), preview.Summary);
        Assert.True(preview.Summary.Contains("PchSmbusArpDisabled 6A 10 -> 6A 00 x2"), preview.Summary);
        Assert.True(preview.Summary.Contains("4 byte(s) patched"), preview.Summary);
        Assert.True(preview.PlannedSteps.Count == 4, $"expected 4 steps, got {preview.PlannedSteps.Count}");
        Assert.True(preview.Warnings.Any(w => w.Contains("SPD EEPROM")), "SPD risk warning");
        Assert.True(preview.Warnings.Any(w => w.Contains("Permanent code patch")), "permanent patch warning");
        Assert.True(preview.Warnings.Any(w => w.Contains("All module copies")), "multi-copy warning");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.Operations.Count == 8, $"4 patch bytes + 4 FFS data checksums = 8 ops, got {res.Plan.Operations.Count}");
        Assert.True(res.Plan.Operations.All(o => o.Kind == PatchOperationKind.OverwriteBytes), "all ops OverwriteBytes");
        Assert.True(res.Plan.Operations.All(o => o.TargetSectionOffset == -1), "raw outer FV offsets");

        var build = FfRebuilder.ApplyPlan(rom, res.Plan, Codecs);
        Assert.True(build.Success, build.Error ?? "ApplyPlan failed");
        Assert.True(build.Verification.Passed, "post-write verification should pass");

        // Patterns are gone, patched shapes are present (both copies).
        Assert.True(Contains(rom, new byte[] { 0x6A, 0x18, 0x53, 0xBF }), "stock SmBusPei site present before apply");
        Assert.False(Contains(build.OutputBytes, new byte[] { 0x6A, 0x18, 0x53, 0xBF }), "SmBusPei 6A 18 site must be patched");
        Assert.False(Contains(build.OutputBytes, new byte[] { 0x6A, 0x10, 0x57, 0xE8 }), "ArpDisabled 6A 10 site must be patched");
        Assert.True(CountOf(build.OutputBytes, new byte[] { 0x6A, 0x08, 0x53, 0xBF }) >= 2, "patched SmBusPei 6A 08 shape present");
        Assert.True(CountOf(build.OutputBytes, new byte[] { 0x6A, 0x00, 0x57, 0xE8 }) >= 2, "patched ArpDisabled 6A 00 shape present");

        // Idempotence: the patched image reports nothing to change.
        var img2 = Load(build.OutputBytes);
        var preview2 = recipe.Preview(img2);
        Assert.False(preview2.IsApplicable, "re-preview after apply must be a no-op: " + preview2.Summary);
        Assert.True(preview2.Summary.Contains("does not set SPD_WD") && preview2.Summary.Contains("nothing to change"), preview2.Summary);
        var res2 = recipe.BuildPlan(img2);
        Assert.False(res2.Success);
        Assert.True((res2.Error ?? "").Contains("nothing to change"), res2.Error ?? "");
    }

    [Fact]
    public void Peim_EightSeriesSingleSite_AndSevenSeriesNone()
    {
        var recipe = new SpdWriteUnlockRecipe();

        byte[] sm = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(true), "SmBusPei");
        byte[] arp = FfsModule(SpdWriteUnlockRecipe.PchSmbusArpDisabledGuid, ModuleBodyArp(false), "PchSmbusArpDisabled");
        var img8 = Load(BuildFv(0x8000, sm, arp, sm, arp));
        var p8 = recipe.Preview(img8);
        Assert.True(p8.IsApplicable, p8.Summary);
        Assert.True(p8.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x2") && p8.Summary.Contains("PchSmbusArpDisabled 6A 10 -> 6A 00 x0"), p8.Summary);
        Assert.True(p8.Summary.Contains("2 byte(s) patched"), p8.Summary);
        Assert.True(p8.Warnings.Any(w => w.Contains("8-series layout")), "8-series site note");
        var r8 = recipe.BuildPlan(img8);
        Assert.True(r8.Success, r8.Error ?? "8-series BuildPlan");
        Assert.True(r8.Plan.Operations.Count == 4, $"2 patch bytes + 2 checksum ops = 4, got {r8.Plan.Operations.Count}");

        // 7-series stock: SmBusPei pushes 0x08 only, ArpDisabled pushes 0x08 only -> nothing sets SPD_WD.
        byte[] sm7 = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(false), "SmBusPei");
        byte[] arp7 = FfsModule(SpdWriteUnlockRecipe.PchSmbusArpDisabledGuid, ModuleBodyArp(false), "PchSmbusArpDisabled");
        var img7 = Load(BuildFv(0x8000, sm7, arp7, sm7, arp7));
        var p7 = recipe.Preview(img7);
        Assert.False(p7.IsApplicable, "7-series must be N/A: " + p7.Summary);
        Assert.True(p7.Summary.Contains("does not set SPD_WD"), p7.Summary);
        Assert.False(recipe.BuildPlan(img7).Success, "7-series BuildPlan must refuse");
    }

    [Fact]
    public void Peim_AmbiguousOrPartialPatterns_Refused()
    {
        var recipe = new SpdWriteUnlockRecipe();

        // Two SPD_WD set-sites inside one module copy -> hard block.
        var two = new MemoryStream();
        two.Write(Enumerable.Repeat((byte)0x90, 16).ToArray());
        two.Write(new byte[] { 0x6A, 0x18, 0x53, 0xBF, 0x40, 0xB0, 0x0F, 0xF8, 0x57, 0xE8, 0x01, 0x02, 0x03, 0x04 });
        two.Write(new byte[] { 0x6A, 0x18, 0x53, 0xBF, 0x00, 0xB0, 0x0F, 0xE0, 0x57, 0xE8, 0x11, 0x12, 0x13, 0x14 });
        byte[] smDup = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, two.ToArray(), "SmBusPei");
        var imgDup = Load(BuildFv(0x4000, smDup));
        var pDup = recipe.Preview(imgDup);
        Assert.False(pDup.IsApplicable, "ambiguous 2-hit module must be refused");
        Assert.True(pDup.Summary.Contains("2 matching SPD_WD set-sites") && pDup.Summary.Contains("refusing"), pDup.Summary);
        Assert.False(recipe.BuildPlan(imgDup).Success, "ambiguous pattern BuildPlan refuses");

        // Pattern in only one of two copies -> partial patch refused.
        byte[] smHit = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(true), "SmBusPei");
        byte[] smNo = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(false), "SmBusPei");
        var imgPartial = Load(BuildFv(0x4000, smHit, smNo));
        var pPartial = recipe.Preview(imgPartial);
        Assert.False(pPartial.IsApplicable, "partial copy hit must be refused");
        Assert.True(pPartial.Summary.Contains("1 of 2 module copies") && pPartial.Summary.Contains("refusing a partial patch"), pPartial.Summary);
        Assert.False(recipe.BuildPlan(imgPartial).Success);
    }

    [Fact]
    public void Peim_ModuleInsideCompressedInnerFv_IsFoundAndPatchedThroughRecompression()
    {
        byte[] sm = FfsModule(SpdWriteUnlockRecipe.SmBusPeiGuid, ModuleBodySmBus(true), "SmBusPei");
        // Inner FVs need at least two files for the walker's real-inner-volume heuristic.
        byte[] filler = FfRebuilder.BuildFfsFile(new Guid("22223333-4444-5555-6666-777788889999"), 0x07, new byte[32], 0x10, uiName: null, depex: null, useDataChecksum: false);
        byte[] innerFv = BuildFv(0x4000, sm, filler);
        byte[] outerFile = CompressedInnerFvFile(innerFv);
        byte[] rom = BuildFv(0x20000, outerFile);
        var img = Load(rom);
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x1"), preview.Summary);
        Assert.True(preview.PlannedSteps.Any(s => s.Contains("sec 0x") && s.Contains("SmBusPei")), "nested location reported");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.Operations.Count == 2, $"1 patch byte + 1 inner FFS data checksum = 2 ops, got {res.Plan.Operations.Count}");
        Assert.True(res.Plan.Operations.All(o => o.TargetSectionOffset > 0), "nested ops target the outer compressed section");
        Assert.True(res.Plan.Operations.All(o => o.Offset < 0x4000), "nested offsets are relative to the decoded inner FV buffer");

        var build = FfRebuilder.ApplyPlan(rom, res.Plan, Codecs);
        Assert.True(build.Success, build.Error ?? "ApplyPlan failed on compressed inner FV");
        Assert.True(build.Verification.Passed, "verification should pass after recompression");

        var img2 = Load(build.OutputBytes);
        var preview2 = recipe.Preview(img2);
        Assert.False(preview2.IsApplicable, "patched image must be a no-op: " + preview2.Summary);
        Assert.True(preview2.Summary.Contains("does not set SPD_WD"), preview2.Summary);
    }

    // ================================================================ real fixture tests

    private static string Fixture(string name) => RealFixtures.P(Path.Combine("spd-survey", "roms", name));

    private static UefiFirmwareImage? LoadFixture(string name)
    {
        string path = Fixture(name);
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, name);
        byte[] payload = det.Unwrap.Payload;
        return (UefiFirmwareImage)Engine.Load(payload, name, new ContainerInfo { PayloadLength = payload.Length }, Codecs);
    }

    [Fact]
    public void Real_AsusZ170A_SetupOption_AppliesAndIsIdempotent()
    {
        var img = LoadFixture("asus-z170-a-3802.cap");
        if (img == null) return;
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.RiskLevel == SecuritySeverity.Warning, "Setup path risk Warning");
        Assert.True(preview.Summary.Contains("DRAM SPD Write") && preview.Summary.Contains("Setup+0xEC0"), preview.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.Operations.Count > 0, "plan non-empty");

        var build = img.Rebuild(res.Plan);
        Assert.True(build.Success, build.Error ?? "Rebuild failed");
        Assert.True(build.Verification.Passed, "post-write verification should pass");

        var img2 = (UefiFirmwareImage)Engine.Load(build.OutputBytes, "z170-spd.cap", new ContainerInfo { PayloadLength = build.OutputBytes.Length }, Codecs);
        var preview2 = recipe.Preview(img2);
        Assert.False(preview2.IsApplicable, "re-preview after apply must be a no-op: " + preview2.Summary);
        Assert.True(preview2.Summary.Contains("already open") && preview2.Summary.Contains("nothing to change"), preview2.Summary);

        var setup = (UefiSetupModel)img2.Setup!;
        var spdQs = setup.AllQuestions.Where(q => q.Name.Contains("SPD Write")).ToList();
        Assert.True(spdQs.Count == 2, $"expected visible + hidden twin, got {spdQs.Count}");
        Assert.True(spdQs.All(q => q.OptimalDefault == 0), "both SPD questions' optimal defaults must be 0 (open)");
        Assert.True(spdQs.All(q => q.FailsafeDefault == 0), "both SPD questions' failsafe defaults must be 0 (open)");
    }

    [Fact]
    public void Real_MaximusViiHero3503_PeimPatch_AppliesAndIsIdempotent()
    {
        var img = LoadFixture("asus-maximus-vii-hero-3503.cap");
        if (img == null) return;
        var recipe = new SpdWriteUnlockRecipe();

        var preview = recipe.Preview(img);
        Assert.True(preview.IsApplicable, preview.Summary);
        Assert.True(preview.RiskLevel == SecuritySeverity.Danger, "PeimPatch risk Danger");
        Assert.True(preview.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x2") && preview.Summary.Contains("PchSmbusArpDisabled 6A 10 -> 6A 00 x2"), preview.Summary);

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan failed");
        Assert.True(res.Plan.Operations.Count == 8, $"4 patch bytes + 4 data checksums = 8 ops, got {res.Plan.Operations.Count}");

        var build = img.Rebuild(res.Plan);
        Assert.True(build.Success, build.Error ?? "Rebuild failed");
        Assert.True(build.Verification.Passed, "post-write verification should pass");

        var img2 = (UefiFirmwareImage)Engine.Load(build.OutputBytes, "hero-spd.cap", new ContainerInfo { PayloadLength = build.OutputBytes.Length }, Codecs);
        var preview2 = recipe.Preview(img2);
        Assert.False(preview2.IsApplicable, "re-preview after apply must be a no-op: " + preview2.Summary);
        Assert.True(preview2.Summary.Contains("nothing to change"), preview2.Summary);
    }

    [Fact]
    public void Real_LegacyPreviews_MatchGenerationMatrix_AndSetupAlwaysOpenNoOp()
    {
        var recipe = new SpdWriteUnlockRecipe();

        var z87 = LoadFixture("asus-z87-a-2103.cap");
        if (z87 != null)
        {
            var p = recipe.Preview(z87);
            Assert.True(p.IsApplicable, p.Summary);
            Assert.True(p.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x2") && p.Summary.Contains("PchSmbusArpDisabled 6A 10 -> 6A 00 x0"), p.Summary);
        }

        var hero0401 = LoadFixture("asus-maximus-vii-hero-0401.cap");
        if (hero0401 != null)
        {
            var p = recipe.Preview(hero0401);
            Assert.True(p.IsApplicable, p.Summary);
            Assert.True(p.Summary.Contains("SmBusPei 6A 18 -> 6A 08 x0") && p.Summary.Contains("PchSmbusArpDisabled 6A 10 -> 6A 00 x2"), p.Summary);
        }

        var p87 = LoadFixture("asus-p8z77-v-pro-2104.cap");
        if (p87 != null)
        {
            var p = recipe.Preview(p87);
            Assert.False(p.IsApplicable, "7-series has no SPD_WD set-site");
            Assert.True(p.Summary.Contains("does not set SPD_WD"), p.Summary);
        }

        var taichi = LoadFixture("asrock-z390-taichi-430.rom");
        if (taichi != null)
        {
            var p = recipe.Preview(taichi);
            Assert.False(p.IsApplicable, "ASRock Z390 stock default is already open");
            Assert.True(p.Summary.Contains("already open") && p.Summary.Contains("nothing to change"), p.Summary);
        }

        var msi390 = LoadFixture("msi-z390-ace-7b12-1c0.rom");
        if (msi390 != null)
        {
            var p = recipe.Preview(msi390);
            Assert.True(p.IsApplicable, p.Summary);
            Assert.True(p.Summary.Contains("SetupOption") && p.Summary.Contains("SPD Write Disable"), p.Summary);
        }
    }

    // ================================================================ helpers

    private static bool Contains(byte[] hay, byte[] needle) => hay.AsSpan().IndexOf(needle) >= 0;

    private static int CountOf(byte[] hay, byte[] needle)
    {
        int n = 0;
        int pos = 0;
        while (pos <= hay.Length - needle.Length)
        {
            int i = hay.AsSpan(pos).IndexOf(needle);
            if (i < 0) break;
            n++;
            pos += i + 1;
        }
        return n;
    }
}
