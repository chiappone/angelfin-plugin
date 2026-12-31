using System;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Synchronization;
using Xunit;

namespace AngelFin.Plugin.Tests.Synchronization;

public sealed class SynchronizationAnalysisQueueTests : IDisposable
{
    private readonly string _dir;
    private readonly System.Collections.Generic.List<string> _warnings = new();
    private int _tick;
    private readonly Func<DateTimeOffset> _clock;

    public SynchronizationAnalysisQueueTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-sync-queue-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _clock = () => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero).AddSeconds(_tick++);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private SynchronizationAnalysisQueue NewQueue() =>
        new(_dir, _warnings.Add, _clock);

    private static SynchronizationKey Key(string filter, Guid? item = null) =>
        new(item ?? Guid.Parse("77777777-7777-7777-7777-777777777777"),
            "source-1", string.Empty, filter, "rev-1");

    [Fact]
    public void Enqueue_DedupesByKey()
    {
        var queue = NewQueue();
        var key = Key("flt_a");

        Assert.True(queue.Enqueue(key, "test"));
        Assert.False(queue.Enqueue(key, "test"));
        Assert.Equal(1, queue.Counts().Queued);
        Assert.Equal(1, queue.Counts().Total);
    }

    [Fact]
    public void ClaimCompleteFail_TransitionsStates()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");

        var claimed = queue.DequeueNext();
        Assert.NotNull(claimed);
        Assert.Equal(SynchronizationQueueState.Running, claimed!.State);
        Assert.Equal(1, queue.Counts().Running);
        Assert.True(queue.Complete(key));
        Assert.Equal(1, queue.Counts().Done);

        var key2 = Key("flt_b");
        queue.Enqueue(key2, "test");
        queue.DequeueNext();
        Assert.True(queue.Fail(key2, "boom"));
        Assert.Equal(1, queue.Counts().Failed);
        var entry = queue.Load().Single(e => e.FilterId == "flt_b");
        Assert.Equal(1, entry.Attempts);
        Assert.Equal("boom", entry.LastError);
    }

    [Fact]
    public void ResumeAfterRestart_TurnsRunningBackToQueued_AttemptsUnchanged()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");
        Assert.NotNull(queue.DequeueNext());
        Assert.Equal(1, queue.Counts().Running);

        // Fresh instance loads the persisted Running entry from disk.
        var reloaded = NewQueue();
        Assert.Equal(1, reloaded.Counts().Running);
        var resumed = reloaded.RequireResumeAfterRestart();

        Assert.Equal(1, resumed);
        Assert.Equal(1, reloaded.Counts().Queued);
        Assert.Equal(0, reloaded.Counts().Running);
        var entry = reloaded.Load().Single();
        Assert.Equal(SynchronizationQueueState.Queued, entry.State);
        Assert.Equal(0, entry.Attempts);
    }

    [Fact]
    public void FailedAttemptsCap_ReenqueueOnlyViaExplicitReanalyze()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");

        for (var i = 0; i < 3; i++)
        {
            Assert.NotNull(queue.DequeueNext());
            Assert.True(queue.Fail(key, "fail-" + i));
            if (i < 2)
            {
                Assert.True(queue.Enqueue(key, "retry"));
            }
        }

        var entry = queue.Load().Single();
        Assert.Equal(3, entry.Attempts);
        Assert.Equal(SynchronizationQueueState.Failed, entry.State);

        Assert.False(queue.Enqueue(key, "auto"));
        Assert.True(queue.Enqueue(key, "explicit reanalyze", explicitReanalyze: true));
        var requeued = queue.Load().Single();
        Assert.Equal(SynchronizationQueueState.Queued, requeued.State);
        Assert.Equal(0, requeued.Attempts);
    }

    [Fact]
    public void FailedBeforeCap_NormalEnqueueRequeues()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");
        Assert.NotNull(queue.DequeueNext());
        Assert.True(queue.Fail(key, "once"));

        Assert.True(queue.Enqueue(key, "retry"));
        Assert.Equal(1, queue.Counts().Queued);
        Assert.Equal(1, queue.Load().Single().Attempts);
    }

    [Fact]
    public void Done_ReenqueuedOnlyOnExplicitReanalyze()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");
        Assert.NotNull(queue.DequeueNext());
        Assert.True(queue.Complete(key));

        Assert.False(queue.Enqueue(key, "auto"));
        Assert.True(queue.Enqueue(key, "reanalyze", explicitReanalyze: true));
        Assert.Equal(1, queue.Counts().Queued);
        Assert.Equal(0, queue.Counts().Done);
    }

    [Fact]
    public void CancelAll_ClearsQueuedOnly()
    {
        var queue = NewQueue();
        var done = Key("flt_done");
        queue.Enqueue(done, "d");
        Assert.NotNull(queue.DequeueNext());
        Assert.True(queue.Complete(done));

        var running = Key("flt_running");
        queue.Enqueue(running, "r");
        Assert.NotNull(queue.DequeueNext());

        var queued = Key("flt_queued");
        queue.Enqueue(queued, "q");
        var fresh = Key("flt_fresh");
        queue.Enqueue(fresh, "f");

        var canceled = queue.CancelAll();

        Assert.Equal(2, canceled);
        Assert.Equal(0, queue.Counts().Queued);
        Assert.Equal(1, queue.Counts().Running);
        Assert.Equal(1, queue.Counts().Done);
        Assert.Equal(2, queue.Counts().Canceled);
        var entries = queue.Load();
        Assert.Equal(SynchronizationQueueState.Running, entries.Single(e => e.FilterId == "flt_running").State);
        Assert.Equal(SynchronizationQueueState.Canceled, entries.Single(e => e.FilterId == "flt_fresh").State);
        Assert.Equal(SynchronizationQueueState.Done, entries.Single(e => e.FilterId == "flt_done").State);
    }

    [Fact]
    public void PersistenceRoundTrip_AndPauseFlag()
    {
        var queue = NewQueue();
        var key = Key("flt_a");
        queue.Enqueue(key, "test");
        queue.Paused = true;

        var reloaded = NewQueue();
        Assert.True(reloaded.Paused);
        Assert.Equal(1, reloaded.Counts().Queued);
        Assert.Equal("flt_a", reloaded.Load().Single().FilterId);
        Assert.Empty(_warnings);

        reloaded.Paused = false;
        Assert.False(NewQueue().Paused);
    }

    [Fact]
    public void CorruptFile_IsTolerated()
    {
        File.WriteAllText(Path.Combine(_dir, "analysis-queue.json"), "{not json");
        var queue = NewQueue();

        Assert.Equal(0, queue.Counts().Total);
        Assert.True(queue.Enqueue(Key("flt_a"), "x"));
        Assert.Single(_warnings);
    }

    [Fact]
    public void PersistedJson_ContainsNoMediaPathsOrSubtitleText()
    {
        var queue = NewQueue();
        queue.Enqueue(Key("flt_a"), "reason");
        var json = File.ReadAllText(queue.FilePath);

        Assert.Contains("\"filterId\"", json);
        Assert.DoesNotContain("/home/", json);
        Assert.DoesNotContain("ref-1", json);
    }
}
