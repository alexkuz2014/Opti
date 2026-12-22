using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyMixedRollbackEvidenceTests : IDisposable
{
    private const string PrivateTarget = "private-screen-fixture";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-apply-mixed-");
    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class Screen : IStateBackend
    {
        public ChangeType Type => ChangeType.Display;
        public InMemoryBackend State { get; } = new(ChangeType.Display);
        public StateValue Read(string target) =>
            target == PrivateTarget && State.Writes.Any(w => w.Target == target)
                ? throw new IOException("private-readback-error") : State.Read(target);
        public void Write(string target, StateValue value) => State.Write(target, value);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfirmsOnlyTheVerifiedSiblingWithoutAttributingMismatchOrLeakingErrors(bool mismatch, bool unavailable)
    {
        var display = new Screen();
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8,
            new BackendRegistry([display]));
        var s = new TuneSession { Stage = SessionStage.Applied };
        svc.Workflow.Store.Save(s);
        var main = new MainViewModel(svc) { Session = s };
        void Record(string target, bool applied = true)
        {
            var row = new ChangeRecord
            {
                SessionId = s.Id, FixId = FixIds.DisplayMaxHz, Type = display.Type, Target = target,
                Before = StateValue.Str("60"), After = StateValue.Str("144"),
            };
            svc.Journal.Append(row);
            // Запись могла остаться в журнале, даже если исходное значение не менялось.
            display.State.Seed(target, applied ? row.After : row.Before);
        }
        Record("verified");
        if (mismatch) Record("unchanged", applied: false);
        if (unavailable) Record(PrivateTarget);
        var page = new ApplyViewModel(main, null);
        main.Navigate(page);

        await page.RollbackCommand.ExecuteAsync(null);

        int remaining = mismatch && unavailable ? 2 : 1;
        Assert.Same(main.History, main.CurrentPage);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Contains($"Осталось записей: {remaining}", main.Toast);
        Assert.Contains("Восстановлено настроек: 1", main.Toast);
        Assert.Equal(remaining, Assert.Single(main.History.Sessions).PendingCount);
        Assert.Equal("verified", Assert.Single(svc.Journal.GetAll(), r => r.RolledBack).Target);
        Assert.DoesNotContain(display.State.Writes, w => w.Target == "unchanged");
        if (mismatch)
        {
            Assert.DoesNotContain("вне Opti", main.Toast);
            Assert.Contains("Значение отличается от записанного", main.Toast);
            Assert.Contains("Пропущено записей: 1", main.Toast);
        }
        if (unavailable)
        {
            Assert.Contains("Ошибок: 1", main.Toast);
            Assert.DoesNotContain(PrivateTarget, main.Toast);
            Assert.DoesNotContain("private-readback-error", main.Toast);
            Assert.Contains("Проверьте записи в «Истории»", main.Toast);
        }
        Assert.False(svc.Restarted);
    }
}
