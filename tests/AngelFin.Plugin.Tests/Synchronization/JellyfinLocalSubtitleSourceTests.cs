using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Generation.Subtitles;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class JellyfinLocalSubtitleSourceTests : IDisposable
{
    private readonly string _dir;
    private readonly List<string> _warnings = new();

    public JellyfinLocalSubtitleSourceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-subs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string FormatSrtTime(long ms) =>
        TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");

    private static string Srt(IEnumerable<(long Start, long End, string Text)> cues)
    {
        var builder = new StringBuilder();
        var index = 1;
        foreach (var (start, end, text) in cues)
        {
            builder.Append(index++).Append('\n')
                .Append(FormatSrtTime(start)).Append(" --> ").Append(FormatSrtTime(end)).Append('\n')
                .Append(text).Append("\n\n");
        }

        return builder.ToString();
    }

    private static List<(long Start, long End, string Text)> EnglishCues(int count = 12)
    {
        var cues = new List<(long, long, string)>();
        for (var i = 0; i < count; i++)
        {
            var start = 120_000 + (long)Math.Round((6_960_000 - 120_000) * (i / (double)Math.Max(count - 1, 1)));
            cues.Add((start, start + 1_500, $"the signal comes from the northern tower x{i}"));
        }

        return cues;
    }

    private static List<(long Start, long End, string Text)> SpanishCues(int count = 12)
    {
        var cues = new List<(long, long, string)>();
        for (var i = 0; i < count; i++)
        {
            var start = 120_000 + (long)Math.Round((6_960_000 - 120_000) * (i / (double)Math.Max(count - 1, 1)));
            cues.Add((start, start + 1_500, "que el la los las para con una por mesa"));
        }

        return cues;
    }

    private static StreamingEmbeddedProvider Embedded(params EmbeddedSubtitleExtraction?[] candidates) =>
        new(candidates.Where(c => c is not null).Select(c => c!).ToList());

    private sealed class StreamingEmbeddedProvider : IMultiTrackEmbeddedSubtitleProvider
    {
        private readonly IReadOnlyList<EmbeddedSubtitleExtraction> _candidates;

        public StreamingEmbeddedProvider(IReadOnlyList<EmbeddedSubtitleExtraction> candidates) =>
            _candidates = candidates;

        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null) =>
            Task.FromResult(_candidates.FirstOrDefault());

        public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
            string title,
            string preferredLanguage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            string? itemId = null)
        {
            await Task.Yield();
            foreach (var candidate in _candidates)
            {
                yield return candidate;
            }
        }
    }

    private sealed class ThrowingEmbeddedProvider : IMultiTrackEmbeddedSubtitleProvider
    {
        public Task<EmbeddedSubtitleExtraction?> ExtractAsync(
            string title, CancellationToken cancellationToken = default, string? itemId = null) =>
            throw new InvalidOperationException("boom");

        public async IAsyncEnumerable<EmbeddedSubtitleExtraction> ExtractCandidatesAsync(
            string title,
            string preferredLanguage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            string? itemId = null)
        {
            await Task.Yield();
            if (Environment.TickCount64 >= 0)
            {
                throw new InvalidOperationException("boom");
            }

            yield return new EmbeddedSubtitleExtraction("unreachable", 0);
        }
    }

    private sealed class FakeAcquisition : ISubtitleAcquisitionService
    {
        private readonly string _text;

        public FakeAcquisition(string text) => _text = text;

        public Task<SubtitleAcquisitionResult> AcquireAsync(
            SubtitleAcquisitionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SubtitleAcquisitionResult(_text, SubtitleAcquisitionSource.Subtitlecat));
    }

    [Fact]
    public async Task EmbeddedUsableTrack_Wins_WithHashedKey()
    {
        var provider = Embedded(new EmbeddedSubtitleExtraction(
            Srt(EnglishCues()), 3, "eng", "English"));
        var source = new JellyfinLocalSubtitleSource(provider, warn: _warnings.Add);

        var set = await source.GetAsync(
            Guid.NewGuid(), "/media/movie.mkv", SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings().Clamp());

        Assert.NotNull(set);
        Assert.Equal("embedded", set!.Source);
        Assert.StartsWith("embedded:3:", set.SubtitleKey);
        Assert.True(set.Cues.Count > 0);
        Assert.False(set.ChecksPassed); // sparse dialogue → usable but not checks-passed
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task EmbeddedWrongLanguage_FallsBackToSidecar()
    {
        var mediaPath = Path.Combine(_dir, "movie.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_dir, "movie.en.srt"), Srt(EnglishCues()));

        var provider = Embedded(new EmbeddedSubtitleExtraction(
            Srt(SpanishCues()), 2, "spa", "Spanish"));
        var source = new JellyfinLocalSubtitleSource(provider, warn: _warnings.Add);

        var set = await source.GetAsync(
            Guid.NewGuid(), mediaPath, SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings().Clamp());

        Assert.NotNull(set);
        Assert.Equal("sidecar", set!.Source);
        Assert.StartsWith("sidecar:", set.SubtitleKey);
    }

    [Theory]
    [InlineData("movie.srt")]
    [InlineData("movie.en.srt")]
    public async Task Sidecar_ExactAndLanguageSuffixed_AreDetected(string fileName)
    {
        var mediaPath = Path.Combine(_dir, "movie.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_dir, fileName), Srt(EnglishCues()));

        var source = new JellyfinLocalSubtitleSource(warn: _warnings.Add);
        var set = await source.GetAsync(
            Guid.NewGuid(), mediaPath, SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings().Clamp());

        Assert.NotNull(set);
        Assert.Equal("sidecar", set!.Source);
        Assert.NotEmpty(set.Cues);
    }

    [Fact]
    public async Task PathResolver_IsUsedWhenMediaPathIsNull()
    {
        var mediaPath = Path.Combine(_dir, "resolved.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_dir, "resolved.srt"), Srt(EnglishCues()));
        var itemId = Guid.NewGuid();

        var source = new JellyfinLocalSubtitleSource(
            pathResolver: _ => mediaPath, warn: _warnings.Add);

        var set = await source.GetAsync(
            itemId, null, SyntheticFilterAndSubs.RuntimeMs, new SynchronizationSettings().Clamp());

        Assert.NotNull(set);
        Assert.Equal("sidecar", set!.Source);
    }

    [Fact]
    public async Task ProviderFailure_NeverThrows_AndFallsThrough()
    {
        var source = new JellyfinLocalSubtitleSource(
            new ThrowingEmbeddedProvider(), warn: _warnings.Add);

        var set = await source.GetAsync(
            Guid.NewGuid(), Path.Combine(_dir, "missing.mkv"), SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings().Clamp());

        Assert.Null(set);
        Assert.NotEmpty(_warnings);
    }

    [Fact]
    public async Task PoorQualitySidecar_IsRejected()
    {
        var mediaPath = Path.Combine(_dir, "movie.mkv");
        File.WriteAllText(mediaPath, "media");
        File.WriteAllText(Path.Combine(_dir, "movie.srt"), "not a subtitle file at all");

        var source = new JellyfinLocalSubtitleSource(warn: _warnings.Add);
        var set = await source.GetAsync(
            Guid.NewGuid(), mediaPath, SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings().Clamp());

        Assert.Null(set);
    }

    [Fact]
    public async Task SubtitlecatFallback_OnlyWhenEnabled()
    {
        var itemId = Guid.NewGuid();
        var acquisition = new FakeAcquisition(Srt(EnglishCues()));
        var source = new JellyfinLocalSubtitleSource(
            embedded: null,
            acquisition: acquisition,
            pathResolver: _ => Path.Combine(_dir, "no-subs.mkv"),
            warn: _warnings.Add);

        var disabled = await source.GetAsync(
            itemId, null, SyntheticFilterAndSubs.RuntimeMs, new SynchronizationSettings().Clamp());
        Assert.Null(disabled);

        var enabled = await source.GetAsync(
            itemId, null, SyntheticFilterAndSubs.RuntimeMs,
            new SynchronizationSettings { EnableSubtitlecatFallbackForSync = true }.Clamp());
        Assert.NotNull(enabled);
        Assert.Equal("subtitlecat", enabled!.Source);
        Assert.StartsWith("subtitlecat:", enabled.SubtitleKey);
    }
}
