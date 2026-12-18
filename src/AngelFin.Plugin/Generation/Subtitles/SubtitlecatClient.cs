using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>A subtitlecat.com search result.</summary>
public sealed record SubtitlecatResult(
    string Id,
    string Name,
    string Url,
    string? SourceLang = null,
    int? LangCount = null);

/// <summary>One available language on a subtitlecat detail page.</summary>
public sealed record SubtitlecatLanguage(
    string Lang,
    string LangCode,
    string Url,
    bool IsSource);

/// <summary>Transport abstraction over subtitlecat.com so tests never depend on live HTTP.</summary>
public interface ISubtitlecatClient
{
    /// <summary>Search subtitlecat.com for subtitles matching a movie title.</summary>
    Task<IReadOnlyList<SubtitlecatResult>> SearchAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>Get all available languages and their download URLs from a subtitle detail page.</summary>
    Task<IReadOnlyList<SubtitlecatLanguage>> GetLanguagesAsync(string detailUrl, CancellationToken cancellationToken = default);

    /// <summary>Download an .srt file from a direct URL. Returns null unless the body looks like SRT.</summary>
    Task<string?> DownloadSrtAsync(string url, CancellationToken cancellationToken = default);
}

/// <summary>
/// HttpClient-based subtitlecat.com client, port of the legacy TypeScript subtitlecat module.
/// Detail-page paths are percent-encoded before request (spec §6.3); encoding is idempotent so
/// hrefs that subtitlecat already percent-encodes (%20, %5B, %5D) are not double-encoded (%2520).
/// </summary>
public sealed partial class SubtitlecatClient : ISubtitlecatClient
{
    public const string BaseUrl = "https://subtitlecat.com";

    private const string HtmlAccept = "text/html,application/xhtml+xml";

    private static readonly string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _downloadTimeout;
    private readonly Action<string>? _log;

    public SubtitlecatClient(
        HttpClient http,
        SubtitleAcquisitionOptions? options = null,
        Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        var opts = options ?? new SubtitleAcquisitionOptions();
        _requestTimeout = opts.SubtitlecatRequestTimeout;
        _downloadTimeout = opts.SubtitlecatDownloadTimeout;
        _log = log;
    }

    // Language matching: maps various codes/names to a canonical form (exact legacy alias table).
    private static readonly Dictionary<string, string> LangAliases = new()
    {
        ["en"] = "english", ["eng"] = "english", ["english"] = "english",
        ["es"] = "spanish", ["esp"] = "spanish", ["spanish"] = "spanish",
        ["es-419"] = "spanish", ["es-mx"] = "spanish",
        ["pt"] = "portuguese", ["por"] = "portuguese", ["portuguese"] = "portuguese",
        ["fr"] = "french", ["fra"] = "french", ["fre"] = "french", ["french"] = "french",
        ["de"] = "german", ["deu"] = "german", ["ger"] = "german", ["german"] = "german",
        ["it"] = "italian", ["ita"] = "italian", ["italian"] = "italian",
        ["ja"] = "japanese", ["jpn"] = "japanese", ["japanese"] = "japanese",
        ["ko"] = "korean", ["kor"] = "korean", ["korean"] = "korean",
        ["zh"] = "chinese", ["zho"] = "chinese", ["chi"] = "chinese", ["chinese"] = "chinese",
        ["ru"] = "russian", ["rus"] = "russian", ["russian"] = "russian",
        ["ar"] = "arabic", ["ara"] = "arabic", ["arabic"] = "arabic",
        ["hi"] = "hindi", ["hin"] = "hindi", ["hindi"] = "hindi",
        ["tl"] = "filipino", ["fil"] = "filipino", ["filipino"] = "filipino",
        ["ro"] = "romanian", ["ron"] = "romanian", ["rum"] = "romanian", ["romanian"] = "romanian",
        ["nl"] = "dutch", ["nld"] = "dutch", ["dutch"] = "dutch",
        ["sv"] = "swedish", ["swe"] = "swedish", ["swedish"] = "swedish",
        ["no"] = "norwegian", ["nor"] = "norwegian", ["norwegian"] = "norwegian",
        ["da"] = "danish", ["dan"] = "danish", ["danish"] = "danish",
        ["fi"] = "finnish", ["fin"] = "finnish", ["finnish"] = "finnish",
        ["pl"] = "polish", ["pol"] = "polish", ["polish"] = "polish",
        ["tr"] = "turkish", ["tur"] = "turkish", ["turkish"] = "turkish",
        ["th"] = "thai", ["tha"] = "thai", ["thai"] = "thai",
        ["vi"] = "vietnamese", ["vie"] = "vietnamese", ["vietnamese"] = "vietnamese",
        ["id"] = "indonesian", ["ind"] = "indonesian", ["indonesian"] = "indonesian",
        ["ms"] = "malay", ["msa"] = "malay", ["malay"] = "malay",
        ["hu"] = "hungarian", ["hun"] = "hungarian", ["hungarian"] = "hungarian",
        ["cs"] = "czech", ["ces"] = "czech", ["cze"] = "czech", ["czech"] = "czech",
        ["el"] = "greek", ["ell"] = "greek", ["gre"] = "greek", ["greek"] = "greek",
        ["he"] = "hebrew", ["heb"] = "hebrew", ["hebrew"] = "hebrew",
        ["uk"] = "ukrainian", ["ukr"] = "ukrainian", ["ukrainian"] = "ukrainian",
    };

