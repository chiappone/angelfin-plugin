using System.Text;
using System.Text.Json;

namespace AngelFin.Plugin.Telemetry;

/// <summary>
/// Installation heartbeat reporter (PLG-073): a best-effort
/// <c>POST api/registry/v1/telemetry/heartbeat</c> with
/// <c>{ installationId, pluginVersion, jellyfinVersion?, telemetryEnabled: true }</c>
/// sent at plugin startup and every 24 h. No-op (ZERO outbound calls) while
/// <c>TelemetryEnabled</c> is false or the installation identity is unavailable.
/// Never throws.
/// </summary>
public sealed class TelemetryHeartbeatReporter : IDisposable
{
    /// <summary>Community ingest path (relative to the registry base address).</summary>
    public const string HeartbeatPath = "api/registry/v1/telemetry/heartbeat";

    /// <summary>Default heartbeat cadence: every 24 hours.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(24);

    private readonly HttpClient _http;
    private readonly Func<bool> _telemetryEnabled;
    private readonly Func<string?> _installationIdProvider;
    private readonly string _pluginVersion;
    private readonly string? _jellyfinVersion;
    private readonly Action<string>? _log;
    private Timer? _timer;
    private int _sending;
    private bool _disposed;

    public TelemetryHeartbeatReporter(
        HttpClient http,
        Func<bool> telemetryEnabled,
        Func<string?> installationIdProvider,
        string? pluginVersion,
        string? jellyfinVersion = null,
        Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _telemetryEnabled = telemetryEnabled ?? throw new ArgumentNullException(nameof(telemetryEnabled));
        _installationIdProvider = installationIdProvider ?? throw new ArgumentNullException(nameof(installationIdProvider));
        _pluginVersion = TelemetryVersion.Normalize(pluginVersion);
        _jellyfinVersion = string.IsNullOrWhiteSpace(jellyfinVersion) ? null : jellyfinVersion.Trim();
        _log = log;
    }

    /// <summary>
    /// Starts the startup + periodic heartbeat schedule. The first tick fires
    /// immediately; subsequent ticks every <paramref name="interval"/> (default
    /// 24 h). Each tick is a no-op while telemetry is disabled.
    /// </summary>
    public void Start(TimeSpan? interval = null)
    {
        if (_disposed)
        {
            return;
        }

        var period = interval is TimeSpan requested && requested > TimeSpan.Zero
            ? requested
            : DefaultInterval;
        _timer ??= new Timer(_ => { _ = SendSafeAsync(); }, null, TimeSpan.Zero, period);
    }

    /// <summary>
    /// Sends one heartbeat. Returns true on a 2xx response; returns false (and
    /// issues ZERO HTTP calls) when telemetry is disabled or no installation
    /// identity exists. Never throws.
    /// </summary>
    public async Task<bool> SendAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!IsEnabled())
            {
                return false;
            }

            var installationId = SafeInstallationId();
            if (string.IsNullOrWhiteSpace(installationId))
            {
                return false;
            }

            if (Interlocked.Exchange(ref _sending, 1) == 1)
            {
                return false;
            }

            try
            {
                var body = new Dictionary<string, object?>
                {
                    ["installationId"] = installationId,
                    ["pluginVersion"] = _pluginVersion,
                    ["telemetryEnabled"] = true
                };
                if (_jellyfinVersion is not null)
                {
                    body["jellyfinVersion"] = _jellyfinVersion;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, HeartbeatPath)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                request.Headers.TryAddWithoutValidation(
                    CommunityHeaderHandler.ActivityHeaderName, CommunityActivityScope.BackgroundActivity);

                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _log?.Invoke($"heartbeat got HTTP {(int)response.StatusCode}");
                    return false;
                }

                return true;
            }
            finally
            {
                Interlocked.Exchange(ref _sending, 0);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"heartbeat failed ({ex.GetType().Name})");
            return false;
        }
        catch
        {
            return false;
        }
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

    private async Task SendSafeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await SendAsync().ConfigureAwait(false);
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
        _timer = null;
    }
}
