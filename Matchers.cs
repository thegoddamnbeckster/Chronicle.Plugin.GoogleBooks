namespace Chronicle.Plugin.GoogleBooks;

/// <summary>What a book is being looked up by.</summary>
internal sealed record BookQuery(string Title, string? Author, int? Year, string PreferredLanguage);

/// <summary>
/// Scoring of Google Books volumes against a library book, after the Open Library plugin's rules but exact or absent: only an
/// equal title (whole or main title) by the wanted author reaches Chronicle's gate of 50. 100 is reserved for an identifier.
/// </summary>
internal static class Matchers
{
    public const string AnyLanguage = "any";
    public const int Gate = 50;
    private const int Unsure = 45;

    /// <summary>0 means the titles have nothing to do with each other.</summary>
    public static int ScoreBook(Volume v, BookQuery q)
    {
        var wanted = TextRules.Normalise(TextRules.StripYearSuffix(q.Title));
        var found = TextRules.Normalise(v.Title);
        if (wanted.Length == 0 || found.Length == 0) return 0;

        var forms = TextRules.DocTitleForms(v.Title, v.Subtitle);
        int score;
        var mainTitleOnly = false;
        var exact = true;
        if (found == wanted || forms.Contains(wanted)) score = 60;
        else if (TextRules.TitleForms(q.Title).Overlaps(forms)) { score = 50; mainTitleOnly = true; }
        else if (Math.Min(wanted.Length, found.Length) >= 6
                 && (wanted.StartsWith(found, StringComparison.Ordinal) || found.StartsWith(wanted, StringComparison.Ordinal)))
        { score = 30; exact = false; }
        else return 0;

        var authorMatches = false;
        if (!string.IsNullOrWhiteSpace(q.Author))
        {
            var name = TextRules.NameKey(q.Author);
            authorMatches = v.Authors.Any(a => TextRules.NameKey(a) == name);
            if (authorMatches) score += 30;
        }

        if (q.Year is { } year && TextRules.YearOf(v.PublishedDate) is { } published && Math.Abs(published - year) <= 1) score += 8;

        if (!string.Equals(q.PreferredLanguage, AnyLanguage, StringComparison.OrdinalIgnoreCase)
            && v.Language is { Length: > 0 } language
            && !language.StartsWith(q.PreferredLanguage, StringComparison.OrdinalIgnoreCase)
            && !TextRules.HasNonLatinLetters(q.Title))
            score -= 10;

        if (TextRules.LooksLikeJunk(v.Title) && !TextRules.LooksLikeJunk(q.Title)) score = Math.Min(score, Unsure);
        if (TextRules.PositionNumber(q.Title) is { } n && TextRules.PositionNumber(v.Title) is { } m && n != m) score = Math.Min(score, Unsure);
        // Both name something after the main title and it is not the same thing: another volume, or one book of a collection.
        if (mainTitleOnly && TextRules.SubtitlesDiffer(q.Title, v.Title, v.Subtitle)) score = Math.Min(score, Unsure - 5);
        // "Saga, Vol. 3" is only a book that says it is number 3.
        if (mainTitleOnly && TextRules.VolumeOfTheTitle(q.Title) is { } volume
            && TextRules.PositionNumber(v.Title) != volume && TextRules.PositionNumber(v.Subtitle) != volume)
            score = Math.Min(score, Unsure);

        // No author to check, another author, or only a partial title: listed for a person to choose, never taken alone.
        if (!authorMatches || !exact) score = Math.Min(score, string.IsNullOrWhiteSpace(q.Author) ? Unsure : authorMatches ? Unsure : 35);
        return Math.Clamp(score, 0, 99);
    }

    /// <summary>How much a record says: used to pick which of several editions of one book to show.</summary>
    public static int Richness(Volume v) =>
        (v.Description is null ? 0 : 8) + (v.Cover is null ? 0 : 4) + (v.RatingsCount is null ? 0 : 2)
        + (v.Identifiers.Count > 0 ? 1 : 0) + (v.PageCount is null ? 0 : 1);
}
