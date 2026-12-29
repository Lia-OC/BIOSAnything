using BiosStudio.Core.Abstractions;

namespace BiosStudio.Engines.Uefi.Images;

/// <summary>
/// Hardware-proven LZMA exact-stream-length entropy tuner (v12refine algorithm):
/// binary-alphabet pad body + full-entropy dither tail, bisected over M, followed by seed sweep (1..60)
/// and single-byte hill-climb (&lt;=400 iterations). Pure managed, delegating JPEG re-encoding to optional <see cref="IImageRasterizer"/>.
/// </summary>
public static class EntropyTuner
{
    public static readonly int[] QualityLadder =
        { 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 12, 10, 8, 6, 5, 4, 3, 2, 1 };

    public static byte[] MakePad(int pad, int m, int seed)
    {
        var rng = new Random(seed);
        var b = new byte[pad];
        for (int i = 0; i < pad - m; i++) b[i] = (byte)rng.Next(2);
        for (int i = pad - m; i < pad; i++) b[i] = (byte)rng.Next(256);
        return b;
    }

    public static (byte[] Img, ImageFormatKind Kind, string Note) FitByteBudget(
        int slotIdx,
        byte[] img,
        ImageFormatKind ikind,
        int budget,
        IImageRasterizer? rasterizer,
        Action<string>? progress = null)
    {
        if (img.Length <= budget)
            return (img, ikind, "as-is");

        if (rasterizer == null || !rasterizer.TryDecode(img, out var bmp) || bmp == null)
            throw new InvalidOperationException(
                $"Slot {slotIdx}: image ({img.Length:N0} B) exceeds budget ({budget:N0} B) and no IImageRasterizer is configured to re-encode as JPEG.");

        int bestLen = int.MaxValue, bestQ = -1;
        foreach (int q in QualityLadder)
        {
            byte[] cand = rasterizer.EncodeJpeg(bmp, q);
            progress?.Invoke($"sweep: JPEG q={q} -> {cand.Length:N0} B (budget {budget:N0})");
            if (cand.Length < bestLen) { bestLen = cand.Length; bestQ = q; }
            if (cand.Length <= budget)
                return (cand, ImageFormatKind.Jpeg, $"JPEG q={q} ({cand.Length:N0} B)");
        }
        throw new InvalidOperationException(
            $"Slot {slotIdx}: no JPEG quality fits budget {budget:N0} B (smallest q={bestQ} is {bestLen:N0} B).");
    }

    public static (byte[] Img, ImageFormatKind Kind, string Note) JpegSweepWithStreamFloor(
        int slotIdx,
        byte[] img,
        ImageFormatKind ikind,
        int budget,
        int targetStreamLen,
        IImageRasterizer? rasterizer,
        Func<byte[], int> streamLenOf,
        Func<byte[], ImageFormatKind, byte[], byte[]> buildContent,
        Action<string>? progress = null)
    {
        if (rasterizer == null || !rasterizer.TryDecode(img, out var bmp) || bmp == null)
            throw new InvalidOperationException(
                $"Slot {slotIdx}: image exceeds budget/stream floor ({budget:N0} B / stream {targetStreamLen:N0} B) and no IImageRasterizer is available.");

        int bestQ = -1, bestLen = int.MaxValue;
        int fitCount = 0, overBest = int.MaxValue, overBestQ = -1, overBestLen = 0;
        foreach (int q in QualityLadder)
        {
            byte[] cand = rasterizer.EncodeJpeg(bmp, q);
            progress?.Invoke($"sweep: JPEG q={q} -> {cand.Length:N0} B (budget {budget:N0})");
            if (cand.Length < bestLen) { bestLen = cand.Length; bestQ = q; }
            if (cand.Length > budget) continue;
            fitCount++;
            int pad = budget - cand.Length;
            int sl = streamLenOf(buildContent(cand, ImageFormatKind.Jpeg, MakePad(pad, 0, 7)));
            if (sl <= targetStreamLen)
                return (cand, ImageFormatKind.Jpeg, $"JPEG q={q} ({cand.Length:N0} B)");
            if (sl - targetStreamLen < overBest) { overBest = sl - targetStreamLen; overBestQ = q; overBestLen = cand.Length; }
        }
        if (fitCount == 0)
            throw new InvalidOperationException(
                $"Slot {slotIdx}: image never fits budget {budget:N0} B (smallest q={bestQ} is {bestLen:N0} B).");
        throw new InvalidOperationException(
            $"Slot {slotIdx}: image fits budget but no JPEG quality clears stream floor {targetStreamLen:N0} B (best +{overBest:N0} B at q={overBestQ}, {overBestLen:N0} B).");
    }

