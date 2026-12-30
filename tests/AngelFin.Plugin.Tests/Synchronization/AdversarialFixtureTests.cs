using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

/// <summary>
/// Runs the adversarial synthetic fixture cases stored under
/// <c>tests/AngelFin.Plugin.Tests/Fixtures/Sync/adversarial-cases.json</c>
/// against the analyzer. Every case must stay deterministic: same seeded
/// fixture, same status/confidence contract.
/// </summary>
public sealed class AdversarialFixtureTests
{
    private static JsonDocument LoadFixtures() =>
        JsonDocument.Parse(File.ReadAllText(SyncFixturePaths.Resolve("adversarial-cases.json")));

    public static IEnumerable<object[]> CaseNames()
    {
        using var doc = LoadFixtures();
        foreach (var item in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            yield return new object[] { item.GetProperty("name").GetString()! };
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void FixtureCase_MatchesExpectedOutcome(string caseName)
    {
        using var doc = LoadFixtures();
        var caseElement = doc.RootElement.GetProperty("cases")
            .EnumerateArray()
            .Single(c => string.Equals(c.GetProperty("name").GetString(), caseName, StringComparison.Ordinal));
        var kind = caseElement.GetProperty("kind").GetString();
        var settings = new SynchronizationSettings { EnableTimingOnlyMatching = false }.Clamp();

        SynchronizationAnalysisOutcome outcome;
        if (kind == "generic")
        {
            var entries = Enumerable.Range(0, 20)
                .Select(i => SyntheticFilterAndSubs.WordlistEntry(200_000 + i * 300_000, "profanity"))
                .ToList();
            outcome = SyntheticFilterAndSubs.Analyze(
                SyntheticFilterAndSubs.Filter(entries),
                SyntheticFilterAndSubs.Cues(2400, anchorCount: 10),
                settings: settings);
        }
        else
        {
            var offsetMs = caseElement.GetProperty("offsetMs").GetInt64();
            var firstMs = caseElement.TryGetProperty("firstMs", out var first) ? first.GetInt64() : SyntheticFilterAndSubs.DefaultFirstAnchorMs;
            var lastMs = caseElement.TryGetProperty("lastMs", out var last) ? last.GetInt64() : SyntheticFilterAndSubs.DefaultLastAnchorMs;
            var jitterMs = caseElement.TryGetProperty("jitterMs", out var jitter) ? jitter.GetInt32() : 0;
            var seed = caseElement.TryGetProperty("seed", out var seedElement) ? seedElement.GetInt32() : 7;
            var dropFraction = caseElement.TryGetProperty("dropFraction", out var drop) ? drop.GetDouble() : 0.0;
            var shuffle = caseElement.TryGetProperty("shuffle", out var shuffleElement) && shuffleElement.GetBoolean();
            var timeline = SyntheticFilterAndSubs.Timeline(firstMs: firstMs, lastMs: lastMs);
            var cues = SyntheticFilterAndSubs.Cues(
                offsetMs, jitterMs: jitterMs, seed: seed, dropFraction: dropFraction,
                shuffle: shuffle, firstMs: firstMs, lastMs: lastMs);
            outcome = SyntheticFilterAndSubs.Analyze(timeline, cues, settings: settings);
        }

        var result = outcome.Result;
        if (caseElement.TryGetProperty("expectStatus", out var expectStatus))
        {
            Assert.Equal(Enum.Parse<SynchronizationState>(expectStatus.GetString()!), result.Status);
        }

        if (caseElement.TryGetProperty("expectStatusIn", out var expectStatusIn))
        {
            var allowed = expectStatusIn.EnumerateArray().Select(e => Enum.Parse<SynchronizationState>(e.GetString()!)).ToArray();
            Assert.Contains(result.Status, allowed);
        }

        if (caseElement.TryGetProperty("minConfidence", out var minConfidence))
        {
            Assert.True(result.Confidence >= minConfidence.GetDouble(), $"{caseName}: confidence {result.Confidence} < {minConfidence.GetDouble()}");
        }

        if (caseElement.TryGetProperty("maxConfidence", out var maxConfidence))
        {
            Assert.True(result.Confidence <= maxConfidence.GetDouble(), $"{caseName}: confidence {result.Confidence} > {maxConfidence.GetDouble()}");
        }

        if (caseElement.TryGetProperty("maxOffsetErrorMs", out var maxError))
        {
            var expected = caseElement.GetProperty("offsetMs").GetInt64();
            Assert.True(Math.Abs(result.OffsetMs - expected) <= maxError.GetInt64(), $"{caseName}: offset {result.OffsetMs} vs {expected}");
        }

        if (caseElement.TryGetProperty("expectRequiresReview", out var review) && review.GetBoolean())
        {
            Assert.True(result.RequiresReview, $"{caseName}: expected RequiresReview");
        }

        if (caseElement.TryGetProperty("expectFailedGate", out var failedGate))
        {
            Assert.NotNull(result.DiagnosticsJson);
            Assert.Contains(failedGate.GetString()!, result.DiagnosticsJson!, StringComparison.Ordinal);
        }
    }
}
