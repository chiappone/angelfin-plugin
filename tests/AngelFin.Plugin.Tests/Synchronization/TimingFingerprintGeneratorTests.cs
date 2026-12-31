using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class TimingFingerprintGeneratorTests
{
    private const long RuntimeMs = 1_800_000;

    private static List<SubtitleCue> BuildCues(
        int count = 300,
        long firstMs = 10_000,
        long stepMs = 5_900,
        long durationMs = 1_500,
        Func<int, string>? textFactory = null)
    {
        textFactory ??= i => $"alpha{i} bravo{i} charlie{i} delta{i} echo{i} foxtrot{i}";
        var cues = new List<SubtitleCue>(count);
        for (var i = 0; i < count; i++)
        {
            var start = firstMs + i * stepMs;
            cues.Add(new SubtitleCue(i + 1, start, start + durationMs, textFactory(i)));
        }

        return cues;
    }

    [Fact]
    public void ValidFixture_ProducesExpectedWindows_AndValidates()
    {
        var cues = BuildCues();

        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, 23.976, 1.0);

        Assert.NotNull(fp);
        Assert.Equal(12, fp!.Windows.Count);
        Assert.Equal(1, fp.Version);
        Assert.Equal("subtitle-timing", fp.Method);
        Assert.Equal(RuntimeMs, fp.SourceRuntimeMs);
        Assert.Equal(23.976, fp.SourceFrameRate);

        long previousRef = -1;
        foreach (var window in fp.Windows)
        {
            Assert.InRange(window.ReferenceTimeMs, 0, (long)(RuntimeMs * 0.92) + 1);
            Assert.True(window.ReferenceTimeMs > previousRef);
            Assert.Contains(window.ReferenceTimeMs, cues.Select(c => c.StartMs));
            previousRef = window.ReferenceTimeMs;
            Assert.InRange(window.CueDeltasMs.Count, 4, 16);
            Assert.Equal(window.CueDeltasMs.Count, window.CueDurationsMs.Count);
            for (var i = 0; i < window.CueDeltasMs.Count; i++)
            {
                if (i > 0)
                {
                    Assert.True(window.CueDeltasMs[i] > window.CueDeltasMs[i - 1]);
                }

                Assert.InRange(window.CueDeltasMs[i], 0, 120_000);
                Assert.InRange(window.CueDurationsMs[i], 100, 30_000);
                Assert.True(window.CueDeltasMs[i] + window.CueDurationsMs[i] <= 120_000);
            }
        }

        Assert.True(SynchronizationFingerprintValidator.Validate(fp, RuntimeMs).Ok);
        Assert.True(SynchronizationFingerprintValidator.EstimatedSizeBytes(fp) <= 16 * 1024);
        Assert.InRange(SynchronizationFingerprintValidator.EstimatedSizeBytes(fp), 1, 16 * 1024);
    }

    [Theory]
    [InlineData(0.90, false)]
    [InlineData(1.00, true)]
    public void RuntimeRatioGate(double ratio, bool expected)
    {
        var cues = BuildCues();

        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, ratio);

        Assert.Equal(expected, fp is not null);
    }

    [Fact]
    public void SparseCues_AreRejected()
    {
        Assert.Null(TimingFingerprintGenerator.Generate(BuildCues(count: 100), RuntimeMs, null, 1.0));

        // 200 cues over a 60-minute runtime = 3.3 cues/min (below 8/min).
        var sparseLong = BuildCues(count: 200, firstMs: 10_000, stepMs: 17_000);
        Assert.Null(TimingFingerprintGenerator.Generate(sparseLong, 3_600_000, null, 1.0, new FingerprintGenerationOptions()));
    }

    [Fact]
    public void RepetitiveDialogueWindow_IsSkipped()
    {
        var cues = BuildCues(
            textFactory: i =>
            {
                var start = 10_000 + i * 5_900;
                return start >= 850_000 && start <= 1_150_000
                    ? "hello hello hello hello hello hello"
                    : $"alpha{i} bravo{i} charlie{i} delta{i} echo{i} foxtrot{i}";
            });
        var options = new FingerprintGenerationOptions { WindowCount = 8, MinWindows = 4 };

        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0, options);

        Assert.NotNull(fp);
        Assert.True(fp!.Windows.Count >= options.MinWindows);
        Assert.True(fp.Windows.Count < options.WindowCount);
        foreach (var window in fp.Windows)
        {
            Assert.False(window.ReferenceTimeMs >= 850_000 && window.ReferenceTimeMs < 1_150_000,
                $"window start {window.ReferenceTimeMs} inside repetitive dialogue band");
        }
    }

    [Fact]
    public void CreditBand_IsAvoided()
    {
        var cues = BuildCues();
        // Add credit-band cues in the last 6% of the runtime.
        var creditStart = (long)(RuntimeMs * 0.94);
        for (var i = 0; i < 30; i++)
        {
            var start = creditStart + i * 2_000;
            if (start + 1_500 <= RuntimeMs)
            {
                cues.Add(new SubtitleCue(1000 + i, start, start + 1_500, $"credit{i} roll{i} line{i} alpha{i} bravo{i} charlie{i}"));
            }
        }

        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0);

        Assert.NotNull(fp);
        Assert.All(fp!.Windows, w => Assert.True(w.ReferenceTimeMs <= (long)(RuntimeMs * 0.92)));
    }

    [Fact]
    public void FewerThanMinWindows_ReturnsNull()
    {
        // 240 cues packed into the first 25 % of a 30-minute runtime.
        var cues = BuildCues(count: 240, firstMs: 10_000, stepMs: 1_800);

        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0);

        Assert.Null(fp);
    }

    [Fact]
    public void Deterministic_AcrossRuns()
    {
        var cues = BuildCues();

        var first = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0);
        var second = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
    }

    [Fact]
    public void FingerprintJson_RoundTripsThroughFilterDocument_WithoutRawText()
    {
        var cues = BuildCues();
        var fp = TimingFingerprintGenerator.Generate(cues, RuntimeMs, null, 1.0);
        Assert.NotNull(fp);

        var doc = SyntheticFilterAndSubs.Filter(new List<FilterEntry>());
        doc.Meta = new FilterMeta { Synchronization = fp };

        var json = JsonSerializer.Serialize(doc);
        var roundTripped = JsonSerializer.Deserialize<FilterDocument>(json);

        Assert.NotNull(roundTripped?.Meta?.Synchronization);
        var restored = roundTripped!.Meta!.Synchronization!;
        Assert.Equal(fp!.Version, restored.Version);
        Assert.Equal(fp.Method, restored.Method);
        Assert.Equal(fp.SourceRuntimeMs, restored.SourceRuntimeMs);
        Assert.Equal(fp.Windows.Count, restored.Windows.Count);
        for (var w = 0; w < fp.Windows.Count; w++)
        {
            Assert.Equal(fp.Windows[w].ReferenceTimeMs, restored.Windows[w].ReferenceTimeMs);
            Assert.Equal(fp.Windows[w].CueDeltasMs, restored.Windows[w].CueDeltasMs);
            Assert.Equal(fp.Windows[w].CueDurationsMs, restored.Windows[w].CueDurationsMs);
        }

        Assert.True(SynchronizationFingerprintValidator.Validate(restored, RuntimeMs).Ok);
        Assert.DoesNotContain("alpha0", json);
        Assert.DoesNotContain("foxtrot", json);
    }
}
