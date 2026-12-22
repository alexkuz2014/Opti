using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class SessionStorePublicationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-session-publication-");
    private SessionStore Store => new(_dir.FullName);
    public void Dispose() => _dir.Delete(recursive: true);

    private TuneSession SavePending(string id)
    {
        var s = new TuneSession
        {
            Id = id, Stage = SessionStage.AwaitingReboot, AutoMode = true,
            AppliedAt = DateTimeOffset.UnixEpoch, RebootRequired = true,
        };
        Store.Save(s);
        return s;
    }

    [Fact]
    public void OldSnapshotCannotRearmPausedSession_AndFreshReaderCanRetry()
    {
        var original = SavePending("pending");
        var old = Store.LatestOpen()!;
        var fromHistory = Assert.Single(Store.All());
        fromHistory.AutoMode = false;
        fromHistory.Notes.Add("paused");
        Store.Save(fromHistory);
        var committed = File.ReadAllBytes(Store.PathOf(old.Id));

        foreach (var copy in new[] { old, original })
        {
            copy.Notes.Add("stale");
            Assert.Throws<InvalidOperationException>(() => Store.Save(copy));
            Assert.Equal(committed, File.ReadAllBytes(Store.PathOf(old.Id)));
            Assert.Single(_dir.GetFileSystemInfos());
        }
        var retry = Store.Load(old.Id)!;
        Assert.False(retry.AutoMode);
        retry.Notes.Add("retried");
        Store.Save(retry);
        Assert.Equal(new[] { "paused", "retried" }, Store.Load(old.Id)!.Notes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedOrConcurrentSaveIsNeverTruncatedResumedOrTreatedAsMissing(bool hasCommitted)
    {
        SavePending("other");
        var s = hasCommitted ? SavePending("pending") : new TuneSession { Id = "pending" };
        var path = Store.PathOf(s.Id);
        var before = hasCommitted ? File.ReadAllBytes(path) : null;
        var staging = path + ".tmp";
        File.WriteAllText(staging, "{\"autoMode\":false,");

        Assert.Throws<InvalidOperationException>(() => Store.Save(s));
        Assert.Throws<InvalidOperationException>(() => Store.Load(s.Id));
        Assert.Throws<InvalidOperationException>(() => Store.LatestOpen());
        Assert.NotNull(Store.Load("other"));
        Assert.Equal(hasCommitted ? 2 : 1, Store.All().Count);
        Assert.Equal("{\"autoMode\":false,", File.ReadAllText(staging));
        if (hasCommitted) Assert.Equal(before, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovedOrExternallyCorruptedSessionIsNotRecreatedByOldWriter(bool removed)
    {
        var s = SavePending("external");
        var path = Store.PathOf(s.Id);
        if (removed) File.Delete(path);
        else File.WriteAllText(path, "{");
        s.Stage = SessionStage.VerifiedAfterReboot;
        Assert.Throws<InvalidOperationException>(() => Store.Save(s));
        Assert.False(File.Exists(path + ".tmp"));
        if (removed) Assert.False(File.Exists(path));
        else Assert.Equal("{", File.ReadAllText(path));
    }

    [Fact]
    public void FreshObjectCannotReplaceExistingIdEvenWithMatchingCreationTime()
    {
        var original = SavePending("same-id");
        var other = new TuneSession { Id = original.Id, CreatedAt = original.CreatedAt, Stage = SessionStage.Closed };
        Assert.Throws<InvalidOperationException>(() => Store.Save(other));
        Assert.Equal(SessionStage.AwaitingReboot, Store.LatestOpen()!.Stage);
        Assert.Single(_dir.GetFileSystemInfos());
    }

    [Fact]
    public async Task ConcurrentWritersPublishOneCompleteSnapshot()
    {
        var pending = SavePending("same-id");
        var a = Store.Load(pending.Id)!;
        var b = Store.Load(pending.Id)!;
        a.Notes.Add("one");
        b.Notes.Add("two");

        Task<Exception?> Save(TuneSession copy) => Task.Run<Exception?>(() => Record.Exception(() => Store.Save(copy)));
        var results = await Task.WhenAll(Save(a), Save(b));

        Assert.Single(results, error => error is null);
        var conflict = Assert.Single(results, error => error is not null);
        Assert.True(conflict is InvalidOperationException or IOException);
        var winner = Store.Load(pending.Id)!;
        Assert.Equal(results[0] is null ? "one" : "two", Assert.Single(winner.Notes));
        Assert.Single(_dir.GetFileSystemInfos());
    }

    [Fact]
    public void StaleAutomaticRollbackStopsBeforeTouchingBackendOrJournal()
    {
        var old = SavePending("rollback");
        var current = Store.Load(old.Id)!;
        current.Notes.Add("later");
        Store.Save(current);
        var registry = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        registry.Seed("key", StateValue.DWord(1));
        journal.Append(new ChangeRecord
        {
            SessionId = old.Id, FixId = "test", Type = registry.Type, Target = "key",
            Before = StateValue.Missing, After = StateValue.DWord(1),
        });
        var wf = new TuneWorkflow(new OptiSettings(), Store, new BackendRegistry([registry]), journal);

        var result = wf.RollbackSession(old);

        Assert.NotEmpty(result.Errors);
        Assert.True(old.AutoMode);
        Assert.Empty(registry.Writes);
        Assert.False(Assert.Single(journal.GetAll()).RolledBack);
        Assert.Equal("later", Assert.Single(Store.Load(old.Id)!.Notes));
    }
}
