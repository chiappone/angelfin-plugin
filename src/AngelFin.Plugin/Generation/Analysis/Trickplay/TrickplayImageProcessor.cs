using System;
using System.Collections.Generic;
using System.IO;
using SkiaSharp;

namespace AngelFin.Plugin.Generation.Analysis.Trickplay;

/// <summary>One annotated sub-grid cropped from a larger Trickplay sprite sheet.</summary>
public sealed record TrickplaySubgridChunk(
    int RowOffset,
    int ColOffset,
    int SubRows,
    int SubCols,
    string DataUrl,
    bool Labeled);

/// <summary>
/// Port of the image-processing pipeline from <c>af_trickplay_scan.py</c>:
/// <list type="bullet">
/// <item>Splits 10×10 Trickplay sheets into higher-resolution 5×5 sub-grids
/// with thin yellow borders and 0-indexed <c>[r,c]</c> corner labels.</item>
/// <item>Applies per-tile adaptive shadow/contrast lifting (gamma lift +
/// autocontrast + mild sharpening), leaving pure-black/flat fade frames
/// (<c>mean &lt; 3</c> or <c>stddev &lt; 2</c>) untouched.</item>
/// <item>Crops and 2× upscales single candidate tiles for the confirmation pass.</item>
/// </list>
/// </summary>
public static class TrickplayImageProcessor
{
    private const string DataUrlPrefix = "data:image/jpeg;base64,";
    private const int DefaultJpegQuality = 92;

    private static readonly byte[] Gamma050Lut = BuildGammaLut(0.50);
    private static readonly byte[] Gamma072Lut = BuildGammaLut(0.72);

    /// <summary>
    /// Computes grayscale luminance mean and population standard deviation
    /// using BT.601 luma weights (<c>0.299R + 0.587G + 0.114B</c>).
    /// </summary>
    public static (double Mean, double StdDev) ComputeLumaStats(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var pixels = bitmap.Pixels;
        if (pixels.Length == 0)
        {
            return (0, 0);
        }

        double sum = 0;
        double sumSq = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            var luma = (0.299 * c.Red) + (0.587 * c.Green) + (0.114 * c.Blue);
            sum += luma;
            sumSq += luma * luma;
        }

