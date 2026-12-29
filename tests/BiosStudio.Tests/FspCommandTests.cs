using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using BiosStudio.Cli;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Core.Containers;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Tests for the read-only Intel FSP wave: FspHeaderScanner (synthetic FSPH headers + real ROMs),
/// the <c>fsp</c> CLI (map / compare / check-swap) and the report-only
/// <c>uefi.intel-fsp-swap-plan</c> recipe.
/// Real-ROM assertions use the local BIOSMod corpus and return early when a ROM is absent.
/// </summary>
public sealed class FspCommandTests
{
    private static readonly string GeneCap = RealFixtures.P(@"cml-fsp-z390\ROG-MAXIMUS-XI-GENE-ASUS-1602.CAP");
    private static readonly string ApexCap = RealFixtures.P(@"cml-fsp-z390\ROG-MAXIMUS-XII-APEX-ASUS-1003.CAP");
    private static readonly string Z890Cap = RealFixtures.P(@"qc\out_z890_preset.cap");
    private static readonly string Z370Cap = RealFixtures.P(@"cml-fsp-z390-viability\dl\PRIME-Z370-A-ASUS-3005.CAP");
    private static readonly string X299Cap = RealFixtures.P(@"cml-fsp-z390-viability\dl\PRIME-X299-A-ASUS-4401.CAP");
    private static readonly string C621Cap = RealFixtures.P(@"cml-fsp-z390-viability\dl\WS-C621E-SAGE-ASUS-7202.CAP");
    private static readonly string MaxXiiExtremeCap = RealFixtures.P(@"cml-fsp-z390-viability\dl\ROG-MAXIMUS-XII-EXTREME-ASUS-3502.CAP");

    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    // ================================================================ synthetic parser tests

    /// <summary>Writes an FSP_INFO_HEADER at <paramref name="off"/> in a payload buffer.</summary>
    private static void WriteFspHeader(byte[] buf, int off, string imageId, byte spec, byte hrev,
        uint imageRevision, uint imageSize, uint imageBase, ushort imageAttr, ushort compAttr,
        uint cfgOff, uint cfgSize, uint tempRamInit = 0, uint notifyPhase = 0, uint memInit = 0,
        uint tempRamExit = 0, uint siliconInit = 0, uint headerLength = 0x48, bool fspe = true)
    {
        Encoding.ASCII.GetBytes("FSPH").CopyTo(buf, off);
        BinaryCursor.WriteU32LE(buf, off + 0x04, headerLength);
        buf[off + 0x0A] = spec;
        buf[off + 0x0B] = hrev;
        BinaryCursor.WriteU32LE(buf, off + 0x0C, imageRevision);
        Encoding.ASCII.GetBytes(imageId).CopyTo(buf, off + 0x10);
        BinaryCursor.WriteU32LE(buf, off + 0x18, imageSize);
        BinaryCursor.WriteU32LE(buf, off + 0x1C, imageBase);
        BinaryCursor.WriteU16LE(buf, off + 0x20, imageAttr);
        BinaryCursor.WriteU16LE(buf, off + 0x22, compAttr);
        BinaryCursor.WriteU32LE(buf, off + 0x24, cfgOff);
        BinaryCursor.WriteU32LE(buf, off + 0x28, cfgSize);
        BinaryCursor.WriteU32LE(buf, off + 0x30, tempRamInit);
        BinaryCursor.WriteU32LE(buf, off + 0x38, notifyPhase);
        BinaryCursor.WriteU32LE(buf, off + 0x3C, memInit);
        BinaryCursor.WriteU32LE(buf, off + 0x40, tempRamExit);
        BinaryCursor.WriteU32LE(buf, off + 0x44, siliconInit);
        if (fspe) Encoding.ASCII.GetBytes("FSPE").CopyTo(buf, off + (int)headerLength);
    }

