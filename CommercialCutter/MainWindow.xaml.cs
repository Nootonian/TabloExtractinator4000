using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Line = System.Windows.Shapes.Line;
using Polyline = System.Windows.Shapes.Polyline;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace CommercialCutter;

// Distinguishes "the logo signal itself is unreliable for this recording, even after retrying
// with fresh reference frames" from ordinary failures (ffmpeg errors, bad files, cancellation) —
// batch mode uses this to offer redrawing the box only for the recordings that actually need it.
public sealed class LogoSignalUnreliableException(string message) : InvalidOperationException(message);

public partial class MainWindow : Window
{
    private string? _videoPath;
    private string? _workDir;
    private string? _configPath;
    private string? _thumbsDir;
    private string? _segmentsPath;
    private double  _durationSeconds;
    private bool    _nvencAvailable;
    private bool    _cudaDecodeAvailable;
    private CancellationTokenSource? _cts;

    public ObservableCollection<SegmentRow> Segments { get; } = new();
    public ObservableCollection<CutMapRow> CutMap { get; } = new();

    private AppSettings _settings = new();

    // Cached results of the most recent analysis, kept around so "Export Diagnostics" can dump
    // them without re-running anything — useful for comparing against manually-identified break
    // timestamps to see where the detection agrees/disagrees.
    private List<SampleScore>? _lastScores;
    private List<(double Start, double End)>? _lastBlack;
    private List<(double Start, double End)>? _lastSilence;
    private List<Segment>? _lastSegments;
    private double[]? _lastThresholdCurve;
    private double _lastInterval;

    public MainWindow()
    {
        InitializeComponent();
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        if (version is not null) Title = $"Commercial Cutter v{version.Major}.{version.Minor}.{version.Build}";
        SegmentsGrid.ItemsSource = Segments;
        CutMapGrid.ItemsSource = CutMap;

        _settings = SettingsStore.Load();
        ApplySettingsToUi(_settings);

        // Cooperative — lets an in-flight operation's own try/finally kill its ffmpeg child
        // promptly on a normal close instead of leaving it running until that child finishes on
        // its own. Not a full guarantee by itself (an abrupt crash or a Task Manager kill skips
        // straight past this), which is what JobObject.Assign in Ffmpeg.cs is really for.
        Closing += (_, _) => { SaveSettingsFromUi(); _cts?.Cancel(); };
    }

    private void ApplySettingsToUi(AppSettings s)
    {
        IntervalBox.Text          = s.IntervalSeconds.ToString(CultureInfo.InvariantCulture);
        AdUnitSecondsBox.Text     = s.AdUnitSeconds.ToString(CultureInfo.InvariantCulture);
        MinBreakSecondsBox.Text   = s.MinBreakSeconds.ToString(CultureInfo.InvariantCulture);
        if (s.ExpectedLengthMinutes is { } expectedLength) ExpectedLengthBox.Text = expectedLength.ToString(CultureInfo.InvariantCulture);
        MaxPromoSecondsBox.Text = s.MaxPromoSeconds.ToString(CultureInfo.InvariantCulture);
        FavorKeepingProgramCheckBox.IsChecked = s.FavorKeepingProgram;
    }

    private void SaveSettingsFromUi()
    {
        double.TryParse(IntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var interval);
        double.TryParse(AdUnitSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var adUnit);
        double.TryParse(MinBreakSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minBreak);

        _settings.IntervalSeconds       = interval > 0 ? interval : _settings.IntervalSeconds;
        _settings.AdUnitSeconds         = adUnit > 0 ? adUnit : _settings.AdUnitSeconds;
        _settings.MinBreakSeconds       = minBreak >= 0 ? minBreak : _settings.MinBreakSeconds;

        _settings.ExpectedLengthMinutes = double.TryParse(ExpectedLengthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedLength) ? expectedLength : null;
        if (double.TryParse(MaxPromoSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxPromo) && maxPromo > 0)
            _settings.MaxPromoSeconds = maxPromo;
        _settings.FavorKeepingProgram   = FavorKeepingProgramCheckBox.IsChecked == true;

        if (!string.IsNullOrEmpty(_videoPath))
            _settings.LastVideoFolder = Path.GetDirectoryName(_videoPath);
        if (!string.IsNullOrEmpty(BatchFolderBox.Text))
            _settings.LastBatchFolder = BatchFolderBox.Text;

        SettingsStore.Save(_settings);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        int useDarkMode = 1;
        // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE on Windows 10 20H1+/11; 19 is the pre-20H1 value.
        if (DwmSetWindowAttribute(hwnd, 20, ref useDarkMode, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref useDarkMode, sizeof(int));
    }

    private void SetProgress(double pct, string label)
    {
        FfmpegProgressBar.Value = pct;
        ProgressLabel.Text = label;
    }

    // Wraps a long-running operation: shows the abort button, drives the progress bar,
    // and resets both when the operation finishes (successfully, on error, or cancelled).
    private async Task RunWithProgressAsync(Func<IProgress<double>, CancellationToken, Task> work, string busyLabel)
    {
        _cts = new CancellationTokenSource();
        AbortButton.IsEnabled = true;
        SetProgress(0, busyLabel);
        var progress = new Progress<double>(pct => SetProgress(pct, $"{pct:F0}%"));

        try
        {
            await work(progress, _cts.Token);
        }
        finally
        {
            AbortButton.IsEnabled = false;
            _cts.Dispose();
            _cts = null;
            SetProgress(0, "Idle");
        }
    }

    private void Abort_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Log("Abort requested...");
    }

