using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Taglines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// Scheduled task: startup + 5-minute interval triggers, execute runs the
/// reconcile pass, and the best-effort runtime hook is safe with no service.
/// </summary>
public sealed class TaglineReconcileTaskTests : IDisposable
{
    private sealed class SyncProgress : IProgress<double>
    {
        public List<double> Values { get; } = new();

        public void Report(double value) => Values.Add(value);
    }

    private readonly string _root;
    private readonly string _filtersDir;
    private readonly FakeTaglineLibrary _library = new();
    private readonly TaglineIndicatorService _service;
    private readonly TaglineReconcileTask _task;
    private readonly TaglineIndicatorService? _priorStatic;

    public TaglineReconcileTaskTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(), "angelfin-tagline-task-tests", Guid.NewGuid().ToString("N"));
        _filtersDir = Path.Combine(_root, "filters");
        var stateDir = Path.Combine(_root, "state");
        Directory.CreateDirectory(_filtersDir);
        _service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = _filtersDir }),
            _filtersDir,
            new TaglineStateStore(stateDir),
            NullLogger<TaglineIndicatorService>.Instance);
        _task = new TaglineReconcileTask(_service, NullLogger<TaglineReconcileTask>.Instance);
        _priorStatic = AngelFinRuntime.TaglineIndicator;
    }

    public void Dispose()
    {
        AngelFinRuntime.TaglineIndicator = _priorStatic;
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void DefaultTriggers_IncludeStartupAndFiveMinuteInterval()
    {
        Assert.Contains(_task.DefaultTriggers, t => t.Type == PluginTaskTriggerType.Startup);

        var interval = Assert.Single(_task.DefaultTriggers, t => t.Type == PluginTaskTriggerType.Interval);
        Assert.Equal(TimeSpan.FromMinutes(5).Ticks, interval.IntervalTicks);

        Assert.Equal("AngelFin", _task.Category);
        Assert.Equal(TaglineReconcileTask.TaskKey, _task.Key);
        Assert.False(string.IsNullOrWhiteSpace(_task.Name));
    }

    [Fact]
    public async Task ExecuteAsync_RunsReconcile_AndReportsProgress()
    {
        File.WriteAllText(
            Path.Combine(_filtersDir, "wuthering-heights.json"),
            JsonSerializer.Serialize(TaglineTestData.MovieDocument()));
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        var progress = new SyncProgress();

        await _task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Contains(10d, progress.Values);
        Assert.Contains(100d, progress.Values);
    }

    [Fact]
    public async Task ExecuteAsync_WhenFilterDirectoryUnset_CompletesWithoutError()
    {
        var service = new TaglineIndicatorService(
            _library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions()),
            filterDataDirectory: null,
            new TaglineStateStore(Path.Combine(_root, "state2")),
            NullLogger<TaglineIndicatorService>.Instance);
        var task = new TaglineReconcileTask(service, NullLogger<TaglineReconcileTask>.Instance);
        _library.AddMovie(TaglineTestData.Movie());
        var progress = new SyncProgress();

        var exception = await Record.ExceptionAsync(() => task.ExecuteAsync(progress, CancellationToken.None));

        Assert.Null(exception);
        Assert.Empty(_library.Updates);
        Assert.Contains(100d, progress.Values);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledToken_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _task.ExecuteAsync(new SyncProgress(), cts.Token));
    }

    [Fact]
    public void ReconcileTaglinesBestEffort_WithNullService_IsNoOp()
    {
        AngelFinRuntime.TaglineIndicator = null;

        var exception = Record.Exception(() => AngelFinRuntime.ReconcileTaglinesBestEffort());

        Assert.Null(exception);
    }

    [Fact]
    public void ReconcileTaglinesBestEffort_WithService_Reconciles()
    {
        File.WriteAllText(
            Path.Combine(_filtersDir, "wuthering-heights.json"),
            JsonSerializer.Serialize(TaglineTestData.MovieDocument()));
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        AngelFinRuntime.TaglineIndicator = _service;

        AngelFinRuntime.ReconcileTaglinesBestEffort();

        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);
    }
}
