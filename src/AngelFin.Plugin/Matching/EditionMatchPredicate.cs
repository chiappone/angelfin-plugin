namespace AngelFin.Plugin.Matching;

/// <summary>Result of the v1 edition-matching predicate (PLG-021, spec §3.3).</summary>
public enum MatchOutcome
{
    /// <summary>TMDB id match AND runtime within ±60s (and label match when both declare one).
    /// May drive enforcement.</summary>
    Confirmed,

    /// <summary>Id matched but runtime or edition label disagrees (or either side is missing a
    /// runtime). Enforce only after the user explicitly accepts the binding; otherwise report-only.</summary>
    Unconfirmed,

    /// <summary>No TMDB id match (or either side has no TMDB id to compare).</summary>
    Incompatible
}

/// <summary>
/// v1 edition-matching predicate (PLG-021, spec §3.3). Pure function.
///
/// A match is <see cref="MatchOutcome.Confirmed"/> when the TMDB ids match AND the local runtime
/// is within ±60s of the edition's declared <c>runtimeMs</c>, AND the edition label matches when
/// both sides declare one. Anything else with a matching id is unconfirmed. No id match (including
/// a missing id on either side) is incompatible — never treat a title+year-only resolution as
/// confirmed.
/// </summary>
public static class EditionMatchPredicate
{
    /// <summary>Maximum allowed |local runtime − edition runtime| for a confirmed match.</summary>
    public const long RuntimeToleranceMs = 60_000;

    public static MatchOutcome Match(
        string? localTmdbId,
        long? localRuntimeMs,
        string? localEditionLabel,
        string? editionTmdbId,
        long? editionRuntimeMs,
        string? editionLabel)
    {
        // Id gate: no TMDB id on either side means we cannot establish identity.
        if (string.IsNullOrWhiteSpace(localTmdbId) ||
            string.IsNullOrWhiteSpace(editionTmdbId) ||
            !string.Equals(localTmdbId!.Trim(), editionTmdbId!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return MatchOutcome.Incompatible;
        }

        // Runtime gate: missing runtime on either side can never confirm.
        if (localRuntimeMs is null || editionRuntimeMs is null)
        {
            return MatchOutcome.Unconfirmed;
        }

        if (Math.Abs(localRuntimeMs.Value - editionRuntimeMs.Value) > RuntimeToleranceMs)
        {
            return MatchOutcome.Unconfirmed;
        }

        // Label gate: only compared when BOTH sides declare a label.
        if (!string.IsNullOrWhiteSpace(localEditionLabel) && !string.IsNullOrWhiteSpace(editionLabel) &&
            !string.Equals(localEditionLabel!.Trim(), editionLabel!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return MatchOutcome.Unconfirmed;
        }

        return MatchOutcome.Confirmed;
    }
}
