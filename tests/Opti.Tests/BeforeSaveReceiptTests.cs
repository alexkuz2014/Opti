using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BeforeSaveReceiptTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-baseline-receipt-");
    public void Dispose() => _dir.Delete(recursive: true);

    private static void CheckDraft(MeasureViewModel page, ViewModelTests.FakeServices services)
    {
        var main = page.Main;
        var s = main.Session!;
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(MeasurePhase.Before, page.Phase);
        Assert.Equal(SessionStage.Analyzed, s.Stage);
        Assert.Empty(s.Before);
        Assert.Empty(s.After);
        Assert.Null(main.Compare);
        Assert.Empty(services.Journal.GetAll());
        Assert.False(services.Restarted);
        Assert.False(services.Awake);
        Assert.False(page.IsFinishing);
        Assert.True(page.SeriesReady);
        Assert.Equal(2, page.Completed.Count);
        Assert.True(page.FinishCommand.CanExecute(null));
        Assert.False(page.StartCommand.CanExecute(null));
        Assert.DoesNotContain("уже сохранён", page.EstimateText);
        Assert.Contains("на этом экране", page.Status);
        Assert.Contains(page.FinishText, main.Toast);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Contains("Не удалось сохранить замер «до»", main.Toast);
        Assert.DoesNotContain(services.DataDir, main.Toast);
        Assert.DoesNotContain(s.Id, main.Toast);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualConflict_NoSavedBaselineInMeasureStrategyOrSetup(bool stagedDirectory)
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(services);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var s = main.Session!;
        var store = services.Workflow.Store;
        s.MeasureMode = MeasureMode.Game;
        s.GameProcess = "prior";
        s.MeasureDurationSec = 91;
        store.Save(s);
        main.Analysis.MeasureBeforeCommand.Execute(null);
        var page = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        Assert.Equal(MeasureMode.Synthetic, page.SelectedMode.Mode);
        page.Duration = 27;
        await page.StartCommand.ExecuteAsync(null);

        // A private draft field that was not written by Finish must not be replaced from disk.
        s.Notes.Add("local draft");
        var path = store.PathOf(s.Id);
        if (stagedDirectory) Directory.CreateDirectory(path + ".tmp");
        else
        {
            var newer = store.Load(s.Id)!;
            newer.Notes.Add("other window");
            store.Save(newer);
        }
        var committed = File.ReadAllBytes(path);
        await page.FinishCommand.ExecuteAsync(null);

        CheckDraft(page, services);
        Assert.Equal(0, services.KeepAwakeCalls);
        Assert.Equal(MeasureMode.Game, s.MeasureMode);
        Assert.Equal("prior", s.GameProcess);
        Assert.Equal(91, s.MeasureDurationSec);
        Assert.Equal("local draft", Assert.Single(s.Notes));
        Assert.Equal(committed, File.ReadAllBytes(path));
        if (stagedDirectory) Assert.True(Directory.Exists(path + ".tmp"));
        else Assert.Equal("other window", Assert.Single(store.Load(s.Id)!.Notes));
        main.Navigate(main.Strategy);
        Assert.DoesNotContain("Замер «до» сохранён", main.Strategy.MeasurementText);
        main.Navigate(main.Analysis);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        Assert.False(setup.HasBefore);
        Assert.DoesNotContain("Замер «до» сохранён", setup.TestText);
        Assert.Empty(services.Journal.GetAll());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other warning")]
    [InlineData("same text")]
    public async Task AutomaticPublicationFailure_PausesUntilExplicitRetry_ThenOnlyShowsThePlan(string? newerError)
    {
        int captures = 0;
        Action? stage = null;
        var services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ =>
        {
            if (++captures == 2) stage!();
            return 8;
        });
        var main = new MainViewModel(services);
        var store = services.Workflow.Store;
        byte[]? committed = null;
        stage = () =>
        {
            var path = store.PathOf(main.Session!.Id);
            committed = File.ReadAllBytes(path);
            File.WriteAllText(path + ".tmp", "other writer");
        };

        await main.Home.MaximumCommand.ExecuteAsync(null);
        var page = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        await page.FinishCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(20));
        CheckDraft(page, services);
        var s = main.Session!;
        var path = store.PathOf(s.Id);
        Assert.Equal(2, captures);
        Assert.False(s.AutoMode);
        Assert.True(s.Maximum);
        Assert.Equal(2, services.KeepAwakeCalls);
        Assert.Contains("Автоматический цикл приостановлен", page.Status);
        Assert.DoesNotContain("перейдёт", page.Hint);
        Assert.Equal(committed, File.ReadAllBytes(path));
        Assert.Equal("other writer", File.ReadAllText(path + ".tmp"));

        // Only the fixture removes its own pending file; no writer is retried by Opti.
        File.Delete(path + ".tmp");
        Assert.Empty(store.Load(s.Id)!.Before);
        var draft = page.Completed.Select(r => r.Run).ToArray();
        if (newerError is not null)
        {
            if (newerError == "same text") newerError = new string(main.Toast!.ToCharArray());
            main.CloseToastCommand.Execute(null);
            main.ShowMessage(newerError, error: true);
        }
        await page.FinishCommand.ExecuteAsync(null);
        await page.FinishCommand.ExecuteAsync(null);

        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Equal(newerError, main.Toast);
        Assert.Equal(2, captures);
        Assert.Equal(draft, s.Before);
        var saved = store.Load(s.Id)!;
        Assert.Equal(SessionStage.MeasuredBefore, saved.Stage);
        Assert.False(saved.AutoMode);
        Assert.Equal(2, saved.Before.Count);
        Assert.Empty(saved.After);
        Assert.Empty(services.Journal.GetAll());
        Assert.False(services.Awake);
    }

    [Fact]
    public async Task ReplacedSessionWithSameId_IsNotPausedByAnOldFinishFailure()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(services);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var original = main.Session!;
        var store = services.Workflow.Store;
        original.AutoMode = true;
        store.Save(original);
        var replacement = store.Load(original.Id)!;
        replacement.Notes.Add("newer");
        store.Save(replacement);
        services.KeepAwake(true);
        var page = MeasureViewModel.ForBefore(main, auto: true);
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(page.IsFinishing) && page.IsFinishing) main.Session = replacement;
        };

        main.Navigate(page);
        await page.FinishCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Same(replacement, main.Session);
        Assert.True(replacement.AutoMode);
        Assert.True(services.Awake);
        Assert.Equal(1, services.KeepAwakeCalls);
        Assert.Empty(replacement.Before);
        Assert.Empty(original.Before);
        Assert.Empty(services.Journal.GetAll());
        Assert.Equal("newer", Assert.Single(store.Load(original.Id)!.Notes));
    }
}
