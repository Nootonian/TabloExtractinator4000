using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace CommercialCutter;

public static class Analyzer
{
    // How many consecutive samples must agree before we flip program<->commercial state.
    // At a 1s sampling interval this means a ~5s debounce, which absorbs the bug
    // flickering briefly during transitions/bugs without flipping state.
    private const int DebounceSamples = 5;

    // The local-adaptive dip that, once corroboration and black-bridging are both active, needs
    // no per-video tuning — those two are what actually reject false positives, not the raw
    // threshold (confirmed by sweeping a wide range of dip values against hand-cut ground truth:
    // results were stable across roughly 0.05-0.10, degrading only once the dip got loose enough
    // to start missing real corroborated breaks). Shared so the GUI can use the exact same value
    // as its "no expected length, no manual dip" default, not just FindAdaptiveThresholdForTarget.
    public const double SafeDefaultDip = 0.05;

    // The local-baseline window radius used everywhere this matters. Used to be user-editable
    // (the rationale: a window narrower than your longest ad break lets that break drag its own
    // baseline down, hiding itself) — but black-bridge detection now catches long breaks
    // independently of the baseline entirely, so that concern is moot, and widening the window
    // past this has a real downside: it changes the baseline enough that a *short* break's raw
    // dip can stop crossing the detection floor on its own (confirmed in practice — a 400s radius
    // missed a 45s break that 300s caught, with bridging needed to cover the gap either way).
    // There's no longer a good reason to deviate from this value.
    public const double LocalWindowSeconds = 300.0;

    // FindBlackBridgedBreaks' default absence-fraction floor (0.40) already only trusts a
    // black-bridged candidate when the logo signal backs it up — but a user who'd rather miss an
    // extra ad than ever risk a real scene getting cut (e.g. for an unattended batch run nobody's
    // going to review by hand) can ask for stronger evidence still. Swept 0.40 up through 0.95
    // against every tested episode: "cut real program" (the bad direction) never increased once,
    // only "kept junk" (a missed ad) did — confirmed monotonic and safe in this one direction.
    // 0.70 sits comfortably past where most episodes plateau without being needlessly extreme.
    public const double FavorProgramAbsentFraction = 0.70;

    // Same idea as FavorProgramAbsentFraction, for FindSustainedAbsenceBreaks' own fraction floor
    // (default 0.60) — a candidate with no black-event corroboration at all on its own (a snap
    // within tolerance is optional, not required) deserves a higher bar before "favor keeping
    // program" mode trusts it.
    public const double FavorProgramSustainedAbsenceFraction = 0.80;

    // Scores every thumbnail's similarity to the reference logo crop. Classification
    // (what threshold counts as "logo present") happens separately in BuildSegments,
    // so the same scores can be re-classified at different thresholds without re-reading images.
    //
    // Both the reference image and each frame thumbnail are compared at the same size (64×64)
    // so that pixel-for-pixel comparisons are at the same scale. At zero offset this is
    // identical to the v1.28 fixed-position approach. The search radius lets the algorithm
    // tolerate small logo-position drift across seasons or imprecise crop placement.
    //
    // Per-frame sliding (always picking the best offset) would introduce false positives:
    // random commercial content can accidentally match the reference at some off-center offset.
    // Instead, ScoreThumbnails runs a one-time calibration pass over a sample of frames to
    // find the single (dx, dy) offset where the logo consistently appears, then uses that
    // fixed offset for every frame in the episode. Commercial frames can't anchor the
    // calibration because no offset yields consistently high similarity when the logo is absent.
    //
    // EstimateMaxLogoSimilarity (Check Compatibility) keeps the per-frame best-of-all-offsets
    // approach because it already takes the max across only ~40 samples and benefits from
    // finding any position that matches, without the sustained false-positive risk of full
    // episode scoring.
    private const int ThumbnailSize  = 64; // both reference and frame images are resized to this
    private const int SearchRadius   =  8; // calibrate / slide within ±8 px at thumbnail scale
    // ±8px at 64×64 thumbnail scale ≈ ±12px horizontal / ±8px vertical in a typical 93×64
    // original-video crop — enough for season-to-season logo drift on the same channel.

    public static List<SampleScore> ScoreThumbnails(string thumbsDir, string referenceImagePath, double intervalSeconds)
    {
        using var reference = Image.Load<Rgba32>(referenceImagePath);
        reference.Mutate(x => x.Resize(ThumbnailSize, ThumbnailSize));

        var mask = BuildLogoMask(reference);
        var refPixels = ExtractPixels(reference);

        var files = Directory.GetFiles(thumbsDir, "frame_*.jpg")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var (dx, dy) = CalibrateLogoOffset(files, refPixels, mask);

        var scores = new List<SampleScore>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            using var frame = Image.Load<Rgba32>(files[i]);
            frame.Mutate(x => x.Resize(ThumbnailSize, ThumbnailSize));

            var similarity = SimAtOffset(refPixels, ExtractPixels(frame), mask, dx, dy);
            scores.Add(new SampleScore(i * intervalSeconds, similarity));
        }

