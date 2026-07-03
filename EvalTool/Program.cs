using System.Globalization;
using System.Text.Json;
using CommercialCutter;

if (args.Length >= 1 && args[0] == "--pickref")
{
    // usage: evaltool --pickref <video> <x> <y> <w> <h>
    var prVideo = args[1];
    var prCrop = new CropRect(int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]));
    var prDuration = await Ffmpeg.GetDurationSecondsAsync(prVideo);
    var candidates = await LogoDetector.PickReferenceFrameCandidatesAsync(prVideo, prDuration, prCrop, 3);
    Console.WriteLine($"Candidates: {string.Join(", ", candidates.Select(c => c.ToString("F1")))}");
    return 0;
}

if (args.Length >= 1 && args[0] == "--autodetect")
{
    if (args.Length < 2)
    {
        Console.Error.WriteLine("usage: evaltool --autodetect <video>");
        return 1;
    }
    var adVideo = args[1];
    var adDuration = await Ffmpeg.GetDurationSecondsAsync(adVideo);
    Console.WriteLine($"Duration: {adDuration:F1}s");
    var progress = new Progress<double>(pct => Console.Write($"\r{pct:F0}%   "));
    var suggestion = await LogoDetector.AutoDetectAsync(adVideo, adDuration, progress);
    Console.WriteLine();
    if (suggestion is null)
    {
        Console.WriteLine("No confident candidate found.");
        return 1;
    }
    var c = suggestion.Crop;
    Console.WriteLine($"Suggested crop: x={c.X} y={c.Y} w={c.Width} h={c.Height}");
    Console.WriteLine($"Suggested sample-at: {suggestion.SampleAtSeconds:F1}s");
    Console.WriteLine($"Confidence: {suggestion.Confidence:F2}");
    return 0;
}

if (args.Length < 6)
{
    Console.Error.WriteLine("usage: evaltool <video> <config.json> <thumbsDir> <groundTruthTsv> <intervalSeconds> <expectedMinutes>");
    Console.Error.WriteLine("       evaltool --autodetect <video>");
    return 1;
}

var video = args[0];
var config = ConfigStore.LoadConfig(args[1]);
var thumbsDir = args[2];
var tsvPath = args[3];
var interval = double.Parse(args[4], CultureInfo.InvariantCulture);
var expectedMinutes = double.Parse(args[5], CultureInfo.InvariantCulture);

var duration = await Ffmpeg.GetDurationSecondsAsync(video);

var recropArgIndex = Array.IndexOf(args, "--recrop");
if (recropArgIndex >= 0)
{
    var rx = int.Parse(args[recropArgIndex + 1], CultureInfo.InvariantCulture);
    var ry = int.Parse(args[recropArgIndex + 2], CultureInfo.InvariantCulture);
    var rw = int.Parse(args[recropArgIndex + 3], CultureInfo.InvariantCulture);
    var rh = int.Parse(args[recropArgIndex + 4], CultureInfo.InvariantCulture);
    var crop = new CropRect(rx, ry, rw, rh);
    var sampleAt = args.Length > recropArgIndex + 5 && double.TryParse(args[recropArgIndex + 5], CultureInfo.InvariantCulture, out var sa)
        ? sa : config.SampleAtSeconds ?? duration * 0.25;
    Console.WriteLine($"Recataloging with crop x={rx} y={ry} w={rw} h={rh} sampleAt={sampleAt:F1}...");
    await Cataloger.CatalogAsync(video, crop, thumbsDir, interval, duration);
    var recropRefPath = Path.Combine(thumbsDir, "..", "recrop_reference.jpg");
    await Cataloger.CatalogReferenceCropAsync(video, sampleAt, crop, recropRefPath);
    config = new CutterConfig(crop, Path.GetFullPath(recropRefPath), config.FrameWidth, config.FrameHeight, sampleAt);
}

var cachePath = video + ".blacksilence.cache.json";
List<(double Start, double End)> black, silence;
if (File.Exists(cachePath))
{
    Console.WriteLine("Loading cached black/silence intervals...");
    var cached = JsonSerializer.Deserialize<CachedBlackSilence>(File.ReadAllText(cachePath))!;
    black = cached.Black.Select(x => (x[0], x[1])).ToList();
    silence = cached.Silence.Select(x => (x[0], x[1])).ToList();
}
else
{
    Console.WriteLine("Scanning black/silence (full decode pass — will be cached for next time)...");
    (black, silence) = await Ffmpeg.DetectBlackAndSilenceAsync(video, duration);
    var toSave = new CachedBlackSilence
    {
        Black = black.Select(b => new[] { b.Start, b.End }).ToArray(),
        Silence = silence.Select(s => new[] { s.Start, s.End }).ToArray(),
    };
    File.WriteAllText(cachePath, JsonSerializer.Serialize(toSave));
}

