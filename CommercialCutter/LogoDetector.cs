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
//
// Sizing the box itself turned out to be the unreliable part — three different attempts (a
// sliding fixed-size window, the same window with a content-tightening pass, a weighted-centroid
// spread) each fixed the specific failure the previous one had but introduced a new one, because
// a translucent/partial-opacity bug doesn't have a clean, universal pixel signature separating it
// from adjacent static-but-irrelevant content (a console prop, a letterbox edge, a single glyph
// stroke) using per-pixel statistics alone. The *center point* those attempts converged on was
// consistently close to correct, though — so this uses the centroid purely for location and then
// places a fixed-size box (a modest margin over the biggest bug crop tracked in this project) around
// it. A much more generous margin was tried first, on the theory that Analyzer.BuildLogoMask's
// exclusion of low-contrast background pixels makes an oversized box nearly free — but that turned
// out to be wrong in practice: confirmed on a real episode where the extra margin measurably
// degraded the similarity signal and flipped a passing result into a failing one. See the
// DefaultCropWidthFraction/DefaultCropHeightFraction comment for the corrected sizing. Both
// statistics are plain arithmetic on pixel arrays — no model, nothing to train — and the result is
// still just a *suggestion* the caller shows the user to confirm, nudge, or override entirely in
// the same box-select dialog used for manual drawing.
public static class LogoDetector
{
    public record Suggestion(CropRect Crop, double SampleAtSeconds, double Confidence);

    private const int SampleCount = 40;
    private const int WorkingWidth = 480; // downscale target for the scan — plenty of resolution to find a corner logo, much cheaper to scan than full frames
    private const double BandHeightFraction = 0.35; // bottom N% of the frame — bugs live low on screen, per the user's own observation

    // Fractions of the frame's own width/height, not fixed pixel counts, since broadcast overlays
    // scale with the frame's native resolution — a channel's bug is authored at a consistent
    // proportion of the picture, not a fixed pixel size, so an HD recording needs a
    // proportionally larger box than an SD one for the same logo. Calibrated against every
    // known-good hand-drawn crop tracked in this project so far (roughly 85-96px wide in 704-wide
    // SD recordings, ~0.12-0.14 of frame width) with modest margin on top. An earlier, much more
    // generous size (0.19/0.18 — nearly 50% bigger than the largest known crop) turned out to be a
    // real mistake, not just a theoretical one: confirmed on a real episode ("All Our Yesterdays")
    // where BuildLogoMask's background-pixel exclusion was assumed to make an oversized box nearly
    // free, but the extra margin measurably degraded the similarity signal enough to flip a
    // passing 8-break result into a failing 9-break one. This smaller size still comfortably
    // covers every known-good reference crop with room to spare, without the regression.
    private const double DefaultCropWidthFraction = 0.15;
    private const double DefaultCropHeightFraction = 0.15;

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

            // Sliding a handful of fixed-size candidate windows and scoring each one (the first
            // approach tried here) has a real failure mode: the window is generally larger than
            // the tight glyph, so its exact position within the general area it lands in is only
            // loosely constrained, and the score can be improved by drifting the window toward
            // whichever side is emptiest (purely static black) rather than staying snug against
            // the actual logo — confirmed on a real episode, where a console prop with changing
            // readouts sitting immediately beside the real bug pulled the window away from it and
            // toward the plain black on the bug's other side, cutting the bug in half.
            //
            // This instead finds where stable+edgy pixel *mass* actually clusters, directly: mark
            // every pixel that's both low-deviation (stable across samples) and edge-bearing
            // (real graphic content, not flat background), then take the weighted centroid and
            // spread of that mass per side. A centroid can't be pulled off-target the way a
            // fixed-size sliding window can — it's computed from exactly the pixels that qualify,
            // nothing more, nothing less.
            var madValues = (float[])mad.Clone();
            Array.Sort(madValues);
            // The 8th percentile of MAD across the whole band, not just one side — most of a
            // frame's content (scenery, motion) is *not* stable across samples, so genuinely
            // static pixels (the bug, letterboxing) are a small minority; a tight percentile isolates them
            // without needing to know anything about this specific recording ahead of time.
            var madThreshold = madValues[(int)(madValues.Length * 0.08)];

            var sideWidth = frameW / 3; // bugs are corner-anchored, never centered

            // Pure-black letterbox bar rows themselves (not just the edge where they meet the
            // picture) are excluded outright — a translucent bug is composited onto the active
            // picture, never onto the black bar itself, so there's no legitimate reason to keep
            // scanning them. This catches the bar's own body directly by brightness, independent of
            // the edge-based dilation below which only catches the boundary transition.
            const float BlackBarBrightnessThreshold = 12f;
            var blackBarRow = new bool[bandH];
            for (int yy = 0; yy < bandH; yy++)
            {
                int darkCount = 0;
                for (int xx = 0; xx < frameW; xx++)
                    if (median[yy * frameW + xx] < BlackBarBrightnessThreshold) darkCount++;
                blackBarRow[yy] = darkCount > frameW * 0.9;
            }

