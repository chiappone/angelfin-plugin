namespace AngelFin.Plugin.Matching;

/// <summary>
/// How confidently a Jellyfin item was resolved to a canonical work (PLG-020, spec §3.3).
/// </summary>
public enum WorkResolutionConfidence
{
    /// <summary>Resolved directly from the item's ProviderIds (Tmdb/Imdb).</summary>
    ProviderIds,

    /// <summary>ProviderIds absent/empty; resolved via title+year fallback. Low confidence —
    /// downstream matching must treat this as unconfirmed and never auto-enforce.</summary>
    TitleYearFallback,

    /// <summary>Could not resolve to a work.</summary>
    None
}

/// <summary>
/// The outcome of resolving a Jellyfin item to a canonical work. Immutable.
/// </summary>
public sealed record WorkResolution
{
    /// <summary>TMDB work id, when available.</summary>
    public string? TmdbId { get; init; }

    /// <summary>IMDb work id, when available.</summary>
    public string? ImdbId { get; init; }

    /// <summary>How the resolution was established.</summary>
    public required WorkResolutionConfidence Confidence { get; init; }

    /// <summary>Item title (populated only for the title+year fallback).</summary>
    public string? Title { get; init; }

    /// <summary>Item release year (populated only for the title+year fallback).</summary>
    public int? Year { get; init; }

    public static WorkResolution None { get; } = new() { Confidence = WorkResolutionConfidence.None };

    /// <summary>True when the resolution came from provider ids and may drive matching.</summary>
    public bool IsConfirmed => Confidence == WorkResolutionConfidence.ProviderIds;
}