List<double>? sceneChanges = null;
if (args.Contains("--scene-bridge"))
{
    var sceneCachePath = video + ".scenechange.cache.json";
    if (File.Exists(sceneCachePath))
    {
        Console.WriteLine("Loading cached scene changes...");
        sceneChanges = JsonSerializer.Deserialize<double[]>(File.ReadAllText(sceneCachePath))!.ToList();
    }
    else
    {
        Console.WriteLine("Scanning scene changes (full decode pass — will be cached for next time)...");
        sceneChanges = await Ffmpeg.DetectSceneChangesAsync(video, duration);
        File.WriteAllText(sceneCachePath, JsonSerializer.Serialize(sceneChanges));
    }
    Console.WriteLine($"Found {sceneChanges.Count} scene change(s).");
}

Console.WriteLine("Scoring thumbnails against reference...");
var scores = Analyzer.ScoreThumbnails(thumbsDir, config.ReferenceImagePath, interval);
if (args.Contains("--max-sim"))
{
    Console.WriteLine($"Max similarity overall: {scores.Max(s => s.Similarity):F3}");
    Console.WriteLine($"95th percentile: {scores.Select(s => s.Similarity).OrderBy(x => x).ElementAt((int)(scores.Count * 0.95)):F3}");
    // Simulates the GUI's "Check Compatibility" sampling at a few candidate sample counts, to
    // calibrate sampleCount/matchThreshold against real episodes when adding new shows.
    foreach (var sampleCount in new[] { 8, 40, 60 })
    {
        var picked = Enumerable.Range(0, sampleCount).Select(s => scores[(int)(scores.Count * (0.1 + 0.8 * s / (sampleCount - 1)))].Similarity).ToList();
        Console.WriteLine($"{sampleCount}-sample max: {picked.Max():F3}");
    }
    return 0;
}

List<Segment> segments;
double drop;
var fixedDropArgIndex = Array.IndexOf(args, "--fixed-drop");
var adUnitArgIndex = Array.IndexOf(args, "--ad-unit");
var adUnitSeconds = adUnitArgIndex >= 0 ? double.Parse(args[adUnitArgIndex + 1], CultureInfo.InvariantCulture) : 15.0;
var minBreakArgIndex = Array.IndexOf(args, "--min-break");
var minBreakSeconds = minBreakArgIndex >= 0 ? double.Parse(args[minBreakArgIndex + 1], CultureInfo.InvariantCulture) : 59.0;

if (fixedDropArgIndex >= 0)
{
    drop = double.Parse(args[fixedDropArgIndex + 1], CultureInfo.InvariantCulture);
    var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    segments = Analyzer.BuildSegmentsAdaptiveFromBaseline(scores, interval, drop, baseline, adUnitSeconds, minBreakSeconds);
    Console.WriteLine($"Before corroboration: {segments.Count(s => s.IsCommercial)} commercial segment(s)");
    foreach (var s in segments.Where(s => s.IsCommercial))
        Console.WriteLine($"  raw AD {TimeSpan.FromSeconds(s.StartSeconds):hh\\:mm\\:ss} - {TimeSpan.FromSeconds(s.EndSeconds):hh\\:mm\\:ss}");
    segments = Analyzer.ValidateBreaksAgainstBumpers(segments, black, silence);
    segments = Analyzer.RefineBoundariesWithBlackAndSilence(segments, black, silence);
    Console.WriteLine($"Using fixed drop threshold {drop:F4}");
}
else if (args.Contains("--auto-strategy"))
{
    var (autoSegments, autoThreshold, usedAdaptive, _, keptSeconds, usedFallback) = Analyzer.SelectBestThresholdStrategyValidated(
        scores, interval, expectedMinutes * 60.0, blackIntervals: black, silenceIntervals: silence, sceneChangeTimes: sceneChanges,
        favorKeepingProgram: args.Contains("--favor-program"));
    segments = autoSegments;
    drop = autoThreshold;
    Console.WriteLine($"Auto-selected {(usedAdaptive ? "adaptive" : "absolute")} strategy, threshold {drop:F4}" + (usedFallback ? " (fallback from other strategy)" : ""));
    Console.WriteLine($"(intermediate, pre-refinement kept: {TimeSpan.FromSeconds(keptSeconds):hh\\:mm\\:ss} — final validation printed after trim-promo/scene-density below)");
}
else
{
    (segments, drop) = Analyzer.FindAdaptiveThresholdForTarget(
        scores, interval, expectedMinutes * 60.0, blackIntervals: black, silenceIntervals: silence, sceneChangeTimes: sceneChanges);
    Console.WriteLine($"Settled on drop threshold {drop:F4}");
}

