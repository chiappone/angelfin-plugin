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
}
