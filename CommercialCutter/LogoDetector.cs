using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace CommercialCutter;

// Finds the station logo bug automatically instead of asking the user to hunt for a good frame
// and hand-draw a box. Two things make this tractable without a full CV/ML model:
//  - Location: a real bug is the one thing in the bottom-left/bottom-right corner that stays
//    pixel-for-pixel identical while the actual program content around it constantly changes —
//    scanning many frames and looking for the region that stays most consistent across them
//    finds it directly.
//  - Which frame to use as the reference: among the sampled frames, whichever one shows the
//    highest contrast/edge strength *inside that region* is the clearest rendering of the logo,
//    avoiding a faded/blurred instant purely by chance (exactly the failure that produced a
//    weak, noisy reference for one real episode — see the CUDA-decode-adjacent Star Trek
//    diagnosis session for the concrete case that motivated this).
//
// "Consistent across samples" uses median + median-absolute-deviation, not mean + variance —
// confirmed necessary, not just theoretically nicer: with plain variance, a batch of samples that
// happen to land inside commercials (where the bug is briefly absent, and the ad content
// underneath is unrelated) measurably *raises* the true bug region's own variance, while some
// unrelated but coincidentally static patch elsewhere can win instead — reproduced on a real
// episode, where the winning region turned out to be the wrong side of the frame entirely, and
// the "reference" sample it picked was inside a commercial. MAD tolerates a large fraction of
// contaminated samples without the true bug's score being pulled down by them, because a median-
// based statistic isn't dragged toward outliers the way a mean-based one is.
// Both are plain arithmetic on pixel arrays — no model, nothing to train — and the result is
// still just a *suggestion* the caller shows the user to confirm, nudge, or override entirely in
// the same box-select dialog used for manual drawing.
public static class LogoDetector
{
    public record Suggestion(CropRect Crop, double SampleAtSeconds, double Confidence);

    private const int SampleCount = 40;
    private const int WorkingWidth = 480; // downscale target for the scan — plenty of resolution to find a corner logo, much cheaper to scan than full frames
    private const double BandHeightFraction = 0.35; // bottom N% of the frame — bugs live low on screen, per the user's own observation

