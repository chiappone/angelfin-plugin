using System;
using System.IO;
using SkiaSharp;

namespace AngelFin.Plugin.Generation.Analysis.Trickplay;

/// <summary>
/// Crops ONE trickplay tile out of a Jellyfin sprite sheet and encodes it as a
/// small JPEG — the reviewer evidence thumbnail the plugin attaches to a
/// PENDING_REVIEW Community revision. The review queue shows one of these per
/// vision hit so a reviewer can confirm a vision skip segment is real without
/// leaving the review page.
///
/// Uses SkiaSharp (MIT), which the Jellyfin 12.4 server already ships and
/// loads; the plugin does not bundle its own copy. Everything here is
/// best-effort: any missing sheet, unreadable image, bad geometry or encode
/// failure yields null (never throws) — evidence must never fail generation.
/// </summary>
public static class TrickplayTileCropper
{
    /// <summary>Max width of an evidence thumbnail in pixels (height follows the tile aspect).</summary>
    public const int DefaultMaxWidthPx = 320;

    /// <summary>Registry hard cap per evidence image — frames over this are re-encoded at lower quality or skipped.</summary>
    public const int DefaultMaxBytes = 60 * 1024;

    private static readonly int[] JpegQualities = [72, 55, 40, 25, 15];

    /// <summary>
    /// Crops the tile covering <paramref name="hitMs"/> from its sheet, scales
    /// it down to at most <paramref name="maxWidthPx"/>, and encodes a JPEG of
    /// at most <paramref name="maxBytes"/> bytes (lower quality until it fits).
    /// Returns null when the set/sheet/tile is unavailable or unreadable.
    /// </summary>
    public static byte[]? CropTileJpeg(
        TrickplaySheetSet? set,
        long hitMs,
        int maxWidthPx = DefaultMaxWidthPx,
        int maxBytes = DefaultMaxBytes)
    {
        if (set is null || set.IntervalMs <= 0 || set.TileWidth <= 0 || set.TileHeight <= 0 ||
            set.ThumbnailCount <= 0 || set.SheetPaths.Count == 0 || hitMs < 0 ||
            maxWidthPx <= 0 || maxBytes <= 0)
        {
            return null;
        }

        try
        {
            var tilesPerSheet = (long)set.TileWidth * set.TileHeight;
            var tileIndex = hitMs / set.IntervalMs;
            var lastTile = (long)set.ThumbnailCount - 1;
            if (tileIndex > lastTile)
            {
                tileIndex = lastTile; // hit past the end clamps to the final thumbnail
            }

            var sheetIndex = (int)(tileIndex / tilesPerSheet);
            if (sheetIndex < 0 || sheetIndex >= set.SheetPaths.Count)
            {
                return null;
            }

            var within = (int)(tileIndex % tilesPerSheet);
            var row = within / set.TileWidth;
            var col = within % set.TileWidth;

            var sheetPath = set.SheetPaths[sheetIndex];
            if (string.IsNullOrWhiteSpace(sheetPath) || !File.Exists(sheetPath))
            {
                return null;
            }

            var sheetBytes = File.ReadAllBytes(sheetPath);
            if (sheetBytes.Length == 0)
            {
                return null;
            }

            using var sheet = SKBitmap.Decode(sheetBytes);
            if (sheet is null || sheet.Width <= 0 || sheet.Height <= 0)
            {
                return null;
            }

            // Geometry comes from the ACTUAL sheet: the grid in the metadata is
            // cols x rows of tiles; pixel size is the sheet divided by the grid.
            var tileWidthPx = sheet.Width / set.TileWidth;
            var tileHeightPx = sheet.Height / set.TileHeight;
            if (tileWidthPx <= 0 || tileHeightPx <= 0)
            {
                return null;
            }

            var src = new SKRectI(
                col * tileWidthPx, row * tileHeightPx,
                (col + 1) * tileWidthPx, (row + 1) * tileHeightPx);

            var outWidth = Math.Min(tileWidthPx, maxWidthPx);
            var outHeight = Math.Max(1, (int)Math.Round(tileHeightPx * (double)outWidth / tileWidthPx));

            using var dest = new SKBitmap(new SKImageInfo(outWidth, outHeight));
            using (var canvas = new SKCanvas(dest))
            {
                canvas.DrawBitmap(sheet, src, new SKRect(0, 0, outWidth, outHeight), null);
                canvas.Flush();
            }

            using var image = SKImage.FromBitmap(dest);
            foreach (var quality in JpegQualities)
            {
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (data is null || data.Size == 0)
                {
                    continue;
                }

                if (data.Size <= maxBytes)
                {
                    return data.ToArray();
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort evidence: corrupt/broken sheets simply produce no frame.
            return null;
        }
    }
}
