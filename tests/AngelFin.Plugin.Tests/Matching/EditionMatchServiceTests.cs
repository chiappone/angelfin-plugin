using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Session;
using Xunit;

namespace AngelFin.Plugin.Tests.Matching;

/// <summary>PLG-020/021/022: the pure edition-matching service (resolver + predicate + binding revalidation).</summary>
public class EditionMatchServiceTests
{
    private static readonly SessionSnapshot Snapshot = new()
    {
        EventType = SessionEventType.PlaybackStart,
        SessionId = "sess-1",
        ItemId = Guid.NewGuid(),
        ObservedAtUtc = DateTimeOffset.UtcNow,
        RuntimeMs = 7_200_000,
        TmdbId = "12345"
    };

    private static FilterDocument Document(
        long runtimeMs = 7_200_000,
        string? editionName = "theatrical",
        long? tmdbId = 12345,
        string filterId = "flt-test",
        string? revisionId = "rev-1") =>
        new()
        {
            SchemaVersion = 1,
            FilterId = filterId,
            RevisionId = revisionId,
            Work = new WorkInfo { TmdbId = tmdbId, Title = "Test Movie", Year = 2026 },
            Edition = new EditionInfo { Name = editionName, RuntimeMs = runtimeMs }
        };

    // ---- PLG-021 predicate wiring ----