    [Fact]
    public void FspHeaderScanner_ParsesSyntheticFspH_AndRejectsFalsePositive()
    {
        byte[] buf = new byte[0x4000];
        buf.AsSpan().Fill(0xFF);
        const int imageBaseOff = 0x1000;
        const int fsphOff = imageBaseOff + 0x94;
        const int cfgOff = 0x200;
        const int cfgSize = 0x20;
        WriteFspHeader(buf, fsphOff, "$TESTFSP", 0x20, 3, 0x07004E20, 0x1000, 0xFF001000,
            imageAttr: 0x0001, compAttr: 0x2003, cfgOff: cfgOff, cfgSize: cfgSize,
            memInit: 0x100, tempRamExit: 0x110);
        Encoding.ASCII.GetBytes("TSTUPD_M").CopyTo(buf, imageBaseOff + cfgOff);

        // False positive: plausible 'FSPH' signature but no component attribute / entry offsets.
        const int junkOff = 0x2800;
        Encoding.ASCII.GetBytes("FSPH").CopyTo(buf, junkOff);
        BinaryCursor.WriteU32LE(buf, junkOff + 0x04, 0x48);
        buf[junkOff + 0x0A] = 0x20;
        BinaryCursor.WriteU32LE(buf, junkOff + 0x18, 0x100);
        BinaryCursor.WriteU32LE(buf, junkOff + 0x1C, 0xFF002800);

        var scan = FspHeaderScanner.Scan(buf, fileOffsetDelta: 0x1000);
        Assert.Equal(1, scan.Components.Count);
        var c = scan.Components[0];
        Assert.Equal("FSP-M", c.Component);
        Assert.Equal("ComponentAttribute", c.ComponentSource);
        Assert.Equal(fsphOff, c.PayloadOffset);
        Assert.Equal(fsphOff + 0x1000, c.FileOffset);
        Assert.Equal("2.0", c.SpecVersion);
        Assert.Equal((byte)3, c.HeaderRevision);
        Assert.Equal(0x07004E20u, c.ImageRevision);
        Assert.Equal("$TESTFSP", c.ImageId);
        Assert.Equal("TEST", c.FamilyLabel);
        Assert.Equal(0x1000u, c.ImageSize);
        Assert.Equal(0xFF001000u, c.ImageBase);
        Assert.Equal((ushort)0x0001, c.ImageAttribute);
        Assert.Equal((ushort)0x2003, c.ComponentAttribute);
        Assert.Equal(2, c.ApiEntryCount);
        Assert.Equal((uint)cfgOff, c.CfgRegionOffset);
        Assert.Equal((uint)cfgSize, c.CfgRegionSize);
        Assert.Equal("TSTUPD_M", c.CfgTemplateSignature);
        Assert.Equal(cfgSize, c.CfgTemplateBytes.Length);
        Assert.Equal(imageBaseOff, c.ImagePayloadOffset);
        Assert.Equal((long)cfgOff + cfgSize, c.FileLength);
        Assert.True(c.HasFspe, "FSPE at header + header_length must be detected");
        var emptyScan = FspHeaderScanner.Scan(new byte[0x100], 0);
        Assert.Equal("None", emptyScan.Packaging);
        Assert.Contains("none", emptyScan.Summary);
    }

    [Fact]
    public void FspHeaderScanner_ClassifiesByEntryOffsets_AndAcceptsHeaderLength0x58()
    {
        // FSP-S classified from NotifyPhase/FspSiliconInit offsets when ComponentAttribute is 0;
        // FSP 2.4 / header length 0x58 (Z890 MTL style) accepted.
        byte[] buf = new byte[0x4000];
        buf.AsSpan().Fill(0xFF);
        const int imageBaseOff = 0x1000;
        const int fsphOff = imageBaseOff + 0x94;
        WriteFspHeader(buf, fsphOff, "$MTLFSP$", 0x24, 7, 0x0D001731, 0x1000, 0xFF001000,
            imageAttr: 0x0003, compAttr: 0x0000, cfgOff: 0, cfgSize: 0,
            notifyPhase: 0x1F0, siliconInit: 0x1FA, headerLength: 0x58);

        var scan = FspHeaderScanner.Scan(buf);
        Assert.Equal(1, scan.Components.Count);
        var c = scan.Components[0];
        Assert.Equal("FSP-S", c.Component);
        Assert.Equal("EntryOffsets", c.ComponentSource);
        Assert.Equal("2.4", c.SpecVersion);
        Assert.Equal((byte)7, c.HeaderRevision);
        Assert.Equal((uint)0x58, c.HeaderLength);
        Assert.Equal("MTL", c.FamilyLabel);

        // Same header with no component attribute and no entry offsets is rejected.
        byte[] bad = new byte[0x2000];
        bad.AsSpan().Fill(0xFF);
        WriteFspHeader(bad, 0x1094, "$MTLFSP$", 0x24, 7, 0x0D001731, 0x1000, 0xFF001000,
            imageAttr: 0x0003, compAttr: 0x0000, cfgOff: 0, cfgSize: 0, headerLength: 0x58);
        Assert.Equal(0, FspHeaderScanner.Scan(bad).Components.Count);
    }

