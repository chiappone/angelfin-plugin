using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using AngelFin.Plugin.Synchronization.Audio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SyncContext = AngelFin.Plugin.Synchronization.SynchronizationContext;

namespace AngelFin.Plugin.Tests.Synchronization.Audio;

public sealed class AudioSyncServiceTests : IDisposable
{
    private static readonly Guid ItemId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private const long AudioRuntimeMs = 1_000_000;

    private sealed class MemoryStore : ISynchronizationStore
    {
        public SynchronizationSettings Settings { get; set; } = new SynchronizationSettings().Clamp();
        public Dictionary<SynchronizationKey, SynchronizationResult> Results { get; } = new();
        public Dictionary<SynchronizationKey, ManualTimingAdjustment> Manual { get; } = new();

        public SynchronizationResult? GetResult(SynchronizationKey key) =>
            Results.TryGetValue(key, out var value) ? value : null;

        public void SaveResult(SynchronizationResult result) => Results[KeyOf(result.MediaItemId,
            result.MediaSourceId, result.EpisodeKey, result.FilterId, result.RevisionId)] = result;

        public ManualTimingAdjustment? GetManual(SynchronizationKey key) =>
            Manual.TryGetValue(key, out var value) ? value : null;

        public void SaveManual(ManualTimingAdjustment manual) => Manual[KeyOf(manual.MediaItemId,
            manual.MediaSourceId, manual.EpisodeKey, manual.FilterId, manual.RevisionId)] = manual;

        public bool RemoveManual(SynchronizationKey key) => Manual.Remove(key);

        public bool Invalidate(SynchronizationKey key) => Results.Remove(key);

        public IReadOnlyList<SynchronizationResult> LoadResults() => Results.Values.ToList();

        public IReadOnlyList<ManualTimingAdjustment> LoadManual() => Manual.Values.ToList();

        public SynchronizationSettings LoadSettings() => Settings;

        public void SaveSettings(SynchronizationSettings settings) => Settings = settings;

        private static SynchronizationKey KeyOf(
            string? mediaItemId, string? mediaSourceId, string? episodeKey, string? filterId, string? revisionId)
        {
            Guid.TryParse(mediaItemId, out var id);
            return new SynchronizationKey(id, mediaSourceId ?? string.Empty, episodeKey ?? string.Empty,
                filterId ?? string.Empty, revisionId);
        }
    }

    private sealed class FakeSubtitleSource : ILocalSubtitleSource
    {
        private readonly IReadOnlyList<SubtitleCue> _cues;

        public FakeSubtitleSource(IReadOnlyList<SubtitleCue> cues) => _cues = cues;

        public Task<LocalSubtitleSet?> GetAsync(
            Guid itemId, string? mediaPath, long? runtimeMs,
            SynchronizationSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult<LocalSubtitleSet?>(new LocalSubtitleSet(_cues, "embedded:1:abc", "embedded", "eng", false, null));
    }

    private sealed class CountingAudioProvider : IAudioSampleProvider
    {
        private readonly Func<long, int, short[]?> _factory;
        private int _calls;

        public CountingAudioProvider(Func<long, int, short[]?>? factory = null) =>
            _factory = factory ?? ((_, _) => null);

        public int Calls => _calls;

        public Task<short[]?> ReadMonoAsync(
            string mediaPath, long startMs, int durationMs, bool fine, CancellationToken ct)
        {
            _calls++;
            return Task.FromResult(_factory(startMs, durationMs));
        }
    }

    private readonly string _dir;
    private readonly string _filterDir;
    private readonly FilterLoader? _priorFilters;
    private readonly ILocalSubtitleSource? _priorSource;
    private readonly IFilterSynchronizationService? _priorService;

