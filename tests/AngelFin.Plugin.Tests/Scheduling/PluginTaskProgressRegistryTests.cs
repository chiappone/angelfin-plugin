using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Scheduling;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Tests.Discovery;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Scheduling;

/// <summary>PLG-044: dashboard progress registry.</summary>
public sealed class PluginTaskProgressRegistryTests
{
    [Fact]
    public void Begin_Report_Complete_TracksLifecycle()
    {
        var registry = new PluginTaskProgressRegistry();

        registry.Begin("k", "Task K");
        registry.Report("k", 42);
        registry.Report("k", 150); // clamped
        registry.Complete("k");

        var snapshot = registry.TryGet("k");
        Assert.NotNull(snapshot);
        Assert.Equal("Task K", snapshot.Name);
        Assert.Equal(PluginTaskState.Completed, snapshot.State);
        Assert.Equal(100, snapshot.Percent);
    }

    [Fact]
    public void Failed_And_Cancelled_AreRecorded()
    {
        var registry = new PluginTaskProgressRegistry();

        registry.Failed("f", "boom");
        registry.Cancelled("c");

        Assert.Equal(PluginTaskState.Failed, registry.TryGet("f")!.State);
        Assert.Equal("boom", registry.TryGet("f")!.Detail);
        Assert.Equal(PluginTaskState.Cancelled, registry.TryGet("c")!.State);
    }

    [Fact]
    public void TryGet_UnknownKey_ReturnsNull() =>
        Assert.Null(new PluginTaskProgressRegistry().TryGet("nope"));

    [Fact]
    public void Snapshot_ReturnsAllKnownTasks()
    {
        var registry = new PluginTaskProgressRegistry();
        registry.Begin("a", "A");
        registry.Begin("b", "B");

        var all = registry.Snapshot();
        Assert.True(all.Count == 2, $"expected 2 tasks, got {all.Count}");
        Assert.Contains(all, s => s.Key == "a");
        Assert.Contains(all, s => s.Key == "b");
    }
}

/// <summary>PLG-044: library inventory scan task (PLG-043 consumer).</summary>
public sealed class LibraryInventoryScanTaskTests : IDisposable
{
    private readonly string _tempDir;

    public LibraryInventoryScanTaskTests()
    {
        _tempDir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "angelfin-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task ExecuteAsync_RunsFullScanAndPersistsSnapshot()
    {
        var source = new FakeLibrarySource(
            LibraryItemFactory.Movie("guid-1", tmdb: "123", runtimeMs: 600_000, title: "Movie One", year: 2020));
        var inventory = new LibraryInventoryService(source, _tempDir);
        var task = new LibraryInventoryScanTask(inventory, NullLogger<LibraryInventoryScanTask>.Instance);
        var progress = new ProgressCollector();

        await task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(1, source.CallCount);
        Assert.True(System.IO.File.Exists(inventory.SnapshotFilePath));
        Assert.True(inventory.Current.Items.Count == 1);
        await progress.WaitUntilAsync(v => v.Contains(100));
    }

    [Fact]
    public async Task AdapterRegistration_RunsScanEndToEnd()
    {
        var source = new FakeLibrarySource(
            LibraryItemFactory.Movie("guid-2", tmdb: "456"));
        var inventory = new LibraryInventoryService(source, _tempDir);
        var registry = new PluginTaskProgressRegistry();
        var adapter = new TestScheduledTaskAdapter(
            new LibraryInventoryScanTask(inventory, NullLogger<LibraryInventoryScanTask>.Instance),
            new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance),
            registry,
            new NullLoggerFactoryAdapter(new FakeLogger()));

        await adapter.ExecuteAsync(new ProgressCollector(), CancellationToken.None);

        Assert.Equal(PluginTaskState.Completed, registry.TryGet(LibraryInventoryScanTask.TaskKey)!.State);
        Assert.Equal("Scan AngelFin library inventory", adapter.Name);
        Assert.Equal(LibraryInventoryScanTask.TaskKey, adapter.Key);

        var triggers = adapter.GetDefaultTriggers().ToList();
        var daily = Assert.Single(triggers);
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, daily.Type);
    }

    private sealed class NullLoggerFactoryAdapter : Microsoft.Extensions.Logging.ILogger<ScheduledTaskAdapter>
    {
        private readonly FakeLogger _inner;
        public NullLoggerFactoryAdapter(FakeLogger inner) => _inner = inner;

        IDisposable? Microsoft.Extensions.Logging.ILogger.BeginScope<TState>(TState state) => null;
        bool Microsoft.Extensions.Logging.ILogger.IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        void Microsoft.Extensions.Logging.ILogger.Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
