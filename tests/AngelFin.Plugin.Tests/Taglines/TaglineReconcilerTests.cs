using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Taglines;
using Xunit;

namespace AngelFin.Plugin.Tests.Taglines;

/// <summary>
/// Reconcile pass behavior: apply/original capture, idempotent re-apply,
/// restore (including null/empty originals), user-edited tagline protection,
/// deleted items, series readiness and summary counts.
/// </summary>
public sealed class TaglineReconcilerTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly string _stateDir;
    private readonly FakeTaglineLibrary _library = new();
    private readonly TaglineStateStore _stateStore;
    private readonly TaglineReconciler _reconciler;
    private readonly List<string> _logLines = new();

    public TaglineReconcilerTests()
    {
        _stateDir = Path.Combine(
            Path.GetTempPath(), "angelfin-tagline-reconciler-tests", Guid.NewGuid().ToString("N"));
        _stateStore = new TaglineStateStore(_stateDir);
        _reconciler = new TaglineReconciler(_library, _stateStore, () => FixedNow, _logLines.Add);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_stateDir))
            {
                Directory.Delete(_stateDir, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static IReadOnlyList<FilterDocument> MovieDocs() =>
        new List<FilterDocument> { TaglineTestData.MovieDocument() };

    private static IReadOnlyList<FilterDocument> SeriesDocs() =>
        new List<FilterDocument> { TaglineTestData.SeriesDocument() };

    private static IReadOnlyList<FilterDocument> NoDocs() => Array.Empty<FilterDocument>();

    [Fact]
    public void ReadyMovie_AppliesIndicator_AndRecordsOriginalBeforeWrite()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(1, summary.Applied);
        Assert.Equal(0, summary.Restored);
        Assert.Equal(0, summary.Unchanged);
        Assert.Equal(0, summary.Skipped);
        Assert.Equal(1, summary.Ready);
        Assert.Equal(1, summary.Documents);
        Assert.False(summary.SkippedRun);

        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);
        var record = _stateStore.Load().Records[movie.ItemGuid];
        Assert.Equal("Come undone.", record.OriginalTagline);
        Assert.Equal(TaglineIndicator.AppliedText, record.AppliedText);
        Assert.Equal(FixedNow, record.AppliedUtc);
        Assert.Contains(_library.Updates, u => u.Guid == movie.ItemGuid && u.Tagline == TaglineIndicator.AppliedText);
    }

    [Fact]
    public void ReadyMovie_IdempotentSecondPass_DoesNotRewrite()
    {
        var movie = TaglineTestData.Movie();
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());
        _library.Updates.Clear();

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(0, summary.Applied);
        Assert.Equal(1, summary.Unchanged);
        Assert.Equal(1, summary.Ready);
        Assert.Empty(_library.Updates);
        Assert.Equal("Come undone.", _stateStore.Load().Records[movie.ItemGuid].OriginalTagline);
    }

    [Fact]
    public void FilterRemoved_RestoresOriginalTagline_AndDropsRecord()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());

        var summary = _reconciler.Reconcile(NoDocs());

        Assert.Equal(1, summary.Restored);
        Assert.Equal(0, summary.Ready);
        Assert.Equal("Come undone.", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void FilterRemoved_RestoresNullOriginal()
    {
        var movie = TaglineTestData.Movie(tagline: null);
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);

        var summary = _reconciler.Reconcile(NoDocs());

        Assert.Equal(1, summary.Restored);
        Assert.Null(_library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void FilterRemoved_RestoresEmptyOriginal()
    {
        var movie = TaglineTestData.Movie(tagline: string.Empty);
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());

        var summary = _reconciler.Reconcile(NoDocs());

        Assert.Equal(1, summary.Restored);
        Assert.Equal(string.Empty, _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void FilterRemoved_UserEditedTagline_IsNotClobbered_RecordDropped()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());
        _library.SetTaglineDirect(movie.ItemGuid, "My own tagline");
        _library.Updates.Clear();

        var summary = _reconciler.Reconcile(NoDocs());

        Assert.Equal(0, summary.Restored);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal("My own tagline", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_library.Updates);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void MovieWithoutFilter_IsNotTouched()
    {
        var movie = TaglineTestData.Movie(tmdbId: 27205, tagline: "Original");
        _library.AddMovie(movie);

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(0, summary.Applied);
        Assert.Equal(0, summary.Ready);
        Assert.Equal("Original", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_library.Updates);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void MovieRuntimeMismatch_IsNotReady_IsNotTouched()
    {
        var movie = TaglineTestData.Movie(runtimeMs: TaglineTestData.MovieRuntime + 120_000, tagline: "Original");
        _library.AddMovie(movie);

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(0, summary.Applied);
        Assert.Equal(0, summary.Ready);
        Assert.Equal("Original", _library.Current(movie.ItemGuid)!.Tagline);
    }

    [Fact]
    public void DeletedItem_DropsRecord_WithoutApplying()
    {
        var movie = TaglineTestData.Movie();
        _library.AddMovie(movie);
        _reconciler.Reconcile(MovieDocs());
        _library.RemoveItem(movie.ItemGuid);

        var summary = _reconciler.Reconcile(NoDocs());

        Assert.Equal(1, summary.Skipped);
        Assert.Equal(0, summary.Restored);
        Assert.Empty(_stateStore.Load().Records);
    }

    [Fact]
    public void ExistingRecordOriginal_IsNotOverwritten_OnReapply()
    {
        var movie = TaglineTestData.Movie(tagline: "Changed by user");
        _library.AddMovie(movie);
        var seeded = new TaglineIndicatorState();
        seeded.Records[movie.ItemGuid] = new TaglineRecord
        {
            OriginalTagline = "Old original",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = FixedNow.AddDays(-1)
        };
        _stateStore.Save(seeded);

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(1, summary.Applied);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Equal("Old original", _stateStore.Load().Records[movie.ItemGuid].OriginalTagline);
        Assert.Equal(FixedNow, _stateStore.Load().Records[movie.ItemGuid].AppliedUtc);
    }

    [Fact]
    public void FailedUpdate_CountsSkipped_AndCleansNewRecord()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        _library.FailUpdateGuids.Add(movie.ItemGuid);

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(0, summary.Applied);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal("Come undone.", _library.Current(movie.ItemGuid)!.Tagline);
        Assert.Empty(_stateStore.Load().Records);

        _library.FailUpdateGuids.Clear();
        var retry = _reconciler.Reconcile(MovieDocs());
        Assert.Equal(1, retry.Applied);
        Assert.Equal("Come undone.", _stateStore.Load().Records[movie.ItemGuid].OriginalTagline);
    }

    [Fact]
    public void SummaryCounts_MixOfAppliedUnchangedRestored()
    {
        var alreadyIndicator = TaglineTestData.Movie(guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", tagline: TaglineIndicator.AppliedText);
        var newlyReady = TaglineTestData.Movie(guid: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", tagline: "New original");
        var noLongerReady = TaglineTestData.Movie(guid: "cccccccccccccccccccccccccccccccc", tagline: TaglineIndicator.AppliedText);
        _library.AddMovie(alreadyIndicator);
        _library.AddMovie(newlyReady);
        _library.AddMovie(noLongerReady);

        var seeded = new TaglineIndicatorState();
        seeded.Records[alreadyIndicator.ItemGuid] = new TaglineRecord
        {
            OriginalTagline = "Already original",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = FixedNow.AddDays(-1)
        };
        seeded.Records[noLongerReady.ItemGuid] = new TaglineRecord
        {
            OriginalTagline = "Restore me",
            AppliedText = TaglineIndicator.AppliedText,
            AppliedUtc = FixedNow.AddDays(-1)
        };
        _stateStore.Save(seeded);

        // Two loaded docs: keep aaaa and bbbb ready; cccc has no loaded filter.
        var docs = new List<FilterDocument>
        {
            TaglineTestData.MovieDocument(filterId: "flt_a"),
            TaglineTestData.MovieDocument(filterId: "flt_b")
        };
        // The fake returns candidates by TMDB id; give cccc a different TMDB.
        _library.AddMovie(noLongerReady with
        {
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "999999" }
        });

        var summary = _reconciler.Reconcile(docs);

        Assert.Equal(1, summary.Applied);
        Assert.Equal(1, summary.Unchanged);
        Assert.Equal(1, summary.Restored);
        Assert.Equal("Restore me", _library.Current(noLongerReady.ItemGuid)!.Tagline);
        Assert.Equal("New original", _stateStore.Load().Records[newlyReady.ItemGuid].OriginalTagline);
    }

    [Fact]
    public void Series_ReadyEpisode_TagsEpisodeAndSeries_OtherEpisodesUntouched()
    {
        var series = TaglineTestData.SeriesItem(tagline: "Series original");
        var ep1 = TaglineTestData.Episode(TaglineTestData.Episode1Guid, tagline: "Ep1 original");
        var ep2 = TaglineTestData.Episode(
            TaglineTestData.Episode2Guid, season: 1, episode: 2, runtimeMs: 1_879_807, tagline: "Ep2 original");
        _library.AddSeries(series, ep1, ep2);

        var summary = _reconciler.Reconcile(SeriesDocs());

        Assert.Equal(2, summary.Applied);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(ep1.ItemGuid)!.Tagline);
        Assert.Equal(TaglineIndicator.AppliedText, _library.Current(series.ItemGuid)!.Tagline);
        Assert.Equal("Ep2 original", _library.Current(ep2.ItemGuid)!.Tagline);
        Assert.Equal("Ep1 original", _stateStore.Load().Records[ep1.ItemGuid].OriginalTagline);
        Assert.Equal("Series original", _stateStore.Load().Records[series.ItemGuid].OriginalTagline);
        Assert.False(_stateStore.Load().Records.ContainsKey(ep2.ItemGuid));
    }

    [Fact]
    public void Series_NoReadyEpisode_LeavesSeriesAndEpisodesUntouched()
    {
        var series = TaglineTestData.SeriesItem(tagline: "Series original");
        var ep1 = TaglineTestData.Episode(
            TaglineTestData.Episode1Guid, runtimeMs: TaglineTestData.EpisodeRuntime + 90_000, tagline: "Ep1 original");
        _library.AddSeries(series, ep1);

        var summary = _reconciler.Reconcile(SeriesDocs());

        Assert.Equal(0, summary.Applied);
        Assert.Equal(0, summary.Ready);
        Assert.Equal("Series original", _library.Current(series.ItemGuid)!.Tagline);
        Assert.Equal("Ep1 original", _library.Current(ep1.ItemGuid)!.Tagline);
    }

    [Fact]
    public void CorruptStateFile_IsTolerated_AndRewritten()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        Directory.CreateDirectory(_stateDir);
        File.WriteAllText(Path.Combine(_stateDir, "tagline-indicator.json"), "{ corrupt !!");

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(1, summary.Applied);
        var record = _stateStore.Load().Records[movie.ItemGuid];
        Assert.Equal("Come undone.", record.OriginalTagline);
    }

    [Fact]
    public void OriginalsArePersistedToDisk_BeforeFirstTaglineWrite()
    {
        var movie = TaglineTestData.Movie(tagline: "Come undone.");
        _library.AddMovie(movie);
        string? originalSeenAtFirstWrite = null;
        _library.OnUpdate = guid =>
        {
            if (originalSeenAtFirstWrite is not null)
            {
                return;
            }

            // Fires at the START of UpdateTagline: the state file on disk must
            // already hold the captured original before the tagline is written.
            var state = _stateStore.Load();
            if (state.Records.TryGetValue(guid, out var record))
            {
                originalSeenAtFirstWrite = record.OriginalTagline;
            }
        };

        var summary = _reconciler.Reconcile(MovieDocs());

        Assert.Equal(1, summary.Applied);
        Assert.Equal("Come undone.", originalSeenAtFirstWrite);
    }

    [Fact]
    public void SummaryLine_IsLoggedWithCounts()
    {
        var movie = TaglineTestData.Movie();
        _library.AddMovie(movie);

        _reconciler.Reconcile(MovieDocs());

        var line = Assert.Single(_logLines);
        Assert.Contains("AngelFin tagline indicator reconcile", line);
        Assert.Contains("applied=1", line);
        Assert.Contains("restored=0", line);
        Assert.Contains("unchanged=0", line);
        Assert.Contains("skipped=0", line);
    }
}
