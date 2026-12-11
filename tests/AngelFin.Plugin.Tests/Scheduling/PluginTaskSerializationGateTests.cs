using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Scheduling;

/// <summary>PLG-044: shared serialized-execution gate.</summary>
public sealed class PluginTaskSerializationGateTests
{
    [Fact]
    public async Task Acquire_IsExclusive()
    {
        var gate = new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance);

        var handleA = await gate.AcquireAsync("A", CancellationToken.None);
        Assert.Equal("A", gate.CurrentHolder);

        var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bTask = Task.Run(async () =>
        {
            bStarted.TrySetResult();
            using (await gate.AcquireAsync("B", CancellationToken.None))
            {
            }
        });

        await bStarted.Task;
        Assert.Equal("A", gate.CurrentHolder);

        handleA.Dispose();
        await bTask;

        Assert.Null(gate.CurrentHolder);
    }

    [Fact]
    public async Task Acquire_LogsWaitWhenContended()
    {
        var logger = new FakeLogger();
        var gate = new PluginTaskSerializationGate(new NullLoggerOfGate(logger));

        using (await gate.AcquireAsync("Holder", CancellationToken.None))
        {
            var waiter = gate.AcquireAsync("Waiter", CancellationToken.None);
            // Give the waiter a beat to log, then release.
            await Task.Delay(50);
            Assert.Contains(logger.Messages, m => m.Contains("Waiter") && m.Contains("Holder"));
        }
    }

    [Fact]
    public async Task Acquire_RespectsCancellationWhileWaiting()
    {
        var gate = new PluginTaskSerializationGate(NullLogger<PluginTaskSerializationGate>.Instance);
        using (await gate.AcquireAsync("Holder", CancellationToken.None))
        {
            using var cts = new CancellationTokenSource(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => gate.AcquireAsync("Waiter", cts.Token));
        }
    }

    private sealed class NullLoggerOfGate : Microsoft.Extensions.Logging.ILogger<PluginTaskSerializationGate>
    {
        private readonly FakeLogger _inner;
        public NullLoggerOfGate(FakeLogger inner) => _inner = inner;

        IDisposable? Microsoft.Extensions.Logging.ILogger.BeginScope<TState>(TState state) => null;
        bool Microsoft.Extensions.Logging.ILogger.IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        void Microsoft.Extensions.Logging.ILogger.Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
