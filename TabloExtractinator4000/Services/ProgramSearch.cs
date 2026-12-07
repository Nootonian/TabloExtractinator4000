namespace TabloExtractinator4000.Services;

// Forgiving title matching: ignores case and punctuation and allows small typos.
public static class ProgramSearch
{
    // 0 = no match; higher is closer.
    public static int Score(string title, string term)
    {
        var t = Normalize(title);
        var q = Normalize(term);
        if (q.Length == 0) return 0;

        if (t == q) return 100;
        if (t.StartsWith(q)) return 90;
        if (t.Contains(q)) return 80;
        if (t.Replace(" ", "").Contains(q.Replace(" ", ""))) return 70;

        var titleWords = t.Split(' ');
        var queryWords = q.Split(' ');
        if (queryWords.All(w => t.Contains(w))) return 60;
        if (queryWords.All(w => titleWords.Any(x => IsClose(w, x)))) return 40;
        return 0;
    }

    private static string Normalize(string s)
    {
        var chars = s.ToLowerInvariant().Replace("&", " and ").Replace("'", "")
            .Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // One typo allowed in words of 4+ letters, two in words of 8+.
    private static bool IsClose(string typed, string word)
    {
        if (word.StartsWith(typed)) return true;
        var allowed = typed.Length >= 8 ? 2 : typed.Length >= 4 ? 1 : 0;
        if (allowed == 0 || Math.Abs(typed.Length - word.Length) > allowed) return false;

        var row = Enumerable.Range(0, word.Length + 1).ToArray();
        for (var i = 1; i <= typed.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= word.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1,
                                  diagonal + (typed[i - 1] == word[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[word.Length] <= allowed;
    }
}
