using System;
using System.IO;
using System.Text.Json;

namespace AngelFin.Plugin.Preferences;

/// <summary>
/// Per-user preferences store keyed by Jellyfin user id (PLG-030). Missing user
/// preferences fall back to the server default, which itself falls back to the
/// built-in spec defaults.
/// </summary>
public interface IUserPreferencesStore
{
    /// <summary>Server-wide default preferences (spec §4 starting values).</summary>
    FilterPreferences ServerDefault { get; }

    /// <summary>Effective preferences for a user: user overrides merged over server defaults.</summary>
    FilterPreferences Get(string userId);

    /// <summary>Persists a user's complete preferences (atomic write, clamped).</summary>
    void Save(string userId, FilterPreferences preferences);

    /// <summary>
    /// True when the user has an explicitly-saved preferences file (i.e. has been
    /// customized away from the inherit-server-default state).
    /// </summary>
    bool IsCustomized(string userId);
}

/// <summary>
/// JSON-file-backed <see cref="IUserPreferencesStore"/>. Server defaults live in
/// <c>server-defaults.json</c>; per-user overrides in <c>users/&lt;userId&gt;.json</c>
/// under the plugin data directory. Corrupt or missing files fall back to defaults
/// with a warning, never throw. Merging is field-presence-aware: a user file that
/// omits a field inherits the server default (forward-compatible).
/// </summary>
public sealed class JsonUserPreferencesStore : IUserPreferencesStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _directory;
    private readonly Action<string>? _warn;
    private readonly FilterPreferences _serverDefault;

    public JsonUserPreferencesStore(string directory, Action<string>? warn = null)
        : this(directory, serverDefault: null, warn)
    {
    }

    /// <summary>
    /// Creates a store whose server default is seeded from the plugin
    /// configuration when <paramref name="serverDefault"/> is provided (it is
    /// still overridden field-by-field by <c>server-defaults.json</c> when that
    /// file exists). PLG-030: lets unspecified user fields inherit the
    /// plugin-configured server defaults instead of the built-in spec values.
    /// </summary>
    public JsonUserPreferencesStore(
        string directory,
        FilterPreferences? serverDefault,
        Action<string>? warn = null)
    {
        _directory = directory;
        _warn = warn;
        _serverDefault = serverDefault is null ? LoadServerDefault() : MergeServerDefault(serverDefault);
    }

    public FilterPreferences ServerDefault => _serverDefault.Clone();

    public FilterPreferences Get(string userId)
    {
        var effective = ServerDefault;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return effective;
        }

        var path = UserFilePath(userId);
        var raw = ReadRaw(path, $"preferences: unreadable user file {path}, using server defaults");
        if (raw is not null)
        {
            ApplyJson(raw, effective);
        }

        effective.Clamp();
        return effective;
    }

    public void Save(string userId, FilterPreferences preferences)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User id is required.", nameof(userId));
        }

        Directory.CreateDirectory(Path.Combine(_directory, "users"));
        preferences.Clamp();
        WriteAtomic(UserFilePath(userId), preferences);
    }

    private string UserFilePath(string userId) =>
        Path.Combine(_directory, "users", $"{Sanitize(userId)}.json");

    /// <inheritdoc />
    public bool IsCustomized(string userId) =>
        !string.IsNullOrWhiteSpace(userId) && File.Exists(UserFilePath(userId));

    private static string Sanitize(string userId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = userId.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    private FilterPreferences LoadServerDefault()
    {
        var path = Path.Combine(_directory, "server-defaults.json");
        var raw = ReadRaw(path, $"preferences: unreadable server-defaults file {path}, using built-in defaults");
        var defaults = new FilterPreferences();
        if (raw is not null)
        {
            ApplyJson(raw, defaults);
        }

        return defaults;
    }

    /// <summary>Seeds the server default from the plugin configuration, still honoring server-defaults.json.</summary>
    private FilterPreferences MergeServerDefault(FilterPreferences seed)
    {
        var path = Path.Combine(_directory, "server-defaults.json");
        var raw = ReadRaw(path, $"preferences: unreadable server-defaults file {path}, using plugin configuration");
        var defaults = seed.Clone();
        if (raw is not null)
        {
            ApplyJson(raw, defaults);
        }

        return defaults;
    }

    private string? ReadRaw(string path, string warning)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"{warning} ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>Applies only the fields present in the JSON onto the target (in place).</summary>
    private void ApplyJson(string json, FilterPreferences target)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            _warn?.Invoke($"preferences: malformed JSON ignored ({ex.Message})");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in root.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "muteLeadMs":
                        target.MuteLeadMs = prop.Value.GetInt32();
                        break;
                    case "muteTailMs":
                        target.MuteTailMs = prop.Value.GetInt32();
                        break;
                    case "skipLeadMs":
                        target.SkipLeadMs = prop.Value.GetInt32();
                        break;
                    case "skipLandingMs":
                        target.SkipLandingMs = prop.Value.GetInt32();
                        break;
                    case "clusterSkipGapMs":
                        target.ClusterSkipGapMs = prop.Value.GetInt32();
                        break;
                    case "userSeekGraceMs":
                        target.UserSeekGraceMs = prop.Value.GetInt32();
                        break;
                    case "categories":
                        var categories = prop.Value.Deserialize<Dictionary<string, bool>>(SerializerOptions);
                        if (categories is not null)
                        {
                            // Merge over the existing map so keys absent from the file
                            // keep their current (default) values.
                            foreach (var kvp in categories)
                            {
                                target.Categories[kvp.Key] = kvp.Value;
                            }
                        }

                        break;
                    case "actionOverrides":
                        var overrides = prop.Value.Deserialize<Dictionary<string, string>>(SerializerOptions);
                        if (overrides is not null)
                        {
                            target.ActionOverrides = overrides;
                        }

                        break;
                    case "minSeverity":
                        target.MinSeverity = prop.Value.GetInt32();
                        break;
                    case "onlyReviewed":
                        target.OnlyReviewed = prop.Value.GetBoolean();
                        break;
                    case "mode":
                        if (prop.Value.ValueKind == JsonValueKind.Number)
                        {
                            target.Mode = (FilterMode)prop.Value.GetInt32();
                        }
                        else if (Enum.TryParse<FilterMode>(
                            prop.Value.GetString()?.Replace("-", "").Replace("_", ""),
                            ignoreCase: true,
                            out var mode))
                        {
                            target.Mode = mode;
                        }

                        break;
                }
            }
        }
    }

    private static void WriteAtomic(string path, FilterPreferences preferences)
    {
        var tempPath = path + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, preferences, SerializerOptions);
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
