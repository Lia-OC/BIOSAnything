using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// QC 2026-12-28 engine/CLI pass regressions: RecipeSetupHelpers zero-offset / borrowed-SubmenuRef
/// runtime commands (arrowlake follow-up 4) and recipe-registry sanity (unique kebab-case ids).
/// </summary>
public sealed class Qc20261228EngineTests
{
    private static SetupQuestion Q(SetupQuestionKind kind, string name, SetupVarRef? vr) =>
        new() { Id = "QC_" + name, QuestionId = 1, Kind = kind, Name = name, VarRef = vr };

    private static SetupVarRef Vr(string store, int offset, bool legacy = false, int bits = 8) =>
        new() { VarStoreName = store, ByteOffset = offset, BitWidth = bits, IsLegacyCmos = legacy };

    /// <summary>Regression: a normal named varstore at a positive offset still gets both commands.</summary>
    [Fact]
    public void AmiSetupWriter_IsEmittedForNamedVarStorePositiveOffset()
    {
        var q = Q(SetupQuestionKind.Numeric, "1-Core Ratio Limit", Vr("Setup", 0x72));
        Assert.Equal("amisetupwriter 0x72 0x27", RecipeSetupHelpers.FormatAmiSetupWriterCommand(q, 0x27));
    }

    /// <summary>
    /// Bug fix (arrowlake follow-up 4): a value question that sits at varstore offset 0
    /// (e.g. '200S Boost' on AmiOcSetuop+0x0) used to emit a misleading `amisetupwriter 0x0 0x0`,
    /// which addresses offset 0 of the Setup variable, not the borrowed store's byte. The
    /// setup_var_cv / RU.efi line still carries the real store:offset target.
    /// </summary>
    [Fact]
    public void AmiSetupWriter_IsSkippedForZeroOffset()
    {
        var q = Q(SetupQuestionKind.OneOf, "200S Boost", Vr("AmiOcSetuop", 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(q, 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(q, 1));
    }

    /// <summary>A SubmenuRef borrows its target form's varstore at offset 0 and has no value - never a command.</summary>
    [Fact]
    public void SubmenuRef_NeverGetsRuntimeCommand()
    {
        var sub = Q(SetupQuestionKind.SubmenuRef, "Intel OC 200S", Vr("AmiOcSetuop", 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(sub, 1));

        var dst = new List<string>();
        // The SubmenuRef guard returns before ExportRuntimeCommand touches the model, so null! is safe here
        // and proves the early return.
        RecipeSetupHelpers.AppendRuntimeCommand(null!, sub, 1, dst);
        Assert.Equal(0, dst.Count);
    }

    [Fact]
    public void AmiSetupWriter_IsSkippedForMissingOrDashVarStoreNameAndLegacyCmos()
    {
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Q(SetupQuestionKind.Numeric, "X", Vr("", 0x10)), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Q(SetupQuestionKind.Numeric, "X", Vr("-", 0x10)), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Q(SetupQuestionKind.Numeric, "X", Vr("Setup", 0x10, legacy: true)), 1));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(Q(SetupQuestionKind.Numeric, "X", null), 1));
        // QC 2026-12-29 (F7): amisetupwriter only writes the AMI Setup variable - never emitted for an aux store.
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(
            Q(SetupQuestionKind.CheckBox, "X", Vr("VARSTORE_OCMR_SETTINGS_NAME", 1)), 0));
        Assert.Null(RecipeSetupHelpers.FormatAmiSetupWriterCommand(
            Q(SetupQuestionKind.CheckBox, "X", Vr("PchSetup", 0x13CE)), 0));
    }

    /// <summary>LGA1155 varstore tag helper: GUID wins when present, name is the fallback.</summary>
    [Fact]
    public void Lga1155Gates_InSetup_FallsBackToVarStoreNameWhenGuidMissing()
    {
        var byName = Q(SetupQuestionKind.OneOf, "X", Vr("Setup", 0x10));
        Assert.True(Lga1155Gates.InSetup(byName));
        Assert.Equal("Setup", Lga1155Gates.StoreTag(byName));

        var wrongGuid = Q(SetupQuestionKind.OneOf, "X", new SetupVarRef
        {
            VarStoreName = "Setup", VarStoreGuid = Guid.Parse("11111111-2222-3333-4444-555555555555"), ByteOffset = 0x10, BitWidth = 8,
        });
        Assert.False(Lga1155Gates.InSetup(wrongGuid));
    }

    /// <summary>Microcode scans are memoised per image object (Intel + AMD): the same list instance is returned.</summary>
    [Fact]
    public void MicrocodeScan_IsMemoisedPerImage()
    {
        string romPath = RealFixtures.P(@"qc\out_z890_preset.cap");
        if (!File.Exists(romPath)) return; // local corpus only

        var codecs = BiosStudio.Codecs.CodecsBootstrap.CreateDefaultRegistry();
        var engine = new BiosStudio.Engines.Uefi.UefiFirmwareEngine();
        byte[] rom = File.ReadAllBytes(romPath);
        var img = (BiosStudio.Engines.Uefi.UefiFirmwareImage)engine.Load(rom, "qc_memo.cap",
            new ContainerInfo { PayloadLength = rom.Length }, codecs);

        var intel1 = img.MicrocodeEngine.Intel.Scan(img);
        var intel2 = img.MicrocodeEngine.Intel.Scan(img);
        Assert.True(intel1.Count > 0, "expected microcode in the Z890 capture");
        Assert.True(ReferenceEquals(intel1, intel2), "Intel microcode scan should be memoised per image");

        var amd1 = img.MicrocodeEngine.Amd.Scan(img);
        var amd2 = img.MicrocodeEngine.Amd.Scan(img);
        Assert.True(ReferenceEquals(amd1, amd2), "AMD microcode scan should be memoised per image");
    }

    /// <summary>Registry sanity: every UEFI + legacy recipe id is unique and lowercase kebab-case.</summary>
    [Fact]
    public void AllRecipeIds_AreUniqueAndKebabCase()
    {
        var uefi = UefiEngineBootstrap.CreateRecipes();
        var legacy = BiosStudio.Engines.Legacy.LegacyEngineBootstrap.CreateDefaultRecipes();
        Assert.True(uefi.Count >= 100, $"expected the full UEFI registry, got {uefi.Count}");
        Assert.True(legacy.Count >= 5, $"expected the legacy registry, got {legacy.Count}");

        var all = uefi.Select(r => r.Id).Concat(legacy.Select(r => r.Id)).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "duplicate recipe id");
        foreach (string id in all)
        {
            bool ok = System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z0-9]+([.-][a-z0-9]+)*$");
            Assert.True(ok, $"recipe id is not lowercase kebab-case: '{id}'");
            Assert.True(id.Length <= 64, $"recipe id longer than 64 chars: '{id}'");
        }
        Assert.True(uefi.All(r => r.Id.StartsWith("uefi.", StringComparison.Ordinal)), "UEFI registry contains a non-uefi.* id");
        // Legacy ids are mixed for historical reasons: legacy.spi-chip-patch / legacy.ami8-setup-record-edit,
        // legacy-unlock-hidden-options / legacy-signon-dmi-editor, phoenix-legacy-wifi-whitelist.
        Assert.True(legacy.All(r => r.Id.StartsWith("legacy.", StringComparison.Ordinal)
                                  || r.Id.StartsWith("legacy-", StringComparison.Ordinal)
                                  || r.Id.StartsWith("phoenix-legacy-", StringComparison.Ordinal)),
            "legacy registry contains an unexpected id prefix");
    }
}