    [Fact]
    public void FspHeaderScanner_HeaderlessFallback_FindsBareModulesByGuid_InRawBuffer()
    {
        // Synthetic FFS PEIM for A8499E65 with a TE payload (VZ at section payload).
        byte[] buf = new byte[0x4000];
        buf.AsSpan().Fill(0xFF);
        const int ffsOff = 0x1000;
        FspHeaderScanner.SiInitPreMemGuid.ToByteArray().CopyTo(buf, ffsOff);
        buf[ffsOff + 0x12] = 0x06; // PEIM
        uint ffsSize = 0x200;
        buf[ffsOff + 0x14] = (byte)(ffsSize & 0xFF);
        buf[ffsOff + 0x15] = (byte)((ffsSize >> 8) & 0xFF);
        buf[ffsOff + 0x16] = (byte)((ffsSize >> 16) & 0xFF);
        buf[ffsOff + 0x17] = 0xF8;
        // PE32 section header (size 3 bytes + type 0x10) then TE image 'VZ'
        int sec = ffsOff + 24;
        uint secSize = ffsSize - 24;
        buf[sec] = (byte)(secSize & 0xFF);
        buf[sec + 1] = (byte)((secSize >> 8) & 0xFF);
        buf[sec + 2] = (byte)((secSize >> 16) & 0xFF);
        buf[sec + 3] = 0x10;
        buf[sec + 4] = (byte)'V';
        buf[sec + 5] = (byte)'Z';

        var scan = FspHeaderScanner.Scan(buf, 0x800);
        Assert.Equal(0, scan.Components.Count);
        Assert.Equal(1, scan.BareModules.Count);
        var b = scan.BareModules[0];
        Assert.Equal("A8499E65-A6F6-48B0-96DB-45C266030D83", b.Guid);
        Assert.Equal("SiInitPreMem", b.Name);
        Assert.Equal("FSP-M class", b.FspClass);
        Assert.Equal(ffsOff, b.PayloadOffset);
        Assert.Equal(ffsOff + 0x800, b.FileOffset);
        Assert.Equal((int)ffsSize, b.Size);
        Assert.Equal("TE", b.Format);
        Assert.Equal("Headerless", scan.Packaging);
        Assert.Contains("headerless", scan.Summary);
        Assert.Contains("version unknown", scan.Summary);
    }

    // ================================================================ real ROM CLI tests

