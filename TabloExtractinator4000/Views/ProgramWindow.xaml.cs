using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Windows;
using TabloExtractinator4000.Services;
using TabloExtractinator4000.ViewModels;

namespace TabloExtractinator4000.Views;

// Details of one series, movie or sport, with its upcoming airings.
public partial class ProgramWindow : Window
{
    private readonly ScheduleViewModel _schedule;
    private readonly ProgramRow _program;

    public ProgramWindow(ScheduleViewModel schedule, ProgramRow program)
    {
        InitializeComponent();
        _schedule = schedule;
        _program  = program;

        Title = TitleText.Text = program.Title;

        // Edits to the rule row are written to the Tablo by the view model.
        if (schedule.RuleFor(program.Path) is { } rule) RulePanel.DataContext = rule;
        else RulePanel.Visibility = Visibility.Collapsed;

        schedule.Changed         += ShowAirings;
        schedule.PropertyChanged += OnScheduleChanged;
        Closed += (_, _) =>
        {
            schedule.Changed         -= ShowAirings;
            schedule.PropertyChanged -= OnScheduleChanged;
        };

        ShowAirings();
        Loaded += async (_, _) => await ShowDetailsAsync();
    }

    private void OnScheduleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScheduleViewModel.StatusText)) StatusLine.Text = _schedule.StatusText;
    }

    private void ShowAirings()
    {
        var airings = _schedule.AiringsOf(_program.Path);
        AiringsGrid.ItemsSource = airings;
        AiringsHeader.Text = airings.Count == 0
            ? "No upcoming airings in the guide."
            : $"Upcoming airings: {airings.Count}, {airings.Count(a => a.IsOn)} set to record";
    }

    private async void OnAiringDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        await _schedule.ShowAiringAsync((UpcomingRow)((FrameworkElement)sender).DataContext);

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        await _schedule.ToggleAiringCommand.ExecuteAsync((UpcomingRow)button.DataContext);
        button.IsEnabled = true;
    }

    private async Task ShowDetailsAsync()
    {
        try
        {
            var node = await _schedule.GetProgramAsync(_program.Path);
            var info = node?["series"] ?? node?["movie"] ?? node?["sport"];
            if (info == null) { AboutText.Text = "No details available."; return; }

            var facts = new List<string> { _program.Kind };
            if (DateOnly.TryParse(Text(info["orig_air_date"]), out var first)) facts.Add($"First aired {first:MMM d, yyyy}");
            if (info["release_year"] is { } year) facts.Add($"Released {year}");
            var runtime = info["episode_runtime"] ?? info["original_runtime"];
            if (runtime != null) facts.Add($"{runtime.GetValue<int>() / 60} min");
            var rating = Text(info["series_rating"] ?? info["film_rating"]);
            if (rating.Length > 0) facts.Add(rating.ToUpperInvariant());
            if (info["quality_rating"] is { } stars) facts.Add($"Quality {stars}/8");
            var genres = List(info["genres"]);
            if (genres.Length > 0) facts.Add(genres);
            FactsText.Text = string.Join("  ·  ", facts);

            AboutText.Text = Text(info["description"] ?? info["plot"]);
            AddCredit("Directed by", List(info["directors"]));
            AddCredit("Cast", List(info["cast"]));
        }
        catch (Exception ex)
        {
            Logger.Log($"Program details failed for {_program.Path}: {ex}");
            AboutText.Text = $"Could not read details: {ex.Message}";
        }
    }

    private void AddCredit(string label, string names)
    {
        if (names.Length == 0) return;
        AboutText.Inlines.Add(new System.Windows.Documents.Run($"\n\n{label}:  ") { FontWeight = FontWeights.SemiBold });
        AboutText.Inlines.Add(new System.Windows.Documents.Run(names) { FontStyle = FontStyles.Italic });
    }

    private static string Text(JsonNode? n) => n?.ToString() ?? "";

    private static string List(JsonNode? n) =>
        n is JsonArray a ? string.Join(", ", a.Select(Text)) : "";
}
