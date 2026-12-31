using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Tests.Synchronization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Filters;

/// <summary>
/// Wave 4 loader compatibility: a document carrying meta.synchronization loads
/// without quarantine and validates identically to the same document without it.
/// </summary>
public sealed class SynchronizationFingerprintLoaderTests : IDisposable
{
    private readonly string _dir;

    public SynchronizationFingerprintLoaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-loader-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void DocumentWithMetaSynchronization_LoadsAndValidatesLikeDocumentWithoutIt()
    {
        var withSync = SyntheticFilterAndSubs.Timeline(filterId: "flt_loader_sync");
        var fp = FingerprintTestFixtures.MatchingFingerprint(runtimeMs: SyntheticFilterAndSubs.RuntimeMs);
        withSync.Meta = new FilterMeta { Synchronization = fp };

        var withoutSync = SyntheticFilterAndSubs.Timeline(filterId: "flt_loader_nosync");
        withoutSync.Meta = new FilterMeta();

        File.WriteAllText(Path.Combine(_dir, "with-sync.json"), JsonSerializer.Serialize(withSync));
        File.WriteAllText(Path.Combine(_dir, "without-sync.json"), JsonSerializer.Serialize(withoutSync));

        var loader = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _dir });

        var first = loader.LoadFromDirectory();

        Assert.Empty(first.Quarantined);
        Assert.Equal(2, first.Loaded.Count);
        var loadedWith = first.Loaded.Single(f => f.Document.FilterId == "flt_loader_sync");
        var loadedWithout = first.Loaded.Single(f => f.Document.FilterId == "flt_loader_nosync");

        Assert.NotNull(loadedWith.Document.Meta?.Synchronization);
        Assert.Equal(12, loadedWith.Document.Meta!.Synchronization!.Windows.Count);
        Assert.Equal(SyntheticFilterAndSubs.RuntimeMs, loadedWith.Document.Meta.Synchronization.SourceRuntimeMs);
        Assert.Null(loadedWithout.Document.Meta?.Synchronization);

        Assert.Equal(loadedWithout.Document.Entries.Count, loadedWith.Document.Entries.Count);
        Assert.Equal(loadedWithout.Document.Edition.RuntimeMs, loadedWith.Document.Edition.RuntimeMs);
        Assert.Empty(loader.Validate(loadedWith.Document));
        Assert.Empty(loader.Validate(loadedWithout.Document));

        // Loader directory cache fingerprint is unchanged (no loader changes):
        // a second scan within the TTL returns the exact cached result.
        var second = loader.LoadFromDirectory();
        Assert.Same(first, second);
    }
}
