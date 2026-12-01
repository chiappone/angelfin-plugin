using System;
using System.Collections.Generic;
using System.Linq;
using AngelFin.Plugin.Matching;

namespace AngelFin.Plugin.Tests.Matching;

/// <summary>PLG-024: pending-candidate registry — surface, accept, reject, re-surface rules.</summary>
public class PendingBindingRegistryTests
{
    private static CandidateRevision Revision(string filterId = "f1") => new()
    {
        FilterId = filterId,
        RevisionId = "rev-1",
        Title = "Test Movie",
        EditionLabel = "theatrical",
        EditionRuntimeMs = 7_200_000
    };

    private static PendingBindingRegistry EnabledRegistry()
    {
        var registry = new PendingBindingRegistry();
        registry.Configure(true);
        return registry;
    }

    [Fact]
    public void Disabled_ByDefault_SurfaceReturnsNull()
    {
        var registry = new PendingBindingRegistry();
        Assert.False(registry.Enabled);
        Assert.Null(registry.Surface(Guid.NewGuid(), "ms", 1, null, null, new[] { Revision() }, DateTimeOffset.UtcNow));
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Surface_RegistersCandidate_WithDetectedIdsAndRevisions()
    {
        var registry = EnabledRegistry();
        var itemId = Guid.NewGuid();
        var candidate = registry.Surface(itemId, "ms-1", 7_200_500, "12345", "tt000", new[] { Revision() }, DateTimeOffset.UtcNow);

        Assert.NotNull(candidate);
        Assert.Equal(itemId, candidate!.ItemId);
        Assert.Equal("12345", candidate.DetectedTmdbId);
        Assert.Equal(7_200_500, candidate.DetectedRuntimeMs);
        Assert.Single(candidate.Revisions);
        Assert.Single(registry.Snapshot());
    }

    [Fact]
    public void Reject_RemovesFromPending_AndIsRemembered()
    {
        var registry = EnabledRegistry();
        var itemId = Guid.NewGuid();
        registry.Surface(itemId, "ms", 1, "1", null, new[] { Revision() }, DateTimeOffset.UtcNow);

        Assert.True(registry.MarkRejected(itemId, DateTimeOffset.UtcNow));
        Assert.Empty(registry.Snapshot());
        Assert.True(registry.IsRejected(itemId, "ms"));
        // Same signature → not re-surfaced, stays report-only.
        Assert.Null(registry.Surface(itemId, "ms", 1, "1", null, new[] { Revision() }, DateTimeOffset.UtcNow));
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void ChangedDetectionSignature_ReSurfacesRejectedCandidate()
    {
        var registry = EnabledRegistry();
        var itemId = Guid.NewGuid();
        registry.Surface(itemId, "ms", 7_200_000, "1", null, new[] { Revision() }, DateTimeOffset.UtcNow);
        registry.MarkRejected(itemId, DateTimeOffset.UtcNow);

        // Different file → different runtime → candidate is re-surfaced.
        var candidate = registry.Surface(itemId, "ms", 8_000_000, "1", null, new[] { Revision() }, DateTimeOffset.UtcNow);
        Assert.NotNull(candidate);
        Assert.Single(registry.Snapshot());
        Assert.False(registry.IsRejected(itemId, "ms"));
    }

    [Fact]
    public void Accept_RemovesCandidate_AndClearsRejectionMemory()
    {
        var registry = EnabledRegistry();
        var itemId = Guid.NewGuid();
        registry.Surface(itemId, "ms", 1, "1", null, new[] { Revision() }, DateTimeOffset.UtcNow);

        Assert.True(registry.MarkAccepted(itemId));
        Assert.Empty(registry.Snapshot());
        Assert.Null(registry.Find(itemId));
    }

    [Fact]
    public void Find_FiltersByFilterId()
    {
        var registry = EnabledRegistry();
        var itemId = Guid.NewGuid();
        registry.Surface(itemId, "ms", 1, "1", null, new[] { Revision("a"), Revision("b") }, DateTimeOffset.UtcNow);

        Assert.NotNull(registry.Find(itemId, "b"));
        Assert.Null(registry.Find(itemId, "missing"));
    }
}
