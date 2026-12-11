using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Fixtures;

/// <summary>
/// PLG-060 plugin-side acceptance (#29): the 20 schema-v1 documents exported
/// from the live Angelfin app DB (Agent C, wave 2) load in the plugin —
/// FilterLoader valid, 0 quarantined — preserving entry ordering and the
/// 600s single-interval cap. The documents are COPIES under
/// tests/AngelFin.Plugin.Tests/Fixtures/FilterExports/ (no cross-repo
/// reference at runtime); re-copy from AngelFinApp/scripts/export/out/ when
/// the export is regenerated.
/// </summary>
public sealed class FilterExportAcceptanceTests
{
    private const int ExpectedExportCount = 20;
    private const long MaxSingleIntervalMs = 600_000; // spec §3.2/§7 cap

    private static DirectoryInfo? FindExportsDirOrNull()
    {
        // Escape hatch for out-of-repo scratch verification runs; normally the
        // walk-up below finds the tree (test binaries live under <repo>/tests/
        // AngelFin.Plugin.Tests/bin/...).
        var env = Environment.GetEnvironmentVariable("ANGELFIN_FILTER_EXPORTS_DIR");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
        {
            return new DirectoryInfo(env);
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Fixtures", "FilterExports");
            if (Directory.Exists(candidate))
            {
                return new DirectoryInfo(candidate);
            }

            dir = dir.Parent!;
        }

        return null;
    }

    public static IEnumerable<object[]> ExportPaths()
    {
        var exportsDir = FindExportsDirOrNull();
        if (exportsDir is null)
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(exportsDir.FullName, "flt_*.json")
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            yield return new object[] { file };
        }
    }

    [Fact]
    public void ExportedFixtures_ArePresent()
    {
        var dir = FindExportsDirOrNull();
        Assert.True(
            dir is not null,
            "Could not locate 'Fixtures/FilterExports' walking up from " +
            $"{AppContext.BaseDirectory} — the copied PLG-060 export fixtures are missing.");

        Assert.Equal(
            ExpectedExportCount,
            Directory.EnumerateFiles(dir!.FullName, "flt_*.json").Count());
    }

    [Theory]
    [MemberData(nameof(ExportPaths))]
    public void ExportedDocument_ParsesValidatesAndHonorsSchemaV1Rules(string exportPath)
    {
        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions());
        var json = File.ReadAllText(exportPath);

        var doc = loader.TryParseJson(json, exportPath);
        Assert.True(doc is not null, $"{Path.GetFileName(exportPath)}: JSON parse failed");
        Assert.Equal(1, doc!.SchemaVersion);
        Assert.False(string.IsNullOrWhiteSpace(doc.FilterId));
        Assert.NotNull(doc.Edition);
        Assert.True(doc.Edition!.RuntimeMs > 0, $"{doc.FilterId}: edition.runtimeMs must be > 0");

        // Zero quarantine reasons: full §3.2/§7 validation passes.
        var errors = loader.Validate(doc);
        Assert.True(errors.Count == 0, $"{doc.FilterId}: {string.Join("; ", errors)}");

        // Entry ordering: non-decreasing startMs (spec §3.2).
        for (var i = 1; i < doc.Entries.Count; i++)
        {
            Assert.True(
                doc.Entries[i].StartMs >= doc.Entries[i - 1].StartMs,
                $"{doc.FilterId}: entries[{i}] startMs {doc.Entries[i].StartMs} < entries[{i - 1}] {doc.Entries[i - 1].StartMs}");
        }

        // 600s single-interval cap hold (the export splits long skips).
        foreach (var entry in doc.Entries)
        {
            Assert.True(
                entry.EndMs - entry.StartMs <= MaxSingleIntervalMs,
                $"{doc.FilterId}: entry {entry.StartMs}-{entry.EndMs} exceeds the {MaxSingleIntervalMs}ms cap");
        }
    }

    [Fact]
    public void ExportedDocuments_LoadThroughFilterLoaderDirectoryScan_ZeroQuarantined()
    {
        var dir = FindExportsDirOrNull();
        Assert.True(dir is not null, "PLG-060 export fixtures missing.");

        var loader = new FilterLoader(NullLogger.Instance, new FilterLoadOptions
        {
            FilterDataDirectory = dir!.FullName
        });
        var result = loader.LoadFromDirectory();

        Assert.Equal(ExpectedExportCount, result.Loaded.Count);
        Assert.Empty(result.Quarantined);
        Assert.Equal(
            ExpectedExportCount,
            result.Loaded.Select(l => l.Document.FilterId).Distinct().Count());

        // resolveAction mapping preserved: exported entries only use known actions.
        Assert.All(result.Loaded.SelectMany(l => l.Document.Entries), e =>
            Assert.Contains(e.RecommendedAction.ToLowerInvariant(), new[] { "mute", "skip" }));
    }
}