            // Letterbox/pillarbox mastering (content authored wider than the frame, with black
            // bars filled in) creates a razor-sharp, perfectly static horizontal line across the
            // *entire* frame width at the bar boundary — which beats a real corner bug on both of
            // the signals this detector relies on (rock-solid stability across every sample, and a
            // sharp edge), and does so identically on the left and right thirds since it isn't
            // corner-anchored at all. Confirmed on a real recording: both sides picked the exact
            // same row with near-zero vertical spread and a horizontal spread nearly the width of
            // an entire third, which a small logo graphic never produces. A genuine bug's stable-
            // edgy mass is concentrated in one corner, not smeared across most of the frame's
            // width — so any row whose stable+edgy pixels span more than half of the full frame
            // width is treated as a global artifact, not logo content, and excluded up front.
            var rowSpanCount = new int[bandH];
            for (int yy = 0; yy < bandH; yy++)
            {
                int count = 0;
                for (int xx = 0; xx < frameW; xx++)
                {
                    var idx = yy * frameW + xx;
                    if (mad[idx] <= madThreshold && edge[idx] > 0) count++;
                }
                rowSpanCount[yy] = count;
            }
            var barRows = new bool[bandH];
            for (int yy = 0; yy < bandH; yy++) barRows[yy] = rowSpanCount[yy] > frameW / 2;
            // A letterbox boundary is anti-aliased over a couple of rows, not a single hard pixel
            // line — the strongest row trips the width-span threshold outright, but its immediate
            // neighbors carry a fainter partial version of the same full-width edge that isn't wide
            // enough alone to trip the check, yet is still strong enough locally to outweigh a
            // small corner logo. Dilating the suppression a couple of rows in each direction catches
            // that bleed without needing a second, harder-to-tune threshold.
            const int BarRowDilation = 2;
            var dilatedBarRows = new bool[bandH];
            for (int yy = 0; yy < bandH; yy++)
            {
                if (!barRows[yy]) continue;
                for (int dy = -BarRowDilation; dy <= BarRowDilation; dy++)
                {
                    var ny = yy + dy;
                    if (ny >= 0 && ny < bandH) dilatedBarRows[ny] = true;
                }
            }
            for (int yy = 0; yy < bandH; yy++) barRows[yy] = dilatedBarRows[yy] || blackBarRow[yy];

            (double CenterX, double CenterY, double SpreadX, double SpreadY, double Weight)? ComputeSideCentroid(int sideStartX, int sideEndX)
            {
                double sumW = 0, sumWX = 0, sumWY = 0;
                for (int yy = 0; yy < bandH; yy++)
                {
                    if (barRows[yy]) continue;
                    for (int xx = sideStartX; xx < sideEndX; xx++)
                    {
                        var idx = yy * frameW + xx;
                        if (mad[idx] > madThreshold) continue;
                        var wgt = edge[idx];
                        sumW += wgt;
                        sumWX += wgt * xx;
                        sumWY += wgt * yy;
                    }
                }
                if (sumW < 1.0) return null; // no meaningful stable+edgy mass on this side at all

                var cx = sumWX / sumW;
                var cy = sumWY / sumW;

                double sumVarX = 0, sumVarY = 0;
                for (int yy = 0; yy < bandH; yy++)
                {
                    if (barRows[yy]) continue;
                    for (int xx = sideStartX; xx < sideEndX; xx++)
                    {
                        var idx = yy * frameW + xx;
                        if (mad[idx] > madThreshold) continue;
                        var wgt = edge[idx];
                        sumVarX += wgt * (xx - cx) * (xx - cx);
                        sumVarY += wgt * (yy - cy) * (yy - cy);
                    }
                }
                var stdX = Math.Sqrt(sumVarX / sumW);
                var stdY = Math.Sqrt(sumVarY / sumW);
                return (cx, cy, stdX, stdY, sumW);
            }

            var leftCentroid = ComputeSideCentroid(0, sideWidth);
            var rightCentroid = ComputeSideCentroid(frameW - sideWidth, frameW);

            (double CenterX, double CenterY, double SpreadX, double SpreadY, double Weight)? winningCentroid =
                leftCentroid is null ? rightCentroid
                : rightCentroid is null ? leftCentroid
                : leftCentroid.Value.Weight >= rightCentroid.Value.Weight ? leftCentroid : rightCentroid;
            if (winningCentroid is null) return null;

            var (centerX, centerY, _, _, weight) = winningCentroid.Value;

            // Map the centroid from the downscaled working space back to full source-frame pixel
            // coordinates, then place a fixed-size box around it — see the class comment for why
            // sizing from the centroid's own spread turned out to be the unreliable part.
            var origCenterX = centerX / scale;
            var origCenterY = (bandTop + centerY) / scale;
            var origW = (int)Math.Round(origWidth * DefaultCropWidthFraction);
            var origH = (int)Math.Round(origHeight * DefaultCropHeightFraction);
            var origX = (int)Math.Round(origCenterX - origW / 2.0);
            var origY = (int)Math.Round(origCenterY - origH / 2.0);
            origW = Math.Clamp(origW, 1, origWidth);
            origH = Math.Clamp(origH, 1, origHeight);
            origX = Math.Clamp(origX, 0, origWidth - origW);
            origY = Math.Clamp(origY, 0, origHeight - origH);
            var crop = new CropRect(origX, origY, origW, origH);

