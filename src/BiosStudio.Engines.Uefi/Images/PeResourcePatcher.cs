using System.Buffers.Binary;
using System.Text;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Images;

public sealed class PeRec
{
    public int ContentOff { get; set; }
    public int CurLen { get; set; }
    public byte TypeByte { get; init; }
    public UefiImageSlotMeta Slot { get; set; } = null!;
    public int LeafIdx { get; init; }
}

public sealed class PeLeaf
{
    public int LeafHdr { get; init; }
    public int DataEntryOff { get; init; }
    public long CurSize { get; set; }
    public long CurA { get; set; }
}

public sealed class PeFile
{
    public int Sec10Off { get; init; }
    public int Ssz10 { get; init; }
    public byte[] Pristine { get; init; } = Array.Empty<byte>();
    public byte[] Cur { get; set; } = Array.Empty<byte>();
    public int BlobOff { get; init; }
    public int OptOff { get; init; }
    public int SecDirOff { get; init; }
    public int Nsec { get; init; }
    public int SecAlign { get; init; }
    public int FileAlign { get; init; }
    public int SidOff { get; init; }
    public int SoIOff { get; init; }
    public long SID { get; set; }
    public int RsrcVSizeOff { get; init; }
    public int RsrcRawOff { get; init; }
    public int RsrcVAOff { get; init; }
    public int RelocVAOff { get; init; }
    public int RelocRawOff { get; init; }
    public long RsrcVA { get; init; }
    public long RelocVSize { get; init; }
    public long RsrcRawCur { get; set; }
    public long RsrcVSizeCur { get; set; }
    public int RsrcStart { get; init; }
    public List<PeLeaf> Leaves { get; init; } = new();
    public List<PeRec> Recs { get; init; } = new();
}

