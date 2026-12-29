using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;

namespace BiosStudio.Tests;

public sealed class CorePrimitivesTests
{
    [Fact]
    public void Checksums_Sum8_Sum16_Sum32_Fletcher32_Crc16_Crc32()
    {
        byte[] buf8 = [0x12, 0x34, 0x56, 0x00];
        Checksums.FixSum8InPlace(buf8, 3);
        Assert.True(Checksums.VerifySum8(buf8));

        byte[] buf16 = [0x12, 0x34, 0x56, 0x78, 0x00, 0x00];
        Checksums.FixSum16LEInPlace(buf16, 4);
        Assert.True(Checksums.VerifySum16LE(buf16));

        byte[] buf32 = new byte[8];
        BinaryCursor.WriteU32LE(buf32, 0, 0x12345678u);
        BinaryCursor.WriteU32LE(buf32, 4, unchecked(0u - 0x12345678u));
        Assert.True(Checksums.VerifySum32LE(buf32));

        // Standard "123456789" test vectors
        ReadOnlySpan<byte> vector = "123456789"u8;
        Assert.Equal((ushort)0xBB3D, Checksums.Crc16Arc(vector));
        Assert.Equal(0xCBF43926u, Checksums.Crc32(vector));
        Assert.NotEqual(0u, Checksums.Fletcher32(vector));
    }

    [Fact]
    public void Splicer_InsertDeleteRoundTrip_RestoresExactBytes()
    {
        byte[] orig = [0x01, 0x02, 0x0A, 0x82, 0x46, 0x02, 0x05, 0x10, 0x29, 0x02, 0xFF];
        var pass1 = new List<SpliceEvent>
        {
            new() { Off = 6, Next = [0x29, 0x02], Desc = "insert early end" },
            new() { Off = 8, Prev = [0x29, 0x02], Desc = "delete closing end" },
        };

        var (m1, w1) = Splicer.Materialize(orig, pass1, out var outOffs);
        Assert.Equal(0, w1.Count);
        Assert.Equal(orig.Length, m1.Length);
        Assert.False(m1.AsSpan().SequenceEqual(orig));

        var pass2 = new List<SpliceEvent>();
        for (int i = 0; i < pass1.Count; i++)
        {
            var e = pass1[i];
            if (e.Next.Length > 0) pass2.Add(new SpliceEvent { Off = outOffs[i], Prev = e.Next });
            else pass2.Add(new SpliceEvent { Off = outOffs[i], Next = e.Prev });
        }

        var (restored, w2) = Splicer.Materialize(m1, pass2);
        Assert.Equal(0, w2.Count);
        Assert.SequenceEqual<byte>(orig, restored);
    }

    [Fact]
    public void BlobDoc_CopyOnWrite_ApplyAndUndo()
    {
        byte[] orig = [0x10, 0x20, 0x30, 0x40];
        var doc = new BlobDoc(orig, "test");
        Assert.False(doc.IsDirty);

        Assert.True(doc.Apply(1, [0xAA, 0xBB], "patch"));
        Assert.True(doc.IsDirty);
        Assert.Equal((byte)0x20, orig[1]); // original untouched
        Assert.Equal((byte)0xAA, doc.Work[1]);
        Assert.Equal((byte)0xBB, doc.Work[2]);

        Assert.True(doc.Undo());
        Assert.False(doc.IsDirty);
        Assert.SequenceEqual<byte>(orig, doc.Work);
    }

    [Fact]
    public void ByteDiff_DetectsRangesAndChecksWindows()
    {
        byte[] a = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] b = [1, 9, 9, 4, 5, 6, 0, 8];

        var diff = ByteDiff.Compare(a, b);
        Assert.False(diff.IsIdentical);
        Assert.Equal(3L, diff.TotalChangedBytes);
        Assert.Equal(2, diff.Ranges.Count);
        Assert.Equal(new DiffRange(1, 3), diff.Ranges[0]);
        Assert.Equal(new DiffRange(6, 7), diff.Ranges[1]);

        Assert.True(ByteDiff.AllWithinWindows(diff, [(1, 3), (6, 8)]));
        Assert.False(ByteDiff.AllWithinWindows(diff, [(1, 3)]));
    }

    [Fact]
    public void SetupVarRef_FormatsSetupVarAndRuEfiCommands()
    {
        var vref = new SetupVarRef
        {
            VarStoreName = "CpuSetup",
            ByteOffset = 0x43,
            BitWidth = 8,
        };
        Assert.Equal("setup_var_cv CpuSetup:0x43 0x1 0x0", vref.FormatSetupVarCommand(0));
        Assert.Contains("CpuSetup", vref.FormatRuEfiHint(0)!);
    }

    [Fact]
    public void SecurityReport_ChecksModifiedProtectedRanges()
    {
        var report = new SecurityReport();
        report.ProtectedRanges.Add(new ProtectedRange
        {
            Name = "BootGuard IBB0",
            Offset = 0xF00000,
            Length = 0x100000,
            Severity = SecuritySeverity.CriticalBrickRisk,
            Reason = "Hashed by BPM __IBBS__",
        });

        Assert.Equal(0, report.CheckModifiedRanges([(0x100000, 0x2000)]).Count);
        Assert.Equal(1, report.CheckModifiedRanges([(0xF80000, 0x100)]).Count);
    }
}
