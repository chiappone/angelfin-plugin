using System;
using System.IO;
using System.Text.Json;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Taglines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// Post-action hook: deleting a local filter through the dashboard endpoint
/// triggers a best-effort reconcile so a now-unfiltered item gets its original
/// tagline back.
/// </summary>
public sealed class TaglineFilterDeleteHookTests : IDisposable
{
    private readonly string _root;
    private readonly string? _priorDirectory;
    private readonly TaglineIndicatorService? _priorStatic;

    public TaglineFilterDeleteHookTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(), "angelfin-tagline-hook-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "filters"));
        _priorDirectory = AngelFinRuntime.FilterDataDirectory;
        _priorStatic = AngelFinRuntime.TaglineIndicator;
    }

    public void Dispose()
    {
        AngelFinRuntime.FilterDataDirectory = _priorDirectory;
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
    public void DeleteFilter_TriggersReconcile_AndRestoresOriginalTagline()
    {
        var filtersDir = Path.Combine(_root, "filters");
        var stateDir = Path.Combine(_root, "state");
        AngelFinRuntime.FilterDataDirectory = filtersDir;

        var doc = TaglineTestData.MovieDocument(filterId: "flt_test_delete");
        File.WriteAllText(Path.Combine(filtersDir, "wuthering-heights.json"), JsonSerializer.Serialize(doc));

        var library = new FakeTaglineLibrary();
        var movie = TaglineTestData.Movie(tagline: TaglineIndicator.AppliedText);
        library.AddMovie(movie);
        var stateStore = new TaglineStateStore(stateDir);
        var seeded = new TaglineIndicatorState();
        seeded.Records[movie.ItemGuid] = new TaglineRecord
        {
            OriginalTagline = "Come undone.",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = DateTimeOffset.UtcNow
        };
        stateStore.Save(seeded);

        var service = new TaglineIndicatorService(
            library,
            new FilterLoader(NullLogger.Instance, new FilterLoadOptions { FilterDataDirectory = filtersDir }),
            filtersDir,
            stateStore,
            NullLogger<TaglineIndicatorService>.Instance);
        AngelFinRuntime.TaglineIndicator = service;

        var controller = new AngelFinFiltersController();
        var result = controller.DeleteCore("flt_test_delete");

        Assert.NotNull(result);
        Assert.Equal("Come undone.", library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(stateStore.Load().Records);
    }
}
