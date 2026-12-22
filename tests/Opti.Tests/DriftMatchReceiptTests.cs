using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class DriftMatchReceiptTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-drift-receipt-");
    private readonly Probe _backend = new();
    private static readonly StateValue Desired = StateValue.DWord(1);
    private static readonly StateValue Observed = StateValue.DWord(2);
    public void Dispose() => _dir.Delete(true);

    private sealed class Probe : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend State { get; } = new(ChangeType.Registry);
        public int Reads { get; private set; }
        public bool DenyNext { get; set; }
        public bool DenyReadback { get; set; }
        public StateValue Read(string target)
        {
            Reads++;
            if (!DenyNext) return State.Read(target);
            DenyNext = false;
            throw new UnauthorizedAccessException("private-marker");
        }
        public void Write(string target, StateValue value)
        {
            State.Write(target, value);
            DenyNext = DenyReadback;
        }
    }

    private static ChangeRecord Row(string target, string owner = "selected") => new()
    {
        SessionId = owner, FixId = FixIds.GameModeOn, Type = ChangeType.Registry,
        Target = target, Before = StateValue.DWord(0), After = Desired,
    };

    private MainViewModel Card(params string[] keys)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8, new BackendRegistry([_backend]));
        foreach (var key in keys)
        {
            svc.Journal.Append(Row(key));
            _backend.State.Seed(key, Observed);
        }
        var main = new MainViewModel(svc);
        main.Home.CheckDrift();
        Assert.True(main.Home.RestoreDriftCommand.CanExecute(null));
        return main;
    }

    [Fact]
    public void MatchAtClickIsNeitherAWriteNorAnError()
    {
        var main = Card("match");
        _backend.State.Seed("match", Desired);
        main.Home.RestoreDriftCommand.Execute(null);

        Assert.Equal("При проверке совпало без записи: 1.", main.Toast);
        Assert.Equal(Palette.Accent, main.ToastColor);
        Assert.False(main.Home.HasDriftChanges);
        Assert.Equal(3, _backend.Reads); // исходная проверка, Set, обычное обновление карточки
        Assert.Empty(_backend.State.Writes);
        Assert.Single(main.Services.Journal.GetAll());
    }

    [Fact]
    public void MixedReceiptSeparatesOneVerifiedWriteOneMatchAndOneNewValue()
    {
        var main = Card("restore", "match", "changed");
        _backend.State.Seed("match", Desired);
        _backend.State.Seed("changed", StateValue.DWord(3));
        main.Home.RestoreDriftCommand.Execute(null);

        Assert.Equal("Подтверждено восстановление настроек: 1. При проверке совпало без записи: 1. Не подтверждено: 1.", main.Toast);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Contains("Подтверждённых отклонений: 1", main.Home.DriftText);
        Assert.Equal(("restore", Desired), Assert.Single(_backend.State.Writes));
        Assert.Equal(StateValue.DWord(3), _backend.State.Read("changed"));
        Assert.Equal(4, main.Services.Journal.GetAll().Count);
    }

    [Theory]
    [InlineData("new-owner")]
    [InlineData("unreadable")]
    [InlineData("denied-readback")]
    public void CleanFollowUpScanAloneIsNotAReceipt(string problem)
    {
        var main = Card("sample");
        if (problem == "denied-readback") _backend.DenyReadback = true;
        else _backend.State.Seed("sample", Desired);
        if (problem == "new-owner") main.Services.Journal.Append(Row("sample", "newer"));
        if (problem == "unreadable") _backend.DenyNext = true;
        main.Home.RestoreDriftCommand.Execute(null);

        Assert.Null(main.Home.DriftText);
        Assert.Equal("Не подтверждено: 1.", main.Toast);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Equal(problem == "denied-readback" ? 1 : 0, _backend.State.Writes.Count);
    }

    [Fact]
    public void EachDistinctSelectionIsCountedOnceAndLegacyRestoreCountsOnlyVerifiedWrites()
    {
        var main = Card("sample");
        var svc = new DriftService(main.Services.Workflow.BackendsForRollback, main.Services.Journal);
        var item = Assert.Single(svc.Check());
        _backend.State.Seed("sample", Desired);
        var matches = svc.RestoreWithResult([item, item]);
        Assert.Equal(0, svc.Restore([item]));
        Assert.Empty(_backend.State.Writes);
        var replaced = Row("sample", "other");
        replaced.Id = item.Record.Id;
        Assert.Equal(new DriftRestoreResult(0, 0, 1), svc.RestoreWithResult([item with { Record = replaced }]));
        _backend.State.Seed("sample", Observed);
        var applied = svc.RestoreWithResult([item, item]);
        Assert.Equal(new DriftRestoreResult(1, 0, 0), applied);
        Assert.Equal(new DriftRestoreResult(0, 1, 0), matches);
        Assert.Single(_backend.State.Writes);
        _backend.State.Seed("sample", Observed);
        Assert.Equal(1, svc.Restore(svc.Check()));
    }

    [Fact]
    public void UnavailableJournalLeavesDistinctSelectionsUnknownAndDoesNotStartLegacyEnumeration()
    {
        var svc = new DriftService(new BackendRegistry([_backend]), new UnavailableJournal());
        var row = Row("sample");
        row.Id = 1;
        var item = new DriftItem(row, Observed);
        var evaluated = false;
        Assert.Equal(new DriftRestoreResult(0, 0, 1), svc.RestoreWithResult([item, item]));
        Assert.Equal(0, svc.Restore(new[] { item }.Select(i => { evaluated = true; return i; })));
        Assert.False(evaluated);
        Assert.Equal(0, _backend.Reads);
        Assert.Empty(_backend.State.Writes);
    }

    private sealed class UnavailableJournal : IChangeJournal
    {
        public IReadOnlyList<ChangeRecord> GetAll() => throw new IOException();
        public long Append(ChangeRecord record) => throw new NotSupportedException();
        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public void Remove(long id) => throw new NotSupportedException();
        public void MarkRolledBack(long id, DateTimeOffset at) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }
}
