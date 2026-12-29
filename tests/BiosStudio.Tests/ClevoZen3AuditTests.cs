using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Clevo NH5xAx Zen 3 hybrid audit recipe (<c>uefi.clevo-nh5xax-zen3-audit</c>) — report-only verdict for
/// AMD Clevo NH5x-class firmware (research/xmg-apex15-zen3-hybrid-v11.3-teardown.md §4/§6):
///   * registration + metadata + no parameters;
///   * applicability gate (neutral tiny FV, AMD EFS without an NH5x board string, NH5x string without AMD EFS);
///   * end-to-end classification on synthetic 128 KB images: HYBRID / ZEN3-READY, BASE-ONLY (E22 stock),
///     E20 STOCK / BLOCKED and UNKNOWN NH5x VARIANT, built from FFS files with the teardown GUIDs, a
///     zlib-compressed PEI volume in an "AMD BIOS Reset Image (0x62)" region, $BHD Type 0x66 MPB microcode
///     entries and ASCII/UTF-16LE DMI board strings;
///   * verdict-logic edge cases through <c>ClevoZen3Audit.Evaluate</c> (signals already collected);
///   * report-only contract: BuildPlan succeeds with an EMPTY plan and only Notes, Preview risk is Info.
/// Every GUID literal is written out again here (not taken from the recipe) so a typo in the recipe table
/// makes these tests fail.
/// </summary>
public sealed class ClevoZen3AuditTests
{
    private const string RecipeId = "uefi.clevo-nh5xax-zen3-audit";

    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    // ---- teardown GUID sets (independent literals) ----
    private static readonly Guid[] B450Pei =
    [
        new("53070378-119a-4836-77bd-893c824aceb2"),
        new("2885e4ae-09a5-4ec8-a908-60c4e4a92bac"),
        new("3eceb3c6-1b1c-4729-9c62-33dd81d65dde"),
    ];
    private static readonly Guid[] B450Dxe =
    [
        new("ba26c482-c1de-4b97-a8bd-160dfdb984ac"),
        new("84fb407d-d076-4ddd-871f-33373a26babb"),
        new("f7dfdecf-9c36-4d43-85a4-6d92dafc3477"),
        new("4220ab9b-1730-49c5-a89f-b471cf43b221"),
    ];
    private static readonly Guid[] B550Pei =
    [
        new("eab17499-7b0c-459c-bd4a-772cff1b80a8"),
        new("d93c3649-69a5-43c7-8cd3-49d41772453a"),
        new("04688d96-3468-4d52-9727-357b9aed6727"),
    ];
    private static readonly Guid[] B550Dxe =
    [
        new("02049744-32d9-4338-cccb-fdc42c836f9c"),
        new("ff0e5c5a-fa43-4593-be3f-9d902e0359a6"),
        new("baa1b6ef-f6b3-46df-bde6-40cd666f04ec"),
        new("9eeda353-2930-46cb-a023-03e4e358a90c"),
        new("905064e0-f09a-4fcd-8780-3f10d8f0126c"),
    ];
    private static readonly Guid ClevoDgpu = new("f075c192-0345-468d-bc00-44a3f17e35a8");
    private static readonly Guid Dsdt1 = new("b510d76f-252f-4f0d-9ead-21f3f3562d5f");
    private static readonly Guid Dsdt2 = new("2f970686-d025-42f8-b245-76513af1bbde");
    private static readonly Guid NvdPegTb = new("a761fee1-3847-4315-b74b-065762ba1bf5");

    private const uint VermeerA212 = 0xA212, VermeerA210 = 0xA210, VermeerA200 = 0xA200, CezanneA500 = 0xA500;
    private const uint Matisse8710 = 0x8710, ZenPlus8700 = 0x8700;

    private const string E20Dmi = "XMG_APEX15_XAP15E20";
    private const string E22Dmi = "XMG APEX 15 MAX (E22)";

    // ---- synthetic image layout (128 KB) ----
    private const int MainFvOff = 0x0000;
    private const int MainFvLen = 0x2000;
    private const int BhdOff = 0x8000;
    private const int PeiRegionOff = 0x10000;
    private const int PeiRegionLen = 0x6000;
    private const int StringsOff = 0x16000;
    private const int ImageLen = 0x20000;
    private const int AmdEfsOff = 0x1F000;

    // ================================================================ builders

