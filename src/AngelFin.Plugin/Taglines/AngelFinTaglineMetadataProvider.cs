using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// Custom metadata provider (Movie / Series / Episode) so a metadata refresh
/// never leaves the tagline indicator inconsistent: it runs AFTER the remote
/// providers merge and right before Jellyfin saves, so the indicator is
/// re-applied when the item is still ready and the recorded original is
/// restored when it is not.
///
/// CONSTRUCTOR MUST STAY TRIVIAL: Jellyfin 12.4 discovers providers from
/// plugin assemblies and ActivatorUtilities-creates every one at startup; a
/// throwing constructor fails the WHOLE plugin. No disk/filter reads here.
/// Every FetchAsync swallows its own errors and returns
/// <see cref="ItemUpdateType.None"/> on any problem.
/// </summary>
public sealed class AngelFinTaglineMetadataProvider :
    ICustomMetadataProvider<Movie>,
    ICustomMetadataProvider<Series>,
    ICustomMetadataProvider<Episode>
{
    private readonly TaglineIndicatorService? _service;

    public AngelFinTaglineMetadataProvider()
    {
        // Trivial, defensive: never touch disk, filters or state here.
        _service = null;
    }

    public AngelFinTaglineMetadataProvider(TaglineIndicatorService service)
    {
        // Trivial, defensive: never touch disk, filters or state here.
        _service = service;
    }

    public string Name => "AngelFin filter ready indicator";

    public Task<ItemUpdateType> FetchAsync(
        Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        FetchCoreAsync(item, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(
        Series item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        FetchCoreAsync(item, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(
        Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        FetchCoreAsync(item, cancellationToken);

    private async Task<ItemUpdateType> FetchCoreAsync(BaseItem item, CancellationToken cancellationToken)
    {
        try
        {
            var service = _service ?? Api.AngelFinRuntime.TaglineIndicator;
            if (service is null || item is null)
            {
                return ItemUpdateType.None;
            }

            return await service.ApplyOnRefreshAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never throw into the metadata refresh pipeline.
            return ItemUpdateType.None;
        }
    }
}
