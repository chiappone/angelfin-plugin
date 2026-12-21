using AngelFin.Plugin.Generation.Analysis;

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
                var extraction = await _embedded.ExtractAsync(request.Title, cts.Token, request.ItemId).ConfigureAwait(false);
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
        // Episodes use a SINGLE pass with the episode-qualified title built
        // by the pipeline ("Series SxxEyy") — a year suffix is meaningless for
        // TV episode releases.
        var triedDetailUrls = new HashSet<string>(StringComparer.Ordinal);
        var isEpisodeRequest = request.SeasonNumber is int && request.EpisodeNumber is int;
        var queries = isEpisodeRequest
            ? (IReadOnlyList<string>)[request.Title]
            : request.Year is { } year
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
        // Episode requests rank with the episode gate (marker must match the
        // requested SxxEyy); movie requests keep the year-aware gate.
        var isEpisode = request.SeasonNumber is not null && request.EpisodeNumber is not null;
        var episodeSeason = request.SeasonNumber ?? 0;
        var episodeNo = request.EpisodeNumber ?? 0;
        var sorted = results
            .Select(r => (Result: r, Score: isEpisode
                ? TitleMatchGate.ScoreEpisode(request.Title, r.Name, episodeSeason, episodeNo)
                : TitleMatchGate.Score(request.Title, r.Name, request.Year)))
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

            if (isEpisode)
            {
                // Episode requests verify the episode marker instead of the
                // movie year gate (episode air years differ from release-name
                // years, and MatchesYear rejects every TV-marked name).
                if (!TitleMatchGate.MatchesEpisode(result.Name, episodeSeason, episodeNo))
                {
                    _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": episode marker does not match S{episodeSeason:00}E{episodeNo:00} — trying next result");
                    continue;
                }
            }
            else if (!TitleMatchGate.MatchesYear(result.Name, request.Year))
            {
                _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": conflicting year or TV-episode name for \"{request.Title}\" ({request.Year}) — trying next result");
                continue;
            }

            if (!triedDetailUrls.Add(result.Url))
            {
                continue; // already fetched and failed in an earlier pass
            }

            _log?.Invoke($"[subtitlecat] Trying: \"{result.Name}\" (source={result.SourceLang}, langs={result.LangCount})");
            var text = await FetchFromDetailPageAsync(result.Url, result.SourceLang, request.PreferredLanguage, cancellationToken)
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

            if (request.RuntimeMs is > 0 and var runtimeMs &&
                !RuntimeMatches(runtimeMs, text, out var lastCueEndMs, out var runtimeRatio))
            {
                _log?.Invoke(
                    $"[subtitlecat] Rejected \"{result.Name}\": last cue ends at {lastCueEndMs} ms vs runtime {runtimeMs} ms (ratio {runtimeRatio:F2}) — trying next result");
                continue;
            }

            return new SubtitleAcquisitionResult(text, SubtitleAcquisitionSource.Subtitlecat, SubtitlecatDetailUrl: result.Url);
        }

        return null;
    }

    /// <summary>
    /// Fetches one detail page and tries its candidates in priority order (URL-deduped):
    /// (a) the discovered original when the search row claims the preferred language as source,
    /// (b) exact-language-match anchors, (c) the original (uploaded source) subtitle,
    /// (d) at most the first 3 remaining anchors in page order as a bounded last-resort
    /// fallback (detail pages can list 100+ languages). Every candidate is downloaded
    /// eagerly in that order — a candidate whose text fails the English-likelihood gate is
    /// rejected individually and the NEXT candidate on the same page is tried before giving up.
    /// Returns null only when every candidate on the page failed.
    /// </summary>
    private async Task<string?> FetchFromDetailPageAsync(
        string detailUrl,
        string? sourceLang,
        string preferredLanguage,
        CancellationToken cancellationToken)
    {
        var languages = await _subtitlecat!.GetLanguagesAsync(detailUrl, cancellationToken).ConfigureAwait(false);
        if (languages.Count == 0)
        {
            return null;
        }

        var original = languages.FirstOrDefault(l => l.IsSource);
        var anchors = languages.Where(l => !l.IsSource).ToList();

        var ordered = new List<SubtitlecatLanguage>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        void AddCandidate(SubtitlecatLanguage? language)
        {
            if (language is not null && seenUrls.Add(language.Url))
            {
                ordered.Add(language);
            }
        }

        // a. Claimed source language matches what we want -> the uploaded original wins.
        if (original is not null && sourceLang is not null &&
            SubtitlecatClient.LangMatches(sourceLang, preferredLanguage))
        {
            AddCandidate(original);
        }

        // b. Exact-language-match anchor entries next (page order).
        foreach (var anchor in anchors)
        {
            if (SubtitlecatClient.LangMatches(anchor.LangCode, preferredLanguage) ||
                SubtitlecatClient.LangMatches(anchor.Lang, preferredLanguage))
            {
                AddCandidate(anchor);
            }
        }

        // c. The original uploaded subtitle (if not already placed above).
        AddCandidate(original);

        // d. Remaining anchors in page order as a BOUNDED last-resort fallback. Detail pages
        //    can list 100-149 languages; downloading every anchor would burn minutes on a
        //    page with no passing candidate, so cap this at the first 3 distinct remaining
        //    anchors (the legacy path tried at most 3 downloads per page).
        const int maxLastResortAnchors = 3;
        var fallbackAdded = 0;
        foreach (var anchor in anchors)
        {
            if (fallbackAdded >= maxLastResortAnchors)
            {
                break;
            }

            if (seenUrls.Contains(anchor.Url))
            {
                continue;
            }

            AddCandidate(anchor);
            fallbackAdded++;
        }

        var englishPreferred = SubtitlecatClient.LangMatches(preferredLanguage, "english");
        foreach (var language in ordered)
        {
            _log?.Invoke($"[subtitlecat] Downloading {language.Lang} ({language.LangCode}) from {detailUrl}");
            var text = await _subtitlecat.DownloadSrtAsync(language.Url, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                continue;
            }

            if (englishPreferred && !EnglishLikelihoodGate.LooksLikeEnglish(text))
            {
                _log?.Invoke(
                    $"[subtitlecat] Rejected {language.Lang} ({language.LangCode}) from {detailUrl}: text is not English — trying next candidate on the same page");
                continue;
            }

            return text;
        }

        return null;
    }

    // A subtitle belonging to a DIFFERENT show/film almost never spans the
    // item's runtime: live finding 2026-12-19, wrong-show episodes ended at
    // 0.80–1.24x the episode runtime while genuine episodes sat at 0.92–1.00x.
    private const double MinRuntimeRatio = 0.85;
    private const double MaxRuntimeRatio = 1.15;

    /// <summary>
    /// True when the subtitle's last cue ends within the runtime sanity band
    /// of the item (0.85–1.15x runtime). Unparseable text passes here — the
    /// pipeline's own cue check reports that failure.
    /// </summary>
    private static bool RuntimeMatches(
        long runtimeMs, string subtitleText, out long lastCueEndMs, out double ratio)
    {
        var cues = SubtitleParser.Parse(subtitleText);
        if (cues.Count == 0)
        {
            lastCueEndMs = 0;
            ratio = 0;
            return true;
        }

        lastCueEndMs = cues.Max(c => c.EndMs);
        ratio = lastCueEndMs / (double)runtimeMs;
        return ratio >= MinRuntimeRatio && ratio <= MaxRuntimeRatio;
    }
}