/// <summary>
/// Gigabyte driver-bank (A-bank) PE32+ .rsrc image record parser, structural patcher, and bank validator.
/// </summary>
public static class PeResourcePatcher
{
    private static uint Le32u(byte[] d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));
    private static long RoundUp(long v, long align) => (v + align - 1) / align * align;
    private static void WriteLe32(byte[] d, int o, long v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o, 4), (uint)v);

    public static PeFile? TryParsePeBank(byte[] d, int contentOff, int sec10Off, int ssz10, int clen10)
    {
        if (d[contentOff] != (byte)'M' || d[contentOff + 1] != (byte)'Z') return null;
        int elf = (int)Le32u(d, contentOff + 0x3C);
        if (elf < 0x40 || (long)contentOff + elf + 0x100 > contentOff + clen10) return null;
        int nt = contentOff + elf;
        if (d[nt] != (byte)'P' || d[nt + 1] != (byte)'E' || d[nt + 2] != 0 || d[nt + 3] != 0) return null;
        int nsec = d[nt + 6] | (d[nt + 7] << 8);
        if (nsec < 1 || nsec > 64) return null;
        int optsz = d[nt + 20] | (d[nt + 21] << 8);
        if (optsz < 0xE0 || optsz > 0x200) return null;
        int opt = nt + 24;
        int magic = d[opt] | (d[opt + 1] << 8);
        if (magic != 0x20B) return null;

        int secdir = opt + optsz;
        long sid = Le32u(d, opt + 8);
        long soi = Le32u(d, opt + 0x38);
        long soh = Le32u(d, opt + 0x3C);
        long sa = Le32u(d, opt + 0x20);
        long fa = Le32u(d, opt + 0x24);
        if (soh < 0x200 || soh > clen10) return null;
        if (sa < 0x1000 || sa > 0x100000 || (sa & (sa - 1)) != 0) return null;
        if (fa < 0x100 || fa > 0x1000 || (fa & (fa - 1)) != 0) return null;

        var names = new string[nsec];
        var vs = new long[nsec];
        var va = new long[nsec];
        var rs = new long[nsec];
        var rp = new long[nsec];
        long sumRaw = 0;

        for (int i = 0; i < nsec; i++)
        {
            int e = secdir + i * 40;
            if ((long)e + 40 > contentOff + clen10) return null;
            int z = 0;
            while (z < 8 && d[e + z] != 0) z++;
            names[i] = Encoding.ASCII.GetString(d, e, z);
            vs[i] = Le32u(d, e + 8);
            va[i] = Le32u(d, e + 12);
            rs[i] = Le32u(d, e + 16);
            rp[i] = Le32u(d, e + 20);
            sumRaw += rs[i];
            if (rp[i] < 0 || (long)rp[i] + rs[i] > clen10) return null;
        }
        if (soh + sumRaw != clen10) return null;
        int ri = Array.FindIndex(names, n => n == ".rsrc");
        int li = Array.FindIndex(names, n => n == ".reloc");
        if (ri < 0 || li < 0) return null;
        if (soi != va[li] + RoundUp(vs[li], sa)) return null;

        int rstart = contentOff + (int)rp[ri];
        var dirLeaves = new List<(int dataEntryOff, int rva, int size)>();
        int budget = 200;
        try { WalkRsrcDir(d, rstart, 0, 0, ref budget, dirLeaves); }
        catch { return null; }
        if (dirLeaves.Count == 0) return null;

        var recs = new List<PeRec>();
        var leaves = new List<PeLeaf>();
        foreach (var (deOff, rva, size) in dirLeaves)
        {
            int leafHdr = rstart + (rva - (int)va[ri]);
            int recArea = leafHdr + 0x20;
            if (leafHdr < rstart || (long)recArea > contentOff + clen10) return null;
            if (Le32u(d, leafHdr + 24) != 0x0C || Le32u(d, leafHdr + 28) != 0) continue;
            long a = Le32u(d, leafHdr + 16);
            long leafSize = size;
            if (a - leafSize < -2 || a - leafSize > 1) continue;
            int leafEnd = (int)(leafHdr + leafSize);
            if ((long)leafEnd > rstart + rs[ri]) continue;

            int o = recArea, count = 0;
            while (o + 5 <= leafEnd)
            {
                byte t = d[o];
                if (t != 0x18 && t != 0x19) break;
                int len = (int)Le32u(d, o + 1);
                int imgAt = o + 5;
                if (len < 4 || (long)imgAt + len > leafEnd) break;
                var k = ImageStructureHelpers.DetectKind(d, imgAt);
                if (k == ImageFormatKind.Unknown) break;
                if (k == ImageFormatKind.Jpeg)
                {
                    int e = ImageStructureHelpers.LastEoi(d, imgAt, len);
                    if (e < 0 || e + 2 - imgAt != len) break;
                }
                else if (k == ImageFormatKind.Png && ImageStructureHelpers.PngChunkWalk(d, imgAt, len) != len)
                    break;
                recs.Add(new PeRec { ContentOff = o, CurLen = 5 + len, TypeByte = t, LeafIdx = leaves.Count });
                count++;
                o += 5 + len;
            }
            if (count == 0) continue;
            int tail = leafEnd - o;
            if (tail < 0 || tail > 8) continue;
            leaves.Add(new PeLeaf { LeafHdr = leafHdr, DataEntryOff = deOff, CurSize = leafSize, CurA = a });
        }

        if (recs.Count == 0) return null;
        recs.Sort((a, b) => a.ContentOff.CompareTo(b.ContentOff));
        for (int i = 1; i < recs.Count; i++)
            if (recs[i].ContentOff < recs[i - 1].ContentOff + recs[i - 1].CurLen) return null;

        var pristine = d[contentOff..(contentOff + clen10)];
        return new PeFile
        {
            Sec10Off = sec10Off,
            Ssz10 = ssz10,
            BlobOff = contentOff,
            Pristine = pristine,
            Cur = (byte[])pristine.Clone(),
            OptOff = opt,
            SecDirOff = secdir,
            Nsec = nsec,
            SecAlign = (int)sa,
            FileAlign = (int)fa,
            SidOff = opt + 8,
            SoIOff = opt + 0x38,
            SID = sid,
            RsrcVSizeOff = secdir + ri * 40 + 8,
            RsrcRawOff = secdir + ri * 40 + 16,
            RsrcVAOff = secdir + ri * 40 + 12,
            RelocVAOff = secdir + li * 40 + 12,
            RelocRawOff = secdir + li * 40 + 20,
            RsrcVA = va[ri],
            RelocVSize = vs[li],
            RsrcRawCur = rs[ri],
            RsrcVSizeCur = vs[ri],
            RsrcStart = rstart,
            Leaves = leaves,
            Recs = recs,
        };
    }

    private static void WalkRsrcDir(byte[] d, int rstart, int off, int depth, ref int budget,
        List<(int dataEntryOff, int rva, int size)> outLeaves)
    {
        if (budget <= 0 || depth > 8) return;
        budget--;
        long base0 = rstart + off;
        if (base0 + 16 > d.Length) return;
        int nn = d[(int)base0 + 12] | (d[(int)base0 + 13] << 8);
        int ni = d[(int)base0 + 14] | (d[(int)base0 + 15] << 8);
        if (nn > 512 || ni > 512 || base0 + 16 + (nn + ni) * 8L > d.Length) return;
        for (int i = 0; i < nn + ni; i++)
        {
            int eo = (int)base0 + 16 + i * 8;
            uint dat = Le32u(d, eo + 4);
            if ((dat & 0x80000000) != 0)
                WalkRsrcDir(d, rstart, (int)(dat & 0x7FFFFFFF), depth + 1, ref budget, outLeaves);
            else if (dat != 0)
            {
                int deOff = (int)(rstart + dat);
                if (deOff + 16 > d.Length) continue;
                int rva = (int)Le32u(d, deOff);
                int size = (int)Le32u(d, deOff + 4);
                if (size < 8 || rva < 0 || (long)rstart + rva + size > d.Length) continue;
                outLeaves.Add((deOff, rva, size));
            }
        }
    }

    public static (byte[] NewContent, long DeltaRec, long DeltaR) ApplyRecordReplacement(PeFile P, PeRec R, byte[] img)
    {
        int newRecLen = 5 + img.Length;
        int deltaRec = newRecLen - R.CurLen;
        int recRel = R.ContentOff - P.BlobOff;

        if (deltaRec != 0)
        {
            var next = new byte[P.Cur.Length + deltaRec];
            Buffer.BlockCopy(P.Cur, 0, next, 0, recRel);
            Buffer.BlockCopy(P.Cur, recRel + R.CurLen, next, recRel + newRecLen, P.Cur.Length - recRel - R.CurLen);
            P.Cur = next;
        }
        P.Cur[recRel] = R.TypeByte;
        WriteLe32(P.Cur, recRel + 1, img.Length);
        Buffer.BlockCopy(img, 0, P.Cur, recRel + 5, img.Length);
        R.CurLen = newRecLen;

        foreach (var r2 in P.Recs)
        {
            if (ReferenceEquals(r2, R) || r2.ContentOff <= R.ContentOff) continue;
            r2.ContentOff += deltaRec;
            r2.Slot.BlobOff = r2.ContentOff;
            r2.Slot.ImgOff = r2.ContentOff + 5;
        }

        var leaf = P.Leaves[R.LeafIdx];
        leaf.CurSize += deltaRec;
        leaf.CurA += deltaRec;
        WriteLe32(P.Cur, leaf.DataEntryOff + 4 - P.BlobOff, leaf.CurSize);
        WriteLe32(P.Cur, leaf.LeafHdr + 16 - P.BlobOff, leaf.CurA);

        long need = 0x60;
        foreach (var lf in P.Leaves) need = Math.Max(need, lf.LeafHdr + lf.CurSize - P.RsrcStart);
        long rawSizeNew = RoundUp(need, P.FileAlign);
        long deltaR = rawSizeNew - P.RsrcRawCur;
        long vSizeNew = P.RsrcVSizeCur + deltaRec;

        long areaEndPristineRel = (P.RsrcStart - P.BlobOff) + P.RsrcRawCur;
        long shift = rawSizeNew - (P.RsrcRawCur + deltaRec);
        if (shift != 0)
        {
            int aes = (int)(areaEndPristineRel + deltaRec);
            var next2 = new byte[P.Cur.Length + shift];
            Buffer.BlockCopy(P.Cur, 0, next2, 0, aes);
            Buffer.BlockCopy(P.Cur, aes, next2, aes + (int)shift, P.Cur.Length - aes);
            P.Cur = next2;
        }
        WriteLe32(P.Cur, P.RsrcRawOff - P.BlobOff, rawSizeNew);
        WriteLe32(P.Cur, P.RsrcVSizeOff - P.BlobOff, vSizeNew);

        if (deltaR != 0)
        {
            for (int i = 0; i < P.Nsec; i++)
            {
                int baseOff = P.SecDirOff + i * 40;
                if (baseOff == P.RsrcRawOff - 16) continue;
                long rp = Le32u(P.Cur, baseOff + 20 - P.BlobOff);
                if (rp >= areaEndPristineRel)
                    WriteLe32(P.Cur, baseOff + 20 - P.BlobOff, rp + deltaR);
            }
        }

        long relocVANew = P.RsrcVA + RoundUp(vSizeNew, P.SecAlign);
        WriteLe32(P.Cur, P.RelocVAOff - P.BlobOff, relocVANew);
        long soINew = relocVANew + RoundUp(P.RelocVSize, P.SecAlign);
        P.SID += deltaR;
        WriteLe32(P.Cur, P.SidOff - P.BlobOff, P.SID);
        WriteLe32(P.Cur, P.SoIOff - P.BlobOff, soINew);
        P.RsrcRawCur = rawSizeNew;
        P.RsrcVSizeCur = vSizeNew;

        foreach (var r2 in P.Recs)
        {
            r2.Slot.Content = P.Cur;
            r2.Slot.ImgOff = r2.ContentOff + 5 - P.BlobOff;
            r2.Slot.ImgLen = r2.CurLen - 5;
        }

        if (!ValidateBank(P))
            throw new InvalidOperationException("Patched PE bank failed structural re-validation.");

        return ((byte[])P.Cur.Clone(), deltaRec, deltaR);
    }

    public static bool ValidateBank(PeFile P)
    {
        byte[] c = P.Cur;
        if (c.Length < 0x200) return false;
        long soh = Le32u(c, P.OptOff + 0x3C - P.BlobOff);
        long sumRaw = 0;
        for (int i = 0; i < P.Nsec; i++) sumRaw += Le32u(c, P.SecDirOff + i * 40 + 16 - P.BlobOff);
        if (soh + sumRaw != c.Length) return false;
        long relocVA = Le32u(c, P.RelocVAOff - P.BlobOff);
        long soi = Le32u(c, P.SoIOff - P.BlobOff);
        if (soi != relocVA + RoundUp(P.RelocVSize, P.SecAlign)) return false;
        return Le32u(c, P.SidOff - P.BlobOff) == (uint)P.SID;
    }
}
