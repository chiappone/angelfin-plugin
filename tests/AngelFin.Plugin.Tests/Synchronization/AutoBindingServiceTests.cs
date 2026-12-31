using System;
using System.Collections.Generic;
using System.IO;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class AutoBindingServiceTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private const long DocRuntimeMs = 8_661_000;
    private const long LocalRuntimeMs = 8_775_872;
    private const string TmdbId = "812583";

    private readonly string _dir;
    private readonly IBindingStore? _priorStore;

    public AutoBindingServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-autobinding-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _priorStore = AngelFinRuntime.BindingStore;
        AngelFinRuntime.BindingStore = new JsonBindingStore(Path.Combine(_dir, "bindings"));
    }

    public void Dispose()
    {
        AngelFinRuntime.BindingStore = _priorStore;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static FilterDocument Doc(long runtimeMs = DocRuntimeMs, int tmdb = 812583) => new()
    {
        SchemaVersion = 1,
        FilterId = "flt_wudm",
        RevisionId = "rev-1",
        Work = new WorkInfo { TmdbId = tmdb, Title = "Wake Up Dead Man", Year = 2025, MediaType = "movie" },
        Edition = new EditionInfo { Name = "Streaming cut", RuntimeMs = runtimeMs },
        Entries = new List<FilterEntry>
        {
            new()
            {
                StartMs = 60_000,
                EndMs = 61_000,
                RecommendedAction = "mute",
                Category = "language",
                Subcategory = "profanity",
                Severity = 4,
                Label = "x"
            }
        }
    };

    private static SynchronizationKey Key() =>
        new(ItemId, "ms-1", string.Empty, "flt_wudm", "rev-1");

    private static SynchronizationResult Result(
        SynchronizationState status = SynchronizationState.ConstantOffset,
        long offsetMs = 1958,
        double confidence = 0.7778,
        double scale = 1.0,
        long? localRuntimeMs = LocalRuntimeMs,
        int algorithmVersion = 1,
        int settingsVersion = 1) => new()
    {
        MediaItemId = ItemId.ToString("D"),
        MediaSourceId = "ms-1",
        EpisodeKey = string.Empty,
        FilterId = "flt_wudm",
        RevisionId = "rev-1",
        Status = status,
        Method = SynchronizationMethod.SubtitleAnchors,
        OffsetMs = offsetMs,
        ScaleFactor = scale,
        Confidence = confidence,
        LocalRuntimeMs = localRuntimeMs,
        AlgorithmVersion = algorithmVersion,
        SettingsVersion = settingsVersion,
        AnalyzedAtUtc = DateTimeOffset.UtcNow
    };

    [Fact]
    public void TryAccept_WritesBindingWithTmdbId_WhenRuntimeGapAndTmdbMatch()
    {
        var warnings = new List<string>();
        var accepted = AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId,
            new SynchronizationSettings().Clamp(), warnings.Add);

        Assert.True(accepted);
        Assert.Empty(warnings);
        var binding = AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1");
        Assert.NotNull(binding);
        Assert.Equal("flt_wudm", binding!.FilterId);
        Assert.Equal("rev-1", binding.RevisionId);
        Assert.Equal(MatchOutcome.Unconfirmed, binding.MatchOutcome);
        Assert.Equal(TmdbId, binding.Edition!.TmdbId);
        Assert.Equal(DocRuntimeMs, binding.Edition.RuntimeMs);
        Assert.Equal(LocalRuntimeMs, binding.Edition.ItemRuntimeMs);
        Assert.Equal("Streaming cut", binding.Edition.Label);

        Assert.True(EditionMatchService.IsBindingValid(binding, Doc(), TmdbId, LocalRuntimeMs));
    }

    [Fact]
    public void TryAccept_IsIdempotent_ValidBindingNotRewritten()
    {
        var settings = new SynchronizationSettings().Clamp();
        Assert.True(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId, settings, _ => { }));
        var first = AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1");
        Assert.NotNull(first);

        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId, settings, _ => { }));
        var second = AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1");
        Assert.NotNull(second);
        Assert.Equal(first!.BoundAtUtc, second!.BoundAtUtc);
    }

    [Fact]
    public void TryAccept_Skips_WhenTmdbMismatchOrUnknown()
    {
        var settings = new SynchronizationSettings().Clamp();

        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, "999999", settings, _ => { }));
        Assert.Null(AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1"));

        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, null, settings, _ => { }));
        Assert.Null(AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1"));
    }

    [Fact]
    public void TryAccept_Skips_WhenRuntimeWithinMatchTolerance()
    {
        var within = DocRuntimeMs + 30_000;
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), within, TmdbId, TmdbId,
            new SynchronizationSettings().Clamp(), _ => { }));
        Assert.Null(AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1"));
    }

    [Fact]
    public void TryAccept_RespectsFlagsAndNumericLimits()
    {
        var disabled = new SynchronizationSettings { AutoAcceptBinding = false }.Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId, disabled, _ => { }));

        var lowConfidence = new SynchronizationSettings { MinConfidence = 0.80 }.Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(confidence: 0.7778), LocalRuntimeMs, TmdbId, TmdbId, lowConfidence, _ => { }));

        var maxOffset = new SynchronizationSettings { MaxAutomaticOffsetMs = 1000 }.Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(offsetMs: 1958), LocalRuntimeMs, TmdbId, TmdbId, maxOffset, _ => { }));

        var maxScale = new SynchronizationSettings { MaxAutomaticScaleDelta = 0.01 }.Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(scale: 1.02), LocalRuntimeMs, TmdbId, TmdbId, maxScale, _ => { }));

        var driftOff = new SynchronizationSettings { EnableDriftCorrection = false }.Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(scale: 1.005), LocalRuntimeMs, TmdbId, TmdbId, driftOff, _ => { }));

        var settings = new SynchronizationSettings().Clamp();
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(status: SynchronizationState.LowConfidence), LocalRuntimeMs, TmdbId, TmdbId, settings, _ => { }));
        Assert.False(AutoBindingService.TryAccept(
            Key(), Doc(), Result(algorithmVersion: 2), LocalRuntimeMs, TmdbId, TmdbId, settings, _ => { }));
        Assert.Null(AngelFinRuntime.BindingStore!.Get(ItemId, "ms-1"));
    }

    [Fact]
    public void TryAccept_NeverOverwritesDifferentFilterBinding()
    {
        var store = AngelFinRuntime.BindingStore!;
        store.Save(new EditionBinding
        {
            ItemGuid = ItemId,
            MediaSourceId = "ms-1",
            FilterId = "flt_other",
            RevisionId = "rev-other",
            MatchOutcome = MatchOutcome.Unconfirmed,
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails { RuntimeMs = DocRuntimeMs, TmdbId = TmdbId }
        });

        var accepted = AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId,
            new SynchronizationSettings().Clamp(), _ => { });

        Assert.False(accepted);
        var binding = store.Get(ItemId, "ms-1");
        Assert.NotNull(binding);
        Assert.Equal("flt_other", binding!.FilterId);
    }

    [Fact]
    public void TryAccept_NeverThrows_WhenStoreUnavailable()
    {
        AngelFinRuntime.BindingStore = null;
        var warnings = new List<string>();
        var accepted = AutoBindingService.TryAccept(
            Key(), Doc(), Result(), LocalRuntimeMs, TmdbId, TmdbId,
            new SynchronizationSettings().Clamp(), warnings.Add);
        Assert.False(accepted);
    }
}
