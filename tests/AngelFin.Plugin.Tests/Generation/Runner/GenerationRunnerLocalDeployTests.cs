using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Runner;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Tests.Generation.GateMatrix;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Generation.Runner;

/// <summary>
/// Local auto-deploy hook on the generation runner: a completed draft is
/// automatically published into the filter data directory (LocalFilterId
/// recorded on the job), deploy failure never fails the completed job
/// (LocalDeployError recorded instead), and no filter directory configured
/// skips the deploy entirely.
/// </summary>
public sealed class GenerationRunnerLocalDeployTests : IDisposable
{
    private const string DraftJson = """
        {"schemaVersion":1,"work":{"title":"Fight Club","year":1999},
         "edition":{"runtimeMs":7200000},
         "entries":[{"startMs":1000,"endMs":2000,"category":"language","recommendedAction":"mute","severity":2}]}
        """;

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FakeTimeProvider _time = new();
    private readonly PluginTaskProgressRegistry _registry = new();

    public GenerationRunnerLocalDeployTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-local-deploy-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private GenerationConfigStore NewConfigStore()
    {
        var store = new GenerationConfigStore(_dir);
        store.Save(new GenerationConfig
        {
            ExternalInferenceConsent = true,
            GenerationEnabled = true
        });
        return store;
    }

    private GenerationJobQueue NewQueue(GenerationConfigStore? store = null) =>
        new(_dir, store ?? NewConfigStore(), _time, _ => { });

    private GenerationRunnerTask NewRunner(
        GenerationJobQueue queue,
        IGenerationPipeline pipeline,
        string? filterDataDirectory,
        GenerationConfigStore? store = null,
        IGenerationItemProvisioner? items = null) =>
        new(
            queue,
            pipeline,
            store ?? NewConfigStore(),
            _time,
            _registry,
            _dir,
            NullLogger<GenerationRunnerTask>.Instance,
            itemProvisioner: items ?? new FakeItemProvisioner(FightClubItem()),
            filterDataDirectory: filterDataDirectory);

    /// <summary>Item facts for the test item ("item1") — TMDB 550, like the real movie.</summary>
    private static GenerationItemInfo FightClubItem(long? tmdb = 550) =>
        new(
            "item1",
            "Fight Club",
            1999,
            "Video",
            7_200_000,
            tmdb is long t
                ? new Dictionary<string, string> { ["Tmdb"] = t.ToString(System.Globalization.CultureInfo.InvariantCulture), ["Imdb"] = "tt0137523" }
                : new Dictionary<string, string>());

    private static FakePipeline DraftPipeline(string draftPath) =>
        new("assemble")
        {
            Behaviors =
            {
                ["assemble"] = _ => new GenerationStageOutcome(true, Detail: "draft", DraftPath: draftPath)
            }
        };

    private GenerationJob EnqueueOne(GenerationJobQueue queue)
    {
        var (job, _) = queue.Enqueue(new GenerationJobRequest("item1", "edition-a", ["language"]), "fp1");
        Assert.True(job is not null);
        return job!;
    }

    [Fact]
    public async Task CompletedJob_DeploysDraftLocally_RecordsLocalFilterId()
    {
        var draftPath = Path.Combine(_dir, "job-1", "draft.json");
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        File.WriteAllText(draftPath, DraftJson);

        var queue = NewQueue();
        var job = EnqueueOne(queue);

        await NewRunner(queue, DraftPipeline(draftPath), _filterDir)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Equal("flt_fight_club_1999", finished.LocalFilterId);
        Assert.Null(finished.LocalDeployError);

        // The draft appeared in the filter directory as a real filter document.
        var deployedPath = Path.Combine(_filterDir, "fight-club.json");
        Assert.True(File.Exists(deployedPath));
        Assert.Contains("flt_fight_club_1999", File.ReadAllText(deployedPath));

        // The original draft stays untouched in the job directory.
        Assert.True(File.Exists(finished.DraftPath));
        Assert.Equal(DraftJson, File.ReadAllText(finished.DraftPath!));
    }

    [Fact]
    public async Task DeployFailure_RecordsLocalDeployError_JobStillCompletes()
    {
        // Draft path that does not exist — the deployer reports an error
        // instead of throwing.
        var missingDraftPath = Path.Combine(_dir, "job-1", "missing-draft.json");

        var queue = NewQueue();
        var job = EnqueueOne(queue);

        await NewRunner(queue, DraftPipeline(missingDraftPath), _filterDir)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.LocalFilterId);
        Assert.NotNull(finished.LocalDeployError);
        Assert.Contains("unreadable", finished.LocalDeployError);

        // Nothing was written into the filter directory.
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }

    [Fact]
    public async Task NoFilterDataDirectory_SkipsLocalDeploy_NoErrorRecorded()
    {
        var draftPath = Path.Combine(_dir, "job-1", "draft.json");
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        File.WriteAllText(draftPath, DraftJson);

        var queue = NewQueue();
        var job = EnqueueOne(queue);

        await NewRunner(queue, DraftPipeline(draftPath), filterDataDirectory: null)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.LocalFilterId);
        Assert.Null(finished.LocalDeployError);
        Assert.True(File.Exists(finished.DraftPath));
    }

    [Fact]
    public async Task LocalDeployFields_PersistAcrossQueueReload()
    {
        var draftPath = Path.Combine(_dir, "job-1", "draft.json");
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        File.WriteAllText(draftPath, DraftJson);

        var queue = NewQueue();
        var job = EnqueueOne(queue);

        await NewRunner(queue, DraftPipeline(draftPath), _filterDir)
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var reloaded = new GenerationJobQueue(_dir, NewConfigStore(), _time, _ => { });
        var persisted = reloaded.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal("flt_fight_club_1999", persisted.LocalFilterId);
        Assert.Null(persisted.LocalDeployError);
    }

    [Fact]
    public async Task ItemWithoutTmdb_LocalDeployFailsClosed_RecordsError_JobStillCompletes()
    {
        var draftPath = Path.Combine(_dir, "job-1", "draft.json");
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        File.WriteAllText(draftPath, DraftJson);

        var queue = NewQueue();
        var job = EnqueueOne(queue);

        await NewRunner(queue, DraftPipeline(draftPath), _filterDir,
                items: new FakeItemProvisioner(FightClubItem(tmdb: null)))
            .ExecuteAsync(new Progress<double>(_ => { }), CancellationToken.None);

        var finished = queue.Jobs.Single(j => j.JobId == job.JobId);
        Assert.Equal(GenerationJobStatus.Completed, finished.Status);
        Assert.Null(finished.LocalFilterId);
        Assert.NotNull(finished.LocalDeployError);
        Assert.Contains("TMDB", finished.LocalDeployError);
        Assert.False(Directory.Exists(_filterDir) && Directory.EnumerateFiles(_filterDir).Any());
    }
}
