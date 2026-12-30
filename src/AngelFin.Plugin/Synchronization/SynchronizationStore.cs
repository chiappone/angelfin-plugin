using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Synchronization;

/// <summary>Persistence contract for synchronization results, manual corrections and settings.</summary>
public interface ISynchronizationStore
{
    SynchronizationResult? GetResult(SynchronizationKey key);

    void SaveResult(SynchronizationResult result);

    ManualTimingAdjustment? GetManual(SynchronizationKey key);

    void SaveManual(ManualTimingAdjustment manual);

    bool RemoveManual(SynchronizationKey key);

    /// <summary>
    /// Wave 2: delete the cached RESULT for a key (manual records are untouched).
    /// Returns true when a result file was removed.
    /// </summary>
    bool Invalidate(SynchronizationKey key);

    IReadOnlyList<SynchronizationResult> LoadResults();

    IReadOnlyList<ManualTimingAdjustment> LoadManual();

    SynchronizationSettings LoadSettings();

    void SaveSettings(SynchronizationSettings settings);
}

/// <summary>
/// JSON-file-backed synchronization store under
/// <c>DataPath/angelfin/synchronization/</c>: <c>results/&lt;storageKey&gt;.json</c>,
/// <c>manual/&lt;storageKey&gt;.json</c> and <c>settings.json</c>. Loading is
/// tolerant (corrupt/unreadable files are treated as absent + warning, never an
/// exception); writes are atomic (temp file + overwrite move) and swallow IO
/// errors with a warning.
/// </summary>
public sealed class JsonSynchronizationStore : ISynchronizationStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _resultsDirectory;
    private readonly string _manualDirectory;
    private readonly SynchronizationSettingsStore _settingsStore;
    private readonly Action<string>? _warn;
    private readonly object _writeSync = new();

    public JsonSynchronizationStore(string directory, Action<string>? warn = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("synchronization directory is required", nameof(directory));
        }

        _resultsDirectory = Path.Combine(directory, "results");
        _manualDirectory = Path.Combine(directory, "manual");
        _settingsStore = new SynchronizationSettingsStore(directory, warn);
        _warn = warn;
    }

    public SynchronizationResult? GetResult(SynchronizationKey key)
    {
        if (key is null)
        {
            return null;
        }

        var path = ResultPath(key);
        return ReadRecord<SynchronizationResult>(path);
    }

    public void SaveResult(SynchronizationResult result)
    {
        if (result is null)
        {
            return;
        }

        var key = KeyOf(result.MediaItemId, result.MediaSourceId, result.EpisodeKey, result.FilterId, result.RevisionId);
        WriteRecord(ResultPath(key), result);
    }

    public ManualTimingAdjustment? GetManual(SynchronizationKey key)
    {
        if (key is null)
        {
            return null;
        }

        var path = ManualPath(key);
        return ReadRecord<ManualTimingAdjustment>(path);
    }

    public void SaveManual(ManualTimingAdjustment manual)
    {
        if (manual is null)
        {
            return;
        }

        var key = KeyOf(manual.MediaItemId, manual.MediaSourceId, manual.EpisodeKey, manual.FilterId, manual.RevisionId);
        WriteRecord(ManualPath(key), manual);
    }

    public bool RemoveManual(SynchronizationKey key)
    {
        if (key is null)
        {
            return false;
        }

        var path = ManualPath(key);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"synchronization store: failed to remove {path} ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    public bool Invalidate(SynchronizationKey key)
    {
        if (key is null)
        {
            return false;
        }

        var path = ResultPath(key);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"synchronization store: failed to invalidate {path} ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    public IReadOnlyList<SynchronizationResult> LoadResults()
    {
        var list = new List<SynchronizationResult>();
        foreach (var record in ReadAll<SynchronizationResult>(_resultsDirectory))
        {
            list.Add(record);
        }

        return list;
    }

    public IReadOnlyList<ManualTimingAdjustment> LoadManual()
    {
        var list = new List<ManualTimingAdjustment>();
        foreach (var record in ReadAll<ManualTimingAdjustment>(_manualDirectory))
        {
            list.Add(record);
        }

        return list;
    }

    public SynchronizationSettings LoadSettings() => _settingsStore.Load();

    public void SaveSettings(SynchronizationSettings settings) => _settingsStore.Save(settings);

    private string ResultPath(SynchronizationKey key) =>
        Path.Combine(_resultsDirectory, key.ToStorageKey() + ".json");

    private string ManualPath(SynchronizationKey key) =>
        Path.Combine(_manualDirectory, key.ToStorageKey() + ".json");

    private static SynchronizationKey KeyOf(
        string? mediaItemId,
        string? mediaSourceId,
        string? episodeKey,
        string? filterId,
        string? revisionId)
    {
        Guid.TryParse(mediaItemId, out var id);
        return new SynchronizationKey(
            id,
            mediaSourceId ?? string.Empty,
            episodeKey ?? string.Empty,
            filterId ?? string.Empty,
            revisionId);
    }

    private T? ReadRecord<T>(string path)
        where T : class
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            _warn?.Invoke(
                $"synchronization store: corrupt or unreadable file {path}, treating as absent ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private IEnumerable<T> ReadAll<T>(string directory)
        where T : class
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"synchronization store: cannot enumerate {directory} ({ex.GetType().Name}: {ex.Message})");
            yield break;
        }

        foreach (var file in files)
        {
            var record = ReadRecord<T>(file);
            if (record is not null)
            {
                yield return record;
            }
        }
    }

    private void WriteRecord<T>(string path, T record)
    {
        lock (_writeSync)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = path + ".tmp";
                using (var stream = File.Create(tempPath))
                {
                    JsonSerializer.Serialize(stream, record, SerializerOptions);
                }

                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _warn?.Invoke(
                    $"synchronization store: failed to write {path} ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }
}
