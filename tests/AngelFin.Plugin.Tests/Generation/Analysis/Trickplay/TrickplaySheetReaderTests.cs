using AngelFin.Plugin.Generation.Analysis.Trickplay;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Trickplay;

/// <summary>
/// Trickplay sprite-sheet reader tests (PLG-100a). Fixture sheets + metadata
/// JSON are written to a temp directory per test. Geometry comes from the
/// ACTUAL metadata (8x8 grid, non-320 tile pixels, custom 4000 ms interval) —
/// Jellyfin defaults (10x10 / 320 px / 5000 ms) are never assumed.
/// </summary>
public sealed class TrickplaySheetReaderTests : IDisposable
{
    private const string TinyJpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wAARCAAYACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDCooorzj7EKKKKACiiigAooooA/9k=";

    private readonly string _root;
    private readonly TrickplaySheetReader _reader = new();

    public TrickplaySheetReaderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "angelfin-trickplay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static byte[] TinyJpeg() => Convert.FromBase64String(TinyJpegBase64);

    private string WriteSidecar(string relativeDir, int cols, int rows, int tileWidthPx,
        int tileHeightPx, int intervalMs, int thumbnailCount)
    {
        var dir = Path.Combine(_root, relativeDir);
        Directory.CreateDirectory(dir);
        var json = "{\"tileWidth\":" + cols + ",\"tileHeight\":" + rows +
                   ",\"width\":" + tileWidthPx + ",\"height\":" + tileHeightPx +
                   ",\"interval\":" + intervalMs + ",\"thumbnailCount\":" + thumbnailCount + "}";
        File.WriteAllText(Path.Combine(dir, "metadata.json"), json);
        return dir;
    }

