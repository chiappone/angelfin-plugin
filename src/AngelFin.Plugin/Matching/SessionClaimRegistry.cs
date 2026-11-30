using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Matching;

/// <summary>A session currently claimed (owned) by the AngelFin plugin (PLG-061).</summary>
public sealed record SessionClaim
{
    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }

    [JsonPropertyName("claimedAtUtc")]
    public required DateTimeOffset ClaimedAtUtc { get; init; }
}

/// <summary>
/// Registry of sessions the plugin OWNS for enforcement (PLG-061, spec §5.3).
///
/// Contract (docs/MUTUAL-EXCLUSION.md): while a session id is claimed, the
/// Angelfin app's Node mute-watcher must stand down — no Mute/Unmute/Seek
/// commands for that session. The plugin claims a session when it starts
/// enforcing (confirmed match + enforce mode) and releases it on teardown.
/// Claims are persisted to <c>angelfin/claims.json</c> in the plugin data
/// directory and exposed via the plugin's <c>GET /AngelFin/claims</c> endpoint
/// that the watcher probes.
/// </summary>
public sealed class SessionClaimRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _claims = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    /// <summary>Shared instance used by the coordinator and the claims endpoint.</summary>
    public static SessionClaimRegistry Shared { get; } = new();

    /// <summary>When false the plugin never claims sessions (config ClaimSessions=false).</summary>
    public bool Enabled { get; private set; } = true;

    private string? _persistPath;

    /// <summary>Configure claiming (called once from the plugin entry point).</summary>
    public void Configure(bool enabled, string? persistDirectory)
    {
        Enabled = enabled;
        _persistPath = string.IsNullOrWhiteSpace(persistDirectory)
            ? null
            : Path.Combine(persistDirectory, "claims.json");
    }

    /// <summary>Claims a session (no-op when disabled or already claimed).</summary>
    public bool Claim(string sessionId)
    {
        if (!Enabled || string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        bool added;
        lock (_lock)
        {
            added = _claims.TryAdd(sessionId, DateTimeOffset.UtcNow);
        }

        if (added)
        {
            Persist();
        }

        return added;
    }

    /// <summary>Releases a claimed session. Returns true when it was claimed.</summary>
    public bool Release(string sessionId)
    {
        bool removed;
        lock (_lock)
        {
            removed = _claims.Remove(sessionId);
        }

        if (removed)
        {
            Persist();
        }

        return removed;
    }

    public bool IsClaimed(string sessionId)
    {
        lock (_lock)
        {
            return _claims.ContainsKey(sessionId);
        }
    }

    /// <summary>Current claims (snapshot, safe to serialize).</summary>
    public IReadOnlyList<SessionClaim> Snapshot()
    {
        lock (_lock)
        {
            return _claims
                .Select(kvp => new SessionClaim { SessionId = kvp.Key, ClaimedAtUtc = kvp.Value })
                .OrderBy(c => c.ClaimedAtUtc)
                .ToList();
        }
    }

    /// <summary>Releases every claim (plugin unload).</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            _claims.Clear();
        }

        Persist();
    }

    private void Persist()
    {
        var path = _persistPath;
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tempPath = path + ".tmp";
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, Snapshot(), SerializerOptions);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception)
        {
            // Persistence is best-effort diagnostics; claiming stays in-memory authoritative.
        }
    }
}
