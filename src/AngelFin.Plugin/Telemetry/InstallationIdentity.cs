using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AngelFin.Plugin.Telemetry;

/// <summary>
/// Persistent anonymous installation identity (PLG-073): a random UUID generated
/// once and stored at <c>&lt;DataPath&gt;/angelfin/installation-id.json</c> with
/// restricted file permissions (0600 on Unix, mirroring
/// <see cref="Security.DeviceTokenStore"/>). No hostname, IP, file paths or user
/// identity is derived from it — it exists only so the Community registry can
/// count distinct Jellyfin servers.
///
/// Fail-open: when the identity cannot be loaded or created, <see cref="Id"/> is
/// null and callers treat telemetry as disabled (headers omit the installation
/// id, reporters make no outbound calls). Never throws into plugin startup.
/// </summary>
public sealed class InstallationIdentity
{
    /// <summary>Directory name under the plugin data path (shared with other plugin state).</summary>
    public const string DirectoryName = "angelfin";

    /// <summary>Identity file name.</summary>
    public const string FileName = "installation-id.json";

    /// <summary>Matches the Community registry INSTALLATION_ID_RE (<c>^[A-Za-z0-9_-]{8,64}$</c>).</summary>
    private static readonly Regex IdPattern = new(
        "^[A-Za-z0-9_-]{8,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private InstallationIdentity(string? id, string filePath, Action<string>? log)
    {
        Id = id;
        FilePath = filePath;
        Log = log;
    }

    /// <summary>The random installation id, or null when the identity is unavailable (fail-open).</summary>
    public string? Id { get; }

    /// <summary>True when a usable installation id exists.</summary>
    public bool IsAvailable => !string.IsNullOrWhiteSpace(Id);

    /// <summary>Path of the identity file (diagnostics/tests).</summary>
    public string FilePath { get; }

    private Action<string>? Log { get; }

    /// <summary>
    /// Loads the persisted identity under <paramref name="dataDirectory"/> (the
    /// Jellyfin plugin data path), or generates and persists a new random UUID
    /// when no valid identity file exists. Never throws; any IO/serialization
    /// failure yields an instance with <see cref="Id"/> = null.
    /// </summary>
    public static InstallationIdentity LoadOrCreate(string dataDirectory, Action<string>? log = null)
    {
        string filePath;
        try
        {
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                log?.Invoke("installation-id: plugin data directory unavailable — telemetry disabled");
                return new InstallationIdentity(null, string.Empty, log);
            }

            filePath = Path.Combine(dataDirectory, DirectoryName, FileName);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            log?.Invoke($"installation-id: path unavailable ({ex.GetType().Name}) — telemetry disabled");
            return new InstallationIdentity(null, string.Empty, log);
        }

        try
        {
            if (File.Exists(filePath))
            {
                var existing = TryRead(filePath);
                if (existing is not null)
                {
                    return new InstallationIdentity(existing, filePath, log);
                }

                log?.Invoke("installation-id: stored identity unreadable or invalid — generating a new one");
            }

            var created = Create(filePath);
            return new InstallationIdentity(created, filePath, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or NotSupportedException
                                       or PlatformNotSupportedException)
        {
            log?.Invoke($"installation-id: load/create failed ({ex.GetType().Name}) — telemetry disabled (fail-open)");
            return new InstallationIdentity(null, filePath, log);
        }
    }

    private static string? TryRead(string filePath)
    {
        try
        {
            var json = File.ReadAllText(filePath);
            var stored = JsonSerializer.Deserialize<InstallationIdFile>(json, SerializerOptions);
            var id = stored?.InstallationId?.Trim();
            if (string.IsNullOrEmpty(id) || !IdPattern.IsMatch(id))
            {
                return null;
            }

            return id;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null; // corrupt file → caller regenerates
        }
    }

    private static string Create(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var id = Guid.NewGuid().ToString("N");
        var payload = new InstallationIdFile
        {
            InstallationId = id,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        var tempPath = filePath + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, payload, SerializerOptions);
        }

        ApplyRestrictedPermissions(tempPath);
        File.Move(tempPath, filePath, overwrite: true);
        ApplyRestrictedPermissions(filePath);
        return id;
    }

    private static void ApplyRestrictedPermissions(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Windows: relies on the plugin data directory ACL (same posture as DeviceTokenStore).
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException)
        {
            // Permission tightening is best-effort; the id is not a secret.
        }
    }

    private sealed class InstallationIdFile
    {
        [JsonPropertyName("installationId")]
        public string? InstallationId { get; set; }

        [JsonPropertyName("createdAtUtc")]
        public DateTimeOffset CreatedAtUtc { get; set; }
    }
}
