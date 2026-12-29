using System.Buffers.Binary;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Common.Primitives;
using BiosStudio.Engines.Uefi;
using BiosStudio.Engines.Uefi.Ffs;
using BiosStudio.Engines.Uefi.Microcode;
using BiosStudio.Engines.Uefi.Recipes;

namespace BiosStudio.Tests;

/// <summary>
/// Tests for the Chinese-forum derived recipe wave (2026-12-30):
///  - uefi.xeon-e5-v3-turbo-unlock: invalidates Intel Haswell-EP 0x000306F2 microcode updates
///    (ext-format signature at +0x0C and sub-header mirror at +0x54, checksum at +0x10; classic-format
///    signature at +0x04, checksum at +0x08) without touching other microcodes.
/// </summary>
public sealed class ZhModRecipeTests
{
    private static readonly CodecRegistry Codecs = CodecsBootstrap.CreateDefaultRegistry();
    private static readonly UefiFirmwareEngine Engine = new();

    // ------------------------------------------------------------------ synthetic microcode

    /// <summary>Modern "ext" layout (as in ASUS X99-A 4101): version dword 1, sig at +0x0C + sub-header mirror at +0x54, checksum +0x10.</summary>
    private static byte[] ExtMicrocode(uint cpuid, byte rev = 0x43, int total = 0x600, bool mirror = true)
    {
        byte[] mc = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x00, 4), 1);          // header version
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x04, 4), rev);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x08, 4), 0x03012019);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), cpuid);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 1);          // loader revision
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), 0x6F);       // platform flags
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), (uint)(total - 0x30)); // data size
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x20, 4), (uint)total);
        for (int i = 0x30; i < total; i++) mc[i] = (byte)((i * 7 + 0x11) & 0xFF);
        if (mirror)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x50, 4), 1);      // sub-header version
            BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x54, 4), cpuid);  // sub-header signature mirror
        }
        uint sum = 0;
        for (int i = 0; i < total; i += 4) sum += BinaryPrimitives.ReadUInt32LittleEndian(mc.AsSpan(i, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), unchecked(0u - sum));
        return mc;
    }

    /// <summary>Classic layout: sig at +0x04, checksum at +0x08, loader at +0x0C, data start at +0x14.</summary>
    private static byte[] ClassicMicrocode(uint cpuid, int total = 0x400)
    {
        byte[] mc = new byte[total];
        mc[0] = 0x01; mc[1] = 0x20; mc[2] = 0x25; mc[3] = 0x20;
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x04, 4), cpuid);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x0C, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x10, 4), 0x01);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x14, 4), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x18, 4), (uint)(total - 0x30));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x1C, 4), (uint)total);
        for (int i = 0x30; i < total; i++) mc[i] = (byte)((i + 0x20) & 0xFF);
        uint sum = 0;
        for (int i = 0; i < total; i += 4) sum += BinaryPrimitives.ReadUInt32LittleEndian(mc.AsSpan(i, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(mc.AsSpan(0x08, 4), unchecked(0u - sum));
        return mc;
    }

    /// <summary>Minimal FV holding one Intel microcode FFS file per supplied blob (or none).</summary>
    private static byte[] BuildFv(params byte[][] ucodeBlobs)
    {
        var files = new List<byte[]>();
        foreach (var blob in ucodeBlobs)
            files.Add(FfRebuilder.BuildFfsFile(UefiGuids.IntelMicrocodeFfsGuid, 0x01, blob, useDataChecksum: true));

        int fvLen = 0x4000;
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
            Buffer.BlockCopy(f, 0, fv, p, f.Length);
            p = 0x48 + UefiGuids.Align8((p + f.Length) - 0x48);
        }
        return fv;
    }

    private static UefiFirmwareImage Load(byte[] rom) =>
        (UefiFirmwareImage)Engine.Load(rom, "zhmod_test.rom", new ContainerInfo { PayloadLength = rom.Length }, Codecs);

    // ------------------------------------------------------------------ tests

    [Fact]
    public void XeonE5v3_ExtFormat_InvalidatesOnlyHaswellEp_AndKeepsChecksumsValid()
    {
        byte[] rom = BuildFv(ExtMicrocode(0x000306F2u), ExtMicrocode(0x000406F1u, rev: 0x36));
        var img = Load(rom);
        var recipe = new XeonE5v3TurboUnlockRecipe();

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, "preview should be applicable with a 0x306F2 microcode present");
        Assert.True(prev.PlannedSteps.Count == 1, $"expected 1 planned step, got {prev.PlannedSteps.Count}");
        Assert.True(prev.PlannedSteps[0].Contains("0x306F2"), "planned step names the 0x306F2 target");
        Assert.True(prev.Warnings.Count >= 2, "ratio-programming + backup warnings present");
        Assert.True(prev.RiskLevel == SecuritySeverity.Warning, "risk level should be Warning");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan should succeed");
        // ext entry: sig @0x0C, mirror sig @0x54, checksum @0x10 -> 3 ops
        Assert.True(res.Plan.Operations.Count == 3, $"expected 3 ops, got {res.Plan.Operations.Count}");
        Assert.True(res.Plan.Operations.All(o => o.Kind == PatchOperationKind.OverwriteBytes), "all ops are OverwriteBytes");
        Assert.True(res.Plan.Operations.All(o => o.TargetSectionOffset < 0), "raw in-place offsets");

        var build = FfRebuilder.ApplyPlan(img.RawBytes, res.Plan, Codecs);
        Assert.True(build.Success, build.Error ?? "ApplyPlan failed");
        Assert.True(build.Verification.Passed, "post-write verification should pass");

        var hits = new IntelMicrocodeEngine().ScanBytes(build.OutputBytes);
        Assert.True(hits.All(h => h.Sig != 0x000306F2 && !h.Sigs.Contains(0x000306F2u)),
            "no 0x306F2 microcode should remain after apply");
        Assert.True(hits.Any(h => h.Sig == 0x000406F1u), "the other (0x406F1) microcode must be untouched");
    }

    [Fact]
    public void XeonE5v3_ClassicFormat_UsesSigAt04_AndChecksumAt08()
    {
        byte[] rom = BuildFv(ClassicMicrocode(0x000306F2u));
        var img = Load(rom);
        var recipe = new XeonE5v3TurboUnlockRecipe();

        var prev = recipe.Preview(img);
        Assert.True(prev.IsApplicable, "classic-format 0x306F2 microcode should be detected");

        var res = recipe.BuildPlan(img);
        Assert.True(res.Success, res.Error ?? "BuildPlan should succeed");
        Assert.True(res.Plan.Operations.Count == 2, $"classic entry: sig @0x04 + checksum @0x08 = 2 ops, got {res.Plan.Operations.Count}");
        Assert.True(res.Plan.Operations.Any(o => o.NewBytes.SequenceEqual(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }) && (o.Offset & 3) == 0),
            "classic-format signature dword is one of the planned overwrites");

        var build = FfRebuilder.ApplyPlan(img.RawBytes, res.Plan, Codecs);
        Assert.True(build.Success, build.Error ?? "ApplyPlan failed");
        var hits = new IntelMicrocodeEngine().ScanBytes(build.OutputBytes);
        Assert.True(hits.All(h => h.Sig != 0x000306F2u && !h.Sigs.Contains(0x000306F2u)),
            "classic 0x306F2 signature must no longer match after apply");
        Assert.False(recipe.Preview(Load(build.OutputBytes)).IsApplicable, "recipe must be idempotent (nothing left to invalidate)");
    }

    [Fact]
    public void XeonE5v3_NotApplicable_OnOtherMicrocodesOrEmptyImage()
    {
        var recipe = new XeonE5v3TurboUnlockRecipe();

        var other = recipe.Preview(Load(BuildFv(ClassicMicrocode(0x000306A9u))));
        Assert.False(other.IsApplicable, "non-Haswell-EP microcode must not be targeted");
        Assert.True(!recipe.BuildPlan(Load(BuildFv(ClassicMicrocode(0x000306A9u)))).Success, "BuildPlan must refuse");

        var empty = recipe.Preview(Load(BuildFv()));
        Assert.False(empty.IsApplicable, "no microcode image must be not applicable");
    }
}