    public static string NormalizeLang(string raw)
    {
        var key = raw.Trim().ToLowerInvariant();
        return LangAliases.TryGetValue(key, out var canonical) ? canonical : key;
    }

    public static bool LangMatches(string raw, string target) =>
        string.Equals(NormalizeLang(raw), NormalizeLang(target), StringComparison.Ordinal);

    [GeneratedRegex(@"subs/(\d+)/")]
    private static partial Regex SubsId();

    [GeneratedRegex(@"translated from\s+(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex TranslatedFrom();

    [GeneratedRegex(@"(\d+)\s+language", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageCount();

    [GeneratedRegex(@"<a[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"<a\b([^>]*?)\bhref=""([^""]+)""([^>]*)>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DetailAnchor();

    [GeneratedRegex(@"(?:^|\s)id\s*=\s*""download_([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex DownloadAnchorId();

    [GeneratedRegex(@"-([A-Za-z]{2,3}(?:-[A-Za-z0-9]+)?)\.srt$", RegexOptions.IgnoreCase)]
    private static partial Regex UrlLangCode();

    [GeneratedRegex(@"(?:^|\s)class\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ClassAttr();

    [GeneratedRegex(@"(?:^|\s)alt\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex AltAttr();

    [GeneratedRegex(@"<img\b([^>]*)>", RegexOptions.IgnoreCase)]
    private static partial Regex ImgTag();

    [GeneratedRegex(@"<span[^>]*>([^<]*)</span>", RegexOptions.IgnoreCase)]
    private static partial Regex SpanText();

    [GeneratedRegex(@"translate_from_server_folder\(\s*['""]([^'""]*)['""]\s*,\s*['""]([^'""]+)['""]\s*,\s*['""]([^'""]+)['""]\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex TranslateFromServerFolder();

    /// <summary>
    /// Builds the full detail-page URL from a search-result or download href, percent-encoding
    /// each path segment. Encoding is idempotent: subtitlecat search-result hrefs are already
    /// percent-encoded (e.g. <c>%20</c>, <c>%5B</c>), while detail-page .srt hrefs carry raw
    /// spaces/parens — per segment the value is unescaped first (best-effort) then escaped, so
    /// already-encoded input round-trips unchanged and raw input is encoded exactly once.
    /// </summary>
    public static string BuildDetailUrl(string href)
    {
        var path = href;
        if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(path);
            path = uri.PathAndQuery;
        }

        path = path.TrimStart('/');

        var query = string.Empty;
        var qIndex = path.IndexOf('?');
        if (qIndex >= 0)
        {
            query = path[qIndex..];
            path = path[..qIndex];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var encoded = string.Join("/", segments.Select(EncodePathSegment));
        return $"{BaseUrl}/{encoded}{query}";
    }

    private static string EncodePathSegment(string segment)
    {
        string decoded;
        try
        {
            // Cancels an existing percent-encoding (%20 -> space, %5B -> '[') so the
            // subsequent escape never turns it into %2520/%255B. Invalid escapes are
            // left as-is by Uri.UnescapeDataString, so a literal '%' still becomes %25.
            decoded = Uri.UnescapeDataString(segment);
        }
        catch (Exception)
        {
            decoded = segment;
        }

        return Uri.EscapeDataString(decoded);
    }

    public async Task<IReadOnlyList<SubtitlecatResult>> SearchAsync(string title, CancellationToken cancellationToken = default)
    {
        try
        {
            var searchUrl = $"{BaseUrl}/index.php?search={Uri.EscapeDataString(title)}&show=20";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_requestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Accept.ParseAdd(HtmlAccept);

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var html = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseSearchResults(html);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[subtitlecat] Search failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>HTML parsing for search results: anchors to subs/{id}/..., row metadata, dedupe by id.</summary>
    public static IReadOnlyList<SubtitlecatResult> ParseSearchResults(string html)
    {
        var results = new List<SubtitlecatResult>();
        var seen = new HashSet<string>();

        foreach (var row in SplitRows(html))
        {
            foreach (var match in Anchor().Matches(row))
            {
                if (match is not Match m)
                {
                    continue;
                }

                var href = m.Groups[1].Value;
                var idMatch = SubsId().Match(href);
                if (!idMatch.Success)
                {
                    continue;
                }

                var id = idMatch.Groups[1].Value;
                if (!seen.Add(id))
                {
                    continue;
                }

                var name = StripTags(m.Groups[2].Value).Trim();
                if (name.Length < 3)
                {
                    continue;
                }

                // Row format: "name (translated from English)  SIZE91 KB  8 downloads  8 languages"
                var sourceMatch = TranslatedFrom().Match(row);
                var sourceLang = sourceMatch.Success ? sourceMatch.Groups[1].Value : null;

                var countMatch = LanguageCount().Match(row);
                var langCount = countMatch.Success ? int.Parse(countMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : (int?)null;

                results.Add(new SubtitlecatResult(id, name, BuildDetailUrl(href), sourceLang, langCount));
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<SubtitlecatLanguage>> GetLanguagesAsync(string detailUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_requestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, detailUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Accept.ParseAdd(HtmlAccept);

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var html = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseDetailLanguages(html);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[subtitlecat] Get languages failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// HTML parsing for detail pages: every .srt anchor inside a <c>sub-single</c> block is a
    /// language candidate (language name from the block's text span, falling back to the flag
    /// img alt; lang code from the anchor's <c>id="download_&lt;code&gt;"</c>, falling back to
    /// the URL suffix). The original uploaded subtitle is discovered from the page's
    /// <c>translate_from_server_folder(...)</c> handler and emitted FIRST with
    /// <see cref="SubtitlecatLanguage.IsSource"/> set — anchor entries are never marked source.
    /// </summary>
    public static IReadOnlyList<SubtitlecatLanguage> ParseDetailLanguages(string html)
    {
        var languages = new List<SubtitlecatLanguage>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var block in SplitSubSingleBlocks(html))
        {
            foreach (Match anchor in DetailAnchor().Matches(block))
            {
                var href = anchor.Groups[2].Value;
                if (!href.Contains(".srt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? href
                    : BuildDetailUrl(href);

                if (!seenUrls.Add(fullUrl))
                {
                    continue;
                }

                // Language name lives in the enclosing sub-single block, before the anchor.
                var lang = ExtractLanguageName(block[..anchor.Index]);

                var attributes = anchor.Groups[1].Value + " " + anchor.Groups[3].Value;
                var idMatch = DownloadAnchorId().Match(attributes);
                string langCode;
                if (idMatch.Success)
                {
                    langCode = idMatch.Groups[1].Value;
                }
                else
                {
                    var urlLangMatch = UrlLangCode().Match(href);
                    langCode = urlLangMatch.Success ? urlLangMatch.Groups[1].Value : string.Empty;
                }

                languages.Add(new SubtitlecatLanguage(lang, langCode, fullUrl, IsSource: false));
            }
        }

        var original = FindOriginalSubtitle(html);
        if (original is not null)
        {
            // Emit exactly one source entry first; drop any anchor that pointed at the same URL.
            languages.RemoveAll(l => string.Equals(l.Url, original.Url, StringComparison.Ordinal));
            languages.Insert(0, original);
        }

        return languages;
    }

    private static SubtitlecatLanguage? FindOriginalSubtitle(string html)
    {
        var match = TranslateFromServerFolder().Match(html);
        if (!match.Success)
        {
            return null;
        }

        var fileName = match.Groups[2].Value;
        var folder = match.Groups[3].Value;
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        var relative = folder.TrimEnd('/') + "/" + fileName.TrimStart('/');
        var url = BuildDetailUrl(relative);
        // Display lang "Original" / empty code never exact-matches a real language name or code;
        // the acquisition service logs/fills the source language from the search result.
        return new SubtitlecatLanguage("Original", string.Empty, url, IsSource: true);
    }

    private static string ExtractLanguageName(string block)
    {
        // Prefer a text span that does not wrap a link/image.
        foreach (Match m in SpanText().Matches(block))
        {
            var inner = m.Groups[1].Value;
            if (inner.Contains("<a", StringComparison.OrdinalIgnoreCase) ||
                inner.Contains("<img", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = StripTags(inner).Trim();
            if (text.Length > 0)
            {
                return text;
            }
        }

        foreach (Match img in ImgTag().Matches(block))
        {
            var attributes = img.Groups[1].Value;
            var cls = ClassAttr().Match(attributes);
            if (!cls.Success || !cls.Groups[1].Value.Contains("flag", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var alt = AltAttr().Match(attributes);
            if (alt.Success)
            {
                return alt.Groups[1].Value;
            }
        }

        return string.Empty;
    }

    public async Task<string?> DownloadSrtAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_downloadTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Accept.ParseAdd("text/plain");

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return text.Contains("-->") && text.Length > 50 ? text : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[subtitlecat] Download failed: {ex.Message}");
            return null;
        }
    }

    private static IEnumerable<string> SplitSubSingleBlocks(string html)
    {
        const string marker = "sub-single";
        var starts = new List<int>();
        var index = 0;
        while ((index = html.IndexOf(marker, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            starts.Add(index);
            index += marker.Length;
        }

        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : html.Length;
            yield return html[starts[i]..end];
        }
    }

    private static IEnumerable<string> SplitRows(string html)
    {
        // Table rows carry the "translated from X" and "N languages" metadata.
        var parts = html.Split("<tr", StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var end = part.IndexOf("</tr>", StringComparison.OrdinalIgnoreCase);
            yield return end >= 0 ? part[..end] : part;
        }
    }

    private static string StripTags(string input) =>
        Regex.Replace(input, "<[^>]+>", string.Empty);
}
