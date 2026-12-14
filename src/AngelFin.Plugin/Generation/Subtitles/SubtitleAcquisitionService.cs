namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Subtitle acquisition orchestration (PLG-107, spec §6.3): embedded-SRT extraction with a
/// short timeout, falling back to subtitlecat immediately; subtitlecat results are gated on
/// an English-likelihood heuristic because uploads are labeled by *claimed* language and
/// mislabels happen — a rejected candidate falls through to the next result.
/// </summary>
public sealed class SubtitleAcquisitionService : ISubtitleAcquisitionService
{
    private readonly IEmbeddedSubtitleProvider? _embedded;
    private readonly ISubtitlecatClient? _subtitlecat;
    private readonly SubtitleAcquisitionOptions _options;
    private readonly Action<string>? _log;

    public SubtitleAcquisitionService(
        IEmbeddedSubtitleProvider? embeddedProvider = null,
        ISubtitlecatClient? subtitlecatClient = null,
        SubtitleAcquisitionOptions? options = null,
        Action<string>? log = null)
    {
        _embedded = embeddedProvider;
        _subtitlecat = subtitlecatClient;
        _options = options ?? new SubtitleAcquisitionOptions();
        _log = log;
    }

    public async Task<SubtitleAcquisitionResult> AcquireAsync(
        SubtitleAcquisitionRequest request, CancellationToken cancellationToken = default)
    {
        // 1. Embedded extraction — cut off by the short timeout on a hanging source,
        //    fallback triggers immediately (spec §6.3).
        if (_embedded is not null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_options.EmbeddedExtractionTimeout);
            try
            {
                var extraction = await _embedded.ExtractAsync(request.Title, cts.Token).ConfigureAwait(false);
                if (extraction is not null && !string.IsNullOrWhiteSpace(extraction.Text))
                {
                    return new SubtitleAcquisitionResult(
                        extraction.Text, SubtitleAcquisitionSource.Embedded, extraction.TrackIndex);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log?.Invoke("[gen-filter] Embedded subtitle extraction timed out; falling back to subtitlecat");
            }
        }

        if (!_options.SubtitleFallbackEnabled || _subtitlecat is null)
        {
            return SubtitleAcquisitionResult.Empty;
        }

        // 2. subtitlecat fallback. Search "title year" FIRST when the item's
        // year is known — subtitlecat's fuzzy ranking on a bare title returns
        // franchise junk that merely shares a token (live finding 2026-12-14:
        // "Deadpool" surfaced a teaser, a YouTube short and a parody; the real
        // 2016 releases only appear when the year is in the query). The
        // unqualified title stays as a second pass for releases named without
        // the year. Candidates that already failed are not retried in pass 2.
        var triedDetailUrls = new HashSet<string>(StringComparer.Ordinal);
        var queries = request.Year is { } year
            ? (IReadOnlyList<string>)[$"{request.Title} {year}", request.Title]
            : (IReadOnlyList<string>)[request.Title];

        foreach (var query in queries.Distinct(StringComparer.Ordinal))
        {
            var acquired = await AcquireFromSubtitlecatAsync(query, request, triedDetailUrls, cancellationToken)
                .ConfigureAwait(false);
            if (acquired is not null)
            {
                return acquired;
            }
        }

        _log?.Invoke($"[subtitlecat] No subtitles found for \"{request.Title}\" in {request.PreferredLanguage}");
        return SubtitleAcquisitionResult.Empty;
    }

    /// <summary>
    /// One subtitlecat pass: search <paramref name="query"/>, gate and rank the
    /// results, then fetch the first candidate that passes. Returns null when
    /// nothing qualified (caller falls through to the next query).
    /// </summary>
    private async Task<SubtitleAcquisitionResult?> AcquireFromSubtitlecatAsync(
        string query,
        SubtitleAcquisitionRequest request,
        ISet<string> triedDetailUrls,
        CancellationToken cancellationToken)
    {
        var results = await _subtitlecat!.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return null;
        }