        return scores;
    }

    // Quick batch-compatibility check: given a handful of sample crops from a candidate
    // recording, returns the highest similarity seen against the reference logo. A genuine
    // match should show the bug clearly during ordinary program content at least some of the
    // time, so the *max* across a few samples (not the average) is the right statistic — it only
    // takes one frame catching the bug to confirm this crop region means something for this
    // file. A file with the wrong crop position, a different bug entirely, or no bug at all
    // will have every sample stuck at a low, noisy similarity instead.
    public static double EstimateMaxLogoSimilarity(string referenceImagePath, IEnumerable<string> sampleFramePaths)
    {
        using var reference = Image.Load<Rgba32>(referenceImagePath);
        reference.Mutate(x => x.Resize(ThumbnailSize, ThumbnailSize));
        var mask = BuildLogoMask(reference);
        var refPixels = ExtractPixels(reference);

        var best = 0.0;
        foreach (var path in sampleFramePaths)
        {
            using var frame = Image.Load<Rgba32>(path);
            frame.Mutate(x => x.Resize(ThumbnailSize, ThumbnailSize));
            var sim = BestSlidingMatch(refPixels, ExtractPixels(frame), mask);
            if (sim > best) best = sim;
        }
        return best;
    }

    // Marks pixels whose luma differs enough from the reference crop's background to likely
    // be part of the logo glyph itself, rather than the backdrop behind it. Falls back to
    // using every pixel if that yields too few (e.g. a logo with very low contrast).
    private static bool[] BuildLogoMask(Image<Rgba32> reference)
    {
        int w = reference.Width, h = reference.Height, n = w * h;
        var luma = new double[n];

        reference.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
            {
                var span = rows.GetRowSpan(y);
                for (int x = 0; x < span.Length; x++)
                {
                    var p = span[x];
                    luma[y * w + x] = 0.299 * p.R + 0.587 * p.G + 0.114 * p.B;
                }
            }
        });

        var meanLuma = luma.Average();
        var mask = new bool[n];
        var minMaskFraction = 0.05;

        for (var contrastThreshold = 30.0; contrastThreshold >= 5.0; contrastThreshold -= 5.0)
        {
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                mask[i] = Math.Abs(luma[i] - meanLuma) > contrastThreshold;
                if (mask[i]) count++;
            }
            if (count >= n * minMaskFraction) return mask;
        }

        Array.Fill(mask, true); // low-contrast logo — fall back to comparing the whole crop
        return mask;
    }

    // Similarity of `reference` shifted by (dx, dy) relative to `frame` — both ThumbnailSize×ThumbnailSize.
    // Only pixels that fall within bounds in both images are compared; the overlap shrinks as |dx|
    // or |dy| grows. At (dx=0, dy=0) this is identical to the v1.28 fixed-position PixelSimilarity.
    // Returns 0 if the background (non-masked) pixels in the frame are too bright to host a dark logo.
    private static double SimAtOffset(Rgba32[] reference, Rgba32[] frame, bool[] mask, int dx, int dy)
    {
        const double maxBackgroundLuma = 150.0;
        int s  = ThumbnailSize;
        int x0 = Math.Max(0, -dx), x1 = Math.Min(s, s - dx);
        int y0 = Math.Max(0, -dy), y1 = Math.Min(s, s - dy);

        double sumSqDiff = 0;
        int maskedCount  = 0;
        double bgLumaSum = 0;
        int bgCount      = 0;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                var pa = reference[y * s + x];
                var pb = frame[(y + dy) * s + (x + dx)];
                if (mask[y * s + x])
                {
                    double dr = pa.R - pb.R, dg = pa.G - pb.G, db = pa.B - pb.B;
                    sumSqDiff += dr * dr + dg * dg + db * db;
                    maskedCount++;
                }
                else
                {
                    bgLumaSum += 0.299 * pb.R + 0.587 * pb.G + 0.114 * pb.B;
                    bgCount++;
                }
            }
        }

        if (bgCount > 0 && bgLumaSum / bgCount > maxBackgroundLuma) return 0.0;
        if (maskedCount == 0) return 1.0;
        var maxSqDiff = maskedCount * 3 * 255.0 * 255.0;
        return 1.0 - Math.Sqrt(sumSqDiff / maxSqDiff);
    }

    // Tries every (dx, dy) in [−SearchRadius, +SearchRadius]² and returns the highest similarity.
    // Used only by EstimateMaxLogoSimilarity — per-episode scoring uses a calibrated fixed offset
    // to avoid false-positive matches from random commercial content at off-center offsets.
    private static double BestSlidingMatch(Rgba32[] reference, Rgba32[] frame, bool[] mask)
    {
        double best = 0.0;
        for (int dy = -SearchRadius; dy <= SearchRadius; dy++)
        for (int dx = -SearchRadius; dx <= SearchRadius; dx++)
        {
            var sim = SimAtOffset(reference, frame, mask, dx, dy);
            if (sim > best) best = sim;
        }
        return best;
    }

    // Determines the (dx, dy) offset at which the logo consistently appears within the crop,
    // by summing SimAtOffset across a uniform sample of frames from the middle of the recording.
    //
    // Program frames show the logo at a stable position → that offset accumulates high similarity.
    // Commercial frames have random content → no single offset dominates across many samples.
    // The offset with the highest cumulative score is therefore a robust estimator of where the
    // logo really is, even when the recording is ~40% commercials.
    //
    // Only deviates from (0, 0) if the winner is meaningfully better — preserving v1.28 behavior
    // for well-aligned crops and episodes where the logo doesn't appear in the crop at all.
    private static (int dx, int dy) CalibrateLogoOffset(List<string> files, Rgba32[] refPixels, bool[] mask)
    {
        int diameter = 2 * SearchRadius + 1; // 17 — positions from -SearchRadius to +SearchRadius
        var cumSim   = new double[diameter * diameter];

        int start  = files.Count / 10;
        int end    = files.Count * 9 / 10;
        int stride = Math.Max(1, (end - start) / 40);
        int n      = 0;

        for (int i = start; i < end; i += stride)
        {
            Rgba32[] framePixels;
            using (var frame = Image.Load<Rgba32>(files[i]))
            {
                frame.Mutate(x => x.Resize(ThumbnailSize, ThumbnailSize));
                framePixels = ExtractPixels(frame);
            }

            for (int dy = -SearchRadius; dy <= SearchRadius; dy++)
            for (int dx = -SearchRadius; dx <= SearchRadius; dx++)
                cumSim[(dy + SearchRadius) * diameter + (dx + SearchRadius)] +=
                    SimAtOffset(refPixels, framePixels, mask, dx, dy);

            n++;
        }

        if (n == 0) return (0, 0);

        int bestIdx   = 0;
        int centerIdx = SearchRadius * diameter + SearchRadius; // (dx=0, dy=0)
        for (int i = 1; i < cumSim.Length; i++)
            if (cumSim[i] > cumSim[bestIdx]) bestIdx = i;

        // Only accept a non-zero offset if it is convincingly better — at least 0.05 per sample
        // above (0,0). Without this guard a slightly-off-center position could "win" due to
        // incidental low similarity values in commercial frames at (0,0) combined with the
        // background luma check sometimes returning 0 for borderline program frames.
        if (cumSim[bestIdx] < cumSim[centerIdx] + n * 0.05) return (0, 0);

        int bestDy = bestIdx / diameter - SearchRadius;
        int bestDx = bestIdx % diameter - SearchRadius;
        return (bestDx, bestDy);
    }

    // Extracts all pixels into a flat row-major array for random-access indexing
    // (ImageSharp's row-span API requires sequential row iteration; this lets us access
    // arbitrary (x, y) positions cheaply during sliding-window template matching).
    private static Rgba32[] ExtractPixels(Image<Rgba32> img)
    {
        var pixels = new Rgba32[img.Width * img.Height];
        int w = img.Width;
        img.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
            {
                var span = rows.GetRowSpan(y);
                for (int x = 0; x < span.Length; x++)
                    pixels[y * w + x] = span[x];
            }
        });
        return pixels;
    }

    // Classifies each sample against a single global `threshold`, debounces the resulting
    // presence signal, folds it into commercial/program segments, then snaps each commercial
    // break's length to the nearest ad-unit multiple (see SnapCommercialBreaksToAdUnits).
    //
    // A global threshold assumes the "logo present" baseline similarity is constant across the
    // whole episode. In practice it drifts (different scenes/lighting partially defeat the logo
    // mask even with the bug on screen), so a break whose dip isn't deep relative to the global
    // cutoff can go undetected even though it's clearly anomalous relative to its surroundings.
    // BuildSegmentsAdaptive below addresses that; this absolute version is kept for manual
    // threshold entry, where "an absolute number I can read off the chart" is more useful.
    public static List<Segment> BuildSegments(
        List<SampleScore> scores, double intervalSeconds, double threshold,
        double adUnitSeconds = 15.0, double minBreakSeconds = 59.0)
    {
        if (scores.Count == 0) return new List<Segment>();

        var present = scores.Select(s => s.Similarity >= threshold).ToArray();
        return ClassifyAndSnap(scores, intervalSeconds, present, adUnitSeconds, minBreakSeconds);
    }

    // Like BuildSegments, but classifies each sample relative to a rolling local baseline
    // instead of one fixed number for the whole episode. A sample counts as "logo present"
    // unless it falls more than `dropThreshold` below its local baseline. This catches breaks
    // whose dip is shallow in absolute terms but still a clear local anomaly, and is less
    // thrown off by scenes that happen to run lower similarity throughout (those just pull the
    // local baseline down with them) — PROVIDED the window is wide enough relative to the
    // longest break (see ComputeLocalBaseline).
    public static List<Segment> BuildSegmentsAdaptive(
        List<SampleScore> scores, double intervalSeconds, double dropThreshold,
        double windowRadiusSeconds = 300.0, double adUnitSeconds = 15.0, double minBreakSeconds = 59.0)
    {
        if (scores.Count == 0) return new List<Segment>();

        var baseline = ComputeLocalBaseline(scores, intervalSeconds, windowRadiusSeconds);
        return BuildSegmentsAdaptiveFromBaseline(scores, intervalSeconds, dropThreshold, baseline, adUnitSeconds, minBreakSeconds);
    }

    // Same as BuildSegmentsAdaptive, but takes an already-computed baseline. The baseline
    // doesn't depend on dropThreshold at all — only on the scores and window radius — so a
    // search that re-evaluates many dropThreshold candidates (see FindAdaptiveThresholdForTarget)
    // should compute it once and reuse it, rather than redoing the O(n × window) rolling
    // percentile pass on every candidate.
    public static List<Segment> BuildSegmentsAdaptiveFromBaseline(
        List<SampleScore> scores, double intervalSeconds, double dropThreshold, double[] baseline,
        double adUnitSeconds = 15.0, double minBreakSeconds = 59.0)
    {
        if (scores.Count == 0) return new List<Segment>();

        var present = new bool[scores.Count];
        for (int i = 0; i < scores.Count; i++)
            present[i] = scores[i].Similarity >= baseline[i] - dropThreshold;

        return ClassifyAndSnap(scores, intervalSeconds, present, adUnitSeconds, minBreakSeconds);
    }

    // Rolling local baseline of similarity, used as the "expected if logo is present" value for
    // adaptive classification. Two things make this robust against a break dragging its own
    // baseline down with it:
    //  - It uses the 65th percentile rather than the median, so the baseline tracks the
    //    upper/"good" part of the window even if a sizeable minority of it is inside a break.
    //  - The window needs to be wider than the longest break you expect, full stop — a window
    //    only slightly bigger than a break means that once you're more than half the window
    //    radius into the break, the window is sitting entirely inside it and the percentile
    //    just describes the ad, not the program. The default (300s radius => 600s window) comfortably
    //    covers ad breaks up into the 3-4 minute range; widen it further for unusually long breaks.
    public static double[] ComputeLocalBaseline(
        List<SampleScore> scores, double intervalSeconds, double windowRadiusSeconds, double percentile = 0.65)
    {
        int radiusSamples = Math.Max(1, (int)Math.Round(windowRadiusSeconds / intervalSeconds));
        var baseline = new double[scores.Count];

        for (int i = 0; i < scores.Count; i++)
        {
            int lo = Math.Max(0, i - radiusSamples);
            int hi = Math.Min(scores.Count - 1, i + radiusSamples);

            var window = new List<double>(hi - lo + 1);
            for (int j = lo; j <= hi; j++) window.Add(scores[j].Similarity);
            window.Sort();

            int idx = Math.Clamp((int)(window.Count * percentile), 0, window.Count - 1);
            baseline[i] = window[idx];
        }

        return baseline;
    }

    // Shared debounce + segment-build + ad-unit-snap pipeline used by both the absolute and
    // adaptive classifiers — they only differ in how `present` gets computed.
    private static List<Segment> ClassifyAndSnap(
        List<SampleScore> scores, double intervalSeconds, bool[] present,
        double adUnitSeconds, double minBreakSeconds)
    {
        var smoothed = new bool[scores.Count];

        // Simple majority-vote debounce: state at sample i is the majority logo-presence
        // value within a window of DebounceSamples centered on i.
        int half = DebounceSamples / 2;
        for (int i = 0; i < scores.Count; i++)
        {
            int lo = Math.Max(0, i - half);
            int hi = Math.Min(scores.Count - 1, i + half);
            int presentCount = 0;
            for (int j = lo; j <= hi; j++)
                if (present[j]) presentCount++;
            smoothed[i] = presentCount * 2 >= (hi - lo + 1);
        }

        var segments = new List<Segment>();
        bool curIsCommercial = !smoothed[0];
        double segStart = scores[0].TimeSeconds;

        for (int i = 1; i < scores.Count; i++)
        {
            bool isCommercial = !smoothed[i];
            if (isCommercial != curIsCommercial)
            {
                segments.Add(new Segment(segStart, scores[i].TimeSeconds, curIsCommercial));
                segStart = scores[i].TimeSeconds;
                curIsCommercial = isCommercial;
            }
        }

        var lastTime = scores[^1].TimeSeconds + intervalSeconds;
        segments.Add(new Segment(segStart, lastTime, curIsCommercial));

        return SnapCommercialBreaksToAdUnits(segments, adUnitSeconds, minBreakSeconds);
    }

    // Commercial breaks are built from individual 15s/30s ad slots, so a real break's total
    // length is almost always a multiple of 15s. The raw boundary-detection above is noisy at
    // the edges (debounce, compression artifacts, etc.), so round each detected break's length
    // to the nearest 15s multiple — anchored on its start, since that edge tends to be a hard
    // cut from program to ad. Breaks that round down below the minimum are treated as false
    // positives and dropped (merged back into the surrounding program).
    //
    // minBreakSeconds (default 59s) assumes a break bundles 2+ back-to-back spots, which holds
    // for breaks in the middle of the recording but not for a single promo slot at the very
    // start or end — a 15s leading/trailing promo is completely ordinary and shouldn't be
    // discarded as noise just because it's shorter than a typical mid-show break. So the first
    // and last segment only need to clear one ad unit, not the full minimum.
    public static List<Segment> SnapCommercialBreaksToAdUnits(
        List<Segment> segments, double adUnitSeconds, double minBreakSeconds)
    {
        if (segments.Count == 0) return segments;

        var snapped = new List<Segment>(segments.Count);
        double cursor = segments[0].StartSeconds;

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.IsCommercial)
            {
                var isEdgeSegment = i == 0 || i == segments.Count - 1;
                var effectiveMin = isEdgeSegment ? adUnitSeconds : minBreakSeconds;

                var units = Math.Round(seg.DurationSeconds / adUnitSeconds);
                var snappedDuration = units * adUnitSeconds;
                if (snappedDuration < effectiveMin) snappedDuration = 0;

                if (snappedDuration > 0)
                    snapped.Add(new Segment(cursor, cursor + snappedDuration, true));
                cursor += snappedDuration;
            }
            else
            {
                var end = Math.Max(cursor + 0.01, seg.EndSeconds);
                snapped.Add(new Segment(cursor, end, false));
                cursor = end;
            }
        }

        // Dropping a tiny commercial break leaves two adjacent program segments — merge them.
        var merged = new List<Segment>();
        foreach (var seg in snapped)
        {
            if (merged.Count > 0 && merged[^1].IsCommercial == seg.IsCommercial)
                merged[^1] = new Segment(merged[^1].StartSeconds, seg.EndSeconds, seg.IsCommercial);
            else
                merged.Add(seg);
        }

        return merged;
    }

    // The logo-presence signal alone can't tell where a fade-to-black bumper ends and the ad
    // content begins — it just knows roughly when the bug disappeared/reappeared, which can be
    // off by a lot more than a typical fade (e.g. an opening-titles sequence that suppresses the
    // bug entirely makes the raw boundary land wherever the deepest dip happens to be, which can
    // be tens of seconds from the true cut, and can contain several incidental black flashes —
    // e.g. between title cards — before the real cut to commercial). `maxNudgeSeconds` is also
    // the corroboration tolerance in ValidateBreaksAgainstBumpers, where it needs to stay tight
    // to avoid treating unrelated dips as false confirmation. But once a break has already been
    // validated as real, snapping its boundary to the nearest black/silent dip is much
    // lower-risk — we're not deciding whether it's a break anymore, just refining where it
    // actually starts/ends — so this searches considerably wider than the corroboration
    // tolerance, via FindChainedDip (see there for how it avoids grabbing a break's *other*
    // bumper instead of a decoy).
    //  - going INTO a commercial: the boundary moves to the END of the black/silent dip, so the
    //    fade-to-black and the black hold stay part of the kept program.
    //  - coming OUT of a commercial: the boundary moves to the START of the black/silent dip, so
    //    the black hold and fade-up-from-black stay part of the kept program.
    // Boundaries with no black/silent interval nearby (e.g. a hard cut with no bumper) are left
    // exactly where the logo analysis put them.
    public static List<Segment> RefineBoundariesWithBlackAndSilence(
        List<Segment> segments,
        List<(double Start, double End)> blackIntervals,
        List<(double Start, double End)> silenceIntervals,
        double maxNudgeSeconds = 6.0)
    {
        if (segments.Count < 2) return segments;

        var result = new List<Segment>(segments);
        var boundarySearchSeconds = Math.Max(maxNudgeSeconds, 90.0);

        for (int i = 0; i < result.Count - 1; i++)
        {
            var a = result[i];
            var b = result[i + 1];
            var boundary = a.EndSeconds;

            var intoCommercial = !a.IsCommercial && b.IsCommercial;
            var outOfCommercial = a.IsCommercial && !b.IsCommercial;
            if (!intoCommercial && !outOfCommercial) continue;

            var chosen = FindChainedDip(blackIntervals, boundary, boundarySearchSeconds, intoCommercial, a.StartSeconds, b.EndSeconds)
                         ?? FindChainedDip(silenceIntervals, boundary, boundarySearchSeconds / 2.0, intoCommercial, a.StartSeconds, b.EndSeconds);
            if (chosen is null) continue;

            var clampMin = a.StartSeconds + 0.1;
            var clampMax = b.EndSeconds - 0.1;
            if (clampMin >= clampMax) continue; // a or b is too short (near-degenerate) to safely nudge

            var newBoundary = intoCommercial ? chosen.Value.End : chosen.Value.Start;
            newBoundary = Math.Clamp(newBoundary, clampMin, clampMax);

            result[i] = new Segment(a.StartSeconds, newBoundary, a.IsCommercial);
            result[i + 1] = new Segment(newBoundary, b.EndSeconds, b.IsCommercial);
        }

        return result;
    }

    private static (double Start, double End)? FindNearestInterval(
        List<(double Start, double End)> intervals, double time, double maxDistance)
    {
        (double Start, double End)? best = null;
        var bestDistance = double.MaxValue;

        foreach (var interval in intervals)
        {
            var distance = time >= interval.Start && time <= interval.End
                ? 0.0
                : Math.Min(Math.Abs(time - interval.Start), Math.Abs(time - interval.End));

            if (distance <= maxDistance && distance < bestDistance)
            {
                bestDistance = distance;
                best = interval;
            }
        }

        return best;
    }

    // Starts from the dip nearest `time` (within maxDistance, bounded to [allowedStart,
    // allowedEnd] so it can't reach into an unrelated adjacent segment), then walks through
    // consecutive dips in the preferred direction (latest for entering a break, earliest for
    // leaving one) as long as each next dip starts within ChainGapToleranceSeconds of the
    // current one's end. This is how a cluster of incidental flashes (e.g. between title cards)
    // gets walked all the way to the one that's actually the real bumper, without that same
    // "keep extending" logic ever reaching all the way to a break's *other*, isolated bumper —
    // the gap to that one is far larger than the gap between consecutive flashes in a cluster,
    // so the walk stops well before it.
    private const double ChainGapToleranceSeconds = 20.0;

    private static (double Start, double End)? FindChainedDip(
        List<(double Start, double End)> intervals, double time, double maxDistance, bool preferLatest,
        double allowedStart, double allowedEnd)
    {
        var candidates = intervals
            .Where(iv => iv.Start >= allowedStart && iv.Start <= allowedEnd)
            .OrderBy(iv => iv.Start)
            .ToList();
        if (candidates.Count == 0) return null;

        var seedIndex = -1;
        var seedDistance = double.MaxValue;
        for (int idx = 0; idx < candidates.Count; idx++)
        {
            var iv = candidates[idx];
            var distance = time >= iv.Start && time <= iv.End
                ? 0.0
                : Math.Min(Math.Abs(time - iv.Start), Math.Abs(time - iv.End));
            if (distance <= maxDistance && distance < seedDistance)
            {
                seedDistance = distance;
                seedIndex = idx;
            }
        }
        if (seedIndex < 0) return null;

        var currentIndex = seedIndex;
        if (preferLatest)
        {
            while (currentIndex + 1 < candidates.Count &&
                   candidates[currentIndex + 1].Start - candidates[currentIndex].End <= ChainGapToleranceSeconds)
                currentIndex++;
        }
        else
        {
            while (currentIndex - 1 >= 0 &&
                   candidates[currentIndex].Start - candidates[currentIndex - 1].End <= ChainGapToleranceSeconds)
                currentIndex--;
        }

        return candidates[currentIndex];
    }

    // A network's own promos for its other shows almost always keep that network's bug visible
    // throughout — they want their branding up while they're advertising their own lineup — so
    // logo-absence detection is structurally blind to a leading/trailing promo, unlike a paid
    // third-party commercial where the bug genuinely disappears. This is a separate, opt-in
    // pass that looks for a different signal entirely: even a self-promo almost always cuts to
    // black/silence at its own boundary. If the recording's very first or last segment is
    // currently classified as program, this looks for a black/silent dip within the first/last
    // `maxPromoSeconds` of the recording and trims up to it, regardless of what the logo
    // similarity said there.
    public static List<Segment> TrimLeadingTrailingPromo(
        List<Segment> segments,
        List<(double Start, double End)> blackIntervals,
        List<(double Start, double End)> silenceIntervals,
        double maxPromoSeconds,
        double recordingDurationSeconds)
    {
        if (segments.Count == 0 || maxPromoSeconds <= 0) return segments;

        var result = new List<Segment>(segments);

        var first = result[0];
        // A raw, too-short commercial blip right at t=0 (e.g. a single misclassified second from
        // the logo pass) shouldn't block this — fold it into whatever program segment follows
        // and treat the combined span as the "first" block to search within, the same as if it
        // had been classified as program to begin with.
        if (first.IsCommercial && first.DurationSeconds < maxPromoSeconds && result.Count > 1 && !result[1].IsCommercial)
        {
            first = new Segment(first.StartSeconds, result[1].EndSeconds, false);
            result[0] = first;
            result.RemoveAt(1);
        }
        if (!first.IsCommercial)
        {
            // Same "prefer latest within a connected chain" logic as entering a normal break:
            // a promo can itself contain incidental flashes, and we want the last one before
            // sustained real content starts, not just the first thing near t=0.
            var dip = FindChainedDip(blackIntervals, 0, maxPromoSeconds, preferLatest: true, first.StartSeconds, first.EndSeconds)
                      ?? FindChainedDip(silenceIntervals, 0, maxPromoSeconds / 2.0, preferLatest: true, first.StartSeconds, first.EndSeconds);
            if (dip is not null && dip.Value.End > first.StartSeconds + 0.5 && dip.Value.End < first.EndSeconds)
            {
                result[0] = new Segment(first.StartSeconds, dip.Value.End, true);
                result.Insert(1, new Segment(dip.Value.End, first.EndSeconds, false));
            }
        }

        var last = result[^1];
        if (!last.IsCommercial)
        {
            // Cataloging can stop a few seconds short of the recording's true duration (e.g. an
            // fps-filter rounding artifact), so the segment list's own last EndSeconds isn't a
            // safe upper bound for candidates here — it can fall short of where the real closing
            // bumper actually is, silently excluding it. recordingDurationSeconds is what's
            // searched up to elsewhere in this method (the `time` to walk back from); the
            // candidate window needs to reach just as far, or a real trailing dip located in that
            // gap never gets considered at all.
            var dip = FindChainedDip(blackIntervals, recordingDurationSeconds, maxPromoSeconds, preferLatest: false, last.StartSeconds, recordingDurationSeconds)
                      ?? FindChainedDip(silenceIntervals, recordingDurationSeconds, maxPromoSeconds / 2.0, preferLatest: false, last.StartSeconds, recordingDurationSeconds);
            if (dip is not null && dip.Value.Start < recordingDurationSeconds - 0.5 && dip.Value.Start > last.StartSeconds)
            {
                var idx = result.Count - 1;
                result[idx] = new Segment(last.StartSeconds, dip.Value.Start, false);
                result.Add(new Segment(dip.Value.Start, recordingDurationSeconds, true));
            }
        }

        return result;
    }

    // A network promo airing at the tail end of a commercial break often has the station bug
    // present — the logo is legitimately up — but its content is rapid-fire cuts that are
    // utterly unlike a normal drama scene. Scene-change density (changes per second) lets us
    // catch these without disturbing genuine program content: real drama rarely exceeds
    // 0.15 sc/s even in action sequences, while a promotional montage typically runs
    // 0.4 sc/s or higher.
    //
    // Two shapes are handled:
    //
    //  (a) Isolated: a short program segment (≤ maxDurationSeconds) sandwiched between
    //      commercials on at least one side → flip the whole thing to commercial.
    //
    //  (b) Lead-in: the first few seconds of a longer post-commercial program segment are
    //      high-density (measured over a maxLeadInSeconds probe window) → find the first
    //      scene-change gap ≥ gapSeconds inside that window and trim the segment's start
    //      to that point, extending the preceding commercial to cover the promo.
    //
    // Case (b) is what catches a promo whose logo comes back up inside a commercial break
    // (so the logo detector places the break end at the promo start rather than after it).
    // The gap heuristic works because a real program act sustains for several seconds after
    // resuming, whereas a promo clip ends with a flash-cut that is immediately followed by
    // the black/silence bumper separating it from the episode proper.
    public static List<Segment> RemoveHighDensityProgramSegments(
        List<Segment> segments,
        List<double> sceneChangeTimes,
        double maxDurationSeconds = 45.0,
        double maxLeadInSeconds = 20.0,
        double minChangesPerSecond = 0.30,
        double gapSeconds = 4.0)
    {
        if (segments.Count == 0) return segments;

        var result = new List<Segment>(segments);

        // Pass (a): flip entire short segments that are adjacent to a commercial and
        // are uniformly high-density throughout.
        bool anyFlipped;
        do
        {
            anyFlipped = false;
            for (int i = 0; i < result.Count; i++)
            {
                var seg = result[i];
                if (seg.IsCommercial) continue;
                if (seg.DurationSeconds > maxDurationSeconds) continue;

                bool adjacentToCommercial = (i > 0 && result[i - 1].IsCommercial)
                                         || (i < result.Count - 1 && result[i + 1].IsCommercial);
                if (!adjacentToCommercial) continue;

                var changes = sceneChangeTimes.Count(t => t >= seg.StartSeconds && t <= seg.EndSeconds);
                var density = changes / seg.DurationSeconds;
                if (density < minChangesPerSecond) continue;

                result[i] = new Segment(seg.StartSeconds, seg.EndSeconds, true);
                anyFlipped = true;
            }

            if (anyFlipped)
                result = MergeAdjacentSameType(result);
        } while (anyFlipped);

        // Pass (b): trim high-density lead-ins off post-commercial program segments.
        // These are promos that have the logo up but are rapid-cut, causing the break-end
        // boundary to land at the promo start rather than at the program's true start.
        for (int i = 1; i < result.Count; i++)
        {
            var seg = result[i];
            if (seg.IsCommercial) continue;
            if (!result[i - 1].IsCommercial) continue; // only applies right after a commercial

            var probeEnd = seg.StartSeconds + Math.Min(maxLeadInSeconds, seg.DurationSeconds * 0.5);
            var probeChanges = sceneChangeTimes.Where(t => t >= seg.StartSeconds && t < probeEnd).OrderBy(t => t).ToList();
            if (probeChanges.Count == 0) continue;
            var probeDuration = probeEnd - seg.StartSeconds;
            var density = probeChanges.Count / probeDuration;
            if (density < minChangesPerSecond) continue;

            // Find the first gap >= gapSeconds that begins inside the probe window.
            // We check the gap between each probe change and the NEXT scene change in the
            // full list — this lets us see a gap whose far end lies beyond probeEnd, which
            // is the common case when the promo cluster ends right near the window boundary.
            var sortedAll = sceneChangeTimes.OrderBy(t => t).ToList();
            double splitPoint = -1;
            foreach (var change in probeChanges)
            {
                var nextIdx = sortedAll.BinarySearch(change);
                if (nextIdx < 0) nextIdx = ~nextIdx;
                else nextIdx++; // advance past the current change
                double nextChange = nextIdx < sortedAll.Count ? sortedAll[nextIdx] : double.MaxValue;
                if (nextChange - change >= gapSeconds)
                {
                    splitPoint = change; // end of the high-density cluster
                    break;
                }
            }

            if (splitPoint < 0) continue; // no clear gap found — leave boundary alone
            if (splitPoint <= seg.StartSeconds + 1.0) continue; // degenerate (gap at very start)
            if (splitPoint >= seg.EndSeconds - 1.0) continue;   // would swallow the whole segment

            // Extend preceding commercial to splitPoint; program starts at splitPoint.
            result[i - 1] = new Segment(result[i - 1].StartSeconds, splitPoint, true);
            result[i]     = new Segment(splitPoint, seg.EndSeconds, false);
        }

        return result;
    }

    private static List<Segment> MergeAdjacentSameType(List<Segment> segments)
    {
        var merged = new List<Segment> { segments[0] };
        for (int i = 1; i < segments.Count; i++)
        {
            var prev = merged[^1];
            var cur = segments[i];
            if (prev.IsCommercial == cur.IsCommercial)
                merged[^1] = new Segment(prev.StartSeconds, cur.EndSeconds, prev.IsCommercial);
            else
                merged.Add(cur);
        }
        return merged;
    }

    // The logo signal alone can't distinguish "a real ad break" from "a stretch where the bug
    // happens to be hidden for some other reason" — most commonly the opening titles, where
    // networks often suppress the bug entirely, or a dark scene that defeats the logo mask.
    // A real commercial break is always bracketed by a cut-to-black/silence bumper on at least
    // one side (often both); the show's own content almost never is. So: any "commercial"
    // segment with no black/silence dip near either of its edges gets demoted back to program
    // before boundary nudging runs. This is what actually fixes false positives like a title
    // sequence getting clipped — raising the minimum break length alone can't, since the false
    // positive can legitimately run as long as the titles do.
    //
    // This tolerance is deliberately its own constant, not tied to the GUI's "Max nudge"
    // field: that field controls how far the *boundary-nudge* step (below) is allowed to search
    // once a break is already trusted, which is a much lower-risk operation than deciding
    // whether to trust it in the first place. A too-tight corroboration tolerance rejects real
    // breaks whose raw (pre-nudge) boundary lands a bit far from any bumper; a too-loose one
    // (e.g. reusing the nudge step's ~90s reach) lets almost any dip find *some* black/silent
    // event purely by chance in a long recording, defeating corroboration's whole purpose.
    public static List<Segment> ValidateBreaksAgainstBumpers(
        List<Segment> segments,
        List<(double Start, double End)> blackIntervals,
        List<(double Start, double End)> silenceIntervals,
        double maxBumperDistanceSeconds = 20.0)
    {
        if (segments.Count == 0) return segments;

        // Silence is weaker evidence than black — a quiet line reading can trigger it just as
        // easily as a real dead-air bumper, whereas a genuine cut-to-black almost never happens
        // mid-scene. A single coincidental silence event on just one edge isn't enough (that's
        // exactly how a sustained-but-shallow dip in show content — e.g. a darker scene that
        // partially defeats the logo mask without it being an ad — can get incorrectly
        // corroborated and validated as a break). So: one black hit on *either* edge is enough
        // (strong evidence), but silence alone only counts if it corroborates *both* edges.
        var silenceToleranceSeconds = maxBumperDistanceSeconds / 2.0;

        var validated = new List<Segment>(segments.Count);
        foreach (var seg in segments)
        {
            if (seg.IsCommercial)
            {
                var hasBlackStart = FindNearestInterval(blackIntervals, seg.StartSeconds, maxBumperDistanceSeconds) is not null;
                var hasBlackEnd = FindNearestInterval(blackIntervals, seg.EndSeconds, maxBumperDistanceSeconds) is not null;
                var hasSilenceStart = FindNearestInterval(silenceIntervals, seg.StartSeconds, silenceToleranceSeconds) is not null;
                var hasSilenceEnd = FindNearestInterval(silenceIntervals, seg.EndSeconds, silenceToleranceSeconds) is not null;

                var corroborated = hasBlackStart || hasBlackEnd || (hasSilenceStart && hasSilenceEnd);
                validated.Add(new Segment(seg.StartSeconds, seg.EndSeconds, corroborated));
            }
            else
            {
                validated.Add(seg);
            }
        }

        // Demoting an uncorroborated break leaves adjacent program segments — merge them.
        var merged = new List<Segment>();
        foreach (var seg in validated)
        {
            if (merged.Count > 0 && merged[^1].IsCommercial == seg.IsCommercial)
                merged[^1] = new Segment(merged[^1].StartSeconds, seg.EndSeconds, seg.IsCommercial);
            else
                merged.Add(seg);
        }

        return merged;
    }

    // Some networks keep their bug visible through most or all of a commercial pod (seen e.g.
    // on H&I) — logo-absence can never detect that no matter how the threshold is tuned, because
    // the premise it relies on (bug disappears during ads) simply doesn't hold for that content.
    // But a real ad pod is still bracketed by cut-to-black bumpers even then. This looks for
    // pairs of black dips whose raw gap falls in a plausible break-length range, entirely
    // independently of the logo signal. Consecutive pairs only (not every combination), since a
    // real pod's own internal transitions between spots would otherwise create a combinatorial
    // explosion of nested candidates.
    //
    // The candidate's edges are the dips' own natural boundaries — entering the break lands on
    // the END of the first dip, leaving it lands on the START of the second — same convention as
    // RefineBoundariesWithBlackAndSilence's nudge, so the fade-to/from-black stays attached to
    // the program side on both ends rather than getting rounded outward to some ad-unit multiple.
    //
    // Both dips in the pair must also be *isolated* — no other black dip within
    // isolationToleranceSeconds on their outward-facing side. Without that, a title sequence's
    // cluster of incidental flickers (or a double-flicker right at a real break's own boundary)
    // produces phantom bridges: pairing one decoy from a cluster with some unrelated dip much
    // further away, landing on a plausible-looking length purely by coincidence. A genuine ad
    // pod's bracketing dips don't have other black activity crowded right next to them on the
    // program side.
    //
    // The floor is deliberately lower than the logo path's minBreakSeconds: a clean, isolated
    // black bracket on both sides is much stronger evidence than a bare similarity dip, so even
    // a single ~30s spot pod is plausible here without the same false-positive risk.
    //
    // But isolated black timing alone isn't sufficient either — a show with any dramatic content
    // (fast-cut fight scenes, flashbacks) produces plenty of isolated black flashes that have
    // nothing to do with commercials, and two of them can coincidentally land a plausible
    // ad-pod-length apart purely by chance. A real "bug stays visible" pod still has to look like
    // *something* in the logo signal — even if it never dips far enough to cross the configured
    // threshold, real ad content is noisier/lower than clean program (confirmed against the case
    // this function was built for: H&I's ad pods showed sustained, if shallow, dips throughout,
    // not flat high similarity). So: require a meaningful fraction of the candidate span to read
    // below baseline by at least a small margin — comfortably looser than the user's configured
    // threshold, just enough to rule out "this span is confidently, uniformly logo-present, i.e.
    // ordinary program" before trusting the black timing alone.
    //
    // 0.40 came from sweeping 0.15-0.70 against five episodes across three different shows: a
    // real break's fraction was consistently 53-79%, while a real, standalone false candidate
    // (no competing candidate to out-rank — just genuinely too weak on its own) measured ~20% on
    // one show. 0.35-0.45 was a flat plateau with no regressions on any episode; 0.40 sits in the
    // middle of it. Above ~0.50 it starts rejecting genuine breaks on the noisier shows.
    //
    // maxBreakSeconds=360 (was 300): a real ad pod measured 315.6s on one tracked episode (NCIS
    // Hawai'i - Dies Irae) and got rejected outright by the old 300s cap regardless of how strong
    // its absence evidence was — confirmed by raising the cap alone and watching that exact break
    // get picked up. 360s gives headroom past that without it being a meaningfully looser filter.
    public static List<(double Start, double End)> FindBlackBridgedBreaks(
        List<(double Start, double End)> blackIntervals,
        List<SampleScore>? scores = null, double[]? baseline = null,
        double minBreakSeconds = 25.0, double maxBreakSeconds = 360.0, double isolationToleranceSeconds = 20.0,
        double minAbsentFraction = 0.40, double softDropMargin = 0.05, int maxSpan = 3)
    {
        // A real bumper sometimes registers as a tight double-flash (two separate blackdetect
        // hits a couple seconds apart) rather than one continuous dip, and a real break can also
        // land right at the tail of a busy decoy cluster (e.g. immediately after the opening
        // titles' own flicker — confirmed happening in practice on two different episodes).
        // Left alone, both poison isolation — a nearby decoy looks like it's crowding the real
        // pairing, so the genuine break gets thrown out by the very check meant to protect it.
        // Merging anything within ChainGapToleranceSeconds (the same tolerance FindChainedDip
        // uses to decide what counts as "one cluster") into a single combined dip fixes that.
        //
        // This was tried once before with just the isolation check in place and reverted — it
        // let a stray candidate through (the merged cluster's *other* side ends up looking
        // spuriously isolated, since the whole cluster collapsed to one anchor). What makes it
        // safe now is the similarity check below: a phantom candidate spanning real, confidently-
        // classified program won't show meaningful absence, so it gets rejected on that basis
        // instead of relying on isolation distance alone to catch it.
        var sorted = MergeCloseIntervals(blackIntervals, ChainGapToleranceSeconds);

        // A dip can't anchor two accepted breaks (one bumper at the end of a real break can't
        // also be the start of a phantom second one a couple minutes later), but a single
        // left-to-right greedy scan picks whichever candidate comes first, not whichever is
        // actually better supported — and "first" can be a false positive. In one real case
        // (a busy cold-open/credits cluster merging into one anchor), the resulting bridge over
        // real program had *more* incidental similarity noise than the genuine break sharing its
        // boundary, just not enough to be flagged on its own. So: collect every candidate that
        // independently passes isolation/duration/absence, then resolve conflicts (candidates
        // that would reuse the same dip) by preferring the one with the strongest absence
        // evidence, not scan order.
        // A real pod's own internal transitions between spots are expected and shouldn't need to
        // be isolated from each other — only the *outer* edges (entering/leaving the whole pod)
        // need to look like a real bumper. Pairing strictly i with i+1 misses a pod whose own
        // internal cut happens to register as black too: that splits one real break into two
        // independently-plausible sub-candidates, and only one can win. So: also try pairing i
        // with i+2 and i+3, treating whatever's in between as internal pod structure rather than
        // requiring it to be isolated on its own.
        var rawCandidates = new List<(int Lo, int Hi, double Start, double End, double AbsentFraction)>();
        for (int i = 0; i < sorted.Count - 1; i++)
        {
            var isolatedBefore = i == 0 || sorted[i].Start - sorted[i - 1].End > isolationToleranceSeconds;
            if (!isolatedBefore) continue;

            for (int j = i + 1; j <= Math.Min(i + maxSpan, sorted.Count - 1); j++)
            {
                var isolatedAfter = j == sorted.Count - 1 || sorted[j + 1].Start - sorted[j].End > isolationToleranceSeconds;
                if (!isolatedAfter) continue;

                var gapStart = sorted[i].End;
                var gapEnd = sorted[j].Start;
                var duration = gapEnd - gapStart;
                if (duration < minBreakSeconds || duration > maxBreakSeconds) continue;

                var absentFraction = scores is not null && baseline is not null
                    ? ComputeAbsentFraction(scores, baseline, gapStart, gapEnd, softDropMargin)
                    : 1.0;
                if (absentFraction < minAbsentFraction) continue;

                rawCandidates.Add((i, j, gapStart, gapEnd, absentFraction));
            }
        }

        // Conflicts are range overlaps now, not just shared endpoints — a wider candidate spans
        // every dip between its own endpoints, so it can't coexist with anything that touches one
        // of those interior dips either.
        //
        // Resolution order: absence fraction first, not span width. Span-width-first was tried —
        // it correctly recovers a pod split by its own internal transition (the wide candidate
        // spanning both halves wins), but it just as readily recovers a *false* wide candidate
        // that happens to span both a real short ad and the real program next to it, which is
        // exactly the cold-open/credits problem this resolution step exists to prevent in the
        // first place. There's no cheap way to tell "wide because it's one real pod" from "wide
        // because it accidentally bridges two unrelated things" from the aggregate fraction alone
        // — so this prefers the safer failure mode (a multi-transition pod's far side sometimes
        // stays uncaught) over the riskier one (real program getting swallowed).
        var claimed = new bool[sorted.Count];
        var candidates = new List<(double Start, double End)>();
        foreach (var c in rawCandidates.OrderByDescending(c => c.AbsentFraction))
        {
            var conflict = false;
            for (int k = c.Lo; k <= c.Hi && !conflict; k++)
                if (claimed[k]) conflict = true;
            if (conflict) continue;

            for (int k = c.Lo; k <= c.Hi; k++) claimed[k] = true;
            candidates.Add((c.Start, c.End));
        }
        candidates = candidates.OrderBy(c => c.Start).ToList();

        return candidates;
    }

    // Bridges a single black/silent event to the nearest qualifying scene cut, for the case
    // FindBlackBridgedBreaks can't help with at all: a real break missing a bracket on *both*
    // sides has nothing to pair, but a break missing it on just one side still has the other —
    // an isolated black/silent dip with no partner nearby. A real ad pod's far edge usually still
    // shows up as *something* visually even when there's no black/silent transition there (some
    // networks don't bracket every edge the same way) — the program resumes on a different shot,
    // composition changes, etc. The scene cut alone proves nothing on its own (ordinary dramatic
    // content cuts constantly) — it only matters paired with the same absence-fraction validation
    // used everywhere else, checked across the whole candidate span between the known dip and the
    // candidate cut.
    public static List<(double Start, double End)> FindSceneChangeBridgedBreaks(
        List<(double Start, double End)> blackIntervals, List<double> sceneChangeTimes,
        List<SampleScore>? scores = null, double[]? baseline = null,
        double minBreakSeconds = 59.0, double maxBreakSeconds = 360.0, double isolationToleranceSeconds = 20.0,
        double minAbsentFraction = 0.40, double softDropMargin = 0.05)
    {
        var results = new List<(double Start, double End)>();
        if (scores is null || baseline is null || sceneChangeTimes.Count == 0) return results;

        var sorted = MergeCloseIntervals(blackIntervals, ChainGapToleranceSeconds);
        var rawCandidates = new List<(double Start, double End, double AbsentFraction)>();

        for (int i = 0; i < sorted.Count; i++)
        {
            // Only a dip with no partner on the relevant side counts as "missing a bracket" —
            // one that already has a neighbor close by is exactly what FindBlackBridgedBreaks
            // exists to pair on its own, so reaching for a scene cut here would just add a
            // weaker, redundant candidate alongside a stronger one already covering it.
            var isolatedBefore = i == 0 || sorted[i].Start - sorted[i - 1].End > isolationToleranceSeconds;
            var isolatedAfter = i == sorted.Count - 1 || sorted[i + 1].Start - sorted[i].End > isolationToleranceSeconds;

            foreach (var sceneTime in sceneChangeTimes)
            {
                if (isolatedAfter)
                {
                    var forwardSpan = sceneTime - sorted[i].End;
                    if (forwardSpan >= minBreakSeconds && forwardSpan <= maxBreakSeconds)
                        Consider(sorted[i].End, sceneTime);
                }
                if (isolatedBefore)
                {
                    var backwardSpan = sorted[i].Start - sceneTime;
                    if (backwardSpan >= minBreakSeconds && backwardSpan <= maxBreakSeconds)
                        Consider(sceneTime, sorted[i].Start);
                }
            }
        }

        // A scene cut near several different black dips can produce overlapping candidates;
        // same resolution as FindBlackBridgedBreaks — strongest absence evidence wins, and
        // overlapping losers are dropped rather than left to double-count the same break.
        var claimed = new List<(double Start, double End)>();
        foreach (var c in rawCandidates.OrderByDescending(c => c.AbsentFraction))
        {
            if (claimed.Any(k => c.Start < k.End && c.End > k.Start)) continue;
            claimed.Add((c.Start, c.End));
            results.Add((c.Start, c.End));
        }

        return results.OrderBy(c => c.Start).ToList();

        void Consider(double start, double end)
        {
            var fraction = ComputeAbsentFraction(scores!, baseline!, start, end, softDropMargin);
            if (fraction >= minAbsentFraction) rawCandidates.Add((start, end, fraction));
        }
    }

    private static double ComputeAbsentFraction(
        List<SampleScore> scores, double[] baseline, double rangeStart, double rangeEnd, double softDropMargin)
    {
        int total = 0, absent = 0;
        foreach (var s in scores)
        {
            if (s.TimeSeconds < rangeStart || s.TimeSeconds > rangeEnd) continue;
            var idx = (int)s.TimeSeconds;
            if (idx >= baseline.Length) continue;
            total++;
            if (s.Similarity < baseline[idx] - softDropMargin) absent++;
        }
        return total > 0 ? (double)absent / total : 0.0;
    }

    // Several pipeline steps (bumper validation, boundary nudging, bridging) can each leave
    // behind a zero/near-zero-duration segment when two boundaries from different steps land on
    // the same instant — cosmetic only (Cutter already skips near-zero kept segments when
    // cutting), but it shows up oddly in the review grid otherwise. Rather than patch each step
    // individually, this runs once at the end of the full pipeline and catches all of them.
    public static List<Segment> RemoveDegenerateSegments(List<Segment> segments)
    {
        var result = new List<Segment>();
        foreach (var seg in segments)
        {
            if (seg.DurationSeconds <= 0.05) continue;

            if (result.Count > 0 && result[^1].IsCommercial == seg.IsCommercial)
                result[^1] = new Segment(result[^1].StartSeconds, seg.EndSeconds, seg.IsCommercial);
            else
                result.Add(seg);
        }
        return result;
    }

    // Cataloging samples once per intervalSeconds and can stop a few seconds short of the
    // recording's true duration (e.g. an fps-filter rounding artifact) — every segment list
    // derived from it inherits that shortfall, which silently drops the last few seconds of the
    // actual file from the cut output entirely (neither kept nor counted as removed). Stretching
    // whatever segment is last out to the true duration fixes that regardless of its type.
    public static List<Segment> ExtendLastSegmentToDuration(List<Segment> segments, double recordingDurationSeconds)
    {
        if (segments.Count == 0 || segments[^1].EndSeconds >= recordingDurationSeconds) return segments;

        var result = new List<Segment>(segments);
        var last = result[^1];
        result[^1] = new Segment(last.StartSeconds, recordingDurationSeconds, last.IsCommercial);
        return result;
    }

    private static List<(double Start, double End)> MergeCloseIntervals(
        List<(double Start, double End)> intervals, double toleranceSeconds)
    {
        var sorted = intervals.OrderBy(iv => iv.Start).ToList();
        var merged = new List<(double Start, double End)>();

        foreach (var iv in sorted)
        {
            if (merged.Count > 0 && iv.Start - merged[^1].End <= toleranceSeconds)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, iv.End));
            else
                merged.Add(iv);
        }

        return merged;
    }

    // Folds black-bridged candidates into a logo-detected segment list, stamping the bridge's
    // own boundaries over whatever was there before — including an existing commercial segment,
    // not just a program one. A bridge candidate is backed by clean, isolated black brackets on
    // both sides; a logo-path commercial nearby is only as good as wherever the threshold search
    // happened to land, which can clip a break short (e.g. the raw dip is brief even though the
    // real pod runs much longer once you look at where it's actually bracketed by black). Letting
    // the logo path's guess win by default — only filling in pure-program gaps — left exactly
    // that kind of short, wrong commercial in place instead of the bridge's more precise span.
    public static List<Segment> MergeBlackBridgedBreaks(List<Segment> segments, List<(double Start, double End)> bridgedBreaks)
    {
        var result = new List<Segment>(segments);

        foreach (var (bridgeStart, bridgeEnd) in bridgedBreaks)
        {
            var stamped = new List<Segment>();
            var inserted = false;

            foreach (var seg in result)
            {
                if (seg.EndSeconds <= bridgeStart || seg.StartSeconds >= bridgeEnd)
                {
                    stamped.Add(seg);
                    continue;
                }

                if (seg.StartSeconds < bridgeStart - 0.01)
                    stamped.Add(new Segment(seg.StartSeconds, bridgeStart, seg.IsCommercial));
                if (!inserted)
                {
                    stamped.Add(new Segment(bridgeStart, bridgeEnd, true));
                    inserted = true;
                }
                if (seg.EndSeconds > bridgeEnd + 0.01)
                    stamped.Add(new Segment(bridgeEnd, seg.EndSeconds, seg.IsCommercial));
            }

            result = stamped;
        }

        // A bridge candidate's boundary can land exactly where the logo path's own boundary
        // already was (e.g. one bracketing the break's exit, the other its entry), leaving two
        // adjacent same-type segments that are really one continuous break/program stretch, or —
        // when two *different*-type segments both happen to land on the exact same instant — a
        // degenerate zero-length segment sandwiched between them. Cosmetic only — cut accuracy
        // doesn't depend on it (Cutter already skips near-zero-duration kept segments) — but
        // worth tidying up before either artifact reaches the review grid.
        var merged = new List<Segment>();
        foreach (var seg in result)
        {
            if (seg.DurationSeconds <= 0.05) continue;

            if (merged.Count > 0 && merged[^1].IsCommercial == seg.IsCommercial)
                merged[^1] = new Segment(merged[^1].StartSeconds, seg.EndSeconds, seg.IsCommercial);
            else
                merged.Add(seg);
        }

        return merged;
    }

    // Scans the similarity threshold over a fine grid so the resulting kept (program) duration
    // lands close to targetProgramSeconds. This used to be a binary search, on the assumption
    // that logo-presence is monotonic in threshold (lower threshold => more "present" => more
    // program kept) — true for the raw classification, but corroboration (which can accept or
    // reject a whole break based on a single black/silence check) makes the *final* programTotal
    // non-monotonic with small threshold changes, so bisection could get misled into a much
    // worse local result and — worse — wasn't even reproducible: the same file could converge
    // differently across runs depending on which side of a corroboration "cliff" the bisection
    // path happened to land on. A full grid scan costs nothing extra (~100ms per candidate per
    // the observed run times) and evaluates the whole range, so it can't be misled that way.
    // If black/silence intervals are supplied (pass null to skip), each candidate classification
    // is also run through ValidateBreaksAgainstBumpers + RefineBoundariesWithBlackAndSilence
    // before measuring its program length, so the search target reflects the same post-processing
    // the final result will get.
    public static (List<Segment> Segments, double Threshold) FindThresholdForTarget(
        List<SampleScore> scores, double intervalSeconds, double targetProgramSeconds,
        double adUnitSeconds = 15.0, double minBreakSeconds = 59.0,
        List<(double Start, double End)>? blackIntervals = null,
        List<(double Start, double End)>? silenceIntervals = null,
        double maxNudgeSeconds = 6.0,
        int gridSteps = 200)
    {
        var evaluated = new List<(double Candidate, double Diff)>(gridSteps + 1);

        // Black-bridged breaks (bug stays visible through the pod) don't depend on the logo
        // candidate at all, so they're found once and folded into every grid point's evaluation.
        // Without this, the search target (programTotal) only reflects what the logo path can
        // ever see — which, for content where bridging finds most of the real ad time, can never
        // get anywhere near the target no matter the threshold, so the search converges on
        // whatever degenerate point happens to minimize an unreachable objective instead of the
        // threshold that's actually right once the real pipeline (which does include bridging)
        // runs.
        var bridgeBaseline = ComputeLocalBaseline(scores, intervalSeconds, 300.0);
        var bridgedBreaks = blackIntervals is not null ? FindBlackBridgedBreaks(blackIntervals, scores, bridgeBaseline) : new List<(double Start, double End)>();

        for (int i = 0; i <= gridSteps; i++)
        {
            double candidate = (double)i / gridSteps;
            var segments = BuildSegments(scores, intervalSeconds, candidate, adUnitSeconds, minBreakSeconds);
            if (blackIntervals is not null && silenceIntervals is not null)
            {
                segments = ValidateBreaksAgainstBumpers(segments, blackIntervals, silenceIntervals);
                segments = RefineBoundariesWithBlackAndSilence(segments, blackIntervals, silenceIntervals, maxNudgeSeconds);
                segments = MergeBlackBridgedBreaks(segments, bridgedBreaks);
            }
            double programTotal = segments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
            evaluated.Add((candidate, Math.Abs(programTotal - targetProgramSeconds)));
        }

        var chosen = PickPlateauMedian(evaluated);
        var finalSegments = BuildSegments(scores, intervalSeconds, chosen, adUnitSeconds, minBreakSeconds);
        if (blackIntervals is not null && silenceIntervals is not null)
        {
            finalSegments = ValidateBreaksAgainstBumpers(finalSegments, blackIntervals, silenceIntervals);
            finalSegments = RefineBoundariesWithBlackAndSilence(finalSegments, blackIntervals, silenceIntervals, maxNudgeSeconds);
            finalSegments = MergeBlackBridgedBreaks(finalSegments, bridgedBreaks);
        }
        return (finalSegments, chosen);
    }

    // Picking the single candidate closest to the target is fragile when the objective is
    // non-monotonic (see FindThresholdForTarget): a single degenerate point (e.g. an almost
    // empty segmentation) can coincidentally land closer to the target number than any sensible
    // threshold does, purely by chance cancellation. So instead: find the single best-scoring
    // point, then expand outward from it only while each next neighbor stays within a tolerance
    // band of that best score — the *contiguous* plateau of comparably-good answers around the
    // genuine optimum — and return its median.
    //
    // Critically, this must walk outward from the best point rather than collecting every
    // qualifying point anywhere in the grid. Once corroboration is in the loop, raw classification
    // tends to flatten out completely past some threshold (nothing left to detect, so every
    // higher candidate gives the exact same degenerate result) — that flat tail can span most of
    // the grid. If "plateau" meant "every point within the band," that tail's sheer size would
    // swamp the median even when a much better, narrower plateau exists elsewhere — which is
    // exactly what was happening before this was scoped to a contiguous walk.
    private static double PickPlateauMedian(List<(double Candidate, double Diff)> evaluated)
    {
        var bestIndex = 0;
        for (int i = 1; i < evaluated.Count; i++)
            if (evaluated[i].Diff < evaluated[bestIndex].Diff) bestIndex = i;

        var bestDiff = evaluated[bestIndex].Diff;
        var band = Math.Max(30.0, bestDiff * 1.5);

        int lo = bestIndex, hi = bestIndex;
        while (lo > 0 && evaluated[lo - 1].Diff <= bestDiff + band) lo--;
        while (hi < evaluated.Count - 1 && evaluated[hi + 1].Diff <= bestDiff + band) hi++;

        var plateau = evaluated.Skip(lo).Take(hi - lo + 1).Select(e => e.Candidate).OrderBy(c => c).ToList();
        return plateau[plateau.Count / 2];
    }

    // Same idea as FindThresholdForTarget, but scans the adaptive drop-threshold instead of an
    // absolute similarity cutoff. Direction is the same: a larger drop-threshold is looser (more
    // program kept), a smaller one is stricter — but see FindThresholdForTarget for why this is
    // a grid scan rather than a bisection.
    public static (List<Segment> Segments, double DropThreshold) FindAdaptiveThresholdForTarget(
        List<SampleScore> scores, double intervalSeconds, double targetProgramSeconds,
        double windowRadiusSeconds = 300.0, double adUnitSeconds = 15.0, double minBreakSeconds = 59.0,
        List<(double Start, double End)>? blackIntervals = null,
        List<(double Start, double End)>? silenceIntervals = null,
        double maxNudgeSeconds = 6.0,
        int gridSteps = 200,
        bool favorKeepingProgram = false,
        List<double>? sceneChangeTimes = null)
    {
        const double maxDrop = 0.6;
        var baseline = ComputeLocalBaseline(scores, intervalSeconds, windowRadiusSeconds);
        var evaluated = new List<(double Candidate, double Diff)>(gridSteps + 1);

        // See FindThresholdForTarget's matching comment — without this, the search target never
        // reflects what the real pipeline (which folds in bridging afterward) actually produces.
        var bridgedBreaks = blackIntervals is not null ? FindBlackBridgedBreaks(blackIntervals, scores, baseline) : new List<(double Start, double End)>();

        // Program-length matching is too coarse a signal once corroboration is doing the real
        // precision work: missing one short break barely moves the total, so the "best" length
        // match and a result that's missing a genuine break can come out nearly tied — and worse,
        // there's often no sharp step in between them for a plateau walk to stop at, so it can't
        // reliably tell the two apart (see PickPlateauMedian's history for the dead end that
        // motivated this). A small fixed dip already gets excellent results once corroboration
        // and bridging are active, since they're what actually reject false positives, not the
        // raw threshold. So: try that first, and only fall back to the full grid search if it
        // lands well outside the user's expected length — a sign this content doesn't fit the
        // usual pattern and the length target is the best signal available after all.
        // How much to trust additional absence-only evidence (black-bridging, sustained-absence)
        // beyond what's already corroborated isn't a constant — it depends on how clean *this*
        // recording's own logo signal turns out to be, and that's only knowable by looking at the
        // recording itself. Measured directly: a translucent/soft-edged bug can show as much
        // spurious absence in ordinary program as in a real break, while a crisp solid-block bug
        // separates the two cleanly. Rather than ask the user to characterize their own bug's
        // signal quality, estimate it from the safe-default pass already computed below (it's
        // already corroborated against black/silence, so it's a reasonable proxy for "probable
        // break" regions even before this function has picked a final threshold) and tighten the
        // absence-only evidence bar automatically when that signal doesn't separate cleanly.
        var signalSeparation = double.NaN;
        if (blackIntervals is not null && silenceIntervals is not null)
        {
            var safeSegments = BuildSegmentsAdaptiveFromBaseline(scores, intervalSeconds, SafeDefaultDip, baseline, adUnitSeconds, minBreakSeconds);
            safeSegments = ValidateBreaksAgainstBumpers(safeSegments, blackIntervals, silenceIntervals);
            safeSegments = RefineBoundariesWithBlackAndSilence(safeSegments, blackIntervals, silenceIntervals, maxNudgeSeconds);
            safeSegments = MergeBlackBridgedBreaks(safeSegments, bridgedBreaks);
            var safeCutoff = baseline.Select(b => b - SafeDefaultDip).ToArray();
            signalSeparation = EstimateAbsenceSignalSeparation(scores, safeCutoff, safeSegments);

            // A length match this close usually means the safe default nailed every break — but
            // it can also mean a *missed* break (its duration absorbed into an adjacent one by
            // baseline drift) happened to land close to target by coincidence, canceling out
            // against some other small error elsewhere. EstimateAbsenceSignalSeparation is exactly
            // the tool for telling these apart (confirmed on a real episode: a ~3-minute break sat
            // squarely between two black-frame bumpers the cache had already recorded, yet safe-
            // default's own bridging fraction wasn't tuned aggressively enough for this recording's
            // depressed local baseline to pick it up — the length still came out plausible only
            // because that miss happened to offset other small errors elsewhere). NaN means no
            // breaks exist to measure separation from at all, which is a fine reason to trust the
            // length match; a low but *measured* separation is the dangerous case this guards.
            const double minTrustedSeparation = 0.10;
            var safeProgramTotal = safeSegments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
            var lengthMatches = Math.Abs(safeProgramTotal - targetProgramSeconds) <= Math.Max(180.0, targetProgramSeconds * 0.1);
            if (lengthMatches && (double.IsNaN(signalSeparation) || signalSeparation >= minTrustedSeparation))
                return (safeSegments, SafeDefaultDip);
        }

        for (int i = 0; i <= gridSteps; i++)
        {
            double candidate = maxDrop * i / gridSteps;
            var segments = BuildSegmentsAdaptiveFromBaseline(scores, intervalSeconds, candidate, baseline, adUnitSeconds, minBreakSeconds);
            if (blackIntervals is not null && silenceIntervals is not null)
            {
                segments = ValidateBreaksAgainstBumpers(segments, blackIntervals, silenceIntervals);
                segments = RefineBoundariesWithBlackAndSilence(segments, blackIntervals, silenceIntervals, maxNudgeSeconds);
                segments = MergeBlackBridgedBreaks(segments, bridgedBreaks);
            }
            double programTotal = segments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
            evaluated.Add((candidate, Math.Abs(programTotal - targetProgramSeconds)));
        }

        var chosen = PickPlateauMedian(evaluated);
        var finalSegments = BuildSegmentsAdaptiveFromBaseline(scores, intervalSeconds, chosen, baseline, adUnitSeconds, minBreakSeconds);
        if (blackIntervals is not null && silenceIntervals is not null)
        {
            finalSegments = ValidateBreaksAgainstBumpers(finalSegments, blackIntervals, silenceIntervals);
            finalSegments = RefineBoundariesWithBlackAndSilence(finalSegments, blackIntervals, silenceIntervals, maxNudgeSeconds);

            // Falling through to here means the safe-default pass didn't land near the target on
            // its own, so signalSeparation reflects a real measurement of this recording's signal
            // (not the NaN "never measured" case) — recompute bridging with whatever bar that
            // measurement calls for, rather than the plain default used for the coarse grid search.
            var adaptiveBridgeFraction = double.IsNaN(signalSeparation) ? 0.40 : AdaptiveAbsenceFractionFloor(0.40, FavorProgramAbsentFraction, signalSeparation);
            if (favorKeepingProgram) adaptiveBridgeFraction = Math.Max(adaptiveBridgeFraction, FavorProgramAbsentFraction);
            var finalBridgeBaseline = ComputeLocalBaseline(scores, intervalSeconds, windowRadiusSeconds);
            var finalBridgedBreaks = FindBlackBridgedBreaks(blackIntervals, scores, finalBridgeBaseline, minAbsentFraction: adaptiveBridgeFraction);
            finalSegments = MergeBlackBridgedBreaks(finalSegments, finalBridgedBreaks);

            if (sceneChangeTimes is not null)
            {
                var sceneBridgedBreaks = FindSceneChangeBridgedBreaks(blackIntervals, sceneChangeTimes, scores, finalBridgeBaseline, minAbsentFraction: adaptiveBridgeFraction);
                finalSegments = MergeBlackBridgedBreaks(finalSegments, sceneBridgedBreaks);
            }

            var adaptiveSustainedFraction = double.IsNaN(signalSeparation) ? 0.60 : AdaptiveAbsenceFractionFloor(0.60, FavorProgramSustainedAbsenceFraction, signalSeparation);
            if (favorKeepingProgram) adaptiveSustainedFraction = Math.Max(adaptiveSustainedFraction, FavorProgramSustainedAbsenceFraction);
            var cutoff = baseline.Select(b => b - chosen).ToArray();
            var sustainedAbsenceBreaks = FindSustainedAbsenceBreaks(
                scores, cutoff, intervalSeconds, blackIntervals, silenceIntervals, minAbsentFraction: adaptiveSustainedFraction);
            finalSegments = MergeBlackBridgedBreaks(finalSegments, sustainedAbsenceBreaks);
        }
        return (finalSegments, chosen);
    }

    // Picks between the local-adaptive (rolling baseline) and flat-absolute-threshold
    // classification strategies automatically, rather than asking the user to guess which suits
    // their recording. Adaptive is the better default in almost every case tested so far — it's
    // why it's been the default for a long time — but its whole premise (a rolling local baseline
    // reflects "logo present" better than one fixed number) breaks down if that baseline itself
    // isn't stable, e.g. a recording where ordinary scene brightness swings drag the rolling
    // value around as much as the bug itself would. There's no way to know which situation a given
    // recording is in without just trying both and comparing: run each strategy fully (including
    // its own corroboration/bridging), then measure how cleanly *that strategy's own* resulting
    // classification separates absence in its commercial segments from its program segments — the
    // same idea as EstimateAbsenceSignalSeparation, just applied to compare two candidate
    // classifications against each other instead of measuring one signal in isolation. Whichever
    // separates more cleanly is, by construction, the one that fits this particular recording.
    public static (List<Segment> Segments, double Threshold, bool UsedAdaptive) SelectBestThresholdStrategy(
        List<SampleScore> scores, double intervalSeconds, double targetProgramSeconds,
        double windowRadiusSeconds = 300.0, double adUnitSeconds = 15.0, double minBreakSeconds = 59.0,
        List<(double Start, double End)>? blackIntervals = null,
        List<(double Start, double End)>? silenceIntervals = null,
        double maxNudgeSeconds = 6.0,
        bool favorKeepingProgram = false,
        List<double>? sceneChangeTimes = null)
    {
        var full = SelectBestThresholdStrategyValidated(
            scores, intervalSeconds, targetProgramSeconds, windowRadiusSeconds, adUnitSeconds, minBreakSeconds,
            blackIntervals, silenceIntervals, maxNudgeSeconds, favorKeepingProgram, sceneChangeTimes);
        return (full.Segments, full.Threshold, full.UsedAdaptive);
    }

    // A batch run with no one watching has to be able to tell "I cut this episode" from "I
    // mangled this episode" on its own — silently handing back a recording that's 5-10+ minutes
    // shorter than expected is worse than not finishing at all, because nothing else in the
    // pipeline flags that as wrong. This wraps strategy selection with two independent checks —
    // kept length vs. target (below), and break count (DefaultMaxReasonableBreakCount, below that)
    // — either one failing means the winning candidate is suspect (not just "close enough is
    // impossible for this recording"): try the *other* fully-finished candidate (both are always
    // computed all the way through here, not just the winner, specifically so this fallback has
    // something real to fall back to) before giving up. If neither clears both bars,
    // PassedValidation comes back false and the caller must not proceed to cut — this is exactly
    // the failure mode a hands-off batch run can't self-correct past (confirmed on a real
    // recording: adaptive mode produced 19 fragmented segments and kept 38 of an expected 43
    // minutes, driven by a logo-similarity signal that was pure noise for that specific episode —
    // no strategy choice fixes a signal that bad, so failing loudly and leaving the file untouched
    // is the only safe outcome).
    public const double DefaultMaxUnderrunFraction = 0.07;

    // The length check above can be fooled the same way EstimateAbsenceSignalSeparation already
    // warns it can: a signal noisy enough to misclassify large stretches in *both* directions can
    // land close to the target length by coincidence even though the segmentation itself is
    // garbage (confirmed on a real episode: adaptive mode's own separation measured 0.331, squarely
    // inside the 0.28-0.55 range every clean-signal episode in the tracked regression set measured
    // for its own winning candidate — indistinguishable by that metric alone — while 40% of the
    // episode was actually misclassified against ground truth, because roughly as much got wrongly
    // cut as wrongly kept). Break count is an independent tell that doesn't rely on the same self-
    // referential absence measurement at all: every clean-signal episode tracked so far tops out
    // at 6 real commercial breaks in its winning candidate, while both confirmed-bad episodes
    // landed at 9 and 10 — a wide, clearly separated gap. This won't catch every possible failure
    // shape, but it catches the specific one the length check alone missed, using evidence the
    // length check can't see.
    public const int DefaultMaxReasonableBreakCount = 8;

    public static (List<Segment> Segments, double Threshold, bool UsedAdaptive, bool PassedValidation, double KeptSeconds, bool UsedFallbackStrategy)
        SelectBestThresholdStrategyValidated(
        List<SampleScore> scores, double intervalSeconds, double targetProgramSeconds,
        double windowRadiusSeconds = 300.0, double adUnitSeconds = 15.0, double minBreakSeconds = 59.0,
        List<(double Start, double End)>? blackIntervals = null,
        List<(double Start, double End)>? silenceIntervals = null,
        double maxNudgeSeconds = 6.0,
        bool favorKeepingProgram = false,
        List<double>? sceneChangeTimes = null,
        double maxUnderrunFraction = DefaultMaxUnderrunFraction,
        int maxReasonableBreakCount = DefaultMaxReasonableBreakCount)
    {
        var (adaptiveSegments, drop) = FindAdaptiveThresholdForTarget(
            scores, intervalSeconds, targetProgramSeconds, windowRadiusSeconds, adUnitSeconds, minBreakSeconds,
            blackIntervals, silenceIntervals, maxNudgeSeconds, favorKeepingProgram: favorKeepingProgram, sceneChangeTimes: sceneChangeTimes);

        var (absoluteSegmentsRaw, threshold) = FindThresholdForTarget(
            scores, intervalSeconds, targetProgramSeconds, adUnitSeconds, minBreakSeconds,
            blackIntervals, silenceIntervals, maxNudgeSeconds);

        var adaptiveBaseline = ComputeLocalBaseline(scores, intervalSeconds, windowRadiusSeconds);
        var adaptiveCutoff = adaptiveBaseline.Select(b => b - drop).ToArray();
        var absoluteCutoff = Enumerable.Repeat(threshold, scores.Count).ToArray();

        var adaptiveSeparation = EstimateAbsenceSignalSeparation(scores, adaptiveCutoff, adaptiveSegments);
        var absoluteSeparationRaw = EstimateAbsenceSignalSeparation(scores, absoluteCutoff, absoluteSegmentsRaw);

        // FindAdaptiveThresholdForTarget already runs sustained-absence detection (with its own
        // signal-quality-tuned fraction) internally — applying it again here would merge in a
        // second, separately-tuned pass on top of an already-finalized result (confirmed by
        // testing: it visibly degraded results that were already correct). Only the absolute-
        // threshold candidate needs the tail merge added here, since FindThresholdForTarget never
        // had a cutoff curve to pair the absence check with before now. Always finished in full
        // (not just when it wins) so a length-check fallback has a genuinely complete candidate
        // to fall back to, not a half-finished one that would look worse than it really is.
        var absoluteSegments = ApplyAbsoluteTailMerges(
            absoluteSegmentsRaw, scores, intervalSeconds, windowRadiusSeconds, absoluteCutoff,
            blackIntervals, silenceIntervals, sceneChangeTimes, favorKeepingProgram, absoluteSeparationRaw);
        // Re-measure separation against the fully-merged result — the raw pre-merge separation
        // above only exists to compute the fraction floors the merge itself needs.
        var absoluteSeparation = EstimateAbsenceSignalSeparation(scores, absoluteCutoff, absoluteSegments);

        // Either measurement can come back NaN (e.g. one strategy found no breaks at all to
        // compare) — when only one side has a real number, prefer whichever does. Otherwise,
        // absolute only wins by a comfortable margin (not just any edge) — confirmed by testing
        // that the raw separation comparison alone isn't trustworthy enough on its own: an
        // aggressive flat threshold can fragment a recording into many small misclassified pieces
        // that happen to land close to the target length by coincidence (errors in both
        // directions canceling out), which both program-length matching *and* this separation
        // metric can be fooled by at the same time. Every recording tested so far that genuinely
        // called for adaptive kept its separation comfortably below this margin regardless, so a
        // real win for absolute should still clear it easily — this just stops a marginal,
        // possibly-coincidental edge from overriding the long-validated safer default.
        const double absoluteStrategyMinMargin = 0.20;

        // The separation metric above measures a candidate against its OWN classification, so
        // it can't tell "genuinely clean signal" from "confidently wrong": a flat absolute cutoff
        // sitting inside a noisy patch (e.g. a dim/dramatic scene where logo similarity
        // legitimately drops) will carve that patch into many small commercial/program slivers,
        // and by construction each "commercial" sliver measures low similarity while each
        // "program" sliver measures high — self-consistent and confidently wrong at the same time
        // (confirmed on a real episode: absolute mode fragmented ~10 minutes of one dim scene into
        // six alternating slivers, each comfortably clearing the separation margin, while adaptive
        // mode's baseline-relative cutoff tracked the dip and kept it as one continuous segment).
        // A flat cutoff producing far more commercial segments than the adaptive baseline is
        // exactly the shape of that failure, independent of what the separation score claims.
        const double fragmentationMaxRatio = 1.5;
        var adaptiveBreakCount = adaptiveSegments.Count(s => s.IsCommercial);
        var absoluteBreakCount = absoluteSegments.Count(s => s.IsCommercial);
        var absoluteFragmented = adaptiveBreakCount > 0 && absoluteBreakCount > adaptiveBreakCount * fragmentationMaxRatio;

        bool primaryIsAdaptive;
        if (double.IsNaN(absoluteSeparation) ||
            double.IsNaN(adaptiveSeparation) && absoluteSeparation < absoluteStrategyMinMargin ||
            !double.IsNaN(adaptiveSeparation) && absoluteSeparation - adaptiveSeparation < absoluteStrategyMinMargin ||
            absoluteFragmented)
        {
            primaryIsAdaptive = true;
        }
        else
        {
            primaryIsAdaptive = false;
        }

        double KeptSeconds(List<Segment> segs) => segs.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
        var minAcceptableSeconds = targetProgramSeconds * (1.0 - maxUnderrunFraction);
        bool IsAcceptable(List<Segment> segs, double kept) =>
            kept >= minAcceptableSeconds && segs.Count(s => s.IsCommercial) <= maxReasonableBreakCount;

        var (primarySegments, primaryThreshold) = primaryIsAdaptive ? (adaptiveSegments, drop) : (absoluteSegments, threshold);
        var primaryKept = KeptSeconds(primarySegments);
        if (IsAcceptable(primarySegments, primaryKept))
            return (primarySegments, primaryThreshold, primaryIsAdaptive, true, primaryKept, false);

        // Primary failed one of the checks badly enough to be suspect — see whether the strategy
        // it didn't pick would have avoided the same failure. This is a real, fully-finished
        // alternative (see above), not a partial one, so this comparison is fair.
        var (fallbackSegments, fallbackThreshold) = primaryIsAdaptive ? (absoluteSegments, threshold) : (adaptiveSegments, drop);
        var fallbackKept = KeptSeconds(fallbackSegments);
        if (IsAcceptable(fallbackSegments, fallbackKept))
            return (fallbackSegments, fallbackThreshold, !primaryIsAdaptive, true, fallbackKept, true);

        // Neither candidate reaches an acceptable length and break count — this isn't a strategy-
        // choice problem, it's a sign the underlying logo-absence signal itself can't be trusted
        // for this recording. Return the primary result anyway (so a caller that wants to inspect
        // it can), but PassedValidation=false is the signal that it must not be used to cut.
        return (primarySegments, primaryThreshold, primaryIsAdaptive, false, primaryKept, false);
    }

    private static List<Segment> ApplyAbsoluteTailMerges(
        List<Segment> segments, List<SampleScore> scores, double intervalSeconds, double windowRadiusSeconds,
        double[] cutoff, List<(double Start, double End)>? blackIntervals, List<(double Start, double End)>? silenceIntervals,
        List<double>? sceneChangeTimes, bool favorKeepingProgram, double signalSeparation)
    {
        if (blackIntervals is null || silenceIntervals is null) return segments;

        var sustainedFraction = double.IsNaN(signalSeparation) ? 0.60 : AdaptiveAbsenceFractionFloor(0.60, FavorProgramSustainedAbsenceFraction, signalSeparation);
        if (favorKeepingProgram) sustainedFraction = Math.Max(sustainedFraction, FavorProgramSustainedAbsenceFraction);
        var sustainedAbsenceBreaks = FindSustainedAbsenceBreaks(scores, cutoff, intervalSeconds, blackIntervals, silenceIntervals, minAbsentFraction: sustainedFraction);
        segments = MergeBlackBridgedBreaks(segments, sustainedAbsenceBreaks);

        if (sceneChangeTimes is not null)
        {
            var bridgeFraction = double.IsNaN(signalSeparation) ? 0.40 : AdaptiveAbsenceFractionFloor(0.40, FavorProgramAbsentFraction, signalSeparation);
            if (favorKeepingProgram) bridgeFraction = Math.Max(bridgeFraction, FavorProgramAbsentFraction);
            var baseline = ComputeLocalBaseline(scores, intervalSeconds, windowRadiusSeconds);
            var sceneBridgedBreaks = FindSceneChangeBridgedBreaks(blackIntervals, sceneChangeTimes, scores, baseline, minAbsentFraction: bridgeFraction);
            segments = MergeBlackBridgedBreaks(segments, sceneBridgedBreaks);
        }

        return segments;
    }

    // SelectBestThresholdStrategyValidated's own pass/fail check runs before trim-promo and the
    // scene-density pass, both of which only ever remove/merge segments (never add), so checking
    // there can reject a recording that the *final* pipeline would have produced a perfectly
    // acceptable result for (confirmed on a real episode: strategy selection saw 9 breaks and
    // failed the sanity cap, but trim-promo + scene-density merged it down to 8 — within the cap —
    // for a final result that was 97% accurate against ground truth). This re-checks the same two
    // conditions (kept length, break count) against whatever the caller considers truly final —
    // after every refinement step has run — so a recording only gets rejected for what's actually
    // going to end up in the output, not an intermediate count that later steps would have fixed.
    public static (bool Passed, double KeptSeconds, int BreakCount) ValidateFinalSegments(
        List<Segment> segments, double targetProgramSeconds,
        double maxUnderrunFraction = DefaultMaxUnderrunFraction,
        int maxReasonableBreakCount = DefaultMaxReasonableBreakCount)
    {
        var keptSeconds = segments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
        var breakCount = segments.Count(s => s.IsCommercial);
        var minAcceptableSeconds = targetProgramSeconds * (1.0 - maxUnderrunFraction);
        var passed = keptSeconds >= minAcceptableSeconds && breakCount <= maxReasonableBreakCount;
        return (passed, keptSeconds, breakCount);
    }

    // How well this recording's logo-absence signal separates real breaks from ordinary program,
    // measured directly from it rather than assumed: average absence fraction inside segments
    // already classified (and corroborated) as commercial, minus the same for segments classified
    // as program. A clean solid-block bug separates these by a wide margin; a translucent/soft-
    // edged bug can show as much absence in ordinary program as in a real break, collapsing this
    // toward zero or negative. NaN if there's nothing of one kind to compare (e.g. no breaks found
    // at all yet).
    public static double EstimateAbsenceSignalSeparation(
        List<SampleScore> scores, double[] cutoff, List<Segment> probableSegments)
    {
        double AbsenceFraction(double start, double end)
        {
            var indices = Enumerable.Range(0, scores.Count).Where(i => scores[i].TimeSeconds >= start && scores[i].TimeSeconds < end).ToList();
            return indices.Count == 0 ? double.NaN : indices.Count(i => scores[i].Similarity < cutoff[i]) / (double)indices.Count;
        }

        var breakFractions = probableSegments.Where(s => s.IsCommercial).Select(s => AbsenceFraction(s.StartSeconds, s.EndSeconds)).Where(f => !double.IsNaN(f)).ToList();
        var programFractions = probableSegments.Where(s => !s.IsCommercial).Select(s => AbsenceFraction(s.StartSeconds, s.EndSeconds)).Where(f => !double.IsNaN(f)).ToList();
        if (breakFractions.Count == 0 || programFractions.Count == 0) return double.NaN;

        return breakFractions.Average() - programFractions.Average();
    }

    // Maps a measured signal separation to an absence-fraction floor between the normal default
    // and the stronger "favor program" bar: comfortable separation (>=0.25, seen on every clean-
    // signal episode tested) trusts the normal default; zero or negative separation (seen on the
    // one noisy-signal episode that motivated this — real breaks measured *lower* absence than
    // ordinary program) demands the strongest bar automatically, regardless of whether the user
    // turned on "favor keeping program" themselves. Linear in between.
    private static double AdaptiveAbsenceFractionFloor(double normalValue, double favorValue, double signalSeparation)
    {
        const double comfortableSeparation = 0.25;
        if (signalSeparation >= comfortableSeparation) return normalValue;
        if (signalSeparation <= 0.0) return favorValue;
        var t = signalSeparation / comfortableSeparation;
        return favorValue + (normalValue - favorValue) * t;
    }

    // Detects breaks purely from sustained logo-absence, without requiring a black-event bracket
    // on either side. FindBlackBridgedBreaks credits absence fraction too, but only as
    // corroboration for an already-paired black-event bracket — a real break missing a clean
    // bracket on one or both sides (a known, recurring failure category, since not every break
    // has an isolated black/silence dip right at its edges) gets no benefit from it at all.
    //
    // Validated directly against several previously-tracked episodes before adding this: when the
    // logo signal is clean, sustained absence over a real break measured 61-100%, against 5-55%
    // for ordinary mid-program windows in the same episode — a strong, near-standalone signal on
    // its own. It isn't universal: a noisy/weak logo signal (a translucent watermark with soft
    // compositing edges blending into varying backgrounds, rather than a crisp solid block) can
    // show just as much spurious absence in ordinary program as in a real break — one tested
    // episode showed real breaks as low as 12% against program control windows as high as 88%,
    // fully inverted. That's exactly why this is one additional candidate source merged alongside
    // the others (black-bridging, adaptive threshold) rather than a replacement for any of them —
    // different recordings need different combinations of evidence, depending on how clean their
    // own logo signal turns out to be, and no single technique reaches every case.
    public static List<(double Start, double End)> FindSustainedAbsenceBreaks(
        List<SampleScore> scores, double[] cutoff, double intervalSeconds,
        List<(double Start, double End)>? blackIntervals = null, List<(double Start, double End)>? silenceIntervals = null,
        double minBreakSeconds = 59.0, double maxBreakSeconds = 360.0,
        double minAbsentFraction = 0.60, double windowSeconds = 30.0)
    {
        var n = scores.Count;
        if (n == 0) return new();

        // Takes the per-sample cutoff directly (rather than a separate baseline + drop) so every
        // caller — adaptive search, a manual local-dip, or a flat manual similarity threshold —
        // can reuse whatever "presence" cutoff it already computed for its own classification,
        // instead of this needing to know which kind of threshold produced it.
        var isAbsent = new bool[n];
        for (int i = 0; i < n; i++) isAbsent[i] = scores[i].Similarity < cutoff[i];

        // A sliding window rather than a single-sample test: an isolated noisy sample shouldn't
        // flip a verdict, but a sustained stretch where most samples read absent is exactly the
        // "dead giveaway" case — something is going on here even without a black bracket to anchor
        // it to.
        var windowRadius = Math.Max(1, (int)Math.Round(windowSeconds / intervalSeconds / 2));
        var candidate = new bool[n];
        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - windowRadius), hi = Math.Min(n - 1, i + windowRadius);
            int absentCount = 0;
            for (int j = lo; j <= hi; j++) if (isAbsent[j]) absentCount++;
            candidate[i] = (double)absentCount / (hi - lo + 1) >= minAbsentFraction;
        }

        var results = new List<(double Start, double End)>();
        int start = -1;
        for (int i = 0; i < n; i++)
        {
            if (candidate[i] && start < 0) start = i;
            if (!candidate[i] && start >= 0)
            {
                AddIfValid(start, i - 1);
                start = -1;
            }
        }
        if (start >= 0) AddIfValid(start, n - 1);

        return results;

        void AddIfValid(int loIdx, int hiIdx)
        {
            var s = scores[loIdx].TimeSeconds;
            var e = scores[hiIdx].TimeSeconds + intervalSeconds;
            var dur = e - s;
            if (dur < minBreakSeconds || dur > maxBreakSeconds) return;
            results.Add((SnapToNearbyEvent(s, isEnd: false), SnapToNearbyEvent(e, isEnd: true)));
        }

        // Boundaries derived purely from a sliding window are fuzzy by construction — they mark
        // roughly where the sustained-absence stretch starts/ends, not a precise cut point. If
        // there's any black or silence event nearby (even one too weak/unisolated to have formed
        // its own bracket candidate elsewhere), snapping to it gives a real edge instead of an
        // approximate one.
        double SnapToNearbyEvent(double t, bool isEnd)
        {
            const double snapToleranceSeconds = 20.0;
            var best = t;
            var bestDistance = snapToleranceSeconds;
            foreach (var (eventStart, eventEnd) in (blackIntervals ?? Enumerable.Empty<(double Start, double End)>())
                     .Concat(silenceIntervals ?? Enumerable.Empty<(double Start, double End)>()))
            {
                var eventEdge = isEnd ? eventEnd : eventStart;
                var distance = Math.Abs(eventEdge - t);
                if (distance < bestDistance) { bestDistance = distance; best = eventEdge; }
            }
            return best;
        }
    }
}
