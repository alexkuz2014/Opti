using Opti.ViewModels;

namespace Opti.Tests;

public sealed class AutoMeasureInterruptionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialAutomaticBenchmarkNeverStartsApply(bool cancelled)
    {
        var dir = Directory.CreateTempSubdirectory("opti-measure-interrupt-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "laptop-optimus", index =>
            {
                if (index == 0) return 8.5;
                throw cancelled ? new OperationCanceledException() : new InvalidOperationException("test failure");
            });
            var main = new MainViewModel(services);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            var session = Assert.IsType<Opti.Workflow.Sessions.TuneSession>(main.Session);
            session.AutoMode = true;
            session.MeasureRuns = 2;
            services.KeepAwake(true);

            var before = MeasureViewModel.ForBefore(main, auto: true);
            main.Navigate(before);

            Assert.Same(before, main.CurrentPage);
            Assert.Single(before.Completed);
            Assert.False(before.FinishCommand.CanExecute(null));
            Assert.Empty(session.Before);
            Assert.False(session.AutoMode);
            Assert.Empty(services.Journal.GetAll());
            Assert.False(services.Awake);
        }
        finally { dir.Delete(recursive: true); }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequiredSyntheticModeDoesNotFallBackToGameCapture(bool before)
    {
        var dir = Directory.CreateTempSubdirectory("opti-measure-source-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "laptop-optimus",
                _ => throw new InvalidOperationException("No runner should be used."));
            services.ModeAvailable = mode => mode == Opti.Workflow.Sessions.MeasureMode.Game;
            var main = new MainViewModel(services);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            var session = Assert.IsType<Opti.Workflow.Sessions.TuneSession>(main.Session);
            session.AutoMode = true;
            session.MeasureMode = Opti.Workflow.Sessions.MeasureMode.Synthetic;

            var step = before ? MeasureViewModel.ForBefore(main, auto: true) : MeasureViewModel.ForAfter(main, auto: true);
            main.Navigate(step);

            Assert.Same(step, main.CurrentPage);
            Assert.Equal(Opti.Workflow.Sessions.MeasureMode.Synthetic, step.SelectedMode.Mode);
            Assert.False(step.StartCommand.CanExecute(null));
            Assert.Empty(step.Completed);
            Assert.False(session.AutoMode);
            Assert.Empty(services.Journal.GetAll());
        }
        finally { dir.Delete(recursive: true); }
    }
}