    [Fact]
    public void Cli_Fsp_Map_RealRoms_MatchesResearchNumbers()
    {
        if (!File.Exists(GeneCap) || !File.Exists(ApexCap)) return;

        var (gCode, gOut, _) = InvokeCli("fsp", GeneCap, "--json");
        Assert.Equal(0, gCode);
        using (var doc = JsonDocument.Parse(gOut))
        {
            var root = doc.RootElement;
            Assert.Equal(3, root.GetProperty("fspCount").GetInt32());
            Assert.Equal("FspFv", root.GetProperty("packaging").GetString());
            Assert.False(root.GetProperty("headerless").GetBoolean());
            var comps = root.GetProperty("components");
            var s = FindComp(comps, "FSP-S");
            Assert.Equal(0xD90104, s.GetProperty("offset").GetInt32());
            Assert.Equal(0xD91104, s.GetProperty("fileOffset").GetInt32());
            Assert.Equal("2.0", s.GetProperty("specVersion").GetString());
            Assert.Equal(3, s.GetProperty("headerRevision").GetInt32());
            Assert.Equal("$CFLFSP$", s.GetProperty("imageId").GetString());
            Assert.Equal("0x07004E20", s.GetProperty("imageRevision").GetString());
            Assert.Equal(0x55000u, s.GetProperty("imageSize").GetUInt32());
            Assert.Equal("0xFFD90070", s.GetProperty("imageBase").GetString());
            Assert.Equal("0x3003", s.GetProperty("componentAttribute").GetString());
            Assert.Equal(2, s.GetProperty("apiEntryCount").GetInt32());
            Assert.Equal(0x2B944u, s.GetProperty("cfgRegionOffset").GetUInt32());
            Assert.Equal(0xA82u, s.GetProperty("cfgRegionSize").GetUInt32());
            Assert.Equal("CFLUPD_S", s.GetProperty("cfgTemplateSignature").GetString());
            Assert.Equal(181190L, s.GetProperty("fileLength").GetInt64());

            var t = FindComp(comps, "FSP-T");
            Assert.Equal(0xE10094, t.GetProperty("offset").GetInt32());
            Assert.Equal(0xE11094, t.GetProperty("fileOffset").GetInt32());
            Assert.Equal(0x6000u, t.GetProperty("imageSize").GetUInt32());
            Assert.Equal(1, t.GetProperty("apiEntryCount").GetInt32());

            var m = FindComp(comps, "FSP-M");
            Assert.Equal(0xE16094, m.GetProperty("offset").GetInt32());
            Assert.Equal(0xE17094, m.GetProperty("fileOffset").GetInt32());
            Assert.Equal(0xC0000u, m.GetProperty("imageSize").GetUInt32());
            Assert.Equal("0xFFE16000", m.GetProperty("imageBase").GetString());
            Assert.Equal(0x7BC94u, m.GetProperty("cfgRegionOffset").GetUInt32());
            Assert.Equal(0x5C0u, m.GetProperty("cfgRegionSize").GetUInt32());
            Assert.Equal(2, m.GetProperty("apiEntryCount").GetInt32());
        }

        var (aCode, aOut, _) = InvokeCli("fsp", ApexCap, "--json");
        Assert.Equal(0, aCode);
        using (var doc = JsonDocument.Parse(aOut))
        {
            var comps = doc.RootElement.GetProperty("components");
            Assert.Equal(3, comps.GetArrayLength());
            var s = FindComp(comps, "FSP-S");
            Assert.Equal(0x1D90104, s.GetProperty("offset").GetInt32());
            Assert.Equal(0x1D91104, s.GetProperty("fileOffset").GetInt32());
            Assert.Equal("$CMLFSP$", s.GetProperty("imageId").GetString());
            Assert.Equal("2.1", s.GetProperty("specVersion").GetString());
            Assert.Equal(4, s.GetProperty("headerRevision").GetInt32());
            Assert.Equal("0x09033050", s.GetProperty("imageRevision").GetString());
            Assert.Equal(0x7E000u, s.GetProperty("imageSize").GetUInt32());
            Assert.Equal("0xFFD90070", s.GetProperty("imageBase").GetString());
            Assert.Equal(0x30EF4u, s.GetProperty("cfgRegionOffset").GetUInt32());
            Assert.Equal(0xAD8u, s.GetProperty("cfgRegionSize").GetUInt32());
            Assert.Equal("CMLUPD_S", s.GetProperty("cfgTemplateSignature").GetString());

            var m = FindComp(comps, "FSP-M");
            Assert.Equal(0x1E20094, m.GetProperty("offset").GetInt32());
            Assert.Equal(0x1E21094, m.GetProperty("fileOffset").GetInt32());
            Assert.Equal("0xFFE20000", m.GetProperty("imageBase").GetString());
            Assert.Equal(0xE0000u, m.GetProperty("imageSize").GetUInt32());
            var t = FindComp(comps, "FSP-T");
            Assert.Equal(0x10000u, t.GetProperty("imageSize").GetUInt32());
        }

        var (tCode, tOut, _) = InvokeCli("fsp", GeneCap);
        Assert.Equal(0, tCode);
        Assert.Contains("FSP Map:", tOut);
        Assert.Contains("FSP-S", tOut);
        Assert.Contains("D90104", tOut);
        Assert.Contains("D91104", tOut);
        Assert.Contains("CFLUPD_S", tOut);
        Assert.Contains("FV base + 0x94", tOut);
    }

