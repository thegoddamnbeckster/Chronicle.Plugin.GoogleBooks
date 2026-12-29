using System.Reflection;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Serilog;
using ILogger = Serilog.ILogger;

namespace Chronicle.Plugin.GoogleBooks;

/// <summary>
/// Google Books for Chronicle's books and audiobooks. In the Author / Series / Book hierarchy only books are looked up: Google
/// has no author or series records. A level-1 item with no children is a standalone book. External ids are
/// "googlebooks:&lt;volume id&gt;"; Fix Match also takes a bare id, a books.google address or an ISBN.
/// </summary>
public sealed class GoogleBooksMetadataProvider : IMetadataProvider, IDisposable
{
    public string PluginId => "chronicle.plugin.googlebooks";
    public string Name     => "Google Books";
    public string Version  => typeof(GoogleBooksMetadataProvider).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public string Author   => "Chronicle Contributors";

    public const string KeyApiKey = "api_key";
    public const string KeyPreferredLanguage = "preferred_language";
    public const string DefaultLanguage = "en";

    /// <summary>Under the host's 25 seconds, so a slow answer is a pause and never read as "nothing found".</summary>
    private static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(20);

    private static readonly ILogger Log = Serilog.Log.ForContext<GoogleBooksMetadataProvider>();

    private GoogleBooksClient? _client;
    private HttpClient? _http;
    private string _language = DefaultLanguage;
    private readonly bool _clientSupplied;

    public GoogleBooksMetadataProvider() { }

    internal GoogleBooksMetadataProvider(GoogleBooksClient client, string language = DefaultLanguage)
    {
        _client = client;
        _clientSupplied = true;
        _language = language;
    }

    internal string PreferredLanguage => _language;

    private static readonly List<string> BookFields = ["title", "overview", "year", "poster_url", "genres", "cast", "rating"];

    private static MediaTypeSupport Type(string name, string display, string verb) => new()
    {
        MediaTypeName   = name,
        DisplayName     = display,
        HierarchyLevels = 3,
        HierarchyLabels = ["Author", "Series", "Book"],
        InteractionVerb = verb,
        DefaultPriority = 30,   // after Hardcover (10) and Open Library (20)
        SupportedFields = BookFields,
        // Level 0 (authors) is declared empty: Google has no author records, so no rows are made for it.
        LevelFields     = new() { [0] = [], [1] = BookFields, [2] = BookFields },
    };

    public MediaTypeSupport[] GetSupportedMediaTypes() =>
    [
        Type("books", "Books", "watched"),   // the host default, as the Open Library plugin declares books
        Type("audiobooks", "Audiobooks", "listened"),
    ];

    public IReadOnlyList<string> GetAcceptedCrossRefPrefixes() => [GoogleRef.Source + ":"];

    internal static readonly (string Code, string Label)[] Languages =
    [
        ("en", "English"), ("fr", "French"), ("de", "German"), ("es", "Spanish"), ("it", "Italian"), ("pt", "Portuguese"),
        ("nl", "Dutch"), ("sv", "Swedish"), ("no", "Norwegian"), ("da", "Danish"), ("fi", "Finnish"), ("pl", "Polish"),
        ("cs", "Czech"), ("hu", "Hungarian"), ("el", "Greek"), ("ru", "Russian"), ("uk", "Ukrainian"), ("tr", "Turkish"),
        ("he", "Hebrew"), ("ar", "Arabic"), ("hi", "Hindi"), ("zh", "Chinese"), ("ja", "Japanese"), ("ko", "Korean"),
    ];

    public PluginSettingsSchema GetSettingsSchema() => new()
    {
        Settings =
        [
            new SettingDefinition
            {
                Key = KeyApiKey, Label = "Google Books API key", Type = SettingType.Password, Required = true,
                Description = "Where: console.cloud.google.com, APIs & Services. Enable the Books API, then Credentials, Create " +
                              "credentials, API key. It is one string that begins with AIza, for example AIzaSyA1b2C3... " +
                              "Do not enter an OAuth client id, a client secret or a downloaded JSON file.",
            },
            new SettingDefinition
            {
                Key = KeyPreferredLanguage, Label = "Preferred language", Type = SettingType.Dropdown, DefaultValue = DefaultLanguage,
                Description = "The language of the books in your library. Editions in this language are preferred; no result is hidden.",
                Options = Languages.Select(l => new SelectOption { Value = l.Code, Label = l.Label })
                    .Append(new SelectOption { Value = Matchers.AnyLanguage, Label = "No preference" }).ToList(),
            },
        ],
    };

