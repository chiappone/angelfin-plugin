using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Taglines;

/// <summary>One applied indicator record (original tagline saved before the first write).</summary>
public sealed record TaglineRecord
{
    /// <summary>The item's tagline before the indicator was applied (null/empty allowed).</summary>
    [JsonPropertyName("originalTagline")]
    public string? OriginalTagline { get; init; }

    /// <summary>The exact text written by the plugin (normally <see cref="TaglineIndicator.AppliedText"/>).</summary>
    [JsonPropertyName("appliedText")]
    public string AppliedText { get; init; } = TaglineIndicator.AppliedText;

    /// <summary>UTC time of the last apply write.</summary>
    [JsonPropertyName("appliedUtc")]
    public DateTimeOffset AppliedUtc { get; init; }
}

/// <summary>Persisted state: records keyed by Jellyfin item id (N format).</summary>
public sealed class TaglineIndicatorState
{
    [JsonPropertyName("records")]
    public Dictionary<string, TaglineRecord> Records { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Plugin state file <c>DataPath/angelfin/tagline-indicator.json</c>. Atomic
/// writes (temp + replace), tolerant of a missing or corrupt file (empty
/// state), and never throws to callers.
/// </summary>
public sealed class TaglineStateStore
{
    private const string StateFileName = "tagline-indicator.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _directory;
    private readonly Action<string>? _log;

    public TaglineStateStore(string stateDirectory, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            throw new ArgumentException("stateDirectory is required", nameof(stateDirectory));
        }

        _directory = stateDirectory;
        _log = log;
    }

    /// <summary>Full path of the persisted state file.</summary>
    public string FilePath => Path.Combine(_directory, StateFileName);

    /// <summary>Load the state from disk. Missing/corrupt/unreadable files yield empty state.</summary>
    public TaglineIndicatorState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new TaglineIndicatorState();
            }

            var json = File.ReadAllText(FilePath);
            var state = JsonSerializer.Deserialize<TaglineIndicatorState>(json, SerializerOptions);
            if (state?.Records is null)
            {
                return new TaglineIndicatorState();
            }

            return new TaglineIndicatorState
            {
                Records = new Dictionary<string, TaglineRecord>(state.Records, StringComparer.OrdinalIgnoreCase)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException or ArgumentException)
        {
            _log?.Invoke($"tagline state unreadable/corrupt ignored ({ex.GetType().Name})");
            return new TaglineIndicatorState();
        }
    }

    /// <summary>Persist the state atomically (temp file + replace). Never throws.</summary>
    public void Save(TaglineIndicatorState state)
    {
        if (state is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_directory);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state, SerializerOptions));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
            _log?.Invoke($"tagline state persist failed ({ex.GetType().Name})");
        }
    }
}
