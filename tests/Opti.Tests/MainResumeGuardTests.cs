using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MainResumeGuardTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-main-resume-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(AbPhase.AwaitRebootB, "перезагрузите")]
    [InlineData(AbPhase.MeasureB, "A/B-замер")]
    public async Task GuidedAndDirectAutoFlowCannotReplacePendingAb(AbPhase phase, string explanation)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var active = main.Session!;
        active.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = phase });
        var proposed = new TuneSession { Profile = svc.Profile, Stage = SessionStage.Analyzed, SkipMeasure = true };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(proposed));
        Assert.Contains(explanation, error.Message);
        await main.StartAutoFlowAsync();
        Assert.Contains(explanation, main.Toast);
        Assert.Same(active, main.Session);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(proposed.AutoMode);
    }
}
