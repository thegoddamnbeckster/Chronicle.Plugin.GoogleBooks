using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Chronicle.Plugin.GoogleBooks;

/// <summary>
/// Title and name comparison, taken from the the source plugin (same rules, so the two sources agree on what one book is).
/// Pure functions, no network.
/// </summary>
internal static partial class TextRules
{
    // ── comparing ─────────────────────────────────────────────────────────────

    /// <summary>Folds accents, lower-cases, and keeps only letters and digits (any script).</summary>
    private static string Fold(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ') sb.Append(' ');
            else if (ch is not ('\'' or '’' or '.')) sb.Append(' ');   // apostrophes and dots join, everything else separates
        }
        return WhitespaceRun().Replace(sb.ToString(), " ").Trim();
    }

    /// <summary>A title reduced for comparison: folded, a leading article dropped, spaces removed.</summary>
    public static string Normalise(string? title)
    {
        var folded = Fold(title);
        foreach (var article in new[] { "the ", "a ", "an " })
            if (folded.StartsWith(article, StringComparison.Ordinal) && folded.Length > article.Length)
            { folded = folded[article.Length..]; break; }
        return folded.Replace(" ", "");
    }

    /// <summary>A person's name reduced for comparison. "Tolkien, J. R. R." equals "J.R.R. Tolkien" equals "JRR Tolkien". An
    /// article is never dropped (the "A" in "A. A. Milne" is an initial).</summary>
    public static string NameKey(string? name)
    {
        var n = (name ?? "").Trim();
        var comma = n.Split(',');
        if (comma.Length == 2 && comma[0].Trim().Length > 0 && comma[1].Trim().Length > 0)
            n = comma[1].Trim() + " " + comma[0].Trim();
        return Fold(n).Replace(" ", "");
    }

    // ── titles ────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"\s*[\(\[](1\d{3}|20\d{2})[\)\]]\s*$")]
    private static partial Regex YearSuffix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    // ", Part 2", " Book Three", "Volume 4", "Vol. 4", " #59", " nº 07", " (Book 3)"
    private static readonly Regex PositionMarker = new(
        @"(\s*[,:;-]?\s*\(?\s*\b(part|book|volume|vol\.?|episode|chapter|no\.?|tome|tomo|livre|libro|band|buch|deel|volumen)\s*(\d+|[ivxlc]+|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)\s*\)?|\s*#\s*\d+(\.\d+)?|\s+n[º°o]\.?\s*\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The book's title in a library name: "Bellwether: (1996) - Bellwether" is "Bellwether", and a trailing "(YYYY)"
    /// is dropped. Folder-scanned names put a label and the year before the title.
    /// </summary>
    public static string LibraryTitle(string? name)
    {
        var m = LabelledYear.Match((name ?? "").Trim());
        return StripYearSuffix(m.Success ? m.Groups["title"].Value : name);
    }

    private static readonly Regex LabelledYear = new(@":\s*\((19|20)\d\d\)\s*-\s+(?<title>\S.*)$", RegexOptions.Compiled);

    /// <summary>The title with a trailing "(YYYY)" removed. The library carries them: "Ubik (1969)".</summary>
    public static string StripYearSuffix(string? title) => YearSuffix().Replace((title ?? "").Trim(), "").Trim();

    /// <summary>
    /// The part of a title worth searching on: no year suffix, nothing after the first ":" or " - ", and no trailing
    /// series-position marker. "A Dance with Dragons, Part 1: Dreams and Dust" becomes "A Dance with Dragons";
    /// "Atomic habits: An Easy &amp; Proven Way to Build Good Habits" becomes "Atomic habits".
    /// </summary>
    public static string MainTitle(string? title)
    {
        var cut = BeforeSubtitle(StripYearSuffix(title));
        if (cut.Length == 0) return cut;
        var stripped = PositionMarker.Replace(cut, "").Trim().TrimEnd(',', ';', '-', ' ');
        return (stripped.Length > 0 ? stripped : cut).Trim();
    }

    private static string BeforeSubtitle(string t)
    {
        var cut = t;
        foreach (var sep in new[] { ":", " - ", " – ", " — " })
        {
            var i = cut.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0) cut = cut[..i];
        }
        return cut;
    }

    private static readonly Regex PositionNumberPattern = new(
        @"(?:\b(?:part|book|volume|vol\.?|episode|chapter|no\.?|tome|tomo|livre|libro|band|buch|deel|volumen)\s*(?<word>\d+|[ivxlc]+|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)|#\s*(?<hash>\d+)|\bn[º°o]\.?\s*(?<no>\d+))\s*\)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] NumberWords =
        ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];

    /// <summary>
    /// The volume or issue number a title names at its end ("Invincible #59" is 59, "Pathos Volume 2" is 2, "Henry VI, Part II"
    /// is 2, "Mage Tank: Book Three" is 3), or null when it names none. Two titles with different numbers are different books
    /// however alike the rest of their titles are.
    /// </summary>
    public static int? PositionNumber(string? title)
    {
        var whole = StripYearSuffix(title);
        var m = PositionNumberPattern.Match(whole);                       // "Mage Tank: Book Three"
        if (!m.Success) m = PositionNumberPattern.Match(BeforeSubtitle(whole));   // "A Dance with Dragons, Part 1: Dreams and Dust"
        if (!m.Success) return null;
        var token = (m.Groups["word"].Success ? m.Groups["word"] : m.Groups["hash"].Success ? m.Groups["hash"] : m.Groups["no"]).Value;

        if (token.All(char.IsDigit)) return token.Length <= 4 ? int.Parse(token) : null;
        var word = Array.IndexOf(NumberWords, token.ToLowerInvariant());
        return word >= 0 ? word + 1 : RomanValue(token);
    }

    private static int? RomanValue(string roman)
    {
        var values = new Dictionary<char, int> { ['i'] = 1, ['v'] = 5, ['x'] = 10, ['l'] = 50, ['c'] = 100 };
        var total = 0;
        for (var i = 0; i < roman.Length; i++)
        {
            var value = values[char.ToLowerInvariant(roman[i])];
            total += i + 1 < roman.Length && value < values[char.ToLowerInvariant(roman[i + 1])] ? -value : value;
        }
        return total > 0 ? total : null;
    }

    /// <summary>
    /// What follows the main title ("Siren Song" in "Flashback: Siren Song"), normalised, without any "(Volume 5)"-style
    /// bracket or position marker; empty when the title has no subtitle.
    /// </summary>
    public static string SubtitleKey(string? title) => Normalise(SubtitleText(title));

    private static string SubtitleText(string? title)
    {
        var t = StripYearSuffix(title);
        foreach (var sep in new[] { ":", " - ", " – ", " — " })
        {
            var i = t.IndexOf(sep, StringComparison.Ordinal);
            if (i <= 0) continue;
            t = t[(i + sep.Length)..];
            t = Bracketed().Replace(t, " ");
            t = PositionMarker.Replace(t, "");
            return t;
        }
        return "";
    }

    /// <summary>True when the library title and the volume both have a subtitle and neither contains the other.</summary>
    public static bool SubtitlesDiffer(string? libraryTitle, string? title, string? subtitle)
    {
        var wanted = SubtitleKey(libraryTitle);
        if (wanted.Length == 0) return false;
        var theirs = new[] { SubtitleKey(title), Normalise(subtitle) }.Where(k => k.Length > 0).ToList();
        return theirs.Count > 0 && !theirs.Any(k => k.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(k, StringComparison.Ordinal));
    }

    /// <summary>The volume number written on the main title itself ("Saga, Vol. 3"), not one in a subtitle ("...: Mistborn, Book 2").</summary>
    public static int? VolumeOfTheTitle(string? title) => PositionNumber(BeforeSubtitle(StripYearSuffix(title)));

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Bracketed();

    /// <summary>The normalised forms a library title answers to: the whole title and its main title.</summary>
    public static HashSet<string> TitleForms(string? title)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        var full = Normalise(StripYearSuffix(title));
        var main = Normalise(MainTitle(title));
        if (full.Length > 0) forms.Add(full);
        if (main.Length > 0) forms.Add(main);
        return forms;
    }

    /// <summary>The normalised forms of an the source title, with its subtitle if it has one.</summary>
    public static HashSet<string> DocTitleForms(string title, string? subtitle)
    {
        var forms = TitleForms(title);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var withSub = Normalise($"{title}: {subtitle}");
            if (withSub.Length > 0) forms.Add(withSub);
        }
        return forms;
    }

    private static readonly Regex Junk = new(
        @"\b(summary|summaries|study guide|workbook|analysis|boxed? set|box set|omnibus|sparknotes|cliffsnotes|trivia|for dummies|reader'?s guide|companion|collection|anthology|selections|criticism|interpretation|\d+\s+books?\s+(set|collection))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True for the kind of work the source files beside a book without being the book: a study guide, a
    /// "Summary of...", a box set, an omnibus, an anthology.</summary>
    public static bool LooksLikeJunk(string? title) => !string.IsNullOrWhiteSpace(title) && Junk.IsMatch(title);

    /// <summary>True when any character is outside basic Latin: such a title is probably a translation, so the preferred
    /// language must not count against a book that is in a different one.</summary>
    public static bool HasNonLatinLetters(string? s) => (s ?? "").Any(c => char.IsLetter(c) && c > 0x24F);

    // ── author names ──────────────────────────────────────────────────────────

    /// <summary>A name tidied for searching: runs of spaces collapsed.</summary>
    public static string TidyName(string? name) => WhitespaceRun().Replace((name ?? "").Trim(), " ");

    /// <summary>The first four-digit year in a free-text date ("16 June 1972", "1628"), or null.</summary>
    public static int? YearOf(string? date)
    {
        // "1900s" is a decade, not a year.
        var m = Regex.Match(date ?? "", @"(?<!\d)(\d{4})(?![\ds])");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    // ── descriptions and biographies ──────────────────────────────────────────

    [GeneratedRegex(@"<br\s*/?>|</p>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTag();

    /// <summary>Google's descriptions carry HTML. The words and paragraphs are kept; only the markup is dropped.</summary>
    public static string? CleanHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Replace("\r\n", "\n").Replace('\r', '\n');
        t = LineBreakTag().Replace(t, "\n");
        t = AnyTag().Replace(t, "");
        t = WebUtility.HtmlDecode(t);
        t = Regex.Replace(t, @"[ \t]+\n", "\n");
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        t = Regex.Replace(t, @"[ \t]{2,}", " ").Trim();
        return t.Length == 0 ? null : t;
    }
}
