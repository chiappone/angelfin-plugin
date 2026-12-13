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
        store.Save(new GenerationConfig { ExternalInferenceConsent = true, GenerationEnabled = true });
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

    private static string DashboardHtml() =>
        (new AngelFinDashboardController().Index() as Microsoft.AspNetCore.Mvc.ContentResult)!.Content!;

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
}
