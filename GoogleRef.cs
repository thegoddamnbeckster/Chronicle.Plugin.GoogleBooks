using System.Text.RegularExpressions;

namespace Chronicle.Plugin.GoogleBooks;

internal enum GoogleRefKind { Volume, Isbn }

/// <summary>What a typed or stored id names: a volume id (bare, "googlebooks:" prefixed or in a books.google address) or an ISBN.</summary>
internal sealed partial record GoogleRef(GoogleRefKind Kind, string Value)
{
    public const string Source = "googlebooks";

    /// <summary>The id as Chronicle stores it.</summary>
    public static string External(string volumeId) => $"{Source}:{volumeId}";

    [GeneratedRegex(@"^[A-Za-z0-9_-]{12}$")]
    private static partial Regex VolumeId();

    [GeneratedRegex(@"books\.google\.[a-z.]+/.*?[?&]id=([A-Za-z0-9_-]{12})|google\.[a-z.]+/books/edition/[^/]+/([A-Za-z0-9_-]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    public static GoogleRef? Parse(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith(Source + ":", StringComparison.OrdinalIgnoreCase)) s = s[(Source.Length + 1)..].Trim();

        if (Address().Match(s) is { Success: true } m)
            return new(GoogleRefKind.Volume, m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

        var isbn = s.StartsWith("isbn:", StringComparison.OrdinalIgnoreCase) ? s[5..] : s;
        isbn = isbn.Replace("-", "").Replace(" ", "");
        if (IsIsbn(isbn) && (s.StartsWith("isbn:", StringComparison.OrdinalIgnoreCase) || s.All(c => char.IsDigit(c) || c is '-' or ' ' or 'X' or 'x')))
            return new(GoogleRefKind.Isbn, isbn.ToUpperInvariant());

        return VolumeId().IsMatch(s) ? new(GoogleRefKind.Volume, s) : null;
    }

    private static bool IsIsbn(string s) =>
        (s.Length == 13 && s.All(char.IsDigit))
        || (s.Length == 10 && s[..9].All(char.IsDigit) && (char.IsDigit(s[9]) || s[9] is 'X' or 'x'));
}
