using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Playback;
using AngelFin.Plugin.Security;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Registry;

/// <summary>
/// Batch registry match service (PLG-050, spec §5.2/§8). Takes an inventory-backed set of
/// <see cref="MatchQueryItem"/>s and performs bounded batch lookups (max
/// <see cref="MaxBatchSize"/> work ids per request, configurable), then maps registry
/// candidates to per-item outcomes using <see cref="EditionMatchPredicate"/> semantics.
///
/// <para>
/// PRIVACY (spec §5.2): with <see cref="PrivacyMode.LocalOnly"/> this service performs ZERO
/// network lookups — every item gets a local no-match result and the client is never touched.
/// With the default <see cref="PrivacyMode.CommunityQueries"/> only the requested work ids
/// (TMDB/IMDb) leave the server; the library inventory, media paths and item guids never do.
/// This is the disclosed opt-out required by §5.2; tests assert zero HTTP traffic in
/// LocalOnly mode.
/// </para>
/// </summary>
public sealed class RegistryMatchService
{
    /// <summary>Spec-default upper bound on work ids per /matches request.</summary>
    public const int DefaultMaxBatchSize = 50;

    private static readonly JsonSerializerOptions DocumentSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IRegistryClient _client;
    private readonly PrivacyMode _privacyMode;
    private readonly int _maxBatchSize;
    private readonly FilterCache? _cache;
    private readonly ITimeProvider _time;
    private readonly ILogger? _logger;

    public RegistryMatchService(
        IRegistryClient client,
        PrivacyMode privacyMode = PrivacyMode.CommunityQueries,
        int maxBatchSize = DefaultMaxBatchSize,
        FilterCache? cache = null,
        ITimeProvider? time = null,
        ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _privacyMode = privacyMode;
        _maxBatchSize = Math.Max(1, maxBatchSize);
        _cache = cache;
        _time = time ?? SystemTimeProvider.Instance;
        _logger = logger;
    }

    public PrivacyMode Privacy => _privacyMode;

    public int MaxBatchSize => _maxBatchSize;

    /// <summary>
    /// Looks up match candidates for every item and returns one <see cref="RegistryMatchResult"/>
    /// per input item, in input order. HTTP failures degrade to per-item errors, never an
    /// aggregate crash.
    /// </summary>
    public async Task<IReadOnlyList<RegistryMatchResult>> FindMatchesAsync(
        IReadOnlyList<MatchQueryItem> items,
        DeviceToken? token = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        // LocalOnly (disclosed opt-out): zero network, local no-match for everything.
        if (_privacyMode == PrivacyMode.LocalOnly)
        {
            return items.Select(item => new RegistryMatchResult
            {
                ItemGuid = item.ItemGuid,
                Outcome = MatchOutcome.Incompatible,
                NoNetworkLookup = true
            }).ToList();
        }

        ScopeGate.Require(token, TokenScope.Read);

        var results = new List<RegistryMatchResult>(items.Count);

        for (var batchStart = 0; batchStart < items.Count; batchStart += _maxBatchSize)
        {
            var batch = items.Skip(batchStart).Take(_maxBatchSize).ToList();
            RegistryMatchesResponse response;
            try
            {
                response = await _client.MatchesAsync(
                    new RegistryMatchRequest(batch
                        .Select(i => new RegistryMatchQueryWork(i.TmdbId, i.ImdbId))
                        .ToList()),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Per-item error, never a crash: record the failure for this batch and continue.
                foreach (var item in batch)
                {
                    results.Add(new RegistryMatchResult
                    {
                        ItemGuid = item.ItemGuid,
                        Outcome = MatchOutcome.Incompatible,
                        Error = ex.Message
                    });
                }

                continue;
            }

            // Group candidates by tmdb id for outcome mapping.
            var candidatesByTmdb = new Dictionary<string, List<RegistryMatchCandidate>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in response.Results)
            {
                if (string.IsNullOrWhiteSpace(candidate.TmdbId))
                {
                    continue;
                }

                if (!candidatesByTmdb.TryGetValue(candidate.TmdbId, out var list))
                {
                    list = new List<RegistryMatchCandidate>();
                    candidatesByTmdb[candidate.TmdbId] = list;
                }

                list.Add(candidate);
            }

            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                if (string.IsNullOrWhiteSpace(item.TmdbId) ||
                    !candidatesByTmdb.TryGetValue(item.TmdbId!, out var candidates) ||
                    candidates.Count == 0)
                {
                    results.Add(new RegistryMatchResult
                    {
                        ItemGuid = item.ItemGuid,
                        Outcome = MatchOutcome.Incompatible
                    });
                    continue;
                }

                // Pick the best candidate: Confirmed beats Unconfirmed beats Incompatible.
                // PLG-054: a candidate whose revision status is REVOKED is NEVER selected
                // for playback — it is deselected and the remaining candidates are
                // considered instead (PLG-040 fallback: degrade, never bind revoked).
                RegistryMatchResult? best = null;
                var revokedDeselected = false;
                foreach (var candidate in candidates)
                {
                    if (RegistryRevisionStatus.IsRevoked(candidate.Status))
                    {
                        revokedDeselected = true;
                        _logger?.LogWarning(
                            "AngelFin registry candidate {FilterId}/{RevisionId} for {ItemGuid} is REVOKED — deselected, falling back (PLG-040)",
                            candidate.FilterId, candidate.RevisionId, item.ItemGuid);
                        continue;
                    }

                    var outcome = EditionMatchPredicate.Match(
                        item.TmdbId,
                        item.LocalRuntimeMs,
                        item.LocalEditionLabel,
                        candidate.TmdbId,
                        candidate.RuntimeMs,
                        candidate.EditionLabel);

                    var result = new RegistryMatchResult
                    {
                        ItemGuid = item.ItemGuid,
                        Outcome = outcome,
                        FilterId = candidate.FilterId,
                        RevisionId = candidate.RevisionId
                    };

                    if (best is null || outcome < best.Outcome)
                    {
                        best = result;
                    }
                }

                if (best is null)
                {
                    // Every candidate was revoked (or none matched the predicate): no
                    // revision is bound for playback — playback proceeds without one.
                    best = new RegistryMatchResult
                    {
                        ItemGuid = item.ItemGuid,
                        Outcome = MatchOutcome.Incompatible
                    };
                }

                if (revokedDeselected)
                {
                    best = best with { RevokedDeselected = true };
                }

                results.Add(WithFreshness(best));
            }
        }