    [Fact]
    public void TmdbAndRuntimeWithinTolerance_IsConfirmed_EnforceAllowed()
    {
        var decision = EditionMatchService.Decide(Snapshot, Document());
        Assert.Equal(MatchOutcome.Confirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.False(decision.FromAcceptedBinding);
    }

    [Fact]
    public void RuntimeBoundary_Exactly60s_IsConfirmed_61s_IsUnconfirmed()
    {
        Assert.Equal(MatchOutcome.Confirmed, EditionMatchService.Decide(Snapshot, Document(runtimeMs: 7_200_000 - 60_000)).Outcome);
        var over = EditionMatchService.Decide(Snapshot, Document(runtimeMs: 7_200_000 - 61_000));
        Assert.Equal(MatchOutcome.Unconfirmed, over.Outcome);
        Assert.False(over.EnforceAllowed);
        Assert.Contains("runtime mismatch", over.Reason);
    }

    [Fact]
    public void MissingItemRuntime_IsUnconfirmed_ReportOnly()
    {
        var snapshot = Snapshot with { RuntimeMs = null };
        var decision = EditionMatchService.Decide(snapshot, Document());
        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.False(decision.EnforceAllowed);
    }

    [Fact]
    public void MissingTmdbIdOnEitherSide_IsIncompatible_NeverEnforced()
    {
        var noItemTmdb = EditionMatchService.Decide(
            Snapshot with { ProviderIds = new Dictionary<string, string>(), TmdbId = null, ImdbId = null },
            Document());
        Assert.Equal(MatchOutcome.Incompatible, noItemTmdb.Outcome);
        Assert.False(noItemTmdb.EnforceAllowed);

        var noDocTmdb = EditionMatchService.Decide(Snapshot, Document(tmdbId: null));
        Assert.Equal(MatchOutcome.Incompatible, noDocTmdb.Outcome);
    }

    [Fact]
    public void LabelMismatch_IsUnconfirmed()
    {
        // The filter declares "theatrical"; an item declaring "extended" can never confirm.
        var outcome = EditionMatchPredicate.Match(
            "12345", 7_200_000L, "extended", "12345", 7_200_000L, "theatrical");
        Assert.Equal(MatchOutcome.Unconfirmed, outcome);

        // Item label absent → label gate does not apply.
        Assert.Equal(MatchOutcome.Confirmed, EditionMatchPredicate.Match(
            "12345", 7_200_000L, null, "12345", 7_200_000L, "theatrical"));
    }

    // ---- PLG-020 low-confidence fallback ----

    [Fact]
    public void TitleYearFallback_IsLowConfidence_NeverEnforced_AndLogged()
    {
        string? logged = null;
        var snapshot = Snapshot with
        {
            ProviderIds = new Dictionary<string, string>(),
            TmdbId = null,
            ImdbId = null,
            Title = "Test Movie",
            ProductionYear = 2026
        };

        var decision = EditionMatchService.Decide(snapshot, Document(), onLowConfidence: m => logged = m);

        Assert.False(decision.EnforceAllowed);
        Assert.True(decision.LowConfidenceResolution);
        Assert.NotNull(logged);
        Assert.Contains("resolution=low-confidence", logged);
        Assert.Contains("Test Movie", logged);
    }

    // ---- PLG-022 binding revalidation ----

    [Fact]
    public void UnconfirmedMatch_WithValidAcceptedBinding_IsEnforced()
    {
        var binding = new EditionBinding
        {
            ItemGuid = Snapshot.ItemId,
            MediaSourceId = string.Empty,
            FilterId = "flt-test",
            RevisionId = "rev-1",
            MatchOutcome = MatchOutcome.Unconfirmed,
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails { RuntimeMs = 7_200_000 - 120_000, ItemRuntimeMs = 7_200_000, Label = "theatrical", TmdbId = "12345" }
        };

        var decision = EditionMatchService.Decide(Snapshot, Document(runtimeMs: 7_200_000 - 120_000), binding);
        Assert.Equal(MatchOutcome.Unconfirmed, decision.Outcome);
        Assert.True(decision.EnforceAllowed);
        Assert.True(decision.FromAcceptedBinding);
    }

    [Fact]
    public void Binding_Stale_WhenFileRuntimeChanges()
    {
        var binding = new EditionBinding
        {
            ItemGuid = Snapshot.ItemId,
            MediaSourceId = string.Empty,
            FilterId = "flt-test",
            MatchOutcome = MatchOutcome.Unconfirmed,
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails { RuntimeMs = 7_200_000, Label = "theatrical", TmdbId = "12345" }
        };

        // The playing file changed after the binding was accepted (item runtime
        // differs from the runtime captured at bind time); the filter document
        // itself is unchanged.
        var snapshot = Snapshot with { RuntimeMs = 7_200_000 + 120_000 };
        var decision = EditionMatchService.Decide(snapshot, Document(runtimeMs: 7_200_000), binding);

        Assert.False(decision.EnforceAllowed);
        Assert.Contains("STALE", decision.Reason);
    }

    [Fact]
    public void Binding_Stale_WhenFilterOrRevisionChanged()
    {
        var binding = new EditionBinding
        {
            ItemGuid = Snapshot.ItemId,
            MediaSourceId = string.Empty,
            FilterId = "flt-test",
            RevisionId = "rev-1",
            MatchOutcome = MatchOutcome.Unconfirmed,
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails { RuntimeMs = 7_200_000, Label = "theatrical", TmdbId = "12345" }
        };

        Assert.False(EditionMatchService.IsBindingValid(
            binding, Document(filterId: "flt-other"), "12345", 7_200_000));
        Assert.False(EditionMatchService.IsBindingValid(
            binding, Document(revisionId: "rev-2"), "12345", 7_200_000));
        Assert.True(EditionMatchService.IsBindingValid(binding, Document(), "12345", 7_200_000));
    }

    [Fact]
    public void Binding_Stale_WhenDocumentEditionRuntimeChanged()
    {
        var binding = new EditionBinding
        {
            ItemGuid = Snapshot.ItemId,
            MediaSourceId = string.Empty,
            FilterId = "flt-test",
            MatchOutcome = MatchOutcome.Confirmed,
            BoundAtUtc = DateTimeOffset.UtcNow,
            Edition = new EditionDetails { RuntimeMs = 7_200_000, Label = "theatrical", TmdbId = "12345" }
        };

        // The filter document itself was re-authored for a different cut.
        Assert.False(EditionMatchService.IsBindingValid(
            binding, Document(runtimeMs: 7_200_000 + 300_000), "12345", 7_200_000 + 300_000));
    }
}
