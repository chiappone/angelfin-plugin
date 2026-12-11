namespace AngelFin.Plugin.Registry;

/// <summary>
/// Privacy posture for registry interaction (PLG-050, spec §5.2).
///
/// <para>
/// DISCLOSURE / OPT-OUT (spec §5.2): registry queries reveal the requested work
/// identifiers (e.g. TMDB ids) to the registry operator — never media paths, subtitles,
/// frames or the local inventory. <see cref="LocalOnly"/> is the disclosed opt-out:
/// it performs ZERO network lookups and every match result is a local no-match. It
/// must be honored unconditionally; tests assert that no HTTP request is ever sent.
/// </para>
/// </summary>
public enum PrivacyMode
{
    /// <summary>Default: bounded batch queries may be sent to the community registry.</summary>
    CommunityQueries,

    /// <summary>Disclosed opt-out: no outbound registry traffic whatsoever.</summary>
    LocalOnly
}

/// <summary>One work to look up in the registry, correlated back to a library item.</summary>
public sealed record MatchQueryItem
{
    /// <summary>Library item guid used to correlate results back (never sent to the registry).</summary>
    public required string ItemGuid { get; init; }

    public string? TmdbId { get; init; }

    public string? ImdbId { get; init; }

    /// <summary>Local runtime in milliseconds (used locally for the edition predicate).</summary>
    public long? LocalRuntimeMs { get; init; }

    /// <summary>Local edition label, when declared (used locally for the predicate).</summary>
    public string? LocalEditionLabel { get; init; }
}

/// <summary>A candidate edition/revision returned by the registry for a work.</summary>
public sealed record RegistryMatchCandidate
{
    public string? TmdbId { get; init; }

    public string? FilterId { get; init; }

    public string? RevisionId { get; init; }

    /// <summary>Edition runtime in milliseconds as declared by the registry.</summary>
    public long? RuntimeMs { get; init; }

    public string? EditionLabel { get; init; }

    /// <summary>
    /// Revision status from the registry (PLG-054), e.g. <c>APPROVED</c>/<c>REVOKED</c>.
    /// Candidates whose status is <see cref="RegistryRevisionStatus.Revoked"/> are never
    /// selected for playback.
    /// </summary>
    public string? Status { get; init; }
}

/// <summary>Deserialized response of the registry <c>POST /matches</c> endpoint (spec §8).</summary>
public sealed record RegistryMatchesResponse
{
    public IReadOnlyList<RegistryMatchCandidate> Results { get; init; } =
        Array.Empty<RegistryMatchCandidate>();
}

/// <summary>Final per-item match result for one library item.</summary>
public sealed record RegistryMatchResult
{
    public required string ItemGuid { get; init; }

    /// <summary>Best outcome across registry candidates, per <see cref="Matching.EditionMatchPredicate"/>.</summary>
    public Matching.MatchOutcome Outcome { get; init; } = Matching.MatchOutcome.Incompatible;

    public string? FilterId { get; init; }

    public string? RevisionId { get; init; }

    /// <summary>Non-null when the lookup failed for this item (error, not a crash).</summary>
    public string? Error { get; init; }

    /// <summary>True when the result was produced locally with no registry traffic.</summary>
    public bool NoNetworkLookup { get; init; }

    /// <summary>
    /// True when one or more registry candidates for this item were deselected because
    /// their revision status is REVOKED (PLG-054) — playback falls back per PLG-040
    /// (next-best candidate, or none) instead of binding the revoked revision.
    /// </summary>
    public bool RevokedDeselected { get; init; }

    /// <summary>
    /// Freshness of the bound revision's cached data (PLG-054), derived from the filter
    /// cache age: <see cref="RegistryFreshness.Stale"/> when the cached entry is older than
    /// the cache TTL, <see cref="RegistryFreshness.Unknown"/> when no cache entry exists
    /// (freshness cannot be determined). Model surface only — the stale banner lands later.
    /// </summary>
    public RegistryFreshness Freshness { get; init; } = RegistryFreshness.Unknown;

    /// <summary>Age of the cached entry backing this result, when known (null = unknown).</summary>
    public TimeSpan? CacheAge { get; init; }
}

/// <summary>Freshness of cached revision data (PLG-054).</summary>
public enum RegistryFreshness
{
    /// <summary>Freshness cannot be determined (no cache entry / not yet fetched).</summary>
    Unknown,

    /// <summary>Backed by a cache entry within the freshness window.</summary>
    Fresh,

    /// <summary>Backed by a cache entry older than the TTL — the status surface may show a stale banner.</summary>
    Stale
}

/// <summary>
/// Result of resolving a single revision through <see cref="RegistryMatchService"/>
/// (PLG-054): conditional (If-None-Match) fetch, revocation gating and cache-freshness.
/// </summary>
public sealed record RegistryRevisionResolution
{
    public required string FilterId { get; init; }

    public required string RevisionId { get; init; }

    /// <summary>True when the server answered 304 — the cached document is still current; nothing was downloaded.</summary>
    public bool NotModified { get; init; }

    /// <summary>True when the revision's status is REVOKED — it was deselected and MUST NOT be bound for playback (PLG-040 fallback).</summary>
    public bool Revoked { get; init; }

    /// <summary>True when a REVOKED candidate was deselected on this resolution.</summary>
    public bool RevokedDeselected => Revoked;

    public string? Status { get; init; }

    public string? ETag { get; init; }

    /// <summary>Document JSON of the fetched revision — null on 304, revocation or cache-fallback.</summary>
    public string? DocumentJson { get; init; }

    public RegistryFreshness Freshness { get; init; } = RegistryFreshness.Unknown;

    /// <summary>Age of the cache entry backing this resolution, when known.</summary>
    public TimeSpan? CacheAge { get; init; }

    /// <summary>Non-null when the network fetch failed and the cached fallback (PLG-040) was used instead.</summary>
    public string? Error { get; init; }
}
