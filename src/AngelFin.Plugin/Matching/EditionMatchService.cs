using System;
using System.Collections.Generic;
using System.Globalization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Session;

namespace AngelFin.Plugin.Matching;

/// <summary>
/// The full edition-matching decision for a playing item against one filter
/// document (PLG-020 + PLG-021 + PLG-022, spec §3.3). Combines:
/// work resolution (ProviderIds authoritative, title+year low-confidence),
/// the strict predicate, and revalidation of a persisted user-accepted binding.
/// </summary>
public sealed record EditionMatchDecision
{
    /// <summary>Predicate outcome against the document's edition.</summary>
    public required MatchOutcome Outcome { get; init; }

    /// <summary>
    /// True when the session may enforce (send commands): confirmed match, or an
    /// unconfirmed match covered by a still-valid user-accepted binding.
    /// </summary>
    public required bool EnforceAllowed { get; init; }

    /// <summary>Human-readable reason for the decision (log lines).</summary>
    public required string Reason { get; init; }

    /// <summary>True when the item was resolved via the title+year fallback (low confidence).</summary>
    public bool LowConfidenceResolution { get; init; }

    /// <summary>True when enforcement is allowed via a revalidated persisted binding.</summary>
    public bool FromAcceptedBinding { get; init; }

    /// <summary>The persisted binding consulted (null when none existed).</summary>
    public EditionBinding? Binding { get; init; }

    public static EditionMatchDecision NoMatch(string reason) => new()
    {
        Outcome = MatchOutcome.Incompatible,
        EnforceAllowed = false,
        Reason = reason
    };
}

/// <summary>
/// Pure edition-matching service (PLG-020/021/022). Stateless; unit-testable
/// without a live server. The coordinator calls <see cref="Decide"/> per
/// (snapshot, filter document) pair and enforces only when
/// <see cref="EditionMatchDecision.EnforceAllowed"/> is true.
/// </summary>
public static class EditionMatchService
{
    /// <summary>
    /// Decide whether <paramref name="snapshot"/> may play under
    /// <paramref name="document"/>'s plan, consulting an optional persisted
    /// binding for revalidation. <paramref name="onLowConfidence"/> is invoked
    /// (at most once) when the item could only be resolved via the
    /// title+year fallback so adapters can log resolution=low-confidence.
    /// </summary>
    public static EditionMatchDecision Decide(
        SessionSnapshot snapshot,
        FilterDocument document,
        EditionBinding? binding = null,
        Action<string>? onLowConfidence = null)
    {
        // PLG-020: merge the mapped snapshot provider ids (TmdbId/ImdbId come
        // from the item's ProviderIds via the mapper) so both shapes feed the
        // authoritative resolution path.
        var providerIds = snapshot.ProviderIds;
        if (!string.IsNullOrWhiteSpace(snapshot.TmdbId) || !string.IsNullOrWhiteSpace(snapshot.ImdbId))
        {
            var merged = providerIds is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(providerIds, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(snapshot.TmdbId))
            {
                merged.TryAdd("Tmdb", snapshot.TmdbId);
            }

            if (!string.IsNullOrWhiteSpace(snapshot.ImdbId))
            {
                merged.TryAdd("Imdb", snapshot.ImdbId);
            }

            providerIds = merged;
        }

        var resolution = WorkResolver.Resolve(
            providerIds, snapshot.Title, snapshot.ProductionYear, onLowConfidence);

        var documentTmdbId = document.Work.TmdbId?.ToString(CultureInfo.InvariantCulture);
        var editionRuntimeMs = document.Edition.RuntimeMs > 0 ? document.Edition.RuntimeMs : (long?)null;

        var outcome = EditionMatchPredicate.Match(
            resolution.TmdbId,
            snapshot.RuntimeMs,
            localEditionLabel: null, // the item does not declare an edition label; gate only applies when both sides do
            documentTmdbId,
            editionRuntimeMs,
            document.Edition.Name);

        switch (outcome)
        {
            case MatchOutcome.Confirmed:
                return new EditionMatchDecision
                {
                    Outcome = MatchOutcome.Confirmed,
                    EnforceAllowed = true,
                    Reason = $"tmdb id + runtime confirmed (Δ{snapshot.RuntimeMs - editionRuntimeMs} ms)",
                    LowConfidenceResolution = !resolution.IsConfirmed,
                    Binding = binding
                };

            case MatchOutcome.Incompatible:
                return new EditionMatchDecision
                {
                    Outcome = MatchOutcome.Incompatible,
                    EnforceAllowed = false,
                    Reason = resolution.Confidence == WorkResolutionConfidence.TitleYearFallback
                        ? "no TMDB id on item (title+year fallback is low-confidence — never enforced)"
                        : resolution.Confidence == WorkResolutionConfidence.None
                            ? "item could not be resolved to a work"
                            : "TMDB id mismatch",
                    LowConfidenceResolution = resolution.Confidence == WorkResolutionConfidence.TitleYearFallback
                };

            default:
                // Id matched but runtime/label disagrees: enforcement requires a
                // still-valid user-accepted binding (PLG-022 revalidation).
                var predicateReason = snapshot.RuntimeMs is null || editionRuntimeMs is null
                    ? "runtime missing on " + (snapshot.RuntimeMs is null ? "item" : "filter edition")
                    : $"runtime mismatch (item {snapshot.RuntimeMs} ms vs edition {editionRuntimeMs} ms, Δ{Math.Abs(snapshot.RuntimeMs!.Value - editionRuntimeMs!.Value)} ms > {EditionMatchPredicate.RuntimeToleranceMs} ms)";

                if (binding is not null && IsBindingValid(binding, document, documentTmdbId, snapshot.RuntimeMs))
                {
                    return new EditionMatchDecision
                    {
                        Outcome = MatchOutcome.Unconfirmed,
                        EnforceAllowed = true,
                        Reason = predicateReason + " — enforced via accepted binding " + binding.FilterId,
                        FromAcceptedBinding = true,
                        Binding = binding
                    };
                }

                var staleReason = binding is null
                    ? predicateReason + " — no accepted binding"
                    : predicateReason + " — accepted binding is STALE (edition/file changed since bind)";

                return new EditionMatchDecision
                {
                    Outcome = MatchOutcome.Unconfirmed,
                    EnforceAllowed = false,
                    Reason = staleReason,
                    LowConfidenceResolution = resolution.Confidence == WorkResolutionConfidence.TitleYearFallback,
                    Binding = binding
                };
        }
    }

