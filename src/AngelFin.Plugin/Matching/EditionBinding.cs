using System;
using System.Text.Json.Serialization;

namespace AngelFin.Plugin.Matching;

/// <summary>Edition details captured at bind time (what the binding was validated against).</summary>
public sealed record EditionDetails
{
    [JsonPropertyName("runtimeMs")]
    public long? RuntimeMs { get; set; }

    /// <summary>The playing file's runtime at bind time (detects file changes, PLG-022).</summary>
    [JsonPropertyName("itemRuntimeMs")]
    public long? ItemRuntimeMs { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("tmdbId")]
    public string? TmdbId { get; set; }
}

/// <summary>
/// A persisted filter ↔ media-source binding (PLG-022, spec §3.3). Records which filter
/// revision was bound to which Jellyfin item + media source, with the match outcome at
/// bind time and the edition details the binding was validated against. A runtime change
/// greater than the tolerance, or a file/edition change, invalidates the binding
/// (revalidate via <see cref="EditionMatchPredicate"/>).
/// </summary>
public sealed record EditionBinding
{
    [JsonPropertyName("itemGuid")]
    public required Guid ItemGuid { get; init; }

    [JsonPropertyName("mediaSourceId")]
    public required string MediaSourceId { get; init; }

    [JsonPropertyName("filterId")]
    public required string FilterId { get; init; }

    [JsonPropertyName("revisionId")]
    public string? RevisionId { get; init; }

    [JsonPropertyName("matchOutcome")]
    public required MatchOutcome MatchOutcome { get; init; }

    [JsonPropertyName("boundAtUtc")]
    public required DateTimeOffset BoundAtUtc { get; init; }

    [JsonPropertyName("edition")]
    public EditionDetails? Edition { get; init; }
}
