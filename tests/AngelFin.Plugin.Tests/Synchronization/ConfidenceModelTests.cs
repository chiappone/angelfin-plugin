using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class ConfidenceModelTests
{
    private static readonly SynchronizationSettings Settings = new SynchronizationSettings().Clamp();

    private static ConfidenceMetrics Passing() => new()
    {
        MatchedAnchors = 20,
        TotalAnchors = 24,
        AmbiguousDropped = 0,
        DuplicateCueDropped = 0,
        TemporalCoverage = 0.9,
        RuntimeUnknown = false,
        InlierRatio = 0.95,
        MedianResidualMs = 50,
        P95ResidualMs = 100,
        HoldoutCoverage = 0.9,
        HoldoutInsufficient = false,
        HoldoutAnchorCount = 4,
        AnyLowerConfidenceAnchor = false,
        OffsetMs = 2400,
        NoLocalCues = false
    };

    private static ConfidenceResult Evaluate(ConfidenceMetrics metrics) =>
        ConfidenceModel.Evaluate(ConfidenceGates.From(Settings), metrics, Settings);

    [Fact]
    public void PassingGates_MapToConstantOffset_WithHighConfidence()
    {
        var result = Evaluate(Passing());

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.Empty(result.FailedGates);
        Assert.True(result.Confidence >= 0.8);
        Assert.Contains("\"components\"", result.DiagnosticsJson);
        Assert.Contains("\"gates\"", result.DiagnosticsJson);
        Assert.True(result.DiagnosticsJson.Length <= ConfidenceModel.MaxDiagnosticsLength);
    }

    [Fact]
    public void PassingGates_SmallOffset_MapsToAlreadyAligned()
    {
        var metrics = Passing();
        var result = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = metrics.MatchedAnchors,
            TotalAnchors = metrics.TotalAnchors,
            TemporalCoverage = metrics.TemporalCoverage,
            InlierRatio = metrics.InlierRatio,
            MedianResidualMs = metrics.MedianResidualMs,
            P95ResidualMs = metrics.P95ResidualMs,
            HoldoutCoverage = metrics.HoldoutCoverage,
            HoldoutInsufficient = false,
            HoldoutAnchorCount = 4,
            OffsetMs = 30
        });

        Assert.Equal(SynchronizationState.AlreadyAligned, result.Status);
    }

    [Theory]
    [InlineData("minMatchedAnchors")]
    [InlineData("minTemporalCoverage")]
    [InlineData("minInlierRatio")]
    [InlineData("maxMedianResidualMs")]
    [InlineData("maxP95ResidualMs")]
    [InlineData("minHoldoutCoverage")]
    public void EachGateFailure_ProducesLowConfidence_WithGateNamed(string gate)
    {
        var metrics = gate switch
        {
            "minMatchedAnchors" => new ConfidenceMetrics
            {
                MatchedAnchors = 9, TotalAnchors = 24, TemporalCoverage = 0.9, InlierRatio = 0.95,
                MedianResidualMs = 50, P95ResidualMs = 100, HoldoutCoverage = 0.9, HoldoutAnchorCount = 4, OffsetMs = 2400
            },
            "minTemporalCoverage" => new ConfidenceMetrics
            {
                MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 0.3, InlierRatio = 0.95,
                MedianResidualMs = 50, P95ResidualMs = 100, HoldoutCoverage = 0.9, HoldoutAnchorCount = 4, OffsetMs = 2400
            },
            "minInlierRatio" => new ConfidenceMetrics
            {
                MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 0.9, InlierRatio = 0.5,
                MedianResidualMs = 50, P95ResidualMs = 100, HoldoutCoverage = 0.9, HoldoutAnchorCount = 4, OffsetMs = 2400
            },
            "maxMedianResidualMs" => new ConfidenceMetrics
            {
                MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 0.9, InlierRatio = 0.95,
                MedianResidualMs = 300, P95ResidualMs = 100, HoldoutCoverage = 0.9, HoldoutAnchorCount = 4, OffsetMs = 2400
            },
            "maxP95ResidualMs" => new ConfidenceMetrics
            {
                MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 0.9, InlierRatio = 0.95,
                MedianResidualMs = 50, P95ResidualMs = 700, HoldoutCoverage = 0.9, HoldoutAnchorCount = 4, OffsetMs = 2400
            },
            _ => new ConfidenceMetrics
            {
                MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 0.9, InlierRatio = 0.95,
                MedianResidualMs = 50, P95ResidualMs = 100, HoldoutCoverage = 0.2, HoldoutInsufficient = false,
                HoldoutAnchorCount = 4, OffsetMs = 2400
            }
        };

        var result = Evaluate(metrics);

        Assert.Equal(SynchronizationState.LowConfidence, result.Status);
        Assert.Contains(gate, result.FailedGates);
        Assert.Contains(gate, result.DiagnosticsJson);
        Assert.True(result.Confidence < 0.5);
    }

    [Fact]
    public void HighScoreWithFailedGate_IsStillLowConfidence()
    {
        // Everything near-perfect except the holdout coverage gate.
        var result = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 100, TotalAnchors = 100, TemporalCoverage = 1.0, InlierRatio = 1.0,
            MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 0.40,
            HoldoutInsufficient = false, HoldoutAnchorCount = 5, OffsetMs = 0
        });

        Assert.Equal(SynchronizationState.LowConfidence, result.Status);
        Assert.Contains("minHoldoutCoverage", result.FailedGates);
        Assert.True(result.Confidence < 0.5);
    }

    [Fact]
    public void InsufficientEvidence_WhenTooFewMatchesOrNoCues()
    {
        var few = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 2, TotalAnchors = 20, TemporalCoverage = 0.9, InlierRatio = 1.0,
            MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 1.0, OffsetMs = 100
        });
        Assert.Equal(SynchronizationState.InsufficientEvidence, few.Status);

        var noCues = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 20, TotalAnchors = 20, TemporalCoverage = 0.9, InlierRatio = 1.0,
            MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 1.0, OffsetMs = 100, NoLocalCues = true
        });
        Assert.Equal(SynchronizationState.InsufficientEvidence, noCues.Status);

        var totalBelowMin = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 5, TotalAnchors = 8, TemporalCoverage = 0.9, InlierRatio = 1.0,
            MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 1.0, OffsetMs = 100
        });
        Assert.Equal(SynchronizationState.InsufficientEvidence, totalBelowMin.Status);
        Assert.Contains("minMatchedAnchors", totalBelowMin.FailedGates);
    }

    [Fact]
    public void RuntimeUnknown_CapsConfidenceAt075()
    {
        var result = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 1.0, RuntimeUnknown = true,
            InlierRatio = 1.0, MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 1.0,
            HoldoutInsufficient = false, HoldoutAnchorCount = 4, OffsetMs = 2400
        });

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.True(result.Confidence <= 0.75);
        Assert.True(result.Confidence >= 0.7);
    }

    [Fact]
    public void LowerConfidenceProvenance_MultipliesConfidenceBy085()
    {
        var result = Evaluate(new ConfidenceMetrics
        {
            MatchedAnchors = 20, TotalAnchors = 24, TemporalCoverage = 1.0, RuntimeUnknown = false,
            InlierRatio = 1.0, MedianResidualMs = 0, P95ResidualMs = 0, HoldoutCoverage = 1.0,
            HoldoutInsufficient = false, HoldoutAnchorCount = 4, OffsetMs = 2400,
            AnyLowerConfidenceAnchor = true
        });

        Assert.Equal(SynchronizationState.ConstantOffset, result.Status);
        Assert.InRange(result.Confidence, 0.80, 0.90);
    }

    [Fact]
    public void DiagnosticsJson_ContainsNumericComponentsAndNoCueText()
    {
        var result = Evaluate(Passing());

        Assert.Contains("\"anchorScore\"", result.DiagnosticsJson);
        Assert.Contains("\"inlierScore\"", result.DiagnosticsJson);
        Assert.Contains("\"coverageScore\"", result.DiagnosticsJson);
        Assert.Contains("\"residualScore\"", result.DiagnosticsJson);
        Assert.Contains("\"p95Score\"", result.DiagnosticsJson);
        Assert.Contains("\"uniquenessScore\"", result.DiagnosticsJson);
        Assert.Contains("\"holdoutScore\"", result.DiagnosticsJson);
        Assert.True(result.DiagnosticsJson.Length < 4096);
    }
}
