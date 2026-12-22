using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.ViewModels;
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

    private ChangeRecord Record(string key = "screen", ChangeRecord? parent = null)
    {
        var row = new ChangeRecord
        {
            SessionId = parent is null ? _session.Id : "later",
            Type = ChangeType.Display, Target = key, FixId = FixIds.DisplayMaxHz,
            Before = StateValue.Str("60"), Previous = parent?.After ?? StateValue.Str("60"),
            After = StateValue.Str(parent is null ? "144" : "165"), ParentId = parent?.Id,
        };
        _services.Journal.Append(row);
        Screen.Seed(key, row.After);
        return row;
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
        var page = CompareViewModel.ForSession(_main, _session);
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
        var page = CompareViewModel.ForSession(_main, _session);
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
        Assert.Empty(Screen.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredOlderLayerDoesNotEarnASettingRestore(bool single)
    {
        var older = Record();
        var newer = Record(parent: older);
        await Undo(CompareViewModel.ForSession(_main, _session), single);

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
        await Undo(CompareViewModel.ForSession(_main, _session), single);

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
        await Undo(CompareViewModel.ForSession(_main, _session), single);
        Assert.Equal(Palette.Accent, _main.ToastColor);
        Assert.Contains("Восстановлено настроек: 1", _main.Toast);
        Assert.DoesNotContain("не завершён", _main.Toast);
        Assert.Equal(row.Before, Assert.Single(Screen.Writes).Value);
        Assert.True(row.RolledBack);
    }
}
