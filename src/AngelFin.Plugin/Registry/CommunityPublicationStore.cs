using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AngelFin.Plugin.Registry;

/// <summary>
/// Local record of a successful Community publication (PLG-053, spec §6.1
/// step 6): the identity the registry returned for a publish/revision POST.
/// Persisted so the dashboard Filters section can show the published
/// revision id, ETag and status (including PENDING_REVIEW for
/// machine-generated submissions) across plugin restarts.
/// </summary>
public sealed record CommunityPublication(
    string FilterId,
    string? RevisionId,
    int? Revision,
    string? ETag,
    DateTimeOffset PublishedAtUtc,
    string? Status);

/// <summary>Persistence for <see cref="CommunityPublication"/> records (PLG-053).</summary>
public interface ICommunityPublicationStore
{
    /// <summary>Inserts or updates the record for the publication's filter id (most recent wins).</summary>
    void Record(CommunityPublication publication);

    /// <summary>The latest publication record for <paramref name="filterId"/>, or null.</summary>
    CommunityPublication? Get(string filterId);

    /// <summary>All stored publications, most recently published first.</summary>
    IReadOnlyList<CommunityPublication> All();
}

/// <summary>
/// JSON-file-backed <see cref="ICommunityPublicationStore"/>. One file,
/// <c>community-publications.json</c>, under the plugin data directory —
/// the same posture as <see cref="Preferences.JsonUserPreferencesStore"/>:
/// atomic writes, corrupt or missing files degrade to an empty store with a
/// warning, never throw. Only publication identities are stored (no filter
/// document bodies, no tokens).
/// </summary>
public sealed class CommunityPublicationStore : ICommunityPublicationStore
{
    private const string FileName = "community-publications.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly Action<string>? _warn;

    public CommunityPublicationStore(string directory, Action<string>? warn = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _warn = warn;
    }

    /// <summary>Path of the store file (exposed for diagnostics/tests).</summary>
    public string StoreFilePath => Path.Combine(_directory, FileName);

    public void Record(CommunityPublication publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        if (string.IsNullOrWhiteSpace(publication.FilterId))
        {
            throw new ArgumentException("FilterId is required.", nameof(publication));
        }

        var records = Load()
            .Where(p => !string.Equals(p.FilterId, publication.FilterId, StringComparison.Ordinal))
            .ToList();
        records.Add(publication with { FilterId = publication.FilterId.Trim() });
        Save(records);
    }

    public CommunityPublication? Get(string filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return null;
        }

        return Load()
            .OrderByDescending(p => p.PublishedAtUtc)
            .FirstOrDefault(p => string.Equals(p.FilterId, filterId, StringComparison.Ordinal));
    }

    public IReadOnlyList<CommunityPublication> All() =>
        Load().OrderByDescending(p => p.PublishedAtUtc).ToList();

    private List<CommunityPublication> Load()
    {
        try
        {
            if (!File.Exists(StoreFilePath))
            {
                return [];
            }

            var json = File.ReadAllText(StoreFilePath);
            var records = JsonSerializer.Deserialize<List<CommunityPublication>>(json, SerializerOptions);
            return records is null
                ? []
                : records.Where(p => !string.IsNullOrWhiteSpace(p.FilterId)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or NotSupportedException)
        {
            _warn?.Invoke($"community-publications: unreadable/corrupt store ignored ({ex.GetType().Name})");
            return [];
        }
    }

    private void Save(List<CommunityPublication> records)
    {
        Directory.CreateDirectory(_directory);
        var tempPath = StoreFilePath + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            JsonSerializer.Serialize(stream, records, SerializerOptions);
        }

        File.Move(tempPath, StoreFilePath, overwrite: true);
    }
}
