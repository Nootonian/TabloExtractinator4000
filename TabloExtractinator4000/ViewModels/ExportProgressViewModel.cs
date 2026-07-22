using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TabloExtractinator4000.Models;

namespace TabloExtractinator4000.ViewModels;

public partial class ExportProgressViewModel : ObservableObject
{
    public ExportJob Job { get; }

    [ObservableProperty] private string  _status           = "Queued";
    [ObservableProperty] private double  _progressPct;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemovesDirectly))]
    [NotifyPropertyChangedFor(nameof(CancelButtonLabel))]
    [NotifyPropertyChangedFor(nameof(CanRequeue))]
    private string  _state            = "Queued";

    [ObservableProperty] private string  _bytesText        = "";
    [ObservableProperty] private string  _rateText         = "";
    [ObservableProperty] private string  _timeRemainingText = "";
    [ObservableProperty] private string  _elapsedText       = "";

    // Resolution prefix is display-only here — it never touches the saved
    // output filename, which is generated separately by FilenameService.
    public string Title
    {
        get
        {
            var res = Job.Recording.ResolutionLabel();
            return res.Length > 0 ? $"{res} {Job.Recording.DisplayTitle}" : Job.Recording.DisplayTitle;
        }
    }

    // Thin wrapper over Job.DeleteAfterExtraction — Job is the single source
    // of truth the orchestrator reads live, this just notifies the checkbox binding.
    public bool DeleteAfterExtraction
    {
        get => Job.DeleteAfterExtraction;
        set
        {
            if (Job.DeleteAfterExtraction == value) return;
            Job.DeleteAfterExtraction = value;
            OnPropertyChanged();
        }
    }

    // The button is always present, but its action changes with state:
    // Queued/Pending/terminal → dismiss the tile directly. A Pending job is still
    //   sitting unread in the orchestrator's channel — nothing is watching its
    //   token until a worker frees up, so waiting for that report would leave
    //   the tile stuck. Cancelling the token AND removing the tile immediately
    //   means if a worker does dequeue it moments later, it'll see the
    //   cancellation and skip it quietly with no tile left to confuse.
    // active (Discovering/Downloading/Verifying) → abort and wait for the
    //   orchestrator to report back before the tile can be dismissed.
    public bool   RemovesDirectly  => State is not ("Discovering" or "Downloading" or "Verifying");
    public string CancelButtonLabel => State switch
    {
        "Queued" or "Pending" => "✕ Cancel",
        "Discovering" or "Downloading" or "Verifying" => "⬛ Abort",
        _ => "✕ Remove"
    };

    // Only a Failed tile (retries exhausted, or a genuine non-network error) can
    // be requeued — a fresh attempt is worth offering since the underlying cause
    // (e.g. a network outage) may have cleared since it gave up.
    public bool CanRequeue => State == "Failed";

    // Fired when the user dismisses a tile that has nothing left to cancel —
    // the owner must remove it from the visible list itself.
    public event Action<ExportProgressViewModel>? RemoveRequested;

    // Fired when the user asks to retry a Failed tile from scratch.
    public event Action<ExportProgressViewModel>? RequeueRequested;

    public ExportProgressViewModel(ExportJob job)
    {
        Job = job;
    }

    [RelayCommand]
    private void Cancel()
    {
        Job.Cts.Cancel();   // harmless no-op if never submitted or already finished
        if (RemovesDirectly) RemoveRequested?.Invoke(this);
    }

    [RelayCommand]
    private void Requeue() => RequeueRequested?.Invoke(this);
}
