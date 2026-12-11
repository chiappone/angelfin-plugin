using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AngelFin.Plugin.Tests")]

namespace AngelFin.Plugin.Generation.Analysis.Trickplay;

/// <summary>
/// A located Jellyfin trickplay sprite-sheet set for one library item
/// (contract PLG-100a). <c>TileWidth</c>/<c>TileHeight</c> are the sheet GRID
/// dimensions — tiles per row / tiles per column, matching the naming of
/// Jellyfin's <c>TrickplayInfos.TileWidth/TileHeight</c> columns — NOT pixel
/// sizes. Pixel tile dimensions are deliberately absent: whole sheets are
/// encoded for the vision model, nothing is cropped.
/// </summary>
public sealed record TrickplaySheetSet(
    string ItemId,
    string Directory,
    int TileWidth,
    int TileHeight,
    int IntervalMs,
    int ThumbnailCount,
    IReadOnlyList<string> SheetPaths);
