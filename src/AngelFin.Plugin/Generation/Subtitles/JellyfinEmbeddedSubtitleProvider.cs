using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Generation.Subtitles;

/// <summary>Extracts subtitle text embedded in a Jellyfin item (or sidecar delivery URLs).</summary>
public interface IEmbeddedSubtitleProvider
{
    Task<EmbeddedSubtitleExtraction?> ExtractAsync(
        string title, CancellationToken cancellationToken = default, string? itemId = null);
}

/// <summary>
/// Jellyfin embedded-SRT extraction, port of the legacy getSubtitlesFromJellyfin.
/// Track preference: English SDH/CC → English text → first text subtitle. Tries the
/// sidecar DeliveryUrl first, then the Stream.srt subtitle API. Callers apply the
/// short extraction timeout (spec §6.3) — this provider makes no timeout decisions.
/// </summary>
public sealed partial class JellyfinEmbeddedSubtitleProvider : IEmbeddedSubtitleProvider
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

    [GeneratedRegex(@"sdh|cc", RegexOptions.IgnoreCase)]
    private static partial Regex SdhOrCc();

    /// <summary>Track preference (exact legacy order): English SDH/CC, then English text, then first text stream.</summary>
    public static SubtitleMediaStream? SelectSubtitleStream(IEnumerable<SubtitleMediaStream> streams)
    {
        var subtitleTracks = streams.Where(s => s.IsTextSubtitleStream).ToList();
        if (subtitleTracks.Count == 0)
        {
            return null;
        }

        return subtitleTracks.FirstOrDefault(s =>
            s.Language?.ToLowerInvariant().StartsWith("en", StringComparison.Ordinal) == true &&
            s.Title is not null && SdhOrCc().IsMatch(s.Title)) ??
            subtitleTracks.FirstOrDefault(s =>
            s.Language?.ToLowerInvariant().StartsWith("en", StringComparison.Ordinal) == true) ??
            subtitleTracks[0];
    }

    private sealed record JellyfinItemsResponse(List<JellyfinItem>? Items);
    private sealed record JellyfinItem(string? Id, List<JellyfinMediaStream>? MediaStreams);
    private sealed record JellyfinMediaStream(
        string? Type, int? Index, string? Language, string? Title,
        bool? IsTextSubtitleStream, string? DeliveryUrl);

    public async Task<EmbeddedSubtitleExtraction?> ExtractAsync(
        string title, CancellationToken cancellationToken = default, string? itemId = null)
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
                    s.Index ?? 0, s.Language, s.Title, s.IsTextSubtitleStream ?? false, s.DeliveryUrl))
                .ToList();

            var track = SelectSubtitleStream(streams);
            if (track is null)
            {
                return null;
            }

            // Try 1: external subtitle via DeliveryUrl (sidecar subs).
            if (!string.IsNullOrEmpty(track.DeliveryUrl))
            {
                var text = await FetchTextAsync($"{_baseUrl}{track.DeliveryUrl}", withToken: false, cancellationToken)
                    .ConfigureAwait(false);
                if (text is not null)
                {
                    return new EmbeddedSubtitleExtraction(text, track.Index);
                }
            }

            // Try 2: Jellyfin subtitle API for embedded subs.
            var subUrl = $"{_baseUrl}/Videos/{item.Id}/{item.Id}/Subtitles/{track.Index}/Stream.srt";
            var embedded = await FetchTextAsync(subUrl, withToken: true, cancellationToken).ConfigureAwait(false);
            if (embedded is not null)
            {
                return new EmbeddedSubtitleExtraction(embedded, track.Index);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[gen-filter] Jellyfin subtitle fetch failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> FetchTextAsync(string url, bool withToken, CancellationToken cancellationToken)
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
