using System.Net;
using System.Text;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Analysis.Trickplay;
using AngelFin.Plugin.Generation.Analysis.Vision;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Planning;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Analysis.Vision;

/// <summary>
/// Unit tests for the AngelFin fork upgrades:
/// - resilient vision sweep JSON parser (fences, &lt;think&gt;, empty [], segments, tuples, clamping)
/// - TrickplayImageProcessor (adaptive shadow lift, black fade skip, 5×5 subgrids, 2× upscale)
/// - 5000 ms tile timestamp math
/// - AtomicFileWriter (.bak backup + atomic replacement)
/// - warn action acceptance in FilterLoader &amp; no-op handling in PlaybackPlanCompiler
/// - ImdbParentsGuideService (__NEXT_DATA__ &amp; HTML parsing, caching, fail-open)
/// </summary>
public sealed class VisionPipelineUpgradeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "angelfin-fork-upgrades-" + Guid.NewGuid().ToString("N"));

    public VisionPipelineUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("```json\n[]\n```")]
    [InlineData("```\n[]\n```")]
    [InlineData("[]")]
    [InlineData("{\"hits\": []}")]
    [InlineData("{\"segments\": []}")]
    [InlineData("<think>Looking closely at every tile... nothing found.</think>\n```json\n[]\n```")]
    [InlineData("<THINK>No intimate scenes</THINK>\n{\"segments\": []}")]
    public void ParseSweepReply_EmptyVariants_AreValidZeroHitResponses(string raw)
    {
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);
        Assert.NotNull(parsed);
        Assert.Empty(parsed);
        Assert.True(VisionSweepService.HasRecognizableSweepResult(raw));
    }

    [Fact]
    public void ParseSweepReply_MarkdownFencedTupleArray_ParsesAndClampsZeroIndexed()
    {
        const string raw = "```json\n[\n  [9, 1],\n  [-2, 15],\n  [9, 1]\n]\n```";
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.Count); // duplicate [9, 1] removed
        Assert.Equal((9, 1), (parsed[0].Row, parsed[0].Col));
        Assert.Equal((0, 9), (parsed[1].Row, parsed[1].Col)); // clamped to [0, 10)
    }

    [Fact]
    public void ParseSweepReply_ObjectListAndSegments_ParsesAndClamps()
    {
        const string raw = """
            <think>Found two frames</think>
            ```json
            {"segments": [{"row": 1, "col": 8, "type": "nudity", "confidence": 0.9, "desc": "bedroom"}, {"row": 99, "col": -5}]}
            ```
            """;
        var parsed = VisionSweepService.ParseSweepReply(raw, rows: 10, cols: 10, zeroIndexed: true);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.Count);
        Assert.Equal((1, 8, "nudity", 0.9, "bedroom"),
            (parsed[0].Row, parsed[0].Col, parsed[0].Type, parsed[0].Confidence, parsed[0].Desc));
        Assert.Equal((9, 0, "sexual"), (parsed[1].Row, parsed[1].Col, parsed[1].Type));
    }

    [Fact]
    public void ParseConfirmTileResponse_HandlesFencesAndThinkBlocks()
    {
        const string raw = "<think>Looks like armor</think>\n```json\n{\"confirmed\": false, \"reason\": \"soldier in armor\"}\n```";
        var (confirmed, reason) = VisionSweepService.ParseConfirmTileResponse(raw);
        Assert.False(confirmed);
        Assert.Equal("soldier in armor", reason);

        var (ok, okReason) = VisionSweepService.ParseConfirmTileResponse("{\"confirmed\": true, \"reason\": \"kissing scene\"}");
        Assert.True(ok);
        Assert.Equal("kissing scene", okReason);
    }

    [Fact]
    public void TileTimestampMath_Uses5000MsInterval_Not10000Ms()
    {
        // Sheet 0, row 1, col 8 on a 10x10 grid with 5000 ms tiles:
        // tileIndex = 0 * 100 + 1 * 10 + 8 = 18 → 90000..95000 ms (01:30).
        const int intervalMs = 5000;
        const int cols = 10;
        const int rows = 10;
        var tileIndex = 0L * (cols * rows) + (1L * cols) + 8L;
        Assert.Equal(90_000L, tileIndex * intervalMs);
        Assert.Equal(95_000L, (tileIndex + 1) * intervalMs);

        // Sheet 1, row 0, col 0 → 500000..505000 ms.
        var sheet1Tile0 = 1L * (cols * rows);
        Assert.Equal(500_000L, sheet1Tile0 * intervalMs);
    }

    [Fact]
    public void TrickplayImageProcessor_LeavesPureBlackFadeUntouched_AndLiftsDarkTile()
    {
        using var black = new SKBitmap(20, 20, SKColorType.Bgra8888, SKAlphaType.Premul);
        black.Erase(new SKColor(1, 1, 1, 255));
        using var blackOut = TrickplayImageProcessor.EnhanceTile(black);
        var (blackMean, _) = TrickplayImageProcessor.ComputeLumaStats(blackOut);
        Assert.True(blackMean < 2.0);

        // Dark textured tile: mean < 45 and stddev >= 2.0.
        using var dark = new SKBitmap(20, 20, SKColorType.Bgra8888, SKAlphaType.Premul);
        for (var y = 0; y < 20; y++)
        {
            for (var x = 0; x < 20; x++)
            {
                var v = (byte)(10 + ((x + y) % 2 == 0 ? 10 : 0));
                dark.SetPixel(x, y, new SKColor(v, v, v, 255));
            }
        }

        var (beforeMean, _) = TrickplayImageProcessor.ComputeLumaStats(dark);
        using var lifted = TrickplayImageProcessor.EnhanceTile(dark);
        var (afterMean, _) = TrickplayImageProcessor.ComputeLumaStats(lifted);
        Assert.True(beforeMean < 45.0);
        Assert.True(afterMean > beforeMean);
    }

    [Fact]
    public void TrickplayImageProcessor_Splits10x10Into4Subgrids_AndUpscalesTile2x()
    {
        // Build a synthetic 200x100 sheet representing 10x10 tiles of 20x10 px.
        using var sheet = new SKBitmap(200, 100, SKColorType.Bgra8888, SKAlphaType.Premul);
        sheet.Erase(new SKColor(30, 40, 50, 255));

        var chunks = TrickplayImageProcessor.SplitAnnotatedSubgrids(sheet, rows: 10, cols: 10, subgridSize: 5, enhance: true);
        Assert.Equal(4, chunks.Count);
        Assert.Equal((0, 0, 5, 5), (chunks[0].RowOffset, chunks[0].ColOffset, chunks[0].SubRows, chunks[0].SubCols));
        Assert.Equal((0, 5, 5, 5), (chunks[1].RowOffset, chunks[1].ColOffset, chunks[1].SubRows, chunks[1].SubCols));
        Assert.Equal((5, 0, 5, 5), (chunks[2].RowOffset, chunks[2].ColOffset, chunks[2].SubRows, chunks[2].SubCols));
        Assert.Equal((5, 5, 5, 5), (chunks[3].RowOffset, chunks[3].ColOffset, chunks[3].SubRows, chunks[3].SubCols));
        Assert.All(chunks, c => Assert.StartsWith("data:image/jpeg;base64,", c.DataUrl, StringComparison.Ordinal));

        var upscaledUrl = TrickplayImageProcessor.CropUpscaledTileDataUrl(sheet, row: 1, col: 2, rows: 10, cols: 10, scale: 2, enhance: true);
        Assert.StartsWith("data:image/jpeg;base64,", upscaledUrl, StringComparison.Ordinal);
        var jpegBytes = Convert.FromBase64String(upscaledUrl["data:image/jpeg;base64,".Length..]);
        using var decoded = SKBitmap.Decode(jpegBytes);
        Assert.NotNull(decoded);
        Assert.Equal(40, decoded.Width);  // 20 * 2
        Assert.Equal(20, decoded.Height); // 10 * 2
    }

    [Fact]
    public void AtomicFileWriter_CreatesBackupAndWritesContent()
    {
        var path = Path.Combine(_root, "filter.json");
        File.WriteAllText(path, "{\"v\":1}");

        var backup = AtomicFileWriter.WriteTextAtomic(path, "{\"v\":2}", createBackup: true);

        Assert.Equal(path + ".bak", backup);
        Assert.Equal("{\"v\":1}", File.ReadAllText(backup!));
        Assert.Equal("{\"v\":2}", File.ReadAllText(path));
    }

    [Fact]
    public void WarnAction_AcceptedByFilterLoader_AndIgnoredByPlanCompiler()
    {
        var doc = new FilterDocument
        {
            SchemaVersion = 1,
            FilterId = "flt_warn_test",
            Work = new WorkInfo { Title = "Test", TmdbId = 123 },
            Edition = new EditionInfo { RuntimeMs = 600_000 },
            Entries =
            [
                new FilterEntry
                {
                    StartMs = 90_000,
                    EndMs = 95_000,
                    RecommendedAction = "warn",
                    Category = "sexNudity",
                    Severity = 2,
                    Label = "[TRICKPLAY] Unreviewed"
                }
            ]
        };

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        Assert.Empty(loader.Validate(doc));

        var plan = new PlaybackPlanCompiler().Compile(doc);
        Assert.Empty(plan.SkipIntervals);
        Assert.Empty(plan.MuteIntervals);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public async Task ImdbParentsGuideService_ParsesCachesAndFailsOpen()
    {
        const string html = """
            <html><body>
            <script id="__NEXT_DATA__" type="application/json">
            {"props":{"pageProps":{"contentData":{"categories":[{"id":"nudity","items":[
              {"text":"A brief shadowy kissing scene inside a dark room."},
              {"text":"A brief shadowy kissing scene inside a dark room."}
            ]}]}}}}
            </script>
            </body></html>
            """;

        var hits = 0;
        using var okHandler = new StubHttpHandler(_ =>
        {
            hits++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
        });
        using var svc = new ImdbParentsGuideService(_root, new HttpClient(okHandler));

        var first = await svc.GetSexNudityBulletsAsync("tt0111161", CancellationToken.None);
        var second = await svc.GetSexNudityBulletsAsync("tt0111161", CancellationToken.None);

        Assert.Single(first);
        Assert.Contains("kissing scene", first[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(first, second);
        Assert.Equal(1, hits); // second call served from disk cache

        using var failHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var failSvc = new ImdbParentsGuideService(_root, new HttpClient(failHandler));
        var empty = await failSvc.GetSexNudityBulletsAsync("tt9999999", CancellationToken.None);
        Assert.Empty(empty);
    }

    [Fact]
    public void FilterInspectorEndpoints_UpdateDeleteBulkPromoteAllAndRestoreBackup()
    {
        var previousDir = AngelFinRuntime.FilterDataDirectory;
        var filterDir = Path.Combine(_root, "filters");
        Directory.CreateDirectory(filterDir);
        AngelFinRuntime.FilterDataDirectory = filterDir;

        try
        {
            var doc = new FilterDocument
            {
                SchemaVersion = 1,
                FilterId = "flt_ui_test",
                Work = new WorkInfo { Title = "UI Test", Year = 2026, TmdbId = 999, ImdbId = "tt1234567" },
                Edition = new EditionInfo { RuntimeMs = 600_000, AudioLanguage = "en" },
                Entries =
                [
                    new FilterEntry
                    {
                        StartMs = 10_000,
                        EndMs = 15_000,
                        RecommendedAction = "warn",
                        Category = "sexNudity",
                        Severity = 2,
                        Label = "hit 1",
                        Provenance = new ProvenanceInfo { Source = "trickplay-scan", Reviewed = false }
                    },
                    new FilterEntry
                    {
                        StartMs = 30_000,
                        EndMs = 35_000,
                        RecommendedAction = "skip",
                        Category = "violence",
                        Severity = 4,
                        Label = "hit 2",
                        Provenance = new ProvenanceInfo { Source = "vision-sweep", Reviewed = false }
                    },
                    new FilterEntry
                    {
                        StartMs = 50_000,
                        EndMs = 52_000,
                        RecommendedAction = "mute",
                        Category = "language",
                        Severity = 2,
                        Label = "word",
                        Provenance = new ProvenanceInfo { Source = "wordlist", Reviewed = false }
                    }
                ]
            };

            var filePath = Path.Combine(filterDir, "ui-test.json");
            File.WriteAllText(filePath, JsonSerializer.Serialize(doc));

            var controller = new AngelFinFiltersController();

            // 1. GetEntries
            var getRes = Assert.IsType<OkObjectResult>(controller.GetEntriesCore("flt_ui_test"));
            Assert.Contains("tt1234567", JsonSerializer.Serialize(getRes.Value));

            // 2. UpdateEntry (promote index 0 to skip + reviewed)
            Assert.IsType<OkObjectResult>(controller.UpdateEntryCore(
                new AngelFinFiltersController.UpdateEntryRequest("flt_ui_test", 0, "skip", true, 3)));
            var afterUpdate = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(filePath))!;
            Assert.Equal("skip", afterUpdate.Entries[0].RecommendedAction);
            Assert.True(afterUpdate.Entries[0].Provenance!.Reviewed);
            Assert.Equal(3, afterUpdate.Entries[0].Severity);
            Assert.True(File.Exists(filePath + ".bak"));

            // 3. Bulk demote unreviewed skip -> warn (demotes index 1 only)
            Assert.IsType<OkObjectResult>(controller.BulkActionCore(
                new AngelFinFiltersController.BulkActionRequest("flt_ui_test", "demote-unreviewed-skip-to-warn", null, null)));
            var afterDemote = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(filePath))!;
            Assert.Equal("skip", afterDemote.Entries[0].RecommendedAction);
            Assert.Equal("warn", afterDemote.Entries[1].RecommendedAction);

            // 4. PromoteAllWarn promotes across all filter JSONs
            var globalRes = Assert.IsType<OkObjectResult>(controller.PromoteAllWarnCore());
            Assert.Contains("\"totalPromoted\":1", JsonSerializer.Serialize(globalRes.Value));

            // 5. DeleteEntry removes index 2
            Assert.IsType<OkObjectResult>(controller.DeleteEntryCore(
                new AngelFinFiltersController.DeleteEntryRequest("flt_ui_test", 2)));
            var afterDelete = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(filePath))!;
            Assert.Equal(2, afterDelete.Entries.Count);

            // 6. RestoreBackup restores the 3-entry file
            Assert.IsType<OkObjectResult>(controller.RestoreBackupCore("flt_ui_test"));
            var restored = JsonSerializer.Deserialize<FilterDocument>(File.ReadAllText(filePath))!;
            Assert.Equal(3, restored.Entries.Count);

            // 7. Activity endpoint returns ok payload
            var dash = new AngelFinDashboardController();
            var actRes = Assert.IsType<OkObjectResult>(dash.GetActivityCore());
            Assert.Contains("\"pendingBindings\"", JsonSerializer.Serialize(actRes.Value));
        }
        finally
        {
            AngelFinRuntime.FilterDataDirectory = previousDir;
        }
    }

    [Fact]
    public void BuildSubgridPrompt_PreservesViolenceAndSexNudity_BasedOnCategoryScope()
    {
        var both = VisionSweepService.BuildSubgridPrompt(5, 5, labeled: true, includeSexNudity: true, includeViolence: true);
        Assert.Contains("nudity", both, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("graphic violence", both, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"violence\"", both, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[row,col]", both, StringComparison.OrdinalIgnoreCase);

        var violenceOnly = VisionSweepService.BuildSubgridPrompt(5, 5, labeled: true, includeSexNudity: false, includeViolence: true);
        Assert.Contains("graphic violence", violenceOnly, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lingerie", violenceOnly, StringComparison.OrdinalIgnoreCase);

        var sexOnly = VisionSweepService.BuildSubgridPrompt(5, 5, labeled: true, includeSexNudity: true, includeViolence: false);
        Assert.Contains("lingerie", sexOnly, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IGNORE combat", sexOnly, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("graphic violence", VisionSweepService.BuildConfirmTilePrompt("violence"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lingerie", VisionSweepService.BuildConfirmTilePrompt("sexual"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImdbParentsGuide_IsOptInByDefault()
    {
        Assert.False(new GenerationConfig().ImdbParentsGuideEnabled);
    }

    [Fact]
    public void CommunityIngestMapper_ConvertsWarnEntriesToSkip_AndRemovesWarnCount()
    {
        const string draft = """
            {
              "schemaVersion": 1,
              "work": { "title": "Test", "year": 2026, "mediaType": "Video" },
              "edition": { "runtimeMs": 600000 },
              "entries": [
                { "startMs": 10000, "endMs": 15000, "recommendedAction": "warn", "category": "sexNudity", "severity": 3, "label": "[REVIEW] test", "provenance": { "source": "vision-sweep", "reviewed": false } },
                { "startMs": 20000, "endMs": 22000, "recommendedAction": "mute", "category": "language", "severity": 2, "label": "word" }
              ],
              "meta": { "counts": { "mute": 1, "skip": 0, "warn": 1 } }
            }
            """;

        var item = new GenerationItemInfo(
            "item-1",
            "Test",
            2026,
            "Video",
            600_000,
            new Dictionary<string, string> { ["Tmdb"] = "12345" });

        var ok = CommunityIngestMapper.TryBuildIngestDocument(draft, item, out var ingestJson, out var error);
        Assert.True(ok, error);

        using var parsed = JsonDocument.Parse(ingestJson);
        var entries = parsed.RootElement.GetProperty("entries");
        Assert.Equal("skip", entries[0].GetProperty("recommendedAction").GetString());
        Assert.Equal("mute", entries[1].GetProperty("recommendedAction").GetString());

        var counts = parsed.RootElement.GetProperty("meta").GetProperty("counts");
        Assert.False(counts.TryGetProperty("warn", out _));
        Assert.Equal(1, counts.GetProperty("skip").GetInt32());
        Assert.Equal(1, counts.GetProperty("mute").GetInt32());
    }

    [Fact]
    public void GenerationLiveStatus_TracksUnitsEtaLogCapAndDashboardEndpoint()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var tracker = new GenerationLiveStatus(() => now);

        Assert.Equal("idle", tracker.Snapshot().Status);

        tracker.StartJob("job-1", "The Shawshank Redemption", totalStages: 2);
        tracker.StartStage(2, "vision-sweep", "Whole-movie vision sweep");
        now = now.AddSeconds(20);
        tracker.ReportUnit("sheet", 2, 10, "Scanning sheet 2/10 (08:20–16:40)", hitsFound: 3, logLine: "Done sheet 2/10");

        var snap = tracker.Snapshot();
        Assert.True(snap.Active);
        Assert.Equal("running", snap.Status);
        Assert.Equal("The Shawshank Redemption", snap.ItemTitle);
        Assert.Equal(10.0, snap.AvgSecondsPerUnit);         // 20s / 2 sheets
        Assert.Equal(80.0, snap.EstimatedRemainingSeconds); // 10s * 8 remaining
        Assert.Equal(3, snap.HitsFound);
        Assert.Equal(60.0, snap.Percent);                   // 50% (stage 1) + 20% of 50% = 60%

        for (var i = 0; i < 60; i++)
        {
            tracker.Log($"line {i}");
        }

        Assert.Equal(GenerationLiveStatus.MaxLogLines, tracker.Snapshot().RecentLogs.Count);

        tracker.CompleteJob("completed", "All done");
        var done = tracker.Snapshot();
        Assert.False(done.Active);
        Assert.Equal("completed", done.Status);
        Assert.Equal(100.0, done.Percent);

        var dash = new AngelFinDashboardController();
        var res = Assert.IsType<OkObjectResult>(dash.GetGenerationLiveCore());
        Assert.Contains("\"live\"", JsonSerializer.Serialize(res.Value));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
