using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;

namespace TabloExtractinator4000.Converters;

// Styles the plain metadata text used by the details windows and hover popups:
// a title, an episode subtitle, "Label: value" lines, "── Section ──" headings
// and free text. Used directly as a converter it produces tooltip content.
public partial class MetadataFormat : IValueConverter
{
    private static readonly Brush Text    = Freeze("#E4E4E4");
    private static readonly Brush Accent  = Freeze("#4FC3F7");
    private static readonly Brush Soft    = Freeze("#9CDCFE");
    private static readonly Brush Muted   = Freeze("#A0A0A0");
    private static readonly Brush Panel   = Freeze("#252526");

    [GeneratedRegex(@"^([A-Z][A-Za-z. ]{1,14}):\s+(.*)$")]
    private static partial Regex Labelled();

    private enum Kind { Title, Subtitle, Field, Section, Body, Gap }

    private static IEnumerable<(Kind Kind, string Label, string Value)> Parse(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.Length == 0) yield return (Kind.Gap, "", "");
            else if (line.StartsWith("──")) yield return (Kind.Section, "", line.Trim('─', ' '));
            else if (Labelled().Match(line) is { Success: true } m)
                yield return (Kind.Field, m.Groups[1].Value, m.Groups[2].Value);
            else if (i == 0) yield return (Kind.Title, "", line);
            else if (i == 1 && !Labelled().IsMatch(lines[0])) yield return (Kind.Subtitle, "", line.Trim('"'));
            else yield return (Kind.Body, "", line);
        }
    }

    private static IEnumerable<Inline> Inlines(Kind kind, string label, string value)
    {
        switch (kind)
        {
            case Kind.Title:
                yield return new Run(value) { FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Accent };
                break;
            case Kind.Subtitle:
                yield return new Run(value) { FontSize = 14, FontStyle = FontStyles.Italic, Foreground = Soft };
                break;
            case Kind.Section:
                yield return new Run(value) { FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Accent };
                break;
            case Kind.Field:
                yield return new Run(label + ":  ") { FontWeight = FontWeights.SemiBold, Foreground = Muted };
                yield return new Run(value);
                break;
            default:
                yield return new Run(value);
                break;
        }
    }

    public static FlowDocument ToDocument(string text)
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 13,
            Foreground = Text, Background = Panel,
            PagePadding = new Thickness(14), TextAlignment = TextAlignment.Left,
        };
        foreach (var (kind, label, value) in Parse(text))
        {
            var p = new Paragraph { Margin = new Thickness(0, kind == Kind.Section ? 4 : 0, 0, 2) };
            if (kind == Kind.Gap) { p.FontSize = 6; p.Inlines.Add(new Run(" ")); }
            else p.Inlines.AddRange(Inlines(kind, label, value).ToList());
            doc.Blocks.Add(p);
        }
        return doc;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string { Length: > 0 } text) return null;
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Text, MaxWidth = 420, FontSize = 12 };
        foreach (var (kind, label, v) in Parse(text))
        {
            if (block.Inlines.Count > 0) block.Inlines.Add(new LineBreak());
            if (kind != Kind.Gap) block.Inlines.AddRange(Inlines(kind, label, v).ToList());
        }
        return new Border { Background = Panel, Padding = new Thickness(10), CornerRadius = new CornerRadius(3), Child = block };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
