using System.Net;
using System.Text.Json;
using Chronicle.Plugin.GoogleBooks;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using static Chronicle.Plugin.GoogleBooks.Tests.FakeGoogle;

namespace Chronicle.Plugin.GoogleBooks.Tests;

public class ProviderTests
{
    private static GoogleBooksMetadataProvider Provider(FakeGoogle fake) => new(fake.Client());

    private static MediaSearchContext Book(string title, string author) =>
        new(title, HierarchyLevel: 2, GrandparentName: author, MediaTypeName: "books", IsRealHierarchyPosition: true);

    [Fact]
    public async Task ARealAnswer_Matches_AndTheFullRecordIsFetched()
    {
        var fake = new FakeGoogle(r =>
        {
            var url = r.RequestUri!.ToString();
            if (url.Contains("/volumes?")) return url.Contains("startIndex=0") ? FromFixture("search_leviathan") : Json(FakeGoogle.Empty);
            return FromFixture("volume_leviathan");
        });
        var found = await Provider(fake).SearchAsync(Book("Leviathan Wakes", "James S. A. Corey"));

        var best = Assert.Single(found);
        Assert.True(best.Score >= 50);
        Assert.StartsWith("googlebooks:", best.Metadata.ExternalId);
        Assert.False(string.IsNullOrEmpty(best.Metadata.Overview));
        Assert.StartsWith("https://", best.Metadata.PosterUrl);
        Assert.DoesNotContain("edge=curl", best.Metadata.PosterUrl);
        Assert.Contains(fake.Requests, r => !r.RequestUri!.Query.Contains("q="));   // the single-volume request
    }

    [Fact]
    public void ARealFullRecord_GivesTheLargestCover_GenresAndEverythingRaw()
    {
        using var doc = JsonDocument.Parse(Fixture("volume_dune"));
        var metadata = MetadataMapper.Map(Volume.From(doc.RootElement)!, []);

        Assert.Contains("zoom=6", metadata.PosterUrl);   // extraLarge
        Assert.Contains("Science Fiction", metadata.Genres);
        Assert.DoesNotContain("General", metadata.Genres);
        Assert.DoesNotContain("<", metadata.Overview);
        Assert.Contains(metadata.Cast, c => c.Name == "Frank Herbert" && c.Role == "Author");
        var extra = metadata.ExtendedData!.Value;
        Assert.True(extra.GetProperty("raw").TryGetProperty("accessInfo", out _));
        Assert.Equal(5, extra.GetProperty("ratings")[0].GetProperty("scale").GetInt32());
    }