        // Rank by title relevance first (see TitleMatchGate.Score), then the
        // legacy heuristics: claimed source-language match, language count.
        var sorted = results
            .Select(r => (Result: r, Score: TitleMatchGate.Score(request.Title, r.Name, request.Year)))
            .Where(x => x.Score > int.MinValue)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Result.SourceLang is not null && SubtitlecatClient.LangMatches(x.Result.SourceLang, request.PreferredLanguage) ? 0 : 1)
            .ThenByDescending(x => x.Result.LangCount ?? 0)
            .Select(x => x.Result)
            .ToList();
        if (sorted.Count == 0)
        {
            _log?.Invoke($"[subtitlecat] No title-matching candidates for \"{query}\"");
            return null;
        }

        foreach (var result in sorted.Take(_options.MaxSubtitlecatResults))
        {
            // Verify the candidate actually belongs to this movie before
            // downloading — subtitlecat's search is fuzzy and a wrong-title
            // match is an English file that passes the language gate while
            // the classifiers silently work on another movie's dialogue
            // (live finding 2026-12-14: "Fight Club" got Fantasy Island, then
            // "Female Fight Club 2016" on the retry).
            if (!TitleMatchGate.Matches(request.Title, result.Name))
            {
                _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": title does not match \"{request.Title}\" — trying next result");
                continue;
            }

            if (!TitleMatchGate.MatchesYear(result.Name, request.Year))
            {
                _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": conflicting year or TV-episode name for \"{request.Title}\" ({request.Year}) — trying next result");
                continue;
            }

            if (!triedDetailUrls.Add(result.Url))
            {
                continue; // already fetched and failed in an earlier pass
            }

            _log?.Invoke($"[subtitlecat] Trying: \"{result.Name}\" (source={result.SourceLang}, langs={result.LangCount})");
            var text = await FetchFromDetailPageAsync(result.Url, request.PreferredLanguage, cancellationToken)
                .ConfigureAwait(false);
            if (text is null)
            {
                continue;
            }

            // Verify the text actually matches the preferred language — subtitlecat labels
            // uploads by claimed language and mislabels happen; non-matching text produces
            // zero classifier hits downstream, silently.
            if (SubtitlecatClient.LangMatches(request.PreferredLanguage, "english") &&
                !EnglishLikelihoodGate.LooksLikeEnglish(text))
            {
                _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": labeled {request.PreferredLanguage} but text is not English — trying next result");
                continue;
            }

            return new SubtitleAcquisitionResult(text, SubtitleAcquisitionSource.Subtitlecat, SubtitlecatDetailUrl: result.Url);
        }

        return null;
    }

    private async Task<string?> FetchFromDetailPageAsync(string detailUrl, string preferredLanguage, CancellationToken cancellationToken)
    {
        var languages = await _subtitlecat!.GetLanguagesAsync(detailUrl, cancellationToken).ConfigureAwait(false);
        if (languages.Count == 0)
        {
            return null;
        }

        // 1. Exact language match.
        SubtitlecatLanguage? exactMatch = null;
        foreach (var language in languages)
        {
            if (SubtitlecatClient.LangMatches(language.LangCode, preferredLanguage) ||
                SubtitlecatClient.LangMatches(language.Lang, preferredLanguage))
            {
                exactMatch = language;
                break;
            }
        }

        if (exactMatch is not null)
        {
            _log?.Invoke($"[subtitlecat] Downloading {exactMatch.Lang} ({exactMatch.LangCode}) from {detailUrl}");
            var text = await _subtitlecat.DownloadSrtAsync(exactMatch.Url, cancellationToken).ConfigureAwait(false);
            if (text is not null)
            {
                return text;
            }
        }

        // 2. Fallback: the source/original subtitle.
        var source = languages.FirstOrDefault(l => l.IsSource);
        if (source is not null && !ReferenceEquals(source, exactMatch))
        {
            _log?.Invoke($"[subtitlecat] Falling back to source: {source.Lang} ({source.LangCode})");
            var text = await _subtitlecat.DownloadSrtAsync(source.Url, cancellationToken).ConfigureAwait(false);
            if (text is not null)
            {
                return text;
            }
        }

        // 3. Last resort: first available.
        _log?.Invoke($"[subtitlecat] Last resort: downloading first available ({languages[0].Lang})");
        return await _subtitlecat.DownloadSrtAsync(languages[0].Url, cancellationToken).ConfigureAwait(false);
    }
}
