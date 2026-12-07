using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TabloExtractinator4000.Services;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace TabloExtractinator4000.ViewModels;

public record ChoiceOption<T>(T Value, string Label);

// One series on the Tablo and its recording rule.
public partial class SeriesRuleRow : ObservableObject
{
    public required string Path    { get; init; }
    public required string Title   { get; init; }
    public required string Channel { get; init; }

    [ObservableProperty] private string _rule = "none";
    [ObservableProperty] private int    _keep;
    [ObservableProperty] private int    _scheduledCount;

    public List<ChoiceOption<string>> RuleOptions { get; } =
        [new("all", "All episodes"), new("new", "New only"), new("none", "Off")];
    public required List<ChoiceOption<int>> KeepOptions { get; init; }
}

public class UpcomingRow
{
    public required string         Path     { get; init; }
    public required DateTimeOffset StartsAt { get; init; }
    public required string         Show     { get; init; }
    public required string         Episode  { get; init; }
    public required string         Channel  { get; init; }
    public required string         State    { get; init; }
    public required string         Reason   { get; init; }
    public string Aired       { get; init; } = "";
    public string Description { get; init; } = "";
    public string IsNew       { get; init; } = "";

    public int    Minutes     { get; init; }

    public string Details => string.Join("\n", new[]
    {
        Show,
        Episode,
        "",
        $"Airs:        {StartsAt.LocalDateTime:ddd MMM d, yyyy  h:mm tt}  ({Minutes} min)",
        Aired.Length > 0 ? $"First aired: {Aired}" : null,
        $"Channel:     {Channel}",
        $"Status:      {(State == "none" ? "not set to record" : Status)}{(IsNew.Length > 0 ? "  ·  New" : "")}",
        Description.Length > 0 ? $"\n{Description}" : null,
    }.Where(l => l != null));

    public string When        => StartsAt.LocalDateTime.ToString("ddd MMM d  h:mm tt");
    public string Status      => Reason.Length > 0 ? $"{State} ({Reason})" : State;
    public bool   IsOn        => State is not ("none" or "skipped");
    public string ActionLabel => IsOn ? "Cancel" : "Record";
}

// One search hit: a series, movie or sport in the guide.
public record ProgramRow(string Path, string Title, string Kind, string Summary);

public partial class ScheduleViewModel : ObservableObject
{
    private readonly TabloApiService _api;

    private readonly Dictionary<string, SeriesRuleRow> _series   = [];
    private readonly Dictionary<string, JsonNode>      _airings  = [];
    private readonly Dictionary<string, string>        _channels = [];
    private bool _applyingDeviceState;   // suppresses write-back while filling rows

    [ObservableProperty] private bool   _isLoading;
    [ObservableProperty] private string _statusText = "Click  ↺ Refresh  to read the schedule from the Tablo.";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool   _showSkipped;

    public bool HasLoaded { get; private set; }

    public ObservableCollection<SeriesRuleRow> Rules         { get; } = [];
    public ObservableCollection<ProgramRow>    SearchResults { get; } = [];
    public ObservableCollection<UpcomingRow>   Upcoming      { get; } = [];

    // Raised after the grids are rebuilt from fresh Tablo data.
    public event Action? Changed;

    public ScheduleViewModel(TabloApiService api) => _api = api;

    partial void OnSearchTextChanged(string value) => RebuildSearch();
    partial void OnShowSkippedChanged(bool value)  => RebuildUpcoming();

