using System;
using System.IO;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using SkiaSharp;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Trickplay;

/// <summary>
/// TrickplayTileCropper tests: crops the single tile covering a hit timestamp
/// using the sheet's ACTUAL geometry (2x2 grid of 64x36 tiles, 4000 ms interval
/// — never Jellyfin defaults), downscales to a max width, encodes JPEG, and
/// degrades to null (never throws) on missing/corrupt/degenerate inputs.
/// </summary>
public sealed class TrickplayTileCropperTests : IDisposable
{
    private const int TileW = 64;
    private const int TileH = 36;
    private const int Cols = 2;
    private const int Rows = 2;
    private const int IntervalMs = 4000;

    private static readonly SKColor[] TileColors =
    [
        new SKColor(220, 30, 30),   // tile 0 (row 0 col 0): red
        new SKColor(30, 200, 60),   // tile 1 (row 0 col 1): green
        new SKColor(30, 60, 220),   // tile 2 (row 1 col 0): blue
        new SKColor(240, 240, 240), // tile 3 (row 1 col 1): white
    ];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "angelfin-tile-cropper-" + Guid.NewGuid().ToString("N"));

    public TrickplayTileCropperTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string WriteSheet(string itemId = "it-crop-1")
    {
        var dir = Path.Combine(
            _root, "trickplay", itemId,
            $"{TileW.ToString(System.Globalization.CultureInfo.InvariantCulture)} - " +
            $"{Cols.ToString(System.Globalization.CultureInfo.InvariantCulture)}x" +
            $"{Rows.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "metadata.json"),
            $"{{\"tileWidth\":{Cols},\"tileHeight\":{Rows},\"width\":{TileW},\"height\":{TileH}," +
            $"\"interval\":{IntervalMs},\"thumbnailCount\":{Cols * Rows}}}");

        using var sheet = new SKBitmap(new SKImageInfo(Cols * TileW, Rows * TileH));
        using (var canvas = new SKCanvas(sheet))
        {
            for (var i = 0; i < TileColors.Length; i++)
            {
                using var paint = new SKPaint { Color = TileColors[i], Style = SKPaintStyle.Fill };
                var col = i % Cols;
                var row = i / Cols;
                canvas.DrawRect(
                    new SKRect(col * TileW, row * TileH, (col + 1) * TileW, (row + 1) * TileH), paint);
            }

            canvas.Flush();
            using var image = SKImage.FromBitmap(sheet);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
            File.WriteAllBytes(Path.Combine(dir, "0.jpg"), data.ToArray());
        }

        return dir;
    }

    private TrickplaySheetSet LocateSet()
    {
        WriteSheet();
        var set = new TrickplaySheetReader().Locate(_root, "it-crop-1");
        Assert.NotNull(set);
        return set!;
    }

    private static SKBitmap Decode(byte[] jpeg)
    {
        Assert.Equal(0xFF, jpeg[0]);
        Assert.Equal(0xD8, jpeg[1]);
        var bitmap = SKBitmap.Decode(jpeg);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    private static void AssertColorDominant(SKColor actual, SKColor expected)
    {
        // JPEG is lossy: assert the channel pattern, not exact equality.
        if (expected.Red > 180 && expected.Green < 80 && expected.Blue < 80)
        {
            Assert.True(actual.Red > 170 && actual.Blue < 90, $"expected red, got {actual}");
        }
        else if (expected.Green > 170 && expected.Red < 80)
        {
            Assert.True(actual.Green > 160 && actual.Red < 90, $"expected green, got {actual}");
        }
        else if (expected.Blue > 180 && expected.Red < 80)
        {
            Assert.True(actual.Blue > 170 && actual.Red < 90, $"expected blue, got {actual}");
        }
        else
        {
            Assert.True(actual.Red > 200 && actual.Green > 200 && actual.Blue > 200,
                $"expected white, got {actual}");
        }
    }

    [Theory]
    [InlineData(0, 0)]        // tile 0 → red
    [InlineData(4000, 1)]     // tile 1 → green
    [InlineData(8000, 2)]     // tile 2 → blue
    [InlineData(12000, 3)]    // tile 3 → white
    public void CropTileJpeg_CropsTheTileCoveringTheHitTimestamp(long hitMs, int expectedTile)
    {
        var set = LocateSet();

        var jpeg = TrickplayTileCropper.CropTileJpeg(set, hitMs);

        Assert.NotNull(jpeg);
        using var bitmap = Decode(jpeg!);
        Assert.Equal(TileW, bitmap.Width);
        Assert.Equal(TileH, bitmap.Height);
        AssertColorDominant(bitmap.GetPixel(TileW / 2, TileH / 2), TileColors[expectedTile]);
    }

    [Fact]
    public void CropTileJpeg_HitInsideTile_SnapsToThatTile()
    {
        var set = LocateSet();

        // Mid-tile timestamp (7999 ms is still tile index 1 → green).
        var jpeg = TrickplayTileCropper.CropTileJpeg(set, 7999);

        Assert.NotNull(jpeg);
        using var bitmap = Decode(jpeg!);
        AssertColorDominant(bitmap.GetPixel(TileW / 2, TileH / 2), TileColors[1]);
    }

    [Fact]
    public void CropTileJpeg_HitPastLastThumbnail_ClampsToLastTile()
    {
        var set = LocateSet();

        var jpeg = TrickplayTileCropper.CropTileJpeg(set, 999_999);

        Assert.NotNull(jpeg);
        using var bitmap = Decode(jpeg!);
        AssertColorDominant(bitmap.GetPixel(TileW / 2, TileH / 2), TileColors[3]);
    }

    [Fact]
    public void CropTileJpeg_DownscalesToMaxWidth_KeepingAspect()
    {
        var set = LocateSet();

        var jpeg = TrickplayTileCropper.CropTileJpeg(set, 0, maxWidthPx: 32);

        Assert.NotNull(jpeg);
        using var bitmap = Decode(jpeg!);
        Assert.Equal(32, bitmap.Width);
        Assert.Equal(TileH / 2, bitmap.Height); // 36 * 32 / 64 = 18
    }

    [Fact]
    public void CropTileJpeg_ImpossibleByteBudget_ReturnsNull()
    {
        var set = LocateSet();

        var jpeg = TrickplayTileCropper.CropTileJpeg(set, 0, maxBytes: 16);

        Assert.Null(jpeg);
    }

    [Fact]
    public void CropTileJpeg_MissingSheet_ReturnsNull()
    {
        var set = LocateSet();
        File.Delete(set.SheetPaths[0]);

        Assert.Null(TrickplayTileCropper.CropTileJpeg(set, 0));
    }

    [Fact]
    public void CropTileJpeg_CorruptSheet_ReturnsNull()
    {
        var dir = WriteSheet();
        File.WriteAllText(Path.Combine(dir, "0.jpg"), "this is not a jpeg");
        var set = new TrickplaySheetReader().Locate(_root, "it-crop-1")!;

        Assert.Null(TrickplayTileCropper.CropTileJpeg(set, 0));
    }

    [Fact]
    public void CropTileJpeg_DegenerateInputs_ReturnNull()
    {
        var set = LocateSet();

        Assert.Null(TrickplayTileCropper.CropTileJpeg(null, 0));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set with { IntervalMs = 0 }, 0));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set with { TileWidth = 0 }, 0));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set with { SheetPaths = Array.Empty<string>() }, 0));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set, -1));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set, 0, maxWidthPx: 0));
        Assert.Null(TrickplayTileCropper.CropTileJpeg(set, 0, maxBytes: 0));
    }
}
