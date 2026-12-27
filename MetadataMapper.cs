using System.Text.Json;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.GoogleBooks;

/// <summary>
/// Turns a volume, and the other editions of the same book, into Chronicle's shape. Nothing is invented. What the chosen
/// edition lacks (description, cover, rating) is taken from another edition of the same book, and every record is kept.
/// </summary>
internal static class MetadataMapper
{
    public static MediaMetadata Map(Volume chosen, IReadOnlyList<Volume> otherEditions)
    {
        var all = new List<Volume> { chosen };
        all.AddRange(otherEditions.Where(e => e.Id != chosen.Id));

        // Text only from editions in the chosen one's language.
        var description = all.Where(v => v.Language == chosen.Language).Select(v => TextRules.CleanHtml(v.Description)).FirstOrDefault(d => d is not null);
        var cover = all.Select(v => v.Cover).FirstOrDefault(c => c is not null);
        var rated = all.FirstOrDefault(v => v.AverageRating is not null);
        var year = all.Select(v => TextRules.YearOf(v.PublishedDate)).Where(y => y is not null).Min();
        var categories = all.SelectMany(v => v.Categories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var isbns = all.SelectMany(v => v.Identifiers).Where(i => i.Type.StartsWith("ISBN", StringComparison.Ordinal)).Distinct().ToList();

        var ids = new Dictionary<string, string>();
        if (chosen.Identifiers.FirstOrDefault(i => i.Type == "ISBN_13").Id is { } isbn13) ids["isbn13"] = isbn13;
        if (chosen.Identifiers.FirstOrDefault(i => i.Type == "ISBN_10").Id is { } isbn10) ids["isbn10"] = isbn10;

        var extra = new Dictionary<string, object?>
        {
            ["ids"] = ids,
            ["publisher"] = chosen.Publisher,
            ["published_date"] = chosen.PublishedDate,
            ["pages"] = chosen.PageCount,
            ["language"] = chosen.Language,
            ["isbn"] = isbns.Select(i => i.Id).Distinct().ToList(),
            ["categories"] = categories,
            ["raw"] = chosen.Raw,
            ["editions"] = all.Skip(1).Select(v => v.Raw).ToList(),
        };
        if (rated is not null)
            extra["ratings"] = new[]
            {
                new { key = GoogleRef.Source, value = rated.AverageRating, scale = 5, votes = rated.RatingsCount, url = rated.InfoLink },
            };

        var title = chosen.Title;
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(chosen.Subtitle)) names.Add($"{title}: {chosen.Subtitle!.Trim()}");

        return new MediaMetadata
        {
            ExternalId = GoogleRef.External(chosen.Id),
            Source = GoogleRef.Source,
            Title = title,
            Overview = description,
            Year = year,
            SourceUrl = chosen.InfoLink,
            PosterUrl = cover,
            Rating = rated?.AverageRating,
            Genres = Genres(categories),
            AlternateNames = names,
            Cast = chosen.Authors.Select(a => new CastMember(a, "Author")).ToList(),
            AdditionalImages = all.Where(v => v.Cover is not null)
                .Select(v => new AdditionalImage { Url = v.Cover!, Type = "cover", ThumbnailUrl = v.Thumbnail })
                .DistinctBy(i => i.Url).ToList(),
            ExtendedData = JsonSerializer.SerializeToElement(extra),
        };
    }

    /// <summary>"Fiction / Science Fiction / General" names the genres "Fiction" and "Science Fiction".</summary>
    internal static List<string> Genres(IEnumerable<string> categories) =>
        categories.SelectMany(c => c.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(g => !g.Equals("General", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
