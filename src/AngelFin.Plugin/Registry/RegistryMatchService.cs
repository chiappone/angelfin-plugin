using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Security;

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

    private readonly IRegistryClient _client;
    private readonly PrivacyMode _privacyMode;
    private readonly int _maxBatchSize;

    public RegistryMatchService(
        IRegistryClient client,
        PrivacyMode privacyMode = PrivacyMode.CommunityQueries,
        int maxBatchSize = DefaultMaxBatchSize)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _privacyMode = privacyMode;
        _maxBatchSize = Math.Max(1, maxBatchSize);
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
                RegistryMatchResult? best = null;
                foreach (var candidate in candidates)
                {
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

                results.Add(best!);
            }
        }

        return results;
    }
}