    private TrickplaySheetSet? LocateStandard()
    {
        WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            cols: 8, rows: 8, tileWidthPx: 236, tileHeightPx: 132,
            intervalMs: 4000, thumbnailCount: 100);
        return _reader.Locate(_root, "it-item-1234");
    }

    [Fact]
    public void Locate_ParsesActualGeometry_FromSidecarMetadata()
    {
        var dir = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            cols: 8, rows: 8, tileWidthPx: 236, tileHeightPx: 132,
            intervalMs: 4000, thumbnailCount: 57);
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), TinyJpeg());

        var set = _reader.Locate(_root, "it-item-1234");

        Assert.NotNull(set);
        Assert.Equal("it-item-1234", set!.ItemId);
        Assert.Equal(dir, set.Directory);
        Assert.Equal(8, set.TileWidth);
        Assert.Equal(8, set.TileHeight);
        Assert.Equal(4000, set.IntervalMs);
        Assert.Equal(57, set.ThumbnailCount);
        var sheet = Assert.Single(set.SheetPaths);
        Assert.Equal(Path.Combine(dir, "0.jpg"), sheet);
    }

    [Fact]
    public void Locate_PrefersLargestWidthVariant()
    {
        WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);
        var wide = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "480 - 10x10"),
            10, 10, 320, 180, 4000, 57);

        var set = _reader.Locate(_root, "it-item-1234");

        Assert.NotNull(set);
        Assert.Equal(wide, set!.Directory);
        Assert.Equal(10, set.TileWidth);
        Assert.Equal(10, set.TileHeight);
    }

    [Fact]
    public void Locate_HandlesShardedLayout_WithShardPrefixDirectory()
    {
        // Real Jellyfin layout: trickplay/<itemId[0..2]>/<itemId>/<variant>/
        var dir = WriteSidecar(Path.Combine("trickplay", "it", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);

        var set = _reader.Locate(_root, "it-item-1234");

        Assert.NotNull(set);
        Assert.Equal(dir, set!.Directory);
    }

    [Fact]
    public void Locate_MissingItem_ReturnsNull()
    {
        Assert.Null(_reader.Locate(_root, "does-not-exist"));
    }

    [Fact]
    public void Locate_NullOrEmptyArguments_ReturnNull()
    {
        Assert.Null(_reader.Locate(_root, ""));
        Assert.Null(_reader.Locate("", "it-item-1234"));
    }

    [Fact]
    public void Locate_VariantWithoutMetadata_ReturnsNull_NeverAssumesDefaults()
    {
        var dir = Path.Combine(_root, "trickplay", "it-item-1234", "320 - 10x10");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), TinyJpeg());

        // No sidecar and no jellyfin.db: grid/interval/count are unknowable —
        // must return null rather than assume Jellyfin defaults.
        Assert.Null(_reader.Locate(_root, "it-item-1234"));
    }

    [Fact]
    public void Locate_SidecarWithoutInterval_ReturnsNull_NeverAssumesDefaultInterval()
    {
        var dir = Path.Combine(_root, "trickplay", "it-item-1234", "320 - 8x8");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "metadata.json"),
            "{\"tileWidth\":8,\"tileHeight\":8,\"thumbnailCount\":57}");

        Assert.Null(_reader.Locate(_root, "it-item-1234"));
    }

    [Fact]
    public void Locate_ZeroThumbnailCount_ReturnsNull()
    {
        WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 0);

        Assert.Null(_reader.Locate(_root, "it-item-1234"));
    }

    [Fact]
    public void SheetPaths_CountDerivedFromThumbnailCount_AndActualGrid()
    {
        // 100 tiles on an 8x8 grid (64 per sheet) -> 2 sheets, NOT 1 (10x10 default).
        var set = LocateStandard();

        Assert.NotNull(set);
        Assert.Equal(2, set!.SheetPaths.Count);
        Assert.Equal(Path.Combine(_root, "trickplay", "it-item-1234", "320 - 8x8", "1.jpg"),
            set.SheetPaths[1]);
    }

    [Fact]
    public void FramesBetween_SingleTileWindow()
    {
        var set = LocateStandard()!;

        var frames = _reader.FramesBetween(set, 0, 4000);

        var frame = Assert.Single(frames);
        Assert.Equal(0, frame.TimestampMs);
        Assert.Equal(0, frame.TileIndex);
        Assert.Equal(set.SheetPaths[0], frame.SheetPath);
        Assert.Equal(0, frame.TileRow);
        Assert.Equal(0, frame.TileColumn);
    }

    [Fact]
    public void FramesBetween_WindowStraddlingTileBoundary_IncludesBothTiles()
    {
        var set = LocateStandard()!;

        var frames = _reader.FramesBetween(set, 3999, 4001);

        Assert.Equal(2, frames.Count);
        Assert.Equal(0, frames[0].TileIndex);
        Assert.Equal(1, frames[1].TileIndex);
    }

    [Fact]
    public void FramesBetween_BoundaryStartAndEnd_SelectsExactTile()
    {
        var set = LocateStandard()!;

        // [8000, 12000) is exactly tile 2's window with the 4000 ms interval.
        var frames = _reader.FramesBetween(set, 8000, 12000);

        var frame = Assert.Single(frames);
        Assert.Equal(2, frame.TileIndex);
        Assert.Equal(8000, frame.TimestampMs);
    }

    [Fact]
    public void FramesBetween_RowAndColumn_ComputedFromActualEightByEightGrid()
    {
        var set = LocateStandard()!;

        // Tile 66: sheet 1 (64 tiles/sheet), within-sheet index 2 -> row 0, col 2
        // under the actual 8x8 grid (a 10x10 assumption would give col 6).
        var frames = _reader.FramesBetween(set, 66 * 4000, 66 * 4000 + 1);

        var frame = Assert.Single(frames);
        Assert.Equal(66, frame.TileIndex);
        Assert.Equal(66L * 4000, frame.TimestampMs);
        Assert.Equal(set.SheetPaths[1], frame.SheetPath);
        Assert.Equal(0, frame.TileRow);
        Assert.Equal(2, frame.TileColumn);

        var wrap = _reader.FramesBetween(set, 72 * 4000, 72 * 4000 + 1);
        var wrapped = Assert.Single(wrap);
        Assert.Equal(1, wrapped.TileRow); // 72 % 64 = 8 -> row 1 under 8 columns
        Assert.Equal(0, wrapped.TileColumn);
    }

    [Fact]
    public void FramesBetween_ClampsToThumbnailCount()
    {
        // 100 tiles -> valid indices 0..99; anything beyond is clamped away.
        var set = LocateStandard()!;

        var frames = _reader.FramesBetween(set, 99 * 4000, 500 * 4000);
        var last = Assert.Single(frames);
        Assert.Equal(99, last.TileIndex);

        Assert.Empty(_reader.FramesBetween(set, 100 * 4000, 200 * 4000));
        Assert.Empty(_reader.FramesBetween(set, 5000, 4000));
    }

    [Fact]
    public void FramesBetween_NullOrDegenerateSet_ReturnsEmpty()
    {
        Assert.Empty(_reader.FramesBetween(null!, 0, 4000));
        Assert.Empty(_reader.FramesBetween(
            new TrickplaySheetSet("x", "x", 0, 8, 4000, 100, Array.Empty<string>()), 0, 4000));
        Assert.Empty(_reader.FramesBetween(
            new TrickplaySheetSet("x", "x", 8, 8, 0, 100, Array.Empty<string>()), 0, 4000));
    }

    [Fact]
    public void SheetBase64_RoundTripsTinyJpeg_AsDataUrlPayload()
    {
        var dir = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);
        var bytes = TinyJpeg();
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), bytes);
        var set = _reader.Locate(_root, "it-item-1234")!;

        var payload = _reader.SheetBase64(set, 0);

        Assert.StartsWith("data:image/jpeg;base64,", payload, StringComparison.Ordinal);
        var decoded = Convert.FromBase64String(payload["data:image/jpeg;base64,".Length..]);
        Assert.Equal(bytes, decoded);
    }

    [Fact]
    public void SheetBase64_MissingSheet_ReturnsEmpty()
    {
        var dir = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);
        var set = _reader.Locate(_root, "it-item-1234")!;
        Assert.Equal(Path.Combine(dir, "0.jpg"), Assert.Single(set.SheetPaths));

        Assert.Equal(string.Empty, _reader.SheetBase64(set, 0));
    }

    [Fact]
    public void SheetBase64_ZeroByteSheet_ReturnsEmpty()
    {
        var dir = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), Array.Empty<byte>());
        var set = _reader.Locate(_root, "it-item-1234")!;

        Assert.Equal(string.Empty, _reader.SheetBase64(set, 0));
    }

    [Fact]
    public void SheetBase64_OutOfRangeIndex_ReturnsEmpty()
    {
        var dir = WriteSidecar(Path.Combine("trickplay", "it-item-1234", "320 - 8x8"),
            8, 8, 236, 132, 4000, 57);
        File.WriteAllBytes(Path.Combine(dir, "0.jpg"), TinyJpeg());
        var set = _reader.Locate(_root, "it-item-1234")!;

        Assert.Equal(string.Empty, _reader.SheetBase64(set, -1));
        Assert.Equal(string.Empty, _reader.SheetBase64(set, set.SheetPaths.Count));
        Assert.Equal(string.Empty, _reader.SheetBase64(null!, 0));
    }
}