    public void Configure(IReadOnlyDictionary<string, string> settings)
    {
        var language = settings.TryGetValue(KeyPreferredLanguage, out var l) ? l?.Trim().ToLowerInvariant() : null;
        _language = language == Matchers.AnyLanguage || Languages.Any(x => x.Code == language) ? language! : DefaultLanguage;
        if (_clientSupplied) return;

        var key = settings.TryGetValue(KeyApiKey, out var k) ? k?.Trim() ?? "" : "";
        _http?.Dispose();
        _http = null;
        _client = null;
        // A key with a space or a line break in it cannot be sent: treated as no key.
        if (key.Length == 0 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c > 126)) return;

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Chronicle-GoogleBooks/{Version}");
        _client = new GoogleBooksClient(_http, key, Log);
    }

    private const string NoKey = "Google Books has no API key. Enter one in the plugin's settings.";

    private GoogleBooksClient Client => _client ?? throw new PluginAuthException(PluginId, NoKey);

    private async Task<T> WithDeadline<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallDeadline);
        try { return await work(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("Google Books took too long to answer.");
        }
    }

    // ── search ────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ScoredCandidate>> SearchAsync(MediaSearchContext context, CancellationToken ct = default)
    {
        if (context.MediaTypeName is not (null or "books" or "audiobooks")) return [];

        // Add Media: a person typed something and picks from a list.
        var typed = context.HierarchyLevel == 0 && !context.IsRealHierarchyPosition && context.ParentName is null;
        if (!typed && context.HierarchyLevel == 0) return [];                               // an author
        // A series: it has books under it. Chronicle names them and may send no count.
        if (context.HierarchyLevel == 1 && (context.ChildCount is > 0 || context.ChildNames is { Count: > 0 })) return [];

        var title = TextRules.LibraryTitle(context.Name);
        if (title.Length == 0) return [];

        if (typed && _client is null)
        {
            Log.Warning(NoKey);
            return [];
        }

        try
        {
            return await FindAsync(context, title, typed, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (typed && ex is HttpRequestException or PluginAuthException)
        {
            // The search dialog shows any failure as no results, so say why in the log.
            Log.Warning("Google Books search gave no results: {Reason}", ex.Message);
            return [];
        }
    }

    private Task<IReadOnlyList<ScoredCandidate>> FindAsync(MediaSearchContext context, string title, bool typed, CancellationToken ct) =>
        WithDeadline<IReadOnlyList<ScoredCandidate>>(async token =>
        {
            if (await KnownIdAsync(context, token).ConfigureAwait(false) is { } known) return [known];
            return typed
                ? await TypedSearchAsync(title, context.Year, token).ConfigureAwait(false)
                : await ItemSearchAsync(context, title, token).ConfigureAwait(false);
        }, ct);

    private async Task<ScoredCandidate?> KnownIdAsync(MediaSearchContext context, CancellationToken ct)
    {
        var ids = context.KnownExternalIds;
        if (ids is null) return null;

        foreach (var (key, reason) in new[] { (GoogleRef.Source, "known Google Books id"), ("isbn13", "known ISBN"), ("isbn", "known ISBN") })
        {
            if (!ids.TryGetValue(key, out var value) || GoogleRef.Parse(key == GoogleRef.Source ? value : "isbn:" + value) is null) continue;
            try
            {
                var metadata = await FetchAsync(key == GoogleRef.Source ? value : "isbn:" + value, ct).ConfigureAwait(false);
                return new ScoredCandidate(metadata, 100, reason) { IdentifierMatch = true };
            }
            catch (KeyNotFoundException)
            {
                Log.Information("Google Books no longer has {Reason}; searching by title instead", reason);
            }
        }
        return null;
    }

    private async Task<IReadOnlyList<ScoredCandidate>> TypedSearchAsync(string title, int? year, CancellationToken ct)
    {
        var found = await Client.SearchAsync(title, 0, ct).ConfigureAwait(false);
        var query = new BookQuery(title, null, year, _language);
        return found.Where(v => v.Title.Length > 0)
            // One row for a book however many editions of it came back.
            .GroupBy(v => TextRules.Normalise(v.Title) + "|" + TextRules.NameKey(v.Authors.FirstOrDefault()))
            .Select(g =>
            {
                var editions = g.OrderByDescending(Matchers.Richness).ToList();
                var score = Math.Max(10, editions.Max(v => Matchers.ScoreBook(v, query)));
                return new ScoredCandidate(MetadataMapper.Map(editions[0], editions), score, "title search");
            })
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => TextRules.Normalise(c.Metadata.Title) == TextRules.Normalise(title))
            .ToList();
    }

    private async Task<IReadOnlyList<ScoredCandidate>> ItemSearchAsync(MediaSearchContext context, string title, CancellationToken ct)
    {
        var author = TextRules.TidyName(context.HierarchyLevel == 1 ? context.ParentName : context.GrandparentName);
        var query = new BookQuery(title, author.Length == 0 ? null : author, context.Year, _language);

        var (matches, others) = await EditionsAsync(query, ct).ConfigureAwait(false);
        if (matches.Count == 0)
            return others.Select(o => new ScoredCandidate(MetadataMapper.Map(o.Volume, []), o.Score, "title search"))
                .OrderByDescending(c => c.Score).Take(5).ToList();

        var best = Best(matches, query);
        var full = await Client.GetVolumeAsync(best.Volume.Id, ct).ConfigureAwait(false) ?? best.Volume;
        var metadata = MetadataMapper.Map(full, matches.Select(m => m.Volume).ToList());
        // The library's wording is another name for the book, so Chronicle's name check accepts the match.
        if (!string.Equals(title, metadata.Title, StringComparison.OrdinalIgnoreCase)
            && !metadata.AlternateNames.Contains(title, StringComparer.OrdinalIgnoreCase))
            metadata.AlternateNames.Add(title);
        // Chronicle checks the result against the item's own name, which may carry more than the title.
        if (!metadata.AlternateNames.Contains(context.Name, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(context.Name, metadata.Title, StringComparison.OrdinalIgnoreCase))
            metadata.AlternateNames.Add(context.Name);
        // The full record must still be this book: Google's search result can name it differently.
        var score = Math.Min(best.Score, Matchers.ScoreBook(full, query));
        return [new ScoredCandidate(metadata, score, "title and author match")];
    }

    private (Volume Volume, int Score) Best(List<(Volume Volume, int Score)> matches, BookQuery query)
    {
        var whole = TextRules.Normalise(query.Title);
        return matches
            .OrderByDescending(m => TextRules.DocTitleForms(m.Volume.Title, m.Volume.Subtitle).Contains(whole))
            .ThenByDescending(m => _language == Matchers.AnyLanguage || (m.Volume.Language?.StartsWith(_language, StringComparison.OrdinalIgnoreCase) ?? false))
            .ThenByDescending(m => Matchers.Richness(m.Volume))
            .ThenByDescending(m => m.Score)
            .First();
    }

    /// <summary>Every edition of the book the search knows: pages are read until one holds none.</summary>
    private async Task<(List<(Volume Volume, int Score)> Matches, List<(Volume Volume, int Score)> Others)> EditionsAsync(BookQuery query, CancellationToken ct)
    {
        var matches = new List<(Volume, int)>();
        var others = new List<(Volume, int)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // The main title first: long subtitles and "Part 2" markers find nothing. Then the whole title.
        foreach (var title in new[] { TextRules.MainTitle(query.Title), query.Title }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var q = $"intitle:\"{title.Replace('"', ' ')}\""
                    + (query.Author is null ? "" : $" inauthor:\"{query.Author.Replace('"', ' ')}\"");
            for (var start = 0; ; )
            {
                var page = await Client.SearchAsync(q, start, ct).ConfigureAwait(false);
                var matched = false;
                foreach (var v in page.Where(v => seen.Add(v.Id)))
                {
                    var score = Matchers.ScoreBook(v, query);
                    if (score >= Matchers.Gate) { matches.Add((v, score)); matched = true; }
                    else if (score > 0) others.Add((v, score));
                }
                if (!matched) break;
                start += page.Count;
            }
            if (matches.Count > 0) break;
        }
        return (matches, others);
    }

    // ── fetch by id ───────────────────────────────────────────────────────────

    public Task<MediaMetadata> GetByIdAsync(string externalId, CancellationToken ct = default) =>
        WithDeadline(token => FetchAsync(externalId, token), ct);

    private async Task<MediaMetadata> FetchAsync(string externalId, CancellationToken ct)
    {
        var reference = GoogleRef.Parse(externalId)
                        ?? throw new ArgumentException($"'{externalId}' is not a Google Books id, address or ISBN.");

        var volumeId = reference.Value;
        if (reference.Kind == GoogleRefKind.Isbn)
            volumeId = (await Client.SearchAsync("isbn:" + reference.Value, 0, ct).ConfigureAwait(false)).FirstOrDefault()?.Id
                       ?? throw new KeyNotFoundException($"Google Books has no book with ISBN {reference.Value}.");

        var volume = await Client.GetVolumeAsync(volumeId, ct).ConfigureAwait(false)
                     ?? throw new KeyNotFoundException($"Google Books has no volume {volumeId}.");

        // The other editions, so that a refresh keeps them (and can fill what this one lacks).
        var editions = new List<Volume>();
        if (volume.Authors.Count > 0)
        {
            var query = new BookQuery(volume.Title, volume.Authors[0], null, _language);
            editions = (await EditionsAsync(query, ct).ConfigureAwait(false)).Matches.Select(m => m.Volume).ToList();
        }
        return MetadataMapper.Map(volume, editions);
    }

    // ── images and health ─────────────────────────────────────────────────────

    public Task<byte[]> GetImageAsync(string url, CancellationToken ct = default) =>
        throw new NotSupportedException("Google Books pictures are loaded by the browser from their own address.");

    public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
    {
        if (_client is null) return false;
        try
        {
            return (await _client.SearchAsync("intitle:dune", 0, ct).ConfigureAwait(false)).Count > 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or PluginAuthException)
        {
            Log.Warning("Google Books health check failed: {Reason}", ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        _http?.Dispose();
        _http = null;
        if (!_clientSupplied) _client = null;
    }
}
