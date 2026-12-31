using System;
using System.Globalization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Wave 7: automatically accepts the edition binding for a title whose local
/// copy differs from the filter edition (runtime gap &gt; the 60 s match
/// tolerance) once timing synchronization produced a passing result. Pure
/// decision logic plus the binding-store write; never throws.
/// </summary>
public static class AutoBindingService
{
    private const long RuntimeStaleToleranceMs = 1500;

    /// <summary>
    /// Attempts to persist an accepted <see cref="EditionBinding"/> for the key.
    /// Returns true only when a binding was written by this call (an existing
    /// valid binding is an idempotent no-op returning false).
    /// </summary>
    public static bool TryAccept(
        SynchronizationKey key,
        FilterDocument timeline,
        SynchronizationResult result,
        long? localRuntimeMs,
        string filterTmdbId,
        string? itemTmdbId,
        SynchronizationSettings settings,
        Action<string> warn)
    {
        try
        {
            if (key is null || timeline is null || result is null || settings is null)
            {
                return false;
            }

            if (!settings.AutoAcceptBinding)
            {
                return false;
            }

            if (result.Status is not (SynchronizationState.AlreadyAligned
                or SynchronizationState.ConstantOffset
                or SynchronizationState.LinearDrift))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(filterTmdbId))
            {
                return false;
            }

            // Never bind on a guess: the item tmdb id must be known and match.
            if (string.IsNullOrWhiteSpace(itemTmdbId)
                || !string.Equals(itemTmdbId.Trim(), filterTmdbId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (result.Confidence < settings.MinConfidence)
            {
                return false;
            }

            if (Math.Abs(result.OffsetMs) > settings.MaxAutomaticOffsetMs)
            {
                return false;
            }

            if (Math.Abs(result.ScaleFactor - 1.0) > settings.MaxAutomaticScaleDelta)
            {
                return false;
            }

            if (result.ScaleFactor != 1.0 && !settings.EnableDriftCorrection)
            {
                return false;
            }

            // Stale result (algorithm/settings version or runtime drift).
            if (result.AlgorithmVersion != settings.AlgorithmVersion
                || result.SettingsVersion != settings.SettingsVersion)
            {
                return false;
            }

            if (localRuntimeMs is not long runtimeMs || runtimeMs <= 0)
            {
                return false;
            }

            if (result.LocalRuntimeMs is long resultRuntime
                && Math.Abs(resultRuntime - runtimeMs) > RuntimeStaleToleranceMs)
            {
                return false;
            }

            // Only bind when the edition match is Unconfirmed because of a
            // runtime gap; within tolerance a Confirmed match already enforces.
            var editionRuntimeMs = timeline.Edition?.RuntimeMs;
            if (editionRuntimeMs is not long docRuntime || docRuntime <= 0)
            {
                return false;
            }

            if (Math.Abs(runtimeMs - docRuntime) <= EditionMatchPredicate.RuntimeToleranceMs)
            {
                return false;
            }

            var store = Api.AngelFinRuntime.BindingStore;
            if (store is null)
            {
                return false;
            }

            var existing = store.Get(key.MediaItemId, key.MediaSourceId ?? string.Empty);
            if (existing is not null)
            {
                // Never overwrite an existing binding for a different filter.
                if (!string.Equals(existing.FilterId, key.FilterId, StringComparison.Ordinal))
                {
                    return false;
                }

                if (EditionMatchService.IsBindingValid(existing, timeline, filterTmdbId.Trim(), runtimeMs))
                {
                    // Idempotent: a valid binding already covers this edition.
                    return false;
                }
            }

            store.Save(new EditionBinding
            {
                ItemGuid = key.MediaItemId,
                MediaSourceId = key.MediaSourceId ?? string.Empty,
                FilterId = key.FilterId,
                RevisionId = key.RevisionId,
                MatchOutcome = MatchOutcome.Unconfirmed,
                BoundAtUtc = DateTimeOffset.UtcNow,
                Edition = new EditionDetails
                {
                    RuntimeMs = docRuntime,
                    ItemRuntimeMs = runtimeMs,
                    Label = timeline.Edition?.Name,
                    TmdbId = filterTmdbId.Trim()
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            try
            {
                warn?.Invoke(string.Create(
                    CultureInfo.InvariantCulture,
                    $"auto-binding failed for item {key?.MediaItemId:D} filter {key?.FilterId} ({ex.GetType().Name}: {ex.Message})"));
            }
            catch
            {
                // Never throw into analysis/request paths.
            }

            return false;
        }
    }
}
