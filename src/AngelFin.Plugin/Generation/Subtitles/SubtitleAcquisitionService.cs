using System.Runtime.CompilerServices;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Subtitle acquisition orchestration (PLG-107, spec §6.3): embedded-SRT extraction
/// with a short timeout, falling back to subtitlecat; BOTH sources go through the
/// same <see cref="SubtitleQualityGate"/> (English likelihood, runtime match,
/// dialogue sufficiency). Embedded tracks are tried in preference order (full
/// English SDH/CC, full English, then unknown/"und" tracks last — accepted only
/// on the text check; forced/signs-and-songs and known non-English tracks are
/// rejected) and the next candidate is tried when one fails.
///
/// A sparse-but-usable candidate NEVER stops the search: return immediately only
/// when <c>checksPassed</c> is true; otherwise keep the best sparse candidate,
/// keep trying the remaining embedded tracks and downloads, and return the sparse
/// candidate only if nothing passed. An embedded timeout never loses a candidate
/// already found.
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
        var rejections = new List<string>();
        var englishPreferred = SubtitlecatClient.LangMatches(request.PreferredLanguage, "english");
        SubtitleAcquisitionResult? bestSparse = null;
        SubtitleQualityAssessment? bestSparseAssessment = null;

        void ConsiderSparse(SubtitleAcquisitionResult candidate, SubtitleQualityAssessment assessment)
        {
            if (bestSparse is null || IsBetterSparse(assessment, bestSparseAssessment!))
            {
                bestSparse = candidate;
                bestSparseAssessment = assessment;
            }
        }

        // 1. Embedded extraction — cut off by the short timeout on a hanging source,
        //    fallback triggers immediately (spec §6.3). Every eligible track is tried
        //    in preference order and gated through the shared quality gate. Return
        //    immediately only when checks pass; otherwise remember the best sparse
        //    candidate and keep searching.
        if (_embedded is not null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_options.EmbeddedExtractionTimeout);
            try
            {
                await foreach (var candidate in EnumerateEmbeddedAsync(request, cts.Token).ConfigureAwait(false))
                {
                    if (candidate is null || string.IsNullOrWhiteSpace(candidate.Text))
                    {
                        continue;
                    }

                    var label = DescribeEmbeddedCandidate(candidate);
                    if (JellyfinEmbeddedSubtitleProvider.IsForcedOrSignsTitle(candidate.Title, candidate.IsForced))
                    {
                        Reject(rejections, label, "forced or signs-and-songs track");
                        continue;
                    }

                    if (englishPreferred &&
                        !JellyfinEmbeddedSubtitleProvider.IsUnknownLanguage(candidate.Language) &&
                        !JellyfinEmbeddedSubtitleProvider.IsLanguageMatch(candidate.Language, request.PreferredLanguage))
                    {
                        Reject(rejections, label, $"language '{candidate.Language}' is not English");
                        continue;
                    }

                    var assessment = SubtitleQualityGate.Evaluate(candidate.Text, request.RuntimeMs, englishPreferred);
                    if (!assessment.Usable)
                    {
                        Reject(rejections, label, assessment.RejectionReason ?? "failed quality gate");
                        continue;
                    }

                    var analysis = assessment.ToAnalysis("embedded", NormalizeReportedLanguage(candidate.Language));
                    var result = new SubtitleAcquisitionResult(
                        candidate.Text,
                        SubtitleAcquisitionSource.Embedded,
                        candidate.TrackIndex,
                        Analysis: analysis,
                        Rejections: rejections);
                    if (analysis.ChecksPassed)
                    {
                        return result;
                    }

                    ConsiderSparse(result, assessment);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log?.Invoke("[gen-filter] Embedded subtitle extraction timed out; falling back to subtitlecat");
                rejections.Add("embedded extraction timed out");
                // bestSparse (if any) is retained in the outer scope and survives the timeout.
            }
        }

        if (!_options.SubtitleFallbackEnabled || _subtitlecat is null)
        {
            return bestSparse is not null
                ? bestSparse with { Rejections = rejections }
                : new SubtitleAcquisitionResult(
                    null, SubtitleAcquisitionSource.None, Rejections: rejections.Count > 0 ? rejections : null);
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
            var acquired = await AcquireFromSubtitlecatAsync(
                    query, request, triedDetailUrls, rejections, ConsiderSparse, cancellationToken)
                .ConfigureAwait(false);
            if (acquired is not null)
            {
                return acquired;
            }
        }

        if (bestSparse is not null)
        {
            return bestSparse with { Rejections = rejections };
        }

        _log?.Invoke($"[subtitlecat] No subtitles found for \"{request.Title}\" in {request.PreferredLanguage}");
        return new SubtitleAcquisitionResult(
            null, SubtitleAcquisitionSource.None, Rejections: rejections.Count > 0 ? rejections : null);
    }

    /// <summary>
    /// "Best" sparse candidate: more dialogue words wins; ties prefer the runtime
    /// ratio closest to 1.0, then more parsed cues, then the earlier candidate.
    /// </summary>
    private static bool IsBetterSparse(SubtitleQualityAssessment candidate, SubtitleQualityAssessment current)
    {
        if (candidate.DialogueWordCount != current.DialogueWordCount)
        {
            return candidate.DialogueWordCount > current.DialogueWordCount;
        }

        var candidateDistance = candidate.RuntimeRatio is double cr ? Math.Abs(cr - 1.0) : double.MaxValue;
        var currentDistance = current.RuntimeRatio is double cur ? Math.Abs(cur - 1.0) : double.MaxValue;
        if (Math.Abs(candidateDistance - currentDistance) > 1e-9)
        {
            return candidateDistance < currentDistance;
        }

        return candidate.CueCount > current.CueCount;
    }

    private async IAsyncEnumerable<EmbeddedSubtitleExtraction> EnumerateEmbeddedAsync(
        SubtitleAcquisitionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_embedded is null)
        {
            yield break;
        }

        if (_embedded is IMultiTrackEmbeddedSubtitleProvider multi)
        {
            await foreach (var candidate in multi
                .ExtractCandidatesAsync(request.Title, request.PreferredLanguage, cancellationToken, request.ItemId)
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false))
            {
                yield return candidate;
            }

            yield break;
        }

        var single = await _embedded.ExtractAsync(request.Title, cancellationToken, request.ItemId)
            .ConfigureAwait(false);
        if (single is not null)
        {
            yield return single;
        }
    }

    private static string DescribeEmbeddedCandidate(EmbeddedSubtitleExtraction candidate)
    {
        var language = string.IsNullOrWhiteSpace(candidate.Language) ? "unknown" : candidate.Language.Trim();
        var title = string.IsNullOrWhiteSpace(candidate.Title) ? string.Empty : $", \"{candidate.Title!.Trim()}\"";
        return $"embedded track {candidate.TrackIndex?.ToString() ?? "?"} ({language}{title})";
    }

    private void Reject(List<string> rejections, string label, string reason)
    {
        rejections.Add($"{label}: {reason}");
        _log?.Invoke($"[subtitle-gate] Rejected {label}: {reason} — trying next candidate");
    }

    private static string? NormalizeReportedLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || JellyfinEmbeddedSubtitleProvider.IsUnknownLanguage(language)
            ? null
            : language.Trim();

    private static string? CanonicalTextLanguage(string preferredLanguage) =>
        SubtitlecatClient.LangMatches(preferredLanguage, "english")
            ? "en"
            : (string.IsNullOrWhiteSpace(preferredLanguage) ? null : preferredLanguage.Trim().ToLowerInvariant());

    /// <summary>
    /// One subtitlecat pass: search <paramref name="query"/>, gate and rank the
    /// results, then fetch candidates until one passes with checksPassed=true.
    /// Sparse-but-usable downloads are handed to <paramref name="considerSparse"/>
    /// and the search CONTINUES (same sparse-does-not-stop rule as embedded).
    /// Returns null when nothing passed (caller falls through to the next query).
    /// </summary>
    private async Task<SubtitleAcquisitionResult?> AcquireFromSubtitlecatAsync(
        string query,
        SubtitleAcquisitionRequest request,
        ISet<string> triedDetailUrls,
        List<string> rejections,
        Action<SubtitleAcquisitionResult, SubtitleQualityAssessment> considerSparse,
        CancellationToken cancellationToken)
    {
        var results = await _subtitlecat!.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return null;
        }

        // Rank by title relevance first (see TitleMatchGate.Score), then the
        // legacy heuristics: claimed source-language match, language count.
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
            rejections.Add($"subtitlecat search \"{query}\": no title-matching candidates");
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
                rejections.Add($"subtitlecat \"{result.Name}\": title does not match \"{request.Title}\"");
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
                    rejections.Add($"subtitlecat \"{result.Name}\": episode marker does not match S{episodeSeason:00}E{episodeNo:00}");
                    continue;
                }
            }
            else if (!TitleMatchGate.MatchesYear(result.Name, request.Year))
            {
                _log?.Invoke($"[subtitlecat] Rejected \"{result.Name}\": conflicting year or TV-episode name for \"{request.Title}\" ({request.Year}) — trying next result");
                rejections.Add($"subtitlecat \"{result.Name}\": conflicting year or TV-episode name for \"{request.Title}\" ({request.Year})");
                continue;
            }

            if (!triedDetailUrls.Add(result.Url))
            {
                continue; // already fetched and failed in an earlier pass
            }

            _log?.Invoke($"[subtitlecat] Trying: \"{result.Name}\" (source={result.SourceLang}, langs={result.LangCount})");
            var downloaded = await FetchFromDetailPageAsync(
                result.Url,
                result.SourceLang,
                request.PreferredLanguage,
                request.RuntimeMs,
                rejections,
                candidate => considerSparse(
                    new SubtitleAcquisitionResult(
                        candidate.Text,
                        SubtitleAcquisitionSource.Subtitlecat,
                        SubtitlecatDetailUrl: result.Url,
                        Analysis: candidate.Assessment.ToAnalysis(
                            "subtitlecat", CanonicalTextLanguage(request.PreferredLanguage)),
                        Rejections: rejections),
                    candidate.Assessment),
                cancellationToken)
                .ConfigureAwait(false);
            if (downloaded is null)
            {
                continue;
            }

            var analysis = downloaded.Assessment.ToAnalysis(
                "subtitlecat", CanonicalTextLanguage(request.PreferredLanguage));
            return new SubtitleAcquisitionResult(
                downloaded.Text,
                SubtitleAcquisitionSource.Subtitlecat,
                SubtitlecatDetailUrl: result.Url,
                Analysis: analysis,
                Rejections: rejections);
        }

        return null;
    }

    private sealed record DownloadedSubtitle(string Text, SubtitleQualityAssessment Assessment);

    /// <summary>
    /// Fetches one detail page and tries its candidates in priority order (URL-deduped):
    /// (a) the discovered original when the search row claims the preferred language as source,
    /// (b) exact-language-match anchors, (c) the original (uploaded source) subtitle,
    /// (d) at most the first 3 remaining anchors in page order as a bounded last-resort
    /// fallback. Every candidate runs through the SAME shared quality gate as embedded
    /// tracks. A sparse-but-usable candidate is reported via <paramref name="onSparse"/>
    /// and the scan CONTINUES; returns only a candidate whose checks PASSED. Null when
    /// no candidate on the page passed.
    /// </summary>
    private async Task<DownloadedSubtitle?> FetchFromDetailPageAsync(
        string detailUrl,
        string? sourceLang,
        string preferredLanguage,
        long? runtimeMs,
        List<string> rejections,
        Action<DownloadedSubtitle> onSparse,
        CancellationToken cancellationToken)
    {
        var languages = await _subtitlecat!.GetLanguagesAsync(detailUrl, cancellationToken).ConfigureAwait(false);
        if (languages.Count == 0)
        {
            rejections.Add($"subtitlecat page {detailUrl}: no downloadable subtitle candidates");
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

        // d. Remaining anchors in page order as a BOUNDED last-resort fallback.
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
                rejections.Add($"subtitlecat {language.Lang} ({language.LangCode}) from {detailUrl}: download returned no text");
                continue;
            }

            var assessment = SubtitleQualityGate.Evaluate(text, runtimeMs, englishPreferred);
            if (!assessment.Usable)
            {
                var reason = assessment.RejectionReason ?? "failed quality gate";
                _log?.Invoke(
                    $"[subtitlecat] Rejected {language.Lang} ({language.LangCode}) from {detailUrl}: {reason} — trying next candidate on the same page");
                rejections.Add($"subtitlecat {language.Lang} ({language.LangCode}) from {detailUrl}: {reason}");
                continue;
            }

            var downloaded = new DownloadedSubtitle(text, assessment);
            if (assessment.ChecksPassed)
            {
                return downloaded;
            }

            onSparse(downloaded);
            // Sparse but usable: keep scanning for a candidate that passes.
        }

        return null;
    }
}
