using System;
using System.Collections.Generic;
using System.Threading;
using AngelFin.Plugin.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// Jellyfin-backed <see cref="IJellyfinLibrarySource"/> (PLG-043/PLG-044):
/// enumerates non-folder, non-virtual items from <c>ILibraryManager</c> and
/// maps them onto <see cref="LibraryItemInfo"/>. This is the adapter half of
/// the discovery layer — the inventory logic itself stays Jellyfin-agnostic.
/// </summary>
public sealed class JellyfinLibrarySource : IJellyfinLibrarySource
{
    private readonly ILibraryManager _libraryManager;

    public JellyfinLibrarySource(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
    }

    public IReadOnlyList<LibraryItemInfo> GetLibraryItems(IReadOnlyCollection<string>? libraryIds = null)
    {
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IsFolder = false,
            IsVirtualItem = false
        };

        var items = _libraryManager.GetItemList(query);
        var result = new List<LibraryItemInfo>(items.Count);
        foreach (var item in items)
        {
            var info = MapItem(item);
            if (info is not null)
            {
                result.Add(info);
            }
        }

        return result;
    }

    private static LibraryItemInfo? MapItem(BaseItem item)
    {
        var guid = item.Id.ToString("N");
        if (string.IsNullOrEmpty(guid))
        {
            return null;
        }

        return new LibraryItemInfo
        {
            ItemGuid = guid,
            Title = item.Name,
            Year = item.ProductionYear,
            MediaType = item.MediaType.ToString(),
            RuntimeMs = item.RunTimeTicks is { } ticks ? ticks / TimeSpan.TicksPerMillisecond : null,
            ProviderIds = item.ProviderIds is { Count: > 0 }
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };
    }
}
