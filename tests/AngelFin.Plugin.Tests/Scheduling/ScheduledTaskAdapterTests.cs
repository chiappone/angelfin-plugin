using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Scheduling;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Scheduling;

/// <summary>PLG-044: reusable IScheduledTask wrapper pattern.</summary>
public sealed class ScheduledTaskAdapterTests
{
    private static ScheduledTaskAdapter CreateAdapter(
        IPluginScheduledTask inner,
        FakeLogger? logger = null)
    {
        logger ??= new FakeLogger();
        return new TestScheduledTaskAdapter(
            inner,
            new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance),
            new PluginTaskProgressRegistry(),
            new NullLoggerFactoryAdapter(logger));
    }

    [Fact]
    public void Metadata_IsDelegatedToInnerTask()
    {
        var inner = new FakePluginTask(name: "Inner name", key: "InnerKey");
        var adapter = CreateAdapter(inner);

        Assert.Equal("Inner name", adapter.Name);
        Assert.Equal("InnerKey", adapter.Key);
        Assert.Equal("Fake task description", adapter.Description);
        Assert.Equal("AngelFin", adapter.Category);
        Assert.Same(inner, adapter.Inner);
    }

    [Fact]
    public void GetDefaultTriggers_MapsAgnosticTriggersToJellyfin()
    {
        var inner = new FakePluginTask
        {
            DefaultTriggers =
            [
                PluginTaskTrigger.Every(TimeSpan.FromMinutes(30)),
                PluginTaskTrigger.DailyAt(new TimeSpan(3, 30, 0)),
                new PluginTaskTrigger(PluginTaskTriggerType.Startup)
            ]
        };
        var adapter = CreateAdapter(inner);

        var triggers = adapter.GetDefaultTriggers().ToList();

        Assert.True(triggers.Count == 3, $"expected 3 triggers, got {triggers.Count}");
        Assert.Equal(TaskTriggerInfoType.IntervalTrigger, triggers[0].Type);
        Assert.Equal(TimeSpan.FromMinutes(30).Ticks, triggers[0].IntervalTicks);
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, triggers[1].Type);
        Assert.Equal(new TimeSpan(3, 30, 0).Ticks, triggers[1].TimeOfDayTicks);
        Assert.Equal(TaskTriggerInfoType.StartupTrigger, triggers[2].Type);
    }

    [Fact]
    public async Task ExecuteAsync_DelegatesAndForwardsProgress()
    {
        var inner = new FakePluginTask();
        var adapter = CreateAdapter(inner);
        var progress = new ProgressCollector();

        await adapter.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal(1, inner.ExecuteCount);
        await progress.WaitUntilAsync(v => v.Contains(50) && v.Contains(100));
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesCancellation()
    {
        var adapter = CreateAdapter(new FakePluginTask(body: (_, ct) => throw new OperationCanceledException(ct)));
        var progress = new ProgressCollector();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => adapter.ExecuteAsync(progress, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_RecordsCompletionInProgressRegistry()
    {
        var registry = new PluginTaskProgressRegistry();
        var adapter = new TestScheduledTaskAdapter(
            new FakePluginTask(key: "RegKey"),
            new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance),
            registry,
            new NullLoggerFactoryAdapter(new FakeLogger()));

        await adapter.ExecuteAsync(new ProgressCollector(), CancellationToken.None);

        var snapshot = registry.TryGet("RegKey");
        Assert.NotNull(snapshot);
        Assert.Equal(PluginTaskState.Completed, snapshot.State);
        Assert.Equal(100, snapshot.Percent);
        Assert.NotNull(snapshot.StartedUtc);
        Assert.NotNull(snapshot.LastUpdateUtc);
    }

    [Fact]
    public async Task ExecuteAsync_RecordsFailureInRegistryAndRethrows()
    {
        var registry = new PluginTaskProgressRegistry();
        var adapter = new TestScheduledTaskAdapter(
            new FakePluginTask(key: "FailKey", body: (_, _) => throw new InvalidOperationException("boom")),
            new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance),
            registry,
            new NullLoggerFactoryAdapter(new FakeLogger()));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => adapter.ExecuteAsync(new ProgressCollector(), CancellationToken.None));

        var snapshot = registry.TryGet("FailKey");
        Assert.NotNull(snapshot);
        Assert.Equal(PluginTaskState.Failed, snapshot.State);
        Assert.Equal("boom", snapshot.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_LogsWaitingWhenGateIsHeld_LogVerified()
    {
        // PLG-044 acceptance: two plugin tasks cannot run concurrently (log-verified).
        var logger = new FakeLogger();
        var gateLogger = new GateLoggerCapture(logger);
        var gate = new PluginTaskSerializationGate(gateLogger);

        var blockerTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TestScheduledTaskAdapter(
            new FakePluginTask(name: "First task", body: (_, _) =>
            {
                firstStarted.TrySetResult();
                return blockerTcs.Task;
            }),
            gate,
            new PluginTaskProgressRegistry(),
            new NullLoggerFactoryAdapter(new FakeLogger()));
        var second = new TestScheduledTaskAdapter(
            new FakePluginTask(name: "Second task", key: "SecondTask"),
            gate,
            new PluginTaskProgressRegistry(),
            new NullLoggerFactoryAdapter(logger));

        var firstRun = first.ExecuteAsync(new ProgressCollector(), CancellationToken.None);
        await firstStarted.Task;
        var secondRun = second.ExecuteAsync(new ProgressCollector(), CancellationToken.None);

        // Give the second task a beat; it must be waiting on the gate, not running.
        await Task.Delay(100);
        Assert.False(secondRun.IsCompleted, "second task must be serialized behind the first");

        blockerTcs.SetResult();
        await Task.WhenAll(firstRun, secondRun);

        Assert.Contains(logger.Messages, m => m.Contains("Second task") && m.Contains("waiting"));
        Assert.Equal(1, ((FakePluginTask)second.Inner).ExecuteCount);
    }

    /// <summary>Bridges a capturing logger into the generic ILogger<T> ctor slot.</summary>
    private sealed class NullLoggerFactoryAdapter : ILogger<ScheduledTaskAdapter>
    {
        private readonly FakeLogger _inner;
        public NullLoggerFactoryAdapter(FakeLogger inner) => _inner = inner;

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    /// <summary>Bridges a capturing logger into the gate's ILogger slot.</summary>
    private sealed class GateLoggerCapture : ILogger<PluginTaskSerializationGate>
    {
        private readonly FakeLogger _inner;
        public GateLoggerCapture(FakeLogger inner) => _inner = inner;

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
