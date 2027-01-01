using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Telemetry;

/// <summary>
/// Outbound header handler attached to EVERY plugin→Community HttpClient
/// (PLG-073): adds <c>X-AngelFin-Installation</c> (random local UUID, sent even
/// with telemetry disabled — no hostname/IP/identity), <c>X-AngelFin-Version</c>
/// (assembly informational version, fallback "unknown") and
/// <c>X-AngelFin-Activity</c> (<c>background</c> default, <c>user</c> inside a
/// <see cref="CommunityActivityScope.User"/> scope). The bearer token is still
/// applied on the HttpClient as before.
/// </summary>
public sealed class CommunityHeaderHandler : DelegatingHandler
{
    public const string InstallationHeaderName = "X-AngelFin-Installation";
    public const string VersionHeaderName = "X-AngelFin-Version";
    public const string ActivityHeaderName = "X-AngelFin-Activity";

    private static readonly Regex IdPattern = new(
        "^[A-Za-z0-9_-]{8,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Func<string?> _installationIdProvider;
    private readonly string _pluginVersion;

    public CommunityHeaderHandler(Func<string?> installationIdProvider, string? pluginVersion)
    {
        _installationIdProvider = installationIdProvider ?? throw new ArgumentNullException(nameof(installationIdProvider));
        _pluginVersion = TelemetryVersion.Normalize(pluginVersion);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var installationId = SafeInstallationId();
        if (!string.IsNullOrWhiteSpace(installationId))
        {
            request.Headers.Remove(InstallationHeaderName);
            request.Headers.TryAddWithoutValidation(InstallationHeaderName, installationId);
        }

        request.Headers.Remove(VersionHeaderName);
        request.Headers.TryAddWithoutValidation(VersionHeaderName, _pluginVersion);

        // Respect an explicitly pinned activity (telemetry reporters pin
        // "background"); otherwise derive it from the AsyncLocal scope.
        if (!request.Headers.Contains(ActivityHeaderName))
        {
            request.Headers.TryAddWithoutValidation(ActivityHeaderName, CommunityActivityScope.CurrentActivity);
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private string? SafeInstallationId()
    {
        try
        {
            var id = _installationIdProvider();
            return !string.IsNullOrWhiteSpace(id) && IdPattern.IsMatch(id) ? id : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Assembly informational version for the <c>X-AngelFin-Version</c> header / telemetry body.</summary>
public static class TelemetryVersion
{
    public const string Unknown = "unknown";

    /// <summary>
    /// The plugin's assembly informational version, or "unknown" when it cannot
    /// be resolved. Control characters and whitespace are collapsed so the value
    /// is always a valid HTTP header token.
    /// </summary>
    public static string GetPluginVersion()
    {
        try
        {
            var assembly = typeof(TelemetryVersion).Assembly;
            var informational = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                return Normalize(informational);
            }

            return Normalize(assembly.GetName()?.Version?.ToString());
        }
        catch
        {
            return Unknown;
        }
    }

    /// <summary>Normalizes a version string for header/body use; blank → "unknown".</summary>
    public static string Normalize(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return Unknown;
        }

        var builder = new System.Text.StringBuilder(version.Length);
        foreach (var c in version.Trim())
        {
            builder.Append(char.IsControl(c) || char.IsWhiteSpace(c) ? '_' : c);
        }

        var normalized = builder.ToString();
        return string.IsNullOrEmpty(normalized) ? Unknown : normalized;
    }
}
