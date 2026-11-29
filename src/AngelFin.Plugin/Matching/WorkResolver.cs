namespace AngelFin.Plugin.Matching;

/// <summary>
/// Pure item → work resolver (PLG-020, spec §3.3).
///
/// ProviderIds are authoritative. Title+year is a discovery fallback only: the
/// returned resolution is low-confidence and downstream matching must treat it
/// as unconfirmed (never auto-enforce).
/// </summary>
public static class WorkResolver
{
    /// <summary>Resolves a Jellyfin item's provider ids + descriptive metadata to a work.</summary>
    /// <param name="providerIds">Jellyfin ProviderIds dictionary (keys e.g. "Tmdb", "Imdb").</param>
    /// <param name="title">Item title (used only as fallback).</param>
    /// <param name="year">Item release year (used only as fallback).</param>
    /// <param name="onFallback">
    /// Invoked with a diagnostic message when the low-confidence title+year fallback is used,
    /// so adapters can log <c>resolution=low-confidence</c>.
    /// </param>
    public static WorkResolution Resolve(
        IReadOnlyDictionary<string, string>? providerIds,
        string? title,
        int? year,
        Action<string>? onFallback = null)
    {
        var tmdb = Lookup(providerIds, "Tmdb", "TmdbId", "TMDB");
        var imdb = Lookup(providerIds, "Imdb", "ImdbId", "IMDB");

        if (!string.IsNullOrWhiteSpace(tmdb) || !string.IsNullOrWhiteSpace(imdb))
        {
            return new WorkResolution
            {
                TmdbId = NullIfBlank(tmdb),
                ImdbId = NullIfBlank(imdb),
                Confidence = WorkResolutionConfidence.ProviderIds
            };
        }

        if (!string.IsNullOrWhiteSpace(title) && year is int y && y > 0)
        {
            onFallback?.Invoke(
                $"resolution=low-confidence work=unknown title=\"{title}\" year={y} (no provider ids on item)");
            return new WorkResolution
            {
                Title = title,
                Year = y,
                Confidence = WorkResolutionConfidence.TitleYearFallback
            };
        }

        return WorkResolution.None;
    }

    private static string? Lookup(IReadOnlyDictionary<string, string>? providerIds, params string[] keys)
    {
        if (providerIds is null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            foreach (var kvp in providerIds)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    return kvp.Value.Trim();
                }
            }
        }

        return null;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}
