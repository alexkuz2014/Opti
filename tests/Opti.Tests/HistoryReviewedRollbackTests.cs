using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryReviewedRollbackTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-reviewed-history-");
    private readonly HookJournal _journal = new();
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private HistoryViewModel History => _main.History;
    private InMemoryBackend Registry => _services.Map[ChangeType.Registry];
    private SessionStore Store => _services.Workflow.Store;

    public HistoryReviewedRollbackTests()
    {
        _services = new(_dir.FullName, "laptop-optimus", _ => 8, journal: _journal);
        _main = new(_services);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    // Hooks wrap the existing fake journal only; no real backend or user PC.
    private sealed class HookJournal : IChangeJournal
    {
        private readonly InMemoryChangeJournal _inner = new();
        internal Action? BeforeGetAll;
        public StateValue? GetActiveOriginal(ChangeType type, string target) => _inner.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => _inner.Append(record);
        public void Remove(long recordId) => _inner.Remove(recordId);
        public void MarkRolledBack(long recordId, DateTimeOffset at) => _inner.MarkRolledBack(recordId, at);
        public IReadOnlyList<ChangeRecord> GetAll() { BeforeGetAll?.Invoke(); return _inner.GetAll(); }
        public void SaveSession(SessionInfo session) => _inner.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => _inner.GetSessions();
    }

    private TuneSession Owner(bool brain = true, bool monitoring = true)
    {
        var owner = new TuneSession { Stage = SessionStage.Applied, MonitoringReviewOnly = monitoring, BrainReviewOnly = brain };
        Store.Save(owner);
        _main.Session = owner;
        return owner;
    }

    private ChangeRecord Row(TuneSession owner, string target = "synthetic-reviewed-setting", uint before = 7, uint after = 1)
    {
        var r = new ChangeRecord
        {
            SessionId = owner.Id, FixId = FixIds.GameModeOn, Type = ChangeType.Registry,
            Target = target, Before = StateValue.DWord(before), Previous = StateValue.DWord(before), After = StateValue.DWord(after),
        };
        _journal.Append(r);
        Registry.Seed(target, r.After);
        return r;
    }

    private SessionItem Open()
    {
        _main.Navigate(History);
        return Assert.Single(History.Sessions);
    }

    private byte[] Bytes(TuneSession owner) => File.ReadAllBytes(Store.PathOf(owner.Id));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentReviewedHistoryRestoresExactPreviousNotDefault(bool brain)
    {
        var owner = Owner(brain);
        var row = Row(owner);
        var item = Open();
        int prompts = 0;
        _services.Confirm = (_, body) =>
        {
            prompts++;
            Assert.Contains("Записей Opti для проверки: 1", body);
            Assert.DoesNotContain(row.Target, body);
            Assert.Empty(Registry.Writes);
            return Task.FromResult(true);
        };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.Equal(1, prompts);
        Assert.Equal(row.Previous, Assert.Single(Registry.Writes).Value);
        Assert.Equal(row.Previous, Registry.Read(row.Target));
        Assert.True(row.RolledBack);
        Assert.Equal(SessionStage.Closed, Store.Load(owner.Id)!.Stage);
        Assert.Equal(SessionOutcome.RolledBack, owner.Outcome);
        Assert.Contains("Восстановлено настроек: 1", _main.Toast);
        Assert.False(Assert.Single(History.Sessions).CanRollback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameJournalIdButDifferentTupleDuringOrAfterConfirmationIsNotAuthorized(bool replaceAfterCheck)
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        byte[] before = Bytes(owner);
        ChangeRecord? replacement = null;
        void Replace()
        {
            _journal.Remove(row.Id);
            replacement = Row(owner, "other-synthetic-setting", before: 12, after: 2);
            replacement.Id = row.Id; // journal replacement/mutation with ID collision
        }
        _services.Confirm = (_, _) =>
        {
            if (!replaceAfterCheck) Replace();
            else
            {
                int reads = 0;
                _journal.BeforeGetAll = () =>
                {
                    // ReadCompareScope's post-consent check is first; RollbackRecords
                    // reads again before the first write. Change only the second read.
                    if (++reads != 2) return;
                    _journal.BeforeGetAll = null;
                    Replace();
                };
            }
            return Task.FromResult(true);
        };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.NotNull(replacement);
        Assert.Empty(Registry.Writes);
        Assert.Equal(row.After, Registry.Read(row.Target));
        Assert.Equal(replacement.After, Registry.Read(replacement.Target));
        Assert.False(replacement.RolledBack);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.True(Assert.Single(History.Sessions).CanRollback);
        if (!replaceAfterCheck) Assert.Equal(before, Bytes(owner)); // no save before scope check
        Assert.NotEqual(SessionStage.Closed, Store.Load(owner.Id)!.Stage);
    }

    [Fact]
    public async Task NewRowAfterFinalSelectionIsNotRestoredAndSessionRemainsOpen()
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        ChangeRecord? added = null;
        _services.Confirm = (_, _) =>
        {
            int reads = 0;
            _journal.BeforeGetAll = () =>
            {
                if (++reads != 2) return;
                _journal.BeforeGetAll = null;
                added = Row(owner, "another-synthetic-setting", before: 4, after: 3);
            };
            return Task.FromResult(true);
        };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.NotNull(added);
        Assert.Single(Registry.Writes);
        Assert.Equal(row.Target, Registry.Writes[0].Target);
        Assert.True(row.RolledBack);
        Assert.False(added.RolledBack);
        Assert.Equal(added.After, Registry.Read(added.Target));
        Assert.Equal(SessionStage.Applied, Store.Load(owner.Id)!.Stage);
        Assert.Equal(SessionOutcome.Unknown, Store.Load(owner.Id)!.Outcome);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Откат не завершён", _main.Toast);
        Assert.True(Assert.Single(History.Sessions).CanRollback);
    }

    [Fact]
    public async Task AlreadyRetiredDuringConfirmationDoesNotClaimOrSaveRestore()
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        byte[] before = Bytes(owner);
        _services.Confirm = (_, _) =>
        {
            _journal.MarkRolledBack(row.Id, DateTimeOffset.UtcNow);
            Registry.Seed(row.Target, row.Before);
            return Task.FromResult(true);
        };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.Empty(Registry.Writes);
        Assert.Equal(before, Bytes(owner));
        Assert.Contains("Восстановление Opti не подтверждено", _main.Toast);
        Assert.False(Assert.Single(History.Sessions).CanRollback);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("page-roundtrip")]
    [InlineData("owner-roundtrip")]
    public async Task RefusalOrDepartedContextDoesNotRestoreOrSave(string change)
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        byte[] before = Bytes(owner);
        _services.Confirm = (_, _) =>
        {
            if (change == "page-roundtrip") { _main.Navigate(_main.Home); _main.Navigate(History); }
            if (change == "owner-roundtrip") { _main.Session = null; _main.Session = owner; }
            return Task.FromResult(change != "decline");
        };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.Empty(Registry.Writes);
        Assert.False(row.RolledBack);
        Assert.Equal(before, Bytes(owner));
        Assert.Equal(row.After, Registry.Read(row.Target));
    }

    [Fact]
    public async Task ChangedReviewOriginCannotFallBackToLegacyRollback()
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        // Replace saved session contents with same display identity, but no review origin.
        using (var doc = System.Text.Json.JsonDocument.Parse(Bytes(owner)))
        {
            var replacement = System.Text.Json.Nodes.JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();
            foreach(var key in replacement.Select(p => p.Key).Where(k => k.Equals("brainReviewOnly", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("monitoringReviewOnly", StringComparison.OrdinalIgnoreCase)).ToArray()) replacement.Remove(key);
            File.WriteAllText(Store.PathOf(owner.Id), replacement.ToJsonString());
        }
        int prompts = 0;
        _services.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.Equal(0, prompts);
        Assert.Empty(Registry.Writes);
        Assert.False(row.RolledBack);
        Assert.Equal(Palette.Bad, _main.ToastColor);
    }

    [Fact]
    public async Task ExternalValueDriftIsPreservedAndRecoveryRemainsAvailable()
    {
        var owner = Owner();
        var row = Row(owner);
        var item = Open();
        Registry.Seed(row.Target, StateValue.DWord(99));
        await History.RollbackSessionCommand.ExecuteAsync(item);
        Assert.Empty(Registry.Writes);
        Assert.False(row.RolledBack);
        Assert.Equal(StateValue.DWord(99), Registry.Read(row.Target));
        Assert.Equal(SessionStage.Applied, Store.Load(owner.Id)!.Stage);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Пропущено", _main.Toast!, StringComparison.OrdinalIgnoreCase);
        Assert.True(Assert.Single(History.Sessions).CanRollback);
    }
}
