using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AngelFin.Plugin.Tests.Scheduling;

/// <summary>Capturing ILogger stub for log-verified assertions.</summary>
internal sealed class FakeLogger : Microsoft.Extensions.Logging.ILogger
{
    private readonly object _sync = new();
    public List<string> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_sync)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}

/// <summary>Scriptable Jellyfin-agnostic inner task for adapter tests.</summary>
internal sealed class FakePluginTask : AngelFin.Plugin.Scheduling.IPluginScheduledTask
{
    private readonly Func<IProgress<double>, CancellationToken, Task>? _body;

    public FakePluginTask(
        string name = "Fake task",
        string key = "FakeTask",
        Func<IProgress<double>, CancellationToken, Task>? body = null)
    {
        Name = name;
        Key = key;
        _body = body;
    }

    public string Name { get; }
    public string Key { get; }
    public string Description => "Fake task description";
    public string Category => "AngelFin";

    public System.Collections.Generic.IReadOnlyList<AngelFin.Plugin.Scheduling.PluginTaskTrigger> DefaultTriggers { get; init; } =
        new[] { AngelFin.Plugin.Scheduling.PluginTaskTrigger.Every(TimeSpan.FromHours(1)) };

    private int _executeCount;

    public int ExecuteCount => _executeCount;
    public System.Collections.Generic.List<double> ReportedProgress { get; } = new();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _executeCount);
        progress.Report(50);

        if (_body is not null)
        {
            await _body(progress, cancellationToken);
            return;
        }

        progress.Report(100);
    }
}

/// <summary>Thread-safe progress collector (Progress&lt;T&gt; callbacks post asynchronously).</summary>
internal sealed class ProgressCollector : IProgress<double>
{
    private readonly object _sync = new();
    private readonly System.Collections.Generic.List<double> _values = new();

    public void Report(double value)
    {
        lock (_sync)
        {
            _values.Add(value);
        }
    }

    public System.Collections.Generic.List<double> Snapshot()
    {
        lock (_sync)
        {
            return new(_values);
        }
    }

    /// <summary>Waits (up to 5s) until <paramref name="predicate"/> matches the collected values.</summary>
    public async Task WaitUntilAsync(Func<System.Collections.Generic.IReadOnlyList<double>, bool> predicate)
    {
        for (var i = 0; i < 500; i++)
        {
            if (predicate(Snapshot()))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("progress values never matched: " + string.Join(",", Snapshot()));
    }
}
