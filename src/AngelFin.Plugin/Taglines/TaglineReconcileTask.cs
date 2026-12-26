using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Scheduling;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Taglines;

/// <summary>
/// Scheduled task that runs the tagline indicator reconcile pass: on startup
/// (so a restart re-syncs indicators) and every 5 minutes (so manually dropped
/// or removed filter files are picked up without a restart).
/// </summary>
public sealed class TaglineReconcileTask : IPluginScheduledTask
{
    public const string TaskKey = "AngelFinTaglineReconcile";

    /// <summary>Reconcile interval while the server is running.</summary>
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);

    private readonly TaglineIndicatorService _service;
    private readonly ILogger<TaglineReconcileTask> _logger;

    public TaglineReconcileTask(
        TaglineIndicatorService service,
        ILogger<TaglineReconcileTask> logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "Apply AngelFin filter-ready taglines";
    public string Key => TaskKey;
    public string Description =>
        "Marks Jellyfin items whose loaded AngelFin filter is confirmed-ready with the tagline \"AngelFin filter ready\" and restores the original tagline when a filter no longer applies. Stays local — no network calls.";
    public string Category => "AngelFin";

    public IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; } =
    [
        new PluginTaskTrigger(PluginTaskTriggerType.Startup),
        PluginTaskTrigger.Every(ReconcileInterval)
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(10);

        var summary = await Task.Run(() => _service.Reconcile(), cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(100);

        _logger.LogInformation(
            "AngelFin tagline reconcile task finished: applied={Applied} restored={Restored} unchanged={Unchanged} skipped={Skipped} ready={Ready} documents={Documents} skippedRun={SkippedRun}.",
            summary.Applied,
            summary.Restored,
            summary.Unchanged,
            summary.Skipped,
            summary.Ready,
            summary.Documents,
            summary.SkippedRun);
    }
}
