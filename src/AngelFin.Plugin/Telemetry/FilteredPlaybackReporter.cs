using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AngelFin.Plugin.Telemetry;

/// <summary>
/// One filtered-playback event reported to the Community analytics endpoint
/// (PLG-073). Carries only TMDB id, filter/revision id, interval counts and the
/// start time — no titles, file paths, usernames or IP-stored identity.
/// </summary>
public sealed record FilteredPlaybackEvent
{
    /// <summary>Stable per session + item + start; built via <see cref="BuildSessionKey"/> (max 128 chars).</summary>
    public required string SessionKey { get; init; }

    /// <summary>TMDB id of the work (positive int).</summary>
    public required int WorkTmdbId { get; init; }

    public string? FilterId { get; init; }

    public string? RevisionId { get; init; }

    /// <summary>movie | episode | series.</summary>
    public string MediaType { get; init; } = "movie";

    /// <summary>True when the session was report-only (unconfirmed match / non-enforce mode).</summary>
    public bool ReportOnly { get; init; }

    public int MuteIntervals { get; init; }

    public int SkipIntervals { get; init; }

    public int PlanEntries { get; init; }

    /// <summary>Session start instant (UTC).</summary>
    public DateTimeOffset StartedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Builds the stable session key: SHA-256 over sessionId + itemId + start
    /// instant, rendered as <c>pb_&lt;32 hex&gt;</c> (35 chars, ≤ 128).
    /// </summary>
    public static string BuildSessionKey(string sessionId, Guid itemId, DateTimeOffset startedAtUtc)
    {
        var material = string.Concat(
            sessionId ?? string.Empty,
            "|",
            itemId.ToString("N"),
            "|",
            startedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "pb_" + Convert.ToHexString(digest).ToLowerInvariant()[..32];
    }
}

/// <summary>Nullable static slot used by the playback hook; null = telemetry unwired (no-op).</summary>
public interface IFilteredPlaybackReporter
{
    /// <summary>Enqueues an event (bounded queue, deduped by session key). Never throws.</summary>
    void Record(FilteredPlaybackEvent playbackEvent);

    /// <summary>Number of events waiting to be submitted (tests/diagnostics).</summary>
    int PendingCount { get; }

    /// <summary>Submits queued events in batches of at most <see cref="FilteredPlaybackReporter.MaxBatchEvents"/>.</summary>
    Task FlushAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Opt-in filtered-playback telemetry reporter (PLG-073). Only active when
/// <c>TelemetryEnabled</c> is true AND an installation identity exists;
/// otherwise it makes ZERO outbound calls. Events are queued (bounded, deduped
/// by session key) and flushed every 60 s in batches of at most 50 to
/// <c>POST api/registry/v1/telemetry/playback</c> with
/// <c>{ installationId, pluginVersion, events: [...] }</c> and header activity
/// <c>background</c>. Failure tolerant: never throws into the playback path.
/// </summary>
public sealed class FilteredPlaybackReporter : IFilteredPlaybackReporter, IDisposable
{
    /// <summary>Community ingest path (relative to the registry base address).</summary>
    public const string PlaybackPath = "api/registry/v1/telemetry/playback";

    /// <summary>Registry maximum events per request.</summary>
    public const int MaxBatchEvents = 50;

    /// <summary>Bounded in-memory queue; newest events beyond this are dropped.</summary>
    public const int MaxQueuedEvents = 500;

    /// <summary>Bounded session-key dedupe memory.</summary>
    public const int MaxSeenSessionKeys = 2_000;

    private readonly HttpClient _http;
    private readonly Func<bool> _telemetryEnabled;
    private readonly Func<string?> _installationIdProvider;
    private readonly string _pluginVersion;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<FilteredPlaybackEvent> _events = new();
    private readonly HashSet<string> _seenSessionKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly Timer? _timer;
    private bool _disposed;

    public FilteredPlaybackReporter(
        HttpClient http,
        Func<bool> telemetryEnabled,
        Func<string?> installationIdProvider,
        string? pluginVersion,
        TimeSpan? flushInterval = null,
        Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _telemetryEnabled = telemetryEnabled ?? throw new ArgumentNullException(nameof(telemetryEnabled));
        _installationIdProvider = installationIdProvider ?? throw new ArgumentNullException(nameof(installationIdProvider));
        _pluginVersion = TelemetryVersion.Normalize(pluginVersion);
        _log = log;

        if (flushInterval is TimeSpan interval && interval > TimeSpan.Zero)
        {
            _timer = new Timer(_ => { _ = FlushSafeAsync(); }, null, interval, interval);
        }
    }

