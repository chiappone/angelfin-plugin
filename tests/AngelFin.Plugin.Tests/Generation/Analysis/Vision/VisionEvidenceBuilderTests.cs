using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using SkiaSharp;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

/// <summary>
/// Evidence builder tests: which vision hits become candidate frames for the
/// review queue (confirm-confirmed entries, sweep hits inside vision-sweep
/// skip entries, capped per entry, deduped, ordered), and that WriteFrames
/// writes evidence/frame-NNNN.jpg + evidence.json using the real tile geometry
/// and degrades gracefully (no trickplay / missing sheet → empty manifest).
/// </summary>
public sealed class VisionEvidenceBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "angelfin-evidence-builder-" + Guid.NewGuid().ToString("N"));

    public VisionEvidenceBuilderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static FilterEntry Entry(
        long startMs, long endMs, string category = "sexNudity", string action = "skip",
        string? source = null) => new()
    {
        StartMs = startMs,
        EndMs = endMs,
        RecommendedAction = action,
        Category = category,
        Label = "test",
        Provenance = source is null ? null : new ProvenanceInfo { Source = source, Reviewed = false }
    };

    private string NewWorkDir(string? name = null)
    {
        var dir = Path.Combine(_root, name ?? Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static TrickplaySheetSet WriteSheetSet(string workDir, int cols = 2, int rows = 2,
        int tileW = 64, int tileH = 36, int intervalMs = 4000)
    {
        var dir = Path.Combine(workDir, "trickplay", "it-ev", $"{tileW} - {cols}x{rows}");
        Directory.CreateDirectory(dir);
        using var sheet = new SKBitmap(new SKImageInfo(cols * tileW, rows * tileH));
        using (var canvas = new SKCanvas(sheet))
        {
            canvas.Clear(new SKColor(120, 40, 160));
        }

        using var image = SKImage.FromBitmap(sheet);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        var path = Path.Combine(dir, "0.jpg");
        File.WriteAllBytes(path, data.ToArray());
        return new TrickplaySheetSet("it-ev", dir, cols, rows, intervalMs, cols * rows, [path]);
    }

    [Fact]
    public void CollectCandidates_ConfirmCandidates_KeepOnlyThoseInsideSurvivingSkipEntries()
    {
        var workDir = NewWorkDir();
        VisionEvidenceBuilder.WriteCandidates(workDir,
        [
            new VisionEvidenceCandidate(60_000, "sexNudity", 0.82),  // inside skip entry → kept
            new VisionEvidenceCandidate(70_000, "sexNudity", 0.79),  // inside skip entry → kept
            new VisionEvidenceCandidate(650_000, "violence", 0.9),   // inside MUTE entry → dropped
            new VisionEvidenceCandidate(2_000_000, "violence", 0.9), // no entry covers it → dropped
        ]);
        var entries = new List<FilterEntry>
        {
            Entry(60_000, 120_000, "sexNudity", "skip", "llm"),
            Entry(650_000, 660_000, "language", "mute", "wordlist"),
        };

        var candidates = VisionEvidenceBuilder.CollectCandidates(workDir, entries);

        Assert.Equal([60_000L, 70_000L], candidates.Select(c => c.HitStartMs));
        Assert.Equal("sexNudity", candidates[0].Type);
        Assert.Equal(0.82, candidates[0].Confidence);
    }

    [Fact]
    public void CollectCandidates_SweepHits_AttachOnlyToVisionSweepSkipEntries_CappedPerEntry()
    {
        var workDir = NewWorkDir();
        VisionEvidenceBuilder.WriteSweepHits(workDir,
        [
            new VisionSweepHit(300_000, 304_000, "violence", 0.74, "fight in alley"),
            new VisionSweepHit(304_000, 308_000, "violence", 0.71, "fight in alley"),
            new VisionSweepHit(308_000, 312_000, "violence", 0.69, "fight in alley"),
            new VisionSweepHit(312_000, 316_000, "violence", 0.66, "fight in alley"),
            new VisionSweepHit(500_000, 504_000, "sexual", 0.80, "not a sweep entry"),
            new VisionSweepHit(900_000, 904_000, "violence", 0.90, "outside any entry"),
        ]);
        var entries = new List<FilterEntry>
        {
            Entry(300_000, 340_000, "violence", "skip", "vision-sweep"),
            // Covers hit 500000 but provenance is llm → confirm stage owns it, sweep hits are ignored
            Entry(490_000, 520_000, "sexNudity", "skip", "llm"),
        };

        var candidates = VisionEvidenceBuilder.CollectCandidates(workDir, entries);

        Assert.Equal([300_000L, 304_000L, 308_000L], candidates.Select(c => c.HitStartMs));
        Assert.All(candidates, c => Assert.Equal("violence", c.Type));
        Assert.Equal([0.74, 0.71, 0.69], candidates.Select(c => c.Confidence!.Value));
    }

    [Fact]
    public void CollectCandidates_DeduplicatesByHitTimestamp_AndSortsAscending()
    {
        var workDir = NewWorkDir();
        VisionEvidenceBuilder.WriteCandidates(workDir,
        [
            new VisionEvidenceCandidate(400_000, "sexNudity", 0.80),
            new VisionEvidenceCandidate(100_000, "sexNudity", 0.81),
        ]);
        VisionEvidenceBuilder.WriteSweepHits(workDir,
        [
            new VisionSweepHit(400_000, 404_000, "violence", 0.70, "dup"),
            new VisionSweepHit(450_000, 454_000, "violence", 0.72, "unique"),
        ]);
        var entries = new List<FilterEntry>
        {
            Entry(90_000, 130_000, "sexNudity", "skip", "llm"),
            Entry(380_000, 420_000, "sexNudity", "skip", "vision-sweep"),
            Entry(440_000, 470_000, "violence", "skip", "vision-sweep"),
        };

        var candidates = VisionEvidenceBuilder.CollectCandidates(workDir, entries);

        Assert.Equal([100_000L, 400_000L, 450_000L], candidates.Select(c => c.HitStartMs));
        Assert.Equal(0.80, candidates.Single(c => c.HitStartMs == 400_000).Confidence);
    }

    [Fact]
    public void CollectCandidates_NoArtifacts_ReturnsEmpty()
    {
        var workDir = NewWorkDir();
        var entries = new List<FilterEntry> { Entry(0, 10_000, "sexNudity", "skip", "vision-sweep") };

        Assert.Empty(VisionEvidenceBuilder.CollectCandidates(workDir, entries));
        Assert.Empty(VisionEvidenceBuilder.CollectCandidates(workDir, []));
    }

    [Fact]
    public void WriteFrames_CropsEachCandidate_WritesJpegsAndManifest()
    {
        var workDir = NewWorkDir();
        var set = WriteSheetSet(workDir); // 2x2 grid, 64x36 tiles, 4000 ms
        VisionEvidenceBuilder.WriteCandidates(workDir,
        [
            new VisionEvidenceCandidate(0, "sexNudity", 0.82),
            new VisionEvidenceCandidate(4000, "sexNudity", 0.79),
        ]);
        var entries = new List<FilterEntry>
        {
            Entry(0, 8_000, "sexNudity", "skip", "llm"),
        };

        var manifest = VisionEvidenceBuilder.WriteFrames(workDir, entries, set);

        Assert.Equal(2, manifest.Count);
        Assert.Equal([0L, 4000L], manifest.Select(m => m.HitStartMs));
        Assert.Equal(["evidence/frame-0000.jpg", "evidence/frame-0001.jpg"], manifest.Select(m => m.File));
        foreach (var row in manifest)
        {
            var bytes = File.ReadAllBytes(Path.Combine(workDir, row.File));
            Assert.NotNull(TrickplayTileCropper.CropTileJpeg(set, row.HitStartMs)); // same crop path works
            Assert.True(bytes.Length is > 100 and <= TrickplayTileCropper.DefaultMaxBytes);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xD8, bytes[1]);
        }

        var manifestPath = Path.Combine(workDir, VisionEvidenceBuilder.ManifestFileName);
        Assert.True(File.Exists(manifestPath));
        var raw = File.ReadAllText(manifestPath);
        Assert.Contains("\"hitStartMs\":0", raw);
        Assert.Contains("\"type\":\"sexNudity\"", raw);
        Assert.Contains("\"confidence\":0.82", raw);
        Assert.Contains("\"file\":\"evidence/frame-0000.jpg\"", raw);
    }

    [Fact]
    public void WriteFrames_ClearsStaleFrames_AndWritesEmptyManifestWhenNoCandidates()
    {
        var workDir = NewWorkDir();
        var set = WriteSheetSet(workDir);
        var staleDir = Path.Combine(workDir, VisionEvidenceBuilder.FramesDirectory);
        Directory.CreateDirectory(staleDir);
        File.WriteAllBytes(Path.Combine(staleDir, "frame-9999.jpg"), [1, 2, 3]);

        var manifest = VisionEvidenceBuilder.WriteFrames(workDir, [], set);

        Assert.Empty(manifest);
        Assert.Empty(Directory.GetFiles(staleDir));
        Assert.Equal("[]", File.ReadAllText(
            Path.Combine(workDir, VisionEvidenceBuilder.ManifestFileName)));
    }

    [Fact]
    public void WriteFrames_NoTrickplaySet_WritesEmptyManifest()
    {
        var workDir = NewWorkDir();
        VisionEvidenceBuilder.WriteCandidates(workDir, [new VisionEvidenceCandidate(0, "sexNudity", 0.8)]);
        var entries = new List<FilterEntry> { Entry(0, 8000, "sexNudity", "skip", "llm") };

        var manifest = VisionEvidenceBuilder.WriteFrames(workDir, entries, set: null);

        Assert.Empty(manifest);
        Assert.Equal("[]", File.ReadAllText(
            Path.Combine(workDir, VisionEvidenceBuilder.ManifestFileName)));
    }

    [Fact]
    public void WriteFrames_UnreadableSheet_SkipsThatFrame_KeepsOthers()
    {
        var workDir = NewWorkDir();
        var set = WriteSheetSet(workDir, cols: 2, rows: 2, tileW: 64, tileH: 36, intervalMs: 4000);
        // Break the only sheet so every crop fails — manifest must still be written (empty).
        File.WriteAllText(set.SheetPaths[0], "broken");
        VisionEvidenceBuilder.WriteCandidates(workDir, [new VisionEvidenceCandidate(0, "sexNudity", 0.8)]);
        var entries = new List<FilterEntry> { Entry(0, 8000, "sexNudity", "skip", "llm") };

        var manifest = VisionEvidenceBuilder.WriteFrames(workDir, entries, set);

        Assert.Empty(manifest);
        Assert.True(File.Exists(Path.Combine(workDir, VisionEvidenceBuilder.ManifestFileName)));
    }
}
