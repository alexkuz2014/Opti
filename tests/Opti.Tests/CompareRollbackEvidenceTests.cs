using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareRollbackEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-compare-undo-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private readonly TuneSession _session = new() { Stage = SessionStage.Applied };
    private InMemoryBackend Screen => _services.Map[ChangeType.Display];

    public CompareRollbackEvidenceTests()
    {
        _services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        _services.Workflow.Store.Save(_session);
        _main = new MainViewModel(_services) { Session = _session };
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private ChangeRecord Record(string key = "screen", ChangeRecord? parent = null, string? owner = null, string fix = FixIds.DisplayMaxHz)
    {
        var row = new ChangeRecord
        {
            SessionId = owner ?? (parent is null ? _session.Id : "later"),
            Type = ChangeType.Display, Target = key, FixId = fix,
            Before = StateValue.Str("60"), Previous = parent?.After ?? StateValue.Str("60"),
            After = StateValue.Str(parent is null ? "144" : "165"), ParentId = parent?.Id,
        };
        _services.Journal.Append(row);
        Screen.Seed(key, row.After);
        return row;
    }

    private CompareViewModel Show(AbTestRecord? ab = null)
    {
        var page = ab is null ? CompareViewModel.ForSession(_main, _session)
            : CompareViewModel.ForAb(_main, _session, ab, new ComparisonResult());
        _main.ShowCompare(page);
        return page;
    }

    private static Task Undo(CompareViewModel page, bool single) => single
        ? page.RollbackFixCommand.ExecuteAsync(Assert.Single(page.AppliedFixes))
        : page.RollbackSessionCommand.ExecuteAsync(null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingOriginalOutsideOptiIsNotCreditedOrPromisedAfterRestart(bool single)
    {
        var row = Record();
        var page = Show();
        Screen.Seed(row.Target, row.Before);
        await Undo(page, single);

        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("не завершён", _main.Toast);
        Assert.Contains("Восстановлено настроек: 0", _main.Toast);
        Assert.Contains("Пропущено записей: 1", _main.Toast);
        Assert.DoesNotContain("перезагруз", _main.Toast);
        Assert.DoesNotContain("вы или Windows", _main.Toast);
        Assert.False(Assert.Single(page.AppliedFixes).RolledBack);
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyRetiredWhileConfirmingIsANoOp(bool single)
    {
        var row = Record();
        var page = Show();
        byte[] before = Bytes();
        _services.Confirm = (_, _) =>
        {
            Screen.Seed(row.Target, row.Before);
            _services.Journal.MarkRolledBack(row.Id, DateTimeOffset.UtcNow);
            return Task.FromResult(true);
        };
        await Undo(page, single);

        Assert.Contains("нет активных записей", _main.Toast);
        Assert.DoesNotContain("откачено", _main.Toast);
        Assert.DoesNotContain("перезагруз", _main.Toast);
        Assert.Equal(Palette.Accent, _main.ToastColor);
        Assert.True(Assert.Single(page.AppliedFixes).RolledBack);
        Assert.Equal(before, Bytes());
        Assert.Empty(_session.Notes);
        Assert.Empty(Screen.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredOlderLayerDoesNotEarnASettingRestore(bool single)
    {
        var older = Record();
        var newer = Record(parent: older);
        await Undo(Show(), single);

        Assert.Contains("Восстановлено настроек: 0", _main.Toast);
        Assert.Contains("Снято старых записей: 1", _main.Toast);
        Assert.Contains("Более поздние изменения сохранены", _main.Toast);
        Assert.DoesNotContain("перезагруз", _main.Toast);
        Assert.True(older.RolledBack);
        Assert.False(newer.RolledBack);
        Assert.Equal(newer.After, Screen.Read(newer.Target));
        Assert.Empty(Screen.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedReportCountsOnlyConfirmedRestoresAndDoesNotExposeRawErrors(bool single)
    {
        var restored = Record("primary");
        var skipped = Record("secondary");
        var failed = Record("private-screen");
        Screen.Seed(skipped.Target, StateValue.Str("120"));
        Screen.FailWriteWhen = key => key == failed.Target;
        await Undo(Show(), single);

        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Восстановлено настроек: 1", _main.Toast);
        Assert.Contains("Пропущено записей: 1", _main.Toast);
        Assert.Contains("Ошибок: 1", _main.Toast);
        Assert.DoesNotContain(failed.Target, _main.Toast);
        Assert.Equal(restored.Target, Assert.Single(Screen.Writes).Target);
        Assert.True(restored.RolledBack);
        Assert.False(skipped.RolledBack);
        Assert.False(failed.RolledBack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedRestoreRemainsDistinctFromAnEmptyOrIncompleteReport(bool single)
    {
        var row = Record();
        await Undo(Show(), single);
        Assert.Equal(Palette.Accent, _main.ToastColor);
        Assert.Contains("Восстановлено настроек: 1", _main.Toast);
        Assert.DoesNotContain("не завершён", _main.Toast);
        Assert.Equal(row.Before, Assert.Single(Screen.Writes).Value);
        Assert.True(row.RolledBack);
    }
    private byte[] Bytes() => File.ReadAllBytes(_services.Workflow.Store.PathOf(_session.Id));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmationCountsExactScopeAndDoesNotShowTargetPaths(bool single)
    {
        var row = Record("test-private-screen-address");
        var separate = Record("unrelated-second-fake-setting", fix: FixIds.GameModeOn);
        var page = Show();
        string? preview = null;
        _services.Confirm = (_, body) =>
        {
            preview = body;
            Assert.Empty(Screen.Writes);
            Assert.Empty(_session.Notes);
            return Task.FromResult(true);
        };

        if (single)
            await page.RollbackFixCommand.ExecuteAsync(page.AppliedFixes.Single(x => x.FixId == row.FixId));
        else await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Contains($"Записей журнала для отката: {(single ? 1 : 2)}.", preview);
        Assert.DoesNotContain(row.Target, preview);
        Assert.DoesNotContain(separate.Target, preview);
        Assert.True(row.RolledBack);
        Assert.Equal(!single, separate.RolledBack);
        Assert.Single(_session.Notes);
        Assert.Equal(single ? SessionOutcome.Unknown : SessionOutcome.RolledBack, _session.Outcome);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("partially-retired")]
    [InlineData("missing")]
    public async Task ChangedFixtureScopeRefusesWithoutSavingStopOrTouches(string change)
    {
        _session.AutoMode = true;
        _services.Workflow.Store.Save(_session);
        var first = Record("first-fake-target");
        var second = Record("second-fake-target");
        byte[] before = Bytes();
        var page = Show();
        _services.Confirm = (_, _) =>
        {
            if (change == "added") Record("new-fixture-row");
            if (change == "partially-retired") _services.Journal.MarkRolledBack(first.Id, DateTimeOffset.UtcNow);
            if (change == "missing") _services.Journal.Remove(first.Id);
            return Task.FromResult(true);
        };

        await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Contains("Откат не начат", _main.Toast);
        Assert.True(_session.AutoMode);
        Assert.False(second.RolledBack);
        Assert.Empty(Screen.Writes);
        Assert.Empty(_session.Notes);
        Assert.Equal(before, Bytes());
    }

    [Fact]
    public async Task StoredOwnerStateChangedDuringDialogDoesNotOverwriteTheNewFile()
    {
        _session.AutoMode = true;
        _services.Workflow.Store.Save(_session);
        var row = Record();
        var page = Show();
        byte[]? revised = null;
        _services.Confirm = (_, _) =>
        {
            var owner = _services.Workflow.Store.Load(_session.Id)!;
            owner.Stage = SessionStage.Closed;
            _services.Workflow.Store.Save(owner);
            revised = Bytes();
            return Task.FromResult(true);
        };

        await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Contains("Откат не начат", _main.Toast);
        Assert.True(_session.AutoMode);
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
        Assert.Equal(revised, Bytes());
        Assert.Equal(SessionStage.Closed, _services.Workflow.Store.Load(_session.Id)!.Stage);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("leave-and-return")]
    [InlineData("session-switch")]
    public async Task DeclineOrReplacedContextNeverMutatesOrReopensThePage(string reason)
    {
        var row = Record();
        var page = Show();
        var shownItem = Assert.Single(page.AppliedFixes);
        byte[] before = Bytes();
        _services.Confirm = (_, _) =>
        {
            if (reason == "leave-and-return") { _main.Navigate(_main.Home); _main.Navigate(page); }
            if (reason == "session-switch") _main.Session = new TuneSession();
            return Task.FromResult(reason != "decline");
        };

        await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Same(page, _main.CurrentPage);
        Assert.Same(shownItem, Assert.Single(page.AppliedFixes));
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
        Assert.Empty(_session.Notes);
        Assert.Equal(before, Bytes());
    }

    [Fact]
    public async Task ASecondRollbackAndFinishCannotRunWhileFirstConfirmationIsPending()
    {
        var row = Record();
        var page = Show();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmations = 0;
        _services.Confirm = (_, _) => { confirmations++; asked.TrySetResult(); return approval.Task; };
        byte[] before = Bytes();

        var open = page.RollbackSessionCommand.ExecuteAsync(null);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.RollbackFixCommand.ExecuteAsync(Assert.Single(page.AppliedFixes));
        page.FinishCommand.Execute(null);
        approval.SetResult(false);
        await open;

        Assert.Equal(1, confirmations);
        Assert.Same(page, _main.CurrentPage);
        Assert.Equal(SessionStage.Applied, _session.Stage);
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
        Assert.Equal(before, Bytes());
    }

    [Fact]
    public async Task ClosedCompareReopenedThroughExistingReportRetainsStageAndOtherOwners()
    {
        var row = Record();
        var page = Show();
        page.FinishCommand.Execute(null);
        var other = new TuneSession();
        _services.Workflow.Store.Save(other);
        byte[] otherBefore = File.ReadAllBytes(_services.Workflow.Store.PathOf(other.Id));
        _main.Navigate(Assert.IsType<CompareViewModel>(_main.Compare));

        await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Same(_session, _main.Session);
        Assert.Equal(otherBefore, File.ReadAllBytes(_services.Workflow.Store.PathOf(other.Id)));
        Assert.True(row.RolledBack);
        Assert.Equal(SessionStage.Closed, _services.Workflow.Store.Load(_session.Id)!.Stage);
        Assert.Equal(SessionOutcome.RolledBack, _session.Outcome);
    }

    [Fact]
    public async Task MissingSavedOwnerNeverPromptsOrTouchesTheSetting()
    {
        var row = Record();
        var page = Show();
        var path = _services.Workflow.Store.PathOf(_session.Id);
        File.Delete(path); // This is the disposable fixture's own saved copy.
        _services.Confirm = (_, _) => throw new InvalidOperationException("No dialog is allowed without a saved owner.");

        await page.RollbackSessionCommand.ExecuteAsync(null);

        Assert.Contains("Откат не начат", _main.Toast);
        Assert.False(File.Exists(path));
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
    }

    [Fact]
    public async Task AbReportHasOnlySingleFixActionAndAcceptsHistoricalAttempts()
    {
        var earlier = new AbTestRecord { FixId = FixIds.DisplayMaxHz, Phase = AbPhase.Decided };
        var ab = new AbTestRecord { FixId = FixIds.DisplayMaxHz, Phase = AbPhase.Decided, KeptB = true };
        _session.AbTests.AddRange([earlier, ab]);
        _services.Workflow.Store.Save(_session);
        var direct = Record("session-fake");
        var owned = Record("ab-fake", owner: TuneWorkflow.AbSessionId(_session, ab));
        var unrelated = Record("outside-fake", owner: _session.Id + "-ab-other");
        var page = Show(ab);
        int asks = 0;
        _services.Confirm = (_, body) =>
        {
            asks++;
            Assert.Contains("Записей журнала для отката: 2.", body);
            Assert.Contains("A/B-записей этой сессии: 1.", body);
            return Task.FromResult(true);
        };

        await page.RollbackSessionCommand.ExecuteAsync(null); // The whole-session control is not offered in this view.
        Assert.Equal(0, asks);
        await page.RollbackFixCommand.ExecuteAsync(Assert.Single(page.AppliedFixes));

        Assert.Equal(1, asks);
        Assert.True(direct.RolledBack);
        Assert.True(owned.RolledBack);
        Assert.False(unrelated.RolledBack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnUnfinishedAbThatOwnsTheSelectedRowBlocksCompare(bool sharesOwnerId)
    {
        var decided = new AbTestRecord { FixId = FixIds.DisplayMaxHz, Phase = AbPhase.Decided, KeptB = true };
        var pending = new AbTestRecord
        {
            FixId = sharesOwnerId ? decided.FixId : FixIds.GameModeOn,
            Phase = AbPhase.AwaitRebootB,
        };
        _session.AbTests.AddRange([decided, pending]);
        _services.Workflow.Store.Save(_session);
        byte[] before = Bytes();
        var selected = Record("ab-selected-fixture", owner: TuneWorkflow.AbSessionId(_session, decided));
        var pendingRow = sharesOwnerId ? selected
            : Record("ab-unrelated-fixture", owner: TuneWorkflow.AbSessionId(_session, pending), fix: pending.FixId);
        var page = Show(decided);
        int asks = 0;
        _services.Confirm = (_, _) => { asks++; return Task.FromResult(true); };

        await page.RollbackFixCommand.ExecuteAsync(page.AppliedFixes.Single(x => x.FixId == decided.FixId));

        Assert.Equal(sharesOwnerId ? 0 : 1, asks);
        Assert.Equal(!sharesOwnerId, selected.RolledBack);
        Assert.False(pendingRow.RolledBack);
        Assert.Equal(AbPhase.AwaitRebootB, _services.Workflow.Store.Load(_session.Id)!.AbTests[1].Phase);
        if (sharesOwnerId)
        {
            Assert.Contains("«Истории»", _main.Toast);
            Assert.Empty(Screen.Writes);
            Assert.Equal(before, Bytes());
        }
        else Assert.Equal(selected.Target, Assert.Single(Screen.Writes).Target);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RejectsUnknownBeforePauseAndChangesAfterPersistedPause(int fixture)
    {
        bool changeAfterPause = fixture != 0;
        bool current = true;
        _session.AutoMode = true;
        _services.Workflow.Store.Save(_session);
        var row = Record();
        byte[] before = Bytes();
        var journal = new ReadFixtureJournal(_services.Journal);
        journal.OnRead = n =>
        {
            if (!changeAfterPause && n == 2) throw new IOException("private fixture read failure");
            if (fixture == 1 && n == 3) Record("new-fixture-row-after-save");
            if (fixture == 2 && n == 3) current = false;
        };
        var workflow = new TuneWorkflow(_services.Settings, _services.Workflow.Store,
            _services.Workflow.BackendsForRollback, journal);

        var result = await workflow.ReviewCompareRollbackAsync(_session, null, _ => Task.FromResult(true), () => current);

        Assert.Equal(changeAfterPause ? CompareRollbackStatus.PausedScopeChanged : CompareRollbackStatus.ScopeChanged, result.Status);
        Assert.Equal(!changeAfterPause, _session.AutoMode);
        Assert.Equal(!changeAfterPause, _services.Workflow.Store.Load(_session.Id)!.AutoMode);
        if (!changeAfterPause) Assert.Equal(before, Bytes());
        Assert.False(row.RolledBack);
        Assert.Empty(Screen.Writes);
        Assert.Empty(_session.Notes);
    }

    [Fact]
    public async Task BackendReadbackThatDoesNotMatchCannotRetireTheApprovedRow()
    {
        var row = Record();
        var backend = new ReadbackFixture(Screen);
        var workflow = new TuneWorkflow(_services.Settings, _services.Workflow.Store, new BackendRegistry([backend]), _services.Journal);

        var result = await workflow.ReviewCompareRollbackAsync(_session, null, _ => Task.FromResult(true), () => true);

        Assert.Equal(CompareRollbackStatus.Completed, result.Status);
        Assert.Empty(result.Report!.Restored);
        Assert.Single(result.Report.Errors);
        Assert.Equal(1, backend.Attempts);
        Assert.Equal(row.After, Screen.Read(row.Target));
        Assert.False(row.RolledBack);
    }

    private sealed class ReadbackFixture(InMemoryBackend underlying) : IStateBackend
    {
        public ChangeType Type => underlying.Type;
        public int Attempts { get; private set; }
        public StateValue Read(string target) => underlying.Read(target);
        public void Write(string target, StateValue value) => Attempts++;
    }

    private sealed class ReadFixtureJournal(IChangeJournal inner) : IChangeJournal
    {
        private int _reads;
        public Action<int>? OnRead { get; set; }
        public IReadOnlyList<ChangeRecord> GetAll() { OnRead?.Invoke(++_reads); return inner.GetAll(); }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => inner.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => inner.Append(record);
        public void Remove(long recordId) => inner.Remove(recordId);
        public void MarkRolledBack(long id, DateTimeOffset at) => inner.MarkRolledBack(id, at);
        public void SaveSession(SessionInfo session) => inner.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => inner.GetSessions();
    }

}
