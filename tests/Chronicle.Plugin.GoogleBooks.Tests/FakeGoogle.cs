using System.Net;
using System.Text;
using Chronicle.Plugin.GoogleBooks;
using Serilog.Core;

namespace Chronicle.Plugin.GoogleBooks.Tests;

/// <summary>Answers requests from a function and remembers what was asked.</summary>
internal sealed class FakeGoogle(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    public DateTimeOffset Now = new(2026, 12, 26, 20, 0, 0, TimeSpan.Zero);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(answer(request));
    }

    public GoogleBooksClient Client(KeyState? state = null, string key = "test-key-SECRET") =>
        new(new HttpClient(this), key, Logger.None, state ?? new KeyState(), () => Now, TimeSpan.Zero);

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));

    public static HttpResponseMessage FromFixture(string name, HttpStatusCode status = HttpStatusCode.OK) => Json(Fixture(name), status);

    public const string Empty = """{"kind":"books#volumes","totalItems":0}""";

    public static string Volume(string id, string title, string author, string extra = "") =>
        "{\"id\":\"" + id + "\",\"volumeInfo\":{\"title\":\"" + title + "\",\"authors\":[\"" + author + "\"],\"language\":\"en\"" + extra + "}}";

    public static string Items(params string[] volumes) => $$"""{"totalItems":{{volumes.Length}},"items":[{{string.Join(",", volumes)}}]}""";

    /// <summary>A search answers one page of items; a volume request answers that item.</summary>
    public static FakeGoogle Library(params string[] volumes) => new(request =>
    {
        var url = request.RequestUri!.ToString();
        if (url.Contains("/volumes?")) return Json(url.Contains("startIndex=0") ? Items(volumes) : Empty);
        var id = url[(url.LastIndexOf('/') + 1)..];
        var hit = volumes.FirstOrDefault(v => v.StartsWith("{\"id\":\"" + id + "\"", StringComparison.Ordinal));
        return hit is null ? Json("{}", HttpStatusCode.NotFound) : Json(hit);
    });
}
