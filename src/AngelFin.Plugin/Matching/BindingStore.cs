using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AngelFin.Plugin.Matching;

/// <summary>
/// Persistent store of edition bindings keyed by (item guid, media source id) (PLG-022).
/// Implementations must tolerate missing files and surface warnings instead of throwing.
/// </summary>
public interface IBindingStore
{
    /// <summary>Gets the binding for an item + media source, or null.</summary>
    EditionBinding? Get(Guid itemGuid, string mediaSourceId);

    /// <summary>Gets all bindings for an item.</summary>
    IReadOnlyList<EditionBinding> GetAll(Guid itemGuid);

    /// <summary>Persists a binding, overwriting any existing binding for the same key.</summary>
    void Save(EditionBinding binding);

    /// <summary>Removes the binding for an item + media source. Returns true when removed.</summary>
    bool Remove(Guid itemGuid, string mediaSourceId);
}

/// <summary>
/// JSON-file-backed <see cref="IBindingStore"/>. One JSON file per item guid under the
/// plugin data directory; writes are atomic (temp file + rename). Loading is tolerant:
/// a corrupt file yields an empty store plus a warning via <c>warn</c>, never an exception.
/// </summary>
public sealed class JsonBindingStore : IBindingStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly Action<string>? _warn;

    public JsonBindingStore(string directory, Action<string>? warn = null)
    {
        _directory = directory;
        _warn = warn;
    }

    public EditionBinding? Get(Guid itemGuid, string mediaSourceId) =>
        Load(itemGuid).FirstOrDefault(b => string.Equals(b.MediaSourceId, mediaSourceId, StringComparison.Ordinal));

    public IReadOnlyList<EditionBinding> GetAll(Guid itemGuid) => Load(itemGuid);

    /// <summary>Loads every binding persisted in the store directory (PLG-025 dashboard).</summary>
    public IReadOnlyList<EditionBinding> LoadAll()
    {
        var result = new List<EditionBinding>();
        if (!Directory.Exists(_directory))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var itemGuid))
            {
                continue;
            }

            result.AddRange(Load(itemGuid));
        }

        return result;
    }

    public void Save(EditionBinding binding)
    {
        Directory.CreateDirectory(_directory);
        var key = Key(binding.ItemGuid, binding.MediaSourceId);
        var others = Load(binding.ItemGuid).Where(b => !string.Equals(b.MediaSourceId, binding.MediaSourceId, StringComparison.Ordinal));
        Write(binding.ItemGuid, others.Append(binding).ToList());
        _warn?.Invoke($"binding saved key={key} outcome={binding.MatchOutcome}");
    }

    public bool Remove(Guid itemGuid, string mediaSourceId)
    {
        var existing = Load(itemGuid);
        var remaining = existing.Where(b => !string.Equals(b.MediaSourceId, mediaSourceId, StringComparison.Ordinal)).ToList();
        if (remaining.Count == existing.Count)
        {
            return false;
        }

        Write(itemGuid, remaining);
        return true;
    }

    private string FilePath(Guid itemGuid) => Path.Combine(_directory, $"{itemGuid:D}.json");

    private static string Key(Guid itemGuid, string mediaSourceId) => $"{itemGuid:D}/{mediaSourceId}";

    private List<EditionBinding> Load(Guid itemGuid)
    {
        var path = FilePath(itemGuid);
        try
        {
            if (!File.Exists(path))
            {
                return new List<EditionBinding>();
            }

            using var stream = File.OpenRead(path);
            var bindings = JsonSerializer.Deserialize<List<EditionBinding>>(stream, SerializerOptions);
            return bindings ?? new List<EditionBinding>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"binding store: corrupt or unreadable file {path}, treating as empty ({ex.GetType().Name}: {ex.Message})");
            return new List<EditionBinding>();
        }
    }

    private void Write(Guid itemGuid, List<EditionBinding> bindings)
    {
        Directory.CreateDirectory(_directory);
        var path = FilePath(itemGuid);
        var tempPath = path + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, bindings, SerializerOptions);
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
