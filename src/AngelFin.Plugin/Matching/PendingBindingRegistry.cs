using System;
using System.Collections.Generic;
using System.Linq;

namespace AngelFin.Plugin.Matching;

/// <summary>One candidate filter revision for an unconfirmed match (PLG-024).</summary>
public sealed record CandidateRevision
{
    [System.Text.Json.Serialization.JsonPropertyName("filterId")]
    public required string FilterId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("revisionId")]
    public string? RevisionId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string? Title { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("editionLabel")]
    public string? EditionLabel { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("editionRuntimeMs")]
    public long? EditionRuntimeMs { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>
/// A pending unconfirmed match surfaced for a manual binding decision (PLG-024):
/// the Jellyfin item id, the detected ids/runtime, and the candidate filter
/// revisions with their edition metadata.
/// </summary>
public sealed record PendingCandidate
{
    [System.Text.Json.Serialization.JsonPropertyName("itemId")]
    public required Guid ItemId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("mediaSourceId")]
    public string MediaSourceId { get; init; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("detectedTmdbId")]
    public string? DetectedTmdbId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("detectedImdbId")]
    public string? DetectedImdbId { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("detectedRuntimeMs")]
    public long? DetectedRuntimeMs { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("detectedAtUtc")]
    public required DateTimeOffset DetectedAtUtc { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("revisions")]
    public IReadOnlyList<CandidateRevision> Revisions { get; init; } = Array.Empty<CandidateRevision>();

    /// <summary>Stable detection signature — ids + runtime. A change re-surfaces a rejected candidate.</summary>
    public string Signature => $"{DetectedTmdbId ?? "-"}|{DetectedImdbId ?? "-"}|{DetectedRuntimeMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}";
}

/// <summary>
/// PLG-024: in-memory registry of pending unconfirmed matches. The coordinator
/// surfaces a candidate when a session resolves to an unconfirmed match; the
/// bindings REST endpoints (or the dashboard) accept or reject it.
///
/// Re-surface logic: a REJECTED candidate is remembered per (item, media
/// source) with its detection signature (ids + runtime) and is NOT surfaced
/// again while the signature is unchanged. A changed signature (different ids
/// or runtime — i.e. a different file/edition) clears the rejection.
///
/// Like <see cref="SessionClaimRegistry"/>, the shared instance stays DISABLED
/// until <see cref="Configure(bool)"/> is called, so library/test contexts that
/// never configure it are unaffected.
/// </summary>
public sealed class PendingBindingRegistry
{
    /// <summary>Shared instance used by the coordinator and the API controllers.</summary>
    public static PendingBindingRegistry Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, PendingCandidate> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Signature, DateTimeOffset RejectedAtUtc)> _rejected =
        new(StringComparer.Ordinal);
    private bool _enabled;

    public void Configure(bool enabled) => _enabled = enabled;

    public bool Enabled
    {
        get { lock (_lock) { return _enabled; } }
    }

    /// <summary>Clears all pending + rejected state (tests/diagnostics).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _pending.Clear();
            _rejected.Clear();
        }
    }

    private static string Key(Guid itemId, string mediaSourceId) => $"{itemId:D}/{mediaSourceId}";

    /// <summary>
    /// Surface (or refresh) the pending candidate for an item. Returns the
    /// stored candidate, or null when the registry is disabled or the item was
    /// rejected with an unchanged detection signature.
    /// </summary>
    public PendingCandidate? Surface(
        Guid itemId,
        string mediaSourceId,
        long? runtimeMs,
        string? tmdbId,
        string? imdbId,
        IReadOnlyList<CandidateRevision> revisions,
        DateTimeOffset detectedAtUtc)
    {
        lock (_lock)
        {
            if (!_enabled)
            {
                return null;
            }

            var candidate = new PendingCandidate
            {
                ItemId = itemId,
                MediaSourceId = mediaSourceId ?? string.Empty,
                DetectedTmdbId = tmdbId,
                DetectedImdbId = imdbId,
                DetectedRuntimeMs = runtimeMs,
                DetectedAtUtc = detectedAtUtc,
                Revisions = revisions
            };

            var key = Key(itemId, candidate.MediaSourceId);
            if (_rejected.TryGetValue(key, out var rejection)
                && string.Equals(rejection.Signature, candidate.Signature, StringComparison.Ordinal))
            {
                return null; // still rejected, nothing changed — stay report-only, don't re-surface
            }

            // New signature (or never rejected): clear any stale rejection.
            _rejected.Remove(key);
            _pending[key] = candidate;
            return candidate;
        }
    }

    /// <summary>All currently pending candidates (pending = not yet accepted or rejected).</summary>
    public IReadOnlyList<PendingCandidate> Snapshot()
    {
        lock (_lock)
        {
            return _pending.Values.OrderBy(c => c.DetectedAtUtc).ToList();
        }
    }

    /// <summary>Gets a pending candidate by item id (optionally filtered by filter id).</summary>
    public PendingCandidate? Find(Guid itemId, string? filterId = null)
    {
        lock (_lock)
        {
            var matches = _pending.Values.Where(c => c.ItemId == itemId);
            if (!string.IsNullOrEmpty(filterId))
            {
                matches = matches.Where(c => c.Revisions.Any(r => string.Equals(r.FilterId, filterId, StringComparison.Ordinal)));
            }

            return matches.FirstOrDefault();
        }
    }

    /// <summary>Removes a candidate after acceptance (binding persisted via the binding store).</summary>
    public bool MarkAccepted(Guid itemId)
    {
        lock (_lock)
        {
            return _pending.Remove(Key(itemId, MediaSourceIdOf(itemId)));
        }
    }

    /// <summary>
    /// Records a rejection: the candidate is removed from pending and remembered
    /// with its detection signature so it is not re-surfaced unless ids/runtime change.
    /// </summary>
    public bool MarkRejected(Guid itemId, DateTimeOffset rejectedAtUtc)
    {
        lock (_lock)
        {
            var key = Key(itemId, MediaSourceIdOf(itemId));
            if (!_pending.Remove(key, out var candidate))
            {
                return false;
            }

            _rejected[key] = (candidate.Signature, rejectedAtUtc);
            return true;
        }
    }

    /// <summary>Rejection memory lookup (diagnostics/tests).</summary>
    public bool IsRejected(Guid itemId, string mediaSourceId)
    {
        lock (_lock)
        {
            return _rejected.ContainsKey(Key(itemId, mediaSourceId));
        }
    }

    private string MediaSourceIdOf(Guid itemId)
    {
        foreach (var kvp in _pending)
        {
            if (kvp.Value.ItemId == itemId)
            {
                return kvp.Value.MediaSourceId;
            }
        }

        return string.Empty;
    }
}