    public static async Task<Suggestion?> AutoDetectAsync(
        string videoPath, double durationSeconds, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "cc_autodetect_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            // Middle 70% of the recording: avoids cold-open/title-card frames (networks often
            // suppress the bug there) and end credits.
            var times = Enumerable.Range(0, SampleCount)
                .Select(i => durationSeconds * (0.15 + 0.70 * i / (SampleCount - 1)))
                .ToList();

            int origWidth = 0, origHeight = 0;
            double scale = 1.0;
            var bands = new float[SampleCount][];
            int frameW = 0, bandTop = 0, bandH = 0;

            for (int i = 0; i < times.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var framePath = Path.Combine(workDir, $"f{i:D3}.jpg");
                await Cataloger.ExtractSingleFrameAsync(videoPath, times[i], framePath, ct);

                using var full = await Image.LoadAsync<Rgba32>(framePath, ct);
                if (i == 0)
                {
                    origWidth = full.Width;
                    origHeight = full.Height;
                    scale = WorkingWidth / (double)origWidth;
                    frameW = WorkingWidth;
                    var workingHeight = (int)Math.Round(origHeight * scale);
                    bandTop = (int)(workingHeight * (1.0 - BandHeightFraction));
                    bandH = workingHeight - bandTop;
                }

                using var resized = full.Clone(x => x.Resize(frameW, (int)Math.Round(origHeight * scale)));
                var band = new float[bandH * frameW];
                resized.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < bandH; y++)
                    {
                        var row = accessor.GetRowSpan(bandTop + y);
                        for (int x = 0; x < frameW; x++)
                        {
                            var p = row[x];
                            band[y * frameW + x] = (p.R + p.G + p.B) / 3.0f;
                        }
                    }
                });
                bands[i] = band;
                progress?.Report(i / (double)times.Count * 70.0);
            }

            // Per-pixel median and median-absolute-deviation across all sampled frames — see the
            // class comment for why this has to be median-based, not mean/variance.
            var pixelCount = bandH * frameW;
            var median = new float[pixelCount];
            var mad = new float[pixelCount];
            var sampleBuffer = new float[SampleCount];
            var devBuffer = new float[SampleCount];
            for (int idx = 0; idx < pixelCount; idx++)
            {
                for (int i = 0; i < SampleCount; i++) sampleBuffer[i] = bands[i][idx];
                Array.Sort(sampleBuffer);
                var med = sampleBuffer[SampleCount / 2];
                for (int i = 0; i < SampleCount; i++) devBuffer[i] = Math.Abs(sampleBuffer[i] - med);
                Array.Sort(devBuffer);
                median[idx] = med;
                mad[idx] = devBuffer[SampleCount / 2];
            }

            // Simple edge/content strength from the median image — a flat background (sky, wall,
            // a black letterbox bar) scores near zero; actual logo graphics (text/icon edges)
            // score high. Central-difference gradient magnitude, one pixel in from each border.
            var edge = new float[pixelCount];
            for (int y = 1; y < bandH - 1; y++)
            for (int x = 1; x < frameW - 1; x++)
            {
                var gx = median[y * frameW + (x + 1)] - median[y * frameW + (x - 1)];
                var gy = median[(y + 1) * frameW + x] - median[(y - 1) * frameW + x];
                edge[y * frameW + x] = Math.Abs(gx) + Math.Abs(gy);
            }

            // Summed-area tables (integral images) so any window's sum is an O(1) lookup no
            // matter how many candidate sizes/positions get tried.
            var madIntegral = BuildIntegral(mad, frameW, bandH);
            var edgeIntegral = BuildIntegral(edge, frameW, bandH);

            // Bugs are corner-anchored, never centered — restrict the scan to the outer third of
            // each side rather than the whole band, and only ever keep the better of the two.
            var sideWidth = frameW / 3;
            var sizesW = new[] { 0.09, 0.13, 0.17 }; // fractions of frameW
            var sizesH = new[] { 0.08, 0.11, 0.14 }; // fractions of full frame height
            var stride = Math.Max(2, frameW / 120);
            var fullFrameHeight = (int)Math.Round(origHeight * scale);

            (int X, int Y, int W, int H, double Score)? best = null;

            void ScanSide(int sideStartX, int sideEndX)
            {
                foreach (var wf in sizesW)
                foreach (var hf in sizesH)
                {
                    var w = Math.Max(4, (int)(frameW * wf));
                    var h = Math.Max(4, (int)(fullFrameHeight * hf));
                    if (h >= bandH) continue;

                    for (int x = sideStartX; x <= Math.Min(sideEndX, frameW - w); x += stride)
                    for (int y = 0; y <= bandH - h; y += stride)
                    {
                        var area = (double)(w * h);
                        var meanMad = QueryIntegral(madIntegral, frameW, x, y, w, h) / area;
                        var meanEdge = QueryIntegral(edgeIntegral, frameW, x, y, w, h) / area;
                        if (meanEdge < 1.0) continue; // reject flat/featureless regions outright — a real bug always has some graphic content

                        // Low temporal deviation is the primary signal (a real bug is essentially
                        // static); edge/content breaks ties against an equally-static but flat
                        // patch (letterboxing, a plain sky) that would otherwise score just as well.
                        var score = meanEdge - meanMad * 4.0;
                        if (best is null || score > best.Value.Score)
                            best = (x, y, w, h, score);
                    }
                }
            }

            ScanSide(0, sideWidth);                // bottom-left
            ScanSide(frameW - sideWidth, frameW);   // bottom-right

            if (best is null) return null;

            // Map the winning window from the downscaled working space back to full source-frame
            // pixel coordinates — everything downstream (CatalogAsync, reference crop capture)
            // works in original resolution.
            var (bx, by, bw, bh, bestScore) = best.Value;
            var origX = (int)Math.Round(bx / scale);
            var origY = (int)Math.Round((bandTop + by) / scale);
            var origW = (int)Math.Round(bw / scale);
            var origH = (int)Math.Round(bh / scale);
            origX = Math.Clamp(origX, 0, origWidth - 1);
            origY = Math.Clamp(origY, 0, origHeight - 1);
            origW = Math.Clamp(origW, 1, origWidth - origX);
            origH = Math.Clamp(origH, 1, origHeight - origY);
            var crop = new CropRect(origX, origY, origW, origH);

            // Pick a reference frame from among the sampled instants — but sharpest alone isn't
            // safe: a sample that happens to fall inside a commercial can have an unrelated ad
            // graphic sitting in this same corner, which often reads as *more* contrasty than the
            // translucent bug itself, and sharpest-wins would confidently pick exactly the wrong
            // frame (confirmed: this is what was happening before this filter existed — the first
            // real run landed squarely inside a car-insurance ad). Guarding this the same way the
            // window search itself is guarded against outliers: only rank sharpness among frames
            // whose window content is close to the *median* appearance (i.e. the bug's normal,
            // typical look), which a one-off ad graphic won't be.
            var closeness = new double[SampleCount];
            for (int i = 0; i < SampleCount; i++)
            {
                double diff = 0;
                for (int y = Math.Max(0, by); y < Math.Min(bandH, by + bh); y++)
                for (int x = Math.Max(0, bx); x < Math.Min(frameW, bx + bw); x++)
                {
                    var idx = y * frameW + x;
                    diff += Math.Abs(bands[i][idx] - median[idx]);
                }
                closeness[i] = diff;
            }
            var closenessThreshold = closeness.OrderBy(v => v).ElementAt(SampleCount / 2); // median closeness — keep the "typical" half

            var bestFrameIndex = 0;
            var bestSharpness = double.MinValue;
            for (int i = 0; i < SampleCount; i++)
            {
                if (closeness[i] > closenessThreshold) continue; // skip frames that don't look like the window's usual appearance

                double sharpness = 0;
                for (int y = Math.Max(1, by); y < Math.Min(bandH - 1, by + bh); y++)
                for (int x = Math.Max(1, bx); x < Math.Min(frameW - 1, bx + bw); x++)
                {
                    var idx = y * frameW + x;
                    var gx = bands[i][idx + 1] - bands[i][idx - 1];
                    var gy = bands[i][idx + frameW] - bands[i][idx - frameW];
                    sharpness += Math.Abs(gx) + Math.Abs(gy);
                }
                if (sharpness > bestSharpness)
                {
                    bestSharpness = sharpness;
                    bestFrameIndex = i;
                }
            }

            progress?.Report(100.0);

            // A rough, unitless confidence signal for the caller to log — high edge content
            // relative to variance means a crisp, stable graphic; low means a marginal call
            // (e.g. a translucent/soft-edged bug) worth double-checking by eye before trusting.
            var confidence = bestScore;
            return new Suggestion(crop, times[bestFrameIndex], confidence);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best-effort cleanup of a temp scratch dir */ }
        }
    }

    // Summed-area table: integral[y,x] = sum of all source pixels in the rectangle (0,0)-(x-1,y-1).
    // Lets QueryIntegral answer "sum over any axis-aligned window" in O(1) regardless of window
    // size, which is what makes scanning many candidate sizes across many positions affordable.
    private static double[] BuildIntegral(float[] source, int width, int height)
    {
        var integral = new double[(width + 1) * (height + 1)];
        int stride = width + 1;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            integral[(y + 1) * stride + (x + 1)] =
                source[y * width + x] + integral[y * stride + (x + 1)] + integral[(y + 1) * stride + x] - integral[y * stride + x];
        }
        return integral;
    }

    private static double QueryIntegral(double[] integral, int width, int x, int y, int w, int h)
    {
        int stride = width + 1;
        double A = integral[y * stride + x];
        double B = integral[y * stride + (x + w)];
        double C = integral[(y + h) * stride + x];
        double D = integral[(y + h) * stride + (x + w)];
        return D - B - C + A;
    }
}