        var mean = sum / pixels.Length;
        var variance = Math.Max(0, (sumSq / pixels.Length) - (mean * mean));
        return (mean, Math.Sqrt(variance));
    }

    /// <summary>
    /// Adaptively lifts shadows, boosts contrast, and mildly sharpens a single
    /// tile. Pure-black / flat fade frames (<c>mean &lt; 3.0</c> or
    /// <c>stddev &lt; 2.0</c>) are returned unchanged so JPEG noise is not amplified.
    /// Caller owns the returned <see cref="SKBitmap"/>.
    /// </summary>
    public static SKBitmap EnhanceTile(SKBitmap tile)
    {
        ArgumentNullException.ThrowIfNull(tile);

        var width = tile.Width;
        var height = tile.Height;
        var srcPixels = tile.Pixels;
        var result = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (srcPixels.Length == 0 || width <= 0 || height <= 0)
        {
            result.Pixels = srcPixels;
            return result;
        }

        var (meanLuma, stdLuma) = ComputeLumaStats(tile);

        // Leave pure-black / flat fade frames untouched so JPEG noise isn't amplified.
        if (meanLuma < 3.0 || stdLuma < 2.0)
        {
            result.Pixels = srcPixels;
            return result;
        }

        var pixels = new SKColor[srcPixels.Length];
        Array.Copy(srcPixels, pixels, srcPixels.Length);

        if (meanLuma < 45.0)
        {
            ApplyGamma(pixels, Gamma050Lut);
            ApplyAutocontrast(pixels, cutoffPercent: 1.0);
            pixels = ApplySharpen(pixels, width, height, factor: 1.15);
        }
        else if (meanLuma < 95.0)
        {
            ApplyGamma(pixels, Gamma072Lut);
            ApplyAutocontrast(pixels, cutoffPercent: 1.0);
            pixels = ApplySharpen(pixels, width, height, factor: 1.10);
        }
        else
        {
            ApplyAutocontrast(pixels, cutoffPercent: 0.5);
        }

        result.Pixels = pixels;
        return result;
    }

    /// <summary>
    /// Splits a Trickplay sprite sheet into labeled sub-grids (default 5×5 for
    /// 10×10 sheets). Returns null when sub-grid splitting is disabled or the
    /// file cannot be decoded as an image (allowing callers to fall back to
    /// raw base64 sheet bytes).
    /// </summary>
    public static IReadOnlyList<TrickplaySubgridChunk>? SplitAnnotatedSubgrids(
        string sheetPath,
        int rows = 10,
        int cols = 10,
        int subgridSize = 5,
        bool enhance = true,
        int jpegQuality = DefaultJpegQuality)
    {
        if (subgridSize <= 0 || rows <= 0 || cols <= 0 ||
            (subgridSize >= rows && subgridSize >= cols) ||
            string.IsNullOrWhiteSpace(sheetPath) || !File.Exists(sheetPath))
        {
            return null;
        }

        byte[] fileBytes;
        try
        {
            fileBytes = File.ReadAllBytes(sheetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (fileBytes.Length == 0)
        {
            return null;
        }

        using var fullSheet = TryDecodeBitmap(fileBytes);
        if (fullSheet is null || fullSheet.Width <= 0 || fullSheet.Height <= 0)
        {
            return null;
        }

        return SplitAnnotatedSubgrids(fullSheet, rows, cols, subgridSize, enhance, jpegQuality);
    }

    /// <summary>
    /// Splits an in-memory <see cref="SKBitmap"/> sprite sheet into labeled
    /// sub-grids with optional per-tile adaptive enhancement.
    /// </summary>
    public static IReadOnlyList<TrickplaySubgridChunk> SplitAnnotatedSubgrids(
        SKBitmap fullSheet,
        int rows = 10,
        int cols = 10,
        int subgridSize = 5,
        bool enhance = true,
        int jpegQuality = DefaultJpegQuality)
    {
        ArgumentNullException.ThrowIfNull(fullSheet);

        var width = fullSheet.Width;
        var height = fullSheet.Height;
        var tileW = (double)width / cols;
        var tileH = (double)height / rows;
        var chunks = new List<TrickplaySubgridChunk>();

        using var linePaint = new SKPaint
        {
            Color = SKColors.Yellow,
            IsAntialias = false,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f
        };
        using var bgPaint = new SKPaint
        {
            Color = SKColors.Black,
            IsAntialias = false,
            Style = SKPaintStyle.Fill
        };
        using var textPaint = new SKPaint
        {
            Color = SKColors.Yellow,
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        using var font = new SKFont(SKTypeface.Default, 11f);

        for (var r0 = 0; r0 < rows; r0 += subgridSize)
        {
            for (var c0 = 0; c0 < cols; c0 += subgridSize)
            {
                var subRows = Math.Min(subgridSize, rows - r0);
                var subCols = Math.Min(subgridSize, cols - c0);
                var x0 = (int)Math.Round(c0 * tileW);
                var y0 = (int)Math.Round(r0 * tileH);
                var x1 = (int)Math.Round((c0 + subCols) * tileW);
                var y1 = (int)Math.Round((r0 + subRows) * tileH);
                var cw = Math.Max(1, x1 - x0);
                var ch = Math.Max(1, y1 - y0);
                var ctw = (double)cw / subCols;
                var cth = (double)ch / subRows;

                using var subBitmap = new SKBitmap(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
                using (var canvas = new SKCanvas(subBitmap))
                {
                    if (enhance)
                    {
                        for (var lr = 0; lr < subRows; lr++)
                        {
                            for (var lc = 0; lc < subCols; lc++)
                            {
                                var tx0 = x0 + (int)Math.Round(lc * ctw);
                                var ty0 = y0 + (int)Math.Round(lr * cth);
                                var tx1 = x0 + (int)Math.Round((lc + 1) * ctw);
                                var ty1 = y0 + (int)Math.Round((lr + 1) * cth);
                                var tw = Math.Max(1, tx1 - tx0);
                                var th = Math.Max(1, ty1 - ty0);

                                using var rawTile = CropBitmap(fullSheet, tx0, ty0, tw, th);
                                using var enhanced = EnhanceTile(rawTile);
                                var dx = (int)Math.Round(lc * ctw);
                                var dy = (int)Math.Round(lr * cth);
                                canvas.DrawBitmap(enhanced, dx, dy);
                            }
                        }
                    }
                    else
                    {
                        canvas.DrawBitmap(
                            fullSheet,
                            new SKRect(x0, y0, x1, y1),
                            new SKRect(0, 0, cw, ch));
                    }

                    // Thin yellow borders between tiles.
                    for (var lr = 1; lr < subRows; lr++)
                    {
                        var y = (float)Math.Round(lr * cth) + 0.5f;
                        canvas.DrawLine(0, y, cw, y, linePaint);
                    }

                    for (var lc = 1; lc < subCols; lc++)
                    {
                        var x = (float)Math.Round(lc * ctw) + 0.5f;
                        canvas.DrawLine(x, 0, x, ch, linePaint);
                    }

                    // 0-indexed [row,col] label in each tile's top-left corner.
                    for (var lr = 0; lr < subRows; lr++)
                    {
                        for (var lc = 0; lc < subCols; lc++)
                        {
                            var lx = (float)Math.Round(lc * ctw) + 3f;
                            var ly = (float)Math.Round(lr * cth) + 3f;
                            var tag = $"[{lr},{lc}]";
                            canvas.DrawRect(lx - 2f, ly - 1f, 36f, 13f, bgPaint);
                            canvas.DrawText(tag, lx, ly + 10f, SKTextAlign.Left, font, textPaint);
                        }
                    }

                    canvas.Flush();
                }

                var dataUrl = EncodeJpegDataUrl(subBitmap, jpegQuality);
                chunks.Add(new TrickplaySubgridChunk(r0, c0, subRows, subCols, dataUrl, Labeled: true));
            }
        }

        return chunks;
    }

    /// <summary>
    /// Crops a single 0-indexed tile from the sheet, applies adaptive
    /// enhancement when requested, upscales by <paramref name="scale"/>
    /// (default 2×), and returns a JPEG data URL. Returns null on unreadable
    /// files or invalid geometry.
    /// </summary>
    public static string? CropUpscaledTileDataUrl(
        string sheetPath,
        int row,
        int col,
        int rows = 10,
        int cols = 10,
        int scale = 2,
        bool enhance = true,
        int jpegQuality = DefaultJpegQuality)
    {
        if (rows <= 0 || cols <= 0 || row < 0 || row >= rows || col < 0 || col >= cols ||
            string.IsNullOrWhiteSpace(sheetPath) || !File.Exists(sheetPath))
        {
            return null;
        }

        byte[] fileBytes;
        try
        {
            fileBytes = File.ReadAllBytes(sheetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (fileBytes.Length == 0)
        {
            return null;
        }

        using var fullSheet = TryDecodeBitmap(fileBytes);
        if (fullSheet is null || fullSheet.Width <= 0 || fullSheet.Height <= 0)
        {
            return null;
        }

        return CropUpscaledTileDataUrl(fullSheet, row, col, rows, cols, scale, enhance, jpegQuality);
    }

    /// <summary>
    /// Crops, optionally enhances, and upscales a single 0-indexed tile from
    /// an in-memory <see cref="SKBitmap"/> sheet.
    /// </summary>
    public static string CropUpscaledTileDataUrl(
        SKBitmap fullSheet,
        int row,
        int col,
        int rows = 10,
        int cols = 10,
        int scale = 2,
        bool enhance = true,
        int jpegQuality = DefaultJpegQuality)
    {
        ArgumentNullException.ThrowIfNull(fullSheet);

        var tileW = (double)fullSheet.Width / cols;
        var tileH = (double)fullSheet.Height / rows;
        var x0 = (int)Math.Round(col * tileW);
        var y0 = (int)Math.Round(row * tileH);
        var x1 = (int)Math.Round((col + 1) * tileW);
        var y1 = (int)Math.Round((row + 1) * tileH);
        var tw = Math.Max(1, x1 - x0);
        var th = Math.Max(1, y1 - y0);

        using var cropped = CropBitmap(fullSheet, x0, y0, tw, th);
        using var enhanced = enhance ? EnhanceTile(cropped) : null;
        var working = enhanced ?? cropped;

        if (scale > 1)
        {
            var info = new SKImageInfo(working.Width * scale, working.Height * scale, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var resized = working.Resize(info, new SKSamplingOptions(SKCubicResampler.CatmullRom));
            if (resized is not null)
            {
                return EncodeJpegDataUrl(resized, jpegQuality);
            }
        }

        return EncodeJpegDataUrl(working, jpegQuality);
    }

    private static SKBitmap? TryDecodeBitmap(byte[] fileBytes)
    {
        try
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            using var codec = SKCodec.Create(ms);
            if (codec is null)
            {
                return null;
            }

            return SKBitmap.Decode(codec);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static SKBitmap CropBitmap(SKBitmap source, int x, int y, int width, int height)
    {
        var clampedX = Math.Clamp(x, 0, Math.Max(0, source.Width - 1));
        var clampedY = Math.Clamp(y, 0, Math.Max(0, source.Height - 1));
        var clampedW = Math.Clamp(width, 1, source.Width - clampedX);
        var clampedH = Math.Clamp(height, 1, source.Height - clampedY);

        var dest = new SKBitmap(clampedW, clampedH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(dest))
        {
            canvas.DrawBitmap(
                source,
                new SKRect(clampedX, clampedY, clampedX + clampedW, clampedY + clampedH),
                new SKRect(0, 0, clampedW, clampedH));
            canvas.Flush();
        }

        return dest;
    }

    private static string EncodeJpegDataUrl(SKBitmap bitmap, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        if (data is null || data.Size == 0)
        {
            return string.Empty;
        }

        return DataUrlPrefix + Convert.ToBase64String(data.ToArray());
    }

    private static byte[] BuildGammaLut(double gamma)
    {
        var lut = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            var v = (int)Math.Round(Math.Pow(i / 255.0, gamma) * 255.0);
            lut[i] = (byte)Math.Clamp(v, 0, 255);
        }

        return lut;
    }

    private static void ApplyGamma(SKColor[] pixels, byte[] lut)
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            pixels[i] = new SKColor(lut[c.Red], lut[c.Green], lut[c.Blue], 255);
        }
    }

    /// <summary>Per-channel percentile autocontrast matching Pillow's ImageOps.autocontrast.</summary>
    private static void ApplyAutocontrast(SKColor[] pixels, double cutoffPercent)
    {
        if (pixels.Length == 0)
        {
            return;
        }

        var histR = new int[256];
        var histG = new int[256];
        var histB = new int[256];
        for (var i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            histR[c.Red]++;
            histG[c.Green]++;
            histB[c.Blue]++;
        }

        var lutR = BuildChannelStretchLut(histR, pixels.Length, cutoffPercent);
        var lutG = BuildChannelStretchLut(histG, pixels.Length, cutoffPercent);
        var lutB = BuildChannelStretchLut(histB, pixels.Length, cutoffPercent);

        for (var i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            pixels[i] = new SKColor(lutR[c.Red], lutG[c.Green], lutB[c.Blue], 255);
        }
    }

    private static byte[] BuildChannelStretchLut(int[] hist, int totalPixels, double cutoffPercent)
    {
        var cut = (int)(totalPixels * cutoffPercent / 100.0);
        var lo = 0;
        var sum = 0;
        while (lo < 255 && sum + hist[lo] <= cut)
        {
            sum += hist[lo];
            lo++;
        }

        var hi = 255;
        sum = 0;
        while (hi > lo && sum + hist[hi] <= cut)
        {
            sum += hist[hi];
            hi--;
        }

        var lut = new byte[256];
        if (hi <= lo)
        {
            for (var i = 0; i < 256; i++)
            {
                lut[i] = (byte)i;
            }

            return lut;
        }

        var scale = 255.0 / (hi - lo);
        for (var i = 0; i < 256; i++)
        {
            var v = (int)Math.Round((i - lo) * scale);
            lut[i] = (byte)Math.Clamp(v, 0, 255);
        }

        return lut;
    }

    /// <summary>Mild 3×3 unsharp/sharpen blending between original and blurred neighborhood.</summary>
    private static SKColor[] ApplySharpen(SKColor[] src, int width, int height, double factor)
    {
        if (width < 3 || height < 3 || Math.Abs(factor - 1.0) < 0.001)
        {
            return src;
        }

        var dst = new SKColor[src.Length];
        Array.Copy(src, dst, src.Length);
        var alpha = factor - 1.0;

        for (var y = 1; y < height - 1; y++)
        {
            var row = y * width;
            for (var x = 1; x < width - 1; x++)
            {
                var idx = row + x;
                var c = src[idx];
                var up = src[idx - width];
                var dn = src[idx + width];
                var lt = src[idx - 1];
                var rt = src[idx + 1];

                var blurR = (c.Red * 4 + up.Red + dn.Red + lt.Red + rt.Red) / 8.0;
                var blurG = (c.Green * 4 + up.Green + dn.Green + lt.Green + rt.Green) / 8.0;
                var blurB = (c.Blue * 4 + up.Blue + dn.Blue + lt.Blue + rt.Blue) / 8.0;

                var r = (int)Math.Round(c.Red + (alpha * (c.Red - blurR)));
                var g = (int)Math.Round(c.Green + (alpha * (c.Green - blurG)));
                var b = (int)Math.Round(c.Blue + (alpha * (c.Blue - blurB)));

                dst[idx] = new SKColor(
                    (byte)Math.Clamp(r, 0, 255),
                    (byte)Math.Clamp(g, 0, 255),
                    (byte)Math.Clamp(b, 0, 255),
                    255);
            }
        }

        return dst;
    }
}