    private void Log(string message) =>
        Dispatcher.Invoke(() =>
        {
            // Only follow new lines down if the view was already at (or very near) the bottom —
            // otherwise appending during a long batch run keeps yanking the view away from
            // whatever the user scrolled up to read. Same behavior as most log viewers/terminals.
            var wasAtBottom = LogBox.VerticalOffset >= LogBox.ExtentHeight - LogBox.ViewportHeight - 2;
            LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}\n");
            if (wasAtBottom) LogBox.ScrollToEnd();
        });

    private async void BrowseVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose a recorded video file",
            Filter = "Video files|*.mp4;*.mkv;*.ts;*.mts;*.m2ts;*.avi|All files|*.*",
            InitialDirectory = _settings.LastVideoFolder ?? "",
        };
        if (dlg.ShowDialog(this) != true) return;
        await LoadVideoAsync(dlg.FileName, SampleAtBox.Text);
    }

    // Shared by BrowseVideo_Click and the post-batch "redraw the box for what failed" flow — both
    // need to point single-file mode (Step 1-2 controls) at a specific video the same way.
    private async Task LoadVideoAsync(string videoPath, string? userTypedSampleAt = null)
    {
        _videoPath = videoPath;
        VideoPathBox.Text = _videoPath;
        VideoInfoText.Text = "Probing duration...";

        _workDir      = LocalPaths.GetWorkDir(_videoPath);
        _configPath   = Path.Combine(_workDir, "config.json");
        _thumbsDir    = Path.Combine(_workDir, "thumbs");
        _segmentsPath = Path.Combine(_workDir, "segments.json");
        OutputPathBox.Text = Path.Combine(Path.GetDirectoryName(_videoPath)!,
            Path.GetFileNameWithoutExtension(_videoPath) + "_clean.mp4");

        // Duration probing is awaited below and can take a few seconds on a network drive.
        // SampleAtBox isn't otherwise gated, so without this, typing into it while still
        // probing the *new* video gets silently overwritten the instant the probe resolves and
        // populates it with the saved/default value — looking exactly like the field "doesn't
        // persist what you type" even though the persistence itself is fine.
        SampleAtBox.IsEnabled = false;
        SelectBoxButton.IsEnabled = false;
        AutoDetectBoxButton.IsEnabled = false;

        try
        {
            _durationSeconds = await Ffmpeg.GetDurationSecondsAsync(_videoPath);
            VideoInfoText.Text = $"Duration: {TimeSpan.FromSeconds(_durationSeconds):hh\\:mm\\:ss}   " +
                                 $"Working folder: {_workDir}";

            // Reopening a video that already has a saved box: show the timestamp it was drawn
            // at last time, not a fresh 25%-of-duration guess. But if the user already had
            // something typed into Sample At before browsing, that's a deliberate choice — leave
            // it alone rather than silently discarding it for a saved/default value.
            double? savedSampleAt = null;
            if (File.Exists(_configPath))
            {
                try
                {
                    var existingConfig = ConfigStore.LoadConfig(_configPath);
                    savedSampleAt = existingConfig.SampleAtSeconds;
                    var c = existingConfig.Crop;
                    BoxInfoText.Text = $"Box saved: x={c.X} y={c.Y} w={c.Width} h={c.Height}";
                }
                catch { /* ignore unreadable/older config — fall back to the default below */ }
            }
            else
            {
                BoxInfoText.Text = "";
            }
            SampleAtBox.Text = string.IsNullOrWhiteSpace(userTypedSampleAt)
                ? (savedSampleAt ?? _durationSeconds * 0.25).ToString("F0", CultureInfo.InvariantCulture)
                : userTypedSampleAt;
            SampleAtBox.IsEnabled = true;
            SelectBoxButton.IsEnabled = true;
            AutoDetectBoxButton.IsEnabled = true;
            // A box drawn in an earlier session means analysis can run immediately — no need to
            // redraw it just because the app was restarted or a different video was opened first.
            AnalyzeButton.IsEnabled = File.Exists(_configPath);
            Log($"Loaded {Path.GetFileName(_videoPath)} ({_durationSeconds:F0}s).");

            _nvencAvailable = await Ffmpeg.IsNvencAvailableAsync();
            _cudaDecodeAvailable = await Ffmpeg.IsCudaDecodeAvailableAsync();
            NvencInfoText.Text =
                (_nvencAvailable ? "GPU encode: NVENC available" : "GPU encode: NVENC not found — falling back to libx264 (slower)") +
                "   " +
                (_cudaDecodeAvailable ? "GPU decode: CUDA (offloads analysis passes off the CPU)" : "GPU decode: CUDA not found — analysis passes run in software");
        }
        catch (Exception ex)
        {
            VideoInfoText.Text = "Could not read duration.";
            Log($"ffprobe failed: {ex.Message}");
            SampleAtBox.IsEnabled = true;
        }
    }

    private async void SelectBox_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath is null || _configPath is null) return;
        if (!double.TryParse(SampleAtBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sampleAt))
        {
            Log("Enter a valid number of seconds to sample at.");
            return;
        }

        SelectBoxButton.IsEnabled = false;
        AutoDetectBoxButton.IsEnabled = false;
        try
        {
            await OpenBoxSelectDialogAsync(sampleAt, suggestedCrop: null);
        }
        finally
        {
            SelectBoxButton.IsEnabled = true;
            AutoDetectBoxButton.IsEnabled = true;
        }
    }

    private async void AutoDetectBox_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath is null || _configPath is null) return;

        SelectBoxButton.IsEnabled = false;
        AutoDetectBoxButton.IsEnabled = false;
        try
        {
            LogoDetector.Suggestion? suggestion = null;
            await RunWithProgressAsync(async (progress, ct) =>
            {
                Log("Scanning for the logo bug (bottom corners, ~30 sample frames)...");
                suggestion = await LogoDetector.AutoDetectAsync(_videoPath, _durationSeconds, progress, ct);
            }, "Auto-detecting logo bug...");

            if (suggestion is null)
            {
                Log("Auto-detect couldn't find a confident candidate — try Draw Logo Box Manually instead.");
                return;
            }

            var c = suggestion.Crop;
            Log($"Auto-detect suggests x={c.X} y={c.Y} w={c.Width} h={c.Height} at {suggestion.SampleAtSeconds:F0}s " +
                $"(confidence {suggestion.Confidence:F1} — higher is more confident; review the preview before confirming).");
            await OpenBoxSelectDialogAsync(suggestion.SampleAtSeconds, suggestion.Crop);
        }
        catch (Exception ex)
        {
            Log($"Auto-detect failed: {ex.Message}");
        }
        finally
        {
            SelectBoxButton.IsEnabled = true;
            AutoDetectBoxButton.IsEnabled = true;
        }
    }

    // Shared tail of both the manual and auto-detect box-selection flows: extract the frame,
    // show the dialog (optionally pre-seeded with a suggested rectangle), and on confirmation
    // capture the reference crop and save the config exactly the same way regardless of which
    // button started the flow.
    private async Task OpenBoxSelectDialogAsync(double sampleAt, CropRect? suggestedCrop)
    {
        try
        {
            Log($"Extracting frame at {sampleAt:F0}s...");
            var framePath = Path.Combine(_workDir!, "selectbox_frame.jpg");
            await Cataloger.ExtractSingleFrameAsync(_videoPath!, sampleAt, framePath);

            var window = new BoxSelectWindow(_videoPath!, framePath, sampleAt, _durationSeconds, suggestedCrop);
            window.Owner = this;
            var ok = window.ShowDialog();
            if (ok != true || window.Result is null)
            {
                Log("Box selection cancelled.");
                return;
            }

            // Use wherever the user actually scrubbed to inside the dialog, not the timestamp
            // the dialog merely opened with — otherwise the reference crop is captured from a
            // different frame than the one the box was drawn on, and reopening the video shows
            // the stale pre-scrub value instead of what was actually used.
            var actualSampleAt = window.SelectedSeconds;
            var crop = window.Result;
            var referencePath = Path.Combine(_workDir!, "reference_logo.jpg");
            await Cataloger.CatalogReferenceCropAsync(_videoPath!, actualSampleAt, crop, referencePath);

            var (w, h) = await Ffmpeg.GetFrameSizeAsync(_videoPath!);
            ConfigStore.SaveConfig(_configPath!, new CutterConfig(crop, referencePath, w, h, actualSampleAt));

            SampleAtBox.Text = actualSampleAt.ToString("F0", CultureInfo.InvariantCulture);
            BoxInfoText.Text = $"Box saved: x={crop.X} y={crop.Y} w={crop.Width} h={crop.Height}";
            Log("Logo box saved.");
            AnalyzeButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Log($"Box selection failed: {ex.Message}");
        }
    }

    // Plots the raw similarity-to-reference curve, the effective cutoff (constant for absolute
    // mode, a moving local-baseline-minus-drop curve for adaptive mode), and the resulting
    // segment classification, so it's visible at a glance whether the cutoff is cutting cleanly
    // through the noise or splitting a flat/ambiguous region.
    // Recomputed whenever the segment list changes or a row's "Is Commercial" box is toggled,
    // so the cut-map table always reflects what would actually happen if you hit Cut Video now.
    private void RecomputeCutMap()
    {
        CutMap.Clear();
        double outputPosition = 0;
        foreach (var row in Segments)
        {
            var seg = row.ToSegment();
            if (seg.IsCommercial)
                CutMap.Add(new CutMapRow(outputPosition, seg.StartSeconds, seg.EndSeconds));
            else
                outputPosition += seg.DurationSeconds;
        }
    }

    // Batch mode has nothing like the Step 4 cut-map grid on screen per file — it's overwritten
    // by the next file before there's a chance to look at it, and unattended runs may not be
    // watched live at all. So the splice points get logged too — but they have to be computed
    // from what RunSelectedCutModeAsync actually cut, not the pre-cut analyzed segments: Fast and
    // Hybrid mode snap each kept segment's start to the nearest keyframe (sometimes by several
    // seconds), so logging the analyzed boundaries directly produced timestamps that didn't match
    // the real output. This instead reconstructs the removed spans from the gaps between
    // consecutive *actual* kept segments, which is correct regardless of cut mode.
    // Same fix as LogCutMap, applied to the on-screen grid: called after a single-file cut
    // completes so the grid reflects what's actually in the output instead of the pre-cut
    // prediction RecomputeCutMap shows while segments are still being edited.
    private void RecomputeCutMapFromActual(List<Segment> actualKeptSegments)
    {
        CutMap.Clear();
        double outputPosition = 0;
        for (int i = 0; i < actualKeptSegments.Count; i++)
        {
            var seg = actualKeptSegments[i];
            outputPosition += seg.DurationSeconds;
            if (i + 1 >= actualKeptSegments.Count) continue;
            var next = actualKeptSegments[i + 1];
            if (next.StartSeconds > seg.EndSeconds)
                CutMap.Add(new CutMapRow(outputPosition, seg.EndSeconds, next.StartSeconds));
        }
    }

    private void LogCutMap(string relativePath, List<Segment> actualKeptSegments)
    {
        foreach (var line in BuildCutMapLines(actualKeptSegments))
            Log($"{relativePath}: {line}");
    }

    // Shared by LogCutMap and the batch-mode sidecar file below — same wording either way, since
    // the log line is exactly what someone would want to find again later.
    private static List<string> BuildCutMapLines(List<Segment> actualKeptSegments)
    {
        var lines = new List<string>();
        double outputPosition = 0;
        for (int i = 0; i < actualKeptSegments.Count; i++)
        {
            var seg = actualKeptSegments[i];
            outputPosition += seg.DurationSeconds;

            if (i + 1 >= actualKeptSegments.Count) continue;
            var next = actualKeptSegments[i + 1];
            var removedStart = seg.EndSeconds;
            var removedEnd = next.StartSeconds;
            if (removedEnd <= removedStart) continue;

            lines.Add($"cut at output {TimeSpan.FromSeconds(outputPosition):hh\\:mm\\:ss} " +
                $"(removed source {TimeSpan.FromSeconds(removedStart):hh\\:mm\\:ss}-{TimeSpan.FromSeconds(removedEnd):hh\\:mm\\:ss}, " +
                $"{TimeSpan.FromSeconds(removedEnd - removedStart):hh\\:mm\\:ss}).");
        }
        return lines;
    }

    // Batch mode runs through a whole folder unattended and the on-screen log box only holds so
    // much — by the time you notice a recording looks off, the cut points that produced it have
    // often already scrolled out of view. Dropping one plain-text file per output, right next to
    // it, means the record survives regardless of how long the log box has gotten or whether the
    // app's even still open.
    private static void WriteCutMapFile(string outputVideoPath, List<Segment> actualKeptSegments)
    {
        var lines = BuildCutMapLines(actualKeptSegments);
        var sidecarPath = Path.Combine(
            Path.GetDirectoryName(outputVideoPath)!,
            Path.GetFileNameWithoutExtension(outputVideoPath) + ".cuts.txt");
        var header = lines.Count == 0
            ? "No cuts made — the whole recording was kept as one piece."
            : $"{lines.Count} cut(s) made in {Path.GetFileName(outputVideoPath)}:";
        File.WriteAllLines(sidecarPath, new[] { header, "" }.Concat(lines));
    }

    private void DrawSimilarityChart(List<SampleScore> scores, double[] thresholdCurve, List<Segment> segments)
    {
        SimilarityChart.Children.Clear();
        if (scores.Count == 0) return;

        var width  = SimilarityChart.ActualWidth  > 0 ? SimilarityChart.ActualWidth  : 840;
        var height = SimilarityChart.ActualHeight > 0 ? SimilarityChart.ActualHeight : 120;
        var interval = scores.Count > 1 ? scores[1].TimeSeconds - scores[0].TimeSeconds : 1.0;
        var totalTime = scores[^1].TimeSeconds + interval;

        double XForTime(double t) => t / totalTime * width;
        double YForSimilarity(double s) => height - Math.Clamp(s, 0, 1) * height;

        foreach (var seg in segments)
        {
            var rect = new Rectangle
            {
                Width  = Math.Max(0, XForTime(seg.EndSeconds) - XForTime(seg.StartSeconds)),
                Height = height,
                Fill   = new SolidColorBrush(seg.IsCommercial
                    ? Color.FromArgb(60, 217, 60, 60)
                    : Color.FromArgb(40, 76, 175, 80)),
            };
            Canvas.SetLeft(rect, XForTime(seg.StartSeconds));
            Canvas.SetTop(rect, 0);
            SimilarityChart.Children.Add(rect);
        }

        var thresholdLine = new Polyline
        {
            Stroke = Brushes.White,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Opacity = 0.6,
        };
        var thresholdPoints = new PointCollection();
        for (int i = 0; i < scores.Count; i++)
            thresholdPoints.Add(new Point(XForTime(scores[i].TimeSeconds), YForSimilarity(thresholdCurve[i])));
        thresholdLine.Points = thresholdPoints;
        SimilarityChart.Children.Add(thresholdLine);

        var curve = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)),
            StrokeThickness = 1.5,
        };
        var points = new PointCollection();
        foreach (var s in scores)
            points.Add(new Point(XForTime(s.TimeSeconds), YForSimilarity(s.Similarity)));
        curve.Points = points;
        SimilarityChart.Children.Add(curve);
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath is null || _configPath is null || _thumbsDir is null || _segmentsPath is null) return;
        if (!double.TryParse(IntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var interval) || interval <= 0)
        {
            Log("Enter a valid sample interval.");
            return;
        }

        // Black/silence refinement is always on (nudges each cut onto the nearest black/silent
        // dip so the fade-to-black bumper stays with the program, not the ad) — this is what the
        // safe default dip below relies on, and it's been the recommended setting for every
        // episode tested, so there's no real reason to ever turn it off.
        const bool refineTransitions = true;
        const double maxNudgeSeconds = 6.0;

        var hasExpectedLength = double.TryParse(ExpectedLengthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedMinutes);
        // With corroboration (the bumper-evidence checks, not the raw threshold) always on, a
        // small fixed dip already gets excellent results regardless of the specific recording —
        // see Analyzer.SafeDefaultDip. Only used when there's no expected length to auto-tune against.
        var manualDip = Analyzer.SafeDefaultDip;
        if (!hasExpectedLength)
            Log($"No expected length given — using the safe default dip ({Analyzer.SafeDefaultDip:F2}) with black/silence refinement.");

        if (!double.TryParse(AdUnitSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var adUnitSeconds) || adUnitSeconds <= 0)
        {
            Log("Enter a valid ad unit length.");
            return;
        }
        if (!double.TryParse(MinBreakSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minBreakSeconds) || minBreakSeconds < 0)
        {
            Log("Enter a valid minimum break length.");
            return;
        }
        var favorKeepingProgram = FavorKeepingProgramCheckBox.IsChecked == true;
        const bool trimEdgePromos = true; // always-on: a no-op when it can't find evidence, so there's nothing for a user toggle to usefully turn off
        var maxPromoSeconds = 90.0;
        if (trimEdgePromos &&
            (!double.TryParse(MaxPromoSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out maxPromoSeconds) || maxPromoSeconds <= 0))
        {
            Log("Enter a valid max promo length (seconds).");
            return;
        }

        AnalyzeButton.IsEnabled = false;
        try
        {
            await RunWithProgressAsync(async (progress, ct) =>
            {
                var config = ConfigStore.LoadConfig(_configPath);

                AnalyzeInfoText.Text = "Cataloging thumbnails... this can take a while for long recordings.";
                Log("Extracting logo-region thumbnails...");
                await Cataloger.CatalogAsync(_videoPath, config.Crop, _thumbsDir, interval, _durationSeconds, progress, ct, _cudaDecodeAvailable);

                Log("Scoring thumbnails against reference...");
                var scores = await Task.Run(() => Analyzer.ScoreThumbnails(_thumbsDir, config.ReferenceImagePath, interval), ct);

                List<(double Start, double End)>? black = null, silence = null;
                List<double>? sceneChanges = null;
                if (refineTransitions || trimEdgePromos)
                {
                    Log("Scanning for black/silent transitions (full decode pass)...");
                    (black, silence) = await Ffmpeg.DetectBlackAndSilenceAsync(_videoPath, _durationSeconds, progress, ct, _cudaDecodeAvailable);
                    Log($"Found {black.Count} black dip(s), {silence.Count} silent dip(s).");
                }
                if (refineTransitions)
                {
                    Log("Scanning for scene cuts (second full decode pass)...");
                    sceneChanges = await Ffmpeg.DetectSceneChangesAsync(_videoPath, _durationSeconds, progress: progress, ct: ct, useHardwareDecode: _cudaDecodeAvailable);
                    Log($"Found {sceneChanges.Count} scene cut(s).");
                }

                List<Segment> segments;
                string usedThresholdLabel;
                double[] thresholdCurve;
                if (hasExpectedLength)
                {
                    Log($"Trying both local-adaptive and absolute-threshold strategies for ~{expectedMinutes:F0} min of program, will keep whichever fits this recording better...");
                    var (found, threshold, isAdaptiveResult, _, keptSeconds, usedFallback) = Analyzer.SelectBestThresholdStrategyValidated(
                        scores, interval, expectedMinutes * 60.0, Analyzer.LocalWindowSeconds, adUnitSeconds, minBreakSeconds, black, silence, maxNudgeSeconds,
                        favorKeepingProgram: favorKeepingProgram, sceneChangeTimes: sceneChanges);
                    segments = found;
                    var lengthDeltaFraction = (keptSeconds - expectedMinutes * 60.0) / (expectedMinutes * 60.0);
                    Log($"Kept {TimeSpan.FromSeconds(keptSeconds):hh\\:mm\\:ss} of a {expectedMinutes:F0}-minute target " +
                        $"({(lengthDeltaFraction >= 0 ? "+" : "")}{lengthDeltaFraction:P1}).");
                    // Not a hard warning here — this measurement is still before trim-promo and
                    // scene-density, both of which can only shrink the break count further. The
                    // real check runs once the segments are truly final, below.
                    if (usedFallback)
                        Log($"Primary strategy failed length/fragmentation validation — fell back to the other strategy, which kept {TimeSpan.FromSeconds(keptSeconds):hh\\:mm\\:ss}.");
                    if (isAdaptiveResult)
                    {
                        usedThresholdLabel = $"local baseline − {threshold:F3}";
                        var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
                        thresholdCurve = baseline.Select(b => b - threshold).ToArray();
                        Log($"Settled on local-adaptive mode, max dip {threshold:F3} from local baseline — separated real breaks from program more cleanly than a flat threshold did for this recording.");
                    }
                    else
                    {
                        usedThresholdLabel = threshold.ToString("F3", CultureInfo.InvariantCulture);
                        thresholdCurve = Enumerable.Repeat(threshold, scores.Count).ToArray();
                        Log($"Settled on absolute-threshold mode, similarity cutoff {threshold:F3} — separated real breaks from program more cleanly than local-adaptive did for this recording.");
                    }
                }
                else
                {
                    segments = Analyzer.BuildSegmentsAdaptive(scores, interval, manualDip, Analyzer.LocalWindowSeconds, adUnitSeconds, minBreakSeconds);
                    usedThresholdLabel = $"local baseline − {manualDip:F3}";
                    var baseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
                    thresholdCurve = baseline.Select(b => b - manualDip).ToArray();

                    if (refineTransitions && black is not null && silence is not null)
                    {
                        var beforeCount = segments.Count(s => s.IsCommercial);
                        segments = Analyzer.ValidateBreaksAgainstBumpers(segments, black, silence);
                        var droppedCount = beforeCount - segments.Count(s => s.IsCommercial);
                        segments = Analyzer.RefineBoundariesWithBlackAndSilence(segments, black, silence, maxNudgeSeconds);
                        Log($"{droppedCount} uncorroborated break(s) dropped; remaining cuts nudged within {maxNudgeSeconds:F1}s.");
                    }
                }

                // The hasExpectedLength path above already did its own bridging and
                // sustained-absence merge internally, using a fraction it measured directly
                // against this recording's own signal — redoing it here with a flat default could
                // only ever loosen that (merging is additive, never subtractive), silently
                // undoing the caution it just calculated.
                if (refineTransitions && black is not null && !hasExpectedLength)
                {
                    // Some networks keep their bug visible through most of a commercial pod —
                    // logo-absence can't see that no matter the threshold, but the pod is still
                    // bracketed by cut-to-black bumpers. This catches those independently and
                    // folds them in wherever the logo path called it program. The similarity
                    // scores/baseline guard against trusting black timing alone — see
                    // FindBlackBridgedBreaks for why that matters.
                    var bridgeBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
                    var bridged = favorKeepingProgram
                        ? Analyzer.FindBlackBridgedBreaks(black, scores, bridgeBaseline, minAbsentFraction: Analyzer.FavorProgramAbsentFraction)
                        : Analyzer.FindBlackBridgedBreaks(black, scores, bridgeBaseline);
                    var beforeBridgeCount = segments.Count(s => s.IsCommercial);
                    segments = Analyzer.MergeBlackBridgedBreaks(segments, bridged);
                    var addedCount = segments.Count(s => s.IsCommercial) - beforeBridgeCount;
                    if (addedCount > 0)
                        Log($"Found {addedCount} additional break(s) via black-bridge detection (bug stayed visible through them).");

                    // A break missing a bracket on one side entirely (not just one the bug
                    // obscures) has nothing for FindBlackBridgedBreaks to pair — this bridges the
                    // remaining lone dip to the nearest strong scene cut instead, still validated
                    // by the same absence-fraction check. See FindSceneChangeBridgedBreaks.
                    if (sceneChanges is not null)
                    {
                        var sceneBridged = favorKeepingProgram
                            ? Analyzer.FindSceneChangeBridgedBreaks(black, sceneChanges, scores, bridgeBaseline, minAbsentFraction: Analyzer.FavorProgramAbsentFraction)
                            : Analyzer.FindSceneChangeBridgedBreaks(black, sceneChanges, scores, bridgeBaseline);
                        var beforeSceneBridgeCount = segments.Count(s => s.IsCommercial);
                        segments = Analyzer.MergeBlackBridgedBreaks(segments, sceneBridged);
                        var addedSceneCount = segments.Count(s => s.IsCommercial) - beforeSceneBridgeCount;
                        if (addedSceneCount > 0)
                            Log($"Found {addedSceneCount} additional break(s) via scene-cut bridging (no black bracket on one side).");
                    }

                    // A real break missing a black/silence bracket on either side gets no benefit
                    // from black-bridging at all — this catches those independently, from sustained
                    // logo-absence alone. See FindSustainedAbsenceBreaks for why this only helps on
                    // recordings where the logo signal is clean enough for absence to mean something.
                    var sustainedAbsence = favorKeepingProgram
                        ? Analyzer.FindSustainedAbsenceBreaks(scores, thresholdCurve, interval, black, silence, minAbsentFraction: Analyzer.FavorProgramSustainedAbsenceFraction)
                        : Analyzer.FindSustainedAbsenceBreaks(scores, thresholdCurve, interval, black, silence);
                    var beforeSustainedCount = segments.Count(s => s.IsCommercial);
                    segments = Analyzer.MergeBlackBridgedBreaks(segments, sustainedAbsence);
                    var addedSustainedCount = segments.Count(s => s.IsCommercial) - beforeSustainedCount;
                    if (addedSustainedCount > 0)
                        Log($"Found {addedSustainedCount} additional break(s) via sustained logo-absence (no black bracket needed).");
                }

                if (trimEdgePromos && black is not null && silence is not null)
                {
                    var beforeCommercialCount = segments.Count(s => s.IsCommercial);
                    segments = Analyzer.TrimLeadingTrailingPromo(segments, black, silence, maxPromoSeconds, _durationSeconds);
                    if (segments.Count(s => s.IsCommercial) > beforeCommercialCount)
                        Log("Trimmed a leading/trailing network promo using black/silence dips.");
                }

                if (sceneChanges is not null)
                {
                    var beforeCommercialSec = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds);
                    segments = Analyzer.RemoveHighDensityProgramSegments(segments, sceneChanges);
                    var gained = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds) - beforeCommercialSec;
                    if (gained > 0.5)
                        Log($"Scene-density check reclassified {gained:F0}s of high-density program as commercial (rapid-cut promos with bug up).");
                }

                segments = Analyzer.RemoveDegenerateSegments(segments);
                segments = Analyzer.ExtendLastSegmentToDuration(segments, _durationSeconds);
                ConfigStore.SaveSegments(_segmentsPath, segments);

                // The real check — against the truly final segment list, not the intermediate
                // count strategy selection saw before trim-promo/scene-density had their say.
                if (hasExpectedLength)
                {
                    var finalCheck = Analyzer.ValidateFinalSegments(segments, expectedMinutes * 60.0);
                    if (!finalCheck.Passed)
                        Log($"WARNING: kept program ({TimeSpan.FromSeconds(finalCheck.KeptSeconds):hh\\:mm\\:ss}) is more than {Analyzer.DefaultMaxUnderrunFraction:P0} short of the " +
                            $"{expectedMinutes:F0}-minute target, or too fragmented ({finalCheck.BreakCount} breaks vs. a {Analyzer.DefaultMaxReasonableBreakCount}-break sanity cap) " +
                            "— this recording's logo signal may not be reliable. Review the segments below closely before cutting.");
                }

                Segments.Clear();
                foreach (var s in segments)
                {
                    var row = new SegmentRow(s);
                    row.PropertyChanged += (_, _) => RecomputeCutMap();
                    Segments.Add(row);
                }
                RecomputeCutMap();

                var commercialTotal = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds);
                var programTotal    = segments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
                AnalyzeInfoText.Text = $"{segments.Count} segments — program {TimeSpan.FromSeconds(programTotal):hh\\:mm\\:ss}, " +
                                       $"commercial {TimeSpan.FromSeconds(commercialTotal):hh\\:mm\\:ss}";
                ThresholdInfoText.Text = $"Cutoff used: {usedThresholdLabel} " +
                                          "(curve below — green = above cutoff/program, red = below/commercial)";
                DrawSimilarityChart(scores, thresholdCurve, segments);
                Log("Analysis complete. Review the segment list below, then cut.");
                CutButton.IsEnabled = true;

                _lastScores = scores;
                _lastBlack = black;
                _lastSilence = silence;
                _lastSegments = segments;
                _lastThresholdCurve = thresholdCurve;
                _lastInterval = interval;
                ExportDiagnosticsButton.IsEnabled = true;
                SaveSettingsFromUi();
            }, "Cataloging...");
        }
        catch (OperationCanceledException)
        {
            AnalyzeInfoText.Text = "Analysis aborted.";
            Log("Analysis aborted.");
        }
        catch (Exception ex)
        {
            AnalyzeInfoText.Text = "Analysis failed.";
            Log($"Analysis failed: {ex.Message}");
        }
        finally
        {
            AnalyzeButton.IsEnabled = true;
        }
    }

    // Dumps the raw per-sample similarity scores, detected black/silent intervals, and final
    // segments to a CSV. Useful for sanity-checking the detection: open it next to a list of
    // break timestamps you identified by eye and see where the numbers agree or disagree.
    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_lastScores is null || _lastSegments is null)
        {
            Log("Run analysis first.");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save diagnostics as",
            Filter = "CSV file|*.csv",
            FileName = "diagnostics.csv",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            using var w = new StreamWriter(dlg.FileName, append: false);
            w.WriteLine("Type,StartSeconds,EndSeconds,Value");

            foreach (var s in _lastScores)
                w.WriteLine($"Sample,{s.TimeSeconds.ToString(CultureInfo.InvariantCulture)},,{s.Similarity.ToString(CultureInfo.InvariantCulture)}");

            if (_lastThresholdCurve is not null)
                for (int i = 0; i < _lastScores.Count && i < _lastThresholdCurve.Length; i++)
                    w.WriteLine($"Cutoff,{_lastScores[i].TimeSeconds.ToString(CultureInfo.InvariantCulture)},,{_lastThresholdCurve[i].ToString(CultureInfo.InvariantCulture)}");

            if (_lastBlack is not null)
                foreach (var b in _lastBlack)
                    w.WriteLine($"Black,{b.Start.ToString(CultureInfo.InvariantCulture)},{b.End.ToString(CultureInfo.InvariantCulture)},");

            if (_lastSilence is not null)
                foreach (var s in _lastSilence)
                    w.WriteLine($"Silence,{s.Start.ToString(CultureInfo.InvariantCulture)},{s.End.ToString(CultureInfo.InvariantCulture)},");

            foreach (var seg in _lastSegments)
                w.WriteLine($"Segment,{seg.StartSeconds.ToString(CultureInfo.InvariantCulture)},{seg.EndSeconds.ToString(CultureInfo.InvariantCulture)},{seg.IsCommercial}");

            Log($"Diagnostics saved to {dlg.FileName}");
        }
        catch (Exception ex)
        {
            Log($"Diagnostics export failed: {ex.Message}");
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Title = "Save cleaned video as", Filter = "MP4 video|*.mp4" };
        if (!string.IsNullOrEmpty(OutputPathBox.Text)) dlg.FileName = OutputPathBox.Text;
        if (dlg.ShowDialog(this) == true) OutputPathBox.Text = dlg.FileName;
    }

    private async void Cut_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath is null) return;
        var outputPath = OutputPathBox.Text;
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Log("Choose an output file path first.");
            return;
        }

        CutButton.IsEnabled = false;
        try
        {
            await RunWithProgressAsync(async (progress, ct) =>
            {
                var segments = Segments.Select(r => r.ToSegment()).ToList();
                var actualKeptSegments = await RunSelectedCutModeAsync(_videoPath, segments, outputPath, progress, ct);
                RecomputeCutMapFromActual(actualKeptSegments);
            }, "Cutting...");

            Log($"Done. Saved to {outputPath}");
            Log($"Full ffmpeg log: {outputPath}.ffmpeg.log");
            MessageBox.Show(this, $"Saved: {outputPath}", "Commercial Cutter", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            Log("Cut aborted.");
        }
        catch (Exception ex)
        {
            Log($"Cut failed: {ex.Message}");
        }
        finally
        {
            CutButton.IsEnabled = true;
        }
    }

    // Shared by the single-file Cut button and the batch pipeline so they can't drift out of
    // sync. Exact mode only — always re-encodes to land precisely on the analyzed boundary.
    // Returns the kept-segment boundaries actually used to produce the output (identical to the
    // input in Exact mode, but kept as a return value for parity with what the cut-map logging
    // needs).
    private async Task<List<Segment>> RunSelectedCutModeAsync(
        string videoPath, List<Segment> segments, string outputPath,
        IProgress<double>? progress, CancellationToken ct)
    {
        Log($"Cutting — re-encoding with {(_nvencAvailable ? "NVENC" : "libx264")}, this can take a while...");
        return await Cutter.CutAsync(videoPath, segments, outputPath, _nvencAvailable, progress, ct);
    }

    private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".ts", ".mts", ".m2ts", ".avi" };

    public ObservableCollection<BatchFileRow> BatchFiles { get; } = new();

    private void BrowseBatchFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose a folder of recordings to process",
            InitialDirectory = _settings.LastBatchFolder ?? "",
        };
        if (dlg.ShowDialog(this) != true) return;

        BatchFolderBox.Text = dlg.FolderName;
        BatchFiles.Clear();
        BatchGrid.ItemsSource = BatchFiles;

        var files = Directory.EnumerateFiles(dlg.FolderName, "*.*", SearchOption.AllDirectories)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var f in files)
            BatchFiles.Add(new BatchFileRow(f, Path.GetRelativePath(dlg.FolderName, f)));

        BatchInfoText.Text = $"{BatchFiles.Count} video file(s) found.";
        StartBatchButton.IsEnabled = BatchFiles.Count > 0 && _configPath is not null;
        CheckCompatibilityButton.IsEnabled = BatchFiles.Count > 0 && _configPath is not null;
    }

    // Quick per-file screen so a folder that mixes recordings from different shows/channels
    // doesn't have to be sorted by hand first. Checks resolution against the config (a fast,
    // deterministic mismatch) and, if that passes, samples a handful of frames spread across the
    // middle of the recording and compares them to the reference logo crop — cheap compared to
    // the full catalog+analyze+cut pipeline, since it's a few single-frame extracts instead of a
    // full decode pass. Anything that doesn't look like a match gets unticked, not removed, so
    // it's easy to double check or re-include by hand.
    // The DataGridCheckBoxColumn's actual checkbox glyph is a small target inside the cell;
    // this lets a click anywhere in the cell toggle it, same as clicking a label next to a
    // normal checkbox would.
    private void BatchIncludeCell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is BatchFileRow row)
            row.Included = !row.Included;
        e.Handled = true;
    }

    private async void CheckCompatibility_Click(object sender, RoutedEventArgs e)
    {
        if (_configPath is null || !File.Exists(_configPath))
        {
            Log("Mark the logo box (step 2) on a sample episode before checking compatibility.");
            return;
        }
        var config = ConfigStore.LoadConfig(_configPath);
        // Both tuned against real tracked episodes, not guessed: a translucent/low-contrast bug
        // (the "Story Television" family) never exceeds ~0.85 similarity even at its single best
        // frame across a whole episode, and only hits that peak in a small fraction of frames —
        // 8 sparse samples had under even odds of catching it at all (confirmed: a known-good,
        // already-validated episode's 8-sample max came back 0.79, well under the old 0.85 floor,
        // purely from which 8 instants got picked). 40 samples plus a 0.65 floor passes every
        // tracked episode with real margin (worst case 0.819 against the floor) while a genuinely
        // wrong crop position — no logo there at all — has no equivalent floor to compare against
        // yet, so this is a starting point, not a fully closed-loop validated bound either way.
        const int sampleCount = 40;
        const double matchThreshold = 0.65;

        CheckCompatibilityButton.IsEnabled = false;
        StartBatchButton.IsEnabled = false;
        try
        {
            await RunWithProgressAsync(async (progress, ct) =>
            {
                int i = 0;
                foreach (var row in BatchFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    if (!row.Included)
                    {
                        row.Status = "Skipped (unticked)";
                        continue;
                    }
                    BatchInfoText.Text = $"Checking compatibility {i} of {BatchFiles.Count}: {row.RelativePath}";
                    row.Status = "Checking";

                    try
                    {
                        var (width, height) = await Ffmpeg.GetFrameSizeAsync(row.FullPath, ct);
                        if (width != config.FrameWidth || height != config.FrameHeight)
                        {
                            row.Included = false;
                            row.Status = $"Skipped: resolution {width}x{height} ≠ {config.FrameWidth}x{config.FrameHeight}";
                            continue;
                        }

                        var duration = await Ffmpeg.GetDurationSecondsAsync(row.FullPath, ct);
                        var sampleDir = Path.Combine(LocalPaths.GetWorkDir(row.FullPath), "compat_samples");
                        Directory.CreateDirectory(sampleDir);
                        foreach (var f in Directory.GetFiles(sampleDir, "*.jpg")) File.Delete(f);

                        var samplePaths = new List<string>();
                        for (int s = 0; s < sampleCount; s++)
                        {
                            // Middle 80% of the recording, avoiding intro/outro junk at either edge.
                            var t = duration * (0.1 + 0.8 * s / (sampleCount - 1));
                            var outPath = Path.Combine(sampleDir, $"sample_{s}.jpg");
                            await Cataloger.CatalogReferenceCropAsync(row.FullPath, t, config.Crop, outPath, ct);
                            samplePaths.Add(outPath);
                        }

                        var maxSimilarity = await Task.Run(
                            () => Analyzer.EstimateMaxLogoSimilarity(config.ReferenceImagePath, samplePaths), ct);

                        if (maxSimilarity < matchThreshold)
                        {
                            row.Included = false;
                            row.Status = $"Skipped: logo not found (best match {maxSimilarity:F2})";
                        }
                        else
                        {
                            row.Status = $"OK (best match {maxSimilarity:F2})";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        row.Status = "Aborted";
                        throw;
                    }
                    catch (Exception ex)
                    {
                        row.Included = false;
                        row.Status = $"Skipped: {ex.Message}";
                    }
                }
            }, "Checking batch compatibility...");
        }
        catch (OperationCanceledException)
        {
            Log("Compatibility check aborted.");
        }
        finally
        {
            var skipped = BatchFiles.Count(r => !r.Included);
            BatchInfoText.Text = $"Compatibility check complete — {BatchFiles.Count - skipped} ready, {skipped} flagged.";
            CheckCompatibilityButton.IsEnabled = true;
            StartBatchButton.IsEnabled = BatchFiles.Count > 0 && _configPath is not null;
        }
    }

    private async void StartBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_configPath is null || !File.Exists(_configPath))
        {
            Log("Mark the logo box (step 2) on a sample episode before running a batch.");
            return;
        }
        if (!double.TryParse(IntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var interval) || interval <= 0)
        {
            Log("Enter a valid sample interval (step 3).");
            return;
        }

        const bool refineTransitions = true;
        const double maxNudgeSeconds = 6.0;

        var hasExpectedLength = double.TryParse(ExpectedLengthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedMinutes);
        var manualDip = Analyzer.SafeDefaultDip;
        if (!hasExpectedLength)
            Log($"No expected length given — using the safe default dip ({Analyzer.SafeDefaultDip:F2}). " +
                "Without an expected length, batch skips the auto-strategy selection and per-recording signal-quality tuning entirely — " +
                "results will likely be far more conservative (more ads left in) than with one set. Set Expected program length (step 3) for accurate results.");

        if (!double.TryParse(AdUnitSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var adUnitSeconds) || adUnitSeconds <= 0)
        {
            Log("Enter a valid ad unit length (step 3).");
            return;
        }
        if (!double.TryParse(MinBreakSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minBreakSeconds) || minBreakSeconds < 0)
        {
            Log("Enter a valid minimum break length (step 3).");
            return;
        }
        var favorKeepingProgram = FavorKeepingProgramCheckBox.IsChecked == true;
        const bool trimEdgePromos = true; // always-on: a no-op when it can't find evidence, so there's nothing for a user toggle to usefully turn off
        var maxPromoSeconds = 90.0;
        if (trimEdgePromos &&
            (!double.TryParse(MaxPromoSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out maxPromoSeconds) || maxPromoSeconds <= 0))
        {
            Log("Enter a valid max promo length (seconds).");
            return;
        }

        StartBatchButton.IsEnabled = false;
        var config = ConfigStore.LoadConfig(_configPath);
        int done = 0, failed = 0;
        var needsRepick = new List<BatchFileRow>();

        try
        {
            await RunWithProgressAsync(async (progress, ct) =>
            {
                foreach (var row in BatchFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!row.Included)
                    {
                        row.Status = "Skipped (unticked)";
                        continue;
                    }
                    BatchInfoText.Text = $"Processing {done + failed + 1} of {BatchFiles.Count}: {row.RelativePath}";

                    try
                    {
                        row.Status = "Cataloging";
                        var duration = await Ffmpeg.GetDurationSecondsAsync(row.FullPath, ct);
                        var workDir   = LocalPaths.GetWorkDir(row.FullPath);
                        var thumbsDir = Path.Combine(workDir, "thumbs");
                        await Cataloger.CatalogAsync(row.FullPath, config.Crop, thumbsDir, interval, duration, progress, ct, _cudaDecodeAvailable);

                        List<(double Start, double End)>? black = null, silence = null;
                        List<double>? sceneChanges = null;
                        if (refineTransitions || trimEdgePromos)
                        {
                            row.Status = "Scanning transitions";
                            (black, silence) = await Ffmpeg.DetectBlackAndSilenceAsync(row.FullPath, duration, progress, ct, _cudaDecodeAvailable);
                        }
                        if (refineTransitions)
                        {
                            row.Status = "Scanning scene cuts";
                            sceneChanges = await Ffmpeg.DetectSceneChangesAsync(row.FullPath, duration, progress: progress, ct: ct, useHardwareDecode: _cudaDecodeAvailable);
                        }

                        row.Status = "Analyzing";

                        // The crop *position* is trusted as-is (confirmed once on a representative
                        // episode and reused across the whole folder — stable within a show/
                        // channel), but the reference *frame* — what the logo looks like when
                        // present — doesn't always generalize from the episode it was drawn on to
                        // every other episode in the batch. When the shared reference produces a
                        // result that fails final validation, that's retried against reference
                        // frames picked fresh from this recording's own footage (cheap: only the
                        // reference crop + rescoring changes, not the catalog/black/silence/scene
                        // scans) before giving up — see LogoDetector.PickReferenceFrameCandidatesAsync.
                        async Task<(bool Passed, List<Segment> Segments, double[] BatchCutoff, string StrategyLabel,
                            (bool Passed, double KeptSeconds, int BreakCount)? FinalCheck, List<SampleScore> Scores)> TryAnalyzeAsync(string referenceImagePath, string attemptLabel)
                        {
                            var scores = await Task.Run(() => Analyzer.ScoreThumbnails(thumbsDir, referenceImagePath, interval), ct);
                            List<Segment> segments;
                            double[] batchCutoff;
                            string strategyLabel;
                            var batchBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
                            if (hasExpectedLength)
                            {
                                var (found, threshold, isAdaptiveResult, _, keptSeconds, usedFallback) = Analyzer.SelectBestThresholdStrategyValidated(
                                    scores, interval, expectedMinutes * 60.0, Analyzer.LocalWindowSeconds, adUnitSeconds, minBreakSeconds, black, silence, maxNudgeSeconds,
                                    favorKeepingProgram: favorKeepingProgram, sceneChangeTimes: sceneChanges);
                                var lengthDeltaFraction = (keptSeconds - expectedMinutes * 60.0) / (expectedMinutes * 60.0);
                                Log($"{row.RelativePath}: [{attemptLabel}] kept {TimeSpan.FromSeconds(keptSeconds):hh\\:mm\\:ss} of a {expectedMinutes:F0}-minute target " +
                                    $"({(lengthDeltaFraction >= 0 ? "+" : "")}{lengthDeltaFraction:P1}).");
                                // Not a hard gate here — this measurement is still before trim-promo and
                                // scene-density, both of which can only shrink the break count further.
                                // The real pass/fail check runs once the segments are truly final, below.
                                if (usedFallback)
                                    Log($"{row.RelativePath}: primary strategy failed length/fragmentation validation — fell back to the other strategy.");
                                segments = found;
                                batchCutoff = isAdaptiveResult
                                    ? batchBaseline.Select(b => b - threshold).ToArray()
                                    : Enumerable.Repeat(threshold, scores.Count).ToArray();
                                strategyLabel = isAdaptiveResult ? $"adaptive (dip {threshold:F3})" : $"absolute (cutoff {threshold:F3})";
                            }
                            else
                            {
                                segments = Analyzer.BuildSegmentsAdaptive(scores, interval, manualDip, Analyzer.LocalWindowSeconds, adUnitSeconds, minBreakSeconds);
                                batchCutoff = batchBaseline.Select(b => b - manualDip).ToArray();
                                strategyLabel = $"manual dip {manualDip:F3} (no expected length set — skipped auto-strategy and signal-quality tuning)";
                            }

                            if (refineTransitions && black is not null && silence is not null && !hasExpectedLength)
                            {
                                segments = Analyzer.ValidateBreaksAgainstBumpers(segments, black, silence);
                                segments = Analyzer.RefineBoundariesWithBlackAndSilence(segments, black, silence, maxNudgeSeconds);
                            }

                            // The hasExpectedLength path above already did its own bridging and
                            // sustained-absence merge internally, using a fraction it measured
                            // directly against this recording's own signal — redoing it here with a
                            // flat default could only ever loosen that (merging is additive, never
                            // subtractive), silently undoing the caution it just calculated.
                            if (refineTransitions && black is not null && !hasExpectedLength)
                            {
                                var bridgeBaseline = Analyzer.ComputeLocalBaseline(scores, interval, Analyzer.LocalWindowSeconds);
                                var bridged = favorKeepingProgram
                            ? Analyzer.FindBlackBridgedBreaks(black, scores, bridgeBaseline, minAbsentFraction: Analyzer.FavorProgramAbsentFraction)
                            : Analyzer.FindBlackBridgedBreaks(black, scores, bridgeBaseline);
                                segments = Analyzer.MergeBlackBridgedBreaks(segments, bridged);

                                if (sceneChanges is not null)
                                {
                                    var sceneBridged = favorKeepingProgram
                                        ? Analyzer.FindSceneChangeBridgedBreaks(black, sceneChanges, scores, bridgeBaseline, minAbsentFraction: Analyzer.FavorProgramAbsentFraction)
                                        : Analyzer.FindSceneChangeBridgedBreaks(black, sceneChanges, scores, bridgeBaseline);
                                    segments = Analyzer.MergeBlackBridgedBreaks(segments, sceneBridged);
                                }

                                var sustainedAbsence = favorKeepingProgram
                                    ? Analyzer.FindSustainedAbsenceBreaks(scores, batchCutoff, interval, black, silence, minAbsentFraction: Analyzer.FavorProgramSustainedAbsenceFraction)
                                    : Analyzer.FindSustainedAbsenceBreaks(scores, batchCutoff, interval, black, silence);
                                segments = Analyzer.MergeBlackBridgedBreaks(segments, sustainedAbsence);
                            }

                            if (trimEdgePromos && black is not null && silence is not null)
                                segments = Analyzer.TrimLeadingTrailingPromo(segments, black, silence, maxPromoSeconds, duration);

                            if (sceneChanges is not null)
                            {
                                var beforeCommercialSec = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds);
                                segments = Analyzer.RemoveHighDensityProgramSegments(segments, sceneChanges);
                                var gained = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds) - beforeCommercialSec;
                                if (gained > 0.5)
                                    Log($"{row.RelativePath}: scene-density check reclassified {gained:F0}s as commercial (rapid-cut promo with bug up).");
                            }

                            segments = Analyzer.RemoveDegenerateSegments(segments);
                            segments = Analyzer.ExtendLastSegmentToDuration(segments, duration);

                            if (!hasExpectedLength) return (true, segments, batchCutoff, strategyLabel, null, scores);

                            var finalCheck = Analyzer.ValidateFinalSegments(segments, expectedMinutes * 60.0);
                            return (finalCheck.Passed, segments, batchCutoff, strategyLabel, finalCheck, scores);
                        }

                        var attempt = await TryAnalyzeAsync(config.ReferenceImagePath, "shared reference frame");
                        var triedLabels = new List<string> { "the shared reference frame (confirmed on a different episode)" };

                        if (!attempt.Passed && hasExpectedLength)
                        {
                            Log($"{row.RelativePath}: shared reference frame produced a short/fragmented result " +
                                $"({attempt.FinalCheck!.Value.BreakCount} breaks, kept {TimeSpan.FromSeconds(attempt.FinalCheck.Value.KeptSeconds):hh\\:mm\\:ss}) — " +
                                "retrying against reference frames picked from this recording's own footage...");
                            row.Status = "Retrying (own reference frame)";
                            var candidates = await LogoDetector.PickReferenceFrameCandidatesAsync(row.FullPath, duration, config.Crop, candidateCount: 3, progress: progress, ct: ct);
                            for (int i = 0; i < candidates.Count && !attempt.Passed; i++)
                            {
                                var candidateRefPath = Path.Combine(workDir, $"batch_retry_reference_{i}.jpg");
                                await Cataloger.CatalogReferenceCropAsync(row.FullPath, candidates[i], config.Crop, candidateRefPath, ct);
                                var label = $"own reference frame #{i + 1} (t={candidates[i]:F0}s)";
                                attempt = await TryAnalyzeAsync(candidateRefPath, label);
                                triedLabels.Add(label);
                                if (attempt.Passed)
                                    Log($"{row.RelativePath}: passed using {label}.");
                            }
                        }

                        var (_, segments, batchCutoff, strategyLabel, finalCheckResult, scores) = attempt;

                        var commercialTotal = segments.Where(s => s.IsCommercial).Sum(s => s.DurationSeconds);
                        var programTotal = segments.Where(s => !s.IsCommercial).Sum(s => s.DurationSeconds);
                        Log($"{row.RelativePath}: strategy={strategyLabel}, {segments.Count} segment(s), " +
                            $"removing {TimeSpan.FromSeconds(commercialTotal):hh\\:mm\\:ss} of {TimeSpan.FromSeconds(duration):hh\\:mm\\:ss} " +
                            $"(keeping {TimeSpan.FromSeconds(programTotal):hh\\:mm\\:ss}).");
                        // The real pass/fail gate — checked against the truly final segment list
                        // (after trim-promo, scene-density, and degenerate-segment cleanup have
                        // all had their say), not the intermediate count strategy selection saw.
                        // By this point every reference-frame attempt has already been made, so a
                        // failure here means the logo signal itself is the problem, not a one-off
                        // bad reference frame — genuinely needs a human to look at it.
                        if (hasExpectedLength && finalCheckResult is { Passed: false } finalCheck)
                            throw new LogoSignalUnreliableException(
                                $"kept program ({TimeSpan.FromSeconds(finalCheck.KeptSeconds):hh\\:mm\\:ss}) is still more than {Analyzer.DefaultMaxUnderrunFraction:P0} short of the " +
                                $"{expectedMinutes:F0}-minute target, or too fragmented ({finalCheck.BreakCount} breaks vs. a {Analyzer.DefaultMaxReasonableBreakCount}-break sanity cap), " +
                                $"even after retrying {triedLabels.Count} reference frame(s): {string.Join("; ", triedLabels)}. " +
                                "The logo bug itself is likely hard to see or absent in parts of this recording — needs manual review, not left unattended.");
                        // Same chart Step 3 draws for a single video, reused here so the batch
                        // grid isn't the only feedback while working unattended through a folder —
                        // it's the most useful signal for spotting a bad file at a glance.
                        Dispatcher.Invoke(() => DrawSimilarityChart(scores, batchCutoff, segments));

                        // Batch mode keeps the original filename in place rather than producing a
                        // separate "_clean" copy: cut to a temp file first (ffmpeg is still reading
                        // the original as input, so it can't be the output path), then once that
                        // succeeds, move the original into an "originals" subfolder next to it and
                        // drop the cut file in under the original name.
                        row.Status = "Cutting";
                        var sourceDir = Path.GetDirectoryName(row.FullPath)!;
                        var tempOutputPath = Path.Combine(LocalPaths.GetWorkDir(row.FullPath), "batch_cut.mp4");
                        var actualKeptSegments = await RunSelectedCutModeAsync(row.FullPath, segments, tempOutputPath, progress, ct);
                        // Logged from what was actually cut, not the pre-cut analyzed segments —
                        // see LogCutMap for why that distinction matters.
                        LogCutMap(row.RelativePath, actualKeptSegments);

                        var originalsDir = Path.Combine(sourceDir, "originals");
                        Directory.CreateDirectory(originalsDir);
                        var originalDest = Path.Combine(originalsDir, Path.GetFileName(row.FullPath));
                        if (File.Exists(originalDest)) File.Delete(originalDest);
                        File.Move(row.FullPath, originalDest);
                        File.Move(tempOutputPath, row.FullPath);
                        WriteCutMapFile(row.FullPath, actualKeptSegments);

                        row.Status = "Done";
                        done++;
                    }
                    catch (OperationCanceledException)
                    {
                        row.Status = "Aborted";
                        throw;
                    }
                    catch (LogoSignalUnreliableException ex)
                    {
                        row.Status = $"Error: {ex.Message}";
                        failed++;
                        needsRepick.Add(row);
                        Log($"{row.RelativePath} failed: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        row.Status = $"Error: {ex.Message}";
                        failed++;
                        Log($"{row.RelativePath} failed: {ex.Message}");
                    }
                }
            }, "Batch processing...");
        }
        catch (OperationCanceledException)
        {
            Log("Batch aborted.");
        }
        finally
        {
            var skipped = BatchFiles.Count(r => !r.Included);
            BatchInfoText.Text = $"Batch complete — {done} done, {failed} failed, {skipped} skipped, " +
                                  $"{BatchFiles.Count - done - failed - skipped} not reached.";
            StartBatchButton.IsEnabled = true;
        }

        // These specifically failed because the logo signal itself couldn't be matched reliably
        // for that recording — even after batch already retried with fresh reference frames picked
        // from the recording's own footage (see TryAnalyzeAsync above). That's exactly the case
        // where a human redrawing the box is the fix, not a config tweak, so offer it directly
        // instead of leaving the user to notice the "Error" rows and figure out what to do.
        if (needsRepick.Count > 0)
        {
            var listText = string.Join("\n", needsRepick.Select(r => "• " + r.RelativePath));
            var result = MessageBox.Show(this,
                $"{needsRepick.Count} recording(s) failed because the logo bug signal couldn't be reliably matched, " +
                $"even after retrying with fresh reference frames from their own footage:\n\n{listText}\n\n" +
                "Draw a fresh logo box for the first one now? The rest are ticked so Start Batch will reprocess " +
                "just this group once you're done.",
                "Some recordings need a new logo box", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes)
            {
                var needsRepickSet = needsRepick.ToHashSet();
                foreach (var row in BatchFiles) row.Included = needsRepickSet.Contains(row);
                await LoadVideoAsync(needsRepick[0].FullPath);
                Log($"Loaded {needsRepick[0].RelativePath} for a fresh logo box — draw or auto-detect it (step 2), " +
                    $"confirm it, then Start Batch again to reprocess the remaining {needsRepick.Count} file(s) " +
                    "(already limited to just this group).");
            }
        }
    }
}
