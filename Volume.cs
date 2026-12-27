using System.Text.Json;

namespace Chronicle.Plugin.GoogleBooks;

/// <summary>
/// One volume (an edition) as Google answered it. Read tolerantly: a missing or oddly typed property is simply absent, never
/// an exception, and the whole record is kept in <see cref="Raw"/> so nothing is lost.
/// </summary>
internal sealed record Volume(string Id, JsonElement Raw)
{
    private JsonElement? Info => Prop(Raw, "volumeInfo");

    public string Title => Text(Info, "title") ?? "";
    public string? Subtitle => Text(Info, "subtitle");
    public string? Description => Text(Info, "description");
    public string? Publisher => Text(Info, "publisher");
    public string? PublishedDate => Text(Info, "publishedDate");
    public string? Language => Text(Info, "language");
    public string? InfoLink => Text(Info, "infoLink");
    public int? PageCount => Number(Info, "pageCount") is { } n and > 0 ? (int)n : null;
    public double? AverageRating => Number(Info, "averageRating") is { } n and > 0 ? n : null;
    public int? RatingsCount => Number(Info, "ratingsCount") is { } n and > 0 ? (int)n : null;
    public List<string> Authors => Strings(Prop(Info, "authors"));
    public List<string> Categories => Strings(Prop(Info, "categories"));

    public List<(string Type, string Id)> Identifiers =>
        Prop(Info, "industryIdentifiers") is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray().Select(e => (Text(e, "type") ?? "", Text(e, "identifier") ?? "")).Where(p => p.Item2.Length > 0).ToList()
            : [];

    private static readonly string[] Sizes = ["extraLarge", "large", "medium", "small", "thumbnail", "smallThumbnail"];

    /// <summary>The largest picture this record names, or null.</summary>
    public string? Cover => Sizes.Select(s => ImageUrl(s)).FirstOrDefault(u => u is not null);

    public string? Thumbnail => ImageUrl("thumbnail") ?? ImageUrl("smallThumbnail");

    /// <summary>Google hands out http addresses and a drawn-on page curl; the same picture is served over https without it.</summary>
    private string? ImageUrl(string size)
    {
        if (Text(Prop(Info, "imageLinks"), size) is not { Length: > 0 } url) return null;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[7..];
        return url.Replace("&edge=curl", "");
    }

    public static Volume? From(JsonElement element) =>
        Text(element, "id") is { Length: > 0 } id ? new Volume(id, element.Clone()) : null;

    private static JsonElement? Prop(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null;

    private static string? Text(JsonElement? e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static double? Number(JsonElement? e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    private static List<string> Strings(JsonElement? e) =>
        e is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(s => s.Length > 0).ToList()
            : [];
}
