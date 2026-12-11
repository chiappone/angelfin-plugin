using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Discovery;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Scheduling;

/// <summary>
/// PLG-043 consumer: runs a full library-inventory scan as a Jellyfin
/// scheduled task. The scan entry point is
/// <see cref="LibraryInventoryService.FullScan"/>; the snapshot persists to
/// the plugin data directory exactly as it does today. The first plugin task
/// hosted on the shared wrapper infrastructure (PLG-044).
/// </summary>
public sealed class LibraryInventoryScanTask : IPluginScheduledTask
{
    public const string TaskKey = "AngelFinLibraryInventoryScan";

    private readonly LibraryInventoryService _inventory;
    private readonly ILogger _logger;

    public LibraryInventoryScanTask(
        LibraryInventoryService inventory,
        ILogger<LibraryInventoryScanTask> logger)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "Scan AngelFin library inventory";
    public string Key => TaskKey;
    public string Description =>
        "Builds the local AngelFin library inventory snapshot (titles, editions, provider ids). Stays on this server — never uploaded.";
    public string Category => "AngelFin";

    /// <summary>Daily at 03:30 local server time; can be re-scheduled in the Jellyfin UI.</summary>
    public IReadOnlyList<PluginTaskTrigger> DefaultTriggers { get; } =
    [
        PluginTaskTrigger.DailyAt(new TimeSpan(3, 30, 0))
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(5);

        // FullScan is synchronous (source enumeration + snapshot write); run it
        // on the worker pool so the Jellyfin task thread stays responsive.
        var snapshot = await Task.Run(
            () => _inventory.FullScan(),
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(100);

        _logger.LogInformation(
            "AngelFin library inventory scan finished: {Total} items persisted to {SnapshotPath}.",
            snapshot.Items.Count,
            _inventory.SnapshotFilePath);
    }
}
