using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>
/// Jellyfin embedded-SRT extraction, port of the legacy getSubtitlesFromJellyfin
/// with truthful track selection: full English SDH/CC first, then full English.
/// Forced and signs-and-songs tracks are NEVER preferred or returned, and a
/// non-English track is never accepted when English is wanted. Callers apply the
/// short extraction timeout (spec §6.3) — this provider makes no timeout decisions.
/// </summary>
public sealed partial class JellyfinEmbeddedSubtitleProvider : IMultiTrackEmbeddedSubtitleProvider
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly Action<string>? _log;

    public JellyfinEmbeddedSubtitleProvider(HttpClient http, string baseUrl, string apiKey, Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        // Jellyfin 12 requires the MediaBrowser Authorization scheme — a bare
        // X-Emby-Token (or no token) gets 401 (verified live 2026-12-11).
        // Set on the client so EVERY request (items search + subtitle fetch)
        // is authenticated; FetchTextAsync therefore adds no per-request header.
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            $"MediaBrowser Token=\"{apiKey}\"");
        _log = log;
    }

    [GeneratedRegex(@"sdh|\bcc\b", RegexOptions.IgnoreCase)]
    private static partial Regex SdhOrCc();

    [GeneratedRegex(@"\bforced\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForcedTitle();

    [GeneratedRegex(@"\bsigns?\b|\bsongs?\b|\bs&s\b", RegexOptions.IgnoreCase)]
    private static partial Regex SignsSongsTitle();

    private static bool IsExcludedTrack(SubtitleMediaStream stream)
    {
        if (stream.IsForced)
        {
            return true;
        }

        return IsForcedOrSignsTitle(stream.Title);
    }

    /// <summary>Title/flag must never be accepted as a full subtitle track.</summary>
    public static bool IsForcedOrSignsTitle(string? title, bool isForced = false)
    {
        if (isForced)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(title) &&
               (ForcedTitle().IsMatch(title) || SignsSongsTitle().IsMatch(title));
    }

    private static bool IsSdhOrCc(SubtitleMediaStream stream) =>
        stream.IsHearingImpaired ||
        (!string.IsNullOrWhiteSpace(stream.Title) && SdhOrCc().IsMatch(stream.Title));

    /// <summary>True only when a KNOWN track language matches the wanted language.</summary>
    public static bool IsLanguageMatch(string? language, string preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return false; // unknown track language must not satisfy an English (or any) request
        }

        var wanted = SubtitlecatClient.NormalizeLang(preferredLanguage);
        var candidate = SubtitlecatClient.NormalizeLang(language);
        if (string.Equals(candidate, wanted, StringComparison.Ordinal))
        {
            return true;
        }

        // Regional variants (en-US, pt-BR) normalize to their base when the alias table lacks them.
        if (language.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) &&
            language.Length > wanted.Length &&
            (language[wanted.Length] is '-' or '_'))
        {
            return true;
        }

        return string.Equals(wanted, "english", StringComparison.Ordinal) &&
               language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for a missing or "und"/"unknown" language tag (tried last, text-checked only).</summary>
    public static bool IsUnknownLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return true;
        }

        var normalized = SubtitlecatClient.NormalizeLang(language);
        return normalized is "und" or "unknown" or "undetermined" or "mul" or "zxx";
    }

    /// <summary>
    /// Ordered eligible tracks for the wanted language: full (non-forced,
    /// non-signs/songs) preferred-language SDH/CC first, then remaining full
    /// preferred-language tracks, then unknown/"und"/untagged tracks LAST (SDH
    /// then plain; accepted only on the text check). Input order is preserved
    /// inside each bucket. Empty when only forced/signs/non-wanted tracks exist.
    /// </summary>
    public static IReadOnlyList<SubtitleMediaStream> SelectSubtitleCandidates(
        IEnumerable<SubtitleMediaStream> streams, string preferredLanguage = "english")
    {
        var textTracks = streams
            .Where(s => s.IsTextSubtitleStream)
            .Where(s => !IsExcludedTrack(s))
            .ToList();
        var known = textTracks.Where(s => IsLanguageMatch(s.Language, preferredLanguage)).ToList();
        var unknown = textTracks.Where(s => IsUnknownLanguage(s.Language)).ToList();
        if (known.Count == 0 && unknown.Count == 0)
        {
            return Array.Empty<SubtitleMediaStream>();
        }

        return known.Where(IsSdhOrCc)
            .Concat(known.Where(s => !IsSdhOrCc(s)))
            .Concat(unknown.Where(IsSdhOrCc))
            .Concat(unknown.Where(s => !IsSdhOrCc(s)))
            .ToList();
    }

    /// <summary>Best eligible track (first candidate), or null when none exists.</summary>
    public static SubtitleMediaStream? SelectSubtitleStream(
        IEnumerable<SubtitleMediaStream> streams, string preferredLanguage = "english") =>
        SelectSubtitleCandidates(streams, preferredLanguage).FirstOrDefault();

    private sealed record JellyfinItemsResponse(List<JellyfinItem>? Items);
    private sealed record JellyfinItem(string? Id, List<JellyfinMediaStream>? MediaStreams);
    private sealed record JellyfinMediaStream(
        string? Type, int? Index, string? Language, string? Title,
        bool? IsTextSubtitleStream, string? DeliveryUrl,
        bool? IsForced, bool? IsHearingImpaired);

    /// <summary>Legacy single-candidate API: first eligible track that extracts successfully.</summary>
    public async Task<EmbeddedSubtitleExtraction?> ExtractAsync(
        string title, CancellationToken cancellationToken = default, string? itemId = null)
    {
        await foreach (var candidate in ExtractCandidatesAsync(
            title, "english", cancellationToken, itemId).ConfigureAwait(false))
        {
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Yields eligible tracks in preference order, lazily fetching each one's
    /// text. A track that fails to fetch is logged and skipped so the caller can
    /// try the next candidate; timeout/cancellation propagates to the caller.
    /// </summary>
    public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
        string title,
        string preferredLanguage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        string? itemId = null)
    {
        var loaded = await LoadItemAsync(title, itemId, cancellationToken).ConfigureAwait(false);
        if (loaded is null)
        {
            yield break;
        }

        var (resolvedItemId, streams) = loaded.Value;
        foreach (var track in SelectSubtitleCandidates(streams, preferredLanguage))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = await ExtractTrackAsync(resolvedItemId, track, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                _log?.Invoke(
                    $"[gen-filter] Embedded subtitle track {track.Index} ({track.Language ?? "unknown"}) yielded no text — trying next candidate");
                continue;
            }

            yield return new EmbeddedSubtitleExtraction(
                text, track.Index, track.Language, track.Title, track.IsForced);
        }
    }

    private async Task<(string ItemId, List<SubtitleMediaStream> Streams)?> LoadItemAsync(
        string title, string? itemId, CancellationToken cancellationToken)
    {
        try
        {
            // When the item id is known (episode jobs always carry it; movie
            // jobs now do too) look the item up directly by id. Empty result
            // => null, with NO fallback to title search (a title query cannot
            // disambiguate episodes of the same series).
            var itemsUrl = !string.IsNullOrWhiteSpace(itemId)
                ? $"{_baseUrl}/Items?Ids={Uri.EscapeDataString(itemId)}&Fields=Path,MediaStreams"
                : $"{_baseUrl}/Items?searchTerm={Uri.EscapeDataString(title)}" +
                  "&Recursive=true&IncludeItemTypes=Movie&Limit=5&Fields=Path,MediaStreams";
            var items = await _http.GetFromJsonAsync<JellyfinItemsResponse>(itemsUrl, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            var item = items?.Items?.FirstOrDefault();
            if (item?.Id is null)
            {
                return null;
            }

            var streams = (item.MediaStreams ?? [])
                .Where(s => string.Equals(s.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                .Select(s => new SubtitleMediaStream(
                    s.Index ?? 0,
                    s.Language,
                    s.Title,
                    s.IsTextSubtitleStream ?? false,
                    s.DeliveryUrl,
                    s.IsForced ?? false,
                    s.IsHearingImpaired ?? false))
                .ToList();
            return (item.Id, streams);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[gen-filter] Jellyfin subtitle fetch failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> ExtractTrackAsync(
        string itemId, SubtitleMediaStream track, CancellationToken cancellationToken)
    {
        try
        {
            // Try 1: external subtitle via DeliveryUrl (sidecar subs).
            if (!string.IsNullOrEmpty(track.DeliveryUrl))
            {
                var text = await FetchTextAsync($"{_baseUrl}{track.DeliveryUrl}", cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (text is not null)
                {
                    return text;
                }
            }

            // Try 2: Jellyfin subtitle API for embedded subs.
            var subUrl = $"{_baseUrl}/Videos/{itemId}/{itemId}/Subtitles/{track.Index}/Stream.srt";
            return await FetchTextAsync(subUrl, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke(
                $"[gen-filter] Jellyfin subtitle track {track.Index} ({track.Language ?? "unknown"}) fetch failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> FetchTextAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // Authentication is applied once via HttpClient.DefaultRequestHeaders
        // (MediaBrowser Token scheme) in the constructor.

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return text.Trim().Length > 10 ? text : null;
    }
}
