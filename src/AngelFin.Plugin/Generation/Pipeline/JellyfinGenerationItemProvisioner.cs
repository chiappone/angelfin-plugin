using System;
using AngelFin.Plugin.Generation.Pipeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace AngelFin.Plugin.Generation.Pipeline;

/// <summary>
/// Jellyfin adapter for <see cref="IGenerationItemProvisioner"/>: resolves a
/// generation job's item id against <c>ILibraryManager</c> and maps the fields
/// the pipeline needs. Item ids are the "N" GUID format used by
/// LibraryInventory/JellyfinLibrarySource.
/// </summary>
public sealed class JellyfinGenerationItemProvisioner : IGenerationItemProvisioner
{
    private readonly ILibraryManager _libraryManager;

    public JellyfinGenerationItemProvisioner(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
    }

    public GenerationItemInfo? Resolve(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParseExact(itemId, "N", out var guid))
        {
            // Tolerate dashed/full GUID form too.
            if (!Guid.TryParse(itemId, out guid))
            {
                return null;
            }
        }

        var item = _libraryManager.GetItemById(guid) as BaseItem;
        if (item is null)
        {
            return null;
        }

        return new GenerationItemInfo(
            ItemId: item.Id.ToString("N"),
            Title: item.Name ?? string.Empty,
            Year: item.ProductionYear,
            MediaType: item.MediaType.ToString(),
            RuntimeMs: item.RunTimeTicks is { } ticks ? ticks / TimeSpan.TicksPerMillisecond : null,
            ProviderIds: item.ProviderIds is { } ids
                ? new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                    new System.Collections.Generic.Dictionary<string, string>(ids))
                : null);
    }
}
