using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Tests.Generation.Runner;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// Local auto-deploy surfaced in the dashboard generation queue table: the
/// locally deployed filterId shows as a small mono line under the title, and
/// a failed deploy shows a warn "deploy failed" pill with the error detail.
/// </summary>
public sealed class AngelFinDashboardGenerationQueueTests : IDisposable
{
    private readonly string _dir;
    private readonly string _generationDir;
    private readonly string _filterDir;

    public AngelFinDashboardGenerationQueueTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-dash-genqueue-tests", Guid.NewGuid().ToString("N"));
        _generationDir = Path.Combine(_dir, "generation");
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_generationDir);
        Directory.CreateDirectory(_filterDir);
    }

    public void Dispose()
    {
        AngelFinRuntime.GenerationDirectory = null;
        AngelFinRuntime.Filters = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void SeedJob(string? localFilterId, string? localDeployError)
    {
        var store = new GenerationConfigStore(_generationDir, _ => { });
        store.Save(new GenerationConfig { GenerationEnabled = true });
        var queue = new GenerationJobQueue(_generationDir, store, new FakeTimeProvider(), _ => { });
        var (job, created) = queue.Enqueue(
            new GenerationJobRequest("a1b2c3d4e5f60718293a4b5c6d7e8f90", null, ["language"]), "fp1");
        Assert.True(created);
        queue.Update(job! with
        {
            Status = GenerationJobStatus.Completed,
            LocalFilterId = localFilterId,
            LocalDeployError = localDeployError
        });
        AngelFinRuntime.GenerationDirectory = _generationDir;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private void SeedJobWithDraft(
        string draftJson,
        GenerationJobStatus status,
        string? localFilterId = null)
    {
        var store = new GenerationConfigStore(_generationDir, _ => { });
        store.Save(new GenerationConfig { GenerationEnabled = true });
        var queue = new GenerationJobQueue(_generationDir, store, new FakeTimeProvider(), _ => { });
        var (job, created) = queue.Enqueue(
            new GenerationJobRequest("a1b2c3d4e5f60718293a4b5c6d7e8f90", null, ["language"]), "fp1");
        Assert.True(created);
        var draftPath = Path.Combine(_dir, "draft.json");
        File.WriteAllText(draftPath, draftJson);
        queue.Update(job! with
        {
            Status = status,
            DraftPath = draftPath,
            LocalFilterId = localFilterId
        });
        AngelFinRuntime.GenerationDirectory = _generationDir;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private static string DashboardHtml() =>
        (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

    private static string GenerateHtml() =>
        (new AngelFinDashboardController().Generate() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

    [Fact]
    public void QueueTable_ShowsLocalFilterIdUnderTitle()
    {
        SeedJob("flt_fight_club_1999", null);

        var html = DashboardHtml();

        Assert.Contains("flt_fight_club_1999", html);
        Assert.Contains("<span class='mono muted'>flt_fight_club_1999</span>", html);
        Assert.DoesNotContain("deploy failed", html);
    }

    [Fact]
    public void QueueTable_ShowsDeployFailedPillWithErrorDetail()
    {
        SeedJob(null, "draft file unreadable: access denied");

        var html = DashboardHtml();

        Assert.Contains("deploy failed", html);
        Assert.Contains("draft file unreadable: access denied", html);
        // No filterId line without a successful deploy.
        Assert.DoesNotContain("flt_fight_club_1999", html);
    }

    [Fact]
    public void QueueTable_JobWithoutLocalDeploy_ShowsNeither()
    {
        SeedJob(null, null);

        var html = DashboardHtml();

        Assert.DoesNotContain("deploy failed", html);
        Assert.DoesNotContain("flt_fight_club", html);
    }

    private const string DraftWithSummaryJson = """
        {"schemaVersion":1,"work":{"title":"Synthetic Fixture Movie","year":2026,"mediaType":"movie"},
         "edition":{"runtimeMs":5000000},
         "meta":{"description":"Generated in-plugin from subtitles — no vision analysis.",
                 "counts":{"mute":2,"skip":0},
                 "method":{"vision":false,"subtitles":true,"llm":false},
                 "filteredContentSummary":"The filter recommends muting 2 instances of strong language. <script>alert('x')</script> & more"},
         "entries":[{"startMs":880,"endMs":2120,"recommendedAction":"mute","category":"language",
           "subcategory":"profanity","severity":2,"label":"x","provenance":{"source":"wordlist","reviewed":false}}]}
        """;

    private const string LegacyDraftWithoutSummaryJson = """
        {"schemaVersion":1,"work":{"title":"Legacy Fixture Movie","year":2001,"mediaType":"movie"},
         "edition":{"runtimeMs":5000000},
         "meta":{"description":"Generated in-plugin from subtitles — no vision analysis.",
                 "counts":{"mute":1,"skip":0},
                 "method":{"vision":false,"subtitles":true,"llm":false}},
         "entries":[{"startMs":1000,"endMs":2000,"recommendedAction":"mute","category":"language",
           "subcategory":"profanity","severity":2,"label":"x","provenance":{"source":"wordlist","reviewed":false}}]}
        """;

    [Fact]
    public void QueueTable_CompletedJob_DoesNotShowFilteredContentSummary()
    {
        SeedJobWithDraft(DraftWithSummaryJson, GenerationJobStatus.Completed, "flt_synthetic_fixture_movie_2026");

        foreach (var html in new[] { DashboardHtml(), GenerateHtml() })
        {
            Assert.DoesNotContain("gen-summary", html);
            Assert.DoesNotContain("The filter recommends muting 2 instances of strong language.", html);
            Assert.DoesNotContain("filteredContentSummary", html);
            // The Title column still renders the item (raw id fallback, no
            // library manager in unit tests) plus the LocalFilterId line.
            Assert.Contains("a1b2c3d4e5f60718293a4b5c6d7e8f90", html);
            Assert.Contains("<span class='mono muted'>flt_synthetic_fixture_movie_2026</span>", html);
            Assert.Contains("completed", html);
        }

        var css = (new AngelFinDashboardController().Styles() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;
        Assert.DoesNotContain(".gen-summary", css);
    }

    [Fact]
    public void QueueTable_LegacyCompletedJobWithoutSummary_ShowsNoSummaryBlock()
    {
        SeedJobWithDraft(LegacyDraftWithoutSummaryJson, GenerationJobStatus.Completed);

        var html = DashboardHtml();

        Assert.DoesNotContain("gen-summary", html);
        Assert.DoesNotContain("filteredContentSummary", html);
        Assert.Contains("completed", html);
    }

    [Theory]
    [InlineData(GenerationJobStatus.Failed)]
    [InlineData(GenerationJobStatus.Cancelled)]
    public void QueueTable_FailedOrCancelledJob_DoesNotShowSummary(GenerationJobStatus status)
    {
        SeedJobWithDraft(DraftWithSummaryJson, status);

        var html = DashboardHtml();

        Assert.DoesNotContain("gen-summary", html);
        Assert.DoesNotContain("The filter recommends muting 2 instances of strong language.", html);
    }
}