    private sealed class Sample
    {
        public string[] Tokens { get; init; } = ["NH5xVx"];
        public bool AmdEfsRegion { get; init; } = true;
        public bool PeiRegion { get; init; } = true;
        public Guid[] MainGuids { get; init; } = [];
        public Guid[] PeiGuids { get; init; } = [];
        public uint[] CpuIds { get; init; } = [];
        public string? DmiString { get; init; }
        public bool DmiUtf16 { get; init; }
    }

    private sealed class SampleImage
    {
        public required byte[] Rom { get; init; }
        public required ContainerInfo Container { get; init; }
        public required UefiFirmwareImage Image { get; init; }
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
        // Extended-header offset (0x34) must stay 0: the rest of the header is 0xFF-filled, and a 0xFFFF
        // there would make the walker read a file-system GUID beyond the volume (only harmless when the
        // volume ends the image).
        Array.Clear(fv, 0x34, 3);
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

    /// <summary>Tiny DRIVER FFS file holding a RAW section (8 zero bytes) — GUID-only fixture.</summary>
    private static byte[] FfsFile(Guid guid) =>
        FfRebuilder.BuildFfsFile(guid, 0x07, new byte[8], 0x19, null);

    /// <summary>$BHD directory with <paramref name="count"/> Type 0x66 entries pointing at 32-byte MPB blocks.</summary>
    private static byte[] BuildBhd(int tableOffset, uint[] cpuIds)
    {
        int n = cpuIds.Length;
        int mpbBase = 16 + n * 24;
        byte[] buf = new byte[mpbBase + n * 32];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x44484224u); // "$BHD"
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)n);
        for (int i = 0; i < n; i++)
        {
            int eo = 16 + i * 24;
            buf[eo] = 0x66;                                                             // AMD x86 microcode patch
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eo + 4, 4), 32u);        // MPB size
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(eo + 8, 8),
                (ulong)(tableOffset + mpbBase + i * 32));                               // addr mode 0: absolute ROM offset
            int mo = mpbBase + i * 32;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(mo, 4), 0x07232023u);    // BCD date
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(mo + 4, 4), 0x0A201000u + (cpuIds[i] & 0xFFu)); // patch id
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(mo + 24, 2), (ushort)cpuIds[i]);                 // ProcessorRevId
        }
        return buf;
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static SampleImage LoadSample(Sample s)
    {
        byte[] rom = new byte[ImageLen];

        byte[] mainFv = BuildFv(MainFvLen, s.MainGuids.Select(FfsFile).ToArray());
        Buffer.BlockCopy(mainFv, 0, rom, MainFvOff, mainFv.Length);

        if (s.CpuIds.Length > 0)
        {
            byte[] bhd = BuildBhd(BhdOff, s.CpuIds);
            Buffer.BlockCopy(bhd, 0, rom, BhdOff, bhd.Length);
        }

        if (s.PeiRegion)
        {
            byte[] peiFv = BuildFv(0x2000, s.PeiGuids.Select(FfsFile).ToArray());
            byte[] comp = ZlibCompress(peiFv);
            Assert.True(comp.Length < PeiRegionLen - 0x100, "compressed PEI FV must fit the reset-image region");
            Buffer.BlockCopy(comp, 0, rom, PeiRegionOff + 0x100, comp.Length);
        }

        int pos = StringsOff;
        foreach (string t in s.Tokens)
        {
            byte[] b = Encoding.ASCII.GetBytes(t);
            Buffer.BlockCopy(b, 0, rom, pos, b.Length);
            pos += (b.Length + 0x1F) & ~0xF;
        }
        if (!string.IsNullOrEmpty(s.DmiString))
        {
            byte[] b = s.DmiUtf16 ? Encoding.Unicode.GetBytes(s.DmiString) : Encoding.ASCII.GetBytes(s.DmiString);
            Buffer.BlockCopy(b, 0, rom, pos, b.Length);
        }

        var container = new ContainerInfo { PayloadLength = rom.Length };
        if (s.AmdEfsRegion)
            container.Regions.Add(new FlashRegion { Kind = FlashRegionKind.AmdEfs, Name = "AMD EFS", Offset = AmdEfsOff, Length = 0x1000 });
        if (s.PeiRegion)
            container.Regions.Add(new FlashRegion { Kind = FlashRegionKind.Bios, Name = "AMD BIOS Reset Image (0x62)", Offset = PeiRegionOff, Length = PeiRegionLen });

        var img = (UefiFirmwareImage)Engine.Load(rom, "clevo-zen3-sample.rom", container, Codecs);
        return new SampleImage { Rom = rom, Container = container, Image = img };
    }

    private static IModRecipe Recipe() => UefiEngineBootstrap.CreateRecipes().First(r => r.Id == RecipeId);

    private static Sample HybridSample() => new()
    {
        Tokens = ["NH5xAx", "NH5xVx"],
        MainGuids = [.. B450Dxe, ClevoDgpu, Dsdt1, Dsdt2, NvdPegTb],
        PeiGuids = [.. B450Pei],
        CpuIds = [VermeerA212, VermeerA210, VermeerA200, Matisse8710, ZenPlus8700, CezanneA500],
        DmiString = E20Dmi,
    };

    private static Sample BaseOnlySample() => new()
    {
        Tokens = ["NH5xVx"],
        MainGuids = [.. B550Dxe, Dsdt1, Dsdt2, NvdPegTb],
        PeiGuids = [.. B550Pei],
        CpuIds = [VermeerA212, VermeerA210, VermeerA200, Matisse8710, ZenPlus8700, CezanneA500],
        DmiString = E22Dmi,
    };

    private static Sample BlockedSample() => new()
    {
        Tokens = ["NH5xAx", "NH50Ax"],
        MainGuids = [.. B450Dxe, ClevoDgpu, NvdPegTb],
        PeiGuids = [.. B450Pei],
        CpuIds = [Matisse8710, ZenPlus8700],
        DmiString = E20Dmi,
    };

    // ================================================================ 1. registration / metadata

    [Fact]
    public void AuditRecipe_IsRegistered_WithExpectedMetadata()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var ids = recipes.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "duplicate recipe id in registry");

        var r = recipes.FirstOrDefault(x => x.Id == RecipeId);
        Assert.NotNull(r, $"recipe '{RecipeId}' is not registered");
        Assert.True(r!.Name.Length > 0 && r.Name.Length <= 90, $"Name length {r.Name.Length}");
        Assert.True(r.Name.Contains("Clevo") && r.Name.Contains("report-only"), r.Name);
        Assert.True(!string.IsNullOrWhiteSpace(r.Description));
        Assert.True(r.Description.Contains("NH5xAx") || r.Description.Contains("NH5x"));
        Assert.Equal(ModRecipeCategory.HardwareSupport, r.Category);
        foreach (var fam in RecipeSetupHelpers.AllUefiFamilies)
            Assert.True(r.SupportedFamilies.Contains(fam), $"SupportedFamilies missing {fam}");
        Assert.False(r is IParameterizedModRecipe, "the audit is report-only and exposes no parameters");
    }

    // ================================================================ 2. gate

    [Fact]
    public void NeutralTinyImage_IsNotApplicable_WithRejectText_AndNoPlan()
    {
        byte[] bare = BuildFv(0x1000);
        var img = (UefiFirmwareImage)Engine.Load(bare, "neutral-bare.rom", new ContainerInfo { PayloadLength = bare.Length }, Codecs);

        var prev = Recipe().Preview(img);
        Assert.False(prev.IsApplicable, $"IsApplicable=true on a neutral image — {prev.Summary}");
        Assert.Contains("Not an AMD platform image", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.Equal(0, prev.PlannedSteps.Count);

        var plan = Recipe().BuildPlan(img);
        Assert.False(plan.Success);
        Assert.NotNull(plan.Plan);
        Assert.True(plan.Plan.IsEmpty, "reject plan must be empty");
        Assert.Contains("Not an AMD platform image", plan.Error ?? "");
    }

    [Fact]
    public void AmdEfsRegion_WithoutNh5xBoardString_IsNotApplicable()
    {
        var s = LoadSample(new Sample { Tokens = [], CpuIds = [CezanneA500] });
        var prev = Recipe().Preview(s.Image);
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("none of the Clevo NH5x board-id strings", prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
    }

    [Fact]
    public void Nh5xBoardString_WithoutAmdEfsRegion_IsNotApplicable()
    {
        var s = LoadSample(new Sample { AmdEfsRegion = false, Tokens = ["NH5xVx"] });
        var prev = Recipe().Preview(s.Image);
        Assert.False(prev.IsApplicable, prev.Summary);
        Assert.Contains("no AMD EFS", prev.Summary);
    }

    // ================================================================ 3. synthetic classification

    [Fact]
    public void HybridSample_ClassifiesAsHybridZen3Ready_AllChecksPass()
    {
        var s = LoadSample(HybridSample());
        var prev = Recipe().Preview(s.Image);

        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.Equal(SecuritySeverity.Info, prev.RiskLevel);
        Assert.True(prev.Summary.StartsWith("HYBRID / ZEN3-READY", StringComparison.Ordinal), prev.Summary);
        Assert.Contains("9/9 hybrid checks passed", prev.Summary);
        Assert.False(prev.Summary.Contains("Missing:"), prev.Summary);

        // every check line is a PASS and carries the GUIDs it looked at
        Assert.Equal(9, prev.PlannedSteps.Count(st => st.StartsWith("[PASS]", StringComparison.Ordinal)));
        Assert.Equal(0, prev.PlannedSteps.Count(st => st.StartsWith("[MISS]", StringComparison.Ordinal)));
        string all = string.Join("\n", prev.PlannedSteps);
        foreach (var g in B450Pei.Concat(B450Dxe))
            Assert.Contains(g.ToString(), all);
        Assert.Contains("53070378-119a-4836-77bd-893c824aceb2", all);
        Assert.Contains("f075c192-0345-468d-bc00-44a3f17e35a8", all);
        Assert.Contains("b510d76f-252f-4f0d-9ead-21f3f3562d5f", all);
        Assert.Contains("2f970686-d025-42f8-b245-76513af1bbde", all);
        Assert.Contains("a761fee1-3847-4315-b74b-065762ba1bf5", all);
        Assert.Contains(E20Dmi, all);
        Assert.Contains("PEI firmware volume decoded", all);
        Assert.Contains("Report-only: BuildPlan returns an empty plan", all);

        // report inventory
        var rep = ClevoZen3Audit.Analyse(s.Image);
        Assert.Equal(ClevoZen3Verdict.HybridZen3Ready, rep.Verdict);
        Assert.Equal(9, rep.Checks.Count);
        Assert.True(rep.HasVermeer && rep.HasCezanne);
        Assert.True(rep.E20Dmi && !rep.E22Dmi);
        Assert.Equal(3, rep.PeiFiles);
        Assert.True(rep.CpuIds.Contains(VermeerA212) && rep.CpuIds.Contains(CezanneA500));
        Assert.True(rep.Guids.Contains(ClevoDgpu));
        Assert.Equal(0, rep.Missing.Count);
    }

    [Fact]
    public void BaseOnlySample_ClassifiesAsBaseOnlyE22_AndListsWhatIsMissing()
    {
        var s = LoadSample(BaseOnlySample());
        var prev = Recipe().Preview(s.Image);

        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Summary.StartsWith("BASE-ONLY (E22 stock)", StringComparison.Ordinal), prev.Summary);
        Assert.Contains("Missing:", prev.Summary);
        Assert.Contains("B450 FCH PEI pack (3 modules)", prev.Summary);
        Assert.Contains("B450 FCH DXE/SMM pack (4 modules)", prev.Summary);
        Assert.Contains("ClevoDGPU f075c192-0345-468d-bc00-44a3f17e35a8", prev.Summary);
        Assert.Contains("DMI board string XMG_APEX15_XAP15E20", prev.Summary);
        Assert.False(prev.Summary.Contains("B550 FchPromontoryPlus pack still present"), prev.Summary);

        var rep = ClevoZen3Audit.Analyse(s.Image);
        Assert.Equal(ClevoZen3Verdict.BaseOnlyE22, rep.Verdict);
        Assert.Equal(4, rep.PassedCount);
        Assert.Equal(4, rep.Missing.Count);
        Assert.True(rep.E22Dmi && !rep.E20Dmi);
        // the B550 PEI GUIDs were only reachable through the compressed 0x62 PEI volume
        Assert.True(rep.Guids.Contains(B550Pei[0]) && rep.Guids.Contains(B550Pei[1]) && rep.Guids.Contains(B550Pei[2]));
        Assert.True(rep.Checks[2].Detail.Contains("still present"));
        Assert.True(rep.Checks[2].Detail.Contains("eab17499-7b0c-459c-bd4a-772cff1b80a8"));
    }

    [Fact]
    public void E20StockSample_ClassifiesAsBlocked()
    {
        var s = LoadSample(BlockedSample());
        var prev = Recipe().Preview(s.Image);

        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Summary.StartsWith("E20 STOCK / BLOCKED", StringComparison.Ordinal), prev.Summary);
        Assert.Contains("0xA210/0xA212/0xA200", prev.Summary);
        Assert.Contains("0xA500", prev.Summary);
        Assert.Contains("SPI programmer", prev.Summary);

        var rep = ClevoZen3Audit.Analyse(s.Image);
        Assert.Equal(ClevoZen3Verdict.E20StockBlocked, rep.Verdict);
        Assert.False(rep.HasVermeer);
        Assert.False(rep.HasCezanne);
        var vermeer = rep.Checks.First(c => c.Name.StartsWith("Vermeer microcodes", StringComparison.Ordinal));
        var cezanne = rep.Checks.First(c => c.Name.StartsWith("Cezanne microcode", StringComparison.Ordinal));
        Assert.False(vermeer.Passed);
        Assert.False(cezanne.Passed);
        Assert.True(vermeer.Detail.Contains("0x8710") && vermeer.Detail.Contains("0x8700"));
        // the B450 pack is complete and no B550 module is left on an E20 stock image
        Assert.True(rep.Checks[0].Passed && rep.Checks[1].Passed && rep.Checks[2].Passed);
        Assert.True(rep.Guids.Contains(B450Pei[0]) && rep.Guids.Contains(B450Dxe[3]));
    }

    [Fact]
    public void Zen3Microcodes_WithoutB550OrFullHybrid_IsUnknown()
    {
        var s = LoadSample(new Sample
        {
            Tokens = ["NH5xVx"],
            MainGuids = [ClevoDgpu],
            PeiGuids = [],
            CpuIds = [VermeerA212, CezanneA500],
            DmiString = E22Dmi,
        });
        var prev = Recipe().Preview(s.Image);
        Assert.True(prev.IsApplicable, prev.Summary);
        Assert.True(prev.Summary.StartsWith("UNKNOWN NH5x VARIANT", StringComparison.Ordinal), prev.Summary);

        var rep = ClevoZen3Audit.Analyse(s.Image);
        Assert.Equal(ClevoZen3Verdict.Unknown, rep.Verdict);
        Assert.True(rep.Missing.Count > 0);
        Assert.True(rep.PassedCount < rep.Checks.Count);
    }

    // ================================================================ 4. signals / helpers

    [Fact]
    public void PeiVolume_DecodedFromResetImageRegion_AddsItsGuids()
    {
        var s = LoadSample(new Sample { Tokens = ["NH5xVx"], PeiGuids = [.. B450Pei] });
        var rep = ClevoZen3Audit.Analyse(s.Image);

        Assert.True(rep.IsApplicable);
        Assert.Equal(3, rep.PeiFiles);
        foreach (var g in B450Pei) Assert.True(rep.Guids.Contains(g), $"PEI GUID {g} not collected");
        Assert.True(rep.InfoLines.Any(l => l.Contains("PEI firmware volume decoded")));
        Assert.True(rep.Checks[0].Passed, rep.Checks[0].Line);
    }

    [Fact]
    public void ResetImageRegion_WithNoValidZlib_IsIgnoredWithoutThrowing()
    {
        var s = LoadSample(new Sample { Tokens = ["NH5xVx"], PeiRegion = true, PeiGuids = [] });
        // overwrite the payload at 0x100 with non-zlib garbage and declare the region over it
        Array.Fill(s.Rom, (byte)0x5A, PeiRegionOff + 0x100, 0x400);
        var img = (UefiFirmwareImage)Engine.Load(s.Rom, "garbage-pei.rom", s.Container, Codecs);

        var rep = ClevoZen3Audit.Analyse(img);
        Assert.True(rep.IsApplicable);
        Assert.Equal(0, rep.PeiFiles);
        Assert.True(rep.Checks[0].Passed == false);

        Assert.Null(ClevoZen3Audit.TryDecodeResetImage(s.Rom, PeiRegionOff, PeiRegionLen));
        Assert.Null(ClevoZen3Audit.TryDecodeResetImage(s.Rom, -5, 10));
        Assert.Null(ClevoZen3Audit.TryDecodeResetImage(s.Rom, ImageLen - 0x100, 0x200));
    }

    [Fact]
    public void DmiBoardString_IsFoundAsciiAndUtf16Le()
    {
        var ascii = LoadSample(new Sample { Tokens = ["NH5xVx"], DmiString = E20Dmi });
        Assert.True(ClevoZen3Audit.Analyse(ascii.Image).E20Dmi);

        var utf16 = LoadSample(new Sample { Tokens = ["NH5xVx"], DmiString = E20Dmi, DmiUtf16 = true });
        Assert.True(ClevoZen3Audit.Analyse(utf16.Image).E20Dmi);

        var e22 = LoadSample(new Sample { Tokens = ["NH5xVx"], DmiString = E22Dmi, DmiUtf16 = true });
        var rep = ClevoZen3Audit.Analyse(e22.Image);
        Assert.True(rep.E22Dmi);
        Assert.False(rep.E20Dmi);
        var dmiCheck = rep.Checks.First(c => c.Name.StartsWith("DMI board string", StringComparison.Ordinal));
        Assert.False(dmiCheck.Passed);
        Assert.True(dmiCheck.Detail.Contains("absent") && dmiCheck.Detail.Contains("present"));
    }

    [Fact]
    public void TokenAndOccurrenceHelpers_MatchAsciiAndUtf16Le()
    {
        byte[] ascii = Encoding.ASCII.GetBytes("xx NH5xAx yy");
        Assert.True(ClevoZen3Audit.TokenPresent(ascii, "NH5xAx"));
        Assert.False(ClevoZen3Audit.TokenPresent(ascii, "NH50Ax"));

        byte[] utf16 = Encoding.Unicode.GetBytes("..NH5xVR..");
        Assert.True(ClevoZen3Audit.TokenPresent(utf16, "NH5xVR"));

        byte[] blob = Encoding.ASCII.GetBytes("_PT_aaaa_PT_bb_PT_");
        Assert.Equal(3, ClevoZen3Audit.CountOccurrences(blob, Encoding.ASCII.GetBytes("_PT_")));
        Assert.Equal(0, ClevoZen3Audit.CountOccurrences(blob, Encoding.ASCII.GetBytes("ZZZ")));
        Assert.Equal(0, ClevoZen3Audit.CountOccurrences(Array.Empty<byte>(), Encoding.ASCII.GetBytes("_PT_")));
        Assert.False(ClevoZen3Audit.TokenPresent(Array.Empty<byte>(), "NH5xAx"));
    }

    // ================================================================ 5. verdict logic (signal level)

    private static ClevoZen3AuditReport SignalReport(
        bool vermeer, bool cezanne, bool b550, bool b450Pei = true, bool b450Dxe = true,
        bool dgpu = true, bool dsdts = true, bool nvdPegTb = true, bool e20Dmi = true,
        string[]? tokens = null, string board = "NH5xVx", string version = "$1.07.11A02")
    {
        var rep = new ClevoZen3AuditReport
        {
            IsApplicable = true,
            HasVermeer = vermeer,
            HasCezanne = cezanne,
            BoardName = board,
            BiosVersion = version,
            E20Dmi = e20Dmi,
            E22Dmi = !e20Dmi,
            DsdtCount = dsdts ? 2 : 0,
        };
        rep.BoardTokens.AddRange(tokens ?? ["NH5xVx"]);
        if (vermeer) rep.CpuIds.Add(VermeerA212);
        if (cezanne) rep.CpuIds.Add(CezanneA500);
        if (b450Pei) foreach (var g in ClevoZen3Audit.B450Pei) rep.Guids.Add(g.Guid);
        if (b450Dxe) foreach (var g in ClevoZen3Audit.B450Dxe) rep.Guids.Add(g.Guid);
        if (b550) foreach (var g in ClevoZen3Audit.B550Plus) rep.Guids.Add(g.Guid);
        if (dgpu) rep.Guids.Add(ClevoZen3Audit.ClevoDgpuGuid);
        if (dsdts)
        {
            rep.Guids.Add(ClevoZen3Audit.DsdtFreeformGuid1);
            rep.Guids.Add(ClevoZen3Audit.DsdtFreeformGuid2);
        }
        if (nvdPegTb) rep.Guids.Add(ClevoZen3Audit.NvdPegTbSsdtGuid);
        ClevoZen3Audit.Evaluate(rep);
        return rep;
    }

    [Fact]
    public void Evaluate_AllHybridSignals_YieldHybrid()
    {
        var rep = SignalReport(vermeer: true, cezanne: true, b550: false);
        Assert.Equal(ClevoZen3Verdict.HybridZen3Ready, rep.Verdict);
        Assert.Equal(9, rep.Checks.Count);
        Assert.True(rep.Checks.All(c => c.Passed));
        Assert.Equal("HYBRID / ZEN3-READY", rep.VerdictLabel);
        Assert.True(rep.SummaryLine().StartsWith("HYBRID / ZEN3-READY", StringComparison.Ordinal));
    }

    [Fact]
    public void Evaluate_B550PresentWithZen3Microcodes_YieldsBaseOnly_UnlessAGlueItemIsMissing()
    {
        var baseOnly = SignalReport(vermeer: true, cezanne: true, b550: true, b450Pei: false, b450Dxe: false, dgpu: false, e20Dmi: false);
        Assert.Equal(ClevoZen3Verdict.BaseOnlyE22, baseOnly.Verdict);
        Assert.True(baseOnly.Missing.Any(m => m.Contains("B450 FCH PEI pack")));
        Assert.True(baseOnly.Missing.Any(m => m.Contains("ClevoDGPU")));
        Assert.True(baseOnly.Missing.Any(m => m.Contains("DMI board string")));
        Assert.False(baseOnly.Missing.Any(m => m.Contains("B550 FchPromontoryPlus")), "the B550-present check is expected on a base-only image");

        // a complete B450 pack + dGPU + DMI but still the B550 drivers: hybrid is blocked, base-only is not
        var b550StillThere = SignalReport(vermeer: true, cezanne: true, b550: true);
        Assert.Equal(ClevoZen3Verdict.BaseOnlyE22, b550StillThere.Verdict);
        Assert.False(b550StillThere.Checks.All(c => c.Passed));

        // only Vermeer (no Cezanne) with B550 present is not a stock E22 either -> unknown
        var noCezanne = SignalReport(vermeer: true, cezanne: false, b550: true);
        Assert.Equal(ClevoZen3Verdict.Unknown, noCezanne.Verdict);
    }

    [Fact]
    public void Evaluate_NoZen3Microcodes_OrNh50AxBoard_YieldsBlocked()
    {
        // E20 stock: B450 pack + ClevoDGPU + NvdPegTb table only (no DSDT GUIDs / second DSDT / NvdPegTb freeform)
        var e20 = SignalReport(vermeer: false, cezanne: false, b550: false, dsdts: false, nvdPegTb: false,
            board: "NH50Ax", version: "$1.07.07RTR2", tokens: ["NH50Ax", "NH5xAx"]);
        Assert.Equal(ClevoZen3Verdict.E20StockBlocked, e20.Verdict);
        Assert.Equal("E20 STOCK / BLOCKED", e20.VerdictLabel);
        Assert.True(e20.SummaryLine().Contains("0xA500"));
        Assert.True(e20.SummaryLine().Contains("SPI programmer"));

        // microcodes present but the image still identifies as NH50Ax / 1.07.07 -> blocked
        var e20WithUcode = SignalReport(vermeer: true, cezanne: true, b550: false, dsdts: false, nvdPegTb: false,
            board: "NH50Ax", version: "$1.07.07RTR2", tokens: ["NH50Ax"]);
        Assert.Equal(ClevoZen3Verdict.E20StockBlocked, e20WithUcode.Verdict);

        var oldVersion = SignalReport(vermeer: true, cezanne: true, b550: false, dsdts: false, nvdPegTb: false,
            board: "", version: "$1.07.07RTR2");
        Assert.Equal(ClevoZen3Verdict.E20StockBlocked, oldVersion.Verdict);
    }

    [Fact]
    public void Evaluate_PartialHybridSignals_YieldUnknown_WithMissingItems()
    {
        // Vermeer+Cezanne, no B550, but the B450 DXE pack is incomplete -> unknown, not hybrid/base-only/blocked
        var rep = SignalReport(vermeer: true, cezanne: true, b550: false, b450Dxe: false);
        Assert.Equal(ClevoZen3Verdict.Unknown, rep.Verdict);
        Assert.Equal("UNKNOWN NH5x VARIANT", rep.VerdictLabel);
        Assert.True(rep.Missing.Any(m => m.Contains("B450 FCH DXE/SMM pack")), string.Join(" | ", rep.Missing));
        Assert.False(rep.Checks.All(c => c.Passed));

        // missing DSDT + NvdPegTb + dGPU with everything else present: still unknown (not hybrid)
        var missingAcpi = SignalReport(vermeer: true, cezanne: true, b550: false, dgpu: false, dsdts: false, nvdPegTb: false);
        Assert.Equal(ClevoZen3Verdict.Unknown, missingAcpi.Verdict);
        Assert.True(missingAcpi.Checks.First(c => c.Name.StartsWith("Dual DSDT", StringComparison.Ordinal)).Passed == false);
        Assert.True(missingAcpi.Checks.First(c => c.Name.StartsWith("SSDT NvdPegTb", StringComparison.Ordinal)).Passed == false);
        Assert.True(missingAcpi.Checks.First(c => c.Name.StartsWith("ClevoDGPU", StringComparison.Ordinal)).Passed == false);
    }

    [Fact]
    public void Evaluate_DsdtCountAloneSatisfiesTheDsdtCheck()
    {
        var rep = new ClevoZen3AuditReport { IsApplicable = true, HasVermeer = true, HasCezanne = true, E20Dmi = true, DsdtCount = 2, NvdPegTbTable = true };
        foreach (var g in ClevoZen3Audit.B450Pei) rep.Guids.Add(g.Guid);
        foreach (var g in ClevoZen3Audit.B450Dxe) rep.Guids.Add(g.Guid);
        rep.Guids.Add(ClevoZen3Audit.ClevoDgpuGuid);
        // no DSDT/NvdPegTb freeform GUIDs: the ACPI tables alone must pass both ACPI checks
        ClevoZen3Audit.Evaluate(rep);

        Assert.Equal(ClevoZen3Verdict.HybridZen3Ready, rep.Verdict);
        Assert.True(rep.Checks.First(c => c.Name.StartsWith("Dual DSDT", StringComparison.Ordinal)).Passed);
        Assert.True(rep.Checks.First(c => c.Name.StartsWith("SSDT NvdPegTb", StringComparison.Ordinal)).Passed);
    }

    // ================================================================ 6. report-only contract

    [Fact]
    public void BuildPlan_OnApplicableImage_IsAnEmptyPlanWithReportNotes()
    {
        var s = LoadSample(HybridSample());
        var res = Recipe().BuildPlan(s.Image);

        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.NotNull(res.Plan);
        Assert.True(res.Plan.IsEmpty, "report-only recipe must not schedule any patch operation");
        Assert.Equal(0, res.Plan.Operations.Count);
        Assert.True(res.Plan.Notes.Count >= 10, $"expected summary + 9 checks in plan notes, got {res.Plan.Notes.Count}");
        Assert.Contains("HYBRID / ZEN3-READY", res.Summary);
        Assert.Contains("Report-only: empty plan", res.Summary);
        Assert.Contains("HYBRID / ZEN3-READY", res.Plan.Notes[0]);
        Assert.True(res.RuntimeCommands.Count == 0);
    }

    [Fact]
    public void Preview_AndBuildPlan_NeverThrow_OnDegenerateInputs()
    {
        var r = Recipe();

        // 1-byte / empty buffers
        foreach (byte[] tiny in new[] { Array.Empty<byte>(), new byte[] { 0x00 }, new byte[] { 0xFF, 0xFF, 0xFF } })
        {
            var img = (UefiFirmwareImage)Engine.Load(tiny, "tiny.rom", new ContainerInfo { PayloadLength = tiny.Length }, Codecs);
            var prev = r.Preview(img);
            Assert.False(prev.IsApplicable, prev.Summary);
            Assert.True(!string.IsNullOrWhiteSpace(prev.Summary));
            var plan = r.BuildPlan(img);
            Assert.False(plan.Success);
            Assert.True(plan.Plan.IsEmpty);
        }

        // an NH5x-token AMD-region image whose FV is truncated garbage: gate passes, signals degrade, no throw
        byte[] rom = new byte[0x4000];
        byte[] token = Encoding.ASCII.GetBytes("NH5xVx");
        Buffer.BlockCopy(token, 0, rom, 0x2000, token.Length);
        var c = new ContainerInfo { PayloadLength = rom.Length };
        c.Regions.Add(new FlashRegion { Kind = FlashRegionKind.AmdEfs, Name = "AMD EFS", Offset = 0x3000, Length = 0x1000 });
        c.Regions.Add(new FlashRegion { Kind = FlashRegionKind.Bios, Name = "AMD BIOS Reset Image (0x62)", Offset = 0x1000, Length = 0x100 });
        var gimg = (UefiFirmwareImage)Engine.Load(rom, "garbage.rom", c, Codecs);

        var gprev = r.Preview(gimg);
        Assert.True(gprev.IsApplicable, gprev.Summary);
        // no microcode set readable -> the E20-stock (no Zen 3 microcode) rule fires
        Assert.True(gprev.Summary.StartsWith("E20 STOCK / BLOCKED", StringComparison.Ordinal), gprev.Summary);
        Assert.True(gprev.PlannedSteps.Count > 0);
        var gplan = r.BuildPlan(gimg);
        Assert.True(gplan.Success, gplan.Error ?? gplan.Summary);
        Assert.True(gplan.Plan.IsEmpty);
    }

    [Fact]
    public void Analyse_NullImage_IsNotApplicable()
    {
        var rep = ClevoZen3Audit.Analyse(null);
        Assert.False(rep.IsApplicable);
        Assert.Contains("No firmware image loaded", rep.RejectReason);
        Assert.Equal(0, rep.Checks.Count);

        var prev = Recipe().Preview(null!);
        Assert.False(prev.IsApplicable);
        Assert.Contains("No firmware image loaded", prev.Summary);
        var plan = Recipe().BuildPlan(null!);
        Assert.False(plan.Success);
        Assert.True(plan.Plan.IsEmpty);
    }
}
