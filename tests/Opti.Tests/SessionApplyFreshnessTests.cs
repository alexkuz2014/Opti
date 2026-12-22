using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class SessionApplyFreshnessTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-apply-snapshot-");
    public void Dispose() => _root.Delete(recursive: true);

    private static SystemProfile TestProfile()
    {
        var p = new SystemProfile();
        p.Graphics.GameModeEnabled = false;
        return p;
    }

    [Fact]
    public void StaleSessionDoesNotStartRegistryChanges()
    {
        var store = new SessionStore(_root.FullName);
        var s = new TuneSession { Profile = TestProfile(), AutoMode = true };
        store.Save(s);
        var latest = store.Load(s.Id)!;
        latest.AutoMode = false;
        store.Save(latest);

        var backend = InMemoryBackend.CreateRegistry(out var state);
        var journal = new InMemoryChangeJournal();
        var wf = new TuneWorkflow(new OptiSettings(), store, backend, journal);
        var error = Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [new GameModeOnFix()]));
        Assert.Contains("изменён", error.Message);
        Assert.Empty(journal.GetAll());
        Assert.Empty(state[ChangeType.Registry].Snapshot());
        Assert.False(store.Load(s.Id)!.AutoMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingPublicationBlocksANewSettingWrite(bool directory)
    {
        var store = new SessionStore(_root.FullName);
        var tmp = Path.Combine(_root.FullName, "interrupted.json.tmp");
        if (directory) Directory.CreateDirectory(tmp);
        else File.WriteAllText(tmp, "temporary fixture");
        var s = new TuneSession { Profile = TestProfile() };
        var backend = InMemoryBackend.CreateRegistry(out var state);
        var journal = new InMemoryChangeJournal();
        var wf = new TuneWorkflow(new OptiSettings(), store, backend, journal);

        var error = Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [new GameModeOnFix()]));
        Assert.Contains("незавершённая запись", error.Message);
        Assert.Empty(journal.GetAll());
        Assert.Empty(state[ChangeType.Registry].Snapshot());
        Assert.False(File.Exists(store.PathOf(s.Id)));
    }

    [Fact]
    public void UnreadableHistoryDoesNotAutoResumeAnOlderSession()
    {
        var store = new SessionStore(_root.FullName);
        var known = new TuneSession { Profile = TestProfile() };
        store.Save(known);
        File.WriteAllText(store.PathOf("unreadable"), "{ incomplete fixture");

        Assert.Equal(known.Id, Assert.Single(store.All()).Id);
        Assert.Equal(known.Id, store.Load(known.Id)!.Id);
        var error = Assert.Throws<InvalidOperationException>(() => store.LatestOpen());
        Assert.Contains("Автоматическое продолжение приостановлено", error.Message);
        Assert.DoesNotContain(_root.FullName, error.Message);
    }

    [Fact]
    public void FreshSessionCanStillApplyAndSave()
    {
        var store = new SessionStore(_root.FullName);
        var s = new TuneSession { Profile = TestProfile() };
        var backend = ProfileSeeder.CreateEmulation(s.Profile!, out _);
        var journal = new InMemoryChangeJournal();
        var wf = new TuneWorkflow(new OptiSettings(), store, backend, journal);
        var report = wf.Apply(s, [new GameModeOnFix()]);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.NotEmpty(journal.GetAll());
        Assert.NotNull(store.Load(s.Id));
    }
}
