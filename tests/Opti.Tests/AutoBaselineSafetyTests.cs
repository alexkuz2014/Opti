using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AutoBaselineSafetyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-auto-baseline-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task UnreliableNewCaptureStopsMaximumBeforeAnySystemChanges()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "laptop-optimus", _ => 8);
        services.Runner.CaptureWarning = "Источник неполный";
        var main = new MainViewModel(services);

        await main.Home.MaximumCommand.ExecuteAsync(null);
        var page = await ViewModelTests.WaitForPage<MeasureViewModel>(main);
        var session = Assert.IsType<TuneSession>(main.Session);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (services.Workflow.Store.Load(session.Id)?.AutoMode != false || services.Awake)
            await Task.Delay(20, limit.Token);

        // A fake runner's Progress<T> can post outside the desktop dispatch context.
        // Assert the settled rejection, durable auto flag and unchanged journal, not transient progress copy.
        Assert.Contains("Исходный замер непригоден", main.Toast);
        Assert.Empty(page.Completed);
        Assert.Empty(session.Before);
        Assert.Empty(services.Journal.GetAll());
        Assert.False(services.Awake);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidSavedBaselineCannotAuthorizeAutomaticWrites(bool warnings)
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(services);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var session = Assert.IsType<TuneSession>(main.Session);
        services.Workflow.RecordBefore(session, [new MeasurementRun
        {
            Label = "до", FrameTimesMs = Enumerable.Repeat(16.0, warnings ? 400 : 12).ToList(),
            Warnings = warnings ? ["Слишком нестабильная запись"] : [],
        }]);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var plan = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        Assert.Contains("Исходный замер непригоден", plan.Notice);
        Assert.False(plan.StartCommand.CanExecute(null));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(session));
        Assert.Contains("Исходный замер непригоден", error.Message);
        Assert.False(session.AutoMode);
        Assert.Empty(services.Journal.GetAll());
        Assert.NotEmpty(session.Before);
        plan.SelectedLevel = Assert.Single(plan.Levels, l => l.Level == TestLevel.None);
        Assert.True(plan.StartCommand.CanExecute(null));
    }
}
