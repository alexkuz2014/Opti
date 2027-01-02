using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class ResourceTrimHostTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-trim-page-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task TrimRequiresExactVisibleChoiceAndRecordsOnlyWorkingSet()
    {
        var (main, services, control) = Setup();
        var page = main.Resources;
        ResourceNavigationTests.Open(main);
        Assert.Equal(0, control.Reviews);
        Assert.Equal(0, control.Writes);
        page.ReviewTrimCommand.Execute(null);
        Assert.Equal(1, control.Reviews);
        Assert.False(page.TrimWorkingSetCommand.CanExecute(null));
        page.SelectedTrimChoice = Assert.Single(page.TrimChoices);
        services.Confirm = (_, message) =>
        {
            Assert.Contains("не очистка всей ОЗУ", message);
            Assert.Equal(0, control.Writes);
            return Task.FromResult(true);
        };
        await page.TrimWorkingSetCommand.ExecuteAsync(null);
        Assert.Equal(1, control.Writes);
        Assert.Contains("Это не прирост свободной памяти", page.TrimObservation);
        Assert.Null(page.SelectedTrimChoice);
        Assert.False(page.TrimWorkingSetCommand.CanExecute(null));
    }

    [Fact]
    public async Task DeclineOrNavigationDuringPromptCannotTrim()
    {
        var (main, services, control) = Setup();
        var page = main.Resources;
        ResourceNavigationTests.Open(main);
        page.ReviewTrimCommand.Execute(null);
        page.SelectedTrimChoice = Assert.Single(page.TrimChoices);
        services.Confirm = (_, _) => Task.FromResult(false);
        await page.TrimWorkingSetCommand.ExecuteAsync(null);
        Assert.Contains("Отменено", page.TrimObservation);
        Assert.Equal(0, control.Writes);
        page.ReviewTrimCommand.Execute(null);
        page.SelectedTrimChoice = Assert.Single(page.TrimChoices);
        services.Confirm = (_, _) =>
        {
            page.BackToTweaksCommand.Execute(null);
            return Task.FromResult(true);
        };
        await page.TrimWorkingSetCommand.ExecuteAsync(null);
        Assert.Empty(page.TrimChoices);
        Assert.Equal(0, control.Writes);
    }

    private (MainViewModel, ViewModelTests.FakeServices, ProcessControl) Setup()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("No benchmark"));
        var control = new ProcessControl();
        services.Processes = control;
        return (new MainViewModel(services), services, control);
    }

    private sealed class ProcessControl : IProcessControl
    {
        private readonly BackgroundActionGate _gate = new();
        private readonly Target _target = new();
        public int Reviews { get; private set; }
        public int Writes => _target.Writes;
        public IReadOnlyList<ProcInfo> List() => [];
        public WorkingSetTrim? CreateWorkingSetTrim(TimeProvider? clock = null) =>
            new(() => { Reviews++; return [_target.Identity]; },
                (expected, _) => expected == _target.Identity ? _target : null, _gate, clock);
    }

    private sealed class Target : IWorkingSetTrimTarget
    {
        public BackgroundFocusProcess Identity { get; } = new(BackgroundFocusApp.Paint, int.MaxValue, 1, 1, 1);
        public int Writes { get; private set; }
        public long? ReadWorkingSetBytes() => Writes == 0 ? 120 * 1048576 : 80 * 1048576;
        public WorkingSetRequestOutcome RequestTrim() { Writes++; return WorkingSetRequestOutcome.Accepted; }
        public void Dispose() { }
    }
}
