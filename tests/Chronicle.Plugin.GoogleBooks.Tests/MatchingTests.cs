using Chronicle.Plugin.GoogleBooks;
using Chronicle.Plugins.Models;
using static Chronicle.Plugin.GoogleBooks.Tests.FakeGoogle;

namespace Chronicle.Plugin.GoogleBooks.Tests;

/// <summary>Cases from running the plugin over a real library on 2026-12-26.</summary>
public class MatchingTests
{
    private static int Score(string library, string title, string? subtitle = null)
    {
        var sub = subtitle is null ? "" : ",\"subtitle\":\"" + subtitle + "\"";
        using var doc = System.Text.Json.JsonDocument.Parse(Volume("aaaaaaaaaaaa", title, "An Author", sub));
        return Matchers.ScoreBook(global::Chronicle.Plugin.GoogleBooks.Volume.From(doc.RootElement)!,
            new BookQuery(library, "An Author", null, "en"));
    }

    [Theory]
    // A collection is not one of the books in it.
    [InlineData("Sherlock Holmes: Une étude en rouge - Le signe des quatre - Le chien de Baskerville", "Sherlock Holmes - Le Chien Des Baskerville", null)]
    // A numbered volume is not a book that happens to share the name before the number.
    [InlineData("Sherlock Holmes, Vol. 2", "Sherlock Holmes", "The Sign of the Four")]
    [InlineData("Saga, Vol. 3", "Saga", null)]
    public void NotTheSameBook(string library, string title, string? subtitle) => Assert.True(Score(library, title, subtitle) < 50);

    [Theory]
    [InlineData("The Well of Ascension: Mistborn, Book 2", "The Well of Ascension", null)]
    [InlineData("The Old Guard, Book 1: Opening Fire (2017)", "The Old Guard Book One: Opening Fire", null)]
    [InlineData("Invincible #70.5 - Invincible Returns", "Invincible #70.5", null)]
    [InlineData("Saga nº 09", "Saga Vol. 9", null)]
    [InlineData("Saga, Vol. 3", "Saga", "Volume 3")]
    [InlineData("Spirit Blade: An urban fantasy adventure", "Spirit Blade", null)]
    [InlineData("Atomic habits", "Atomic Habits", "An Easy and Proven Way")]
    public void TheSameBook(string library, string title, string? subtitle) => Assert.True(Score(library, title, subtitle) >= 50);

    [Fact]
    public void ADescriptionInAnotherLanguage_DoesNotFillTheChosenEdition()
    {
        using var en = System.Text.Json.JsonDocument.Parse(Volume("aaaaaaaaaaaa", "Dune", "Frank Herbert"));
        using var de = System.Text.Json.JsonDocument.Parse("""{"id":"bbbbbbbbbbbb","volumeInfo":{"title":"Dune","language":"de","description":"Wüste."}}""");
        var metadata = MetadataMapper.Map(global::Chronicle.Plugin.GoogleBooks.Volume.From(en.RootElement)!,
            [global::Chronicle.Plugin.GoogleBooks.Volume.From(de.RootElement)!]);
        Assert.Null(metadata.Overview);
    }

    [Fact]
    public async Task AFullRecordWithAnotherTitle_IsNotTakenAutomatically()
    {
        // Google's search result and its full record can name the volume differently.
        var fake = new FakeGoogle(r => r.RequestUri!.ToString().Contains("/volumes?")
            ? Json(r.RequestUri.ToString().Contains("startIndex=0") ? Items(Volume("aaaaaaaaaaaa", "Sherlock Holmes", "Arthur Conan Doyle")) : FakeGoogle.Empty)
            : Json(Volume("aaaaaaaaaaaa", "Five Other Novels", "Arthur Conan Doyle")));
        var found = await new GoogleBooksMetadataProvider(fake.Client()).SearchAsync(new("Sherlock Holmes", HierarchyLevel: 2,
            GrandparentName: "Arthur Conan Doyle", MediaTypeName: "books", IsRealHierarchyPosition: true));
        Assert.All(found, c => Assert.True(c.Score < 50));
    }

    [Fact]
    public async Task ASeries_WithBooksUnderIt_IsNotLookedUp()
    {
        // Chronicle names the children but sends no child count. "Laundry Files" was matched to a role-playing book.
        var fake = Library(Volume("aaaaaaaaaaaa", "Laundry Files", "Charles Stross"));
        var found = await new GoogleBooksMetadataProvider(fake.Client()).SearchAsync(new("Laundry Files", ParentName: "Charles Stross",
            HierarchyLevel: 1, ChildNames: ["Overtime"], MediaTypeName: "audiobooks", IsRealHierarchyPosition: true));
        Assert.Empty(found);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ATitleWithTheYearInTheMiddle_IsSearchedByItsName()
    {
        const string library = "Bellwether: (1996) - Bellwether";
        var fake = Library(Volume("aaaaaaaaaaaa", "Bellwether", "Connie Willis", ",\"subtitle\":\"A Novel\""));
        var found = await new GoogleBooksMetadataProvider(fake.Client()).SearchAsync(new(library, ParentName: "Connie Willis",
            HierarchyLevel: 1, MediaTypeName: "audiobooks", IsRealHierarchyPosition: true));
        Assert.True(found[0].Score >= 50);
        // Chronicle checks the result against the item's own name.
        Assert.Contains(library, found[0].Metadata.AlternateNames);
    }

    [Fact]
    public async Task ATypedTitle_PutsTheExactTitleFirst()
    {
        var fake = Library(Volume("aaaaaaaaaaaa", "A Game of Thrones: The Graphic Novel", "George R. R. Martin"),
            Volume("bbbbbbbbbbbb", "A Game of Thrones", "George R. R. Martin"));
        var found = await new GoogleBooksMetadataProvider(fake.Client()).SearchAsync(new("A Game of Thrones", MediaTypeName: "books"));
        Assert.Equal("A Game of Thrones", found[0].Metadata.Title);
    }
}