    /// <summary>
    /// Revalidate a persisted binding (PLG-022): the binding is valid only when
    /// it still points at the same filter revision AND the edition it was bound
    /// against still agrees with the document's edition AND the item's current
    /// runtime (a runtime change &gt; tolerance, e.g. a different file, invalidates it).
    /// </summary>
    public static bool IsBindingValid(
        EditionBinding binding,
        FilterDocument document,
        string? documentTmdbId,
        long? localRuntimeMs)
    {
        if (!string.Equals(binding.FilterId, document.FilterId, StringComparison.Ordinal))
        {
            return false; // bound to a different filter
        }

        if (binding.RevisionId is not null
            && document.RevisionId is not null
            && !string.Equals(binding.RevisionId, document.RevisionId, StringComparison.Ordinal))
        {
            return false; // revision changed since the binding was accepted
        }

        var edition = binding.Edition;
        if (edition is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(documentTmdbId)
            && !string.Equals(edition.TmdbId, documentTmdbId, StringComparison.OrdinalIgnoreCase))
        {
            return false; // edition/work changed
        }

        var documentRuntimeMs = document.Edition.RuntimeMs > 0 ? document.Edition.RuntimeMs : (long?)null;

        // Filter document's edition changed since bind time (file change).
        if (documentRuntimeMs is long docRuntime
            && edition.RuntimeMs is long boundDocRuntime
            && Math.Abs(boundDocRuntime - docRuntime) > EditionMatchPredicate.RuntimeToleranceMs)
        {
            return false;
        }

        // Playing file changed since bind time (item runtime differs from the
        // runtime captured when the binding was accepted).
        var boundItemRuntime = edition.ItemRuntimeMs ?? edition.RuntimeMs;
        if (localRuntimeMs is long localRuntime
            && boundItemRuntime is long boundLocalRuntime
            && boundLocalRuntime > 0
            && Math.Abs(boundLocalRuntime - localRuntime) > EditionMatchPredicate.RuntimeToleranceMs)
        {
            return false;
        }

        return true;
    }
}