if (args.Contains("--dump-grid"))
{
    var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    var bridged = Analyzer.FindBlackBridgedBreaks(black, scores, baseline);
    var target = expectedMinutes * 60.0;
    for (int i = 0; i <= 200; i++)
    {
        double candidate = 0.6 * i / 200;
        var segs = Analyzer.BuildSegmentsAdaptiveFromBaseline(scores, interval, candidate, baseline);
        segs = Analyzer.ValidateBreaksAgainstBumpers(segs, black, silence);
        segs = Analyzer.RefineBoundariesWithBlackAndSilence(segs, black, silence);
        segs = Analyzer.MergeBlackBridgedBreaks(segs, bridged);
        double programTotal = segs.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
        Console.WriteLine($"{candidate:F4}\t{programTotal:F1}\t{Math.Abs(programTotal - target):F1}\t{segs.Count(s => s.IsCommercial)}");
    }
    return 0;
}

if (args.Contains("--bridge"))
{
    var minAbsentArgIndex = Array.IndexOf(args, "--min-absent");
    var minAbsentFraction = minAbsentArgIndex >= 0 ? double.Parse(args[minAbsentArgIndex + 1], CultureInfo.InvariantCulture) : 0.40;
    var maxSpanArgIndex = Array.IndexOf(args, "--max-span");
    var maxSpan = maxSpanArgIndex >= 0 ? int.Parse(args[maxSpanArgIndex + 1], CultureInfo.InvariantCulture) : 3;
    var bridgeBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    var bridged = Analyzer.FindBlackBridgedBreaks(black, scores, bridgeBaseline, minAbsentFraction: minAbsentFraction, maxSpan: maxSpan);
    Console.WriteLine($"Black-bridged candidates: {bridged.Count}");
    foreach (var b in bridged)
        Console.WriteLine($"  bridge {TimeSpan.FromSeconds(b.Start):hh\\:mm\\:ss} - {TimeSpan.FromSeconds(b.End):hh\\:mm\\:ss}");
    segments = Analyzer.MergeBlackBridgedBreaks(segments, bridged);
}

if (args.Contains("--sustained-absence"))
{
    var sustainedBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    var sustainedCutoff = sustainedBaseline.Select(b => b - drop).ToArray();
    var sustained = Analyzer.FindSustainedAbsenceBreaks(scores, sustainedCutoff, interval, black, silence);
    Console.WriteLine($"Sustained-absence candidates: {sustained.Count}");
    foreach (var b in sustained)
        Console.WriteLine($"  sustained {TimeSpan.FromSeconds(b.Start):hh\\:mm\\:ss} - {TimeSpan.FromSeconds(b.End):hh\\:mm\\:ss}");
    segments = Analyzer.MergeBlackBridgedBreaks(segments, sustained);
}

if (args.Contains("--trim-promo"))
{
    var beforeCount = segments.Count(s => s.IsCommercial);
    segments = Analyzer.TrimLeadingTrailingPromo(segments, black, silence, 90.0, duration);
    Console.WriteLine($"Trim-promo: {segments.Count(s => s.IsCommercial) - beforeCount} segment(s) added/changed");
}
if (args.Contains("--scene-density") && sceneChanges is not null)
{
    var beforeCount = segments.Count(s => s.IsCommercial);
    segments = Analyzer.RemoveHighDensityProgramSegments(segments, sceneChanges);
    Console.WriteLine($"Scene-density: {segments.Count(s => s.IsCommercial) - beforeCount} high-density segment(s) flipped to commercial");
}
segments = Analyzer.RemoveDegenerateSegments(segments);
segments = Analyzer.ExtendLastSegmentToDuration(segments, duration);

if (args.Contains("--auto-strategy"))
{
    var finalCheck = Analyzer.ValidateFinalSegments(segments, expectedMinutes * 60.0);
    Console.WriteLine(finalCheck.Passed
        ? $"Validation: PASSED (kept {TimeSpan.FromSeconds(finalCheck.KeptSeconds):hh\\:mm\\:ss}, {finalCheck.BreakCount} break(s))"
        : $"Validation: FAILED — kept {TimeSpan.FromSeconds(finalCheck.KeptSeconds):hh\\:mm\\:ss} ({finalCheck.BreakCount} break(s)); undershoots target by more than {Analyzer.DefaultMaxUnderrunFraction:P0} or exceeds the {Analyzer.DefaultMaxReasonableBreakCount}-break sanity cap");
}
Console.WriteLine();

