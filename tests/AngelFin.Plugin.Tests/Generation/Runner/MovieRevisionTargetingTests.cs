using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Registry;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Security;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using AngelFin.Plugin.Tests.Registry;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Item 9: regenerating a movie targets the existing Community chain as a
/// revision (same item AND same work), fails clearly when the prior chain is
/// missing or belongs to another account instead of silently creating a new
/// chain, and first-time movies still publish a new chain.
/// </summary>
public sealed class MovieRevisionTargetingTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public MovieRevisionTargetingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-movie-revision-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string DraftJson(string title = "Movie", int year = 2021) =>
        $$"""{"schemaVersion":1,"work":{"title":"{{title}}","year":{{year}}},"entries":[]}""";

    private GenerationConfigStore NewConfigStore()
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig { GenerationEnabled = true });
        return store;
    }

    private GenerationJobQueue NewQueue() => new(_dir, NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(GenerationJobQueue queue, Func<ICommunityDraftClient?> clientFactory)
    {
        return new GenerationRunnerTask(
            queue,
            new FakePipeline("assemble")
            {
                Behaviors =
                {
                    ["assemble"] = context =>
                    {
                        Directory.CreateDirectory(context.WorkingDirectory);
                        var draftPath = Path.Combine(context.WorkingDirectory, "draft.json");
                        File.WriteAllText(draftPath, DraftJson());
                        return new GenerationStageOutcome(true, Detail: "draft", DraftPath: draftPath);
                    }
                }
            },
            NewConfigStore(),
            _time,
            _registry,
            _dir,
            NullLogger<GenerationRunnerTask>.Instance,
            clientFactory,
            new FakeItemProvisioner(new GenerationItemInfo(
                "item1", "Movie", 2021, "Video", 7_200_000,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "555368" })),
            filterDataDirectory: null);
    }

    private GenerationJob SeedCompletedJob(
        GenerationJobQueue queue, string itemId, string title, int year,
        string? communityFilterId = null, int revision = 1)
    {
        var (job, _) = queue.Enqueue(
            new GenerationJobRequest(itemId, "edition-a", ["language"], ForceRegenerate: true), "fp1");
        Assert.NotNull(job);
        var draftPath = Path.Combine(_dir, $"draft-{job!.JobId}.json");
        File.WriteAllText(draftPath, DraftJson(title, year));
        queue.Update(job with
        {
            Status = GenerationJobStatus.Completed,
            DraftPath = draftPath,
            CommunityFilterId = communityFilterId,
            CommunityRevisionId = communityFilterId is null ? null : $"rev-{revision}",
            CommunityRevision = communityFilterId is null ? null : revision,
            CommunityStatus = communityFilterId is null ? null : "PENDING_REVIEW"
        });
        _time.Advance(TimeSpan.FromSeconds(1));
        return job with { Status = GenerationJobStatus.Completed, DraftPath = draftPath };
    }

    private GenerationJob EnqueueRegeneration(GenerationJobQueue queue)
    {
        var (job, created) = queue.Enqueue(
            new GenerationJobRequest("item1", "edition-a", ["language"], ForceRegenerate: true), "fp1");
        Assert.True(created);
        return job!;
    }

    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewClient(
        Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> responder)
    {
        var handler = new StubCommunityHandler { Responder = responder };
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://registry.test/") };
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, new DeviceToken { Token = "secret-token" });
        return (new JellyfinCommunityDraftClient(http), handler);
    }

    private const string RevisionOkBody =
        """{"filterId":"flt-existing","revisionId":"rev-2","revision":2,"status":"PENDING_REVIEW","etag":"\"e2\""}""";

    private const string NewChainOkBody =
        """{"filterId":"flt-new","revisionId":"rev-1","revision":1,"status":"PENDING_REVIEW","etag":"\"e1\""}""";

    // ---- runner auto-publish path -----------------------------------------

    [Fact]
    public async Task RegeneratedMovie_WithPriorChain_PublishesRevisionOfThatChain()
    {
        var queue = NewQueue();
        SeedCompletedJob(queue, "item1", "Movie", 2021, communityFilterId: "flt-existing", revision: 1);
        var current = EnqueueRegeneration(queue);
        var (client, handler) = NewClient(_ => (HttpStatusCode.Created, RevisionOkBody));

        await NewRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("flt-existing", finished.CommunityFilterId);
        Assert.Equal("rev-2", finished.CommunityRevisionId);
        Assert.Equal(2, finished.CommunityRevision);
        Assert.Null(finished.CommunityIngestError);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", request.Path);
        Assert.Contains("\"via\":\"plugin\"", request.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":"not_found","message":"filter not found"}}""", "missing")]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"code":"forbidden","message":"chain belongs to another account"}}""", "another account")]
    public async Task RegeneratedMovie_PriorChainUnavailable_FailsClearlyWithoutCreatingNewChain(
        HttpStatusCode status, string body, string expectedText)
    {
        var queue = NewQueue();
        SeedCompletedJob(queue, "item1", "Movie", 2021, communityFilterId: "flt-existing", revision: 1);
        var current = EnqueueRegeneration(queue);
        var (client, handler) = NewClient(_ => (status, body));

        await NewRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains(expectedText, finished.CommunityIngestError!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("refusing to create a new chain", finished.CommunityIngestError!, StringComparison.OrdinalIgnoreCase);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", request.Path);
    }

    [Fact]
    public async Task RegeneratedMovie_DifferentWorkOnSameItem_DoesNotTargetPriorChain()
    {
        var queue = NewQueue();
        SeedCompletedJob(queue, "item1", "Different Movie", 2020, communityFilterId: "flt-other", revision: 1);
        var current = EnqueueRegeneration(queue);
        var (client, handler) = NewClient(_ => (HttpStatusCode.Created, NewChainOkBody));

        await NewRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("/api/registry/v1/filters", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task FirstTimeMovie_PublishesNewChainAsBefore()
    {
        var queue = NewQueue();
        var current = EnqueueRegeneration(queue);
        var (client, handler) = NewClient(_ => (HttpStatusCode.Created, NewChainOkBody));

        await NewRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
        Assert.Equal("flt-new", finished.CommunityFilterId);
        Assert.Equal("/api/registry/v1/filters", Assert.Single(handler.Requests).Path);
    }

    // ---- manual publish fallback path -------------------------------------

    private GenerationJobQueue NewControllerQueue(out GenerationJob current)
    {
        var queue = NewQueue();
        SeedCompletedJob(queue, "item1", "Movie", 2021, communityFilterId: "flt-existing", revision: 1);
        var job = EnqueueRegeneration(queue);
        var draftPath = Path.Combine(_dir, $"current-{job.JobId}.json");
        File.WriteAllText(draftPath, DraftJson());
        queue.Update(job with { Status = GenerationJobStatus.Completed, DraftPath = draftPath });
        current = job with { Status = GenerationJobStatus.Completed, DraftPath = draftPath };
        return queue;
    }

    [Fact]
    public async Task PublishCore_RegeneratedMovie_DefaultsToExistingChainRevision()
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewClient(_ => (HttpStatusCode.Created, RevisionOkBody));

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("flt-existing", outcome.FilterId);
        Assert.Equal("rev-2", outcome.RevisionId);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":"not_found","message":"filter not found"}}""", "missing")]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"code":"forbidden","message":"chain belongs to another account"}}""", "another account")]
    public async Task PublishCore_RegeneratedMovie_PriorChainUnavailable_FailsClearly(
        HttpStatusCode status, string body, string expectedText)
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewClient(_ => (status, body));

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains(expectedText, outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("refusing to create a new chain", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task PublishCore_FirstTimeMovie_StillPublishesNewChain()
    {
        var store = NewConfigStore();
        var queue = new GenerationJobQueue(_dir, store, _time, _ => { });
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language"]), "fp1");
        var draftPath = Path.Combine(_dir, "first-draft.json");
        File.WriteAllText(draftPath, DraftJson());
        queue.Update(job! with { Status = GenerationJobStatus.Completed, DraftPath = draftPath });
        var current = job! with { Status = GenerationJobStatus.Completed, DraftPath = draftPath };
        var (client, handler) = NewClient(_ => (HttpStatusCode.Created, NewChainOkBody));

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("/api/registry/v1/filters", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task RegeneratedMovie_PriorDraftUnreadable_StillTargetsExistingChain()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix file-mode "unreadable" fixture only
        }

        var queue = NewQueue();
        var prior = SeedCompletedJob(queue, "item1", "Movie", 2021, communityFilterId: "flt-existing", revision: 1);
        var priorPath = queue.Jobs.Single(j => j.JobId == prior.JobId).DraftPath!;
        File.SetUnixFileMode(priorPath, UnixFileMode.None);
        try
        {
            var current = EnqueueRegeneration(queue);
            var (client, handler) = NewClient(_ => (HttpStatusCode.Created, RevisionOkBody));

            await NewRunner(queue, () => client)
                .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

            var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
            Assert.Equal("flt-existing", finished.CommunityFilterId);
            Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
        }
        finally
        {
            File.SetUnixFileMode(priorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void DescribeRevisionFailure_UsesHttpStatus_NotMessageOrIdDigits()
    {
        var forbiddenWith404Text = CommunityRevisionTarget.DescribeRevisionFailure(
            "flt_404_999", 403, "registry returned 403 Forbidden: message mentions 404");
        Assert.Contains("another account", forbiddenWith404Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("is missing", forbiddenWith404Text, StringComparison.OrdinalIgnoreCase);

        var missingWith403Text = CommunityRevisionTarget.DescribeRevisionFailure(
            "flt_403_999", 404, "registry returned 404 Not Found: message mentions 403");
        Assert.Contains("is missing", missingWith403Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("another account", missingWith403Text, StringComparison.OrdinalIgnoreCase);

        var generic = CommunityRevisionTarget.DescribeRevisionFailure(
            "flt_404_403", 500, "registry returned 500 and text 404");
        Assert.Contains("failed", generic, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("is missing", generic, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("another account", generic, StringComparison.OrdinalIgnoreCase);
    }

    private const string NotFoundBody = """{"error":{"code":"not_found","message":"filter 404 not found"}}""";

    private static (JellyfinCommunityDraftClient Client, StubCommunityHandler Handler) NewRevisionFallbackClient()
    {
        return NewClient(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/revisions", StringComparison.Ordinal)
                ? (HttpStatusCode.NotFound, NotFoundBody)
                : (HttpStatusCode.Created, NewChainOkBody));
    }

    [Fact]
    public async Task PublishCore_404PriorChain_OffersExplicitNewChoice_ButNeverAutoPublishesNew()
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewRevisionFallbackClient();

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("new-after-404", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.True(outcome.CanPublishNewAfter404);
        Assert.Equal("flt-existing", outcome.PriorChainId);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }

    [Theory]
    [InlineData("new-after-404", false)]
    [InlineData("new", true)]
    public async Task PublishCore_404PriorChain_WithExplicitConfirmation_PublishesNewChain(
        string mode, bool confirmNewAfter404)
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewRevisionFallbackClient();

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, mode, filterId: null, confirm: "yes", client: client, queue: queue,
                confirmNewAfter404: confirmNewAfter404);

        Assert.True(outcome.Ok, outcome.Detail);
        Assert.Equal("flt-new", outcome.FilterId);
        Assert.Equal(
            ["/api/registry/v1/filters/flt-existing/revisions", "/api/registry/v1/filters"],
            handler.Requests.Select(r => r.Path).ToArray());
    }

    [Fact]
    public async Task PublishCore_403PriorChain_NeverPublishesNewEvenWithExplicitChoice()
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewClient(_ =>
            (HttpStatusCode.Forbidden, """{"error":{"code":"forbidden","message":"chain belongs to another account"}}"""));

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new-after-404", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("another account", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(outcome.CanPublishNewAfter404);
        Assert.Null(outcome.PriorChainId);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }


    [Fact]
    public void ResultPage_After404_ShowsExplicitConfirmedPublishNewForm()
    {
        var outcome = new CommunityPublishOutcome(
            false, "prior chain missing (404) — offering explicit choice",
            CanPublishNewAfter404: true, PriorChainId: "flt-existing");

        var page = new AngelFinCommunityController()
            .CommunityResultPage("Publish to Community", false, outcome.Detail, outcome, "job<&\"x");

        var content = Assert.IsType<ContentResult>(page).Content!;
        Assert.Contains("action='/AngelFin/community/publish'", content);
        Assert.Contains("name='mode' value='new-after-404'", content);
        Assert.Contains("name='confirmNewAfter404' value='true'", content);
        Assert.Contains("name='confirm' value='yes'", content);
        Assert.Contains("data-confirm=", content);
        Assert.Contains("Publish as new chain", content);
        Assert.DoesNotContain("<script", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("job&lt;&amp;&quot;x", content); // escaping preserved
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "flt-existing")]
    public void ResultPage_WhenNewChoiceNotAllowed_HasNoPublishNewButton(bool canOffer, string? chainId)
    {
        var outcome = new CommunityPublishOutcome(
            false, "forbidden/other failure", CanPublishNewAfter404: canOffer, PriorChainId: chainId);

        var page = new AngelFinCommunityController()
            .CommunityResultPage("Publish to Community", false, outcome.Detail, outcome, "job-1");

        var content = Assert.IsType<ContentResult>(page).Content!;
        if (!canOffer)
        {
            Assert.DoesNotContain("Publish as new chain", content);
            Assert.DoesNotContain("new-after-404", content);
            Assert.DoesNotContain("confirmNewAfter404", content);
            Assert.DoesNotContain("data-confirm='", content);
        }
        else
        {
            // 403/other failures set CanPublishNewAfter404=false in PublishCore;
            // this sanity branch confirms the rendering gate is the flag itself.
            Assert.Contains("Publish as new chain", content);
        }
    }

    [Fact]
    public async Task PublishCore_EditionIdentityViolation_ReportsSpecificMessageAndNoNewChain()
    {
        var queue = NewControllerQueue(out var current);
        var (client, handler) = NewClient(_ =>
            (HttpStatusCode.BadRequest,
                """{"error":{"code":"edition-identity-violation","message":"edition name/runtimeMs differs from chain"}}"""));

        var (outcome, _, _) = await new AngelFinCommunityController()
            .PublishCore(current.JobId, "new", filterId: null, confirm: "yes", client: client, queue: queue);

        Assert.False(outcome.Ok);
        Assert.Contains("edition identity violation", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no new chain", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(outcome.CanPublishNewAfter404);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task RegeneratedMovie_EditionIdentityViolation_ReportsClearMessageAndDoesNotDuplicate()
    {
        var queue = NewQueue();
        SeedCompletedJob(queue, "item1", "Movie", 2021, communityFilterId: "flt-existing", revision: 1);
        var current = EnqueueRegeneration(queue);
        var (client, handler) = NewClient(_ =>
            (HttpStatusCode.BadRequest,
                """{"error":{"code":"edition-identity-violation","message":"edition runtimeMs/name differs from chain"}}"""));

        await NewRunner(queue, () => client)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == current.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.CommunityFilterId);
        Assert.NotNull(finished.CommunityIngestError);
        Assert.Contains("edition identity violation", finished.CommunityIngestError!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no new chain", finished.CommunityIngestError!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/api/registry/v1/filters/flt-existing/revisions", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public void DescribeRevisionFailure_EditionIdentityViolation_HasSpecificMessage()
    {
        var detail = CommunityRevisionTarget.DescribeRevisionFailure(
            "flt-existing", 400, "registry returned 400: edition mismatch", "edition-identity-violation");

        Assert.Contains("edition identity violation", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nothing duplicated", detail, StringComparison.OrdinalIgnoreCase);
    }

}
