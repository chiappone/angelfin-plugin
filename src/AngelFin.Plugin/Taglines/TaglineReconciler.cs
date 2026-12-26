using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// One idempotent reconcile pass over the loaded filter documents: computes the
/// ready item set with the existing matching code, applies the indicator to
/// ready items (recording originals in the state file before the first write)
/// and restores originals for items that are no longer ready. Cheap: candidate
/// discovery is bound by the loaded filter count (TMDB-keyed lookups), never a
/// full-library scan.
/// </summary>
public sealed class TaglineReconciler
{
    private readonly ITaglineLibrary _library;
    private readonly TaglineStateStore _stateStore;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;

    public TaglineReconciler(
        ITaglineLibrary library,
        TaglineStateStore stateStore,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    /// <summary>Run one reconcile pass. Idempotent; safe to call any time.</summary>
    public TaglineReconcileSummary Reconcile(IReadOnlyList<FilterDocument> documents)
    {
        documents ??= Array.Empty<FilterDocument>();

        // Group the loaded documents by work TMDB id so candidate lookups stay
        // filter-scoped: only TMDB ids that actually have a loaded document are
        // queried, and each item is evaluated with the same Decide path playback uses.
        var movieDocsByTmdb = new Dictionary<long, List<FilterDocument>>();
        var seriesDocsByTmdb = new Dictionary<long, List<FilterDocument>>();
        foreach (var document in documents)
        {
            if (document?.Work?.TmdbId is not long tmdbId || tmdbId <= 0)
            {
                continue;
            }

            var target = EffectiveTimeline.IsSeriesDocument(document)
                ? seriesDocsByTmdb
                : movieDocsByTmdb;
            if (!target.TryGetValue(tmdbId, out var list))
            {
                list = new List<FilterDocument>();
                target[tmdbId] = list;
            }

            list.Add(document);
        }

        var ready = new Dictionary<string, TaglineItem>(StringComparer.OrdinalIgnoreCase);

        if (movieDocsByTmdb.Count > 0)
        {
            var movies = _library.GetMovieCandidates(movieDocsByTmdb.Keys.ToArray());
            foreach (var movie in movies)
            {
                if (movie is null || movie.Kind != TaglineItemKind.Movie || string.IsNullOrWhiteSpace(movie.ItemGuid))
                {
                    continue;
                }

                if (!TryParseTmdb(movie.TmdbId, out var tmdbId)
                    || !movieDocsByTmdb.TryGetValue(tmdbId, out var docs))
                {
                    continue;
                }

                if (TaglineReadiness.IsMovieReady(movie, docs))
                {
                    ready[movie.ItemGuid] = movie;
                }
            }
        }

        if (seriesDocsByTmdb.Count > 0)
        {
            var seriesCandidates = _library.GetSeriesCandidates(seriesDocsByTmdb.Keys.ToArray());
            foreach (var candidate in seriesCandidates)
            {
                if (candidate?.Series is null)
                {
                    continue;
                }

                if (!TryParseTmdb(candidate.Series.TmdbId, out var tmdbId)
                    || !seriesDocsByTmdb.TryGetValue(tmdbId, out var docs))
                {
                    continue;
                }

                var anyReady = false;
                foreach (var episode in candidate.Episodes ?? Array.Empty<TaglineItem>())
                {
                    if (episode is null || episode.Kind != TaglineItemKind.Episode
                        || string.IsNullOrWhiteSpace(episode.ItemGuid))
                    {
                        continue;
                    }

                    if (TaglineReadiness.IsEpisodeReady(episode, docs))
                    {
                        ready[episode.ItemGuid] = episode;
                        anyReady = true;
                    }
                }

                if (anyReady && !string.IsNullOrWhiteSpace(candidate.Series.ItemGuid))
                {
                    ready[candidate.Series.ItemGuid] = candidate.Series;
                }
            }
        }

        return ApplyAndRestore(ready, documents.Count);
    }

    private TaglineReconcileSummary ApplyAndRestore(
        IReadOnlyDictionary<string, TaglineItem> ready, int documentCount)
    {
        var state = _stateStore.Load();
        var now = _utcNow();
        var applied = 0;
        var restored = 0;
        var unchanged = 0;
        var skipped = 0;

        // Phase 1 — capture the original taglines for every ready item that
        // needs the indicator, WITHOUT writing any tagline yet. New records get
        // the item's current tagline; an existing record's original is never
        // overwritten. These originals are persisted BEFORE the first write.
        var pendingApply = new List<(string Guid, bool Created)>();
        foreach (var pair in ready.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var guid = pair.Key;
            var live = _library.GetItem(guid);
            if (live is null)
            {
                skipped++;
                continue;
            }

            if (string.Equals(live.Tagline, TaglineIndicator.AppliedText, StringComparison.Ordinal))
            {
                unchanged++;
                continue;
            }

            var created = !state.Records.ContainsKey(guid);
            if (created)
            {
                state.Records[guid] = new TaglineRecord
                {
                    OriginalTagline = live.Tagline,
                    AppliedText = TaglineIndicator.AppliedText,
                    AppliedUtc = now
                };
            }

            pendingApply.Add((guid, created));
        }

        // Also classify records whose item is not in the ready set: restore only
        // when the stored tagline is still exactly ours (a user-edited tagline
        // differs from appliedText and is left alone; the record is dropped).
        var pendingRestore = new List<(string Guid, string? OriginalTagline)>();
        var toRemove = new List<string>();
        var notReady = state.Records.Keys
            .Where(guid => !ready.ContainsKey(guid))
            .OrderBy(guid => guid, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var guid in notReady)
        {
            var record = state.Records[guid];
            var live = _library.GetItem(guid);
            if (live is null)
            {
                toRemove.Add(guid);
                skipped++;
                continue;
            }

            var appliedText = string.IsNullOrEmpty(record.AppliedText)
                ? TaglineIndicator.AppliedText
                : record.AppliedText;
            if (!string.Equals(live.Tagline, appliedText, StringComparison.Ordinal))
            {
                // User edited (or already restored) — leave the item alone, drop the record.
                toRemove.Add(guid);
                skipped++;
                continue;
            }

            pendingRestore.Add((guid, record.OriginalTagline));
        }

        foreach (var guid in toRemove)
        {
            state.Records.Remove(guid);
        }

        // Persist captured originals (and dropped records) BEFORE the first
        // tagline write so a crash mid-pass can never lose an original tagline.
        _stateStore.Save(state);

        // Phase 2 — apply the indicator to ready items.
        foreach (var (guid, created) in pendingApply)
        {
            if (_library.UpdateTagline(guid, TaglineIndicator.AppliedText))
            {
                state.Records[guid] = state.Records[guid] with
                {
                    AppliedText = TaglineIndicator.AppliedText,
                    AppliedUtc = now
                };
                applied++;
            }
            else
            {
                if (created)
                {
                    state.Records.Remove(guid);
                }

                skipped++;
            }
        }

        // Phase 3 — restore originals for items that are no longer ready.
        foreach (var (guid, originalTagline) in pendingRestore)
        {
            if (_library.UpdateTagline(guid, originalTagline))
            {
                restored++;
                state.Records.Remove(guid);
            }
            else
            {
                skipped++;
            }
        }

        _stateStore.Save(state);

        var summary = new TaglineReconcileSummary(
            Applied: applied,
            Restored: restored,
            Unchanged: unchanged,
            Skipped: skipped,
            Ready: ready.Count,
            Documents: documentCount);
        _log?.Invoke(
            $"AngelFin tagline indicator reconcile: applied={applied} restored={restored} " +
            $"unchanged={unchanged} skipped={skipped} ready={ready.Count} documents={documentCount}");
        return summary;
    }

    private static bool TryParseTmdb(string? value, out long tmdbId)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out tmdbId)
            && tmdbId > 0)
        {
            return true;
        }

        tmdbId = 0;
        return false;
    }
}