var isCutFormat = File.ReadAllLines(tsvPath).Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"cut\s+(?:from\s+)?\S+\s+to\s+\S+", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
var groundTruth = isCutFormat
    ? Eval.InvertCutsToKeptIntervals(Eval.ParseCutIntervalsFromTxt(tsvPath, duration), duration)
    : Eval.ParseKeptIntervalsFromTsv(tsvPath);
var result = Eval.Score(segments, groundTruth, duration);
Eval.PrintReport(result, segments, groundTruth);

var dumpScoresIdx = Array.IndexOf(args, "--dump-scores");
if (dumpScoresIdx >= 0)
{
    var dsStart = double.Parse(args[dumpScoresIdx + 1], CultureInfo.InvariantCulture);
    var dsEnd = double.Parse(args[dumpScoresIdx + 2], CultureInfo.InvariantCulture);
    var dsBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    // Third arg is the adaptive dip to subtract from the local baseline (matches whatever
    // auto-strategy actually picked, so ABSENT reflects the real per-sample cutoff used in the
    // run being diagnosed); omit it to fall back to a flat 0.655 (matches an absolute-mode run).
    var dsDipIdx = dumpScoresIdx + 3;
    double? dsDip = dsDipIdx < args.Length && double.TryParse(args[dsDipIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDip) ? parsedDip : null;
    int absentCount = 0, total = 0;
    for (int i = 0; i < scores.Count; i++)
    {
        if (scores[i].TimeSeconds < dsStart || scores[i].TimeSeconds > dsEnd) continue;
        var dsCutoff = dsDip.HasValue ? dsBaseline[i] - dsDip.Value : 0.655;
        var absent = scores[i].Similarity < dsCutoff;
        if (absent) absentCount++;
        total++;
        Console.WriteLine($"{TimeSpan.FromSeconds(scores[i].TimeSeconds):hh\\:mm\\:ss}  sim={scores[i].Similarity:F3}  baseline={dsBaseline[i]:F3}  cutoff={dsCutoff:F3}  {(absent ? "ABSENT" : "")}");
    }
    Console.WriteLine($"Absence fraction: {absentCount}/{total} = {(total > 0 ? (double)absentCount / total : 0):P1}");
    return 0;
}

if (args.Contains("--absence-stats"))
{
    var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    var cutoff = baseline.Select(b => b - drop).ToArray();
    bool IsAbsent(int i) => scores[i].Similarity < cutoff[i];

    double AbsenceFraction(double start, double end)
    {
        var indices = Enumerable.Range(0, scores.Count).Where(i => scores[i].TimeSeconds >= start && scores[i].TimeSeconds < end).ToList();
        if (indices.Count == 0) return double.NaN;
        return indices.Count(IsAbsent) / (double)indices.Count;
    }

    Console.WriteLine();
    Console.WriteLine("--- Absence-fraction stats (ground-truth breaks vs. control windows mid-program) ---");
    var cutGaps = new List<(double Start, double End)>();
    for (int i = 0; i < groundTruth.Count - 1; i++)
        cutGaps.Add((groundTruth[i].End, groundTruth[i + 1].Start));

    foreach (var (s, e) in cutGaps)
    {
        var frac = AbsenceFraction(s, e);
        Console.WriteLine($"  BREAK  {TimeSpan.FromSeconds(s):hh\\:mm\\:ss}-{TimeSpan.FromSeconds(e):hh\\:mm\\:ss} ({e - s,6:F0}s)  absence={frac:P0}");
    }

    foreach (var (s, e) in groundTruth)
    {
        if (e - s < 60) continue;
        var midStart = s + (e - s) / 2 - 30;
        var frac = AbsenceFraction(midStart, midStart + 60);
        Console.WriteLine($"  CTRL   {TimeSpan.FromSeconds(midStart):hh\\:mm\\:ss}-{TimeSpan.FromSeconds(midStart + 60):hh\\:mm\\:ss} (60s, mid-program)  absence={frac:P0}");
    }
}

var inspectArgIndex = Array.IndexOf(args, "--inspect");
if (inspectArgIndex >= 0)
{
    var rangeStart = double.Parse(args[inspectArgIndex + 1], CultureInfo.InvariantCulture);
    var rangeEnd = double.Parse(args[inspectArgIndex + 2], CultureInfo.InvariantCulture);
    var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
    Console.WriteLine();
    Console.WriteLine($"--- Inspecting {rangeStart}-{rangeEnd}s ---");
    EvalTool.Inspect.DumpRange(scores, baseline, drop, rangeStart, rangeEnd);
}

return 0;

class CachedBlackSilence
{
    public double[][] Black { get; set; } = Array.Empty<double[]>();
    public double[][] Silence { get; set; } = Array.Empty<double[]>();
}