            // Working-space box for the reference-frame closeness/sharpness check below — same
            // fixed proportions, just not yet scaled back to original resolution.
            var bw = Math.Clamp((int)Math.Round(frameW * DefaultCropWidthFraction), 1, frameW);
            var workingFrameHeight = (int)Math.Round(origHeight * scale);
            var bh = Math.Clamp((int)Math.Round(workingFrameHeight * DefaultCropHeightFraction), 1, bandH);
            var bx = Math.Clamp((int)Math.Round(centerX - bw / 2.0), 0, frameW - bw);
            var by = Math.Clamp((int)Math.Round(centerY - bh / 2.0), 0, bandH - bh);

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
            var confidence = weight;
            return new Suggestion(crop, times[bestFrameIndex], confidence);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best-effort cleanup of a temp scratch dir */ }
        }
    }

    // For batch mode: the crop position is already known and trusted (confirmed once on a
    // representative episode, then reused across the whole folder — the position itself is stable
    // within a show/channel), but the *reference frame* — what the logo looks like when present —
    // doesn't always generalize from one episode to another. A frame that reads as a clean,
    // typical rendering of the bug on the episode it was picked from can still be a slightly worse
    // match for a different episode's specific broadcast pass, and that mismatch alone can flip a
    // handful of borderline similarity scores across the break threshold (confirmed on a real
    // batch run: a config drawn on "The Enemy Within" produced an extra false break on "Operation —
    // Annihilate!" that vanished once the latter was scored against its own reference frame).
    // Rather than always trusting a single cross-episode reference, this picks several strong
    // reference-frame candidates *from the recording actually being analyzed*, ranked best-first,
    // so the caller can retry against each until one produces a result that passes validation —
    // falling back only if every attempt is exhausted.
    public static async Task<List<double>> PickReferenceFrameCandidatesAsync(
        string videoPath, double durationSeconds, CropRect crop, int candidateCount = 3,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "cc_refpick_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var times = Enumerable.Range(0, SampleCount)
                .Select(i => durationSeconds * (0.15 + 0.70 * i / (SampleCount - 1)))
                .ToList();

            var samples = new float[SampleCount][];
            for (int i = 0; i < times.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var framePath = Path.Combine(workDir, $"f{i:D3}.jpg");
                await Cataloger.ExtractSingleFrameAsync(videoPath, times[i], framePath, ct);

                using var full = await Image.LoadAsync<Rgba32>(framePath, ct);
                using var cropped = full.Clone(x => x.Crop(new SixLabors.ImageSharp.Rectangle(crop.X, crop.Y, crop.Width, crop.Height)));
                var pixels = new float[crop.Width * crop.Height];
                cropped.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < crop.Height; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        for (int x = 0; x < crop.Width; x++)
                        {
                            var p = row[x];
                            pixels[y * crop.Width + x] = (p.R + p.G + p.B) / 3.0f;
                        }
                    }
                });
                samples[i] = pixels;
                progress?.Report(i / (double)times.Count * 100.0);
            }

            var pixelCount = crop.Width * crop.Height;
            var median = new float[pixelCount];
            var sampleBuffer = new float[SampleCount];
            for (int idx = 0; idx < pixelCount; idx++)
            {
                for (int i = 0; i < SampleCount; i++) sampleBuffer[i] = samples[i][idx];
                Array.Sort(sampleBuffer);
                median[idx] = sampleBuffer[SampleCount / 2];
            }

            // Same closeness-then-sharpness ranking as AutoDetectAsync's reference-frame picker —
            // guards against a one-off ad graphic in this same corner reading as sharper than the
            // real (possibly translucent, softer) bug.
            var closeness = new double[SampleCount];
            for (int i = 0; i < SampleCount; i++)
            {
                double diff = 0;
                for (int idx = 0; idx < pixelCount; idx++) diff += Math.Abs(samples[i][idx] - median[idx]);
                closeness[i] = diff;
            }
            var closenessThreshold = closeness.OrderBy(v => v).ElementAt(SampleCount / 2);

            var ranked = Enumerable.Range(0, SampleCount)
                .Where(i => closeness[i] <= closenessThreshold)
                .Select(i =>
                {
                    double sharpness = 0;
                    for (int y = 1; y < crop.Height - 1; y++)
                    for (int x = 1; x < crop.Width - 1; x++)
                    {
                        var idx = y * crop.Width + x;
                        var gx = samples[i][idx + 1] - samples[i][idx - 1];
                        var gy = samples[i][idx + crop.Width] - samples[i][idx - crop.Width];
                        sharpness += Math.Abs(gx) + Math.Abs(gy);
                    }
                    return (Index: i, Sharpness: sharpness);
                })
                .OrderByDescending(r => r.Sharpness)
                .Take(candidateCount)
                .Select(r => times[r.Index])
                .ToList();

            progress?.Report(100.0);
            return ranked;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best-effort cleanup of a temp scratch dir */ }
        }
    }
}