    [RelayCommand]
    private async Task LoadAsync(CancellationToken ct)
    {
        IsLoading = true;
        try
        {
            StatusText = "Reading channels…";
            var channels = await _api.GetGuideChannelsAsync(ct);
            _channels.Clear();
            foreach (var c in channels) _channels[c.Path] = c.Label;

            var seriesPaths = await _api.GetGuideSeriesPathsAsync(ct);
            var series = await _api.GetBatchAsync(seriesPaths,
                new Progress<int>(n => { if (IsLoading) StatusText = $"Reading series… {n}/{seriesPaths.Count}"; }), ct);

            var airingPaths = await _api.GetGuideAiringPathsAsync(ct);
            var airings = await _api.GetBatchAsync(airingPaths,
                new Progress<int>(n => { if (IsLoading) StatusText = $"Reading airings… {n}/{airingPaths.Count}"; }), ct);

            _series.Clear();
            foreach (var (path, node) in series) _series[path] = ToSeriesRow(path, node);
            _airings.Clear();
            foreach (var (path, node) in airings) _airings[path] = node;

            RebuildRules();
            RebuildSearch();
            RebuildUpcoming();
            HasLoaded  = true;
            StatusText = Summary();
        }
        catch (Exception ex)
        {
            Logger.Log($"Schedule load failed: {ex}");
            StatusText = $"Could not read the schedule: {ex.Message}";
        }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task RemoveRuleAsync(SeriesRuleRow? row)
    {
        if (row == null) return;
        var answer = MessageBox.Show(
            $"Stop recording \"{row.Title}\"?\n\nIts upcoming episodes will no longer be scheduled. Existing recordings stay.",
            "Remove series rule", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) await ApplyRuleAsync(row, "none");
    }

    // Cancels a scheduled airing, or schedules one the rule skipped.
    [RelayCommand]
    private async Task ToggleAiringAsync(UpcomingRow? row)
    {
        if (row == null) return;
        try
        {
            StatusText = $"Updating {row.Show}…";
            if (row.IsOn) await _api.UnscheduleAiringAsync(row.Path);
            else          await _api.ScheduleAiringAsync(row.Path);

            var seriesPath = _airings.GetValueOrDefault(row.Path)?["series_path"]?.GetValue<string>();
            await RefreshAsync(seriesPath, row.Path);
            StatusText = $"Updated: {row.Show}";
        }
        catch (Exception ex) { StatusText = $"Change failed: {ex.Message}"; }
    }

    private Task ApplyRuleAsync(SeriesRuleRow row, string rule) =>
        WriteSeriesAsync(row, () => _api.SetSeriesRuleAsync(row.Path, rule));

    private async Task WriteSeriesAsync(SeriesRuleRow row, Func<Task> write)
    {
        try
        {
            StatusText = $"Updating {row.Title}…";
            await write();
            await RefreshAsync(row.Path);
            StatusText = $"Updated: {row.Title}";
        }
        catch (Exception ex)
        {
            StatusText = $"Change failed: {ex.Message}";
            try { await RefreshAsync(row.Path); } catch { }   // show what the Tablo really has
        }
    }

    // Re-reads one series and its airings, so the grids reflect what the Tablo decided.
    private async Task RefreshAsync(string? seriesPath, string? airingPath = null)
    {
        var paths = _airings
            .Where(a => seriesPath != null && a.Value["series_path"]?.GetValue<string>() == seriesPath)
            .Select(a => a.Key).ToHashSet();
        if (airingPath != null) paths.Add(airingPath);
        if (seriesPath != null) paths.Add(seriesPath);

        var nodes = await _api.GetBatchAsync(paths);
        foreach (var (path, node) in nodes)
        {
            if (path != seriesPath) { _airings[path] = node; continue; }
            if (!_series.TryGetValue(path, out var row)) continue;

            _applyingDeviceState = true;
            row.Rule           = node["schedule"]?["rule"]?.GetValue<string>() ?? "none";
            row.Keep           = node["keep"]?["count"]?.GetValue<int>() ?? 0;
            row.ScheduledCount = node["show_counts"]?["scheduled_count"]?.GetValue<int>() ?? 0;
            _applyingDeviceState = false;
        }

        RebuildRules();
        RebuildSearch();
        RebuildUpcoming();
        Changed?.Invoke();
    }

    private SeriesRuleRow ToSeriesRow(string path, JsonNode n)
    {
        var channelPath = n["schedule"]?["channel_path"]?.GetValue<string>();
        var keep        = n["keep"]?["count"]?.GetValue<int>() ?? 0;
        var counts      = new SortedSet<int> { 0, 1, 2, 3, 5, 10, keep };

        var row = new SeriesRuleRow
        {
            Path           = path,
            Title          = n["series"]?["title"]?.GetValue<string>() ?? path,
            Channel        = channelPath == null ? "Any" : _channels.GetValueOrDefault(channelPath, "?"),
            KeepOptions    = counts.Select(c => new ChoiceOption<int>(c, c == 0 ? "All" : $"Last {c}")).ToList(),
            Rule           = n["schedule"]?["rule"]?.GetValue<string>() ?? "none",
            Keep           = keep,
            ScheduledCount = n["show_counts"]?["scheduled_count"]?.GetValue<int>() ?? 0,
        };

        // Combo box edits arrive as property changes; write them to the Tablo.
        row.PropertyChanged += (_, e) =>
        {
            if (_applyingDeviceState) return;
            // A combo box being torn down can push null back; never send that to the Tablo.
            if (row.Rule is not ("all" or "new" or "none")) return;
            if (e.PropertyName == nameof(SeriesRuleRow.Rule))
                _ = ApplyRuleAsync(row, row.Rule);
            else if (e.PropertyName == nameof(SeriesRuleRow.Keep))
                _ = WriteSeriesAsync(row, () => _api.SetSeriesKeepAsync(row.Path, row.Keep));
        };
        return row;
    }

    private void RebuildRules() =>
        Sync(Rules, _series.Values.Where(r => r.Rule != "none").OrderBy(r => r.Title));

    private void RebuildSearch()
    {
        var term = SearchText.Trim();
        if (term.Length < 2) { SearchResults.Clear(); return; }

        // Movies and sports are only known through their airings.
        var upcoming = _airings.Values
            .Where(n => ParentPath(n) != null && StartOf(n) != null)
            .ToLookup(n => ParentPath(n)!);

        var programs = _series.Values.Select(r => (r.Path, r.Title, Kind: "Series", Rule: r.Rule))
            .Concat(upcoming
                .Where(g => !_series.ContainsKey(g.Key))
                .Select(g => (Path: g.Key,
                              Title: g.First()["airing_details"]?["show_title"]?.GetValue<string>() ?? g.Key,
                              Kind: g.Key.Contains("/movies/") ? "Movie" : g.Key.Contains("/sports/") ? "Sports" : "Program",
                              Rule: "none")));

        Sync(SearchResults, programs
            .Select(p => (p, Score: ProgramSearch.Score(p.Title, term)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.p.Title)
            .Take(50)
            .Select(x =>
            {
                var count   = upcoming[x.p.Path].Count();
                var summary = $"{count} upcoming airing{(count == 1 ? "" : "s")}";
                if (x.p.Rule != "none") summary += x.p.Rule == "all" ? " · recording all" : " · recording new";
                return new ProgramRow(x.p.Path, x.p.Title, x.p.Kind, summary);
            }));
    }

    private static string? ParentPath(JsonNode n) =>
        (n["series_path"] ?? n["movie_path"] ?? n["sport_path"])?.GetValue<string>();

    // Start time of an airing that has not finished yet, otherwise null.
    private static DateTimeOffset? StartOf(JsonNode n)
    {
        var details = n["airing_details"];
        if (!DateTimeOffset.TryParse(details?["datetime"]?.GetValue<string>(), out var starts)) return null;
        return starts.AddSeconds(details!["duration"]?.GetValue<int>() ?? 0) < DateTimeOffset.UtcNow ? null : starts;
    }

    private UpcomingRow? ToAiringRow(string path, JsonNode n)
    {
        if (StartOf(n) is not { } starts) return null;
        var details = n["airing_details"]!;
        var ep      = n["episode"];
        var season  = ep?["season_number"]?.GetValue<int>() ?? 0;
        var number  = ep?["number"]?.GetValue<int>() ?? 0;
        var code    = season > 0 && number > 0 ? $"S{season:00}E{number:00} " : "";
        var reason  = n["schedule"]?["skip_reason"]?.GetValue<string>() ?? "none";
        var aired   = DateOnly.TryParse(ep?["orig_air_date"]?.GetValue<string>(), out var d)
            ? d.ToString("MMM d, yyyy")
            : n["movie_airing"]?["release_year"]?.ToString() ?? "";

        return new UpcomingRow
        {
            Path        = path,
            Minutes     = (details["duration"]?.GetValue<int>() ?? 0) / 60,
            StartsAt    = starts,
            Show        = details["show_title"]?.GetValue<string>() ?? "",
            Episode     = (code + (ep?["title"] ?? n["event"]?["title"])?.GetValue<string>()).Trim(),
            Channel     = _channels.GetValueOrDefault(details["channel_path"]?.GetValue<string>() ?? "", ""),
            State       = n["schedule"]?["state"]?.GetValue<string>() ?? "none",
            Reason      = reason == "none" ? "" : reason.Replace('_', ' '),
            Aired       = aired,
            Description = (ep?["description"] ?? n["event"]?["description"])?.GetValue<string>() ?? "",
            IsNew       = n["qualifiers"] is JsonArray q && q.Any(x => x?.GetValue<string>() == "new") ? "New" : "",
        };
    }

    // Every upcoming airing of one series, movie or sport.
    public List<UpcomingRow> AiringsOf(string programPath) => _airings
        .Where(a => ParentPath(a.Value) == programPath)
        .Select(a => ToAiringRow(a.Key, a.Value))
        .OfType<UpcomingRow>()
        .OrderBy(r => r.StartsAt)
        .ToList();

    public SeriesRuleRow? RuleFor(string programPath) => _series.GetValueOrDefault(programPath);

    public async Task<JsonNode?> GetProgramAsync(string programPath) =>
        (await _api.GetBatchAsync([programPath])).GetValueOrDefault(programPath);

    // Everything known about one airing, plus its series, movie or sport.
    public async Task ShowAiringAsync(UpcomingRow row)
    {
        var text = new System.Text.StringBuilder(row.Details);
        try
        {
            var parent = _airings.TryGetValue(row.Path, out var airing) ? ParentPath(airing) : null;
            var node   = parent == null ? null : await GetProgramAsync(parent);
            if ((node?["series"] ?? node?["movie"] ?? node?["sport"]) is { } info)
            {
                void Add(string label, string? value)
                {
                    if (!string.IsNullOrEmpty(value)) text.Append($"\n{label}: {value}");
                }
                string? Join(JsonNode? n) => n is JsonArray a ? string.Join(", ", a.Select(x => x?.ToString())) : null;

                text.Append("\n\n── About the program ──");
                Add("Premiered", info["orig_air_date"]?.ToString());
                Add("Rating", (info["series_rating"] ?? info["film_rating"])?.ToString().ToUpperInvariant());
                Add("Genres", Join(info["genres"]));
                Add("Directed by", Join(info["directors"]));
                Add("Cast", Join(info["cast"]));
                var about = (info["description"] ?? info["plot"])?.ToString();
                if (!string.IsNullOrEmpty(about)) text.Append($"\n\n{about}");
            }
        }
        catch (Exception ex) { text.Append($"\n\n(could not read program details: {ex.Message})"); }

        var owner = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>()
            .FirstOrDefault(w => w.IsActive) ?? System.Windows.Application.Current.MainWindow;
        new Views.DetailsWindow(row.Show, text.ToString()) { Owner = owner }.ShowDialog();
    }

    private void RebuildUpcoming() => Sync(Upcoming, _airings
        .Select(a => ToAiringRow(a.Key, a.Value))
        .OfType<UpcomingRow>()
        .Where(r => r.State != "none" && (r.State != "skipped" || ShowSkipped))
        .OrderBy(r => r.StartsAt));

    private string Summary() =>
        $"{Rules.Count} series rules, {Upcoming.Count(u => u.State != "skipped")} upcoming recordings.";

    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var list = items.ToList();
        if (target.SequenceEqual(list)) return;
        target.Clear();
        foreach (var item in list) target.Add(item);
    }
}
