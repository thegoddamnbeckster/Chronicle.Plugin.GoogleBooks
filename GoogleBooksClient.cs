using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chronicle.Plugins;
using Serilog;

namespace Chronicle.Plugin.GoogleBooks;

/// <summary>What is remembered about a key between calls and between instances: a refusal, a quota hold, the pace.</summary>
internal sealed class KeyState
{
    public DateTimeOffset RefusedUntil;
    public string Refusal = "";
    public DateTimeOffset HeldUntil;
    public DateTimeOffset LastRequest = DateTimeOffset.MinValue;
    public readonly SemaphoreSlim Gate = new(1, 1);
    public long Successes;
    public readonly ConcurrentDictionary<string, (int Count, long SuccessesThen)> Failures = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, KeyState> All = new(StringComparer.Ordinal);

    public static KeyState For(string apiKey) =>
        All.GetOrAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey))), _ => new KeyState());
}

/// <summary>
/// The Google Books API. The key travels in a header, never in an address. How failures reach Chronicle: a refused key is a
/// <see cref="PluginAuthException"/> (one request, then none for 15 minutes); a used-up quota, a rate limit, a server error, a
/// timeout or a page that is not JSON is an <see cref="HttpRequestException"/> that pauses the item without spending a retry;
/// only a real "no such volume" comes back as null. Google answers 503, not 404, for an id it does not have, so an id that
/// keeps failing while other requests succeed is given up as <see cref="InvalidDataException"/>.
/// </summary>
internal sealed class GoogleBooksClient(HttpClient http, string apiKey, ILogger log, KeyState? state = null,
    Func<DateTimeOffset>? clock = null, TimeSpan? interval = null)
{
    public const string BaseUrl = "https://www.googleapis.com/books/v1/";
    public const int PageSize = 40;
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RefusalLasts = TimeSpan.FromMinutes(15);
    private const string PluginId = "chronicle.plugin.googlebooks";

    private readonly KeyState _state = state ?? KeyState.For(apiKey);
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly TimeSpan _interval = interval ?? DefaultInterval;

    public async Task<List<Volume>> SearchAsync(string query, int startIndex, CancellationToken ct)
    {
        var json = await GetAsync($"volumes?q={Uri.EscapeDataString(query)}&startIndex={startIndex}&maxResults={PageSize}", ct).ConfigureAwait(false);
        if (json is not { } root || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        return items.EnumerateArray().Select(Volume.From).OfType<Volume>().ToList();
    }

    public async Task<Volume?> GetVolumeAsync(string volumeId, CancellationToken ct)
    {
        try
        {
            var json = await GetAsync($"volumes/{Uri.EscapeDataString(volumeId)}", ct).ConfigureAwait(false);
            _state.Failures.TryRemove(volumeId, out _);
            return json is { } root ? Volume.From(root) : null;
        }
        catch (ServerErrorException ex)
        {
            var now = Interlocked.Read(ref _state.Successes);
            var (count, then) = _state.Failures.AddOrUpdate(volumeId, (1, now), (_, v) => (v.Count + 1, v.SuccessesThen));
            if (count >= 3 && now > then)
                throw new InvalidDataException($"Google Books keeps failing on volume {volumeId} while answering other requests; it may no longer exist.", ex);
            throw;
        }
    }

    private async Task<JsonElement?> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        ThrowIfRefusedOrHeld();
        using var response = await SendAsync(pathAndQuery, ct).ConfigureAwait(false);
        var body = await ReadAsync(response, ct).ConfigureAwait(false);
        var status = response.StatusCode;

        if (status == HttpStatusCode.NotFound) return null;

        if (response.IsSuccessStatusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                Interlocked.Increment(ref _state.Successes);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // A block page answers 200 with HTML. Never tried to pass: hold every caller and say so.
                throw Hold(TimeSpan.FromMinutes(5), "Google Books answered with something that is not data (it may be a block page)", HttpStatusCode.TooManyRequests);
            }
        }

        if (status == HttpStatusCode.TooManyRequests || (status == HttpStatusCode.Forbidden && Mentions(body, "LimitExceeded", "quotaExceeded", "RATE_LIMIT_EXCEEDED")))
        {
            var daily = Mentions(body, "dailyLimitExceeded", "per day", "PerDay");
            var wait = daily ? UntilQuotaResets(_now()) : response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            throw Hold(wait, daily ? "Google Books' daily quota for your API key is used up" : "Google Books is rate limiting requests", HttpStatusCode.TooManyRequests);
        }

        if (status == HttpStatusCode.Unauthorized
            || (status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
                && Mentions(body, "API_KEY", "keyInvalid", "keyExpired", "accessNotConfigured", "SERVICE_DISABLED", "API key not valid", "API key expired")))
        {
            _state.Refusal = "Google Books refused the API key. Check the key in the plugin's settings, and that the Books API is enabled "
                             + "for its Google Cloud project. Then reset this plugin's Authentication Failed items on the Enrichment page.";
            _state.RefusedUntil = _now() + RefusalLasts;
            log.Warning("Google Books refused the API key (HTTP {Status})", (int)status);
            throw new PluginAuthException(PluginId, _state.Refusal);
        }

        if ((int)status >= 500) throw new ServerErrorException($"Google Books had a problem (HTTP {(int)status}); try again later.");

        // Anything else is a request it would not take: never read as "no such book".
        throw new HttpRequestException($"Google Books would not take the request (HTTP {(int)status}).");
    }

    private void ThrowIfRefusedOrHeld()
    {
        if (_now() < _state.RefusedUntil) throw new PluginAuthException(PluginId, _state.Refusal);
        var held = _state.HeldUntil - _now();
        if (held > TimeSpan.Zero)
            throw new HttpRequestException($"Google Books is paused for about {Math.Ceiling(held.TotalMinutes):0} more minutes.", null, HttpStatusCode.TooManyRequests)
                { Data = { ["RetryAfter"] = held } };
    }

    private HttpRequestException Hold(TimeSpan wait, string why, HttpStatusCode status)
    {
        _state.HeldUntil = _now() + wait;
        log.Warning("{Why}; pausing for {Minutes} minutes", why, Math.Ceiling(wait.TotalMinutes));
        return new HttpRequestException($"{why}; it is paused for about {Math.Ceiling(wait.TotalMinutes):0} minutes.", null, status)
            { Data = { ["RetryAfter"] = wait } };
    }

    /// <summary>Google resets the daily quota at midnight Pacific time.</summary>
    internal static TimeSpan UntilQuotaResets(DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var midnight = local.Date.AddDays(1);
        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)) - now + TimeSpan.FromMinutes(1);
    }

    private static bool Mentions(string body, params string[] words) => words.Any(w => body.Contains(w, StringComparison.OrdinalIgnoreCase));

    private async Task<HttpResponseMessage> SendAsync(string pathAndQuery, CancellationToken ct)
    {
        await _state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _interval - (_now() - _state.LastRequest);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pathAndQuery);
            request.Headers.Add("X-goog-api-key", apiKey);
            try { return await http.SendAsync(request, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException("Google Books did not answer in time.");
            }
            finally { _state.LastRequest = _now(); }
        }
        finally { _state.Gate.Release(); }
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("Google Books did not finish answering in time.");
        }
    }
}

/// <summary>A 5xx: a pause for Chronicle (no status code, so no retry is spent).</summary>
internal sealed class ServerErrorException(string message) : HttpRequestException(message);