        return results;
    }

    /// <summary>
    /// Resolves a single revision for playback binding (PLG-054): conditional fetch with the
    /// etag stored by <see cref="FilterCache"/> (If-None-Match → 304 = still current, no body
    /// download), revocation gating (a REVOKED revision is never selected — PLG-040 fallback)
    /// and cache-freshness derivation.
    /// </summary>
    public async Task<RegistryRevisionResolution> ResolveRevisionAsync(
        string filterId, string revisionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);

        var entry = _cache?.Get(filterId, revisionId, _time.UtcNow);
        var cachedEtag = entry?.ETag;

        if (_privacyMode == PrivacyMode.LocalOnly)
        {
            // Disclosed opt-out (spec §5.2): zero network — cached data only, freshness
            // unknown when nothing is cached.
            var (localFreshness, localAge) = FreshnessFrom(entry);
            return new RegistryRevisionResolution
            {
                FilterId = filterId,
                RevisionId = revisionId,
                Freshness = localFreshness,
                CacheAge = localAge
            };
        }

        RegistryFetchResult fetch;
        try
        {
            fetch = await _client.FetchRevisionAsync(filterId, revisionId, cachedEtag, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // PLG-040: registry unreachable → fall back to the last-known cached revision.
            var (freshness, age) = FreshnessFrom(entry);
            _logger?.LogWarning(
                ex,
                "AngelFin revision {FilterId}/{RevisionId} fetch failed ({Message}) — falling back to cached revision (PLG-040), freshness {Freshness}",
                filterId, revisionId, ex.Message, freshness);
            return new RegistryRevisionResolution
            {
                FilterId = filterId,
                RevisionId = revisionId,
                Freshness = freshness,
                CacheAge = age,
                Error = ex.Message
            };
        }

        if (fetch.NotModified)
        {
            // 304: the cached document is still current — nothing was downloaded.
            var (freshness, age) = FreshnessFrom(entry);
            _logger?.LogInformation(
                "AngelFin revision {FilterId}/{RevisionId} unchanged (304, etag {ETag}) — cached document still current, freshness {Freshness}",
                filterId, revisionId, fetch.ETag ?? cachedEtag, freshness);
            return new RegistryRevisionResolution
            {
                FilterId = filterId,
                RevisionId = revisionId,
                NotModified = true,
                ETag = fetch.ETag ?? cachedEtag,
                Freshness = freshness,
                CacheAge = age
            };
        }

        if (RegistryRevisionStatus.IsRevoked(fetch.Status))
        {
            // PLG-054: a REVOKED revision is never selected for playback — deselect and
            // fall back per PLG-040 (nothing is cached, nothing is bound).
            _logger?.LogWarning(
                "AngelFin revision {FilterId}/{RevisionId} is REVOKED — deselected, playback falls back (PLG-040)",
                filterId, revisionId);
            return new RegistryRevisionResolution
            {
                FilterId = filterId,
                RevisionId = revisionId,
                Revoked = true,
                Status = fetch.Status,
                ETag = fetch.ETag
            };
        }

        var document = TryExtractDocument(fetch.DocumentJson, out _);
        if (document is not null)
        {
            _cache?.Put(document, filterId, revisionId, fetch.ETag, _time.UtcNow);
            _logger?.LogInformation(
                "AngelFin revision {FilterId}/{RevisionId} fetched (status {Status}) and cached with etag {ETag}",
                filterId, revisionId, fetch.Status ?? "unknown", fetch.ETag ?? "(none)");
        }
        else
        {
            _logger?.LogWarning(
                "AngelFin revision {FilterId}/{RevisionId} fetched but its document could not be parsed — not cached",
                filterId, revisionId);
        }

        return new RegistryRevisionResolution
        {
            FilterId = filterId,
            RevisionId = revisionId,
            Status = fetch.Status,
            ETag = fetch.ETag,
            DocumentJson = fetch.DocumentJson,
            Freshness = RegistryFreshness.Fresh,
            CacheAge = TimeSpan.Zero
        };
    }

    /// <summary>
    /// Freshness derived from the cache entry's age vs the cache TTL (PLG-054): stale when
    /// older, fresh when within the window, unknown when there is no entry.
    /// </summary>
    private (RegistryFreshness Freshness, TimeSpan? Age) FreshnessFrom(FilterCache.CacheEntry? entry)
    {
        if (entry is null)
        {
            return (RegistryFreshness.Unknown, null);
        }

        var age = _time.UtcNow - entry.CachedAtUtc;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        return (entry.IsStale ? RegistryFreshness.Stale : RegistryFreshness.Fresh, age);
    }

    /// <summary>Attaches cache-derived freshness to a match result (model + logging only).</summary>
    private RegistryMatchResult WithFreshness(RegistryMatchResult result)
    {
        if (_cache is null || string.IsNullOrWhiteSpace(result.FilterId) || string.IsNullOrWhiteSpace(result.RevisionId))
        {
            return result;
        }

        var entry = _cache.Get(result.FilterId, result.RevisionId, _time.UtcNow);
        if (entry is null)
        {
            return result;
        }

        var (freshness, age) = FreshnessFrom(entry);
        if (freshness == RegistryFreshness.Stale)
        {
            _logger?.LogWarning(
                "AngelFin cached revision {FilterId}/{RevisionId} is stale (age {Age}) — freshness flagged on match result",
                result.FilterId, result.RevisionId, age);
        }

        return result with { Freshness = freshness, CacheAge = age };
    }

    /// <summary>
    /// Extracts a filter document from a revision response body: either the bare document
    /// or the envelope <c>{ status, revisionId, revision, etag, document }</c>. Returns null
    /// when neither parses as a filter document.
    /// </summary>
    private FilterDocument? TryExtractDocument(string? json, out string? documentJson)
    {
        documentJson = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("document", out var embedded))
            {
                documentJson = embedded.ValueKind == JsonValueKind.String
                    ? embedded.GetString()
                    : embedded.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                        ? embedded.GetRawText()
                        : null;
            }
            else
            {
                documentJson = json;
            }

            return documentJson is null
                ? null
                : JsonSerializer.Deserialize<FilterDocument>(documentJson, DocumentSerializerOptions);
        }
        catch (JsonException)
        {
            documentJson = null;
            return null;
        }
    }
}
