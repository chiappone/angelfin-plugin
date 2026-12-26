using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// Process-facing service for the "AngelFin filter ready" tagline indicator.
///
/// <list type="bullet">
/// <item><see cref="Reconcile"/> runs one idempotent pass over the loaded
/// filter documents (scheduled task + post-action hooks). It is skipped
/// entirely when the filter directory is unset/uninitialized.</item>
/// <item><see cref="ApplyOnRefreshAsync"/> is the custom-metadata-provider
/// hook: keeps a metadata refresh from leaving a stale indicator (applies when
/// ready, restores the recorded original when not ready, idempotent).</item>
/// </list>
///
/// Both paths serialize on one gate and never throw to their callers.
/// </summary>
public sealed class TaglineIndicatorService
{
    private readonly ITaglineLibrary _library;
    private readonly FilterLoader _filterLoader;
    private readonly string? _filterDataDirectory;
    private readonly TaglineStateStore _stateStore;
    private readonly ILogger? _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TaglineReconciler _reconciler;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TaglineIndicatorService(
        ITaglineLibrary library,
        FilterLoader filterLoader,
        string? filterDataDirectory,
        TaglineStateStore stateStore,
        ILogger<TaglineIndicatorService>? logger = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _filterLoader = filterLoader ?? throw new ArgumentNullException(nameof(filterLoader));
        _filterDataDirectory = filterDataDirectory;
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _reconciler = new TaglineReconciler(
            _library,
            _stateStore,
            _utcNow,
            message => _logger?.LogInformation("{Message}", message));
    }

    /// <summary>The configured filter data directory (null/unset = feature idle).</summary>
    public string? FilterDataDirectory => _filterDataDirectory;

    /// <summary>
    /// Run one reconcile pass: apply the indicator to ready items and restore
    /// originals for items that are no longer ready. Skips entirely when the
    /// filter directory is unset/uninitialized; never throws.
    /// </summary>
    public TaglineReconcileSummary Reconcile()
    {
        _gate.Wait();
        try
        {
            if (!FilterDirectoryReady())
            {
                _logger?.LogDebug("AngelFin tagline indicator reconcile skipped: filter directory not initialized");
                return TaglineReconcileSummary.Skip();
            }

            var documents = TryLoadDocuments();
            if (documents is null)
            {
                return TaglineReconcileSummary.Skip();
            }

            return _reconciler.Reconcile(documents);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator reconcile failed");
            return TaglineReconcileSummary.Skip();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Custom-metadata-provider hook run right before Jellyfin saves a
    /// refreshed item (after remote providers merged). Applies the indicator
    /// when ready and restores the recorded original when not ready. Never
    /// throws; returns <see cref="ItemUpdateType.None"/> on any problem or when
    /// nothing changed.
    /// </summary>
    public async Task<ItemUpdateType> ApplyOnRefreshAsync(BaseItem item, CancellationToken cancellationToken)
    {
        try
        {
            if (item is null || !FilterDirectoryReady())
            {
                return ItemUpdateType.None;
            }

            var documents = TryLoadDocuments();
            if (documents is null)
            {
                return ItemUpdateType.None;
            }

            // Never block a metadata refresh behind a long reconcile pass: if a
            // reconcile is running, skip this hook (its next pass re-checks the
            // item anyway) and return None.
            if (!await _gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
            {
                _logger?.LogDebug("AngelFin tagline indicator refresh hook skipped: reconcile in progress");
                return ItemUpdateType.None;
            }

            try
            {
                var described = _library.Describe(item);
                if (described is null || string.IsNullOrWhiteSpace(described.ItemGuid))
                {
                    return ItemUpdateType.None;
                }

                var guid = described.ItemGuid;
                var current = item.Tagline;
                var ready = IsReady(described, item, documents);
                var state = _stateStore.Load();

                if (ready)
                {
                    if (string.Equals(current, TaglineIndicator.AppliedText, StringComparison.Ordinal))
                    {
                        return ItemUpdateType.None;
                    }

                    var now = _utcNow();
                    if (!state.Records.TryGetValue(guid, out var existing))
                    {
                        existing = new TaglineRecord
                        {
                            OriginalTagline = current,
                            AppliedText = TaglineIndicator.AppliedText,
                            AppliedUtc = now
                        };
                    }
                    else
                    {
                        existing = existing with
                        {
                            AppliedText = TaglineIndicator.AppliedText,
                            AppliedUtc = now
                        };
                    }

                    state.Records[guid] = existing;
                    item.Tagline = TaglineIndicator.AppliedText;
                    _stateStore.Save(state);
                    return ItemUpdateType.MetadataEdit;
                }

                // Not ready: restore only when the stored tagline is still ours
                // and a record exists. If the record exists but the tagline was
                // edited away from the indicator, leave the item alone and drop
                // the record (same rule as reconcile). No record → nothing to do.
                if (state.Records.TryGetValue(guid, out var record))
                {
                    var appliedText = string.IsNullOrEmpty(record.AppliedText)
                        ? TaglineIndicator.AppliedText
                        : record.AppliedText;
                    var changed = false;
                    if (string.Equals(current, appliedText, StringComparison.Ordinal))
                    {
                        item.Tagline = record.OriginalTagline;
                        changed = true;
                    }

                    state.Records.Remove(guid);
                    _stateStore.Save(state);
                    return changed ? ItemUpdateType.MetadataEdit : ItemUpdateType.None;
                }

                return ItemUpdateType.None;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator refresh hook failed");
            return ItemUpdateType.None;
        }
    }

    private bool IsReady(
        TaglineItem described,
        BaseItem liveItem,
        IReadOnlyList<FilterDocument> documents)
    {
        try
        {
            switch (described.Kind)
            {
                case TaglineItemKind.Movie:
                    return TaglineReadiness.IsMovieReady(described, documents);

                case TaglineItemKind.Episode:
                    return TaglineReadiness.IsEpisodeReady(described, documents);

                case TaglineItemKind.Series:
                {
                    var episodes = _library.GetEpisodesOfSeries(described.ItemGuid);
                    var anyReady = false;
                    foreach (var episode in episodes)
                    {
                        if (episode is not null && TaglineReadiness.IsEpisodeReady(episode, documents))
                        {
                            anyReady = true;
                            break;
                        }
                    }

                    return anyReady;
                }

                default:
                    return false;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "AngelFin tagline indicator: readiness evaluation failed for {ItemId}", liveItem?.Id);
            return false;
        }
    }

    private bool FilterDirectoryReady() =>
        !string.IsNullOrWhiteSpace(_filterDataDirectory) && Directory.Exists(_filterDataDirectory);

    private IReadOnlyList<FilterDocument>? TryLoadDocuments()
    {
        try
        {
            var result = _filterLoader.LoadFromDirectory();
            return result.Loaded
                .Where(l => l?.Document is not null)
                .Select(l => l.Document)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AngelFin tagline indicator: filter load failed");
            return null;
        }
    }
}