    public AudioSyncServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-audio-service-tests", Guid.NewGuid().ToString("N"));
        _filterDir = Path.Combine(_dir, "filters");
        Directory.CreateDirectory(_filterDir);
        _priorFilters = AngelFinRuntime.Filters;
        _priorSource = AngelFinRuntime.SynchronizationSubtitleSource;
        _priorService = AngelFinRuntime.SynchronizationService;
    }

    public void Dispose()
    {
        AngelFinRuntime.Filters = _priorFilters;
        AngelFinRuntime.SynchronizationSubtitleSource = _priorSource;
        AngelFinRuntime.SynchronizationService = _priorService;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void RegisterFilter(FilterDocument doc)
    {
        File.WriteAllText(Path.Combine(_filterDir, doc.FilterId + ".json"), JsonSerializer.Serialize(doc));
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _filterDir });
    }

    private static FilterSynchronizationFingerprint AudioFingerprint()
    {
        var onsets = new[] { 0, 2000, 5000, 9000, 14000 };
        var windows = new List<SynchronizationFingerprintWindow>();
        for (var i = 0; i < 4; i++)
        {
            windows.Add(new SynchronizationFingerprintWindow
            {
                ReferenceTimeMs = 100_000 + i * 100_000,
                CueDeltasMs = null!,
                CueDurationsMs = null!,
                OnsetMs = new List<int>(onsets),
                WindowEnergyDb = new List<sbyte> { -30, -20 }
            });
        }

        return new FilterSynchronizationFingerprint
        {
            Version = 1,
            Method = "audio-landmarks",
            SourceRuntimeMs = AudioRuntimeMs,
            Windows = windows
        };
    }

    private static short[] BurstsForFingerprint(long startMs, int durationMs, long offsetMs)
    {
        var bursts = new List<long>();
        var onsets = new[] { 0, 2000, 5000, 9000, 14000 };
        for (var i = 0; i < 4; i++)
        {
            var referenceTime = 100_000 + i * 100_000;
            foreach (var onset in onsets)
            {
                bursts.Add(referenceTime + onset + offsetMs);
            }
        }

        return AudioTestSignals.SynthesizeBursts(startMs, durationMs, bursts);
    }

    private static FilterSynchronizationService Build(
        MemoryStore store,
        ILocalSubtitleSource source,
        IAudioSampleProvider? audio,
        string? mediaPath = "/media/fake.mkv",
        long? runtimeMs = AudioRuntimeMs)
    {
        return new FilterSynchronizationService(
            store,
            settings: null,
            warn: _ => { },
            subtitleSource: source,
            pathResolver: _ => mediaPath,
            runtimeResolver: _ => runtimeMs,
            audioSamples: audio);
    }

    [Fact]
    public async Task Analyze_EnabledAudio_AlignsToAudioLandmarkFingerprint_AndPersists()
    {
        var doc = SyntheticFilterAndSubs.Filter(new List<FilterEntry>(), "flt_audio_service");
        doc.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = AudioRuntimeMs };
        doc.Meta = new FilterMeta { Synchronization = AudioFingerprint() };
        RegisterFilter(doc);

        var store = new MemoryStore
        {
            Settings = new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp()
        };
        var audio = new CountingAudioProvider((start, duration) => BurstsForFingerprint(start, duration, 1200));
        var source = new FakeSubtitleSource(Array.Empty<SubtitleCue>());
        var service = Build(store, source, audio);
        var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, doc.FilterId, doc.RevisionId);

        var result = await service.AnalyzeAsync(key, ItemId, AudioRuntimeMs);

        Assert.Equal(SynchronizationMethod.AudioFingerprint, result.Method);
        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.OffsetMs, 1100, 1300);
        Assert.True(audio.Calls > 0);
        Assert.NotNull(service.GetResult(key));
        Assert.Equal(result.OffsetMs, service.GetResult(key)!.OffsetMs);
    }

    [Fact]
    public async Task Analyze_DisabledAudio_NeverCallsProvider()
    {
        var doc = SyntheticFilterAndSubs.Filter(new List<FilterEntry>(), "flt_audio_service_off");
        doc.Edition = new EditionInfo { Name = "theatrical", RuntimeMs = AudioRuntimeMs };
        doc.Meta = new FilterMeta { Synchronization = AudioFingerprint() };
        RegisterFilter(doc);

        var store = new MemoryStore
        {
            Settings = new SynchronizationSettings { EnableAudioAnalysis = false }.Clamp()
        };
        var audio = new CountingAudioProvider((start, duration) => BurstsForFingerprint(start, duration, 1200));
        var source = new FakeSubtitleSource(Array.Empty<SubtitleCue>());
        var service = Build(store, source, audio);
        var key = new SynchronizationKey(ItemId, string.Empty, string.Empty, doc.FilterId, doc.RevisionId);

        await service.AnalyzeAsync(key, ItemId, AudioRuntimeMs);

        Assert.Equal(0, audio.Calls);
    }

    [Fact]
    public async Task Analyze_SubtitleResult_InvokesAudioValidation_AndAnnotatesDiagnostics()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore
        {
            Settings = new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp()
        };
        var audio = new CountingAudioProvider((_, _) => null);
        var source = new FakeSubtitleSource(SyntheticFilterAndSubs.Cues(2400));
        var service = Build(store, source, audio, mediaPath: "/media/fake.mkv", runtimeMs: SyntheticFilterAndSubs.RuntimeMs);
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);

        var result = await service.AnalyzeAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationMethod.SubtitleAnchors, result.Method);
        Assert.True(audio.Calls > 0);
        Assert.Contains("audioValidation", result.DiagnosticsJson ?? string.Empty);
    }

    [Fact]
    public void ApplyForPlayback_NeverCallsAudioProvider()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore
        {
            Settings = new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp()
        };
        var audio = new CountingAudioProvider();
        var service = Build(store, new FakeSubtitleSource(Array.Empty<SubtitleCue>()), audio);
        var context = new SyncContext(ItemId, string.Empty, string.Empty, SyntheticFilterAndSubs.RuntimeMs);

        service.ApplyForPlayback(context, timeline);
        service.ApplyForPlayback(context, timeline);

        Assert.Equal(0, audio.Calls);
    }

    [Fact]
    public async Task AnalyzeBenchmarkAsync_DoesNotWriteCacheOrManualRecords()
    {
        var timeline = SyntheticFilterAndSubs.Timeline();
        RegisterFilter(timeline);
        var store = new MemoryStore
        {
            Settings = new SynchronizationSettings { EnableAudioAnalysis = true }.Clamp()
        };
        var key = SyntheticFilterAndSubs.Key(ItemId, timeline.FilterId);
        store.Results[key] = new SynchronizationResult
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            Status = SynchronizationState.ConstantOffset,
            OffsetMs = 999,
            ApprovedForEnforcement = true
        };
        store.SaveManual(new ManualTimingAdjustment
        {
            MediaItemId = key.MediaItemId.ToString("D"),
            MediaSourceId = key.MediaSourceId,
            EpisodeKey = key.EpisodeKey,
            FilterId = key.FilterId,
            RevisionId = key.RevisionId,
            OffsetMs = 100
        });
        var service = Build(store, new FakeSubtitleSource(SyntheticFilterAndSubs.Cues(2400)), new CountingAudioProvider(),
            mediaPath: "/media/fake.mkv", runtimeMs: SyntheticFilterAndSubs.RuntimeMs);

        var result = await service.AnalyzeBenchmarkAsync(key, ItemId, SyntheticFilterAndSubs.RuntimeMs);

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.OffsetMs, 2399, 2401);
        Assert.Equal(999, service.GetResult(key)!.OffsetMs);
        Assert.True(service.GetResult(key)!.ApprovedForEnforcement);
        Assert.Equal(100, service.GetManual(key)!.OffsetMs);
    }
}