    [Fact]
    public void Cli_Fsp_Map_Z890_ReportsMtlFsp24()
    {
        if (!File.Exists(Z890Cap)) return;

        var (code, outText, _) = InvokeCli("fsp", Z890Cap, "--json");
        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(outText);
        var root = doc.RootElement;
        Assert.Equal(3, root.GetProperty("fspCount").GetInt32());
        var comps = root.GetProperty("components");
        var s = FindComp(comps, "FSP-S");
        Assert.Equal("$MTLFSP$", s.GetProperty("imageId").GetString());
        Assert.Equal("2.4", s.GetProperty("specVersion").GetString());
        Assert.Equal(7, s.GetProperty("headerRevision").GetInt32());
        Assert.Equal("MTL", root.GetProperty("setLabel").GetString()!.Split(' ')[0]);
        Assert.Equal("MTLUPD_S", s.GetProperty("cfgTemplateSignature").GetString());
        Assert.Equal(0x70000u, s.GetProperty("imageSize").GetUInt32());
        Assert.Equal("0xFFD80000", s.GetProperty("imageBase").GetString());
        Assert.Equal(0x1F50u, s.GetProperty("cfgRegionSize").GetUInt32());
    }

    [Fact]
    public void Cli_Fsp_Map_HeaderlessBoards_ReportBareModules()
    {
        if (File.Exists(Z370Cap))
        {
            var (code, outText, _) = InvokeCli("fsp", Z370Cap, "--json");
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(outText);
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("fspCount").GetInt32());
            Assert.True(root.GetProperty("headerless").GetBoolean());
            Assert.Equal("Headerless", root.GetProperty("packaging").GetString());
            var bare = root.GetProperty("bareModules");
            JsonElement? m = null;
            foreach (var b in bare.EnumerateArray())
                if (m == null && b.GetProperty("guid").GetString() == "A8499E65-A6F6-48B0-96DB-45C266030D83" && b.GetProperty("size").GetInt32() == 418906)
                    m = b;
            Assert.NotNull(m);
            Assert.Equal(0xE4F878, m!.Value.GetProperty("offset").GetInt32());
            Assert.Equal(0xE50078, m.Value.GetProperty("fileOffset").GetInt32()); // 0x800 CAP header
            Assert.Equal("TE", m.Value.GetProperty("format").GetString());
            Assert.Contains("version unknown", m.Value.GetProperty("versionNote").GetString()!);
            Assert.Contains("headerless", root.GetProperty("summary").GetString()!);
        }

        if (File.Exists(X299Cap))
        {
            var (code, outText, _) = InvokeCli("fsp", X299Cap, "--json");
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(outText);
            var bare = doc.RootElement.GetProperty("bareModules");
            bool found = false;
            foreach (var b in bare.EnumerateArray())
            {
                if (!found && b.GetProperty("guid").GetString() == "A8499E65-A6F6-48B0-96DB-45C266030D83")
                {
                    Assert.Equal(346758, b.GetProperty("size").GetInt32());
                    Assert.Equal(0xE4A788, b.GetProperty("offset").GetInt32());
                    Assert.Equal(0xE4AF88, b.GetProperty("fileOffset").GetInt32());
                    found = true;
                }
            }
            Assert.True(found, "X299 must report A8499E65 346,758 B");
        }