    public static (byte[] Framed, byte[] FinalContent, int M, int Encodes) TuneExactStreamLength(
        int slotIdx,
        int pad,
        int targetStreamLen,
        int seedBase,
        Func<byte[], byte[]> buildContentWithPad,
        Func<byte[], byte[]> encodeFramed,
        Action<string>? progress = null)
    {
        int encodes = 0;
        byte[] Enc(byte[] content) { encodes++; return encodeFramed(content); }
        int EncLen(byte[] content) => Enc(content).Length - 13;

        int s0 = EncLen(buildContentWithPad(MakePad(pad, 0, seedBase)));
        int lo = 0;
        if (s0 > targetStreamLen)
            throw new InvalidOperationException($"Slot {slotIdx}: stream {s0 - targetStreamLen:N0} B over target with pad {pad:N0} B.");

        if (s0 < targetStreamLen && pad > 0)
        {
            int hi = pad;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                int s = EncLen(buildContentWithPad(MakePad(pad, mid, seedBase)));
                progress?.Invoke($"tuning: M={mid:N0} stream={s:N0} ({s - targetStreamLen:+#;-#;0}) encodes={encodes}");
                if (s <= targetStreamLen) lo = mid; else hi = mid - 1;
            }
        }

        byte[] finalPad = MakePad(pad, lo, seedBase);
        byte[] finalContent = buildContentWithPad(finalPad);
        byte[] finalFramed = Enc(finalContent);
        int bestDelta = (finalFramed.Length - 13) - targetStreamLen;

        // Seed sweep near boundary
        if (bestDelta != 0 && pad > 0)
        {
            int bestM = lo, bestSeed = seedBase;
            for (int dM = -2; dM <= 4 && bestDelta != 0; dM++)
            {
                int m = lo + dM;
                if (m < 0 || m > pad) continue;
                for (int seed = 1; seed <= 60 && bestDelta != 0; seed++)
                {
                    int s = EncLen(buildContentWithPad(MakePad(pad, m, seed)));
                    if (s == targetStreamLen) { bestM = m; bestSeed = seed; bestDelta = 0; break; }
                    if (Math.Abs(s - targetStreamLen) < Math.Abs(bestDelta))
                    { bestDelta = s - targetStreamLen; bestM = m; bestSeed = seed; }
                }
            }
            if (bestDelta == 0)
            {
                finalPad = MakePad(pad, bestM, bestSeed);
                finalContent = buildContentWithPad(finalPad);
                finalFramed = Enc(finalContent);
                lo = bestM;
            }
        }

        // Single-byte hill-climb
        if (finalFramed.Length - 13 != targetStreamLen && pad > 0)
        {
            var climb = (byte[])finalPad.Clone();
            int cur = finalFramed.Length - 13;
            var rng = new Random(999);
            int tries = 0;
            while (cur != targetStreamLen && tries < 400)
            {
                tries++;
                int i = rng.Next(pad);
                byte old = climb[i];
                climb[i] = rng.Next(2) == 0 ? (byte)rng.Next(256) : (byte)rng.Next(2);
                if (climb[i] == old) climb[i] = (byte)((old + 1) & 0xFF);
                cur = EncLen(buildContentWithPad(climb));
                if (cur == targetStreamLen) break;
            }
            if (cur == targetStreamLen)
            {
                finalPad = climb;
                finalContent = buildContentWithPad(finalPad);
                finalFramed = Enc(finalContent);
            }
        }

        return (finalFramed, finalContent, lo, encodes);
    }
}
