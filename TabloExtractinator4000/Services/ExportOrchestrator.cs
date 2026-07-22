using System.Threading.Channels;
using TabloExtractinator4000.Models;

namespace TabloExtractinator4000.Services;

// Long-lived extraction queue. Worker loops are started once and kept running
// for the app's lifetime so new jobs can be enqueued at any time — including
// while other jobs are mid-download — without disturbing what's already running.
public class ExportOrchestrator
{
    private readonly TabloApiService _api;
    private readonly FfmpegService   _ffmpeg;
    private readonly AuditLogService _audit;

    private readonly Channel<ExportJob> _queue = Channel.CreateUnbounded<ExportJob>();
    private readonly object             _lock  = new();
    private IProgress<(ExportJob, string)>? _statusUpdate;
    private int _workerCount;

    public int MaxParallelDownloads { get; set; } = 1;

    public ExportOrchestrator(TabloApiService api, FfmpegService ffmpeg, AuditLogService audit)
    {
        _api    = api;
        _ffmpeg = ffmpeg;
        _audit  = audit;
    }

    // Adds a job to the extraction queue. Spins up worker loops on first use,
    // or scales up if MaxParallelDownloads has increased since the last call.
    public void Enqueue(ExportJob job, IProgress<(ExportJob, string)> statusUpdate)
    {
        lock (_lock)
        {
            _statusUpdate = statusUpdate;
            var target = Math.Max(1, MaxParallelDownloads);
            while (_workerCount < target)
            {
                _workerCount++;
                _ = WorkerLoopAsync();
            }
        }
        _queue.Writer.TryWrite(job);
    }

