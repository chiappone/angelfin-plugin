using System.Runtime.InteropServices;
using System.Text.Json;

namespace AngelFin.Plugin.Security;

/// <summary>Scopes a device token may carry (PLG-051, spec §5.2/§8).</summary>
public enum TokenScope
{
    /// <summary>Read-only: search, batch matches, fetch revisions. Default.</summary>
    Read,

    /// <summary>Read + publish: additionally allows publishing revisions.</summary>
    Publish
}

/// <summary>Validity state of a stored device token.</summary>
public enum DeviceTokenState
{
    /// <summary>Token present and presumed valid.</summary>
    Valid,

    /// <summary>Token was rejected by the registry (e.g. 401) or explicitly revoked locally.
    /// Fail closed: never retried, never re-sent.</summary>
    Invalid
}

/// <summary>A stored device token. Never log <see cref="Token"/>.</summary>
public sealed record DeviceToken
{
    /// <summary>The secret bearer token. MUST never appear in any log output.</summary>
    public required string Token { get; init; }

    public TokenScope Scope { get; init; } = TokenScope.Read;

    public DeviceTokenState State { get; init; } = DeviceTokenState.Valid;

    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Redaction helper used by ALL registry/token logging (PLG-051). Any log line that could
/// contain a token must pass through <see cref="Redact"/>, which replaces the token
/// substring with a fixed placeholder so no log output ever contains the secret.
/// </summary>
public static class TokenRedactor
{
    public const string Placeholder = "***REDACTED***";

    /// <summary>Removes every occurrence of <paramref name="secret"/> from <paramref name="message"/>.</summary>
    public static string Redact(string message, string? secret)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(secret))
        {
            return message;
        }

        return message.Replace(secret, Placeholder, StringComparison.Ordinal);
    }

    /// <summary>Wraps a log sink so every message is redacted against the given secrets.</summary>
    public static Action<string> Wrap(Action<string> sink, params string?[] secrets)
    {
        return message =>
        {
            foreach (var secret in secrets)
            {
                message = Redact(message, secret);
            }

            sink(message);
        };
    }
}

/// <summary>
/// Persists a device token to a JSON file adjacent to the plugin configuration
/// (PLG-051). RESTRICTED PERMISSIONS: on Unix the file mode is set to 0600 (owner
/// read/write only) at creation and on every save; on Windows the file inherits the
/// per-user plugin data directory ACL — deployment docs must note that the plugin data
/// dir must not be world-readable. The token value is never logged; use
/// <see cref="TokenRedactor"/> for anything adjacent.
/// </summary>
public sealed class DeviceTokenStore
{
    private const string FileName = "device-token.json";

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _directory;
    private readonly Action<string>? _log;

    public DeviceTokenStore(string directory, Action<string>? log = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _log = log;
    }

    /// <summary>Path of the token file (exposed for diagnostics/tests).</summary>
    public string TokenFilePath => Path.Combine(_directory, FileName);

    /// <summary>Loads the stored token, or null when absent. Corrupt file → null + warning.</summary>
    public DeviceToken? Load()
    {
        try
        {
            if (!File.Exists(TokenFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(TokenFilePath);
            var token = JsonSerializer.Deserialize<DeviceToken>(json, SerializerOptions);
            if (token is null || string.IsNullOrWhiteSpace(token.Token))
            {
                _log?.Invoke("device-token: stored token file has no token, ignoring");
                return null;
            }

            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException)
        {
            _log?.Invoke($"device-token: unreadable/corrupt token file ignored ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>Saves the token atomically with restricted permissions.</summary>
    public void Save(DeviceToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(token.Token))
        {
            throw new ArgumentException("Token value is required.", nameof(token));
        }

        Directory.CreateDirectory(_directory);
        var tempPath = TokenFilePath + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, token, SerializerOptions);
        }

        ApplyRestrictedPermissions(tempPath);
        File.Move(tempPath, TokenFilePath, overwrite: true);
        ApplyRestrictedPermissions(TokenFilePath);
    }

    /// <summary>Removes the stored token (explicit user opt-out / rotation).</summary>
    public void Clear()
    {
        try
        {
            if (File.Exists(TokenFilePath))
            {
                File.Delete(TokenFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"device-token: clear failed ({ex.GetType().Name})");
        }
    }

    private void ApplyRestrictedPermissions(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                          or PlatformNotSupportedException)
            {
                _log?.Invoke("device-token: could not restrict file permissions");
            }
        }
        // Windows: relies on the plugin data directory ACL; see class doc.
    }
}

/// <summary>
/// Scope gating + revocation handling for device tokens (PLG-051). A 401 from the registry
/// transitions the token to invalid (fail closed, never retried); a publish-scoped call
/// with a read-only (or missing/invalid) token is rejected.
/// </summary>
public static class ScopeGate
{
    /// <summary>
    /// Ensures <paramref name="token"/> may perform an operation requiring
    /// <paramref name="required"/>. Read operations with no token are allowed (public
    /// anonymous reads, spec §8); publish always requires a valid Publish token.
    /// </summary>
    public static void Require(DeviceToken? token, TokenScope required)
    {
        if (required == TokenScope.Read)
        {
            if (token is not null && token.State == DeviceTokenState.Invalid)
            {
                throw new DeviceTokenUnauthorizedException(
                    "device token is invalid/revoked; remove or replace it (fail closed)");
            }

            return;
        }

        if (token is null)
        {
            throw new DeviceTokenUnauthorizedException("publish requires a device token");
        }

        if (token.State == DeviceTokenState.Invalid)
        {
            throw new DeviceTokenUnauthorizedException(
                "device token is invalid/revoked; remove or replace it (fail closed)");
        }

        if (token.Scope != TokenScope.Publish)
        {
            throw new DeviceTokenUnauthorizedException(
                "publish requires a publish-scoped token; the configured token is read-only");
        }
    }
}

/// <summary>Token missing, revoked or insufficiently scoped for the operation.</summary>
public sealed class DeviceTokenUnauthorizedException : Exception
{
    public DeviceTokenUnauthorizedException(string message) : base(message)
    {
    }
}

/// <summary>
/// Revocation handling: transitions a token to the invalid state after a 401 registry
/// response. The invalidated token is never retried — callers must surface the status
/// and re-authenticate with a fresh token.
/// </summary>
public static class DeviceTokenRevocation
{
    /// <summary>Returns the token marked <see cref="DeviceTokenState.Invalid"/>.</summary>
    public static DeviceToken MarkInvalid(DeviceToken token) => token with { State = DeviceTokenState.Invalid };
}