        if (File.Exists(C621Cap))
        {
            var (code, outText, _) = InvokeCli("fsp", C621Cap, "--json");
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(outText);
            var bare = doc.RootElement.GetProperty("bareModules");
            bool preMem = false, siInit = false;
            foreach (var b in bare.EnumerateArray())
            {
                if (b.GetProperty("guid").GetString() == "A8499E65-A6F6-48B0-96DB-45C266030D83")
                {
                    Assert.Equal(76898, b.GetProperty("size").GetInt32());
                    Assert.Equal(0x1CFE370, b.GetProperty("offset").GetInt32());
                    Assert.Equal(0x1CFEB70, b.GetProperty("fileOffset").GetInt32());
                    Assert.Equal("PE32", b.GetProperty("format").GetString());
                    preMem = true;
                }
                if (b.GetProperty("guid").GetString() == "299D6F8B-2EC9-4E40-9EC6-DDAA7EBF5FD9")
                {
                    Assert.Equal(45126, b.GetProperty("size").GetInt32());
                    Assert.Equal(0x1CF3328, b.GetProperty("offset").GetInt32());
                    Assert.Equal("PE32", b.GetProperty("format").GetString());
                    siInit = true;
                }
            }
            Assert.True(preMem, "C621 must report A8499E65 76,898 B");
            Assert.True(siInit, "C621 must report 299D6F8B 45,126 B");
        }
    }

    [Fact]
    public void Cli_Fsp_Compare_GeneVsApex_ReportsSpecSizeBaseCfgDeltas()
    {
        if (!File.Exists(GeneCap) || !File.Exists(ApexCap)) return;

        var (code, outText, _) = InvokeCli("fsp", "compare", GeneCap, ApexCap, "--json");
        Assert.Equal(0, code);
        using (var doc = JsonDocument.Parse(outText))
        {
            var comps = doc.RootElement.GetProperty("components");
            var s = FindComp(comps, "FSP-S");
            Assert.True(s.GetProperty("specChanged").GetBoolean());
            Assert.True(s.GetProperty("headerRevisionChanged").GetBoolean());
            Assert.True(s.GetProperty("imageSizeChanged").GetBoolean());
            Assert.False(s.GetProperty("imageBaseChanged").GetBoolean());
            Assert.Equal(86, s.GetProperty("cfgSizeDelta").GetInt32());
            Assert.Equal(1386, s.GetProperty("cfgDiffBytes").GetInt32());
            Assert.Equal(2658, s.GetProperty("cfgDiffCommonBytes").GetInt32());
            Assert.Equal(167936L, s.GetProperty("imageSizeDelta").GetInt64());

            var m = FindComp(comps, "FSP-M");
            Assert.True(m.GetProperty("imageBaseChanged").GetBoolean());
            Assert.Equal(88, m.GetProperty("cfgSizeDelta").GetInt32());
            Assert.Equal(419, m.GetProperty("cfgDiffBytes").GetInt32());
            Assert.Equal(1408, m.GetProperty("cfgDiffCommonBytes").GetInt32());
            Assert.Equal(131072L, m.GetProperty("imageSizeDelta").GetInt64());

            var t = FindComp(comps, "FSP-T");
            Assert.Equal(-2, t.GetProperty("cfgSizeDelta").GetInt32());
            Assert.Equal(10, t.GetProperty("cfgDiffBytes").GetInt32());
            Assert.Equal(64, t.GetProperty("cfgDiffCommonBytes").GetInt32());

            string deltas = string.Join("|", doc.RootElement.GetProperty("deltas").EnumerateArray().Select(d => d.GetString()));
            Assert.Contains("spec 2.0->2.1", deltas);
            Assert.Contains("786,432->917,504", deltas);
            Assert.Contains("0xFFE16000->0xFFE20000", deltas);
            Assert.Contains("+86 B", deltas);
            Assert.Contains("+88 B", deltas);
            Assert.Contains("-2 B", deltas);
        }

        var (tCode, tOut, _) = InvokeCli("fsp", "compare", GeneCap, ApexCap);
        Assert.Equal(0, tCode);
        Assert.Contains("FSP Compare:", tOut);
        Assert.Contains("2.0->2.1", tOut);
        Assert.Contains("3->4", tOut);
        Assert.Contains("1386/2658", tOut);
        Assert.Contains("419/1408", tOut);
        Assert.Contains("0xFFE16000->0xFFE20000", tOut);
    }

    [Fact]
    public void Cli_Fsp_CheckSwap_DemonstratedPair_ReviewWithProfile()
    {
        if (!File.Exists(GeneCap) || !File.Exists(ApexCap)) return;

        var (code, outText, _) = InvokeCli("fsp", "check-swap", GeneCap, ApexCap, "--json");
        Assert.Equal(0, code);
        using (var doc = JsonDocument.Parse(outText))
        {
            var root = doc.RootElement;
            Assert.Equal("REVIEW", root.GetProperty("verdict").GetString());
            Assert.Equal("cml-on-300s14", root.GetProperty("profile").GetString());
            var checks = root.GetProperty("checks").EnumerateArray().ToList();
            Assert.True(checks.Any(c => c.GetProperty("severity").GetString() == "PROFILE"
                                        && c.GetProperty("detail").GetString()!.Contains("cml-on-300s14")));
            Assert.True(checks.Any(c => c.GetProperty("name").GetString() == "fit FSP-M"
                                        && c.GetProperty("severity").GetString() == "WARN"
                                        && c.GetProperty("detail").GetString()!.Contains("451,396")));
            Assert.True(checks.Any(c => c.GetProperty("name").GetString() == "UPD template FSP-S"
                                        && c.GetProperty("severity").GetString() == "WARN"
                                        && c.GetProperty("detail").GetString()!.Contains("+86 B")));
            string missing = string.Join("|", root.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
            Assert.Contains("translation shim", missing);
            Assert.Contains("no bytes written", root.GetProperty("summary").GetString()!);
        }

        var (tCode, tOut, _) = InvokeCli("fsp", "check-swap", GeneCap, ApexCap);
        Assert.Equal(0, tCode);
        Assert.Contains("report-only, no bytes written", tOut);
        Assert.Contains("cml-on-300s14", tOut);
        Assert.Contains("UPD template FSP-S", tOut);
        Assert.Contains("Verdict: REVIEW", tOut);
    }

    [Fact]
    public void Cli_Fsp_CheckSwap_BlocksHeaderlessTarget_AndOversizeDonor()
    {
        if (File.Exists(Z370Cap) && File.Exists(ApexCap))
        {
            var (code, outText, _) = InvokeCli("fsp", "check-swap", Z370Cap, ApexCap, "--json");
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(outText);
            Assert.Equal("BLOCKED", doc.RootElement.GetProperty("verdict").GetString());
            var checks = doc.RootElement.GetProperty("checks").EnumerateArray().ToList();
            Assert.True(checks.Any(c => c.GetProperty("severity").GetString() == "BLOCKED"
                                        && c.GetProperty("name").GetString() == "target FSP headers"
                                        && c.GetProperty("detail").GetString()!.Contains("headerless")));
        }

        if (File.Exists(GeneCap) && File.Exists(MaxXiiExtremeCap))
        {
            var (code, outText, _) = InvokeCli("fsp", "check-swap", GeneCap, MaxXiiExtremeCap, "--json");
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(outText);
            Assert.Equal("BLOCKED", doc.RootElement.GetProperty("verdict").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("profile").ValueKind);
            var checks = doc.RootElement.GetProperty("checks").EnumerateArray().ToList();
            Assert.True(checks.Any(c => c.GetProperty("name").GetString() == "fit FSP-M"
                                        && c.GetProperty("severity").GetString() == "BLOCKED"
                                        && c.GetProperty("detail").GetString()!.Contains("824,724")
                                        && c.GetProperty("detail").GetString()!.Contains("786,432")));
            string missing = string.Join("|", doc.RootElement.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
            Assert.Contains("824,724", missing);
            Assert.Contains("786,432", missing);
        }
    }

    // ================================================================ recipe tests

    [Fact]
    public void Recipe_IntelFspSwapPlan_IsPlainReportOnly_AndNeverThrowsOnNeutral()
    {
        var recipes = UefiEngineBootstrap.CreateRecipes();
        var recipe = recipes.FirstOrDefault(r => r.Id == "uefi.intel-fsp-swap-plan");
        Assert.NotNull(recipe);
        Assert.True(recipe is not IParameterizedModRecipe, "report-only recipe must be a plain IModRecipe");
        Assert.True(recipe!.Name.Length <= 90, "recipe Name must fit the 90-char UI budget");
        Assert.Contains("report-only", recipe.Name);

        byte[] neutral = NeutralBareFv();
        var image = (UefiFirmwareImage)Engine.Load(neutral, "neutral-bare.rom",
            new ContainerInfo { PayloadLength = neutral.Length }, Codecs);

        ModRecipePreview? prev = null;
        Assert.NotNull(prev = recipe.Preview(image));
        Assert.False(prev!.IsApplicable);
        Assert.True(prev.Summary.Length > 0);
        Assert.Contains("No Intel FSP", prev.Summary);

        ModRecipeResult? res = null;
        Assert.NotNull(res = recipe.BuildPlan(image));
        Assert.False(res!.Success);
        Assert.True(res.Plan.IsEmpty);
    }

    [Fact]
    public void Recipe_IntelFspSwapPlan_OnRealRoms_PrintsMapAndVerdict_EmptyPlan()
    {
        if (!File.Exists(GeneCap)) return;
        var recipe = UefiEngineBootstrap.CreateRecipes().First(r => r.Id == "uefi.intel-fsp-swap-plan");

        var geneFw = CliRuntime.LoadFirmware(GeneCap);
        Assert.NotNull(geneFw.Image);
        var prev = recipe.Preview(geneFw.Image!);
        Assert.True(prev.IsApplicable);
        Assert.Contains("FSP map:", prev.Summary);
        Assert.Contains("CFL 2.0/hrev3", prev.Summary);
        Assert.Contains("$CFLFSP$", prev.Summary);
        Assert.Contains("cml-on-300s14", prev.Summary);
        Assert.Contains("Swap verdict:", prev.Summary);
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("FSP-S") && s.Contains("CFLUPD_S")), "steps must list FSP-S / UPD template");
        Assert.True(prev.PlannedSteps.Any(s => s.Contains("Report-only") && s.Contains("empty plan")));
        Assert.True(prev.Warnings.Any(w => w.Contains("never emits FSP or shim bytes")));

        var plan = recipe.BuildPlan(geneFw.Image!);
        Assert.True(plan.Success);
        Assert.True(plan.Plan.IsEmpty, "report-only recipe must return an empty plan");
        Assert.Equal(0, plan.Plan.Operations.Count);
        Assert.Contains("empty plan", plan.Summary);
        Assert.Contains("cml-on-300s14", plan.Summary);

        if (File.Exists(Z890Cap))
        {
            var z890 = CliRuntime.LoadFirmware(Z890Cap);
            var zp = recipe.Preview(z890.Image!);
            Assert.True(zp.IsApplicable);
            Assert.Contains("$MTLFSP$", zp.Summary);
            Assert.Contains("BLOCKED", zp.Summary);
            Assert.Contains("no verified swap profile", zp.Summary);
        }

        if (File.Exists(Z370Cap))
        {
            var z370 = CliRuntime.LoadFirmware(Z370Cap);
            var hp = recipe.Preview(z370.Image!);
            Assert.True(hp.IsApplicable);
            Assert.Contains("headerless", hp.Summary);
            Assert.Contains("BLOCKED", hp.Summary);
        }
    }

    // ================================================================ helpers

    private static JsonElement FindComp(JsonElement comps, string component)
    {
        foreach (var c in comps.EnumerateArray())
            if (c.GetProperty("component").GetString() == component) return c;
        throw new AssertFailedException($"Component {component} not present in JSON output.");
    }

    private static byte[] NeutralBareFv()
    {
        byte[] buf = new byte[0x1000];
        buf.AsSpan().Fill(0xFF);
        new Guid("8C8CE578-8A3D-4F1C-9935-896185C32DD3").ToByteArray().CopyTo(buf, 0x10);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0x20, 8), (ulong)buf.Length);
        Encoding.ASCII.GetBytes("_FVH").CopyTo(buf, 0x28);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x2C, 4), 0x00000800u);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x30, 2), 0x0048);
        buf[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x38, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(buf.AsSpan(0, 0x48), 0x32);
        return buf;
    }

    private static (int ExitCode, string StdOut, string StdErr) InvokeCli(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        try
        {
            Console.SetOut(swOut);
            Console.SetError(swErr);
            int code = CliDispatcher.Run(args);
            return (code, swOut.ToString(), swErr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }
}
