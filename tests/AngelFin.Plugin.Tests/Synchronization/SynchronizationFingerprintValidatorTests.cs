using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationFingerprintValidatorTests
{
    [Fact]
    public void ValidFingerprint_Passes()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint();

        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);

        Assert.True(result.Ok);
        Assert.Null(result.Reason);
        Assert.True(SynchronizationFingerprintValidator.EstimatedSizeBytes(fp) <= 16 * 1024);
    }

    [Fact]
    public void NullFingerprint_IsRejected()
    {
        var result = SynchronizationFingerprintValidator.Validate(null, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Version_Unsupported_IsRejected(int version)
    {
        var fp = FingerprintTestFixtures.ValidFingerprint(version: version);
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("version", result.Reason);
    }

    [Fact]
    public void Method_Unknown_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint(method: "audio-timing");
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("method", result.Reason);
    }

    [Fact]
    public void WindowCount_BelowMin_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint(windowCount: 3);
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("windows count", result.Reason);
    }

    [Fact]
    public void WindowCount_AboveMax_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint(windowCount: 33);
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("windows count", result.Reason);
    }

    [Fact]
    public void NegativeReferenceTime_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint();
        fp.Windows[0].ReferenceTimeMs = -1;
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("referenceTimeMs", result.Reason);
    }

    [Fact]
    public void Windows_UnsortedOrDuplicate_IsRejected()
    {
        var unsorted = FingerprintTestFixtures.ValidFingerprint();
        unsorted.Windows[1].ReferenceTimeMs = 50_000;
        Assert.False(SynchronizationFingerprintValidator.Validate(unsorted, FingerprintTestFixtures.RuntimeMs).Ok);

        var duplicate = FingerprintTestFixtures.ValidFingerprint();
        duplicate.Windows[1].ReferenceTimeMs = duplicate.Windows[0].ReferenceTimeMs;
        Assert.False(SynchronizationFingerprintValidator.Validate(duplicate, FingerprintTestFixtures.RuntimeMs).Ok);
    }

    [Fact]
    public void CueDeltaCount_Bounds_AreEnforced()
    {
        var tooFew = FingerprintTestFixtures.ValidFingerprint();
        tooFew.Windows[0].CueDeltasMs = new System.Collections.Generic.List<long> { 0, 10_000, 20_000 };
        tooFew.Windows[0].CueDurationsMs = new System.Collections.Generic.List<long> { 1_500, 1_500, 1_500 };
        Assert.False(SynchronizationFingerprintValidator.Validate(tooFew, FingerprintTestFixtures.RuntimeMs).Ok);

        var tooMany = FingerprintTestFixtures.ValidFingerprint();
        tooMany.Windows[0].CueDeltasMs.Clear();
        tooMany.Windows[0].CueDurationsMs.Clear();
        for (var i = 0; i < 33; i++)
        {
            tooMany.Windows[0].CueDeltasMs.Add(i * 1_000);
            tooMany.Windows[0].CueDurationsMs.Add(1_500);
        }

        Assert.False(SynchronizationFingerprintValidator.Validate(tooMany, FingerprintTestFixtures.RuntimeMs).Ok);
    }

    [Fact]
    public void DurationCountMismatch_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint();
        fp.Windows[0].CueDurationsMs.RemoveAt(0);
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("length mismatch", result.Reason);
    }

    [Fact]
    public void Deltas_MustBeStrictlyAscending()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint();
        fp.Windows[0].CueDeltasMs = new System.Collections.Generic.List<long> { 0, 20_000, 10_000, 30_000 };
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("ascending", result.Reason);

        var duplicate = FingerprintTestFixtures.ValidFingerprint();
        duplicate.Windows[0].CueDeltasMs = new System.Collections.Generic.List<long> { 0, 10_000, 10_000, 30_000 };
        Assert.False(SynchronizationFingerprintValidator.Validate(duplicate, FingerprintTestFixtures.RuntimeMs).Ok);
    }

    [Fact]
    public void DeltaAndDurationBounds_AreEnforced()
    {
        var negativeDelta = FingerprintTestFixtures.ValidFingerprint();
        negativeDelta.Windows[0].CueDeltasMs[0] = -1;
        Assert.False(SynchronizationFingerprintValidator.Validate(negativeDelta, FingerprintTestFixtures.RuntimeMs).Ok);

        var giantDelta = FingerprintTestFixtures.ValidFingerprint();
        giantDelta.Windows[0].CueDeltasMs[3] = 120_001;
        Assert.False(SynchronizationFingerprintValidator.Validate(giantDelta, FingerprintTestFixtures.RuntimeMs).Ok);

        var shortDuration = FingerprintTestFixtures.ValidFingerprint();
        shortDuration.Windows[0].CueDurationsMs[0] = 99;
        Assert.False(SynchronizationFingerprintValidator.Validate(shortDuration, FingerprintTestFixtures.RuntimeMs).Ok);

        var longDuration = FingerprintTestFixtures.ValidFingerprint();
        longDuration.Windows[0].CueDurationsMs[0] = 30_001;
        Assert.False(SynchronizationFingerprintValidator.Validate(longDuration, FingerprintTestFixtures.RuntimeMs).Ok);

        var spanOverflow = FingerprintTestFixtures.ValidFingerprint();
        spanOverflow.Windows[0].CueDeltasMs = new System.Collections.Generic.List<long> { 0, 100_000, 110_000, 115_000 };
        spanOverflow.Windows[0].CueDurationsMs = new System.Collections.Generic.List<long> { 1_500, 20_001, 1_500, 1_500 };
        Assert.False(SynchronizationFingerprintValidator.Validate(spanOverflow, FingerprintTestFixtures.RuntimeMs).Ok);
    }

    [Fact]
    public void SourceRuntimeMs_MustBePositive_AndWithinOnePercentOfRuntime()
    {
        var zero = FingerprintTestFixtures.ValidFingerprint(runtimeMs: 0);
        Assert.False(SynchronizationFingerprintValidator.Validate(zero, null).Ok);

        var mismatch = FingerprintTestFixtures.ValidFingerprint(runtimeMs: 1_800_000);
        mismatch.SourceRuntimeMs = 1_800_000 + 20_000; // > 1 %
        var result = SynchronizationFingerprintValidator.Validate(mismatch, 1_800_000);
        Assert.False(result.Ok);
        Assert.Contains("1%", result.Reason);

        var within = FingerprintTestFixtures.ValidFingerprint(runtimeMs: 1_800_000);
        within.SourceRuntimeMs = 1_800_000 + 15_000; // < 1 %
        Assert.True(SynchronizationFingerprintValidator.Validate(within, 1_800_000).Ok);

        // Unknown runtime skips the cross-check.
        Assert.True(SynchronizationFingerprintValidator.Validate(within, null).Ok);
    }

    [Fact]
    public void SerializedSize_AboveCap_IsRejected()
    {
        var fp = FingerprintTestFixtures.ValidFingerprint();
        fp.Method = new string('m', 20_000);

        Assert.True(SynchronizationFingerprintValidator.EstimatedSizeBytes(fp) > 16 * 1024);
        var result = SynchronizationFingerprintValidator.Validate(fp, FingerprintTestFixtures.RuntimeMs);
        Assert.False(result.Ok);
        Assert.Contains("size", result.Reason);
    }
}
