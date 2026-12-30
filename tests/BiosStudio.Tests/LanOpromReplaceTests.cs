using System.Buffers.Binary;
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
/// uefi.lan-oprom-replace: the AMI CSM module (A062CF1F) oprom-record-table helper
/// (<see cref="CsmOpromTable"/> / <see cref="CsmInnerStream"/>) and the recipe.
/// Synthetic tests build a real UEFI FV with an AMI Setup marker file (so the image classifies as
/// Aptio), a CSM FFS file whose COMPRESSION [RAW] section decodes to PE32|RAW(oprom records)|UI
/// "CSMCORE", and synthetic legacy PCI option ROMs (0x55AA + PCIR). Real-fixture tests are skipped
/// when the local corpus (BIOSANYTHING_FIXTURES) is absent.
/// </summary>
public sealed class LanOpromReplaceTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();
    private const string RecipeId = "uefi.lan-oprom-replace";

    // ---------------------------------------------------------------- synthetic ROM / container builders

    /// <summary>Legacy PCI option ROM: 0x55AA, init size byte, PCIR at 0x40 (structure length 24, code type 0).</summary>
    private static byte[] BuildLegacyRom(
        ushort vid, ushort did, int sizeBytes, string banner = "", byte codeType = 0,
        bool badChecksum = false, byte[]? classBytes = null)
    {
        Assert.True(sizeBytes >= 1024 && sizeBytes % 512 == 0 && sizeBytes / 512 <= 0xFF, "synthetic ROM size");
        int blocks = sizeBytes / 512;
        var buf = new byte[sizeBytes];
        buf[0] = 0x55;
        buf[1] = 0xAA;
        buf[2] = (byte)blocks;
        const int pcir = 0x40;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x18, 2), pcir);
        Encoding.ASCII.GetBytes("PCIR").CopyTo(buf, pcir);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pcir + 4, 2), vid);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pcir + 6, 2), did);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pcir + 0x0A, 2), 24); // structure length
        buf[pcir + 0x0C] = 0x03;
        byte[] cls = classBytes ?? [0x02, 0x00, 0x00];
        buf[pcir + 0x0D] = cls[0];
        buf[pcir + 0x0E] = cls[1];
        buf[pcir + 0x0F] = cls[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pcir + 0x10, 2), (ushort)blocks); // image length
        buf[pcir + 0x14] = codeType;
        buf[pcir + 0x15] = 0x80; // last image
        if (!string.IsNullOrEmpty(banner)) Encoding.ASCII.GetBytes(banner).CopyTo(buf, 0x80);
        int sum = 0;
        foreach (byte b in buf) sum += b;
        buf[^1] = (byte)(buf[^1] - (sum & 0xFF));
        if (badChecksum) buf[^1] = (byte)(buf[^1] + 1);
        return buf;
    }

    private static byte[] BuildRawPayload(params (byte[] Rom, ushort Vid, ushort Did)[] records)
    {
        int total = CsmOpromTable.PrefixLength + 64;
        foreach (var r in records) total += CsmOpromTable.RecordHeaderLength + r.Rom.Length;
        var raw = new byte[total];
        raw[0] = 0x01;
        Encoding.ASCII.GetBytes("IFE$").CopyTo(raw, 0x1A);
        int p = CsmOpromTable.PrefixLength;
        foreach (var r in records)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(p, 2), CsmOpromTable.RecordMarker);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(p + 2, 2), r.Vid);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(p + 4, 2), r.Did);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(p + 6, 4), (uint)r.Rom.Length);
            Buffer.BlockCopy(r.Rom, 0, raw, p + CsmOpromTable.RecordHeaderLength, r.Rom.Length);
            p += CsmOpromTable.RecordHeaderLength + r.Rom.Length;
        }
        for (int i = p; i < raw.Length; i++) raw[i] = (byte)(0xC0 + (i & 0x1F)); // 16-bit code tail pattern
        return raw;
    }

    private static byte[] BuildInner(byte[] rawPayload, int pe32Len = 0x200)
    {
        using var ms = new MemoryStream();
        void Section(byte type, byte[] body)
        {
            while (ms.Length % 4 != 0) ms.WriteByte(0x00);
            int total = 4 + body.Length;
            ms.WriteByte((byte)total);
            ms.WriteByte((byte)(total >> 8));
            ms.WriteByte((byte)(total >> 16));
            ms.WriteByte(type);
            ms.Write(body, 0, body.Length);
        }
        var pe = new byte[pe32Len];
        pe[0] = 0x4D;
        pe[1] = 0x5A;
        for (int i = 2; i < pe.Length; i++) pe[i] = (byte)(0xE0 + (i & 0x0F));
        Section(0x10, pe);
        Section(0x19, rawPayload);
        Section(0x15, Encoding.Unicode.GetBytes("CSMCORE\0"));
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticImage(byte[] inner, bool f2Pack = false, bool amiSetupMarker = true)
    {
        var files = new List<byte[]>();
        if (amiSetupMarker)
        {
            var setupPayload = new byte[0x40];
            setupPayload[0] = 0x4D;
            setupPayload[1] = 0x5A;
            files.Add(FfRebuilder.BuildFfsFile(UefiGuids.AmiSetupFfsGuid, 0x07, setupPayload, 0x10));
        }
        if (inner.Length > 0)
        {
            byte[] comp = new byte[5 + inner.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(comp, (uint)inner.Length);
            comp[4] = 0x00; // "not compressed" (RAW) compression type -> decoded as the inner section stream
            Buffer.BlockCopy(inner, 0, comp, 5, inner.Length);
            byte[] depex = [0x02, 0x29, 0x02];
            files.Add(FfRebuilder.BuildFfsFile(UefiGuids.CsmCoreGuid, 0x07, comp, 0x01, uiName: null, depex: depex));
        }
        if (f2Pack)
        {
            byte[] pack = new byte[0x80];
            pack[0] = 0x55;
            pack[1] = 0xAA;
            files.Add(FfRebuilder.BuildFfsFile(CsmOpromTable.OpromPackGuid, 0x02, pack, 0x19));
        }

        int fvLen = 0x40000;
        var fv = new byte[fvLen];
        Array.Fill(fv, (byte)0xFF);
        Array.Clear(fv, 0, 16);
        Buffer.BlockCopy(UefiGuids.Ffs2GuidBytes, 0, fv, 0x10, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(fv.AsSpan(0x20, 8), (ulong)fvLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x28, 4), UefiGuids.FvSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x2C, 4), 0x000108FFu);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x30, 2), 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(fv.AsSpan(0x34, 2), 0); // ExtHeaderOffset
        fv[0x36] = 0; // Reserved
        fv[0x37] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x38, 4), (uint)(fvLen / 0x1000));
        BinaryPrimitives.WriteUInt32LittleEndian(fv.AsSpan(0x3C, 4), 0x1000);
        Checksums.FixSum16LEInPlace(fv.AsSpan(0, 0x48), 0x32);
        int pos = 0x48;
        foreach (var f in files)
        {
            pos = (pos + 7) & ~7;
            Buffer.BlockCopy(f, 0, fv, pos, f.Length);
            pos += f.Length;
        }
        return fv;
    }

    private static UefiFirmwareImage Load(byte[] rom) =>
        (UefiFirmwareImage)Engine.Load(rom, "synthetic-lan.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

    private static string TempPayload(byte[] bytes, string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), "biosanything-lanoprom-tests");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void AssertBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string? message = null)
    {
        Assert.True(expected.Length == actual.Length && expected.SequenceEqual(actual),
            message ?? $"byte sequences differ (expected {expected.Length} B, actual {actual.Length} B)");
    }

    private static Dictionary<string, string> Params(params (string K, string V)[] pairs) =>
        pairs.ToDictionary(p => p.K, p => p.V, StringComparer.OrdinalIgnoreCase);

    private static readonly byte[] StorageClass = [0x01, 0x04, 0x00];

    private static (byte[] Inner, byte[] LanRom, byte[] RaidRom) SyntheticCsmInner()
    {
        byte[] lan = BuildLegacyRom(0x8086, 0x15A1, 4096, "Initializing Intel(R) Boot Agent GE v1.5.47");
        byte[] raid = BuildLegacyRom(0x8086, 0x2822, 2048, classBytes: StorageClass);
        byte[] raw = BuildRawPayload((lan, 0x8086, 0x15A1), (raid, 0x8086, 0x2822));
        return (BuildInner(raw), lan, raid);
    }

    // ---------------------------------------------------------------- helper: table parse / rebuild

    [Fact]
    public void CsmOpromTable_ParseAndRebuild_RoundTrip()
    {
        byte[] lan = BuildLegacyRom(0x8086, 0x15A1, 4096, "Initializing Intel(R) Boot Agent GE v1.5.47");
        byte[] raid = BuildLegacyRom(0x8086, 0x2822, 2048, classBytes: StorageClass);
        byte[] raw = BuildRawPayload((lan, 0x8086, 0x15A1), (raid, 0x8086, 0x2822));

        var table = CsmOpromTable.TryParse(raw, out string? err);
        Assert.NotNull(table, "parse failed: " + err);
        Assert.Equal(2, table!.Records.Count);
        Assert.Equal(64, table.TailLength);
        Assert.Equal(1, table.IntelLanRecordCount);
        Assert.Equal("8086:15A1", table.Records[0].Identity);
        Assert.Equal("8086:2822", table.Records[1].Identity);
        Assert.True(table.Records[0].IsIntelLan, "record 0 must be the Intel LAN record");
        Assert.False(table.Records[1].IsIntelLan, "RAID record must not be classified as LAN");
        Assert.Equal(4096, table.Records[0].Size);
        Assert.Contains("Boot Agent", table.Records[0].Banner);
        Assert.True(table.Records[0].Rom != null && table.Records[0].Rom!.ChecksumValid, "record PCIR checksum valid");

        // Shrink: 4096 -> 2048; following record and tail shift; everything round-trips.
        byte[] small = BuildLegacyRom(0x8086, 0x15A1, 2048, "AMT128M Module Test");
        Assert.True(table.TryRebuildWithReplacement(0, small, out byte[]? shrunk, out string? serr), serr);
        Assert.Equal(raw.Length - 2048, shrunk!.Length);
        var t2 = CsmOpromTable.TryParse(shrunk, out string? e2);
        Assert.NotNull(t2, "shrunk parse failed: " + e2);
        Assert.Equal(2, t2!.Records.Count);
        Assert.Equal(2048, t2.Records[0].Size);
        Assert.Equal("8086:2822", t2.Records[1].Identity);
        Assert.Equal(2048, t2.Records[1].Size);
        Assert.Equal(64, t2.TailLength);
        byte[] origTail = raw.AsSpan(table.TailOffset).ToArray();
        byte[] newTail = shrunk.AsSpan(t2.TailOffset).ToArray();
        AssertBytes(origTail, newTail);
        byte[] gotSmall = shrunk.AsSpan(t2.Records[0].RomOffset, 2048).ToArray();
        AssertBytes(small, gotSmall);
        byte[] gotRaid = shrunk.AsSpan(t2.Records[1].RomOffset, 2048).ToArray();
        AssertBytes(raid, gotRaid);

        // Same size: payload length unchanged, only the ROM bytes change.
        byte[] same = BuildLegacyRom(0x8086, 0x15A1, 4096, "AMT128M");
        Assert.True(table.TryRebuildWithReplacement(0, same, out byte[]? sameOut, out string? e3), e3);
        Assert.Equal(raw.Length, sameOut!.Length);

        // Oversize / bad index refused.
        byte[] big = BuildLegacyRom(0x8086, 0x15A1, 8192);
        Assert.False(table.TryRebuildWithReplacement(0, big, out byte[]? _, out string? bigErr), "oversize must be refused");
        Assert.Contains("larger than", bigErr ?? "");
        Assert.False(table.TryRebuildWithReplacement(5, same, out byte[]? _, out string? idxErr), "bad index must be refused");
        Assert.Contains("out of range", idxErr ?? "");

        // Malformed payloads are refused.
        byte[] badPrefix = (byte[])raw.Clone();
        badPrefix[0] = 0x02;
        Assert.Null(CsmOpromTable.TryParse(badPrefix, out string? preErr));
        Assert.Contains("prefix", preErr ?? "");
        byte[] badMarker = (byte[])raw.Clone();
        badMarker[CsmOpromTable.PrefixLength] = 0x21;
        Assert.Null(CsmOpromTable.TryParse(badMarker, out string? markErr));
        Assert.Contains("0x0020", markErr ?? "");
    }

    [Fact]
    public void CsmInnerStream_Rebuild_ShiftsRawAndUi_LeavesPe32Untouched()
    {
        var (inner, _, _) = SyntheticCsmInner();
        var stream = CsmInnerStream.TryParse(inner, out string? err);
        Assert.NotNull(stream, "inner parse failed: " + err);
        Assert.Equal(3, stream!.Sections.Count);
        Assert.Equal(0x10, stream.Sections[0].Type);
        Assert.Equal(0x19, stream.RawSection.Type);
        Assert.Equal(0x15, stream.Sections[2].Type);
        Assert.Equal(2, stream.Table.Records.Count);

        byte[] small = BuildLegacyRom(0x11AB, 0x45B9, 2048);
        Assert.True(stream.Table.TryRebuildWithReplacement(0, small, out byte[]? newRaw, out string? rerr), rerr);
        byte[] newInner = stream.RebuildWithRawPayload(newRaw!);
        Assert.Equal(inner.Length - 2048, newInner.Length);
        Assert.Equal(0, newInner.Length % 4, "rebuilt stream must stay 4-byte aligned");

        var re = CsmInnerStream.TryParse(newInner, out string? perr);
        Assert.NotNull(re, "rebuilt inner parse failed: " + perr);
        Assert.Equal(2, re!.Table.Records.Count);
        Assert.Equal(2048, re.Table.Records[0].Size);
        Assert.Equal(2048, re.Table.Records[1].Size);
        Assert.Equal(stream.Table.TailLength, re.Table.TailLength);

        // PE32 section bytes verbatim.
        int peLen = (int)stream.Sections[0].Size;
        AssertBytes(inner.AsSpan(0, peLen), newInner.AsSpan(0, peLen));

        // RAW section header size updated.
        int rawHdr = re.RawSection.Off;
        int newRawSecSize = newInner[rawHdr] | (newInner[rawHdr + 1] << 8) | (newInner[rawHdr + 2] << 16);
        Assert.Equal(4 + newRaw!.Length, newRawSecSize);

        // UI section ("CSMCORE") preserved verbatim at the end.
        int uiLen = (int)stream.Sections[2].Size;
        AssertBytes(inner.AsSpan(inner.Length - uiLen, uiLen), newInner.AsSpan(newInner.Length - uiLen, uiLen));

        // The LAN ROM region now holds the replacement ROM.
        AssertBytes(small, newInner.AsSpan(re.RawPayloadOffset + re.Table.Records[0].RomOffset, small.Length));
    }

    // ---------------------------------------------------------------- synthetic recipe tests

    [Fact]
    public void Recipe_SyntheticCsmImage_Preview_Plan_ApplyPass()
    {
        var (inner, _, _) = SyntheticCsmInner();
        var img = Load(BuildSyntheticImage(inner));
        Assert.Equal(FirmwareFamily.UefiAmiAptio, img.Family);
        var recipe = new LanOpromReplaceRecipe();

        // Preview without rom: applicable, lists records, warnings present.
        var p0 = recipe.Preview(img);
        Assert.True(p0.IsApplicable, p0.Summary);
        Assert.Equal(SecuritySeverity.Warning, p0.RiskLevel);
        Assert.Contains("8086:15A1", p0.Summary);
        Assert.Contains("4,096", p0.Summary);
        Assert.Contains("Intel LAN record", p0.Summary);
        Assert.True(p0.PlannedSteps.Any(s => s.Contains("8086:15A1") && s.Contains("4,096")), "record step present");
        Assert.True(p0.Warnings.Any(w => w.Contains("CSM / Legacy boot")), "CSM/legacy boot warning present");
        Assert.True(p0.Warnings.Any(w => w.Contains("user-supplied")), "user-supplied ROM warning present");
        Assert.True(p0.Warnings.Any(w => w.Contains("verification")), "verification warning present");

        // Valid smaller replacement with mismatching PCIR identity (allowed + warned).
        byte[] repl = BuildLegacyRom(0x11AB, 0x45B9, 2048, "AMT128M Module Test");
        string replPath = TempPayload(repl, "lanoprom_repl_2048.bin");
        var p1 = recipe.Preview(img, Params(("rom", replPath)));
        Assert.True(p1.IsApplicable, p1.Summary);
        Assert.Contains("2,048", p1.Summary);
        Assert.Contains("11AB:45B9", p1.Summary);
        Assert.Contains("-2048 B", p1.Summary);
        Assert.True(p1.Warnings.Any(w => w.Contains("11AB:45B9") && w.Contains("differs")), "identity mismatch warning");

        // Build plan: one ReplaceSectionContent op targeting the CSM compressed section.
        var res = recipe.BuildPlan(img, Params(("rom", replPath)));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(1, res.Plan.Operations.Count);
        var op = res.Plan.Operations[0];
        Assert.Equal(PatchOperationKind.ReplaceSectionContent, op.Kind);
        Assert.True(op.TargetSectionOffset > 0, "target section offset set");
        Assert.True(!string.IsNullOrEmpty(op.TargetNodeId), "target node id set");
        Assert.True(op.EnginePayload is FirmwareNode, "engine payload is the section tree node");
        var parsedNew = CsmInnerStream.TryParse(op.NewBytes, out string? perr);
        Assert.NotNull(parsedNew, "plan NewBytes parse failed: " + perr);
        Assert.Equal(inner.Length - 2048, op.NewBytes.Length);
        Assert.Equal(2048, parsedNew!.Table.Records[0].Size);
        AssertBytes(repl, op.NewBytes.AsSpan(parsedNew.RawPayloadOffset + parsedNew.Table.Records[0].RomOffset, repl.Length));

        // Apply through the engine: verify PASS + reload sees the 2048-B LAN record.
        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error ?? "rebuild failed");
        Assert.True(built.Verification.Passed, "verification failed: " + string.Join("; ", built.Verification.Checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
        Assert.Equal(img.RawBytes.Length, built.OutputBytes.Length);
        var img2 = Load(built.OutputBytes);
        var p2 = recipe.Preview(img2);
        Assert.True(p2.IsApplicable, p2.Summary);
        Assert.Contains("8086:15A1", p2.Summary);
        Assert.Contains("2,048", p2.Summary);
        Assert.DoesNotContain("4,096 B", p2.Summary, "old LAN size must be gone from the table");
        // Second LAN record (RAID) untouched.
        var newInner = CsmInnerStream.TryParse(DecodeCsmInner(built.OutputBytes), out string? ierr);
        Assert.NotNull(newInner, ierr ?? "");
        Assert.Equal(2, newInner!.Table.Records.Count);
        Assert.Equal("8086:2822", newInner.Table.Records[1].Identity);
        Assert.Equal(2048, newInner.Table.Records[1].Size);
    }

    private static byte[]? DecodeCsmInner(byte[] payload)
    {
        var w = new FfWalker(payload, Codecs, eagerDecode: false);
        w.ScanImage();
        foreach (var v in w.Vols)
            foreach (var f in v.Files)
                if (f.ParsedGuid == UefiGuids.CsmCoreGuid)
                    foreach (var s in f.Sections)
                    {
                        if (s.Type is not (0x01 or 0x02)) continue;
                        var dec = w.EnsureDecoded(s);
                        if (dec != null && FfWalker.ParseSectionStream(dec, 0, dec.Length).Any(x => x.Type == 0x19))
                            return dec;
                    }
        return null;
    }

    [Fact]
    public void Recipe_Synthetic_ReplacementValidationRefusals_AndChecksumRepair()
    {
        var (inner, _, _) = SyntheticCsmInner();
        var img = Load(BuildSyntheticImage(inner));
        var recipe = new LanOpromReplaceRecipe();

        // Missing rom.
        var noRom = recipe.BuildPlan(img);
        Assert.False(noRom.Success, "BuildPlan without rom must fail");
        Assert.Contains("rom must be provided", noRom.Error ?? "");

        // Garbage / wrong signature.
        byte[] garbage = new byte[4096];
        Array.Fill(garbage, (byte)0xCC);
        var pg = recipe.Preview(img, Params(("rom", TempPayload(garbage, "lanoprom_garbage.bin"))));
        Assert.False(pg.IsApplicable, "garbage ROM preview must refuse");
        Assert.Contains("Refused", pg.Summary);
        Assert.Contains("0x55AA", pg.Summary);
        var rg = recipe.BuildPlan(img, Params(("rom", TempPayload(garbage, "lanoprom_garbage.bin"))));
        Assert.False(rg.Success);

        // EFI code type (0x03) refused.
        byte[] efi = BuildLegacyRom(0x8086, 0x15A1, 2048, codeType: 0x03);
        string efiPath = TempPayload(efi, "lanoprom_efi_code3.bin");
        var re = recipe.BuildPlan(img, Params(("rom", efiPath)));
        Assert.False(re.Success, "code type 3 must be refused");
        Assert.Contains("code type", re.Error ?? "");

        // Not a multiple of 512.
        byte[] odd = BuildLegacyRom(0x8086, 0x15A1, 2048).Concat(new byte[] { 0x00 }).ToArray();
        var ro = recipe.BuildPlan(img, Params(("rom", TempPayload(odd, "lanoprom_odd.bin"))));
        Assert.False(ro.Success, "non-512-multiple must be refused");
        Assert.Contains("multiple of 512", ro.Error ?? "");

        // Oversize (8192 > 4096 slot) refused in both Preview and BuildPlan.
        byte[] big = BuildLegacyRom(0x8086, 0x15A1, 8192);
        string bigPath = TempPayload(big, "lanoprom_big.bin");
        var pb = recipe.Preview(img, Params(("rom", bigPath)));
        Assert.False(pb.IsApplicable, "oversize preview must refuse");
        Assert.Contains("larger than", pb.Summary);
        var rb = recipe.BuildPlan(img, Params(("rom", bigPath)));
        Assert.False(rb.Success, "oversize must be refused");
        Assert.Contains("larger than", rb.Error ?? "");

        // Index out of range.
        string samePath = TempPayload(BuildLegacyRom(0x8086, 0x15A1, 2048), "lanoprom_same.bin");
        var pi = recipe.Preview(img, Params(("rom", samePath), ("index", "5")));
        Assert.False(pi.IsApplicable, "bad index preview must refuse");
        Assert.Contains("out of range", pi.Summary);
        var ri = recipe.BuildPlan(img, Params(("rom", samePath), ("index", "5")));
        Assert.False(ri.Success);
        Assert.Contains("out of range", ri.Error ?? "");

        // Bad legacy checksum: accepted with a warning and repaired so sum8 == 0.
        byte[] badCk = BuildLegacyRom(0x8086, 0x15A1, 2048, badChecksum: true);
        Assert.NotEqual(0, badCk.Sum(b => (int)b) & 0xFF);
        string badPath = TempPayload(badCk, "lanoprom_badck.bin");
        var rc = recipe.BuildPlan(img, Params(("rom", badPath)));
        Assert.True(rc.Success, rc.Error ?? rc.Summary);
        Assert.True(rc.Warnings.Any(w => w.Contains("checksum was invalid")), "checksum repair warning");
        var parsed = CsmInnerStream.TryParse(rc.Plan.Operations[0].NewBytes, out _);
        Assert.NotNull(parsed);
        var embedded = rc.Plan.Operations[0].NewBytes.AsSpan(parsed!.RawPayloadOffset + parsed.Table.Records[0].RomOffset, 2048).ToArray();
        Assert.Equal(0, embedded.Sum(b => (int)b) & 0xFF, "repaired ROM must sum to 0");
    }

    [Fact]
    public void Recipe_Synthetic_IndexSelectsSecondLanRecord_AndLabelWithoutSetupWarns()
    {
        byte[] lanA = BuildLegacyRom(0x8086, 0x1502, 2048, "Intel Boot Agent A");
        byte[] lanB = BuildLegacyRom(0x8086, 0x1502, 4096, "Intel Boot Agent B");
        byte[] raw = BuildRawPayload((lanA, 0x8086, 0x1502), (lanB, 0x8086, 0x1502));
        var img = Load(BuildSyntheticImage(BuildInner(raw)));
        var recipe = new LanOpromReplaceRecipe();

        var p = recipe.Preview(img);
        Assert.True(p.IsApplicable, p.Summary);
        Assert.Contains("2 Intel LAN record(s)", p.Summary);
        Assert.True(p.PlannedSteps.Any(s => s.Contains("use index=0..1")), "index hint step present");

        string replPath = TempPayload(BuildLegacyRom(0x8086, 0x1502, 2048), "lanoprom_lanb.bin");
        var p1 = recipe.Preview(img, Params(("rom", replPath), ("index", "1")));
        Assert.True(p1.IsApplicable, p1.Summary);
        Assert.Contains("record [1] 8086:1502 (4,096 B)", p1.Summary);

        var res = recipe.BuildPlan(img, Params(("rom", replPath), ("index", "1"), ("label", "Intel LAN Option ROM")));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(1, res.Plan.Operations.Count);
        Assert.True(res.Warnings.Any(w => w.Contains("Setup label") && (w.Contains("skipped") || w.Contains("best-effort"))), "label skipped warning");
        var parsed = CsmInnerStream.TryParse(res.Plan.Operations[0].NewBytes, out _);
        Assert.NotNull(parsed);
        Assert.Equal(2048, parsed!.Table.Records[0].Size);
        Assert.Equal(2048, parsed.Table.Records[1].Size);
    }

    [Fact]
    public void Recipe_Synthetic_NoIntelLan_AndF2Pack_AndNonAptio_NotApplicable()
    {
        var recipe = new LanOpromReplaceRecipe();

        // CSM table with Intel RAID + Realtek LAN only -> no Intel LAN record.
        byte[] raid = BuildLegacyRom(0x8086, 0x2822, 2048, classBytes: StorageClass);
        byte[] realtek = BuildLegacyRom(0x10EC, 0x8168, 2048, "Realtek PXE");
        byte[] raw = BuildRawPayload((raid, 0x8086, 0x2822), (realtek, 0x10EC, 0x8168));
        var noLan = Load(BuildSyntheticImage(BuildInner(raw)));
        var pNo = recipe.Preview(noLan);
        Assert.False(pNo.IsApplicable, "no Intel LAN record must be N/A: " + pNo.Summary);
        Assert.Contains("no Intel (8086) LAN record", pNo.Summary);
        var rNo = recipe.BuildPlan(noLan);
        Assert.False(rNo.Success);

        // Aptio V F2 pack layout: no CSM module, A0327FE0 pack present.
        var packImg = Load(BuildSyntheticImage(Array.Empty<byte>(), f2Pack: true));
        var pPack = recipe.Preview(packImg);
        Assert.False(pPack.IsApplicable, "F2 pack must be N/A: " + pPack.Summary);
        Assert.Contains("not supported yet (pack layout F2)", pPack.Summary);
        var rPack = recipe.BuildPlan(packImg);
        Assert.False(rPack.Success);
        Assert.Contains("not supported yet (pack layout F2)", rPack.Error ?? "");

        // Non-Aptio family gate: a CSM table without the AMI marker classifies as Generic -> N/A.
        var (inner, _, _) = SyntheticCsmInner();
        var generic = Load(BuildSyntheticImage(inner, amiSetupMarker: false));
        Assert.Equal(FirmwareFamily.UefiGeneric, generic.Family);
        var pGen = recipe.Preview(generic);
        Assert.False(pGen.IsApplicable, "non-Aptio must be N/A");
        Assert.Contains("UefiGeneric", pGen.Summary);
    }

    // ---------------------------------------------------------------- real-fixture tests

    private static UefiFirmwareImage? LoadRealPayload(string path, out byte[]? payload)
    {
        payload = null;
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        var det = FirmwareDetector.Detect(raw, Path.GetFileName(path));
        payload = det.Unwrap.Payload;
        return (UefiFirmwareImage)Engine.Load(payload, Path.GetFileName(path), new ContainerInfo { PayloadLength = payload.Length }, Codecs);
    }

    [Fact]
    public void Real_M7I_Stock_WithAmt128m_MatchesModInnerByteForByte()
    {
        string stockPath = RealFixtures.P(@"m7i\MAXIMUS-VII-IMPACT-ASUS-3503.CAP");
        string modInnerPath = RealFixtures.P(@"m7i\ex\mA0.bin");
        string amtPath = RealFixtures.P(@"lanoprom-survey\ex\amt128m_rom.bin");
        var img = LoadRealPayload(stockPath, out _);
        if (img == null || !File.Exists(modInnerPath) || !File.Exists(amtPath)) return;

        var recipe = new LanOpromReplaceRecipe();

        // Preview lists the 8086:15A1 69,632-B Boot Agent record.
        var p0 = recipe.Preview(img);
        Assert.True(p0.IsApplicable, p0.Summary);
        Assert.Contains("8086:15A1", p0.Summary);
        Assert.Contains("69,632", p0.Summary);
        Assert.True(p0.PlannedSteps.Any(s => s.Contains("8086:15A1") && s.Contains("69,632") && s.Contains("Boot Agent")));

        // Plan with the AMT128M ROM (65,536 B <= 69,632 B slot).
        var res = recipe.BuildPlan(img, Params(("rom", amtPath)));
        Assert.True(res.Success, res.Error ?? res.Summary);
        Assert.Equal(1, res.Plan.Operations.Count);
        var op = res.Plan.Operations[0];
        Assert.Equal(PatchOperationKind.ReplaceSectionContent, op.Kind);
        Assert.Equal(416576 - 4096, op.NewBytes.Length);

        var built = img.Rebuild(res.Plan);
        Assert.True(built.Success, built.Error ?? "rebuild failed");
        Assert.True(built.Verification.Passed,
            "verification failed: " + string.Join("; ", built.Verification.Checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
        Assert.Equal(img.RawBytes.Length, built.OutputBytes.Length); // payload (CAP header stripped) preserved

        // KEY: the rebuilt CSM inner payload equals the mod's inner payload byte-for-byte.
        byte[]? outInner = DecodeCsmInner(built.OutputBytes);
        Assert.NotNull(outInner);
        byte[] modInner = File.ReadAllBytes(modInnerPath);
        Assert.Equal(modInner.Length, outInner!.Length);
        AssertBytes(modInner, outInner);

        // The record table of the output has the 65,536-B LAN record + intact RAID/VGA records and tail.
        var tbl = CsmInnerStream.TryParse(outInner, out string? terr);
        Assert.NotNull(tbl, terr ?? "");
        Assert.Equal(3, tbl!.Table.Records.Count);
        Assert.Equal(65536, tbl.Table.Records[0].Size);
        Assert.Equal(120832, tbl.Table.Records[1].Size);
        Assert.Equal(65536, tbl.Table.Records[2].Size);
        Assert.Equal(20923, tbl.Table.TailLength);

        // Label is best-effort on M7I (HII string pool has 0 B slack): warns but succeeds with one op.
        var img2 = LoadRealPayload(stockPath, out _);
        Assert.NotNull(img2);
        var resLabel = recipe.BuildPlan(img2!, Params(("rom", amtPath), ("label", "Intel LAN Option ROM (AMT128M Module Test)")));
        Assert.True(resLabel.Success, resLabel.Error ?? resLabel.Summary);
        Assert.Equal(1, resLabel.Plan.Operations.Count);
        Assert.True(resLabel.Warnings.Any(w => w.Contains("Setup label") && w.Contains("best-effort")), "label skipped warning on M7I");
    }

    [Fact]
    public void Real_F1Boards_ApplyPass_AndUpdateLanRecord()
    {
        string amtPath = RealFixtures.P(@"lanoprom-survey\ex\amt128m_rom.bin");
        if (!File.Exists(amtPath)) return;
        byte[] amt = File.ReadAllBytes(amtPath);

        string[] boards =
        [
            RealFixtures.P(@"older-lga1150\roms\Z97-A-ASUS-2205.cap"),
            RealFixtures.P(@"older-lga1150\roms\MAXIMUS-VII-HERO-ASUS-3503.CAP"),
            RealFixtures.P(@"older-lga1150\roms\Z87-A-ASUS-2103.CAP"), // TIANO-compressed CSM section
        ];
        int checkedBoards = 0;
        foreach (string path in boards)
        {
            var img = LoadRealPayload(path, out _);
            if (img == null) continue;
            var recipe = new LanOpromReplaceRecipe();
            var res = recipe.BuildPlan(img, Params(("rom", amtPath)));
            Assert.True(res.Success, $"{Path.GetFileName(path)}: {res.Error ?? res.Summary}");
            Assert.Equal(1, res.Plan.Operations.Count);
            var built = img.Rebuild(res.Plan);
            Assert.True(built.Success, $"{Path.GetFileName(path)} rebuild failed: {built.Error}");
            Assert.True(built.Verification.Passed,
                $"{Path.GetFileName(path)} verification failed: " +
                string.Join("; ", built.Verification.Checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));

            byte[]? outInner = DecodeCsmInner(built.OutputBytes);
            Assert.NotNull(outInner);
            var tbl = CsmInnerStream.TryParse(outInner, out string? terr);
            Assert.NotNull(tbl, $"{Path.GetFileName(path)}: {terr}");
            var lan = tbl!.Table.Records.Where(r => r.IsIntelLan).ToList();
            Assert.True(lan.Count >= 1, "LAN record present after rebuild");
            var rec = lan[0];
            Assert.Equal(65536, rec.Size);
            byte[] got = outInner!.AsSpan(tbl.RawPayloadOffset + rec.RomOffset, 65536).ToArray();
            AssertBytes(amt, got);
            checkedBoards++;
        }
        Assert.True(checkedBoards >= 1, "expected at least one real F1 fixture (Z97-A / MAXIMUS VII HERO / Z87-A)");
    }

    [Fact]
    public void Real_F2PackBoard_And_NoIntelLanBoard_NotApplicable()
    {
        var recipe = new LanOpromReplaceRecipe();

        // Aptio V A0327FE0 pack board (Z170-A): not supported yet (pack layout F2).
        string z170 = RealFixtures.P(@"lanoprom-survey\dl\z170a\Z170-A-ASUS-3802.CAP");
        var imgF2 = LoadRealPayload(z170, out _);
        if (imgF2 != null)
        {
            var p = recipe.Preview(imgF2);
            Assert.False(p.IsApplicable, "Z170-A F2 pack must be N/A: " + p.Summary);
            Assert.Contains("not supported yet (pack layout F2)", p.Summary);
            var r = recipe.BuildPlan(imgF2);
            Assert.False(r.Success);
            Assert.Contains("not supported yet (pack layout F2)", r.Error ?? "");
        }

        // F1 CSM module present but no Intel LAN record (P8P67: Intel RAID + Realtek/Marvell only).
        string p8p67 = RealFixtures.P(@"older-intel-1155-x58\roms\P8P67-ASUS-3602.ROM");
        var imgNoLan = LoadRealPayload(p8p67, out _);
        if (imgNoLan != null)
        {
            var p = recipe.Preview(imgNoLan);
            Assert.False(p.IsApplicable, "P8P67 (no Intel LAN) must be N/A: " + p.Summary);
            Assert.Contains("no Intel (8086) LAN record", p.Summary);
            var r = recipe.BuildPlan(imgNoLan);
            Assert.False(r.Success);
        }
    }

    [Fact]
    public void RecipeRegistered_WithDeclaredParameters()
    {
        var recipe = UefiEngineBootstrap.CreateRecipes().FirstOrDefault(r => r.Id == RecipeId);
        Assert.NotNull(recipe, "uefi.lan-oprom-replace must be registered");
        var pr = recipe as IParameterizedModRecipe;
        Assert.NotNull(pr, "recipe must expose parameters");
        Assert.True(pr!.Parameters.Any(p => p.Key == "rom"), "rom parameter present");
        Assert.True(pr.Parameters.Any(p => p.Key == "index"), "index parameter present");
        Assert.True(pr.Parameters.Any(p => p.Key == "label"), "label parameter present");
    }
}