    private async Task WorkerLoopAsync()
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync())
            {
                if (job.Cts.IsCancellationRequested)
                {
                    job.State = ExportState.Cancelled;
                    _statusUpdate?.Report((job, "Cancelled."));
                    continue;
                }
                await RunSingleAsync(job, _statusUpdate, job.Cts.Token);
            }
        }
        catch (Exception ex)
        {
            // RunSingleAsync swallows its own errors — this guards against anything
            // unexpected so the slot can be replaced rather than silently lost.
            Logger.Log($"ExportOrchestrator worker crashed: {ex}");
            lock (_lock) { _workerCount--; }
        }
    }

    // Retries a job from scratch (fresh playlist URL, restarted ffmpeg) when
    // network instability breaks the connection mid-download — a router reboot
    // or WiFi hiccup otherwise left downloads permanently stuck/failed and
    // required manually aborting and re-queuing. HLS sessions can't be resumed
    // from a byte offset, so a "retry" re-discovers the stream and re-downloads
    // the whole file rather than attempting a partial resume.
    private const int MaxRetries = 6;

    private static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(120, 5 * Math.Pow(2, attempt - 1))); // 5s, 10s, 20s, 40s, 80s, 120s

    private async Task RunSingleAsync(
        ExportJob                       job,
        IProgress<(ExportJob, string)>? statusUpdate,
        CancellationToken               ct)
    {
        var rec = job.Recording;
        job.HasStarted = true;

        void Report(ExportState state, string msg)
        {
            job.State = state;
            statusUpdate?.Report((job, msg));
        }

        var attempt = 0;
        while (true)
        {
            try
            {
                // ---- Step 1: Discover stream URL ----
                Report(ExportState.Discovering,
                    attempt == 0 ? "Getting stream URL…" : $"Reconnecting… (attempt {attempt + 1}/{MaxRetries + 1})");
                var (playlistUrl, keepaliveSec) = await _api.GetPlaylistUrlAsync(rec, ct);
                job.PlaylistUrl = playlistUrl;

                // ---- Step 2: ffmpeg transcode+download ----
                job.ProgressPct       = 0;
                job.DownloadedBytes   = 0;
                job.DownloadRateMBps  = 0;
                job.DownloadStartedAt = DateTime.UtcNow;
                Report(ExportState.Downloading, "Downloading…");

                var downloadProgress = new Progress<(double Pct, long TotalBytes, double RateMBps)>(update =>
                {
                    job.ProgressPct     = update.Pct;
                    job.DownloadedBytes = update.TotalBytes;
                    // A rate of 0 here just means this tick didn't span enough time to
                    // measure, not that throughput actually dropped to zero — keep
                    // showing the last real reading rather than flickering to blank.
                    if (update.RateMBps > 0) job.DownloadRateMBps = update.RateMBps;
                    statusUpdate?.Report((job,
                        $"Downloading {update.Pct:F1}%…"));
                });

                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var keepaliveTask = RunKeepaliveLoopAsync(rec, keepaliveSec, keepaliveCts.Token);

                try
                {
                    await _ffmpeg.DownloadAsync(
                        job.PlaylistUrl,
                        job.OutputPath,
                        rec.DurationSeconds,
                        downloadProgress,
                        ct);
                }
                finally
                {
                    keepaliveCts.Cancel();
                    try { await keepaliveTask; } catch (OperationCanceledException) { }
                }

                job.FfmpegSuccess = true;
                var fi = new System.IO.FileInfo(job.OutputPath);
                job.OutputBytes = fi.Exists ? fi.Length : 0;

                // ---- Step 3: ffprobe verification ----
                Report(ExportState.Verifying, "Verifying…");

                var (ok, actualSec, probeError) = await _ffmpeg.VerifyAsync(
                    job.OutputPath, rec.DurationSeconds, ct);

                job.OutputDurationSeconds = actualSec;
                job.ProbeVerified         = ok;

                if (!ok)
                {
                    // A network drop can end the HLS stream early without ffmpeg
                    // itself erroring — that shows up here as a truncated file,
                    // not as an exception. Treat it the same as a connection error.
                    if (attempt < MaxRetries)
                    {
                        attempt++;
                        var delay = RetryDelay(attempt);
                        Report(ExportState.Discovering,
                            $"Download incomplete ({probeError}). Retrying in {delay.TotalSeconds:F0}s… (attempt {attempt}/{MaxRetries})");
                        await Task.Delay(delay, ct);
                        continue;
                    }

                    await _audit.LogExportCompleteAsync(rec, job);
                    Report(ExportState.Failed, $"Verification failed: {probeError}");
                    return;
                }

                await _audit.LogExportCompleteAsync(rec, job);
                Report(ExportState.Verified, $"Verified ({actualSec}s, {job.OutputBytes / 1_048_576:N0} MB)");

                // Read live — the user can toggle this per-job up until this point.
                if (job.DeleteAfterExtraction)
                    await TryDeleteAsync(job, statusUpdate, ct);
                return;
            }
            catch (OperationCanceledException)
            {
                Report(ExportState.Cancelled, "Cancelled.");
                return;
            }
            catch (Exception ex) when (attempt < MaxRetries)
            {
                attempt++;
                var delay = RetryDelay(attempt);
                job.ErrorMessage = ex.Message;
                Report(ExportState.Discovering,
                    $"Connection error ({ex.Message}). Retrying in {delay.TotalSeconds:F0}s… (attempt {attempt}/{MaxRetries})");
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { Report(ExportState.Cancelled, "Cancelled."); return; }
            }
            catch (Exception ex)
            {
                job.ErrorMessage = ex.Message;
                Report(ExportState.Failed, $"Error: {ex.Message}");
                return;
            }
        }
    }

    // Deletes the recording from Tablo, gated on a successful extraction
    // (FfmpegSuccess + ProbeVerified). Used both right after verification and
    // later if the user checks "delete after extraction" on an already-finished
    // tile and then dismisses it — the gate still applies either way.
    public async Task<bool> TryDeleteAsync(
        ExportJob job, IProgress<(ExportJob, string)>? statusUpdate, CancellationToken ct = default)
    {
        void Report(ExportState state, string msg) { job.State = state; statusUpdate?.Report((job, msg)); }

        if (!job.FfmpegSuccess || !job.ProbeVerified)
        {
            await _audit.LogDeleteAttemptAsync(job.Recording, job, deleteSucceeded: false,
                "Delete skipped: ffmpeg or probe gate not passed.");
            return false;
        }

        try
        {
            await _api.DeleteRecordingAsync(job.Recording, ct);
            Report(ExportState.DeletedFromTablo, "Deleted from Tablo.");
            await _audit.LogDeleteAttemptAsync(job.Recording, job, deleteSucceeded: true);
            return true;
        }
        catch (Exception ex)
        {
            await _audit.LogDeleteAttemptAsync(job.Recording, job, deleteSucceeded: false, ex.Message);
            Report(ExportState.Verified, $"Verified but delete failed: {ex.Message}");
            return false;
        }
    }

    private async Task RunKeepaliveLoopAsync(IRecording rec, int keepaliveSec, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(30, keepaliveSec - 45));
        while (true)
        {
            await Task.Delay(interval, ct);
            try
            {
                await _api.SendKeepaliveAsync(rec, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // A blip here shouldn't kill the download — ffmpeg itself will
                // surface a real connection loss, and the outer retry loop
                // handles that. Just keep pinging on the next interval.
                Logger.Log($"Keepalive ping failed for {rec.DisplayTitle}, will retry: {ex.Message}");
            }
        }
    }
}