    [Theory]
    [InlineData("Dune Messiah", "Frank Herbert")]     // another book
    [InlineData("Dune", "Brian Herbert")]             // another author
    public async Task AnotherBookOrAuthor_IsNeverTakenAutomatically(string title, string author)
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"));
        var found = await Provider(fake).SearchAsync(Book(title, author));
        Assert.All(found, c => Assert.True(c.Score < 50));
    }

    [Fact]
    public async Task ABookWithNoAuthorKnown_IsNotTakenAutomatically()
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"));
        var found = await Provider(fake).SearchAsync(new("Dune", HierarchyLevel: 2, MediaTypeName: "books", IsRealHierarchyPosition: true));
        Assert.All(found, c => Assert.True(c.Score < 50));
    }

    [Fact]
    public async Task TheRichestEditionInTheLanguage_Wins_AndKeepsTheOthers()
    {
        var fake = Library(
            Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert", ""","publishedDate":"1965" """),
            Volume("bbbbbbbbbbbb", "Dune", "Frank Herbert", ""","publishedDate":"2019","description":"Spice." """),
            """{"id":"cccccccccccc","volumeInfo":{"title":"Dune","authors":["Frank Herbert"],"language":"fr","description":"Epice.","pageCount":500}}""");
        var best = (await Provider(fake).SearchAsync(Book("Dune", "Frank Herbert")))[0].Metadata;

        Assert.Equal("googlebooks:bbbbbbbbbbbb", best.ExternalId);
        Assert.Equal(1965, best.Year);   // the earliest edition's year
        Assert.Equal(2, best.ExtendedData!.Value.GetProperty("editions").GetArrayLength());
    }

    [Theory]
    [InlineData(0, null)]   // an author
    [InlineData(1, 3)]      // a series with books under it
    public async Task AuthorsAndSeries_CostNoRequest(int level, int? children)
    {
        var fake = Library();
        var found = await Provider(fake).SearchAsync(new("Frank Herbert", HierarchyLevel: level, ChildCount: children,
            MediaTypeName: "books", IsRealHierarchyPosition: true));
        Assert.Empty(found);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task AnotherMediaType_CostsNoRequest()
    {
        var fake = Library();
        Assert.Empty(await Provider(fake).SearchAsync(new("Dune", MediaTypeName: "movies")));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ATypedSearch_ListsOneRowPerBook()
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"), Volume("bbbbbbbbbbbb", "Dune", "Frank Herbert"),
            Volume("cccccccccccc", "Dune Messiah", "Frank Herbert"));
        var found = await Provider(fake).SearchAsync(new("Dune", MediaTypeName: "books"));
        Assert.Equal(2, found.Count);
        Assert.Equal("Dune", found[0].Metadata.Title);
    }

    [Fact]
    public async Task ATypedSearch_ShowsNothing_WhenTheServiceFails()
    {
        var fake = new FakeGoogle(_ => Json("{}", HttpStatusCode.ServiceUnavailable));
        Assert.Empty(await Provider(fake).SearchAsync(new("Dune", MediaTypeName: "books")));
    }

    [Fact]
    public async Task AnItemLookup_ThatFails_IsNotReportedAsNothingFound()
    {
        var fake = new FakeGoogle(_ => Json("{}", HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Provider(fake).SearchAsync(Book("Dune", "Frank Herbert")));
    }

    [Theory]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("googlebooks:aaaaaaaaaaaa")]
    [InlineData("https://books.google.com/books?id=aaaaaaaaaaaa&hl=en")]
    [InlineData("https://www.google.com/books/edition/Dune/aaaaaaaaaaaa?hl=en")]
    public async Task EveryFormOfAnId_Fetches(string id)
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"));
        Assert.Equal("googlebooks:aaaaaaaaaaaa", (await Provider(fake).GetByIdAsync(id)).ExternalId);
    }

    [Theory]
    [InlineData("9780441013593")]
    [InlineData("isbn:978-0-441-01359-3")]
    [InlineData("0441013597")]
    public async Task AnIsbn_Fetches(string id)
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"));
        Assert.Equal("googlebooks:aaaaaaaaaaaa", (await Provider(fake).GetByIdAsync(id)).ExternalId);
        Assert.Contains("isbn%3A", fake.Requests[0].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task AnUnknownId_IsSaidTheWayChronicleActsOn()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Provider(Library()).GetByIdAsync("zzzzzzzzzzzz"));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider(Library()).GetByIdAsync("nonsense"));
    }

    [Fact]
    public async Task WithNoKey_AnItemLookupAsksForOne_AndASearchShowsNothing()
    {
        var provider = new GoogleBooksMetadataProvider();
        provider.Configure(new Dictionary<string, string>());
        Assert.Empty(await provider.SearchAsync(new("Dune", MediaTypeName: "books")));
        await Assert.ThrowsAsync<PluginAuthException>(() => provider.SearchAsync(Book("Dune", "Frank Herbert")));
        Assert.False(await provider.HealthCheckAsync());
    }
}

public class ContractTests
{
    private static readonly GoogleBooksMetadataProvider Provider = new();

    [Fact]
    public void Manifest_AgreesWithTheCode()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.json")));
        var root = manifest.RootElement;
        Assert.Equal(Provider.PluginId, root.GetProperty("plugin_id").GetString());
        Assert.Equal(Provider.Version, root.GetProperty("version").GetString());
        Assert.Equal(typeof(GoogleBooksMetadataProvider).FullName, root.GetProperty("entry_type").GetString());
    }

    [Fact]
    public void Settings_AreDescribed_SecretsHidden_AndDefaultsRead()
    {
        var settings = Provider.GetSettingsSchema().Settings;
        Assert.All(settings, s => Assert.False(string.IsNullOrWhiteSpace(s.Description)));
        Assert.Equal(SettingType.Password, settings.Single(s => s.Key == "api_key").Type);
        var provider = new GoogleBooksMetadataProvider();
        provider.Configure(settings.Where(s => s.DefaultValue is not null).ToDictionary(s => s.Key, s => s.DefaultValue!));
        Assert.Equal("en", provider.PreferredLanguage);
    }

    [Fact]
    public void Types_HaveNoAuthorRows_AndOnlyCanonicalFields()
    {
        string[] canonical = ["title", "overview", "year", "poster_url", "genres", "tags", "cast", "rating"];
        foreach (var type in Provider.GetSupportedMediaTypes())
        {
            Assert.Empty(type.LevelFields![0]);
            Assert.All(type.LevelFields[2], f => Assert.Contains(f, canonical));
        }
    }
}