    /// <inheritdoc />
    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _events.Count;
            }
        }
    }

    /// <inheritdoc />
    public void Record(FilteredPlaybackEvent playbackEvent)
    {
        try
        {
            if (playbackEvent is null)
            {
                return;
            }

            if (!IsEnabled() || string.IsNullOrWhiteSpace(playbackEvent.SessionKey))
            {
                return;
            }

            lock (_gate)
            {
                if (_seenSessionKeys.Contains(playbackEvent.SessionKey))
                {
                    return;
                }

                RememberSessionKeyLocked(playbackEvent.SessionKey);
                if (_events.Count >= MaxQueuedEvents)
                {
                    return; // bounded queue: drop when full
                }

                _events.Add(playbackEvent);
            }
        }
        catch
        {
            // Telemetry must never break the playback path.
        }
    }

    /// <inheritdoc />
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!IsEnabled())
            {
                return;
            }

            var installationId = SafeInstallationId();
            if (string.IsNullOrWhiteSpace(installationId))
            {
                return;
            }

            while (true)
            {
                List<FilteredPlaybackEvent> batch;
                lock (_gate)
                {
                    if (_events.Count == 0)
                    {
                        return;
                    }

                    var take = Math.Min(MaxBatchEvents, _events.Count);
                    batch = _events.GetRange(0, take);
                    _events.RemoveRange(0, take);
                }

                if (!await SendBatchAsync(installationId, batch, cancellationToken).ConfigureAwait(false))
                {
                    // Failure tolerant: keep the events for the next flush (bounded).
                    lock (_gate)
                    {
                        _events.InsertRange(0, batch);
                        if (_events.Count > MaxQueuedEvents)
                        {
                            _events.RemoveRange(MaxQueuedEvents, _events.Count - MaxQueuedEvents);
                        }
                    }

                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"playback reporter flush failed ({ex.GetType().Name})");
        }
        catch
        {
            // Never propagate (e.g. cancellation during shutdown).
        }
    }

    private async Task<bool> SendBatchAsync(
        string installationId, IReadOnlyList<FilteredPlaybackEvent> batch, CancellationToken cancellationToken)
    {
        try
        {
            var payload = BuildPayload(installationId, batch);

            // Load shedding guard: the registry accepts 1..50 events.
            if (batch.Count == 0)
            {
                return true;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, PlaybackPath)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            // Telemetry is always background activity, even when flushed from a
            // scope that happens to be user-scoped.
            request.Headers.TryAddWithoutValidation(
                CommunityHeaderHandler.ActivityHeaderName, CommunityActivityScope.BackgroundActivity);

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Invoke($"playback reporter got HTTP {(int)response.StatusCode} — events retained for retry");
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       or InvalidOperationException or IOException)
        {
            _log?.Invoke($"playback reporter send failed ({ex.GetType().Name}) — events retained for retry");
            return false;
        }
    }

    /// <summary>
    /// Exact wire body: <c>{ installationId, pluginVersion, events: [...] }</c>
    /// where each event carries <c>sessionKey, workTmdbId, filterId, revisionId,
    /// mediaType, reportOnly, muteIntervals, skipIntervals, planEntries,
    /// startedAt</c> (filterId/revisionId omitted when blank).
    /// </summary>
    private string BuildPayload(string installationId, IReadOnlyList<FilteredPlaybackEvent> batch)
    {
        var events = new List<Dictionary<string, object?>>(batch.Count);
        foreach (var item in batch)
        {
            var eventBody = new Dictionary<string, object?>
            {
                ["sessionKey"] = Truncate(item.SessionKey, 128),
                ["workTmdbId"] = item.WorkTmdbId,
                ["mediaType"] = NormalizeMediaType(item.MediaType),
                ["reportOnly"] = item.ReportOnly,
                ["muteIntervals"] = ClampCount(item.MuteIntervals),
                ["skipIntervals"] = ClampCount(item.SkipIntervals),
                ["planEntries"] = ClampCount(item.PlanEntries),
                ["startedAt"] = item.StartedAtUtc
                    .ToUniversalTime()
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            };

            if (!string.IsNullOrWhiteSpace(item.FilterId))
            {
                eventBody["filterId"] = Truncate(item.FilterId!, 64);
            }

            if (!string.IsNullOrWhiteSpace(item.RevisionId))
            {
                eventBody["revisionId"] = Truncate(item.RevisionId!, 64);
            }

            events.Add(eventBody);
        }

        var body = new Dictionary<string, object?>
        {
            ["installationId"] = installationId,
            ["pluginVersion"] = _pluginVersion,
            ["events"] = events
        };

        return JsonSerializer.Serialize(body);
    }

    private bool IsEnabled()
    {
        try
        {
            return _telemetryEnabled();
        }
        catch
        {
            return false;
        }
    }

    private string? SafeInstallationId()
    {
        try
        {
            var id = _installationIdProvider();
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        }
        catch
        {
            return null;
        }
    }

    private void RememberSessionKeyLocked(string sessionKey)
    {
        _seenSessionKeys.Add(sessionKey);
        _seenOrder.Enqueue(sessionKey);
        while (_seenOrder.Count > MaxSeenSessionKeys)
        {
            var oldest = _seenOrder.Dequeue();
            _seenSessionKeys.Remove(oldest);
        }
    }

    private static string NormalizeMediaType(string? mediaType)
    {
        var normalized = mediaType?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "movie" or "episode" or "series" => normalized,
            _ => "movie"
        };
    }

    private static int ClampCount(int value) => value < 0 ? 0 : Math.Min(value, 100_000);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private async Task FlushSafeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // Timer callback must never throw.
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
    }
}
